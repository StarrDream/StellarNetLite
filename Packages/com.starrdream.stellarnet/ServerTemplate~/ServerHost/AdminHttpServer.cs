using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.ServerHost.Infrastructure;

namespace StellarNet.ServerHost
{
    /// <summary>
    /// 轻量级服务端本地运维 HTTP 接口（默认仅监听 127.0.0.1）。
    /// 供 Unity Editor 一键推送 Hotfix DLL、触发配置热更及查询在线状态。
    /// </summary>
    public sealed class AdminHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly StellarNetServerContext _serverContext;
        private readonly HotfixManager _hotfixManager;
        private readonly HotReloadableConfigStore<NetConfig> _configStore;
        private readonly ServerMetricsRegistry _metrics;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly DateTime _startedUtc = DateTime.UtcNow;
        private Task _listenTask;

        public string Prefix { get; }

        public AdminHttpServer(
            int adminPort,
            StellarNetServerContext serverContext,
            HotfixManager hotfixManager,
            HotReloadableConfigStore<NetConfig> configStore,
            string bindHost = "127.0.0.1",
            ServerMetricsRegistry metrics = null)
        {
            string hostPrefix = bindHost == "0.0.0.0" ? "+" : bindHost;
            Prefix = $"http://{hostPrefix}:{adminPort}/";
            _serverContext = serverContext;
            _hotfixManager = hotfixManager;
            _configStore = configStore;
            _metrics = metrics ?? new ServerMetricsRegistry();
            _listener.Prefixes.Add(Prefix);
        }

        public void Start()
        {
            _listener.Start();
            _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
            NetLogger.LogInfo("AdminHttpServer", $"运维管理接口已启动: {Prefix}admin/status");
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }

                _ = Task.Run(() => HandleRequestAsync(ctx), ct);
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
            string method = ctx.Request.HttpMethod.ToUpperInvariant();

            try
            {
                if (method == "GET" && path == "/healthz")
                {
                    await WriteJsonAsync(ctx.Response, 200, new { status = "alive", uptimeSeconds = (int)_metrics.UptimeSeconds });
                    return;
                }

                if (method == "GET" && path == "/readyz")
                {
                    bool ready = _metrics.IsReady;
                    await WriteJsonAsync(ctx.Response, ready ? 200 : 503, new { status = ready ? "ready" : "draining" });
                    return;
                }

                if (method == "GET" && path == "/metrics")
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(_metrics.ExportPrometheusText());
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                    ctx.Response.OutputStream.Close();
                    return;
                }

                if (method == "GET" && (path == "/admin/status" || path == "/health"))
                {
                    var payload = new
                    {
                        status = _metrics.IsReady ? "ok" : "draining",
                        uptimeSeconds = (int)(DateTime.UtcNow - _startedUtc).TotalSeconds,
                        serverName = _serverContext?.Name ?? "StellarNet-ProfileHost",
                        isRunning = _serverContext?.IsRunning ?? true,
                        sessionCount = _serverContext?.App?.Sessions.Count ?? (_metrics.OnlinePlayersProvider?.Invoke() ?? 0),
                        roomCount = _serverContext?.App?.Rooms.Count ?? (_metrics.ActiveRoomsProvider?.Invoke() ?? 0),
                        configVersion = _configStore?.Version ?? 0,
                        configPort = _configStore?.Current.Port ?? 0,
                        configTickRate = _configStore?.Current.TickRate ?? 0,
                        hotfixVersion = _hotfixManager?.CurrentVersion ?? "N/A",
                        hotfixGeneration = _hotfixManager?.CurrentGeneration ?? 0,
                        previousAlcCollected = _hotfixManager?.IsPreviousAlcCollected ?? true,
                        managedMemoryMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2)
                    };
                    await WriteJsonAsync(ctx.Response, 200, payload);
                    return;
                }

                if (method == "POST" && path == "/admin/reload-config")
                {
                    bool ok = _configStore.TryReload(out string err);
                    await WriteJsonAsync(ctx.Response, ok ? 200 : 400, new
                    {
                        success = ok,
                        configVersion = _configStore.Version,
                        error = err
                    });
                    return;
                }

                if (method == "POST" && path == "/admin/hotfix")
                {
                    if (_hotfixManager == null)
                    {
                        await WriteJsonAsync(ctx.Response, 400, new { success = false, error = "当前服务配置未启用 Core 热更模块 (--services core)" });
                        return;
                    }
                    HotfixSwapResult result;
                    string contentType = ctx.Request.ContentType ?? string.Empty;
                    if (contentType.Contains("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    {
                        using var ms = new MemoryStream();
                        await ctx.Request.InputStream.CopyToAsync(ms);
                        string label = ctx.Request.QueryString["name"] ?? "PushedHotfix";
                        result = _hotfixManager.LoadFromBytes(ms.ToArray(), null, label);
                    }
                    else
                    {
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        string body = await reader.ReadToEndAsync();
                        var req = JsonConvert.DeserializeObject<HotfixPathRequest>(body);
                        result = _hotfixManager.LoadFromFile(req?.DllPath);
                    }

                    await WriteJsonAsync(ctx.Response, result.Success ? 200 : 400, new
                    {
                        success = result.Success,
                        version = result.Version,
                        generation = result.Generation,
                        error = result.Error
                    });
                    return;
                }

                if (method == "POST" && path == "/admin/gc")
                {
                    bool unloaded = _hotfixManager?.ForceCollectAndVerifyUnload() ?? true;
                    await WriteJsonAsync(ctx.Response, 200, new
                    {
                        success = true,
                        previousAlcCollected = unloaded,
                        managedMemoryMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2)
                    });
                    return;
                }

                await WriteJsonAsync(ctx.Response, 404, new { error = $"Unknown endpoint: {method} {path}" });
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message });
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload, Formatting.Indented));
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            response.OutputStream.Close();
        }

        private sealed class HotfixPathRequest
        {
            public string DllPath { get; set; }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                if (_listener.IsListening)
                {
                    _listener.Stop();
                }
                _listener.Close();
            }
            catch
            {
                // Ignore listener shutdown errors.
            }
            _cts.Dispose();
        }
    }
}
