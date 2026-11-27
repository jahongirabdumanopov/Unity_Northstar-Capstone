// Minimal WebSocket server (RFC 6455) with the small part of the "ws" package API the bridge uses.
// Built in so the bridge needs no `npm install`: it can start straight from Unity or a double-click, offline.
//
//   const wss = new WebSocketServer({ server });          // attaches to an http.Server
//   wss.on("connection", (ws, req) => { ws.on("message", (buf, isBinary) => …); ws.send("text" | Buffer); });
//   ws.ping(); ws.on("pong"); ws.close(code, reason); ws.terminate(); ws.bufferedAmount; ws.readyState === ws.OPEN
"use strict";
const crypto = require("crypto");
const { EventEmitter } = require("events");

const GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
const MAX_MESSAGE = 1 << 20; // pages only send small JSON

class WebSocket extends EventEmitter {
  constructor(socket, head) {
    super();
    this.CONNECTING = 0; this.OPEN = 1; this.CLOSING = 2; this.CLOSED = 3;
    this.readyState = this.OPEN;
    this._socket = socket;
    this._buf = head && head.length ? Buffer.from(head) : Buffer.alloc(0);
    this._frag = null; this._fragOp = 0;
    socket.setNoDelay(true);
    socket.on("data", (d) => { this._buf = this._buf.length ? Buffer.concat([this._buf, d]) : d; this._parse(); });
    socket.on("close", () => this._closed());
    socket.on("error", () => this._closed());
    socket.on("end", () => this._closed());
    if (this._buf.length) setImmediate(() => this._parse());
  }
  get bufferedAmount() { return this._socket.writableLength || 0; }

  send(data) {
    if (this.readyState !== this.OPEN) return;
    const binary = Buffer.isBuffer(data);
    this._write(binary ? 2 : 1, binary ? data : Buffer.from(String(data)));
  }
  ping() { if (this.readyState === this.OPEN) this._write(9, Buffer.alloc(0)); }
  close(code = 1000, reason = "") {
    if (this.readyState !== this.OPEN) return;
    const r = Buffer.from(String(reason).slice(0, 120));
    const p = Buffer.alloc(2 + r.length); p.writeUInt16BE(code, 0); r.copy(p, 2);
    this._write(8, p);
    this.readyState = this.CLOSING;
    setTimeout(() => this.terminate(), 1000).unref();
  }
  terminate() { try { this._socket.destroy(); } catch {} this._closed(); }

  _write(op, payload) {
    const n = payload.length;
    let h;
    if (n < 126) { h = Buffer.alloc(2); h[1] = n; }
    else if (n < 65536) { h = Buffer.alloc(4); h[1] = 126; h.writeUInt16BE(n, 2); }
    else { h = Buffer.alloc(10); h[1] = 127; h.writeBigUInt64BE(BigInt(n), 2); }
    h[0] = 0x80 | op;
    try { this._socket.cork(); this._socket.write(h); this._socket.write(payload); this._socket.uncork(); } catch { this._closed(); }
  }

  _parse() {
    while (this.readyState === this.OPEN || this.readyState === this.CLOSING) {
      const b = this._buf;
      if (b.length < 2) return;
      const fin = (b[0] & 0x80) !== 0, op = b[0] & 0x0f, masked = (b[1] & 0x80) !== 0;
      let len = b[1] & 0x7f, off = 2;
      if (len === 126) { if (b.length < 4) return; len = b.readUInt16BE(2); off = 4; }
      else if (len === 127) { if (b.length < 10) return; const big = b.readBigUInt64BE(2); if (big > BigInt(MAX_MESSAGE)) return this._fail(1009); len = Number(big); off = 10; }
      if (len > MAX_MESSAGE) return this._fail(1009);
      if (!masked) return this._fail(1002); // browsers always mask
      if (b.length < off + 4 + len) return;
      const mask = b.subarray(off, off + 4);
      const data = Buffer.from(b.subarray(off + 4, off + 4 + len));
      for (let i = 0; i < data.length; i++) data[i] ^= mask[i & 3];
      this._buf = b.subarray(off + 4 + len);
      this._frame(fin, op, data);
    }
  }
  _frame(fin, op, data) {
    if (op === 8) { // close
      if (this.readyState === this.OPEN) { this._write(8, data.subarray(0, 2)); this.readyState = this.CLOSING; }
      try { this._socket.end(); } catch {}
      return;
    }
    if (op === 9) { this._write(10, data); return; } // ping -> pong
    if (op === 10) { this.emit("pong", data); return; }
    if (op === 0) { // continuation
      if (!this._frag) return this._fail(1002);
      this._frag.push(data);
      if (this._frag.reduce((a, c) => a + c.length, 0) > MAX_MESSAGE) return this._fail(1009);
      if (fin) { const all = Buffer.concat(this._frag), bin = this._fragOp === 2; this._frag = null; this.emit("message", all, bin); }
      return;
    }
    if (op === 1 || op === 2) {
      if (!fin) { this._frag = [data]; this._fragOp = op; return; }
      this.emit("message", data, op === 2);
      return;
    }
    this._fail(1002);
  }
  _fail(code) { this.close(code, "protocol error"); this.terminate(); }
  _closed() {
    if (this.readyState === this.CLOSED) return;
    this.readyState = this.CLOSED;
    this.emit("close");
  }
}

class WebSocketServer extends EventEmitter {
  constructor({ server }) {
    super();
    this.clients = new Set();
    server.on("upgrade", (req, socket, head) => {
      const key = req.headers["sec-websocket-key"];
      if (!key || String(req.headers.upgrade || "").toLowerCase() !== "websocket") {
        socket.end("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        return;
      }
      const accept = crypto.createHash("sha1").update(key + GUID).digest("base64");
      socket.write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        `Sec-WebSocket-Accept: ${accept}\r\n\r\n`);
      const ws = new WebSocket(socket, head);
      this.clients.add(ws);
      ws.on("close", () => this.clients.delete(ws));
      this.emit("connection", ws, req);
    });
  }
}

module.exports = { WebSocketServer, WebSocket };
