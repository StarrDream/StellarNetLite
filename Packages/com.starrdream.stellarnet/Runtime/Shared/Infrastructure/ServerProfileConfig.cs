using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// 服务端架构预设（作为配置中心与导出裁剪的单一事实来源）。
    /// </summary>
    public enum ServerArchitecturePreset
    {
        LockstepOnly = 0,
        StateSyncOnly = 1,
        HttpWeakNetOnly = 2,
        FullStack = 3,
        Custom = 4
    }

    /// <summary>
    /// 服务端完整运行与裁剪配置文件（Assets/StreamingAssets/NetConfig/server_profile.json）。
    /// Unity 配置中心负责编辑，导出器按此文件做物理源码裁剪，.NET 8 服务端启动时直接读取。
    /// </summary>
    [Serializable]
    public sealed class ServerProfileConfig
    {
        public const string ConfigFileName = "server_profile.json";

        // 1. 架构模式与传输层
        public ServerArchitecturePreset Preset = ServerArchitecturePreset.FullStack;
        public string Transport = "kcp"; // kcp | tcp

        // 2. 物理裁剪与启用的服务端模块
        public bool EnableCoreHotfix = true;
        public bool EnableLockstep = true;
        public bool EnableStateSync = true;
        public bool EnableHttpWeakNet = true;
        public bool EnableDefaultGameFlow = true;
        public bool EnableRoomFlow = true;
        public bool EnableObjectSync = false;
        public bool EnableReplay = false;
        public bool EnableNetworkMonitoring = true;
        public bool IncludeDemoServers = false;

        // 3. 端口与同步参数
        public ushort LockstepPort = 7780;
        public int LockstepTickRate = 20;
        public int LockstepSnapshotIntervalFrames = 200;

        public ushort StateSyncPort = 7785;
        public int StateSyncBroadcastHz = 30;
        public float StateSyncAoiCellSize = 6f;

        public ushort HttpPort = 18080;
        public string HttpBindHost = "127.0.0.1";

        // 4. 安全与运维配置
        public ushort AdminPort = 18090;
        public string AdminBindHost = "127.0.0.1";
        public bool EnablePrometheusMetrics = true;
        public int RateLimitPacketsPerSec = 90;
        public bool EnableMovementAntiCheat = true;
        public int LogRetentionDays = 14;
        public string HotfixDirectory = "Hotfix";

        public void ApplyPreset(ServerArchitecturePreset preset)
        {
            Preset = preset;
            switch (preset)
            {
                case ServerArchitecturePreset.LockstepOnly:
                    EnableCoreHotfix = true;
                    EnableLockstep = true;
                    EnableStateSync = false;
                    EnableHttpWeakNet = false;
                    EnableDefaultGameFlow = true;
                    EnableRoomFlow = true;
                    EnableObjectSync = false;
                    EnableReplay = true;
                    EnableNetworkMonitoring = true;
                    break;

                case ServerArchitecturePreset.StateSyncOnly:
                    EnableCoreHotfix = true;
                    EnableLockstep = false;
                    EnableStateSync = true;
                    EnableHttpWeakNet = false;
                    EnableDefaultGameFlow = true;
                    EnableRoomFlow = true;
                    EnableObjectSync = true;
                    EnableReplay = false;
                    EnableNetworkMonitoring = true;
                    break;

                case ServerArchitecturePreset.HttpWeakNetOnly:
                    EnableCoreHotfix = false;
                    EnableLockstep = false;
                    EnableStateSync = false;
                    EnableHttpWeakNet = true;
                    EnableDefaultGameFlow = false;
                    EnableRoomFlow = false;
                    EnableObjectSync = false;
                    EnableReplay = false;
                    EnableNetworkMonitoring = false;
                    break;

                case ServerArchitecturePreset.FullStack:
                    EnableCoreHotfix = true;
                    EnableLockstep = true;
                    EnableStateSync = true;
                    EnableHttpWeakNet = true;
                    EnableDefaultGameFlow = true;
                    EnableRoomFlow = true;
                    EnableObjectSync = true;
                    EnableReplay = true;
                    EnableNetworkMonitoring = true;
                    break;
            }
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
            var mods = new List<string>();
            if (EnableCoreHotfix) mods.Add("Core+Hotfix");
            if (EnableLockstep) mods.Add($"Lockstep(:{LockstepPort})");
            if (EnableStateSync) mods.Add($"StateSync(:{StateSyncPort})");
            if (EnableHttpWeakNet) mods.Add($"HTTP(:{HttpPort})");
            string modText = mods.Count > 0 ? string.Join(" · ", mods) : "None";
            return $"{Preset} | {Transport.ToUpperInvariant()} | {modText}";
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
