using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// StellarNet Lite 2.1 双端统一能力清单与服务配置（Assets/StreamingAssets/NetConfig/server_profile.json）。
    ///
    /// 三层架构原则：
    /// 1) Core 底座（永远双端常驻，不可关闭）：KCP/TCP 唯一游戏主端口 + 会话 + 房间 + 登录鉴权 + 房间调度 + 心跳监控 + 安全限流 + 运维接口；
    /// 2) 双端对称能力包（Client & Server 严格同步）：Lockstep / StateSync / ObjectSync / Replay / HttpWeakNet；
    ///    客户端启用的能力，服务端导出时必定装配对应处理模块；
    /// 3) 服务端基础设施：Persistence（数据库仓储）与 EnableHotfix（是否启用 ALC 可卸载热更 DLL）。
    /// </summary>
    [Serializable]
    public sealed class ServerProfileConfig
    {
        public const string ConfigFileName = "server_profile.json";

        // ==================== Layer 1: Core 底座（唯一游戏主端口在 netconfig.json 配置） ====================
        public string Transport = "kcp"; // kcp | tcp

        // ==================== Layer 2: 双端对称能力包（Client ↔ Server 严格一致） ====================
        public bool EnableLockstep = true;        // 帧同步工具包（Fix64 / 物理 / 封帧器，跑在游戏主端口 Room 内）
        public bool EnableStateSync = false;      // 状态同步工具包（AOI / 28B 量化 / 预测回滚，跑在游戏主端口 Room 内）
        public bool EnableObjectSync = false;     // 实体自动同步组件（NetTransform / NetAnimator）
        public bool EnableReplay = false;         // 房间录像与确定性回放
        public bool EnableHttpWeakNet = false;    // HTTP 弱网接口（独立 HTTP 端口）

        // ==================== Layer 3: 服务端基础设施 ====================
        public bool EnablePersistence = true;     // 数据库仓储（InMemory / MySQL / MongoDB + Write-Behind + CAS）
        public bool EnableHotfix = false;         // false = 业务直编进 ServerHost（推荐默认）；true = 业务编进可热更 ServerHotfix.dll

        // ==================== 能力专属参数（仅对应能力启用时生效） ====================
        public int LockstepTickRate = 20;
        public int LockstepSnapshotIntervalFrames = 200;

        public int StateSyncBroadcastHz = 30;
        public float StateSyncAoiCellSize = 6f;

        public ushort HttpPort = 18080;
        public string HttpBindHost = "127.0.0.1";

        // ==================== 安全与运维参数 ====================
        public ushort AdminPort = 18090;
        public string AdminBindHost = "127.0.0.1";
        public bool EnablePrometheusMetrics = true;
        public int RateLimitPacketsPerSec = 90;
        public bool EnableMovementAntiCheat = true;
        public int LogRetentionDays = 14;
        public string HotfixDirectory = "Hotfix";

        /// <summary>
        /// 返回当前已启用的全部能力名称（Core 永远排第一）。
        /// </summary>
        public List<string> GetEnabledPluginNames()
        {
            var list = new List<string>(8) { "Core" };
            if (EnableLockstep) list.Add("Lockstep");
            if (EnableStateSync) list.Add("StateSync");
            if (EnableObjectSync) list.Add("ObjectSync");
            if (EnableReplay) list.Add("Replay");
            if (EnableHttpWeakNet) list.Add("HttpWeakNet");
            if (EnablePersistence) list.Add("Persistence");
            if (EnableHotfix) list.Add("Hotfix");
            return list;
        }

        /// <summary>
        /// 判定某个内置 RuntimeFeatureBridge 类型名是否应在当前双端能力清单下启用。
        /// Core 扩展桥（DefaultGameFlow / NetworkMonitoring）永远返回 true。
        /// </summary>
        public bool IsRuntimeFeatureBridgeEnabled(string bridgeTypeName)
        {
            if (string.IsNullOrEmpty(bridgeTypeName)) return true;
            if (bridgeTypeName.IndexOf("ObjectSync", StringComparison.OrdinalIgnoreCase) >= 0) return EnableObjectSync;
            if (bridgeTypeName.IndexOf("Replay", StringComparison.OrdinalIgnoreCase) >= 0) return EnableReplay;
            return true;
        }

        public string BuildSummaryLine()
        {
            string mode = EnableHotfix ? "Hotfix DLL" : "Host 直编";
            return $"{Transport.ToUpperInvariant()} · {mode}  |  能力: {string.Join(" + ", GetEnabledPluginNames())}";
        }

        public static ServerProfileConfig LoadFromDirectory(string configDir)
        {
            if (string.IsNullOrWhiteSpace(configDir)) return new ServerProfileConfig();
            string path = Path.Combine(configDir, ConfigFileName);
            if (!File.Exists(path)) return new ServerProfileConfig();
            try
            {
                return JsonConvert.DeserializeObject<ServerProfileConfig>(File.ReadAllText(path)) ?? new ServerProfileConfig();
            }
            catch
            {
                return new ServerProfileConfig();
            }
        }

        public void SaveToDirectory(string configDir)
        {
            if (string.IsNullOrWhiteSpace(configDir)) return;
            Directory.CreateDirectory(configDir);
            string path = Path.Combine(configDir, ConfigFileName);
            File.WriteAllText(path, JsonConvert.SerializeObject(this, Formatting.Indented));
        }
    }
}
