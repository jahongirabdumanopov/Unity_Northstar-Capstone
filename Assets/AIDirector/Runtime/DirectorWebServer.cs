// AI Director - watch (and direct) the program feed from any browser.
//
// A tiny HTTP server inside the game. It works the same in the editor and on a standalone headset, which has no
// ffmpeg and no desktop:
//
//   GET /                 viewer page: the live program feed, the AI's current shot and reasoning, shot buttons
//   GET /stream.mjpg      the program feed as MJPEG (plays in any browser <img>, VLC, OBS media source, or ffmpeg -i)
//   GET /snapshot.jpg     the latest program frame
//   GET /shot.mjpg?shot=N live preview of one of the five shots (0 Wide, 1 Over-Shoulder, 2 Close-Up, 3 Cinematic, 4 POV)
//   GET /shot.jpg?shot=N  latest preview frame of that shot
//   GET /status           JSON: live shot, mode, reason, probabilities, signals, view quality
//   GET /events           the same JSON pushed ~10 times a second (Server-Sent Events) - used by the dashboard bridge
//   GET /select?shot=N    operator takes shot N (0-4) - the AI learns from it      GET /auto   hand control back
//
// The director dashboard (ai-multiview-director/ next to Assets/) finds this server by itself: over USB through
// `adb forward`, on Wi-Fi through the UDP beacon below (port 8091), or on localhost while the game plays in the editor.
//
// Cost: frames are only rendered and JPEG-encoded while at least one viewer is connected - the five shot previews only
// while someone watches them. Encoding runs on worker threads; the game thread only queues async GPU readbacks.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace AICameraDirector
{
    public class DirectorWebServer : MonoBehaviour
    {
        public const int DefaultPort = 8090;
        /// <summary>UDP port of the "I am here" beacon the dashboard bridge listens for.</summary>
        public const int BeaconPort = 8091;

        public int Port { get; private set; } = DefaultPort;
        /// <summary>Browsers / bridges watching the program feed.</summary>
        public int StreamClients => Volatile.Read(ref m_program.Clients);
        /// <summary>Browsers / bridges watching any of the five shot previews.</summary>
        public int PreviewClients
        {
            get
            {
                var n = 0;
                foreach (var feed in m_shotFeeds) n += Volatile.Read(ref feed.Clients);
                return n;
            }
        }
        public bool Running => m_running;
        public float Fps = 24;
        public int JpegQuality = 70;
        public int PreviewJpegQuality = 60;
        [Tooltip("Broadcast the server's address on the local network so the dashboard finds the headset without typing an IP.")]
        public bool Beacon = true;

        /// <summary>One MJPEG feed: the latest JPEG plus a one-at-a-time readback/encode pipeline.</summary>
        private sealed class Feed
        {
            public readonly object Lock = new();
            public byte[] Jpeg;
            public int Sequence;
            public int Clients;
            public volatile bool Busy;
            public byte[] Raw;
            public int Width, Height, Quality;
            public int LastCapturedFrame = -1;
        }

        private AIDirector m_director;
        private TcpListener m_listener;
        private Thread m_acceptThread, m_beaconThread;
        private volatile bool m_running;

        private readonly Feed m_program = new();
        private readonly Feed[] m_shotFeeds = CreateShotFeeds();

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> m_commands = new();
        private readonly object m_statusLock = new();
        private string m_statusJson = "{}";
        private int m_statusSequence;
        private int m_eventClients;
        private float m_nextStatus, m_gameFps;
        private string m_gameName = "", m_deviceName = "", m_platform = "";

        private static Feed[] CreateShotFeeds()
        {
            var feeds = new Feed[DirectorConst.ShotCount];
            for (var i = 0; i < feeds.Length; i++) feeds[i] = new Feed();
            return feeds;
        }

        public void Initialise(AIDirector director, int port = DefaultPort)
        {
            m_director = director;
            Port = port;
            m_program.Quality = JpegQuality;
            foreach (var feed in m_shotFeeds) feed.Quality = PreviewJpegQuality;
            m_gameName = director.Adapter != null ? director.Adapter.GameName : Application.productName;
            m_deviceName = SystemInfo.deviceModel;
            m_platform = Application.platform.ToString();
            try
            {
                m_listener = new TcpListener(IPAddress.Any, port);
                m_listener.Start();
                m_running = true;
                m_acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "AIDirector web" };
                m_acceptThread.Start();
                Debug.Log($"[AIDirector] viewer page on http://localhost:{port}/ (also http://<this device's IP>:{port}/)");
                // On the headset, announce ourselves so the dashboard on the computer connects on its own.
                if (Beacon && Application.isMobilePlatform)
                {
                    m_beaconThread = new Thread(BeaconLoop) { IsBackground = true, Name = "AIDirector beacon" };
                    m_beaconThread.Start();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AIDirector] viewer server could not start on port {port}: {e.Message}");
            }
        }

        private void OnEnable() => RenderPipelineManager.endContextRendering += OnEndContextRendering;
        private void OnDisable() => RenderPipelineManager.endContextRendering -= OnEndContextRendering;

        private void OnDestroy()
        {
            m_running = false;
            try { m_listener?.Stop(); } catch { /* ignore */ }
            lock (m_program.Lock) Monitor.PulseAll(m_program.Lock);
            foreach (var feed in m_shotFeeds) lock (feed.Lock) Monitor.PulseAll(feed.Lock);
            lock (m_statusLock) Monitor.PulseAll(m_statusLock);
        }

        // ---------------------------------------------------------------- main thread

        private void Update()
        {
            while (m_commands.TryDequeue(out var command)) Execute(command);
            var dt = Time.unscaledDeltaTime;
            if (dt > 1e-5f) m_gameFps = m_gameFps <= 0 ? 1f / dt : Mathf.Lerp(m_gameFps, 1f / dt, 1f - Mathf.Exp(-3f * dt));
            if (m_director == null || Time.unscaledTime < m_nextStatus) return;
            // ~10 Hz while the dashboard listens, 4 Hz otherwise.
            m_nextStatus = Time.unscaledTime + (Volatile.Read(ref m_eventClients) > 0 ? 0.1f : 0.25f);
            var json = BuildStatus();
            lock (m_statusLock)
            {
                m_statusJson = json;
                m_statusSequence++;
                Monitor.PulseAll(m_statusLock);
            }
        }

        private void Execute(string command)
        {
            if (m_director == null) return;
            if (command == "auto") { m_director.ResumeAuto("viewer page"); return; }
            if (command.StartsWith("select ") && int.TryParse(command.Substring(7), out var shot) && shot >= 0 && shot < DirectorConst.ShotCount)
                m_director.OperatorSelect((ShotId)shot);
        }

        private void OnEndContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (!m_running || m_director == null || m_director.Rig == null) return;
            var rig = m_director.Rig;
            var frame = Time.frameCount;

            // Program: only frames the program camera actually rendered (on the headset it renders at a capped rate).
            if (StreamClients > 0 && rig.ProgramRenderedFrame == frame) Capture(m_program, rig.ProgramTexture, frame);

            // Shot previews: each one when its preview camera rendered this frame and someone is watching it.
            for (var k = 0; k < m_shotFeeds.Length && k < rig.Shots.Count; k++)
            {
                var feed = m_shotFeeds[k];
                var shot = rig.Shots[k];
                if (shot == null || Volatile.Read(ref feed.Clients) == 0 || shot.PreviewRenderedFrame != frame) continue;
                Capture(feed, shot.Preview, frame);
            }
        }

        private void Capture(Feed feed, RenderTexture rt, int frame)
        {
            if (rt == null || feed.Busy || feed.LastCapturedFrame == frame) return;
            feed.LastCapturedFrame = frame;
            feed.Busy = true;
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, request => OnReadback(feed, request));
        }

        private void OnReadback(Feed feed, AsyncGPUReadbackRequest request)
        {
            if (!m_running || request.hasError) { feed.Busy = false; return; }
            var data = request.GetData<byte>();
            feed.Width = request.width;
            feed.Height = request.height;
            if (feed.Raw == null || feed.Raw.Length != data.Length) feed.Raw = new byte[data.Length];
            data.CopyTo(feed.Raw);
            ThreadPool.QueueUserWorkItem(_ => Encode(feed));
        }

        private static void Encode(Feed feed)
        {
            try
            {
                var jpeg = ImageConversion.EncodeArrayToJPG(feed.Raw, GraphicsFormat.R8G8B8A8_UNorm, (uint)feed.Width, (uint)feed.Height, 0, feed.Quality);
                lock (feed.Lock)
                {
                    feed.Jpeg = jpeg;
                    feed.Sequence++;
                    Monitor.PulseAll(feed.Lock);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AIDirector] JPEG encode failed: " + e.Message);
            }
            finally
            {
                feed.Busy = false;
            }
        }

        private string BuildStatus()
        {
            var d = m_director;
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(1400);
            sb.Append("{\"v\":2,\"game\":").Append(Json(m_gameName));
            sb.Append(",\"t\":").Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            sb.Append(",\"frame\":").Append(Time.frameCount);
            sb.Append(",\"fps\":").Append(m_gameFps.ToString("0.0", inv));
            sb.Append(",\"device\":").Append(d.DeviceMode ? "true" : "false");
            sb.Append(",\"deviceName\":").Append(Json(m_deviceName));
            sb.Append(",\"platform\":").Append(Json(m_platform));
            sb.Append(",\"hasSubject\":").Append(d.Frame.HasSubject ? "true" : "false");
            sb.Append(",\"loading\":").Append(d.Frame.Loading ? "true" : "false");
            sb.Append(",\"mode\":").Append(Json(d.Mode == DirectorMode.Auto ? "auto" : "operator"));
            sb.Append(",\"live\":").Append((int)d.Live);
            sb.Append(",\"liveName\":").Append(Json(d.Live.Name()));
            sb.Append(",\"aiPick\":").Append((int)d.AiPick);
            sb.Append(",\"reason\":").Append(Json(d.LastReason));
            sb.Append(",\"confidence\":").Append(d.Confidence.ToString("0.###", inv));
            sb.Append(",\"shotSeconds\":").Append((Time.unscaledTime - d.LiveSince).ToString("0.0", inv));
            sb.Append(",\"session\":").Append(d.SessionTime.ToString("0.0", inv));
            sb.Append(",\"cuts\":").Append(d.CutCount);
            sb.Append(",\"trainedSamples\":").Append(d.Model.TrainedSamples);
            sb.Append(",\"learning\":").Append(d.LearningEnabled ? "true" : "false");
            sb.Append(",\"agreement\":").Append(float.IsNaN(d.Agreement) ? "null" : d.Agreement.ToString("0.###", inv));
            sb.Append(",\"viewers\":").Append(StreamClients);
            sb.Append(",\"previewViewers\":").Append(PreviewClients);
            sb.Append(",\"previews\":").Append(d.Rig.RenderPreviews ? "true" : "false");
            sb.Append(",\"shots\":[");
            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                if (k > 0) sb.Append(',');
                var shot = d.Rig.Shots[k];
                sb.Append("{\"name\":").Append(Json(((ShotId)k).Name()))
                  .Append(",\"key\":").Append(Json(((ShotId)k).Key()))
                  .Append(",\"p\":").Append(d.Probabilities[k].ToString("0.###", inv))
                  .Append(",\"visible\":").Append(shot.SubjectVisible ? "true" : "false")
                  .Append(",\"hands\":").Append(shot.FocusVisible ? "true" : "false")
                  .Append(",\"framing\":").Append(shot.Framing.ToString("0.##", inv))
                  .Append(",\"fov\":").Append(shot.Profile.FieldOfView.ToString("0", inv)).Append('}');
            }
            sb.Append("],\"signals\":{");
            var names = DirectorConst.SignalNames();
            for (var i = 0; i < names.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Json(names[i])).Append(':').Append(d.Frame.Signals[i].ToString("0.###", inv));
            }
            sb.Append("}}");
            return sb.ToString();
        }

        private static string Json(string s) =>
            "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ") + "\"";

        // ---------------------------------------------------------------- network threads

        private void AcceptLoop()
        {
            while (m_running)
            {
                TcpClient client;
                try { client = m_listener.AcceptTcpClient(); }
                catch { if (!m_running) return; continue; }
                var thread = new Thread(() => Serve(client)) { IsBackground = true, Name = "AIDirector client" };
                thread.Start();
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.SendTimeout = 5000;
                var stream = client.GetStream();
                var path = ReadRequestPath(stream);
                if (path == null) return;

                var query = "";
                var q = path.IndexOf('?');
                if (q >= 0) { query = path.Substring(q + 1); path = path.Substring(0, q); }

                switch (path)
                {
                    case "/":
                    case "/index.html":
                        Respond(stream, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(ViewerPage));
                        break;
                    case "/stream.mjpg":
                        StreamMjpeg(stream, m_program);
                        break;
                    case "/snapshot.jpg":
                        ServeSnapshot(stream, m_program);
                        break;
                    case "/shot.mjpg":
                    case "/shot.jpg":
                    {
                        var feed = ShotFeed(ParseQuery(query, "shot"));
                        if (feed == null) Respond(stream, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("shot must be 0-4"));
                        else if (path == "/shot.mjpg") StreamMjpeg(stream, feed);
                        else ServeSnapshot(stream, feed);
                        break;
                    }
                    case "/status":
                        string json;
                        lock (m_statusLock) json = m_statusJson;
                        Respond(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(json));
                        break;
                    case "/events":
                        StreamEvents(stream);
                        break;
                    case "/select":
                        var shot = ParseQuery(query, "shot");
                        m_commands.Enqueue("select " + shot);
                        Respond(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"));
                        break;
                    case "/auto":
                        m_commands.Enqueue("auto");
                        Respond(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"));
                        break;
                    default:
                        Respond(stream, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("not found"));
                        break;
                }
            }
            catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException)
            {
                // viewer closed the tab
            }
            finally
            {
                client.Close();
            }
        }

        private Feed ShotFeed(string value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var k) && k >= 0 && k < m_shotFeeds.Length ? m_shotFeeds[k] : null;

        private void StreamMjpeg(NetworkStream stream, Feed feed)
        {
            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n" +
                "Cache-Control: no-cache, no-store\r\nPragma: no-cache\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            Interlocked.Increment(ref feed.Clients);
            try
            {
                var last = -1;
                while (m_running)
                {
                    byte[] jpeg;
                    lock (feed.Lock)
                    {
                        while (m_running && feed.Sequence == last) Monitor.Wait(feed.Lock, 1000);
                        if (!m_running) return;
                        jpeg = feed.Jpeg;
                        last = feed.Sequence;
                    }
                    if (jpeg == null) continue;
                    var part = Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");
                    stream.Write(part, 0, part.Length);
                    stream.Write(jpeg, 0, jpeg.Length);
                    stream.Write(s_crlf, 0, 2);
                }
            }
            finally
            {
                Interlocked.Decrement(ref feed.Clients);
            }
        }

        private void ServeSnapshot(NetworkStream stream, Feed feed)
        {
            // Ask for frames for a moment if nobody is streaming, then return the newest one.
            Interlocked.Increment(ref feed.Clients);
            try
            {
                byte[] jpeg;
                lock (feed.Lock)
                {
                    var start = feed.Sequence;
                    var deadline = DateTime.UtcNow.AddSeconds(3);
                    while (m_running && (feed.Jpeg == null || feed.Sequence == start) && DateTime.UtcNow < deadline) Monitor.Wait(feed.Lock, 200);
                    jpeg = feed.Jpeg;
                }
                if (jpeg == null) Respond(stream, "503 Service Unavailable", "text/plain", Encoding.UTF8.GetBytes("no frame yet"));
                else Respond(stream, "200 OK", "image/jpeg", jpeg);
            }
            finally
            {
                Interlocked.Decrement(ref feed.Clients);
            }
        }

        /// <summary>Server-Sent Events: the status JSON every time it changes, a keep-alive comment while the game is paused.</summary>
        private void StreamEvents(NetworkStream stream)
        {
            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache, no-store\r\n" +
                "Access-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            Interlocked.Increment(ref m_eventClients);
            try
            {
                var last = -1;
                while (m_running)
                {
                    string json = null;
                    lock (m_statusLock)
                    {
                        if (m_statusSequence == last) Monitor.Wait(m_statusLock, 2000);
                        if (!m_running) return;
                        if (m_statusSequence != last)
                        {
                            json = m_statusJson;
                            last = m_statusSequence;
                        }
                    }
                    // No new status for 2 s: the game is paused (headset off) - say we are still here.
                    var bytes = Encoding.UTF8.GetBytes(json != null ? "data: " + json + "\n\n" : ": paused\n\n");
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            finally
            {
                Interlocked.Decrement(ref m_eventClients);
            }
        }

        /// <summary>Every 2 s: a small UDP broadcast "the AI Director is at this address". The dashboard bridge listens for it.</summary>
        private void BeaconLoop()
        {
            try
            {
                using var udp = new UdpClient { EnableBroadcast = true };
                var message = Encoding.UTF8.GetBytes(
                    "{\"app\":\"ai-director\",\"v\":2,\"game\":" + Json(m_gameName) + ",\"port\":" + Port + ",\"device\":" + Json(m_deviceName) + "}");
                var everyone = new IPEndPoint(IPAddress.Broadcast, BeaconPort);
                while (m_running)
                {
                    try { udp.Send(message, message.Length, everyone); } catch { /* no Wi-Fi right now */ }
                    // Some networks drop 255.255.255.255; also send to this subnet's broadcast address (assumes a /24).
                    var ip = DirectorAddressPopup.LocalIPv4();
                    if (ip != null && IPAddress.TryParse(ip, out var address))
                    {
                        var b = address.GetAddressBytes();
                        b[3] = 255;
                        try { udp.Send(message, message.Length, new IPEndPoint(new IPAddress(b), BeaconPort)); } catch { /* ignore */ }
                    }
                    for (var i = 0; i < 20 && m_running; i++) Thread.Sleep(100);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AIDirector] network beacon stopped: " + e.Message);
            }
        }

        private static readonly byte[] s_crlf = { 13, 10 };

        private static string ReadRequestPath(NetworkStream stream)
        {
            var buffer = new byte[4096];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read <= 0) return null;
                total += read;
                var text = Encoding.ASCII.GetString(buffer, 0, total);
                if (text.Contains("\r\n\r\n") || text.Contains("\n\n"))
                {
                    var firstLine = text.Substring(0, text.IndexOf('\n')).Trim();
                    var parts = firstLine.Split(' ');
                    return parts.Length >= 2 && parts[0] == "GET" ? parts[1] : null;
                }
            }
            return null;
        }

        private static string ParseQuery(string query, string key)
        {
            foreach (var pair in query.Split('&'))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0 && pair.Substring(0, eq) == key) return Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
            return "";
        }

        private static void Respond(NetworkStream stream, string status, string type, byte[] body)
        {
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-cache\r\n" +
                "Access-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            stream.Write(body, 0, body.Length);
        }

        // ---------------------------------------------------------------- viewer page

        private const string ViewerPage = @"<!doctype html>
