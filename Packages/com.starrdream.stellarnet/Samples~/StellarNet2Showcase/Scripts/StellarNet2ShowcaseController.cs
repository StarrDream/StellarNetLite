using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.StateSync.Client;
using StellarNet.Lite.StateSync.Server;
using StellarNet.Lite.StateSync.Shared;
using StellarNet.Lite.Transports.InMemory;
using UnityEngine;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.Showcase
{
    /// <summary>
    /// StellarNet Lite 2.0 一站式全功能交互演武场（零 TMP，纯 Unity 内置 Text，支持一键中英文实时切换）。
    /// 涵盖框架 5 大核心能力：
    /// 1) Multi-Play 同进程多端联调 + 弱网模拟
    /// 2) HTTP 弱联网 + Token 鉴权 + 幂等防重 + 数据库乐观锁 CAS + 脏数据批落盘
    /// 3) StateSync 2.0：3D 可视化 AOI 网格 + 28 字节量化压缩 + 预测与权威回滚校正
    /// 4) Lockstep 帧同步：3D 双端独立 Q32.32 定点数碰撞对比 + 断线追帧 + StateHash 不同步检测
    /// 5) 服务端配置原子热更（含非法回滚） + 零断线热切业务逻辑 V1 <-> V2
    /// </summary>
    public sealed class StellarNet2ShowcaseController : MonoBehaviour
    {
        private enum ShowcaseTab
        {
            MultiPlay = 0,
            HttpAndDb = 1,
            StateSync = 2,
            Lockstep = 3,
            HotfixAndConfig = 4
        }

        private readonly LocalizedTextRegistry _loc = new LocalizedTextRegistry();
        private readonly List<string> _logs = new List<string>(64);
        private readonly ConcurrentQueue<string> _pendingLogs = new ConcurrentQueue<string>();

        private ShowcaseTab _activeTab = ShowcaseTab.MultiPlay;
        private Transform _tabContentRoot;
        private Text _liveMetricsText;
        private Text _logText;
        private readonly Dictionary<ShowcaseTab, Image> _tabButtonBgs = new Dictionary<ShowcaseTab, Image>();

        // 3D 演示舞台根节点
        private GameObject _stageRoot;
        private GameObject _stateSyncStage;
        private GameObject _lockstepStage;

        // ==================== 模块 1: Multi-Play ====================
        private InMemoryNetworkSwitch _mpSwitch;
        private StellarNetServerContext _mpServer;
        private readonly List<StellarNetClientContext> _mpClients = new List<StellarNetClientContext>();
        private uint _mpSeqCounter;
        private int _mpLatencyMs = 20;
        private int _mpJitterMs = 5;
        private float _mpLossPercent = 0f;

        // ==================== 模块 2: HTTP Weak-Net & DB ====================
        private InMemoryDatabaseProvider _httpDb;
        private HttpWeakNetRouter _httpRouter;
        private StellarNetHttpClient _httpClient;
        private DirtyEntityFlusher<ShowcaseWalletDoc> _walletFlusher;
        private string _httpAccount = "hero_01";
        private int _httpBuyCounter;

        // ==================== 模块 3: StateSync 2.0 (3D) ====================
        private SpatialGridAoi _aoi;
        private readonly AoiVisibilityDelta _aoiDelta = new AoiVisibilityDelta();
        private readonly PredictionReconciliationBuffer<NetVector3, NetVector3> _reconcileBuffer = new PredictionReconciliationBuffer<NetVector3, NetVector3>();
        private NetVector3 _ssPlayerPos = NetVector3.Zero;
        private int _ssTick;
        private float _ssAoiRadius = 6.5f;
        private int _ssLastEncodedBytes;
        private float _ssLastPosErrorMm;
        private float _ssLastRotErrorDeg;
        private readonly List<Transform> _ssNpcTransforms = new List<Transform>();
        private readonly List<Renderer> _ssNpcRenderers = new List<Renderer>();
        private readonly List<float> _ssNpcAngles = new List<float>();
        private readonly HashSet<int> _ssVisibleNpcs = new HashSet<int>();
        private Transform _ssPlayerVisual;
        private Transform _ssAoiRingVisual;
        private Material _matCyan;
        private Material _matGray;

        // ==================== 模块 4: Lockstep (3D) ====================
        private LockstepFrameServer _lsServer;
        private ShowcaseLockstepSim _lsSimA;
        private ShowcaseLockstepSim _lsSimB;
        private LockstepSimulationRunner _lsRunnerA;
        private LockstepSimulationRunner _lsRunnerB;
        private float _lsAccumulator;
        private bool _lsDesyncAlert;
        private readonly List<Transform> _lsVisualsA = new List<Transform>();
        private readonly List<Transform> _lsVisualsB = new List<Transform>();

        // ==================== 模块 5: Hotfix & Config Hot-Reload ====================
        private string _hfTempDir;
        private string _hfConfigPath;
        private HotReloadableConfigStore<NetConfig> _hfConfigStore;
        private InMemoryNetworkSwitch _hfSwitch;
        private StellarNetServerContext _hfServer;
        private StellarNetClientContext _hfClient;
        private HotfixScope _hfCurrentScope;
        private int _hfGeneration;
        private string _hfActiveVersion = "none";
        private uint _hfProbeSeq;

        private void Awake()
        {
            RegisterShowcaseProtocols();
            EnsureCameraAndLight();
            Build3DStages();
            BuildUI();
            SampleLoc.OnLanguageChanged += OnLanguageChanged;

            InitHttpAndDbModule();
            InitStateSyncModule();
            InitLockstepModule();
            InitHotfixModule();

            SwitchTab(ShowcaseTab.MultiPlay);
            AppendLog(SampleLoc.T(
                "演武场已就绪！点击左侧 5 个标签可体验全部 2.0 能力，点击右上角可随时切换中英文。",
                "Showcase ready! Pick any of the 5 modules on the left, or toggle CN/EN at top-right."));
        }

        private void OnDestroy()
        {
            SampleLoc.OnLanguageChanged -= OnLanguageChanged;
            StopMultiPlay();
            _walletFlusher?.Dispose();
            _httpDb?.Dispose();
            _hfCurrentScope?.Dispose();
            _hfClient?.Dispose();
            _hfServer?.Dispose();
            _hfSwitch?.Dispose();
            _hfConfigStore?.Dispose();
            if (!string.IsNullOrEmpty(_hfTempDir) && Directory.Exists(_hfTempDir))
            {
                try { Directory.Delete(_hfTempDir, true); } catch { }
            }
        }

        private void Update()
        {
            DrainPendingLogs();

            if (_activeTab == ShowcaseTab.StateSync)
            {
                TickStateSync3D(Time.deltaTime);
            }
            else if (_activeTab == ShowcaseTab.Lockstep)
            {
                TickLockstep3D(Time.deltaTime);
            }

            UpdateLiveMetricsBanner();
        }

        #region ==================== UI Construction (Zero TMP) ====================

        private void BuildUI()
        {
            Canvas canvas = SampleUiBuilder.CreateOverlayCanvas("StellarNet2ShowcaseCanvas");

            // 1. Top Header Bar
            RectTransform header = SampleUiBuilder.CreatePanel(canvas.transform, "Header", new Color(0.08f, 0.09f, 0.12f, 0.94f));
            header.anchorMin = new Vector2(0f, 1f);
            header.anchorMax = new Vector2(1f, 1f);
            header.pivot = new Vector2(0.5f, 1f);
            header.sizeDelta = new Vector2(0f, 54f);

            var headerLayout = header.gameObject.AddComponent<HorizontalLayoutGroup>();
            headerLayout.padding = new RectOffset(16, 16, 8, 8);
            headerLayout.spacing = 12f;
            headerLayout.childAlignment = TextAnchor.MiddleLeft;
            headerLayout.childControlWidth = true;
            headerLayout.childControlHeight = true;
            headerLayout.childForceExpandWidth = false;

            Text titleTxt = SampleUiBuilder.CreateText(header, string.Empty, 20, new Color(0.92f, 0.96f, 1f), TextAnchor.MiddleLeft, FontStyle.Bold);
            titleTxt.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
            _loc.Bind(titleTxt, "app.title");

            SampleUiBuilder.CreateButton(header, string.Empty, SampleLoc.Toggle, new Color(0.18f, 0.56f, 0.42f), 34f, 150f, out Text langBtnTxt);
            _loc.Bind(langBtnTxt, "app.lang_btn");

            // 2. Left Sidebar (Tabs + Controls)
            RectTransform leftPanel = SampleUiBuilder.CreatePanel(canvas.transform, "LeftSidebar", new Color(0.10f, 0.11f, 0.14f, 0.92f));
            leftPanel.anchorMin = new Vector2(0f, 0f);
            leftPanel.anchorMax = new Vector2(0f, 1f);
            leftPanel.pivot = new Vector2(0f, 0.5f);
            leftPanel.offsetMin = new Vector2(0f, 0f);
            leftPanel.offsetMax = new Vector2(440f, -54f);

            var leftVlg = leftPanel.gameObject.AddComponent<VerticalLayoutGroup>();
            leftVlg.padding = new RectOffset(12, 12, 10, 10);
            leftVlg.spacing = 8f;
            leftVlg.childControlWidth = true;
            leftVlg.childControlHeight = true;
            leftVlg.childForceExpandHeight = false;

            // Tab selector bar
            var tabGrid = new GameObject("TabBar", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            tabGrid.transform.SetParent(leftPanel, false);
            var tabVlg = tabGrid.GetComponent<VerticalLayoutGroup>();
            tabVlg.spacing = 4f;
            tabVlg.childControlWidth = true;
            tabVlg.childControlHeight = true;
            tabVlg.childForceExpandHeight = false;

            AddTabButton(tabGrid.transform, ShowcaseTab.MultiPlay, "tab.multiplay");
            AddTabButton(tabGrid.transform, ShowcaseTab.HttpAndDb, "tab.http_db");
            AddTabButton(tabGrid.transform, ShowcaseTab.StateSync, "tab.statesync");
            AddTabButton(tabGrid.transform, ShowcaseTab.Lockstep, "tab.lockstep");
            AddTabButton(tabGrid.transform, ShowcaseTab.HotfixAndConfig, "tab.hotfix");

            // Active Tab Content Container
            RectTransform contentBox = SampleUiBuilder.CreatePanel(leftPanel, "TabContent", new Color(0.14f, 0.15f, 0.19f, 0.95f));
            contentBox.gameObject.AddComponent<LayoutElement>().flexibleHeight = 1f;
            var contentVlg = contentBox.gameObject.AddComponent<VerticalLayoutGroup>();
            contentVlg.padding = new RectOffset(12, 12, 10, 10);
            contentVlg.spacing = 8f;
            contentVlg.childControlWidth = true;
            contentVlg.childControlHeight = true;
            contentVlg.childForceExpandHeight = false;
            _tabContentRoot = contentBox;

            // 3. Bottom-Right Telemetry & Log Overlay (leaves top-right clear for 3D Arena!)
            RectTransform bottomPanel = SampleUiBuilder.CreatePanel(canvas.transform, "BottomRightLog", new Color(0.08f, 0.09f, 0.12f, 0.88f));
            bottomPanel.anchorMin = new Vector2(0f, 0f);
            bottomPanel.anchorMax = new Vector2(1f, 0f);
            bottomPanel.pivot = new Vector2(0.5f, 0f);
            bottomPanel.offsetMin = new Vector2(448f, 8f);
            bottomPanel.offsetMax = new Vector2(-8f, 250f);

            var bottomVlg = bottomPanel.gameObject.AddComponent<VerticalLayoutGroup>();
            bottomVlg.padding = new RectOffset(12, 12, 8, 8);
            bottomVlg.spacing = 6f;
            bottomVlg.childControlWidth = true;
            bottomVlg.childControlHeight = true;
            bottomVlg.childForceExpandHeight = false;

            // Metrics strip + Clear Log button
            var topRow = new GameObject("MetricsRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            topRow.transform.SetParent(bottomPanel, false);
            var topRowHlg = topRow.GetComponent<HorizontalLayoutGroup>();
            topRowHlg.spacing = 8f;
            topRowHlg.childControlWidth = true;
            topRowHlg.childControlHeight = true;
            topRowHlg.childForceExpandWidth = false;
            topRow.GetComponent<LayoutElement>().preferredHeight = 28f;

            _liveMetricsText = SampleUiBuilder.CreateText(topRow.transform, string.Empty, 13, new Color(0.45f, 0.92f, 0.68f), TextAnchor.MiddleLeft, FontStyle.Bold);
            _liveMetricsText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;

            SampleUiBuilder.CreateButton(topRow.transform, string.Empty, () =>
            {
                _logs.Clear();
                RefreshLogView();
            }, new Color(0.32f, 0.34f, 0.38f), 26f, 96f, out Text clearTxt);
            _loc.Bind(clearTxt, "common.clear_log");

            _logText = SampleUiBuilder.CreateText(bottomPanel, string.Empty, 13, new Color(0.88f, 0.90f, 0.94f), TextAnchor.UpperLeft);
            _logText.gameObject.AddComponent<LayoutElement>().flexibleHeight = 1f;
        }

        private void AddTabButton(Transform parent, ShowcaseTab tab, string locKey)
        {
            Button btn = SampleUiBuilder.CreateButton(parent, string.Empty, () => SwitchTab(tab), new Color(0.18f, 0.20f, 0.25f), 32f, 200f, out Text txt);
            _loc.Bind(txt, locKey);
            _tabButtonBgs[tab] = btn.GetComponent<Image>();
        }

        private void OnLanguageChanged()
        {
            _loc.RefreshAll();
            RebuildActiveTabControls();
            UpdateLiveMetricsBanner();
        }

        private void SwitchTab(ShowcaseTab tab)
        {
            _activeTab = tab;
            foreach (var kv in _tabButtonBgs)
            {
                kv.Value.color = kv.Key == tab ? new Color(0.18f, 0.48f, 0.84f) : new Color(0.18f, 0.20f, 0.25f);
            }

            if (_stateSyncStage != null) _stateSyncStage.SetActive(tab == ShowcaseTab.StateSync);
            if (_lockstepStage != null) _lockstepStage.SetActive(tab == ShowcaseTab.Lockstep);

            RebuildActiveTabControls();
            UpdateLiveMetricsBanner();
        }

        private void RebuildActiveTabControls()
        {
            for (int i = _tabContentRoot.childCount - 1; i >= 0; i--)
            {
                Destroy(_tabContentRoot.GetChild(i).gameObject);
            }

            switch (_activeTab)
            {
                case ShowcaseTab.MultiPlay: BuildMultiPlayControls(); break;
                case ShowcaseTab.HttpAndDb: BuildHttpDbControls(); break;
                case ShowcaseTab.StateSync: BuildStateSyncControls(); break;
                case ShowcaseTab.Lockstep: BuildLockstepControls(); break;
                case ShowcaseTab.HotfixAndConfig: BuildHotfixControls(); break;
            }
        }

        #endregion

        #region ==================== Tab 1: Multi-Play & Weak-Net ====================

        private void BuildMultiPlayControls()
        {
            AddDesc(_tabContentRoot, SampleLoc.T("mp.desc"));

            bool running = _mpServer != null && _mpServer.IsRunning;
            if (!running)
            {
                SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("mp.start"), () =>
                {
                    StartMultiPlay(3);
                    RebuildActiveTabControls();
                }, new Color(0.18f, 0.56f, 0.36f), 36f, 200f, out _);
            }
            else
            {
                SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("mp.add_client"), () =>
                {
                    AddMultiPlayClient();
                    RebuildActiveTabControls();
                }, new Color(0.20f, 0.46f, 0.78f), 32f, 200f, out _);

                SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("mp.broadcast_ping"), SendEchoFromAllMultiPlayClients, new Color(0.24f, 0.52f, 0.82f), 32f, 200f, out _);
                SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("mp.toggle_c1"), ToggleFirstClientConnection, new Color(0.68f, 0.45f, 0.16f), 32f, 200f, out _);
                SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("mp.stop"), () =>
                {
                    StopMultiPlay();
                    RebuildActiveTabControls();
                }, new Color(0.72f, 0.22f, 0.22f), 32f, 200f, out _);
            }

            Text latLbl = null;
            SampleUiBuilder.CreateLabeledSlider(_tabContentRoot, SampleLoc.T("mp.latency"), 0, 250, _mpLatencyMs, true, v =>
            {
                _mpLatencyMs = (int)v;
                if (latLbl != null) latLbl.text = $"{SampleLoc.T("mp.latency")}: {_mpLatencyMs}";
                if (_mpSwitch != null) _mpSwitch.Profile.OneWayLatencyMs = _mpLatencyMs;
            }, out latLbl);

            Text jitLbl = null;
            SampleUiBuilder.CreateLabeledSlider(_tabContentRoot, SampleLoc.T("mp.jitter"), 0, 80, _mpJitterMs, true, v =>
            {
                _mpJitterMs = (int)v;
                if (jitLbl != null) jitLbl.text = $"{SampleLoc.T("mp.jitter")}: {_mpJitterMs}";
                if (_mpSwitch != null) _mpSwitch.Profile.JitterMs = _mpJitterMs;
            }, out jitLbl);

            Text lossLbl = null;
            SampleUiBuilder.CreateLabeledSlider(_tabContentRoot, SampleLoc.T("mp.loss"), 0, 40, _mpLossPercent, true, v =>
            {
                _mpLossPercent = v;
                if (lossLbl != null) lossLbl.text = $"{SampleLoc.T("mp.loss")}: {_mpLossPercent:0}%";
                if (_mpSwitch != null) _mpSwitch.Profile.PacketLossRate = _mpLossPercent / 100f;
            }, out lossLbl);
        }

        private void StartMultiPlay(int count)
        {
            StopMultiPlay();
            _mpSwitch = new InMemoryNetworkSwitch();
            _mpSwitch.Profile.OneWayLatencyMs = _mpLatencyMs;
            _mpSwitch.Profile.JitterMs = _mpJitterMs;
            _mpSwitch.Profile.PacketLossRate = _mpLossPercent / 100f;

            _mpServer = new StellarNetServerContext(
                _mpSwitch.CreateServerTransport(),
                new NetConfig { TickRate = 60 },
                registerServerAction: (app, _) =>
                {
                    app.GlobalDispatcher.Register(9501, (session, pkt) =>
                    {
                        string msg = Encoding.UTF8.GetString(pkt.Payload, pkt.PayloadOffset, pkt.PayloadLength);
                        byte[] reply = Encoding.UTF8.GetBytes($"ServerACK[{msg}] (Conn:{session.ConnectionId})");
                        app.SendRawPacket(session, 9502, NetScope.Global, string.Empty, reply, 0, reply.Length);
                    });
                },
                unauthenticatedMsgIds: new[] { 9501 },
                name: "ShowcaseMultiPlayServer");
            _mpServer.Start();

            for (int i = 0; i < count; i++) AddMultiPlayClient();
            AppendLog(SampleLoc.T($"[Multi-Play] 已启动 1 Server + {count} Clients (单向延迟={_mpLatencyMs}ms)", $"[Multi-Play] Started 1 Server + {count} Clients (latency={_mpLatencyMs}ms)"));
        }

        private void AddMultiPlayClient()
        {
            if (_mpSwitch == null) return;
            string cid = $"Client_{_mpClients.Count + 1}";
            var transport = _mpSwitch.CreateClientTransport();
            var ctx = new StellarNetClientContext(transport, clientId: cid);
            ctx.OnConnected += c => EnqueueLog(SampleLoc.T($"[Multi-Play] {c.ClientId} 已连接服务端", $"[Multi-Play] {c.ClientId} connected to server"));
            ctx.OnDisconnected += c => EnqueueLog(SampleLoc.T($"[Multi-Play] {c.ClientId} 已断开连接", $"[Multi-Play] {c.ClientId} disconnected"));
            ctx.OnPacketReceived += (c, pkt) =>
            {
                if (pkt.MsgId == 9502)
                {
                    string reply = Encoding.UTF8.GetString(pkt.Payload, pkt.PayloadOffset, pkt.PayloadLength);
                    EnqueueLog($"[Multi-Play] {c.ClientId} <- {reply}");
                }
            };
            _mpClients.Add(ctx);
            ctx.Start();
        }

        private void SendEchoFromAllMultiPlayClients()
        {
            for (int i = 0; i < _mpClients.Count; i++)
            {
                var c = _mpClients[i];
                if (!c.IsConnected) continue;
                uint seq = ++_mpSeqCounter;
                byte[] payload = Encoding.UTF8.GetBytes($"HelloFrom_{c.ClientId}#{seq}");
                c.Transport.SendToServer(new Packet(seq, 9501, NetScope.Global, string.Empty, payload, 0, payload.Length));
            }
        }

        private void ToggleFirstClientConnection()
        {
            if (_mpClients.Count == 0) return;
            var first = _mpClients[0];
            if (first.IsConnected) first.Stop();
            else first.Start();
        }

        private void StopMultiPlay()
        {
            for (int i = 0; i < _mpClients.Count; i++) _mpClients[i]?.Dispose();
            _mpClients.Clear();
            _mpServer?.Dispose();
            _mpServer = null;
            _mpSwitch?.Dispose();
            _mpSwitch = null;
        }

        #endregion

        #region ==================== Tab 2: HTTP Weak-Net & DB ====================

        private sealed class ShowcaseWalletDoc : IEntityDocument
        {
            public string Id { get; set; }
            public long Version { get; set; }
            public DateTime UpdatedAtUtc { get; set; }
            public int Gold { get; set; }
            public int ItemsBought { get; set; }
        }

        private sealed class ShowcaseLoginReq { public string Account; }
        private sealed class ShowcaseLoginResp { public string Token; public int Gold; public long Version; }
        private sealed class ShowcaseBuyReq { public int Cost; }
        private sealed class ShowcaseBuyResp { public int RemainingGold; public int ItemsBought; public long Version; }

        private sealed class ShowcaseAuthValidator : IHttpAuthValidator
        {
            public Task<(bool IsValid, string UserId, string Error)> ValidateAsync(string bearerToken, CancellationToken ct = default)
            {
                if (!string.IsNullOrEmpty(bearerToken) && bearerToken.StartsWith("tk:", StringComparison.Ordinal))
                {
                    return Task.FromResult((true, bearerToken.Substring(3), string.Empty));
                }

                return Task.FromResult((false, string.Empty, "Missing or invalid Bearer Token"));
            }
        }

        private void InitHttpAndDbModule()
        {
            _httpDb = new InMemoryDatabaseProvider();
            _httpDb.InitializeAsync().GetAwaiter().GetResult();
            IRepository<ShowcaseWalletDoc> repo = _httpDb.GetRepository<ShowcaseWalletDoc>("wallets");
            _walletFlusher = new DirtyEntityFlusher<ShowcaseWalletDoc>(repo);

            _httpRouter = new HttpWeakNetRouter { AuthValidator = new ShowcaseAuthValidator() };
            _httpRouter.Register<ShowcaseLoginReq, ShowcaseLoginResp>("/api/showcase/login", HttpMethodType.Post, async (ctx, req) =>
            {
                string acc = string.IsNullOrWhiteSpace(req?.Account) ? "hero_01" : req.Account.Trim();
                ShowcaseWalletDoc doc = await repo.GetAsync(acc) ?? new ShowcaseWalletDoc { Id = acc, Gold = 1000 };
                await repo.UpsertAsync(doc);
                return new ShowcaseLoginResp { Token = "tk:" + acc, Gold = doc.Gold, Version = doc.Version };
            }, allowAnonymous: true);

            _httpRouter.Register<ShowcaseBuyReq, ShowcaseBuyResp>("/api/showcase/buy", HttpMethodType.Post, async (ctx, req) =>
            {
                ShowcaseWalletDoc doc = await repo.GetAsync(ctx.UserId);
                if (doc == null) throw new HttpBusinessException(4041, "用户不存在", 404);
                if (doc.Gold < req.Cost) throw new HttpBusinessException(1001, "金币不足", 400);

                doc.Gold -= req.Cost;
                doc.ItemsBought++;
                CasWriteResult cas = await repo.CompareAndSwapAsync(doc, doc.Version);
                if (!cas.Success) throw new HttpBusinessException(4091, cas.Error, 409);

                return new ShowcaseBuyResp { RemainingGold = doc.Gold, ItemsBought = doc.ItemsBought, Version = cas.CurrentVersion };
            });

            _httpClient = new StellarNetHttpClient(new InMemoryHttpTransportClient(_httpRouter));
        }

        private void BuildHttpDbControls()
        {
            AddDesc(_tabContentRoot, SampleLoc.T("http.desc"));

            InputField accInput = SampleUiBuilder.CreateInputField(_tabContentRoot, _httpAccount);
            accInput.onValueChanged.AddListener(v => _httpAccount = v);

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("http.login"), () => _ = RunHttpLoginAsync(), new Color(0.18f, 0.56f, 0.36f), 32f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("http.unauth_test"), () => _ = RunHttpUnauthTestAsync(), new Color(0.68f, 0.38f, 0.16f), 32f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("http.buy_idemp"), () => _ = RunHttpIdempotentBuyAsync(), new Color(0.20f, 0.48f, 0.80f), 32f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("http.cas_test"), () => _ = RunCasConflictDemoAsync(), new Color(0.56f, 0.32f, 0.72f), 32f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("http.flusher_test"), () => _ = RunDirtyFlusherDemoAsync(), new Color(0.22f, 0.56f, 0.62f), 32f, 200f, out _);
        }

        private async Task RunHttpLoginAsync()
        {
            HttpResult<ShowcaseLoginResp> res = await _httpClient.PostAsync<ShowcaseLoginReq, ShowcaseLoginResp>("/api/showcase/login", new ShowcaseLoginReq { Account = _httpAccount });
            if (res.Success)
            {
                _httpClient.BearerToken = res.Data.Token;
                EnqueueLog(SampleLoc.T(
                    $"[HTTP+DB] 登录成功: Token={res.Data.Token}, Gold={res.Data.Gold}, Version={res.Data.Version}",
                    $"[HTTP+DB] Login OK: Token={res.Data.Token}, Gold={res.Data.Gold}, Version={res.Data.Version}"));
            }
        }

        private async Task RunHttpUnauthTestAsync()
        {
            string saved = _httpClient.BearerToken;
            _httpClient.BearerToken = string.Empty;
            HttpResult<ShowcaseBuyResp> res = await _httpClient.PostAsync<ShowcaseBuyReq, ShowcaseBuyResp>("/api/showcase/buy", new ShowcaseBuyReq { Cost = 100 }, autoRetry: false);
            _httpClient.BearerToken = saved;
            EnqueueLog(SampleLoc.T(
                $"[HTTP] 无 Token 请求已被拦截 -> Status={res.StatusCode}, Error={res.ErrorMessage}",
                $"[HTTP] Unauthorized request blocked -> Status={res.StatusCode}, Error={res.ErrorMessage}"));
        }

        private async Task RunHttpIdempotentBuyAsync()
        {
            if (string.IsNullOrEmpty(_httpClient.BearerToken))
            {
                await RunHttpLoginAsync();
            }

            string key = $"order_{++_httpBuyCounter}";
            HttpResult<ShowcaseBuyResp> r1 = await _httpClient.PostAsync<ShowcaseBuyReq, ShowcaseBuyResp>("/api/showcase/buy", new ShowcaseBuyReq { Cost = 150 }, idempotencyKey: key);
            HttpResult<ShowcaseBuyResp> r2 = await _httpClient.PostAsync<ShowcaseBuyReq, ShowcaseBuyResp>("/api/showcase/buy", new ShowcaseBuyReq { Cost = 150 }, idempotencyKey: key);
            EnqueueLog(SampleLoc.T(
                $"[HTTP 幂等] 订单 {key} 连发两次: 第1次剩余金币={r1.Data?.RemainingGold}(次={r1.Data?.ItemsBought}) | 第2次重试剩余金币={r2.Data?.RemainingGold}(次={r2.Data?.ItemsBought}) -> 仅扣费1次！",
                $"[HTTP Idempotency] Order {key} sent twice: 1st Gold={r1.Data?.RemainingGold} | 2nd Retry Gold={r2.Data?.RemainingGold} -> Charged ONCE!"));
        }

        private async Task RunCasConflictDemoAsync()
        {
            IRepository<ShowcaseWalletDoc> repo = _httpDb.GetRepository<ShowcaseWalletDoc>("wallets");
            ShowcaseWalletDoc doc = await repo.GetAsync(_httpAccount) ?? new ShowcaseWalletDoc { Id = _httpAccount, Gold = 1000 };
            if (doc.Version == 0) await repo.UpsertAsync(doc);

            long staleVer = doc.Version;
            doc.Gold += 50;
            CasWriteResult ok = await repo.CompareAndSwapAsync(doc, staleVer);
            doc.Gold += 50;
            CasWriteResult conflict = await repo.CompareAndSwapAsync(doc, staleVer);
            EnqueueLog(SampleLoc.T(
                $"[DB 乐观锁] 首次 CAS (expected v{staleVer}): Success={ok.Success}->v{ok.CurrentVersion} | 并发过期提交 (expected v{staleVer}): Success={conflict.Success} ({conflict.Error})",
                $"[DB CAS] First CAS (v{staleVer}): OK->v{ok.CurrentVersion} | Stale Concurrent Write (v{staleVer}): Success={conflict.Success} ({conflict.Error})"));
        }

        private async Task RunDirtyFlusherDemoAsync()
        {
            for (int i = 1; i <= 10; i++)
            {
                _walletFlusher.MarkDirty(new ShowcaseWalletDoc { Id = _httpAccount, Gold = 2000 + i * 10 });
            }

            int pendingBefore = _walletFlusher.PendingCount;
            int flushed = await _walletFlusher.FlushAllAsync();
            ShowcaseWalletDoc persisted = await _httpDb.GetRepository<ShowcaseWalletDoc>("wallets").GetAsync(_httpAccount);
            EnqueueLog(SampleLoc.T(
                $"[DirtyFlusher] 连续高频修改 10 次 -> 合并为 {pendingBefore} 条脏记录，实际落盘 {flushed} 次，库内最新金币={persisted?.Gold}",
                $"[DirtyFlusher] 10 rapid mutations coalesced into {pendingBefore} dirty record -> {flushed} DB write, persisted Gold={persisted?.Gold}"));
        }

        #endregion

        #region ==================== Tab 3: StateSync 2.0 (3D AOI + Quantizer + Reconciliation) ====================

        private void InitStateSyncModule()
        {
            _aoi = new SpatialGridAoi(cellSize: 4f);
            ResetStateSyncEntities();
        }

        private void ResetStateSyncEntities()
        {
            _ssPlayerPos = NetVector3.Zero;
            _ssTick = 0;
            _aoi.Clear();
            _reconcileBuffer.Clear();
            _ssVisibleNpcs.Clear();
            _aoi.UpdateEntity(1, _ssPlayerPos);

            for (int i = 0; i < _ssNpcAngles.Count; i++)
            {
                _ssNpcAngles[i] = i * (Mathf.PI * 2f / _ssNpcAngles.Count);
            }
        }

        private void BuildStateSyncControls()
        {
            AddDesc(_tabContentRoot, SampleLoc.T("ss.desc"));
            AddDesc(_tabContentRoot, SampleLoc.T("common.controls_hint"));

            Text radLbl = null;
            SampleUiBuilder.CreateLabeledSlider(_tabContentRoot, SampleLoc.T("ss.radius"), 3f, 12f, _ssAoiRadius, false, v =>
            {
                _ssAoiRadius = v;
                if (radLbl != null) radLbl.text = $"{SampleLoc.T("ss.radius")}: {_ssAoiRadius:F1}m";
                if (_ssAoiRingVisual != null) _ssAoiRingVisual.localScale = new Vector3(_ssAoiRadius * 2f, 0.04f, _ssAoiRadius * 2f);
            }, out radLbl);

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("ss.reconcile"), TriggerServerReconciliationDemo, new Color(0.75f, 0.35f, 0.16f), 36f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("ss.reset"), ResetStateSyncEntities, new Color(0.30f, 0.34f, 0.42f), 32f, 200f, out _);
        }

        private void TickStateSync3D(float dt)
        {
            float h = Input.GetAxisRaw("Horizontal");
            float v = Input.GetAxisRaw("Vertical");
            var stepInput = new NetVector3(h * 6f * dt, 0f, v * 6f * dt);

            _ssTick++;
            _ssPlayerPos = _ssPlayerPos + stepInput;
            _ssPlayerPos = new NetVector3(Mathf.Clamp(_ssPlayerPos.X, -10f, 10f), 0f, Mathf.Clamp(_ssPlayerPos.Z, -8f, 8f));
            _reconcileBuffer.RecordPrediction(_ssTick, stepInput, _ssPlayerPos);

            // 演示 28 字节 Smallest-Three 量化压缩编解码
            var rot = Quaternion.Euler(0f, _ssTick * 2f, 0f);
            var delta = new QuantizedEntityDelta
            {
                NetId = 1,
                ServerTick = _ssTick,
                DirtyMask = StateDirtyMask.Position | StateDirtyMask.Rotation,
                Position = _ssPlayerPos,
                Rotation = new NetQuaternion(rot.x, rot.y, rot.z, rot.w)
            };

            using (var ms = new MemoryStream(64))
            using (var writer = new BinaryWriter(ms))
            {
                delta.Serialize(writer);
                byte[] bytes = ms.ToArray();
                _ssLastEncodedBytes = bytes.Length;

                var decoded = new QuantizedEntityDelta();
                using (var rms = new MemoryStream(bytes))
                using (var reader = new BinaryReader(rms))
                {
                    decoded.Deserialize(reader);
                }

                _ssLastPosErrorMm = NetVector3.Distance(delta.Position, decoded.Position) * 1000f;
                _ssLastRotErrorDeg = NetQuaternion.Angle(delta.Rotation, decoded.Rotation);
            }

            // 更新 3D 主角与 AOI 圆环
            if (_ssPlayerVisual != null)
            {
                _ssPlayerVisual.localPosition = new Vector3(_ssPlayerPos.X, 0.6f, _ssPlayerPos.Z);
                _ssPlayerVisual.localRotation = rot;
            }
            if (_ssAoiRingVisual != null)
            {
                _ssAoiRingVisual.localPosition = new Vector3(_ssPlayerPos.X, 0.05f, _ssPlayerPos.Z);
            }

            // 更新巡逻 NPC 与 SpatialGridAoi
            _aoi.UpdateEntity(1, _ssPlayerPos);
            for (int i = 0; i < _ssNpcTransforms.Count; i++)
            {
                _ssNpcAngles[i] += dt * (0.45f + i * 0.08f);
                float r = 4.5f + (i % 3) * 2.3f;
                var npcPos = new NetVector3(Mathf.Cos(_ssNpcAngles[i]) * r, 0f, Mathf.Sin(_ssNpcAngles[i]) * r);
                _ssNpcTransforms[i].localPosition = new Vector3(npcPos.X, 0.5f, npcPos.Z);
                _aoi.UpdateEntity(100 + i, npcPos);
            }

            _aoi.UpdateObserverVisibility(1, _ssAoiRadius, _aoiDelta);
            for (int i = 0; i < _aoiDelta.Entered.Count; i++) _ssVisibleNpcs.Add(_aoiDelta.Entered[i]);
            for (int i = 0; i < _aoiDelta.Left.Count; i++) _ssVisibleNpcs.Remove(_aoiDelta.Left[i]);

            for (int i = 0; i < _ssNpcRenderers.Count; i++)
            {
                bool visible = _ssVisibleNpcs.Contains(100 + i);
                _ssNpcRenderers[i].sharedMaterial = visible ? _matCyan : _matGray;
            }
        }

        private void TriggerServerReconciliationDemo()
        {
            int authTick = Math.Max(1, _ssTick - 8);
            var authPos = new NetVector3(_ssPlayerPos.X - 2.5f, 0f, _ssPlayerPos.Z);
            bool corrected = _reconcileBuffer.Reconcile(
                authTick,
                authPos,
                (pred, auth) => NetVector3.Distance(pred, auth) < 0.05f,
                (state, input) => state + input,
                out NetVector3 reconciled);

            _ssPlayerPos = reconciled;
            AppendLog(SampleLoc.T(
                $"[StateSync 2.0 校正] 权威帧 Tick={authTick} 触发拉回: Corrected={corrected}, 重放未确认输入={_reconcileBuffer.PendingCount} 帧 -> 新位置={reconciled}",
                $"[StateSync 2.0 Reconcile] AuthTick={authTick}: Corrected={corrected}, Replayed={_reconcileBuffer.PendingCount} inputs -> Pos={reconciled}"));
        }

        #endregion

        #region ==================== Tab 4: Lockstep (3D Dual-Client Determinism) ====================

        private sealed class ShowcaseLockstepSim : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld
            {
                EnableWorldBounds = true,
                WorldMin = new FixVec3(Fix64.FromInt(-5), Fix64.Zero, Fix64.FromInt(-5)),
                WorldMax = new FixVec3(Fix64.FromInt(5), Fix64.Zero, Fix64.FromInt(5))
            };
            private readonly Fix64 _speed = Fix64.FromInt(5);

            public ShowcaseLockstepSim()
            {
                World.AddBody(new LockstepBody { EntityId = 1, Position = new FixVec3(Fix64.FromInt(-3), Fix64.Zero, Fix64.Zero), Radius = Fix64.FromMilli(650) });
                World.AddBody(new LockstepBody { EntityId = 2, Position = new FixVec3(Fix64.FromInt(3), Fix64.Zero, Fix64.Zero), Radius = Fix64.FromMilli(650) });
                World.AddBody(new LockstepBody { EntityId = 100, IsStatic = true, UseBoxBounds = true, Position = FixVec3.Zero, HalfExtents = new FixVec3(Fix64.One, Fix64.One, Fix64.One) });
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput input = frame.Inputs[i];
                    LockstepBody body = World.GetBody(input.PlayerId);
                    if (body == null) continue;
                    var dir = new FixVec3(Fix64.FromRaw(input.MoveXRaw), Fix64.Zero, Fix64.FromRaw(input.MoveZRaw));
                    body.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _speed;
                }

                World.Step(fixedDeltaTime);
            }

            public ulong ComputeStateHash() => World.ComputeStateHash();
        }

        private void InitLockstepModule()
        {
            _lsServer = new LockstepFrameServer(randomSeed: 20261228UL, logicTickRate: 20);
            _lsServer.RegisterPlayer(1);
            _lsServer.RegisterPlayer(2);
            _lsServer.OnDesyncDetected += report =>
            {
                _lsDesyncAlert = true;
                EnqueueLog(SampleLoc.T(
                    $"[Lockstep 不同步告警!] Frame={report.FrameId}: P{report.PlayerA}({report.HashA:X16}) != P{report.PlayerB}({report.HashB:X16})",
                    $"[Lockstep DESYNC ALERT!] Frame={report.FrameId}: P{report.PlayerA}({report.HashA:X16}) != P{report.PlayerB}({report.HashB:X16})"));
            };

            _lsSimA = new ShowcaseLockstepSim();
            _lsSimB = new ShowcaseLockstepSim();
            _lsRunnerA = new LockstepSimulationRunner(_lsSimA, 20);
            _lsRunnerB = new LockstepSimulationRunner(_lsSimB, 20);
            _lsDesyncAlert = false;
            _lsAccumulator = 0f;
        }

        private void BuildLockstepControls()
        {
            AddDesc(_tabContentRoot, SampleLoc.T("ls.desc"));
            AddDesc(_tabContentRoot, SampleLoc.T("common.controls_hint"));

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("ls.catchup"), RunLockstepClientCCatchUp, new Color(0.18f, 0.56f, 0.36f), 34f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("ls.desync_test"), () =>
            {
                int frameId = Math.Max(1, _lsRunnerA.ExecutedFrameId);
                _lsServer.ReportClientStateHash(frameId, 1, _lsRunnerA.LastStateHash, out _);
                _lsServer.ReportClientStateHash(frameId, 2, _lsRunnerA.LastStateHash ^ 0xDEADUL, out _);
            }, new Color(0.76f, 0.24f, 0.24f), 34f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("ls.reset"), () =>
            {
                InitLockstepModule();
                AppendLog(SampleLoc.T("[Lockstep] 帧同步对局已重置", "[Lockstep] Match reset"));
            }, new Color(0.30f, 0.34f, 0.42f), 32f, 200f, out _);
        }

        private void TickLockstep3D(float dt)
        {
            _lsAccumulator += dt;
            const float step = 0.05f;
            while (_lsAccumulator >= step)
            {
                _lsAccumulator -= step;
                int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));

                // 若无键盘输入则让玩家 2 自动绕障碍物匀速巡逻，保持画面动态生动
                int botH = ((_lsServer.CurrentFrameId / 30) % 2 == 0) ? -1 : 1;
                int botV = ((_lsServer.CurrentFrameId / 20) % 2 == 0) ? 1 : -1;

                _lsServer.SubmitInput(new LockstepPlayerInput { PlayerId = 1, MoveXRaw = Fix64.FromInt(h).RawValue, MoveZRaw = Fix64.FromInt(v).RawValue });
                _lsServer.SubmitInput(new LockstepPlayerInput { PlayerId = 2, MoveXRaw = Fix64.FromInt(botH).RawValue, MoveZRaw = Fix64.FromInt(botV).RawValue });

                LockstepFrameData frame = _lsServer.SealNextFrame();
                _lsRunnerA.EnqueueFrame(frame);
                _lsRunnerB.EnqueueFrame(frame);
                _lsRunnerA.PumpAvailableFrames();
                _lsRunnerB.PumpAvailableFrames();
            }

            SyncLockstepVisuals(_lsSimA, _lsVisualsA, -6.5f);
            SyncLockstepVisuals(_lsSimB, _lsVisualsB, 6.5f);
        }

        private static void SyncLockstepVisuals(ShowcaseLockstepSim sim, List<Transform> visuals, float xOffset)
        {
            for (int i = 0; i < visuals.Count && i < 2; i++)
            {
                LockstepBody b = sim.World.GetBody(i + 1);
                if (b != null)
                {
                    visuals[i].localPosition = new Vector3(xOffset + b.Position.X.ToFloat(), 0.65f, b.Position.Z.ToFloat());
                }
            }
        }

        private void RunLockstepClientCCatchUp()
        {
            int total = _lsServer.CurrentFrameId;
            List<LockstepFrameData> history = _lsServer.GetCatchUpFrames(0, total);
            var simC = new ShowcaseLockstepSim();
            var runnerC = new LockstepSimulationRunner(simC, 20);

            long totalWireBytes = 0;
            foreach (LockstepFrameData frame in history)
            {
                using (var ms = new MemoryStream())
                {
                    using (var w = new BinaryWriter(ms, Encoding.UTF8, true)) frame.Serialize(w);
                    totalWireBytes += ms.Length;
                    ms.Position = 0;
                    var decoded = new LockstepFrameData();
                    using (var r = new BinaryReader(ms)) decoded.Deserialize(r);
                    runnerC.EnqueueFrame(decoded);
                }
            }

            int replayed = runnerC.PumpAvailableFrames(maxFramesOverride: Math.Max(1, total));
            bool match = runnerC.LastStateHash == _lsRunnerA.LastStateHash;
            AppendLog(SampleLoc.T(
                $"[Lockstep 追帧] Client C 序列化拉取 {replayed} 帧 (总流量 {totalWireBytes} 字节) 快进完毕 -> Hash={runnerC.LastStateHash:X16}, 与 Client A 一致={match}！",
                $"[Lockstep Catch-Up] Client C replayed {replayed} serialized frames ({totalWireBytes} bytes) -> Hash={runnerC.LastStateHash:X16}, ExactMatch={match}!"));
        }

        #endregion

        #region ==================== Tab 5: Hotfix & Atomic Config Hot-Reload ====================

        private sealed class DemoHotfixEntry : IServerHotfixEntry
        {
            public string Version { get; }
            private readonly string _tag;

            public DemoHotfixEntry(string version, string tag)
            {
                Version = version;
                _tag = tag;
            }

            public void RegisterServer(ServerApp serverApp, Func<byte[], int, int, Type, object> deserializeFunc, HotfixScope scope)
            {
                serverApp.GlobalDispatcher.Register(9501, (session, pkt) =>
                {
                    string body = Encoding.UTF8.GetString(pkt.Payload, pkt.PayloadOffset, pkt.PayloadLength);
                    byte[] reply = Encoding.UTF8.GetBytes($"[{_tag}] Reply({body}) @ Gen {scope.Generation}");
                    serverApp.SendRawPacket(session, 9502, NetScope.Global, string.Empty, reply, 0, reply.Length);
                });
            }

            public void BindServerComponent(ServerRoomComponent component, RoomDispatcher dispatcher, Func<byte[], int, int, Type, object> deserializeFunc) { }
            public int[] GetUnauthenticatedGlobalC2SMsgIds() => new[] { 9501 };
            public void OnHotReloaded(ServerApp serverApp, int generation, HotfixScope scope) { }
        }

        private void InitHotfixModule()
        {
            _hfTempDir = Path.Combine(Path.GetTempPath(), $"StellarNetShowcaseCfg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_hfTempDir);
            _hfConfigPath = Path.Combine(_hfTempDir, "netconfig.json");
            File.WriteAllText(_hfConfigPath, "{\"Ip\":\"127.0.0.1\",\"Port\":7777,\"TickRate\":60,\"MaxConnections\":200}");

            _hfConfigStore = new HotReloadableConfigStore<NetConfig>(
                _hfConfigPath,
                validator: cfg => cfg.TickRate > 0 && cfg.TickRate <= 240
                    ? ConfigValidationResult.Ok()
                    : ConfigValidationResult.Fail($"TickRate 越界: {cfg.TickRate}"),
                enableFileWatch: false);

            _hfSwitch = new InMemoryNetworkSwitch();
            _hfServer = new StellarNetServerContext(_hfSwitch.CreateServerTransport(), _hfConfigStore.Current, name: "HotfixDemoServer");
            _hfServer.Start();

            _hfClient = new StellarNetClientContext(_hfSwitch.CreateClientTransport(), clientId: "HotfixProbeClient");
            _hfClient.OnPacketReceived += (_, pkt) =>
            {
                if (pkt.MsgId == 9502)
                {
                    string reply = Encoding.UTF8.GetString(pkt.Payload, pkt.PayloadOffset, pkt.PayloadLength);
                    EnqueueLog($"[Hotfix Probe] Client <- {reply} (Connected={_hfClient.IsConnected})");
                }
            };
            _hfClient.Start();
            ApplyShowcaseHotfix("1.0.0-V1", "LOGIC_V1");
        }

        private void BuildHotfixControls()
        {
            AddDesc(_tabContentRoot, SampleLoc.T("hf.desc"));

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("hf.reload_ok"), () =>
            {
                File.WriteAllText(_hfConfigPath, "{\"Ip\":\"127.0.0.1\",\"Port\":7777,\"TickRate\":120,\"MaxConnections\":500}");
                bool ok = _hfConfigStore.TryReload(out string err);
                AppendLog(SampleLoc.T(
                    $"[配置热更] 成功={ok} -> Version=v{_hfConfigStore.Version}, TickRate={_hfConfigStore.Current.TickRate}, MaxConn={_hfConfigStore.Current.MaxConnections}",
                    $"[Config Reload] Success={ok} -> v{_hfConfigStore.Version}, TickRate={_hfConfigStore.Current.TickRate}, MaxConn={_hfConfigStore.Current.MaxConnections}"));
            }, new Color(0.18f, 0.56f, 0.36f), 32f, 200f, out _);

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("hf.reload_bad_json"), () =>
            {
                File.WriteAllText(_hfConfigPath, "{ corrupted_json");
                bool ok = _hfConfigStore.TryReload(out string err);
                AppendLog(SampleLoc.T(
                    $"[配置回滚] 损坏 JSON 被拒收 (Success={ok})，仍安全保留 TickRate={_hfConfigStore.Current.TickRate} (v{_hfConfigStore.Version})",
                    $"[Config Rollback] Broken JSON rejected (Success={ok}), kept TickRate={_hfConfigStore.Current.TickRate} (v{_hfConfigStore.Version})"));
            }, new Color(0.72f, 0.34f, 0.16f), 32f, 200f, out _);

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("hf.reload_bad_val"), () =>
            {
                File.WriteAllText(_hfConfigPath, "{\"Ip\":\"127.0.0.1\",\"Port\":7777,\"TickRate\":9999,\"MaxConnections\":200}");
                bool ok = _hfConfigStore.TryReload(out string err);
                AppendLog(SampleLoc.T(
                    $"[配置校验] 越界参数被拦截 (Success={ok}, {err})，仍保留 TickRate={_hfConfigStore.Current.TickRate}",
                    $"[Config Validation] Out-of-range rejected (Success={ok}, {err}), kept TickRate={_hfConfigStore.Current.TickRate}"));
            }, new Color(0.72f, 0.24f, 0.24f), 32f, 200f, out _);

            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("hf.swap_v1"), () => ApplyShowcaseHotfix("1.0.0-V1", "LOGIC_V1"), new Color(0.20f, 0.48f, 0.80f), 32f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("hf.swap_v2"), () => ApplyShowcaseHotfix("2.0.0-V2", "LOGIC_V2_NEW"), new Color(0.54f, 0.30f, 0.78f), 32f, 200f, out _);
            SampleUiBuilder.CreateButton(_tabContentRoot, SampleLoc.T("hf.send_probe"), () =>
            {
                byte[] payload = Encoding.UTF8.GetBytes("Ping");
                _hfClient.Transport.SendToServer(new Packet(++_hfProbeSeq, 9501, NetScope.Global, string.Empty, payload, 0, payload.Length));
            }, new Color(0.18f, 0.56f, 0.62f), 34f, 200f, out _);
        }

        private void ApplyShowcaseHotfix(string version, string tag)
        {
            int nextGen = ++_hfGeneration;
            var newScope = new HotfixScope(nextGen, version);
            _hfServer.HotSwapEntry(new DemoHotfixEntry(version, tag), newScope, _hfCurrentScope);
            _hfCurrentScope = newScope;
            _hfActiveVersion = version;
            AppendLog(SampleLoc.T(
                $"[零断线热切] 已切换至 {version} (Gen {nextGen})，客户端保持在线: Connected={_hfClient.IsConnected}",
                $"[Zero-Disconnect Swap] Active logic -> {version} (Gen {nextGen}), Client still Connected={_hfClient.IsConnected}"));
        }

        #endregion

        #region ==================== 3D Stage & Shared Helpers ====================

        private void EnsureCameraAndLight()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                cam = camGo.AddComponent<Camera>();
            }

            cam.transform.position = new Vector3(-2.5f, 16f, -13f);
            cam.transform.rotation = Quaternion.Euler(48f, 0f, 0f);
            cam.backgroundColor = new Color(0.09f, 0.10f, 0.13f);
            cam.clearFlags = CameraClearFlags.SolidColor;

