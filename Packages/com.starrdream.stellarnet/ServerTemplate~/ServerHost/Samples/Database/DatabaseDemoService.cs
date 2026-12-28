using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.ServerHost.Persistence;

namespace StellarNet.ServerHost.Samples.Database
{
    /// <summary>
    /// 持久化玩家档案实体（同时兼容 InMemory JSON、MySQL 与 MongoDB 驱动）。
    /// 实现 IEntityDocument 即可获得乐观锁 Version 自动管理与 UpdatedAtUtc 时间戳。
    /// </summary>
    [Serializable]
    public sealed class PlayerAccountDoc : IEntityDocument
    {
        public string Id { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedAtUtc { get; set; }

        public int Gold { get; set; } = 1000;
        public int Wins { get; set; }
        public int MatchesPlayed { get; set; }
        public string EquippedSkin { get; set; } = "human";
        public bool OwnWorkerSkin { get; set; }
        public bool OwnWaveEmote { get; set; }
        public bool OwnDanceEmote { get; set; }
        public int UnreadMailCount { get; set; } = 1;
        public string LastCheckInDate { get; set; } = string.Empty;
    }

    /// <summary>
    /// 服务端数据库连接与仓储最佳实践代码案例。
    /// 演示：
    /// 1) 如何通过 DatabaseConfig / DatabaseProviderFactory 零业务代码改动切换 InMemory / MySQL / MongoDB
    /// 2) 如何使用 IRepository&lt;T&gt; 进行 Get / Upsert / CompareAndSwap 乐观锁防并发刷钱 / QueryAsync 排行榜
    /// 3) 如何使用 MemoryCacheProvider 二级缓存（Cache-Aside 读写穿透）
    /// 4) 如何使用 DirtyEntityFlusher&lt;T&gt; 写后异步批量落盘（避免高频修改阻塞房间 Tick）
    /// </summary>
    public sealed class DatabaseDemoService : IDisposable
    {
        public IDatabaseProvider Provider { get; }
        public IRepository<PlayerAccountDoc> Accounts { get; }
        public MemoryCacheProvider Cache { get; }
        public DirtyEntityFlusher<PlayerAccountDoc> Flusher { get; }
        public WriteBehindEntityStore<PlayerAccountDoc> SafeStore { get; }

        private DatabaseDemoService(IDatabaseProvider provider, int autoFlushSeconds)
        {
            Provider = provider;
            Accounts = provider.GetRepository<PlayerAccountDoc>("player_accounts");
            Cache = new MemoryCacheProvider();
            Flusher = new DirtyEntityFlusher<PlayerAccountDoc>(
                Accounts,
                autoFlushInterval: TimeSpan.FromSeconds(Math.Max(5, autoFlushSeconds)));
            SafeStore = new WriteBehindEntityStore<PlayerAccountDoc>(
                Accounts,
                lockStripes: 64,
                autoFlushInterval: TimeSpan.FromSeconds(Math.Max(5, autoFlushSeconds)));
        }

        /// <summary>
        /// 按配置连接数据库并执行健康检查（支持 InMemory / MySQL / MongoDB）。
        /// </summary>
        public static async Task<DatabaseDemoService> ConnectAsync(DatabaseConfig config, CancellationToken ct = default)
        {
            config ??= new DatabaseConfig();

            // 【数据库接入核心 1】使用工厂根据配置创建真实驱动：
            //   - Provider = DatabaseProviderType.InMemory -> 内存 + LocalJsonDirectory 磁盘快照
            //   - Provider = DatabaseProviderType.MySql    -> MySqlConnector (自动建表)
            //   - Provider = DatabaseProviderType.MongoDb  -> MongoDB.Driver (文档集合)
            IDatabaseProvider provider = DatabaseProviderFactory.Create(config);
            await provider.InitializeAsync(ct).ConfigureAwait(false);

            bool healthy = await provider.HealthCheckAsync(ct).ConfigureAwait(false);
            NetLogger.LogInfo("DatabaseDemo",
                $"数据库连接完成: Provider={provider.ProviderName}, Healthy={healthy}, DB={config.DatabaseName}");

            return new DatabaseDemoService(provider, config.AutoFlushIntervalSeconds);
        }

