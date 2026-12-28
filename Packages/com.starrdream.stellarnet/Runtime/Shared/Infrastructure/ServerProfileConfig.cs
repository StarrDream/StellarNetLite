using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// StellarNet Lite 2.0 插件化服务端配置（Assets/StreamingAssets/NetConfig/server_profile.json）。
    /// 核心底座（Core 传输 + 宿主 + ALC 热更）常驻，其余能力均为独立可插拔插件：
    /// 勾选什么插件，配置页就只显示什么插件，导出时也只打包和编译对应插件，未勾选插件零残留。
    /// </summary>
    [Serializable]
    public sealed class ServerProfileConfig
    {
        public const string ConfigFileName = "server_profile.json";

        // 基础传输协议（Core 底座）
        public string Transport = "kcp"; // kcp | tcp
        public bool EnableCoreHotfix = true;

        // 可插拔业务插件（按项目需要勾选，或通过编辑器自动扫描业务源码识别）
        public bool EnableLockstep = true;
        public bool EnableStateSync = false;
        public bool EnableHttpWeakNet = true;
        public bool EnableRoomLobby = true;       // DefaultGameFlow (登录鉴权/房间调度) + RoomFlow + NetworkMonitoring
        public bool EnableObjectSync = false;
        public bool EnableReplay = false;
        public bool EnablePersistence = true;     // 数据库仓储 + Write-Behind + CAS

        // 仅用于官方 Demo 体验，正式项目默认关闭
        public bool IncludeDemoServers = false;

        // 各插件专属参数（仅在对应插件启用时在 UI 与服务端生效）
        public ushort LockstepPort = 7780;
        public int LockstepTickRate = 20;
        public int LockstepSnapshotIntervalFrames = 200;

        public ushort StateSyncPort = 7785;
        public int StateSyncBroadcastHz = 30;
        public float StateSyncAoiCellSize = 6f;

        public ushort HttpPort = 18080;
        public string HttpBindHost = "127.0.0.1";

        // 安全与运维参数
        public ushort AdminPort = 18090;
        public string AdminBindHost = "127.0.0.1";
        public bool EnablePrometheusMetrics = true;
        public int RateLimitPacketsPerSec = 90;
        public bool EnableMovementAntiCheat = true;
        public int LogRetentionDays = 14;
        public string HotfixDirectory = "Hotfix";

        public List<string> GetEnabledPluginNames()
        {
            var list = new List<string>(8) { "Core" };
            if (EnableLockstep) list.Add("Lockstep");
            if (EnableStateSync) list.Add("StateSync");
            if (EnableHttpWeakNet) list.Add("HttpWeakNet");
            if (EnableRoomLobby) list.Add("RoomLobby");
            if (EnableObjectSync) list.Add("ObjectSync");
            if (EnableReplay) list.Add("Replay");
            if (EnablePersistence) list.Add("Persistence");
            return list;
        }

        public string BuildServicesArgument()
        {
            var list = new List<string>(4);
            if (EnableCoreHotfix) list.Add("core");
            if (EnableLockstep) list.Add("lockstep");
            if (EnableStateSync) list.Add("statesync");
            if (EnableHttpWeakNet) list.Add("http");
            if (list.Count == 0) return "core";
            if (list.Count == 4) return "all";
            return string.Join(",", list);
        }

        public string BuildSummaryLine()
        {
            return $"{Transport.ToUpperInvariant()}  |  已启用插件: {string.Join(" + ", GetEnabledPluginNames())}";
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
