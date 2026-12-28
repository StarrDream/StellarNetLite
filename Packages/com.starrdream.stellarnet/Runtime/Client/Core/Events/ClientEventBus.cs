using System;
using System.Collections.Generic;

namespace StellarNet.Lite.Client.Core.Events
{
    /// <summary>
    /// 实例级强类型事件总线（零 UnityEngine 依赖）。
    /// 每个 ClientApp 持有独立事件总线，确保 Editor 同进程多客户端联调时事件完全隔离。
    /// </summary>
    public sealed class ClientEventBus
    {
        private readonly Dictionary<Type, Delegate> _handlers = new Dictionary<Type, Delegate>();

        /// <summary>
        /// 订阅强类型事件。
        /// </summary>
        public IUnRegister Register<T>(Action<T> onEvent)
        {
            if (onEvent == null)
            {
                return new CustomUnRegister(null);
            }

            Type key = typeof(T);
            if (_handlers.TryGetValue(key, out Delegate existing))
            {
                _handlers[key] = Delegate.Combine(existing, onEvent);
            }
            else
            {
                _handlers[key] = onEvent;
            }

            return new CustomUnRegister(() => UnRegister(onEvent));
        }

        /// <summary>
        /// 取消订阅强类型事件。
        /// </summary>
        public void UnRegister<T>(Action<T> onEvent)
        {
            if (onEvent == null)
            {
                return;
            }

            Type key = typeof(T);
            if (!_handlers.TryGetValue(key, out Delegate existing))
            {
                return;
            }

            Delegate remaining = Delegate.Remove(existing, onEvent);
            if (remaining == null)
            {
                _handlers.Remove(key);
            }
            else
            {
                _handlers[key] = remaining;
            }
        }

        /// <summary>
        /// 广播强类型事件。
        /// </summary>
        public void Broadcast<T>(T evt)
        {
            if (_handlers.TryGetValue(typeof(T), out Delegate existing) && existing is Action<T> callback)
            {
                callback.Invoke(evt);
            }
        }

        /// <summary>
        /// 广播默认构造事件。
        /// </summary>
        public void Broadcast<T>() where T : new()
        {
            Broadcast(new T());
        }

        /// <summary>
        /// 清空所有订阅。
        /// </summary>
        public void Clear()
        {
            _handlers.Clear();
        }
    }
}