<html lang=""en""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>AI Director - Live</title>
<style>
:root{--bg:#0d0f12;--panel:#171a1f;--text:#e8eaed;--muted:#8a9099;--live:#e5484d;--ai:#3fb950;--op:#f0b429;--bar:#4aa3ff}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:14px/1.4 -apple-system,BlinkMacSystemFont,""Segoe UI"",sans-serif}
header{display:flex;align-items:center;gap:12px;padding:10px 16px;border-bottom:1px solid #222}
h1{font-size:15px;margin:0;font-weight:600}.badge{padding:2px 8px;border-radius:4px;font-weight:700;font-size:12px}
.live{background:var(--live);color:#fff}#mode{margin-left:auto}
main{display:grid;grid-template-columns:minmax(0,1fr) 300px;gap:16px;padding:16px}
@media(max-width:900px){main{grid-template-columns:1fr}}
.feed{position:relative;background:#000;border-radius:6px;overflow:hidden;aspect-ratio:16/9;display:flex;align-items:center;justify-content:center}
#paused{position:absolute;inset:0;display:none;align-items:center;justify-content:center;text-align:center;background:rgba(0,0,0,.72);padding:20px;font-size:15px}
.feed img{width:100%;height:100%;object-fit:contain}
aside{background:var(--panel);border-radius:6px;padding:14px}
.row{color:var(--muted);margin:2px 0}.row b{color:var(--text)}
.shots{display:grid;grid-template-columns:1fr 1fr;gap:8px;margin:14px 0}.shots button:last-child:nth-child(odd){grid-column:span 2}
button{background:#232830;color:var(--text);border:1px solid #333a44;border-radius:5px;padding:9px 6px;font:inherit;cursor:pointer;text-align:left}
button:hover{border-color:#556}button.on{border-color:var(--live);box-shadow:inset 0 0 0 1px var(--live)}
button .p{display:block;height:4px;background:var(--bar);border-radius:2px;margin-top:6px;transition:width .3s}
#auto{width:100%;text-align:center}
.sig{display:grid;grid-template-columns:90px 1fr;align-items:center;gap:8px;margin:3px 0;color:var(--muted);font-size:12px}
.sig div{height:6px;background:#2a2f37;border-radius:3px}.sig span{display:block;height:6px;background:var(--bar);border-radius:3px}
h2{font-size:12px;text-transform:uppercase;letter-spacing:.06em;color:var(--muted);margin:16px 0 6px}
</style></head><body>
<header><span class=""badge live"">LIVE</span><h1 id=""game"">AI Director</h1><span id=""mode"" class=""badge"">-</span></header>
<main><div class=""feed""><img id=""feed"" src=""/stream.mjpg"" alt=""Program feed""><div id=""paused"">Paused &mdash; the game pauses while the headset is off or the app is in the background.<br>Waiting for the headset&hellip;</div></div>
<aside><div class=""row"">On air: <b id=""live"">-</b> <span id=""dur""></span></div>
<div class=""row"">Why: <b id=""why"">-</b></div><div class=""row"">AI confidence: <b id=""conf"">-</b></div>
<div class=""shots"" id=""shots""></div><button id=""auto"" onclick=""fetch('/auto')"">Let the AI direct (0)</button>
<h2>What the AI sees</h2><div id=""sigs""></div>
<div class=""row"" style=""margin-top:14px"">Cuts: <b id=""cuts"">0</b> · learned from <b id=""learn"">0</b> operator samples</div></aside></main>
<script>
const shots=document.getElementById('shots');
function pick(k){fetch('/select?shot='+k)}
document.addEventListener('keydown',e=>{if(e.key>='1'&&e.key<='5')pick(+e.key-1);if(e.key==='0')fetch('/auto')});
let fails=0;const feed=document.getElementById('feed'),paused=document.getElementById('paused');
feed.onerror=()=>setTimeout(()=>feed.src='/stream.mjpg?'+Date.now(),1000);
async function tick(){try{const s=await (await fetch('/status',{cache:'no-store'})).json();
if(fails>=3)feed.src='/stream.mjpg?'+Date.now();fails=0;paused.style.display='none';
document.getElementById('game').textContent=s.game+' · AI Director';
const m=document.getElementById('mode');m.textContent=s.mode==='auto'?'AI DIRECTING':'OPERATOR';m.style.background=s.mode==='auto'?'var(--ai)':'var(--op)';m.style.color='#000';
document.getElementById('live').textContent=s.liveName;document.getElementById('dur').textContent='('+s.shotSeconds+'s)';
document.getElementById('why').textContent=s.reason;document.getElementById('conf').textContent=Math.round(s.confidence*100)+'%';
document.getElementById('cuts').textContent=s.cuts;document.getElementById('learn').textContent=s.trainedSamples;
shots.innerHTML=s.shots.map((x,k)=>`<button class=""${k===s.live?'on':''}"" onclick=""pick(${k})"">${k+1}. ${x.name}${x.visible?'':' ·  hidden'}<span class=""p"" style=""width:${Math.round(x.p*100)}%""></span></button>`).join('');
document.getElementById('sigs').innerHTML=Object.entries(s.signals).map(([k,v])=>`<div class=""sig"">${k}<div><span style=""width:${Math.round(v*100)}%""></span></div></div>`).join('');
}catch(e){if(++fails>=3)paused.style.display='flex'}setTimeout(tick,fails>=3?1500:400)}tick();
</script></body></html>";
    }
}
