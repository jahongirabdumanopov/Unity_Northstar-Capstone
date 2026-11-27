// Mock VR game — stands in for the Unity build so the whole pipeline can be tested without a headset.
// It runs a 3v3 match (Vanta vs Ember), renders the same 4 spectator cameras the Unity rig provides,
// publishes each camera to MediaMTX over WebRTC (WHIP), and sends telemetry + events to the bridge
// using exactly the JSON that unity/TelemetryBridge.cs sends. Director commands (setFocus, setActiveCamera)
// come back from the dashboard and are applied here, like the real game would.
(() => {
"use strict";
const { CONFIG } = window.MV;
const $ = (s) => document.querySelector(s);
const rnd = Math.random;
let seed = 11;
const srnd = () => (seed = (seed * 16807) % 2147483647) / 2147483647;

// ======================= ARENA =======================
const TEAMS = { V: { name: "Vanta", color: [76, 195, 255], cls: "tv" }, E: { name: "Ember", color: [255, 122, 89], cls: "te" } };
const MAT = { rock: [92, 98, 108], cave: [92, 82, 74], crate: [150, 106, 62], cover: [118, 126, 136], edge: [70, 76, 86] };
const BLOCKS = [];
function box(x, z, w, d, h, mat, y0 = 0) { BLOCKS.push({ x, z, w, d, h, y0, mat }); }
for (const [x, z] of [[-9, -9], [9, -9], [-9, 9], [9, 9]]) { box(x, z, 3, 3, 4.6, "rock"); box(x + 0.4, z - 0.3, 2, 2, 0.8, "rock", 4.6); }
const CAVES = [-15, 15];
for (const cx of CAVES) {
  box(cx - 2.2, 0, 0.8, 10, 3, "cave"); box(cx + 2.2, 0, 0.8, 10, 3, "cave");
  box(cx, 0, 5.4, 10.6, 0.9, "cave", 3);
  box(cx - 0.5, -2.4, 4.2, 3.6, 0.7, "cave", 3.9); box(cx + 0.6, 2.2, 3.4, 4.2, 0.5, "cave", 3.9);
  box(cx - 2.9, -5.6, 1.6, 1.6, 1.7, "cave"); box(cx + 3.0, 5.4, 1.4, 1.8, 2.1, "cave");
}
for (const s of [-1, 1]) {
  box(-5 * s, -8 * s, 1.4, 1.4, 1.4, "crate"); box(-3.5 * s, -8.5 * s, 1.3, 1.3, 1.3, "crate"); box(-5 * s, -8 * s, 1.1, 1.1, 1.1, "crate", 1.4);
  box(-11 * s, -6.8 * s, 1.4, 1.4, 1.4, "crate"); box(-11 * s, 7.2 * s, 1.3, 1.3, 1.3, "crate");
}
box(-6, 0, 0.8, 3.6, 1.1, "cover"); box(6, 0, 0.8, 3.6, 1.1, "cover");
box(0, -11.5, 5, 0.8, 1.1, "cover"); box(0, 11.5, 5, 0.8, 1.1, "cover");
for (let i = -20; i < 20; i += 4) {
  box(i + 2, -20.7, 4, 1.4, 2.2 + srnd() * 2.4, "edge"); box(i + 2, 20.7, 4, 1.4, 2.2 + srnd() * 2.4, "edge");
  box(-20.7, i + 2, 1.4, 4, 2.2 + srnd() * 2.4, "edge"); box(20.7, i + 2, 1.4, 4, 2.2 + srnd() * 2.4, "edge");
}
const SOLID = BLOCKS.filter((b) => b.y0 === 0);
const LOSB = SOLID.filter((b) => b.h > 1.35);
const CRYSTALS = [
  { x: -16.4, z: -3, c: [110, 220, 255] }, { x: -13.6, z: 2.6, c: [190, 140, 255] },
  { x: 16.4, z: 2.8, c: [255, 170, 90] }, { x: 13.6, z: -2.4, c: [120, 255, 200] },
];
const ZONE_R = 4, MATCH_LEN = 180;
const MOUNTAINS = [];
for (const [R, n, base, col] of [[210, 30, 30, [34, 42, 54]], [150, 26, 18, [28, 34, 44]]]) {
  MOUNTAINS.push({ R, n, hs: Array.from({ length: n }, () => base * (0.45 + srnd() * 0.8)), col });
}
const SUN = (() => { const v = [-0.5, 1, -0.35], l = Math.hypot(...v); return v.map((x) => x / l); })();
const SH = [-SUN[0] / SUN[1], -SUN[2] / SUN[1]];
function hull(pts) {
  pts = pts.slice().sort((a, b) => a[0] - b[0] || a[1] - b[1]);
  const cr = (o, a, b) => (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0]);
  const lo = [], up = [];
  for (const p of pts) { while (lo.length >= 2 && cr(lo[lo.length - 2], lo[lo.length - 1], p) <= 0) lo.pop(); lo.push(p); }
  for (const p of pts.reverse()) { while (up.length >= 2 && cr(up[up.length - 2], up[up.length - 1], p) <= 0) up.pop(); up.push(p); }
  return lo.slice(0, -1).concat(up.slice(0, -1));
}
const SHADOWS = BLOCKS.map((b) => {
  const pts = [];
  for (const [dx, dz] of [[-1, -1], [1, -1], [1, 1], [-1, 1]]) for (const y of [b.y0, b.y0 + b.h]) pts.push([b.x + (dx * b.w) / 2 + SH[0] * y, b.z + (dz * b.d) / 2 + SH[1] * y]);
  return hull(pts);
});

// ======================= MATCH STATE =======================
const SPAWNS = { V: [[-5, -17], [0, -17.6], [5, -17]], E: [[5, 17], [0, 17.6], [-5, 17]] };
const NAMES = { V: ["Nova", "Rook", "Vex"], E: ["Kite", "Hex", "Blaze"] };
function mkPlayer(id, name, team, sp) {
  return { id, name, team, x: sp[0], z: sp[1], spawn: sp, h: team === "V" ? 0 : Math.PI, hp: 100, alive: true, kills: 0, deaths: 0, streak: 0,
    cd: 1 + rnd(), wp: null, route: [], wpUntil: 0, strafe: 1, engaged: null, respawnAt: 0, hitFlash: 0, fireFlash: 0 };
}
let players, shots, effects, zone, score, sim, focusId = "p1";
function resetMatch() {
  players = [];
  let n = 1;
  for (const t of ["V", "E"]) SPAWNS[t].forEach((sp, i) => players.push(mkPlayer("p" + n++, NAMES[t][i], t, sp)));
  shots = []; effects = [];
  zone = { V: 0, E: 0, contested: false, was: false };
  score = { V: 0, E: 0 };
  sim = Object.assign(sim || { t: 0, frame: 0 }, { left: MATCH_LEN, status: "LIVE", endAt: 0 });
}
const byId = (id) => players.find((p) => p.id === id);
const nameOf = (id) => (byId(id) || {}).name || id;

// ======================= GEOMETRY HELPERS =======================
const angDiff = (a, b) => ((b - a + Math.PI * 3) % (Math.PI * 2)) - Math.PI;
const turn = (a, b, max) => a + Math.max(-max, Math.min(max, angDiff(a, b)));
const inBox = (x, z, b, pad) => Math.abs(x - b.x) < b.w / 2 + pad && Math.abs(z - b.z) < b.d / 2 + pad;
function segHitsBox(ax, az, bx, bz, b, pad = 0) {
  let t0 = 0, t1 = 1;
  for (const [p, d, mn, mx] of [[ax, bx - ax, b.x - b.w / 2 - pad, b.x + b.w / 2 + pad], [az, bz - az, b.z - b.d / 2 - pad, b.z + b.d / 2 + pad]]) {
    if (Math.abs(d) < 1e-9) { if (p < mn || p > mx) return false; continue; }
    let ta = (mn - p) / d, tb = (mx - p) / d;
    if (ta > tb) [ta, tb] = [tb, ta];
    t0 = Math.max(t0, ta); t1 = Math.min(t1, tb);
    if (t0 > t1) return false;
  }
  return true;
}
const los = (a, b) => !LOSB.some((bx) => segHitsBox(a.x, a.z, b.x, b.z, bx));
const clear = (ax, az, bx, bz) => !SOLID.some((b) => segHitsBox(ax, az, bx, bz, b, 0.6));
function pickWaypoint(p) {
  if (p.route.length) return p.route.shift();
  if (rnd() < 0.22) {
    const cx = CAVES[rnd() < 0.5 ? 0 : 1], side = p.z < 0 ? -1 : 1;
    if (clear(p.x, p.z, cx, 7 * side)) { p.route = [[cx, 0], [cx, -7 * side]]; return [cx, 7 * side]; }
  }
  for (let i = 0; i < 40; i++) {
    let x, z;
    if (rnd() < 0.45) { const a = rnd() * 6.283, r = rnd() * ZONE_R; x = Math.sin(a) * r; z = Math.cos(a) * r; }
    else { x = (rnd() - 0.5) * 36; z = (rnd() - 0.5) * 36 + (p.team === "V" ? -3 : 3); }
    if (!SOLID.some((b) => inBox(x, z, b, 1)) && clear(p.x, p.z, x, z)) return [x, z];
  }
  for (let i = 0; i < 16; i++) {
    const a = rnd() * 6.283, x = p.x + Math.sin(a) * 5, z = p.z + Math.cos(a) * 5;
    if (Math.abs(x) < 19 && Math.abs(z) < 19 && clear(p.x, p.z, x, z)) return [x, z];
  }
  return [0, 0];
}
function collide(p) {
  const R = 0.45;
  for (const b of SOLID) {
    const hx = b.w / 2 + R, hz = b.d / 2 + R, dx = p.x - b.x, dz = p.z - b.z;
    if (Math.abs(dx) < hx && Math.abs(dz) < hz) {
      const px = hx - Math.abs(dx), pz = hz - Math.abs(dz);
      if (px < pz) p.x += Math.sign(dx || 1) * px; else p.z += Math.sign(dz || 1) * pz;
    }
  }
  p.x = Math.max(-19.4, Math.min(19.4, p.x)); p.z = Math.max(-19.4, Math.min(19.4, p.z));
}

// ======================= EVENTS (game → bridge → dashboard) =======================
const emit = (type, data = {}) => sendEvent(type, data);

// ======================= SIMULATION =======================
function fire(p, target) {
  const aim = Math.atan2(target.x - p.x, target.z - p.z) + (rnd() - 0.5) * 0.13, sp = 34;
  shots.push({ x: p.x + Math.sin(aim) * 0.7, z: p.z + Math.cos(aim) * 0.7, y: 1.3, vx: Math.sin(aim) * sp, vz: Math.cos(aim) * sp, life: 0.7, team: p.team, owner: p.id });
  p.fireFlash = 0.06;
}
function eliminate(v, k) {
  v.alive = false; v.hp = 0; v.deaths++; v.streak = 0; v.respawnAt = sim.t + 3;
  k.kills++; k.streak++; score[k.team]++;
  effects.push({ x: v.x, y: 1, z: v.z, t: 0, life: 0.9, big: true, c: TEAMS[v.team].color });
  if (v.id === focusId) focusId = k.id;
  emit("kill", { killer: k.id, victim: v.id, streak: k.streak });
}
function step(dt) {
  sim.t += dt;
  if (sim.status === "ENDED") {
    if (sim.t > sim.endAt) { resetMatch(); emit("start"); }
    return;
  }
  sim.left -= dt;
  if (sim.left <= 0) { endMatch(); return; }
  for (const p of players) {
    p.hitFlash = Math.max(0, p.hitFlash - dt); p.fireFlash = Math.max(0, p.fireFlash - dt);
    if (!p.alive) {
      if (sim.t >= p.respawnAt) Object.assign(p, { alive: true, hp: 100, x: p.spawn[0], z: p.spawn[1], h: p.team === "V" ? 0 : Math.PI, wp: null, route: [] });
      continue;
    }
    let enemy = null, best = 16;
    for (const q of players) {
      if (q.team === p.team || !q.alive) continue;
      const d = Math.hypot(q.x - p.x, q.z - p.z);
      if (d < best && los(p, q)) { best = d; enemy = q; }
    }
    p.engaged = enemy ? enemy.id : null;
    if (!p.wp || Math.hypot(p.wp[0] - p.x, p.wp[1] - p.z) < 1.2 || sim.t > p.wpUntil) { p.wp = pickWaypoint(p); p.wpUntil = sim.t + 5 + rnd() * 4; }
    let mx, mz, face;
    if (enemy) {
      const ux = (enemy.x - p.x) / best, uz = (enemy.z - p.z) / best;
      if (rnd() < dt * 0.7) p.strafe *= -1;
      const approach = best > 10 ? 0.7 : best < 5 ? -0.6 : 0.1;
      mx = -uz * p.strafe + ux * approach; mz = ux * p.strafe + uz * approach; face = Math.atan2(ux, uz);
    } else { mx = p.wp[0] - p.x; mz = p.wp[1] - p.z; face = Math.atan2(mx, mz); }
    const ml = Math.hypot(mx, mz) || 1, speed = enemy ? 3.6 : 4.8;
    p.x += (mx / ml) * speed * dt; p.z += (mz / ml) * speed * dt;
    p.h = turn(p.h, face, dt * 6);
    const bx = p.x, bz = p.z;
    collide(p);
    if (Math.hypot(p.x - bx, p.z - bz) > speed * dt * 0.5) { p.wpUntil = Math.min(p.wpUntil, sim.t + 0.4); p.route = []; }
    p.cd -= dt;
    if (enemy && p.cd <= 0 && Math.abs(angDiff(p.h, face)) < 0.3) { fire(p, enemy); p.cd = 0.45 + rnd() * 0.4; }
  }
  for (let i = shots.length - 1; i >= 0; i--) {
    const s = shots[i];
    s.x += s.vx * dt; s.z += s.vz * dt; s.life -= dt;
    let dead = s.life <= 0 || Math.abs(s.x) > 20 || Math.abs(s.z) > 20;
    if (!dead && BLOCKS.some((b) => inBox(s.x, s.z, b, 0) && s.y > b.y0 && s.y < b.y0 + b.h)) { dead = true; effects.push({ x: s.x, y: s.y, z: s.z, t: 0, life: 0.25, c: [255, 225, 160] }); }
    if (!dead) for (const q of players) {
      if (!q.alive || q.team === s.team || Math.hypot(q.x - s.x, q.z - s.z) > 0.6) continue;
      dead = true;
      q.hp = Math.max(0, q.hp - (12 + Math.floor(rnd() * 11))); q.hitFlash = 0.15;
      effects.push({ x: s.x, y: s.y, z: s.z, t: 0, life: 0.3, c: [255, 255, 255] });
      if (q.hp <= 0) eliminate(q, byId(s.owner));
      break;
    }
    if (dead) shots.splice(i, 1);
  }
  for (let i = effects.length - 1; i >= 0; i--) { effects[i].t += dt; if (effects[i].t > effects[i].life) effects.splice(i, 1); }
  const inside = { V: 0, E: 0 };
  for (const p of players) if (p.alive && Math.hypot(p.x, p.z) < ZONE_R) inside[p.team]++;
  zone.contested = inside.V > 0 && inside.E > 0;
  if (zone.contested && !zone.was) emit("contest");
  zone.was = zone.contested;
  for (const [a, b] of [["V", "E"], ["E", "V"]]) if (inside[a] > 0 && inside[b] === 0) { zone[a] = Math.min(100, zone[a] + dt * 9 * inside[a]); zone[b] = Math.max(0, zone[b] - dt * 12); }
  for (const t of ["V", "E"]) if (zone[t] >= 100) { score[t] += 2; zone.V = zone.E = 0; emit("capture", { team: t }); }
}
function endMatch() {
  sim.status = "ENDED"; sim.left = 0; sim.endAt = sim.t + 7;
  const w = score.V === score.E ? null : score.V > score.E ? "V" : "E";
  emit("end", { team: w, s: `${Math.max(score.V, score.E)}–${Math.min(score.V, score.E)}` });
}

// ======================= CAMERAS =======================
const CAMS = [{ name: "Overhead" }, { name: "Follow" }, { name: "First person" }, { name: "Wide orbit" }];
const camSmooth = [null, null, null, null];
const inCave = (x, z) => CAVES.some((cx) => Math.abs(x - cx) < 2.7 && Math.abs(z) < 5.6);
// Follow camera: sit behind the player, but slide closer when a wall or cave roof would block the view
function followPos(f, fx, fz) {
  const y = inCave(f.x, f.z) ? 2.2 : 3.3;
  const ex = f.x - fx * 6.5, ez = f.z - fz * 6.5;
  for (let t = 1; t > 0.2; t -= 0.08) {
    const cx = f.x + (ex - f.x) * t, cz = f.z + (ez - f.z) * t;
    if (Math.abs(cx) > 19.6 || Math.abs(cz) > 19.6) continue;
    if (!BLOCKS.some((b) => b.y0 < y + 0.3 && b.y0 + b.h > 1.0 && segHitsBox(f.x, f.z, cx, cz, b, 0.3))) return [cx, y, cz];
  }
  return [f.x - fx * 1.3, y, f.z - fz * 1.3];
}
function camera(i, dt) {
  const f = byId(focusId) || players[0], fx = Math.sin(f.h), fz = Math.cos(f.h);
  let pos, tgt, fov, k = 1;
  if (i === 0) { pos = [0, 42, 17]; tgt = [0, 0, 1.5]; fov = 50; }
  else if (i === 1) { pos = followPos(f, fx, fz); tgt = [f.x + fx * 3, 1.1, f.z + fz * 3]; fov = 60; k = 1 - Math.exp(-dt * 5); }
  else if (i === 2) { pos = [f.x + fx * 0.25, 1.65, f.z + fz * 0.25]; tgt = [f.x + fx * 10, 1.45, f.z + fz * 10]; fov = 78; k = 1 - Math.exp(-dt * 16); }
  else { const a = sim.t * 0.05 + 0.8; pos = [Math.sin(a) * 31, 13, Math.cos(a) * 31]; tgt = [0, 0, 0]; fov = 50; }
  let s = camSmooth[i];
  if (!s || (s.focus !== focusId && (i === 1 || i === 2))) s = camSmooth[i] = { pos: pos.slice(), tgt: tgt.slice(), focus: focusId };
  for (let j = 0; j < 3; j++) { s.pos[j] += (pos[j] - s.pos[j]) * k; s.tgt[j] += (tgt[j] - s.tgt[j]) * k; }
  return { pos: s.pos.slice(), tgt: s.tgt.slice(), fov, exclude: i === 2 ? f.id : null, pov: i === 2 ? f.id : null };
}

// ======================= VIDEO BUFFER (simulated encode + network delay) =======================
function snapshot(cams) {
  return { w: performance.now(), t: sim.t, frame: sim.frame, left: sim.left, status: sim.status, score: { ...score },
    zone: { V: zone.V, E: zone.E, contested: zone.contested },
    players: players.map((p) => ({ id: p.id, name: p.name, team: p.team, x: p.x, z: p.z, h: p.h, hp: p.hp, alive: p.alive, kills: p.kills, deaths: p.deaths,
      hitFlash: p.hitFlash, fireFlash: p.fireFlash, engaged: p.engaged })),
    shots: shots.map((s) => ({ x: s.x, z: s.z, y: s.y, vx: s.vx, vz: s.vz, team: s.team })),
    effects: effects.map((e) => ({ ...e })), cams };
}
const vbuf = [];
function frameAt(w) { for (let i = vbuf.length - 1; i >= 0; i--) if (vbuf[i].w <= w) return vbuf[i]; return vbuf[0]; }

// ======================= RENDERER =======================
const NEAR = 0.15, FOG = [27, 33, 42];
function rgb(c, light, depth) {
  const f = Math.min(1, depth / 110) * 0.7;
  return `rgb(${(c[0] * light * (1 - f) + FOG[0] * f) | 0},${(c[1] * light * (1 - f) + FOG[1] * f) | 0},${(c[2] * light * (1 - f) + FOG[2] * f) | 0})`;
}
const FACE_N = [[-1, 0, 0], [1, 0, 0], [0, 0, -1], [0, 0, 1], [0, 1, 0], [0, -1, 0]];
function faceVerts(b, i) {
  const x0 = b.x - b.w / 2, x1 = b.x + b.w / 2, z0 = b.z - b.d / 2, z1 = b.z + b.d / 2, y0 = b.y0, y1 = b.y0 + b.h, ym = (y0 + y1) / 2;
  switch (i) {
    case 0: return [[[x0, y0, z1], [x0, y0, z0], [x0, y1, z0], [x0, y1, z1]], [x0, ym, b.z]];
    case 1: return [[[x1, y0, z0], [x1, y0, z1], [x1, y1, z1], [x1, y1, z0]], [x1, ym, b.z]];
    case 2: return [[[x0, y0, z0], [x1, y0, z0], [x1, y1, z0], [x0, y1, z0]], [b.x, ym, z0]];
    case 3: return [[[x1, y0, z1], [x0, y0, z1], [x0, y1, z1], [x1, y1, z1]], [b.x, ym, z1]];
    case 4: return [[[x0, y1, z0], [x1, y1, z0], [x1, y1, z1], [x0, y1, z1]], [b.x, y1, b.z]];
    default: return [[[x0, y0, z0], [x0, y0, z1], [x1, y0, z1], [x1, y0, z0]], [b.x, y0, b.z]];
  }
}
const BFACES = [];
for (const b of BLOCKS) for (let i = 0; i < 6; i++) {
  if (i === 5 && b.y0 === 0) continue;
  const [v, c] = faceVerts(b, i), n = FACE_N[i];
  const l = (i === 5 ? 0.3 : 0.42) + 0.58 * Math.max(0, n[0] * SUN[0] + n[1] * SUN[1] + n[2] * SUN[2]);
  BFACES.push({ v, c, n, l, col: MAT[b.mat], top: i === 4, mat: b.mat });
}
const TILES = [];
for (let x = -20; x < 20; x += 5) for (let z = -20; z < 20; z += 5) TILES.push({ x, z, odd: ((x + z) / 5) & 1 });

function render(ctx, W, H, cam, S) {
  const [px, py, pz] = cam.pos;
  let fx = cam.tgt[0] - px, fy = cam.tgt[1] - py, fz = cam.tgt[2] - pz;
  const fl = Math.hypot(fx, fy, fz); fx /= fl; fy /= fl; fz /= fl;
  let rx = -fz, rz = fx; const rl = Math.hypot(rx, rz) || 1; rx /= rl; rz /= rl;
  const ux = -rz * fy, uy = rz * fx - rx * fz, uz = rx * fy;
  const focal = H / 2 / Math.tan((cam.fov * Math.PI) / 360);
  const T = (x, y, z) => { const dx = x - px, dy = y - py, dz = z - pz; return [dx * rx + dz * rz, dx * ux + dy * uy + dz * uz, dx * fx + dy * fy + dz * fz]; };
  const P = (c) => [W / 2 + (c[0] * focal) / c[2], H / 2 - (c[1] * focal) / c[2]];
  const clipZ = (a, b) => { const t = (a[2] - NEAR) / (a[2] - b[2]); return [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, NEAR]; };
  const lw = Math.max(1, W / 800);
  function poly(pts, fill, stroke) {
    const out = [];
    for (let i = 0; i < pts.length; i++) {
      const a = pts[i], b = pts[(i + 1) % pts.length], ain = a[2] >= NEAR, bin = b[2] >= NEAR;
      if (ain) out.push(a);
      if (ain !== bin) out.push(ain ? clipZ(a, b) : clipZ(b, a));
    }
    if (out.length < 3) return null;
    ctx.beginPath();
    const sc = out.map(P);
    sc.forEach((s, i) => (i ? ctx.lineTo(s[0], s[1]) : ctx.moveTo(s[0], s[1])));
    ctx.closePath(); ctx.fillStyle = fill; ctx.fill();
    if (stroke) { ctx.strokeStyle = stroke; ctx.lineWidth = lw; ctx.stroke(); }
    return sc;
  }
  function line(a, b, color, width) {
    if (a[2] < NEAR && b[2] < NEAR) return;
    if (a[2] < NEAR) a = clipZ(b, a); else if (b[2] < NEAR) b = clipZ(a, b);
    const sa = P(a), sb = P(b);
    ctx.beginPath(); ctx.moveTo(sa[0], sa[1]); ctx.lineTo(sb[0], sb[1]); ctx.strokeStyle = color; ctx.lineWidth = width; ctx.stroke();
  }

  // sky, horizon glow, mountains
  const hz = T(px + fx * 1000, py, pz + fz * 1000);
  const horizonY = hz[2] > 0 ? P(hz)[1] : -H;
  const g = ctx.createLinearGradient(0, horizonY - H, 0, horizonY + 2);
  g.addColorStop(0, "#060a11"); g.addColorStop(0.72, "#16202d"); g.addColorStop(1, "#3b3a44");
  ctx.fillStyle = g; ctx.fillRect(0, 0, W, H);
  for (const m of MOUNTAINS) for (let i = 0; i < m.n; i++) {
    const a0 = (i / m.n) * 6.283, a1 = ((i + 1) / m.n) * 6.283;
    const x0 = Math.sin(a0) * m.R, z0 = Math.cos(a0) * m.R, x1 = Math.sin(a1) * m.R, z1 = Math.cos(a1) * m.R;
    poly([T(x0, -2, z0), T(x1, -2, z1), T(x1, m.hs[(i + 1) % m.n], z1), T(x0, m.hs[i], z0)], `rgb(${m.col})`);
  }
  // ground + checker floor
  poly([T(-140, 0, -140), T(140, 0, -140), T(140, 0, 140), T(-140, 0, 140)], "#151a20");
  for (const t of TILES) {
    const d = T(t.x + 2.5, 0, t.z + 2.5)[2];
    poly([T(t.x, 0, t.z), T(t.x + 5, 0, t.z), T(t.x + 5, 0, t.z + 5), T(t.x, 0, t.z + 5)], rgb(t.odd ? [41, 48, 57] : [35, 41, 49], 1, Math.max(0, d)), "rgba(255,255,255,.035)");
  }
  poly([T(-7, 0.01, -19), T(7, 0.01, -19), T(7, 0.01, -15), T(-7, 0.01, -15)], "rgba(76,195,255,.14)", "rgba(76,195,255,.35)");
  poly([T(-7, 0.01, 15), T(7, 0.01, 15), T(7, 0.01, 19), T(-7, 0.01, 19)], "rgba(255,122,89,.14)", "rgba(255,122,89,.35)");
  for (const cx of CAVES) poly([T(cx - 1.6, 0.01, -7.5), T(cx + 1.6, 0.01, -7.5), T(cx + 1.6, 0.01, 7.5), T(cx - 1.6, 0.01, 7.5)], "rgba(18,14,12,.5)");
  for (const sh of SHADOWS) poly(sh.map(([x, z]) => T(x, 0.015, z)), "rgba(0,0,0,.3)");
  // core zone
  const owner = S.zone.V > S.zone.E ? "V" : S.zone.E > S.zone.V ? "E" : null;
  const oc = owner ? TEAMS[owner].color : [242, 169, 59];
  const ring = [], ring2 = [];
  for (let i = 0; i < 48; i++) { const a = (i / 48) * 6.283; ring.push(T(Math.sin(a) * ZONE_R, 0.02, Math.cos(a) * ZONE_R)); ring2.push(T(Math.sin(a) * 1.2, 0.03, Math.cos(a) * 1.2)); }
  poly(ring, `rgba(${oc},${(owner ? 0.08 + Math.max(S.zone.V, S.zone.E) / 380 : 0.07).toFixed(3)})`);
  poly(ring2, `rgba(${oc},.22)`);
  const pulse = 0.55 + 0.35 * Math.sin(S.t * 3);
  for (let i = 0; i < ring.length; i++) line(ring[i], ring[(i + 1) % ring.length], S.zone.contested ? `rgba(242,169,59,${pulse.toFixed(2)})` : `rgba(${oc},.8)`, lw * 1.8);

  // depth-sorted world
  const items = [];
  for (const f of BFACES) {
    if (f.n[0] * (px - f.c[0]) + f.n[1] * (py - f.c[1]) + f.n[2] * (pz - f.c[2]) <= 0) continue;
    const tc = T(f.c[0], f.c[1], f.c[2]);
    if (tc[2] < -4) continue;
    items.push({ z: tc[2] - (f.top ? 0.01 : 0), draw: () => {
      const pts = f.v.map((v) => T(v[0], v[1], v[2]));
      const sc = poly(pts, rgb(f.col, f.l, tc[2]), f.top ? "rgba(255,255,255,.08)" : f.mat === "crate" ? "rgba(40,24,10,.55)" : "rgba(0,0,0,.18)");
      if (sc && f.mat === "crate" && !f.top && sc.length === 4) {
        ctx.beginPath(); ctx.moveTo(sc[0][0], sc[0][1]); ctx.lineTo(sc[2][0], sc[2][1]); ctx.moveTo(sc[1][0], sc[1][1]); ctx.lineTo(sc[3][0], sc[3][1]);
        ctx.strokeStyle = "rgba(60,36,14,.55)"; ctx.lineWidth = lw * 1.4; ctx.stroke();
      }
    } });
  }
  for (const c of CRYSTALS) {
    const cc = T(c.x, 1.1, c.z);
    if (cc[2] < NEAR) continue;
    items.push({ z: cc[2], draw: () => {
      const s = P(cc), r = (2.2 * focal) / cc[2], k = 0.8 + 0.2 * Math.sin(S.t * 2 + c.x);
      const gr = ctx.createRadialGradient(s[0], s[1], 0, s[0], s[1], r);
      gr.addColorStop(0, `rgba(${c.c},${(0.55 * k).toFixed(2)})`); gr.addColorStop(1, `rgba(${c.c},0)`);
      ctx.fillStyle = gr; ctx.beginPath(); ctx.arc(s[0], s[1], r, 0, 6.283); ctx.fill();
      const hw = (0.22 * focal) / cc[2], hh = (0.7 * focal) / cc[2];
      ctx.fillStyle = `rgb(${c.c.map((v) => Math.min(255, v + 40))})`;
      ctx.beginPath(); ctx.moveTo(s[0], s[1] - hh); ctx.lineTo(s[0] + hw, s[1]); ctx.lineTo(s[0], s[1] + hh * 0.7); ctx.lineTo(s[0] - hw, s[1]); ctx.closePath(); ctx.fill();
    } });
  }
  {
    const a = T(0, 0, 0), b = T(0, 10, 0), mid = T(0, 3, 0);
    if (a[2] > NEAR && b[2] > NEAR) items.push({ z: mid[2], draw: () => {
      const sa = P(a), sb = P(b), w = Math.min((1.1 * focal) / mid[2], W * 0.035), near = Math.min(1, mid[2] / 12);
      const gr = ctx.createLinearGradient(sa[0], sa[1], sb[0], sb[1]);
      gr.addColorStop(0, `rgba(${oc},${(0.45 * pulse * near).toFixed(2)})`); gr.addColorStop(1, `rgba(${oc},0)`);
      ctx.strokeStyle = gr; ctx.lineWidth = w; ctx.lineCap = "round";
      ctx.beginPath(); ctx.moveTo(sa[0], sa[1]); ctx.lineTo(sb[0], sb[1]); ctx.stroke(); ctx.lineCap = "butt";
    } });
  }
  for (const p of S.players) {
    if (!p.alive || p.id === cam.exclude) continue;
    const c0 = T(p.x, 0, p.z);
    if (c0[2] < 0.4) continue;
    items.push({ z: c0[2], draw: () => {
      const w = (0.78 * focal) / c0[2], s0 = P(c0);
      ctx.fillStyle = "rgba(0,0,0,.4)"; ctx.beginPath(); ctx.ellipse(s0[0], s0[1], w * 0.7, w * 0.2, 0, 0, 6.283); ctx.fill();
      const a = T(p.x, 0.42, p.z), b = T(p.x, 1.42, p.z);
      if (a[2] < NEAR || b[2] < NEAR) return;
      const sa = P(a), sb = P(b);
      ctx.lineCap = "round"; ctx.lineWidth = w;
      ctx.strokeStyle = p.hitFlash > 0 ? "#ffffff" : rgb(TEAMS[p.team].color, 0.95, c0[2]);
      ctx.beginPath(); ctx.moveTo(sa[0], sa[1]); ctx.lineTo(sb[0], sb[1] + 0.001); ctx.stroke();
      const belt = P(T(p.x, 0.92, p.z));
      ctx.lineWidth = w * 0.5; ctx.strokeStyle = rgb([24, 30, 37], 1, c0[2]);
      ctx.beginPath(); ctx.moveTo(belt[0] - 0.01, belt[1]); ctx.lineTo(belt[0], belt[1]); ctx.stroke();
      ctx.lineCap = "butt";
      const g0 = T(p.x + Math.sin(p.h) * 0.25, 1.15, p.z + Math.cos(p.h) * 0.25), g1 = T(p.x + Math.sin(p.h) * 0.95, 1.2, p.z + Math.cos(p.h) * 0.95);
      line(g0, g1, "#0d1115", Math.max(1.5, w * 0.16));
      const v = T(p.x + Math.sin(p.h) * 0.32, 1.52, p.z + Math.cos(p.h) * 0.32);
      if (v[2] > NEAR) { const sv = P(v); ctx.fillStyle = "#0a0e12"; ctx.beginPath(); ctx.ellipse(sv[0], sv[1], w * 0.24, w * 0.12, 0, 0, 6.283); ctx.fill(); }
      if (p.fireFlash > 0 && g1[2] > NEAR) { const sm = P(g1); ctx.fillStyle = "rgba(255,230,150,.95)"; ctx.beginPath(); ctx.arc(sm[0], sm[1], Math.max(2, w * 0.28), 0, 6.283); ctx.fill(); }
    } });
  }
  for (const s of S.shots) {
    const a = T(s.x, s.y, s.z), b = T(s.x - s.vx * 0.035, s.y, s.z - s.vz * 0.035);
    if (a[2] < NEAR && b[2] < NEAR) continue;
    const c = TEAMS[s.team].color;
    items.push({ z: Math.max(a[2], NEAR), draw: () => line(a, b, `rgb(${(c[0] + 255) >> 1},${(c[1] + 255) >> 1},${(c[2] + 255) >> 1})`, Math.min(W / 220, Math.max(1.5, (0.09 * focal) / Math.max(a[2], 1)))) });
  }
  for (const e of S.effects) {
    const c = T(e.x, e.y, e.z);
    if (c[2] < NEAR) continue;
    items.push({ z: c[2], draw: () => {
      const k = e.t / e.life, s = P(c), r = ((e.big ? 1.9 : 0.35) * (0.3 + k) * focal) / c[2];
      ctx.strokeStyle = `rgba(${e.c},${(1 - k).toFixed(2)})`; ctx.lineWidth = Math.max(1, r * 0.15);
      ctx.beginPath(); ctx.arc(s[0], s[1], r, 0, 6.283); ctx.stroke();
      if (e.big) { ctx.fillStyle = `rgba(${e.c},${(0.35 * (1 - k)).toFixed(2)})`; ctx.beginPath(); ctx.arc(s[0], s[1], r * 0.6, 0, 6.283); ctx.fill(); }
    } });
  }
  items.sort((a, b) => b.z - a.z);
  for (const it of items) it.draw();

  if (cam.pov) { const p = S.players.find((q) => q.id === cam.pov); if (p && p.alive) viewmodel(ctx, W, H, p, S.t); }
  const vg = ctx.createRadialGradient(W / 2, H / 2, H * 0.35, W / 2, H / 2, H * 0.95);
  vg.addColorStop(0, "rgba(0,0,0,0)"); vg.addColorStop(1, "rgba(0,0,0,.42)");
  ctx.fillStyle = vg; ctx.fillRect(0, 0, W, H);
}
function viewmodel(ctx, W, H, p, t) {
  const s = H / 720, bob = Math.sin(t * 9) * 5 * s, kick = p.fireFlash > 0 ? 10 * s : 0;
  ctx.save(); ctx.translate(W * 0.66 + kick * 0.5, H + bob + kick); ctx.scale(s, s);
  const Q = (pts) => { ctx.beginPath(); pts.forEach(([x, y], i) => (i ? ctx.lineTo(x, y) : ctx.moveTo(x, y))); ctx.closePath(); };
  ctx.strokeStyle = "rgba(255,255,255,.16)"; ctx.lineWidth = 2;
  ctx.fillStyle = "#2c343d"; Q([[40, 10], [20, -110], [70, -175], [190, -160], [250, 10]]); ctx.fill(); ctx.stroke();
  ctx.fillStyle = "#3a444f"; Q([[52, -150], [74, -140], [-14, -262], [-36, -272]]); ctx.fill(); ctx.stroke();
  ctx.fillStyle = "#1b2128"; Q([[60, -175], [140, -185], [150, -205], [70, -198]]); ctx.fill(); ctx.stroke();
  ctx.strokeStyle = `rgb(${TEAMS[p.team].color})`; ctx.lineWidth = 6;
  ctx.beginPath(); ctx.moveTo(90, -150); ctx.lineTo(200, -132); ctx.stroke();
  ctx.fillStyle = "#c79a7a"; Q([[150, 10], [140, -60], [200, -80], [240, 10]]); ctx.fill();
  if (p.fireFlash > 0) {
    const g = ctx.createRadialGradient(-30, -270, 0, -30, -270, 70);
    g.addColorStop(0, "rgba(255,240,180,1)"); g.addColorStop(0.4, "rgba(255,190,90,.7)"); g.addColorStop(1, "rgba(255,150,60,0)");
    ctx.fillStyle = g; ctx.beginPath(); ctx.arc(-30, -270, 70, 0, 6.283); ctx.fill();
  }
  ctx.restore();
  ctx.strokeStyle = "rgba(255,255,255,.75)"; ctx.lineWidth = Math.max(1.5, 2 * s);
  const cx = W / 2, cy = H / 2, r = 7 * s, g2 = 4 * s;
  ctx.beginPath(); ctx.moveTo(cx - r - g2, cy); ctx.lineTo(cx - g2, cy); ctx.moveTo(cx + g2, cy); ctx.lineTo(cx + r + g2, cy);
  ctx.moveTo(cx, cy - r - g2); ctx.lineTo(cx, cy - g2); ctx.moveTo(cx, cy + g2); ctx.lineTo(cx, cy + r + g2); ctx.stroke();
}


// ======================= GAME → BRIDGE (same JSON as unity/TelemetryBridge.cs) =======================
let ws = null, wsUp = false, seqN = 0, activeCam = "cam4";
function connectGame() {
  try { ws = new WebSocket(`${CONFIG.bridge}/game`); } catch { setTimeout(connectGame, 2000); return; }
  ws.onopen = () => { wsUp = true; note("Connected to the bridge"); paint(); };
  ws.onclose = () => { wsUp = false; paint(); setTimeout(connectGame, 2000); };
  ws.onmessage = (e) => { let m; try { m = JSON.parse(e.data); } catch { return; } if (m.type === "cmd") onCommand(m); };
}
const send = (o) => { if (ws && ws.readyState === 1) ws.send(JSON.stringify(o)); };
const EVENT = { kill: "kill", capture: "capture", contest: "contest", end: "match_end", start: "match_start" };
function sendEvent(type, data) {
  const d = type === "end" ? { winner: data.team, score: data.s } : data;
  send({ type: "event", seq: ++seqN, t: Date.now(), name: EVENT[type] || type, data: d });
  note(`event → ${EVENT[type] || type} ${JSON.stringify(d)}`);
}
function telemetry() {
  return {
    type: "state", seq: ++seqN, t: Date.now(), frame: sim.frame,
    match: { status: sim.status === "LIVE" ? "live" : "ended", timeLeft: Math.max(0, Math.ceil(sim.left)) },
    teams: [
      { id: "V", name: "Vanta", score: score.V, core: Math.round(zone.V) },
      { id: "E", name: "Ember", score: score.E, core: Math.round(zone.E) },
    ],
    core: { contested: zone.contested },
    focus: focusId, activeCam,
    players: players.map((p) => ({ id: p.id, name: p.name, team: p.team, hp: Math.round(p.hp), alive: p.alive, kills: p.kills, deaths: p.deaths,
      pos: [+p.x.toFixed(2), 1.6, +p.z.toFixed(2)], yaw: +p.h.toFixed(3), engaged: p.engaged })),
  };
}
function onCommand(m) {
  if (m.cmd === "setFocus" && byId(m.playerId)) { focusId = m.playerId; note(`cmd ← setFocus ${m.playerId} (${nameOf(m.playerId)})`); }
  else if (m.cmd === "setActiveCamera") { activeCam = String(m.camId); note(`cmd ← setActiveCamera ${activeCam}`); }
  paint();
}

// ======================= VIDEO → MEDIAMTX (WHIP) =======================
class WhipPublisher {
  constructor(canvas, url, onChange) { this.canvas = canvas; this.url = url; this.onChange = onChange; this.status = "off"; this.closed = false; this.start(); }
  set(s) { if (this.status !== s) { this.status = s; this.onChange(); } }
  async start() {
    if (this.closed) return;
    this.set("connecting");
    this.stream = this.stream || this.canvas.captureStream(30);
    const pc = (this.pc = new RTCPeerConnection());
    for (const t of this.stream.getVideoTracks()) pc.addTransceiver(t, { direction: "sendonly", streams: [this.stream], sendEncodings: [{ maxBitrate: 3000000 }] });
    pc.onconnectionstatechange = () => {
      if (this.pc !== pc) return;
      if (pc.connectionState === "connected") this.set("live");
      if (["failed", "disconnected", "closed"].includes(pc.connectionState)) this.retry();
    };
    try {
      await pc.setLocalDescription(await pc.createOffer());
      await new Promise((r) => {
        if (pc.iceGatheringState === "complete") return r();
        pc.addEventListener("icegatheringstatechange", () => pc.iceGatheringState === "complete" && r());
        setTimeout(r, 1200);
      });
      const res = await fetch(this.url, { method: "POST", headers: { "Content-Type": "application/sdp" }, body: pc.localDescription.sdp });
      if (!res.ok) throw new Error("WHIP " + res.status);
      await pc.setRemoteDescription({ type: "answer", sdp: await res.text() });
    } catch { this.retry(); }
  }
  retry() {
    if (this.closed) return;
    const old = this.pc; this.pc = null; old && old.close();
    this.set("offline");
    clearTimeout(this.rt); this.rt = setTimeout(() => this.start(), 3000);
  }
  stop() { this.closed = true; clearTimeout(this.rt); this.pc && this.pc.close(); this.pc = null; this.set("off"); }
}

// ======================= PAGE =======================
const VW = 960, VH = 540;
const views = CONFIG.cams.map((c, i) => {
  const canvas = $("#c" + i); canvas.width = VW; canvas.height = VH;
  return { cam: c, canvas, ctx: canvas.getContext("2d"), st: $("#s" + i), pub: null };
});
let publishing = !new URLSearchParams(location.search).has("nopublish");
function startPublishing() { views.forEach((v) => { v.pub = new WhipPublisher(v.canvas, `${CONFIG.media}/${v.cam.id}/whip`, paint); }); }
function stopPublishing() { views.forEach((v) => { v.pub && v.pub.stop(); v.pub = null; }); }
$("#pub").addEventListener("click", () => { publishing = !publishing; publishing ? startPublishing() : stopPublishing(); paint(); });
let paused = false;
$("#pause").addEventListener("click", () => { paused = !paused; paint(); });
$("#mediaUrl").textContent = CONFIG.media;
$("#bridgeUrl").textContent = CONFIG.bridge + "/game";

function note(text) {
  const li = document.createElement("li");
  li.textContent = `${new Date().toTimeString().slice(0, 8)}  ${text}`;
  $("#log").prepend(li);
  while ($("#log").children.length > 40) $("#log").lastChild.remove();
}
function paint() {
  $("#dBridge").className = "dot" + (wsUp ? " on" : "");
  const live = views.filter((v) => v.pub && v.pub.status === "live").length;
  $("#nPub").textContent = publishing ? `${live}/4` : "off";
  $("#dPub").className = "dot" + (live === 4 ? " on" : live ? " warn" : "");
  $("#pub").textContent = publishing ? "Stop publishing video" : "Publish video";
  $("#pause").textContent = paused ? "Resume match" : "Pause match";
  views.forEach((v) => {
    const s = v.pub ? v.pub.status : "off";
    v.st.textContent = s === "live" ? "PUBLISHING" : s === "connecting" ? "CONNECTING" : s === "offline" ? "MEDIAMTX NOT REACHABLE" : "NOT PUBLISHING";
    v.st.className = "st " + s;
    v.canvas.parentElement.classList.toggle("on", v.cam.id === activeCam);
  });
  $("#focus").textContent = nameOf(focusId);
}

// ======================= MAIN LOOP =======================
resetMatch();
connectGame();
if (publishing) startPublishing();
paint();
let last = performance.now(), lastRender = 0, telAcc = 0, uiAcc = 0;
function frame(now) {
  const dt = Math.min(0.05, (now - last) / 1000); last = now;
  if (!paused) { step(dt); sim.frame++; }
  const cams = CAMS.map((_, i) => camera(i, paused ? 0 : dt));
  if (now - lastRender > 32) {        // ~30 fps video
    lastRender = now;
    const S = snapshot(cams);
    views.forEach((v, i) => render(v.ctx, VW, VH, cams[i], S));
  }
  telAcc += dt;
  if (telAcc >= 0.05) { telAcc = 0; send(telemetry()); }   // 20 Hz telemetry
  uiAcc += dt;
  if (uiAcc > 0.25) { uiAcc = 0; $("#clock").textContent = `${score.V} – ${score.E}   ${Math.floor(Math.max(0, sim.left) / 60)}:${String(Math.ceil(Math.max(0, sim.left)) % 60).padStart(2, "0")}`; }
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
})();
