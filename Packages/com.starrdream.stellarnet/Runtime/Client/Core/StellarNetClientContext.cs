using System;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Client.Core
{
    /// <summary>
    /// 纯 C# 多实例客户端运行上下文（零 UnityEngine 依赖）。
    /// 支持在同一进程内同时实例化 N 个完全独立的客户端连接到同一个服务端，
    /// 用于 Unity Editor Multi-Play 联调及纯 .NET 8 自动化测试。
    /// </summary>
    public sealed class StellarNetClientContext : IDisposable
    {
        private readonly Action<ClientApp, Func<byte[], int, int, Type, object>> _registerClientAction;
        private readonly Action<ClientRoomComponent, ClientRoomDispatcher, Func<byte[], int, int, Type, object>> _bindComponentAction;
        private readonly bool _ownsTransport;
        private bool _isDisposed;

        /// <summary>
        /// 客户端实例标识（例如 Client_1、Bot_01）。
        /// </summary>
        public string ClientId { get; }

        public INetworkTransport Transport { get; }
        public INetSerializer Serializer { get; }
        public ClientApp App { get; private set; }
        public bool IsConnected { get; private set; }

        public event Action<StellarNetClientContext> OnConnected;
        public event Action<StellarNetClientContext> OnDisconnected;
        public event Action<StellarNetClientContext, Packet> OnPacketReceived;

        public StellarNetClientContext(
            INetworkTransport transport,
            INetSerializer serializer = null,
            Action<ClientApp, Func<byte[], int, int, Type, object>> registerClientAction = null,
            Action<ClientRoomComponent, ClientRoomDispatcher, Func<byte[], int, int, Type, object>> bindComponentAction = null,
            string clientId = "Client",
            bool ownsTransport = false)
        {
            Transport = transport ?? throw new ArgumentNullException(nameof(transport));
            Serializer = serializer ?? new LiteNetSerializer();
            _registerClientAction = registerClientAction;
            _bindComponentAction = bindComponentAction;
            ClientId = string.IsNullOrEmpty(clientId) ? "Client" : clientId;
            _ownsTransport = ownsTransport;

            SubscribeTransportEvents();
        }

        /// <summary>
        /// 启动客户端并连接到服务端。
        /// </summary>
        public void Start(NetConfig config = null)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(StellarNetClientContext));
            }

            NetMessageMapper.Initialize();

            if (config != null)
            {
                Transport.ApplyConfig(config);
            }

            if (App == null)
            {
                Func<byte[], int, int, Type, object> deserializeFunc = Serializer.Deserialize;
                if (_bindComponentAction != null)
                {
                    ClientRoomFactory.ComponentBinder = (comp, dispatcher) =>
                        _bindComponentAction(comp, dispatcher, deserializeFunc);
                }

                App = new ClientApp(Transport, Serializer);
                using (NetClient.UseScope(App))
                {
                    _registerClientAction?.Invoke(App, deserializeFunc);
                }
            }

            Transport.StartClient();
        }

        /// <summary>
        /// 停止客户端连接并释放状态机。
        /// </summary>
        public void Stop()
        {
            IsConnected = false;
            Transport.StopClient();
            if (App != null)
            {
                App.Dispose();
                App = null;
            }
        }

        /// <summary>
        /// 使用当前客户端上下文发送协议消息。
        /// </summary>
        public void Send<T>(T msg) where T : class
        {
            if (App == null)
            {
                NetLogger.LogError("StellarNetClientContext", $"发送失败: ClientApp 未启动, ClientId:{ClientId}");
                return;
            }

            App.SendMessage(msg);
        }

        private void SubscribeTransportEvents()
        {
            Transport.OnClientConnectedEvent += HandleConnected;
            Transport.OnClientDisconnectedEvent += HandleDisconnected;
            Transport.OnClientReceivePacketEvent += HandleReceivePacket;
        }

        private void UnsubscribeTransportEvents()
        {
            Transport.OnClientConnectedEvent -= HandleConnected;
            Transport.OnClientDisconnectedEvent -= HandleDisconnected;
            Transport.OnClientReceivePacketEvent -= HandleReceivePacket;
        }

        private void HandleConnected()
        {
            IsConnected = true;
            using (NetClient.UseScope(App))
            {
                OnConnected?.Invoke(this);
            }
        }

        private void HandleDisconnected()
        {
            IsConnected = false;
            using (NetClient.UseScope(App))
            {
                OnDisconnected?.Invoke(this);
            }
        }

        private void HandleReceivePacket(Packet packet)
        {
            if (App == null) return;
            using (NetClient.UseScope(App))
            {
                OnPacketReceived?.Invoke(this, packet);
                App.OnReceivePacket(packet);
            }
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
