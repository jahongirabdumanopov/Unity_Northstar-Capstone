// Temporary: builds North Star for Windows x86_64 (Mono, non-development) for VR AI Director.
// Menu: Tools > VRAID > Build North Star (Windows x86_64). Writes a report to Logs/NorthStarWindowsBuild.txt.
using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;

public static class NorthStarWindowsBuild
{
    [MenuItem("Tools/VRAID/Build North Star (Windows x86_64)")]
    private static void Menu() => EditorApplication.delayCall += Build;

    // Batch: Unity -batchmode -quit -executeMethod NorthStarWindowsBuild.BuildBatch
    public static void BuildBatch() => Build();

    private static void Build()
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? "";
        var outDir = Path.Combine(home, "Desktop", "NorthStar-Windows");
        var report = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", "Logs", "NorthStarWindowsBuild.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(report));
        File.WriteAllText(report, "STARTED " + DateTime.Now.ToString("s") + "\n");

        var sb = new StringBuilder();
        try
        {
            EditorUserBuildSettings.development = false;
            PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = Path.Combine(outDir, "NorthStar.exe"),
                target = BuildTarget.StandaloneWindows64,
                targetGroup = BuildTargetGroup.Standalone,
                options = BuildOptions.None,
            };
            sb.AppendLine("scenes: " + scenes.Length);
            foreach (var s in scenes) sb.AppendLine("  " + s);
            var result = BuildPipeline.BuildPlayer(options);
            var summary = result.summary;
            sb.AppendLine("RESULT " + summary.result);
            sb.AppendLine("output: " + summary.outputPath);
            sb.AppendLine("platform: " + summary.platform);
            sb.AppendLine("totalSize: " + summary.totalSize);
            sb.AppendLine("totalTime: " + summary.totalTime);
            sb.AppendLine("errors: " + summary.totalErrors + " warnings: " + summary.totalWarnings);
            foreach (var step in result.steps)
                foreach (var m in step.messages)
                    if (m.type == UnityEngine.LogType.Error || m.type == UnityEngine.LogType.Exception)
                        sb.AppendLine("ERROR [" + step.name + "] " + m.content);
        }
        catch (Exception e)
        {
            sb.AppendLine("RESULT Exception");
            sb.AppendLine(e.ToString());
        }
        File.AppendAllText(report, sb.ToString() + "FINISHED " + DateTime.Now.ToString("s") + "\n");
    }
}
