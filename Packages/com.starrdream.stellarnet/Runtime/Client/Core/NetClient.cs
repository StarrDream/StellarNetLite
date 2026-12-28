using System;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Client.Core
{
    /// <summary>
    /// 客户端网络门面。
    /// 保留单客户端便捷静态 API，同时通过线程局部 Scope 支持同进程多客户端上下文切换。
    /// </summary>
    public static class NetClient
    {
        private static ClientApp _defaultApp;

        [ThreadStatic]
        private static ClientApp _scopedApp;

        /// <summary>
        /// 当前上下文激活的客户端主状态机（优先返回线程作用域内的 ClientApp）。
        /// </summary>
        public static ClientApp App => _scopedApp ?? _defaultApp;

        /// <summary>
        /// 当前客户端会话。
        /// </summary>
        public static ClientSession Session => App?.Session;

        /// <summary>
        /// 当前客户端状态。
        /// </summary>
        public static ClientAppState State => App?.State ?? ClientAppState.InLobby;

        /// <summary>
        /// 当前客户端房间。
        /// </summary>
        public static ClientRoom CurrentRoom => App?.CurrentRoom;

        /// <summary>
        /// 绑定默认客户端主状态机（兼容单客户端用法）。
        /// </summary>
        public static void Initialize(ClientApp app)
        {
            _defaultApp = app;
        }

        /// <summary>
        /// 在当前调用栈作用域内临时将 NetClient 绑定到指定的 ClientApp 实例。
        /// 用于 Editor 同进程多客户端联调与单元测试。
        /// </summary>
        public static IDisposable UseScope(ClientApp app)
        {
            ClientApp previous = _scopedApp;
            _scopedApp = app;
            return new ScopeRestore(previous);
        }

        /// <summary>
        /// 发送一条协议消息。
        /// </summary>
        public static void Send<T>(T msg) where T : class
        {
            ClientApp app = App;
            if (app == null)
            {
                NetLogger.LogError("NetClient", "发送失败: ClientApp 未初始化");
                return;
            }

            app.SendMessage(msg);
        }

        private sealed class ScopeRestore : IDisposable
        {
            private readonly ClientApp _previous;
            private bool _disposed;

            public ScopeRestore(ClientApp previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _scopedApp = _previous;
            }
        }
    }
}
