// AI MultiView Director — dashboard logic (NorthStar)
// The AI director runs inside the game (on the headset). This page is its control room:
//   Video:    the program feed and a live preview of each of the five shots, relayed by the bridge (/video socket).
//   Director: what the AI is doing and why (~10 Hz from the game). Click a shot or press 1–5 to take it;
//             the game's AI learns from those picks. A / 0 hands control back.
//   Captions: commentator lines translated for every viewer (Translation tab).
(() => {
"use strict";
const { CONFIG, PROGRAM, shotFeed, LANGS, connectBridge, VideoFeeds, captionFor, speakText, fmtClock, esc, langOptions } = window.MV;
const $ = (s) => document.querySelector(s);
const SHOTS = CONFIG.shots;
const SIGNALS = { interaction: "Hands busy", dialogue: "Dialogue", steering: "Steering", aiming: "Aiming", action: "Action", locomotion: "Walking", scenic: "Scenic", intensity: "Rough sea" };
const QUICK = [
  "What a view out on the open sea!",
  "The AI director just switched cameras for us.",
  "Who's ready to set sail, chat?",
  "Thanks for watching, don't forget to follow!",
];

// ======================= state =======================
let dir = null;           // newest status from the game
let link = { state: "searching" };
let feedState = {};       // feed index -> "live" | "unsupported"
let pipeline = null, rtt = null, previewsOn = true, linkSince = 0;
try { previewsOn = localStorage.getItem("mv-previews") !== "0"; } catch {}

// ======================= cut log =======================
const logEl = $("#log");
const clockNow = () => new Date().toTimeString().slice(0, 8);
function log(html, kind) {
  const li = document.createElement("li");
  li.innerHTML = `<time>${clockNow()}</time><span class="${kind || ""}">${html}</span>`;
  logEl.prepend(li);
  while (logEl.children.length > 120) logEl.lastChild.remove();
}

// ======================= bridge =======================
const bridge = connectBridge("dashboard", onMessage, (ok) => {
  $("#dBridge").className = "dot" + (ok ? " on" : "");
  if (ok) { sendLangs(); log("Connected to the bridge", "sys"); }
  else { setLink({ state: "bridge-down" }); log("Bridge offline, reconnecting…", "sys"); }
});
function onMessage(m) {
  switch (m.type) {
    case "hello":
      setEngine(m.translation); setLink(m.link);
      (m.feeds || []).forEach((f, i) => { if (f.unsupported) feedState[i] = "unsupported"; });
      if (m.lan && m.lan.length) $("#viewerUrl").textContent = m.lan[0] + "viewer.html";
      $("#obsUrl").textContent = `${location.protocol}//${location.host}/feed/program.mjpg`;
      break;
    case "link": setLink(m.link); break;
    case "director": dir = m; break;
    case "cut": {
      const by = m.mode === "operator" ? "manual" : "ai";
      log(`${by === "ai" ? "AI" : "You"}: <b>${esc(m.toName || SHOTS[m.to]?.name || "")}</b> <span class="from">from ${esc(m.fromName || "")}</span>${m.reason && by === "ai" ? ` · ${esc(m.reason)}` : ""}`, by);
      break;
    }
    case "mode": log(m.mode === "auto" ? `AI director back in control${m.reason ? " · " + esc(m.reason) : ""}` : "You took control (the AI watches and learns)", "sys"); break;
    case "feed": feedState[m.index] = m.state; renderTiles(); break;
    case "pipeline": pipeline = m; if (m.link) setLink(m.link, true); break;
    case "caption": onCaption(m); break;
    case "audience": renderAudience(m); break;
    case "pong": rtt = Math.round(performance.now() - m.id); break;
    case "error": log(esc(m.text), "err"); break;
  }
}
setInterval(() => bridge.send({ type: "ping", id: performance.now() }), 2000);

function setLink(l, quiet) {
  if (!l) return;
  const was = link.state;
  link = l;
  if (!quiet && was !== l.state) {
    if (l.state === "connected" && was === "searching") { log(`Connected to ${esc(l.game || "the game")} on <b>${esc(l.label)}</b>`, "sys"); linkSince = performance.now(); }
    else if (l.state === "paused") log("Game paused · headset taken off or app in the background", "sys");
    else if (l.state === "connected" && was === "paused") log("Game resumed", "sys");
    else if (l.state === "searching" && (was === "connected" || was === "paused")) { log("Lost the game · searching again", "sys"); dir = null; }
  }
  if (l.state === "searching") { feedState = {}; }
  renderLink();
}

// ======================= video =======================
const video = new VideoFeeds();
const pgmImg = $("#pgmImg");
video.attach(PROGRAM, pgmImg);
const mv = $("#multiview");
const tiles = SHOTS.map((s, k) => {
  const b = document.createElement("button");
  b.type = "button"; b.className = "tile novideo";
  b.title = s.what;
  b.setAttribute("aria-label", `Put camera ${k + 1}, ${s.name}, on air`);
  b.innerHTML = `<span class="scr"><img alt="" decoding="async"><span class="sig">WAITING</span><span class="pick" hidden>AI pick</span></span>
    <span class="meta"><kbd>${k + 1}</kbd><span class="nm">${s.name}</span><span class="vis" hidden>hidden</span><span class="tally"></span></span>
    <span class="prob"><span></span></span>`;
  b.addEventListener("click", () => take(k));
  mv.appendChild(b);
  return { el: b, img: b.querySelector("img"), sig: b.querySelector(".sig"), pick: b.querySelector(".pick"), vis: b.querySelector(".vis"), bar: b.querySelector(".prob > span") };
});
function attachPreviews() {
  tiles.forEach((t, k) => video.attach(shotFeed(k), previewsOn ? t.img : null));
  $("#pvSwitch").setAttribute("aria-checked", String(previewsOn));
  mv.classList.toggle("off", !previewsOn);
}
attachPreviews();
$("#pvSwitch").addEventListener("click", () => {
  previewsOn = !previewsOn;
  try { localStorage.setItem("mv-previews", previewsOn ? "1" : "0"); } catch {}
  attachPreviews();
  log(previewsOn ? "Camera previews on" : "Camera previews off · the headset stops rendering them", "sys");
});
const hasFrames = (feed) => performance.now() - video.lastFrame(feed) < 2500;

// ======================= director controls =======================
function take(k) {
  if (!canControl()) return;
  bridge.send({ type: "select", shot: k });
}
function handBack() { if (canControl()) bridge.send({ type: "auto" }); }
const canControl = () => bridge.connected && (link.state === "connected" || link.state === "paused");
$("#aiSwitch").addEventListener("click", () => {
  if (!dir) return;
  if (dir.mode === "auto") take(dir.live); // keep the shot, take control
  else handBack();
});
document.addEventListener("keydown", (e) => {
  const tag = e.target.tagName;
  if (tag === "INPUT" || tag === "SELECT" || tag === "TEXTAREA" || e.metaKey || e.ctrlKey || e.altKey) return;
  if (e.key >= "1" && e.key <= String(SHOTS.length)) { take(+e.key - 1); e.preventDefault(); }
  else if (e.key === "a" || e.key === "A" || e.key === "0") { handBack(); e.preventDefault(); }
});
$("#addrForm").addEventListener("submit", (e) => {
  e.preventDefault();
  bridge.send({ type: "setHeadset", address: $("#addr").value.trim() });
  log($("#addr").value.trim() ? `Trying the headset at ${esc($("#addr").value.trim())}…` : "Cleared the typed headset address", "sys");
});

// ======================= rendering =======================
function renderLink() {
  const l = link, on = l.state === "connected", paused = l.state === "paused";
  $("#dHeadset").className = "dot" + (on ? " on" : paused ? " warn" : "");
  $("#nHeadset").textContent = on || paused ? l.label || "Headset" : l.state === "bridge-down" ? "Headset" : "Searching…";
  $("#linkLine").innerHTML = on || paused
    ? `<b>${esc(l.game || "Game")}</b> on ${esc(l.label)}${paused ? " · <span class='warnc'>paused</span>" : ""}`
    : l.state === "bridge-down" ? "The bridge isn't running. Start it from Unity (Window › AI Director › Dashboard) or run start-bridge."
    : "Searching: USB, Wi-Fi, and Unity Play mode…";
  $("#linkMode").textContent = on || paused ? (l.statusMode === "poll" ? "older game build" : "live") : "";
  const notes = [];
  if (!(on || paused) && l.hint) notes.push(esc(l.hint));
  if (l.statusMode === "poll") notes.push("This APK was built before the dashboard link: the program feed works, but the five camera previews need a rebuild (Window › AI Director › Quest › Build and Run).");
  if (l.adb === false) notes.push("adb wasn't found, so a headset on USB can't be seen. Wi-Fi still works.");
  if (l.wifi && l.wifi.length && !(on || paused)) notes.push(`Seen on Wi-Fi: ${l.wifi.map((w) => esc(w.ip)).join(", ")}`);
  $("#linkNote").innerHTML = notes.join("<br>");
  if (l.manual && document.activeElement !== $("#addr") && !$("#addr").value) $("#addr").value = l.manual.replace(/:8090$/, "");

  const wait = $("#pgmWait");
  const showWait = !(on || paused) || !hasFrames(PROGRAM);
  wait.hidden = !showWait && !paused;
  wait.classList.toggle("paused", paused);
  $("#waitTitle").textContent = l.state === "bridge-down" ? "The bridge isn't running"
    : paused ? "Paused" : on ? "Connected · waiting for the first frame…" : "Looking for the headset…";
  $("#waitHint").textContent = l.state === "bridge-down" ? "Open the Unity project (it starts the bridge), or run start-bridge."
    : paused ? "The headset was taken off or the game went to the background. It continues when the headset is back on."
    : on ? `${l.label}` : l.hint || "Start NorthStar on the headset (USB cable or the same Wi-Fi), or press Play in Unity.";
  $("#program").classList.toggle("novideo", !hasFrames(PROGRAM));
}

const linked = () => link.state === "connected" || link.state === "paused";
function renderTiles() {
  const d = linked() ? dir : null;
  const live = d ? d.live : -1;
  tiles.forEach((t, k) => {
    const feed = shotFeed(k), frames = hasFrames(feed), unsupported = feedState[feed] === "unsupported";
    const s = d && d.shots ? d.shots[k] : null;
    t.el.classList.toggle("live", k === live);
    t.el.classList.toggle("novideo", !frames);
    t.sig.classList.toggle("live", frames);
    t.sig.textContent = !previewsOn ? "PREVIEW OFF" : unsupported ? "REBUILD APK" : frames ? `${video.fps(feed)} FPS` : link.state === "connected" ? "STARTING" : "NO VIDEO";
    t.sig.title = unsupported ? "This game build has no camera previews yet. Build and Run the APK again." : "";
    t.bar.style.width = s ? Math.round(s.p * 100) + "%" : "0%";
    t.pick.hidden = !d || d.aiPick !== k || (d.mode === "auto" && k === live);
    t.vis.hidden = !s || s.visible !== false;
  });
}

// The game's reason strings, made readable for the operator.
const reasonText = (r) => r === "operator" ? "Picked by you" : r === "operator confirmed" ? "You kept this shot" : r === "viewer page" ? "Handed back to the AI" : r || "—";
function renderDirector() {
  const d = dir, on = !!d && (link.state === "connected" || link.state === "paused");
  const auto = !on || d.mode === "auto";
  const live = on ? d.live : 0;
  $("#gameChip").textContent = (on && d.game) || link.game || "NorthStar";
  $("#pgmLabel").textContent = `Cam ${live + 1} · ${SHOTS[live].name}`;
  $("#pgmHeld").textContent = on ? `${Number(d.shotSeconds).toFixed(0)} s` : "";
  const why = $("#pgmWhy");
  why.textContent = !on ? (link.state === "paused" ? "Paused" : "Waiting for the game") : (auto ? "AI · " : "You · ") + reasonText(d.reason);
  why.classList.toggle("manual", on && !auto);
  const sw = $("#aiSwitch");
  sw.setAttribute("aria-checked", String(auto));
  sw.disabled = !on;
  $("#aiState").textContent = auto ? "Auto" : "Operator";
  $("#reason").classList.toggle("off", !auto);
  $("#reasonK").textContent = auto ? "Why the AI picked this shot" : "You are directing · the AI is learning";
  $("#reasonTxt").textContent = on ? reasonText(d.reason) : "Waiting for the game";
  $("#mConf").textContent = on ? Math.round((d.confidence || 0) * 100) + "%" : "—";
  $("#mPick").textContent = on ? SHOTS[d.aiPick]?.name || "—" : "—";
  $("#mCuts").textContent = on ? String(d.cuts ?? "—") : "—";
  $("#mLearn").textContent = on ? `${d.trainedSamples ?? 0} picks${d.agreement != null ? ` · ${Math.round(d.agreement * 100)}% agree` : ""}` : "—";
  $("#clk").textContent = on && d.session != null ? fmtClock(d.session) : "–:––";
  const chip = $("#modeChip");
  chip.className = "chip " + (!on ? "" : link.state === "paused" ? "ended" : auto ? "ai" : "op");
  chip.textContent = !on ? (link.state === "bridge-down" ? "Bridge offline" : "Waiting for headset") : link.state === "paused" ? "Paused" : auto ? "● AI directing" : "● You are directing";
  $("#mGameFps").textContent = on && d.fps ? `${Math.round(d.fps)} fps` : "—";

  // signals
  const sig = $("#sigs");
  if (on && d.signals) {
    if (!sig.dataset.built) {
      sig.innerHTML = Object.keys(SIGNALS).map((k) => `<div class="sg"><span>${SIGNALS[k]}</span><div><i id="sg-${k}"></i></div><b id="sv-${k}"></b></div>`).join("");
      sig.dataset.built = "1";
    }
    for (const k of Object.keys(SIGNALS)) {
      const v = Math.max(0, Math.min(1, d.signals[k] || 0));
      $("#sg-" + k).style.width = Math.round(v * 100) + "%";
      $("#sv-" + k).textContent = v.toFixed(2);
    }
  }
  if ($("details.payload").open && d) { const { srvT, type, ...rest } = d; $("#payload").textContent = JSON.stringify(rest, null, 2); }
}

function renderPipeline() {
  const pf = linked() && pipeline && pipeline.feeds;
  $("#mPgm").textContent = pf ? `${video.fps(PROGRAM)} fps · ${(pf[0].kbps / 1000).toFixed(1)} Mb/s` : "—";
  const prevFps = SHOTS.reduce((a, _, k) => a + video.fps(shotFeed(k)), 0);
  $("#mPrev").textContent = !previewsOn ? "off" : pf ? `${prevFps} fps total` : "—";
  $("#mRtt").textContent = rtt != null ? rtt + " ms" : "—";
  const live = [PROGRAM, ...SHOTS.map((_, k) => shotFeed(k))].filter(hasFrames).length;
  $("#nVideo").textContent = `${live}/6`;
  $("#dVideo").className = "dot" + (live === 6 || (live === 1 && !previewsOn) ? " on" : live ? " warn" : "");
}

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
    : `<b>Offline translation.</b> Korean, Japanese, Spanish, Chinese and English are built in for the quick lines. Add an API key to <code>bridge/.env</code> to translate anything you say.`;
}
function onCaption(m) {
  const prev = caps.get(m.id);
  const cap = Object.assign(prev || {}, m);
  if (!prev) {
    caps.set(m.id, cap); tr.list.unshift(cap);
    if (tr.list.length > 60) caps.delete(tr.list.pop().id);
    log(`Caption: ${esc(cap.text)}`, "cap");
    showCaption(cap);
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
    : cap.offline ? "Only the built-in quick lines can be translated offline. Add an API key to bridge/.env to translate anything."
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
    $("#vm-" + i).textContent = c.kind === "ok" ? `${LANGS[v.lang].name} · ${cap.latencyMs ? cap.latencyMs + " ms" : "built-in"}`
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

$("#viewerUrl").textContent = `${location.protocol}//${location.host}/viewer.html`;
$("#obsUrl").textContent = `${location.protocol}//${location.host}/feed/program.mjpg`;

// ======================= tabs =======================
function setTab(name) {
  document.body.dataset.tab = name;
  for (const b of document.querySelectorAll(".tabs [role=tab]")) b.setAttribute("aria-selected", String(b.dataset.tab === name));
  try { history.replaceState(null, "", location.search + "#" + name); } catch {}
}
document.querySelectorAll(".tabs [role=tab]").forEach((b) => b.addEventListener("click", () => setTab(b.dataset.tab)));
setTab(location.hash === "#translation" ? "translation" : "director");

// ======================= loop =======================
setInterval(() => {
  renderDirector(); renderTiles(); renderPipeline(); renderLink();
  if (tr.visible && performance.now() >= tr.clearAt) renderCaption();
}, 150);
renderLink(); renderDirector(); renderTiles(); renderTr();
log("Dashboard started", "sys");
})();
