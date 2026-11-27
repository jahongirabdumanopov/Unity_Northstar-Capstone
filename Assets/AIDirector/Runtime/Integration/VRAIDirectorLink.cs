using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AICameraDirector
{
    /// <summary>
    /// Connects this project's AI Director (Assets/AIDirector) to the VR AI Director desktop app.
    /// Ported from the GameBuilder's AutoDirector link (VR AI Director 0.3.1): same pipe protocol, same messages.
    ///
    /// It only runs when the app launched the game (the app sets VRAIDETECTOR_PIPE, VRAIDETECTOR_TOKEN and
    /// VRAIDETECTOR_ADAPTER); otherwise the game is untouched. When it runs it:
    ///  - shows the director's program feed full-screen in the game's main window with the operator HUD hidden, so the
    ///    app captures a clean program camera instead of the headset mirror;
    ///  - hosts the app's control pipe: lock a camera, return to automatic, pick a style, change the timing; and sends
    ///    the live camera, scene and frame rate back.
    ///
    /// The app knows four cameras; this director has five. Mapping:
    ///   app Wide    = Wide
    ///   app Follow  = OverShoulder
    ///   app Orbit   = Cinematic
    ///   app CloseUp = CloseUp
    ///   POV has no button in the app; the AI can still cut to it, and it is reported to the app as Follow.
    ///
    /// No scene changes and no changes to other AIDirector files: private pacing fields are set by reflection
    /// (link.xml keeps them in IL2CPP builds).
    /// </summary>
    public sealed class VRAIDirectorLink : MonoBehaviour
    {
        [Serializable] private sealed class Envelope { public string type; public string token; public string kind; public string value; public float number; }
        [Serializable] private sealed class Ack { public string type = "hello_ack"; public bool accepted; }
        [Serializable] private sealed class TelemetryEnvelope { public string type = "telemetry"; public TelemetryData data; }
        [Serializable]
        private sealed class TelemetryData
        {
            public bool Connected;
            public bool Ready;
            public string Scene;
            public string Shot;
            public string Style;
            public long FrameId;
            public double ProgramFps;
            public int Width;
            public int Height;
            public string Warning;
            public string ProgramWindowTitle;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Bootstrap()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VRAIDETECTOR_PIPE"))) return;
            var host = new GameObject("VRAIDirectorLink");
            DontDestroyOnLoad(host);
            host.AddComponent<VRAIDirectorLink>();
        }

        // ---------------------------------------------------------------- shot mapping (app <-> this director)

        private static bool TryParseAppShot(string value, out ShotId shot)
        {
            switch (value)
            {
                case "Wide": shot = ShotId.Wide; return true;
                case "Follow": shot = ShotId.OverShoulder; return true;
                case "Orbit": shot = ShotId.Cinematic; return true;
                case "CloseUp": shot = ShotId.CloseUp; return true;
                default: shot = ShotId.Wide; return false;
            }
        }

        private static string AppShotName(ShotId shot)
        {
            switch (shot)
            {
                case ShotId.Wide: return "Wide";
                case ShotId.OverShoulder: return "Follow";
                case ShotId.Cinematic: return "Orbit";
                case ShotId.CloseUp: return "CloseUp";
                case ShotId.Pov: return "Follow"; // the app has no POV camera
                default: return "Wide";
            }
        }

        // ---------------------------------------------------------------- private pacing fields (reflection)

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo MinShotField = typeof(AIDirector).GetField("m_minShot", Private);
        private static readonly FieldInfo MinShotAfterVarietyField = typeof(AIDirector).GetField("m_minShotAfterVariety", Private);
        private static readonly FieldInfo AllowBlendsField = typeof(AIDirector).GetField("m_allowBlends", Private);
        private static readonly FieldInfo BlendDurationField = typeof(ShotRig).GetField("m_blendDuration", Private);

        // How often a held lock is re-asserted, so the director's "operator idle" timeout (15 s) never hands it back.
        private const float LockRefreshSeconds = 5f;

        // ---------------------------------------------------------------- state

        private readonly object _telemetryGate = new object();
        private readonly object _commandGate = new object();
        private readonly Queue<string> _commands = new Queue<string>();
        private string _telemetryJson;
        private string _pipeName, _token;
        private Thread _pipeThread;
        private NamedPipeServerStream _server;
        private volatile bool _stopping;
        private volatile bool _connected;

        private AIDirector _director;
        private string _style = "Balanced";
        private long _frameId;
        private float _fps;
        private float _nextTelemetry;

        // Values the director started with; "Balanced" goes back to them.
        private bool _defaultsCaptured;
        private float _defaultMinShot = 3f, _defaultMinShotAfterVariety = 7f, _defaultBlend = 0.9f;
        private bool _defaultAllowBlends = true;

        // A camera locked from the app. While locked, the director is in operator mode and learning is paused, so a
        // long lock does not retrain the model toward one shot.
        private bool _locked;
        private ShotId _lockedShot;
        private float _nextLockRefresh;
        private bool _learningBeforeLock;

        private void Awake()
        {
            _pipeName = Environment.GetEnvironmentVariable("VRAIDETECTOR_PIPE");
            _token = Environment.GetEnvironmentVariable("VRAIDETECTOR_TOKEN");
            if (string.IsNullOrEmpty(_pipeName) || _token == null || _token.Length != 64) { enabled = false; return; }
            // The app captures the game window, so the program image must not wait for the window to be in front.
            Application.runInBackground = true;
            _pipeThread = new Thread(PipeLoop) { IsBackground = true, Name = "VR AI Director link" };
            _pipeThread.Start();
        }

        /// <summary>The director is spawned by AIDirectorBootstrap after the first scene loads, so look for it each frame.</summary>
        private void Attach()
        {
            if (_director != null) return;
            _director = AIDirector.Instance;
            if (_director == null || _director.Rig == null) { _director = null; return; }

            // Clean program feed in the main window: the app streams exactly what is on screen.
            _director.ShowProgramOnScreen = true;
            _director.ShowHud = false;

            if (!_defaultsCaptured)
            {
                _defaultsCaptured = true;
                if (MinShotField != null) _defaultMinShot = (float)MinShotField.GetValue(_director);
                if (MinShotAfterVarietyField != null) _defaultMinShotAfterVariety = (float)MinShotAfterVarietyField.GetValue(_director);
                if (AllowBlendsField != null) _defaultAllowBlends = (bool)AllowBlendsField.GetValue(_director);
                if (BlendDurationField != null) _defaultBlend = (float)BlendDurationField.GetValue(_director.Rig);
            }
            Debug.Log("[AIDirector] VR AI Director link attached to " + (_director.Adapter != null ? _director.Adapter.GameName : "the director"));
        }

        private bool Running => _director != null && _director.isActiveAndEnabled && _director.Rig != null && _director.Rig.ProgramTexture != null;

        private void Update()
        {
            _frameId++;
            _fps = Mathf.Lerp(_fps, 1f / Mathf.Max(Time.unscaledDeltaTime, 1e-4f), 0.1f);
            Attach();
            ApplyCommands();
            KeepLock();

            if (Time.unscaledTime < _nextTelemetry) return;
            _nextTelemetry = Time.unscaledTime + 0.125f;
            var running = Running;
            var texture = running ? _director.Rig.ProgramTexture : null;
            var programHz = running ? _director.Rig.ProgramMaxFps : 0f;
            var data = new TelemetryData
            {
                Connected = _connected,
                Ready = running,
                Scene = SceneManager.GetActiveScene().name,
                Shot = running ? AppShotName(_director.Live) : "",
                Style = _style,
                FrameId = _frameId,
                // The program camera renders every frame unless capped (ProgramMaxFps), and never faster than the game.
                ProgramFps = running ? Math.Round(programHz > 0f ? Mathf.Min(_fps, programHz) : _fps, 1) : 0,
                Width = texture != null ? texture.width : 0,
                Height = texture != null ? texture.height : 0,
                Warning = _director == null ? "AI Director is not running" : !running ? "AI Director is starting" :
                    _director.Mode == DirectorMode.Override ? "Manual camera" : "",
                ProgramWindowTitle = Application.productName,
            };
            var json = JsonUtility.ToJson(new TelemetryEnvelope { data = data });
            lock (_telemetryGate) _telemetryJson = json;
        }

        // ---------------------------------------------------------------- commands from the app

        private void ApplyCommands()
        {
            while (true)
            {
                string line;
                lock (_commandGate) { if (_commands.Count == 0) return; line = _commands.Dequeue(); }
                Envelope command;
                try { command = JsonUtility.FromJson<Envelope>(line); }
                catch (Exception) { continue; }
                if (command == null || command.type != "command" || !Running) continue;
                switch (command.kind)
                {
                    case "LockShot":
                        if (TryParseAppShot(command.value, out var shot)) Lock(shot);
                        break;
                    case "SafeView": Lock(ShotId.Wide); break;
                    case "Automatic": Unlock("VR AI Director returned control"); break;
                    case "SetStyle":
                        // Calmer styles hold shots longer and blend more slowly. Balanced = this project's own defaults.
                        if (command.value == "Action") { _style = "Action"; SetTiming(1.5f, 0.35f); }
                        else if (command.value == "Calm") { _style = "Calm"; SetTiming(4f, 1f); }
                        else if (command.value == "Balanced") { _style = "Balanced"; SetTiming(_defaultMinShot, _defaultBlend); }
                        break;
                    case "SetSmoothing":
                        if (command.number >= 0f && command.number <= 10f) SetTiming(CurrentMinShot(), command.number);
                        break;
                    case "SetMinimumShotSeconds":
                        if (command.number >= 0.5f && command.number <= 30f) SetTiming(command.number, CurrentBlend());
                        break;
                }
            }
        }

        private void Lock(ShotId shot)
        {
            if (!_locked)
            {
                _learningBeforeLock = _director.LearningEnabled;
                _director.LearningEnabled = false;
            }
            _locked = true;
            _lockedShot = shot;
            _director.OperatorSelect(shot);
            _nextLockRefresh = Time.unscaledTime + LockRefreshSeconds;
        }

        private void Unlock(string why)
        {
            if (_locked) _director.LearningEnabled = _learningBeforeLock;
            _locked = false;
            _director.ResumeAuto(why);
        }

        /// <summary>Hold the app's lock past the director's idle timeout; drop it if someone gave control back locally (0 / A).</summary>
        private void KeepLock()
        {
            if (!_locked || !Running) return;
            if (_director.Mode == DirectorMode.Auto)
            {
                _locked = false;
                _director.LearningEnabled = _learningBeforeLock;
                return;
            }
            if (Time.unscaledTime < _nextLockRefresh) return;
            _nextLockRefresh = Time.unscaledTime + LockRefreshSeconds;
            // The operator may have picked another shot locally since; keep whatever is live now.
            _lockedShot = _director.Live;
            _director.OperatorSelect(_lockedShot);
        }

        private float CurrentMinShot() => MinShotField != null ? (float)MinShotField.GetValue(_director) : _defaultMinShot;
        private float CurrentBlend() => BlendDurationField != null ? (float)BlendDurationField.GetValue(_director.Rig) : _defaultBlend;

        private void SetTiming(float minShot, float blendSeconds)
        {
            minShot = Mathf.Clamp(minShot, 0.5f, 30f);
            blendSeconds = Mathf.Clamp(blendSeconds, 0f, 10f);
            MinShotField?.SetValue(_director, minShot);
            // Keep the "after variety" hold in the same proportion as the project's defaults.
            if (MinShotAfterVarietyField != null && _defaultMinShot > 0f)
                MinShotAfterVarietyField.SetValue(_director, Mathf.Max(minShot, minShot * _defaultMinShotAfterVariety / _defaultMinShot));
            BlendDurationField?.SetValue(_director.Rig, Mathf.Max(0.05f, blendSeconds));
            AllowBlendsField?.SetValue(_director, blendSeconds > 0f && _defaultAllowBlends);
        }

        // ---------------------------------------------------------------- pipe (unchanged from the GameBuilder link)

        private void PipeLoop()
        {
            while (!_stopping)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None))
                    {
                        _server = server;
                        server.WaitForConnection();
                        using (var reader = new StreamReader(server, new UTF8Encoding(false), false, 1024, true))
                        using (var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                        {
                            var hello = JsonUtility.FromJson<Envelope>(ReadLine(reader) ?? "{}");
                            var accepted = hello != null && hello.type == "hello" && SameToken(hello.token, _token);
                            writer.WriteLine(JsonUtility.ToJson(new Ack { accepted = accepted }));
                            if (!accepted) continue;
                            _connected = true;
                            var commandThread = new Thread(() => ReadCommands(reader, server)) { IsBackground = true, Name = "VR AI Director commands" };
                            commandThread.Start();
                            string last = null;
                            while (!_stopping && server.IsConnected)
                            {
                                string telemetry;
                                lock (_telemetryGate) telemetry = _telemetryJson;
                                if (telemetry != null && telemetry != last) { writer.WriteLine(telemetry); last = telemetry; }
                                Thread.Sleep(100);
                            }
                            commandThread.Join(1000);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_stopping) Debug.LogWarning("[AIDirector] VR AI Director link reconnecting after " + ex.GetType().Name);
                    Thread.Sleep(200);
                }
                finally { _connected = false; _server = null; }
            }
        }

        private void ReadCommands(StreamReader reader, NamedPipeServerStream server)
        {
            try
            {
                while (!_stopping && server.IsConnected)
                {
                    var line = ReadLine(reader);
                    if (line == null) break;
                    lock (_commandGate) { if (_commands.Count < 32) _commands.Enqueue(line); }
                }
            }
            catch (Exception) { }
            finally { try { server.Dispose(); } catch (ObjectDisposedException) { } }
        }

        private static string ReadLine(TextReader reader)
        {
            var line = new StringBuilder();
            while (true)
            {
                var value = reader.Read();
                if (value < 0) return line.Length == 0 ? null : throw new InvalidDataException("Partial message");
                if (value == '\n') return line.ToString().TrimEnd('\r');
                if (line.Length >= 4096) throw new InvalidDataException("Message too long");
                line.Append((char)value);
            }
        }

        private static bool SameToken(string a, string b)
        {
            if (a == null || b == null) return false;
            var difference = a.Length ^ b.Length;
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }

        private void OnDestroy()
        {
            _stopping = true;
            if (_locked && _director != null) _director.LearningEnabled = _learningBeforeLock;
            try { _server?.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
