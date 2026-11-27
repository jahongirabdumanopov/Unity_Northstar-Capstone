// AI Director - starts the director dashboard's bridge together with Unity.
//
// The dashboard lives next to Assets/ in ai-multiview-director/. Its bridge (a small Node.js program) finds the game by
// itself - the Quest over USB or Wi-Fi, or Play mode in this editor - relays the program feed and the five shot
// previews, and opens the dashboard in the browser the moment the game starts on the headset.
//
// This script runs the bridge in the background while the project is open, so there is nothing to start by hand:
// open the project, Build and Run (or launch NorthStar on the headset), and the dashboard appears.
//
//   Window > AI Director > Dashboard > Open Dashboard / Start Bridge / Stop Bridge / Show Bridge Log
//   Window > AI Director > Dashboard > Start Automatically with Unity      (on by default)
//   Window > AI Director > Dashboard > Also Open on Play in the Editor     (off by default)
//
// Needs Node.js 18+ (https://nodejs.org, LTS). Nothing else to install.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AICameraDirector.Editor
{
    [InitializeOnLoad]
    public static class DashboardLauncher
    {
        private const string MenuRoot = "Window/AI Director/Dashboard/";
        private const string AutoStartKey = "AIDirector.Dashboard.AutoStart";
        private const string OpenOnPlayKey = "AIDirector.Dashboard.OpenOnEditorPlay";
        private const string NodePathKey = "AIDirector.Dashboard.NodePath";
        private const string PidKey = "AIDirector.Dashboard.Pid";            // SessionState: survives script reloads, not editor restarts
        private const string StoppedKey = "AIDirector.Dashboard.UserStopped";
        private const string WarnedKey = "AIDirector.Dashboard.Warned";
        private const string TokenKey = "AIDirector.Dashboard.Token";        // lets this editor (and only it) shut the bridge down

        public static string Folder => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ai-multiview-director"));
        public static string BridgeFolder => Path.Combine(Folder, "bridge");
        public static string LogPath => Path.Combine(BridgeFolder, "bridge.log");
        public static int Port => ReadPort();
        public static string DashboardUrl => $"http://localhost:{Port}/";

        private static bool s_starting;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<Action> s_mainThread = new();

        static DashboardLauncher()
        {
            EditorApplication.quitting += () => StopIfWeStartedIt();
            EditorApplication.update += () => { while (s_mainThread.TryDequeue(out var action)) action(); };
            if (Application.isBatchMode) return;
            EditorApplication.delayCall += () =>
            {
                if (EditorPrefs.GetBool(AutoStartKey, true) && !SessionState.GetBool(StoppedKey, false)) EnsureRunning(false);
            };
        }

        // ---------------------------------------------------------------- menu

        [MenuItem(MenuRoot + "Open Dashboard", priority = 2060)]
        public static void OpenDashboard()
        {
            SessionState.SetBool(StoppedKey, false);
            EnsureRunning(true);
        }

        [MenuItem(MenuRoot + "Start Bridge", priority = 2061)]
        public static void StartMenu()
        {
            SessionState.SetBool(StoppedKey, false);
            EnsureRunning(false);
        }

        [MenuItem(MenuRoot + "Stop Bridge", priority = 2062)]
        public static void StopMenu()
        {
            SessionState.SetBool(StoppedKey, true); // don't start again by itself until the editor restarts
            if (!StopIfWeStartedIt())
                Debug.Log("[AIDirector] the dashboard bridge wasn't started by Unity (close its terminal window to stop it)");
        }

        [MenuItem(MenuRoot + "Show Bridge Log", priority = 2063)]
        public static void ShowLog()
        {
            if (File.Exists(LogPath)) EditorUtility.OpenWithDefaultApp(LogPath);
            else Debug.Log("[AIDirector] no bridge log yet: " + LogPath);
        }

        [MenuItem(MenuRoot + "Start Automatically with Unity", priority = 2080)]
        public static void ToggleAutoStart()
        {
            var on = !EditorPrefs.GetBool(AutoStartKey, true);
            EditorPrefs.SetBool(AutoStartKey, on);
            Debug.Log("[AIDirector] dashboard bridge starts with Unity: " + (on ? "on" : "off"));
            if (on) StartMenu();
        }

        [MenuItem(MenuRoot + "Start Automatically with Unity", true)]
        private static bool ToggleAutoStartValidate()
        {
            Menu.SetChecked(MenuRoot + "Start Automatically with Unity", EditorPrefs.GetBool(AutoStartKey, true));
            return true;
        }

        [MenuItem(MenuRoot + "Also Open on Play in the Editor", priority = 2081)]
        public static void ToggleOpenOnPlay()
        {
            var on = !EditorPrefs.GetBool(OpenOnPlayKey, false);
            EditorPrefs.SetBool(OpenOnPlayKey, on);
            Debug.Log("[AIDirector] open the dashboard when Play starts in the editor: " + (on ? "on" : "off") + " (restarting the bridge)");
            if (StopIfWeStartedIt()) EditorApplication.delayCall += () => EnsureRunning(false);
        }

        [MenuItem(MenuRoot + "Also Open on Play in the Editor", true)]
        private static bool ToggleOpenOnPlayValidate()
        {
            Menu.SetChecked(MenuRoot + "Also Open on Play in the Editor", EditorPrefs.GetBool(OpenOnPlayKey, false));
            return true;
        }

        // ---------------------------------------------------------------- start / stop

        /// <summary>Start the bridge unless it is already running. Main thread only. Safe to call often.</summary>
        public static void EnsureRunning(bool openBrowser)
        {
            if (s_starting) return;
            var server = Path.Combine(BridgeFolder, "server.js");
            if (!File.Exists(server))
            {
                if (openBrowser) Debug.LogWarning("[AIDirector] dashboard not found at " + Folder);
                return;
            }

            // Everything that touches Unity APIs happens here, on the main thread.
            var port = Port;
            var url = DashboardUrl;
            var adb = AIDirectorQuestTools.AdbPath();
            var configuredNode = EditorPrefs.GetString(NodePathKey, "");
            var openOnPlay = EditorPrefs.GetBool(OpenOnPlayKey, false);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var warned = SessionState.GetBool(WarnedKey, false);
            var token = SessionState.GetString(TokenKey, "");
            if (token.Length == 0) { token = Guid.NewGuid().ToString("N"); SessionState.SetString(TokenKey, token); }
            s_starting = true;

            Task.Run(() =>
            {
                string message = null, warning = null;
                var pid = 0;
                try
                {
                    if (IsBridgeRunning(port)) { message = null; }
                    else
                    {
                        var node = FindNode(configuredNode, home);
                        if (node == null)
                        {
                            warning = "[AIDirector] Node.js not found, so the director dashboard can't start. Install the LTS version from https://nodejs.org " +
                                      "and restart Unity (or set its path with EditorPrefs \"" + NodePathKey + "\").";
                        }
                        else
                        {
                            pid = Launch(node, adb, openOnPlay, token);
                            for (var i = 0; i < 30 && !IsBridgeRunning(port); i++) System.Threading.Thread.Sleep(100);
                            message = IsBridgeRunning(port)
                                ? $"[AIDirector] director dashboard ready at {url} - it opens by itself when NorthStar starts on the headset (USB or Wi-Fi). Window > AI Director > Dashboard"
                                : $"[AIDirector] the dashboard bridge didn't start; see {LogPath}";
                        }
                    }
                }
                catch (Exception e)
                {
                    warning = "[AIDirector] could not start the dashboard bridge: " + e.Message;
                }

                s_mainThread.Enqueue(() =>
                {
                    s_starting = false;
                    if (pid != 0) SessionState.SetInt(PidKey, pid);
                    if (message != null) Debug.Log(message);
                    if (warning != null && (openBrowser || !warned)) { Debug.LogWarning(warning); SessionState.SetBool(WarnedKey, true); }
                    if (openBrowser && warning == null) Application.OpenURL(url);
                });
            });
        }

        private static int Launch(string node, string adb, bool openOnPlay, string token)
        {
            var windows = Application.platform == RuntimePlatform.WindowsEditor;
            // The shell redirects the output to bridge.log: nothing in Unity has to keep reading it (the editor reloads scripts).
            // Quoting works with both the Windows rules and Mono's shell-style parser on macOS.
            var info = windows
                ? new ProcessStartInfo("cmd.exe", $"/c \"\"{node}\" server.js >> bridge.log 2>&1\"")
                : new ProcessStartInfo("/bin/sh", $"-c \"exec \\\"{node}\\\" server.js >> bridge.log 2>&1\"");
            info.WorkingDirectory = BridgeFolder;
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            if (!string.IsNullOrEmpty(adb) && adb != "adb") info.EnvironmentVariables["ADB"] = adb;
            if (openOnPlay) info.EnvironmentVariables["AUTO_OPEN_EDITOR"] = "1";
            info.EnvironmentVariables["BRIDGE_TOKEN"] = token;
            var nodeDir = Path.GetDirectoryName(node);
            info.EnvironmentVariables["PATH"] = nodeDir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
            File.AppendAllText(Path.Combine(BridgeFolder, "bridge.log"), $"\n===== started by Unity {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({node}) =====\n");
            var process = Process.Start(info);
            return process?.Id ?? 0;
        }

        /// <summary>Stops the bridge if this editor session started it. Returns true if it did.</summary>
        public static bool StopIfWeStartedIt()
        {
            var pid = SessionState.GetInt(PidKey, 0);
            SessionState.EraseInt(PidKey);
            if (SessionState.GetString(TokenKey, "").Length == 0) return false; // this editor session never started one
            // Ask the bridge to exit. It only accepts this editor session's token, so a bridge started some other way
            // (start-bridge.command, another Unity) keeps running, and no unrelated process is ever killed.
            try
            {
                var request = (HttpWebRequest)WebRequest.Create($"http://127.0.0.1:{Port}/shutdown");
                request.Method = "POST";
                request.Timeout = 1000;
                request.Proxy = null;
                request.Headers["X-Bridge-Token"] = SessionState.GetString(TokenKey, "");
                request.ContentLength = 0;
                using var response = (HttpWebResponse)request.GetResponse();
                Debug.Log("[AIDirector] dashboard bridge stopped");
                return true;
            }
            catch (Exception)
            {
                // not running any more, or not ours
            }
            if (pid != 0 && Application.platform == RuntimePlatform.WindowsEditor)
            {
                try
                {
                    // cmd.exe started node: end that tree.
                    using var kill = Process.Start(new ProcessStartInfo("taskkill", $"/PID {pid} /T /F") { UseShellExecute = false, CreateNoWindow = true });
                    kill?.WaitForExit(3000);
                }
                catch { /* ignore */ }
            }
            return false;
        }

        // ---------------------------------------------------------------- helpers

        public static bool IsBridgeRunning(int port)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create($"http://127.0.0.1:{port}/status");
                request.Timeout = 700;
                request.ReadWriteTimeout = 700;
                request.Proxy = null;
                using var response = (HttpWebResponse)request.GetResponse();
                using var reader = new StreamReader(response.GetResponseStream());
                return reader.ReadToEnd().Contains("ai-multiview-director-bridge");
            }
            catch
            {
                return false;
            }
        }

        private static int ReadPort()
        {
            try
            {
                var env = Path.Combine(BridgeFolder, ".env");
                if (File.Exists(env))
                    foreach (var line in File.ReadAllLines(env))
                    {
                        var t = line.Trim();
                        if (t.StartsWith("PORT=") && int.TryParse(t.Substring(5).Trim().Trim('"', '\''), out var port) && port > 0) return port;
                    }
            }
            catch { /* default */ }
            return 8080;
        }

        /// <summary>
        /// Unity started from the Hub/Dock gets a minimal PATH, so look in the usual install places too
        /// (Homebrew, the nodejs.org installer, nvm, Volta, fnm), then ask a login shell as a last resort.
        /// </summary>
        private static string FindNode(string configured, string home)
        {
            var windows = Application.platform == RuntimePlatform.WindowsEditor;
            var exe = windows ? "node.exe" : "node";
            var candidates = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured.Trim());
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, exe));
            if (windows)
            {
                candidates.Add(@"C:\Program Files\nodejs\node.exe");
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Volta", "bin", "node.exe"));
            }
            else
            {
                candidates.Add("/opt/homebrew/bin/node");
                candidates.Add("/usr/local/bin/node");
                candidates.Add(Path.Combine(home, ".volta/bin/node"));
                candidates.Add(Path.Combine(home, ".local/bin/node"));
                foreach (var root in new[] { ".nvm/versions/node", ".fnm/node-versions", "Library/Application Support/fnm/node-versions" })
                {
                    var dir = Path.Combine(home, root);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var version in Directory.GetDirectories(dir).OrderByDescending(d => d, StringComparer.Ordinal))
                    {
                        candidates.Add(Path.Combine(version, "bin", "node"));
                        candidates.Add(Path.Combine(version, "installation", "bin", "node"));
                    }
                }
                candidates.Add("/usr/bin/node");
            }
            foreach (var c in candidates)
                if (File.Exists(c)) return c;

            if (windows) return null;
            try
            {
                using var shell = Process.Start(new ProcessStartInfo("/bin/zsh", "-lc \"command -v node\"")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true });
                var output = shell!.StandardOutput.ReadToEnd().Trim();
                shell.WaitForExit(5000);
                return File.Exists(output) ? output : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
