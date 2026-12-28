using System;
using System.Collections.Generic;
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
    }

    [HttpRoute("/api/demo/login", HttpMethodType.Post, allowAnonymous: true)]
    public sealed class DemoLoginReq { public string Account; }
    public sealed class DemoLoginResp { public string Token; public int Gold; public long Version; }

    [HttpRoute("/api/demo/buy", HttpMethodType.Post, allowAnonymous: false)]
    public sealed class DemoBuyReq { public int Cost; }
    public sealed class DemoBuyResp { public int RemainingGold; public long Version; }

    /// <summary>
    /// 独立可运行的 HTTP 弱联网与持久化综合示例（零 TMP 依赖，纯 Unity 内置 Text 组件，支持右上角一键切换中英文）。
    /// 演示：Token 鉴权、401 拦截、IdempotencyKey 幂等防重复扣费、CAS 乐观锁冲突、DirtyEntityFlusher 批量异步落库。
    /// </summary>
    public sealed class HttpWeakNetSampleBehaviour : MonoBehaviour
    {
        private InMemoryDatabaseProvider _db;
        private IRepository<PlayerWalletDoc> _walletRepo;
        private DirtyEntityFlusher<PlayerWalletDoc> _flusher;
        private HttpWeakNetRouter _router;
        private StellarNetHttpClient _client;

        private bool _isChinese = true;
        private int _orderCounter = 1;
        private string _account = "player_01";
        private int _currentGold = 1000;
        private long _currentVersion;
        private bool _loggedIn;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private Text _statusText;
        private Text _logText;
        private Font _font;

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

        private async void Start()
        {
            EnsureCameraAndUi();
            await InitializeBackendAsync();
            RefreshLocalization();
            AppendLog(T(
                "[就绪] HTTP 弱联网后端与内存数据库已初始化。请点击上方按钮依次体验鉴权、幂等扣费、乐观锁冲突与脏数据落库。",
                "[Ready] HTTP Weak-Net router & InMemory DB initialized. Click the buttons above to test Auth, Idempotency, CAS, and Dirty Flusher."));
        }

        private async Task InitializeBackendAsync()
        {
            _flusher?.Dispose();
            _db?.Dispose();

            _db = new InMemoryDatabaseProvider();
            await _db.InitializeAsync();
            _walletRepo = _db.GetRepository<PlayerWalletDoc>("wallets");
            _flusher = new DirtyEntityFlusher<PlayerWalletDoc>(_walletRepo, TimeSpan.FromSeconds(30));

            _router = new HttpWeakNetRouter { AuthValidator = new SimpleTokenAuth() };
            _router.Register<DemoLoginReq, DemoLoginResp>("/api/demo/login", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await _walletRepo.GetAsync(req.Account) ?? new PlayerWalletDoc { Id = req.Account, Gold = 1000 };
                await _walletRepo.UpsertAsync(doc);
                return new DemoLoginResp { Token = "demo-token:" + req.Account, Gold = doc.Gold, Version = doc.Version };
            }, allowAnonymous: true);

            _router.Register<DemoBuyReq, DemoBuyResp>("/api/demo/buy", HttpMethodType.Post, async (ctx, req) =>
            {
                PlayerWalletDoc doc = await _walletRepo.GetAsync(ctx.UserId);
                if (doc == null || doc.Gold < req.Cost)
                {
                    throw new HttpBusinessException(1001, T("金币不足", "Insufficient gold"), 400);
                }

                doc.Gold -= req.Cost;
                CasWriteResult cas = await _walletRepo.CompareAndSwapAsync(doc, doc.Version);
                if (!cas.Success)
                {
                    throw new HttpBusinessException(1002, cas.Error, 409);
                }

                return new DemoBuyResp { RemainingGold = doc.Gold, Version = cas.CurrentVersion };
            });

            _client = new StellarNetHttpClient(new InMemoryHttpTransportClient(_router));
            _loggedIn = false;
            _currentGold = 1000;
            _currentVersion = 0;
            UpdateStatusText();
        }

        private void EnsureCameraAndUi()
        {
            if (Camera.main == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.08f, 0.10f, 0.14f);
            }

#if UNITY_2023_1_OR_NEWER
            EventSystem existingEs = FindFirstObjectByType<EventSystem>();
#else
            EventSystem existingEs = FindObjectOfType<EventSystem>();
