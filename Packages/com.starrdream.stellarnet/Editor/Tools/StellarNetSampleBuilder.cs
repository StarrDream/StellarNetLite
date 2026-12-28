#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace StellarNet.Lite.Editor
{
    /// <summary>
    /// 供 Control Center 与 MCP Server 调用的构建与纯 C# 控制台服务端启动工具（不再污染顶部菜单栏）。
    /// </summary>
    public static class StellarNetSampleBuilder
    {
        public static bool LaunchPureCSharpConsoleServer(out string info)
        {
            string pkgRoot = Path.GetFullPath("Packages/com.starrdream.stellarnet");
            string batPath = Path.Combine(pkgRoot, "ServerTemplate~", "RunServer.bat");
            if (!File.Exists(batPath))
            {
                info = "未找到 RunServer.bat: " + batPath;
                Debug.LogError("[StellarNetSampleBuilder] " + info);
                return false;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = batPath,
                WorkingDirectory = Path.GetDirectoryName(batPath),
                UseShellExecute = true
            });
            info = "已启动纯 C# (.NET 8) 控制台服务端: " + batPath;
            Debug.Log("[StellarNetSampleBuilder] " + info);
            return true;
        }

        public static bool BuildStateSyncDemo(out string outputExePath)
        {
            return BuildSampleBySceneName("StateSyncDemo", "StateSyncDemo", out outputExePath);
        }

        public static bool BuildLockstepDemo(out string outputExePath)
        {
            return BuildSampleBySceneName("LockstepDemo", "LockstepDemo", out outputExePath);
        }

        public static bool BuildSampleBySceneName(string sceneAssetName, string outputFolderName, out string exePath)
        {
            exePath = string.Empty;
            string scenePath = FindScenePath(sceneAssetName);
            if (string.IsNullOrEmpty(scenePath))
            {
                Debug.LogError($"[StellarNetSampleBuilder] 未找到场景 '{sceneAssetName}.unity'，请先导入对应 Sample。");
                return false;
            }

            PlayerSettings.runInBackground = true;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1280;
            PlayerSettings.defaultScreenHeight = 720;
            PlayerSettings.resizableWindow = true;

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string outputDir = Path.Combine(projectRoot, "Builds", outputFolderName);
            Directory.CreateDirectory(outputDir);
            exePath = Path.Combine(outputDir, outputFolderName + ".exe");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { scenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result == BuildResult.Succeeded)
            {
                Debug.Log($"[StellarNetSampleBuilder] 构建成功: {exePath} ({report.summary.totalSize / (1024f * 1024f):F1} MB)");
                return true;
            }

            Debug.LogError($"[StellarNetSampleBuilder] 构建失败: Result={report.summary.result}, Errors={report.summary.totalErrors}");
            return false;
        }

        public static string FindScenePath(string sceneName)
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
