using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.ServerHost.Samples.Database;
using StellarNet.ServerHost.Samples.Http;
using StellarNet.ServerHost.Samples.Hybrid;
using StellarNet.ServerHost.Samples.Lockstep;

namespace StellarNet.ServerHost
{
    /// <summary>
    /// StellarNet 2.0 纯 C# (.NET 8) 独立控制台服务端。
    /// 一条命令同时托管：
    /// 1) Core 状态同步/热更主服 (KCP/TCP :7777 + ALC 零断线热更新 + 配置热重载)
    /// 2) Lockstep 帧同步闭环竞技场服 (KCP/TCP :7780)
    /// 3) HybridSync StateSync 2.0 世界广场服 (KCP/TCP :7785, SpatialGridAoi + 28B 量化)
    /// 4) HTTP 弱联网业务服 (HTTP :18080, 鉴权 + 幂等 + 自定义接口范例 + 数据库持久化)
    /// 5) Admin 本地运维热更接口 (HTTP :18090)
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            string transportName = GetArg(args, "--transport", "kcp").ToLowerInvariant();
            bool useKcp = transportName != "tcp";
            string servicesArg = GetArg(args, "--services", "all").ToLowerInvariant();
            bool enableAll = servicesArg == "all" || string.IsNullOrWhiteSpace(servicesArg);
            bool enableCore = enableAll || servicesArg.Contains("core");
            bool enableHttp = enableAll || servicesArg.Contains("http");
            bool enableLockstep = enableAll || servicesArg.Contains("lockstep");
            bool enableStateSync = enableAll || servicesArg.Contains("statesync") || servicesArg.Contains("hybrid");
            string configDir = ResolveConfigDir(GetArg(args, "--config-dir", string.Empty));
            string hotfixDll = GetArg(args, "--hotfix-dll", Path.Combine(AppContext.BaseDirectory, "Hotfix", "StellarNet.ServerHotfix.dll"));

            int adminPort = ParseIntArg(args, "--admin-port", 18090);
            int httpPort = ParseIntArg(args, "--http-port", 18080);
            int lockstepPort = ParseIntArg(args, "--lockstep-port", 7780);
            int hybridPort = ParseIntArg(args, "--hybrid-port", 7785);
            int? corePortOverride = int.TryParse(GetArg(args, "--port", ""), out int parsedPort) ? parsedPort : null;
            string dbOverride = GetArg(args, "--db", string.Empty).ToLowerInvariant();

            string dataDir = Path.Combine(AppContext.BaseDirectory, "Data");
            Directory.CreateDirectory(dataDir);

            StellarNetEnvironment.SetEnvironment(new DotNetRuntimeEnvironment(
                streamingAssetsPath: configDir,
                persistentDataPath: dataDir));

            // 1. 加载网络配置（支持文件监听原子热更新）
            string netConfigPath = Path.Combine(configDir, "netconfig.json");
            using var configStore = new HotReloadableConfigStore<NetConfig>(
                netConfigPath,
                initialConfig: new NetConfig(),
                validator: cfg =>
                {
                    if (cfg.Port == 0) return ConfigValidationResult.Fail("Port 不能为 0");
                    if (cfg.TickRate <= 0 || cfg.TickRate > 240) return ConfigValidationResult.Fail($"TickRate 非法: {cfg.TickRate}");
                    if (cfg.MaxConnections <= 0) return ConfigValidationResult.Fail($"MaxConnections 非法: {cfg.MaxConnections}");
                    return ConfigValidationResult.Ok();
                },
                enableFileWatch: true);

            // 2. 加载数据库配置并连接（支持 InMemory JSON / MySQL / MongoDB 无缝切换）
            DatabaseConfig dbConfig = LoadDatabaseConfig(configDir, dbOverride, dataDir);
            using DatabaseDemoService dbService = DatabaseDemoService.ConnectAsync(dbConfig).GetAwaiter().GetResult();

