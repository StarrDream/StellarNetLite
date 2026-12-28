using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;
using Newtonsoft.Json;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.ServerHost.Persistence
{
    /// <summary>
    /// 基于 MySqlConnector (MIT) 的生产级全异步 MySQL 持久化提供者。
    /// 采用混合文档列结构 (id, version, updated_at_utc, payload_json)，支持 SQL 级原子乐观锁 CompareAndSwapAsync。
    /// </summary>
    public sealed class MySqlDatabaseProvider : IDatabaseProvider
    {
        private static readonly Regex SafeIdentifierRegex = new Regex("^[a-zA-Z0-9_]+$", RegexOptions.Compiled);

        private readonly DatabaseConfig _config;
        private readonly ConcurrentDictionary<string, object> _repositories = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        public string ProviderName => "MySQL";

        public MySqlDatabaseProvider(DatabaseConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(_config.ConnectionString))
            {
                throw new ArgumentException("MySQL ConnectionString 不能为空", nameof(config));
            }
        }

        public async Task InitializeAsync(CancellationToken ct = default)
        {
            bool healthy = await HealthCheckAsync(ct).ConfigureAwait(false);
            if (!healthy)
            {
                throw new InvalidOperationException("MySQL 初始化连通性检查失败，请核对 ConnectionString。");
            }

            NetLogger.LogInfo("MySqlDatabaseProvider", "MySQL 连接池初始化成功");
        }

        public IRepository<TEntity> GetRepository<TEntity>(string collectionName = null)
            where TEntity : class, IEntityDocument, new()
        {
            string rawName = string.IsNullOrWhiteSpace(collectionName) ? typeof(TEntity).Name : collectionName.Trim();
            string safeTable = SanitizeTableName(rawName);
            object repo = _repositories.GetOrAdd(safeTable, table => new MySqlRepository<TEntity>(_config, table));
            return (IRepository<TEntity>)repo;
        }

        public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
        {
            try
            {
                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await using var cmd = new MySqlCommand("SELECT 1;", conn)
                {
                    CommandTimeout = Math.Max(3, _config.CommandTimeoutSeconds)
                };
                object scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return scalar != null;
            }
            catch (Exception ex)
            {
                NetLogger.LogError("MySqlDatabaseProvider", $"MySQL 健康检查失败: {ex.Message}");
                return false;
            }
        }

        private static string SanitizeTableName(string name)
        {
            string normalized = name.ToLowerInvariant();
            if (!SafeIdentifierRegex.IsMatch(normalized))
            {
                throw new ArgumentException($"非法 MySQL 表名（仅允许字母/数字/下划线）: {name}", nameof(name));
            }

            return normalized;
        }

        public void Dispose()
        {
            _repositories.Clear();
        }

        private sealed class MySqlRepository<TEntity> : IRepository<TEntity>
            where TEntity : class, IEntityDocument, new()
        {
            private readonly DatabaseConfig _config;
            private readonly string _tableName;
            private readonly SemaphoreSlim _schemaLock = new SemaphoreSlim(1, 1);
            private volatile bool _tableEnsured;

            public string CollectionName => _tableName;

            public MySqlRepository(DatabaseConfig config, string tableName)
            {
                _config = config;
                _tableName = tableName;
            }

            private async Task EnsureTableAsync(MySqlConnection conn, CancellationToken ct)
            {
                if (_tableEnsured) return;

                await _schemaLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_tableEnsured) return;
                    string sql = $@"
CREATE TABLE IF NOT EXISTS `{_tableName}` (
    `id` VARCHAR(128) NOT NULL PRIMARY KEY,
    `version` BIGINT NOT NULL DEFAULT 1,
    `updated_at_utc` DATETIME(6) NOT NULL,
    `payload_json` LONGTEXT NOT NULL,
    INDEX `idx_updated_at` (`updated_at_utc`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";

                    await using var cmd = new MySqlCommand(sql, conn)
                    {
                        CommandTimeout = Math.Max(5, _config.CommandTimeoutSeconds)
                    };
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    _tableEnsured = true;
                }
                finally
                {
                    _schemaLock.Release();
                }
            }

            public async Task<TEntity> GetAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return null;

                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                string sql = $"SELECT `payload_json`, `version`, `updated_at_utc` FROM `{_tableName}` WHERE `id` = @id LIMIT 1;";
                await using var cmd = new MySqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@id", id);

                await using MySqlDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                string json = reader.GetString(0);
                TEntity entity = JsonConvert.DeserializeObject<TEntity>(json);
                if (entity != null)
                {
                    entity.Version = reader.GetInt64(1);
                    entity.UpdatedAtUtc = DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc);
                }

                return entity;
            }

            public async Task<bool> ExistsAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return false;

                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                string sql = $"SELECT 1 FROM `{_tableName}` WHERE `id` = @id LIMIT 1;";
                await using var cmd = new MySqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@id", id);
                object scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return scalar != null;
            }

            public async Task UpsertAsync(TEntity entity, CancellationToken ct = default)
            {
                if (entity == null) throw new ArgumentNullException(nameof(entity));
                if (string.IsNullOrWhiteSpace(entity.Id)) throw new ArgumentException("Entity.Id 不能为空", nameof(entity));

                if (entity.Version <= 0) entity.Version = 1;
                entity.UpdatedAtUtc = DateTime.UtcNow;
                string json = JsonConvert.SerializeObject(entity);

                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                string sql = $@"
INSERT INTO `{_tableName}` (`id`, `version`, `updated_at_utc`, `payload_json`)
VALUES (@id, @version, @updatedAt, @json)
ON DUPLICATE KEY UPDATE
    `version` = VALUES(`version`),
    `updated_at_utc` = VALUES(`updated_at_utc`),
    `payload_json` = VALUES(`payload_json`);";

                await using var cmd = new MySqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@id", entity.Id);
                cmd.Parameters.AddWithValue("@version", entity.Version);
                cmd.Parameters.AddWithValue("@updatedAt", entity.UpdatedAtUtc);
                cmd.Parameters.AddWithValue("@json", json);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            public async Task<CasWriteResult> CompareAndSwapAsync(TEntity entity, long expectedVersion, CancellationToken ct = default)
            {
                if (entity == null) return CasWriteResult.Fail("entity 为空");
                if (string.IsNullOrWhiteSpace(entity.Id)) return CasWriteResult.Fail("Entity.Id 不能为空");

                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                entity.UpdatedAtUtc = DateTime.UtcNow;

                if (expectedVersion == 0)
                {
                    entity.Version = 1;
                    string json = JsonConvert.SerializeObject(entity);
                    string insertSql = $"INSERT IGNORE INTO `{_tableName}` (`id`, `version`, `updated_at_utc`, `payload_json`) VALUES (@id, 1, @updatedAt, @json);";
                    await using var cmd = new MySqlCommand(insertSql, conn);
                    cmd.Parameters.AddWithValue("@id", entity.Id);
                    cmd.Parameters.AddWithValue("@updatedAt", entity.UpdatedAtUtc);
                    cmd.Parameters.AddWithValue("@json", json);
                    int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    if (affected == 1)
                    {
                        return CasWriteResult.Ok(1);
                    }

                    long currentVer = await ReadCurrentVersionAsync(conn, entity.Id, ct).ConfigureAwait(false);
                    return CasWriteResult.Conflict(currentVer);
                }

                long nextVersion = expectedVersion + 1;
                entity.Version = nextVersion;
                string updatedJson = JsonConvert.SerializeObject(entity);

                string updateSql = $@"
UPDATE `{_tableName}`
SET `version` = @nextVersion, `updated_at_utc` = @updatedAt, `payload_json` = @json
WHERE `id` = @id AND `version` = @expectedVersion;";

                await using var updateCmd = new MySqlCommand(updateSql, conn);
                updateCmd.Parameters.AddWithValue("@nextVersion", nextVersion);
                updateCmd.Parameters.AddWithValue("@updatedAt", entity.UpdatedAtUtc);
                updateCmd.Parameters.AddWithValue("@json", updatedJson);
                updateCmd.Parameters.AddWithValue("@id", entity.Id);
                updateCmd.Parameters.AddWithValue("@expectedVersion", expectedVersion);

                int rows = await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (rows == 1)
                {
                    return CasWriteResult.Ok(nextVersion);
                }

                long actual = await ReadCurrentVersionAsync(conn, entity.Id, ct).ConfigureAwait(false);
                return CasWriteResult.Conflict(actual);
            }

            public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return false;

                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                string sql = $"DELETE FROM `{_tableName}` WHERE `id` = @id;";
                await using var cmd = new MySqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@id", id);
                int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return affected > 0;
            }

            public async Task<IReadOnlyList<TEntity>> QueryAsync(Func<TEntity, bool> predicate = null, int limit = 100, CancellationToken ct = default)
            {
                int safeLimit = limit <= 0 ? 1000 : limit;
                var results = new List<TEntity>();

                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                string sql = predicate == null
                    ? $"SELECT `payload_json`, `version`, `updated_at_utc` FROM `{_tableName}` LIMIT @limit;"
                    : $"SELECT `payload_json`, `version`, `updated_at_utc` FROM `{_tableName}`;";

                await using var cmd = new MySqlCommand(sql, conn);
                if (predicate == null)
                {
                    cmd.Parameters.AddWithValue("@limit", safeLimit);
                }

                await using MySqlDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    TEntity entity = JsonConvert.DeserializeObject<TEntity>(reader.GetString(0));
                    if (entity == null) continue;
                    entity.Version = reader.GetInt64(1);
                    entity.UpdatedAtUtc = DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc);
                    if (predicate != null && !predicate(entity)) continue;
                    results.Add(entity);
                    if (results.Count >= safeLimit) break;
                }

                return results;
            }

            public async Task<long> CountAsync(CancellationToken ct = default)
            {
                await using var conn = new MySqlConnection(_config.ConnectionString);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await EnsureTableAsync(conn, ct).ConfigureAwait(false);

                string sql = $"SELECT COUNT(*) FROM `{_tableName}`;";
                await using var cmd = new MySqlCommand(sql, conn);
                object scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return scalar != null ? Convert.ToInt64(scalar) : 0L;
            }

            private async Task<long> ReadCurrentVersionAsync(MySqlConnection conn, string id, CancellationToken ct)
            {
                string sql = $"SELECT `version` FROM `{_tableName}` WHERE `id` = @id LIMIT 1;";
                await using var cmd = new MySqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@id", id);
                object scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return scalar != null && scalar != DBNull.Value ? Convert.ToInt64(scalar) : 0L;
            }
        }
    }
}
