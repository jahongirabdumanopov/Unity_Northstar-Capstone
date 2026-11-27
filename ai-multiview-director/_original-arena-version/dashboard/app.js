// AI MultiView Director — dashboard logic
// Video:     4 WHEP players (one per game camera) from MediaMTX. The program monitor reuses the live camera's stream.
// Telemetry: WebSocket from the bridge. Held back by the measured video delay so overlays match the picture.
// Director:  AI picks shots from game events; every cut is sent to the bridge (viewers follow it) and to the game.
// Captions:  built by the bridge; this page shows them, sends commentator lines and the languages it wants.
(() => {
"use strict";
const { CONFIG, LANGS, teamColor, WhepPlayer, connectBridge, drawPreview, fitCanvas, captionFor, speakText, fmtClock, esc, langOptions } = window.MV;
const $ = (s) => document.querySelector(s);
const CAMS = CONFIG.cams;
const QUICK = [
  "What a fight inside the cave!",
  "The AI director just switched cameras for us.",
  "Who do you think wins this round, chat?",
  "Thanks for watching, don't forget to follow!",
];

// ======================= state =======================
const ui = { latAuto: true, latManual: 300, sync: true, measured: null, bitrate: 0 };
let state = null;        // telemetry currently shown (held to match the video)
let lastRaw = null;      // newest telemetry received
let focusId = null, focusSetAt = 0, gameUp = false;
const held = [];         // messages waiting for their video frame: {due, msg}
let stateCount = 0, hz = 0, rtt = null;
const hold = () => (!ui.sync ? 0 : ui.latAuto && ui.measured != null ? ui.measured : ui.latManual);

// ======================= event log =======================
const logEl = $("#log");
const clockNow = () => new Date().toTimeString().slice(0, 8);
function log(html, kind) {
  const li = document.createElement("li");
  li.innerHTML = `<time>${clockNow()}</time><span class="${kind || ""}">${html}</span>`;
  logEl.prepend(li);
  while (logEl.children.length > 80) logEl.lastChild.remove();
}
const playerOf = (id) => (lastRaw?.players || []).find((p) => p.id === id);
const nameOf = (id) => (playerOf(id) || {}).name || id;
const teamOf = (id) => (lastRaw?.teams || []).find((t) => t.id === id);
const nm = (id) => { const p = playerOf(id); return p ? `<b style="color:${teamColor(lastRaw, p.team)}">${esc(p.name)}</b>` : esc(id); };
const tmn = (id) => { const t = teamOf(id); return `<b style="color:${teamColor(lastRaw, id)}">${esc(t ? t.name : id)}</b>`; };

// ======================= bridge =======================
const bridge = connectBridge("dashboard", onMessage, (ok) => {
  $("#dBridge").className = "dot" + (ok ? " on" : "");
  if (ok) { sendLangs(); sendProgram(); log("Connected to the bridge", "sys"); }
  else { setGame(false); log("Bridge offline, reconnecting…", "sys"); }
});
function setGame(up) {
  if (up === gameUp) return;
  gameUp = up;
  $("#dGame").className = "dot" + (up ? " on" : "");
}
function onMessage(m) {
  const now = performance.now();
  switch (m.type) {
    case "hello": setGame(m.game === "connected"); setEngine(m.translation); break;
    case "status": setGame(m.game === "connected"); log(m.game === "connected" ? "Game connected" : "Game disconnected", "sys"); break;
    case "state": lastRaw = m; stateCount++; setGame(true); held.push({ due: now + hold(), msg: m }); break;
    case "event": held.push({ due: now + hold(), msg: m }); break;
    case "caption": onCaption(m); break;
    case "audience": renderAudience(m); break;
    case "pong": rtt = Math.round(now - m.id); break;
  }
}
function apply(m) {
  if (m.type === "state") {
    state = m;
    if (m.focus && m.focus !== focusId && performance.now() - focusSetAt > 2000) focusId = m.focus;
  } else if (m.type === "event") handleEvent(m);
  else if (m.type === "_showcap") { const c = caps.get(m.id); if (c) showCaption(c); }
}
setInterval(() => bridge.send({ type: "ping", id: performance.now() }), 2000);
setInterval(() => { hz = stateCount; stateCount = 0; }, 1000);

// ======================= video =======================
const mv = $("#multiview");
const tiles = CAMS.map((c, i) => {
  const b = document.createElement("button");
  b.type = "button"; b.className = "tile novideo";
  b.setAttribute("aria-label", `Cut to camera ${i + 1}, ${c.name}`);
  b.innerHTML = `<span class="scr"><video muted autoplay playsinline></video><canvas></canvas><span class="sig">CONNECTING</span></span>
    <span class="meta"><kbd>${i + 1}</kbd><span class="nm">${c.name}</span><span class="tally"></span></span>`;
  b.addEventListener("click", () => manualCut(i));
  mv.appendChild(b);
  return { el: b, video: b.querySelector("video"), canvas: b.querySelector("canvas"), sig: b.querySelector(".sig") };
});
const pgmVideo = $("#pgmVideo"), pgmCanvas = $("#pgmCanvas");
const players = CAMS.map((c, i) => new WhepPlayer(`${CONFIG.media}/${c.id}/whep`, () => onVideo(i)));
function onVideo(i) {
  const p = players[i], t = tiles[i], live = p.status === "live" && p.stream;
  if (live && t.video.srcObject !== p.stream) { t.video.srcObject = p.stream; t.video.play().catch(() => {}); }
  if (!live) t.video.srcObject = null;
  t.el.classList.toggle("novideo", !live);
  t.sig.classList.toggle("live", !!live);
  t.sig.textContent = live ? "LIVE" : p.status === "connecting" ? "CONNECTING" : "NO VIDEO";
  if (p.status === "live") log(`${CAMS[i].name} video connected`, "sys");
  if (i === director.live) attachProgram();
  const n = players.filter((q) => q.status === "live").length;
  $("#nVideo").textContent = `${n}/${CAMS.length}`;
  $("#dVideo").className = "dot" + (n === CAMS.length ? " on" : n ? " warn" : "");
}
function attachProgram() {
  const p = players[director.live], live = p.status === "live" && p.stream ? p.stream : null;
  if (pgmVideo.srcObject !== live) { pgmVideo.srcObject = live; if (live) pgmVideo.play().catch(() => {}); }
  $("#program").classList.toggle("novideo", !live);
}
setInterval(async () => {
  let kbps = 0;
  for (const p of players) { const s = await p.poll(); kbps += s.kbps; }
  ui.bitrate = kbps;
  const prog = players[director.live].stats.latency;
  const any = players.map((p) => p.stats.latency).filter((x) => x != null);
  ui.measured = prog != null ? prog : any.length ? Math.round(any.reduce((a, b) => a + b, 0) / any.length) : null;
  tiles.forEach((t, i) => { const s = players[i].stats; if (players[i].status === "live") t.sig.textContent = s.latency != null ? `LIVE · ${s.latency} ms` : "LIVE"; });
}, 1000);

// ======================= AI director =======================
const director = {
  auto: true, live: 3, lastCut: -1e9, reason: "Establishing shot", pending: null,
  onEvent(e) { if (!this.pending || e.pri >= this.pending.pri) this.pending = e; },
  cut(i, reason, src) {
    const changed = this.live !== i;
    this.live = i; this.lastCut = performance.now() / 1000; this.reason = reason;
    if (changed || src === "manual") log(`${src === "ai" ? "AI cut" : "Manual cut"} → Cam ${i + 1} ${CAMS[i].name}`, src);
    renderTally(); attachProgram(); sendProgram();
    bridge.send({ type: "cmd", cmd: "setActiveCamera", camId: CAMS[i].id });
  },
  tick() {
    if (!this.auto || !state || (state.match && state.match.status !== "live")) { this.pending = null; return; }
    const since = performance.now() / 1000 - this.lastCut;
    const ps = state.players || [];
    if (this.pending && since > 1.2) {
      const e = this.pending; this.pending = null;
      if (e.type === "kill" && e.killer) { setFocus(e.killer); this.cut(1, `Elimination: ${nameOf(e.killer)} on ${nameOf(e.victim)}`, "ai"); return; }
      if (e.type === "capture") { this.cut(0, `${(teamOf(e.team) || {}).name || "A team"} captured the Core`, "ai"); return; }
      if (e.type === "contest" && this.live !== 0) { this.cut(0, "The Core is contested", "ai"); return; }
    }
    if (since > 7) {
      const duel = ps.filter((p) => p.alive !== false && p.engaged).sort(() => Math.random() - 0.5)[0];
      if (duel && this.live !== 2) { setFocus(duel.id); this.cut(2, `Duel: ${duel.name} vs ${nameOf(duel.engaged)}`, "ai"); }
      else if (this.live !== 3) this.cut(3, "Establishing shot", "ai");
      else { const p = ps.filter((q) => q.alive !== false).sort(() => Math.random() - 0.5)[0]; if (p) { setFocus(p.id); this.cut(1, `Following ${p.name}`, "ai"); } }
    }
  },
};
function setFocus(id) {
  if (!id) return;
  focusId = id; focusSetAt = performance.now();
  bridge.send({ type: "cmd", cmd: "setFocus", playerId: id });
}
function sendProgram() {
  bridge.send({ type: "program", camId: CAMS[director.live].id, camIndex: director.live, reason: director.reason, by: director.auto ? "ai" : "manual" });
}
function handleEvent(ev) {
  const d = ev.data || {};
  switch (ev.name) {
    case "kill": {
      const multi = d.streak >= 3 ? "Triple" : d.streak === 2 ? "Double" : "";
      log(`${nm(d.killer)} eliminated ${nm(d.victim)}${multi ? ` · <b>${multi}</b>` : ""}`);
      director.onEvent({ type: "kill", killer: d.killer, victim: d.victim, pri: 2 }); break;
    }
    case "capture": log(`${tmn(d.team)} captured the Core`); director.onEvent({ type: "capture", team: d.team, pri: 3 }); break;
    case "contest": log("The Core is contested", "sys"); director.onEvent({ type: "contest", pri: 1 }); break;
    case "match_end": log(d.winner ? `${tmn(d.winner)} win ${esc(d.score || "")}` : `Draw ${esc(d.score || "")}`); director.cut(3, "Match over", "ai"); break;
    case "match_start": log("New match started", "sys"); break;
    default: log(esc(ev.name), "sys");
  }
}
function manualCut(i) { if (director.auto) setAuto(false); director.cut(i, "Picked by the operator", "manual"); }
function setAuto(on) {
  director.auto = on;
  $("#aiSwitch").setAttribute("aria-checked", String(on));
  $("#aiState").textContent = on ? "Auto" : "Manual";
  $("#reason").classList.toggle("off", !on);
  log(on ? "AI director on" : "AI director off · manual control", "sys");
  if (on) director.lastCut = performance.now() / 1000 - 6;
  renderTally();
}
$("#aiSwitch").addEventListener("click", () => setAuto(!director.auto));
function renderTally() {
  tiles.forEach((t, i) => t.el.classList.toggle("live", i === director.live));
  const tracked = (director.live === 1 || director.live === 2) && focusId ? " · " + nameOf(focusId) : "";
  $("#pgmLabel").textContent = `Cam ${director.live + 1} · ${CAMS[director.live].name}${tracked}`;
  $("#reasonTxt").textContent = director.reason;
  const why = $("#pgmWhy");
  why.textContent = (director.auto ? "AI · " : "Manual · ") + director.reason;
  why.classList.toggle("manual", !director.auto);
}

// ======================= panels =======================
const plEl = $("#players"), plRows = new Map();
let rowKey = "";
function buildPlayers(s) {
  plEl.innerHTML = ""; plRows.clear();
  const teamIdx = (t) => { const i = (s.teams || []).findIndex((x) => x.id === t); return i < 0 ? 99 : i; };
  const order = [...(s.players || [])].sort((a, b) => teamIdx(a.team) - teamIdx(b.team));
  for (const p of order) {
    const b = document.createElement("button");
    b.type = "button"; b.className = "pl";
    const c = teamColor(s, p.team);
    b.innerHTML = `<span class="nm"><i style="background:${c}"></i>${esc(p.name)}</span><span class="kd"></span><span class="hp"><div style="background:${c}"></div></span>`;
    b.addEventListener("click", () => { setFocus(p.id); log(`Tracking ${nm(p.id)} on Follow and POV`, "sys"); renderTally(); });
    plEl.appendChild(b);
    plRows.set(p.id, { el: b, kd: b.querySelector(".kd"), hp: b.querySelector(".hp > div") });
  }
}
function updatePanels() {
  const s = ui.sync ? state : lastRaw;
  if (s) {
    const key = (s.players || []).map((p) => p.id + p.name).join("|");
    if (key !== rowKey) { buildPlayers(s); rowKey = key; }
    for (const p of s.players || []) {
      const r = plRows.get(p.id); if (!r) continue;
      const alive = p.alive !== false;
      r.el.classList.toggle("focus", p.id === focusId);
      r.el.classList.toggle("dead", !alive);
      r.kd.textContent = `${p.kills ?? 0}/${p.deaths ?? 0}  ${alive ? String(Math.round(p.hp)).padStart(3) + " hp" : "respawn"}`;
      r.hp.style.width = Math.max(0, Math.min(100, p.hp)) + "%";
    }
    const [A, B] = s.teams || [];
    if (A) { $("#tnA").textContent = A.name; $("#thA").textContent = A.name; $("#scA").textContent = A.score ?? 0; $("#coreA").style.width = (A.core || 0) / 2 + "%"; $("#coreATxt").textContent = `${A.name} ${Math.round(A.core || 0)}%`; }
    if (B) { $("#tnB").textContent = B.name; $("#thB").textContent = B.name; $("#scB").textContent = B.score ?? 0; $("#coreB").style.width = (B.core || 0) / 2 + "%"; $("#coreBTxt").textContent = `${Math.round(B.core || 0)}% ${B.name}`; }
    const contested = s.core && s.core.contested;
    $("#coreState").textContent = contested ? "Contested" : A && (A.core || 0) > (B?.core || 0) ? `${A.name} capturing` : B && (B.core || 0) > (A?.core || 0) ? `${B.name} capturing` : "Neutral";
    $("#clk").textContent = fmtClock(s.match?.timeLeft);
    const live = !s.match || s.match.status === "live";
    $("#matchChip").className = "chip " + (gameUp ? (live ? "live" : "ended") : "");
    $("#matchChip").textContent = !gameUp ? "Game offline" : live ? "● Live" : "Match over";
    $("#mFrame").textContent = s.frame != null ? Number(s.frame).toLocaleString() : "—";
    $("#focusLbl").textContent = focusId ? "tracking " + nameOf(focusId) : "";
    if ($("details.payload").open) $("#payload").textContent = JSON.stringify(s, null, 2);
  }
  $("#mVid").textContent = ui.measured != null ? ui.measured + " ms" : "no video";
  $("#mHold").textContent = hold() + " ms";
  $("#mRtt").textContent = rtt != null ? rtt + " ms" : "—";
  $("#mHz").textContent = hz + " Hz";
  $("#mBit").textContent = (ui.bitrate / 1000).toFixed(1) + " Mb/s";
}

// ======================= pipeline controls =======================
$("#lat").addEventListener("input", (e) => { ui.latManual = +e.target.value; $("#latOut").textContent = ui.latManual + " ms"; });
$("#latAuto").addEventListener("click", (e) => { ui.latAuto = !ui.latAuto; e.currentTarget.setAttribute("aria-checked", String(ui.latAuto)); });
$("#syncSwitch").addEventListener("click", (e) => {
  ui.sync = !ui.sync; e.currentTarget.setAttribute("aria-checked", String(ui.sync));
  log(ui.sync ? "Telemetry synced to video" : "Telemetry sync off · events now arrive before the picture", "sys");
});
document.addEventListener("keydown", (e) => {
  const tag = e.target.tagName;
  if (tag === "INPUT" || tag === "SELECT" || tag === "TEXTAREA" || (e.target.closest && e.target.closest("summary"))) return;
  if (e.key >= "1" && e.key <= String(CAMS.length)) manualCut(+e.key - 1);
  else if (e.key === "a" || e.key === "A") setAuto(!director.auto);
});

// ======================= captions & translation =======================
const caps = new Map();
const tr = { subLang: "ko", on: true, orig: true, voice: false, current: null, clearAt: 0, list: [], visible: false };
const previews = [{ name: "Mina", color: "#c4a6ff", lang: "ja" }, { name: "Diego", color: "#8fd0ff", lang: "es" }, { name: "Wei", color: "#9fe8b8", lang: "zh" }];
const wanted = () => [...new Set([tr.subLang, ...previews.map((v) => v.lang)])];
function sendLangs() { bridge.send({ type: "langs", langs: wanted() }); }

function setEngine(t) {
  if (!t) return;
  $("#tr-engine").innerHTML = t.engine === "claude"
    ? `<b>Translating with Claude</b> (${esc(t.model)}). Any language works.`
    : `<b>Offline translation.</b> Korean, Japanese, Spanish, Chinese and English are built in. Add an API key to <code>bridge/.env</code> for other languages.`;
}
function onCaption(m) {
  const prev = caps.get(m.id);
  const cap = Object.assign(prev || {}, m);
  if (!prev) {
    caps.set(m.id, cap); tr.list.unshift(cap);
    if (tr.list.length > 60) caps.delete(tr.list.pop().id);
    log(`Caption (${cap.kind === "auto" ? "auto" : "commentator"}): ${esc(cap.text)}`, "cap");
    if (cap.kind === "auto") held.push({ due: performance.now() + hold(), msg: { type: "_showcap", id: m.id } });
    else showCaption(cap);
  } else if (tr.current === cap) {
    tr.clearAt = Math.max(tr.clearAt, performance.now() + 4000);
    renderTr();
    if (!(cap.pending || []).length) voiceOver(cap);
  } else renderTranscript();
  if (cap.kind === "commentator") commentatorStatus(cap);
}
function showCaption(cap) {
  tr.current = cap;
  tr.clearAt = performance.now() + (cap.kind === "commentator" ? 6500 : cap.pri >= 3 ? 5000 : 4000);
  renderTr();
  if (!(cap.pending || []).length) voiceOver(cap);
}
function commentatorStatus(cap) {
  const n = Object.keys(cap.translations || {}).length;
  setTrStatus((cap.pending || []).length ? "Translating…"
    : cap.error ? cap.error
    : cap.offline ? "Only the built-in languages could be translated. Add an API key to bridge/.env for the others."
    : cap.latencyMs ? `Translated into ${n} language${n === 1 ? "" : "s"} in ${cap.latencyMs} ms.` : "Built-in translation used.");
}
const setTrStatus = (t) => { $("#tr-status").textContent = t; };
function voiceOver(cap) {
  if (!tr.voice || !tr.on) return;
  const c = captionFor(cap, tr.subLang);
  if (c.kind === "ok") speakText(c.text, tr.subLang);
}
function renderCaption() {
  const cap = tr.current, vis = tr.on && !!cap && performance.now() < tr.clearAt;
  tr.visible = vis;
  $("#subs").classList.toggle("gone", !vis);
  const cc = $("#ccChip");
  cc.textContent = tr.on ? "CC · " + LANGS[tr.subLang].name : "CC off";
  cc.classList.toggle("off", !tr.on);
  if (!vis) return;
  const c = captionFor(cap, tr.subLang);
  $("#sub-s").textContent = c.text; $("#sub-s").className = "s" + (c.kind === "pending" ? " wait" : "");
  $("#sub-o").textContent = tr.orig && c.kind !== "fallback" && cap.source !== tr.subLang ? cap.text : "";
}
function renderViewers() {
  const cap = tr.current; if (!cap) return;
  previews.forEach((v, i) => {
    const c = captionFor(cap, v.lang);
    $("#vc-" + i).textContent = c.text;
    $("#vc-" + i).className = "vcap" + (c.kind === "ok" ? "" : " muted");
    $("#vm-" + i).textContent = c.kind === "ok" ? `${LANGS[v.lang].name} · ${cap.kind === "auto" ? "auto commentary" : cap.latencyMs ? cap.latencyMs + " ms" : "built-in"}`
      : c.kind === "fallback" ? "not translated, showing original" : "";
  });
}
function renderTranscript() {
  const langs = wanted();
  $("#ttbl").tHead.innerHTML = `<tr><th>Time</th><th>From</th><th>Original</th>${langs.map((l) => `<th>${LANGS[l].name}</th>`).join("")}<th>Latency</th></tr>`;
  const tb = $("#ttbl").tBodies[0]; tb.textContent = "";
  for (const cap of tr.list) {
    const row = document.createElement("tr");
    const cells = [[new Date(cap.t).toTimeString().slice(0, 8), "m"], [cap.kind === "auto" ? "Auto" : "Commentator", "k " + (cap.kind === "auto" ? "auto" : "streamer")], [cap.text, ""],
      ...langs.map((l) => { const c = captionFor(cap, l); return [c.kind === "ok" ? c.text : c.kind === "pending" ? "…" : "—", c.kind === "ok" ? "" : "m"]; }),
      [cap.kind === "auto" ? "instant" : cap.latencyMs ? cap.latencyMs + " ms" : (cap.pending || []).length ? "…" : "built-in", "m"]];
    for (const [txt, cls] of cells) { const td = document.createElement("td"); td.textContent = txt; if (cls) td.className = cls; row.append(td); }
    tb.append(row);
  }
  $("#t-count").textContent = tr.list.length + (tr.list.length === 1 ? " line" : " lines");
  $("#t-empty").hidden = tr.list.length > 0;
}
function renderPacket() {
  const c = tr.current; if (!c) return;
  const { type, id, kind, t, source, text, translations, pending, latencyMs } = c;
  $("#cap-pkt").textContent = JSON.stringify({ type, id, kind, t, source, text, translations, pending, latencyMs }, null, 2);
}
function renderTr() { renderCaption(); renderViewers(); renderTranscript(); renderPacket(); }
function renderAudience(m) {
  const parts = Object.entries(m.langs || {}).map(([l, n]) => `${(LANGS[l] || { name: l }).name} ${n}`);
  $("#audience").innerHTML = m.viewers ? `<b>${m.viewers}</b> viewer page${m.viewers === 1 ? "" : "s"} connected${parts.length ? " · " + esc(parts.join(", ")) : ""}` : "No viewer pages connected";
}

// translation controls
$("#sub-lang").innerHTML = langOptions(tr.subLang);
$("#sub-lang").addEventListener("change", (e) => { tr.subLang = e.target.value; sendLangs(); renderTr(); });
$("#vlist").innerHTML = previews.map((v, i) => `
  <div class="vcard">
    <div class="vhead"><span class="av" style="background:${v.color}">${v.name[0]}</span><span class="vname">${v.name} <small class="note">preview</small></span>
      <select id="vl-${i}" aria-label="${v.name}'s language">${langOptions(v.lang)}</select></div>
    <div class="vcap muted" id="vc-${i}">No captions yet</div>
    <div class="vmeta" id="vm-${i}"></div>
  </div>`).join("");
previews.forEach((v, i) => $("#vl-" + i).addEventListener("change", (e) => { v.lang = e.target.value; sendLangs(); renderTr(); }));
function bindSwitch(id, fn) {
  const el = $("#" + id);
  el.addEventListener("click", () => { const v = el.getAttribute("aria-checked") !== "true"; el.setAttribute("aria-checked", String(v)); fn(v); });
}
bindSwitch("sw-subs", (v) => { tr.on = v; renderCaption(); });
bindSwitch("sw-orig", (v) => { tr.orig = v; renderCaption(); });
bindSwitch("sw-voice", (v) => { tr.voice = v; if (!v) try { speechSynthesis.cancel(); } catch {} });
function say(text) {
  if (!text) return;
  if (!bridge.connected) { setTrStatus("The bridge is offline, so the line wasn't sent."); return; }
  bridge.send({ type: "say", text }); setTrStatus("Sent. Translating…");
}
for (const q of QUICK) {
  const b = document.createElement("button"); b.type = "button"; b.className = "qline"; b.textContent = q;
  b.addEventListener("click", () => say(q)); $("#qlines").append(b);
}
$("#say-form").addEventListener("submit", (e) => { e.preventDefault(); const t = $("#say").value.trim(); if (t) { say(t); $("#say").value = ""; } });

// microphone: browser speech recognition (Chrome / Edge; needs localhost or https)
const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
$("#micLang").innerHTML = langOptions("ko").replace(/ · Claude/g, "");
let rec = null, recOn = false;
if (!SR) $("#micSupport").textContent = "Typing only in this browser";
$("#micBtn").addEventListener("click", () => {
  if (!SR) { setTrStatus("This browser has no speech recognition. Use Chrome or Edge, or type instead."); return; }
  if (recOn) { recOn = false; rec && rec.stop(); return micUI(false); }
  rec = new SR();
  rec.lang = LANGS[$("#micLang").value].tts; rec.continuous = true; rec.interimResults = true;
  rec.onresult = (e) => {
    let interim = "";
    for (let i = e.resultIndex; i < e.results.length; i++) {
      const r = e.results[i];
      if (r.isFinal) say(r[0].transcript.trim()); else interim += r[0].transcript;
    }
    $("#interim").textContent = interim;
  };
  rec.onerror = (e) => {
    if (e.error === "not-allowed" || e.error === "service-not-allowed") { recOn = false; micUI(false); setTrStatus("Microphone access was blocked. Allow it in the browser's address bar, then try again."); }
  };
  rec.onend = () => { if (recOn) { try { rec.start(); } catch {} } };
  try { rec.start(); recOn = true; micUI(true); setTrStatus("Listening…"); } catch { setTrStatus("The microphone couldn't start. Open the dashboard on http://localhost or https."); }
});
$("#micLang").addEventListener("change", () => { if (recOn) { recOn = false; rec.stop(); micUI(false); setTrStatus("Speaking language changed. Start the microphone again."); } });
function micUI(on) { const b = $("#micBtn"); b.textContent = on ? "Stop microphone" : "Start microphone"; b.classList.toggle("rec", on); if (!on) $("#interim").textContent = ""; }

const vu = `${location.protocol.startsWith("http") ? location.protocol + "//" + location.host : "http://localhost:8080"}/viewer.html`;
$("#viewerUrl").textContent = vu + (/localhost|127\.0\.0\.1/.test(vu) ? "  (use this PC's network address for other devices)" : "");

// ======================= tabs =======================
function setTab(name) {
  document.body.dataset.tab = name;
  for (const b of document.querySelectorAll(".tabs [role=tab]")) b.setAttribute("aria-selected", String(b.dataset.tab === name));
  try { history.replaceState(null, "", location.search + "#" + name); } catch {}
}
document.querySelectorAll(".tabs [role=tab]").forEach((b) => b.addEventListener("click", () => setTab(b.dataset.tab)));
setTab(location.hash === "#translation" ? "translation" : "director");

// ======================= loops =======================
let lastTick = 0, lastPanel = 0;
setInterval(() => {   // runs even when the tab is in the background
  const now = performance.now();
  while (held.length && held[0].due <= now) apply(held.shift().msg);
  if (now - lastTick > 250) { lastTick = now; director.tick(); }
  if (now - lastPanel > 150) { lastPanel = now; updatePanels(); renderTally(); }
  if (tr.visible && now >= tr.clearAt) renderCaption();
}, 30);
let lastDraw = 0;
function draw(now) {
  if (now - lastDraw > 80) {
    lastDraw = now;
    const s = ui.sync ? state : lastRaw;
    if ($("#program").classList.contains("novideo")) {
      const dpr = fitCanvas(pgmCanvas);
      drawPreview(pgmCanvas.getContext("2d"), pgmCanvas.width, pgmCanvas.height, s, { dpr, focus: focusId, label: `NO VIDEO ON ${CAMS[director.live].id.toUpperCase()} · TELEMETRY PREVIEW` });
    }
    if (document.body.dataset.tab !== "translation") tiles.forEach((t) => {
      if (!t.el.classList.contains("novideo")) return;
      const dpr = fitCanvas(t.canvas);
      drawPreview(t.canvas.getContext("2d"), t.canvas.width, t.canvas.height, s, { dpr, focus: focusId });
    });
  }
  requestAnimationFrame(draw);
}
requestAnimationFrame(draw);
renderTally(); renderTr(); updatePanels();
log("Dashboard started", "sys");
})();
