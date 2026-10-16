// AI Director - editor panel: Window > AI Director > Open Panel.
// Stream settings (URL, key, quality), live control while playing, and model management.
// Menus live under Window/ because custom top-level menus can disappear when the macOS menu bar is full.

using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AICameraDirector.Editor
{
    public class AIDirectorWindow : EditorWindow
    {
        private const string MenuRoot = "Window/AI Director/";
        private StreamSettings m_settings;
        private Vector2 m_scroll;
        private string m_ffmpegCheck = "";
        private bool m_showKey;

        [MenuItem(MenuRoot + "Open Panel", priority = 2000)]
        public static void Open()
        {
            var window = GetWindow<AIDirectorWindow>();
            window.titleContent = new GUIContent("AI Director");
            window.minSize = new Vector2(320, 420);
            window.Show();
        }

        [MenuItem(MenuRoot + "Enabled", priority = 2001)]
        private static void ToggleEnabled()
        {
            var enabled = PlayerPrefs.GetInt(AIDirectorBootstrap.EnabledKey, 1) == 1;
            PlayerPrefs.SetInt(AIDirectorBootstrap.EnabledKey, enabled ? 0 : 1);
            PlayerPrefs.Save();
            UnityEngine.Debug.Log("[AIDirector] " + (enabled ? "disabled - takes effect next time you press Play" : "enabled"));
        }

        [MenuItem(MenuRoot + "Enabled", true)]
        private static bool ToggleEnabledValidate()
        {
            Menu.SetChecked(MenuRoot + "Enabled", PlayerPrefs.GetInt(AIDirectorBootstrap.EnabledKey, 1) == 1);
            return true;
        }

        [MenuItem(MenuRoot + "Open Model Folder", priority = 2020)]
        private static void RevealModel()
        {
            var path = AIDirector.DefaultModelPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            EditorUtility.RevealInFinder(File.Exists(path) ? path : Path.GetDirectoryName(path));
        }

        private void OnEnable() => m_settings = StreamSettings.Load();
        private void OnInspectorUpdate() => Repaint();

        private void OnGUI()
        {
            m_scroll = EditorGUILayout.BeginScrollView(m_scroll);
            var director = EditorApplication.isPlaying ? AIDirector.Instance : null;

            if (director != null) DrawLive(director);
            else EditorGUILayout.HelpBox("Press Play: the AI Director starts by itself in every scene and shows the program feed in the Game view.\n" +
                                         "Keys in the Game view: 1-4 take a shot · 0/A back to AI · R stream · H HUD · G program/player view · L learning.", MessageType.Info);

            EditorGUILayout.Space(8);
            DrawSettings(director);
            EditorGUILayout.Space(8);
            DrawModel(director);
            EditorGUILayout.EndScrollView();
        }

        // ---------------------------------------------------------------- live

        private void DrawLive(AIDirector d)
        {
            EditorGUILayout.LabelField("Live", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Game", d.Adapter.GameName);
            EditorGUILayout.LabelField("Mode", d.Mode == DirectorMode.Auto ? "AI directing" : "Operator (AI learning)");
            EditorGUILayout.LabelField("On air", $"{d.Live.Name()}  -  {d.LastReason}");
            if (d.Mode == DirectorMode.Override) EditorGUILayout.LabelField("AI would show", d.AiPick.Name());

            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                var id = (ShotId)k;
                using (new EditorGUILayout.HorizontalScope())
                {
                    var previous = GUI.backgroundColor;
                    if (id == d.Live) GUI.backgroundColor = new Color(1f, 0.45f, 0.45f);
                    if (GUILayout.Button($"{k + 1}. {id.Name()}", GUILayout.Width(150))) d.OperatorSelect(id);
                    GUI.backgroundColor = previous;
                    var rect = GUILayoutUtility.GetRect(60, 18, GUILayout.ExpandWidth(true));
                    EditorGUI.ProgressBar(rect, d.Probabilities[k], $"{d.Probabilities[k] * 100:0}%{(d.Rig.Shots[k].SubjectVisible ? "" : "  (player hidden)")}");
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("AI auto")) d.ResumeAuto();
                d.LearningEnabled = GUILayout.Toggle(d.LearningEnabled, "Learn from operator", "Button");
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                d.ShowHud = GUILayout.Toggle(d.ShowHud, "HUD", "Button");
                d.ShowProgramOnScreen = GUILayout.Toggle(d.ShowProgramOnScreen, "Program in Game view", "Button");
            }

            EditorGUILayout.Space(4);
            var s = d.Streamer;
            EditorGUILayout.LabelField("Stream", s.IsRunning ? $"{s.Status}  ·  {s.SecondsRunning:0}s  ·  {s.FramesSent} frames" : s.Status, EditorStyles.wordWrappedLabel);
            if (!string.IsNullOrEmpty(s.LastError)) EditorGUILayout.HelpBox(s.LastError, MessageType.Error);
            if (GUILayout.Button(s.IsRunning ? "Stop" : s.Settings.target == StreamTarget.Rtmp ? "Go live" : "Start recording", GUILayout.Height(28)))
            {
                if (!s.IsRunning) s.Settings = StreamSettings.Load();
                d.ToggleStream();
            }
            if (!string.IsNullOrEmpty(d.LogDirectory) && GUILayout.Button("Open session folder")) EditorUtility.RevealInFinder(d.LogDirectory);
        }

        // ---------------------------------------------------------------- settings

        private void DrawSettings(AIDirector director)
        {
            EditorGUILayout.LabelField("Stream settings", EditorStyles.boldLabel);
            var s = m_settings;
            EditorGUI.BeginChangeCheck();
            s.target = (StreamTarget)EditorGUILayout.EnumPopup(new GUIContent("Output", "Rtmp = live to YouTube/Twitch/any RTMP server. File = record an .mp4 in the session folder."), s.target);
            if (s.target == StreamTarget.Rtmp)
            {
                s.rtmpUrl = EditorGUILayout.TextField(new GUIContent("RTMP URL", "YouTube: rtmp://a.rtmp.youtube.com/live2   Twitch: rtmp://live.twitch.tv/app"), s.rtmpUrl);
                using (new EditorGUILayout.HorizontalScope())
                {
                    s.streamKey = m_showKey ? EditorGUILayout.TextField("Stream key", s.streamKey) : EditorGUILayout.PasswordField("Stream key", s.streamKey);
                    m_showKey = GUILayout.Toggle(m_showKey, "show", "Button", GUILayout.Width(44));
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("YouTube")) s.rtmpUrl = "rtmp://a.rtmp.youtube.com/live2";
                    if (GUILayout.Button("Twitch")) s.rtmpUrl = "rtmp://live.twitch.tv/app";
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PrefixLabel("Resolution");
                if (GUILayout.Toggle(s.width == 1280, "720p", "Button")) { s.width = 1280; s.height = 720; }
                if (GUILayout.Toggle(s.width == 1920, "1080p", "Button")) { s.width = 1920; s.height = 1080; }
            }
            s.fps = EditorGUILayout.IntSlider("FPS", s.fps, 15, 60);
            s.videoBitrateKbps = EditorGUILayout.IntSlider("Video kbps", s.videoBitrateKbps, 1000, 12000);
            s.captureGameAudio = EditorGUILayout.Toggle("Game audio", s.captureGameAudio);
            s.x264Preset = EditorGUILayout.TextField(new GUIContent("x264 preset", "ultrafast / superfast / veryfast / faster / fast"), s.x264Preset);
            s.flipVertically = EditorGUILayout.Toggle(new GUIContent("Flip vertically", "Turn off if the stream comes out upside down"), s.flipVertically);
            s.autoStart = EditorGUILayout.Toggle("Start on Play", s.autoStart);
            using (new EditorGUILayout.HorizontalScope())
            {
                s.ffmpegPath = EditorGUILayout.TextField(new GUIContent("ffmpeg", "Empty = auto-detect"), s.ffmpegPath);
                if (GUILayout.Button("Test", GUILayout.Width(44))) m_ffmpegCheck = TestFfmpeg(s.ffmpegPath);
            }
            if (!string.IsNullOrEmpty(m_ffmpegCheck)) EditorGUILayout.HelpBox(m_ffmpegCheck, MessageType.None);
            DrawLocalTestServer(s);
            if (EditorGUI.EndChangeCheck())
            {
                s.Save();
                if (director != null && !director.Streamer.IsRunning) director.Streamer.Settings = StreamSettings.Load();
            }
            EditorGUILayout.LabelField("Saved to " + StreamSettings.FilePath + " (git-ignored). Resolution changes apply on the next Play.", EditorStyles.miniLabel);
        }

        // ---------------------------------------------------------------- local RTMP receiver (test the live path without a stream key)

        private const string LocalTestUrl = "rtmp://127.0.0.1:1935/live";
        private const string LocalTestKey = "test";
        private static Process s_testServer;
        private static string s_testServerFile = "";

        private void DrawLocalTestServer(StreamSettings s)
        {
            EditorGUILayout.Space(4);
            var running = s_testServer != null && !s_testServer.HasExited;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Test RTMP locally", EditorStyles.miniBoldLabel, GUILayout.Width(110));
                if (!running && GUILayout.Button("Start local RTMP server"))
                {
                    StartTestServer();
                    s.target = StreamTarget.Rtmp;
                    s.rtmpUrl = LocalTestUrl;
                    s.streamKey = LocalTestKey;
                    s.Save();
                    GUI.changed = true;
                }
                if (running && GUILayout.Button("Stop server")) StopTestServer();
            }
            EditorGUILayout.LabelField(running
                    ? $"Listening on {LocalTestUrl}/{LocalTestKey} - press Go live. The received stream is saved to {s_testServerFile}"
                    : "Runs ffmpeg as an RTMP server on this Mac/PC and saves what it receives, so the whole live path can be checked before using a real stream key.",
                EditorStyles.wordWrappedMiniLabel);
        }

        [MenuItem(MenuRoot + "Local RTMP Test Server/Start (and point the stream at it)", priority = 2040)]
        private static void MenuStartTestServer()
        {
            StopTestServer();
            StartTestServer();
            var s = StreamSettings.Load();
            s.target = StreamTarget.Rtmp;
            s.rtmpUrl = LocalTestUrl;
            s.streamKey = LocalTestKey;
            s.Save();
            if (AIDirector.Instance != null && !AIDirector.Instance.Streamer.IsRunning) AIDirector.Instance.Streamer.Settings = s;
        }

        [MenuItem(MenuRoot + "Local RTMP Test Server/Stop", priority = 2041)]
        private static void MenuStopTestServer() => StopTestServer();

        [MenuItem(MenuRoot + "Local RTMP Test Server/Switch output back to file recording", priority = 2042)]
        private static void MenuBackToFile()
        {
            var s = StreamSettings.Load();
            s.target = StreamTarget.File;
            if (s.rtmpUrl == LocalTestUrl) { s.rtmpUrl = "rtmp://a.rtmp.youtube.com/live2"; s.streamKey = ""; }
            s.Save();
            if (AIDirector.Instance != null && !AIDirector.Instance.Streamer.IsRunning) AIDirector.Instance.Streamer.Settings = s;
        }

        private static void StartTestServer()
        {
            var ffmpeg = DirectorStreamer.FindFfmpeg(StreamSettings.Load().ffmpegPath);
            if (ffmpeg == null) { EditorUtility.DisplayDialog("AI Director", "ffmpeg not found.", "OK"); return; }
            var dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "AIDirectorSessions"));
            Directory.CreateDirectory(dir);
            s_testServerFile = Path.Combine(dir, $"rtmp_received_{System.DateTime.Now:yyyyMMdd_HHmmss}.flv");
            var args = $"-hide_banner -loglevel warning -y -listen 1 -i {LocalTestUrl}/{LocalTestKey} -c copy -f flv \"{s_testServerFile}\"";
            try
            {
                s_testServer = Process.Start(new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true });
                UnityEngine.Debug.Log($"[AIDirector] local RTMP test server listening on {LocalTestUrl}/{LocalTestKey}, saving to {s_testServerFile}");
            }
            catch (System.Exception e)
            {
                UnityEngine.Debug.LogWarning("[AIDirector] could not start the local RTMP server: " + e.Message);
            }
        }

        private static void StopTestServer()
        {
            try { if (s_testServer != null && !s_testServer.HasExited) s_testServer.Kill(); } catch { /* gone */ }
            s_testServer = null;
        }

        private void OnDestroy() => StopTestServer();

        private static string TestFfmpeg(string configured)
        {
            var path = DirectorStreamer.FindFfmpeg(configured);
            if (path == null) return "ffmpeg not found.";
            try
            {
                using var process = Process.Start(new ProcessStartInfo(path, "-version") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
                var first = process!.StandardOutput.ReadLine();
                process.WaitForExit(3000);
                return $"OK: {path}\n{first}";
            }
            catch (System.Exception e)
            {
                return $"Found {path} but it would not run: {e.Message}";
            }
        }

        // ---------------------------------------------------------------- model

        private static void DrawModel(AIDirector director)
        {
            EditorGUILayout.LabelField("Model", EditorStyles.boldLabel);
            var path = AIDirector.DefaultModelPath();
            EditorGUILayout.LabelField("File", File.Exists(path) ? path : "(none yet - using the built-in prior)", EditorStyles.wordWrappedMiniLabel);
            if (director != null)
            {
                EditorGUILayout.LabelField("Samples", $"{director.Model.TrainedSamples} ({director.Model.TrainedBy})");
                var agreement = float.IsNaN(director.Agreement) ? "-" : (director.Agreement * 100).ToString("0") + "%";
                EditorGUILayout.LabelField("AI/operator agreement", agreement);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Save")) director.SaveModel();
                    if (GUILayout.Button("Reload")) director.ReloadModel();
                    if (GUILayout.Button("Reset to prior") && EditorUtility.DisplayDialog("Reset model", "Forget everything learned from operators?", "Reset", "Cancel"))
                        director.ResetModel();
                }
            }
            EditorGUILayout.LabelField("Offline training: python3 Assets/AIDirector/Training~/train_director.py --help", EditorStyles.wordWrappedMiniLabel);
        }
    }
}
