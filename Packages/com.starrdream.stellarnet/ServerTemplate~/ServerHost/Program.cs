using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
#if !STELLARNET_NO_LOCKSTEP
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
#endif
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Shared.Security;
#if !STELLARNET_NO_STATESYNC
using StellarNet.Lite.StateSync.Server;
using StellarNet.Lite.StateSync.Shared;
#endif
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.ServerHost.Infrastructure;
using StellarNet.ServerHost.Samples.Database;
#if !STELLARNET_NO_HTTP_DEMO
using StellarNet.ServerHost.Samples.Http;
#endif
#if !STELLARNET_NO_STATESYNC_DEMO
using StellarNet.ServerHost.Samples.Hybrid;
#endif
#if !STELLARNET_NO_LOCKSTEP_DEMO
using StellarNet.ServerHost.Samples.Lockstep;
#endif

namespace StellarNet.ServerHost
{
    /// <summary>
    /// StellarNet Lite 2.0 纯 C# (.NET 8) 独立控制台服务端。
    /// 启动时自动读取 Config/server_profile.json、netconfig.json 与 database_config.json 作为单一配置源，
    /// 并支持按配置物理裁剪导出（如纯帧同步服务端不包含状态同步/HTTP/Demo 源码）及控制台一键 `hotfix` 零断线热更新。
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Any(a => string.Equals(a, "--benchmark", StringComparison.OrdinalIgnoreCase)))
            {
                return RunProductionBenchmark();
            }

            string configDir = ResolveConfigDir(GetArg(args, "--config-dir", string.Empty));
            ServerProfileConfig profile = ServerProfileConfig.LoadFromDirectory(configDir);

            string transportArg = GetArg(args, "--transport", string.Empty);
            string transportName = (string.IsNullOrWhiteSpace(transportArg) ? profile.Transport : transportArg).ToLowerInvariant();
            bool useKcp = transportName != "tcp";

            string servicesArg = GetArg(args, "--services", string.Empty).ToLowerInvariant();
            bool hasServicesOverride = !string.IsNullOrWhiteSpace(servicesArg);
            bool enableAll = hasServicesOverride && servicesArg == "all";
            bool enableCore = hasServicesOverride ? (enableAll || servicesArg.Contains("core")) : profile.EnableCoreHotfix;
            bool enableHttp = hasServicesOverride ? (enableAll || servicesArg.Contains("http")) : profile.EnableHttpWeakNet;
            bool enableLockstep = hasServicesOverride ? (enableAll || servicesArg.Contains("lockstep")) : profile.EnableLockstep;
            bool enableStateSync = hasServicesOverride ? (enableAll || servicesArg.Contains("statesync") || servicesArg.Contains("hybrid")) : profile.EnableStateSync;

            string hotfixDirRel = string.IsNullOrWhiteSpace(profile.HotfixDirectory) ? "Hotfix" : profile.HotfixDirectory;
            string hotfixDir = Path.IsPathRooted(hotfixDirRel) ? hotfixDirRel : Path.Combine(AppContext.BaseDirectory, hotfixDirRel);
            Directory.CreateDirectory(hotfixDir);
            string hotfixDll = GetArg(args, "--hotfix-dll", Path.Combine(hotfixDir, "StellarNet.ServerHotfix.dll"));

            int adminPort = ParseIntArg(args, "--admin-port", profile.AdminPort);
            string adminHost = GetArg(args, "--admin-host", string.IsNullOrWhiteSpace(profile.AdminBindHost) ? "127.0.0.1" : profile.AdminBindHost);
            int httpPort = ParseIntArg(args, "--http-port", profile.HttpPort);
            int lockstepPort = ParseIntArg(args, "--lockstep-port", profile.LockstepPort);
            int hybridPort = ParseIntArg(args, "--hybrid-port", profile.StateSyncPort);
            int? corePortOverride = int.TryParse(GetArg(args, "--port", ""), out int parsedPort) ? parsedPort : null;
            string dbOverride = GetArg(args, "--db", string.Empty).ToLowerInvariant();

            string dataDir = Path.Combine(AppContext.BaseDirectory, "Data");
            string logDir = Path.Combine(AppContext.BaseDirectory, "Logs");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(logDir);

            using var rollingLogSink = new RollingFileLogSink(logDir, maxFileBytes: 20L * 1024L * 1024L, retentionDays: Math.Max(1, profile.LogRetentionDays), alsoWriteConsole: true);
            NetLogger.SetSink(rollingLogSink);
            var metrics = new ServerMetricsRegistry();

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

            // 2. 加载数据库配置并连接（支持 InMemory JSON / MySQL / MongoDB）
            DatabaseConfig dbConfig = LoadDatabaseConfig(configDir, dbOverride, dataDir);
            using DatabaseDemoService dbService = DatabaseDemoService.ConnectAsync(dbConfig).GetAwaiter().GetResult();

            // 3. 按配置启动 Core 主服 (StellarNetServerContext + ALC 热更)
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

                string initialDll = ResolveLatestHotfixDll(hotfixDir, hotfixDll);
                if (!string.IsNullOrEmpty(initialDll) && File.Exists(initialDll))
                {
                    HotfixSwapResult initialHotfix = hotfixManager.LoadFromFile(initialDll);
                    if (!initialHotfix.Success)
                    {
                        NetLogger.LogWarning("ServerHost", $"初始热更包加载失败: {initialHotfix.Error}");
                    }
                }
            }

            // 4. 可选内置示例服（精简业务导出时已物理裁剪，不占用编译和运行时资源）
            IDisposable httpDemoServer = null;
            IDisposable lockstepServer = null;
            IDisposable stateSyncServer = null;
            Func<int> getLockstepOnline = () => 0;
            Func<int> getStateSyncOnline = () => 0;
            Func<int> getStateSyncBots = () => 0;