            // 3. 按需启动主服 StellarNetServerContext (Core + ALC 热更 + Admin)
            NetConfig activeConfig = configStore.Current;
            if (corePortOverride.HasValue) activeConfig.Port = (ushort)corePortOverride.Value;

            StellarNetServerContext serverContext = null;
            HotfixManager hotfixManager = null;
            AdminHttpServer adminServer = null;

            if (enableCore)
            {
                INetworkTransport transport = CreateTransport(useKcp);
                serverContext = new StellarNetServerContext(
                    transport,
                    activeConfig,
                    name: $"StellarNetHost-{transportName.ToUpperInvariant()}",
                    ownsTransport: true);

                hotfixManager = new HotfixManager(serverContext);
                adminServer = new AdminHttpServer(adminPort, serverContext, hotfixManager, configStore);

                configStore.OnReloaded += (newConfig, version) =>
                {
                    NetLogger.LogInfo("ServerHost", $"检测到配置热更 v{version}: TickRate={newConfig.TickRate}, MaxConnections={newConfig.MaxConnections}");
                };

                if (!GeneratedRegistryHub.TryGetMessageMetaMaps(out _, out _))
                {
                    GeneratedRegistryHub.RegisterMessageMeta(
                        new Dictionary<Type, NetMessageMeta>(),
                        new Dictionary<int, Type>());
                }

                serverContext.Start();

                if (File.Exists(hotfixDll))
                {
                    HotfixSwapResult initialHotfix = hotfixManager.LoadFromFile(hotfixDll);
                    if (!initialHotfix.Success)
                    {
                        NetLogger.LogWarning("ServerHost", $"初始热更包加载失败: {initialHotfix.Error}");
                    }
                }

                adminServer.Start();
            }

            // 4. 按需启动各同步模式服务端 (HTTP 弱联网 / Lockstep 帧同步 / StateSync 状态同步)
            HttpWeakNetDemoServer httpDemoServer = null;
            if (enableHttp)
            {
                httpDemoServer = new HttpWeakNetDemoServer(dbService, httpPort, "127.0.0.1");
                httpDemoServer.Start();
            }

            LockstepArenaConsoleServer lockstepServer = null;
            if (enableLockstep)
            {
                lockstepServer = new LockstepArenaConsoleServer(dbService, (ushort)lockstepPort, useKcp);
                lockstepServer.Start();
            }

            HybridSyncConsoleServer stateSyncServer = null;
            if (enableStateSync)
            {
                stateSyncServer = new HybridSyncConsoleServer((ushort)hybridPort, useKcp);
                stateSyncServer.Start();
            }

