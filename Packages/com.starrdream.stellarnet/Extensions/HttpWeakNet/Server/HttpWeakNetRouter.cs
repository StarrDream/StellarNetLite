using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.HttpWeakNet.Server
{
    /// <summary>
    /// 服务端单次 HTTP 请求上下文。
    /// </summary>
    public sealed class HttpRequestContext
    {
        public string Route { get; set; }
        public HttpMethodType Method { get; set; }
        public string UserId { get; set; } = string.Empty;
        public string BearerToken { get; set; } = string.Empty;
        public string IdempotencyKey { get; set; } = string.Empty;
        public string BodyJson { get; set; } = string.Empty;
        public IReadOnlyDictionary<string, string> Headers { get; set; }
    }

    /// <summary>
    /// HTTP 鉴权验证器（可接入 JWT / SessionToken / Redis）。
    /// </summary>
    public interface IHttpAuthValidator
    {
        Task<(bool IsValid, string UserId, string Error)> ValidateAsync(string bearerToken, CancellationToken ct = default);
    }

    /// <summary>
    /// 弱联网服务端路由器（纯 C#，零 UnityEngine 依赖）。
    /// 支持强类型路由注册、Token 鉴权、Idempotency-Key 幂等防重、统一错误码封装。
    /// 既可由 .NET 8 HttpListener/Kestrel 挂载对外提供 HTTP 服务，也可在 Editor 多端联调与测试中进程内直连。
    /// </summary>
    public sealed class HttpWeakNetRouter
    {
        private sealed class RouteEntry
        {
            public bool AllowAnonymous;
            public Func<HttpRequestContext, CancellationToken, Task<string>> Invoker;
        }

        private sealed class IdempotencyCacheItem
        {
            public HttpResponseEnvelope Response;
            public DateTime ExpiresAtUtc;
        }

        private readonly ConcurrentDictionary<string, RouteEntry> _routes = new ConcurrentDictionary<string, RouteEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IdempotencyCacheItem> _idempotencyCache = new ConcurrentDictionary<string, IdempotencyCacheItem>(StringComparer.Ordinal);
        private readonly TimeSpan _idempotencyTtl;

        public IHttpAuthValidator AuthValidator { get; set; }

        public HttpWeakNetRouter(TimeSpan? idempotencyTtl = null)
        {
            _idempotencyTtl = idempotencyTtl ?? TimeSpan.FromMinutes(5);
        }

        /// <summary>
        /// 注册强类型异步业务路由。
        /// </summary>
        public void Register<TReq, TResp>(
            string route,
            HttpMethodType method,
            Func<HttpRequestContext, TReq, Task<TResp>> handler,
            bool allowAnonymous = false)
        {
            if (string.IsNullOrWhiteSpace(route)) throw new ArgumentException("route 不能为空", nameof(route));
            if (handler == null) throw new ArgumentNullException(nameof(handler));

            string key = BuildRouteKey(method, route);
            _routes[key] = new RouteEntry
            {
                AllowAnonymous = allowAnonymous,
                Invoker = async (ctx, ct) =>
                {
                    TReq req = string.IsNullOrWhiteSpace(ctx.BodyJson)
                        ? default
                        : JsonConvert.DeserializeObject<TReq>(ctx.BodyJson);
                    TResp resp = await handler(ctx, req).ConfigureAwait(false);
                    return resp == null ? "{}" : JsonConvert.SerializeObject(resp);
                }
            };
        }

        /// <summary>
        /// 注册无请求体路由（适用于 GET 查询接口）。
        /// </summary>
        public void RegisterGet<TResp>(
            string route,
            Func<HttpRequestContext, Task<TResp>> handler,
            bool allowAnonymous = false)
        {
            Register<object, TResp>(route, HttpMethodType.Get, (ctx, _) => handler(ctx), allowAnonymous);
        }

        /// <summary>
        /// 分发单次 HTTP 请求（执行鉴权 -> 幂等命中检查 -> 业务处理器 -> 统一响应封包）。
        /// </summary>
        public async Task<HttpResponseEnvelope> DispatchAsync(HttpRequestEnvelope request, CancellationToken ct = default)
        {
            if (request == null)
            {
                return BuildError(400, 4000, "请求信封为空");
            }

            string key = BuildRouteKey(request.Method, request.Route);
            if (!_routes.TryGetValue(key, out RouteEntry entry))
            {
                return BuildError(404, 4040, $"路由不存在: {request.Method} {request.Route}");
            }

            string userId = string.Empty;
            if (!entry.AllowAnonymous)
            {
                if (AuthValidator == null)
                {
                    return BuildError(401, 4010, "服务端未配置 AuthValidator，拒绝受保护路由访问");
                }

                var authResult = await AuthValidator.ValidateAsync(request.BearerToken, ct).ConfigureAwait(false);
                if (!authResult.IsValid)
                {
                    return BuildError(401, 4011, string.IsNullOrEmpty(authResult.Error) ? "鉴权失败" : authResult.Error);
                }

                userId = authResult.UserId ?? string.Empty;
            }

            // 幂等键检查：移动端弱网重试相同 IdempotencyKey 时直接返回缓存结果，防止重复发奖/扣费。
            string idempCacheKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? null
                : $"{key}|{userId}|{request.IdempotencyKey}";

            if (idempCacheKey != null && _idempotencyCache.TryGetValue(idempCacheKey, out IdempotencyCacheItem cached))
            {
                if (DateTime.UtcNow < cached.ExpiresAtUtc)
                {
                    return cached.Response;
                }

                _idempotencyCache.TryRemove(idempCacheKey, out _);
            }

            var context = new HttpRequestContext
            {
                Route = NormalizeRoute(request.Route),
                Method = request.Method,
                UserId = userId,
                BearerToken = request.BearerToken ?? string.Empty,
                IdempotencyKey = request.IdempotencyKey ?? string.Empty,
                BodyJson = request.BodyJson ?? string.Empty,
                Headers = request.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            try
            {
                string respJson = await entry.Invoker(context, ct).ConfigureAwait(false);
                var response = new HttpResponseEnvelope
                {
                    StatusCode = 200,
                    Success = true,
                    ErrorCode = 0,
                    ErrorMessage = string.Empty,
                    BodyJson = respJson,
                    ServerTimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                if (idempCacheKey != null)
                {
                    _idempotencyCache[idempCacheKey] = new IdempotencyCacheItem
                    {
                        Response = response,
                        ExpiresAtUtc = DateTime.UtcNow.Add(_idempotencyTtl)
                    };
                }

                return response;
            }
            catch (HttpBusinessException bizEx)
            {
                return BuildError(bizEx.StatusCode, bizEx.ErrorCode, bizEx.Message);
            }
            catch (Exception ex)
            {
                NetLogger.LogError("HttpWeakNetRouter", $"路由执行异常: {request.Method} {request.Route}, Error:{ex.Message}");
                return BuildError(500, 5000, ex.Message);
            }
        }

        private static HttpResponseEnvelope BuildError(int statusCode, int errorCode, string message)
        {
            return new HttpResponseEnvelope
            {
                StatusCode = statusCode,
                Success = false,
                ErrorCode = errorCode,
                ErrorMessage = message ?? string.Empty,
                BodyJson = string.Empty,
                ServerTimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
        }

        private static string BuildRouteKey(HttpMethodType method, string route)
        {
            return $"{method}:{NormalizeRoute(route)}";
        }

        private static string NormalizeRoute(string route)
        {
            if (string.IsNullOrWhiteSpace(route)) return "/";
            string trimmed = route.Trim();
            if (!trimmed.StartsWith("/", StringComparison.Ordinal)) trimmed = "/" + trimmed;
            if (trimmed.Length > 1 && trimmed.EndsWith("/", StringComparison.Ordinal)) trimmed = trimmed.TrimEnd('/');
            return trimmed;
        }
    }

    /// <summary>
    /// 基于 HttpListener 的轻量级独立 HTTP 宿主（零额外依赖，供 .NET 8 服务端挂载 HttpWeakNetRouter）。
    /// </summary>
    public sealed class HttpWeakNetListenerHost : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly HttpWeakNetRouter _router;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        public string BaseUrl { get; }

        public HttpWeakNetListenerHost(HttpWeakNetRouter router, int port, string host = "127.0.0.1")
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
            BaseUrl = $"http://{host}:{port}/";
            _listener.Prefixes.Add(BaseUrl);
        }

        public void Start()
        {
            _listener.Start();
            Task.Run(() => ListenLoopAsync(_cts.Token));
            NetLogger.LogInfo("HttpWeakNetHost", $"HTTP 弱联网服务端已监听: {BaseUrl}");
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext httpCtx;
                try
                {
                    httpCtx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleHttpContextAsync(httpCtx, ct), ct);
            }
        }

        private async Task HandleHttpContextAsync(HttpListenerContext httpCtx, CancellationToken ct)
        {
            try
            {
                string bodyJson = string.Empty;
                if (httpCtx.Request.HasEntityBody)
                {
                    using (var reader = new StreamReader(httpCtx.Request.InputStream, Encoding.UTF8))
                    {
                        bodyJson = await reader.ReadToEndAsync().ConfigureAwait(false);
                    }
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in httpCtx.Request.Headers.AllKeys)
                {
                    if (!string.IsNullOrEmpty(key))
                    {
                        headers[key] = httpCtx.Request.Headers[key];
                    }
                }

                string authHeader = httpCtx.Request.Headers["Authorization"] ?? string.Empty;
                string token = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? authHeader.Substring("Bearer ".Length).Trim()
                    : authHeader;

                var envelope = new HttpRequestEnvelope
                {
                    Route = httpCtx.Request.Url?.AbsolutePath ?? "/",
                    Method = ParseMethod(httpCtx.Request.HttpMethod),
                    BearerToken = token,
                    IdempotencyKey = httpCtx.Request.Headers["X-Idempotency-Key"] ?? string.Empty,
                    BodyJson = bodyJson,
                    Headers = headers
                };

                HttpResponseEnvelope resp = await _router.DispatchAsync(envelope, ct).ConfigureAwait(false);
                byte[] respBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(resp));
                httpCtx.Response.StatusCode = resp.StatusCode;
                httpCtx.Response.ContentType = "application/json; charset=utf-8";
                httpCtx.Response.ContentLength64 = respBytes.Length;
                await httpCtx.Response.OutputStream.WriteAsync(respBytes, 0, respBytes.Length, ct).ConfigureAwait(false);
                httpCtx.Response.Close();
            }
            catch
            {
                try { httpCtx.Response.StatusCode = 500; httpCtx.Response.Close(); } catch { }
            }
        }

        private static HttpMethodType ParseMethod(string method)
        {
            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)) return HttpMethodType.Get;
            if (string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase)) return HttpMethodType.Put;
            if (string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase)) return HttpMethodType.Delete;
            return HttpMethodType.Post;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                if (_listener.IsListening) _listener.Stop();
                _listener.Close();
            }
            catch { }
            _cts.Dispose();
        }
    }
}
