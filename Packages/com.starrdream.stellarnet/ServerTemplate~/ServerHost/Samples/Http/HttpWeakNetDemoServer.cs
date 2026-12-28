using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.ServerHost.Samples.Database;

namespace StellarNet.ServerHost.Samples.Http
{
    #region ==================== 1. 强类型请求/响应协议定义 (服务端与客户端共享契约) ====================

    [HttpRoute("/api/demo/login", HttpMethodType.Post, allowAnonymous: true)]
    public sealed class DemoLoginReq { public string Account; }
    public sealed class DemoLoginResp
    {
        public string Token;
        public string Account;
        public int Gold;
        public int Wins;
        public int MatchesPlayed;
        public long Version;
        public string EquippedSkin;
        public bool OwnWorkerSkin;
        public bool OwnWaveEmote;
        public bool OwnDanceEmote;
        public int UnreadMailCount;
    }

    [HttpRoute("/api/demo/profile", HttpMethodType.Get, allowAnonymous: false)]
    public sealed class DemoProfileReq { }

    [HttpRoute("/api/demo/buy", HttpMethodType.Post, allowAnonymous: false)]
    public sealed class DemoBuyReq { public string ItemId; public int Cost; }
    public sealed class DemoBuyResp
    {
        public int RemainingGold;
        public long Version;
        public string ItemId;
        public bool OwnWorkerSkin;
        public bool OwnWaveEmote;
        public bool OwnDanceEmote;
    }

    [HttpRoute("/api/demo/equip", HttpMethodType.Post, allowAnonymous: false)]
    public sealed class DemoEquipReq { public string SkinId; }
    public sealed class DemoEquipResp { public string EquippedSkin; public long Version; }

    [HttpRoute("/api/demo/daily", HttpMethodType.Post, allowAnonymous: false)]
    public sealed class DemoDailyReq { public int BonusGold; }
    public sealed class DemoDailyResp { public int Gold; public long Version; public int FlushedCount; }

    // =========================================================================
    // 【服务端新增接口教学范例】步骤 1：定义请求 DTO 与响应 DTO
    // 需求示例：玩家点击“领取欢迎邮件附件”，服务端鉴权 + 校验未读邮件 + CAS 乐观锁发奖
    // =========================================================================
    [HttpRoute("/api/demo/mail/claim", HttpMethodType.Post, allowAnonymous: false)]
    public sealed class DemoClaimMailReq { public string MailId; }
    public sealed class DemoClaimMailResp
    {
        public string MailId;
        public int RewardGold;
        public int TotalGold;
        public int RemainingMails;
        public long Version;
        public string Message;
    }

    // 跨模式闭环接口：Lockstep / HybridSync 对局结束后上报结算写入数据库
    [HttpRoute("/api/demo/match/report", HttpMethodType.Post, allowAnonymous: false)]
    public sealed class DemoMatchReportReq
    {
        public string Mode;
        public int Score;
        public bool IsWinner;
    }
    public sealed class DemoMatchReportResp
    {
        public int RewardGold;
        public int TotalGold;
        public int TotalWins;
        public int MatchesPlayed;
        public long Version;
    }

    [HttpRoute("/api/demo/leaderboard", HttpMethodType.Get, allowAnonymous: true)]
    public sealed class DemoLeaderboardReq { }
    public sealed class LeaderboardItemDto
    {
        public string Account;
        public int Gold;
        public int Wins;
        public string Skin;
        public long Version;
    }
    public sealed class DemoLeaderboardResp { public List<LeaderboardItemDto> Players = new List<LeaderboardItemDto>(); }

    #endregion

    /// <summary>
    /// 纯 C# 控制台 HTTP 弱联网业务服务端。
    /// 演示：Token 鉴权、幂等防重、CAS 乐观锁、DirtyEntityFlusher 批落盘，以及如何快速新增自定义 HTTP 接口。
    /// </summary>
    public sealed class HttpWeakNetDemoServer : IDisposable
    {
        private readonly DatabaseDemoService _db;
        private readonly HttpWeakNetRouter _router;
        private readonly HttpWeakNetListenerHost _host;

        public string BaseUrl => _host.BaseUrl;

