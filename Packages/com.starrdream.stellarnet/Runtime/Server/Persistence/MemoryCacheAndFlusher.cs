using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Server.Persistence
{
    /// <summary>
    /// 进程内带 TTL 过期支持的线程安全缓存实现（可无缝替换为 RedisCacheProvider）。
    /// </summary>
    public sealed class MemoryCacheProvider : ICacheProvider
    {
        private sealed class CacheEntry
        {
            public object Value;
            public DateTime? ExpiresAtUtc;
        }

        private readonly ConcurrentDictionary<string, CacheEntry> _entries = new ConcurrentDictionary<string, CacheEntry>(StringComparer.Ordinal);

        public Task<(bool Found, T Value)> TryGetAsync<T>(string key, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key) || !_entries.TryGetValue(key, out CacheEntry entry))
            {
                return Task.FromResult((false, default(T)));
            }

            if (entry.ExpiresAtUtc.HasValue && DateTime.UtcNow >= entry.ExpiresAtUtc.Value)
            {
                _entries.TryRemove(key, out _);
                return Task.FromResult((false, default(T)));
            }

            if (entry.Value is T typed)
            {
                return Task.FromResult((true, typed));
            }

            return Task.FromResult((false, default(T)));
        }

        public Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key)) return Task.CompletedTask;

            DateTime? expires = ttl.HasValue ? DateTime.UtcNow.Add(ttl.Value) : (DateTime?)null;
            _entries[key] = new CacheEntry { Value = value, ExpiresAtUtc = expires };
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string key, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key)) return Task.FromResult(false);
            return Task.FromResult(_entries.TryRemove(key, out _));
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key) || !_entries.TryGetValue(key, out CacheEntry entry))
            {
                return Task.FromResult(false);
            }

            if (entry.ExpiresAtUtc.HasValue && DateTime.UtcNow >= entry.ExpiresAtUtc.Value)
            {
                _entries.TryRemove(key, out _);
                return Task.FromResult(false);
            }

            return Task.FromResult(true);
        }

        public void Dispose()
        {
            _entries.Clear();
        }
    }

    /// <summary>
    /// 写后异步批量落盘器（Write-Behind）。
    /// 房间/业务高频修改实体时仅做 O(1) 标记合并，后台按周期或停服时批量落盘，避免数据库 IO 阻塞房间 Tick。
    /// </summary>
    public sealed class DirtyEntityFlusher<TEntity> : IDisposable
        where TEntity : class, IEntityDocument, new()
    {
        private readonly IRepository<TEntity> _repository;
        private readonly ConcurrentDictionary<string, TEntity> _dirtyMap = new ConcurrentDictionary<string, TEntity>(StringComparer.Ordinal);
        private readonly SemaphoreSlim _flushLock = new SemaphoreSlim(1, 1);
        private Timer _timer;
        private long _totalFlushed;
        private long _totalFailures;
        private bool _disposed;

        public int PendingCount => _dirtyMap.Count;
        public long TotalFlushed => Interlocked.Read(ref _totalFlushed);
        public long TotalFailures => Interlocked.Read(ref _totalFailures);

        public DirtyEntityFlusher(IRepository<TEntity> repository, TimeSpan? autoFlushInterval = null)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            if (autoFlushInterval.HasValue && autoFlushInterval.Value > TimeSpan.Zero)
            {
                _timer = new Timer(
                    _ => _ = FlushAllAsync(),
                    null,
                    autoFlushInterval.Value,
                    autoFlushInterval.Value);
            }
        }

        /// <summary>
        /// 标记实体为脏（同 Id 多次修改自动合并为最新快照，零阻塞）。
        /// </summary>
        public void MarkDirty(TEntity entity)
        {
            if (_disposed || entity == null || string.IsNullOrWhiteSpace(entity.Id)) return;
            _dirtyMap[entity.Id] = entity;
        }

        /// <summary>
        /// 将当前所有脏实体异步批量写入数据库。失败项会重新放回脏队列等待重试。
        /// </summary>
        public async Task<int> FlushAllAsync(CancellationToken ct = default)
        {
            if (_dirtyMap.IsEmpty) return 0;

            await _flushLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var batch = new List<KeyValuePair<string, TEntity>>();
                foreach (string key in _dirtyMap.Keys)
                {
                    if (_dirtyMap.TryRemove(key, out TEntity entity))
                    {
                        batch.Add(new KeyValuePair<string, TEntity>(key, entity));
                    }
                }

                int flushed = 0;
                for (int i = 0; i < batch.Count; i++)
                {
                    KeyValuePair<string, TEntity> item = batch[i];
                    try
                    {
                        await _repository.UpsertAsync(item.Value, ct).ConfigureAwait(false);
                        Interlocked.Increment(ref _totalFlushed);
                        flushed++;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _totalFailures);
                        // 仅当未有更新快照覆盖时放回重试队列。
                        _dirtyMap.TryAdd(item.Key, item.Value);
                        NetLogger.LogError("DirtyEntityFlusher", $"异步落盘失败，已回队重试: Collection:{_repository.CollectionName}, Id:{item.Key}, Error:{ex.Message}");
                    }
                }

                return flushed;
            }
            finally
            {
                _flushLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _flushLock.Dispose();
        }
    }
}
