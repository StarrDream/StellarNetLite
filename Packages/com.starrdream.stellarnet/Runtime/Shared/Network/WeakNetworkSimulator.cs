using System;
using System.Collections.Generic;
using System.Threading;

namespace StellarNet.Lite.Shared.Network
{
    /// <summary>
    /// 商用弱网环境配置预设（用于模拟移动 4G、地铁高丢包、跨洲高抖动场景）。
    /// </summary>
    [Serializable]
    public sealed class WeakNetworkProfile
    {
        public string Name = "Disabled";
        public bool Enabled;
        public float PacketLossRate;     // 0.0 ~ 1.0，例如 0.15 表示 15% 丢包
        public int BaseLatencyMs;        // 单向基础延迟（ms）
        public int JitterMs;             // 随机抖动幅度（±ms）
        public float DuplicateRate;      // 乱序/重复包概率（0.0 ~ 1.0）

        public static WeakNetworkProfile Disabled => new WeakNetworkProfile { Name = "Disabled", Enabled = false };

        public static WeakNetworkProfile Mobile4G => new WeakNetworkProfile
        {
            Name = "Mobile-4G",
            Enabled = true,
            PacketLossRate = 0.03f,
            BaseLatencyMs = 45,
            JitterMs = 20,
            DuplicateRate = 0.01f
        };

        public static WeakNetworkProfile HarshSubway => new WeakNetworkProfile
        {
            Name = "Harsh-Subway-15%-Loss",
            Enabled = true,
            PacketLossRate = 0.15f,
            BaseLatencyMs = 140,
            JitterMs = 90,
            DuplicateRate = 0.03f
        };
    }

    /// <summary>
    /// 可注入式弱网模拟器（支持丢包、基础延迟、随机抖动与重复包注入）。
    /// 可挂载在客户端/服务端传输层外侧或单元测试中，用于上线前弱网重连验收。
    /// </summary>
    public sealed class WeakNetworkSimulator
    {
        private sealed class DelayedPacket
        {
            public double DeliverAtMs;
            public byte[] Payload;
        }

        private readonly object _lock = new object();
        private readonly List<DelayedPacket> _queue = new List<DelayedPacket>(128);
        private readonly Random _rng;
        private long _totalSubmitted;
        private long _totalDropped;
        private long _totalDelivered;
        private long _totalDuplicated;

        public WeakNetworkProfile Profile { get; private set; }
        public long TotalSubmitted => Interlocked.Read(ref _totalSubmitted);
        public long TotalDropped => Interlocked.Read(ref _totalDropped);
        public long TotalDelivered => Interlocked.Read(ref _totalDelivered);
        public long TotalDuplicated => Interlocked.Read(ref _totalDuplicated);

        public WeakNetworkSimulator(WeakNetworkProfile profile = null, int? seed = null)
        {
            Profile = profile ?? WeakNetworkProfile.Disabled;
            _rng = seed.HasValue ? new Random(seed.Value) : new Random();
        }

        public void SetProfile(WeakNetworkProfile profile)
        {
            lock (_lock)
            {
                Profile = profile ?? WeakNetworkProfile.Disabled;
            }
        }

        /// <summary>
        /// 提交一个待发数据包，按当前弱网配置决定丢弃、延迟入队或复制。
        /// </summary>
        public void Enqueue(byte[] payload, double nowMs)
        {
            if (payload == null) return;
            Interlocked.Increment(ref _totalSubmitted);

            lock (_lock)
            {
                if (Profile == null || !Profile.Enabled)
                {
                    _queue.Add(new DelayedPacket { DeliverAtMs = nowMs, Payload = CopyBytes(payload) });
                    return;
                }

                if (Profile.PacketLossRate > 0f && _rng.NextDouble() < Profile.PacketLossRate)
                {
                    Interlocked.Increment(ref _totalDropped);
                    return;
                }

                double jitter = Profile.JitterMs > 0 ? (_rng.NextDouble() * 2.0 - 1.0) * Profile.JitterMs : 0.0;
                double delay = Math.Max(0.0, Profile.BaseLatencyMs + jitter);
                _queue.Add(new DelayedPacket { DeliverAtMs = nowMs + delay, Payload = CopyBytes(payload) });

                if (Profile.DuplicateRate > 0f && _rng.NextDouble() < Profile.DuplicateRate)
                {
                    Interlocked.Increment(ref _totalDuplicated);
                    double dupDelay = delay + 5.0 + _rng.NextDouble() * 35.0;
                    _queue.Add(new DelayedPacket { DeliverAtMs = nowMs + dupDelay, Payload = CopyBytes(payload) });
                }
            }
        }

        /// <summary>
        /// 弹出所有在 nowMs 之前已到达的数据包（按到达时间升序投递）。
        /// </summary>
        public int DrainReady(double nowMs, Action<byte[]> onDeliver)
        {
            if (onDeliver == null) return 0;

            List<DelayedPacket> ready = null;
            lock (_lock)
            {
                for (int i = _queue.Count - 1; i >= 0; i--)
                {
                    if (_queue[i].DeliverAtMs <= nowMs)
                    {
                        if (ready == null) ready = new List<DelayedPacket>(16);
                        ready.Add(_queue[i]);
                        _queue.RemoveAt(i);
                    }
                }
            }

            if (ready == null || ready.Count == 0) return 0;
            ready.Sort((a, b) => a.DeliverAtMs.CompareTo(b.DeliverAtMs));
            for (int i = 0; i < ready.Count; i++)
            {
                Interlocked.Increment(ref _totalDelivered);
                onDeliver(ready[i].Payload);
            }
            return ready.Count;
        }

        private static byte[] CopyBytes(byte[] src)
        {
            byte[] dst = new byte[src.Length];
            Buffer.BlockCopy(src, 0, dst, 0, src.Length);
            return dst;
        }
    }
}
