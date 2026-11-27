// Shared by the dashboard (index.html) and the viewer page (viewer.html).
// Everything is exposed on window.MV so the pages need no build step.
(() => {
"use strict";
const qs = new URLSearchParams(location.search);
const host = location.hostname || "localhost";
const httpBase = location.protocol.startsWith("http") ? location.host : "localhost:8080";

// ---- configuration (override any of it with URL parameters, e.g. ?media=http://192.168.0.23:8889) ----
const CONFIG = {
  media: (qs.get("media") || `http://${host}:8889`).replace(/\/$/, ""),           // MediaMTX WebRTC port
  bridge: (qs.get("bridge") || `${location.protocol === "https:" ? "wss" : "ws"}://${httpBase}`).replace(/\/$/, ""),
  cams: [
    { id: "cam1", name: "Overhead" },
    { id: "cam2", name: "Follow" },
    { id: "cam3", name: "First person" },
    { id: "cam4", name: "Wide orbit" },
  ],
  arenaHalf: Number(qs.get("arena") || 20),     // half-size of the arena in game units (for the telemetry preview)
  encodeMs: 60,                                   // encoder + server time the browser can't measure (for latency estimate)
};

const LANGS = {
  ko: { name: "Korean", tts: "ko-KR" }, ja: { name: "Japanese", tts: "ja-JP" }, zh: { name: "Chinese", tts: "zh-CN" },
  es: { name: "Spanish", tts: "es-ES" }, en: { name: "English", tts: "en-US" }, fr: { name: "French", tts: "fr-FR" },
  de: { name: "German", tts: "de-DE" }, pt: { name: "Portuguese", tts: "pt-BR" }, it: { name: "Italian", tts: "it-IT" },
  vi: { name: "Vietnamese", tts: "vi-VN" }, th: { name: "Thai", tts: "th-TH" }, id: { name: "Indonesian", tts: "id-ID" },
  hi: { name: "Hindi", tts: "hi-IN" }, ar: { name: "Arabic", tts: "ar-SA" }, ru: { name: "Russian", tts: "ru-RU" }, tr: { name: "Turkish", tts: "tr-TR" },
};
const BUILTIN = ["en", "ko", "ja", "es", "zh"];
const TEAM_COLORS = { V: "#4cc3ff", E: "#ff7a59" };
const FALLBACK_COLORS = ["#4cc3ff", "#ff7a59", "#3ed598", "#f2c14e"];
function teamColor(state, teamId) {
  if (TEAM_COLORS[teamId]) return TEAM_COLORS[teamId];
  const i = (state?.teams || []).findIndex((t) => t.id === teamId);
  return FALLBACK_COLORS[(i < 0 ? 0 : i) % FALLBACK_COLORS.length];
}

// ---- WHEP player: plays one MediaMTX path over WebRTC, reconnects on its own ----
class WhepPlayer {
  constructor(url, onChange) {
    this.url = url; this.onChange = onChange || (() => {});
    this.stream = null; this.status = "connecting"; this.pc = null; this.closed = false;
    this.stats = { latency: null, fps: 0, kbps: 0, w: 0, h: 0 }; this._bytes = 0; this._t = 0;
    this.start();
  }
  set(status) { if (this.status !== status) { this.status = status; this.onChange(this); } }
  async start() {
    if (this.closed) return;
    this.set("connecting");
    const pc = (this.pc = new RTCPeerConnection());
    pc.addTransceiver("video", { direction: "recvonly" });
    pc.addTransceiver("audio", { direction: "recvonly" });
    pc.ontrack = (e) => { if (!this.stream) this.stream = e.streams[0] || new MediaStream([e.track]); this.set("live"); };
    pc.onconnectionstatechange = () => { if (this.pc === pc && ["failed", "disconnected", "closed"].includes(pc.connectionState)) this.retry(); };
    try {
      await pc.setLocalDescription(await pc.createOffer());
      await new Promise((r) => {
        if (pc.iceGatheringState === "complete") return r();
        pc.addEventListener("icegatheringstatechange", () => pc.iceGatheringState === "complete" && r());
        setTimeout(r, 1200);
      });
      const res = await fetch(this.url, { method: "POST", headers: { "Content-Type": "application/sdp" }, body: pc.localDescription.sdp });
      if (!res.ok) throw new Error("WHEP " + res.status);
      await pc.setRemoteDescription({ type: "answer", sdp: await res.text() });
    } catch { this.retry(); }
  }
  retry() {
    if (this.closed) return;
    const old = this.pc; this.pc = null; old?.close();
    this.stream = null; this.set("offline");
    clearTimeout(this._rt); this._rt = setTimeout(() => this.start(), 3000);
  }
  close() { this.closed = true; clearTimeout(this._rt); this.pc?.close(); this.pc = null; this.stream = null; }
  async poll() {
    if (!this.pc || this.status !== "live") { this.stats = { latency: null, fps: 0, kbps: 0, w: 0, h: 0 }; return this.stats; }
    let jb = null, rtt = 0, fps = 0, w = 0, h = 0, bytes = 0;
    (await this.pc.getStats()).forEach((s) => {
      if (s.type === "inbound-rtp" && s.kind === "video") {
        if (s.jitterBufferEmittedCount) jb = (s.jitterBufferDelay / s.jitterBufferEmittedCount) * 1000;
        fps = s.framesPerSecond || 0; w = s.frameWidth || 0; h = s.frameHeight || 0; bytes = s.bytesReceived || 0;
      }
      if (s.type === "candidate-pair" && s.state === "succeeded" && s.currentRoundTripTime) rtt = s.currentRoundTripTime * 1000;
    });
    const now = performance.now();
    const kbps = this._t ? ((bytes - this._bytes) * 8) / (now - this._t) : 0;
    this._bytes = bytes; this._t = now;
    this.stats = { latency: jb == null ? null : Math.round(jb + rtt / 2 + CONFIG.encodeMs), fps, kbps: Math.max(0, kbps), w, h };
    return this.stats;
  }
}

// ---- bridge connection with automatic reconnect ----
function connectBridge(role, onMessage, onConnection) {
  let ws = null;
  const api = {
    connected: false,
    send(obj) { if (ws && ws.readyState === 1) ws.send(JSON.stringify(obj)); },
  };
  const open = () => {
    try { ws = new WebSocket(`${CONFIG.bridge}/${role}`); } catch { setTimeout(open, 2000); return; }
    ws.onopen = () => { api.connected = true; onConnection && onConnection(true); };
    ws.onclose = () => { api.connected = false; onConnection && onConnection(false); setTimeout(open, 2000); };
    ws.onmessage = (e) => { let m; try { m = JSON.parse(e.data); } catch { return; } onMessage(m); };
  };
  open();
  return api;
}

// ---- telemetry preview: a top-down map drawn from telemetry, shown when a camera has no video ----
function drawPreview(ctx, W, H, state, opts = {}) {
  const half = CONFIG.arenaHalf, dpr = opts.dpr || 1;
  ctx.fillStyle = "#0c1116"; ctx.fillRect(0, 0, W, H);
  const size = Math.min(W, H) * 0.86, ox = (W - size) / 2, oy = (H - size) / 2, k = size / (half * 2);
  const X = (x) => ox + (x + half) * k, Y = (z) => oy + (half - z) * k;
  ctx.strokeStyle = "rgba(129,145,165,.13)"; ctx.lineWidth = 1;
  for (let i = 0; i <= 8; i++) {
    const p = ox + (size * i) / 8 + 0.5, q = oy + (size * i) / 8 + 0.5;
    ctx.beginPath(); ctx.moveTo(p, oy); ctx.lineTo(p, oy + size); ctx.moveTo(ox, q); ctx.lineTo(ox + size, q); ctx.stroke();
  }
  ctx.strokeStyle = "rgba(160,180,200,.45)"; ctx.lineWidth = 1.5 * dpr; ctx.strokeRect(ox, oy, size, size);
  if (state) {
    const teams = state.teams || [];
    const owner = teams.filter((t) => (t.core || 0) > 0).sort((a, b) => b.core - a.core)[0];
    ctx.strokeStyle = state.core && state.core.contested ? "#f2a93b" : owner ? teamColor(state, owner.id) : "rgba(242,169,59,.7)";
    ctx.lineWidth = 2 * dpr; ctx.beginPath(); ctx.arc(X(0), Y(0), 4 * k, 0, 6.283); ctx.stroke();
    for (const p of state.players || []) {
      const x = X(p.pos[0]), y = Y(p.pos[2]), col = teamColor(state, p.team), r = Math.max(4, 0.7 * k);
      ctx.globalAlpha = p.alive === false ? 0.28 : 1;
      if (opts.focus === p.id) { ctx.strokeStyle = "#f2a93b"; ctx.lineWidth = 2 * dpr; ctx.beginPath(); ctx.arc(x, y, r + 4 * dpr, 0, 6.283); ctx.stroke(); }
      ctx.fillStyle = col; ctx.beginPath(); ctx.arc(x, y, r, 0, 6.283); ctx.fill();
      if (typeof p.yaw === "number") {
        ctx.strokeStyle = col; ctx.lineWidth = 2 * dpr;
        ctx.beginPath(); ctx.moveTo(x, y); ctx.lineTo(x + Math.sin(p.yaw) * r * 2.4, y - Math.cos(p.yaw) * r * 2.4); ctx.stroke();
      }
      if (W > 260) { ctx.fillStyle = "#dbe2e8"; ctx.font = `${11 * dpr}px "IBM Plex Sans", sans-serif`; ctx.fillText(p.name, x + r + 4, y + 4); }
      ctx.globalAlpha = 1;
    }
  } else {
    ctx.fillStyle = "#7b8792"; ctx.font = `${13 * dpr}px "IBM Plex Sans", sans-serif`; ctx.textAlign = "center";
    ctx.fillText("Waiting for the game…", W / 2, H / 2); ctx.textAlign = "left";
  }
  if (opts.label) {
    ctx.font = `500 ${10 * dpr}px "JetBrains Mono", monospace`;
    const tw = ctx.measureText(opts.label).width;
    ctx.fillStyle = "rgba(0,0,0,.6)"; ctx.fillRect(6 * dpr, 6 * dpr, tw + 10 * dpr, 17 * dpr);
    ctx.fillStyle = "#f2a93b"; ctx.fillText(opts.label, 11 * dpr, 18 * dpr);
  }
}

// keep a canvas sharp at its displayed size
function fitCanvas(c) {
  const dpr = Math.min(window.devicePixelRatio || 1, 2), r = c.getBoundingClientRect();
  const w = Math.max(2, Math.round(r.width * dpr)), h = Math.max(2, Math.round(r.height * dpr));
  if (c.width !== w || c.height !== h) { c.width = w; c.height = h; }
  return dpr;
}

// caption text for one language: ok / pending / fallback (shows the original)
function captionFor(cap, lang) {
  if (!cap) return { text: "", kind: "none" };
  if (cap.translations && cap.translations[lang]) return { text: cap.translations[lang], kind: "ok" };
  if (cap.source === lang) return { text: cap.text, kind: "ok" };
  if ((cap.pending || []).includes(lang)) return { text: "translating…", kind: "pending" };
  return { text: cap.text, kind: "fallback" };
}
function speakText(text, lang) {
  try { speechSynthesis.cancel(); const u = new SpeechSynthesisUtterance(text); u.lang = (LANGS[lang] || {}).tts || lang; u.rate = 1.08; speechSynthesis.speak(u); } catch {}
}
const fmtClock = (s) => { s = Math.max(0, Math.ceil(s || 0)); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`; };
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
const langOptions = (sel) => Object.entries(LANGS).map(([k, v]) => `<option value="${k}"${k === sel ? " selected" : ""}>${v.name}${BUILTIN.includes(k) ? "" : " · Claude"}</option>`).join("");

window.MV = { CONFIG, LANGS, BUILTIN, teamColor, WhepPlayer, connectBridge, drawPreview, fitCanvas, captionFor, speakText, fmtClock, esc, langOptions };
})();