        private sealed class DemoBearerAuthValidator : IHttpAuthValidator
        {
            public Task<(bool IsValid, string UserId, string Error)> ValidateAsync(string bearerToken, CancellationToken ct = default)
            {
                if (!string.IsNullOrEmpty(bearerToken) && bearerToken.StartsWith("demo-token:", StringComparison.Ordinal))
                {
                    return Task.FromResult((true, bearerToken.Substring("demo-token:".Length), string.Empty));
                }

                return Task.FromResult((false, string.Empty, "Unauthorized: Bearer Token missing or invalid"));
            }
        }

        public HttpWeakNetDemoServer(DatabaseDemoService db, int port = 18080, string host = "127.0.0.1")
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _router = new HttpWeakNetRouter { AuthValidator = new DemoBearerAuthValidator() };
            RegisterRoutes();
            _host = new HttpWeakNetListenerHost(_router, port, host);
        }

        public void Start()
        {
            _host.Start();
            NetLogger.LogInfo("HttpDemoServer", $"HTTP 弱联网业务服务已就绪: {BaseUrl}");
        }

        private void RegisterRoutes()
        {
            // 1. 登录建档（匿名接口）
            _router.Register<DemoLoginReq, DemoLoginResp>("/api/demo/login", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerAccountDoc doc = await _db.GetOrCreateAccountAsync(req.Account);
                return ToProfileResp(doc, "demo-token:" + doc.Id);
            }, allowAnonymous: true);

            // 2. 查询最新档案（鉴权接口）
            _router.Register<DemoProfileReq, DemoLoginResp>("/api/demo/profile", HttpMethodType.Get, async (ctx, req) =>
            {
                PlayerAccountDoc doc = await _db.GetOrCreateAccountAsync(ctx.UserId);
                return ToProfileResp(doc, ctx.BearerToken);
            }, allowAnonymous: false);

            // 3. 购买商品（鉴权 + IdempotencyKey 防重复扣费 + CAS 乐观锁）
            _router.Register<DemoBuyReq, DemoBuyResp>("/api/demo/buy", HttpMethodType.Post, async (ctx, req) =>
            {
                var res = await _db.UpdateWithCasAsync(ctx.UserId, doc =>
                {
                    if (doc.Gold < req.Cost) return "金币不足，请先领取每日奖励或邮件附件！";
                    doc.Gold -= req.Cost;
                    if (req.ItemId == "worker_skin") doc.OwnWorkerSkin = true;
                    else if (req.ItemId == "emote_wave") doc.OwnWaveEmote = true;
                    else if (req.ItemId == "emote_dance") doc.OwnDanceEmote = true;
                    return null;
                });

                if (!res.Success)
                {
                    throw new HttpBusinessException(1001, res.Error, 400);
                }

                return new DemoBuyResp
                {
                    RemainingGold = res.Doc.Gold,
                    Version = res.Doc.Version,
                    ItemId = req.ItemId,
                    OwnWorkerSkin = res.Doc.OwnWorkerSkin,
                    OwnWaveEmote = res.Doc.OwnWaveEmote,
                    OwnDanceEmote = res.Doc.OwnDanceEmote
                };
            });

            // 4. 换装（鉴权 + CAS）
            _router.Register<DemoEquipReq, DemoEquipResp>("/api/demo/equip", HttpMethodType.Post, async (ctx, req) =>
            {
                var res = await _db.UpdateWithCasAsync(ctx.UserId, doc =>
                {
                    if (req.SkinId == "worker" && !doc.OwnWorkerSkin) return "尚未购买工程师皮肤！";
                    doc.EquippedSkin = req.SkinId == "worker" ? "worker" : "human";
                    return null;
                });

                if (!res.Success) throw new HttpBusinessException(1004, res.Error, 400);
                return new DemoEquipResp { EquippedSkin = res.Doc.EquippedSkin, Version = res.Doc.Version };
            });

            // 5. 每日奖励（演示 DirtyEntityFlusher 写后批量落盘）
            _router.Register<DemoDailyReq, DemoDailyResp>("/api/demo/daily", HttpMethodType.Post, async (ctx, req) =>
            {
                var result = await _db.AddGoldWithDirtyFlusherAsync(ctx.UserId, Math.Max(100, req.BonusGold));
                return new DemoDailyResp
                {
                    Gold = result.Doc.Gold,
                    Version = result.Doc.Version,
                    FlushedCount = result.FlushedCount
                };
            });

