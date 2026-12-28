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
    /// <summary>
    /// 服务端导出目录与目标平台配置。
    /// 能力开关、传输协议、端口、数据库与是否启用 Hotfix 均由配置中心 JSON（server_profile.json / netconfig.json / database_config.json）唯一决定。
    /// </summary>
    [Serializable]
    public sealed class ServerExportOptions
    {
        public const string DefaultAutoScanDirs = "Assets";
        private const string LegacyDefaultDirs = "Assets/Scripts/StellarNet;Assets/Game/Shared;Assets/Game/Server";

        public string OutputDirectory = string.Empty;
        public string BusinessSourceDirs = DefaultAutoScanDirs;
        public bool IncludeGeneratedRegistries = true;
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
                TargetRuntime = EditorPrefs.GetString(PrefPrefix + "Runtime", "portable")
            };
        }

        public void Save()
        {
            EditorPrefs.SetString(PrefPrefix + "OutDir", OutputDirectory ?? string.Empty);
            EditorPrefs.SetString(PrefPrefix + "BizDirs", BusinessSourceDirs ?? string.Empty);
            EditorPrefs.SetBool(PrefPrefix + "IncludeGen", IncludeGeneratedRegistries);
            EditorPrefs.SetString(PrefPrefix + "Runtime", TargetRuntime ?? "portable");
        }
    }

    public sealed class FeatureParityItem
    {
        public string Key;
        public string DisplayName;
        public bool IsServerOnly;
        public bool IsAlwaysOnCore;
        public bool EnabledInProfile;
        public bool UsedByClient;
        public bool UsedByServer;

        public bool HasClientServerMismatch => !IsAlwaysOnCore && !IsServerOnly && UsedByClient && !EnabledInProfile;
    }

    public sealed class FeatureParityReport
    {
        public int ScannedFiles;
        public readonly List<FeatureParityItem> Items = new List<FeatureParityItem>();

        public bool HasAnyMismatch
        {
            get
            {
                for (int i = 0; i < Items.Count; i++)
                {
                    if (Items[i].HasClientServerMismatch) return true;
                }
                return false;
            }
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
    /// StellarNet Lite 2.1 三层清晰架构 .NET 8 服务端导出器：
    /// 1) Core 底座（传输/会话/房间/登录鉴权/房间调度/心跳监控）永远双端常驻，不裁剪；
    /// 2) 双端对称能力包（Lockstep / StateSync / ObjectSync / Replay / HttpWeakNet）严格校验客户端引用与服务端配置一致；
    /// 3) 统一生成唯一一份 ServerAutoBootstrap.cs 完成全部协议/模块/房间组件注册（Host 直编与 Hotfix DLL 模式架构完全统一）。
    /// </summary>
    public static class ServerExporter
    {
        private const string PackageName = "com.starrdream.stellarnet";

        private static readonly HashSet<string> UnityOnlyGeneratedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "NetPrefabConsts.cs",
            "AutoRuntimeFeatureRegistry.cs",
            "AutoMessageMetaRegistry.cs",
            "AutoRegistry.cs"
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
        /// 扫描项目代码并生成「客户端 ↔ 服务端双端能力一致性报告」。
        /// </summary>
        public static FeatureParityReport InspectFeatureParity(ServerProfileConfig profile)
        {
            profile = profile ?? new ServerProfileConfig();
            var report = new FeatureParityReport();

            bool cLockstep = false, sLockstep = false;
            bool cStateSync = false, sStateSync = false;
            bool cObjectSync = false, sObjectSync = false;
            bool cReplay = false, sReplay = false;
            bool cHttp = false, sHttp = false;
            bool sPersistence = false;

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

                    report.ScannedFiles++;
                    string text;
                    try { text = File.ReadAllText(file, Encoding.UTF8); }
                    catch { continue; }

                    bool isClientSide = LooksLikeUnityClientOrEditorScript(file, text);
                    bool isServerSide = !isClientSide;
                    bool isShared = norm.IndexOf("/Shared/", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (text.Contains("StellarNet.Lite.Lockstep") || text.Contains("Fix64") || text.Contains("ILockstepSimulation"))
                    {
                        if (isClientSide || isShared) cLockstep = true;
                        if (isServerSide || isShared) sLockstep = true;
                    }
                    if (text.Contains("StellarNet.Lite.StateSync") || text.Contains("SpatialGridAoi") || text.Contains("StateQuantizer") || text.Contains("PredictionReconciliationBuffer"))
                    {
                        if (isClientSide || isShared) cStateSync = true;
                        if (isServerSide || isShared) sStateSync = true;
                    }
                    if (text.Contains("ServerObjectSyncComponent") || text.Contains("ClientObjectSyncComponent") || text.Contains("NetTransformView") || text.Contains("NetAnimatorView") || text.Contains("StellarNet.Lite.Shared.ObjectSync"))
                    {
                        if (isClientSide || isShared) cObjectSync = true;
                        if (isServerSide || isShared) sObjectSync = true;
                    }
                    if (text.Contains("ServerReplayModule") || text.Contains("ClientReplayPlayer") || text.Contains("ClientReplayModule") || text.Contains("ReplayRoomRecordingService"))
                    {
                        if (isClientSide || isShared) cReplay = true;
                        if (isServerSide || isShared) sReplay = true;
                    }
                    if (text.Contains("StellarNet.Lite.HttpWeakNet") || text.Contains("StellarNetHttpClient") || text.Contains("HttpWeakNetRouter") || text.Contains("[HttpRoute"))
                    {
                        if (isClientSide || isShared) cHttp = true;
                        if (isServerSide || isShared) sHttp = true;
                    }
                    if (text.Contains("StellarNet.Lite.Server.Persistence") || text.Contains("IEntityDocument") || text.Contains("IRepository<"))
                    {
                        sPersistence = true;
                    }
                }
            }

            report.Items.Add(new FeatureParityItem { Key = "Core", DisplayName = "Core 底座（传输 / 登录鉴权 / 房间调度 / 心跳）", IsAlwaysOnCore = true, EnabledInProfile = true, UsedByClient = true, UsedByServer = true });
            report.Items.Add(new FeatureParityItem { Key = "Lockstep", DisplayName = "Lockstep 帧同步", EnabledInProfile = profile.EnableLockstep, UsedByClient = cLockstep, UsedByServer = sLockstep });
            report.Items.Add(new FeatureParityItem { Key = "StateSync", DisplayName = "StateSync 状态同步", EnabledInProfile = profile.EnableStateSync, UsedByClient = cStateSync, UsedByServer = sStateSync });
            report.Items.Add(new FeatureParityItem { Key = "ObjectSync", DisplayName = "ObjectSync 实体同步", EnabledInProfile = profile.EnableObjectSync, UsedByClient = cObjectSync, UsedByServer = sObjectSync });
            report.Items.Add(new FeatureParityItem { Key = "Replay", DisplayName = "Replay 录像回放", EnabledInProfile = profile.EnableReplay, UsedByClient = cReplay, UsedByServer = sReplay });
            report.Items.Add(new FeatureParityItem { Key = "HttpWeakNet", DisplayName = "HttpWeakNet 弱联网", EnabledInProfile = profile.EnableHttpWeakNet, UsedByClient = cHttp, UsedByServer = sHttp });
            report.Items.Add(new FeatureParityItem { Key = "Persistence", DisplayName = "Persistence 数据库", IsServerOnly = true, EnabledInProfile = profile.EnablePersistence, UsedByClient = false, UsedByServer = sPersistence });
            return report;
        }

        /// <summary>
        /// 按项目实际客户端与服务端代码，自动勾选对应能力，保证双端一致。
        /// </summary>
        public static bool AutoDetectUsedPluginsFromProject(ServerProfileConfig target, out string reportText)
        {
            if (target == null)
            {
                reportText = "配置对象为空";
                return false;
            }

            FeatureParityReport parity = InspectFeatureParity(target);
            if (parity.ScannedFiles == 0)
            {
                reportText = "未在 Assets/ 中发现业务脚本（已自动排除 Samples 与 Editor），保持当前配置不变。";
                return false;
            }

            bool anyOptional = false;
            foreach (var item in parity.Items)
            {
                if (item.IsAlwaysOnCore) continue;
                bool used = item.UsedByClient || item.UsedByServer;
                if (used) anyOptional = true;

                switch (item.Key)
                {
                    case "Lockstep": target.EnableLockstep = used; break;
                    case "StateSync": target.EnableStateSync = used; break;
                    case "ObjectSync": target.EnableObjectSync = used; break;
                    case "Replay": target.EnableReplay = used; break;
                    case "HttpWeakNet": target.EnableHttpWeakNet = used; break;
                    case "Persistence": target.EnablePersistence = used; break;
                }
            }

            reportText = anyOptional
                ? $"已扫描 {parity.ScannedFiles} 个业务脚本并对齐双端能力: {string.Join(" + ", target.GetEnabledPluginNames())}"
                : $"已扫描 {parity.ScannedFiles} 个业务脚本，仅使用 Core 底座（登录/房间/传输），可选能力已清空。";
            return true;
        }

        /// <summary>
        /// 按双端统一能力清单导出独立 .NET 8 服务端工程。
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

            // 双端一致性自动守卫：如果客户端代码已引用了某个能力包，导出服务端时必定补齐对应能力，绝不出现客户端发包、服务端无处理。
            FeatureParityReport parity = InspectFeatureParity(profile);
            var autoSynced = new List<string>();
            foreach (var item in parity.Items)
            {
                if (!item.HasClientServerMismatch) continue;
                switch (item.Key)
                {
                    case "Lockstep": profile.EnableLockstep = true; autoSynced.Add("Lockstep"); break;
                    case "StateSync": profile.EnableStateSync = true; autoSynced.Add("StateSync"); break;
                    case "ObjectSync": profile.EnableObjectSync = true; autoSynced.Add("ObjectSync"); break;
                    case "Replay": profile.EnableReplay = true; autoSynced.Add("Replay"); break;
                    case "HttpWeakNet": profile.EnableHttpWeakNet = true; autoSynced.Add("HttpWeakNet"); break;
                }
            }
            if (autoSynced.Count > 0)
            {
                NetLogger.LogInfo("ServerExporter", $"双端一致性自动补齐：检测到客户端引用了 [{string.Join(", ", autoSynced)}]，已同步装配服务端对应模块。");
            }

            try
            {
                string destRoot = Path.GetFullPath(options.OutputDirectory);
                Directory.CreateDirectory(destRoot);

                // 清理旧目录，保证每次导出干净无历史残留
                TryDeleteDir(Path.Combine(destRoot, "Extensions"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHost", "Samples"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHost", "GameBusiness"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHost", "GameGenerated"));
                TryDeleteDir(Path.Combine(destRoot, "ServerHotfix"));

                // 1. 拷贝 Core 纯 C# 运行时底座（Shared / Server / Transports）
                string destRuntime = Path.Combine(destRoot, "Runtime");
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Shared"), Path.Combine(destRuntime, "Shared"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Server"), Path.Combine(destRuntime, "Server"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Transports"), Path.Combine(destRuntime, "Transports"));

                // 2. 拷贝 Core 内置核心流（登录鉴权 + 房间流 + 心跳，永远常驻）+ 选中的可选能力包
                string destExt = Path.Combine(destRoot, "Extensions");
                var includedExtensions = new List<string>();
                void CopyExt(string extName)
                {
                    CopyExtensionServerAndShared(packageRoot, destExt, extName);
                    includedExtensions.Add(extName);
                }

                // Core 必选流（保证与客户端 StellarNetAppManager 100% 互通）
                CopyExt("DefaultGameFlow");
                CopyExt("RoomFlow");
                CopyExt("NetworkMonitoring");

                // 双端对称可选能力包
                if (profile.EnableLockstep) CopyExt("Lockstep");
                if (profile.EnableStateSync) CopyExt("StateSync");
                if (profile.EnableObjectSync) CopyExt("ObjectSync");
                if (profile.EnableReplay) CopyExt("Replay");
                if (profile.EnableHttpWeakNet) CopyExt("HttpWeakNet");

                // 3. 拷贝 ServerHost（只含核心宿主与可选数据库引导，绝不混入官方 Demo 端口与代码）
                CopyServerHostClean(Path.Combine(templateRoot, "ServerHost"), Path.Combine(destRoot, "ServerHost"), profile);

                if (profile.EnableHotfix)
                {
                    CopyDirectoryFiltered(Path.Combine(templateRoot, "ServerHotfix"), Path.Combine(destRoot, "ServerHotfix"));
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
                }

                // 4. 拷贝数据库驱动（仅包含所选 Provider）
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

                // 5. 生成精准裁剪后的 StellarNet.ServerHost.csproj
                WritePrunedServerHostCsproj(Path.Combine(destRoot, "ServerHost", "StellarNet.ServerHost.csproj"), profile, dbConfig.Provider, includedExtensions);

                // 6. 拷贝当前项目纯 C# 业务代码（EnableHotfix=false -> ServerHost/GameBusiness；true -> ServerHotfix/GameBusiness）
                string businessRootName = profile.EnableHotfix ? "ServerHotfix" : "ServerHost";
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

                // 7. 拷贝分片注册表并生成唯一一份 ServerAutoBootstrap.cs（统一 Host 与 Hotfix 两种模式的注册入口）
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
                        CopyServerGeneratedRegistriesAndBootstrap(genSrc, genDest, profile, ref exportedGen, ref skippedUnity);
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

                // 9. 生成快捷启动脚本
                string runBat = "@echo off\r\nchcp 65001 >nul\r\ndotnet run --project ServerHost\\StellarNet.ServerHost.csproj -- --config-dir Config %*\r\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.bat"), runBat, new UTF8Encoding(false));

                string runSh = "#!/usr/bin/env sh\nset -e\ndotnet run --project ServerHost/StellarNet.ServerHost.csproj -- --config-dir Config \"$@\"\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.sh"), runSh, new UTF8Encoding(false));

                string modeLabel = profile.EnableHotfix ? "Hotfix DLL" : "Host 直编";
                string summary = $"导出完成 ({modeLabel}): {destRoot} | 能力: [{string.Join(" + ", profile.GetEnabledPluginNames())}] | 业务源码: {exportedBiz} | 注册表: {exportedGen}";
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
        /// 编译新版热更 DLL（仅在配置中心启用 EnableHotfix 时使用）。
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
                return new HotfixBuildResult { Success = false, Message = "当前导出目录未启用 ALC 热更模式，请先在「能力与配置」勾选「ALC 业务热更新」并重新导出。" };
            }

            if (syncBusinessCodeFirst)
            {
                var opts = ServerExportOptions.LoadSaved();
                ServerProfileConfig prof = LoadProjectServerProfile();
                if (!string.IsNullOrWhiteSpace(opts.BusinessSourceDirs))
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
                }

                if (opts.IncludeGeneratedRegistries)
                {
                    string genSrc = Path.Combine(Application.dataPath, "StellarNetLiteGenerated");
                    LiteProtocolScanner.ManualRun();
                    if (Directory.Exists(genSrc))
                    {
                        string destGen = Path.Combine(exportedServerDir, "ServerHotfix", "GameGenerated");
                        TryDeleteDir(destGen);
                        int genExp = 0, genSkip = 0;
                        prof.EnableHotfix = true;
                        CopyServerGeneratedRegistriesAndBootstrap(genSrc, destGen, prof, ref genExp, ref genSkip);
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

                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    string versionedName = $"StellarNet.ServerHotfix_{stamp}.dll";
                    string versionedPath = Path.Combine(outHotfixDir, versionedName);
                    File.Copy(mainDll, versionedPath, true);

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
                        Message = $"热更 DLL 已编译: {versionedName}（服务端控制台直接输入 `hotfix` 即可零断线切换）"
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

        #region ==================== 内部导出与唯一自动引导生成 ====================

        private static void CopyServerHostClean(string srcHostDir, string destHostDir, ServerProfileConfig profile)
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

        private static void WritePrunedServerHostCsproj(
            string csprojPath,
            ServerProfileConfig profile,
            DatabaseProviderType dbProvider,
            List<string> includedExtensions)
        {
            // 正式导出永远剔除官方 Demo 独立控制台服（7780 / 7785 假端口彻底不存在）
            var defines = new List<string>
            {
                "STELLARNET_SERVER_ONLY",
                "STELLARNET_NO_LOCKSTEP_DEMO",
                "STELLARNET_NO_STATESYNC_DEMO",
                "STELLARNET_NO_HTTP_DEMO"
            };
            if (!profile.EnableLockstep) defines.Add("STELLARNET_NO_LOCKSTEP");
            if (!profile.EnableStateSync) defines.Add("STELLARNET_NO_STATESYNC");
            if (!profile.EnableObjectSync) defines.Add("STELLARNET_NO_OBJECTSYNC");
            if (!profile.EnableReplay) defines.Add("STELLARNET_NO_REPLAY");
            if (!profile.EnableHttpWeakNet) defines.Add("STELLARNET_NO_HTTP");
            if (!profile.EnablePersistence) defines.Add("STELLARNET_NO_PERSISTENCE");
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

        private static void CopyServerGeneratedRegistriesAndBootstrap(
            string srcDir,
            string destDir,
            ServerProfileConfig profile,
            ref int exportedCount,
            ref int skippedCount)
        {
            var metaShards = new List<string>();
            var moduleBinderShards = new List<string>();
            var roomBinderShards = new List<string>();

            CopyActiveShardsRecursive(
                srcDir,
                destDir,
                profile.EnableObjectSync,
                profile.EnableReplay,
                metaShards,
                moduleBinderShards,
                roomBinderShards,
                ref exportedCount,
                ref skippedCount);

            WriteUnifiedServerAutoBootstrap(destDir, profile.EnableHotfix, metaShards, moduleBinderShards, roomBinderShards);
            exportedCount++;
        }

        private static void CopyActiveShardsRecursive(
            string srcDir,
            string destDir,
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

                // Core 分片（Lite_DefaultGameFlow / Lite_RoomFlow / Lite_NetworkMonitoring）与用户业务分片永远保留；
                // 仅剔除未启用的可选组件分片（ObjectSync / Replay）。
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
                CopyActiveShardsRecursive(
                    subDir,
                    Path.Combine(destDir, Path.GetFileName(subDir)),
                    enableObjectSync,
                    enableReplay,
                    metaShards,
                    moduleBinderShards,
                    roomBinderShards,
                    ref exportedCount,
                    ref skippedCount);
            }
        }

        /// <summary>
        /// 统一生成唯一一份 ServerAutoBootstrap.cs：
        /// - 标准 Host 直编模式：通过 [ModuleInitializer] 在进程启动时自动注册全部协议、白名单、全局模块与房间组件；
        /// - 热更 Hotfix DLL 模式：同一个文件内附带 ServerAutoHotfixEntry (IServerHotfixEntry)，零断线切换时统一调用本类。
        /// </summary>
        private static void WriteUnifiedServerAutoBootstrap(
            string destDir,
            bool isHotfixMode,
            List<string> metaShards,
            List<string> moduleBinderShards,
            List<string> roomBinderShards)
        {
            Directory.CreateDirectory(destDir);
            metaShards.Sort(StringComparer.Ordinal);
            moduleBinderShards.Sort(StringComparer.Ordinal);
            roomBinderShards.Sort(StringComparer.Ordinal);

            var sb = new StringBuilder(2048);
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using StellarNet.Lite.Server.Core;");
            sb.AppendLine("using StellarNet.Lite.Server.Infrastructure;");
            sb.AppendLine("using StellarNet.Lite.Shared.Core;");
            sb.AppendLine("using StellarNet.Lite.Shared.Infrastructure;");
            sb.AppendLine("using StellarNet.Lite.Shared.Protocol;");
            if (metaShards.Count > 0) sb.AppendLine("using StellarNet.Lite.Shared.Generated.Protocol.Meta;");
            if (moduleBinderShards.Count > 0) sb.AppendLine("using StellarNet.Lite.Shared.Generated.Binders.GlobalModules;");
            if (roomBinderShards.Count > 0) sb.AppendLine("using StellarNet.Lite.Shared.Generated.Binders.RoomComponents;");
            sb.AppendLine();
            sb.AppendLine("namespace StellarNet.Lite.Server.Bootstrap");
            sb.AppendLine("{");
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// 唯一的服务端静态自动装配入口（由 StellarNet ServerExporter 自动生成）。");
            sb.AppendLine("    /// 所有已启用协议表、未鉴权白名单、全局模块与房间组件均在此一目了然。");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static class ServerAutoBootstrap");
            sb.AppendLine("    {");
            sb.AppendLine("        public static void RegisterProtocols()");
            sb.AppendLine("        {");
            sb.AppendLine("            var typeToMeta = new Dictionary<Type, NetMessageMeta>();");
            sb.AppendLine("            var msgIdToType = new Dictionary<int, Type>();");
            foreach (string s in metaShards)
            {
                sb.AppendLine($"            {s}.AppendTypeToMeta(typeToMeta);");
                sb.AppendLine($"            {s}.AppendMsgIdToType(msgIdToType);");
            }
            sb.AppendLine("            GeneratedRegistryHub.RegisterMessageMeta(typeToMeta, msgIdToType);");
            sb.AppendLine("            AutoUnauthenticatedProtocolRegistry.RegisterToHub();");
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
            sb.AppendLine("            RegisterProtocols();");
            sb.AppendLine("            StellarNetServerContext.DefaultRegisterServerAction = RegisterServer;");
            sb.AppendLine("            StellarNetServerContext.DefaultBindComponentAction = BindServerComponent;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");

            if (isHotfixMode)
            {
                sb.AppendLine();
                sb.AppendLine("    /// <summary>");
                sb.AppendLine("    /// Hotfix DLL 模式唯一自动热更入口（直接复用 ServerAutoBootstrap）。");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine("    public sealed class ServerAutoHotfixEntry : IServerHotfixEntry");
                sb.AppendLine("    {");
                sb.AppendLine("        public string Version => \"hotfix-auto\";");
                sb.AppendLine();
                sb.AppendLine("        public void RegisterServer(ServerApp serverApp, Func<byte[], int, int, Type, object> deserializeFunc, HotfixScope scope)");
                sb.AppendLine("        {");
                sb.AppendLine("            ServerAutoBootstrap.RegisterProtocols();");
                sb.AppendLine("            NetMessageMapper.Reload();");
                sb.AppendLine("            ServerAutoBootstrap.RegisterServer(serverApp, deserializeFunc);");
                sb.AppendLine("            NetLogger.LogInfo(\"ServerAutoHotfixEntry\", $\"热更业务装配完成: Gen:{scope?.Generation ?? 0}\");");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        public void BindServerComponent(ServerRoomComponent component, RoomDispatcher dispatcher, Func<byte[], int, int, Type, object> deserializeFunc)");
                sb.AppendLine("        {");
                sb.AppendLine("            ServerAutoBootstrap.BindServerComponent(component, dispatcher, deserializeFunc);");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        public int[] GetUnauthenticatedGlobalC2SMsgIds() => AutoUnauthenticatedProtocolRegistry.GlobalC2SMsgIds;");
                sb.AppendLine();
                sb.AppendLine("        public void OnHotReloaded(ServerApp serverApp, int generation, HotfixScope scope)");
                sb.AppendLine("        {");
                sb.AppendLine("            NetLogger.LogInfo(\"ServerAutoHotfixEntry\", $\"热更切换完成: Gen:{generation}, ActiveSessions:{serverApp?.Sessions.Count ?? 0}\");");
                sb.AppendLine("        }");
                sb.AppendLine("    }");
            }

            sb.AppendLine("}");
            File.WriteAllText(Path.Combine(destDir, "ServerAutoBootstrap.cs"), sb.ToString(), new UTF8Encoding(false));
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