            using var exitSignal = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                exitSignal.Set();
            };

            PrintBanner(transportName, servicesArg, enableCore ? activeConfig.Port : (ushort)0, enableLockstep ? lockstepPort : 0, enableStateSync ? hybridPort : 0, enableHttp ? httpPort : 0, enableCore ? adminPort : 0, dbService.Provider.ProviderName);

            try
            {
                if (!Console.IsInputRedirected)
                {
                    RunInteractiveConsole(serverContext, hotfixManager, configStore, dbService, lockstepServer, stateSyncServer, exitSignal);
                }
                else
                {
                    exitSignal.Wait();
                }
            }
            finally
            {
                stateSyncServer?.Dispose();
                lockstepServer?.Dispose();
                httpDemoServer?.Dispose();
                adminServer?.Dispose();
                hotfixManager?.Dispose();
                serverContext?.Dispose();
            }

            NetLogger.LogInfo("ServerHost", "正在优雅关闭纯 C# 控制台服务端并落盘所有脏数据...");
            return 0;
        }

        private static void PrintBanner(
            string transport,
            string servicesProfile,
            ushort corePort,
            int lockstepPort,
            int stateSyncPort,
            int httpPort,
            int adminPort,
            string dbProvider)
        {
            Console.WriteLine("======================================================================");
            Console.WriteLine($"  StellarNet Lite 2.0 — Pure C# Console Server (Profile: {servicesProfile})");
            Console.WriteLine("======================================================================");
            Console.WriteLine($"  [Database]     Provider : {dbProvider}");
            if (corePort > 0) Console.WriteLine($"  [Core Server]  {transport.ToUpperInvariant(),-4}     : 127.0.0.1:{corePort}   (Hotfix + Config Reload)");
            if (lockstepPort > 0) Console.WriteLine($"  [Lockstep]     {transport.ToUpperInvariant(),-4}     : 127.0.0.1:{lockstepPort}   (3D Fix64 Stage-Clear Arena)");
            if (stateSyncPort > 0) Console.WriteLine($"  [StateSync]    {transport.ToUpperInvariant(),-4}     : 127.0.0.1:{stateSyncPort}   (30Hz AOI + 28B + Velocity)");
            if (httpPort > 0) Console.WriteLine($"  [HTTP WeakNet] HTTP     : http://127.0.0.1:{httpPort}/api/demo/*");
            if (adminPort > 0) Console.WriteLine($"  [Admin Hotfix] HTTP     : http://127.0.0.1:{adminPort}/admin/status");
            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine("  Commands: help | status | db-demo | leaderboard | reload-config | hotfix <dll> | quit");
            Console.WriteLine("======================================================================");
        }

        private static string ResolveConfigDir(string explicitDir)
        {
            if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir))
            {
                return explicitDir;
            }

            string baseCfg = Path.Combine(AppContext.BaseDirectory, "Config");
            if (Directory.Exists(baseCfg)) return baseCfg;

            // dotnet run 开发态时回退到源码旁边的 ../Config
            string devCfg = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config"));
            if (Directory.Exists(devCfg)) return devCfg;

            Directory.CreateDirectory(baseCfg);
            return baseCfg;
        }

        private static DatabaseConfig LoadDatabaseConfig(string configDir, string dbOverride, string dataDir)
        {
            string fileName = dbOverride switch
            {
                "mysql" => "database.mysql.json",
                "mongodb" => "database.mongodb.json",
                _ => "database_config.json"
            };

            string path = Path.Combine(configDir, fileName);
            using var store = new HotReloadableConfigStore<DatabaseConfig>(path, new DatabaseConfig(), enableFileWatch: false);
            DatabaseConfig cfg = store.Current ?? new DatabaseConfig();

            if (dbOverride == "mysql") cfg.Provider = DatabaseProviderType.MySql;
            else if (dbOverride == "mongodb") cfg.Provider = DatabaseProviderType.MongoDb;
            else if (dbOverride == "inmemory") cfg.Provider = DatabaseProviderType.InMemory;

            if (cfg.Provider == DatabaseProviderType.InMemory && string.IsNullOrWhiteSpace(cfg.LocalJsonDirectory))
            {
                cfg.LocalJsonDirectory = Path.Combine(dataDir, "LocalDb");
            }
            else if (cfg.Provider == DatabaseProviderType.InMemory && !Path.IsPathRooted(cfg.LocalJsonDirectory))
            {
                cfg.LocalJsonDirectory = Path.Combine(AppContext.BaseDirectory, cfg.LocalJsonDirectory);
            }

            return cfg;
        }

        private static INetworkTransport CreateTransport(bool useKcp)
        {
            if (!useKcp)
            {
                var tcp = new TcpTransportProvider();
                tcp.Initialize();
                return tcp;
            }

            var kcp = new KcpTransportProvider();
            kcp.Initialize();
            return kcp;
        }

        private static void RunInteractiveConsole(
            StellarNetServerContext serverContext,
            HotfixManager hotfixManager,
            HotReloadableConfigStore<NetConfig> configStore,
            DatabaseDemoService dbService,
            LockstepArenaConsoleServer lockstepServer,
            HybridSyncConsoleServer hybridServer,
            ManualResetEventSlim exitSignal)
        {
            while (!exitSignal.IsSet)
            {
                string line = Console.ReadLine();
                if (line == null) break;

                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                if (trimmed.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("exit", StringComparison.OrdinalIgnoreCase))
                {
                    exitSignal.Set();
                    break;
                }

                if (trimmed.Equals("help", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Commands:");
                    Console.WriteLine("  status           - 查看全部服务在线人数、数据库与热更状态");
                    Console.WriteLine("  db-demo          - 运行一次完整的数据库 CRUD + CAS 冲突 + 缓存 + 脏落盘演示");
                    Console.WriteLine("  leaderboard      - 打印当前数据库中的实时玩家排行榜");
                    Console.WriteLine("  reload-config    - 热重载 netconfig.json");
                    Console.WriteLine("  hotfix <dllPath> - 零断线热更新业务 DLL");
                    Console.WriteLine("  gc               - 触发 Full GC 检验热更旧域卸载");
                    Console.WriteLine("  quit             - 优雅落盘并退出");
                    continue;
                }

                if (trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    int coreSessions = serverContext != null ? serverContext.App.Sessions.Count : 0;
                    int lsOnline = lockstepServer != null ? lockstepServer.OnlinePlayerCount : 0;
                    int ssOnline = hybridServer != null ? hybridServer.OnlineCount : 0;
                    string hfVer = hotfixManager != null ? $"{hotfixManager.CurrentVersion} (Gen={hotfixManager.CurrentGeneration})" : "disabled";
                    Console.WriteLine($"Core={coreSessions}, Lockstep={lsOnline}, StateSync={ssOnline}, DB={dbService.Provider.ProviderName}, Hotfix={hfVer}");
                    continue;
                }

                if (trimmed.Equals("db-demo", StringComparison.OrdinalIgnoreCase))
                {
                    dbService.RunInteractiveWalkthroughAsync().GetAwaiter().GetResult();
                    continue;
                }

                if (trimmed.Equals("leaderboard", StringComparison.OrdinalIgnoreCase))
                {
                    var top = dbService.GetLeaderboardAsync(10).GetAwaiter().GetResult();
                    Console.WriteLine($"--- 实时排行榜 (共 {top.Count} 名玩家) ---");
                    for (int i = 0; i < top.Count; i++)
                    {
                        var p = top[i];
                        Console.WriteLine($"  #{i + 1} {p.Id,-16} Gold={p.Gold,-6} Wins={p.Wins,-3} Skin={p.EquippedSkin,-8} v{p.Version}");
                    }
                    continue;
                }

                if (trimmed.Equals("reload-config", StringComparison.OrdinalIgnoreCase))
                {
                    bool ok = configStore.TryReload(out string error);
                    Console.WriteLine(ok ? $"配置热更成功: v{configStore.Version}" : $"配置热更失败: {error}");
                    continue;
                }

                if (trimmed.StartsWith("hotfix ", StringComparison.OrdinalIgnoreCase))
                {
                    if (hotfixManager == null) { Console.WriteLine("Core Hotfix 模块未启用 (请勿在 --services 中排除 core)"); continue; }
                    string dllPath = trimmed.Substring("hotfix ".Length).Trim().Trim('"');
                    HotfixSwapResult res = hotfixManager.LoadFromFile(dllPath);
                    Console.WriteLine(res.Success
                        ? $"热更成功: Version={res.Version}, Gen={res.Generation}, PreviousUnloaded={hotfixManager.IsPreviousAlcCollected}"
                        : $"热更失败: {res.Error}");
                    continue;
                }

                if (trimmed.Equals("gc", StringComparison.OrdinalIgnoreCase))
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Console.WriteLine("Full GC 完成。");
                    continue;
                }

                Console.WriteLine($"未知命令: {trimmed}，输入 help 查看帮助。");
            }
        }

        private static string GetArg(string[] args, string key, string defaultValue)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }

            return defaultValue;
        }

        private static int ParseIntArg(string[] args, string key, int defaultValue)
        {
            return int.TryParse(GetArg(args, key, string.Empty), out int v) ? v : defaultValue;
        }
    }
}
