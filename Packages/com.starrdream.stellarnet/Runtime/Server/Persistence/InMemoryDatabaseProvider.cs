using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Server.Persistence
{
    /// <summary>
    /// 零外部依赖的内存数据库提供者（支持可选本地 JSON 目录持久化）。
    /// 专为 Unity Editor 开发联调与 CI 自动化测试设计，无需本机部署 MySQL/MongoDB 即可完整跑通持久化链路。
    /// </summary>
    public sealed class InMemoryDatabaseProvider : IDatabaseProvider
    {
        private readonly string _localJsonDirectory;
        private readonly ConcurrentDictionary<string, object> _repositories = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        public string ProviderName => "InMemory";

        public InMemoryDatabaseProvider(string localJsonDirectory = null)
        {
            _localJsonDirectory = string.IsNullOrWhiteSpace(localJsonDirectory)
                ? string.Empty
                : Path.GetFullPath(localJsonDirectory);
        }

        public Task InitializeAsync(CancellationToken ct = default)
        {
            if (!string.IsNullOrEmpty(_localJsonDirectory) && !Directory.Exists(_localJsonDirectory))
            {
                Directory.CreateDirectory(_localJsonDirectory);
            }

            return Task.CompletedTask;
        }

        public IRepository<TEntity> GetRepository<TEntity>(string collectionName = null)
            where TEntity : class, IEntityDocument, new()
        {
            string name = string.IsNullOrWhiteSpace(collectionName) ? typeof(TEntity).Name : collectionName.Trim();
            object repo = _repositories.GetOrAdd(name, key => new InMemoryRepository<TEntity>(key, _localJsonDirectory));
            return (IRepository<TEntity>)repo;
        }

        public Task<bool> HealthCheckAsync(CancellationToken ct = default)
        {
            return Task.FromResult(!_disposed);
        }

        public void Dispose()
        {
            _disposed = true;
            _repositories.Clear();
        }

        private sealed class InMemoryRepository<TEntity> : IRepository<TEntity>
            where TEntity : class, IEntityDocument, new()
        {
            private readonly object _lock = new object();
            private readonly Dictionary<string, string> _jsonStore = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, long> _versionStore = new Dictionary<string, long>(StringComparer.Ordinal);
            private readonly string _snapshotFilePath;

            public string CollectionName { get; }

            public InMemoryRepository(string collectionName, string localJsonDirectory)
            {
                CollectionName = collectionName;
                if (!string.IsNullOrEmpty(localJsonDirectory))
                {
                    _snapshotFilePath = Path.Combine(localJsonDirectory, $"{collectionName}.json");
                    LoadFromDiskIfExists();
                }
            }

            public Task<TEntity> GetAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return Task.FromResult<TEntity>(null);

                lock (_lock)
                {
                    if (!_jsonStore.TryGetValue(id, out string json))
                    {
                        return Task.FromResult<TEntity>(null);
                    }

                    // 每次返回反序列化深拷贝，模拟真实数据库隔离语义，防止调用方误改内存脏数据。
                    return Task.FromResult(JsonConvert.DeserializeObject<TEntity>(json));
                }
            }

            public Task<bool> ExistsAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return Task.FromResult(false);
                lock (_lock)
                {
                    return Task.FromResult(_jsonStore.ContainsKey(id));
                }
            }

            public Task UpsertAsync(TEntity entity, CancellationToken ct = default)
            {
                if (entity == null) throw new ArgumentNullException(nameof(entity));
                if (string.IsNullOrWhiteSpace(entity.Id)) throw new ArgumentException("Entity.Id 不能为空", nameof(entity));

                lock (_lock)
                {
                    if (entity.Version <= 0)
                    {
                        entity.Version = _versionStore.TryGetValue(entity.Id, out long prev) ? prev + 1 : 1;
                    }

                    entity.UpdatedAtUtc = DateTime.UtcNow;
                    _jsonStore[entity.Id] = JsonConvert.SerializeObject(entity);
                    _versionStore[entity.Id] = entity.Version;
                    PersistToDiskIfConfigured();
                }

                return Task.CompletedTask;
            }

            public Task<CasWriteResult> CompareAndSwapAsync(TEntity entity, long expectedVersion, CancellationToken ct = default)
            {
                if (entity == null) return Task.FromResult(CasWriteResult.Fail("entity 为空"));
                if (string.IsNullOrWhiteSpace(entity.Id)) return Task.FromResult(CasWriteResult.Fail("Entity.Id 不能为空"));

                lock (_lock)
                {
                    bool exists = _versionStore.TryGetValue(entity.Id, out long actualVersion);
                    if (expectedVersion == 0)
                    {
                        if (exists)
                        {
                            return Task.FromResult(CasWriteResult.Conflict(actualVersion, $"记录已存在, Id:{entity.Id}, ActualVersion:{actualVersion}"));
                        }

                        entity.Version = 1;
                    }
                    else
                    {
                        if (!exists)
                        {
                            return Task.FromResult(CasWriteResult.Conflict(0, $"记录不存在, Id:{entity.Id}, ExpectedVersion:{expectedVersion}"));
                        }

                        if (actualVersion != expectedVersion)
                        {
                            return Task.FromResult(CasWriteResult.Conflict(actualVersion, $"版本不匹配, Expected:{expectedVersion}, Actual:{actualVersion}"));
                        }

                        entity.Version = actualVersion + 1;
                    }

                    entity.UpdatedAtUtc = DateTime.UtcNow;
                    _jsonStore[entity.Id] = JsonConvert.SerializeObject(entity);
                    _versionStore[entity.Id] = entity.Version;
                    PersistToDiskIfConfigured();
                    return Task.FromResult(CasWriteResult.Ok(entity.Version));
                }
            }

            public Task<bool> DeleteAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return Task.FromResult(false);

                lock (_lock)
                {
                    bool removed = _jsonStore.Remove(id);
                    _versionStore.Remove(id);
                    if (removed)
                    {
                        PersistToDiskIfConfigured();
                    }

                    return Task.FromResult(removed);
                }
            }

            public Task<IReadOnlyList<TEntity>> QueryAsync(Func<TEntity, bool> predicate = null, int limit = 100, CancellationToken ct = default)
            {
                int safeLimit = limit <= 0 ? int.MaxValue : limit;
                var results = new List<TEntity>();

                lock (_lock)
                {
                    foreach (string json in _jsonStore.Values)
                    {
                        TEntity item = JsonConvert.DeserializeObject<TEntity>(json);
                        if (item == null) continue;
                        if (predicate != null && !predicate(item)) continue;
                        results.Add(item);
                        if (results.Count >= safeLimit) break;
                    }
                }

                return Task.FromResult<IReadOnlyList<TEntity>>(results);
            }

            public Task<long> CountAsync(CancellationToken ct = default)
            {
                lock (_lock)
                {
                    return Task.FromResult((long)_jsonStore.Count);
                }
            }

            private void LoadFromDiskIfExists()
            {
                if (string.IsNullOrEmpty(_snapshotFilePath) || !File.Exists(_snapshotFilePath))
                {
                    return;
                }

                try
                {
                    string raw = File.ReadAllText(_snapshotFilePath);
                    var items = JsonConvert.DeserializeObject<List<TEntity>>(raw);
                    if (items == null) return;

                    foreach (TEntity item in items)
                    {
                        if (item == null || string.IsNullOrWhiteSpace(item.Id)) continue;
                        _jsonStore[item.Id] = JsonConvert.SerializeObject(item);
                        _versionStore[item.Id] = item.Version <= 0 ? 1 : item.Version;
                    }
                }
                catch (Exception ex)
                {
                    NetLogger.LogWarning("InMemoryDatabase", $"读取本地 JSON 快照失败: {_snapshotFilePath}, Error:{ex.Message}");
                }
            }

            private void PersistToDiskIfConfigured()
            {
                if (string.IsNullOrEmpty(_snapshotFilePath))
                {
                    return;
                }

                try
                {
                    string dir = Path.GetDirectoryName(_snapshotFilePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    List<TEntity> snapshot = _jsonStore.Values
                        .Select(j => JsonConvert.DeserializeObject<TEntity>(j))
                        .Where(e => e != null)
                        .ToList();

                    string tmpPath = _snapshotFilePath + ".tmp";
                    File.WriteAllText(tmpPath, JsonConvert.SerializeObject(snapshot, Formatting.Indented));
                    if (File.Exists(_snapshotFilePath))
                    {
                        File.Delete(_snapshotFilePath);
                    }

                    File.Move(tmpPath, _snapshotFilePath);
                }
                catch (Exception ex)
                {
                    NetLogger.LogError("InMemoryDatabase", $"保存本地 JSON 快照失败: {_snapshotFilePath}, Error:{ex.Message}");
                }
            }
        }
    }
}
