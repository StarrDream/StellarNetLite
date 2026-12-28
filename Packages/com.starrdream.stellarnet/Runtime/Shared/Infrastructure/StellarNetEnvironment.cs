using System;
using System.IO;
using System.Threading.Tasks;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// 跨平台运行时环境抽象。
    /// 用于剥离 Shared/Server 对 UnityEngine.Application 和 UnityWebRequest 的直接依赖。
    /// </summary>
    public interface IRuntimeEnvironment
    {
        /// <summary>
        /// 只读配置与流式资源根目录（Unity 中为 streamingAssetsPath，.NET 服务端默认指向程序目录下的 Config）。
        /// </summary>
        string StreamingAssetsPath { get; }

        /// <summary>
        /// 可写持久化数据根目录（Unity 中为 persistentDataPath，.NET 服务端默认指向程序目录下的 Data）。
        /// </summary>
        string PersistentDataPath { get; }

        /// <summary>
        /// 当前平台读取 StreamingAssets 时是否必须使用异步 Web 请求（例如 Android APK）。
        /// </summary>
        bool RequiresAsyncStreamingRead { get; }

        /// <summary>
        /// 异步读取流式文本文件内容。
        /// </summary>
        Task<string> ReadStreamingTextAsync(string pathOrUrl);
    }

    /// <summary>
    /// 默认纯 .NET 运行时环境（适用于独立 .NET 8 服务端、单元测试与 CLI 工具）。
    /// </summary>
    public sealed class DotNetRuntimeEnvironment : IRuntimeEnvironment
    {
        public DotNetRuntimeEnvironment(string streamingAssetsPath = null, string persistentDataPath = null)
        {
            string baseDir = AppContext.BaseDirectory ?? Directory.GetCurrentDirectory();
            StreamingAssetsPath = string.IsNullOrEmpty(streamingAssetsPath)
                ? Path.Combine(baseDir, "StreamingAssets").Replace("\\", "/")
                : streamingAssetsPath.Replace("\\", "/");
            PersistentDataPath = string.IsNullOrEmpty(persistentDataPath)
                ? Path.Combine(baseDir, "Data").Replace("\\", "/")
                : persistentDataPath.Replace("\\", "/");
        }

        public string StreamingAssetsPath { get; }
        public string PersistentDataPath { get; }
        public bool RequiresAsyncStreamingRead => false;

        public Task<string> ReadStreamingTextAsync(string pathOrUrl)
        {
            if (string.IsNullOrEmpty(pathOrUrl) || !File.Exists(pathOrUrl))
            {
                return Task.FromResult(string.Empty);
            }

            return Task.FromResult(File.ReadAllText(pathOrUrl));
        }
    }

    /// <summary>
    /// 全局运行时环境入口。
    /// Unity 环境下由 UnityBridge 启动时自动注入 UnityRuntimeEnvironment；
    /// 独立 .NET 服务端默认使用 DotNetRuntimeEnvironment，也支持启动参数覆盖目录。
    /// </summary>
    public static class StellarNetEnvironment
    {
        private static IRuntimeEnvironment _current = new DotNetRuntimeEnvironment();

        public static IRuntimeEnvironment Current => _current;

        public static string StreamingAssetsPath => _current.StreamingAssetsPath;

        public static string PersistentDataPath => _current.PersistentDataPath;

        public static bool RequiresAsyncStreamingRead => _current.RequiresAsyncStreamingRead;

        public static void SetEnvironment(IRuntimeEnvironment environment)
        {
            if (environment == null)
            {
                return;
            }

            _current = environment;
        }

        public static Task<string> ReadStreamingTextAsync(string pathOrUrl)
        {
            return _current.ReadStreamingTextAsync(pathOrUrl);
        }
    }
}
