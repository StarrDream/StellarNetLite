using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StellarNet.Lite.Server.Persistence
{
    /// <summary>
    /// 数据库驱动类型。
    /// </summary>
    public enum DatabaseProviderType
    {
        InMemory = 0,
        MySql = 1,
        MongoDb = 2,
        Custom = 3
    }

    /// <summary>
    /// 服务端数据库配置（支持热更配置文件反序列化）。
    /// </summary>
    [Serializable]
    public sealed class DatabaseConfig
    {
        public DatabaseProviderType Provider = DatabaseProviderType.InMemory;
        public string ConnectionString = string.Empty;
        public string DatabaseName = "stellarnet";
        public string LocalJsonDirectory = string.Empty;
        public int AutoFlushIntervalSeconds = 10;
        public int CommandTimeoutSeconds = 15;
    }

    /// <summary>
    /// 支持乐观锁版本控制的通用持久化实体契约。
    /// </summary>
    public interface IEntityDocument
    {
        /// <summary>
        /// 实体唯一主键。
        /// </summary>
        string Id { get; set; }

        /// <summary>
        /// 乐观锁版本号（首次创建为 1，每次更新递增）。
        /// </summary>
        long Version { get; set; }

        /// <summary>
        /// 最近一次持久化更新的 UTC 时间。
        /// </summary>
        DateTime UpdatedAtUtc { get; set; }
    }

    /// <summary>
    /// 乐观锁写入结果。
    /// </summary>
    public readonly struct CasWriteResult
    {
        public bool Success { get; }
        public long CurrentVersion { get; }
        public string Error { get; }

        public CasWriteResult(bool success, long currentVersion, string error = "")
        {
            Success = success;
            CurrentVersion = currentVersion;
            Error = error ?? string.Empty;
        }

        public static CasWriteResult Ok(long newVersion) => new CasWriteResult(true, newVersion);
        public static CasWriteResult Conflict(long actualVersion, string reason = "乐观锁版本冲突") => new CasWriteResult(false, actualVersion, reason);
        public static CasWriteResult Fail(string error) => new CasWriteResult(false, -1, error);
    }

    /// <summary>
    /// 统一异步仓储接口（屏蔽 InMemory / MySQL / MongoDB 底层差异）。
    /// </summary>
    public interface IRepository<TEntity> where TEntity : class, IEntityDocument, new()
    {
        string CollectionName { get; }

        Task<TEntity> GetAsync(string id, CancellationToken ct = default);

        Task<bool> ExistsAsync(string id, CancellationToken ct = default);

        /// <summary>
        /// 无条件插入或覆盖写入实体（自动刷新 UpdatedAtUtc；若 Version <= 0 自动置为 1）。
        /// </summary>
        Task UpsertAsync(TEntity entity, CancellationToken ct = default);

        /// <summary>
        /// 基于 expectedVersion 的原子乐观锁更新：
        /// - 当 expectedVersion == 0 时仅允许插入不存在的新记录（Version 置为 1）；
        /// - 当 expectedVersion > 0 时仅当库内当前版本等于 expectedVersion 才更新并将 Version + 1。
        /// </summary>
        Task<CasWriteResult> CompareAndSwapAsync(TEntity entity, long expectedVersion, CancellationToken ct = default);

        Task<bool> DeleteAsync(string id, CancellationToken ct = default);

        Task<IReadOnlyList<TEntity>> QueryAsync(Func<TEntity, bool> predicate = null, int limit = 100, CancellationToken ct = default);

        Task<long> CountAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// 数据库提供者统一抽象。
    /// </summary>
    public interface IDatabaseProvider : IDisposable
    {
        string ProviderName { get; }

        Task InitializeAsync(CancellationToken ct = default);

        IRepository<TEntity> GetRepository<TEntity>(string collectionName = null)
            where TEntity : class, IEntityDocument, new();

        Task<bool> HealthCheckAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// 服务端缓存提供者抽象（内置 MemoryCacheProvider，可无侵入替换为 Redis 实现）。
    /// </summary>
    public interface ICacheProvider : IDisposable
    {
        Task<(bool Found, T Value)> TryGetAsync<T>(string key, CancellationToken ct = default);

        Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default);

        Task<bool> RemoveAsync(string key, CancellationToken ct = default);

        Task<bool> ExistsAsync(string key, CancellationToken ct = default);
    }
}
