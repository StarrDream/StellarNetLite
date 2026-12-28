using System;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// 日志级别。
    /// </summary>
    public enum NetLogLevel : byte
    {
        Info = 0,
        Warning = 1,
        Error = 2,
        None = 3
    }

    /// <summary>
    /// 运行时日志输出接收器抽象。
    /// Unity 下由 UnityNetLogSink 接入 UnityEngine.Debug；纯 .NET 服务端默认输出到控制台。
    /// </summary>
    public interface INetLogSink
    {
        void Log(NetLogLevel level, string module, string message, string roomId, string sessionId, string extraContext);
    }

    /// <summary>
    /// 纯 .NET 默认控制台日志接收器。
    /// </summary>
    public sealed class ConsoleNetLogSink : INetLogSink
    {
        public void Log(NetLogLevel level, string module, string message, string roomId, string sessionId, string extraContext)
        {
            string levelTag = level switch
            {
                NetLogLevel.Error => "ERROR",
                NetLogLevel.Warning => "WARN",
                _ => "INFO"
            };
            string roomStr = string.IsNullOrEmpty(roomId) ? "-" : roomId;
            string sessionStr = string.IsNullOrEmpty(sessionId) ? "-" : sessionId;
            string contextStr = string.IsNullOrEmpty(extraContext) ? string.Empty : $" | {extraContext}";
            string line = $"[{DateTime.UtcNow:HH:mm:ss.fff}][{levelTag}][{module}] [Room:{roomStr}][Session:{sessionStr}] {message}{contextStr}";

            if (level == NetLogLevel.Error)
            {
                Console.Error.WriteLine(line);
            }
            else
            {
                Console.WriteLine(line);
            }
        }
    }

    /// <summary>
    /// 统一输出运行时日志（零 UnityEngine 依赖）。
    /// </summary>
    public static class NetLogger
    {
        private static INetLogSink _sink = new ConsoleNetLogSink();

        /// <summary>
        /// 最低输出级别（默认为 Info）。
        /// </summary>
        public static NetLogLevel MinLevel { get; set; } = NetLogLevel.Info;

        /// <summary>
        /// 设置当前运行时日志接收器。
        /// </summary>
        public static void SetSink(INetLogSink sink)
        {
            if (sink == null)
            {
                return;
            }

            _sink = sink;
        }

        /// <summary>
        /// 输出普通流程日志。
        /// </summary>
        public static void LogInfo(string module, string message, string roomId = "-", string sessionId = "-", string extraContext = "")
        {
            if (MinLevel > NetLogLevel.Info)
            {
                return;
            }

            _sink.Log(NetLogLevel.Info, module, message, roomId, sessionId, extraContext);
        }

        /// <summary>
        /// 输出非致命告警日志。
        /// </summary>
        public static void LogWarning(string module, string message, string roomId = "-", string sessionId = "-", string extraContext = "")
        {
            if (MinLevel > NetLogLevel.Warning)
            {
                return;
            }

            _sink.Log(NetLogLevel.Warning, module, message, roomId, sessionId, extraContext);
        }

        /// <summary>
        /// 输出致命或非法状态日志。
        /// </summary>
        public static void LogError(string module, string message, string roomId = "-", string sessionId = "-", string extraContext = "")
        {
            if (MinLevel > NetLogLevel.Error)
            {
                return;
            }

            _sink.Log(NetLogLevel.Error, module, message, roomId, sessionId, extraContext);
        }
    }
}
