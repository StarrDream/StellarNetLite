using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Server.Persistence;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.HttpWeakNetDemo
{
    public sealed class PlayerWalletDoc : IEntityDocument
    {
        public string Id { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public int Gold { get; set; }
        public string EquippedSkin { get; set; } = "human";
        public bool OwnWorkerSkin { get; set; }
        public bool OwnWaveEmote { get; set; }
        public bool OwnDanceEmote { get; set; }
        public int Wins { get; set; }
        public int MatchesPlayed { get; set; }
        public int UnreadMailCount { get; set; } = 1;
    }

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

    // 【客户端请求自定义接口范例】与纯 C# 控制台服务端 HttpWeakNetDemoServer.cs 中的 /api/demo/mail/claim 完全对应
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

    [HttpRoute("/api/demo/leaderboard", HttpMethodType.Get, allowAnonymous: true)]
    public sealed class DemoLeaderboardReq { }
    public sealed class LeaderboardItemDto { public string Account; public int Gold; public string Skin; public long Version; }
    public sealed class DemoLeaderboardResp { public List<LeaderboardItemDto> Players = new List<LeaderboardItemDto>(); }

    /// <summary>
    /// 完整可构建、支持多客户端真实 HTTP 联机与本地 JSON 持久化的 3D 角色商城大厅示例。
    /// - 复用真实 3D 角色模型与动画 (HumanF / Worker + Idle / Walk / Wave / Dance)
    /// - 零 TMP 依赖（100% 内置 Text / InputField），支持右上角一键中英文切换
    /// - 支持统一启动面板与命令行参数：--mode host|client|server|memory --url http://127.0.0.1:18080 --account hero_01
    /// - 多开多个客户端窗口连入同一 Host/Server，可实时共享账号排行榜、JSON 磁盘持久化、Token 鉴权、幂等防重复扣费与 CAS 乐观锁！
    /// </summary>
    public sealed class HttpWeakNetSampleBehaviour : MonoBehaviour
    {
        [Header("3D 角色与动画素材 (由场景自动绑定)")]
        [SerializeField] private GameObject humanModelPrefab;
        [SerializeField] private GameObject workerModelPrefab;
        [SerializeField] private RuntimeAnimatorController socialAnimatorController;

        private enum RunMode
        {
            None,
            Host,
            Client,
            Server,
            InMemory
        }

        private RunMode _mode = RunMode.None;
        private bool _isChinese = true;
        private string _serverUrl = "http://127.0.0.1:18080";
        private string _account = "hero_01";
        private int _orderCounter = 1;

        // 后端组件 (Host / Server / InMemory)
        private InMemoryDatabaseProvider _db;
        private IRepository<PlayerWalletDoc> _walletRepo;
        private DirtyEntityFlusher<PlayerWalletDoc> _flusher;
        private HttpWeakNetRouter _router;
        private HttpWeakNetListenerHost _listenerHost;

        // 客户端组件 (Host / Client / InMemory)
        private StellarNetHttpClient _client;

        // 当前玩家档案快照
        private bool _loggedIn;
        private int _gold = 1000;
        private long _version;
        private string _equippedSkin = "human";
        private bool _ownWorker;
        private bool _ownWave;
        private bool _ownDance;
        private int _wins;
        private int _unreadMails = 1;

        // 3D 角色展示台
        private GameObject _stageRoot;
        private Transform _avatarMount;
        private GameObject _currentAvatarGo;
        private Animator _currentAnimator;
        private float _animLockUntil;

        // UI 引用
        private Font _font;
        private Canvas _canvas;
        private GameObject _launcherRoot;
        private GameObject _shopRoot;
        private InputField _urlInput;
        private InputField _accountInput;
        private Text _statusText;
        private Text _leaderboardText;
        private Text _logText;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private static readonly int AnimIdle = Animator.StringToHash("Idle");
        private static readonly int AnimWalk = Animator.StringToHash("Walk");
        private static readonly int AnimWave = Animator.StringToHash("Wave");
        private static readonly int AnimDance = Animator.StringToHash("Dance");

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

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            _account = "hero_" + UnityEngine.Random.Range(10, 99);
        }

        private void Start()
        {
            Build3DShowcaseStage();
            BuildUiCanvas();
            BuildLauncherPanel();
            BuildShopUi();
            _shopRoot.SetActive(false);

            SpawnAvatarModel("human");
            RefreshLocalization();

            if (!TryStartFromCommandLine())
            {
                _launcherRoot.SetActive(true);
            }
        }

        private bool TryStartFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            string modeArg = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) modeArg = args[++i];
                else if (string.Equals(a, "--url", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _serverUrl = args[++i];
                else if (string.Equals(a, "--account", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _account = args[++i];
            }

            if (string.IsNullOrEmpty(modeArg)) return false;
            if (string.Equals(modeArg, "host", StringComparison.OrdinalIgnoreCase)) { _ = StartRunModeAsync(RunMode.Host); return true; }
            if (string.Equals(modeArg, "client", StringComparison.OrdinalIgnoreCase)) { _ = StartRunModeAsync(RunMode.Client); return true; }
            if (string.Equals(modeArg, "server", StringComparison.OrdinalIgnoreCase)) { _ = StartRunModeAsync(RunMode.Server); return true; }
            if (string.Equals(modeArg, "memory", StringComparison.OrdinalIgnoreCase)) { _ = StartRunModeAsync(RunMode.InMemory); return true; }
            return false;
        }

        private void Update()
        {
            if (_avatarMount != null)
            {
                _avatarMount.Rotate(Vector3.up, 18f * Time.deltaTime, Space.World);
            }

            if (_currentAnimator != null && _animLockUntil > 0f && Time.time >= _animLockUntil)
            {
                _animLockUntil = 0f;
                _currentAnimator.CrossFade(AnimIdle, 0.15f);
            }
        }

        #region ==================== 启动与 HTTP 后端装配 ====================

        private async Task StartRunModeAsync(RunMode mode)
        {
            ShutdownSession();
            if (_urlInput != null && !string.IsNullOrWhiteSpace(_urlInput.text)) _serverUrl = _urlInput.text.Trim().TrimEnd('/');
            if (_accountInput != null && !string.IsNullOrWhiteSpace(_accountInput.text)) _account = _accountInput.text.Trim();

            _mode = mode;
            _loggedIn = false;
            _launcherRoot.SetActive(false);
            _shopRoot.SetActive(true);

            try
            {
                if (mode == RunMode.Host || mode == RunMode.Server || mode == RunMode.InMemory)
                {
                    await InitializeBackendAsync(enableHttpListener: mode == RunMode.Host || mode == RunMode.Server);
                }

                if (mode == RunMode.InMemory)
                {
                    _client = new StellarNetHttpClient(new InMemoryHttpTransportClient(_router));
                    AppendLog(T("[单机内存模式就绪] 零端口占用，已就绪。正在自动登录...", "[InMemory Ready] Zero-port mode active. Auto logging in..."));
                    await DoLoginAsync();
                }
                else if (mode == RunMode.Host || mode == RunMode.Client)
                {
                    _client = new StellarNetHttpClient(new UnityWebRequestHttpTransportClient(_serverUrl, timeoutSeconds: 8));
                    AppendLog(T(
                        $"[{mode} 模式就绪] 真实 UnityWebRequest 指向 {_serverUrl}，正在自动登录账号 {_account}...",
                        $"[{mode} Ready] Real UnityWebRequest targeting {_serverUrl}, auto logging in as {_account}..."));
                    await DoLoginAsync();
                }
                else if (mode == RunMode.Server)
                {
                    AppendLog(T(
                        $"[独立 HTTP 服务端运行中] 监听地址: {_serverUrl}，持久化目录: {Path.Combine(Application.persistentDataPath, "StellarNetHttpDemoDb")}。请多开客户端窗口连入！",
                        $"[Dedicated HTTP Server] Listening on {_serverUrl}. Launch multiple Client windows to connect!"));
                }
            }
            catch (Exception ex)
            {
                AppendLog(T($"[启动异常] {ex.Message}", $"[Startup Error] {ex.Message}"));
            }

            RefreshLocalization();
        }

        private async Task InitializeBackendAsync(bool enableHttpListener)
        {
            string dbDir = Path.Combine(Application.persistentDataPath, "StellarNetHttpDemoDb");
            _db = new InMemoryDatabaseProvider(dbDir);
            await _db.InitializeAsync();
            _walletRepo = _db.GetRepository<PlayerWalletDoc>("wallets");
            _flusher = new DirtyEntityFlusher<PlayerWalletDoc>(_walletRepo, TimeSpan.FromSeconds(30));

            _router = new HttpWeakNetRouter { AuthValidator = new SimpleTokenAuth() };

            _router.Register<DemoLoginReq, DemoLoginResp>("/api/demo/login", HttpMethodType.Post, async (ctx, req) =>
            {
                string acc = string.IsNullOrWhiteSpace(req.Account) ? "hero_01" : req.Account.Trim();
                PlayerWalletDoc doc = await _walletRepo.GetAsync(acc);
                if (doc == null)
                {
                    doc = new PlayerWalletDoc { Id = acc, Gold = 1000, EquippedSkin = "human" };
                    await _walletRepo.UpsertAsync(doc);
                }
                return new DemoLoginResp
                {
                    Token = "demo-token:" + acc,
                    Account = acc,
                    Gold = doc.Gold,
                    Version = doc.Version,
                    EquippedSkin = doc.EquippedSkin ?? "human",
                    OwnWorkerSkin = doc.OwnWorkerSkin,
                    OwnWaveEmote = doc.OwnWaveEmote,
                    OwnDanceEmote = doc.OwnDanceEmote,
                    Wins = doc.Wins,
                    MatchesPlayed = doc.MatchesPlayed,
                    UnreadMailCount = doc.UnreadMailCount
                };
            }, allowAnonymous: true);

            // 【服务端新增接口教学范例】（与纯 C# 控制台服保持 100% 同一接口，Host/InMemory 也能直接演示）
            _router.Register<DemoClaimMailReq, DemoClaimMailResp>("/api/demo/mail/claim", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await _walletRepo.GetAsync(ctx.UserId);
                if (doc == null || doc.UnreadMailCount <= 0)
                {
                    throw new HttpBusinessException(1010, T("当前没有可领取的新手邮件附件", "No unread mail rewards left"), 400);
                }

                doc.UnreadMailCount -= 1;
                doc.Gold += 300;
                CasWriteResult cas = await _walletRepo.CompareAndSwapAsync(doc, doc.Version);
                if (!cas.Success) throw new HttpBusinessException(1002, cas.Error, 409);

                return new DemoClaimMailResp
                {
                    MailId = string.IsNullOrEmpty(req.MailId) ? "welcome_01" : req.MailId,
                    RewardGold = 300,
                    TotalGold = doc.Gold,
                    RemainingMails = doc.UnreadMailCount,
                    Version = cas.CurrentVersion,
                    Message = T("成功领取新手邮件附件 +300G！", "Claimed welcome mail reward +300G!")
                };
            }, allowAnonymous: false);

            _router.Register<DemoBuyReq, DemoBuyResp>("/api/demo/buy", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await _walletRepo.GetAsync(ctx.UserId);
                if (doc == null || doc.Gold < req.Cost)
                {
                    throw new HttpBusinessException(1001, T("金币不足，请先点击领取每日奖励！", "Insufficient gold! Claim daily bonus first."), 400);
                }

                doc.Gold -= req.Cost;
                if (req.ItemId == "worker_skin") doc.OwnWorkerSkin = true;
                else if (req.ItemId == "emote_wave") doc.OwnWaveEmote = true;
                else if (req.ItemId == "emote_dance") doc.OwnDanceEmote = true;

                CasWriteResult cas = await _walletRepo.CompareAndSwapAsync(doc, doc.Version);
                if (!cas.Success)
                {
                    throw new HttpBusinessException(1002, cas.Error, 409);
                }

                return new DemoBuyResp
                {
                    RemainingGold = doc.Gold,
                    Version = cas.CurrentVersion,
                    ItemId = req.ItemId,
                    OwnWorkerSkin = doc.OwnWorkerSkin,
                    OwnWaveEmote = doc.OwnWaveEmote,
                    OwnDanceEmote = doc.OwnDanceEmote
                };
            });

            _router.Register<DemoEquipReq, DemoEquipResp>("/api/demo/equip", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await _walletRepo.GetAsync(ctx.UserId);
                if (doc == null) throw new HttpBusinessException(1003, "Account not found", 404);
                if (req.SkinId == "worker" && !doc.OwnWorkerSkin)
                {
                    throw new HttpBusinessException(1004, T("尚未购买工程师皮肤！", "Worker skin not owned yet!"), 400);
                }

                doc.EquippedSkin = req.SkinId == "worker" ? "worker" : "human";
                CasWriteResult cas = await _walletRepo.CompareAndSwapAsync(doc, doc.Version);
                if (!cas.Success) throw new HttpBusinessException(1002, cas.Error, 409);
                return new DemoEquipResp { EquippedSkin = doc.EquippedSkin, Version = cas.CurrentVersion };
            });

            _router.Register<DemoDailyReq, DemoDailyResp>("/api/demo/daily", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await _walletRepo.GetAsync(ctx.UserId);
                if (doc == null) throw new HttpBusinessException(1003, "Account not found", 404);
                doc.Gold += Math.Max(100, req.BonusGold);
                _flusher.MarkDirty(doc);
                int flushed = await _flusher.FlushAllAsync();
                PlayerWalletDoc refreshed = await _walletRepo.GetAsync(ctx.UserId);
                return new DemoDailyResp { Gold = refreshed.Gold, Version = refreshed.Version, FlushedCount = flushed };
            });

            _router.Register<DemoLeaderboardReq, DemoLeaderboardResp>("/api/demo/leaderboard", HttpMethodType.Get, async (ctx, req) =>
            {
                IReadOnlyList<PlayerWalletDoc> all = await _walletRepo.QueryAsync();
                var list = new List<LeaderboardItemDto>(all.Count);
                for (int i = 0; i < all.Count; i++)
                {
                    list.Add(new LeaderboardItemDto
                    {
                        Account = all[i].Id,
                        Gold = all[i].Gold,
                        Skin = all[i].EquippedSkin ?? "human",
                        Version = all[i].Version
                    });
                }
                list.Sort((a, b) => b.Gold.CompareTo(a.Gold));
                return new DemoLeaderboardResp { Players = list };
            }, allowAnonymous: true);

            if (enableHttpListener)
            {
                var uri = new Uri(_serverUrl);
                _listenerHost = new HttpWeakNetListenerHost(_router, uri.Port, uri.Host);
                _listenerHost.Start();
            }
        }

        private void ShutdownSession()
        {
            try { _listenerHost?.Dispose(); } catch { }
            _listenerHost = null;
            try { _flusher?.Dispose(); } catch { }
            _flusher = null;
            try { _db?.Dispose(); } catch { }
            _db = null;
            _router = null;
            _client = null;
            _mode = RunMode.None;
        }

        #endregion

        #region ==================== HTTP 业务与框架验证动作 ====================

        private async Task DoLoginAsync()
        {
            if (_client == null) return;
            HttpResult<DemoLoginResp> res = await _client.PostAsync<DemoLoginReq, DemoLoginResp>(
                "/api/demo/login",
                new DemoLoginReq { Account = _account });

            if (res.Success && res.Data != null)
            {
                _client.BearerToken = res.Data.Token;
                _loggedIn = true;
                _gold = res.Data.Gold;
                _version = res.Data.Version;
                _equippedSkin = res.Data.EquippedSkin ?? "human";
                _ownWorker = res.Data.OwnWorkerSkin;
                _ownWave = res.Data.OwnWaveEmote;
                _ownDance = res.Data.OwnDanceEmote;
                _wins = res.Data.Wins;
                _unreadMails = res.Data.UnreadMailCount;

                SpawnAvatarModel(_equippedSkin);
                AppendLog(T(
                    $"[200 登录成功] 账号={_account}, 金币={_gold}G, 版本=v{_version}, 当前外观={_equippedSkin}",
                    $"[200 Login OK] Account={_account}, Gold={_gold}G, Version=v{_version}, Skin={_equippedSkin}"));
                await RefreshLeaderboardAsync();
            }
            else
            {
                AppendLog(T($"[登录失败] HTTP {res.StatusCode}: {res.ErrorMessage}", $"[Login Failed] HTTP {res.StatusCode}: {res.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        /// <summary>
        /// 【客户端调用新增接口范例】一行代码调用服务端新增的 POST /api/demo/mail/claim，携带 Bearer Token 与 IdempotencyKey。
        /// </summary>
        private async Task DoClaimCustomMailApiAsync()
        {
            if (!EnsureLoggedIn()) return;
            HttpResult<DemoClaimMailResp> res = await _client.PostAsync<DemoClaimMailReq, DemoClaimMailResp>(
                "/api/demo/mail/claim",
                new DemoClaimMailReq { MailId = "welcome_01" },
                idempotencyKey: $"mail-{_account}-{_orderCounter++:D3}");

            if (res.Success && res.Data != null)
            {
                _gold = res.Data.TotalGold;
                _version = res.Data.Version;
                _unreadMails = res.Data.RemainingMails;
                PlayEmoteAnim(AnimDance, 3.0f);
                AppendLog(T(
                    $"[新增接口 /api/demo/mail/claim 成功] {res.Data.Message} 余额={_gold}G, 剩余未读邮件={_unreadMails} (v{_version})",
                    $"[Custom API /api/demo/mail/claim OK] +{res.Data.RewardGold}G -> Gold={_gold}G, Mails={_unreadMails} (v{_version})"));
                await RefreshLeaderboardAsync();
            }
            else
            {
                AppendLog(T($"[邮件领取返回] HTTP {res.StatusCode}: {res.ErrorMessage}", $"[Mail Claim] HTTP {res.StatusCode}: {res.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        private async Task DoClaimDailyDirtyFlushAsync()
        {
            if (!EnsureLoggedIn()) return;
            HttpResult<DemoDailyResp> res = await _client.PostAsync<DemoDailyReq, DemoDailyResp>(
                "/api/demo/daily",
                new DemoDailyReq { BonusGold = 500 });

            if (res.Success && res.Data != null)
            {
                _gold = res.Data.Gold;
                _version = res.Data.Version;
                PlayEmoteAnim(AnimWave, 2.2f);
                AppendLog(T(
                    $"[DirtyEntityFlusher 落盘成功] 领取 +500G，批落盘条数={res.Data.FlushedCount}，当前余额={_gold}G (v{_version})",
                    $"[DirtyEntityFlusher Flushed] Claimed +500G, Flushed={res.Data.FlushedCount}, Gold={_gold}G (v{_version})"));
                await RefreshLeaderboardAsync();
            }
            else
            {
                AppendLog(T($"[领取失败] HTTP {res.StatusCode}: {res.ErrorMessage}", $"[Claim Failed] HTTP {res.StatusCode}: {res.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        private async Task DoBuyItemIdempotentAsync(string itemId, int cost, bool sendTwiceForTest)
        {
            if (!EnsureLoggedIn()) return;
            string orderKey = $"order-{_account}-{itemId}-{_orderCounter++:D3}";

            HttpResult<DemoBuyResp> buy1 = await _client.PostAsync<DemoBuyReq, DemoBuyResp>(
                "/api/demo/buy",
                new DemoBuyReq { ItemId = itemId, Cost = cost },
                idempotencyKey: orderKey);

            HttpResult<DemoBuyResp> buy2 = sendTwiceForTest
                ? await _client.PostAsync<DemoBuyReq, DemoBuyResp>(
                    "/api/demo/buy",
                    new DemoBuyReq { ItemId = itemId, Cost = cost },
                    idempotencyKey: orderKey)
                : buy1;

            if (buy1.Success && buy1.Data != null && buy2.Success && buy2.Data != null)
            {
                _gold = buy2.Data.RemainingGold;
                _version = buy2.Data.Version;
                _ownWorker = buy2.Data.OwnWorkerSkin;
                _ownWave = buy2.Data.OwnWaveEmote;
                _ownDance = buy2.Data.OwnDanceEmote;

                if (itemId == "worker_skin")
                {
                    await DoEquipSkinAsync("worker");
                }
                else if (itemId == "emote_wave")
                {
                    PlayEmoteAnim(AnimWave, 2.5f);
                }
                else if (itemId == "emote_dance")
                {
                    PlayEmoteAnim(AnimDance, 3.5f);
                }

                string note = sendTwiceForTest
                    ? T($" (同 Key 重复连发 2 次仅扣 1 次: {buy1.Data.RemainingGold} == {buy2.Data.RemainingGold}!)",
                        $" (Duplicate retry charged only once: {buy1.Data.RemainingGold} == {buy2.Data.RemainingGold}!)")
                    : string.Empty;

                AppendLog(T(
                    $"[购买成功] 物品={itemId} (-{cost}G), Key={orderKey}, 余额={_gold}G (v{_version}){note}",
                    $"[Purchase OK] Item={itemId} (-{cost}G), Key={orderKey}, Gold={_gold}G (v{_version}){note}"));
                await RefreshLeaderboardAsync();
            }
            else
            {
                AppendLog(T($"[购买拒绝] HTTP {buy1.StatusCode}: {buy1.ErrorMessage}", $"[Purchase Denied] HTTP {buy1.StatusCode}: {buy1.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        private async Task DoEquipSkinAsync(string skinId)
        {
            if (!EnsureLoggedIn()) return;
            HttpResult<DemoEquipResp> res = await _client.PostAsync<DemoEquipReq, DemoEquipResp>(
                "/api/demo/equip",
                new DemoEquipReq { SkinId = skinId });

            if (res.Success && res.Data != null)
            {
                _equippedSkin = res.Data.EquippedSkin;
                _version = res.Data.Version;
                SpawnAvatarModel(_equippedSkin);
                PlayEmoteAnim(AnimWave, 2.2f);
                AppendLog(T(
                    $"[3D 换装成功] 已切换外观为「{_equippedSkin}」并写入持久化数据库 (v{_version})",
                    $"[3D Skin Equipped] Switched avatar to '{_equippedSkin}' & persisted (v{_version})"));
                await RefreshLeaderboardAsync();
            }
            else
            {
                AppendLog(T($"[换装失败] HTTP {res.StatusCode}: {res.ErrorMessage}", $"[Equip Failed] HTTP {res.StatusCode}: {res.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        private async Task DoUnauthorized401TestAsync()
        {
            if (_client == null) return;
            string saved = _client.BearerToken;
            _client.BearerToken = string.Empty;
            HttpResult<DemoBuyResp> res = await _client.PostAsync<DemoBuyReq, DemoBuyResp>(
                "/api/demo/buy",
                new DemoBuyReq { ItemId = "test_401", Cost = 50 });
            _client.BearerToken = saved;

            AppendLog(T(
                $"[401 鉴权拦截验证] 剥离 Bearer Token 后请求受保护接口 -> HTTP {res.StatusCode}, Success={res.Success}, Error={res.ErrorMessage}",
                $"[401 Auth Guard Verified] Request without Bearer Token -> HTTP {res.StatusCode}, Success={res.Success}, Error={res.ErrorMessage}"));
        }

        private async Task DoCasConflictTestAsync()
        {
            if (_walletRepo == null)
            {
                AppendLog(T(
                    "[提示] CAS 底层冲突演示在 Host / InMemory 模式下直接调用本地仓储验证；纯 Client 模式每次购买均自动走服务端 CAS 乐观锁！",
                    "[Note] Direct CAS conflict injection runs in Host/InMemory mode; Client purchases already enforce server-side CAS!"));
                return;
            }

            PlayerWalletDoc doc = await _walletRepo.GetAsync(_account);
            if (doc == null) return;
            long staleVersion = Math.Max(0L, doc.Version - 1L);
            if (staleVersion == doc.Version)
            {
                doc.Gold += 10;
                await _walletRepo.UpsertAsync(doc);
                doc = await _walletRepo.GetAsync(_account);
            }

            doc.Gold -= 10;
            CasWriteResult cas = await _walletRepo.CompareAndSwapAsync(doc, staleVersion);
            AppendLog(T(
                $"[CAS 乐观锁冲突拦截] 用过期版本 v{staleVersion} 尝试覆盖当前 v{doc.Version} -> Success={cas.Success}, Error={cas.Error}",
                $"[CAS Conflict Blocked] Stale v{staleVersion} vs actual v{doc.Version} -> Success={cas.Success}, Error={cas.Error}"));
        }

        private async Task RefreshLeaderboardAsync()
        {
            if (_client == null || _leaderboardText == null) return;
            HttpResult<DemoLeaderboardResp> res = await _client.GetAsync<DemoLeaderboardResp>("/api/demo/leaderboard");
            if (res.Success && res.Data != null)
            {
                var sb = new StringBuilder();
                sb.AppendLine(T("全服多端共享排行榜 (JSON 持久化):", "Shared Multi-Client Leaderboard (JSON Persisted):"));
                for (int i = 0; i < res.Data.Players.Count && i < 8; i++)
                {
                    LeaderboardItemDto p = res.Data.Players[i];
                    string mark = p.Account == _account ? " ★" : "";
                    sb.AppendLine($"  #{i + 1} {p.Account}{mark}  |  {p.Gold}G  |  {p.Skin}  |  v{p.Version}");
                }
                _leaderboardText.text = sb.ToString();
            }
        }

        private bool EnsureLoggedIn()
        {
            if (_client == null) return false;
            if (!_loggedIn)
            {
                AppendLog(T("[提示] 请先点击「登录 / 刷新档案」。", "[Hint] Please click 'Login / Sync Profile' first."));
                return false;
            }
            return true;
        }

        #endregion

        #region ==================== 3D 展示台与真实人形模型 ====================

        private void Build3DShowcaseStage()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                cam = camGo.AddComponent<Camera>();
            }
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.08f, 0.11f, 0.16f);
            cam.transform.position = new Vector3(0f, 1.85f, -4.4f);
            cam.transform.rotation = Quaternion.Euler(11f, 0f, 0f);

#if UNITY_2023_1_OR_NEWER
            Light existingLight = FindFirstObjectByType<Light>();
#else
            Light existingLight = FindObjectOfType<Light>();
#endif
            if (existingLight == null)
            {
                var lightGo = new GameObject("Directional Light");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 1.2f;
                lightGo.transform.rotation = Quaternion.Euler(38f, -28f, 0f);
            }

            _stageRoot = new GameObject("HttpShop3DStage");

            var pedestal = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pedestal.name = "TurntablePedestal";
            pedestal.transform.SetParent(_stageRoot.transform);
            pedestal.transform.position = new Vector3(0f, -0.15f, 0f);
            pedestal.transform.localScale = new Vector3(2.4f, 0.15f, 2.4f);
            pedestal.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.18f, 0.24f, 0.34f));

            var glowRing = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            glowRing.name = "GlowRing";
            glowRing.transform.SetParent(_stageRoot.transform);
            glowRing.transform.position = new Vector3(0f, -0.02f, 0f);
            glowRing.transform.localScale = new Vector3(2.55f, 0.03f, 2.55f);
            glowRing.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.22f, 0.64f, 0.96f));

            var mountGo = new GameObject("AvatarMount");
            mountGo.transform.SetParent(_stageRoot.transform);
            mountGo.transform.position = Vector3.zero;
            _avatarMount = mountGo.transform;
        }

        private void SpawnAvatarModel(string skinId)
        {
            if (_avatarMount == null) return;
            if (_currentAvatarGo != null) Destroy(_currentAvatarGo);

            GameObject prefab = (skinId == "worker" && workerModelPrefab != null)
                ? workerModelPrefab
                : (humanModelPrefab != null ? humanModelPrefab : workerModelPrefab);

            if (prefab != null)
            {
                _currentAvatarGo = Instantiate(prefab, _avatarMount);
                _currentAvatarGo.transform.localPosition = Vector3.zero;
                _currentAvatarGo.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                _currentAvatarGo.transform.localScale = Vector3.one;
                _currentAnimator = _currentAvatarGo.GetComponentInChildren<Animator>() ?? _currentAvatarGo.AddComponent<Animator>();
                if (socialAnimatorController != null)
                {
                    _currentAnimator.runtimeAnimatorController = socialAnimatorController;
                    _currentAnimator.CrossFade(AnimIdle, 0.1f);
                }
            }
            else
            {
                _currentAvatarGo = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                _currentAvatarGo.transform.SetParent(_avatarMount, false);
                _currentAvatarGo.transform.localPosition = new Vector3(0f, 1f, 0f);
                _currentAvatarGo.GetComponent<Renderer>().material = CreateSafeMaterial(
                    skinId == "worker" ? new Color(0.95f, 0.62f, 0.18f) : new Color(0.24f, 0.72f, 0.96f));
                _currentAnimator = null;
            }
        }

        private void PlayEmoteAnim(int animHash, float duration)
        {
            if (_currentAnimator == null) return;
            _currentAnimator.CrossFade(animHash, 0.12f);
            _animLockUntil = Time.time + duration;
        }

        private static Material CreateSafeMaterial(Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                ?? Shader.Find("Standard")
                ?? Shader.Find("Sprites/Default");
            var mat = new Material(shader);
            mat.color = color;
            return mat;
        }

        #endregion

        #region ==================== 零 TMP UI 构建 ====================

        private void BuildUiCanvas()
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem es = FindFirstObjectByType<EventSystem>();
#else
            EventSystem es = FindObjectOfType<EventSystem>();
#endif
            if (es == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }

            _font = ResolveFont();

            var canvasGo = new GameObject("HttpWeakNetDemoCanvas");
            _canvas = canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();
        }

        private void BuildLauncherPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LauncherBackdrop", new Color(0.06f, 0.08f, 0.13f, 0.90f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _launcherRoot = bg.gameObject;

            RectTransform card = CreatePanel(bg, "Card", new Color(0.11f, 0.14f, 0.21f, 0.98f));
            card.anchorMin = new Vector2(0.5f, 0.5f);
            card.anchorMax = new Vector2(0.5f, 0.5f);
            card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(720f, 490f);

            Button langBtn = CreateButton(card, "", new Color(0.20f, 0.44f, 0.80f), ToggleLanguage);
            RectTransform lrt = langBtn.GetComponent<RectTransform>();
            lrt.anchorMin = new Vector2(1f, 1f);
            lrt.anchorMax = new Vector2(1f, 1f);
            lrt.pivot = new Vector2(1f, 1f);
            lrt.anchoredPosition = new Vector2(-18f, -18f);
            lrt.sizeDelta = new Vector2(138f, 34f);
            BindLoc(langBtn.GetComponentInChildren<Text>(), "中文 / EN", "EN / 中文");

            Text title = CreateText(card, "", 23, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            title.rectTransform.anchorMin = new Vector2(0f, 1f);
            title.rectTransform.anchorMax = new Vector2(1f, 1f);
            title.rectTransform.pivot = new Vector2(0.5f, 1f);
            title.rectTransform.anchoredPosition = new Vector2(0f, -20f);
            title.rectTransform.sizeDelta = new Vector2(-190f, 36f);
            BindLoc(title, "HttpWeakNetDemo — 3D 角色商城与 HTTP 持久化", "HttpWeakNetDemo — 3D Avatar Shop & HTTP Persistence");

            Text sub = CreateText(card, "", 13, new Color(0.70f, 0.78f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            sub.rectTransform.anchorMin = new Vector2(0f, 1f);
            sub.rectTransform.anchorMax = new Vector2(1f, 1f);
            sub.rectTransform.pivot = new Vector2(0.5f, 1f);
            sub.rectTransform.anchoredPosition = new Vector2(0f, -58f);
            sub.rectTransform.sizeDelta = new Vector2(-48f, 36f);
            BindLoc(sub,
                "复用 HumanF / Worker 3D 展示台 · 支持真实 HttpListener 服务端 + 多开客户端共享排行榜与 JSON 磁盘落盘",
                "Real HumanF / Worker 3D Stage · Real HttpListener server + multi-window clients sharing JSON-persisted leaderboard");

            RectTransform cfgRow = CreatePanel(card, "CfgRow", new Color(0.08f, 0.11f, 0.17f, 1f));
            cfgRow.anchorMin = new Vector2(0f, 1f);
            cfgRow.anchorMax = new Vector2(1f, 1f);
            cfgRow.pivot = new Vector2(0.5f, 1f);
            cfgRow.anchoredPosition = new Vector2(0f, -108f);
            cfgRow.sizeDelta = new Vector2(-48f, 48f);
            var hlg = cfgRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(8, 8, 6, 6);
            hlg.spacing = 10f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;

            _urlInput = CreateInputField(cfgRow, _serverUrl);
            _accountInput = CreateInputField(cfgRow, _account);

            RectTransform btnCol = CreatePanel(card, "Buttons", new Color(0f, 0f, 0f, 0f));
            btnCol.anchorMin = new Vector2(0f, 1f);
            btnCol.anchorMax = new Vector2(1f, 1f);
            btnCol.pivot = new Vector2(0.5f, 1f);
            btnCol.anchoredPosition = new Vector2(0f, -172f);
            btnCol.sizeDelta = new Vector2(-48f, 224f);
            var vlg = btnCol.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 10f;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = true;

            BindButtonLoc(CreateButton(btnCol, "", new Color(0.16f, 0.56f, 0.36f), () => _ = StartRunModeAsync(RunMode.Client)),
                "1. 连接纯 C# 控制台 HTTP 服务端 (推荐: 先运行 RunServer.bat)", "1. Connect Pure C# Console HTTP Server (127.0.0.1:18080)");
            BindButtonLoc(CreateButton(btnCol, "", new Color(0.20f, 0.46f, 0.78f), () => _ = StartRunModeAsync(RunMode.Host)),
                "2. 启动 Unity 内置主机 Host (免控制台，本窗口做 HTTP 服 + 客户端)", "2. Start Unity Host (Real HttpListener + 3D Shop Client)");
            BindButtonLoc(CreateButton(btnCol, "", new Color(0.48f, 0.30f, 0.68f), () => _ = StartRunModeAsync(RunMode.Server)),
                "3. 启动 Unity 纯 HTTP 服务端 Dedicated Server", "3. Start Unity Dedicated HTTP Server");
            BindButtonLoc(CreateButton(btnCol, "", new Color(0.68f, 0.44f, 0.16f), () => _ = StartRunModeAsync(RunMode.InMemory)),
                "4. 单机内存模式 InMemory (零端口体验全部接口与持久化)", "4. InMemory Preview (Zero-Port Local Demo)");

            Text hint = CreateText(card, "", 12, new Color(0.66f, 0.74f, 0.86f), TextAnchor.MiddleLeft, FontStyle.Normal);
            hint.rectTransform.anchorMin = new Vector2(0f, 0f);
            hint.rectTransform.anchorMax = new Vector2(1f, 0f);
            hint.rectTransform.pivot = new Vector2(0.5f, 0f);
            hint.rectTransform.anchoredPosition = new Vector2(0f, 16f);
            hint.rectTransform.sizeDelta = new Vector2(-48f, 40f);
            BindLoc(hint,
                "多开联机方法：窗口 1 点「Host」启动真实 HTTP 服务端，窗口 2 修改账号名后点「Client」连入，即可实时看到双方金币与换装排行榜同步！",
                "Multi-client guide: Launch Window 1 as Host, change account in Window 2 and click Client to share live DB & leaderboard!");
        }

        private void BuildShopUi()
        {
            RectTransform root = CreatePanel(_canvas.transform, "ShopRoot", new Color(0f, 0f, 0f, 0f));
            Stretch(root, 0f, 0f, 0f, 0f);
            root.GetComponent<Image>().raycastTarget = false;
            _shopRoot = root.gameObject;

            // Top bar
            RectTransform topBar = CreatePanel(root, "TopBar", new Color(0.08f, 0.11f, 0.16f, 0.92f));
            topBar.anchorMin = new Vector2(0f, 1f);
            topBar.anchorMax = new Vector2(1f, 1f);
            topBar.pivot = new Vector2(0.5f, 1f);
            topBar.sizeDelta = new Vector2(0f, 58f);

            Text title = CreateText(topBar, "", 19, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(title.rectTransform, 18f, 320f, 4f, 4f);
            BindLoc(title, "StellarNet 2.0 — 3D 角色商城与 HTTP 弱联网持久化", "StellarNet 2.0 — 3D Avatar Shop & HTTP Persistence");

            Button backBtn = CreateButton(topBar, "", new Color(0.34f, 0.38f, 0.46f), () =>
            {
                ShutdownSession();
                _shopRoot.SetActive(false);
                _launcherRoot.SetActive(true);
            });
            RectTransform brt = backBtn.GetComponent<RectTransform>();
            brt.anchorMin = new Vector2(1f, 0.5f);
            brt.anchorMax = new Vector2(1f, 0.5f);
            brt.pivot = new Vector2(1f, 0.5f);
            brt.anchoredPosition = new Vector2(-162f, 0f);
            brt.sizeDelta = new Vector2(128f, 34f);
            BindLoc(backBtn.GetComponentInChildren<Text>(), "返回启动菜单", "Back to Menu");

            Button langBtn = CreateButton(topBar, "", new Color(0.20f, 0.44f, 0.80f), ToggleLanguage);
            RectTransform lrt = langBtn.GetComponent<RectTransform>();
            lrt.anchorMin = new Vector2(1f, 0.5f);
            lrt.anchorMax = new Vector2(1f, 0.5f);
            lrt.pivot = new Vector2(1f, 0.5f);
            lrt.anchoredPosition = new Vector2(-16f, 0f);
            lrt.sizeDelta = new Vector2(134f, 34f);
            BindLoc(langBtn.GetComponentInChildren<Text>(), "中文 / EN", "EN / 中文");

            // Left Column: Shop & Framework Controls
            RectTransform left = CreatePanel(root, "LeftPanel", new Color(0.08f, 0.10f, 0.16f, 0.88f));
            left.anchorMin = new Vector2(0f, 0f);
            left.anchorMax = new Vector2(0f, 1f);
            left.pivot = new Vector2(0f, 0.5f);
            left.offsetMin = new Vector2(14f, 14f);
            left.offsetMax = new Vector2(360f, -70f);

            var lvlg = left.gameObject.AddComponent<VerticalLayoutGroup>();
            lvlg.padding = new RectOffset(12, 12, 12, 12);
            lvlg.spacing = 8f;
            lvlg.childControlWidth = true;
            lvlg.childControlHeight = true;
            lvlg.childForceExpandWidth = true;
            lvlg.childForceExpandHeight = false;

            _statusText = CreateText(left, "", 13, new Color(0.42f, 0.92f, 0.66f), TextAnchor.UpperLeft, FontStyle.Bold);
            _statusText.gameObject.AddComponent<LayoutElement>().preferredHeight = 76f;

            AddShopBtn(left, "登录 / 同步档案 (POST /login)", "Login / Sync Profile", new Color(0.16f, 0.56f, 0.36f), () => _ = DoLoginAsync());
            AddShopBtn(left, "【新增接口范例】领取邮件 +300G (/mail/claim)", "[Custom API] Claim Mail +300G (/mail/claim)", new Color(0.16f, 0.60f, 0.54f), () => _ = DoClaimCustomMailApiAsync());
            AddShopBtn(left, "领取 +500G (DirtyFlusher 落盘)", "Claim +500G (DirtyFlusher)", new Color(0.46f, 0.30f, 0.72f), () => _ = DoClaimDailyDirtyFlushAsync());
            AddShopBtn(left, "购买工程师 3D 皮肤 (300G·幂等x2)", "Buy Worker 3D Skin (300G·Idemp x2)", new Color(0.20f, 0.46f, 0.78f), () => _ = DoBuyItemIdempotentAsync("worker_skin", 300, true));
            AddShopBtn(left, "购买挥手动作 (200G) + 播放", "Buy Wave Emote (200G) + Play", new Color(0.18f, 0.52f, 0.62f), () => _ = DoBuyItemIdempotentAsync("emote_wave", 200, false));
            AddShopBtn(left, "购买交谈热舞 (250G) + 播放", "Buy Dance Emote (250G) + Play", new Color(0.26f, 0.46f, 0.72f), () => _ = DoBuyItemIdempotentAsync("emote_dance", 250, false));
            AddShopBtn(left, "切换外观: HumanF ↔ Worker", "Toggle Avatar: HumanF ↔ Worker", new Color(0.28f, 0.42f, 0.56f), () => _ = DoEquipSkinAsync(_equippedSkin == "human" ? "worker" : "human"));
            AddShopBtn(left, "测试 401 无 Token 鉴权拦截", "Test 401 Unauthorized Guard", new Color(0.68f, 0.44f, 0.16f), () => _ = DoUnauthorized401TestAsync());
            AddShopBtn(left, "测试 CAS 乐观锁并发冲突", "Test CAS Optimistic Lock Conflict", new Color(0.68f, 0.24f, 0.28f), () => _ = DoCasConflictTestAsync());
            AddShopBtn(left, "刷新全服多端排行榜 (GET)", "Refresh Multi-Client Leaderboard", new Color(0.24f, 0.34f, 0.48f), () => _ = RefreshLeaderboardAsync());

            // Right Column: Shared Leaderboard + Live Logs
            RectTransform right = CreatePanel(root, "RightPanel", new Color(0.08f, 0.10f, 0.16f, 0.88f));
            right.anchorMin = new Vector2(1f, 0f);
            right.anchorMax = new Vector2(1f, 1f);
            right.pivot = new Vector2(1f, 0.5f);
            right.offsetMin = new Vector2(-410f, 14f);
            right.offsetMax = new Vector2(-14f, -70f);

            _leaderboardText = CreateText(right, "", 13, new Color(0.95f, 0.85f, 0.48f), TextAnchor.UpperLeft, FontStyle.Bold);
            _leaderboardText.rectTransform.anchorMin = new Vector2(0f, 0.58f);
            _leaderboardText.rectTransform.anchorMax = new Vector2(1f, 1f);
            _leaderboardText.rectTransform.offsetMin = new Vector2(12f, 8f);
            _leaderboardText.rectTransform.offsetMax = new Vector2(-12f, -12f);

            _logText = CreateText(right, "", 12, new Color(0.84f, 0.90f, 0.96f), TextAnchor.UpperLeft, FontStyle.Normal);
            _logText.rectTransform.anchorMin = new Vector2(0f, 0f);
            _logText.rectTransform.anchorMax = new Vector2(1f, 0.56f);
            _logText.rectTransform.offsetMin = new Vector2(12f, 10f);
            _logText.rectTransform.offsetMax = new Vector2(-12f, -6f);
        }

        private void AddShopBtn(Transform parent, string zh, string en, Color bg, Action onClick)
        {
            Button btn = CreateButton(parent, "", bg, onClick);
            btn.gameObject.AddComponent<LayoutElement>().preferredHeight = 36f;
            BindLoc(btn.GetComponentInChildren<Text>(), zh, en);
        }

        private void UpdateStatusText()
        {
            if (_statusText == null) return;
            _statusText.text = T(
                $"模式: {_mode}  |  账号: {_account}  |  胜场: {_wins}\n" +
                $"余额: {_gold} G  |  乐观锁: v{_version}  |  未读邮件: {_unreadMails}\n" +
                $"外观: {_equippedSkin}  |  已购: {(_ownWorker ? "工装 " : "")}{(_ownWave ? "挥手 " : "")}{(_ownDance ? "热舞" : "")}",
                $"Mode: {_mode}  |  Account: {_account}  |  Wins: {_wins}\n" +
                $"Gold: {_gold} G  |  CAS: v{_version}  |  Mails: {_unreadMails}\n" +
                $"Skin: {_equippedSkin}  |  Owned: {(_ownWorker ? "Worker " : "")}{(_ownWave ? "Wave " : "")}{(_ownDance ? "Dance" : "")}");
        }

        private void ToggleLanguage()
        {
            _isChinese = !_isChinese;
            RefreshLocalization();
        }

        private void RefreshLocalization()
        {
            for (int i = 0; i < _locRefreshers.Count; i++) _locRefreshers[i]?.Invoke();
            UpdateStatusText();
        }

        private void AppendLog(string line)
        {
            _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}");
            if (_logs.Count > 12) _logs.RemoveAt(_logs.Count - 1);
            if (_logText != null)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < _logs.Count; i++) sb.AppendLine(_logs[i]);
                _logText.text = sb.ToString();
            }
            Debug.Log("[HttpWeakNetDemo] " + line);
        }

        private void BindLoc(Text target, string zh, string en)
        {
            _locRefreshers.Add(() => { if (target != null) target.text = T(zh, en); });
        }

        private void BindButtonLoc(Button btn, string zh, string en)
        {
            BindLoc(btn.GetComponentInChildren<Text>(), zh, en);
        }

        private Font ResolveFont()
        {
            Font f = null;
            try
            {
                f = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" },
                    16);
            }
            catch { f = null; }
            return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private RectTransform CreatePanel(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = color;
            return go.GetComponent<RectTransform>();
        }

        private Text CreateText(Transform parent, string content, int size, Color color, TextAnchor align, FontStyle style)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            var txt = go.GetComponent<Text>();
            txt.font = _font;
            txt.text = content;
            txt.fontSize = size;
            txt.color = color;
            txt.alignment = align;
            txt.fontStyle = style;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            return txt;
        }

        private Button CreateButton(Transform parent, string label, Color bg, Action onClick)
        {
            var go = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = bg;
            var btn = go.GetComponent<Button>();
            btn.onClick.AddListener(() => onClick?.Invoke());
            Text txt = CreateText(go.transform, label, 13, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(txt.rectTransform, 6f, 6f, 4f, 4f);
            return btn;
        }

        private InputField CreateInputField(Transform parent, string initialText)
        {
            var go = new GameObject("InputField", typeof(RectTransform), typeof(Image), typeof(InputField));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = new Color(0.18f, 0.22f, 0.30f, 1f);
            var inp = go.GetComponent<InputField>();
            Text txt = CreateText(go.transform, initialText, 14, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(txt.rectTransform, 10f, 10f, 4f, 4f);
            inp.textComponent = txt;
            inp.text = initialText;
            return inp;
        }

        private static void Stretch(RectTransform rt, float left, float right, float top, float bottom)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(left, bottom);
            rt.offsetMax = new Vector2(-right, -top);
        }

        private void OnDestroy()
        {
            ShutdownSession();
        }

        #endregion
    }
}
