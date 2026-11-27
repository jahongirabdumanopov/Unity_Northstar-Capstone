// Shared by the dashboard (index.html) and the viewer page (viewer.html).
// Everything is exposed on window.MV so the pages need no build step.
(() => {
"use strict";
const qs = new URLSearchParams(location.search);
const httpBase = location.protocol.startsWith("http") ? location.host : "localhost:8080";

// ---- configuration (override the bridge with ?bridge=ws://192.168.0.23:8080) ----
const CONFIG = {
  bridge: (qs.get("bridge") || `${location.protocol === "https:" ? "wss" : "ws"}://${httpBase}`).replace(/\/$/, ""),
  // The game's five spectator shots, in the game's own order (AICameraDirector.ShotId). Keys 1–5 match the game's keys.
  shots: [
    { id: "wide", name: "Wide", what: "The whole ship from behind and above" },
    { id: "over_shoulder", name: "Over-Shoulder", what: "Behind the player, looking where they look" },
    { id: "close_up", name: "Close-Up", what: "In front of the player, framing the hands" },
    { id: "cinematic", name: "Cinematic", what: "Slow orbit and crane move around the player" },
    { id: "pov", name: "POV", what: "The player's own eyes, steadied for a screen" },
  ],
};
// Feed numbers on the /video socket: 0 = program, 1–5 = the five shots.
const PROGRAM = 0, shotFeed = (k) => k + 1;

const LANGS = {
  ko: { name: "Korean", tts: "ko-KR" }, ja: { name: "Japanese", tts: "ja-JP" }, zh: { name: "Chinese", tts: "zh-CN" },
  es: { name: "Spanish", tts: "es-ES" }, en: { name: "English", tts: "en-US" }, fr: { name: "French", tts: "fr-FR" },
  de: { name: "German", tts: "de-DE" }, pt: { name: "Portuguese", tts: "pt-BR" }, it: { name: "Italian", tts: "it-IT" },
  vi: { name: "Vietnamese", tts: "vi-VN" }, th: { name: "Thai", tts: "th-TH" }, id: { name: "Indonesian", tts: "id-ID" },
  hi: { name: "Hindi", tts: "hi-IN" }, ar: { name: "Arabic", tts: "ar-SA" }, ru: { name: "Russian", tts: "ru-RU" }, tr: { name: "Turkish", tts: "tr-TR" },
};
const BUILTIN = ["en", "ko", "ja", "es", "zh"];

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
    ws.onclose = () => { api.connected = false; onConnection && onConnection(false); setTimeout(open, 1500); };
    ws.onmessage = (e) => { let m; try { m = JSON.parse(e.data); } catch { return; } onMessage(m); };
  };
  open();
  return api;
}

// ---- video: JPEG frames from the headset, relayed by the bridge over one WebSocket ----
// Each frame is drawn into an <img> through a blob URL. If the page falls behind, it skips to the newest frame.
class VideoFeeds {
  constructor() {
    this.targets = new Map();  // feed -> { img, url, busy, next, frames, fps, last }
    this.wanted = new Set();
    this.ws = null;
    this.onFrame = null;       // (feed) => {}
    this._open();
    setInterval(() => { for (const t of this.targets.values()) { t.fps = t.frames; t.frames = 0; } }, 1000);
  }
  _open() {
    let ws;
    try { ws = new WebSocket(`${CONFIG.bridge}/video`); } catch { setTimeout(() => this._open(), 2000); return; }
    ws.binaryType = "arraybuffer";
    ws.onopen = () => this._sub();
    ws.onclose = () => { this.ws = null; setTimeout(() => this._open(), 1500); };
    ws.onmessage = (e) => { if (typeof e.data !== "string") this._frame(new Uint8Array(e.data)); };
    this.ws = ws;
  }
  _sub() { if (this.ws && this.ws.readyState === 1) this.ws.send(JSON.stringify({ type: "sub", feeds: [...this.wanted] })); }
  /** Show feed in img (null to stop). Only feeds with an img are requested from the headset. */
  attach(feed, img) {
    const old = this.targets.get(feed);
    if (img) {
      this.targets.set(feed, { img, url: old && old.img === img ? old.url : null, busy: false, next: null, frames: 0, fps: 0, last: 0 });
      this.wanted.add(feed);
    } else {
      if (old && old.url) URL.revokeObjectURL(old.url);
      this.targets.delete(feed); this.wanted.delete(feed);
    }
    this._sub();
  }
  fps(feed) { const t = this.targets.get(feed); return t ? t.fps : 0; }
  lastFrame(feed) { const t = this.targets.get(feed); return t ? t.last : 0; }
  _frame(bytes) {
    const t = this.targets.get(bytes[0]);
    if (!t) return;
    const blob = new Blob([bytes.subarray(1)], { type: "image/jpeg" });
    t.frames++; t.last = performance.now();
    if (t.busy) { t.next = blob; return; }
    this._show(bytes[0], t, blob);
  }
  _show(feed, t, blob) {
    t.busy = true;
    const url = URL.createObjectURL(blob);
    const done = () => {
      t.img.onload = t.img.onerror = null;
      if (t.url) URL.revokeObjectURL(t.url);
      t.url = url; t.busy = false;
      this.onFrame && this.onFrame(feed);
      if (t.next) { const n = t.next; t.next = null; this._show(feed, t, n); }
    };
    t.img.onload = done; t.img.onerror = done;
    t.img.src = url;
  }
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
const fmtClock = (s) => { s = Math.max(0, Math.floor(s || 0)); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`; };
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
const langOptions = (sel) => Object.entries(LANGS).map(([k, v]) => `<option value="${k}"${k === sel ? " selected" : ""}>${v.name}${BUILTIN.includes(k) ? "" : " · Claude"}</option>`).join("");

window.MV = { CONFIG, PROGRAM, shotFeed, LANGS, BUILTIN, connectBridge, VideoFeeds, captionFor, speakText, fmtClock, esc, langOptions };
})();
