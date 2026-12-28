using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;
#if UNITY_5_3_OR_NEWER
using UnityEngine.Networking;
#endif

namespace StellarNet.Lite.HttpWeakNet.Client
{
    /// <summary>
    /// 进程内直连弱联网传输层（用于 Unity Editor 联调与自动化测试，零端口占用）。
    /// </summary>
    public sealed class InMemoryHttpTransportClient : IHttpTransportClient
    {
        private readonly HttpWeakNetRouter _router;

        public InMemoryHttpTransportClient(HttpWeakNetRouter router)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
        }

        public Task<HttpResponseEnvelope> SendRawAsync(HttpRequestEnvelope request, CancellationToken ct = default)
        {
            return _router.DispatchAsync(request, ct);
        }
    }

    /// <summary>
    /// 基于标准 System.Net.Http.HttpClient 的弱联网传输层（适用于 .NET 8 客户端与压测机器人）。
    /// </summary>
    public sealed class DotNetHttpTransportClient : IHttpTransportClient, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly string _baseUrl;

        public DotNetHttpTransportClient(string baseUrl, TimeSpan? timeout = null)
        {
            _baseUrl = (baseUrl ?? string.Empty).TrimEnd('/');
            _httpClient = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
        }

        public async Task<HttpResponseEnvelope> SendRawAsync(HttpRequestEnvelope request, CancellationToken ct = default)
        {
            string url = $"{_baseUrl}{(request.Route.StartsWith("/") ? request.Route : "/" + request.Route)}";
            var httpMethod = request.Method switch
            {
                HttpMethodType.Get => HttpMethod.Get,
                HttpMethodType.Put => HttpMethod.Put,
                HttpMethodType.Delete => HttpMethod.Delete,
                _ => HttpMethod.Post
            };

            using (var msg = new HttpRequestMessage(httpMethod, url))
            {
                if (!string.IsNullOrEmpty(request.BearerToken))
                {
                    msg.Headers.TryAddWithoutValidation("Authorization", $"Bearer {request.BearerToken}");
                }

                if (!string.IsNullOrEmpty(request.IdempotencyKey))
                {
                    msg.Headers.TryAddWithoutValidation("X-Idempotency-Key", request.IdempotencyKey);
                }

                if (request.Method != HttpMethodType.Get && !string.IsNullOrEmpty(request.BodyJson))
                {
                    msg.Content = new StringContent(request.BodyJson, Encoding.UTF8, "application/json");
                }

                HttpResponseMessage resp = await _httpClient.SendAsync(msg, ct).ConfigureAwait(false);
                string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                HttpResponseEnvelope envelope = JsonConvert.DeserializeObject<HttpResponseEnvelope>(text);
                return envelope ?? new HttpResponseEnvelope
                {
                    StatusCode = (int)resp.StatusCode,
                    Success = resp.IsSuccessStatusCode,
                    BodyJson = text
                };
            }
        }

        public void Dispose() => _httpClient.Dispose();
    }

#if UNITY_5_3_OR_NEWER
    /// <summary>
    /// 基于 UnityWebRequest 的弱联网传输层（支持 WebGL / Android / iOS / PC）。
    /// </summary>
    public sealed class UnityWebRequestHttpTransportClient : IHttpTransportClient
    {
        private readonly string _baseUrl;
        private readonly int _timeoutSeconds;

        public UnityWebRequestHttpTransportClient(string baseUrl, int timeoutSeconds = 10)
        {
            _baseUrl = (baseUrl ?? string.Empty).TrimEnd('/');
            _timeoutSeconds = Math.Max(1, timeoutSeconds);
        }

        public async Task<HttpResponseEnvelope> SendRawAsync(HttpRequestEnvelope request, CancellationToken ct = default)
        {
            string url = $"{_baseUrl}{(request.Route.StartsWith("/") ? request.Route : "/" + request.Route)}";
            string method = request.Method.ToString().ToUpperInvariant();

            using (var webReq = new UnityWebRequest(url, method))
            {
                webReq.timeout = _timeoutSeconds;
                webReq.downloadHandler = new DownloadHandlerBuffer();

                if (request.Method != HttpMethodType.Get && !string.IsNullOrEmpty(request.BodyJson))
                {
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(request.BodyJson);
                    webReq.uploadHandler = new UploadHandlerRaw(bodyBytes);
                    webReq.SetRequestHeader("Content-Type", "application/json; charset=utf-8");
                }

                if (!string.IsNullOrEmpty(request.BearerToken))
                {
                    webReq.SetRequestHeader("Authorization", $"Bearer {request.BearerToken}");
                }

                if (!string.IsNullOrEmpty(request.IdempotencyKey))
                {
                    webReq.SetRequestHeader("X-Idempotency-Key", request.IdempotencyKey);
                }

                UnityWebRequestAsyncOperation op = webReq.SendWebRequest();
                while (!op.isDone)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                }

                if (webReq.result == UnityWebRequest.Result.ConnectionError ||
                    webReq.result == UnityWebRequest.Result.DataProcessingError)
                {
                    return new HttpResponseEnvelope
                    {
                        StatusCode = 0,
                        Success = false,
                        ErrorCode = -1,
                        ErrorMessage = webReq.error ?? "Network error"
                    };
                }

                string text = webReq.downloadHandler != null ? webReq.downloadHandler.text : string.Empty;
                HttpResponseEnvelope envelope = string.IsNullOrWhiteSpace(text)
                    ? null
                    : JsonConvert.DeserializeObject<HttpResponseEnvelope>(text);

                return envelope ?? new HttpResponseEnvelope
                {
                    StatusCode = (int)webReq.responseCode,
                    Success = webReq.responseCode >= 200 && webReq.responseCode < 300,
                    BodyJson = text
                };
            }
        }
    }
