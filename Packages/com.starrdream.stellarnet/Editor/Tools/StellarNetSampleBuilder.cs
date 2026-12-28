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
        public static bool LaunchPureCSharpConsoleServer(out string info, string servicesProfile = "all", string transport = "kcp")
        {
            string pkgRoot = Path.GetFullPath("Packages/com.starrdream.stellarnet");
            string batPath = Path.Combine(pkgRoot, "ServerTemplate~", "RunServer.bat");
            if (!File.Exists(batPath))
            {
                info = "未找到 RunServer.bat: " + batPath;
                Debug.LogError("[StellarNetSampleBuilder] " + info);
                return false;
            }

            string profile = string.IsNullOrWhiteSpace(servicesProfile) ? "all" : servicesProfile.Trim();
            string args = $"--transport {transport} --services {profile}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = batPath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(batPath),
                UseShellExecute = true
            });
            info = $"已按需启动纯 C# 控制台服务端 ({args})";
            Debug.Log("[StellarNetSampleBuilder] " + info);
            return true;
        }

        /// <summary>
        /// 按需构建独立纯 C# (.NET 8) 控制台服务端可执行程序（仅启用勾选的服务模块，生成专属启动脚本与 Release 产物）。
        /// </summary>
        public static bool BuildOnDemandConsoleServer(string outputDir, string servicesProfile, string transport, out string message)
        {
            string profile = string.IsNullOrWhiteSpace(servicesProfile) ? "all" : servicesProfile.Trim();
            ServerExport.ServerExportResult exp = ServerExport.ServerExporter.ExportServerProject(outputDir);
            if (!exp.Success)
            {
                message = "导出服务端失败: " + exp.Message;
                return false;
            }

            string csproj = Path.Combine(exp.OutputDirectory, "ServerHost", "StellarNet.ServerHost.csproj");
            string publishDir = Path.Combine(exp.OutputDirectory, "Publish");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"publish \"{csproj}\" -c Release -o \"{publishDir}\" --nologo",
                WorkingDirectory = exp.OutputDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            try
            {
                using (var proc = System.Diagnostics.Process.Start(psi))
                {
                    string stdOut = proc.StandardOutput.ReadToEnd();
                    string stdErr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(120000);
                    if (proc.ExitCode != 0)
                    {
                        message = $"dotnet publish 失败 (Exit={proc.ExitCode}): {stdErr}\n{stdOut}";
                        Debug.LogError("[StellarNetSampleBuilder] " + message);
                        return false;
                    }
                }

                string startBat = Path.Combine(publishDir, "StartServer.bat");
                File.WriteAllText(startBat,
                    $"@echo off\r\nchcp 65001 >nul\r\n\"%~dp0StellarNet.ServerHost.exe\" --transport {transport} --services {profile} --config-dir \"%~dp0..\\Config\" %*\r\npause\r\n",
                    new System.Text.UTF8Encoding(false));

                message = $"按需构建成功 (services={profile}): {startBat}";
                Debug.Log("[StellarNetSampleBuilder] " + message);
                return true;
            }
            catch (Exception ex)
            {
                message = "调用 dotnet publish 异常: " + ex.Message;
                Debug.LogError("[StellarNetSampleBuilder] " + message);
                return false;
            }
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
