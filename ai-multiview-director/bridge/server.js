// AI MultiView Director — bridge server (runs on the computer, next to the headset)
// ------------------------------------------------------------------------------------------
// One process, no packages to install (Node.js 18+ only):
//   1. Finds the game's AI Director by itself (headset over USB or Wi-Fi, or Unity Play mode) and keeps a
//      live link to it: status ~10 Hz, the program feed and the five shot previews (see headset.js).
//   2. Opens the director dashboard in the browser the moment the game starts on the headset.
//   3. Serves the pages:   /             director dashboard
//                          /viewer.html  viewer page (program feed + subtitles)
//                          /feed/program.mjpg, /feed/shot/0..4.mjpg   plain MJPEG (OBS "Media Source", VLC)
//   4. WebSockets:  /dashboard  director pages (status, cuts, captions; send shot picks)
//                   /viewer     viewer pages (program shot name, captions)
//                   /video      JPEG frames for the pages (binary: 1 byte feed number + JPEG)
//   5. Captions: commentator lines translated for every language a page asked for (captions.js).
//
// Run:  node server.js   (settings: copy .env.example to .env)     Message formats: ../docs/PROTOCOL.md
"use strict";
const http = require("http");
const fs = require("fs");
const path = require("path");
const os = require("os");
const { execFile } = require("child_process");

loadEnv(path.join(__dirname, ".env"));
const { WebSocketServer } = require("./ws-lite");
const { createHeadsetLink } = require("./headset");
const captions = require("./captions");

const PORT = Number(process.env.PORT || 8080);
const ROOT = path.resolve(__dirname, "..");
const DASHBOARD_URL = `http://localhost:${PORT}/`;
const AUTO_OPEN = !/^(0|false|no|off)$/i.test(process.env.AUTO_OPEN || "1");
const AUTO_OPEN_EDITOR = /^(1|true|yes|on)$/i.test(process.env.AUTO_OPEN_EDITOR || "0");
const SHOT_NAMES = ["Wide", "Over-Shoulder", "Close-Up", "Cinematic", "POV"];
const MIME = { ".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8",
  ".json": "application/json", ".png": "image/png", ".svg": "image/svg+xml", ".ico": "image/x-icon", ".jpg": "image/jpeg" };

const clients = { dashboard: new Set(), viewer: new Set(), video: new Set() };
const stats = { started: new Date().toISOString(), cuts: 0, frames: 0, dropped: 0, caption: 0, opened: 0 };
const mjpegClients = new Map(); // feed index -> Set<http.ServerResponse>
let nextId = 1, lastViewerPush = 0;

// ---------------------------------------------------------------- headset link
const headset = createHeadsetLink({
  log: (...a) => console.log("[headset]", ...a),
  onLink: (link, justConnected) => {
    toPages({ type: "link", link });
    if (justConnected) maybeOpenDashboard(link);
  },
  onDirector: (s) => {
    const msg = JSON.stringify({ type: "director", ...s, srvT: Date.now() });
    for (const ws of clients.dashboard) send(ws, msg, true);
    const now = Date.now();
    if (now - lastViewerPush > 500) { lastViewerPush = now; broadcast(["viewer"], { type: "director", game: s.game, live: s.live, liveName: s.liveName, mode: s.mode }); }
  },
  onCut: (cut) => { stats.cuts++; toPages({ type: "cut", ...cut, fromName: SHOT_NAMES[cut.from] || String(cut.from) }); },
  onMode: (mode, reason) => broadcast(["dashboard"], { type: "mode", mode, reason, t: Date.now() }),
  onFeedState: (index, state) => broadcast(["dashboard", "viewer"], { type: "feed", index, state }),
  onFrame: (index, jpeg) => {
    stats.frames++;
    const packet = Buffer.allocUnsafe(jpeg.length + 1);
    packet[0] = index; jpeg.copy(packet, 1);
    for (const ws of clients.video) {
      if (!ws.feeds.has(index)) continue;
      if (ws.bufferedAmount > 1_500_000) { stats.dropped++; continue; } // slow page: skip frames, never lag behind
      ws.send(packet);
    }
    const set = mjpegClients.get(index);
    if (set) for (const res of set) {
      if (res.writableLength > 2_000_000) continue;
      res.write(`--frame\r\nContent-Type: image/jpeg\r\nContent-Length: ${jpeg.length}\r\n\r\n`);
      res.write(jpeg); res.write("\r\n");
    }
  },
});

