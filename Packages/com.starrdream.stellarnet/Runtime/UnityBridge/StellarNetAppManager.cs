using System;
using System.Collections;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Client.Core.Events;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEngine;

namespace StellarNet.Lite.Runtime
{
    /// <summary>
    /// StellarNet Lite 的统一运行时入口。
    /// 负责装配传输层、序列化器、客户端逻辑宿主和服务端逻辑宿主。
    /// </summary>
    [RequireComponent(typeof(INetworkTransport))]
    public class StellarNetAppManager : MonoBehaviour
    {
        private const int HeadlessMainLoopFrameRate = 30;
        private static StellarNetAppManager _persistentInstance;

        /// <summary>
        /// 当前运行时使用的消息序列化器。
        /// </summary>
        public INetSerializer Serializer { get; private set; }

        /// <summary>
        /// 当前挂载的物理传输层组件。
        /// </summary>
        public INetworkTransport Transport { get; private set; }

        private NetConfig _netConfig;
        private bool _isCoreInitialized;
        private bool _serverRuntimeRequested;
        private readonly object _serverLifecycleLock = new object();
        private ServerRuntimeHost _serverRuntime;
        private IRuntimeFeatureBridge[] _runtimeFeatureBridges = Array.Empty<IRuntimeFeatureBridge>();

        #region ================= 生命周期与初始化 =================

        public void Awake()
        {
            // 先安装统一调度器，确保后续 Transport / 无头控制台都能脱离 MonoBehaviour.Update。
            UnityPlayerLoopDispatcher.EnsureInstalled();
            OptimizeHeadlessMainLoop();

            if (_persistentInstance != null && _persistentInstance != this)
            {
                Destroy(gameObject);
                return;
            }

            _persistentInstance = this;
            DontDestroyOnLoad(gameObject);

            Transport = GetComponent<INetworkTransport>();
            if (Transport == null)
            {
                NetLogger.LogError("StellarNetAppManager", "初始化失败: 未找到实现 INetworkTransport 的物理层组件");
                return;
            }

            Serializer = new LiteNetSerializer();
            _netConfig = NetConfigLoader.LoadRuntimeConfigSync();
            Transport.ApplyConfig(_netConfig);

            NetMessageMapper.Initialize();

            Func<byte[], int, int, Type, object> deserializeFunc = Serializer.Deserialize;
            ServerRoomFactory.ComponentBinder = (comp, dispatcher) =>
                GeneratedRuntimeAccess.BindServerComponent(comp, dispatcher, deserializeFunc);
            ClientRoomFactory.ComponentBinder = (comp, dispatcher) =>
                GeneratedRuntimeAccess.BindClientComponent(comp, dispatcher, deserializeFunc);

            // 按双端统一能力清单 (server_profile.json) 装配运行时扩展桥：
            // Core 桥（登录鉴权/房间流/心跳监控）永远常驻；可选能力桥（ObjectSync/Replay）与服务端配置保持严格一致。
            ServerProfileConfig profile = ServerProfileConfig.LoadFromDirectory(
                System.IO.Path.Combine(Application.streamingAssetsPath, "NetConfig"));
            IRuntimeFeatureBridge[] allBridges = GeneratedRuntimeAccess.CreateRuntimeFeatureBridges();
            var activeBridges = new System.Collections.Generic.List<IRuntimeFeatureBridge>(allBridges.Length);
            for (int i = 0; i < allBridges.Length; i++)
            {
                IRuntimeFeatureBridge bridge = allBridges[i];
                if (bridge == null) continue;
                if (profile.IsRuntimeFeatureBridgeEnabled(bridge.GetType().Name))
                {
                    activeBridges.Add(bridge);
                }
            }
            _runtimeFeatureBridges = activeBridges.ToArray();
            NetLogger.LogInfo("StellarNetAppManager", $"双端能力清单已同步: {profile.BuildSummaryLine()}");
            NotifyRuntimeFeatureBridges(bridge => bridge.OnRuntimeAwake(this), "OnRuntimeAwake");

            _isCoreInitialized = true;

            Transport.OnServerStartedEvent += HandleServerStarted;
            Transport.OnServerStoppedEvent += HandleServerStopped;
            Transport.OnServerClientConnectedEvent += HandleServerClientConnected;
            Transport.OnServerClientDisconnectedEvent += HandleServerClientDisconnected;
            Transport.OnServerReceivePacketEvent += HandleServerReceivePacket;

            Transport.OnClientStartedEvent += HandleClientStarted;
            Transport.OnClientStoppedEvent += HandleClientStopped;
            Transport.OnClientConnectedEvent += HandleClientConnected;
            Transport.OnClientDisconnectedEvent += HandleClientDisconnected;
            Transport.OnClientReceivePacketEvent += HandleClientReceivePacket;
        }