        /// <summary>
        /// Cache-Aside 缓存穿透读：先查 MemoryCache，未命中再查数据库并回填缓存。
        /// </summary>
        public async Task<PlayerAccountDoc> GetOrCreateAccountAsync(string accountId, CancellationToken ct = default)
        {
            string id = string.IsNullOrWhiteSpace(accountId) ? "hero_01" : accountId.Trim();
            string cacheKey = "acc:" + id;

            var cached = await Cache.TryGetAsync<PlayerAccountDoc>(cacheKey, ct).ConfigureAwait(false);
            if (cached.Found && cached.Value != null)
            {
                return cached.Value;
            }

            PlayerAccountDoc doc = await Accounts.GetAsync(id, ct).ConfigureAwait(false);
            if (doc == null)
            {
                doc = new PlayerAccountDoc
                {
                    Id = id,
                    Gold = 1000,
                    EquippedSkin = "human",
                    UnreadMailCount = 1
                };
                await Accounts.UpsertAsync(doc, ct).ConfigureAwait(false);
            }

            await Cache.SetAsync(cacheKey, doc, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            return doc;
        }

        /// <summary>
        /// 乐观锁安全更新（分段主键锁 + CAS 自动有限次重试）：防止多请求并发扣款/刷道具，更新成功后同步刷新缓存。
        /// </summary>
        public async Task<(bool Success, PlayerAccountDoc Doc, string Error)> UpdateWithCasAsync(
            string accountId,
            Func<PlayerAccountDoc, string> mutator,
            CancellationToken ct = default)
        {
            var res = await SafeStore.ExecuteCasWithRetryAsync(accountId, mutator, maxRetries: 5, ct: ct).ConfigureAwait(false);
            if (!res.Success)
            {
                return res;
            }

            await Cache.SetAsync("acc:" + res.Entity.Id, res.Entity, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            return (true, res.Entity, string.Empty);
        }

        /// <summary>
        /// 优雅停服或运维手动触发全量脏数据落库，确保零数据丢失。
        /// </summary>
        public async Task<int> FlushAllPendingAsync(CancellationToken ct = default)
        {
            int a = await SafeStore.FlushAllAsync(ct).ConfigureAwait(false);
            int b = await Flusher.FlushAllAsync(ct).ConfigureAwait(false);
            return a + b;
        }

        /// <summary>
        /// 标记脏数据并立即批量落库（演示 DirtyEntityFlusher 写后落盘模式）。
        /// </summary>
        public async Task<(PlayerAccountDoc Doc, int FlushedCount)> AddGoldWithDirtyFlusherAsync(
            string accountId,
            int bonusGold,
            CancellationToken ct = default)
        {
            PlayerAccountDoc doc = await GetOrCreateAccountAsync(accountId, ct).ConfigureAwait(false);
            doc.Gold += bonusGold;
            Flusher.MarkDirty(doc);
            int flushed = await Flusher.FlushAllAsync(ct).ConfigureAwait(false);

            PlayerAccountDoc latest = await Accounts.GetAsync(accountId, ct).ConfigureAwait(false);
            await Cache.SetAsync("acc:" + latest.Id, latest, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            return (latest, flushed);
        }

        /// <summary>
        /// 结算战绩并持久化（供 Lockstep / HybridSync 对局结束时调用，完成跨模块闭环）。
        /// </summary>
        public async Task<PlayerAccountDoc> RecordMatchResultAsync(
            string accountId,
            bool isWinner,
            int rewardGold,
            CancellationToken ct = default)
        {
            PlayerAccountDoc doc = await GetOrCreateAccountAsync(accountId, ct).ConfigureAwait(false);
            doc.MatchesPlayed += 1;
            if (isWinner) doc.Wins += 1;
            doc.Gold += Math.Max(0, rewardGold);

            Flusher.MarkDirty(doc);
            await Flusher.FlushAllAsync(ct).ConfigureAwait(false);

            PlayerAccountDoc latest = await Accounts.GetAsync(accountId, ct).ConfigureAwait(false);
            await Cache.SetAsync("acc:" + latest.Id, latest, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            return latest;
        }

        /// <summary>
        /// 查询全服排行榜（按金币与胜场降序）。
        /// </summary>
        public async Task<List<PlayerAccountDoc>> GetLeaderboardAsync(int limit = 20, CancellationToken ct = default)
        {
            IReadOnlyList<PlayerAccountDoc> all = await Accounts.QueryAsync(limit: limit * 2, ct: ct).ConfigureAwait(false);
            return all
                .OrderByDescending(p => p.Gold)
                .ThenByDescending(p => p.Wins)
                .Take(limit)
                .ToList();
        }

        /// <summary>
        /// 控制台交互命令 `db-demo`：现场完整演示 CRUD -> CAS 乐观锁冲突 -> Cache 命中 -> DirtyFlusher 批量落库。
        /// </summary>
        public async Task RunInteractiveWalkthroughAsync()
        {
            Console.WriteLine("========== [DB Demo] 数据库完整读写与乐观锁演示 ==========");
            Console.WriteLine($"当前驱动: {Provider.ProviderName}");

            string demoId = "console_demo_user";
            PlayerAccountDoc acc = await GetOrCreateAccountAsync(demoId);
            Console.WriteLine($"[1/4 查询/建档] Id={acc.Id}, Gold={acc.Gold}, Version=v{acc.Version}");

            // CAS 成功写入
            var okCas = await UpdateWithCasAsync(demoId, d => { d.Gold += 250; return null; });
            Console.WriteLine($"[2/4 CAS 正常更新] Success={okCas.Success}, Gold={okCas.Doc.Gold}, Version=v{okCas.Doc.Version}");

            // 故意用旧版本号触发乐观锁冲突拦截
            long staleVer = Math.Max(0, okCas.Doc.Version - 1);
            CasWriteResult conflict = await Accounts.CompareAndSwapAsync(okCas.Doc, staleVer);
            Console.WriteLine($"[3/4 CAS 冲突拦截] 用旧版本 v{staleVer} 写 v{okCas.Doc.Version} -> Success={conflict.Success}, Error={conflict.Error}");

            // 写后异步批量落盘
            var flushed = await AddGoldWithDirtyFlusherAsync(demoId, 100);
            Console.WriteLine($"[4/4 DirtyFlusher 批落盘] Flushed={flushed.FlushedCount}, LatestGold={flushed.Doc.Gold}, Version=v{flushed.Doc.Version}");
            Console.WriteLine("============================================================");
        }

        public void Dispose()
        {
            try { FlushAllPendingAsync().GetAwaiter().GetResult(); } catch { }
            SafeStore.Dispose();
            Flusher.Dispose();
            Cache.Dispose();
            Provider.Dispose();
        }
    }
}
