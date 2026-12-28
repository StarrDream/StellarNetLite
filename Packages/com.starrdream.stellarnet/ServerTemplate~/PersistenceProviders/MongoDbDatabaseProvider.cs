using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.ServerHost.Persistence
{
    /// <summary>
    /// 基于官方 MongoDB.Driver (Apache-2.0) 的生产级全异步 MongoDB 持久化提供者。
    /// 将实体存为结构化 BsonDocument（_id / version / updatedAtUtc / payload），支持文档级原子乐观锁与嵌套字段索引。
    /// </summary>
    public sealed class MongoDbDatabaseProvider : IDatabaseProvider
    {
        private readonly DatabaseConfig _config;
        private readonly MongoClient _client;
        private readonly IMongoDatabase _database;
        private readonly ConcurrentDictionary<string, object> _repositories = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        public string ProviderName => "MongoDB";

        public MongoDbDatabaseProvider(DatabaseConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(_config.ConnectionString))
            {
                throw new ArgumentException("MongoDB ConnectionString 不能为空", nameof(config));
            }

            string dbName = string.IsNullOrWhiteSpace(_config.DatabaseName) ? "stellarnet" : _config.DatabaseName.Trim();
            _client = new MongoClient(_config.ConnectionString);
            _database = _client.GetDatabase(dbName);
        }

        public async Task InitializeAsync(CancellationToken ct = default)
        {
            bool ok = await HealthCheckAsync(ct).ConfigureAwait(false);
            if (!ok)
            {
                throw new InvalidOperationException("MongoDB 初始化 ping 失败，请核对 ConnectionString 与 DatabaseName。");
            }

            NetLogger.LogInfo("MongoDbDatabaseProvider", $"MongoDB 连接初始化成功, Database:{_database.DatabaseNamespace.DatabaseName}");
        }

        public IRepository<TEntity> GetRepository<TEntity>(string collectionName = null)
            where TEntity : class, IEntityDocument, new()
        {
            string name = string.IsNullOrWhiteSpace(collectionName) ? typeof(TEntity).Name : collectionName.Trim();
            object repo = _repositories.GetOrAdd(name, col => new MongoRepository<TEntity>(_database.GetCollection<BsonDocument>(col), col));
            return (IRepository<TEntity>)repo;
        }

        public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
        {
            try
            {
                var ping = new BsonDocument("ping", 1);
                await _database.RunCommandAsync<BsonDocument>(ping, cancellationToken: ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                NetLogger.LogError("MongoDbDatabaseProvider", $"MongoDB 健康检查失败: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            _repositories.Clear();
        }

        private sealed class MongoRepository<TEntity> : IRepository<TEntity>
            where TEntity : class, IEntityDocument, new()
        {
            private readonly IMongoCollection<BsonDocument> _collection;

            public string CollectionName { get; }

            public MongoRepository(IMongoCollection<BsonDocument> collection, string collectionName)
            {
                _collection = collection;
                CollectionName = collectionName;
            }

            public async Task<TEntity> GetAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return null;

                FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", id);
                BsonDocument doc = await _collection.Find(filter).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                return doc != null ? DeserializeDoc(doc) : null;
            }

            public async Task<bool> ExistsAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return false;

                FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", id);
                long count = await _collection.CountDocumentsAsync(filter, new CountOptions { Limit = 1 }, ct).ConfigureAwait(false);
                return count > 0;
            }

            public async Task UpsertAsync(TEntity entity, CancellationToken ct = default)
            {
                if (entity == null) throw new ArgumentNullException(nameof(entity));
                if (string.IsNullOrWhiteSpace(entity.Id)) throw new ArgumentException("Entity.Id 不能为空", nameof(entity));

                if (entity.Version <= 0) entity.Version = 1;
                entity.UpdatedAtUtc = DateTime.UtcNow;

                BsonDocument doc = SerializeDoc(entity);
                FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", entity.Id);
                await _collection.ReplaceOneAsync(filter, doc, new ReplaceOptions { IsUpsert = true }, ct).ConfigureAwait(false);
            }

            public async Task<CasWriteResult> CompareAndSwapAsync(TEntity entity, long expectedVersion, CancellationToken ct = default)
            {
                if (entity == null) return CasWriteResult.Fail("entity 为空");
                if (string.IsNullOrWhiteSpace(entity.Id)) return CasWriteResult.Fail("Entity.Id 不能为空");

                entity.UpdatedAtUtc = DateTime.UtcNow;

                if (expectedVersion == 0)
                {
                    entity.Version = 1;
                    BsonDocument doc = SerializeDoc(entity);
                    try
                    {
                        await _collection.InsertOneAsync(doc, cancellationToken: ct).ConfigureAwait(false);
                        return CasWriteResult.Ok(1);
                    }
                    catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                    {
                        long current = await ReadVersionAsync(entity.Id, ct).ConfigureAwait(false);
                        return CasWriteResult.Conflict(current);
                    }
                }

                long nextVersion = expectedVersion + 1;
                entity.Version = nextVersion;
                BsonDocument updatedDoc = SerializeDoc(entity);

                FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("_id", entity.Id),
                    Builders<BsonDocument>.Filter.Eq("version", expectedVersion));

                ReplaceOneResult result = await _collection.ReplaceOneAsync(filter, updatedDoc, new ReplaceOptions { IsUpsert = false }, ct).ConfigureAwait(false);
                if (result.ModifiedCount == 1)
                {
                    return CasWriteResult.Ok(nextVersion);
                }

                long actual = await ReadVersionAsync(entity.Id, ct).ConfigureAwait(false);
                return CasWriteResult.Conflict(actual);
            }

            public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
            {
                if (string.IsNullOrEmpty(id)) return false;

                FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", id);
                DeleteResult result = await _collection.DeleteOneAsync(filter, ct).ConfigureAwait(false);
                return result.DeletedCount > 0;
            }

            public async Task<IReadOnlyList<TEntity>> QueryAsync(Func<TEntity, bool> predicate = null, int limit = 100, CancellationToken ct = default)
            {
                int safeLimit = limit <= 0 ? 1000 : limit;
                var results = new List<TEntity>();

                IFindFluent<BsonDocument, BsonDocument> find = _collection.Find(Builders<BsonDocument>.Filter.Empty);
                if (predicate == null)
                {
                    find = find.Limit(safeLimit);
                }

                using IAsyncCursor<BsonDocument> cursor = await find.ToCursorAsync(ct).ConfigureAwait(false);
                while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
                {
                    foreach (BsonDocument doc in cursor.Current)
                    {
                        TEntity entity = DeserializeDoc(doc);
                        if (entity == null) continue;
                        if (predicate != null && !predicate(entity)) continue;
                        results.Add(entity);
                        if (results.Count >= safeLimit) return results;
                    }
                }

                return results;
            }

            public async Task<long> CountAsync(CancellationToken ct = default)
            {
                return await _collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty, cancellationToken: ct).ConfigureAwait(false);
            }

            private async Task<long> ReadVersionAsync(string id, CancellationToken ct)
            {
                FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", id);
                ProjectionDefinition<BsonDocument> projection = Builders<BsonDocument>.Projection.Include("version");
                BsonDocument doc = await _collection.Find(filter).Project(projection).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                return doc != null && doc.TryGetValue("version", out BsonValue v) ? v.ToInt64() : 0L;
            }

            private static BsonDocument SerializeDoc(TEntity entity)
            {
                string json = JsonConvert.SerializeObject(entity);
                BsonDocument payloadDoc = BsonDocument.Parse(json);
                return new BsonDocument
                {
                    { "_id", entity.Id },
                    { "version", entity.Version },
                    { "updatedAtUtc", entity.UpdatedAtUtc },
                    { "payload", payloadDoc }
                };
            }

            private static TEntity DeserializeDoc(BsonDocument doc)
            {
                if (!doc.TryGetValue("payload", out BsonValue payloadVal) || !payloadVal.IsBsonDocument)
                {
                    return null;
                }

                string json = payloadVal.AsBsonDocument.ToJson();
                TEntity entity = JsonConvert.DeserializeObject<TEntity>(json);
                if (entity != null)
                {
                    if (doc.TryGetValue("version", out BsonValue v)) entity.Version = v.ToInt64();
                    if (doc.TryGetValue("updatedAtUtc", out BsonValue u) && u.IsValidDateTime) entity.UpdatedAtUtc = u.ToUniversalTime();
                }

                return entity;
            }
        }
    }
}