        private static void OptimizeHeadlessMainLoop()
        {
            bool isHeadless = Application.isBatchMode ||
                              SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null;
            if (!isHeadless)
            {
                return;
            }

            // 服务端核心 Tick 已经运行在独立线程中，限制 Unity 主线程帧率只会降低宿主空转，
            // 不会改变协议同步、房间 Tick 计数或回放录制节奏。
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = HeadlessMainLoopFrameRate;
            NetLogger.LogInfo("StellarNetAppManager", $"检测到无头模式，已限制 Unity 主线程帧率为 {HeadlessMainLoopFrameRate} FPS");
        }

        private void OnDestroy()
        {
            if (_persistentInstance == this)
            {
                _persistentInstance = null;
            }

            DisposeServerRuntime();

            if (Transport != null)
            {
                Transport.OnServerStartedEvent -= HandleServerStarted;
                Transport.OnServerStoppedEvent -= HandleServerStopped;
                Transport.OnServerClientConnectedEvent -= HandleServerClientConnected;
                Transport.OnServerClientDisconnectedEvent -= HandleServerClientDisconnected;
                Transport.OnServerReceivePacketEvent -= HandleServerReceivePacket;

                Transport.OnClientStartedEvent -= HandleClientStarted;
                Transport.OnClientStoppedEvent -= HandleClientStopped;
                Transport.OnClientConnectedEvent -= HandleClientConnected;
                Transport.OnClientDisconnectedEvent -= HandleClientDisconnected;
                Transport.OnClientReceivePacketEvent -= HandleClientReceivePacket;
            }
        }

        public void ApplyConfig(NetConfig config)
        {
            if (config == null)
            {
                NetLogger.LogError("StellarNetAppManager", "应用配置失败: 传入 config 为空");
                return;
            }

            _netConfig = config;
            Transport?.ApplyConfig(_netConfig);
        }

        public bool TryNotifyServerSessionKick(Session session, string reason)
        {
            if (ServerApp == null || session == null)
            {
                return false;
            }

            bool handled = false;
            NotifyRuntimeFeatureBridges(bridge =>
            {
                if (bridge.TryNotifyServerSessionKick(this, ServerApp, session, reason))
                {
                    handled = true;
                }
            }, "TryNotifyServerSessionKick");
            return handled;
        }

        public void NotifyServerSessionStateChanged(Session session)
        {
            if (ServerApp == null || session == null)
            {
                return;
            }

            NotifyRuntimeFeatureBridges(
                bridge => bridge.OnServerSessionStateChanged(this, ServerApp, session),
                "OnServerSessionStateChanged");
        }

        private void NotifyRuntimeFeatureBridges(Action<IRuntimeFeatureBridge> callback, string stage)
        {
            if (callback == null || _runtimeFeatureBridges == null || _runtimeFeatureBridges.Length == 0)
            {
                return;
            }

            for (int i = 0; i < _runtimeFeatureBridges.Length; i++)
            {
                IRuntimeFeatureBridge bridge = _runtimeFeatureBridges[i];
                if (bridge == null)
                {
                    continue;
                }

                try
                {
                    callback(bridge);
                }
                catch (Exception ex)
                {
                    NetLogger.LogError(
                        "StellarNetAppManager",
                        $"运行时扩展桥执行失败: Stage:{stage}, Bridge:{bridge.GetType().FullName}, Error:{ex.GetType().Name}, {ex.Message}");
                }
            }
        }

