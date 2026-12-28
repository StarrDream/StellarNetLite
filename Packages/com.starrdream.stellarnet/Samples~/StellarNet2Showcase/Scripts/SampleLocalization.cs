using System;
using System.Collections.Generic;
using UnityEngine;

namespace StellarNet.Lite.Samples.Showcase
{
    public enum SampleLanguage
    {
        ZhCN = 0,
        EnUS = 1
    }

    /// <summary>
    /// 示例专用轻量级中英文实时切换系统（零外部依赖，点击按钮即时刷新全部 UGUI Text）。
    /// </summary>
    public static class SampleLoc
    {
        public static SampleLanguage Current { get; private set; } = SampleLanguage.ZhCN;

        public static event Action OnLanguageChanged;

        private static readonly Dictionary<string, (string Zh, string En)> Table =
            new Dictionary<string, (string, string)>(StringComparer.Ordinal)
            {
                // Header & Tabs
                { "app.title", ("StellarNet Lite 2.0 全功能交互演武场", "StellarNet Lite 2.0 Interactive Feature Showcase") },
                { "app.lang_btn", ("English (EN)", "切换中文 (ZH)") },
                { "tab.multiplay", ("1. 多端联调 & 弱网", "1. Multi-Play & WeakNet") },
                { "tab.http_db", ("2. HTTP弱联网 & 数据库", "2. HTTP WeakNet & DB") },
                { "tab.statesync", ("3. 状态同步 2.0 (3D)", "3. StateSync 2.0 (3D)") },
                { "tab.lockstep", ("4. 帧同步 Lockstep (3D)", "4. Lockstep Sync (3D)") },
                { "tab.hotfix", ("5. 热更新 (代码 & 配置)", "5. Hotfix (Code & Config)") },
                { "common.logs", ("实时运行日志", "Live Runtime Log") },
                { "common.clear_log", ("清空日志", "Clear Log") },
                { "common.controls_hint", ("3D 视角操作：使用 W/A/S/D 或方向键控制主角移动", "3D Controls: Use W/A/S/D or Arrow Keys to move") },

                // Tab 1: Multi-Play
                { "mp.desc", ("在当前 Unity 进程内通过 InMemoryNetworkSwitch 零端口冲突运行 1 个纯 C# 服务端 + N 个独立客户端，实时测试延迟/抖动/丢包与断线重连。", "Runs 1 pure-C# Server + N independent Clients in-process via InMemoryNetworkSwitch with live latency, jitter, packet-loss, and reconnect simulation.") },
                { "mp.start", ("启动 1 Server + 3 Clients", "Start 1 Server + 3 Clients") },
                { "mp.stop", ("停止全部实例", "Stop All Instances") },
                { "mp.add_client", ("+ 动态追加客户端", "+ Add Client") },
                { "mp.broadcast_ping", ("全客户端发送业务消息", "Send Echo From All Clients") },
                { "mp.toggle_c1", ("Client_1 模拟断线/重连", "Toggle Client_1 Disconnect/Reconnect") },
                { "mp.latency", ("单向延迟 (ms)", "One-Way Latency (ms)") },
                { "mp.jitter", ("网络抖动 (ms)", "Jitter (ms)") },
                { "mp.loss", ("模拟丢包率 (%)", "Packet Loss (%)") },

                // Tab 2: HTTP Weak-Net & DB
                { "http.desc", ("演示强类型 HTTP 弱联网路由、Bearer Token 鉴权、IdempotencyKey 防弱网重复扣费、InMemory 持久化乐观锁 CAS 及 DirtyEntityFlusher 脏数据合并落盘。", "Demonstrates typed HTTP weak-net routes, Bearer token auth, Idempotency-Key deduplication, CAS optimistic locking, and write-behind DirtyEntityFlusher.") },
                { "http.account", ("玩家账号", "Player Account") },
                { "http.login", ("1. 匿名登录获取 Token", "1. Login & Get Token") },
                { "http.unauth_test", ("2. 测试未鉴权拦截 (401)", "2. Test Unauthorized (401)") },
                { "http.buy_idemp", ("3. 模拟弱网重发买道具 (同幂等键x2)", "3. Retry Purchase Twice (Same IdempotencyKey)") },
                { "http.cas_test", ("4. 演示 CAS 乐观锁并发冲突", "4. Trigger CAS Version Conflict") },
                { "http.flusher_test", ("5. 脏数据高频修改合并批落盘", "5. Coalesce Dirty Writes & Flush") },

                // Tab 3: StateSync 2.0
                { "ss.desc", ("WASD 移动蓝色主角：演示 2D 网格 AOI（进入绿色视距圈变青色，离开变灰）、Smallest-Three 量化压缩（28字节）以及服务端权威位置回滚校正（Reconciliation）。", "Move blue player with WASD: demonstrates SpatialGridAoi (cyan inside green radius, gray outside), 28-byte Smallest-Three quantization, and server reconciliation.") },
                { "ss.reconcile", ("模拟服务端权威纠偏（位置拉回 + 重放未确认输入）", "Inject Server Correction (Rewind & Replay)") },
                { "ss.radius", ("AOI 观察半径", "AOI View Radius") },
                { "ss.reset", ("重置实体位置", "Reset Entities") },

                // Tab 4: Lockstep
                { "ls.desc", ("WASD 操控帧同步竞技场：左侧绿色为 Client A，右侧橙色为完全独立的 Client B（共享 Q32.32 定点数物理与静态障碍墙），实时校验 64 位 StateHash 100% 比特一致。", "Move with WASD: Green = Client A, Orange = independent Client B running Q32.32 Fix64 collision & walls, verifying 100% bit-exact 64-bit StateHash.") },
                { "ls.catchup", ("模拟 Client C 中途断线追帧（全量序列化快进）", "Simulate Client C Reconnect Catch-Up") },
                { "ls.desync_test", ("注入篡改哈希（测试不同步秒级告警）", "Inject Tampered Hash (Test Desync Alert)") },
                { "ls.reset", ("重置帧同步对局", "Reset Lockstep Match") },

                // Tab 5: Hotfix & Config Hot-Reload
                { "hf.desc", ("演示服务端配置文件原子热更新（含非法 JSON / 越界参数自动回滚），以及在不踢玩家断线的情况下，服务端业务处理逻辑 V1 ↔ V2 热切换。", "Demonstrates atomic server config hot-reload (with rollback on invalid JSON/values) and zero-disconnect server logic hot-swap V1 <-> V2.") },
                { "hf.reload_ok", ("热更配置 -> TickRate=120 (合法)", "Hot-Reload Config -> TickRate=120 (Valid)") },
                { "hf.reload_bad_json", ("注入损坏 JSON (验证自动回滚)", "Inject Broken JSON (Verify Rollback)") },
                { "hf.reload_bad_val", ("注入非法 TickRate=9999 (验证拦截)", "Inject Invalid TickRate=9999 (Verify Reject)") },
                { "hf.swap_v1", ("热切业务处理器 -> V1 (不断线)", "Hot-Swap Logic -> V1 (Zero Disconnect)") },
                { "hf.swap_v2", ("热切业务处理器 -> V2 (不断线)", "Hot-Swap Logic -> V2 (Zero Disconnect)") },
                { "hf.send_probe", ("发送探针消息验证当前热更版本", "Send Probe Message to Active Server") }
            };

        public static string T(string key)
        {
            if (Table.TryGetValue(key, out var pair))
            {
                return Current == SampleLanguage.ZhCN ? pair.Zh : pair.En;
            }

            return key;
        }

        public static string T(string zh, string en)
        {
            return Current == SampleLanguage.ZhCN ? zh : en;
        }

        public static void Toggle()
        {
            Current = Current == SampleLanguage.ZhCN ? SampleLanguage.EnUS : SampleLanguage.ZhCN;
            OnLanguageChanged?.Invoke();
        }

        public static void SetLanguage(SampleLanguage lang)
        {
            if (Current == lang) return;
            Current = lang;
            OnLanguageChanged?.Invoke();
        }
    }
}
