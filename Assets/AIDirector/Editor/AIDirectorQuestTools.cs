// AI Director - standalone headset (Quest) helpers: Window > AI Director > Quest > ...
//
// Everything runs on the headset (game + director + stream server). These menus build and install the game over USB,
// and open the headset's live director feed on this computer through `adb forward` (no Wi-Fi or Quest Link needed).
// The full director dashboard (all five shots, AI reasoning, operator control) opens by itself when the game starts:
// see DashboardLauncher.cs and ai-multiview-director/ next to Assets/.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AICameraDirector.Editor
{
    public static class AIDirectorQuestTools
    {
        private const string Menu = "Window/AI Director/Quest/";
        private static int Port => DirectorWebServer.DefaultPort;

        public static string ApkPath => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Builds", "NorthStar-AIDirector.apk"));

        [MenuItem(Menu + "Build APK", priority = 2099)]
        public static void BuildApk() => Build(false);

        [MenuItem(Menu + "Build and Run on Headset (USB)", priority = 2100)]
        public static void BuildAndRun() => Build(true);

        public static void Build(bool run)
        {
            if (EditorApplication.isPlaying) { Debug.LogWarning("[AIDirector] stop Play mode before building"); return; }
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
            {
                Debug.LogWarning("[AIDirector] switch the build target to Android first (File > Build Profiles)");
                return;
            }
            // The dashboard bridge must be up when the game starts on the headset, so the dashboard can open right away.
            if (run) DashboardLauncher.EnsureRunning(false);
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            var location = ApkPath;
            Directory.CreateDirectory(Path.GetDirectoryName(location)!);

            Debug.Log($"[AIDirector] building {scenes.Length} scenes to {location}{(run ? " and installing on the headset" : "")}...");
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = location,
                target = BuildTarget.Android,
                options = run ? BuildOptions.AutoRunPlayer : BuildOptions.None,
            });
            var summary = report.summary;
            Debug.Log($"[AIDirector] build {summary.result} in {summary.totalTime.TotalSeconds:0}s, {summary.totalErrors} errors -> {location}");
            if (summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded && run)
                Debug.Log("[AIDirector] installed and launched. The director dashboard opens in your browser as soon as the game is running " +
                          "(Window > AI Director > Dashboard > Open Dashboard if it doesn't).");
        }

        [MenuItem(Menu + "Watch Stream (USB)", priority = 2101)]
        public static void WatchOverUsb()
        {
            var devices = Adb("devices");
            Debug.Log("[AIDirector] adb devices:\n" + devices);
            var forward = Adb($"forward tcp:{Port} tcp:{Port}");
            if (forward.StartsWith("error", StringComparison.OrdinalIgnoreCase))
            {
                Debug.LogWarning("[AIDirector] adb forward failed: " + forward + "\nIs the headset plugged in, in developer mode, and USB debugging allowed in the headset?");
                return;
            }
            Debug.Log($"[AIDirector] headset port {Port} forwarded. Opening http://localhost:{Port}/");
            Application.OpenURL($"http://localhost:{Port}/");
        }

        [MenuItem(Menu + "Show Wi-Fi Viewer Address", priority = 2102)]
        public static void ShowWifiAddress()
        {
            var output = Adb("shell ip -f inet addr show wlan0");
            var line = output.Split('\n').FirstOrDefault(l => l.Trim().StartsWith("inet "));
            var ip = line?.Trim().Split(' ')[1].Split('/')[0];
            if (string.IsNullOrEmpty(ip)) { Debug.LogWarning("[AIDirector] could not read the headset's Wi-Fi address:\n" + output); return; }
            EditorGUIUtility.systemCopyBuffer = $"http://{ip}:{Port}/";
            Debug.Log($"[AIDirector] anyone on the same Wi-Fi can watch at http://{ip}:{Port}/ (copied to the clipboard)");
        }

        [MenuItem(Menu + "Save a Frame from the Stream (test)", priority = 2120)]
        public static void SaveFrame()
        {
            var dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "AIDirectorSessions"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"stream_frame_{DateTime.Now:HHmmss}.jpg");
            // Off the main thread: when testing in the editor, the game must keep rendering while we wait for a frame.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    using var client = new WebClient();
                    client.DownloadFile($"http://localhost:{Port}/snapshot.jpg", path);
                    var status = client.DownloadString($"http://localhost:{Port}/status");
                    Debug.Log($"[AIDirector] saved {path} ({new FileInfo(path).Length / 1024} KB)\nstatus: {status}");
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[AIDirector] could not fetch a frame from localhost:{Port}: {e.Message}");
                }
            });
        }

        [MenuItem(Menu + "Show Headset Log (AIDirector)", priority = 2121)]
        public static void ShowHeadsetLog()
        {
            var log = Adb("logcat -d -t 3000 -s Unity");
            var lines = log.Split('\n').Where(l => l.Contains("AIDirector") || l.Contains("Exception")).TakeLast(40);
            Debug.Log("[AIDirector] headset log:\n" + string.Join("\n", lines));
        }

        [MenuItem(Menu + "Show Headset Frame Rate", priority = 2123)]
        public static void ShowFrameRate()
        {
            // The Quest runtime logs a performance line about once a second (tag VrApi): FPS=<rendered>/<display rate>, GPU%, CPU/GPU levels.
            var log = Adb("logcat -d -t 2000 -s VrApi");
            var lines = log.Split('\n').Where(l => l.Contains("FPS=")).TakeLast(8).ToArray();
            Debug.Log(lines.Length == 0
                ? "[AIDirector] no frame-rate lines from the headset yet (is the app running and the headset worn/awake?)\n" + log.Split('\n').TakeLast(5).Aggregate("", (a, b) => a + b + "\n")
                : "[AIDirector] headset performance (last seconds):\n" + string.Join("\n", lines));
        }

        [MenuItem(Menu + "Save Full Headset Log to File", priority = 2122)]
        public static void SaveHeadsetLog()
        {
            var dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "AIDirectorSessions"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"headset_log_{DateTime.Now:HHmmss}.txt");
            File.WriteAllText(path, Adb("logcat -d -t 20000 -s Unity", 30000));
            Debug.Log("[AIDirector] headset log saved to " + path);
        }

        // ---------------------------------------------------------------- adb

        public static string AdbPath()
        {
            var candidates = new[]
            {
                Path.Combine(EditorPrefs.GetString("AndroidSdkRoot", ""), "platform-tools", "adb"),
                Path.GetFullPath(Path.Combine(EditorApplication.applicationPath, "..", "PlaybackEngines", "AndroidPlayer", "SDK", "platform-tools", "adb")),
                Path.GetFullPath(Path.Combine(EditorApplication.applicationContentsPath, "PlaybackEngines", "AndroidPlayer", "SDK", "platform-tools", "adb")),
                "/opt/homebrew/bin/adb", "/usr/local/bin/adb",
            };
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
                if (File.Exists(c + ".exe")) return c + ".exe";
            }
            return "adb";
        }

        public static string Adb(string args, int timeoutMs = 15000)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(AdbPath(), args)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                });
                var stdout = p!.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { p.Kill(); return "error: adb timed out"; }
                var text = (stdout.Result + stderr.Result).Trim();
                return p.ExitCode == 0 ? text : "error: " + text;
            }
            catch (Exception e)
            {
                return "error: " + e.Message;
            }
        }
    }
}
