using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Shared.Security;
using StellarNet.Lite.StateSync.Server;
using StellarNet.Lite.StateSync.Shared;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.ServerHost.Infrastructure;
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
            if (args.Any(a => string.Equals(a, "--benchmark", StringComparison.OrdinalIgnoreCase)))
            {
                return RunProductionBenchmark();
            }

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
            string adminHost = GetArg(args, "--admin-host", "127.0.0.1");
            int httpPort = ParseIntArg(args, "--http-port", 18080);
            int lockstepPort = ParseIntArg(args, "--lockstep-port", 7780);
            int hybridPort = ParseIntArg(args, "--hybrid-port", 7785);
            int? corePortOverride = int.TryParse(GetArg(args, "--port", ""), out int parsedPort) ? parsedPort : null;
            string dbOverride = GetArg(args, "--db", string.Empty).ToLowerInvariant();

            string dataDir = Path.Combine(AppContext.BaseDirectory, "Data");
            string logDir = Path.Combine(AppContext.BaseDirectory, "Logs");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(logDir);

            // 0. 安装商用按天滚动文件日志 + 指标注册表
            using var rollingLogSink = new RollingFileLogSink(logDir, maxFileBytes: 20L * 1024L * 1024L, retentionDays: 14, alsoWriteConsole: true);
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
                stateSyncServer = new HybridSyncConsoleServer((ushort)hybridPort, useKcp, metrics);
                stateSyncServer.Start();
            }

            // 5. 绑定 Prometheus 指标采集器并启动运维/探针服务 (/metrics, /healthz, /readyz)
            metrics.OnlinePlayersProvider = () => (serverContext?.App?.Sessions.Count ?? 0) + (stateSyncServer?.OnlineCount ?? 0);
            metrics.ActiveBotsProvider = () => stateSyncServer?.BotCount ?? 0;
            metrics.ActiveRoomsProvider = () => (serverContext?.App?.Rooms.Count ?? 0) + (lockstepServer != null ? 1 : 0) + (stateSyncServer != null ? 1 : 0);
            metrics.PendingDirtyDbProvider = () => dbService.SafeStore.PendingDirtyCount;

            if (adminPort > 0)
            {
                try
                {
                    adminServer = new AdminHttpServer(adminPort, serverContext, hotfixManager, configStore, adminHost, metrics);
                    adminServer.Start();
                }
                catch (Exception ex)
                {
                    NetLogger.LogWarning("AdminHttpServer", $"运维/监控端口 {adminPort} 启动跳过（可能已被其他进程占用）: {ex.Message}");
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

            PrintBanner(transportName, servicesArg, enableCore ? activeConfig.Port : (ushort)0, enableLockstep ? lockstepPort : 0, enableStateSync ? hybridPort : 0, enableHttp ? httpPort : 0, adminServer != null ? adminPort : 0, dbService.Provider.ProviderName);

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

        /// <summary>
        /// 内置压测基线模式 (--benchmark)：验证 500 并发实体 AOI + Lockstep Fix64 物理 + AES/HMAC 加密包吞吐。
        /// </summary>
        private static int RunProductionBenchmark()
        {
            Console.WriteLine("========== StellarNet 2.0 生产压测基线 (--benchmark) ==========");
            var sw = Stopwatch.StartNew();

            // 1. 500 并发实体 x 500 帧 SpatialGridAoi 裁剪压测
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
            Console.WriteLine($"[1/3 AOI 压测]      500 实体 x 500 Tick = {sw.ElapsedMilliseconds}ms ({sw.Elapsed.TotalMilliseconds / ticks:F3} ms/tick, avgVisible={totalVisibleMatches / (double)ticks:F1})");

            // 2. 100 刚体 x 500 帧 Lockstep Fix64 确定性物理压测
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
            Console.WriteLine($"[2/3 Fix64 物理]    100 刚体 x 500 帧   = {sw.ElapsedMilliseconds}ms ({sw.Elapsed.TotalMilliseconds / 500:F3} ms/frame, StateHash=0x{hash:X16})");

            // 3. 10,000 次 AES-256 + HMAC-SHA256 认证加解密 + 25B 二进制编码吞吐
            var cipher = new PacketCipher(PacketCipher.GenerateSessionKey());
            byte[] binMove = BinarySyncCodec.EncodeStateMove(1.5f, -2.5f, 4.0f, 0f, 90f, 1);
            sw.Restart();
            for (int i = 0; i < 10000; i++)
            {
                byte[] enc = cipher.Encrypt(binMove);
                if (!cipher.TryDecrypt(enc, out _, out string err)) throw new Exception(err);
            }
            sw.Stop();
            Console.WriteLine($"[3/3 安全加密吞吐]  10,000 次加解密     = {sw.ElapsedMilliseconds}ms ({10000.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds):F0} ops/sec)");
            Console.WriteLine($"[GC/内存基线]       ManagedHeap={GC.GetTotalMemory(false) / (1024.0 * 1024.0):F2} MB | Gen0={GC.CollectionCount(0)} Gen1={GC.CollectionCount(1)} Gen2={GC.CollectionCount(2)}");
            Console.WriteLine("===============================================================");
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
            if (adminPort > 0) Console.WriteLine($"  [Ops/Metrics]  HTTP     : http://127.0.0.1:{adminPort}/metrics  (/healthz, /readyz, /admin/status)");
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
