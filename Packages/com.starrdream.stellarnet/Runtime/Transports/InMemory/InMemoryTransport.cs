using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Transports.InMemory
{
    /// <summary>
    /// 进程内弱网模拟参数（延迟、抖动、丢包率）。
    /// </summary>
    public sealed class InMemoryNetworkProfile
    {
        /// <summary>
        /// 单向基础延迟（毫秒）。
        /// </summary>
        public int OneWayLatencyMs;

        /// <summary>
        /// 单向随机抖动幅度（毫秒）。
        /// </summary>
        public int JitterMs;

        /// <summary>
        /// 丢包率（0.0 ~ 1.0）。
        /// </summary>
        public float PacketLossRate;
    }

    /// <summary>
    /// 进程内虚拟网络交换机。
    /// 支持在同一个 Unity Editor 或 .NET 测试进程中同时连接 1 个服务端与 N 个客户端，
    /// 零 Socket 端口占用，且支持延迟/抖动/丢包模拟。
    /// </summary>
    public sealed class InMemoryNetworkSwitch : IDisposable
    {
        private sealed class PendingDelivery
        {
            public long DeliverAtTimestamp;
            public Action DeliverAction;
        }

        private readonly object _syncRoot = new object();
        private readonly Dictionary<int, InMemoryClientTransport> _clients = new Dictionary<int, InMemoryClientTransport>();
        private readonly ConcurrentQueue<PendingDelivery> _delayedDeliveries = new ConcurrentQueue<PendingDelivery>();
        private readonly List<PendingDelivery> _deferredList = new List<PendingDelivery>();
        private readonly Random _random = new Random();

        private InMemoryServerTransport _server;
        private int _nextConnectionId;
        private bool _isDisposed;

        /// <summary>
        /// 当前交换机的弱网模拟配置。
        /// </summary>
        public InMemoryNetworkProfile Profile { get; } = new InMemoryNetworkProfile();

        /// <summary>
        /// 创建并绑定到当前交换机的服务端传输层。
        /// </summary>
        public InMemoryServerTransport CreateServerTransport()
        {
            lock (_syncRoot)
            {
                _server = new InMemoryServerTransport(this);
                return _server;
            }
        }

        /// <summary>
        /// 创建一个新的虚拟客户端传输层端点，可重复调用模拟 N 个客户端。
        /// </summary>
        public InMemoryClientTransport CreateClientTransport()
        {
            return new InMemoryClientTransport(this);
        }

        /// <summary>
        /// 推进所有延迟队列中的待投递网络包。
        /// 由 ServerTransportPump 或测试循环周期性调用。
        /// </summary>
        public void Pump()
        {
            if (_isDisposed)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            while (_delayedDeliveries.TryDequeue(out PendingDelivery item))
            {
                if (item.DeliverAtTimestamp <= now)
                {
                    item.DeliverAction?.Invoke();
                }
                else
                {
                    _deferredList.Add(item);
                }
            }

            if (_deferredList.Count > 0)
            {
                for (int i = _deferredList.Count - 1; i >= 0; i--)
                {
                    PendingDelivery item = _deferredList[i];
                    if (item.DeliverAtTimestamp <= now)
                    {
                        _deferredList.RemoveAt(i);
                        item.DeliverAction?.Invoke();
                    }
                }
            }
        }

        internal bool TryConnectClient(InMemoryClientTransport client, out int connectionId)
        {
            lock (_syncRoot)
            {
                if (_isDisposed || _server == null || !_server.IsRunning)
                {
                    connectionId = -1;
                    return false;
                }

                connectionId = Interlocked.Increment(ref _nextConnectionId);
                _clients[connectionId] = client;
            }

            int assignedId = connectionId;
            InMemoryServerTransport server = _server;
            ScheduleDelivery(() =>
            {
                server?.NotifyClientConnected(assignedId);
                client.NotifyConnected();
            }, allowDrop: false);

            return true;
        }

        internal void DisconnectFromClient(int connectionId)
        {
            InMemoryServerTransport server;
            lock (_syncRoot)
            {
                _clients.Remove(connectionId);
                server = _server;
            }

            ScheduleDelivery(() => server?.NotifyClientDisconnected(connectionId), allowDrop: false);
        }

        internal void DisconnectFromServer(int connectionId)
        {
            InMemoryClientTransport client;
            lock (_syncRoot)
            {
                _clients.TryGetValue(connectionId, out client);
                _clients.Remove(connectionId);
            }

            InMemoryServerTransport server = _server;
            ScheduleDelivery(() =>
            {
                server?.NotifyClientDisconnected(connectionId);
                client?.NotifyDisconnectedByServer();
            }, allowDrop: false);
        }

        internal void DisconnectAllClientsOnServerStop()
        {
            List<InMemoryClientTransport> snapshot;
            lock (_syncRoot)
            {
                snapshot = new List<InMemoryClientTransport>(_clients.Values);
                _clients.Clear();
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i]?.NotifyDisconnectedByServer();
            }
        }

        internal void RouteClientToServer(int connectionId, Packet packet)
        {
            InMemoryServerTransport server = _server;
            if (server == null || !server.IsRunning)
            {
                return;
            }

            Packet cloned = ClonePacket(packet);
            ScheduleDelivery(() => server.NotifyReceivePacket(connectionId, cloned), allowDrop: true);
        }

        internal void RouteServerToClient(int connectionId, Packet packet)
        {
            InMemoryClientTransport client;
            lock (_syncRoot)
            {
                if (!_clients.TryGetValue(connectionId, out client))
                {
                    return;
                }
            }

            Packet cloned = ClonePacket(packet);
            ScheduleDelivery(() => client.NotifyReceivePacket(cloned), allowDrop: true);
        }

        internal float GetEstimatedRttMs()
        {
            return Math.Max(0, Profile.OneWayLatencyMs) * 2f;
        }

        private void ScheduleDelivery(Action action, bool allowDrop)
        {
            if (_isDisposed || action == null)
            {
                return;
            }

            if (allowDrop && Profile.PacketLossRate > 0f)
            {
                double roll;
                lock (_random)
                {
                    roll = _random.NextDouble();
                }

                if (roll < Profile.PacketLossRate)
                {
                    return;
                }
            }

            int delayMs = Math.Max(0, Profile.OneWayLatencyMs);
            if (Profile.JitterMs > 0)
            {
                int jitter;
                lock (_random)
                {
                    jitter = _random.Next(-Profile.JitterMs, Profile.JitterMs + 1);
                }

                delayMs = Math.Max(0, delayMs + jitter);
            }

            if (delayMs <= 0)
            {
                action();
                return;
            }

            long ticks = (long)(delayMs * (Stopwatch.Frequency / 1000.0));
            _delayedDeliveries.Enqueue(new PendingDelivery
            {
                DeliverAtTimestamp = Stopwatch.GetTimestamp() + ticks,
                DeliverAction = action
            });
        }

        private static Packet ClonePacket(Packet source)
        {
            byte[] payloadCopy = null;
            if (source.Payload != null && source.PayloadLength > 0)
            {
                payloadCopy = new byte[source.PayloadLength];
                Buffer.BlockCopy(source.Payload, source.PayloadOffset, payloadCopy, 0, source.PayloadLength);
            }

            return new Packet(
                source.Seq,
                source.MsgId,
                source.Scope,
                source.RoomId,
                payloadCopy ?? Array.Empty<byte>(),
                0,
                payloadCopy?.Length ?? 0);
        }

        public void Dispose()
        {
            _isDisposed = true;
            DisconnectAllClientsOnServerStop();
        }
    }

    /// <summary>
    /// 进程内服务端传输层端点。
    /// </summary>
    public sealed class InMemoryServerTransport : INetworkTransport, IServerTransportPump
    {
        private readonly InMemoryNetworkSwitch _networkSwitch;
        public bool IsRunning { get; private set; }

        public InMemoryServerTransport(InMemoryNetworkSwitch networkSwitch)
        {
            _networkSwitch = networkSwitch ?? throw new ArgumentNullException(nameof(networkSwitch));
        }

        public event Action OnServerStartedEvent;
        public event Action OnServerStoppedEvent;
        public event Action<int> OnServerClientConnectedEvent;
        public event Action<int> OnServerClientDisconnectedEvent;
        public event Action<int, Packet> OnServerReceivePacketEvent;

        public event Action OnClientStartedEvent { add { } remove { } }
        public event Action OnClientStoppedEvent { add { } remove { } }
        public event Action OnClientConnectedEvent { add { } remove { } }
        public event Action OnClientDisconnectedEvent { add { } remove { } }
        public event Action<Packet> OnClientReceivePacketEvent { add { } remove { } }

        public void StartServer()
        {
            if (IsRunning) return;
            IsRunning = true;
            OnServerStartedEvent?.Invoke();
        }

        public void StopServer()
        {
            if (!IsRunning) return;
            IsRunning = false;
            _networkSwitch.DisconnectAllClientsOnServerStop();
            OnServerStoppedEvent?.Invoke();
        }

        public void SendToClient(int connectionId, Packet packet)
        {
            if (!IsRunning) return;
            _networkSwitch.RouteServerToClient(connectionId, packet);
        }

        public void DisconnectClient(int connectionId)
        {
            if (!IsRunning) return;
            _networkSwitch.DisconnectFromServer(connectionId);
        }

        public void PumpServer() => _networkSwitch.Pump();

        public void SendToServer(Packet packet) { }
        public void StartClient() { }
        public void StartHost() => StartServer();
        public void StopClient() { }
        public float GetRTT() => _networkSwitch.GetEstimatedRttMs();
        public void ApplyConfig(NetConfig config) { }

        internal void NotifyClientConnected(int connectionId) => OnServerClientConnectedEvent?.Invoke(connectionId);
        internal void NotifyClientDisconnected(int connectionId) => OnServerClientDisconnectedEvent?.Invoke(connectionId);
        internal void NotifyReceivePacket(int connectionId, Packet packet) => OnServerReceivePacketEvent?.Invoke(connectionId, packet);
    }

    /// <summary>
    /// 进程内客户端传输层端点（可实例化 N 个连入同一个 InMemoryNetworkSwitch）。
    /// </summary>
    public sealed class InMemoryClientTransport : INetworkTransport
    {
        private readonly InMemoryNetworkSwitch _networkSwitch;
        private int _connectionId = -1;
        private bool _isActive;
        private bool _isConnected;

        public int ConnectionId => _connectionId;
        public bool IsConnected => _isConnected;

        public InMemoryClientTransport(InMemoryNetworkSwitch networkSwitch)
        {
            _networkSwitch = networkSwitch ?? throw new ArgumentNullException(nameof(networkSwitch));
        }

        public event Action OnServerStartedEvent { add { } remove { } }
        public event Action OnServerStoppedEvent { add { } remove { } }
        public event Action<int> OnServerClientConnectedEvent { add { } remove { } }
        public event Action<int> OnServerClientDisconnectedEvent { add { } remove { } }
        public event Action<int, Packet> OnServerReceivePacketEvent { add { } remove { } }

        public event Action OnClientStartedEvent;
        public event Action OnClientStoppedEvent;
        public event Action OnClientConnectedEvent;
        public event Action OnClientDisconnectedEvent;
        public event Action<Packet> OnClientReceivePacketEvent;

        public void StartClient()
        {
            if (_isActive) return;
            _isActive = true;
            OnClientStartedEvent?.Invoke();

            if (!_networkSwitch.TryConnectClient(this, out _connectionId))
            {
                _isActive = false;
                MainThreadDispatcher.ExecuteOrPost(() => OnClientDisconnectedEvent?.Invoke());
            }
        }

        public void StopClient()
        {
            if (!_isActive && !_isConnected) return;

            int oldConnId = _connectionId;
            bool wasConnected = _isConnected;
            _isActive = false;
            _isConnected = false;
            _connectionId = -1;

            if (oldConnId > 0)
            {
                _networkSwitch.DisconnectFromClient(oldConnId);
            }

            if (wasConnected)
            {
                MainThreadDispatcher.ExecuteOrPost(() => OnClientDisconnectedEvent?.Invoke());
            }

            OnClientStoppedEvent?.Invoke();
        }

        public void SendToServer(Packet packet)
        {
            if (!_isConnected || _connectionId <= 0) return;
            _networkSwitch.RouteClientToServer(_connectionId, packet);
        }

        public void SendToClient(int connectionId, Packet packet) { }
        public void DisconnectClient(int connectionId) { }
        public void StartServer() { }
        public void StartHost() => StartClient();
        public void StopServer() { }
        public float GetRTT() => _networkSwitch.GetEstimatedRttMs();
        public void ApplyConfig(NetConfig config) { }

        internal void NotifyConnected()
        {
            if (!_isActive) return;
            _isConnected = true;
            MainThreadDispatcher.ExecuteOrPost(() => OnClientConnectedEvent?.Invoke());
        }

        internal void NotifyDisconnectedByServer()
        {
            bool wasConnected = _isConnected;
            _isActive = false;
            _isConnected = false;
            _connectionId = -1;
            if (wasConnected)
            {
                MainThreadDispatcher.ExecuteOrPost(() => OnClientDisconnectedEvent?.Invoke());
            }
        }

        internal void NotifyReceivePacket(Packet packet)
        {
            if (!_isConnected) return;
            MainThreadDispatcher.ExecuteOrPost(() => OnClientReceivePacketEvent?.Invoke(packet));
        }
    }
}