#if !STELLARNET_NO_HTTP_DEMO
            if (enableHttp)
            {
                var hs = new HttpWeakNetDemoServer(dbService, httpPort, string.IsNullOrWhiteSpace(profile.HttpBindHost) ? "127.0.0.1" : profile.HttpBindHost);
                hs.Start();
                httpDemoServer = hs;
            }
#endif

#if !STELLARNET_NO_LOCKSTEP_DEMO
            if (enableLockstep)
            {
                var ls = new LockstepArenaConsoleServer(dbService, (ushort)lockstepPort, useKcp);
                ls.Start();
                lockstepServer = ls;
                getLockstepOnline = () => ls.OnlinePlayerCount;
            }
#endif

#if !STELLARNET_NO_STATESYNC_DEMO
            if (enableStateSync)
            {
                var ss = new HybridSyncConsoleServer((ushort)hybridPort, useKcp, metrics);
                ss.Start();
                stateSyncServer = ss;
                getStateSyncOnline = () => ss.OnlineCount;
                getStateSyncBots = () => ss.BotCount;
            }
#endif

            // 5. 绑定 Prometheus 指标与运维管理接口
            metrics.OnlinePlayersProvider = () => (serverContext?.App?.Sessions.Count ?? 0) + getStateSyncOnline() + getLockstepOnline();
            metrics.ActiveBotsProvider = getStateSyncBots;
            metrics.ActiveRoomsProvider = () => (serverContext?.App?.Rooms.Count ?? 0) + (lockstepServer != null ? 1 : 0) + (stateSyncServer != null ? 1 : 0);
            metrics.PendingDirtyDbProvider = () => dbService.SafeStore.PendingDirtyCount;

            if (adminPort > 0 && profile.EnablePrometheusMetrics)
            {
                try
                {
                    adminServer = new AdminHttpServer(adminPort, serverContext, hotfixManager, configStore, adminHost, metrics);
                    adminServer.Start();
                }
                catch (Exception ex)
                {
                    NetLogger.LogWarning("AdminHttpServer", $"运维/监控端口 {adminPort} 启动跳过: {ex.Message}");
                }
            }

            using var exitSignal = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                NetLogger.LogInfo("ServerHost", "收到 SIGINT 信号，进入优雅停服流程（拒绝新流量 -> 脏数据落库）...");
                metrics.BeginDraining();
                exitSignal.Set();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                metrics.BeginDraining();
                try { dbService.FlushAllPendingAsync().GetAwaiter().GetResult(); } catch { }
            };

            string activeProfileLabel = hasServicesOverride ? servicesArg : profile.Preset.ToString();
            PrintBanner(
                transportName,
                activeProfileLabel,
                enableCore ? activeConfig.Port : (ushort)0,
                lockstepServer != null ? lockstepPort : 0,
                stateSyncServer != null ? hybridPort : 0,
                httpDemoServer != null ? httpPort : 0,
                adminServer != null ? adminPort : 0,
                dbService.Provider.ProviderName,
                hotfixDir);

            try
            {
                if (!Console.IsInputRedirected)
                {
                    RunInteractiveConsole(serverContext, hotfixManager, configStore, dbService, hotfixDir, getLockstepOnline, getStateSyncOnline, exitSignal);
                }
                else
                {
                    exitSignal.Wait();
                }
            }
            finally
            {
                metrics.BeginDraining();
                NetLogger.LogInfo("ServerHost", "正在优雅关闭纯 C# 控制台服务端并同步落盘所有 Write-Behind 脏数据...");
                try
                {
                    int flushed = dbService.FlushAllPendingAsync().GetAwaiter().GetResult();
                    NetLogger.LogInfo("ServerHost", $"优雅停服落库完成: FlushedEntities={flushed}");
                }
                catch (Exception ex)
                {
                    NetLogger.LogError("ServerHost", $"停服落库异常: {ex.Message}");
                }

                stateSyncServer?.Dispose();
                lockstepServer?.Dispose();
                httpDemoServer?.Dispose();
                adminServer?.Dispose();
                hotfixManager?.Dispose();
                serverContext?.Dispose();
            }

            return 0;
        }

        private static string ResolveLatestHotfixDll(string hotfixDir, string preferredPath)
        {
            if (Directory.Exists(hotfixDir))
            {
                var dlls = Directory.GetFiles(hotfixDir, "StellarNet.ServerHotfix*.dll")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ToList();
                if (dlls.Count > 0) return dlls[0];
            }
            return preferredPath;
        }

        private static int RunProductionBenchmark()
        {
            Console.WriteLine("========== StellarNet 2.0 生产压测基线 (--benchmark) ==========");
            var sw = Stopwatch.StartNew();

#if !STELLARNET_NO_STATESYNC
            var aoi = new SpatialGridAoi(cellSize: 6f);
            var visible = new List<int>(64);
            var rng = new Random(42);
            const int entities = 500;
            const int ticks = 500;
            var positions = new NetVector3[entities];
            for (int i = 0; i < entities; i++)
            {
                positions[i] = new NetVector3((float)(rng.NextDouble() * 80 - 40), 0f, (float)(rng.NextDouble() * 80 - 40));
                aoi.UpdateEntity(i + 1, positions[i]);
            }

            sw.Restart();
            long totalVisibleMatches = 0;
            for (int t = 0; t < ticks; t++)
            {
                for (int i = 0; i < entities; i++)
                {
                    positions[i] = new NetVector3(positions[i].X + 0.05f, 0f, positions[i].Z - 0.03f);
                    aoi.UpdateEntity(i + 1, positions[i]);
                }
                aoi.QueryRadius(positions[t % entities], 15f, visible);
                totalVisibleMatches += visible.Count;
            }
            sw.Stop();
            Console.WriteLine($"[AOI 压测]          500 实体 x 500 Tick = {sw.ElapsedMilliseconds}ms ({sw.Elapsed.TotalMilliseconds / ticks:F3} ms/tick, avgVisible={totalVisibleMatches / (double)ticks:F1})");
#endif

#if !STELLARNET_NO_LOCKSTEP
            var world = new DeterministicCollisionWorld { EnableWorldBounds = true };
            for (int i = 1; i <= 100; i++)
            {
                world.AddBody(new LockstepBody
                {
                    EntityId = i,
                    Position = new FixVec3(Fix64.FromInt((i % 10) * 3 - 15), Fix64.Zero, Fix64.FromInt((i / 10) * 3 - 15)),
                    Velocity = new FixVec3(Fix64.FromMilli(1200), Fix64.Zero, Fix64.FromMilli(-900)),
                    Radius = Fix64.Half
                });
            }
            Fix64 dt = Fix64.FromMilli(50);
            sw.Restart();
            for (int t = 0; t < 500; t++) world.Step(dt);
            ulong hash = world.ComputeStateHash();
            sw.Stop();
            Console.WriteLine($"[Fix64 物理]        100 刚体 x 500 帧   = {sw.ElapsedMilliseconds}ms ({sw.Elapsed.TotalMilliseconds / 500:F3} ms/frame, StateHash=0x{hash:X16})");
#endif

            var cipher = new PacketCipher(PacketCipher.GenerateSessionKey());
            byte[] binMove = BinarySyncCodec.EncodeStateMove(1.5f, -2.5f, 4.0f, 0f, 90f, 1);
            sw.Restart();
            for (int i = 0; i < 10000; i++)
            {
                byte[] enc = cipher.Encrypt(binMove);
                if (!cipher.TryDecrypt(enc, out _, out string err)) throw new Exception(err);
            }
            sw.Stop();
            Console.WriteLine($"[安全加密吞吐]      10,000 次加解密     = {sw.ElapsedMilliseconds}ms ({10000.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds):F0} ops/sec)");
            Console.WriteLine($"[GC/内存基线]       ManagedHeap={GC.GetTotalMemory(false) / (1024.0 * 1024.0):F2} MB | Gen0={GC.CollectionCount(0)} Gen1={GC.CollectionCount(1)} Gen2={GC.CollectionCount(2)}");
            Console.WriteLine("===============================================================");
            return 0;
        }

        private static void PrintBanner(
            string transport,
            string profileLabel,
            ushort corePort,
            int lockstepPort,
            int stateSyncPort,
            int httpPort,
            int adminPort,
            string dbProvider,
            string hotfixDir)
        {
            Console.WriteLine("======================================================================");
            Console.WriteLine($"  StellarNet Lite 2.0 — Pure C# Console Server (Profile: {profileLabel})");
            Console.WriteLine("======================================================================");
            Console.WriteLine($"  [Database]     Provider : {dbProvider}");
            if (corePort > 0) Console.WriteLine($"  [Core Server]  {transport.ToUpperInvariant(),-4}     : 127.0.0.1:{corePort}   (Business + ALC Hotfix)");
            if (lockstepPort > 0) Console.WriteLine($"  [Lockstep]     {transport.ToUpperInvariant(),-4}     : 127.0.0.1:{lockstepPort}   (3D Fix64 Arena)");
            if (stateSyncPort > 0) Console.WriteLine($"  [StateSync]    {transport.ToUpperInvariant(),-4}     : 127.0.0.1:{stateSyncPort}   (30Hz AOI + Velocity)");
            if (httpPort > 0) Console.WriteLine($"  [HTTP WeakNet] HTTP     : http://127.0.0.1:{httpPort}/api/demo/*");
            if (adminPort > 0) Console.WriteLine($"  [Ops/Metrics]  HTTP     : http://127.0.0.1:{adminPort}/metrics  (/healthz, /readyz)");
            Console.WriteLine($"  [Hotfix Dir]   Path     : {hotfixDir}");
            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine("  Commands: help | status | hotfix [list|<dll>] | reload-config | gc | quit");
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
            string hotfixDir,
            Func<int> getLockstepOnline,
            Func<int> getStateSyncOnline,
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
                    Console.WriteLine("  hotfix           - 自动加载 Hotfix/ 目录下最新编译的热更 DLL（零断线）");
                    Console.WriteLine("  hotfix list      - 列出 Hotfix/ 目录中的所有热更 DLL 及时间戳");
                    Console.WriteLine("  hotfix <dllPath> - 零断线热更新指定路径的业务 DLL");
                    Console.WriteLine("  reload-config    - 热重载 netconfig.json");
                    Console.WriteLine("  db-demo          - 运行数据库 CRUD + CAS 乐观锁 + 脏落盘演示");
                    Console.WriteLine("  leaderboard      - 打印当前数据库中的实时玩家排行榜");
                    Console.WriteLine("  gc               - 触发 Full GC 检验热更旧域卸载");
                    Console.WriteLine("  quit             - 优雅落盘并退出");
                    continue;
                }

                if (trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    int coreSessions = serverContext != null ? serverContext.App.Sessions.Count : 0;
                    string hfVer = hotfixManager != null ? $"{hotfixManager.CurrentVersion} (Gen={hotfixManager.CurrentGeneration})" : "disabled";
                    Console.WriteLine($"Core={coreSessions}, Lockstep={getLockstepOnline()}, StateSync={getStateSyncOnline()}, DB={dbService.Provider.ProviderName}, Hotfix={hfVer}");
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

                if (trimmed.Equals("hotfix list", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(hotfixDir))
                    {
                        Console.WriteLine($"Hotfix 目录不存在: {hotfixDir}");
                        continue;
                    }
                    var files = Directory.GetFiles(hotfixDir, "*.dll").OrderByDescending(File.GetLastWriteTimeUtc).ToList();
                    if (files.Count == 0)
                    {
                        Console.WriteLine($"Hotfix 目录为空 ({hotfixDir})，请先在 Unity 中编译热更 DLL。");
                        continue;
                    }
                    Console.WriteLine($"--- 可用热更 DLL ({hotfixDir}) ---");
                    foreach (string f in files)
                    {
                        var fi = new FileInfo(f);
                        Console.WriteLine($"  {fi.Name,-42} {fi.Length / 1024.0,6:F1} KB  {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
                    }
                    continue;
                }

                if (trimmed.Equals("hotfix", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("hotfix ", StringComparison.OrdinalIgnoreCase))
                {
                    if (hotfixManager == null)
                    {
                        Console.WriteLine("Core Hotfix 模块未启用，请在配置中心启用 Core + Hotfix 后重新导出。");
                        continue;
                    }

                    string dllPath = trimmed.Equals("hotfix", StringComparison.OrdinalIgnoreCase)
                        ? ResolveLatestHotfixDll(hotfixDir, Path.Combine(hotfixDir, "StellarNet.ServerHotfix.dll"))
                        : trimmed.Substring("hotfix ".Length).Trim().Trim('"');

                    if (!Path.IsPathRooted(dllPath) && !File.Exists(dllPath))
                    {
                        string candidate = Path.Combine(hotfixDir, dllPath);
                        if (File.Exists(candidate)) dllPath = candidate;
                    }

                    HotfixSwapResult res = hotfixManager.LoadFromFile(dllPath);
                    Console.WriteLine(res.Success
                        ? $"热更成功: File={Path.GetFileName(dllPath)}, Version={res.Version}, Gen={res.Generation}, PreviousUnloaded={hotfixManager.IsPreviousAlcCollected}"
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
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            }
            return defaultValue;
        }

        private static int ParseIntArg(string[] args, string key, int defaultValue)
        {
            string raw = GetArg(args, key, string.Empty);
            return int.TryParse(raw, out int value) ? value : defaultValue;
        }
    }
}
