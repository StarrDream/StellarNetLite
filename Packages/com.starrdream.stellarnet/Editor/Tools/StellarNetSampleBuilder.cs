#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace StellarNet.Lite.Editor
{
    /// <summary>
    /// 一键构建多客户端可运行的独立 Windows 示例程序（自动启用后台运行与窗口化模式，方便同机多开 2~4 个窗口联机）。
    /// </summary>
    public static class StellarNetSampleBuilder
    {
        [MenuItem("StellarNetLite/Launch Pure C# Console Server (.NET 8)", false, 490)]
        public static void LaunchPureCSharpConsoleServer()
        {
            string pkgRoot = Path.GetFullPath("Packages/com.starrdream.stellarnet");
            string batPath = Path.Combine(pkgRoot, "ServerTemplate~", "RunServer.bat");
            if (!File.Exists(batPath))
            {
                Debug.LogError("[StellarNetSampleBuilder] 未找到 RunServer.bat: " + batPath);
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = batPath,
                WorkingDirectory = Path.GetDirectoryName(batPath),
                UseShellExecute = true
            });
            Debug.Log("[StellarNetSampleBuilder] 已启动纯 C# (.NET 8) 控制台服务端窗口: " + batPath);
        }

        [MenuItem("StellarNetLite/Build Multi-Client Samples/1. Build SocialDemo (StateSync & Replay)", false, 501)]
        public static void BuildSocialDemo()
        {
            BuildSampleBySceneName("SocialDemoBoot", "SocialDemo");
        }

        [MenuItem("StellarNetLite/Build Multi-Client Samples/2. Build LockstepDemo (3D Humanoid Lockstep)", false, 502)]
        public static void BuildLockstepDemo()
        {
            BuildSampleBySceneName("LockstepDemo", "LockstepDemo");
        }

        [MenuItem("StellarNetLite/Build Multi-Client Samples/3. Build HybridSyncDemo (HTTP + StateSync + Lockstep)", false, 503)]
        public static void BuildHybridSyncDemo()
        {
            BuildSampleBySceneName("HybridSyncDemo", "HybridSyncDemo");
        }

        [MenuItem("StellarNetLite/Build Multi-Client Samples/4. Build HttpWeakNetDemo (3D Avatar Shop & HTTP)", false, 504)]
        public static void BuildHttpWeakNetDemo()
        {
            BuildSampleBySceneName("HttpWeakNetDemo", "HttpWeakNetDemo");
        }

        public static bool BuildSampleBySceneName(string sceneAssetName, string outputFolderName)
        {
            string scenePath = FindScenePath(sceneAssetName);
            if (string.IsNullOrEmpty(scenePath))
            {
                Debug.LogError($"[StellarNetSampleBuilder] 未找到场景 '{sceneAssetName}.unity'，请先在 Package Manager 中导入对应 Sample。");
                return false;
            }

            // 多开联机友好设置：允许后台运行、窗口化 1280x720 可缩放
            PlayerSettings.runInBackground = true;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1280;
            PlayerSettings.defaultScreenHeight = 720;
            PlayerSettings.resizableWindow = true;

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string outputDir = Path.Combine(projectRoot, "Builds", outputFolderName);
            Directory.CreateDirectory(outputDir);
            string exePath = Path.Combine(outputDir, outputFolderName + ".exe");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { scenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            Debug.Log($"[StellarNetSampleBuilder] 开始构建 {outputFolderName} -> {exePath} (Scene: {scenePath})");
            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result == BuildResult.Succeeded)
            {
                Debug.Log($"[StellarNetSampleBuilder] 构建成功! 输出: {exePath} ({report.summary.totalSize / (1024f * 1024f):F1} MB, 耗时 {report.summary.totalTime.TotalSeconds:F1}s)");
                return true;
            }

            Debug.LogError($"[StellarNetSampleBuilder] 构建失败: Result={report.summary.result}, Errors={report.summary.totalErrors}");
            return false;
        }

        private static string FindScenePath(string sceneName)
        {
            string[] guids = AssetDatabase.FindAssets($"{sceneName} t:Scene");
            foreach (string g in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(g);
                if (string.Equals(Path.GetFileNameWithoutExtension(path), sceneName, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }
            return null;
        }
    }
}
#endif
