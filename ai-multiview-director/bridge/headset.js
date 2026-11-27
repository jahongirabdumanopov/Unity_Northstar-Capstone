// Headset link: finds the game's AI Director (DirectorWebServer, port 8090) and keeps a live connection to it.
// ------------------------------------------------------------------------------------------------------------
// Where the game can be, checked every second until one answers (first match wins):
//   1. USB      a Quest plugged into this computer: `adb forward tcp:18090 tcp:8090`, then 127.0.0.1:18090
//   2. Typed    HEADSET=192.168.0.42 in bridge/.env, or the address typed on the dashboard
//   3. Wi-Fi    the headset's UDP beacon on port 8091 ("the AI Director is at this address")
//   4. Editor   the game in Unity Play mode on this computer: 127.0.0.1:8090
//
// Once connected:
//   status   GET /events (Server-Sent Events, ~10 Hz). Older game builds without /events are polled on /status.
//   video    GET /stream.mjpg (program) and /shot.mjpg?shot=N (the five shots), opened only while a page watches,
//            split into JPEG frames and handed to the server, which fans them out to every page.
//   control  GET /select?shot=N and /auto.
"use strict";
const http = require("http");
const dgram = require("dgram");
const fs = require("fs");
const os = require("os");
const path = require("path");
const { execFile } = require("child_process");

const GAME_PORT = 8090, BEACON_PORT = 8091, USB_PORT_BASE = 18090;
const FEEDS = [
  { id: "program", path: "/stream.mjpg" },
  { id: "shot0", path: "/shot.mjpg?shot=0" },
  { id: "shot1", path: "/shot.mjpg?shot=1" },
  { id: "shot2", path: "/shot.mjpg?shot=2" },
  { id: "shot3", path: "/shot.mjpg?shot=3" },
  { id: "shot4", path: "/shot.mjpg?shot=4" },
];
const PRIORITY = { usb: 0, manual: 1, wifi: 2, editor: 3 };