        #endregion

        #region ================= 物理层快捷代理 =================

        public void StartClient() => Transport?.StartClient();
        public void StopClient() => Transport?.StopClient();
        public void StartServer()
        {
            _serverRuntimeRequested = true;
            Transport?.StartServer();
        }

        public void StopServer()
        {
            _serverRuntimeRequested = false;
            Transport?.StopServer();
            DisposeServerRuntime();
        }

        public void StartHost()
        {
            _serverRuntimeRequested = true;
            Transport?.StartHost();
        }

        #endregion

        #region ================= 服务端逻辑宿主 =================

        /// <summary>
        /// 当前服务端逻辑宿主。
        /// </summary>
        public ServerApp ServerApp { get; private set; }
        public ServerRuntimeHost ServerRuntime => _serverRuntime;

        public static event Action OnServerStartedEvent;
        public static event Action OnServerStoppedEvent;

        /// <summary>
        /// 服务端物理连接建立事件。
        /// 警告：此事件仅代表底层 Socket/Transport 连通，此时客户端尚未鉴权，无 Session 绑定。
        /// 业务层玩法逻辑严禁监听此事件！请监听业务层的玩家登录协议事件。
        /// </summary>
        public static event Action<int> OnServerClientConnectedEvent;

        /// <summary>
        /// 服务端物理连接断开事件。
        /// 保证与 Connected 事件严格成对触发，用于底层连接池或大盘监控。
        /// </summary>
        public static event Action<int> OnServerClientDisconnectedEvent;

        private ServerRuntimeHost EnsureServerRuntimeCreated()
        {
            lock (_serverLifecycleLock)
            {
                if (_serverRuntime != null)
                {
                    return _serverRuntime;
                }

                if (!_serverRuntimeRequested)
                {
                    return null;
                }

                if (!_isCoreInitialized || _netConfig == null || Transport == null)
                {
                    NetLogger.LogError("StellarNetAppManager", "服务端运行宿主创建失败: 核心初始化未完成或配置为空");
                    return null;
                }

                ServerApp = new ServerApp(Transport, Serializer, _netConfig);
                RegisterUnauthenticatedProtocols(ServerApp);
                Func<byte[], int, int, Type, object> deserializeFunc = Serializer.Deserialize;
                GeneratedRuntimeAccess.RegisterServer(ServerApp, deserializeFunc);
                NotifyRuntimeFeatureBridges(
                    bridge => bridge.OnServerAppCreated(this, ServerApp),
                    "OnServerAppCreated");

                _serverRuntime = new ServerRuntimeHost(ServerApp, Transport);
                _serverRuntime.Start();

                NetLogger.LogInfo("StellarNetAppManager", $"服务端逻辑内核装配完毕。TickRate:{_netConfig.TickRate}");
                return _serverRuntime;
            }
        }

        private void DisposeServerRuntime()
        {
            lock (_serverLifecycleLock)
            {
                ServerRuntimeHost runtime = _serverRuntime;
                ServerApp serverApp = ServerApp;

                _serverRuntime = null;
                ServerApp = null;

                runtime?.Stop();
                serverApp?.Dispose();
                ServerRoomFactory.Clear();
            }
        }

        private void HandleServerStarted()
        {
            _serverRuntimeRequested = true;
            EnsureServerRuntimeCreated();
            OnServerStartedEvent?.Invoke();
        }

        private static void RegisterUnauthenticatedProtocols(ServerApp serverApp)
        {
            if (serverApp == null) return;

            int[] msgIds = GeneratedRuntimeAccess.GetUnauthenticatedGlobalC2SMsgIds();
            if (msgIds == null || msgIds.Length == 0)
            {
                NetLogger.LogWarning("StellarNetAppManager", "未鉴权协议表为空，当前不会放行任何登录前全局协议");
                return;
            }

            for (int i = 0; i < msgIds.Length; i++)
            {
                serverApp.RegisterUnauthenticatedGlobalProtocol(msgIds[i]);
            }
        }

