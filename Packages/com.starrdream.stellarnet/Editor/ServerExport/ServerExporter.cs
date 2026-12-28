#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace StellarNet.Lite.Editor.ServerExport
{
    public enum ServerBusinessTarget
    {
        Host = 0,
        Hotfix = 1
    }

    /// <summary>
    /// 正式项目服务端导出配置（支持持久化在 EditorPrefs，按工程独立记忆）。
    /// </summary>
    [Serializable]
    public sealed class ServerExportOptions
    {
        public string OutputDirectory = string.Empty;
        public string BusinessSourceDirs = "Assets/Scripts/StellarNet;Assets/Game/Shared;Assets/Game/Server";
        public bool IncludeGeneratedRegistries = true;
        public ServerBusinessTarget BusinessTarget = ServerBusinessTarget.Host;
        public string TargetRuntime = "portable"; // portable | win-x64 | linux-x64

        private static string PrefPrefix => $"StellarNet.Export.{Application.productName}.";

        public static ServerExportOptions LoadSaved()
        {
            string defaultOut = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ServerBuild"));
            return new ServerExportOptions
            {
                OutputDirectory = EditorPrefs.GetString(PrefPrefix + "OutDir", defaultOut),
                BusinessSourceDirs = EditorPrefs.GetString(PrefPrefix + "BizDirs", "Assets/Scripts/StellarNet;Assets/Game/Shared;Assets/Game/Server"),
                IncludeGeneratedRegistries = EditorPrefs.GetBool(PrefPrefix + "IncludeGen", true),
                BusinessTarget = (ServerBusinessTarget)EditorPrefs.GetInt(PrefPrefix + "BizTarget", (int)ServerBusinessTarget.Host),
                TargetRuntime = EditorPrefs.GetString(PrefPrefix + "Runtime", "portable")
            };
        }

        public void Save()
        {
            EditorPrefs.SetString(PrefPrefix + "OutDir", OutputDirectory ?? string.Empty);
            EditorPrefs.SetString(PrefPrefix + "BizDirs", BusinessSourceDirs ?? string.Empty);
            EditorPrefs.SetBool(PrefPrefix + "IncludeGen", IncludeGeneratedRegistries);
            EditorPrefs.SetInt(PrefPrefix + "BizTarget", (int)BusinessTarget);
            EditorPrefs.SetString(PrefPrefix + "Runtime", TargetRuntime ?? "portable");
        }
    }

    /// <summary>
    /// 服务端导出结果。
    /// </summary>
    public sealed class ServerExportResult
    {
        public bool Success;
        public string OutputDirectory;
        public string Message;
        public int ExportedBusinessFiles;
        public int ExportedGeneratedFiles;
        public int SkippedUnityFiles;
    }

    /// <summary>
    /// .NET 8 独立无头服务端导出器与热更编译推送工具。
    /// 完整打包：
    /// 1) UPM 包纯 C# 核心 Runtime (Shared/Server/Transports) + Extensions (HttpWeakNet/StateSync/Lockstep)
    /// 2) ServerHost + ServerHotfix + PersistenceProviders + Deploy (Dockerfile / docker-compose / systemd)
    /// 3) 当前 Unity 工程的纯 C# 业务代码（自动跳过含 UnityEngine/MonoBehaviour 的客户端文件）与静态协议/模块注册表
    /// 4) 当前 Unity 工程的网络配置 (netconfig.json) 与数据库配置 (database_config.json)
    /// </summary>
    public static class ServerExporter
    {
        private const string PackageName = "com.starrdream.stellarnet";

        private static readonly HashSet<string> UnityOnlyGeneratedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "NetPrefabConsts.cs",
            "AutoRuntimeFeatureRegistry.cs"
        };

        public static void ExportWithFolderPicker()
        {
            var opts = ServerExportOptions.LoadSaved();
            string selected = EditorUtility.SaveFolderPanel("选择 .NET 8 无头服务端导出目录", opts.OutputDirectory, "StellarNetServer");
            if (string.IsNullOrEmpty(selected)) return;

            opts.OutputDirectory = selected;
            opts.Save();

            ServerExportResult result = ExportServerProject(opts);
            if (result.Success)
            {
                EditorUtility.DisplayDialog("导出成功", $"{result.Message}\n\n可执行:\ndotnet run --project ServerHost/StellarNet.ServerHost.csproj", "确定");
            }
            else
            {
                EditorUtility.DisplayDialog("导出失败", result.Message, "确定");
            }
        }

        /// <summary>
        /// 使用默认/已保存业务配置导出独立 .NET 8 服务端工程目录（兼容旧调用与 MCP）。
        /// </summary>
        public static ServerExportResult ExportServerProject(string outputDirectory)
        {
            var opts = ServerExportOptions.LoadSaved();
            opts.OutputDirectory = outputDirectory;
            return ExportServerProject(opts);
        }

        /// <summary>
        /// 按完整选项导出独立可编译、可 Docker 部署的 .NET 8 服务端工程目录。
        /// </summary>
        public static ServerExportResult ExportServerProject(ServerExportOptions options)
        {
            if (options == null || string.IsNullOrWhiteSpace(options.OutputDirectory))
            {
                return new ServerExportResult { Success = false, Message = "导出目录为空" };
            }

            string packageRoot = ResolvePackageRootPath();
            if (string.IsNullOrEmpty(packageRoot) || !Directory.Exists(packageRoot))
            {
                return new ServerExportResult { Success = false, Message = $"无法定位 UPM 包根目录 ({PackageName})" };
            }

            string templateRoot = Path.Combine(packageRoot, "ServerTemplate~");
            if (!Directory.Exists(templateRoot))
            {
                return new ServerExportResult { Success = false, Message = $"未找到服务端模板目录: {templateRoot}" };
            }

            try
            {
                string destRoot = Path.GetFullPath(options.OutputDirectory);
                Directory.CreateDirectory(destRoot);

                // 1. 拷贝纯 C# 运行时源码（Shared / Server / Transports）
                string destRuntime = Path.Combine(destRoot, "Runtime");
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Shared"), Path.Combine(destRuntime, "Shared"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Server"), Path.Combine(destRuntime, "Server"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Transports"), Path.Combine(destRuntime, "Transports"));

                // 2. 拷贝全部扩展的服务端与共享纯 C# 源码
                string destExt = Path.Combine(destRoot, "Extensions");
                CopyExtensionServerAndShared(packageRoot, destExt, "DefaultGameFlow");
                CopyExtensionServerAndShared(packageRoot, destExt, "HttpWeakNet");
                CopyExtensionServerAndShared(packageRoot, destExt, "StateSync");
                CopyExtensionServerAndShared(packageRoot, destExt, "Lockstep");
                CopyExtensionServerAndShared(packageRoot, destExt, "NetworkMonitoring");
                CopyExtensionServerAndShared(packageRoot, destExt, "ObjectSync");
                CopyExtensionServerAndShared(packageRoot, destExt, "Replay");
                CopyExtensionServerAndShared(packageRoot, destExt, "RoomFlow");

                // 3. 拷贝 ServerHost、ServerHotfix、PersistenceProviders、Dockerfile
                CopyDirectoryFiltered(Path.Combine(templateRoot, "ServerHost"), Path.Combine(destRoot, "ServerHost"));
                CopyDirectoryFiltered(Path.Combine(templateRoot, "ServerHotfix"), Path.Combine(destRoot, "ServerHotfix"));
                CopyDirectoryFiltered(Path.Combine(templateRoot, "PersistenceProviders"), Path.Combine(destRoot, "PersistenceProviders"));

                string dockerSrc = Path.Combine(templateRoot, "Dockerfile");
                if (File.Exists(dockerSrc))
                {
                    File.Copy(dockerSrc, Path.Combine(destRoot, "Dockerfile"), true);
                }

                // 4. 重写导出后的 ServerHost.csproj 与 ServerHotfix.csproj 相对路径与服务端条件编译宏
                string exportedHostCsproj = Path.Combine(destRoot, "ServerHost", "StellarNet.ServerHost.csproj");
                if (File.Exists(exportedHostCsproj))
                {
                    string csprojText = File.ReadAllText(exportedHostCsproj, Encoding.UTF8);
                    csprojText = csprojText.Replace(@"..\..\Runtime\", @"..\Runtime\");
                    csprojText = csprojText.Replace(@"..\..\Extensions\", @"..\Extensions\");
                    File.WriteAllText(exportedHostCsproj, csprojText, new UTF8Encoding(false));
                }

                string exportedHotfixCsproj = Path.Combine(destRoot, "ServerHotfix", "StellarNet.ServerHotfix.csproj");
                if (File.Exists(exportedHotfixCsproj))
                {
                    string hfText = File.ReadAllText(exportedHotfixCsproj, Encoding.UTF8);
                    if (!hfText.Contains("STELLARNET_SERVER_ONLY"))
                    {
                        hfText = hfText.Replace(
                            "<AssemblyName>StellarNet.ServerHotfix</AssemblyName>",
                            "<AssemblyName>StellarNet.ServerHotfix</AssemblyName>\n    <DefineConstants>$(DefineConstants);STELLARNET_SERVER_ONLY</DefineConstants>");
                        File.WriteAllText(exportedHotfixCsproj, hfText, new UTF8Encoding(false));
                    }
                }

                // 5. 自动导出当前 Unity 工程的纯 C# 业务代码 + 静态生成服务端注册表
                string businessRootName = options.BusinessTarget == ServerBusinessTarget.Hotfix ? "ServerHotfix" : "ServerHost";
                string destBusinessDir = Path.Combine(destRoot, businessRootName, "GameBusiness");
                if (Directory.Exists(destBusinessDir))
                {
                    try { Directory.Delete(destBusinessDir, true); } catch { }
                }

                int exportedBiz = 0;
                int skippedUnity = 0;
                string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                if (!string.IsNullOrWhiteSpace(options.BusinessSourceDirs))
                {
                    string[] rawDirs = options.BusinessSourceDirs.Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < rawDirs.Length; i++)
                    {
                        string rel = rawDirs[i].Trim();
                        if (string.IsNullOrEmpty(rel)) continue;
                        string srcDir = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(projectRoot, rel));
                        if (!Directory.Exists(srcDir)) continue;

                        string safeFolderName = SanitizeFolderSegment(rel);
                        string subDest = Path.Combine(destBusinessDir, safeFolderName);
                        CopyPureCSharpBusinessFiles(srcDir, subDest, ref exportedBiz, ref skippedUnity);
                    }
                }

                int exportedGen = 0;
                if (options.IncludeGeneratedRegistries)
                {
                    string genSrc = Path.Combine(Application.dataPath, "StellarNetLiteGenerated");
                    if (Directory.Exists(genSrc))
                    {
                        string genDest = Path.Combine(destRoot, "ServerHost", "GameGenerated");
                        if (Directory.Exists(genDest))
                        {
                            try { Directory.Delete(genDest, true); } catch { }
                        }
                        CopyServerGeneratedRegistries(genSrc, genDest, ref exportedGen, ref skippedUnity);
                    }
                }

                // 6. 合并配置：先拷贝模板默认配置，再用工程 Assets/StreamingAssets/NetConfig 覆盖（确保 netconfig.json 与 database_config.json 均完整）
                string destConfig = Path.Combine(destRoot, "Config");
                if (Directory.Exists(Path.Combine(templateRoot, "Config")))
                {
                    CopyDirectoryFiltered(Path.Combine(templateRoot, "Config"), destConfig);
                }
                string projectConfig = Path.Combine(Application.streamingAssetsPath, "NetConfig");
                if (Directory.Exists(projectConfig))
                {
                    CopyDirectoryFiltered(projectConfig, destConfig);
                }

                // 7. 生成 Windows / Linux 快捷启动脚本
                string runBat = "@echo off\r\nchcp 65001 >nul\r\ndotnet run --project ServerHost\\StellarNet.ServerHost.csproj -- --transport kcp --config-dir Config --admin-port 18090 %*\r\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.bat"), runBat, new UTF8Encoding(false));

                string runSh = "#!/usr/bin/env sh\nset -e\ndotnet run --project ServerHost/StellarNet.ServerHost.csproj -- --transport kcp --config-dir Config --admin-port 18090 \"$@\"\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.sh"), runSh, new UTF8Encoding(false));

                string summary = $"导出成功: {destRoot}（业务源码 {exportedBiz} 个 -> {businessRootName}，生成注册表 {exportedGen} 个，自动跳过客户端 Unity 文件 {skippedUnity} 个）";
                NetLogger.LogInfo("ServerExporter", summary);
                return new ServerExportResult
                {
                    Success = true,
                    OutputDirectory = destRoot,
                    Message = summary,
                    ExportedBusinessFiles = exportedBiz,
                    ExportedGeneratedFiles = exportedGen,
                    SkippedUnityFiles = skippedUnity
                };
            }
            catch (Exception ex)
            {
                NetLogger.LogError("ServerExporter", $"导出服务端失败: {ex.Message}");
                return new ServerExportResult { Success = false, Message = ex.Message };
            }
        }

        /// <summary>
        /// 编译导出目录下的 ServerHotfix 工程为独立可热更新 DLL（输出至 Hotfix/StellarNet.ServerHotfix.dll）。
        /// </summary>
        public static (bool Success, string DllPath, string Message) BuildHotfixDll(string exportedServerDir)
        {
            if (string.IsNullOrWhiteSpace(exportedServerDir) || !Directory.Exists(exportedServerDir))
            {
                return (false, string.Empty, "请先导出 .NET 8 服务端工程，再编译热更 DLL。");
            }

            string hotfixCsproj = Path.Combine(exportedServerDir, "ServerHotfix", "StellarNet.ServerHotfix.csproj");
            if (!File.Exists(hotfixCsproj))
            {
                return (false, string.Empty, $"未找到热更工程文件: {hotfixCsproj}");
            }

            string outHotfixDir = Path.Combine(exportedServerDir, "Hotfix");
            Directory.CreateDirectory(outHotfixDir);

            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{hotfixCsproj}\" -c Release -o \"{outHotfixDir}\" --nologo",
                WorkingDirectory = exportedServerDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            try
            {
                using (var proc = Process.Start(psi))
                {
                    string stdout = proc.StandardOutput.ReadToEnd();
                    string stderr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(120000);
                    string dllPath = Path.Combine(outHotfixDir, "StellarNet.ServerHotfix.dll");
                    if (proc.ExitCode != 0 || !File.Exists(dllPath))
                    {
                        return (false, string.Empty, $"编译 ServerHotfix 失败 (Exit={proc.ExitCode}): {stderr}\n{stdout}");
                    }

                    return (true, dllPath, $"热更 DLL 编译成功: {dllPath}");
                }
            }
            catch (Exception ex)
            {
                return (false, string.Empty, "调用 dotnet build 异常: " + ex.Message);
            }
        }

        /// <summary>
        /// 统一解析项目可写的数据库配置文件路径（优先 Assets/StreamingAssets/NetConfig/database_config.json，避免写入只读 PackageCache）。
        /// </summary>
        public static string ResolveProjectDatabaseConfigPath(bool forWrite)
        {
            string projectDbPath = Path.Combine(Application.streamingAssetsPath, "NetConfig", "database_config.json");
            if (forWrite || File.Exists(projectDbPath))
            {
                return projectDbPath;
            }

            string templateDbPath = Path.Combine(ResolvePackageRootPath(), "ServerTemplate~", "Config", "database_config.json");
            return File.Exists(templateDbPath) ? templateDbPath : projectDbPath;
        }

        /// <summary>
        /// 向运行中的 .NET 8 无头服务端推送热更新 DLL 字节流（零断线热切）。
        /// </summary>
        public static async Task<(bool Success, string ResponseBody)> PushHotfixDllAsync(string adminBaseUrl, string dllPath)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                return (false, $"热更 DLL 不存在: {dllPath}");
            }

            try
            {
                string url = $"{adminBaseUrl.TrimEnd('/')}/admin/hotfix?name={Uri.EscapeDataString(Path.GetFileNameWithoutExtension(dllPath))}";
                byte[] bytes = File.ReadAllBytes(dllPath);
                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                using (var content = new ByteArrayContent(bytes))
                {
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    HttpResponseMessage resp = await client.PostAsync(url, content);
                    string body = await resp.Content.ReadAsStringAsync();
                    return (resp.IsSuccessStatusCode, body);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// 触发运行中的 .NET 8 服务端立即重载配置文件。
        /// </summary>
        public static async Task<(bool Success, string ResponseBody)> TriggerConfigReloadAsync(string adminBaseUrl)
        {
            try
            {
                string url = $"{adminBaseUrl.TrimEnd('/')}/admin/reload-config";
                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
                {
                    HttpResponseMessage resp = await client.PostAsync(url, new StringContent("{}", Encoding.UTF8, "application/json"));
                    string body = await resp.Content.ReadAsStringAsync();
                    return (resp.IsSuccessStatusCode, body);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public static string ResolvePackageRootPath()
        {
            UnityEditor.PackageManager.PackageInfo info =
                UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ServerExporter).Assembly);
            if (info != null && !string.IsNullOrEmpty(info.resolvedPath))
            {
                return info.resolvedPath;
            }

            string fallback = Path.GetFullPath($"Packages/{PackageName}");
            return Directory.Exists(fallback) ? fallback : string.Empty;
        }

        private static void CopyExtensionServerAndShared(string packageRoot, string destExtRoot, string extName)
        {
            string srcShared = Path.Combine(packageRoot, "Extensions", extName, "Shared");
            string srcServer = Path.Combine(packageRoot, "Extensions", extName, "Server");
            if (Directory.Exists(srcShared))
            {
                CopyDirectoryFiltered(srcShared, Path.Combine(destExtRoot, extName, "Shared"));
            }
            if (Directory.Exists(srcServer))
            {
                CopyDirectoryFiltered(srcServer, Path.Combine(destExtRoot, extName, "Server"));
            }
        }

        private static void CopyPureCSharpBusinessFiles(string srcDir, string destDir, ref int exportedCount, ref int skippedUnityCount)
        {
            foreach (string file in Directory.GetFiles(srcDir, "*.cs"))
            {
                string text = File.ReadAllText(file, Encoding.UTF8);
                if (LooksLikeUnityClientOrEditorScript(file, text))
                {
                    skippedUnityCount++;
                    continue;
                }

                Directory.CreateDirectory(destDir);
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
                exportedCount++;
            }

            foreach (string subDir in Directory.GetDirectories(srcDir))
            {
                string name = Path.GetFileName(subDir);
                if (name.Equals("Editor", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Client", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyPureCSharpBusinessFiles(subDir, Path.Combine(destDir, name), ref exportedCount, ref skippedUnityCount);
            }
        }

        private static void CopyServerGeneratedRegistries(string srcDir, string destDir, ref int exportedCount, ref int skippedCount)
        {
            foreach (string file in Directory.GetFiles(srcDir, "*.cs"))
            {
                string fileName = Path.GetFileName(file);
                if (UnityOnlyGeneratedFiles.Contains(fileName))
                {
                    skippedCount++;
                    continue;
                }

                string text = File.ReadAllText(file, Encoding.UTF8);
                // 跳过尚未带 #if !STELLARNET_SERVER_ONLY 保护且硬依赖 ClientApp 的旧版生成文件
                if (text.Contains("StellarNet.Lite.Client.Core") && !text.Contains("STELLARNET_SERVER_ONLY"))
                {
                    skippedCount++;
                    continue;
                }

                Directory.CreateDirectory(destDir);
                File.Copy(file, Path.Combine(destDir, fileName), true);
                exportedCount++;
            }

            foreach (string subDir in Directory.GetDirectories(srcDir))
            {
                CopyServerGeneratedRegistries(subDir, Path.Combine(destDir, Path.GetFileName(subDir)), ref exportedCount, ref skippedCount);
            }
        }

        private static bool LooksLikeUnityClientOrEditorScript(string filePath, string content)
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.IndexOf("Client", StringComparison.OrdinalIgnoreCase) >= 0 && !content.Contains("STELLARNET_SERVER_ONLY"))
            {
                if (content.Contains("StellarNet.Lite.Client") || content.Contains("using UnityEngine"))
                {
                    return true;
                }
            }

            if (content.Contains("using UnityEngine") || content.Contains("using UnityEditor")
                || content.Contains(": MonoBehaviour") || content.Contains(": ScriptableObject")
                || content.Contains("StellarNet.Lite.Client.Core"))
            {
                return true;
            }

            return false;
        }

        private static string SanitizeFolderSegment(string raw)
        {
            string s = raw.Replace('\\', '_').Replace('/', '_').Replace(':', '_').Trim('_');
            return string.IsNullOrEmpty(s) ? "Custom" : s;
        }

        private static void CopyDirectoryFiltered(string sourceDir, string destDir)
        {
            if (!Directory.Exists(sourceDir)) return;
            Directory.CreateDirectory(destDir);

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".meta", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".asmdef", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string name = Path.GetFileName(subDir);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Data", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Logs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CopyDirectoryFiltered(subDir, Path.Combine(destDir, name));
            }
        }
    }
}
#endif