function createHeadsetLink(hooks) {
  const log = hooks.log || ((...a) => console.log("[headset]", ...a));
  const link = {
    state: "searching",      // searching | connected | paused
    via: null, host: null, port: null, label: "", game: null, device: null,
    statusMode: null,        // "events" | "poll"
    hint: "",                // what the user can do if nothing is found
    adb: null,               // path of adb, or null
    usbDevices: [],          // [{serial, state}]
  };
  let current = null;        // { via, host, port, key }
  let lastStatus = null, lastStatusAt = 0, lastFreshAt = 0, statusReq = null, pollTimer = null;
  let manual = parseAddress(process.env.HEADSET || "");
  const beacons = new Map(); // ip -> { port, game, device, seen }
  const forwards = new Map(); // serial -> local port
  const feeds = FEEDS.map((f, i) => ({ ...f, index: i, subs: 0, req: null, retry: null, unsupported: false, frames: 0, bytes: 0, fps: 0, kbps: 0, lastFrameAt: 0 }));
  let stopped = false;

  // ---------------------------------------------------------------- discovery
  link.adb = findAdb();
  if (!link.adb) log("adb not found: USB headsets won't be found automatically (Wi-Fi and the editor still work). Set ADB=/path/to/adb in bridge/.env.");

  const udp = dgram.createSocket({ type: "udp4", reuseAddr: true });
  udp.on("message", (msg, rinfo) => {
    let m; try { m = JSON.parse(msg.toString()); } catch { return; }
    if (!m || m.app !== "ai-director") return;
    const isNew = !beacons.has(rinfo.address);
    beacons.set(rinfo.address, { port: Number(m.port) || GAME_PORT, game: m.game, device: m.device, seen: Date.now() });
    if (isNew) log(`beacon from ${m.device || "headset"} (${m.game || "game"}) at ${rinfo.address}`);
  });
  udp.on("error", (e) => log(`can't listen for Wi-Fi beacons on UDP ${BEACON_PORT}: ${e.message}`));
  try { udp.bind(BEACON_PORT); } catch (e) { log("beacon socket: " + e.message); }

  let searching = false;
  async function searchOnce() {
    if (stopped || current || searching) return;
    searching = true;
    try {
      const candidates = [];
      const usb = await refreshUsb();
      for (const { serial, localPort } of usb) candidates.push({ via: "usb", host: "127.0.0.1", port: localPort, serial });
      if (manual) candidates.push({ via: "manual", host: manual.host, port: manual.port });
      for (const [ip, b] of beacons) if (Date.now() - b.seen < 8000) candidates.push({ via: "wifi", host: ip, port: b.port });
      candidates.push({ via: "editor", host: "127.0.0.1", port: GAME_PORT });
      candidates.sort((a, b) => PRIORITY[a.via] - PRIORITY[b.via]);
      for (const c of candidates) {
        const status = await probe(c.host, c.port);
        if (status) { connect(c, status); break; }
      }
      updateHint(usb);
    } finally { searching = false; }
  }
  const searchTimer = setInterval(searchOnce, 1000);
  setImmediate(searchOnce);

  // adb: list headsets, forward each one's port 8090 to a local port
  let adbBusy = false, lastAdbOk = true;
  function refreshUsb() {
    return new Promise((resolve) => {
      if (!link.adb || adbBusy) return resolve(usbList());
      adbBusy = true;
      execFile(link.adb, ["devices"], { timeout: 4000 }, async (err, stdout) => {
        adbBusy = false;
        if (err) { if (lastAdbOk) log("adb devices failed: " + err.message.split("\n")[0]); lastAdbOk = false; link.usbDevices = []; return resolve([]); }
        lastAdbOk = true;
        // skip "* daemon started" lines that some adb versions print first
        const lines = String(stdout).split("\n"), head = lines.findIndex((l) => l.startsWith("List of devices"));
        link.usbDevices = lines.slice(head + 1).map((l) => l.trim().split(/\s+/)).filter((p) => p[0] && p[1] && !p[0].startsWith("*")).map(([serial, state]) => ({ serial, state }));
        for (const d of link.usbDevices) {
          if (d.state !== "device" || forwards.has(d.serial)) continue;
          const localPort = USB_PORT_BASE + forwards.size;
          const ok = await adb(["-s", d.serial, "forward", `tcp:${localPort}`, `tcp:${GAME_PORT}`]);
          if (ok) { forwards.set(d.serial, localPort); log(`USB headset ${d.serial}: port ${GAME_PORT} forwarded to 127.0.0.1:${localPort}`); }
        }
        for (const serial of [...forwards.keys()]) if (!link.usbDevices.some((d) => d.serial === serial && d.state === "device")) forwards.delete(serial);
        resolve(usbList());
      });
    });
  }
  const usbList = () => [...forwards].map(([serial, localPort]) => ({ serial, localPort }));
  function adb(args) {
    return new Promise((resolve) => execFile(link.adb, args, { timeout: 5000 }, (err, _o, stderr) => {
      if (err) log(`adb ${args.join(" ")} failed: ${(stderr || err.message).toString().trim().split("\n")[0]}`);
      resolve(!err);
    }));
  }
  function updateHint(usb) {
    const unauthorized = link.usbDevices.some((d) => d.state === "unauthorized");
    const prev = link.hint;
    link.hint = unauthorized ? "A headset is plugged in but USB debugging isn't allowed yet. Put the headset on and accept the \"Allow USB debugging\" prompt."
      : usb.length ? "Headset found over USB. Start NorthStar on the headset."
      : [...beacons.values()].some((b) => Date.now() - b.seen < 8000) ? "Headset seen on Wi-Fi. Waiting for it to answer…"
      : "Start NorthStar on the headset (USB cable or the same Wi-Fi), or press Play in Unity.";
    if (prev !== link.hint && link.state === "searching") hooks.onLink && hooks.onLink(snapshot());
  }

  // ---------------------------------------------------------------- connection
  function connect(c, status) {
    current = { ...c, key: `${c.via}:${c.host}:${c.port}` };
    link.state = "connected"; link.via = c.via; link.host = c.host; link.port = c.port;
    link.game = status.game || "Game"; link.device = status.device === true ? (status.deviceName || "Headset") : status.device === false ? "Unity editor" : null;
    link.label = labelFor(c, status);
    link.hint = "";
    lastStatus = null; lastFreshAt = Date.now();
    log(`connected to ${link.game} on ${link.label} (${c.host}:${c.port})`);
    handleStatus(status);
    openEvents();
    for (const f of feeds) { f.unsupported = false; if (f.subs > 0) openFeed(f); }
    hooks.onLink && hooks.onLink(snapshot(), true);
  }
  function labelFor(c, s) {
    if (c.via === "usb") return `${s.deviceName || "Quest"} · USB`;
    if (c.via === "wifi") return `${s.deviceName || "Quest"} · Wi-Fi ${c.host}`;
    if (c.via === "manual") return `${s.device === false ? "Unity editor" : s.deviceName || "Headset"} · ${c.host}`;
    return s.device === true ? `${s.deviceName || "Device"} · local` : "Unity editor · this computer";
  }
  function disconnect(why) {
    if (!current) return;
    log(`lost the game (${why}); searching again`);
    current = null;
    statusReq && statusReq.destroy(); statusReq = null;
    clearInterval(pollTimer); pollTimer = null;
    for (const f of feeds) closeFeed(f);
    link.state = "searching"; link.via = link.host = link.port = null; link.label = ""; link.statusMode = null;
    lastStatus = null;
    hooks.onLink && hooks.onLink(snapshot());
    setImmediate(searchOnce);
  }

  function openEvents() {
    const c = current;
    const req = http.get({ host: c.host, port: c.port, path: "/events", agent: false, headers: { Accept: "text/event-stream" } }, (res) => {
      if (c !== current) return res.destroy();
      if (res.statusCode === 404) { res.resume(); startPolling(); return; } // older game build
      if (res.statusCode !== 200) { res.resume(); return disconnect("events " + res.statusCode); }
      link.statusMode = "events";
      res.setEncoding("utf8");
      let buf = "";
      res.on("data", (chunk) => {
        buf += chunk;
        let i;
        while ((i = buf.indexOf("\n\n")) >= 0) {
          const block = buf.slice(0, i); buf = buf.slice(i + 2);
          lastStatusAt = Date.now();
          const data = block.split("\n").filter((l) => l.startsWith("data:")).map((l) => l.slice(5).trimStart()).join("\n");
          if (!data) continue; // ": paused" keep-alive
          let s; try { s = JSON.parse(data); } catch { continue; }
          handleStatus(s);
        }
        if (buf.length > 1e6) buf = "";
      });
      res.on("end", () => c === current && disconnect("game closed the connection"));
      res.on("error", () => c === current && disconnect("connection error"));
    });
    req.on("error", () => c === current && disconnect("can't reach the game"));
    req.setTimeout(6000, () => req.destroy(new Error("timeout"))); // no bytes for 6 s (keep-alives come every 2 s)
    statusReq = req;
    lastStatusAt = Date.now();
  }
  function startPolling() {
    link.statusMode = "poll";
    log("this game build has no live status push (/events); polling /status. Rebuild the APK for the five camera previews.");
    let fails = 0;
    clearInterval(pollTimer);
    const c = current;
    pollTimer = setInterval(async () => {
      if (c !== current) return clearInterval(pollTimer);
      const s = await probe(c.host, c.port, 1500);
      if (c !== current) return;
      if (s) { fails = 0; lastStatusAt = Date.now(); handleStatus(s); } else if (++fails >= 4) disconnect("stopped answering");
    }, 250);
  }

  // A status message. Detect cuts, pauses, and pass everything on.
  function handleStatus(s) {
    const prev = lastStatus;
    const fresh = !prev || s.t !== prev.t || s.frame !== prev.frame || s.shotSeconds !== prev.shotSeconds;
    if (fresh) lastFreshAt = Date.now();
    lastStatus = s;
    if (link.state === "paused" && fresh) { link.state = "connected"; log("game resumed"); hooks.onLink && hooks.onLink(snapshot()); }
    if (prev && (s.live !== prev.live || (s.cuts || 0) > (prev.cuts || 0))) {
      hooks.onCut && hooks.onCut({ from: prev.live, to: s.live, toName: s.liveName, reason: s.reason, mode: s.mode, confidence: s.confidence, t: Date.now() });
    }
    if (prev && prev.mode !== s.mode) hooks.onMode && hooks.onMode(s.mode, s.reason);
    hooks.onDirector && hooks.onDirector(s);
  }
  // paused = the game stopped updating (headset taken off, app in the background) but the connection is still there
  const pauseTimer = setInterval(() => {
    if (!current) return;
    if (link.state === "connected" && Date.now() - lastFreshAt > 2500) { link.state = "paused"; log("game paused (headset off or app in the background)"); hooks.onLink && hooks.onLink(snapshot()); }
    if (link.statusMode === "events" && Date.now() - lastStatusAt > 7000) disconnect("no data for 7 s");
  }, 500);

  // ---------------------------------------------------------------- video feeds
  function subscribe(index, delta) {
    const f = feeds[index]; if (!f) return;
    f.subs = Math.max(0, f.subs + delta);
    if (f.subs > 0 && !f.req && current) openFeed(f);
    if (f.subs === 0) closeFeed(f);
  }
  function openFeed(f) {
    if (f.req || !current || f.unsupported) return;
    clearTimeout(f.retry); f.retry = null;
    const c = current;
    const req = http.get({ host: c.host, port: c.port, path: f.path, agent: false }, (res) => {
      if (res.statusCode === 404) {
        res.resume(); f.req = null; f.unsupported = true;
        hooks.onFeedState && hooks.onFeedState(f.index, "unsupported");
        return;
      }
      if (res.statusCode !== 200) { res.resume(); return retryFeed(f, c); }
      hooks.onFeedState && hooks.onFeedState(f.index, "live");
      let buf = Buffer.alloc(0);
      res.on("data", (chunk) => {
        buf = buf.length ? Buffer.concat([buf, chunk]) : chunk;
        for (;;) {
          const h = buf.indexOf("\r\n\r\n");
          if (h < 0) { if (buf.length > 4096 && buf.indexOf("--frame") < 0) buf = Buffer.alloc(0); break; }
          const header = buf.subarray(0, h).toString("latin1");
          const m = /content-length:\s*(\d+)/i.exec(header);
          if (!m) { buf = buf.subarray(h + 4); continue; }
          const len = Number(m[1]), start = h + 4;
          if (buf.length < start + len) break;
          const jpeg = Buffer.from(buf.subarray(start, start + len));
          buf = buf.subarray(start + len);
          while (buf.length && (buf[0] === 13 || buf[0] === 10)) buf = buf.subarray(1);
          f.frames++; f.bytes += jpeg.length; f.lastFrameAt = Date.now();
          hooks.onFrame && hooks.onFrame(f.index, jpeg);
        }
      });
      res.on("end", () => retryFeed(f, c));
      res.on("error", () => retryFeed(f, c));
    });
    req.on("error", () => retryFeed(f, c));
    f.req = req;
  }
  function retryFeed(f, c) {
    if (f.req) { f.req.destroy(); f.req = null; }
    if (c !== current || f.subs === 0 || f.retry) return;
    f.retry = setTimeout(() => { f.retry = null; openFeed(f); }, 1000);
  }
  function closeFeed(f) {
    clearTimeout(f.retry); f.retry = null;
    if (f.req) { f.req.destroy(); f.req = null; }
  }
  const statsTimer = setInterval(() => {
    for (const f of feeds) {
      f.fps = f.frames; f.kbps = Math.round((f.bytes * 8) / 1000); f.frames = 0; f.bytes = 0;
    }
  }, 1000);

  // ---------------------------------------------------------------- commands
  function command(pathAndQuery) {
    if (!current) return Promise.resolve(false);
    const c = current;
    return new Promise((resolve) => {
      const req = http.get({ host: c.host, port: c.port, path: pathAndQuery, agent: false, timeout: 2000 }, (res) => { res.resume(); resolve(res.statusCode === 200); });
      req.on("timeout", () => req.destroy());
      req.on("error", () => resolve(false));
    });
  }

  function setManual(address) {
    manual = parseAddress(address);
    log(manual ? `will try ${manual.host}:${manual.port}` : "manual headset address cleared");
    if (current && current.via !== "usb" && manual && current.host !== manual.host) disconnect("switching to " + manual.host);
    setImmediate(searchOnce);
    return !!manual || !address;
  }

  function snapshot() {
    return {
      state: link.state, via: link.via, host: link.host, port: link.port, label: link.label, game: link.game, device: link.device,
      statusMode: link.statusMode, hint: link.hint, adb: !!link.adb, manual: manual ? `${manual.host}:${manual.port}` : "",
      usb: link.usbDevices, wifi: [...beacons].filter(([, b]) => Date.now() - b.seen < 8000).map(([ip, b]) => ({ ip, device: b.device, game: b.game })),
      isDevice: lastStatus ? lastStatus.device === true : null,
    };
  }

  return {
    snapshot,
    status: () => lastStatus,
    feeds: () => feeds.map((f) => ({ id: f.id, subs: f.subs, fps: f.fps, kbps: f.kbps, live: !!f.req && Date.now() - f.lastFrameAt < 2000, unsupported: f.unsupported })),
    feedCount: FEEDS.length,
    subscribe,
    select: (shot) => command(`/select?shot=${Number(shot) | 0}`),
    auto: () => command("/auto"),
    setManual,
    stop() { stopped = true; clearInterval(searchTimer); clearInterval(pauseTimer); clearInterval(statsTimer); clearInterval(pollTimer); try { udp.close(); } catch {} disconnect("bridge stopping"); },
  };
}

