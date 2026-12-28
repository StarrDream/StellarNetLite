#if UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StellarNet.Lite.Editor.MultiPlay;
using StellarNet.Lite.Editor.ServerExport;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Runtime;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace StellarNet.Lite.Editor.Mcp
{
    /// <summary>
    /// StellarNet 2.0 全栈 AI 自治 MCP Server（仅监听 127.0.0.1）。
    /// 完整实现标准 MCP Streamable HTTP JSON-RPC 2.0：
    /// - tools/list &amp; tools/call (18 个生产级工具，覆盖架构诊断、协议/模块/房间/HTTP/DB 脚手架、代码生成、配置读写、场景装配、Multi-Play、控制台服运维与构建)
    /// - resources/list &amp; resources/read (暴露架构文档、网络配置、数据库配置与协议全表)
    /// - prompts/list &amp; prompts/get (内置多人玩法/帧同步/弱联网专家级 Prompt 模板)
    /// - 同时保留便捷 REST 调试端点 (GET /health, GET /tools, POST /tool/{name})
    /// </summary>
    [InitializeOnLoad]
    public static class StellarNetMcpServer
    {
        private static readonly ConcurrentQueue<Action> MainThreadQueue = new ConcurrentQueue<Action>();
        private static readonly object LifecycleLock = new object();
        private static readonly EditorMultiPlaySession SharedMultiPlaySession = new EditorMultiPlaySession();

        private static HttpListener _listener;
        private static CancellationTokenSource _cts;
        private static int _activePort;
        private static DateTime _startedUtc;
        private static SynchronizationContext _mainSyncContext;
        private static string _cachedUnityVersion = string.Empty;
        private static string _cachedProductName = string.Empty;
        private static volatile bool _cachedReadOnly;
        private static volatile bool _cachedUseCustomPort;
        private static volatile bool _cachedIsPlaying;
        private static volatile bool _cachedIsCompiling;

        public static bool IsRunning
        {
            get { lock (LifecycleLock) return _listener != null && _listener.IsListening; }
        }

        public static int ActivePort => _activePort;
        public static double UptimeSeconds => IsRunning ? Math.Max(0.0, (DateTime.UtcNow - _startedUtc).TotalSeconds) : 0.0;
        public static string LastError { get; private set; } = string.Empty;
        public static EditorMultiPlaySession MultiPlaySession => SharedMultiPlaySession;

        /// <summary>
        /// 供 Control Center MCP 面板在主线程直接测试执行任意 MCP 工具并写入审计日志。
        /// </summary>
        public static (bool Success, string FormattedJson, long ElapsedMs) InvokeToolForEditorUi(string toolName, string argsJson = "{}")
        {
            var sw = Stopwatch.StartNew();
            if (!CheckPermission(toolName, out string deniedReason))
            {
                sw.Stop();
                StellarNetMcpAuditLog.Record(toolName, allowed: false, success: false, sw.ElapsedMilliseconds, deniedReason);
                string deniedJson = JsonConvert.SerializeObject(new { success = false, denied = true, error = deniedReason }, Formatting.Indented);
                return (false, deniedJson, sw.ElapsedMilliseconds);
            }

            try
            {
                JObject args = string.IsNullOrWhiteSpace(argsJson) ? new JObject() : JObject.Parse(argsJson);
                object result = DispatchToolOnMainThread(toolName, args);
                sw.Stop();
                StellarNetMcpAuditLog.Record(toolName, allowed: true, success: true, sw.ElapsedMilliseconds, "Editor UI Test OK");
                return (true, JsonConvert.SerializeObject(result, Formatting.Indented), sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                StellarNetMcpAuditLog.Record(toolName, allowed: true, success: false, sw.ElapsedMilliseconds, ex.Message);
                return (false, JsonConvert.SerializeObject(new { success = false, error = ex.Message }, Formatting.Indented), sw.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// 供 Control Center MCP 面板读取 Resource 预览内容。
        /// </summary>
        public static string ReadResourcePreviewForUi(string uri)
        {
            string pkgRoot = ServerExporter.ResolvePackageRootPath();
            if (uri == "stellarnet://docs/skill")
            {
                string p = Path.Combine(pkgRoot, "Skills~", "SKILL.md");
                return File.Exists(p) ? File.ReadAllText(p) : "SKILL.md not found";
            }
            if (uri == "stellarnet://docs/server-db")
            {
                string p = Path.Combine(pkgRoot, "Docs", "ServerAndDatabaseGuide.md");
                if (!File.Exists(p)) p = Path.GetFullPath(Path.Combine(pkgRoot, "..", "..", "Docs", "ServerAndDatabaseGuide.md"));
                return File.Exists(p) ? File.ReadAllText(p) : "ServerAndDatabaseGuide.md not found";
            }
            if (uri == "stellarnet://config/netconfig")
            {
                NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
                return JsonConvert.SerializeObject(cfg, Formatting.Indented);
            }
            if (uri == "stellarnet://protocols/catalog")
            {
                var res = InvokeToolForEditorUi("stellarnet_list_protocols");
                return res.FormattedJson;
            }
            return $"Unknown resource: {uri}";
        }

        static StellarNetMcpServer()
        {
            _mainSyncContext = SynchronizationContext.Current;
            RefreshMainThreadCache();
            EditorApplication.update += PumpMainThreadQueue;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += OnEditorQuitting;
            if (StellarNetMcpSettings.AutoStart) Start();
        }

        private static void RefreshMainThreadCache()
        {
            _cachedUnityVersion = Application.unityVersion;
            _cachedProductName = Application.productName;
            _cachedReadOnly = StellarNetMcpSettings.ReadOnlyMode;
            _cachedUseCustomPort = StellarNetMcpSettings.UseCustomPort;
            _cachedIsPlaying = EditorApplication.isPlaying;
            _cachedIsCompiling = EditorApplication.isCompiling;
        }

        private static void OnEditorQuitting()
        {
            SharedMultiPlaySession.Dispose();
            Stop();
        }

        public static bool Start()
        {
            lock (LifecycleLock)
            {
                if (_listener != null && _listener.IsListening) return true;

                if (StellarNetMcpSettings.UseCustomPort)
                {
                    return TryStartOnPortLocked(StellarNetMcpSettings.Port, isAutoPool: false);
                }

                string lastErr = string.Empty;
                for (int port = StellarNetMcpSettings.DefaultPortRangeStart; port <= StellarNetMcpSettings.DefaultPortRangeEnd; port++)
                {
                    if (TryStartOnPortLocked(port, isAutoPool: true))
                    {
                        return true;
                    }
                    lastErr = LastError;
                }

                LastError = $"默认端口段 {StellarNetMcpSettings.DefaultPortRangeStart}-{StellarNetMcpSettings.DefaultPortRangeEnd} 均被占用: {lastErr}";
                NetLogger.LogWarning("StellarNetMCP", LastError);
                return false;
            }
        }

        private static bool TryStartOnPortLocked(int port, bool isAutoPool)
        {
            HttpListener listener = null;
            try
            {
                listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();
                _listener = listener;
                _activePort = port;
                _startedUtc = DateTime.UtcNow;
                _cts = new CancellationTokenSource();
                LastError = string.Empty;

                CancellationToken token = _cts.Token;
                Task.Run(() => ListenLoopAsync(listener, token), token);
                string modeTag = isAutoPool
                    ? $"自动端口池 {StellarNetMcpSettings.DefaultPortRangeStart}-{StellarNetMcpSettings.DefaultPortRangeEnd}"
                    : "手动指定端口";
                NetLogger.LogInfo("StellarNetMCP", $"MCP Server v2.1.0 (18 Tools + Resources + Prompts) 已启动: http://127.0.0.1:{port}/mcp ({modeTag})");
                return true;
            }
            catch (Exception ex)
            {
                try { listener?.Close(); } catch { }
                LastError = ex.Message;
                if (!isAutoPool)
                {
                    NetLogger.LogWarning("StellarNetMCP", $"启动 MCP Server 失败 (手动端口 {port}): {ex.Message}");
                }
                return false;
            }
        }

        public static void Stop()
        {
            lock (LifecycleLock)
            {
                if (_cts != null) { _cts.Cancel(); _cts.Dispose(); _cts = null; }
                if (_listener != null)
                {
                    try { if (_listener.IsListening) _listener.Stop(); _listener.Close(); } catch { }
                    _listener = null;
                }
            }
        }

        public static bool Restart() { Stop(); return Start(); }

        private static void PumpMainThreadQueue()
        {
            RefreshMainThreadCache();
            int processed = 0;
            while (processed < 32 && MainThreadQueue.TryDequeue(out Action action))
            {
                processed++;
                try { action?.Invoke(); }
                catch (Exception ex) { NetLogger.LogError("StellarNetMCP", $"主线程调度异常: {ex.Message}"); }
            }
        }

        private static Task<T> RunOnMainThreadAsync<T>(Func<T> func, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainThreadQueue.Enqueue(() =>
            {
                if (ct.IsCancellationRequested) { tcs.TrySetCanceled(ct); return; }
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            try
            {
                _mainSyncContext?.Post(_ =>
                {
                    PumpMainThreadQueue();
                    EditorApplication.QueuePlayerLoopUpdate();
                }, null);
            }
            catch { }
            return tcs.Task;
        }

        private static async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
            }
        }

        private static async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
            if (string.IsNullOrEmpty(path)) path = "/";

            try
            {
                if (path == "/health")
                {
                    var stats = StellarNetMcpAuditLog.GetStats();
                    var health = new
                    {
                        status = "ok",
                        service = "StellarNetMCP",
                        version = "2.1.0",
                        portMode = _cachedUseCustomPort ? "manual" : "auto(9900-9909)",
                        toolCount = BuildToolDefinitions().Length,
                        capabilities = new[] { "tools", "resources", "prompts" },
                        unityVersion = _cachedUnityVersion,
                        projectName = _cachedProductName,
                        isPlaying = _cachedIsPlaying,
                        isCompiling = _cachedIsCompiling,
                        port = _activePort,
                        uptimeSeconds = (long)UptimeSeconds,
                        readOnlyMode = _cachedReadOnly,
                        multiPlayRunning = SharedMultiPlaySession.IsRunning,
                        totalCalls = stats.Total,
                        avgLatencyMs = Math.Round(stats.AvgMs, 2),
                        mcpEndpoint = $"http://127.0.0.1:{_activePort}/mcp"
                    };
                    await WriteJsonAsync(ctx.Response, 200, health).ConfigureAwait(false);
                    return;
                }

                if (path == "/tools" && ctx.Request.HttpMethod == "GET")
                {
                    await WriteJsonAsync(ctx.Response, 200, new { tools = BuildToolDefinitions() }).ConfigureAwait(false);
                    return;
                }

                if (path.StartsWith("/tool/", StringComparison.Ordinal) && ctx.Request.HttpMethod == "POST")
                {
                    string toolName = path.Substring("/tool/".Length);
                    string body = await ReadBodyAsync(ctx.Request).ConfigureAwait(false);
                    JObject args = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
                    object result = await ExecuteToolAsync(toolName, args, ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx.Response, 200, result).ConfigureAwait(false);
                    return;
                }

                if (path == "/mcp" && ctx.Request.HttpMethod == "POST")
                {
                    string body = await ReadBodyAsync(ctx.Request).ConfigureAwait(false);
                    object rpcResp = await HandleJsonRpcAsync(body, ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx.Response, 200, rpcResp).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(ctx.Response, 404, new { error = "Not Found", endpoints = new[] { "/health", "/tools", "/mcp", "/tool/{name}" } }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message }).ConfigureAwait(false);
            }
        }

        private static async Task<object> HandleJsonRpcAsync(string body, CancellationToken ct)
        {
            JObject req = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
            JToken id = req["id"];
            string method = req["method"]?.Value<string>() ?? string.Empty;
            JObject paramObj = req["params"] as JObject ?? new JObject();

            switch (method)
            {
                case "initialize":
                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            protocolVersion = "2024-11-05",
                            capabilities = new
                            {
                                tools = new { listChanged = false },
                                resources = new { subscribe = false, listChanged = false },
                                prompts = new { listChanged = false }
                            },
                            serverInfo = new { name = "StellarNetLiteMCP", version = "2.1.0" }
                        }
                    };

                case "notifications/initialized":
                    return new { jsonrpc = "2.0", id, result = new { } };

                case "tools/list":
                    return new { jsonrpc = "2.0", id, result = new { tools = BuildToolDefinitions() } };

                case "tools/call":
                {
                    string toolName = paramObj["name"]?.Value<string>() ?? string.Empty;
                    JObject args = paramObj["arguments"] as JObject ?? new JObject();
                    object toolRes = await ExecuteToolAsync(toolName, args, ct).ConfigureAwait(false);
                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            content = new[] { new { type = "text", text = JsonConvert.SerializeObject(toolRes, Formatting.Indented) } },
                            isError = false
                        }
                    };
                }

                case "resources/list":
                    return new { jsonrpc = "2.0", id, result = new { resources = BuildResourceDefinitions() } };

                case "resources/read":
                {
                    string uri = paramObj["uri"]?.Value<string>() ?? string.Empty;
                    object content = await ReadResourceAsync(uri, ct).ConfigureAwait(false);
                    return new { jsonrpc = "2.0", id, result = new { contents = new[] { content } } };
                }

                case "prompts/list":
                    return new { jsonrpc = "2.0", id, result = new { prompts = BuildPromptDefinitions() } };

                case "prompts/get":
                {
                    string promptName = paramObj["name"]?.Value<string>() ?? string.Empty;
                    JObject promptArgs = paramObj["arguments"] as JObject ?? new JObject();
                    object promptResp = BuildPromptContent(promptName, promptArgs);
                    return new { jsonrpc = "2.0", id, result = promptResp };
                }

                default:
                    return new { jsonrpc = "2.0", id, error = new { code = -32601, message = $"Unsupported MCP method: {method}" } };
            }
        }

        #region ==================== 18 个生产级 MCP Tools 定义 ====================

        public static object[] BuildToolDefinitions()
        {
            return new object[]
            {
                // 1-5: 架构洞察、诊断与配置读取
                ToolDef("stellarnet_inspect_project", "全面检查当前 Unity 工程中的 StellarNet 2.0 状态、协议/模块/房间组件数、当前场景与运行模式。", new { type = "object", properties = new { } }),
                ToolDef("stellarnet_diagnose_setup", "一键诊断框架接入健康度（静态代码生成、网络配置、纯 C# 服务端模板），返回缺失项与修复建议。", new { type = "object", properties = new { } }),
                ToolDef("stellarnet_list_protocols", "列出所有已定义的 [NetMsg] 与 [HttpRoute] 协议及其 MsgId、Scope、方向与命名空间。", new { type = "object", properties = new { } }),
                ToolDef("stellarnet_list_modules_components", "列出所有 [ServerModule]、[ClientModule] 与 [RoomComponent] 组件，帮助 AI 了解现有业务结构。", new { type = "object", properties = new { } }),
                ToolDef("stellarnet_list_net_prefabs", "列出工程中所有注册的网络预制体 (Resources/NetPrefabs)，便于 AI 生成实体创建代码。", new { type = "object", properties = new { } }),

                // 6-7: 配置读取与写入
                ToolDef("stellarnet_get_config", "读取当前 netconfig.json 与 database_config.json 配置详情。", new { type = "object", properties = new { } }),
                ToolDef("stellarnet_update_config", "更新 netconfig.json（IP/Port/TickRate/MaxConnections）或 database_config.json（InMemory/MySQL/MongoDB）。", new
                {
                    type = "object",
                    properties = new
                    {
                        ip = new { type = "string" },
                        port = new { type = "integer" },
                        tickRate = new { type = "integer" },
                        maxConnections = new { type = "integer" },
                        dbProvider = new { type = "string", description = "InMemory | MySql | MongoDb" },
                        dbConnectionString = new { type = "string" },
                        dbName = new { type = "string" }
                    }
                }),

                // 8-12: AI 自主全栈脚手架（协议 / 模块 / 房间玩法 / HTTP 接口 / 数据库实体）
                ToolDef("stellarnet_scaffold_protocol", "自动生成强类型零反射 [NetMsg] 协议 C# 脚本（支持自定义字段列表）。", new
                {
                    type = "object",
                    properties = new
                    {
                        protocolName = new { type = "string" },
                        scope = new { type = "string", description = "Room | Global" },
                        direction = new { type = "string", description = "C2S | S2C" },
                        msgId = new { type = "integer" },
                        fields = new { type = "array", description = "可选字段列表 [{type,name}]" },
                        outputDir = new { type = "string" }
                    },
                    required = new[] { "protocolName" }
                }),
                ToolDef("stellarnet_scaffold_module", "一键生成完整 Global 业务模块（Shared 协议 + ServerModule + ClientModule 共 3 个脚本）。", new
                {
                    type = "object",
                    properties = new
                    {
                        moduleName = new { type = "string" },
                        outputDir = new { type = "string" }
                    },
                    required = new[] { "moduleName" }
                }),
                ToolDef("stellarnet_scaffold_room_component", "一键生成完整房间玩法组件（支持 StateSync 或 Lockstep 模板，含协议 + ServerRoomComponent + ClientRoomComponent）。", new
                {
                    type = "object",
                    properties = new
                    {
                        featureName = new { type = "string" },
                        syncMode = new { type = "string", description = "StateSync | Lockstep" },
                        outputDir = new { type = "string" }
                    },
                    required = new[] { "featureName" }
                }),
                ToolDef("stellarnet_scaffold_http_endpoint", "一键生成弱联网 HTTP 接口代码（[HttpRoute] Req/Resp DTO + 服务端路由注册 + 客户端调用方法）。", new
                {
                    type = "object",
                    properties = new
                    {
                        endpointName = new { type = "string" },
                        route = new { type = "string" },
                        method = new { type = "string", description = "Post | Get" },
                        allowAnonymous = new { type = "boolean" },
                        outputDir = new { type = "string" }
                    },
                    required = new[] { "endpointName" }
                }),
                ToolDef("stellarnet_scaffold_db_entity", "一键生成 IEntityDocument 数据库实体与带 CAS 乐观锁 + DirtyEntityFlusher 的仓储服务类。", new
                {
                    type = "object",
                    properties = new
                    {
                        entityName = new { type = "string" },
                        collectionName = new { type = "string" },
                        outputDir = new { type = "string" }
                    },
                    required = new[] { "entityName" }
                }),

                // 13-14: 代码生成与场景装配
                ToolDef("stellarnet_run_codegen", "触发静态协议、模块、房间组件与网络预制体注册表重新生成（写入 Assets/StellarNetLiteGenerated）。", new { type = "object", properties = new { } }),
                ToolDef("stellarnet_setup_scene_launcher", "在当前 Unity 场景一键装配 StellarNetAppManager + KCP/TCP 传输层节点，或切换打开官方示例场景。", new
                {
                    type = "object",
                    properties = new
                    {
                        transport = new { type = "string", description = "kcp | tcp" },
                        openSampleScene = new { type = "string", description = "可选: StateSyncDemo | LockstepDemo" }
                    }
                }),

                // 15-18: 多端联调、纯 C# 控制台服务端运维、导出与构建、审计日志
                ToolDef("stellarnet_multiplay_control", "控制同进程 Editor Multi-Play（start/stop/status/set_network/add_client），支持 1 Server + N Clients 与弱网模拟。", new
                {
                    type = "object",
                    properties = new
                    {
                        action = new { type = "string", description = "start | stop | status | set_network | add_client" },
                        clientCount = new { type = "integer" },
                        latencyMs = new { type = "integer" },
                        jitterMs = new { type = "integer" },
                        packetLossPercent = new { type = "number" }
                    },
                    required = new[] { "action" }
                }),
                ToolDef("stellarnet_console_server_control", "运维纯 C# .NET 8 控制台服务端（launch 启动本地控制台服 | status 查询 :18090 状态 | reload_config 触发配置热更 | hotfix 推送热更 DLL）。", new
                {
                    type = "object",
                    properties = new
                    {
                        action = new { type = "string", description = "launch | status | reload_config | hotfix" },
                        adminPort = new { type = "integer" },
                        dllPath = new { type = "string" }
                    },
                    required = new[] { "action" }
                }),
                ToolDef("stellarnet_export_server", "导出独立 .NET 8 无头服务端工程（含 ServerHost、ServerHotfix、Config 与 Dockerfile），或一键构建多开示例 .exe。", new
                {
                    type = "object",
                    properties = new
                    {
                        outputDir = new { type = "string" },
                        buildSample = new { type = "string", description = "可选: StateSyncDemo | LockstepDemo" }
                    }
                }),
                ToolDef("stellarnet_get_audit_log", "获取最近 MCP 工具调用审计日志。", new
                {
                    type = "object",
                    properties = new { limit = new { type = "integer" } }
                })
            };
        }

        private static object ToolDef(string name, string description, object inputSchema) => new { name, description, inputSchema };

        #endregion

        #region ==================== MCP Resources & Prompts ====================

        private static object[] BuildResourceDefinitions()
        {
            return new object[]
            {
                new { uri = "stellarnet://docs/skill", name = "StellarNet 2.0 Master Skill Guide", mimeType = "text/markdown", description = "AI 自主使用 StellarNet 2.0 开发多人游戏的完整规范与路线图" },
                new { uri = "stellarnet://docs/server-db", name = "Server & Database Guide", mimeType = "text/markdown", description = "纯 C# 控制台服、MySQL/MongoDB/InMemory 数据库连接与 HTTP 新增接口指南" },
                new { uri = "stellarnet://config/netconfig", name = "Runtime NetConfig JSON", mimeType = "application/json", description = "当前项目 netconfig.json 网络配置" },
                new { uri = "stellarnet://protocols/catalog", name = "Protocol & Module Catalog", mimeType = "application/json", description = "当前工程全部网络协议、模块与房间组件清单" }
            };
        }

        private static async Task<object> ReadResourceAsync(string uri, CancellationToken ct)
        {
            return await RunOnMainThreadAsync<object>(() =>
            {
                string pkgRoot = ServerExporter.ResolvePackageRootPath();
                if (uri == "stellarnet://docs/skill")
                {
                    string p = Path.Combine(pkgRoot, "Skills~", "SKILL.md");
                    return new { uri, mimeType = "text/markdown", text = File.Exists(p) ? File.ReadAllText(p) : "SKILL.md not found" };
                }
                if (uri == "stellarnet://docs/server-db")
                {
                    string p = Path.GetFullPath(Path.Combine(pkgRoot, "..", "..", "Docs", "ServerAndDatabaseGuide.md"));
                    return new { uri, mimeType = "text/markdown", text = File.Exists(p) ? File.ReadAllText(p) : "Guide not found" };
                }
                if (uri == "stellarnet://config/netconfig")
                {
                    NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
                    return new { uri, mimeType = "application/json", text = JsonConvert.SerializeObject(cfg, Formatting.Indented) };
                }
                if (uri == "stellarnet://protocols/catalog")
                {
                    return new { uri, mimeType = "application/json", text = JsonConvert.SerializeObject(ListProtocolsInternal(), Formatting.Indented) };
                }
                return new { uri, mimeType = "text/plain", text = "Unknown resource URI: " + uri };
            }, ct).ConfigureAwait(false);
        }

        private static object[] BuildPromptDefinitions()
        {
            return new object[]
            {
                new
                {
                    name = "create_multiplayer_feature",
                    description = "从零规划并实现一个完整的多人联机功能模块（自动生成协议、服务端逻辑、客户端逻辑并执行 Codegen + Multi-Play 验证）",
                    arguments = new[] { new { name = "featureName", description = "功能名称，如 Inventory / MatchArena", required = true }, new { name = "syncMode", description = "StateSync | Lockstep | Http", required = true } }
                },
                new
                {
                    name = "add_http_api_with_db",
                    description = "在服务端新增一个带鉴权、幂等防重与 CAS 乐观锁落库的 HTTP 弱联网接口，并在 Unity 客户端接入调用",
                    arguments = new[] { new { name = "endpointName", description = "接口名称，如 ClaimDailyQuest", required = true } }
                },
                new
                {
                    name = "deploy_and_hotfix_server",
                    description = "导出纯 C# .NET 8 无头服务端并验证零断线热更新与配置热重载",
                    arguments = Array.Empty<object>()
                }
            };
        }

        private static object BuildPromptContent(string name, JObject args)
        {
            string feature = args["featureName"]?.Value<string>() ?? "NewFeature";
            string syncMode = args["syncMode"]?.Value<string>() ?? "StateSync";
            string endpoint = args["endpointName"]?.Value<string>() ?? "CustomAction";

            string text;
            if (name == "add_http_api_with_db")
            {
                text = $"请使用 StellarNet 2.0 MCP 工具完成以下任务：\n" +
                       $"1. 调用 `stellarnet_scaffold_db_entity` 生成持久化实体（若需要新表）。\n" +
                       $"2. 调用 `stellarnet_scaffold_http_endpoint` 生成 `{endpoint}` 接口代码。\n" +
                       $"3. 完善服务端路由逻辑，使用 `CompareAndSwapAsync` 保证并发安全。\n" +
                       $"4. 调用 `stellarnet_diagnose_setup` 验证项目健康度。";
            }
            else if (name == "deploy_and_hotfix_server")
            {
                text = "请使用 StellarNet 2.0 MCP 工具完成服务端部署与热更闭环：\n" +
                       "1. 调用 `stellarnet_run_codegen` 确保所有协议静态注册表最新。\n" +
                       "2. 调用 `stellarnet_export_server` 导出独立 .NET 8 服务端。\n" +
                       "3. 调用 `stellarnet_console_server_control` (action='status') 检查服务端健康，并用 action='hotfix' 零断线推送热更 DLL。";
            }
            else
            {
                text = $"请作为 StellarNet 2.0 资深联机架构师，使用内置 MCP 工具从零实现多人功能 `{feature}` (同步模式: `{syncMode}`)：\n" +
                       $"1. 先调用 `stellarnet_inspect_project` 和 `stellarnet_list_protocols` 了解现有协议与模块。\n" +
                       $"2. 根据 `{syncMode}` 调用 `stellarnet_scaffold_room_component` / `stellarnet_scaffold_module` / `stellarnet_scaffold_http_endpoint` 生成脚手架。\n" +
                       $"3. 调用 `stellarnet_run_codegen` 刷新静态注册表。\n" +
                       $"4. 调用 `stellarnet_multiplay_control` 启动同进程多客户端验证联机收发与弱网表现。";
            }

            return new
            {
                description = "StellarNet 2.0 Expert Workflow Prompt",
                messages = new[] { new { role = "user", content = new { type = "text", text } } }
            };
        }

        #endregion

        #region ==================== Tool Execution ====================

        private static async Task<object> ExecuteToolAsync(string toolName, JObject args, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            return await RunOnMainThreadAsync<object>(() =>
            {
                if (!CheckPermission(toolName, out string deniedReason))
                {
                    sw.Stop();
                    StellarNetMcpAuditLog.Record(toolName, allowed: false, success: false, sw.ElapsedMilliseconds, deniedReason);
                    return new { success = false, denied = true, error = deniedReason };
                }

                try
                {
                    object result = DispatchToolOnMainThread(toolName, args);
                    sw.Stop();
                    StellarNetMcpAuditLog.Record(toolName, allowed: true, success: true, sw.ElapsedMilliseconds, "OK");
                    return result;
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    StellarNetMcpAuditLog.Record(toolName, allowed: true, success: false, sw.ElapsedMilliseconds, ex.Message);
                    return new { success = false, error = ex.Message };
                }
            }, ct).ConfigureAwait(false);
        }

        private static bool CheckPermission(string toolName, out string reason)
        {
            bool isWriteTool = toolName != "stellarnet_inspect_project"
                && toolName != "stellarnet_diagnose_setup"
                && toolName != "stellarnet_list_protocols"
                && toolName != "stellarnet_list_modules_components"
                && toolName != "stellarnet_list_net_prefabs"
                && toolName != "stellarnet_get_config"
                && toolName != "stellarnet_get_audit_log";

            if (StellarNetMcpSettings.ReadOnlyMode && isWriteTool)
            {
                reason = $"当前处于 ReadOnly 只读模式，已拒绝写入/控制工具: {toolName}";
                return false;
            }

            if (toolName == "stellarnet_run_codegen" && !StellarNetMcpSettings.AllowCodeGen) { reason = "权限未开启: AllowCodeGen"; return false; }
            if (toolName.StartsWith("stellarnet_scaffold_", StringComparison.Ordinal) && !StellarNetMcpSettings.AllowScaffold) { reason = "权限未开启: AllowScaffold"; return false; }
            if (toolName == "stellarnet_update_config" && !StellarNetMcpSettings.AllowConfigWrite) { reason = "权限未开启: AllowConfigWrite"; return false; }
            if (toolName == "stellarnet_multiplay_control" && !StellarNetMcpSettings.AllowMultiPlay) { reason = "权限未开启: AllowMultiPlay"; return false; }
            if (toolName == "stellarnet_export_server" && !StellarNetMcpSettings.AllowServerExport) { reason = "权限未开启: AllowServerExport"; return false; }
            if (toolName == "stellarnet_console_server_control" && !StellarNetMcpSettings.AllowBuildAndConsole) { reason = "权限未开启: AllowBuildAndConsole"; return false; }

            reason = string.Empty;
            return true;
        }

        private static object DispatchToolOnMainThread(string toolName, JObject args)
        {
            switch (toolName)
            {
                case "stellarnet_inspect_project":
                {
                    NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync();
                    return new
                    {
                        success = true,
                        unityVersion = Application.unityVersion,
                        activeScene = EditorSceneManager.GetActiveScene().path,
                        isPlaying = EditorApplication.isPlaying,
                        netConfig = cfg,
                        diagnostics = StellarNetCodeScaffolder.DiagnoseProject(),
                        multiPlay = new { isRunning = SharedMultiPlaySession.IsRunning, clientCount = SharedMultiPlaySession.Clients.Count }
                    };
                }

                case "stellarnet_diagnose_setup":
                    return new { success = true, diagnostics = StellarNetCodeScaffolder.DiagnoseProject() };

                case "stellarnet_list_protocols":
                    return ListProtocolsInternal();

                case "stellarnet_list_modules_components":
                    return ListModulesAndComponentsInternal();

                case "stellarnet_list_net_prefabs":
                {
                    string[] guids = AssetDatabase.FindAssets("t:Prefab");
                    var prefabs = guids.Select(AssetDatabase.GUIDToAssetPath)
                        .Where(p => p.Contains("NetPrefabs", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    return new { success = true, count = prefabs.Count, prefabs };
                }

                case "stellarnet_get_config":
                {
                    NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
                    string dbPath = ServerExporter.ResolveProjectDatabaseConfigPath(forWrite: false);
                    DatabaseConfig dbCfg = File.Exists(dbPath) ? JsonConvert.DeserializeObject<DatabaseConfig>(File.ReadAllText(dbPath)) : new DatabaseConfig();
                    return new { success = true, netConfig = cfg, databaseConfig = dbCfg, databaseConfigPath = dbPath };
                }

                case "stellarnet_update_config":
                {
                    NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
                    if (args["ip"] != null) cfg.Ip = args["ip"].Value<string>();
                    if (args["port"] != null) cfg.Port = (ushort)Mathf.Clamp(args["port"].Value<int>(), 1, 65535);
                    if (args["tickRate"] != null) cfg.TickRate = Mathf.Clamp(args["tickRate"].Value<int>(), 10, 120);
                    if (args["maxConnections"] != null) cfg.MaxConnections = Mathf.Max(1, args["maxConnections"].Value<int>());

                    string cfgPath = Path.Combine(Application.streamingAssetsPath, "NetConfig", "netconfig.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(cfgPath));
                    File.WriteAllText(cfgPath, JsonConvert.SerializeObject(cfg, Formatting.Indented));

                    if (args["dbProvider"] != null || args["dbConnectionString"] != null || args["dbName"] != null)
                    {
                        string dbReadPath = ServerExporter.ResolveProjectDatabaseConfigPath(forWrite: false);
                        string dbWritePath = ServerExporter.ResolveProjectDatabaseConfigPath(forWrite: true);
                        DatabaseConfig dbCfg = File.Exists(dbReadPath) ? JsonConvert.DeserializeObject<DatabaseConfig>(File.ReadAllText(dbReadPath)) : new DatabaseConfig();
                        if (args["dbProvider"] != null && Enum.TryParse(args["dbProvider"].Value<string>(), true, out DatabaseProviderType pt)) dbCfg.Provider = pt;
                        if (args["dbConnectionString"] != null) dbCfg.ConnectionString = args["dbConnectionString"].Value<string>();
                        if (args["dbName"] != null) dbCfg.DatabaseName = args["dbName"].Value<string>();
                        Directory.CreateDirectory(Path.GetDirectoryName(dbWritePath));
                        File.WriteAllText(dbWritePath, JsonConvert.SerializeObject(dbCfg, Formatting.Indented));
                    }

                    AssetDatabase.Refresh();
                    return new { success = true, message = "配置已更新至工程 StreamingAssets/NetConfig", netConfig = cfg };
                }

                case "stellarnet_scaffold_protocol":
                {
                    var fields = new List<(string, string)>();
                    if (args["fields"] is JArray arr)
                    {
                        foreach (var item in arr)
                        {
                            string t = item["type"]?.Value<string>() ?? "string";
                            string n = item["name"]?.Value<string>() ?? "Field";
                            fields.Add((t, n));
                        }
                    }
                    var r = StellarNetCodeScaffolder.ScaffoldProtocol(
                        args["protocolName"]?.Value<string>(),
                        args["scope"]?.Value<string>() ?? "Room",
                        args["direction"]?.Value<string>() ?? "C2S",
                        args["msgId"]?.Value<int>() ?? 0,
                        fields,
                        args["outputDir"]?.Value<string>() ?? "Assets/Scripts/StellarNet/Protocols");
                    return new { success = r.Success, message = r.Message, files = r.CreatedFiles };
                }

                case "stellarnet_scaffold_module":
                {
                    var r = StellarNetCodeScaffolder.ScaffoldGlobalModule(
                        args["moduleName"]?.Value<string>(),
                        args["outputDir"]?.Value<string>() ?? "Assets/Scripts/StellarNet/Modules");
                    return new { success = r.Success, message = r.Message, files = r.CreatedFiles };
                }

                case "stellarnet_scaffold_room_component":
                {
                    var r = StellarNetCodeScaffolder.ScaffoldRoomComponent(
                        args["featureName"]?.Value<string>(),
                        args["syncMode"]?.Value<string>() ?? "StateSync",
                        args["outputDir"]?.Value<string>() ?? "Assets/Scripts/StellarNet/Rooms");
                    return new { success = r.Success, message = r.Message, files = r.CreatedFiles };
                }

                case "stellarnet_scaffold_http_endpoint":
                {
                    var r = StellarNetCodeScaffolder.ScaffoldHttpEndpoint(
                        args["route"]?.Value<string>(),
                        args["endpointName"]?.Value<string>(),
                        args["method"]?.Value<string>() ?? "Post",
                        args["allowAnonymous"]?.Value<bool>() ?? false,
                        args["outputDir"]?.Value<string>() ?? "Assets/Scripts/StellarNet/HttpEndpoints");
                    return new { success = r.Success, message = r.Message, files = r.CreatedFiles };
                }

                case "stellarnet_scaffold_db_entity":
                {
                    var r = StellarNetCodeScaffolder.ScaffoldDbEntity(
                        args["entityName"]?.Value<string>(),
                        args["collectionName"]?.Value<string>() ?? string.Empty,
                        args["outputDir"]?.Value<string>() ?? "Assets/Scripts/StellarNet/Persistence");
                    return new { success = r.Success, message = r.Message, files = r.CreatedFiles };
                }

                case "stellarnet_run_codegen":
                {
                    LiteProtocolScanner.ForceRun();
                    NetPrefabScanner.ManualRun();
                    return new { success = true, message = "协议、模块、房间组件与网络预制体静态注册表已全部重新生成" };
                }

                case "stellarnet_setup_scene_launcher":
                {
                    string openScene = args["openSampleScene"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(openScene))
                    {
                        string path = StellarNetSampleBuilder.FindScenePath(openScene);
                        if (string.IsNullOrEmpty(path)) return new { success = false, error = "未找到场景: " + openScene };
                        EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                        return new { success = true, message = "已打开场景: " + path };
                    }
                    var r = StellarNetCodeScaffolder.SetupCurrentSceneLauncher(args["transport"]?.Value<string>() ?? "kcp");
                    return new { success = r.Success, message = r.Message };
                }

                case "stellarnet_multiplay_control":
                    return HandleMultiPlayControl(args);

                case "stellarnet_console_server_control":
                    return HandleConsoleServerControl(args);

                case "stellarnet_export_server":
                {
                    string buildSample = args["buildSample"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(buildSample))
                    {
                        bool ok = StellarNetSampleBuilder.BuildSampleBySceneName(buildSample, buildSample, out string exe);
                        return new { success = ok, exePath = exe };
                    }

                    LiteProtocolScanner.ForceRun();
                    var opts = ServerExportOptions.LoadSaved();
                    string outputDir = args["outputDir"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(outputDir)) opts.OutputDirectory = outputDir;
                    string bizDirs = args["businessSourceDirs"]?.Value<string>();
                    if (bizDirs != null) opts.BusinessSourceDirs = bizDirs;
                    string target = args["businessTarget"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(target))
                    {
                        var prof = ServerExporter.LoadProjectServerProfile();
                        prof.EnableHotfix = string.Equals(target, "hotfix", StringComparison.OrdinalIgnoreCase);
                        ServerExporter.SaveProjectServerProfile(prof);
                    }
                    string rid = args["targetRuntime"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(rid)) opts.TargetRuntime = rid;

                    bool publish = args["publish"]?.Value<bool>() ?? false;
                    if (publish)
                    {
                        string services = args["services"]?.Value<string>() ?? "all";
                        string transport = args["transport"]?.Value<string>() ?? "kcp";
                        bool ok = StellarNetSampleBuilder.BuildOnDemandConsoleServer(opts, services, transport, out string pubMsg);
                        return new { success = ok, outputDirectory = opts.OutputDirectory, message = pubMsg };
                    }

                    ServerExportResult res = ServerExporter.ExportServerProject(opts);
                    return new
                    {
                        success = res.Success,
                        outputDirectory = res.OutputDirectory,
                        exportedBusinessFiles = res.ExportedBusinessFiles,
                        exportedGeneratedFiles = res.ExportedGeneratedFiles,
                        skippedUnityFiles = res.SkippedUnityFiles,
                        message = res.Message
                    };
                }

                case "stellarnet_get_audit_log":
                {
                    int limit = args["limit"]?.Value<int>() ?? 30;
                    return new { success = true, entries = StellarNetMcpAuditLog.GetSnapshot(limit) };
                }

                default:
                    return new { success = false, error = $"Unknown MCP tool: {toolName}" };
            }
        }

        private static object HandleMultiPlayControl(JObject args)
        {
            string action = (args["action"]?.Value<string>() ?? "status").ToLowerInvariant();
            if (action == "start")
            {
                int count = Mathf.Clamp(args["clientCount"]?.Value<int>() ?? 2, 1, 8);
                SharedMultiPlaySession.Start(count);
            }
            else if (action == "stop")
            {
                SharedMultiPlaySession.Stop();
            }
            else if (action == "add_client")
            {
                SharedMultiPlaySession.AddClient();
            }
            else if (action == "set_network")
            {
                if (SharedMultiPlaySession.NetworkProfile != null)
                {
                    if (args["latencyMs"] != null) SharedMultiPlaySession.NetworkProfile.OneWayLatencyMs = args["latencyMs"].Value<int>();
                    if (args["jitterMs"] != null) SharedMultiPlaySession.NetworkProfile.JitterMs = args["jitterMs"].Value<int>();
                    if (args["packetLossPercent"] != null) SharedMultiPlaySession.NetworkProfile.PacketLossRate = args["packetLossPercent"].Value<float>() / 100f;
                }
            }

            return new
            {
                success = true,
                isRunning = SharedMultiPlaySession.IsRunning,
                clientCount = SharedMultiPlaySession.Clients.Count,
                latencyMs = SharedMultiPlaySession.NetworkProfile != null ? SharedMultiPlaySession.NetworkProfile.OneWayLatencyMs : 0,
                jitterMs = SharedMultiPlaySession.NetworkProfile != null ? SharedMultiPlaySession.NetworkProfile.JitterMs : 0
            };
        }

        private static object HandleConsoleServerControl(JObject args)
        {
            string action = (args["action"]?.Value<string>() ?? "status").ToLowerInvariant();
            int adminPort = args["adminPort"]?.Value<int>() ?? 18090;

            if (action == "launch")
            {
                bool ok = StellarNetSampleBuilder.LaunchPureCSharpConsoleServer(out string info);
                return new { success = ok, message = info };
            }

            using (var wc = new WebClient { Encoding = Encoding.UTF8 })
            {
                if (action == "status")
                {
                    string json = wc.DownloadString($"http://127.0.0.1:{adminPort}/admin/status");
                    return new { success = true, serverStatus = JObject.Parse(json) };
                }
                if (action == "reload_config")
                {
                    string resp = wc.UploadString($"http://127.0.0.1:{adminPort}/admin/reload-config", "POST", "{}");
                    return new { success = true, response = resp };
                }
                if (action == "hotfix")
                {
                    string dllPath = args["dllPath"]?.Value<string>() ?? string.Empty;
                    wc.Headers[HttpRequestHeader.ContentType] = "application/json";
                    string resp = wc.UploadString($"http://127.0.0.1:{adminPort}/admin/hotfix", "POST", JsonConvert.SerializeObject(new { dllPath }));
                    return new { success = true, response = resp };
                }
            }

            return new { success = false, error = "Unsupported action: " + action };
        }

        private static object ListProtocolsInternal()
        {
            var netMsgs = new List<object>();
            var httpRoutes = new List<object>();

            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch { continue; }
                foreach (Type t in types)
                {
                    var netAttr = (NetMsgAttribute)Attribute.GetCustomAttribute(t, typeof(NetMsgAttribute));
                    if (netAttr != null)
                    {
                        netMsgs.Add(new { id = netAttr.Id, name = t.Name, fullName = t.FullName, scope = netAttr.Scope.ToString(), dir = netAttr.Dir.ToString() });
                    }
                    var httpAttr = (HttpRouteAttribute)Attribute.GetCustomAttribute(t, typeof(HttpRouteAttribute));
                    if (httpAttr != null)
                    {
                        httpRoutes.Add(new { route = httpAttr.Route, method = httpAttr.Method.ToString(), allowAnonymous = httpAttr.AllowAnonymous, requestType = t.FullName });
                    }
                }
            }

            return new { success = true, netProtocolCount = netMsgs.Count, httpRouteCount = httpRoutes.Count, netProtocols = netMsgs, httpRoutes };
        }

        private static object ListModulesAndComponentsInternal()
        {
            var serverMods = new List<object>();
            var clientMods = new List<object>();
            var roomComps = new List<object>();

            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch { continue; }
                foreach (Type t in types)
                {
                    var sm = (ServerModuleAttribute)Attribute.GetCustomAttribute(t, typeof(ServerModuleAttribute));
                    if (sm != null) serverMods.Add(new { name = sm.Name, displayName = sm.DisplayName, type = t.FullName });
                    var cm = (ClientModuleAttribute)Attribute.GetCustomAttribute(t, typeof(ClientModuleAttribute));
                    if (cm != null) clientMods.Add(new { name = cm.Name, displayName = cm.DisplayName, type = t.FullName });
                    var rc = (RoomComponentAttribute)Attribute.GetCustomAttribute(t, typeof(RoomComponentAttribute));
                    if (rc != null) roomComps.Add(new { id = rc.Id, name = rc.Name, displayName = rc.DisplayName, type = t.FullName });
                }
            }

            return new { success = true, serverModules = serverMods, clientModules = clientMods, roomComponents = roomComps };
        }

        private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
        {
            if (req.InputStream == null) return string.Empty;
            using (var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload, Formatting.Indented));
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            resp.OutputStream.Close();
        }

        #endregion
    }
}
#endif
