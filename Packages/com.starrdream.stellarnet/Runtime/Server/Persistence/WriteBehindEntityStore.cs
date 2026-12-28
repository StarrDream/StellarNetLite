using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StellarNet.Lite.Server.Persistence
{
    /// <summary>
    /// 商用高并发防刷资产与 Write-Behind 脏数据缓存落库封装。
    /// 解决两大生产级痛点：
    /// 1) 按实体主键哈希分段加锁 + CAS 乐观锁自动有限次重试，彻底杜绝并发刷金币/重复领奖/负余额；
    /// 2) 高频写操作先合并在内存脏表，定时异步批量落库，且支持玩家离线/优雅停服时同步强刷 FlushAllAsync。
    /// </summary>
    public sealed class WriteBehindEntityStore<T> : IDisposable where T : class, IEntityDocument, new()
    {
        private readonly IRepository<T> _repository;
        private readonly SemaphoreSlim[] _stripeLocks;
        private readonly ConcurrentDictionary<string, T> _dirtyMap = new ConcurrentDictionary<string, T>();
        private readonly Timer _autoFlushTimer;
        private long _totalCasCommits;
        private long _totalCasRetries;
        private long _totalFlushedEntities;
        private int _disposed;

        public long TotalCasCommits => Interlocked.Read(ref _totalCasCommits);
        public long TotalCasRetries => Interlocked.Read(ref _totalCasRetries);
        public long TotalFlushedEntities => Interlocked.Read(ref _totalFlushedEntities);
        public int PendingDirtyCount => _dirtyMap.Count;

        public WriteBehindEntityStore(
            IRepository<T> repository,
            int lockStripes = 64,
            TimeSpan? autoFlushInterval = null)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            int count = Math.Max(8, lockStripes);
            _stripeLocks = new SemaphoreSlim[count];
            for (int i = 0; i < count; i++)
            {
                _stripeLocks[i] = new SemaphoreSlim(1, 1);
            }

            if (autoFlushInterval.HasValue && autoFlushInterval.Value > TimeSpan.Zero)
            {
                _autoFlushTimer = new Timer(_ =>
                {
                    if (_disposed != 0 || _dirtyMap.IsEmpty) return;
                    _ = Task.Run(() => FlushAllAsync(CancellationToken.None));
                }, null, autoFlushInterval.Value, autoFlushInterval.Value);
            }
        }

        /// <summary>
        /// 高并发安全资产变更（分段主键锁 + CAS 乐观锁自动重试）。
        /// 适用于扣金币、购买道具、领取邮件等严格防刷场景。
        /// </summary>
        public async Task<(bool Success, T Entity, string Error)> ExecuteCasWithRetryAsync(
            string entityId,
            Func<T, string> mutator,
            int maxRetries = 5,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(entityId)) return (false, null, "实体 Id 不能为空");
            if (mutator == null) throw new ArgumentNullException(nameof(mutator));

            SemaphoreSlim gate = GetStripeLock(entityId);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 如果该实体在 Write-Behind 缓冲中还有未落库变更，先强刷一次保证 CAS 基准最新
                if (_dirtyMap.TryRemove(entityId, out T pendingDirty))
                {
                    await _repository.UpsertAsync(pendingDirty, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _totalFlushedEntities);
                }

                int attempts = Math.Max(1, maxRetries);
                for (int attempt = 0; attempt < attempts; attempt++)
                {
                    T current = await _repository.GetAsync(entityId, ct).ConfigureAwait(false);
                    if (current == null)
                    {
                        return (false, null, "目标实体不存在");
                    }

                    long expectedVersion = current.Version;
                    string bizError = mutator(current);
                    if (!string.IsNullOrEmpty(bizError))
                    {
                        return (false, current, bizError);
                    }

                    CasWriteResult cas = await _repository.CompareAndSwapAsync(current, expectedVersion, ct).ConfigureAwait(false);
                    if (cas.Success)
                    {
                        current.Version = cas.CurrentVersion;
                        Interlocked.Increment(ref _totalCasCommits);
                        return (true, current, string.Empty);
                    }

                    Interlocked.Increment(ref _totalCasRetries);
                    if (attempt + 1 < attempts)
                    {
                        await Task.Delay(5 * (attempt + 1), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        return (false, current, cas.Error ?? "CAS 乐观锁冲突超过最大重试次数");
                    }
                }

                return (false, null, "CAS 写入失败");
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// 写后合并缓冲（Write-Behind）：高频非金融数据（经验、战绩、位置存档等）先标脏，
        /// 同一实体短时间内的多次修改会自动合并为一次落库，避免压垮数据库。
        /// </summary>
        public void EnqueueDirty(T entity)
        {
            if (entity == null || string.IsNullOrWhiteSpace(entity.Id)) return;
            _dirtyMap[entity.Id] = entity;
        }

        /// <summary>
        /// 强制同步刷新单个实体（玩家断线/离开房间时调用）。
        /// </summary>
        public async Task<bool> FlushEntityAsync(string entityId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(entityId)) return false;
            SemaphoreSlim gate = GetStripeLock(entityId);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_dirtyMap.TryRemove(entityId, out T entity)) return false;
                await _repository.UpsertAsync(entity, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _totalFlushedEntities);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// 强制将所有内存脏数据批量落库（定时任务及优雅停服 SIGTERM/SIGINT 时调用）。
        /// </summary>
        public async Task<int> FlushAllAsync(CancellationToken ct = default)
        {
            if (_dirtyMap.IsEmpty) return 0;

            var keys = new List<string>(_dirtyMap.Keys);
            int flushed = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                if (await FlushEntityAsync(keys[i], ct).ConfigureAwait(false))
                {
                    flushed++;
                }
            }
            return flushed;
        }

        private SemaphoreSlim GetStripeLock(string key)
        {
            int hash = key.GetHashCode() & 0x7FFFFFFF;
            return _stripeLocks[hash % _stripeLocks.Length];
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _autoFlushTimer?.Dispose(); } catch { }
            try { FlushAllAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
            for (int i = 0; i < _stripeLocks.Length; i++)
            {
                try { _stripeLocks[i].Dispose(); } catch { }
            }
        }
    }
}
