using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StellarNet.Lite.HttpWeakNet.Shared
{
    /// <summary>
    /// HTTP 请求方法类型。
    /// </summary>
    public enum HttpMethodType : byte
    {
        Get = 0,
        Post = 1,
        Put = 2,
        Delete = 3
    }

    /// <summary>
    /// 弱联网 HTTP 路由声明特性（可被编辑器静态扫描与 MCP 工具直接识别）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class HttpRouteAttribute : Attribute
    {
        public string Route { get; }
        public HttpMethodType Method { get; }
        public bool AllowAnonymous { get; set; }

        public HttpRouteAttribute(string route, HttpMethodType method = HttpMethodType.Post, bool allowAnonymous = false)
        {
            Route = route ?? string.Empty;
            Method = method;
            AllowAnonymous = allowAnonymous;
        }
    }

    /// <summary>
    /// 统一 HTTP 请求信封（屏蔽 UnityWebRequest / HttpClient / InMemory 差异）。
    /// </summary>
    [Serializable]
    public sealed class HttpRequestEnvelope
    {
        public string Route = string.Empty;
        public HttpMethodType Method = HttpMethodType.Post;
        public string BearerToken = string.Empty;
        public string IdempotencyKey = string.Empty;
        public string BodyJson = string.Empty;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 统一 HTTP 响应信封。
    /// </summary>
    [Serializable]
    public sealed class HttpResponseEnvelope
    {
        public int StatusCode = 200;
        public bool Success = true;
        public int ErrorCode;
        public string ErrorMessage = string.Empty;
        public string BodyJson = string.Empty;
        public long ServerTimestampUtcMs;
    }

    /// <summary>
    /// 客户端强类型 HTTP 调用结果。
    /// </summary>
    public sealed class HttpResult<TResp>
    {
        public bool Success { get; }
        public int StatusCode { get; }
        public int ErrorCode { get; }
        public string ErrorMessage { get; }
        public TResp Data { get; }
        public long ServerTimestampUtcMs { get; }

        public HttpResult(bool success, int statusCode, int errorCode, string errorMessage, TResp data, long serverTimestampUtcMs)
        {
            Success = success;
            StatusCode = statusCode;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage ?? string.Empty;
            Data = data;
            ServerTimestampUtcMs = serverTimestampUtcMs;
        }

        public static HttpResult<TResp> Ok(TResp data, long serverTs = 0)
            => new HttpResult<TResp>(true, 200, 0, string.Empty, data, serverTs);

        public static HttpResult<TResp> Fail(int statusCode, int errorCode, string errorMessage)
            => new HttpResult<TResp>(false, statusCode, errorCode, errorMessage, default, 0);
    }

    /// <summary>
    /// 弱联网业务异常（自动映射为统一 ErrorCode 与 HTTP 状态码）。
    /// </summary>
    public sealed class HttpBusinessException : Exception
    {
        public int StatusCode { get; }
        public int ErrorCode { get; }

        public HttpBusinessException(int errorCode, string message, int statusCode = 400)
            : base(message)
        {
            ErrorCode = errorCode;
            StatusCode = statusCode;
        }
    }

    /// <summary>
    /// 弱联网底层发送传输抽象。
    /// </summary>
    public interface IHttpTransportClient
    {
        Task<HttpResponseEnvelope> SendRawAsync(HttpRequestEnvelope request, CancellationToken ct = default);
    }
}
