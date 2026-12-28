using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Server.Persistence;
using UnityEngine;

namespace StellarNet.Lite.Samples.HttpWeakNetDemo
{
    public sealed class PlayerWalletDoc : IEntityDocument
    {
        public string Id { get; set; }
        public long Version { get; set; }
        public System.DateTime UpdatedAtUtc { get; set; }
        public int Gold { get; set; }
    }

    [HttpRoute("/api/demo/login", HttpMethodType.Post, AllowAnonymous = true)]
    public sealed class DemoLoginReq { public string Account; }
    public sealed class DemoLoginResp { public string Token; public int Gold; }

    [HttpRoute("/api/demo/buy", HttpMethodType.Post, AllowAnonymous = false)]
    public sealed class DemoBuyReq { public int Cost; }
    public sealed class DemoBuyResp { public int RemainingGold; }

    /// <summary>
    /// 挂到任意空 GameObject 即可在 Unity Editor 中零配置体验：
    /// HTTP 弱联网 + Token 鉴权 + IdempotencyKey 防重复扣费 + InMemoryDatabaseProvider 乐观锁持久化。
    /// </summary>
    public sealed class HttpWeakNetSampleBehaviour : MonoBehaviour
    {
        private InMemoryDatabaseProvider _db;
        private HttpWeakNetRouter _router;
        private StellarNetHttpClient _client;

        private sealed class SimpleTokenAuth : IHttpAuthValidator
        {
            public Task<(bool IsValid, string UserId, string Error)> ValidateAsync(string bearerToken, CancellationToken ct = default)
            {
                if (!string.IsNullOrEmpty(bearerToken) && bearerToken.StartsWith("demo-token:"))
                {
                    return Task.FromResult((true, bearerToken.Substring("demo-token:".Length), string.Empty));
                }

                return Task.FromResult((false, string.Empty, "Unauthorized"));
            }
        }

        private async void Start()
        {
            _db = new InMemoryDatabaseProvider();
            await _db.InitializeAsync();
            IRepository<PlayerWalletDoc> walletRepo = _db.GetRepository<PlayerWalletDoc>("wallets");

            _router = new HttpWeakNetRouter { AuthValidator = new SimpleTokenAuth() };
            _router.Register<DemoLoginReq, DemoLoginResp>("/api/demo/login", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await walletRepo.GetAsync(req.Account) ?? new PlayerWalletDoc { Id = req.Account, Gold = 1000 };
                await walletRepo.UpsertAsync(doc);
                return new DemoLoginResp { Token = $"demo-token:{req.Account}", Gold = doc.Gold };
            }, allowAnonymous: true);

            _router.Register<DemoBuyReq, DemoBuyResp>("/api/demo/buy", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await walletRepo.GetAsync(ctx.UserId);
                if (doc == null || doc.Gold < req.Cost)
                {
                    throw new HttpBusinessException(1001, "金币不足", 400);
                }

                doc.Gold -= req.Cost;
                CasWriteResult cas = await walletRepo.CompareAndSwapAsync(doc, doc.Version);
                if (!cas.Success)
                {
                    throw new HttpBusinessException(1002, cas.Error, 409);
                }

                return new DemoBuyResp { RemainingGold = doc.Gold };
            });

            _client = new StellarNetHttpClient(new InMemoryHttpTransportClient(_router));

            HttpResult<DemoLoginResp> loginRes = await _client.PostAsync<DemoLoginReq, DemoLoginResp>("/api/demo/login", new DemoLoginReq { Account = "player_01" });
            Debug.Log($"[HttpWeakNetDemo] Login Success={loginRes.Success}, Gold={loginRes.Data?.Gold}");

            _client.BearerToken = loginRes.Data.Token;
            string orderKey = "order-demo-001";
            HttpResult<DemoBuyResp> buy1 = await _client.PostAsync<DemoBuyReq, DemoBuyResp>("/api/demo/buy", new DemoBuyReq { Cost = 200 }, idempotencyKey: orderKey);
            HttpResult<DemoBuyResp> buy2 = await _client.PostAsync<DemoBuyReq, DemoBuyResp>("/api/demo/buy", new DemoBuyReq { Cost = 200 }, idempotencyKey: orderKey);
            Debug.Log($"[HttpWeakNetDemo] Idempotent Buy1={buy1.Data?.RemainingGold}, Buy2(Retry)={buy2.Data?.RemainingGold} (应均为 800)");
        }

        private void OnDestroy()
        {
            _db?.Dispose();
        }
    }
}
