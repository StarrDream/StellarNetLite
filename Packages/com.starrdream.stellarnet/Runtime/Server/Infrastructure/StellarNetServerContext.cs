using System;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Server.Infrastructure
{
    /// <summary>
    /// 纯 C# 多实例服务端运行上下文（零 UnityEngine 依赖）。
    /// 同时服务于：
    /// 1) 独立 .NET 8 无头服务端宿主
    /// 2) Unity Editor 同进程多端联调
    /// 3) 自动化集成测试
    /// </summary>
    public sealed class StellarNetServerContext : IDisposable
    {
        private readonly object _lifecycleLock = new object();
        private readonly Action<ServerApp, Func<byte[], int, int, Type, object>> _registerServerAction;
        private readonly Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>> _bindComponentAction;
        private readonly int[] _unauthenticatedMsgIds;
        private readonly bool _ownsTransport;

        private ServerRuntimeHost _runtimeHost;
        private bool _isDisposed;

        /// <summary>
        /// 纯 .NET 8 服务端全局默认静态绑定器（由 AutoRegistry [ModuleInitializer] 自动注入，实现业务模块零配置自动装配）。
        /// </summary>
        public static Action<ServerApp, Func<byte[], int, int, Type, object>> DefaultRegisterServerAction { get; set; }
        public static Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>> DefaultBindComponentAction { get; set; }

        /// <summary>
        /// 可选 HTTP 弱网路由挂载点（纯底座扩展点，由业务代码在 [ModuleInitializer] 中注入并向 HttpWeakNetRouter 注册接口）。
        /// </summary>
        public static Action<object> DefaultConfigureHttpRouterAction { get; set; }

        /// <summary>
        /// 上下文标识名（用于多实例日志与监控区分）。
        /// </summary>
        public string Name { get; }

        public NetConfig Config { get; }
        public INetworkTransport Transport { get; }
        public INetSerializer Serializer { get; }
        public ServerApp App { get; private set; }
        public ServerRuntimeHost RuntimeHost => _runtimeHost;
        public bool IsRunning => _runtimeHost != null && App != null;

        public event Action<ServerApp> OnServerCreated;
        public event Action<int> OnClientConnected;
        public event Action<int> OnClientDisconnected;
        public event Action<Session> OnSessionStateChanged;

        public StellarNetServerContext(
            INetworkTransport transport,
            NetConfig config = null,
            INetSerializer serializer = null,
            Action<ServerApp, Func<byte[], int, int, Type, object>> registerServerAction = null,
            Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>> bindComponentAction = null,
            int[] unauthenticatedMsgIds = null,
            string name = "DefaultServer",
            bool ownsTransport = false)
        {
            Transport = transport ?? throw new ArgumentNullException(nameof(transport));
            Config = config ?? new NetConfig();
            Serializer = serializer ?? new LiteNetSerializer();
            _registerServerAction = registerServerAction;
            _bindComponentAction = bindComponentAction;
            _unauthenticatedMsgIds = unauthenticatedMsgIds;
            Name = string.IsNullOrEmpty(name) ? "DefaultServer" : name;
            _ownsTransport = ownsTransport;

            Transport.ApplyConfig(Config);
            SubscribeTransportEvents();
        }

        /// <summary>
        /// 启动服务端传输层与独立运行宿主线程。
        /// </summary>
        public void Start()
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(StellarNetServerContext));
            }

            NetMessageMapper.Initialize();
            EnsureServerRuntimeCreated();
            Transport.StartServer();
        }

        /// <summary>
        /// 停止服务端并释放运行宿主。
        /// </summary>
        public void Stop()
        {
            Transport.StopServer();
            DisposeServerRuntime();
        }

        /// <summary>
        /// 在服务端宿主线程安全执行一个委托。
        /// </summary>
        public void ExecuteOnServerThread(Action<ServerApp> action)
        {
            if (action == null) return;
            ServerRuntimeHost host = _runtimeHost;
            host?.ExecuteOrEnqueue(() =>
            {
                if (App != null)
                {
                    action(App);
                }
            });
        }

        /// <summary>
        /// 热更新切换点：在服务端宿主线程同步原子替换业务入口（不断线、不销毁活跃会话与房间状态）。
        /// 清理旧作用域与分发器引用以确保旧 AssemblyLoadContext 可被 GC 彻底卸载。
        /// </summary>
        public void HotSwapEntry(IServerHotfixEntry newEntry, HotfixScope newScope, HotfixScope previousScope)
        {
            if (newEntry == null) throw new ArgumentNullException(nameof(newEntry));
            if (newScope == null) throw new ArgumentNullException(nameof(newScope));

            Exception captured = null;
            using (var done = new System.Threading.ManualResetEventSlim(false))
            {
                ExecuteOnServerThread(app =>
                {
                    try
                    {
                        previousScope?.Dispose();
                        app.GlobalDispatcher.Clear();
                        ServerRoomFactory.Clear();
                        ServerRoomFactory.ComponentBinder = null;

                        Func<byte[], int, int, Type, object> deserialize = Serializer.Deserialize;
                        ServerRoomFactory.ComponentBinder = (comp, dispatcher) =>
                            newEntry.BindServerComponent(comp, dispatcher, deserialize);

                        int[] hubUnauthIds = GeneratedRegistryHub.GetUnauthenticatedGlobalC2SMsgIds();
                        if (hubUnauthIds != null)
                        {
                            for (int i = 0; i < hubUnauthIds.Length; i++)
                            {
                                app.RegisterUnauthenticatedGlobalProtocol(hubUnauthIds[i]);
                            }
                        }

                        int[] unauthIds = newEntry.GetUnauthenticatedGlobalC2SMsgIds();
                        if (unauthIds != null)
                        {
                            for (int i = 0; i < unauthIds.Length; i++)
                            {
                                app.RegisterUnauthenticatedGlobalProtocol(unauthIds[i]);
                            }
                        }

                        newEntry.RegisterServer(app, deserialize, newScope);

                        // 热更程序集可能在 RegisterServer 或 ModuleInitializer 中补充了新的协议元数据与未鉴权白名单，立即刷新
                        if (GeneratedRegistryHub.TryGetMessageMetaMaps(out var updatedTypeToMeta, out _) && updatedTypeToMeta.Count > 0)
                        {
                            NetMessageMapper.Reload();
                        }

                        int[] postHubUnauthIds = GeneratedRegistryHub.GetUnauthenticatedGlobalC2SMsgIds();
                        if (postHubUnauthIds != null)
                        {
                            for (int i = 0; i < postHubUnauthIds.Length; i++)
                            {
                                app.RegisterUnauthenticatedGlobalProtocol(postHubUnauthIds[i]);
                            }
                        }

                        newEntry.OnHotReloaded(app, newScope.Generation, newScope);

                        NetLogger.LogInfo(
                            "StellarNetServerContext",
                            $"服务端热更新切换完成: Context:{Name}, Version:{newEntry.Version}, Gen:{newScope.Generation}");
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                });

                if (!done.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException($"HotSwapEntry 超时: Context:{Name}, Version:{newEntry.Version}");
                }
            }

            if (captured != null)
            {
                throw new InvalidOperationException($"HotSwapEntry 执行失败: {captured.Message}", captured);
            }
        }

        /// <summary>
        /// 热更新切换点：原子替换业务模块与房间组件绑定器（为 Phase 2 ALC 热更预留核心入口）。
        /// </summary>
        public void HotSwapBinders(
            Action<ServerApp, Func<byte[], int, int, Type, object>> newRegisterServerAction,
            Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>> newBindComponentAction,
            int[] newUnauthenticatedMsgIds = null)
        {
            ExecuteOnServerThread(app =>
            {
                if (newBindComponentAction != null)
                {
                    Func<byte[], int, int, Type, object> deserialize = Serializer.Deserialize;
                    ServerRoomFactory.ComponentBinder = (comp, dispatcher) =>
                        newBindComponentAction(comp, dispatcher, deserialize);
                }

                if (newUnauthenticatedMsgIds != null)
                {
                    for (int i = 0; i < newUnauthenticatedMsgIds.Length; i++)
                    {
                        app.RegisterUnauthenticatedGlobalProtocol(newUnauthenticatedMsgIds[i]);
                    }
                }

                newRegisterServerAction?.Invoke(app, Serializer.Deserialize);
                NetLogger.LogInfo("StellarNetServerContext", $"服务端业务绑定热切换完成, Context:{Name}");
            });
        }

        private ServerRuntimeHost EnsureServerRuntimeCreated()
        {
            lock (_lifecycleLock)
            {
                if (_runtimeHost != null)
                {
                    return _runtimeHost;
                }

                Func<byte[], int, int, Type, object> deserializeFunc = Serializer.Deserialize;
                var bindAction = _bindComponentAction ?? DefaultBindComponentAction;
                if (bindAction != null)
                {
                    ServerRoomFactory.ComponentBinder = (comp, dispatcher) =>
                        bindAction(comp, dispatcher, deserializeFunc);
                }

                App = new ServerApp(Transport, Serializer, Config);

                int[] unauthIds = _unauthenticatedMsgIds ?? GeneratedRegistryHub.GetUnauthenticatedGlobalC2SMsgIds();
                if (unauthIds != null)
                {
                    for (int i = 0; i < unauthIds.Length; i++)
                    {
                        App.RegisterUnauthenticatedGlobalProtocol(unauthIds[i]);
                    }
                }

                var registerAction = _registerServerAction ?? DefaultRegisterServerAction;
                registerAction?.Invoke(App, deserializeFunc);
                OnServerCreated?.Invoke(App);

                _runtimeHost = new ServerRuntimeHost(App, Transport);
                _runtimeHost.Start();
                NetLogger.LogInfo("StellarNetServerContext", $"服务端上下文启动完成, Context:{Name}, TickRate:{Config.TickRate}");
                return _runtimeHost;
            }
        }

        private void DisposeServerRuntime()
        {
            lock (_lifecycleLock)
            {
                ServerRuntimeHost host = _runtimeHost;
                ServerApp app = App;
                _runtimeHost = null;
                App = null;

                host?.Stop();
                app?.Dispose();
            }
        }

        private void SubscribeTransportEvents()
        {
            Transport.OnServerStartedEvent += HandleServerStarted;
            Transport.OnServerStoppedEvent += HandleServerStopped;
            Transport.OnServerClientConnectedEvent += HandleClientConnected;
            Transport.OnServerClientDisconnectedEvent += HandleClientDisconnected;
            Transport.OnServerReceivePacketEvent += HandleReceivePacket;
        }

        private void UnsubscribeTransportEvents()
        {
            Transport.OnServerStartedEvent -= HandleServerStarted;
            Transport.OnServerStoppedEvent -= HandleServerStopped;
            Transport.OnServerClientConnectedEvent -= HandleClientConnected;
            Transport.OnServerClientDisconnectedEvent -= HandleClientDisconnected;
            Transport.OnServerReceivePacketEvent -= HandleReceivePacket;
        }

        private void HandleServerStarted()
        {
            EnsureServerRuntimeCreated();
        }

        private void HandleServerStopped()
        {
            DisposeServerRuntime();
        }

        private void HandleClientConnected(int connectionId)
        {
            ServerRuntimeHost host = _runtimeHost;
            host?.ExecuteOrEnqueue(() => OnClientConnected?.Invoke(connectionId));
        }

        private void HandleClientDisconnected(int connectionId)
        {
            ServerRuntimeHost host = _runtimeHost;
            host?.ExecuteOrEnqueue(() =>
            {
                if (App == null) return;
                Session session = App.TryGetSessionByConnectionId(connectionId);
                if (session != null)
                {
                    App.UnbindConnection(session);
                    OnSessionStateChanged?.Invoke(session);
                }

                OnClientDisconnected?.Invoke(connectionId);
            });
        }

        private void HandleReceivePacket(int connectionId, Packet packet)
        {
            ServerRuntimeHost host = _runtimeHost;
            host?.ExecuteOrEnqueue(() => App?.OnReceivePacket(connectionId, packet));
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            UnsubscribeTransportEvents();
            Stop();

            if (_ownsTransport && Transport is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
