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
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace StellarNet.Lite.Editor.Mcp
{
    /// <summary>
    /// StellarNet 2.0 内置现代化 MCP Server（仅绑定 127.0.0.1）。
    /// 支持标准 MCP Streamable HTTP JSON-RPC 2.0 (POST /mcp) 与简洁 REST 调试端点 (GET /health, GET /tools, POST /tool/{name})。
    /// 所有 Unity Editor API 调用通过主线程队列安全调度，支持域重载自动平滑重启。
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

        public static bool IsRunning
        {
            get
            {
                lock (LifecycleLock)
                {
                    return _listener != null && _listener.IsListening;
                }
            }
        }

        public static int ActivePort => _activePort;
        public static string LastError { get; private set; } = string.Empty;
        public static EditorMultiPlaySession MultiPlaySession => SharedMultiPlaySession;

        static StellarNetMcpServer()
        {
            EditorApplication.update += PumpMainThreadQueue;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += OnEditorQuitting;

            if (StellarNetMcpSettings.AutoStart)
            {
                Start();
            }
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
                if (_listener != null && _listener.IsListening)
                {
                    return true;
                }

                int port = StellarNetMcpSettings.Port;
                try
                {
                    var listener = new HttpListener();
                    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    listener.Start();

                    _listener = listener;
                    _activePort = port;
                    _startedUtc = DateTime.UtcNow;
                    _cts = new CancellationTokenSource();
                    LastError = string.Empty;

                    CancellationToken token = _cts.Token;
                    Task.Run(() => ListenLoopAsync(listener, token), token);
                    NetLogger.LogInfo("StellarNetMCP", $"MCP Server 已启动: http://127.0.0.1:{port}/mcp (Health: /health)");
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    NetLogger.LogWarning("StellarNetMCP", $"启动 MCP Server 失败 (Port:{port}): {ex.Message}");
                    return false;
                }
            }
        }

        public static void Stop()
        {
            lock (LifecycleLock)
            {
                if (_cts != null)
                {
                    _cts.Cancel();
                    _cts.Dispose();
                    _cts = null;
                }

                if (_listener != null)
                {
                    try
                    {
                        if (_listener.IsListening) _listener.Stop();
                        _listener.Close();
                    }
                    catch { }
                    _listener = null;
                }
            }
        }

        public static bool Restart()
        {
            Stop();
            return Start();
        }

        private static void PumpMainThreadQueue()
        {
            int processed = 0;
            while (processed < 32 && MainThreadQueue.TryDequeue(out Action action))
            {
                processed++;
                try
                {
                    action?.Invoke();
                }
                catch (Exception ex)
                {
                    NetLogger.LogError("StellarNetMCP", $"主线程任务异常: {ex.Message}");
                }
            }
        }

        private static Task<T> RunOnMainThreadAsync<T>(Func<T> func, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainThreadQueue.Enqueue(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        private static async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
            }
        }

        private static async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
            string method = ctx.Request.HttpMethod.ToUpperInvariant();

            try
            {
                if (method == "GET" && (path == "/health" || path == ""))
                {
                    var health = await RunOnMainThreadAsync(() => new
                    {
                        status = "ok",
                        service = "StellarNetMCP",
                        version = "2.0.0-alpha.1",
                        unityVersion = Application.unityVersion,
                        projectName = Application.productName,
                        port = _activePort,
                        uptimeSeconds = (int)(DateTime.UtcNow - _startedUtc).TotalSeconds,
                        readOnlyMode = StellarNetMcpSettings.ReadOnlyMode,
                        multiPlayRunning = SharedMultiPlaySession.IsRunning,
                        mcpEndpoint = $"http://127.0.0.1:{_activePort}/mcp"
                    }, ct).ConfigureAwait(false);

                    await WriteJsonAsync(ctx.Response, 200, health).ConfigureAwait(false);
                    return;
                }

                if (method == "GET" && path == "/tools")
                {
                    await WriteJsonAsync(ctx.Response, 200, new { tools = BuildToolDefinitions() }).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path.StartsWith("/tool/", StringComparison.Ordinal))
                {
                    string toolName = path.Substring("/tool/".Length).Trim();
                    string body = await ReadBodyAsync(ctx.Request).ConfigureAwait(false);
                    JObject args = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
                    object result = await ExecuteToolWithAuditAsync(toolName, args, ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx.Response, 200, result).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path == "/mcp")
                {
                    string body = await ReadBodyAsync(ctx.Request).ConfigureAwait(false);
                    JObject rpc = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
                    object rpcResp = await HandleJsonRpcAsync(rpc, ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx.Response, 200, rpcResp).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(ctx.Response, 404, new { error = $"Unknown route: {method} {path}" }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message }).ConfigureAwait(false);
            }
        }

        private static async Task<object> HandleJsonRpcAsync(JObject rpc, CancellationToken ct)
        {
            JToken idToken = rpc["id"];
            string rpcMethod = rpc.Value<string>("method") ?? string.Empty;
            JObject rpcParams = rpc["params"] as JObject ?? new JObject();

            if (rpcMethod == "initialize")
            {
                return new
                {
                    jsonrpc = "2.0",
                    id = idToken,
                    result = new
                    {
                        protocolVersion = "2024-11-05",
                        serverInfo = new { name = "stellarnet-mcp", version = "2.0.0-alpha.1" },
                        capabilities = new
                        {
                            tools = new { listChanged = false },
                            resources = new { subscribe = false, listChanged = false }
                        }
                    }
                };
            }

            if (rpcMethod == "notifications/initialized" || rpcMethod == "ping")
            {
                return new { jsonrpc = "2.0", id = idToken, result = new { } };
            }

            if (rpcMethod == "tools/list")
            {
                return new
                {
                    jsonrpc = "2.0",
                    id = idToken,
                    result = new { tools = BuildToolDefinitions() }
                };
            }

            if (rpcMethod == "tools/call")
            {
                string toolName = rpcParams.Value<string>("name") ?? string.Empty;
                JObject args = rpcParams["arguments"] as JObject ?? new JObject();
                object toolResult = await ExecuteToolWithAuditAsync(toolName, args, ct).ConfigureAwait(false);
                string text = JsonConvert.SerializeObject(toolResult, Formatting.Indented);

                return new
                {
                    jsonrpc = "2.0",
                    id = idToken,
                    result = new
                    {
                        content = new[] { new { type = "text", text } },
                        isError = false
                    }
                };
            }

            if (rpcMethod == "resources/list")
            {
                return new
                {
                    jsonrpc = "2.0",
                    id = idToken,
                    result = new
                    {
                        resources = new[]
                        {
                            new { uri = "stellarnet://project/overview", name = "StellarNet Project Overview", mimeType = "application/json" },
                            new { uri = "stellarnet://protocols", name = "Registered NetMsg & HttpRoute Protocols", mimeType = "application/json" },
                            new { uri = "stellarnet://config", name = "Current NetConfig", mimeType = "application/json" },
                            new { uri = "stellarnet://audit-log", name = "MCP Audit Log", mimeType = "application/json" }
                        }
                    }
                };
            }

            if (rpcMethod == "resources/read")
            {
                string uri = rpcParams.Value<string>("uri") ?? string.Empty;
                object data = uri switch
                {
                    "stellarnet://project/overview" => await ExecuteToolWithAuditAsync("stellarnet_inspect_project", new JObject(), ct).ConfigureAwait(false),
                    "stellarnet://protocols" => await ExecuteToolWithAuditAsync("stellarnet_list_protocols", new JObject(), ct).ConfigureAwait(false),
                    "stellarnet://config" => await ExecuteToolWithAuditAsync("stellarnet_get_config", new JObject(), ct).ConfigureAwait(false),
                    "stellarnet://audit-log" => await ExecuteToolWithAuditAsync("stellarnet_get_audit_log", new JObject(), ct).ConfigureAwait(false),
                    _ => new { error = $"Unknown resource uri: {uri}" }
                };

                return new
                {
                    jsonrpc = "2.0",
                    id = idToken,
                    result = new
                    {
                        contents = new[]
                        {
                            new
                            {
                                uri,
                                mimeType = "application/json",
                                text = JsonConvert.SerializeObject(data, Formatting.Indented)
                            }
                        }
                    }
                };
            }

            return new
            {
                jsonrpc = "2.0",
                id = idToken,
                error = new { code = -32601, message = $"Method not found: {rpcMethod}" }
            };
        }

        private static Task<object> ExecuteToolWithAuditAsync(string toolName, JObject args, CancellationToken ct)
        {
            return RunOnMainThreadAsync<object>(() =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    if (!CheckPermission(toolName, out string deniedReason))
                    {
                        StellarNetMcpAuditLog.Record(toolName, false, false, sw.ElapsedMilliseconds, deniedReason);
                        return new { success = false, error = deniedReason };
                    }

                    object result = ExecuteToolOnMainThread(toolName, args);
                    StellarNetMcpAuditLog.Record(toolName, true, true, sw.ElapsedMilliseconds, "ok");
                    return result;
                }
                catch (Exception ex)
                {
                    StellarNetMcpAuditLog.Record(toolName, true, false, sw.ElapsedMilliseconds, ex.Message);
                    return new { success = false, error = ex.Message };
                }
            }, ct);
        }

        private static bool CheckPermission(string toolName, out string reason)
        {
            reason = string.Empty;
            bool isMutating = toolName == "stellarnet_run_codegen" ||
                              toolName == "stellarnet_scaffold_protocol" ||
                              toolName == "stellarnet_export_server";

            if (isMutating && StellarNetMcpSettings.ReadOnlyMode)
            {
                reason = $"MCP 当前处于只读模式 (ReadOnlyMode=true)，已拦截写入工具: {toolName}";
                return false;
            }

            switch (toolName)
            {
                case "stellarnet_run_codegen" when !StellarNetMcpSettings.AllowCodeGen:
                    reason = "AllowCodeGen 已禁用"; return false;
                case "stellarnet_scaffold_protocol" when !StellarNetMcpSettings.AllowScaffold:
                    reason = "AllowScaffold 已禁用"; return false;
                case "stellarnet_multiplay_control" when !StellarNetMcpSettings.AllowMultiPlay:
                    reason = "AllowMultiPlay 已禁用"; return false;
                case "stellarnet_export_server" when !StellarNetMcpSettings.AllowServerExport:
                    reason = "AllowServerExport 已禁用"; return false;
                default:
                    return true;
            }
        }

        private static object ExecuteToolOnMainThread(string toolName, JObject args)
        {
            switch (toolName)
            {
                case "stellarnet_inspect_project":
                    return InspectProject();
                case "stellarnet_list_protocols":
                    return ListProtocols(args.Value<string>("filter") ?? string.Empty);
                case "stellarnet_list_modules_components":
                    return ListModulesAndComponents();
                case "stellarnet_get_config":
                    return new { success = true, root = NetConfigLoader.LoadRuntimeRootSync().ToString(), config = NetConfigLoader.LoadRuntimeConfigSync() };
                case "stellarnet_run_codegen":
                    LiteProtocolScanner.ForceRun();
                    if (args.Value<bool?>("includePrefabs") == true)
                    {
                        NetPrefabScanner.ManualRun();
                    }
                    return new { success = true, message = "协议与组件静态代码生成已触发完成" };
                case "stellarnet_scaffold_protocol":
                    return ScaffoldProtocol(args);
                case "stellarnet_multiplay_control":
                    return ControlMultiPlay(args);
                case "stellarnet_export_server":
                {
                    string outDir = args.Value<string>("outputDirectory");
                    if (string.IsNullOrWhiteSpace(outDir))
                    {
                        outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Build", "StellarNetServer"));
                    }
                    ServerExportResult res = ServerExporter.ExportServerProject(outDir);
                    return new { success = res.Success, outputDirectory = res.OutputDirectory, message = res.Message };
                }
                case "stellarnet_get_audit_log":
                    int limit = args.Value<int?>("limit") ?? 30;
                    return new { success = true, entries = StellarNetMcpAuditLog.GetSnapshot(limit) };
                default:
                    return new { success = false, error = $"未知 StellarNet MCP 工具: {toolName}" };
            }
        }

        private static object InspectProject()
        {
            string pkgRoot = ServerExporter.ResolvePackageRootPath();
            bool generatedExists = Directory.Exists(Path.Combine(Application.dataPath, "StellarNetLiteGenerated"));
            int protocolCount = TypeCache.GetTypesWithAttribute<NetMsgAttribute>().Count;
            int httpRouteCount = TypeCache.GetTypesWithAttribute<HttpRouteAttribute>().Count;
            int roomComponentCount = TypeCache.GetTypesWithAttribute<RoomComponentAttribute>().Count;
            int serverModuleCount = TypeCache.GetTypesWithAttribute<ServerModuleAttribute>().Count;
            int clientModuleCount = TypeCache.GetTypesWithAttribute<ClientModuleAttribute>().Count;

            return new
            {
                success = true,
                unityVersion = Application.unityVersion,
                packageId = "com.starrdream.stellarnet",
                packageVersion = "2.0.0-alpha.1",
                packageRoot = pkgRoot,
                generatedDirectoryExists = generatedExists,
                syncModesSupported = new[] { "HttpWeakNet", "StateSync2.0", "Lockstep" },
                persistenceProviders = new[] { "InMemory", "MySQL", "MongoDB" },
                counts = new
                {
                    protocols = protocolCount,
                    httpRoutes = httpRouteCount,
                    roomComponents = roomComponentCount,
                    serverModules = serverModuleCount,
                    clientModules = clientModuleCount
                },
                multiPlay = new
                {
                    isRunning = SharedMultiPlaySession.IsRunning,
                    clientCount = SharedMultiPlaySession.Clients.Count
                }
            };
        }

        private static object ListProtocols(string filter)
        {
            var netMsgs = TypeCache.GetTypesWithAttribute<NetMsgAttribute>()
                .Select(t =>
                {
                    NetMsgAttribute attr = t.GetCustomAttribute<NetMsgAttribute>();
                    return new
                    {
                        id = attr.Id,
                        name = t.Name,
                        fullName = t.FullName,
                        scope = attr.Scope.ToString(),
                        dir = attr.Dir.ToString(),
                        allowUnauthenticated = attr.AllowUnauthenticated
                    };
                })
                .Where(x => string.IsNullOrEmpty(filter) || x.fullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.id)
                .ToList();

            var httpRoutes = TypeCache.GetTypesWithAttribute<HttpRouteAttribute>()
                .Select(t =>
                {
                    HttpRouteAttribute attr = t.GetCustomAttribute<HttpRouteAttribute>();
                    return new
                    {
                        route = attr.Route,
                        method = attr.Method.ToString(),
                        allowAnonymous = attr.AllowAnonymous,
                        name = t.Name,
                        fullName = t.FullName
                    };
                })
                .ToList();

            return new { success = true, netMsgCount = netMsgs.Count, httpRouteCount = httpRoutes.Count, netMsgs, httpRoutes };
        }

        private static object ListModulesAndComponents()
        {
            var serverModules = TypeCache.GetTypesWithAttribute<ServerModuleAttribute>()
                .Select(t => new { name = t.Name, fullName = t.FullName })
                .OrderBy(x => x.name).ToList();
            var clientModules = TypeCache.GetTypesWithAttribute<ClientModuleAttribute>()
                .Select(t => new { name = t.Name, fullName = t.FullName })
                .OrderBy(x => x.name).ToList();
            var roomComponents = TypeCache.GetTypesWithAttribute<RoomComponentAttribute>()
                .Select(t => new { name = t.Name, fullName = t.FullName, id = t.GetCustomAttribute<RoomComponentAttribute>()?.Id ?? 0 })
                .OrderBy(x => x.id).ToList();
            var featureBridges = TypeCache.GetTypesDerivedFrom<IRuntimeFeatureBridge>()
                .Where(t => !t.IsAbstract && t.IsClass)
                .Select(t => t.FullName)
                .OrderBy(x => x).ToList();

            return new { success = true, serverModules, clientModules, roomComponents, featureBridges };
        }

        private static object ScaffoldProtocol(JObject args)
        {
            string className = (args.Value<string>("className") ?? string.Empty).Trim();
            int msgId = args.Value<int?>("msgId") ?? 0;
            string scope = args.Value<string>("scope") ?? "Room";
            string dir = args.Value<string>("dir") ?? "C2S";
            string ns = args.Value<string>("namespace") ?? "Game.Shared.Protocol";
            string outputFolder = args.Value<string>("outputFolder") ?? "Assets/Scripts/Network/Protocols";

            if (string.IsNullOrEmpty(className) || msgId <= 0)
            {
                return new { success = false, error = "需要提供合法的 className 和正整数 msgId" };
            }

            string fullDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", outputFolder));
            Directory.CreateDirectory(fullDir);
            string filePath = Path.Combine(fullDir, $"{className}.cs");
            if (File.Exists(filePath))
            {
                return new { success = false, error = $"文件已存在: {filePath}" };
            }

            string code = $@"using StellarNet.Lite.Shared.Core;

namespace {ns}
{{
    [NetMsg({msgId}, NetScope.{scope}, NetDir.{dir})]
    public sealed class {className}
    {{
        // TODO: Add protocol fields
    }}
}}
";
            File.WriteAllText(filePath, code, Encoding.UTF8);
            AssetDatabase.Refresh();
            return new { success = true, filePath = filePath.Replace("\\", "/") };
        }

        private static object ControlMultiPlay(JObject args)
        {
            string action = (args.Value<string>("action") ?? "status").ToLowerInvariant();
            if (action == "start")
            {
                int clients = args.Value<int?>("clientCount") ?? 3;
                int tickRate = args.Value<int?>("tickRate") ?? 60;
                int latencyMs = args.Value<int?>("latencyMs") ?? 0;
                SharedMultiPlaySession.Start(clients, tickRate, latencyMs);
            }
            else if (action == "stop")
            {
                SharedMultiPlaySession.Stop();
            }
            else if (action == "set_profile" && SharedMultiPlaySession.NetworkProfile != null)
            {
                if (args["latencyMs"] != null) SharedMultiPlaySession.NetworkProfile.OneWayLatencyMs = args.Value<int>("latencyMs");
                if (args["jitterMs"] != null) SharedMultiPlaySession.NetworkProfile.JitterMs = args.Value<int>("jitterMs");
                if (args["lossRate"] != null) SharedMultiPlaySession.NetworkProfile.PacketLossRate = args.Value<float>("lossRate");
            }

            return new
            {
                success = true,
                isRunning = SharedMultiPlaySession.IsRunning,
                serverSessions = SharedMultiPlaySession.Server?.App?.Sessions.Count ?? 0,
                serverRooms = SharedMultiPlaySession.Server?.App?.Rooms.Count ?? 0,
                clients = SharedMultiPlaySession.Clients.Select(c => new
                {
                    clientId = c.ClientId,
                    connected = c.IsConnected,
                    state = c.App?.State.ToString() ?? "Stopped",
                    roomId = c.App?.CurrentRoom?.RoomId ?? "-"
                }).ToList()
            };
        }

        private static object[] BuildToolDefinitions()
        {
            return new object[]
            {
                new { name = "stellarnet_inspect_project", description = "Inspect StellarNet 2.0 package version, supported sync modes, protocol/module counts, and Multi-Play status.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "stellarnet_list_protocols", description = "List all [NetMsg] and [HttpRoute] protocols in the Unity project.", inputSchema = new { type = "object", properties = new { filter = new { type = "string", description = "Optional case-insensitive substring filter." } } } },
                new { name = "stellarnet_list_modules_components", description = "List all [ServerModule], [ClientModule], [RoomComponent], and IRuntimeFeatureBridge types.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "stellarnet_get_config", description = "Read the active StellarNet runtime NetConfig.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "stellarnet_run_codegen", description = "Run LiteProtocolScanner (and optionally NetPrefabScanner) to regenerate static registries.", inputSchema = new { type = "object", properties = new { includePrefabs = new { type = "boolean" } } } },
                new { name = "stellarnet_scaffold_protocol", description = "Generate a new [NetMsg] protocol C# file in Assets/.", inputSchema = new { type = "object", required = new[] { "className", "msgId" }, properties = new { className = new { type = "string" }, msgId = new { type = "integer" }, scope = new { type = "string", @enum = new[] { "Global", "Room" } }, dir = new { type = "string", @enum = new[] { "C2S", "S2C" } }, @namespace = new { type = "string" }, outputFolder = new { type = "string" } } } },
                new { name = "stellarnet_multiplay_control", description = "Start, stop, query, or tune simulated network profile for the in-process Editor Multi-Play session (1 Server + N Clients).", inputSchema = new { type = "object", properties = new { action = new { type = "string", @enum = new[] { "status", "start", "stop", "set_profile" } }, clientCount = new { type = "integer" }, tickRate = new { type = "integer" }, latencyMs = new { type = "integer" }, jitterMs = new { type = "integer" }, lossRate = new { type = "number" } } } },
                new { name = "stellarnet_export_server", description = "Export a standalone .NET 8 headless server solution (ServerHost + ServerHotfix + PersistenceProviders + Dockerfile).", inputSchema = new { type = "object", properties = new { outputDirectory = new { type = "string" } } } },
                new { name = "stellarnet_get_audit_log", description = "Fetch recent StellarNet MCP audit log entries.", inputSchema = new { type = "object", properties = new { limit = new { type = "integer" } } } }
            };
        }

        private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
        {
            if (!req.HasEntityBody) return string.Empty;
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload, Formatting.Indented));
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }
    }
}
#endif
