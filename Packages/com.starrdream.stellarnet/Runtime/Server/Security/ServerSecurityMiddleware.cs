using System;
using System.Collections.Concurrent;
using System.Threading;

namespace StellarNet.Lite.Server.Security
{
    /// <summary>
    /// 连接级令牌桶限流结果。
    /// </summary>
    public enum RateLimitDecision : byte
    {
        Allow = 0,
        Drop = 1,
        Kick = 2
    }

    /// <summary>
    /// 服务端单连接令牌桶限流与发包轰炸防护器（线程安全、零外部依赖）。
    /// 支持每秒速率限制、突发容量、单包最大字节限制及累计违规自动踢出。
    /// </summary>
    public sealed class ConnectionRateLimiter
    {
        private sealed class BucketState
        {
            public double Tokens;
            public long LastRefillTicks;
            public int Strikes;
            public readonly object SyncRoot = new object();
        }

        private readonly ConcurrentDictionary<int, BucketState> _buckets = new ConcurrentDictionary<int, BucketState>();
        private long _totalDropped;
        private long _totalKicks;

        public double PacketsPerSecond { get; }
        public double BurstCapacity { get; }
        public int MaxPacketBytes { get; }
        public int StrikesBeforeKick { get; }

        public long TotalDropped => Interlocked.Read(ref _totalDropped);
        public long TotalKicks => Interlocked.Read(ref _totalKicks);

        public ConnectionRateLimiter(
            double packetsPerSecond = 80.0,
            double burstCapacity = 120.0,
            int maxPacketBytes = 16 * 1024,
            int strikesBeforeKick = 12)
        {
            PacketsPerSecond = Math.Max(1.0, packetsPerSecond);
            BurstCapacity = Math.Max(PacketsPerSecond, burstCapacity);
            MaxPacketBytes = Math.Max(256, maxPacketBytes);
            StrikesBeforeKick = Math.Max(1, strikesBeforeKick);
        }

        /// <summary>
        /// 检查某个连接发送的数据包是否允许通过。
        /// </summary>
        public RateLimitDecision Evaluate(int connId, int packetByteLength, long? nowUtcTicksOverride = null)
        {
            long nowTicks = nowUtcTicksOverride ?? DateTime.UtcNow.Ticks;
            BucketState state = _buckets.GetOrAdd(connId, _ => new BucketState
            {
                Tokens = BurstCapacity,
                LastRefillTicks = nowTicks,
                Strikes = 0
            });

            lock (state.SyncRoot)
            {
                if (packetByteLength <= 0 || packetByteLength > MaxPacketBytes)
                {
                    state.Strikes += 2;
                    Interlocked.Increment(ref _totalDropped);
                    if (state.Strikes >= StrikesBeforeKick)
                    {
                        Interlocked.Increment(ref _totalKicks);
                        return RateLimitDecision.Kick;
                    }
                    return RateLimitDecision.Drop;
                }

                double elapsedSec = Math.Max(0.0, (nowTicks - state.LastRefillTicks) / (double)TimeSpan.TicksPerSecond);
                if (elapsedSec > 0.0)
                {
                    state.Tokens = Math.Min(BurstCapacity, state.Tokens + elapsedSec * PacketsPerSecond);
                    state.LastRefillTicks = nowTicks;
                }

                if (state.Tokens >= 1.0)
                {
                    state.Tokens -= 1.0;
                    if (state.Strikes > 0 && elapsedSec >= 1.0)
                    {
                        state.Strikes--;
                    }
                    return RateLimitDecision.Allow;
                }

                state.Strikes++;
                Interlocked.Increment(ref _totalDropped);
                if (state.Strikes >= StrikesBeforeKick)
                {
                    Interlocked.Increment(ref _totalKicks);
                    return RateLimitDecision.Kick;
                }

                return RateLimitDecision.Drop;
            }
        }

        public void RemoveConnection(int connId)
        {
            _buckets.TryRemove(connId, out _);
        }
    }

    /// <summary>
    /// 服务端移动反作弊校验结果。
    /// </summary>
    public readonly struct MoveValidationResult
    {
        public bool Accepted { get; }
        public bool ShouldKick { get; }
        public float CorrectedX { get; }
        public float CorrectedZ { get; }
        public string Reason { get; }

        public MoveValidationResult(bool accepted, bool shouldKick, float correctedX, float correctedZ, string reason)
        {
            Accepted = accepted;
            ShouldKick = shouldKick;
            CorrectedX = correctedX;
            CorrectedZ = correctedZ;
            Reason = reason ?? string.Empty;
        }
    }

    /// <summary>
    /// 服务端权威移动合法性校验器（防加速挂、瞬移挂、NaN 注入与越界坐标）。
    /// </summary>
    public sealed class MovementAntiCheatValidator
    {
        private sealed class TrackState
        {
            public float LastX;
            public float LastZ;
            public double LastTimeSec;
            public int Strikes;
            public bool Initialized;
        }

