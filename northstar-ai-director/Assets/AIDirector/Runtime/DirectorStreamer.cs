// AI Director - live streaming straight from Unity.
//
// Unity has no RTMP client, so the director drives an ffmpeg process:
//
//   program RenderTexture --AsyncGPUReadback--> latest frame --video thread @ fixed fps--> ffmpeg stdin (raw RGBA)
//   AudioListener --OnAudioFilterRead--> ring buffer --audio thread--> ffmpeg TCP input (raw float PCM)
//   ffmpeg: x264 + AAC --> rtmp://... (YouTube / Twitch / any RTMP server)  or  an .mp4 file
//
// Both threads are clocked by the wall clock, not by the game's frame rate: the video thread repeats the latest
// frame when the game renders slower than the stream fps, and the audio thread pads silence when Unity's audio
// stalls. That keeps sound and picture in sync even when the game's frame rate jumps around.
// The game thread never waits for ffmpeg.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace AICameraDirector
{
    public class DirectorStreamer : MonoBehaviour
    {
        public static DirectorStreamer Active { get; private set; }

        public StreamSettings Settings = new();
        public bool IsRunning { get; private set; }
        public string Status { get; private set; } = "idle";
        public string LastError { get; private set; } = "";
        public string OutputDescription { get; private set; } = "";
        public long FramesSent => Interlocked.Read(ref m_framesSent);
        public long FramesCaptured => Interlocked.Read(ref m_framesCaptured);
        public float SecondsRunning => IsRunning ? (float)m_clock.Elapsed.TotalSeconds : 0;
        public bool AudioConnected => m_audioConnected;

        /// <summary>Raised on start/stop/error with a one-line status.</summary>
        public event Action<string> StatusChanged;

        private RenderTexture m_source;
        private string m_outputDirectory;

        private Process m_process;
        private Stream m_stdin;
        private Thread m_videoThread, m_audioThread;
        private volatile bool m_running;
        private readonly Stopwatch m_clock = new();

        // Latest captured frame (double-buffered: readback fills m_spare, then swaps under the lock).
        private readonly object m_frameLock = new();
        private byte[] m_latest, m_spare;
        private long m_framesSent, m_framesCaptured;
        private int m_width, m_height, m_fps;
        private double m_nextCaptureTime;
        private int m_pendingReadbacks;

        // Audio.
        private int m_audioPort, m_sampleRate, m_channels;
        private readonly object m_audioLock = new();
        private float[] m_audioRing;
        private int m_audioRead, m_audioCount;
        private volatile bool m_audioConnected;
        private DirectorAudioTap m_tap;
        private float m_nextTapCheck;

        private readonly Queue<string> m_ffmpegLog = new();

        public void Initialise(RenderTexture source, string outputDirectory)
        {
            m_source = source;
            m_outputDirectory = outputDirectory;
        }

        private void Awake() => Active = this;

        private void OnDestroy()
        {
            StopStream("director destroyed");
            if (Active == this) Active = null;
        }

        private void OnApplicationQuit() => StopStream("application quit");

        private void OnEnable() => RenderPipelineManager.endContextRendering += OnEndContextRendering;
        private void OnDisable() => RenderPipelineManager.endContextRendering -= OnEndContextRendering;

        // ---------------------------------------------------------------- start / stop

        public bool StartStream()
        {
            if (IsRunning) return true;
            LastError = "";
            if (m_source == null) return Fail("no program texture yet - press Play first");
            if (Settings.target == StreamTarget.Rtmp && string.IsNullOrWhiteSpace(Settings.streamKey) && !Settings.rtmpUrl.Contains("localhost") && !Settings.rtmpUrl.Contains("127.0.0.1"))
                return Fail("stream key is empty - set it in Window > AI Director");

            var ffmpeg = FindFfmpeg(Settings.ffmpegPath);
            if (ffmpeg == null)
                return Fail("ffmpeg not found. Put it in <project>/Tools/ffmpeg/, StreamingAssets/AIDirector/, install it (brew install ffmpeg) or set the path in the settings.");

            m_width = m_source.width;
            m_height = m_source.height;
            m_fps = Mathf.Clamp(Settings.fps, 10, 60);
            m_latest = new byte[m_width * m_height * 4];
            m_spare = new byte[m_latest.Length];
            m_framesSent = m_framesCaptured = 0;
            m_ffmpegLog.Clear();

            var audio = Settings.captureGameAudio;
            if (audio)
            {
                m_sampleRate = AudioSettings.outputSampleRate;
                m_channels = AudioSettings.speakerMode == AudioSpeakerMode.Mono ? 1 : 2;
                m_audioPort = FreePort();
                m_audioRing = new float[m_sampleRate * m_channels * 10]; // 10 s
                m_audioRead = m_audioCount = 0;
            }

            string target;
            string output;
            if (Settings.target == StreamTarget.Rtmp)
            {
                target = Settings.FullRtmpUrl;
                output = $"-f flv \"{target}\"";
                OutputDescription = StreamSettings.MaskKey(target, Settings.streamKey);
            }
            else
            {
                Directory.CreateDirectory(m_outputDirectory);
                target = Path.Combine(m_outputDirectory, $"program_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
                output = $"-movflags +frag_keyframe+empty_moov+default_base_moof -f mp4 \"{target}\"";
                OutputDescription = target;
            }

            var kbps = Mathf.Max(500, Settings.videoBitrateKbps);
            var audioIn = audio
                ? $"-thread_queue_size 4096 -f f32le -ar {m_sampleRate} -ac {m_channels} -i \"tcp://127.0.0.1:{m_audioPort}?listen=1\""
                : "-f lavfi -i anullsrc=channel_layout=stereo:sample_rate=48000";
            var args =
                "-hide_banner -loglevel warning -nostats -y " +
                $"-thread_queue_size 64 -f rawvideo -pix_fmt rgba -video_size {m_width}x{m_height} -framerate {m_fps} -i pipe:0 " +
                audioIn + " -map 0:v -map 1:a " +
                (Settings.flipVertically ? "-vf vflip " : "") +
                $"-c:v libx264 -preset {Sanitize(Settings.x264Preset, "veryfast")} -tune zerolatency -pix_fmt yuv420p " +
                $"-b:v {kbps}k -maxrate {kbps}k -bufsize {kbps * 2}k -g {m_fps * 2} -keyint_min {m_fps} -sc_threshold 0 " +
                $"-c:a aac -b:a {Mathf.Clamp(Settings.audioBitrateKbps, 64, 320)}k -ar 48000 -ac 2 " +
                (audio ? "" : "-shortest ") +
                output;

            try
            {
                var info = new ProcessStartInfo(ffmpeg, args)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = false,
                    CreateNoWindow = true,
                };
                m_process = new Process { StartInfo = info, EnableRaisingEvents = true };
                m_process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) OnFfmpegLine(e.Data); };
                m_process.Start();
                m_process.BeginErrorReadLine();
                m_stdin = m_process.StandardInput.BaseStream;
            }
            catch (Exception e)
            {
                return Fail("could not start ffmpeg: " + e.Message);
            }

            Application.runInBackground = true; // keep streaming when Unity loses focus
            m_running = true;
            IsRunning = true;
            m_clock.Restart();
            m_nextCaptureTime = 0;

            m_videoThread = new Thread(VideoLoop) { IsBackground = true, Name = "AIDirector video" };
            m_videoThread.Start();
            if (audio)
            {
                EnsureAudioTap();
                m_audioThread = new Thread(AudioLoop) { IsBackground = true, Name = "AIDirector audio" };
                m_audioThread.Start();
            }

            SetStatus((Settings.target == StreamTarget.Rtmp ? "LIVE -> " : "REC -> ") + OutputDescription);
            Debug.Log($"[AIDirector] ffmpeg started ({ffmpeg}) {m_width}x{m_height}@{m_fps} -> {OutputDescription}");
            return true;
        }

        public void StopStream(string why = "stopped")
        {
            if (!IsRunning && m_process == null) return;
            m_running = false;
            IsRunning = false;

            try { m_videoThread?.Join(2000); } catch { /* ignore */ }
            try { m_audioThread?.Join(2000); } catch { /* ignore */ }
            try { m_stdin?.Close(); } catch { /* broken pipe on a dead ffmpeg */ }

            if (m_process != null)
            {
                try
                {
                    // Closing stdin lets ffmpeg finish the file / stream cleanly.
                    if (!m_process.WaitForExit(5000)) m_process.Kill();
                }
                catch { /* already gone */ }
                m_process.Dispose();
                m_process = null;
            }
            m_stdin = null;
            if (m_tap != null) { Destroy(m_tap); m_tap = null; }
            m_clock.Stop();
            SetStatus($"{why} ({FramesSent} frames)");
            Debug.Log($"[AIDirector] stream {why}. {FramesSent} frames sent to {OutputDescription}");
        }

        private bool Fail(string message)
        {
            LastError = message;
            SetStatus("error: " + message);
            Debug.LogWarning("[AIDirector] stream: " + message);
            return false;
        }

        private void SetStatus(string status)
        {
            Status = status;
            StatusChanged?.Invoke(status);
        }

        private void Update()
        {
            if (!IsRunning) return;
            if (m_process != null && m_process.HasExited)
            {
                var tail = LastFfmpegLines();
                LastError = "ffmpeg exited (code " + m_process.ExitCode + ")" + (tail.Length > 0 ? ": " + tail : "");
                StopStream("ffmpeg exited");
                SetStatus("error: " + LastError);
                Debug.LogWarning("[AIDirector] " + LastError);
                return;
            }
            if (Settings.captureGameAudio && Time.unscaledTime >= m_nextTapCheck)
            {
                m_nextTapCheck = Time.unscaledTime + 1f;
                EnsureAudioTap(); // the AudioListener may change with scene loads
            }
        }

        // ---------------------------------------------------------------- video

        private void OnEndContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (!m_running || m_source == null) return;
            var now = m_clock.Elapsed.TotalSeconds;
            if (now < m_nextCaptureTime || m_pendingReadbacks > 2) return;
            m_nextCaptureTime = Math.Max(m_nextCaptureTime + 1.0 / m_fps, now - 0.5 / m_fps);
            m_pendingReadbacks++;
            AsyncGPUReadback.Request(m_source, 0, TextureFormat.RGBA32, OnReadback);
        }

        private void OnReadback(AsyncGPUReadbackRequest request)
        {
            m_pendingReadbacks = Math.Max(0, m_pendingReadbacks - 1);
            if (!m_running || request.hasError) return;
            var data = request.GetData<byte>();
            if (data.Length != m_spare.Length) return;
            data.CopyTo(m_spare);
            lock (m_frameLock)
            {
                (m_latest, m_spare) = (m_spare, m_latest);
            }
            Interlocked.Increment(ref m_framesCaptured);
        }

        private void VideoLoop()
        {
            var frame = new byte[m_width * m_height * 4];
            long written = 0;
            try
            {
                while (m_running)
                {
                    var due = (long)(m_clock.Elapsed.TotalSeconds * m_fps) + 1;
                    if (written >= due)
                    {
                        Thread.Sleep(2);
                        continue;
                    }
                    if (due - written > m_fps * 5)
                    {
                        // ffmpeg could not keep up for 5 s (slow encoder or network). Skip ahead rather than lag forever.
                        Debug.LogWarning($"[AIDirector] encoder fell {(due - written) / (float)m_fps:0.0}s behind - skipping frames. Lower the resolution, fps or x264 preset.");
                        written = due - 1;
                    }
                    lock (m_frameLock) Buffer.BlockCopy(m_latest, 0, frame, 0, frame.Length);
                    m_stdin.Write(frame, 0, frame.Length);
                    written++;
                    Interlocked.Increment(ref m_framesSent);
                }
                m_stdin.Flush();
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException)
            {
                // ffmpeg went away; Update() reports it.
            }
        }

        // ---------------------------------------------------------------- audio

        /// <summary>Called on Unity's audio thread by DirectorAudioTap.</summary>
        internal void PushAudio(float[] data, int channels)
        {
            if (!m_running || m_audioRing == null) return;
            lock (m_audioLock)
            {
                var ring = m_audioRing;
                var frames = data.Length / channels;
                for (var i = 0; i < frames; i++)
                {
                    for (var c = 0; c < m_channels; c++)
                    {
                        var sample = data[i * channels + Math.Min(c, channels - 1)];
                        if (m_audioCount == ring.Length) { m_audioRead = (m_audioRead + 1) % ring.Length; m_audioCount--; } // drop oldest
                        ring[(m_audioRead + m_audioCount) % ring.Length] = sample;
                        m_audioCount++;
                    }
                }
            }
        }

        private void AudioLoop()
        {
            TcpClient client = null;
            try
            {
                // ffmpeg opens its inputs in order; the audio socket starts listening after the video pipe is open.
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (m_running && client == null)
                {
                    try { client = new TcpClient(); client.Connect(IPAddress.Loopback, m_audioPort); }
                    catch (SocketException)
                    {
                        client?.Close(); client = null;
                        if (DateTime.UtcNow > deadline) { Debug.LogWarning("[AIDirector] ffmpeg never opened the audio input"); return; }
                        Thread.Sleep(50);
                    }
                }
                if (client == null) return;
                client.NoDelay = true;
                m_audioConnected = true;
                var stream = client.GetStream();

                var chunk = new float[m_sampleRate * m_channels / 10];
                var bytes = new byte[chunk.Length * 4];
                long writtenFrames = 0;
                while (m_running)
                {
                    var elapsedFrames = (long)(m_clock.Elapsed.TotalSeconds * m_sampleRate);
                    var count = 0;
                    lock (m_audioLock)
                    {
                        count = Math.Min(m_audioCount, chunk.Length);
                        count -= count % m_channels;
                        for (var i = 0; i < count; i++) chunk[i] = m_audioRing[(m_audioRead + i) % m_audioRing.Length];
                        m_audioRead = (m_audioRead + count) % m_audioRing.Length;
                        m_audioCount -= count;
                    }

                    if (count == 0)
                    {
                        // Unity produced nothing (paused, no listener): pad silence once we are >200 ms behind the clock.
                        var behind = elapsedFrames - writtenFrames;
                        if (behind > m_sampleRate / 5)
                        {
                            count = (int)Math.Min(behind - m_sampleRate / 20, chunk.Length / m_channels) * m_channels;
                            Array.Clear(chunk, 0, count);
                        }
                        else
                        {
                            Thread.Sleep(5);
                            continue;
                        }
                    }
                    else if (writtenFrames > elapsedFrames + m_sampleRate / 2)
                    {
                        continue; // more audio than wall-clock time (should not happen) - drop to stay in sync
                    }

                    Buffer.BlockCopy(chunk, 0, bytes, 0, count * 4);
                    stream.Write(bytes, 0, count * 4);
                    writtenFrames += count / m_channels;
                }
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is SocketException)
            {
                // ffmpeg went away; Update() reports it.
            }
            finally
            {
                m_audioConnected = false;
                client?.Close();
            }
        }

        private void EnsureAudioTap()
        {
            if (m_tap != null && m_tap.isActiveAndEnabled) return;
            var listener = FindAnyObjectByType<AudioListener>();
            if (listener == null) return;
            if (m_tap != null) Destroy(m_tap);
            m_tap = listener.gameObject.AddComponent<DirectorAudioTap>();
            m_tap.Streamer = this;
        }

        // ---------------------------------------------------------------- helpers

        private void OnFfmpegLine(string line)
        {
            lock (m_ffmpegLog)
            {
                m_ffmpegLog.Enqueue(StreamSettings.MaskKey(line, Settings.streamKey));
                while (m_ffmpegLog.Count > 8) m_ffmpegLog.Dequeue();
            }
        }

        public string LastFfmpegLines()
        {
            lock (m_ffmpegLog) return string.Join(" | ", m_ffmpegLog);
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static string Sanitize(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) || value.IndexOfAny(new[] { ' ', '"', ';', '&', '|' }) >= 0 ? fallback : value.Trim();

        /// <summary>Configured path, then bundled copies, then the usual install locations, then PATH.</summary>
        public static string FindFfmpeg(string configured)
        {
            var exe = Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.WindowsPlayer ? "ffmpeg.exe" : "ffmpeg";
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured.Trim());
            var env = Environment.GetEnvironmentVariable("AIDIRECTOR_FFMPEG");
            if (!string.IsNullOrEmpty(env)) candidates.Add(env);
            candidates.Add(Path.Combine(Application.streamingAssetsPath, "AIDirector", exe));
            candidates.Add(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Tools", "ffmpeg", exe)));
            candidates.Add("/opt/homebrew/bin/ffmpeg");
            candidates.Add("/usr/local/bin/ffmpeg");
            candidates.Add("/usr/bin/ffmpeg");
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, exe));

            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                EnsureExecutable(path);
                return path;
            }
            return null;
        }

        private static void EnsureExecutable(string path)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.WindowsPlayer) return;
            try
            {
                using var chmod = Process.Start(new ProcessStartInfo("/bin/chmod", $"+x \"{path}\"") { UseShellExecute = false, CreateNoWindow = true });
                chmod?.WaitForExit(2000);
            }
            catch { /* best effort */ }
        }
    }
}
