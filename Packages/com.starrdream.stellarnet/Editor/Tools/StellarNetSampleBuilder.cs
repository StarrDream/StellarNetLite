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
        public static bool LaunchPureCSharpConsoleServer(out string info, string servicesProfile = null, string transport = null)
        {
            var prof = ServerExport.ServerExporter.LoadProjectServerProfile();
            string pkgRoot = ServerExport.ServerExporter.ResolvePackageRootPath();
            string batPath = Path.Combine(pkgRoot, "ServerTemplate~", "RunServer.bat");
            if (!File.Exists(batPath))
            {
                info = "未找到 RunServer.bat: " + batPath;
                Debug.LogError("[StellarNetSampleBuilder] " + info);
                return false;
            }

            string profile = string.IsNullOrWhiteSpace(servicesProfile) ? prof.BuildServicesArgument() : servicesProfile.Trim();
            string tr = string.IsNullOrWhiteSpace(transport) ? prof.Transport : transport.Trim();
            string projCfgDir = ServerExport.ServerExporter.ProjectNetConfigDir;
            string cfgArg = Directory.Exists(projCfgDir) ? $" --config-dir \"{projCfgDir}\"" : string.Empty;
            string args = $"--transport {tr} --services {profile}{cfgArg}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = batPath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(batPath),
                UseShellExecute = true
            });
            info = $"已按配置启动纯 C# 控制台服务端 ({args})";
            Debug.Log("[StellarNetSampleBuilder] " + info);
            return true;
        }

        /// <summary>
        /// 按配置中心 (server_profile.json / netconfig.json / database_config.json) 裁剪导出并构建独立 .NET 8 服务端发布包。
        /// </summary>
        public static bool BuildOnDemandConsoleServer(string outputDir, string servicesProfile, string transport, out string message)
        {
            var opts = ServerExport.ServerExportOptions.LoadSaved();
            opts.OutputDirectory = outputDir;
            return BuildOnDemandConsoleServer(opts, servicesProfile, transport, out message);
        }

        public static bool BuildOnDemandConsoleServer(ServerExport.ServerExportOptions options, out string message)
        {
            var prof = ServerExport.ServerExporter.LoadProjectServerProfile();
            return BuildOnDemandConsoleServer(options, prof.BuildServicesArgument(), prof.Transport, out message);
        }

        public static bool BuildOnDemandConsoleServer(ServerExport.ServerExportOptions options, string servicesProfile, string transport, out string message)
        {
            var prof = ServerExport.ServerExporter.LoadProjectServerProfile();
            string profile = string.IsNullOrWhiteSpace(servicesProfile) ? prof.BuildServicesArgument() : servicesProfile.Trim();
            string tr = string.IsNullOrWhiteSpace(transport) ? prof.Transport : transport.Trim();

            ServerExport.ServerExportResult exp = ServerExport.ServerExporter.ExportServerProject(options);
            if (!exp.Success)
            {
                message = "导出服务端失败: " + exp.Message;
                return false;
            }

            string csproj = Path.Combine(exp.OutputDirectory, "ServerHost", "StellarNet.ServerHost.csproj");
            string rid = string.IsNullOrWhiteSpace(options.TargetRuntime) ? "portable" : options.TargetRuntime.Trim().ToLowerInvariant();
            string publishDir = Path.Combine(exp.OutputDirectory, "Publish", rid);
            string ridArg = rid == "portable" ? string.Empty : $"-r {rid} --self-contained false";

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"publish \"{csproj}\" -c Release {ridArg} -o \"{publishDir}\" --nologo",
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
                string launchCmd = rid == "win-x64"
                    ? "\"%~dp0StellarNet.ServerHost.exe\" --config-dir \"%~dp0..\\..\\Config\" %*"
                    : "dotnet \"%~dp0StellarNet.ServerHost.dll\" --config-dir \"%~dp0..\\..\\Config\" %*";
                File.WriteAllText(startBat, $"@echo off\r\nchcp 65001 >nul\r\n{launchCmd}\r\npause\r\n", new System.Text.UTF8Encoding(false));

                string startSh = Path.Combine(publishDir, "start-server.sh");
                string shCmd = rid == "linux-x64"
                    ? "\"$(dirname \"$0\")/StellarNet.ServerHost\" --config-dir \"$(dirname \"$0\")/../../Config\" \"$@\""
                    : "dotnet \"$(dirname \"$0\")/StellarNet.ServerHost.dll\" --config-dir \"$(dirname \"$0\")/../../Config\" \"$@\"";
                File.WriteAllText(startSh, $"#!/usr/bin/env sh\nset -e\n{shCmd}\n", new System.Text.UTF8Encoding(false));

                if (options.BusinessTarget == ServerExport.ServerBusinessTarget.Hotfix)
                {
                    ServerExport.HotfixBuildResult hfRes = ServerExport.ServerExporter.BuildHotfixDll(exp.OutputDirectory, syncBusinessCodeFirst: false);
                    if (!hfRes.Success)
                    {
                        message = "Host 发布成功，但自动编译初始热更 DLL 失败: " + hfRes.Message;
                        Debug.LogError("[StellarNetSampleBuilder] " + message);
                        return false;
                    }
                }
                else
                {
                    // Host 模式下清理旧的残留热更 DLL，避免启动时被历史 Hotfix 覆盖 Host 内置业务代码
                    string pubHotfixDir = Path.Combine(publishDir, "Hotfix");
                    if (Directory.Exists(pubHotfixDir))
                    {
                        foreach (string oldDll in Directory.GetFiles(pubHotfixDir, "StellarNet.ServerHotfix*.dll"))
                        {
                            try { File.Delete(oldDll); } catch { }
                        }
                    }
                }

                message = $"构建成功 ({rid} · {tr.ToUpperInvariant()} · 模式:{options.BusinessTarget} · 插件[{string.Join("+", prof.GetEnabledPluginNames())}]): {publishDir}";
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