// GET /status with a short timeout; resolves to the parsed JSON if it looks like the AI Director, else null.
function probe(host, port, timeout = 900) {
  return new Promise((resolve) => {
    const req = http.get({ host, port, path: "/status", agent: false, timeout }, (res) => {
      if (res.statusCode !== 200) { res.resume(); return resolve(null); }
      let body = "";
      res.setEncoding("utf8");
      res.on("data", (c) => { body += c; if (body.length > 1e5) req.destroy(); });
      res.on("end", () => { try { const s = JSON.parse(body); resolve(s && typeof s === "object" && "liveName" in s ? s : null); } catch { resolve(null); } });
    });
    req.on("timeout", () => req.destroy());
    req.on("error", () => resolve(null));
  });
}

function parseAddress(text) {
  text = String(text || "").trim().replace(/^https?:\/\//, "").replace(/\/.*$/, "");
  if (!text) return null;
  const m = /^([A-Za-z0-9.\-]+|\[[0-9a-fA-F:]+\])(?::(\d+))?$/.exec(text);
  return m ? { host: m[1].replace(/^\[|\]$/g, ""), port: Number(m[2] || GAME_PORT) } : null;
}

// adb: ADB env, PATH, Android SDK, Homebrew, and the SDK bundled with any Unity editor installed through Unity Hub.
function findAdb() {
  const exe = process.platform === "win32" ? "adb.exe" : "adb";
  const list = [];
  if (process.env.ADB) list.push(process.env.ADB);
  for (const dir of (process.env.PATH || "").split(path.delimiter)) if (dir) list.push(path.join(dir, exe));
  const home = os.homedir();
  list.push(path.join(home, "Library/Android/sdk/platform-tools", exe), path.join(home, "Android/Sdk/platform-tools", exe),
    path.join(process.env.LOCALAPPDATA || "", "Android/Sdk/platform-tools", exe), "/opt/homebrew/bin/adb", "/usr/local/bin/adb");
  if (process.env.ANDROID_HOME) list.push(path.join(process.env.ANDROID_HOME, "platform-tools", exe));
  const hubs = process.platform === "darwin" ? ["/Applications/Unity/Hub/Editor"]
    : process.platform === "win32" ? ["C:\\Program Files\\Unity\\Hub\\Editor"] : [path.join(home, "Unity/Hub/Editor")];
  for (const hub of hubs) {
    let versions = [];
    try { versions = fs.readdirSync(hub).sort().reverse(); } catch {}
    for (const v of versions) {
      list.push(path.join(hub, v, "PlaybackEngines/AndroidPlayer/SDK/platform-tools", exe));
      list.push(path.join(hub, v, "Unity.app/Contents/PlaybackEngines/AndroidPlayer/SDK/platform-tools", exe));
      list.push(path.join(hub, v, "Editor/Data/PlaybackEngines/AndroidPlayer/SDK/platform-tools", exe));
    }
  }
  return list.find((p) => { try { return p && fs.statSync(p).isFile(); } catch { return false; } }) || null;
}

module.exports = { createHeadsetLink, parseAddress, findAdb, FEEDS };