#endif

    /// <summary>
    /// 弱联网客户端高级门面。
    /// 提供强类型 async/await 调用、Token 托管、自动幂等键生成与指数退避重试。
    /// </summary>
    public sealed class StellarNetHttpClient
    {
        private readonly IHttpTransportClient _transport;

        public string BearerToken { get; set; } = string.Empty;
        public int MaxRetries { get; set; } = 2;
        public int BaseRetryDelayMs { get; set; } = 150;

        public StellarNetHttpClient(IHttpTransportClient transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        public Task<HttpResult<TResp>> GetAsync<TResp>(string route, bool autoRetry = true, CancellationToken ct = default)
        {
            return SendAsync<object, TResp>(route, null, HttpMethodType.Get, autoRetry, null, ct);
        }

        public Task<HttpResult<TResp>> PostAsync<TReq, TResp>(
            string route,
            TReq request,
            bool autoRetry = true,
            string idempotencyKey = null,
            CancellationToken ct = default)
        {
            return SendAsync<TReq, TResp>(route, request, HttpMethodType.Post, autoRetry, idempotencyKey, ct);
        }

        public async Task<HttpResult<TResp>> SendAsync<TReq, TResp>(
            string route,
            TReq request,
            HttpMethodType method = HttpMethodType.Post,
            bool autoRetry = true,
            string idempotencyKey = null,
            CancellationToken ct = default)
        {
            // 非 GET 且启用重试时自动分配统一幂等键，保证断网重发不会重复执行业务。
            string effectiveIdempKey = !string.IsNullOrEmpty(idempotencyKey)
                ? idempotencyKey
                : (method != HttpMethodType.Get && autoRetry ? Guid.NewGuid().ToString("N") : string.Empty);

            var envelope = new HttpRequestEnvelope
            {
                Route = route,
                Method = method,
                BearerToken = BearerToken,
                IdempotencyKey = effectiveIdempKey,
                BodyJson = request == null ? string.Empty : JsonConvert.SerializeObject(request),
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            int attempts = autoRetry ? Math.Max(1, MaxRetries + 1) : 1;
            HttpResponseEnvelope lastResp = null;

            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    lastResp = await _transport.SendRawAsync(envelope, ct).ConfigureAwait(false);
                    bool transientFailure = !lastResp.Success && (lastResp.StatusCode == 0 || lastResp.StatusCode >= 500);
                    if (!transientFailure || attempt == attempts - 1)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastResp = new HttpResponseEnvelope
                    {
                        StatusCode = 0,
                        Success = false,
                        ErrorCode = -1,
                        ErrorMessage = ex.Message
                    };
                    if (attempt == attempts - 1) break;
                }

                await Task.Delay(BaseRetryDelayMs * (1 << attempt), ct).ConfigureAwait(false);
            }

            if (lastResp == null)
            {
                return HttpResult<TResp>.Fail(0, -1, "无响应");
            }

            if (!lastResp.Success)
            {
                return HttpResult<TResp>.Fail(lastResp.StatusCode, lastResp.ErrorCode, lastResp.ErrorMessage);
            }

            TResp data = string.IsNullOrWhiteSpace(lastResp.BodyJson)
                ? default
                : JsonConvert.DeserializeObject<TResp>(lastResp.BodyJson);
            return HttpResult<TResp>.Ok(data, lastResp.ServerTimestampUtcMs);
        }
    }
}
