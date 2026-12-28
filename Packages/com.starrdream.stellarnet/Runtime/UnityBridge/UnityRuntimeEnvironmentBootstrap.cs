using System;
using System.Threading.Tasks;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEngine;
using UnityEngine.Networking;

namespace StellarNet.Lite.Runtime
{
    /// <summary>
    /// Unity 平台运行时环境适配器。
    /// </summary>
    internal sealed class UnityRuntimeEnvironment : IRuntimeEnvironment
    {
        public string StreamingAssetsPath => Application.streamingAssetsPath;

        public string PersistentDataPath => Application.persistentDataPath;

        public bool RequiresAsyncStreamingRead => Application.platform == RuntimePlatform.Android;

        public async Task<string> ReadStreamingTextAsync(string pathOrUrl)
        {
            if (string.IsNullOrEmpty(pathOrUrl))
            {
                NetLogger.LogError("UnityRuntimeEnvironment", "WebRequest 读取失败: url 为空");
                return string.Empty;
            }

            using (var request = UnityWebRequest.Get(pathOrUrl))
            {
                UnityWebRequestAsyncOperation operation = request.SendWebRequest();
                while (!operation.isDone)
                {
                    await Task.Yield();
                }

                if (request.result == UnityWebRequest.Result.ConnectionError ||
                    request.result == UnityWebRequest.Result.ProtocolError)
                {
                    NetLogger.LogError("UnityRuntimeEnvironment", $"WebRequest 读取失败: {request.error}, Url:{pathOrUrl}");
                    return string.Empty;
                }

                return request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
            }
        }
    }

    /// <summary>
    /// Unity 平台日志输出适配器。
    /// </summary>
    internal sealed class UnityNetLogSink : INetLogSink
    {
        public void Log(NetLogLevel level, string module, string message, string roomId, string sessionId, string extraContext)
        {
            string formatted = FormatMessage(level, module, message, roomId, sessionId, extraContext);
            switch (level)
            {
                case NetLogLevel.Error:
                    Debug.LogError(formatted);
                    break;
                case NetLogLevel.Warning:
                    Debug.LogWarning(formatted);
                    break;
                default:
                    Debug.Log(formatted);
                    break;
            }
        }

        private static string FormatMessage(NetLogLevel level, string module, string message, string roomId, string sessionId, string extraContext)
        {
            const int FontSize = 14;
            string levelTag;
            string colorTag;
            switch (level)
            {
                case NetLogLevel.Error:
                    levelTag = "ERROR";
                    colorTag = "#FF0000";
                    break;
                case NetLogLevel.Warning:
                    levelTag = "WARN";
                    colorTag = "#FFFF00";
                    break;
                default:
                    levelTag = "INFO";
                    colorTag = "#FFFFFF";
                    break;
            }

            string roomStr = string.IsNullOrEmpty(roomId) ? "-" : roomId;
            string sessionStr = string.IsNullOrEmpty(sessionId) ? "-" : sessionId;
            string contextStr = string.IsNullOrEmpty(extraContext) ? string.Empty : $" | {extraContext}";
            return $"<color={colorTag}><size={FontSize}><b>[{levelTag}][{module}]</b></size></color> [Room:{roomStr}][Session:{sessionStr}] {message}{contextStr}";
        }
    }

    /// <summary>
    /// Unity 平台主线程调度适配器（桥接至 UnityPlayerLoopDispatcher）。
    /// </summary>
    internal sealed class UnityMainThreadDispatcherAdapter : IMainThreadDispatcher
    {
        public bool IsMainThread => UnityPlayerLoopDispatcher.IsMainThread;
        public void EnsureInstalled() => UnityPlayerLoopDispatcher.EnsureInstalled();
        public void ExecuteOrPost(Action action) => UnityPlayerLoopDispatcher.ExecuteOrPost(action);
        public int RegisterRecurring(Action callback) => UnityPlayerLoopDispatcher.RegisterRecurring(callback);
        public void UnregisterRecurring(int registrationId) => UnityPlayerLoopDispatcher.UnregisterRecurring(registrationId);
    }

    /// <summary>
    /// 在 Unity 运行时及编辑器加载时自动注册 Unity 环境、日志和主线程调度实现。
    /// </summary>
#if UNITY_EDITOR
    [UnityEditor.InitializeOnLoad]
#endif
    public static class UnityRuntimeEnvironmentBootstrap
    {
        static UnityRuntimeEnvironmentBootstrap()
        {
            Install();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void Install()
        {
            StellarNetEnvironment.SetEnvironment(new UnityRuntimeEnvironment());
            NetLogger.SetSink(new UnityNetLogSink());
            MainThreadDispatcher.SetDispatcher(new UnityMainThreadDispatcherAdapter());
        }
    }

    /// <summary>
    /// 纯 C# 网络数学类型与 Unity 数学类型的轻量转换扩展。
    /// </summary>
    public static class NetMathUnityExtensions
    {
        public static NetVector3 ToNet(this Vector3 v) => new NetVector3(v.x, v.y, v.z);
        public static Vector3 ToUnity(this NetVector3 v) => new Vector3(v.X, v.Y, v.Z);
        public static NetQuaternion ToNet(this Quaternion q) => new NetQuaternion(q.x, q.y, q.z, q.w);
        public static Quaternion ToUnity(this NetQuaternion q) => new Quaternion(q.X, q.Y, q.Z, q.W);
    }
}