            // =========================================================================
            // 【服务端新增接口教学范例】步骤 2：向 HttpWeakNetRouter 注册路由处理函数
            // 客户端只需要一行：
            //   await _client.PostAsync<DemoClaimMailReq, DemoClaimMailResp>("/api/demo/mail/claim", new DemoClaimMailReq { MailId = "welcome_01" });
            // =========================================================================
            _router.Register<DemoClaimMailReq, DemoClaimMailResp>("/api/demo/mail/claim", HttpMethodType.Post, async (ctx, req) =>
            {
                const int reward = 300;
                var res = await _db.UpdateWithCasAsync(ctx.UserId, doc =>
                {
                    if (doc.UnreadMailCount <= 0)
                    {
                        return "当前没有可领取的邮件附件（已全部领取）";
                    }

                    doc.UnreadMailCount -= 1;
                    doc.Gold += reward;
                    return null;
                });

                if (!res.Success)
                {
                    throw new HttpBusinessException(1010, res.Error, 400);
                }

                NetLogger.LogInfo("HttpDemoServer", $"[自定义接口 /api/demo/mail/claim] User={ctx.UserId}, Mail={req.MailId}, +{reward}G, Total={res.Doc.Gold}G");
                return new DemoClaimMailResp
                {
                    MailId = string.IsNullOrEmpty(req.MailId) ? "welcome_01" : req.MailId,
                    RewardGold = reward,
                    TotalGold = res.Doc.Gold,
                    RemainingMails = res.Doc.UnreadMailCount,
                    Version = res.Doc.Version,
                    Message = $"成功领取新手邮件附件 +{reward}G！"
                };
            }, allowAnonymous: false);

            // 6. 对局结算写入数据库（Lockstep / HybridSync 闭环落库接口）
            _router.Register<DemoMatchReportReq, DemoMatchReportResp>("/api/demo/match/report", HttpMethodType.Post, async (ctx, req) =>
            {
                int reward = req.IsWinner ? 300 : 120;
                reward += Math.Clamp(req.Score * 10, 0, 200);
                PlayerAccountDoc doc = await _db.RecordMatchResultAsync(ctx.UserId, req.IsWinner, reward);
                NetLogger.LogInfo("HttpDemoServer", $"[对局结算入库] User={ctx.UserId}, Mode={req.Mode}, Win={req.IsWinner}, Score={req.Score}, +{reward}G");
                return new DemoMatchReportResp
                {
                    RewardGold = reward,
                    TotalGold = doc.Gold,
                    TotalWins = doc.Wins,
                    MatchesPlayed = doc.MatchesPlayed,
                    Version = doc.Version
                };
            }, allowAnonymous: false);

            // 7. 实时多端共享排行榜（匿名查询）
            _router.Register<DemoLeaderboardReq, DemoLeaderboardResp>("/api/demo/leaderboard", HttpMethodType.Get, async (ctx, req) =>
            {
                List<PlayerAccountDoc> top = await _db.GetLeaderboardAsync(12);
                var resp = new DemoLeaderboardResp();
                for (int i = 0; i < top.Count; i++)
                {
                    resp.Players.Add(new LeaderboardItemDto
                    {
                        Account = top[i].Id,
                        Gold = top[i].Gold,
                        Wins = top[i].Wins,
                        Skin = top[i].EquippedSkin ?? "human",
                        Version = top[i].Version
                    });
                }
                return resp;
            }, allowAnonymous: true);
        }

        private static DemoLoginResp ToProfileResp(PlayerAccountDoc doc, string token)
        {
            return new DemoLoginResp
            {
                Token = token,
                Account = doc.Id,
                Gold = doc.Gold,
                Wins = doc.Wins,
                MatchesPlayed = doc.MatchesPlayed,
                Version = doc.Version,
                EquippedSkin = doc.EquippedSkin ?? "human",
                OwnWorkerSkin = doc.OwnWorkerSkin,
                OwnWaveEmote = doc.OwnWaveEmote,
                OwnDanceEmote = doc.OwnDanceEmote,
                UnreadMailCount = doc.UnreadMailCount
            };
        }

        public void Dispose()
        {
            _host.Dispose();
        }
    }
}