let openedFor = "";
function maybeOpenDashboard(link) {
  if (!AUTO_OPEN) return;
  const onHeadset = link.via === "usb" || link.via === "wifi" || link.isDevice === true || (link.via === "manual" && link.isDevice !== false);
  if (!onHeadset && !AUTO_OPEN_EDITOR) return;
  if (clients.dashboard.size > 0) return; // a dashboard is already open: it picks up the headset by itself
  const key = `${link.via}:${link.host}`;
  if (openedFor === key && Date.now() - stats.openedAt < 20000) return;
  openedFor = key; stats.openedAt = Date.now(); stats.opened++;
  openBrowser(DASHBOARD_URL);
}
function openBrowser(url) {
  const custom = process.env.OPEN_COMMAND; // e.g. for testing, or a specific browser
  const [cmd, args] = custom ? [custom, [url]]
    : process.platform === "darwin" ? ["/usr/bin/open", [url]]
    : process.platform === "win32" ? ["cmd", ["/c", "start", "", url]]
    : ["xdg-open", [url]];
  console.log(`[bridge] the game is running on the headset: opening the dashboard ${url}`);
  execFile(cmd, args, { timeout: 10000 }, (err) => { if (err) console.log(`[bridge] could not open a browser (${err.message}). Open ${url} yourself.`); });
}

// ---------------------------------------------------------------- http
const server = http.createServer((req, res) => {
  const url = new URL(req.url, "http://x");
  if (url.pathname === "/status") {
    res.writeHead(200, { "Content-Type": "application/json", "Access-Control-Allow-Origin": "*", "Cache-Control": "no-cache" });
    return res.end(JSON.stringify({ app: "ai-multiview-director-bridge", port: PORT, pid: process.pid,
      pages: { dashboards: clients.dashboard.size, viewers: clients.viewer.size, video: clients.video.size },
      headset: headset.snapshot(), feeds: headset.feeds(), director: headset.status(), translation: captions.engine(), stats }, null, 2));
  }
  // Unity stops the bridge it started (only with the token it passed in; web pages can't send that header)
  if (url.pathname === "/shutdown" && req.method === "POST") {
    const ok = !!process.env.BRIDGE_TOKEN && req.headers["x-bridge-token"] === process.env.BRIDGE_TOKEN;
    res.writeHead(ok ? 200 : 403, { "Content-Type": "text/plain" });
    res.end(ok ? "bye" : "forbidden");
    if (ok) { console.log("[bridge] stopped by Unity"); setTimeout(shutdown, 50); }
    return;
  }
  const feed = /^\/feed\/(?:program|shot\/([0-4]))\.mjpg$/.exec(url.pathname);
  if (feed) return serveMjpeg(req, res, feed[1] == null ? 0 : Number(feed[1]) + 1);
  let rel = decodeURIComponent(url.pathname);
  const base = path.join(ROOT, "dashboard");
  if (rel.endsWith("/")) rel += "index.html";
  const file = path.resolve(base, "." + rel);
  if (!file.startsWith(base)) { res.writeHead(403); return res.end("Forbidden"); }
  fs.readFile(file, (err, data) => {
    if (err) { res.writeHead(404, { "Content-Type": "text/plain" }); return res.end("Not found"); }
    res.writeHead(200, { "Content-Type": MIME[path.extname(file)] || "application/octet-stream", "Cache-Control": "no-cache" });
    res.end(data);
  });
});

