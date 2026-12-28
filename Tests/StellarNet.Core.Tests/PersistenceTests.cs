using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using StellarNet.Lite.Server.Persistence;
using Xunit;

namespace StellarNet.Core.Tests
{
    public sealed class PlayerProfileDoc : IEntityDocument
    {
        public string Id { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public string Nickname { get; set; }
        public int Gold { get; set; }
        public List<string> Inventory { get; set; } = new List<string>();
    }

    public class PersistenceTests
    {
        [Fact]
        public async Task InMemoryDatabase_Crud_OptimisticLock_AndJsonReload()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"StellarNetDbTest_{Guid.NewGuid():N}");
            try
            {
                using (var db = new InMemoryDatabaseProvider(tempDir))
                {
                    await db.InitializeAsync();
                    Assert.True(await db.HealthCheckAsync());

                    IRepository<PlayerProfileDoc> repo = db.GetRepository<PlayerProfileDoc>("players");

                    var p1 = new PlayerProfileDoc { Id = "u_1001", Nickname = "Alice", Gold = 500 };
                    p1.Inventory.Add("Sword");

                    // 1. Insert with expectedVersion == 0
                    CasWriteResult insertRes = await repo.CompareAndSwapAsync(p1, expectedVersion: 0);
                    Assert.True(insertRes.Success);
                    Assert.Equal(1, insertRes.CurrentVersion);

                    // 2. Duplicate insert with expectedVersion == 0 must fail with conflict
                    CasWriteResult dupRes = await repo.CompareAndSwapAsync(new PlayerProfileDoc { Id = "u_1001" }, expectedVersion: 0);
                    Assert.False(dupRes.Success);
                    Assert.Equal(1, dupRes.CurrentVersion);

                    // 3. Deep-copy isolation check
                    PlayerProfileDoc loaded = await repo.GetAsync("u_1001");
                    Assert.NotNull(loaded);
                    loaded.Gold = 999999; // mutate local copy without saving
                    PlayerProfileDoc reloaded = await repo.GetAsync("u_1001");
                    Assert.Equal(500, reloaded.Gold);

                    // 4. Optimistic CAS update v1 -> v2
                    reloaded.Gold = 750;
                    CasWriteResult casOk = await repo.CompareAndSwapAsync(reloaded, expectedVersion: 1);
                    Assert.True(casOk.Success);
                    Assert.Equal(2, casOk.CurrentVersion);

                    // 5. Stale version update must conflict
                    reloaded.Gold = 800;
                    CasWriteResult casStale = await repo.CompareAndSwapAsync(reloaded, expectedVersion: 1);
                    Assert.False(casStale.Success);
                    Assert.Equal(2, casStale.CurrentVersion);

                    Assert.Equal(1, await repo.CountAsync());
                }

                // 6. Reopen provider from disk JSON snapshot and verify durability
                using (var db2 = new InMemoryDatabaseProvider(tempDir))
                {
                    await db2.InitializeAsync();
                    IRepository<PlayerProfileDoc> repo2 = db2.GetRepository<PlayerProfileDoc>("players");
                    PlayerProfileDoc persisted = await repo2.GetAsync("u_1001");
                    Assert.NotNull(persisted);
                    Assert.Equal("Alice", persisted.Nickname);
                    Assert.Equal(750, persisted.Gold);
                    Assert.Equal(2, persisted.Version);
                    Assert.Contains("Sword", persisted.Inventory);

                    Assert.True(await repo2.DeleteAsync("u_1001"));
                    Assert.False(await repo2.ExistsAsync("u_1001"));
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task MemoryCache_TtlExpiration_AndDirtyEntityFlusher_CoalescesWrites()
        {
            using var cache = new MemoryCacheProvider();
            await cache.SetAsync("token:1", "secret", TimeSpan.FromMilliseconds(40));
            var hit = await cache.TryGetAsync<string>("token:1");
            Assert.True(hit.Found);
            Assert.Equal("secret", hit.Value);

            await Task.Delay(70);
            var expired = await cache.TryGetAsync<string>("token:1");
            Assert.False(expired.Found);

            using var db = new InMemoryDatabaseProvider();
            IRepository<PlayerProfileDoc> repo = db.GetRepository<PlayerProfileDoc>();
            using var flusher = new DirtyEntityFlusher<PlayerProfileDoc>(repo);

            // Rapidly mutate same player 3 times -> coalesced into 1 DB write!
            flusher.MarkDirty(new PlayerProfileDoc { Id = "u_2", Gold = 10 });
            flusher.MarkDirty(new PlayerProfileDoc { Id = "u_2", Gold = 20 });
            flusher.MarkDirty(new PlayerProfileDoc { Id = "u_2", Gold = 30 });
            flusher.MarkDirty(new PlayerProfileDoc { Id = "u_3", Gold = 99 });

            Assert.Equal(2, flusher.PendingCount);
            int flushedCount = await flusher.FlushAllAsync();
            Assert.Equal(2, flushedCount);
            Assert.Equal(0, flusher.PendingCount);
            Assert.Equal(2, flusher.TotalFlushed);

            PlayerProfileDoc u2 = await repo.GetAsync("u_2");
            Assert.Equal(30, u2.Gold);
        }
    }
}