        private readonly ConcurrentDictionary<int, TrackState> _tracks = new ConcurrentDictionary<int, TrackState>();
        private long _totalViolations;

        public float MaxSpeedUnitsPerSec { get; }
        public float ToleranceMultiplier { get; }
        public float TeleportThresholdUnits { get; }
        public float MinX { get; }
        public float MaxX { get; }
        public float MinZ { get; }
        public float MaxZ { get; }
        public int StrikesBeforeKick { get; }

        public long TotalViolations => Interlocked.Read(ref _totalViolations);

        public MovementAntiCheatValidator(
            float maxSpeedUnitsPerSec = 5.5f,
            float toleranceMultiplier = 1.45f,
            float teleportThresholdUnits = 4.0f,
            float minX = -50f,
            float maxX = 50f,
            float minZ = -50f,
            float maxZ = 50f,
            int strikesBeforeKick = 10)
        {
            MaxSpeedUnitsPerSec = Math.Max(0.5f, maxSpeedUnitsPerSec);
            ToleranceMultiplier = Math.Max(1.05f, toleranceMultiplier);
            TeleportThresholdUnits = Math.Max(1.0f, teleportThresholdUnits);
            MinX = minX;
            MaxX = maxX;
            MinZ = minZ;
            MaxZ = maxZ;
            StrikesBeforeKick = Math.Max(1, strikesBeforeKick);
        }

        public void SeedPosition(int entityId, float x, float z, double nowSec)
        {
            TrackState st = _tracks.GetOrAdd(entityId, _ => new TrackState());
            lock (st)
            {
                st.LastX = Clamp(x, MinX, MaxX);
                st.LastZ = Clamp(z, MinZ, MaxZ);
                st.LastTimeSec = nowSec;
                st.Initialized = true;
            }
        }

        public MoveValidationResult ValidateMove(int entityId, float proposedX, float proposedZ, double nowSec)
        {
            TrackState st = _tracks.GetOrAdd(entityId, _ => new TrackState());
            lock (st)
            {
                if (float.IsNaN(proposedX) || float.IsNaN(proposedZ) || float.IsInfinity(proposedX) || float.IsInfinity(proposedZ))
                {
                    st.Strikes += 3;
                    Interlocked.Increment(ref _totalViolations);
                    return new MoveValidationResult(false, st.Strikes >= StrikesBeforeKick, st.LastX, st.LastZ, "非法 NaN/Infinity 坐标");
                }

                float clampedX = Clamp(proposedX, MinX, MaxX);
                float clampedZ = Clamp(proposedZ, MinZ, MaxZ);

                if (!st.Initialized)
                {
                    st.LastX = clampedX;
                    st.LastZ = clampedZ;
                    st.LastTimeSec = nowSec;
                    st.Initialized = true;
                    return new MoveValidationResult(true, false, clampedX, clampedZ, string.Empty);
                }

                double dt = Math.Max(0.016, Math.Min(1.5, nowSec - st.LastTimeSec));
                float dx = clampedX - st.LastX;
                float dz = clampedZ - st.LastZ;
                float dist = (float)Math.Sqrt(dx * dx + dz * dz);
                float maxAllowed = (float)(MaxSpeedUnitsPerSec * dt * ToleranceMultiplier) + 0.35f;

                if (dist > TeleportThresholdUnits && dist > maxAllowed)
                {
                    st.Strikes += 2;
                    Interlocked.Increment(ref _totalViolations);
                    return new MoveValidationResult(
                        false,
                        st.Strikes >= StrikesBeforeKick,
                        st.LastX,
                        st.LastZ,
                        $"疑似瞬移外挂: dist={dist:F2} > max={maxAllowed:F2}");
                }

                if (dist > maxAllowed)
                {
                    // 软拉回至最大允许步长并累计违纪计数
                    float ratio = maxAllowed / dist;
                    float safeX = Clamp(st.LastX + dx * ratio, MinX, MaxX);
                    float safeZ = Clamp(st.LastZ + dz * ratio, MinZ, MaxZ);
                    st.LastX = safeX;
                    st.LastZ = safeZ;
                    st.LastTimeSec = nowSec;
                    st.Strikes++;
                    Interlocked.Increment(ref _totalViolations);
                    return new MoveValidationResult(
                        false,
                        st.Strikes >= StrikesBeforeKick,
                        safeX,
                        safeZ,
                        $"疑似加速外挂: dist={dist:F2} > max={maxAllowed:F2}");
                }

                st.LastX = clampedX;
                st.LastZ = clampedZ;
                st.LastTimeSec = nowSec;
                if (st.Strikes > 0 && dt >= 0.5) st.Strikes--;
                return new MoveValidationResult(true, false, clampedX, clampedZ, string.Empty);
            }
        }

        public void RemoveEntity(int entityId)
        {
            _tracks.TryRemove(entityId, out _);
        }

        private static float Clamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}
