// AI Director - watch (and direct) the program feed from any browser.
//
// A tiny HTTP server inside the game. It works the same in the editor and on a standalone headset, which has no
// ffmpeg and no desktop:
//
//   GET /              viewer page: the live program feed, the AI's current shot and reasoning, shot buttons
//   GET /stream.mjpg   the program feed as MJPEG (plays in any browser <img>, VLC, OBS media source, or ffmpeg -i)
//   GET /snapshot.jpg  the latest frame
//   GET /audio.pcm     the game's audio mix (16-bit little-endian PCM, rate/channels in X-Sample-Rate / X-Channels headers);
//                      the viewer page plays it through WebAudio when the viewer presses "Sound on"
//   GET /status        JSON: live shot, mode, reason, probabilities, signals
//   GET /select?shot=N operator takes shot N (0-4) - the AI learns from it      GET /auto   hand control back
//
// Quest over USB:  adb forward tcp:8090 tcp:8090  then open http://localhost:8090  (Window > AI Director > Quest >
// Watch Stream does both).  Same Wi-Fi:  http://<headset IP>:8090
//
// Cost: frames are only rendered and JPEG-encoded while at least one viewer is connected. Encoding runs on a
// worker thread; the game thread only queues an async GPU readback.

using System;
using System.Collections.Concurrent;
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

        public int Port { get; private set; } = DefaultPort;
        public int StreamClients => Volatile.Read(ref m_streamClients);
        public bool Running => m_running;
        public float Fps = 24;
        public int JpegQuality = 70;

        private AIDirector m_director;
        private TcpListener m_listener;
        private Thread m_acceptThread;
        private volatile bool m_running;
        private int m_streamClients;

        private readonly ConcurrentQueue<string> m_commands = new();
        private volatile string m_statusJson = "{}";
        private float m_nextStatus;

        // Game audio for viewers who switched sound on. A ring buffer written on Unity's audio thread (no allocation) and
        // read by each audio client thread. The audio tap is only attached to the AudioListener while someone listens.
        private const int AudioRingBytes = 1 << 20; // ~5.5 s of 48 kHz stereo 16-bit
        private readonly byte[] m_audioRing = new byte[AudioRingBytes];
        private readonly object m_audioLock = new();
        private long m_audioWritten;
        private int m_audioClients;
        private volatile int m_audioRate = 48000, m_audioChannels = 2;
        private DirectorWebAudioTap m_audioTap;
        private float m_nextAudioCheck, m_audioIdleSince;

        // Latest JPEG, shared with client threads.
        private readonly object m_frameLock = new();
        private byte[] m_jpeg;
        private int m_sequence;

        // Encoding pipeline: one readback/encode in flight at a time.
        private volatile bool m_busy;
        private byte[] m_raw;
        private int m_width, m_height;
        private int m_lastCapturedFrame = -1;

        public void Initialise(AIDirector director, int port = DefaultPort)
        {
            m_director = director;
            Port = port;
            try
            {
                m_listener = new TcpListener(IPAddress.Any, port);
                m_listener.Start();
                m_running = true;
                m_acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "AIDirector web" };
                m_acceptThread.Start();
                Debug.Log($"[AIDirector] viewer page on http://localhost:{port}/ (also http://<this device's IP>:{port}/)");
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
            RemoveAudioTap();
            try { m_listener?.Stop(); } catch { /* ignore */ }
            lock (m_frameLock) Monitor.PulseAll(m_frameLock);
            lock (m_audioLock) Monitor.PulseAll(m_audioLock);
        }

        // ---------------------------------------------------------------- main thread

        private void Update()
        {
            while (m_commands.TryDequeue(out var command)) Execute(command);
            ManageAudioTap();
            if (m_director == null || Time.unscaledTime < m_nextStatus) return;
            m_nextStatus = Time.unscaledTime + 0.25f;
            m_statusJson = BuildStatus();
        }

        private void ManageAudioTap()
        {
            var now = Time.unscaledTime;
            if (now < m_nextAudioCheck) return;
            m_nextAudioCheck = now + 1.5f;

            var listening = Volatile.Read(ref m_audioClients) > 0;
            if (listening)
            {
                m_audioIdleSince = now;
                var listener = FindAnyObjectByType<AudioListener>();
                if (listener == null) return;
                if (m_audioTap != null && m_audioTap.gameObject == listener.gameObject) return;
                RemoveAudioTap();
                m_audioRate = AudioSettings.outputSampleRate;
                m_audioChannels = AudioSettings.speakerMode == AudioSpeakerMode.Mono ? 1 : 2;
                m_audioTap = listener.gameObject.AddComponent<DirectorWebAudioTap>();
                m_audioTap.Server = this;
            }
            else if (m_audioTap != null && now - m_audioIdleSince > 5f)
            {
                RemoveAudioTap(); // nobody listens: leave the game's audio path exactly as it was
            }
        }

        private void RemoveAudioTap()
        {
            if (m_audioTap == null) return;
            m_audioTap.Server = null;
            Destroy(m_audioTap);
            m_audioTap = null;
        }

        /// <summary>Called on Unity's audio thread by DirectorWebAudioTap with the final mix. Does not allocate.</summary>
        internal void PushAudio(float[] data, int channels)
        {
            var outChannels = m_audioChannels;
            if (channels <= 0 || data == null) return;
            var frames = data.Length / channels;
            lock (m_audioLock)
            {
                var position = m_audioWritten;
                for (var i = 0; i < frames; i++)
                {
                    for (var c = 0; c < outChannels; c++)
                    {
                        var v = data[i * channels + (c < channels ? c : channels - 1)];
                        var s = (short)(v >= 1f ? 32767 : v <= -1f ? -32767 : (int)(v * 32767f));
                        m_audioRing[position & (AudioRingBytes - 1)] = (byte)(s & 0xff);
                        m_audioRing[(position + 1) & (AudioRingBytes - 1)] = (byte)((s >> 8) & 0xff);
                        position += 2;
                    }
                }
                m_audioWritten = position;
                Monitor.PulseAll(m_audioLock);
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
            if (!m_running || StreamClients == 0 || m_busy || m_director == null || m_director.Rig == null) return;
            var rig = m_director.Rig;
            // Only read frames the program camera actually rendered (on the headset it renders at a capped rate).
            if (rig.ProgramRenderedFrame != Time.frameCount || m_lastCapturedFrame == Time.frameCount) return;
            var rt = rig.ProgramTexture;
            if (rt == null) return;
            m_lastCapturedFrame = Time.frameCount;
            m_busy = true;
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, OnReadback);
        }

        private void OnReadback(AsyncGPUReadbackRequest request)
        {
            if (!m_running || request.hasError) { m_busy = false; return; }
            var data = request.GetData<byte>();
            m_width = request.width;
            m_height = request.height;
            if (m_raw == null || m_raw.Length != data.Length) m_raw = new byte[data.Length];
            data.CopyTo(m_raw);
            ThreadPool.QueueUserWorkItem(_ => Encode());
        }

        private void Encode()
        {
            try
            {
                var jpeg = ImageConversion.EncodeArrayToJPG(m_raw, GraphicsFormat.R8G8B8A8_UNorm, (uint)m_width, (uint)m_height, 0, JpegQuality);
                lock (m_frameLock)
                {
                    m_jpeg = jpeg;
                    m_sequence++;
                    Monitor.PulseAll(m_frameLock);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AIDirector] JPEG encode failed: " + e.Message);
            }
            finally
            {
                m_busy = false;
            }
        }

        private string BuildStatus()
        {
            var d = m_director;
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(512);
            sb.Append("{\"game\":").Append(Json(d.Adapter != null ? d.Adapter.GameName : ""));
            sb.Append(",\"mode\":").Append(Json(d.Mode == DirectorMode.Auto ? "auto" : "operator"));
            sb.Append(",\"live\":").Append((int)d.Live);
            sb.Append(",\"liveName\":").Append(Json(d.Live.Name()));
            sb.Append(",\"aiPick\":").Append((int)d.AiPick);
            sb.Append(",\"reason\":").Append(Json(d.LastReason));
            sb.Append(",\"confidence\":").Append(d.Confidence.ToString("0.###", inv));
            sb.Append(",\"shotSeconds\":").Append((Time.unscaledTime - d.LiveSince).ToString("0.0", inv));
            sb.Append(",\"cuts\":").Append(d.CutCount);
            sb.Append(",\"trainedSamples\":").Append(d.Model.TrainedSamples);
            sb.Append(",\"viewers\":").Append(StreamClients);
            sb.Append(",\"shots\":[");
            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                if (k > 0) sb.Append(',');
                var shot = d.Rig.Shots[k];
                sb.Append("{\"name\":").Append(Json(((ShotId)k).Name()))
                  .Append(",\"p\":").Append(d.Probabilities[k].ToString("0.###", inv))
                  .Append(",\"visible\":").Append(shot.SubjectVisible ? "true" : "false").Append('}');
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
                        StreamMjpeg(stream);
                        break;
                    case "/snapshot.jpg":
                        ServeSnapshot(stream);
                        break;
                    case "/audio.pcm":
                        StreamAudio(stream);
                        break;
                    case "/status":
                        Respond(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(m_statusJson));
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

        private void StreamMjpeg(NetworkStream stream)
        {
            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n" +
                "Cache-Control: no-cache, no-store\r\nPragma: no-cache\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            Interlocked.Increment(ref m_streamClients);
            try
            {
                var last = -1;
                while (m_running)
                {
                    byte[] jpeg;
                    lock (m_frameLock)
                    {
                        while (m_running && m_sequence == last) Monitor.Wait(m_frameLock, 1000);
                        if (!m_running) return;
                        jpeg = m_jpeg;
                        last = m_sequence;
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
                Interlocked.Decrement(ref m_streamClients);
            }
        }

        private void StreamAudio(NetworkStream stream)
        {
            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n" +
                $"X-Sample-Rate: {m_audioRate}\r\nX-Channels: {m_audioChannels}\r\n" +
                "Access-Control-Allow-Origin: *\r\nAccess-Control-Expose-Headers: X-Sample-Rate, X-Channels\r\n" +
                "Cache-Control: no-cache, no-store\r\nConnection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            Interlocked.Increment(ref m_audioClients);
            try
            {
                var chunk = new byte[16384];
                var frameBytes = Math.Max(2, m_audioChannels * 2);
                long read;
                lock (m_audioLock) read = Math.Max(0, m_audioWritten - m_audioRate * frameBytes / 5); // start ~0.2 s behind live
                read -= read % frameBytes;
                while (m_running)
                {
                    int count;
                    lock (m_audioLock)
                    {
                        while (m_running && m_audioWritten - read < frameBytes * 256) Monitor.Wait(m_audioLock, 500);
                        if (!m_running) return;
                        // Fell too far behind (slow Wi-Fi): skip ahead to ~0.2 s behind live instead of lagging forever.
                        if (m_audioWritten - read > AudioRingBytes - 65536) read = m_audioWritten - m_audioRate * frameBytes / 5;
                        read -= read % frameBytes;
                        count = (int)Math.Min(chunk.Length, m_audioWritten - read);
                        count -= count % frameBytes;
                        for (var i = 0; i < count; i++) chunk[i] = m_audioRing[(read + i) & (AudioRingBytes - 1)];
                        read += count;
                    }
                    if (count > 0) stream.Write(chunk, 0, count);
                }
            }
            finally
            {
                Interlocked.Decrement(ref m_audioClients);
            }
        }

        private void ServeSnapshot(NetworkStream stream)
        {
            // Ask for frames for a moment if nobody is streaming, then return the newest one.
            Interlocked.Increment(ref m_streamClients);
            try
            {
                byte[] jpeg;
                lock (m_frameLock)
                {
                    var start = m_sequence;
                    var deadline = DateTime.UtcNow.AddSeconds(3);
                    while (m_running && (m_jpeg == null || m_sequence == start) && DateTime.UtcNow < deadline) Monitor.Wait(m_frameLock, 200);
                    jpeg = m_jpeg;
                }
                if (jpeg == null) Respond(stream, "503 Service Unavailable", "text/plain", Encoding.UTF8.GetBytes("no frame yet"));
                else Respond(stream, "200 OK", "image/jpeg", jpeg);
            }
            finally
            {
                Interlocked.Decrement(ref m_streamClients);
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
.live{background:var(--live);color:#fff}#snd{padding:4px 10px}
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
<header><span class=""badge live"">LIVE</span><h1 id=""game"">AI Director</h1><button id=""snd"" onclick=""toggleSound()"" style=""margin-left:auto"">&#128263; Sound on</button><span id=""mode"" class=""badge"" style=""margin-left:0"">-</span></header>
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
// Game audio: raw 16-bit PCM from /audio.pcm, scheduled gap-free through WebAudio (needs a click to start: browser rule).
let actx=null,abort=null;
async function toggleSound(){const b=document.getElementById('snd');
if(abort){abort.abort();abort=null;b.innerHTML='&#128263; Sound on';return}
try{actx=actx||new (window.AudioContext||window.webkitAudioContext)();await actx.resume();
abort=new AbortController();b.innerHTML='&#128266; Sound off';const sig=abort.signal;
const r=await fetch('/audio.pcm',{signal:sig,cache:'no-store'});
const sr=+r.headers.get('X-Sample-Rate')||48000,ch=+r.headers.get('X-Channels')||2,fb=2*ch;
const rd=r.body.getReader();let carry=new Uint8Array(0),next=0;
while(true){const {value,done}=await rd.read();if(done)break;
let buf=new Uint8Array(carry.length+value.length);buf.set(carry);buf.set(value,carry.length);
const frames=Math.floor(buf.length/fb);carry=buf.slice(frames*fb);if(!frames)continue;
const ab=actx.createBuffer(ch,frames,sr),dv=new DataView(buf.buffer,buf.byteOffset);
for(let c=0;c<ch;c++){const d=ab.getChannelData(c);for(let i=0;i<frames;i++)d[i]=dv.getInt16((i*ch+c)*2,true)/32768}
const src=actx.createBufferSource();src.buffer=ab;src.connect(actx.destination);
const now=actx.currentTime;if(next<now+0.04||next>now+0.8)next=now+0.15;src.start(next);next+=ab.duration}
}catch(e){}if(abort&&abort.signal.aborted===false){abort=null;document.getElementById('snd').innerHTML='&#128263; Sound on'}}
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
