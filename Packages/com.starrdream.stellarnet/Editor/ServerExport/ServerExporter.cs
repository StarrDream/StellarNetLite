#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.Server.Persistence;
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
    /// 服务端导出目录与业务源码配置（服务模块、端口、传输协议、数据库均以配置中心 JSON 为单一事实来源，不在此重复配置）。
    /// </summary>
    [Serializable]
    public sealed class ServerExportOptions
    {
        public const string DefaultAutoScanDirs = "Assets";
        private const string LegacyDefaultDirs = "Assets/Scripts/StellarNet;Assets/Game/Shared;Assets/Game/Server";

        public string OutputDirectory = string.Empty;
        public string BusinessSourceDirs = DefaultAutoScanDirs;
        public bool IncludeGeneratedRegistries = true;
        public ServerBusinessTarget BusinessTarget = ServerBusinessTarget.Host;
        public string TargetRuntime = "portable"; // portable | win-x64 | linux-x64

        private static string PrefPrefix => $"StellarNet.Export.{Application.productName}.";

        public static ServerExportOptions LoadSaved()
        {
            string defaultOut = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ServerBuild"));
            string savedDirs = EditorPrefs.GetString(PrefPrefix + "BizDirs", DefaultAutoScanDirs);
            if (string.IsNullOrWhiteSpace(savedDirs) || string.Equals(savedDirs.Trim(), LegacyDefaultDirs, StringComparison.OrdinalIgnoreCase))
            {
                savedDirs = DefaultAutoScanDirs;
            }

            return new ServerExportOptions
            {
                OutputDirectory = EditorPrefs.GetString(PrefPrefix + "OutDir", defaultOut),
                BusinessSourceDirs = savedDirs,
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

    public sealed class ServerExportResult
    {
        public bool Success;
        public string OutputDirectory;
        public string Message;
        public int ExportedBusinessFiles;
        public int ExportedGeneratedFiles;
        public int SkippedUnityFiles;
        public List<string> IncludedExtensions = new List<string>();
    }

    public sealed class HotfixBuildResult
    {
        public bool Success;
        public string DllPath;
        public string VersionedDllPath;
        public string ConsoleCommand;
        public string Message;
    }

    /// <summary>
    /// 按配置中心 (server_profile.json / netconfig.json / database_config.json) 执行物理裁剪导出的 .NET 8 服务端导出器。
    /// 例：配置为「仅帧同步」时，仅导出与编译 Lockstep 扩展及必要核心，物理剔除 StateSync / ObjectSync / HTTP / Demo 与未使用的数据库驱动包。
    /// </summary>
    public static class ServerExporter
    {
        private const string PackageName = "com.starrdream.stellarnet";

        private static readonly HashSet<string> UnityOnlyGeneratedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "NetPrefabConsts.cs",
            "AutoRuntimeFeatureRegistry.cs"
        };

        public static string ProjectNetConfigDir => Path.Combine(Application.streamingAssetsPath, "NetConfig");

        public static ServerProfileConfig LoadProjectServerProfile()
        {
            string projDir = ProjectNetConfigDir;
            string projFile = Path.Combine(projDir, ServerProfileConfig.ConfigFileName);
            if (File.Exists(projFile))
            {
                return ServerProfileConfig.LoadFromDirectory(projDir);
            }
            return new ServerProfileConfig();
        }

        public static void SaveProjectServerProfile(ServerProfileConfig profile)
        {
            if (profile == null) return;
            profile.SaveToDirectory(ProjectNetConfigDir);
            AssetDatabase.Refresh();
        }

        public static DatabaseConfig LoadProjectDatabaseConfig()
        {
            string path = ResolveProjectDatabaseConfigPath(forWrite: false);
            if (File.Exists(path))
            {
                try { return JsonConvert.DeserializeObject<DatabaseConfig>(File.ReadAllText(path)) ?? new DatabaseConfig(); }
                catch { }
            }
            return new DatabaseConfig();
        }

        public static void SaveProjectDatabaseConfig(DatabaseConfig cfg)
        {
            if (cfg == null) return;
            string writePath = ResolveProjectDatabaseConfigPath(forWrite: true);
            Directory.CreateDirectory(Path.GetDirectoryName(writePath));
            File.WriteAllText(writePath, JsonConvert.SerializeObject(cfg, Formatting.Indented), new UTF8Encoding(false));
            AssetDatabase.Refresh();
        }

        public static string ResolveProjectDatabaseConfigPath(bool forWrite)
        {
            string projectDbPath = Path.Combine(ProjectNetConfigDir, "database_config.json");
            if (forWrite || File.Exists(projectDbPath)) return projectDbPath;

            string templateDbPath = Path.Combine(ResolvePackageRootPath(), "ServerTemplate~", "Config", "database_config.json");
            return File.Exists(templateDbPath) ? templateDbPath : projectDbPath;
        }

        public static ServerExportResult ExportServerProject(string outputDirectory)
        {
            var opts = ServerExportOptions.LoadSaved();
            opts.OutputDirectory = outputDirectory;
            return ExportServerProject(opts);
        }

        /// <summary>
        /// 按配置中心单一事实来源执行物理裁剪导出。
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

            ServerProfileConfig profile = LoadProjectServerProfile();
            DatabaseConfig dbConfig = LoadProjectDatabaseConfig();

            try
            {
                string destRoot = Path.GetFullPath(options.OutputDirectory);
                Directory.CreateDirectory(destRoot);

                // 清理旧的裁剪目录，确保切换模式不残留多余源码
                TryDeleteDir(Path.Combine(destRoot, "Extensions"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHost", "Samples"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHost", "GameBusiness"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHost", "GameGenerated"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHotfix", "GameBusiness"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHotfix", "GameGenerated"));

                // 1. 拷贝纯 C# 运行时核心（Shared / Server / Transports）
                string destRuntime = Path.Combine(destRoot, "Runtime");
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Shared"), Path.Combine(destRuntime, "Shared"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Server"), Path.Combine(destRuntime, "Server"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Transports"), Path.Combine(destRuntime, "Transports"));

                // 2. 按插件清单物理拷贝选中的扩展（未启用插件彻底不导出、不编译）
                // 若项目业务代码直接使用了 C2S_Login / ServerRoomComponent / StellarNetAppManager，自动补齐核心登录与房间流扩展，避免客户端卡在登录鉴权
                bool effectiveRoomLobby = profile.EnableRoomLobby || ProjectUsesCoreLoginOrRoomFlow();
                if (effectiveRoomLobby && !profile.EnableRoomLobby)
                {
                    NetLogger.LogInfo("ServerExporter", "检测到项目业务代码使用了登录/房间核心流（C2S_Login / ServerRoomComponent），已自动装配 DefaultGameFlow + RoomFlow + NetworkMonitoring。");
                }

                string destExt = Path.Combine(destRoot, "Extensions");
                var includedExtensions = new List<string>();
                void CopyIfEnabled(bool enabled, string extName)
                {
                    if (!enabled) return;
                    CopyExtensionServerAndShared(packageRoot, destExt, extName);
                    includedExtensions.Add(extName);
                }

                CopyIfEnabled(profile.EnableLockstep, "Lockstep");
                CopyIfEnabled(profile.EnableStateSync, "StateSync");
                CopyIfEnabled(profile.EnableHttpWeakNet, "HttpWeakNet");
                CopyIfEnabled(effectiveRoomLobby, "DefaultGameFlow");
                CopyIfEnabled(effectiveRoomLobby, "RoomFlow");
                CopyIfEnabled(effectiveRoomLobby, "NetworkMonitoring");
                CopyIfEnabled(profile.EnableObjectSync, "ObjectSync");
                CopyIfEnabled(profile.EnableReplay, "Replay");

                // 3. 拷贝 ServerHost 框架（按启用插件与 Demo 开关物理裁剪 Samples 目录）
                CopyServerHostPruned(Path.Combine(templateRoot, "ServerHost"), Path.Combine(destRoot, "ServerHost"), profile);
                CopyDirectoryFiltered(Path.Combine(templateRoot, "ServerHotfix"), Path.Combine(destRoot, "ServerHotfix"));

                // 4. 按 Persistence 插件与数据库驱动物理裁剪数据库源码
                if (profile.EnablePersistence)
                {
                    CopyPersistenceProvidersPruned(Path.Combine(templateRoot, "PersistenceProviders"), Path.Combine(destRoot, "PersistenceProviders"), dbConfig.Provider);
                }
                else
                {
                    TryDeleteDir(Path.Combine(destRoot, "PersistenceProviders"));
                }

                string dockerSrc = Path.Combine(templateRoot, "Dockerfile");
                if (File.Exists(dockerSrc)) File.Copy(dockerSrc, Path.Combine(destRoot, "Dockerfile"), true);

                // 5. 动态生成精准裁剪后的 StellarNet.ServerHost.csproj（只包含选中插件与对应 NuGet！）
                WritePrunedServerHostCsproj(Path.Combine(destRoot, "ServerHost", "StellarNet.ServerHost.csproj"), profile, effectiveRoomLobby, dbConfig.Provider, includedExtensions);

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

                // 6. 拷贝当前 Unity 工程的纯 C# 业务代码（默认自动扫描 Assets 下所有纯 C# 服务端/共享脚本，跳过 Client/Editor/Samples）
                string businessRootName = options.BusinessTarget == ServerBusinessTarget.Hotfix ? "ServerHotfix" : "ServerHost";
                string destBusinessDir = Path.Combine(destRoot, businessRootName, "GameBusiness");
                int exportedBiz = 0;
                int skippedUnity = 0;
                string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string dirsSpec = string.IsNullOrWhiteSpace(options.BusinessSourceDirs)
                    ? ServerExportOptions.DefaultAutoScanDirs
                    : options.BusinessSourceDirs;

                string[] rawDirs = dirsSpec.Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < rawDirs.Length; i++)
                {
                    string rel = rawDirs[i].Trim();
                    if (string.IsNullOrEmpty(rel)) continue;
                    string srcDir = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(projectRoot, rel));
                    if (!Directory.Exists(srcDir)) continue;

                    CopyPureCSharpBusinessFiles(srcDir, Path.Combine(destBusinessDir, SanitizeFolderSegment(rel)), ref exportedBiz, ref skippedUnity);
                }

                // 7. 拷贝静态生成服务端注册表（先确保分片注册表已按扩展拆分并同步最新代码；再按 Host/Hotfix 目标自动装配）
                int exportedGen = 0;
                if (options.IncludeGeneratedRegistries)
                {
                    string genSrc = Path.Combine(Application.dataPath, "StellarNetLiteGenerated");
                    string legacyMonolithicShard = Path.Combine(genSrc, "Meta", "Generated_Lite_MessageMeta.cs");
                    if (!Directory.Exists(genSrc) || File.Exists(legacyMonolithicShard))
                    {
                        LiteProtocolScanner.ForceRun();
                    }
                    else
                    {
                        LiteProtocolScanner.ManualRun();
                    }

                    if (Directory.Exists(genSrc))
                    {
                        string genDest = Path.Combine(destRoot, businessRootName, "GameGenerated");
                        CopyServerGeneratedRegistries(
                            genSrc,
                            genDest,
                            profile,
                            effectiveRoomLobby,
                            options.BusinessTarget == ServerBusinessTarget.Hotfix,
                            ref exportedGen,
                            ref skippedUnity);
                    }
                }

                // 8. 导出统一配置目录（netconfig.json + server_profile.json + database_config.json）
                string destConfig = Path.Combine(destRoot, "Config");
                if (Directory.Exists(Path.Combine(templateRoot, "Config")))
                {
                    CopyDirectoryFiltered(Path.Combine(templateRoot, "Config"), destConfig);
                }
                if (Directory.Exists(ProjectNetConfigDir))
                {
                    CopyDirectoryFiltered(ProjectNetConfigDir, destConfig);
                }
                profile.SaveToDirectory(destConfig);
                File.WriteAllText(Path.Combine(destConfig, "database_config.json"), JsonConvert.SerializeObject(dbConfig, Formatting.Indented), new UTF8Encoding(false));

                // 9. 生成快捷启动脚本（直接读 Config/server_profile.json，不再硬编码重复参数）
                string runBat = "@echo off\r\nchcp 65001 >nul\r\ndotnet run --project ServerHost\\StellarNet.ServerHost.csproj -- --config-dir Config %*\r\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.bat"), runBat, new UTF8Encoding(false));

                string runSh = "#!/usr/bin/env sh\nset -e\ndotnet run --project ServerHost/StellarNet.ServerHost.csproj -- --config-dir Config \"$@\"\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.sh"), runSh, new UTF8Encoding(false));

                string pluginSummary = string.Join(" + ", profile.GetEnabledPluginNames());
                string summary = $"导出完成: {destRoot} | 插件: [{pluginSummary}] | 业务源码: {exportedBiz} | 注册表: {exportedGen}";
                NetLogger.LogInfo("ServerExporter", summary);
                return new ServerExportResult
                {
                    Success = true,
                    OutputDirectory = destRoot,
                    Message = summary,
                    ExportedBusinessFiles = exportedBiz,
                    ExportedGeneratedFiles = exportedGen,
                    SkippedUnityFiles = skippedUnity,
                    IncludedExtensions = includedExtensions
                };
            }
            catch (Exception ex)
            {
                NetLogger.LogError("ServerExporter", $"导出服务端失败: {ex.Message}");
                return new ServerExportResult { Success = false, Message = ex.Message };
            }
        }

        /// <summary>
        /// 编译新版热更 DLL（同步最新热更业务代码 -> 生成带时间戳版本副本 + 覆盖默认 StellarNet.ServerHotfix.dll -> 返回控制台更新命令）。
        /// </summary>
        public static HotfixBuildResult BuildHotfixDll(string exportedServerDir, bool syncBusinessCodeFirst = true)
        {
            if (string.IsNullOrWhiteSpace(exportedServerDir) || !Directory.Exists(exportedServerDir))
            {
                return new HotfixBuildResult { Success = false, Message = "导出目录不存在，请先导出 .NET 8 服务端工程。" };
            }

            string hotfixCsproj = Path.Combine(exportedServerDir, "ServerHotfix", "StellarNet.ServerHotfix.csproj");
            if (!File.Exists(hotfixCsproj))
            {
                return new HotfixBuildResult { Success = false, Message = $"未找到热更工程: {hotfixCsproj}" };
            }

            // 可选先同步最新业务源码与生成注册表到 ServerHotfix
            if (syncBusinessCodeFirst)
            {
                var opts = ServerExportOptions.LoadSaved();
                if (opts.BusinessTarget == ServerBusinessTarget.Hotfix && !string.IsNullOrWhiteSpace(opts.BusinessSourceDirs))
                {
                    string destBiz = Path.Combine(exportedServerDir, "ServerHotfix", "GameBusiness");
                    TryDeleteDir(destBiz);
                    int expCount = 0, skipCount = 0;
                    string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                    foreach (string raw in opts.BusinessSourceDirs.Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string rel = raw.Trim();
                        if (string.IsNullOrEmpty(rel)) continue;
                        string srcDir = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(projectRoot, rel));
                        if (Directory.Exists(srcDir))
                        {
                            CopyPureCSharpBusinessFiles(srcDir, Path.Combine(destBiz, SanitizeFolderSegment(rel)), ref expCount, ref skipCount);
                        }
                    }

                    if (opts.IncludeGeneratedRegistries)
                    {
                        string genSrc = Path.Combine(Application.dataPath, "StellarNetLiteGenerated");
                        if (Directory.Exists(genSrc))
                        {
                            ServerProfileConfig prof = LoadProjectServerProfile();
                            bool effRoomLobby = prof.EnableRoomLobby || ProjectUsesCoreLoginOrRoomFlow();
                            string destGen = Path.Combine(exportedServerDir, "ServerHotfix", "GameGenerated");
                            TryDeleteDir(destGen);
                            int genExp = 0, genSkip = 0;
                            CopyServerGeneratedRegistries(genSrc, destGen, prof, effRoomLobby, isHotfixTarget: true, ref genExp, ref genSkip);
                        }
                    }
                }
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
                    string mainDll = Path.Combine(outHotfixDir, "StellarNet.ServerHotfix.dll");
                    if (proc.ExitCode != 0 || !File.Exists(mainDll))
                    {
                        return new HotfixBuildResult { Success = false, Message = $"编译热更 DLL 失败 (Exit={proc.ExitCode}): {stderr}\n{stdout}" };
                    }

                    // 生成带时间戳的独立版本号副本，方便服务端控制台精准切换与回滚
                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    string versionedName = $"StellarNet.ServerHotfix_{stamp}.dll";
                    string versionedPath = Path.Combine(outHotfixDir, versionedName);
                    File.Copy(mainDll, versionedPath, true);

                    // 同步复制一份到 Publish/*/Hotfix 目录（若已发布，控制台直接输入 `hotfix` 即可立即生效！）
                    string publishRoot = Path.Combine(exportedServerDir, "Publish");
                    if (Directory.Exists(publishRoot))
                    {
                        foreach (string sub in Directory.GetDirectories(publishRoot))
                        {
                            string pubHotfix = Path.Combine(sub, "Hotfix");
                            Directory.CreateDirectory(pubHotfix);
                            File.Copy(mainDll, Path.Combine(pubHotfix, "StellarNet.ServerHotfix.dll"), true);
                            File.Copy(mainDll, Path.Combine(pubHotfix, versionedName), true);
                        }
                    }

                    string cmd = $"hotfix \"{versionedPath}\"";
                    return new HotfixBuildResult
                    {
                        Success = true,
                        DllPath = mainDll,
                        VersionedDllPath = versionedPath,
                        ConsoleCommand = cmd,
                        Message = $"热更 DLL 已编译: {versionedName}（服务端控制台直接输入 `hotfix` 或复制完整命令即可零断线热切）"
                    };
                }
            }
            catch (Exception ex)
            {
                return new HotfixBuildResult { Success = false, Message = "调用 dotnet build 异常: " + ex.Message };
            }
        }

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

        public static string ResolvePackageRootPath()
        {
            UnityEditor.PackageManager.PackageInfo info =
                UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ServerExporter).Assembly);
            if (info != null && !string.IsNullOrEmpty(info.resolvedPath)) return info.resolvedPath;

            string fallback = Path.GetFullPath($"Packages/{PackageName}");
            return Directory.Exists(fallback) ? fallback : string.Empty;
        }

        #region ==================== 物理裁剪辅助实现 ====================

        /// <summary>
        /// 自动扫描当前 Unity 工程中的业务 C# 代码（排除 Samples、Editor 与生成目录），自动识别项目实际使用到的框架插件。
        /// </summary>
        public static bool AutoDetectUsedPluginsFromProject(ServerProfileConfig target, out string report)
        {
            if (target == null)
            {
                report = "配置对象为空";
                return false;
            }

            bool useLockstep = false;
            bool useStateSync = false;
            bool useHttp = false;
            bool useRoomLobby = false;
            bool useObjectSync = false;
            bool useReplay = false;
            bool usePersistence = false;
            int scannedFiles = 0;

            string assetsDir = Application.dataPath;
            if (Directory.Exists(assetsDir))
            {
                foreach (string file in Directory.GetFiles(assetsDir, "*.cs", SearchOption.AllDirectories))
                {
                    string norm = file.Replace('\\', '/');
                    if (norm.IndexOf("/Samples/", StringComparison.OrdinalIgnoreCase) >= 0
                        || norm.IndexOf("/Editor/", StringComparison.OrdinalIgnoreCase) >= 0
                        || norm.IndexOf("/StellarNetLiteGenerated/", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }

                    scannedFiles++;
                    string text;
                    try { text = File.ReadAllText(file, Encoding.UTF8); }
                    catch { continue; }

                    if (text.Contains("StellarNet.Lite.Lockstep") || text.Contains("Fix64") || text.Contains("ILockstepSimulation")) useLockstep = true;
                    if (text.Contains("StellarNet.Lite.StateSync") || text.Contains("SpatialGridAoi") || text.Contains("StateQuantizer")) useStateSync = true;
                    if (text.Contains("StellarNet.Lite.HttpWeakNet") || text.Contains("[HttpRoute")) useHttp = true;
                    if (text.Contains("ServerRoomSettingsComponent")
                        || text.Contains("ServerLobbyModule")
                        || text.Contains("ServerUserModule")
                        || text.Contains("ServerRoomModule")
                        || text.Contains("C2S_Login")
                        || text.Contains("S2C_LoginResult")
                        || text.Contains("C2S_CreateRoom")
                        || text.Contains("C2S_JoinRoom")
                        || text.Contains("C2S_JoinOrCreateRoom")
                        || text.Contains("S2C_RoomSetupResult")
                        || text.Contains("ServerRoomComponent")
                        || text.Contains("StellarNetAppManager"))
                    {
                        useRoomLobby = true;
                    }
                    if (text.Contains("ServerObjectSyncComponent") || text.Contains("StellarNet.Lite.Shared.ObjectSync")) useObjectSync = true;
                    if (text.Contains("ServerReplayModule") || text.Contains("ServerReplayStorage") || text.Contains("ReplayRoomRecordingService")) useReplay = true;
                    if (text.Contains("StellarNet.Lite.Server.Persistence") || text.Contains("IEntityDocument") || text.Contains("IRepository<")) usePersistence = true;
                }
            }

            if (scannedFiles == 0)
            {
                report = "未在 Assets/ 中发现业务脚本（已自动排除 Samples 与 Editor），保持当前插件勾选不变。";
                return false;
            }

            bool anyDetected = useLockstep || useStateSync || useHttp || useRoomLobby || useObjectSync || useReplay || usePersistence;
            if (!anyDetected)
            {
                report = $"已扫描 {scannedFiles} 个业务脚本，未检测到特定扩展引用，保留 Core 底座及当前勾选。";
                return false;
            }

            target.EnableLockstep = useLockstep;
            target.EnableStateSync = useStateSync;
            target.EnableHttpWeakNet = useHttp;
            target.EnableRoomLobby = useRoomLobby;
            target.EnableObjectSync = useObjectSync;
            target.EnableReplay = useReplay;
            target.EnablePersistence = usePersistence;
            report = $"已扫描 {scannedFiles} 个业务脚本，自动匹配所需插件: {string.Join(" + ", target.GetEnabledPluginNames())}";
            return true;
        }

        private static void CopyServerHostPruned(string srcHostDir, string destHostDir, ServerProfileConfig profile)
        {
            Directory.CreateDirectory(destHostDir);

            foreach (string file in Directory.GetFiles(srcHostDir))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(destHostDir, Path.GetFileName(file)), true);
            }

            CopyDirectoryFiltered(Path.Combine(srcHostDir, "Infrastructure"), Path.Combine(destHostDir, "Infrastructure"));
            CopyDirectoryFiltered(Path.Combine(srcHostDir, "Deploy"), Path.Combine(destHostDir, "Deploy"));

            if (profile.EnablePersistence)
            {
                CopyDirectoryFiltered(Path.Combine(srcHostDir, "Samples", "Database"), Path.Combine(destHostDir, "Samples", "Database"));
            }
            if (profile.IncludeDemoServers)
            {
                if (profile.EnableLockstep && profile.EnablePersistence) CopyDirectoryFiltered(Path.Combine(srcHostDir, "Samples", "Lockstep"), Path.Combine(destHostDir, "Samples", "Lockstep"));
                if (profile.EnableStateSync) CopyDirectoryFiltered(Path.Combine(srcHostDir, "Samples", "Hybrid"), Path.Combine(destHostDir, "Samples", "Hybrid"));
                if (profile.EnableHttpWeakNet && profile.EnablePersistence) CopyDirectoryFiltered(Path.Combine(srcHostDir, "Samples", "Http"), Path.Combine(destHostDir, "Samples", "Http"));
            }
        }

        private static void CopyPersistenceProvidersPruned(string srcDir, string destDir, DatabaseProviderType provider)
        {
            TryDeleteDir(destDir);
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(srcDir, "*.cs"))
            {
                string name = Path.GetFileName(file);
                if (name.IndexOf("MySql", StringComparison.OrdinalIgnoreCase) >= 0 && provider != DatabaseProviderType.MySql) continue;
                if (name.IndexOf("Mongo", StringComparison.OrdinalIgnoreCase) >= 0 && provider != DatabaseProviderType.MongoDb) continue;
                File.Copy(file, Path.Combine(destDir, name), true);
            }
        }

        private static bool ProjectUsesCoreLoginOrRoomFlow()
        {
            string assetsDir = Application.dataPath;
            if (!Directory.Exists(assetsDir)) return false;

            foreach (string file in Directory.GetFiles(assetsDir, "*.cs", SearchOption.AllDirectories))
            {
                string norm = file.Replace('\\', '/');
                if (norm.IndexOf("/Samples/", StringComparison.OrdinalIgnoreCase) >= 0
                    || norm.IndexOf("/Editor/", StringComparison.OrdinalIgnoreCase) >= 0
                    || norm.IndexOf("/StellarNetLiteGenerated/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                string text;
                try { text = File.ReadAllText(file, Encoding.UTF8); }
                catch { continue; }

                if (text.Contains("C2S_Login")
                    || text.Contains("S2C_LoginResult")
                    || text.Contains("C2S_CreateRoom")
                    || text.Contains("C2S_JoinRoom")
                    || text.Contains("C2S_JoinOrCreateRoom")
                    || text.Contains("ServerRoomComponent")
                    || text.Contains("StellarNetAppManager"))
                {
                    return true;
                }
            }

            return false;
        }

        private static void WritePrunedServerHostCsproj(
            string csprojPath,
            ServerProfileConfig profile,
            bool effectiveRoomLobby,
            DatabaseProviderType dbProvider,
            List<string> includedExtensions)
        {
            var defines = new List<string> { "STELLARNET_SERVER_ONLY" };
            if (!profile.EnableLockstep) defines.Add("STELLARNET_NO_LOCKSTEP");
            if (!profile.EnableStateSync) defines.Add("STELLARNET_NO_STATESYNC");
            if (!profile.EnablePersistence) defines.Add("STELLARNET_NO_PERSISTENCE");
            if (!effectiveRoomLobby) defines.Add("STELLARNET_NO_ROOMLOBBY");
            if (!profile.EnableObjectSync) defines.Add("STELLARNET_NO_OBJECTSYNC");
            if (!profile.EnableReplay) defines.Add("STELLARNET_NO_REPLAY");
            if (!profile.IncludeDemoServers || !profile.EnableLockstep || !profile.EnablePersistence) defines.Add("STELLARNET_NO_LOCKSTEP_DEMO");
            if (!profile.IncludeDemoServers || !profile.EnableStateSync) defines.Add("STELLARNET_NO_STATESYNC_DEMO");
            if (!profile.IncludeDemoServers || !profile.EnableHttpWeakNet || !profile.EnablePersistence) defines.Add("STELLARNET_NO_HTTP_DEMO");
            if (!profile.EnablePersistence || dbProvider != DatabaseProviderType.MySql) defines.Add("STELLARNET_NO_MYSQL");
            if (!profile.EnablePersistence || dbProvider != DatabaseProviderType.MongoDb) defines.Add("STELLARNET_NO_MONGODB");

            var sb = new StringBuilder(1024);
            sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
            sb.AppendLine("  <PropertyGroup>");
            sb.AppendLine("    <OutputType>Exe</OutputType>");
            sb.AppendLine("    <TargetFramework>net8.0</TargetFramework>");
            sb.AppendLine("    <Nullable>disable</Nullable>");
            sb.AppendLine("    <ImplicitUsings>disable</ImplicitUsings>");
            sb.AppendLine("    <LangVersion>latest</LangVersion>");
            sb.AppendLine("    <AssemblyName>StellarNet.ServerHost</AssemblyName>");
            sb.AppendLine($"    <DefineConstants>$(DefineConstants);{string.Join(";", defines)}</DefineConstants>");
            sb.AppendLine("    <NoWarn>$(NoWarn);CS0649</NoWarn>");
            sb.AppendLine("  </PropertyGroup>");
            sb.AppendLine();
            sb.AppendLine("  <ItemGroup>");
            sb.AppendLine("    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />");
            if (profile.EnablePersistence && dbProvider == DatabaseProviderType.MySql)
            {
                sb.AppendLine("    <PackageReference Include=\"MySqlConnector\" Version=\"2.5.0\" />");
            }
            if (profile.EnablePersistence && dbProvider == DatabaseProviderType.MongoDb)
            {
                sb.AppendLine("    <PackageReference Include=\"MongoDB.Driver\" Version=\"2.30.0\" />");
            }
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine();
            sb.AppendLine("  <ItemGroup>");
            sb.AppendLine("    <Reference Include=\"kcp2k.Runtime\">");
            sb.AppendLine("      <HintPath>..\\Runtime\\Transports\\KCP\\kcp2k.Runtime.dll</HintPath>");
            sb.AppendLine("      <Private>true</Private>");
            sb.AppendLine("    </Reference>");
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine();
            sb.AppendLine("  <ItemGroup>");
            sb.AppendLine("    <Compile Include=\"..\\Runtime\\Shared\\**\\*.cs\" LinkBase=\"StellarNet\\Shared\" />");
            sb.AppendLine("    <Compile Include=\"..\\Runtime\\Server\\**\\*.cs\" LinkBase=\"StellarNet\\Server\" />");
            sb.AppendLine("    <Compile Include=\"..\\Runtime\\Transports\\**\\*.cs\" LinkBase=\"StellarNet\\Transports\" />");
            for (int i = 0; i < includedExtensions.Count; i++)
            {
                string ext = includedExtensions[i];
                sb.AppendLine($"    <Compile Include=\"..\\Extensions\\{ext}\\Shared\\**\\*.cs\" LinkBase=\"StellarNet\\Extensions\\{ext}\\Shared\" />");
                sb.AppendLine($"    <Compile Include=\"..\\Extensions\\{ext}\\Server\\**\\*.cs\" LinkBase=\"StellarNet\\Extensions\\{ext}\\Server\" />");
            }
            if (profile.EnablePersistence)
            {
                sb.AppendLine("    <Compile Include=\"..\\PersistenceProviders\\**\\*.cs\" LinkBase=\"PersistenceProviders\" />");
            }
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine("</Project>");

            File.WriteAllText(csprojPath, sb.ToString(), new UTF8Encoding(false));
        }

        private static void CopyExtensionServerAndShared(string packageRoot, string destExtRoot, string extName)
        {
            string srcShared = Path.Combine(packageRoot, "Extensions", extName, "Shared");
            string srcServer = Path.Combine(packageRoot, "Extensions", extName, "Server");
            if (Directory.Exists(srcShared)) CopyDirectoryFiltered(srcShared, Path.Combine(destExtRoot, extName, "Shared"));
            if (Directory.Exists(srcServer)) CopyDirectoryFiltered(srcServer, Path.Combine(destExtRoot, extName, "Server"));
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
                    || name.Equals("Samples", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("StellarNetLiteGenerated", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Plugins", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("ThirdParty", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Resources", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyPureCSharpBusinessFiles(subDir, Path.Combine(destDir, name), ref exportedCount, ref skippedUnityCount);
            }
        }

        private static void CopyServerGeneratedRegistries(
            string srcDir,
            string destDir,
            ServerProfileConfig profile,
            bool effectiveRoomLobby,
            bool isHotfixTarget,
            ref int exportedCount,
            ref int skippedCount)
        {
            bool hasAllLiteExtensions = effectiveRoomLobby && profile.EnableObjectSync && profile.EnableReplay;
            var metaShards = new List<string>();
            var moduleBinderShards = new List<string>();
            var roomBinderShards = new List<string>();

            CopyServerGeneratedRegistriesRecursive(
                srcDir,
                destDir,
                hasAllLiteExtensions,
                effectiveRoomLobby,
                profile.EnableObjectSync,
                profile.EnableReplay,
                metaShards,
                moduleBinderShards,
                roomBinderShards,
                ref exportedCount,
                ref skippedCount);

            // 精简模式下（跳过了引用被裁剪扩展的默认聚合器），自动生成一份仅汇总实际导出分片的聚合启动器，
            // 确保核心登录/房间模块（Lite_DefaultGameFlow / Lite_RoomFlow）与项目业务组件在 .NET 8 服务端 100% 自动注册生效！
            bool usedPrunedBootstrap = false;
            if (!hasAllLiteExtensions && (metaShards.Count > 0 || moduleBinderShards.Count > 0 || roomBinderShards.Count > 0))
            {
                WritePrunedAggregatorRegistry(destDir, metaShards, moduleBinderShards, roomBinderShards);
                exportedCount++;
                usedPrunedBootstrap = true;
            }

            // 热更模式下自动生成 IServerHotfixEntry，确保热更 DLL 加载时自动完成协议表刷新、未鉴权协议放行与全部模块/组件装配。
            if (isHotfixTarget && (usedPrunedBootstrap || hasAllLiteExtensions))
            {
                WriteAutoGeneratedHotfixEntry(destDir, usedPrunedBootstrap);
                exportedCount++;
            }
        }

        private static void CopyServerGeneratedRegistriesRecursive(
            string srcDir,
            string destDir,
            bool hasAllLiteExtensions,
            bool enableRoomLobby,
            bool enableObjectSync,
            bool enableReplay,
            List<string> metaShards,
            List<string> moduleBinderShards,
            List<string> roomBinderShards,
            ref int exportedCount,
            ref int skippedCount)
        {
            foreach (string file in Directory.GetFiles(srcDir, "*.cs"))
            {
                string fileName = Path.GetFileName(file);
                if (UnityOnlyGeneratedFiles.Contains(fileName)) { skippedCount++; continue; }

                string text = File.ReadAllText(file, Encoding.UTF8);
                if (text.Contains("StellarNet.Lite.Client.Core") && !text.Contains("STELLARNET_SERVER_ONLY")) { skippedCount++; continue; }

                if (!hasAllLiteExtensions)
                {
                    if (fileName.Equals("AutoMessageMetaRegistry.cs", StringComparison.OrdinalIgnoreCase)
                        || fileName.Equals("AutoRegistry.cs", StringComparison.OrdinalIgnoreCase))
                    {
                        skippedCount++;
                        continue;
                    }

                    // 精准按内置扩展分片裁剪：未勾选的扩展跳过，已勾选的扩展（如 Lite_DefaultGameFlow 登录鉴权）100% 保留！
                    if (!enableObjectSync && (fileName.IndexOf("_Lite_ObjectSync_", StringComparison.OrdinalIgnoreCase) >= 0
                        || text.Contains("ServerObjectSyncComponent")
                        || text.Contains("S2C_ObjectSync")))
                    {
                        skippedCount++;
                        continue;
                    }
                    if (!enableReplay && (fileName.IndexOf("_Lite_Replay_", StringComparison.OrdinalIgnoreCase) >= 0
                        || text.Contains("ServerReplayModule")
                        || text.Contains("S2C_ReplayList")))
                    {
                        skippedCount++;
                        continue;
                    }
                    if (!enableRoomLobby && (fileName.IndexOf("_Lite_DefaultGameFlow_", StringComparison.OrdinalIgnoreCase) >= 0
                        || fileName.IndexOf("_Lite_RoomFlow_", StringComparison.OrdinalIgnoreCase) >= 0
                        || fileName.IndexOf("_Lite_NetworkMonitoring_", StringComparison.OrdinalIgnoreCase) >= 0
                        || text.Contains("ServerUserModule")
                        || text.Contains("ServerRoomModule")
                        || text.Contains("ServerLobbyModule")
                        || text.Contains("ServerRoomSettingsComponent")
                        || text.Contains("ServerPingModule")))
                    {
                        skippedCount++;
                        continue;
                    }
                }

                Directory.CreateDirectory(destDir);
                File.Copy(file, Path.Combine(destDir, fileName), true);
                exportedCount++;

                string stem = Path.GetFileNameWithoutExtension(fileName);
                if (stem.EndsWith("_MessageMeta", StringComparison.Ordinal)) metaShards.Add(stem);
                else if (stem.EndsWith("_ModuleBinder", StringComparison.Ordinal)) moduleBinderShards.Add(stem);
                else if (stem.EndsWith("_RoomBinder", StringComparison.Ordinal)) roomBinderShards.Add(stem);
            }

            foreach (string subDir in Directory.GetDirectories(srcDir))
            {
                CopyServerGeneratedRegistriesRecursive(
                    subDir,
                    Path.Combine(destDir, Path.GetFileName(subDir)),
                    hasAllLiteExtensions,
                    enableRoomLobby,
                    enableObjectSync,
                    enableReplay,
                    metaShards,
                    moduleBinderShards,
                    roomBinderShards,
                    ref exportedCount,
                    ref skippedCount);
            }
        }

        private static void WritePrunedAggregatorRegistry(
            string destDir,
            List<string> metaShards,
            List<string> moduleBinderShards,
            List<string> roomBinderShards)
        {
            Directory.CreateDirectory(destDir);
            var sb = new StringBuilder(1024);
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using StellarNet.Lite.Server.Core;");
            sb.AppendLine("using StellarNet.Lite.Server.Infrastructure;");
            sb.AppendLine("using StellarNet.Lite.Shared.Core;");
            if (metaShards.Count > 0) sb.AppendLine("using StellarNet.Lite.Shared.Generated.Protocol.Meta;");
            if (moduleBinderShards.Count > 0) sb.AppendLine("using StellarNet.Lite.Shared.Generated.Binders.GlobalModules;");
            if (roomBinderShards.Count > 0) sb.AppendLine("using StellarNet.Lite.Shared.Generated.Binders.RoomComponents;");
            sb.AppendLine();
            sb.AppendLine("namespace StellarNet.Lite.Shared.Binders");
            sb.AppendLine("{");
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// 精简插件导出自动生成的纯服务端聚合注册入口（由 .NET 8 ModuleInitializer 启动时自动装配）。");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static class PrunedServerAutoBootstrap");
            sb.AppendLine("    {");
            sb.AppendLine("        public static void RegisterMetaToHub()");
            sb.AppendLine("        {");
            if (metaShards.Count > 0)
            {
                sb.AppendLine("            var typeToMeta = new Dictionary<Type, NetMessageMeta>();");
                sb.AppendLine("            var msgIdToType = new Dictionary<int, Type>();");
                foreach (string s in metaShards)
                {
                    sb.AppendLine($"            {s}.AppendTypeToMeta(typeToMeta);");
                    sb.AppendLine($"            {s}.AppendMsgIdToType(msgIdToType);");
                }
                sb.AppendLine("            GeneratedRegistryHub.RegisterMessageMeta(typeToMeta, msgIdToType);");
            }
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public static void RegisterServer(ServerApp serverApp, Func<byte[], int, int, Type, object> deserializeFunc)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (serverApp == null || deserializeFunc == null) return;");
            sb.AppendLine("            ServerRoomFactory.Clear();");
            foreach (string s in moduleBinderShards) sb.AppendLine($"            {s}.RegisterServer(serverApp, deserializeFunc);");
            foreach (string s in roomBinderShards) sb.AppendLine($"            {s}.RegisterServerFactory(serverApp);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public static void BindServerComponent(ServerRoomComponent comp, RoomDispatcher dispatcher, Func<byte[], int, int, Type, object> deserializeFunc)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (comp == null || dispatcher == null || deserializeFunc == null) return;");
            foreach (string s in roomBinderShards) sb.AppendLine($"            if ({s}.TryBindServer(comp, dispatcher, deserializeFunc)) return;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        [System.Runtime.CompilerServices.ModuleInitializer]");
            sb.AppendLine("        public static void Initialize()");
            sb.AppendLine("        {");
            sb.AppendLine("            RegisterMetaToHub();");
            if (moduleBinderShards.Count > 0 || roomBinderShards.Count > 0)
            {
                sb.AppendLine("            StellarNetServerContext.DefaultRegisterServerAction = RegisterServer;");
                sb.AppendLine("            StellarNetServerContext.DefaultBindComponentAction = BindServerComponent;");
            }
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            File.WriteAllText(Path.Combine(destDir, "PrunedServerAutoBootstrap.cs"), sb.ToString(), new UTF8Encoding(false));
        }

        private static void WriteAutoGeneratedHotfixEntry(string destDir, bool usePrunedBootstrap)
        {
            Directory.CreateDirectory(destDir);
            string registerMetaCall = usePrunedBootstrap
                ? "StellarNet.Lite.Shared.Binders.PrunedServerAutoBootstrap.RegisterMetaToHub();"
                : "StellarNet.Lite.Shared.Protocol.AutoMessageMetaRegistry.RegisterToHub();";
            string registerServerCall = usePrunedBootstrap
                ? "StellarNet.Lite.Shared.Binders.PrunedServerAutoBootstrap.RegisterServer(serverApp, deserializeFunc);"
                : "StellarNet.Lite.Shared.Binders.AutoRegistry.RegisterServer(serverApp, deserializeFunc);";
            string bindCompCall = usePrunedBootstrap
                ? "StellarNet.Lite.Shared.Binders.PrunedServerAutoBootstrap.BindServerComponent(component, dispatcher, deserializeFunc);"
                : "StellarNet.Lite.Shared.Binders.AutoRegistry.BindServerComponent(component, dispatcher, deserializeFunc);";

            string content = $@"using System;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Shared.Protocol;

namespace StellarNet.ServerHotfix
{{
    /// <summary>
    /// 热更模式导出自动生成的 IServerHotfixEntry 入口（优先于 SampleHotfixEntry 被 HotfixManager 加载）。
    /// 自动完成协议元数据表刷新、未鉴权协议放行与全部服务端全局模块/房间组件装配。
    /// </summary>
    public sealed class AutoGeneratedHotfixEntry : IServerHotfixEntry
    {{
        public string Version => ""hotfix-auto"";

        public void RegisterServer(ServerApp serverApp, Func<byte[], int, int, Type, object> deserializeFunc, HotfixScope scope)
        {{
            {registerMetaCall}
            AutoUnauthenticatedProtocolRegistry.RegisterToHub();
            NetMessageMapper.Reload();
            {registerServerCall}
            NetLogger.LogInfo(""AutoGeneratedHotfixEntry"", $""热更业务注册完成: Gen:{{scope?.Generation ?? 0}}"");
        }}

        public void BindServerComponent(ServerRoomComponent component, RoomDispatcher dispatcher, Func<byte[], int, int, Type, object> deserializeFunc)
        {{
            {bindCompCall}
        }}

        public int[] GetUnauthenticatedGlobalC2SMsgIds()
        {{
            return AutoUnauthenticatedProtocolRegistry.GlobalC2SMsgIds;
        }}

        public void OnHotReloaded(ServerApp serverApp, int generation, HotfixScope scope)
        {{
            NetLogger.LogInfo(""AutoGeneratedHotfixEntry"", $""热更切换完成: Gen:{{generation}}, ActiveSessions:{{serverApp?.Sessions.Count ?? 0}}"");
        }}
    }}
}}";
            File.WriteAllText(Path.Combine(destDir, "AutoGeneratedHotfixEntry.cs"), content, new UTF8Encoding(false));
        }

        private static bool LooksLikeUnityClientOrEditorScript(string filePath, string content)
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.IndexOf("Client", StringComparison.OrdinalIgnoreCase) >= 0 && !content.Contains("STELLARNET_SERVER_ONLY"))
            {
                if (content.Contains("StellarNet.Lite.Client") || content.Contains("using UnityEngine")) return true;
            }
            return content.Contains("using UnityEngine") || content.Contains("using UnityEditor")
                || content.Contains(": MonoBehaviour") || content.Contains(": ScriptableObject")
                || content.Contains("StellarNet.Lite.Client.Core");
        }

        private static string SanitizeFolderSegment(string raw)
        {
            string s = raw.Replace('\\', '_').Replace('/', '_').Replace(':', '_').Trim('_');
            return string.IsNullOrEmpty(s) ? "Custom" : s;
        }

        private static void TryDeleteDir(string path)
        {
            if (!Directory.Exists(path)) return;
            try { Directory.Delete(path, true); } catch { }
        }

        private static void CopyDirectoryFiltered(string sourceDir, string destDir)
        {
            if (!Directory.Exists(sourceDir)) return;
            Directory.CreateDirectory(destDir);

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".meta", StringComparison.OrdinalIgnoreCase) || ext.Equals(".asmdef", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string name = Path.GetFileName(subDir);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Data", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Logs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyDirectoryFiltered(subDir, Path.Combine(destDir, name));
            }
        }

        #endregion
    }
}
#endif
