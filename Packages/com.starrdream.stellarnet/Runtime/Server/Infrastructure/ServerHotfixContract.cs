using System;
using System.Collections.Generic;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Server.Infrastructure
{
    /// <summary>
    /// 热更新作用域资源托管器。
    /// Hotfix 程序集内创建的回调、定时任务或外部订阅统一挂入此作用域，
    /// 热切换卸载旧 AssemblyLoadContext 前自动集中释放，防止旧 ALC 无法被 GC 回收。
    /// </summary>
    public sealed class HotfixScope : IDisposable
    {
        private readonly object _lock = new object();
        private readonly List<IDisposable> _disposables = new List<IDisposable>();
        private readonly List<Action> _cleanupActions = new List<Action>();
        private bool _disposed;

        /// <summary>
        /// 当前热更逻辑版本号。
        /// </summary>
        public int Generation { get; }

        /// <summary>
        /// 当前热更程序集名称。
        /// </summary>
        public string AssemblyName { get; }

        public HotfixScope(int generation, string assemblyName)
        {
            Generation = generation;
            AssemblyName = assemblyName ?? string.Empty;
        }

        public void Track(IDisposable disposable)
        {
            if (disposable == null) return;
            lock (_lock)
            {
                if (_disposed)
                {
                    disposable.Dispose();
                    return;
                }

                _disposables.Add(disposable);
            }
        }

        public void OnDispose(Action cleanup)
        {
            if (cleanup == null) return;
            lock (_lock)
            {
                if (_disposed)
                {
                    cleanup();
                    return;
                }

                _cleanupActions.Add(cleanup);
            }
        }

        public void Dispose()
        {
            List<IDisposable> disposablesSnapshot;
            List<Action> actionsSnapshot;

            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                disposablesSnapshot = new List<IDisposable>(_disposables);
                actionsSnapshot = new List<Action>(_cleanupActions);
                _disposables.Clear();
                _cleanupActions.Clear();
            }

            for (int i = actionsSnapshot.Count - 1; i >= 0; i--)
            {
                try
                {
                    actionsSnapshot[i]?.Invoke();
                }
                catch (Exception ex)
                {
                    NetLogger.LogError("HotfixScope", $"释放热更清理回调失败: Gen:{Generation}, Error:{ex.Message}");
                }
            }

            for (int i = disposablesSnapshot.Count - 1; i >= 0; i--)
            {
                try
                {
                    disposablesSnapshot[i]?.Dispose();
                }
                catch (Exception ex)
                {
                    NetLogger.LogError("HotfixScope", $"释放热更托管对象失败: Gen:{Generation}, Error:{ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// 服务端热更新业务入口契约（Model 驻留主域，Logic 驻留可卸载 Hotfix ALC）。
    /// 所有可热更业务 DLL 只需提供一个实现此接口的无参公开类。
    /// </summary>
    public interface IServerHotfixEntry
    {
        /// <summary>
        /// 业务版本号标识（用于监控与审计日志）。
        /// </summary>
        string Version { get; }

        /// <summary>
        /// 向主域 ServerApp 注册/替换全部全局消息处理器与房间组件工厂。
        /// 注意：所有在热更期间需要清理的订阅请注册到 scope 中。
        /// </summary>
        void RegisterServer(
            ServerApp serverApp,
            Func<byte[], int, int, Type, object> deserializeFunc,
            HotfixScope scope);

        /// <summary>
        /// 绑定单个服务端房间组件的消息处理器。
        /// </summary>
        void BindServerComponent(
            ServerRoomComponent component,
            RoomDispatcher dispatcher,
            Func<byte[], int, int, Type, object> deserializeFunc);

        /// <summary>
        /// 返回允许未鉴权访问的 Global C2S 协议 Id 列表（可返回 null 表示沿用现有表）。
        /// </summary>
        int[] GetUnauthenticatedGlobalC2SMsgIds();

        /// <summary>
        /// 热更新完成后的业务钩子（可用于增量迁移内存状态、发送系统公告等）。
        /// </summary>
        void OnHotReloaded(ServerApp serverApp, int generation, HotfixScope scope);
    }
}
