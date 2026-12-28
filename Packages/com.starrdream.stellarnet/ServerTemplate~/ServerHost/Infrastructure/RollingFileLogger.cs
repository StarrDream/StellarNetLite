using System;
using System.IO;
using System.Linq;
using System.Text;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.ServerHost.Infrastructure
{
    /// <summary>
    /// 商用滚动文件日志接收器（同时输出至控制台 + 按天/按大小切分的磁盘日志文件）。
    /// 支持最大单文件大小滚动切分与历史天数自动清理，线程安全。
    /// </summary>
    public sealed class RollingFileLogSink : INetLogSink, IDisposable
    {
        private readonly string _logDir;
        private readonly long _maxFileBytes;
        private readonly int _retentionDays;
        private readonly bool _alsoWriteConsole;
        private readonly object _lock = new object();

        private string _currentDateKey = string.Empty;
        private int _partIndex;
        private StreamWriter _writer;
        private long _currentFileBytes;
        private bool _disposed;

        public string LogDirectory => _logDir;

        public RollingFileLogSink(
            string logDir,
            long maxFileBytes = 20L * 1024L * 1024L,
            int retentionDays = 14,
            bool alsoWriteConsole = true)
        {
            _logDir = string.IsNullOrWhiteSpace(logDir) ? Path.Combine(AppContext.BaseDirectory, "Logs") : logDir;
            _maxFileBytes = Math.Max(64L * 1024L, maxFileBytes);
            _retentionDays = Math.Max(1, retentionDays);
            _alsoWriteConsole = alsoWriteConsole;

            Directory.CreateDirectory(_logDir);
            RotateIfNeededLocked(DateTime.UtcNow, 0);
            CleanupOldLogsLocked(DateTime.UtcNow);
        }

        public void Log(NetLogLevel level, string module, string message, string roomId, string sessionId, string extraContext)
        {
            DateTime now = DateTime.UtcNow;
            string levelTag = level switch
            {
                NetLogLevel.Error => "ERROR",
                NetLogLevel.Warning => "WARN",
                _ => "INFO"
            };
            string roomStr = string.IsNullOrEmpty(roomId) ? "-" : roomId;
            string sessionStr = string.IsNullOrEmpty(sessionId) ? "-" : sessionId;
            string contextStr = string.IsNullOrEmpty(extraContext) ? string.Empty : $" | {extraContext}";
            string line = $"[{now:yyyy-MM-dd HH:mm:ss.fff}][{levelTag}][{module}] [Room:{roomStr}][Session:{sessionStr}] {message}{contextStr}";

            if (_alsoWriteConsole)
            {
                if (level == NetLogLevel.Error) Console.Error.WriteLine(line);
                else Console.WriteLine(line);
            }

            lock (_lock)
            {
                if (_disposed) return;
                int bytes = Encoding.UTF8.GetByteCount(line) + 2;
                RotateIfNeededLocked(now, bytes);
                _writer?.WriteLine(line);
                _currentFileBytes += bytes;
            }
        }

        private void RotateIfNeededLocked(DateTime nowUtc, int incomingBytes)
        {
            string dateKey = nowUtc.ToString("yyyy-MM-dd");
            bool needNewDate = dateKey != _currentDateKey;
            bool needSizeRoll = _writer != null && (_currentFileBytes + incomingBytes) > _maxFileBytes;

            if (_writer != null && !needNewDate && !needSizeRoll) return;

            try { _writer?.Flush(); _writer?.Dispose(); } catch { }
            _writer = null;

            if (needNewDate)
            {
                _currentDateKey = dateKey;
                _partIndex = 0;
                CleanupOldLogsLocked(nowUtc);
            }
            else if (needSizeRoll)
            {
                _partIndex++;
            }

            string fileName = _partIndex == 0
                ? $"stellarnet-{_currentDateKey}.log"
                : $"stellarnet-{_currentDateKey}.{_partIndex:D3}.log";
            string fullPath = Path.Combine(_logDir, fileName);

            var fs = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _currentFileBytes = fs.Length;
            _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        }

        private void CleanupOldLogsLocked(DateTime nowUtc)
        {
            try
            {
                DateTime cutoff = nowUtc.AddDays(-_retentionDays);
                foreach (string file in Directory.GetFiles(_logDir, "stellarnet-*.log"))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                try { _writer?.Flush(); _writer?.Dispose(); } catch { }
                _writer = null;
            }
        }
    }
}
