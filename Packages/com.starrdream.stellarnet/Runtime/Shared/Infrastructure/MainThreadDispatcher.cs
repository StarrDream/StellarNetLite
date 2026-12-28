using System;
using System.Collections.Concurrent;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// 主线程调度器抽象。
    /// Unity 下由 UnityPlayerLoopDispatcher 实现；纯 .NET 环境下默认直接执行或由宿主泵驱动。
    /// </summary>
    public interface IMainThreadDispatcher
    {
        bool IsMainThread { get; }
        void EnsureInstalled();
        void ExecuteOrPost(Action action);
        int RegisterRecurring(Action callback);
        void UnregisterRecurring(int registrationId);
    }

    /// <summary>
    /// 纯 .NET 环境默认调度器：同步直接执行投递动作，并允许外部宿主主动调用 PumpRecurring。
    /// </summary>
    public sealed class DirectMainThreadDispatcher : IMainThreadDispatcher
    {
        private readonly ConcurrentDictionary<int, Action> _recurring = new ConcurrentDictionary<int, Action>();
        private int _nextId;

        public bool IsMainThread => true;

        public void EnsureInstalled()
        {
        }

        public void ExecuteOrPost(Action action)
        {
            action?.Invoke();
        }

        public int RegisterRecurring(Action callback)
        {
            if (callback == null)
            {
                return 0;
            }

            int id = System.Threading.Interlocked.Increment(ref _nextId);
            _recurring[id] = callback;
            return id;
        }

        public void UnregisterRecurring(int registrationId)
        {
            if (registrationId <= 0)
            {
                return;
            }

            _recurring.TryRemove(registrationId, out _);
        }

        /// <summary>
        /// 供非 Unity 宿主在自定义循环中手动驱动周期回调。
        /// </summary>
        public void PumpRecurring()
        {
            foreach (Action callback in _recurring.Values)
            {
                callback?.Invoke();
            }
        }
    }

    /// <summary>
    /// 跨平台主线程调度门面。
    /// </summary>
    public static class MainThreadDispatcher
    {
        private static IMainThreadDispatcher _current = new DirectMainThreadDispatcher();

        public static IMainThreadDispatcher Current => _current;

        public static bool IsMainThread => _current.IsMainThread;

        public static void SetDispatcher(IMainThreadDispatcher dispatcher)
        {
            if (dispatcher == null)
            {
                return;
            }

            _current = dispatcher;
        }

        public static void EnsureInstalled() => _current.EnsureInstalled();

        public static void ExecuteOrPost(Action action) => _current.ExecuteOrPost(action);

        public static int RegisterRecurring(Action callback) => _current.RegisterRecurring(callback);

        public static void UnregisterRecurring(int registrationId) => _current.UnregisterRecurring(registrationId);
    }
}