        private void HandleServerStopped()
        {
            _serverRuntimeRequested = false;
            OnServerStoppedEvent?.Invoke();
            NetLogger.LogInfo("StellarNetAppManager", "服务端逻辑内核已停止运行");
            DisposeServerRuntime();
        }

        private void HandleServerClientConnected(int connectionId)
        {
            ServerRuntimeHost runtime = EnsureServerRuntimeCreated();
            runtime?.ExecuteOrEnqueue(() =>
            {
                OnServerClientConnectedEvent?.Invoke(connectionId);
                NetLogger.LogInfo("StellarNetAppManager", "物理连接建立，等待业务层鉴权", "-", "-", $"ConnId:{connectionId}");
            });
        }

        private void HandleServerClientDisconnected(int connectionId)
        {
            ServerRuntimeHost runtime = EnsureServerRuntimeCreated();
            runtime?.ExecuteOrEnqueue(() =>
            {
                if (ServerApp == null)
                {
                    return;
                }

                Session session = ServerApp.TryGetSessionByConnectionId(connectionId);
                if (session != null)
                {
                    NetLogger.LogInfo("StellarNetAppManager", "物理连接断开，触发会话离线", "-", session.SessionId, $"ConnId:{connectionId}");
                    ServerApp.UnbindConnection(session);
                    NotifyServerSessionStateChanged(session);
                }

                OnServerClientDisconnectedEvent?.Invoke(connectionId);
            });
        }

        private void HandleServerReceivePacket(int connectionId, Packet packet)
        {
            ServerRuntimeHost runtime = EnsureServerRuntimeCreated();
            runtime?.ExecuteOrEnqueue(() => { ServerApp?.OnReceivePacket(connectionId, packet); });
        }

        #endregion

        #region ================= 客户端逻辑宿主 =================

        /// <summary>
        /// 当前客户端逻辑宿主。
        /// </summary>
        public ClientApp ClientApp { get; private set; }

        private Coroutine _reconnectCoroutine;

        public static event Action OnClientStartedEvent;
        public static event Action OnClientStoppedEvent;
        public static event Action OnClientConnectedEvent;
        public static event Action OnClientDisconnectedEvent;

        private void HandleClientStarted()
        {
            if (!_isCoreInitialized)
            {
                NetLogger.LogError("StellarNetAppManager", "客户端启动失败: 核心初始化未完成");
                return;
            }

            if (ClientApp == null)
            {
                ClientApp = new ClientApp(Transport, Serializer);

                NetClient.Initialize(ClientApp);
                Func<byte[], int, int, Type, object> deserializeFunc = Serializer.Deserialize;
                GeneratedRuntimeAccess.RegisterClient(ClientApp, deserializeFunc);
                NotifyRuntimeFeatureBridges(
                    bridge => bridge.OnClientAppCreated(this, ClientApp),
                    "OnClientAppCreated");
            }

            NetLogger.LogInfo("StellarNetAppManager", "客户端逻辑内核装配完毕，准备就绪。");
            OnClientStartedEvent?.Invoke();
        }

        private void HandleClientStopped()
        {
            OnClientStoppedEvent?.Invoke();
            NetLogger.LogInfo("StellarNetAppManager", "客户端逻辑内核已停止运行");

            if (_reconnectCoroutine != null)
            {
                StopCoroutine(_reconnectCoroutine);
                _reconnectCoroutine = null;
            }

            if (ClientApp != null)
            {
                NotifyRuntimeFeatureBridges(
                    bridge => bridge.OnClientStopped(this, ClientApp),
                    "OnClientStopped");
                ClientApp.Dispose();
                ClientApp = null;
                NetClient.Initialize(null);
            }

            ClientRoomFactory.Clear();
        }

