using System;
using System.IO;
using System.Threading;
using Newtonsoft.Json;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// 配置热更新校验结果。
    /// </summary>
    public readonly struct ConfigValidationResult
    {
        public bool IsValid { get; }
        public string ErrorMessage { get; }

        private ConfigValidationResult(bool isValid, string errorMessage)
        {
            IsValid = isValid;
            ErrorMessage = errorMessage ?? string.Empty;
        }

        public static ConfigValidationResult Ok() => new ConfigValidationResult(true, string.Empty);
        public static ConfigValidationResult Fail(string error) => new ConfigValidationResult(false, error);
    }

    /// <summary>
    /// 线程安全的不可变快照配置热更新存储（零 UnityEngine 依赖）。
    /// 支持：
    /// 1) FileSystemWatcher 自动监听 + 防抖
    /// 2) 显式 Reload() 手动触发（供 CLI / HTTP 管理接口调用）
    /// 3) 解析或业务校验失败时自动拒绝并保留旧快照（零脏读）
    /// </summary>
    public sealed class HotReloadableConfigStore<TConfig> : IDisposable where TConfig : class, new()
    {
        private readonly string _filePath;
        private readonly Func<TConfig, ConfigValidationResult> _validator;
        private readonly int _debounceMs;
        private readonly object _reloadLock = new object();

        private TConfig _current;
        private int _version;
        private FileSystemWatcher _watcher;
        private Timer _debounceTimer;
        private bool _disposed;

        /// <summary>
        /// 当前生效的不可变配置快照（无锁读取）。
        /// </summary>
        public TConfig Current => Volatile.Read(ref _current);

        /// <summary>
        /// 配置递增版本号（每次成功热更 +1）。
        /// </summary>
        public int Version => Volatile.Read(ref _version);

        /// <summary>
        /// 监听的配置文件完整路径。
        /// </summary>
        public string FilePath => _filePath;

        /// <summary>
        /// 最近一次热更失败原因（成功时为空）。
        /// </summary>
        public string LastError { get; private set; } = string.Empty;

        /// <summary>
        /// 热更成功回调（参数：新配置、新版本号）。
        /// </summary>
        public event Action<TConfig, int> OnReloaded;

        /// <summary>
        /// 热更被拒绝回调（参数：失败原因）。
        /// </summary>
        public event Action<string> OnReloadFailed;

        public HotReloadableConfigStore(
            string filePath,
            TConfig initialConfig = null,
            Func<TConfig, ConfigValidationResult> validator = null,
            bool enableFileWatch = true,
            int debounceMs = 150)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("配置文件路径不能为空", nameof(filePath));
            }

            _filePath = Path.GetFullPath(filePath);
            _validator = validator;
            _debounceMs = Math.Max(20, debounceMs);
            _current = initialConfig ?? new TConfig();
            _version = 1;

            if (File.Exists(_filePath))
            {
                TryReload(out _);
            }

            if (enableFileWatch)
            {
                StartWatcher();
            }
        }

        /// <summary>
        /// 手动从磁盘重新加载并原子切换配置快照。
        /// 解析或校验失败时保持旧快照不变。
        /// </summary>
        public bool TryReload(out string error)
        {
            lock (_reloadLock)
            {
                if (_disposed)
                {
                    error = "ConfigStore 已释放";
                    return false;
                }

                if (!File.Exists(_filePath))
                {
                    error = $"配置文件不存在: {_filePath}";
                    RecordFailure(error);
                    return false;
                }

                string json;
                try
                {
                    json = ReadAllTextShared(_filePath);
                }
                catch (Exception ex)
                {
                    error = $"读取配置文件失败: {ex.Message}";
                    RecordFailure(error);
                    return false;
                }

                if (string.IsNullOrWhiteSpace(json))
                {
                    error = "配置文件内容为空，已保留旧配置";
                    RecordFailure(error);
                    return false;
                }

                TConfig parsed;
                try
                {
                    parsed = JsonConvert.DeserializeObject<TConfig>(json);
                }
                catch (Exception ex)
                {
                    error = $"JSON 解析失败，已回滚保留旧配置: {ex.Message}";
                    RecordFailure(error);
                    return false;
                }

                if (parsed == null)
                {
                    error = "JSON 反序列化结果为 null，已回滚保留旧配置";
                    RecordFailure(error);
                    return false;
                }

                if (_validator != null)
                {
                    ConfigValidationResult validation = _validator(parsed);
                    if (!validation.IsValid)
                    {
                        error = $"配置校验不通过，已回滚保留旧配置: {validation.ErrorMessage}";
                        RecordFailure(error);
                        return false;
                    }
                }

                Interlocked.Exchange(ref _current, parsed);
                int newVersion = Interlocked.Increment(ref _version);
                LastError = string.Empty;
                error = string.Empty;

                NetLogger.LogInfo("ConfigHotReload", $"配置热更成功: File:{Path.GetFileName(_filePath)}, Version:{newVersion}");
                OnReloaded?.Invoke(parsed, newVersion);
                return true;
            }
        }

        private void StartWatcher()
        {
            string directory = Path.GetDirectoryName(_filePath);
            string fileName = Path.GetFileName(_filePath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
            {
                return;
            }

            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _debounceTimer = new Timer(state => TryReload(out _), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(directory, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };

            _watcher.Changed += HandleFileEvent;
            _watcher.Created += HandleFileEvent;
            _watcher.Renamed += HandleFileEvent;
        }

        private void HandleFileEvent(object sender, FileSystemEventArgs e)
        {
            if (_disposed) return;
            _debounceTimer?.Change(_debounceMs, Timeout.Infinite);
        }

        private void RecordFailure(string error)
        {
            LastError = error;
            NetLogger.LogWarning("ConfigHotReload", error);
            OnReloadFailed?.Invoke(error);
        }

        private static string ReadAllTextShared(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                return reader.ReadToEnd();
            }
        }

        public void Dispose()
        {
            lock (_reloadLock)
            {
                if (_disposed) return;
                _disposed = true;

                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Changed -= HandleFileEvent;
                    _watcher.Created -= HandleFileEvent;
                    _watcher.Renamed -= HandleFileEvent;
                    _watcher.Dispose();
                    _watcher = null;
                }

                _debounceTimer?.Dispose();
                _debounceTimer = null;
            }
        }
    }
}