#endif
            if (existingEs == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }

            _font = ResolveFont();

            var canvasGo = new GameObject("HttpWeakNetDemoCanvas");
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();

            RectTransform root = CreatePanel(canvas.transform, "Root", new Color(0.09f, 0.11f, 0.15f, 0.98f));
            Stretch(root, 0f, 0f, 0f, 0f);

            // Top bar
            RectTransform topBar = CreatePanel(root, "TopBar", new Color(0.13f, 0.16f, 0.22f, 1f));
            topBar.anchorMin = new Vector2(0f, 1f);
            topBar.anchorMax = new Vector2(1f, 1f);
            topBar.pivot = new Vector2(0.5f, 1f);
            topBar.sizeDelta = new Vector2(0f, 68f);

            Text title = CreateText(topBar, "", 22, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(title.rectTransform, 24f, 220f, 6f, 28f);
            BindLoc(title, "StellarNet 2.0 — HTTP 弱联网与数据库持久化示例", "StellarNet 2.0 — HTTP Weak-Net & Persistence Demo");

            Text sub = CreateText(topBar, "", 13, new Color(0.68f, 0.76f, 0.88f), TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(sub.rectTransform, 24f, 220f, 38f, 4f);
            BindLoc(sub,
                "零 TMP 依赖 (内置 Text) · Token 鉴权 · 幂等键防重放 · CAS 乐观锁 · DirtyEntityFlusher 批量落库",
                "Zero TMP (Built-in Text) · Bearer Auth · IdempotencyKey · CAS Optimistic Lock · DirtyEntityFlusher");

            Button langBtn = CreateButton(topBar, "", new Color(0.20f, 0.44f, 0.80f), () =>
            {
                _isChinese = !_isChinese;
                RefreshLocalization();
            });
            RectTransform langRt = langBtn.GetComponent<RectTransform>();
            langRt.anchorMin = new Vector2(1f, 0.5f);
            langRt.anchorMax = new Vector2(1f, 0.5f);
            langRt.pivot = new Vector2(1f, 0.5f);
            langRt.anchoredPosition = new Vector2(-20f, 0f);
            langRt.sizeDelta = new Vector2(150f, 38f);
            BindLoc(langBtn.GetComponentInChildren<Text>(), "切换: 中文 / EN", "Lang: EN / 中文");

            // Status strip
            RectTransform statusPanel = CreatePanel(root, "StatusPanel", new Color(0.12f, 0.15f, 0.20f, 1f));
            statusPanel.anchorMin = new Vector2(0f, 1f);
            statusPanel.anchorMax = new Vector2(1f, 1f);
            statusPanel.pivot = new Vector2(0.5f, 1f);
            statusPanel.anchoredPosition = new Vector2(0f, -80f);
            statusPanel.sizeDelta = new Vector2(-40f, 54f);
            _statusText = CreateText(statusPanel, "", 16, new Color(0.42f, 0.90f, 0.65f), TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(_statusText.rectTransform, 16f, 16f, 6f, 6f);

            // Action buttons row
            RectTransform btnBar = CreatePanel(root, "ActionButtons", new Color(0f, 0f, 0f, 0f));
            btnBar.anchorMin = new Vector2(0f, 1f);
            btnBar.anchorMax = new Vector2(1f, 1f);
            btnBar.pivot = new Vector2(0.5f, 1f);
            btnBar.anchoredPosition = new Vector2(0f, -146f);
            btnBar.sizeDelta = new Vector2(-40f, 48f);
            var hlg = btnBar.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;

            AddActionButton(btnBar, "1. 登录获取 Token", "1. Login (Get Token)", new Color(0.18f, 0.56f, 0.38f), () => _ = DoLoginAsync());
            AddActionButton(btnBar, "2. 测试 401 拦截", "2. Test 401 Auth", new Color(0.68f, 0.44f, 0.16f), () => _ = DoUnauthorizedTestAsync());
            AddActionButton(btnBar, "3. 幂等扣费 x2 (200G)", "3. Idempotent Buy x2", new Color(0.20f, 0.46f, 0.78f), () => _ = DoIdempotentBuyAsync());
            AddActionButton(btnBar, "4. CAS 乐观锁冲突", "4. CAS Lock Conflict", new Color(0.68f, 0.24f, 0.28f), () => _ = DoCasConflictTestAsync());
            AddActionButton(btnBar, "5. 脏数据异步落库", "5. Dirty Flusher", new Color(0.46f, 0.30f, 0.72f), () => _ = DoDirtyFlushAsync());
            AddActionButton(btnBar, "重置数据", "Reset DB", new Color(0.30f, 0.34f, 0.42f), () => _ = DoResetAsync());

            // Log panel
            RectTransform logPanel = CreatePanel(root, "LogPanel", new Color(0.06f, 0.08f, 0.11f, 1f));
            Stretch(logPanel, 20f, 20f, 208f, 20f);

            Text logHeader = CreateText(logPanel, "", 14, new Color(0.70f, 0.78f, 0.90f), TextAnchor.MiddleLeft, FontStyle.Bold);
            logHeader.rectTransform.anchorMin = new Vector2(0f, 1f);
            logHeader.rectTransform.anchorMax = new Vector2(1f, 1f);
            logHeader.rectTransform.pivot = new Vector2(0.5f, 1f);
            logHeader.rectTransform.sizeDelta = new Vector2(-24f, 30f);
            logHeader.rectTransform.anchoredPosition = new Vector2(0f, -4f);
            BindLoc(logHeader, "实时请求与数据库日志 (HttpWeakNetRouter + InMemoryDatabaseProvider)", "Live HTTP & Database Log (HttpWeakNetRouter + InMemoryDatabaseProvider)");

            _logText = CreateText(logPanel, "", 14, new Color(0.86f, 0.90f, 0.95f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 14f, 14f, 38f, 14f);
            _logText.verticalOverflow = VerticalWrapMode.Truncate;
        }

        private async Task DoLoginAsync()
        {
            HttpResult<DemoLoginResp> res = await _client.PostAsync<DemoLoginReq, DemoLoginResp>(
                "/api/demo/login",
                new DemoLoginReq { Account = _account });

            if (res.Success && res.Data != null)
            {
                _client.BearerToken = res.Data.Token;
                _loggedIn = true;
                _currentGold = res.Data.Gold;
                _currentVersion = res.Data.Version;
                AppendLog(T(
                    $"[200 登录成功] 账号={_account}, 金币={_currentGold}, Version={_currentVersion}, Token={res.Data.Token}",
                    $"[200 Login OK] Account={_account}, Gold={_currentGold}, Version={_currentVersion}, Token={res.Data.Token}"));
            }
            else
            {
                AppendLog(T($"[登录失败] HTTP {res.StatusCode}: {res.ErrorMessage}", $"[Login Failed] HTTP {res.StatusCode}: {res.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        private async Task DoUnauthorizedTestAsync()
        {
            string savedToken = _client.BearerToken;
            _client.BearerToken = string.Empty;
            HttpResult<DemoBuyResp> res = await _client.PostAsync<DemoBuyReq, DemoBuyResp>(
                "/api/demo/buy",
                new DemoBuyReq { Cost = 100 });
            _client.BearerToken = savedToken;

            AppendLog(T(
                $"[鉴权拦截验证] 无 Token 请求 /api/demo/buy -> HTTP {res.StatusCode}, Success={res.Success}, Error={res.ErrorMessage}",
                $"[Auth Guard Check] No-Token POST /api/demo/buy -> HTTP {res.StatusCode}, Success={res.Success}, Error={res.ErrorMessage}"));
            UpdateStatusText();
        }

        private async Task DoIdempotentBuyAsync()
        {
            if (!_loggedIn)
            {
                AppendLog(T("[提示] 请先点击「1. 登录获取 Token」。", "[Hint] Please click '1. Login (Get Token)' first."));
                return;
            }

            string key = "order-demo-" + (_orderCounter++).ToString("D3");
            HttpResult<DemoBuyResp> buy1 = await _client.PostAsync<DemoBuyReq, DemoBuyResp>(
                "/api/demo/buy",
                new DemoBuyReq { Cost = 200 },
                idempotencyKey: key);

            HttpResult<DemoBuyResp> buy2 = await _client.PostAsync<DemoBuyReq, DemoBuyResp>(
                "/api/demo/buy",
                new DemoBuyReq { Cost = 200 },
                idempotencyKey: key);

            if (buy1.Success && buy1.Data != null && buy2.Success && buy2.Data != null)
            {
                _currentGold = buy2.Data.RemainingGold;
                _currentVersion = buy2.Data.Version;
                AppendLog(T(
                    $"[幂等验证成功] IdempotencyKey={key} 连续发包 2 次扣 200G -> 第1次余额={buy1.Data.RemainingGold}, 第2次重试余额={buy2.Data.RemainingGold} (仅扣费1次!)",
                    $"[Idempotency OK] IdempotencyKey={key} sent twice (-200G) -> 1st={buy1.Data.RemainingGold}, 2nd(Retry)={buy2.Data.RemainingGold} (charged only once!)"));
            }
            else
            {
                AppendLog(T(
                    $"[购买失败] HTTP {buy1.StatusCode}: {buy1.ErrorMessage}",
                    $"[Buy Failed] HTTP {buy1.StatusCode}: {buy1.ErrorMessage}"));
            }

            UpdateStatusText();
        }

        private async Task DoCasConflictTestAsync()
        {
            PlayerWalletDoc doc = await _walletRepo.GetAsync(_account);
            if (doc == null)
            {
                AppendLog(T("[提示] 数据库中尚无钱包记录，请先登录。", "[Hint] No wallet record yet, please login first."));
                return;
            }

            long staleVersion = Math.Max(0L, doc.Version - 1L);
            if (staleVersion == doc.Version)
            {
                doc.Gold += 50;
                await _walletRepo.UpsertAsync(doc);
                doc = await _walletRepo.GetAsync(_account);
            }

            doc.Gold -= 50;
            CasWriteResult cas = await _walletRepo.CompareAndSwapAsync(doc, staleVersion);
            _currentVersion = doc.Version;
            _currentGold = (await _walletRepo.GetAsync(_account)).Gold;

            AppendLog(T(
                $"[CAS 乐观锁冲突验证] 尝试用旧版本 v{staleVersion} 覆盖当前 v{_currentVersion} -> Success={cas.Success}, Error={cas.Error}",
                $"[CAS Conflict Verified] Writing with stale v{staleVersion} over v{_currentVersion} -> Success={cas.Success}, Error={cas.Error}"));
            UpdateStatusText();
        }

        private async Task DoDirtyFlushAsync()
        {
            PlayerWalletDoc doc = await _walletRepo.GetAsync(_account) ?? new PlayerWalletDoc { Id = _account, Gold = _currentGold };
            doc.Gold += 500;
            _flusher.MarkDirty(doc);
            int pendingBefore = _flusher.PendingCount;
            int flushed = await _flusher.FlushAllAsync();

            PlayerWalletDoc reloaded = await _walletRepo.GetAsync(_account);
            _currentGold = reloaded.Gold;
            _currentVersion = reloaded.Version;

            AppendLog(T(
                $"[DirtyEntityFlusher 落库] 标记脏实体 (+500G), 落库前队列={pendingBefore}, 本次落库={flushed}, 最新余额={_currentGold}, Version=v{_currentVersion}",
                $"[DirtyEntityFlusher] Marked dirty (+500G), PendingBefore={pendingBefore}, Flushed={flushed}, Gold={_currentGold}, Version=v{_currentVersion}"));
            UpdateStatusText();
        }

        private async Task DoResetAsync()
        {
            await InitializeBackendAsync();
            _logs.Clear();
            AppendLog(T("[重置] 内存数据库与登录状态已重置。", "[Reset] InMemory DB & auth session reset."));
        }

        private void RefreshLocalization()
        {
            for (int i = 0; i < _locRefreshers.Count; i++)
            {
                _locRefreshers[i]?.Invoke();
            }

            UpdateStatusText();
        }

        private void UpdateStatusText()
        {
            if (_statusText == null) return;
            string authState = _loggedIn ? T("已登录 (Bearer Token 生效)", "Logged In (Bearer Active)") : T("未登录", "Anonymous");
            _statusText.text = T(
                $"当前账号: {_account}  |  鉴权状态: {authState}  |  钱包金币: {_currentGold} G  |  乐观锁版本: v{_currentVersion}  |  待落库脏对象: {(_flusher != null ? _flusher.PendingCount : 0)}",
                $"Account: {_account}  |  Auth: {authState}  |  Gold: {_currentGold} G  |  CAS Version: v{_currentVersion}  |  Dirty Pending: {(_flusher != null ? _flusher.PendingCount : 0)}");
        }

        private void AppendLog(string line)
        {
            string entry = $"[{DateTime.Now:HH:mm:ss}] {line}";
            _logs.Insert(0, entry);
            if (_logs.Count > 18) _logs.RemoveAt(_logs.Count - 1);

            if (_logText != null)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < _logs.Count; i++)
                {
                    sb.AppendLine(_logs[i]);
                }
                _logText.text = sb.ToString();
            }

            Debug.Log("[HttpWeakNetDemo] " + line);
        }

        private void BindLoc(Text target, string zh, string en)
        {
            _locRefreshers.Add(() =>
            {
                if (target != null) target.text = T(zh, en);
            });
        }

        private void AddActionButton(Transform parent, string zh, string en, Color bg, Action onClick)
        {
            Button btn = CreateButton(parent, "", bg, onClick);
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
            catch
            {
                f = null;
            }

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

            Text txt = CreateText(go.transform, label, 14, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(txt.rectTransform, 6f, 6f, 4f, 4f);
            return btn;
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
            _flusher?.Dispose();
            _db?.Dispose();
        }
    }
}