// plain MJPEG for OBS / VLC: http://localhost:8080/feed/program.mjpg
function serveMjpeg(req, res, index) {
  res.writeHead(200, { "Content-Type": "multipart/x-mixed-replace; boundary=frame", "Cache-Control": "no-cache, no-store", Connection: "close", "Access-Control-Allow-Origin": "*" });
  if (!mjpegClients.has(index)) mjpegClients.set(index, new Set());
  mjpegClients.get(index).add(res);
  headset.subscribe(index, +1);
  const done = () => { if (mjpegClients.get(index).delete(res)) headset.subscribe(index, -1); };
  req.on("close", done); res.on("error", done);
}

// ---------------------------------------------------------------- websockets
const wss = new WebSocketServer({ server });

function send(ws, obj, isState) {
  if (ws.readyState !== ws.OPEN) return;
  const s = typeof obj === "string" ? obj : JSON.stringify(obj);
  if (isState && ws.bufferedAmount > 500_000) return; // a slow page skips status updates, never captions or cuts
  ws.send(s);
}
function broadcast(roles, obj) {
  const s = JSON.stringify(obj);
  for (const r of roles) for (const ws of clients[r]) send(ws, s);
}
const toPages = (obj) => broadcast(["dashboard", "viewer"], obj);

function requestedLangs() {
  const set = new Set(["en"]);
  for (const r of ["dashboard", "viewer"]) for (const ws of clients[r]) for (const l of ws.langs || []) set.add(l);
  return [...set];
}
function audience() {
  const langs = {};
  for (const ws of clients.viewer) for (const l of ws.langs || []) langs[l] = (langs[l] || 0) + 1;
  broadcast(["dashboard"], { type: "audience", viewers: clients.viewer.size, langs });
}

captions.init({
  broadcast: (cap) => { stats.caption++; toPages(cap); },
  langs: requestedLangs,
  playerName: (id) => id,
  teamName: (id) => id,
});

wss.on("connection", (ws, req) => {
  const role = new URL(req.url, "http://x").pathname.replace(/^\/+|\/+$/g, "");
  if (!clients[role]) { ws.close(1008, "Connect to /dashboard, /viewer or /video"); return; }
  ws.id = nextId++; ws.role = role; ws.langs = []; ws.feeds = new Set(); ws.isAlive = true;
  clients[role].add(ws);
  ws.on("pong", () => (ws.isAlive = true));
  if (role !== "video") console.log(`[bridge] ${role} #${ws.id} connected (${clients[role].size} ${role})`);

  if (role !== "video") {
    send(ws, { type: "hello", id: ws.id, role, link: headset.snapshot(), feeds: headset.feeds(), translation: captions.engine(), dashboardUrl: DASHBOARD_URL, lan: lanAddresses().map((ip) => `http://${ip}:${PORT}/`) });
    const s = headset.status(); if (s) send(ws, { type: "director", ...s, srvT: Date.now() });
    const cur = captions.current(); if (cur) send(ws, cur);
  }
  if (role === "viewer") audience();

  ws.on("message", (raw, isBinary) => {
    if (isBinary) return;
    let m; try { m = JSON.parse(raw); } catch { return; }
    if (!m || typeof m !== "object") return;
    if (m.type === "ping") return send(ws, { type: "pong", id: m.id, srvT: Date.now() });

    if (role === "video") {
      if (m.type === "sub" && Array.isArray(m.feeds)) {
        const want = new Set(m.feeds.map(Number).filter((n) => Number.isInteger(n) && n >= 0 && n < headset.feedCount));
        for (const f of ws.feeds) if (!want.has(f)) headset.subscribe(f, -1);
        for (const f of want) if (!ws.feeds.has(f)) headset.subscribe(f, +1);
        ws.feeds = want;
      }
      return;
    }
    if (m.type === "langs" && Array.isArray(m.langs)) {
      const before = new Set(requestedLangs());
      ws.langs = m.langs.filter((l) => typeof l === "string" && /^[a-z]{2,3}(-[A-Za-z]{2,4})?$/.test(l)).slice(0, 12);
      const added = requestedLangs().filter((l) => !before.has(l));
      if (added.length) captions.onLangsAdded(added);
      if (role === "viewer") audience();
      return;
    }
    if (role !== "dashboard") return; // viewers only pick languages
    if (m.type === "select" && Number.isInteger(m.shot) && m.shot >= 0 && m.shot < 5) {
      headset.select(m.shot).then((ok) => { if (!ok) send(ws, { type: "error", text: "The game didn't take the shot (is it still running?)" }); });
    } else if (m.type === "auto") headset.auto();
    else if (m.type === "setHeadset" && typeof m.address === "string") {
      const ok = headset.setManual(m.address.slice(0, 100));
      if (!ok) send(ws, { type: "error", text: "That doesn't look like an address. Try 192.168.0.42 or 192.168.0.42:8090." });
      toPages({ type: "link", link: headset.snapshot() });
    } else if (m.type === "say" && typeof m.text === "string" && m.text.trim()) captions.say(m.text.trim().slice(0, 300));
  });

  ws.on("close", () => {
    clients[role].delete(ws);
    for (const f of ws.feeds) headset.subscribe(f, -1);
    ws.feeds.clear();
    if (role !== "video") console.log(`[bridge] ${role} #${ws.id} disconnected`);
    if (role === "viewer") audience();
  });
});

