using System;
using System.Globalization;
using System.Text;
using System.Threading;

namespace StellarNet.ServerHost.Infrastructure
{
    /// <summary>
    /// 商用服务端指标注册与 Prometheus 文本导出器（支持 /metrics, /healthz, /readyz）。
    /// 追踪在线人数、房间/Bot数、Tick 耗时、限流丢包、反作弊拦截与 .NET GC/内存状态。
    /// </summary>
    public sealed class ServerMetricsRegistry
    {
        private readonly DateTime _startedUtc = DateTime.UtcNow;
        private volatile bool _isReady = true;
        private volatile bool _isDraining;

        private long _packetsReceived;
        private long _packetsSent;
        private long _rateLimitDrops;
        private long _rateLimitKicks;
        private long _antiCheatViolations;
        private long _tickCount;
        private long _tickDurationMicrosTotal;
        private long _tickDurationMicrosMax;

        public Func<int> OnlinePlayersProvider { get; set; }
        public Func<int> ActiveBotsProvider { get; set; }
        public Func<int> ActiveRoomsProvider { get; set; }
        public Func<int> PendingDirtyDbProvider { get; set; }

        public bool IsReady => _isReady && !_isDraining;
        public bool IsDraining => _isDraining;
        public double UptimeSeconds => (DateTime.UtcNow - _startedUtc).TotalSeconds;

        public void BeginDraining()
        {
            _isDraining = true;
            _isReady = false;
        }

        public void RecordPacketIn() => Interlocked.Increment(ref _packetsReceived);
        public void RecordPacketOut() => Interlocked.Increment(ref _packetsSent);
        public void RecordRateLimitDrop() => Interlocked.Increment(ref _rateLimitDrops);
        public void RecordRateLimitKick() => Interlocked.Increment(ref _rateLimitKicks);
        public void RecordAntiCheatViolation() => Interlocked.Increment(ref _antiCheatViolations);

        public void RecordTickDurationMs(double ms)
        {
            long micros = (long)Math.Max(0.0, ms * 1000.0);
            Interlocked.Increment(ref _tickCount);
            Interlocked.Add(ref _tickDurationMicrosTotal, micros);

            long currentMax = Interlocked.Read(ref _tickDurationMicrosMax);
            while (micros > currentMax)
            {
                long prev = Interlocked.CompareExchange(ref _tickDurationMicrosMax, micros, currentMax);
                if (prev == currentMax) break;
                currentMax = prev;
            }
        }

        /// <summary>
        /// 导出标准 Prometheus text/plain; version=0.0.4 监控指标文本。
        /// </summary>
        public string ExportPrometheusText()
        {
            int ccu = OnlinePlayersProvider?.Invoke() ?? 0;
            int bots = ActiveBotsProvider?.Invoke() ?? 0;
            int rooms = ActiveRoomsProvider?.Invoke() ?? 0;
            int pendingDirty = PendingDirtyDbProvider?.Invoke() ?? 0;

            long ticks = Interlocked.Read(ref _tickCount);
            double avgTickMs = ticks > 0 ? (Interlocked.Read(ref _tickDurationMicrosTotal) / (double)ticks) / 1000.0 : 0.0;
            double maxTickMs = Interlocked.Read(ref _tickDurationMicrosMax) / 1000.0;
            double heapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);

            var sb = new StringBuilder(1024);
            AppendMetric(sb, "stellarnet_up", "gauge", "Server process liveness (1=up).", 1);
            AppendMetric(sb, "stellarnet_ready", "gauge", "Server readiness for traffic (0=draining).", IsReady ? 1 : 0);
            AppendMetric(sb, "stellarnet_uptime_seconds", "counter", "Server uptime in seconds.", UptimeSeconds);
            AppendMetric(sb, "stellarnet_online_players", "gauge", "Current connected human players (CCU).", ccu);
            AppendMetric(sb, "stellarnet_active_bots", "gauge", "Current active authoritative bots.", bots);
            AppendMetric(sb, "stellarnet_active_rooms", "gauge", "Current active game rooms.", rooms);
            AppendMetric(sb, "stellarnet_db_pending_dirty", "gauge", "Pending dirty entities awaiting Write-Behind flush.", pendingDirty);
            AppendMetric(sb, "stellarnet_packets_received_total", "counter", "Total inbound network packets.", Interlocked.Read(ref _packetsReceived));
            AppendMetric(sb, "stellarnet_packets_sent_total", "counter", "Total outbound network packets.", Interlocked.Read(ref _packetsSent));
            AppendMetric(sb, "stellarnet_ratelimit_drops_total", "counter", "Packets dropped by token-bucket rate limiter.", Interlocked.Read(ref _rateLimitDrops));
            AppendMetric(sb, "stellarnet_ratelimit_kicks_total", "counter", "Connections kicked for flooding.", Interlocked.Read(ref _rateLimitKicks));
            AppendMetric(sb, "stellarnet_anticheat_violations_total", "counter", "Movement/input anti-cheat violations.", Interlocked.Read(ref _antiCheatViolations));
            AppendMetric(sb, "stellarnet_tick_duration_avg_ms", "gauge", "Average server simulation tick duration in ms.", avgTickMs);
            AppendMetric(sb, "stellarnet_tick_duration_max_ms", "gauge", "Maximum observed server tick duration in ms.", maxTickMs);
            AppendMetric(sb, "stellarnet_managed_heap_mb", "gauge", "Managed GC heap memory in MB.", heapMb);
            AppendMetric(sb, "stellarnet_gc_gen0_total", "counter", "CLR GC Gen0 collections.", GC.CollectionCount(0));
            AppendMetric(sb, "stellarnet_gc_gen1_total", "counter", "CLR GC Gen1 collections.", GC.CollectionCount(1));
            AppendMetric(sb, "stellarnet_gc_gen2_total", "counter", "CLR GC Gen2 collections.", GC.CollectionCount(2));
            return sb.ToString();
        }

        private static void AppendMetric(StringBuilder sb, string name, string type, string help, double value)
        {
            sb.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
            sb.Append("# TYPE ").Append(name).Append(' ').AppendLine(type);
            sb.Append(name).Append(' ').AppendLine(value.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }
}
