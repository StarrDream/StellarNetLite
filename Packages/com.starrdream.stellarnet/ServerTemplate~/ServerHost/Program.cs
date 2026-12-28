using System;
using System.IO;
using System.Threading;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.ServerHost.Persistence;

namespace StellarNet.ServerHost
{
    /// <summary>
    /// StellarNet 2.0 独立 .NET 8 无头服务端启动宿主。
    /// 支持 KCP/TCP 传输、配置热更新、AssemblyLoadContext 业务热更新与本地 Admin HTTP 接口。
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            string transportName = GetArg(args, "--transport", "kcp").ToLowerInvariant();
            string configDir = GetArg(args, "--config-dir", Path.Combine(AppContext.BaseDirectory, "Config"));
            string hotfixDll = GetArg(args, "--hotfix-dll", Path.Combine(AppContext.BaseDirectory, "Hotfix", "StellarNet.ServerHotfix.dll"));
            int adminPort = int.TryParse(GetArg(args, "--admin-port", "18090"), out int parsedAdminPort) ? parsedAdminPort : 18090;
            int? portOverride = int.TryParse(GetArg(args, "--port", ""), out int parsedPort) ? parsedPort : null;

            StellarNetEnvironment.SetEnvironment(new DotNetRuntimeEnvironment(
                streamingAssetsPath: configDir,
                persistentDataPath: Path.Combine(AppContext.BaseDirectory, "Data")));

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

            string dbConfigPath = Path.Combine(configDir, "database_config.json");
            using var dbConfigStore = new HotReloadableConfigStore<DatabaseConfig>(dbConfigPath, initialConfig: new DatabaseConfig(), enableFileWatch: false);
            using IDatabaseProvider dbProvider = DatabaseProviderFactory.Create(dbConfigStore.Current);
            dbProvider.InitializeAsync().GetAwaiter().GetResult();
            NetLogger.LogInfo("ServerHost", $"数据库提供者已初始化: Provider={dbProvider.ProviderName}");

            NetConfig activeConfig = configStore.Current;
            if (portOverride.HasValue)
            {
                activeConfig.Port = (ushort)portOverride.Value;
            }

            INetworkTransport transport = CreateTransport(transportName);
            using var serverContext = new StellarNetServerContext(
                transport,
                activeConfig,
                name: $"StellarNetHost-{transportName.ToUpperInvariant()}",
                ownsTransport: true);

            using var hotfixManager = new HotfixManager(serverContext);
            using var adminServer = new AdminHttpServer(adminPort, serverContext, hotfixManager, configStore);

            configStore.OnReloaded += (newConfig, version) =>
            {
                NetLogger.LogInfo("ServerHost", $"检测到配置热更 v{version}: TickRate={newConfig.TickRate}, MaxConnections={newConfig.MaxConnections}");
            };

            // 若初始协议元表尚未由模块初始化器注册，至少保证空映射不阻塞裸宿主启动测试。
            if (!GeneratedRegistryHub.TryGetMessageMetaMaps(out _, out _))
            {
                GeneratedRegistryHub.RegisterMessageMeta(
                    new System.Collections.Generic.Dictionary<Type, NetMessageMeta>(),
                    new System.Collections.Generic.Dictionary<int, Type>());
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
            else
            {
                NetLogger.LogInfo("ServerHost", $"未检测到初始热更包 ({hotfixDll})，等待运维推送或 hotfix 命令加载。");
            }

            adminServer.Start();

            using var exitSignal = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                exitSignal.Set();
            };

            NetLogger.LogInfo("ServerHost", $"无头服务端已就绪 (Transport:{transportName}, Port:{activeConfig.Port}, Admin:{adminPort})。输入 help 查看命令。");

            if (!Console.IsInputRedirected)
            {
                RunInteractiveConsole(serverContext, hotfixManager, configStore, exitSignal);
            }
            else
            {
                exitSignal.Wait();
            }

            NetLogger.LogInfo("ServerHost", "正在优雅关闭无头服务端...");
            return 0;
        }

        private static INetworkTransport CreateTransport(string transportName)
        {
            if (transportName == "tcp")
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
                    Console.WriteLine("Commands: status | reload-config | hotfix <dllPath> | gc | quit");
                    continue;
                }

                if (trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(
                        $"Running={serverContext.IsRunning}, Sessions={serverContext.App?.Sessions.Count ?? 0}, " +
                        $"Rooms={serverContext.App?.Rooms.Count ?? 0}, ConfigV={configStore.Version}, " +
                        $"Hotfix={hotfixManager.CurrentVersion} (Gen {hotfixManager.CurrentGeneration}), " +
                        $"PrevAlcCollected={hotfixManager.IsPreviousAlcCollected}");
                    continue;
                }

                if (trimmed.Equals("reload-config", StringComparison.OrdinalIgnoreCase))
                {
                    bool ok = configStore.TryReload(out string err);
                    Console.WriteLine(ok ? $"Config reloaded -> v{configStore.Version}" : $"Reload failed: {err}");
                    continue;
                }

                if (trimmed.StartsWith("hotfix ", StringComparison.OrdinalIgnoreCase))
                {
                    string dllPath = trimmed.Substring("hotfix ".Length).Trim().Trim('"');
                    HotfixSwapResult res = hotfixManager.LoadFromFile(dllPath);
                    Console.WriteLine(res.Success
                        ? $"Hotfix swapped -> {res.Version} (Gen {res.Generation})"
                        : $"Hotfix failed: {res.Error}");
                    continue;
                }

                if (trimmed.Equals("gc", StringComparison.OrdinalIgnoreCase))
                {
                    bool collected = hotfixManager.ForceCollectAndVerifyUnload();
                    Console.WriteLine($"GC done. PreviousAlcCollected={collected}, ManagedMem={GC.GetTotalMemory(false) / (1024 * 1024)} MB");
                }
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
    }
}