        private void HandleClientConnected()
        {
            NetLogger.LogInfo("StellarNetAppManager", "成功连接到服务端");
            if (_reconnectCoroutine != null)
            {
                StopCoroutine(_reconnectCoroutine);
                _reconnectCoroutine = null;
            }

            if (ClientApp != null && ClientApp.Session.IsReconnecting)
            {
                NetLogger.LogInfo("StellarNetAppManager", "物理连接恢复，准备交由扩展桥处理业务重连链");
            }

            NotifyRuntimeFeatureBridges(
                bridge => bridge.OnClientConnected(this, ClientApp),
                "OnClientConnected");
            OnClientConnectedEvent?.Invoke();
        }

        private void HandleClientDisconnected()
        {
            if (ClientApp != null)
            {
                if (ClientApp.State == ClientAppState.OnlineRoom)
                {
                    NetLogger.LogWarning("StellarNetAppManager", "物理连接意外断开，进入软挂起与自动重试链");
                    ClientApp.SuspendConnection();
                    if (_reconnectCoroutine != null)
                    {
                        StopCoroutine(_reconnectCoroutine);
                    }

                    _reconnectCoroutine = StartCoroutine(ReconnectionRoutine());
                }
                else if (ClientApp.State == ClientAppState.ConnectionSuspended)
                {
                    NetLogger.LogInfo("StellarNetAppManager", "重试连接失败，等待下一轮自动重试");
                }
                else
                {
                    NetLogger.LogInfo("StellarNetAppManager", "非在线房间态断开，执行常规硬清理");
                    ClientApp.AbortConnection();
                }
            }

            NotifyRuntimeFeatureBridges(
                bridge => bridge.OnClientDisconnected(this, ClientApp),
                "OnClientDisconnected");
            OnClientDisconnectedEvent?.Invoke();
        }

        private void HandleClientReceivePacket(Packet packet)
        {
            NotifyRuntimeFeatureBridges(
                bridge => bridge.OnClientPacketReceived(this, ClientApp, packet),
                "OnClientPacketReceived");
            ClientApp?.OnReceivePacket(packet);
        }

        private IEnumerator ReconnectionRoutine()
        {
            if (ClientApp == null || Transport == null)
            {
                NetLogger.LogError("StellarNetAppManager", "重连协程启动失败: 核心组件为空");
                yield break;
            }

            ClientApp.Session.IsReconnecting = true;
            DateTime startTime = ClientApp.Session.LastDisconnectRealtime;
            float timeoutSeconds = 15f;
            float retryInterval = 2f;
            float lastRetryTime = -999f;

            while (true)
            {
                float elapsed = (float)(DateTime.UtcNow - startTime).TotalSeconds;
                float remaining = timeoutSeconds - elapsed;

                if (remaining <= 0f)
                {
                    NetLogger.LogError("StellarNetAppManager", "15 秒自动重试超时，抛出交互事件等待玩家决策");
                    ClientApp.Session.IsReconnecting = false;
                    GlobalTypeNetEvent.Broadcast(new Local_ReconnectTimeout());
                    _reconnectCoroutine = null;
                    yield break;
                }

                GlobalTypeNetEvent.Broadcast(new Local_ConnectionSuspended { RemainingSeconds = remaining });

                if (Time.realtimeSinceStartup - lastRetryTime >= retryInterval)
                {
                    NetLogger.LogInfo("StellarNetAppManager", $"发起物理重连尝试，剩余时间:{remaining:F1}s");
                    lastRetryTime = Time.realtimeSinceStartup;
                    Transport.StartClient();
                }

                yield return null;
            }
        }

        public void RestartReconnectionRoutine()
        {
            if (ClientApp == null)
            {
                NetLogger.LogError("StellarNetAppManager", "重启重连协程失败: ClientApp 为空");
                return;
            }

            if (ClientApp.State != ClientAppState.ConnectionSuspended)
            {
                NetLogger.LogWarning("StellarNetAppManager", $"重启重连协程失败: 当前状态非法, State:{ClientApp.State}");
                return;
            }

            ClientApp.Session.LastDisconnectRealtime = DateTime.UtcNow;
            if (_reconnectCoroutine != null)
            {
                StopCoroutine(_reconnectCoroutine);
            }

            _reconnectCoroutine = StartCoroutine(ReconnectionRoutine());
        }

        #endregion
    }
}