#if UNITY_2023_1_OR_NEWER
            Light existingLight = FindFirstObjectByType<Light>();
#else
            Light existingLight = FindObjectOfType<Light>();
#endif
            if (existingLight == null)
            {
                var lightGo = new GameObject("Directional Light");
                var l = lightGo.AddComponent<Light>();
                l.type = LightType.Directional;
                l.intensity = 1.1f;
                lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            }
        }

        private void Build3DStages()
        {
            _stageRoot = new GameObject("Showcase3DStages");
            _matCyan = SampleUiBuilder.CreateSafeColorMaterial(new Color(0.18f, 0.88f, 0.92f));
            _matGray = SampleUiBuilder.CreateSafeColorMaterial(new Color(0.35f, 0.37f, 0.42f));

            // 1. StateSync 2.0 3D Stage
            _stateSyncStage = new GameObject("StateSyncStage");
            _stateSyncStage.transform.SetParent(_stageRoot.transform, false);
            _stateSyncStage.transform.position = new Vector3(3f, 0f, 2f);

            var floor1 = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor1.transform.SetParent(_stateSyncStage.transform, false);
            floor1.transform.localScale = new Vector3(22f, 0.1f, 18f);
            floor1.GetComponent<Renderer>().sharedMaterial = SampleUiBuilder.CreateSafeColorMaterial(new Color(0.16f, 0.18f, 0.22f));

            var aoiRing = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            aoiRing.transform.SetParent(_stateSyncStage.transform, false);
            aoiRing.transform.localScale = new Vector3(_ssAoiRadius * 2f, 0.04f, _ssAoiRadius * 2f);
            aoiRing.GetComponent<Renderer>().sharedMaterial = SampleUiBuilder.CreateSafeColorMaterial(new Color(0.14f, 0.42f, 0.26f));
            _ssAoiRingVisual = aoiRing.transform;

            var player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            player.transform.SetParent(_stateSyncStage.transform, false);
            player.transform.localScale = new Vector3(0.9f, 0.7f, 0.9f);
            player.GetComponent<Renderer>().sharedMaterial = SampleUiBuilder.CreateSafeColorMaterial(new Color(0.22f, 0.55f, 0.98f));
            _ssPlayerVisual = player.transform;

            for (int i = 0; i < 6; i++)
            {
                var npc = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                npc.transform.SetParent(_stateSyncStage.transform, false);
                npc.transform.localScale = Vector3.one * 0.85f;
                var r = npc.GetComponent<Renderer>();
                r.sharedMaterial = _matGray;
                _ssNpcTransforms.Add(npc.transform);
                _ssNpcRenderers.Add(r);
                _ssNpcAngles.Add(i * Mathf.PI / 3f);
            }

            // 2. Lockstep 3D Dual-Arena Stage (Left: Client A Green, Right: Client B Orange)
            _lockstepStage = new GameObject("LockstepStage");
            _lockstepStage.transform.SetParent(_stageRoot.transform, false);
            _lockstepStage.transform.position = new Vector3(2.8f, 0f, 2f);

            BuildSingleLockstepArena(_lockstepStage.transform, -6.5f, new Color(0.16f, 0.28f, 0.20f), new Color(0.24f, 0.86f, 0.45f), _lsVisualsA);
            BuildSingleLockstepArena(_lockstepStage.transform, 6.5f, new Color(0.28f, 0.20f, 0.14f), new Color(0.95f, 0.58f, 0.22f), _lsVisualsB);
        }

        private static void BuildSingleLockstepArena(Transform parent, float xOffset, Color floorColor, Color bodyColor, List<Transform> bodyList)
        {
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.transform.SetParent(parent, false);
            floor.transform.localPosition = new Vector3(xOffset, 0f, 0f);
            floor.transform.localScale = new Vector3(11f, 0.1f, 11f);
            floor.GetComponent<Renderer>().sharedMaterial = SampleUiBuilder.CreateSafeColorMaterial(floorColor);

            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.transform.SetParent(parent, false);
            wall.transform.localPosition = new Vector3(xOffset, 0.8f, 0f);
            wall.transform.localScale = new Vector3(2f, 1.5f, 2f);
            wall.GetComponent<Renderer>().sharedMaterial = SampleUiBuilder.CreateSafeColorMaterial(new Color(0.32f, 0.34f, 0.38f));

            Material mat = SampleUiBuilder.CreateSafeColorMaterial(bodyColor);
            for (int i = 0; i < 2; i++)
            {
                var unit = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                unit.transform.SetParent(parent, false);
                unit.transform.localScale = Vector3.one * 1.2f;
                unit.GetComponent<Renderer>().sharedMaterial = mat;
                bodyList.Add(unit.transform);
            }
        }

        private void UpdateLiveMetricsBanner()
        {
            if (_liveMetricsText == null) return;
            switch (_activeTab)
            {
                case ShowcaseTab.MultiPlay:
                {
                    int connected = 0;
                    for (int i = 0; i < _mpClients.Count; i++) if (_mpClients[i].IsConnected) connected++;
                    _liveMetricsText.text = SampleLoc.T(
                        $"Multi-Play: Server={(_mpServer != null && _mpServer.IsRunning ? "ON" : "OFF")} | 在线客户端={connected}/{_mpClients.Count} | 延迟={_mpLatencyMs}ms 丢包={_mpLossPercent:0}%",
                        $"Multi-Play: Server={(_mpServer != null && _mpServer.IsRunning ? "ON" : "OFF")} | Connected={connected}/{_mpClients.Count} | Latency={_mpLatencyMs}ms Loss={_mpLossPercent:0}%");
                    break;
                }
                case ShowcaseTab.HttpAndDb:
                    _liveMetricsText.text = SampleLoc.T(
                        $"HTTP+DB: Token={(string.IsNullOrEmpty(_httpClient?.BearerToken) ? "未登录" : _httpClient.BearerToken)} | 待落盘脏数据={_walletFlusher?.PendingCount ?? 0}",
                        $"HTTP+DB: Token={(string.IsNullOrEmpty(_httpClient?.BearerToken) ? "None" : _httpClient.BearerToken)} | PendingDirty={_walletFlusher?.PendingCount ?? 0}");
                    break;
                case ShowcaseTab.StateSync:
                    _liveMetricsText.text = SampleLoc.T(
                        $"StateSync 2.0: Tick={_ssTick} | AOI可见NPC={_ssVisibleNpcs.Count}/6 | 量化包={_ssLastEncodedBytes}B (位置误差={_ssLastPosErrorMm:F2}mm, 旋转误差={_ssLastRotErrorDeg:F2}°)",
                        $"StateSync 2.0: Tick={_ssTick} | AOI Visible={_ssVisibleNpcs.Count}/6 | Packet={_ssLastEncodedBytes}B (PosErr={_ssLastPosErrorMm:F2}mm, RotErr={_ssLastRotErrorDeg:F2}°)");
                    break;
                case ShowcaseTab.Lockstep:
                {
                    bool match = _lsRunnerA.LastStateHash == _lsRunnerB.LastStateHash && !_lsDesyncAlert;
                    _liveMetricsText.text = SampleLoc.T(
                        $"Lockstep: Frame={_lsRunnerA.ExecutedFrameId} | A={_lsRunnerA.LastStateHash:X8} B={_lsRunnerB.LastStateHash:X8} | {(match ? "100% 比特一致" : "检测到不同步!")}",
                        $"Lockstep: Frame={_lsRunnerA.ExecutedFrameId} | A={_lsRunnerA.LastStateHash:X8} B={_lsRunnerB.LastStateHash:X8} | {(match ? "100% BIT-EXACT MATCH" : "DESYNC DETECTED!")}");
                    break;
                }
                case ShowcaseTab.HotfixAndConfig:
                    _liveMetricsText.text = SampleLoc.T(
                        $"Hotfix: 配置 v{_hfConfigStore?.Version} (TickRate={_hfConfigStore?.Current.TickRate}) | 当前业务版本={_hfActiveVersion} | 探针在线={_hfClient?.IsConnected}",
                        $"Hotfix: Config v{_hfConfigStore?.Version} (TickRate={_hfConfigStore?.Current.TickRate}) | Logic={_hfActiveVersion} | ProbeConnected={_hfClient?.IsConnected}");
                    break;
            }
        }

        private static void AddDesc(Transform parent, string text)
        {
            Text lbl = SampleUiBuilder.CreateText(parent, text, 13, new Color(0.78f, 0.84f, 0.92f), TextAnchor.UpperLeft);
            lbl.gameObject.AddComponent<LayoutElement>().minHeight = 36f;
        }

        private void EnqueueLog(string line) => _pendingLogs.Enqueue(line);

        private void DrainPendingLogs()
        {
            bool dirty = false;
            while (_pendingLogs.TryDequeue(out string line))
            {
                AppendLogInternal(line);
                dirty = true;
            }
            if (dirty) RefreshLogView();
        }

        private void AppendLog(string line)
        {
            AppendLogInternal(line);
            RefreshLogView();
        }

        private void AppendLogInternal(string line)
        {
            _logs.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
            if (_logs.Count > 14) _logs.RemoveAt(0);
        }

        private void RefreshLogView()
        {
            if (_logText != null)
            {
                _logText.text = string.Join("\n", _logs);
            }
        }

        private static void RegisterShowcaseProtocols()
        {
            if (!GeneratedRegistryHub.TryGetMessageMetaMaps(out _, out _))
            {
                GeneratedRegistryHub.RegisterMessageMeta(
                    new Dictionary<Type, NetMessageMeta>(),
                    new Dictionary<int, Type>());
            }
        }

        #endregion
    }
}