// drop dead page connections
setInterval(() => {
  for (const ws of wss.clients) { if (!ws.isAlive) { ws.terminate(); continue; } ws.isAlive = false; ws.ping(); }
}, 5000);
// feed and link health for the dashboard's pipeline panel
setInterval(() => broadcast(["dashboard"], { type: "pipeline", feeds: headset.feeds(), link: headset.snapshot(), dropped: stats.dropped }), 1000);

server.on("error", (e) => {
  if (e.code === "EADDRINUSE") {
    console.log(`\n  Port ${PORT} is already in use: the bridge is probably running already (Unity starts it on its own).`);
    console.log(`  Dashboard: ${DASHBOARD_URL}\n`);
    process.exit(0);
  }
  throw e;
});
server.listen(PORT, () => {
  console.log(`\n  AI MultiView Director bridge on port ${PORT}`);
  console.log(`  Dashboard   ${DASHBOARD_URL}`);
  console.log(`  Viewer      http://localhost:${PORT}/viewer.html`);
  const ips = lanAddresses();
  if (ips.length) console.log(`  On your network: ${ips.map((ip) => `http://${ip}:${PORT}/`).join("  ")}`);
  console.log(`  Looking for the game: USB headset, Wi-Fi headset, or Unity Play mode${AUTO_OPEN ? " (the dashboard opens by itself when the game starts on the headset)" : ""}`);
  console.log(`  Translation: ${captions.engine().engine === "claude" ? "Claude API (" + captions.engine().model + ")" : "offline (built-in languages only; add ANTHROPIC_API_KEY to .env for more)"}\n`);
});

function shutdown() { headset.stop(); process.exit(0); }
process.on("SIGINT", shutdown); process.on("SIGTERM", shutdown);

function lanAddresses() {
  return Object.values(os.networkInterfaces()).flat().filter((i) => i && i.family === "IPv4" && !i.internal).map((i) => i.address);
}

// tiny .env reader so the project needs no extra packages
function loadEnv(file) {
  if (!fs.existsSync(file)) return;
  for (const line of fs.readFileSync(file, "utf8").split(/\r?\n/)) {
    const m = line.match(/^\s*([A-Z0-9_]+)\s*=\s*(.*?)\s*$/);
    if (m && !line.trim().startsWith("#") && process.env[m[1]] === undefined) process.env[m[1]] = m[2].replace(/^["']|["']$/g, "");
  }
}
