#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using StellarNet.Lite.Editor.Mcp;
using StellarNet.Lite.Editor.MultiPlay;
using StellarNet.Lite.Editor.ServerExport;
using StellarNet.Lite.Runtime;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;
#if !UNITY_2023_1_OR_NEWER
using UnityEditor.UIElements;
#endif

namespace StellarNet.Lite.Editor.ControlCenter
{
    /// <summary>
    /// StellarNet Lite 2.0 唯一统一现代化 UI Toolkit 控制中心。
    /// 聚合全部编辑器能力：项目总览/代码生成/快速启动与构建、网络与数据库配置、全栈脚手架、Multi-Play 与实时监控、纯 C# 服务端导出与热更、AI MCP &amp; Skills。
    /// </summary>
    public sealed class StellarNetControlCenterWindow : EditorWindow
    {
        private enum TabId
        {
            Dashboard = 0,
            ConfigAndDb = 1,
            Scaffold = 2,
            MultiPlay = 3,
            ServerHotfix = 4,
            AiMcp = 5
        }

        private static readonly Color BgRoot = new Color(0.08f, 0.095f, 0.13f);
        private static readonly Color BgSidebar = new Color(0.065f, 0.078f, 0.11f);
        private static readonly Color BgCard = new Color(0.115f, 0.14f, 0.19f);
        private static readonly Color BgCardSubtle = new Color(0.095f, 0.115f, 0.16f);
        private static readonly Color BorderSubtle = new Color(0.20f, 0.25f, 0.34f);
        private static readonly Color AccentBlue = new Color(0.23f, 0.51f, 0.96f);
        private static readonly Color AccentGreen = new Color(0.10f, 0.68f, 0.46f);
        private static readonly Color AccentPurple = new Color(0.55f, 0.36f, 0.92f);
        private static readonly Color AccentAmber = new Color(0.84f, 0.54f, 0.14f);
        private static readonly Color AccentDanger = new Color(0.80f, 0.24f, 0.28f);
        private static readonly Color TextPrimary = new Color(0.94f, 0.96f, 0.99f);
        private static readonly Color TextMuted = new Color(0.62f, 0.69f, 0.80f);

        private TabId _activeTab = TabId.Dashboard;
        private readonly Dictionary<TabId, Button> _navButtons = new Dictionary<TabId, Button>();
        private ScrollView _contentHost;
        private Label _statusBannerLabel;
        private Label _sidebarMcpPill;
        private Label _mpLiveMetricsLabel;

        [MenuItem("StellarNetLite/Control Center", false, 0)]
        public static void Open()
        {
            var win = GetWindow<StellarNetControlCenterWindow>("StellarNet 2.0");
            win.minSize = new Vector2(960f, 640f);
            win.Show();
        }

        private void CreateGUI()
        {
            VisualElement root = rootVisualElement;
            root.Clear();
            root.style.flexDirection = FlexDirection.Row;
            root.style.backgroundColor = BgRoot;
            root.style.color = TextPrimary;

            // ==================== 左侧现代导航栏 ====================
            var sidebar = new VisualElement();
            sidebar.style.width = 216f;
            sidebar.style.backgroundColor = BgSidebar;
            sidebar.style.borderRightWidth = 1f;
            sidebar.style.borderRightColor = BorderSubtle;
            sidebar.style.paddingTop = 18f;
            sidebar.style.paddingBottom = 14f;
            sidebar.style.paddingLeft = 14f;
            sidebar.style.paddingRight = 14f;

            var brand = new Label("STELLARNET LITE");
            brand.style.fontSize = 16f;
            brand.style.unityFontStyleAndWeight = FontStyle.Bold;
            brand.style.color = Color.white;
            sidebar.Add(brand);

            var verSub = new Label("v2.0 · Unified Multiplayer Suite");
            verSub.style.fontSize = 11f;
            verSub.style.color = TextMuted;
            verSub.style.marginTop = 2f;
            verSub.style.marginBottom = 14f;
            sidebar.Add(verSub);

            _sidebarMcpPill = CreateBadgePill("MCP :8095 ONLINE", AccentGreen);
            _sidebarMcpPill.style.marginBottom = 18f;
            sidebar.Add(_sidebarMcpPill);

            _navButtons.Clear();
            AddNavItem(sidebar, TabId.Dashboard, "总览与快速入口", "Dashboard");
            AddNavItem(sidebar, TabId.ConfigAndDb, "网络与数据库配置", "Config & DB");
            AddNavItem(sidebar, TabId.Scaffold, "全栈脚手架生成器", "Code Scaffold");
            AddNavItem(sidebar, TabId.MultiPlay, "同进程联调与监控", "Multi-Play");
            AddNavItem(sidebar, TabId.ServerHotfix, "纯 C# 服务端与热更", "Server & Hotfix");
            AddNavItem(sidebar, TabId.AiMcp, "AI MCP 与 Skills", "AI MCP & Skills");

            var spacer = new VisualElement();
            spacer.style.flexGrow = 1f;
            sidebar.Add(spacer);

            var footNote = new Label("Unity 2022.3 LTS ~ Unity 6+\nPure .NET 8 Server + ALC Hotfix");
            footNote.style.fontSize = 10f;
            footNote.style.color = TextMuted;
            footNote.style.unityTextAlign = TextAnchor.LowerLeft;
            sidebar.Add(footNote);

            root.Add(sidebar);

            // ==================== 右侧主内容区 ====================
            var rightPane = new VisualElement();
            rightPane.style.flexGrow = 1f;
            rightPane.style.flexDirection = FlexDirection.Column;

            // 顶部消息状态条
            var topStrip = new VisualElement();
            topStrip.style.height = 44f;
            topStrip.style.backgroundColor = BgCardSubtle;
            topStrip.style.borderBottomWidth = 1f;
            topStrip.style.borderBottomColor = BorderSubtle;
            topStrip.style.flexDirection = FlexDirection.Row;
            topStrip.style.alignItems = Align.Center;
            topStrip.style.paddingLeft = 18f;
            topStrip.style.paddingRight = 18f;

            _statusBannerLabel = new Label("就绪 · 所有功能与 MCP 通道运行正常");
            _statusBannerLabel.style.fontSize = 12f;
            _statusBannerLabel.style.color = new Color(0.68f, 0.88f, 0.78f);
            _statusBannerLabel.style.flexGrow = 1f;
            topStrip.Add(_statusBannerLabel);

            var quickCodegenBtn = CreateAccentButton("刷新静态注册表", AccentBlue, () =>
            {
                LiteProtocolScanner.ForceRun();
                NetPrefabScanner.ManualRun();
                SetBanner("静态协议、模块、组件与网络预制体常量表已全部重新生成!", true);
            });
            quickCodegenBtn.style.height = 26f;
            topStrip.Add(quickCodegenBtn);
            rightPane.Add(topStrip);

            _contentHost = new ScrollView(ScrollViewMode.Vertical);
            _contentHost.style.flexGrow = 1f;
            _contentHost.style.paddingTop = 18f;
            _contentHost.style.paddingBottom = 22f;
            _contentHost.style.paddingLeft = 22f;
            _contentHost.style.paddingRight = 22f;
            rightPane.Add(_contentHost);

            root.Add(rightPane);

            SwitchTab(_activeTab);

            root.schedule.Execute(RefreshLiveBadges).Every(600);
        }

        private void RefreshLiveBadges()
        {
            if (_sidebarMcpPill != null)
            {
                bool on = StellarNetMcpServer.IsRunning;
                _sidebarMcpPill.text = on ? $"● MCP :{StellarNetMcpServer.ActivePort} ONLINE" : "○ MCP OFFLINE";
                _sidebarMcpPill.style.backgroundColor = on ? new Color(0.08f, 0.36f, 0.24f) : new Color(0.35f, 0.14f, 0.16f);
            }

            if (_activeTab == TabId.MultiPlay && _mpLiveMetricsLabel != null)
            {
                EditorMultiPlaySession s = StellarNetMcpServer.MultiPlaySession;
                _mpLiveMetricsLabel.text = s.IsRunning && s.NetworkProfile != null
                    ? $"运行状态: 运行中  |  同进程客户端数: {s.Clients.Count}  |  延迟: {s.NetworkProfile.OneWayLatencyMs}ms  |  抖动: ±{s.NetworkProfile.JitterMs}ms  |  丢包: {s.NetworkProfile.PacketLossRate * 100f:F1}%"
                    : "运行状态: 已停止（点击下方「启动同进程多端联调」即可在当前 Editor 内同时运行 1 Server + N Clients）";
            }
        }

        private void AddNavItem(VisualElement parent, TabId id, string title, string sub)
        {
            var btn = new Button(() => SwitchTab(id));
            btn.style.height = 42f;
            btn.style.marginBottom = 6f;
            btn.style.borderTopLeftRadius = btn.style.borderTopRightRadius = btn.style.borderBottomLeftRadius = btn.style.borderBottomRightRadius = 6f;
            btn.style.borderLeftWidth = 3f;
            btn.style.borderTopWidth = btn.style.borderRightWidth = btn.style.borderBottomWidth = 0f;
            btn.style.unityTextAlign = TextAnchor.MiddleLeft;
            btn.style.paddingLeft = 10f;
            btn.text = $"{title}\n{sub}";
            btn.style.fontSize = 12f;
            parent.Add(btn);
            _navButtons[id] = btn;
        }

        private void SwitchTab(TabId tab)
        {
            _activeTab = tab;
            foreach (var kv in _navButtons)
            {
                bool active = kv.Key == tab;
                kv.Value.style.backgroundColor = active ? new Color(0.16f, 0.24f, 0.38f) : Color.clear;
                kv.Value.style.borderLeftColor = active ? AccentBlue : Color.clear;
                kv.Value.style.color = active ? Color.white : TextMuted;
            }

            _contentHost.Clear();
            switch (tab)
            {
                case TabId.Dashboard: BuildDashboardTab(); break;
                case TabId.ConfigAndDb: BuildConfigAndDbTab(); break;
                case TabId.Scaffold: BuildScaffoldTab(); break;
                case TabId.MultiPlay: BuildMultiPlayTab(); break;
                case TabId.ServerHotfix: BuildServerHotfixTab(); break;
                case TabId.AiMcp: BuildAiMcpTab(); break;
            }
        }

        #region ==================== Tab 1: Dashboard ====================

        private void BuildDashboardTab()
        {
            AddSectionHeader("项目总览与一站式快捷入口", "快速启动纯 C# 控制台服务端、打开官方双示例或一键打包多开测试程序");

            // 诊断卡片
            var diag = StellarNetCodeScaffolder.DiagnoseProject();
            bool healthy = (bool)diag["healthy"];
            var diagCard = CreateCard(healthy ? "工程健康检查 · 全部通过" : "工程健康检查 · 存在待处理项");
            foreach (string ok in (List<string>)diag["passedChecks"])
            {
                var l = new Label("  ✓  " + ok);
                l.style.color = new Color(0.45f, 0.90f, 0.65f);
                l.style.marginBottom = 3f;
                diagCard.Add(l);
            }
            foreach (string issue in (List<string>)diag["issues"])
            {
                var l = new Label("  !  " + issue);
                l.style.color = new Color(0.98f, 0.72f, 0.32f);
                l.style.marginBottom = 3f;
                diagCard.Add(l);
            }
            _contentHost.Add(diagCard);

            // 快捷动作网格
            var actCard = CreateCard("常用开发动作");
            var row1 = CreateRow();
            row1.Add(CreateAccentButton("启动纯 C# (.NET 8) 控制台服务端", AccentGreen, () =>
            {
                bool ok = StellarNetSampleBuilder.LaunchPureCSharpConsoleServer(out string info);
                SetBanner(info, ok);
            }));
            row1.Add(CreateAccentButton("重新生成协议 / 组件 / 预制体常量", AccentBlue, () =>
            {
                LiteProtocolScanner.ForceRun();
                NetPrefabScanner.ManualRun();
                SetBanner("静态代码生成已完成!", true);
            }));
            row1.Add(CreateAccentButton("为当前场景装配 AppManager (KCP)", AccentPurple, () =>
            {
                var r = StellarNetCodeScaffolder.SetupCurrentSceneLauncher("kcp");
                SetBanner(r.Message, r.Success);
            }));
            actCard.Add(row1);
            _contentHost.Add(actCard);

            // 双精品案例快捷打开与一键多开构建
            var sampleCard = CreateCard("官方双核心案例（状态同步 + 帧同步 · 支持 Bot 与多开 .exe 构建）");
            var row2 = CreateRow();
            row2.Add(CreateAccentButton("打开状态同步案例 (StateSyncDemo)", AccentBlue, () => OpenSampleScene("StateSyncDemo")));
            row2.Add(CreateAccentButton("打开帧同步案例 (LockstepDemo)", AccentPurple, () => OpenSampleScene("LockstepDemo")));
            sampleCard.Add(row2);

            var row3 = CreateRow();
            row3.style.marginTop = 8f;
            row3.Add(CreateAccentButton("构建多开 .exe: StateSyncDemo", AccentAmber, () =>
            {
                bool ok = StellarNetSampleBuilder.BuildStateSyncDemo(out string exe);
                SetBanner(ok ? "构建成功: " + exe : "构建失败，请查看 Console", ok);
            }));
            row3.Add(CreateAccentButton("构建多开 .exe: LockstepDemo", AccentAmber, () =>
            {
                bool ok = StellarNetSampleBuilder.BuildLockstepDemo(out string exe);
                SetBanner(ok ? "构建成功: " + exe : "构建失败，请查看 Console", ok);
            }));
            sampleCard.Add(row3);
            _contentHost.Add(sampleCard);
        }

        private void OpenSampleScene(string sceneName)
        {
            string path = StellarNetSampleBuilder.FindScenePath(sceneName);
            if (string.IsNullOrEmpty(path))
            {
                SetBanner($"未找到 {sceneName}.unity，请先在 Package Manager 中导入对应 Sample。", false);
                return;
            }
            EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            SetBanner("已打开场景: " + path, true);
        }

        #endregion

        #region ==================== Tab 2: Config & DB ====================

        private void BuildConfigAndDbTab()
        {
            AddSectionHeader("网络与数据库配置中心", "可视化编辑运行时 netconfig.json 与纯 C# 服务端 database_config.json");

            NetConfig netCfg = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
            var netCard = CreateCard("客户端/服务端网络配置 (StreamingAssets/NetConfig/netconfig.json)");
            var ipField = new TextField("服务器 IP") { value = netCfg.Ip };
            var portField = new IntegerField("端口 Port") { value = netCfg.Port };
            var tickField = new IntegerField("逻辑帧率 TickRate (Hz)") { value = netCfg.TickRate };
            var maxConnField = new IntegerField("最大连接数 MaxConnections") { value = netCfg.MaxConnections };
            netCard.Add(ipField);
            netCard.Add(portField);
            netCard.Add(tickField);
            netCard.Add(maxConnField);

            var saveNetBtn = CreateAccentButton("保存网络配置", AccentBlue, () =>
            {
                netCfg.Ip = ipField.value.Trim();
                netCfg.Port = (ushort)Mathf.Clamp(portField.value, 1, 65535);
                netCfg.TickRate = Mathf.Clamp(tickField.value, 10, 240);
                netCfg.MaxConnections = Mathf.Max(1, maxConnField.value);
                string cfgPath = Path.Combine(Application.streamingAssetsPath, "NetConfig", "netconfig.json");
                Directory.CreateDirectory(Path.GetDirectoryName(cfgPath));
                File.WriteAllText(cfgPath, JsonConvert.SerializeObject(netCfg, Formatting.Indented));
                AssetDatabase.Refresh();
                SetBanner("网络配置已保存: " + cfgPath, true);
            });
            saveNetBtn.style.marginTop = 10f;
            netCard.Add(saveNetBtn);
            _contentHost.Add(netCard);

            // 数据库配置卡片
            string dbCfgPath = Path.Combine(ServerExporter.ResolvePackageRootPath(), "ServerTemplate~", "Config", "database_config.json");
            DatabaseConfig dbCfg = File.Exists(dbCfgPath)
                ? JsonConvert.DeserializeObject<DatabaseConfig>(File.ReadAllText(dbCfgPath)) ?? new DatabaseConfig()
                : new DatabaseConfig();

            var dbCard = CreateCard("服务端数据库配置 (支持 InMemory JSON / MySQL / MongoDB 零侵入切换)");
            var providerField = new EnumField("数据库驱动 Provider", dbCfg.Provider);
            var connStrField = new TextField("连接字符串 ConnectionString") { value = dbCfg.ConnectionString };
            var dbNameField = new TextField("数据库名 DatabaseName") { value = dbCfg.DatabaseName };
            var flushField = new IntegerField("脏数据自动落盘周期 (秒)") { value = dbCfg.AutoFlushIntervalSeconds };
            dbCard.Add(providerField);
            dbCard.Add(connStrField);
            dbCard.Add(dbNameField);
            dbCard.Add(flushField);

            var dbBtnRow = CreateRow();
            dbBtnRow.style.marginTop = 10f;
            dbBtnRow.Add(CreateAccentButton("保存数据库配置", AccentGreen, () =>
            {
                dbCfg.Provider = (DatabaseProviderType)providerField.value;
                dbCfg.ConnectionString = connStrField.value;
                dbCfg.DatabaseName = dbNameField.value;
                dbCfg.AutoFlushIntervalSeconds = Mathf.Max(1, flushField.value);
                Directory.CreateDirectory(Path.GetDirectoryName(dbCfgPath));
                File.WriteAllText(dbCfgPath, JsonConvert.SerializeObject(dbCfg, Formatting.Indented));
                SetBanner($"数据库配置已保存 (Provider={dbCfg.Provider})", true);
            }));
            dbBtnRow.Add(CreateAccentButton("填充 MySQL 示例串", BgCardSubtle, () =>
            {
                providerField.value = DatabaseProviderType.MySql;
                connStrField.value = "Server=127.0.0.1;Port=3306;Database=stellarnet;Uid=root;Pwd=stellarnet123;SslMode=None;";
            }));
            dbBtnRow.Add(CreateAccentButton("填充 MongoDB 示例串", BgCardSubtle, () =>
            {
                providerField.value = DatabaseProviderType.MongoDb;
                connStrField.value = "mongodb://127.0.0.1:27017";
            }));
            dbCard.Add(dbBtnRow);
            _contentHost.Add(dbCard);
        }

        #endregion

        #region ==================== Tab 3: Code Scaffold ====================

        private void BuildScaffoldTab()
        {
            AddSectionHeader("全栈代码脚手架生成器", "与 AI MCP 共享同一生成内核，一键创建规范的协议、模块、房间组件、HTTP 接口与数据库实体");

            // 1. 房间玩法组件
            var roomCard = CreateCard("1. 生成房间玩法组件 (协议 + ServerRoomComponent + ClientRoomComponent)");
            var featName = new TextField("玩法名称 (如 Arena / Battle)") { value = "BattleArena" };
            var syncDrop = new PopupField<string>("同步模式", new List<string> { "StateSync", "Lockstep" }, 0);
            roomCard.Add(featName);
            roomCard.Add(syncDrop);
            roomCard.Add(CreateAccentButton("生成房间玩法组件", AccentBlue, () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldRoomComponent(featName.value, syncDrop.value);
                SetBanner(r.Message, r.Success);
            }));
            _contentHost.Add(roomCard);

            // 2. Global 模块
            var modCard = CreateCard("2. 生成全局业务模块 (协议 + ServerModule + ClientModule)");
            var modName = new TextField("模块名称 (如 Shop / Guild / Mail)") { value = "Mail" };
            modCard.Add(modName);
            modCard.Add(CreateAccentButton("生成全局业务模块", AccentPurple, () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldGlobalModule(modName.value);
                SetBanner(r.Message, r.Success);
            }));
            _contentHost.Add(modCard);

            // 3. HTTP 弱联网接口 + DB 实体
            var httpCard = CreateCard("3. 生成弱联网 HTTP 接口与数据库持久化实体");
            var epName = new TextField("接口名称 (如 ClaimQuest)") { value = "ClaimQuest" };
            var epRoute = new TextField("路由路径 Route") { value = "/api/quest/claim" };
            var entName = new TextField("数据库实体名 (如 PlayerBag)") { value = "PlayerBag" };
            httpCard.Add(epName);
            httpCard.Add(epRoute);
            httpCard.Add(entName);
            var hrow = CreateRow();
            hrow.style.marginTop = 8f;
            hrow.Add(CreateAccentButton("生成 HTTP 弱联网接口", AccentGreen, () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldHttpEndpoint(epRoute.value, epName.value);
                SetBanner(r.Message, r.Success);
            }));
            hrow.Add(CreateAccentButton("生成 DB 实体与 CAS 仓储", AccentAmber, () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldDbEntity(entName.value);
                SetBanner(r.Message, r.Success);
            }));
            httpCard.Add(hrow);
            _contentHost.Add(httpCard);
        }

        #endregion

        #region ==================== Tab 4: Multi-Play & Monitor ====================

        private void BuildMultiPlayTab()
        {
            AddSectionHeader("同进程多端联调 (Multi-Play) 与弱网模拟", "在单个 Unity Editor 内零端口启动 1 Server + N Clients，实时拖动延迟/抖动/丢包滑条");

            EditorMultiPlaySession session = StellarNetMcpServer.MultiPlaySession;
            var card = CreateCard("联调控制器");
            _mpLiveMetricsLabel = new Label("状态加载中...");
            _mpLiveMetricsLabel.style.color = new Color(0.50f, 0.90f, 0.72f);
            _mpLiveMetricsLabel.style.marginBottom = 10f;
            card.Add(_mpLiveMetricsLabel);

            var clientCountField = new IntegerField("初始客户端数量") { value = 2 };
            var latencySlider = new SliderInt("基础单向延迟 (ms)", 0, 500) { value = session.NetworkProfile != null ? session.NetworkProfile.OneWayLatencyMs : 20, showInputField = true };
            var jitterSlider = new SliderInt("网络抖动 (±ms)", 0, 200) { value = session.NetworkProfile != null ? session.NetworkProfile.JitterMs : 5, showInputField = true };
            var lossSlider = new Slider("随机丢包率 (%)", 0f, 30f) { value = session.NetworkProfile != null ? session.NetworkProfile.PacketLossRate * 100f : 0f, showInputField = true };

            latencySlider.RegisterValueChangedCallback(e => { if (session.NetworkProfile != null) session.NetworkProfile.OneWayLatencyMs = e.newValue; });
            jitterSlider.RegisterValueChangedCallback(e => { if (session.NetworkProfile != null) session.NetworkProfile.JitterMs = e.newValue; });
            lossSlider.RegisterValueChangedCallback(e => { if (session.NetworkProfile != null) session.NetworkProfile.PacketLossRate = e.newValue / 100f; });

            card.Add(clientCountField);
            card.Add(latencySlider);
            card.Add(jitterSlider);
            card.Add(lossSlider);

            var row = CreateRow();
            row.style.marginTop = 10f;
            row.Add(CreateAccentButton("启动同进程联调", AccentGreen, () =>
            {
                session.Start(Mathf.Clamp(clientCountField.value, 1, 8));
                SetBanner($"Multi-Play 已启动 (1 Server + {session.Clients.Count} Clients)", true);
            }));
            row.Add(CreateAccentButton("+ 追加客户端", AccentBlue, () =>
            {
                if (!session.IsRunning) session.Start(1);
                session.AddClient();
                SetBanner($"当前客户端总数: {session.Clients.Count}", true);
            }));
            row.Add(CreateAccentButton("停止联调", AccentDanger, () =>
            {
                session.Stop();
                SetBanner("Multi-Play 已停止", true);
            }));
            card.Add(row);
            _contentHost.Add(card);
            RefreshLiveBadges();
        }

        #endregion

        #region ==================== Tab 5: Pure C# Server & Hotfix ====================

        private void BuildServerHotfixTab()
        {
            AddSectionHeader("纯 C# (.NET 8) 控制台服务端与零断线热更新", "一键启动本地控制台服、导出独立发布包、在线推送 ALC 热更 DLL 与原子重载配置");

            var runCard = CreateCard("1. 按需勾选服务模块并启动 / 构建纯 C# (.NET 8) 控制台服务端");
            var outDirField = new TextField("服务端构建输出目录") { value = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ServerBuild")) };
            var tgStateSync = new Toggle("启用 StateSync 状态同步广场 (:7785)") { value = true };
            var tgLockstep = new Toggle("启用 Lockstep 帧同步闯关竞技场 (:7780)") { value = true };
            var tgHttp = new Toggle("启用 HTTP 弱联网与数据库接口 (:18080)") { value = true };
            var tgCore = new Toggle("启用 Core 主服与 ALC 热更管理 (:7777 / :18090)") { value = true };
            var trDrop = new PopupField<string>("传输协议", new List<string> { "kcp", "tcp" }, 0);

            runCard.Add(outDirField);
            runCard.Add(tgStateSync);
            runCard.Add(tgLockstep);
            runCard.Add(tgHttp);
            runCard.Add(tgCore);
            runCard.Add(trDrop);

            Func<string> buildProfile = () =>
            {
                var list = new List<string>();
                if (tgStateSync.value) list.Add("statesync");
                if (tgLockstep.value) list.Add("lockstep");
                if (tgHttp.value) list.Add("http");
                if (tgCore.value) list.Add("core");
                return list.Count == 4 || list.Count == 0 ? "all" : string.Join(",", list);
            };

            var row = CreateRow();
            row.style.marginTop = 8f;
            row.Add(CreateAccentButton("按所选模块启动控制台", AccentGreen, () =>
            {
                bool ok = StellarNetSampleBuilder.LaunchPureCSharpConsoleServer(out string info, buildProfile(), trDrop.value);
                SetBanner(info, ok);
            }));
            row.Add(CreateAccentButton("按所选模块构建独立 .exe (dotnet publish)", AccentBlue, () =>
            {
                bool ok = StellarNetSampleBuilder.BuildOnDemandConsoleServer(outDirField.value, buildProfile(), trDrop.value, out string msg);
                SetBanner(msg, ok);
            }));
            row.Add(CreateAccentButton("仅导出 .NET 8 源码工程", BgCardSubtle, () =>
            {
                ServerExportResult res = ServerExporter.ExportServerProject(outDirField.value);
                SetBanner(res.Success ? $"导出成功: {res.OutputDirectory}" : res.Message, res.Success);
            }));
            runCard.Add(row);
            _contentHost.Add(runCard);

            var hotfixCard = CreateCard("2. 线上零断线热更 (ALC Hotfix) 与配置热重载");
            var adminPortField = new IntegerField("服务端 Admin 端口") { value = 18090 };
            var dllField = new TextField("Hotfix DLL 路径") { value = Path.Combine(outDirField.value, "Hotfix", "StellarNet.ServerHotfix.dll") };
            hotfixCard.Add(adminPortField);
            hotfixCard.Add(dllField);

            var hrow = CreateRow();
            hrow.style.marginTop = 8f;
            hrow.Add(CreateAccentButton("查询服务端状态", AccentBlue, () => CallAdmin(adminPortField.value, "status", null)));
            hrow.Add(CreateAccentButton("零断线推送 Hotfix DLL", AccentPurple, () => CallAdmin(adminPortField.value, "hotfix", JsonConvert.SerializeObject(new { dllPath = dllField.value }))));
            hrow.Add(CreateAccentButton("原子热重载配置", AccentAmber, () => CallAdmin(adminPortField.value, "reload-config", "{}")));
            hotfixCard.Add(hrow);
            _contentHost.Add(hotfixCard);
        }

        private void CallAdmin(int port, string action, string jsonBody)
        {
            try
            {
                using (var wc = new WebClient { Encoding = Encoding.UTF8 })
                {
                    string url = $"http://127.0.0.1:{port}/admin/{action}";
                    string resp;
                    if (jsonBody == null) resp = wc.DownloadString(url);
                    else
                    {
                        wc.Headers[HttpRequestHeader.ContentType] = "application/json";
                        resp = wc.UploadString(url, "POST", jsonBody);
                    }
                    SetBanner($"Admin /{action} 成功: {resp}", true);
                }
            }
            catch (Exception ex)
            {
                SetBanner($"连接本地 Admin :{port} 失败（请先启动纯 C# 控制台服）: {ex.Message}", false);
            }
        }

        #endregion

        #region ==================== Tab 6: AI MCP & Skills ====================

        private void BuildAiMcpTab()
        {
            AddSectionHeader("AI MCP 自治通道与 Skills 知识库", "18 个 MCP Tools + Resources + Prompts，支持 Antigravity / Claude Code / Cursor / Codex 自主开发多人游戏");

            var srvCard = CreateCard("MCP Server 服务状态与权限控制");
            var portField = new IntegerField("本地监听端口 (127.0.0.1)") { value = StellarNetMcpSettings.Port };
            var roToggle = new Toggle("只读保护模式 (ReadOnly — 禁止 AI 写入代码与配置)") { value = StellarNetMcpSettings.ReadOnlyMode };
            var cgToggle = new Toggle("允许 AI 触发代码生成 (AllowCodeGen)") { value = StellarNetMcpSettings.AllowCodeGen };
            var scToggle = new Toggle("允许 AI 生成业务脚手架 (AllowScaffold)") { value = StellarNetMcpSettings.AllowScaffold };
            var cfgToggle = new Toggle("允许 AI 修改网络/数据库配置 (AllowConfigWrite)") { value = StellarNetMcpSettings.AllowConfigWrite };
            var mpToggle = new Toggle("允许 AI 控制 Multi-Play 联调 (AllowMultiPlay)") { value = StellarNetMcpSettings.AllowMultiPlay };
            var expToggle = new Toggle("允许 AI 导出服务端与构建 (AllowServerExport / Console)") { value = StellarNetMcpSettings.AllowServerExport };

            roToggle.RegisterValueChangedCallback(e => StellarNetMcpSettings.ReadOnlyMode = e.newValue);
            cgToggle.RegisterValueChangedCallback(e => StellarNetMcpSettings.AllowCodeGen = e.newValue);
            scToggle.RegisterValueChangedCallback(e => StellarNetMcpSettings.AllowScaffold = e.newValue);
            cfgToggle.RegisterValueChangedCallback(e => StellarNetMcpSettings.AllowConfigWrite = e.newValue);
            mpToggle.RegisterValueChangedCallback(e => StellarNetMcpSettings.AllowMultiPlay = e.newValue);
            expToggle.RegisterValueChangedCallback(e => { StellarNetMcpSettings.AllowServerExport = e.newValue; StellarNetMcpSettings.AllowBuildAndConsole = e.newValue; });

            srvCard.Add(portField);
            srvCard.Add(roToggle);
            srvCard.Add(cgToggle);
            srvCard.Add(scToggle);
            srvCard.Add(cfgToggle);
            srvCard.Add(mpToggle);
            srvCard.Add(expToggle);

            var row = CreateRow();
            row.style.marginTop = 8f;
            row.Add(CreateAccentButton("应用端口并重启 MCP", AccentGreen, () =>
            {
                StellarNetMcpSettings.Port = portField.value;
                bool ok = StellarNetMcpServer.Restart();
                SetBanner(ok ? $"MCP Server 已重启于 {StellarNetMcpSettings.EndpointUrl}" : StellarNetMcpServer.LastError, ok);
            }));
            row.Add(CreateAccentButton("复制 MCP JSON 配置", AccentBlue, () =>
            {
                EditorGUIUtility.systemCopyBuffer = StellarNetMcpSettings.BuildMcpJsonSnippet();
                SetBanner("已复制 MCP JSON 配置到剪贴板!", true);
            }));
            srvCard.Add(row);
            _contentHost.Add(srvCard);

            // Skills 一键安装卡片
            var skillCard = CreateCard("一键安装 StellarNet 2.0 完整 AI Skills（含 4 份专项实战参考指南）");
            var srow = CreateRow();
            srow.Add(CreateAccentButton("安装到 Antigravity", AccentPurple, () => InstallSkill("antigravity")));
            srow.Add(CreateAccentButton("安装到 Claude Code", AccentBlue, () => InstallSkill("claude")));
            srow.Add(CreateAccentButton("安装到 Cursor", AccentGreen, () => InstallSkill("cursor")));
            srow.Add(CreateAccentButton("安装到 Codex", AccentAmber, () => InstallSkill("codex")));
            skillCard.Add(srow);
            _contentHost.Add(skillCard);

            // 审计日志
            var logCard = CreateCard("最近 MCP 调用审计日志");
            var entries = StellarNetMcpAuditLog.GetSnapshot(12);
            if (entries.Count == 0)
            {
                var empty = new Label("暂无 MCP 调用记录。AI 通过 http://127.0.0.1:8095/mcp 调用后将实时记录在此。");
                empty.style.color = TextMuted;
                logCard.Add(empty);
            }
            else
            {
                foreach (var e in entries)
                {
                    var line = new Label($"[{e.TimestampUtc}] {e.ToolName}  |  {(e.Success ? "OK" : "DENIED/ERR")} ({e.DurationMs}ms)  —  {e.Summary}");
                    line.style.fontSize = 11f;
                    line.style.color = e.Success ? new Color(0.62f, 0.88f, 0.72f) : new Color(0.96f, 0.56f, 0.52f);
                    logCard.Add(line);
                }
            }
            _contentHost.Add(logCard);
        }

        private void InstallSkill(string target)
        {
            var r = StellarNetMcpSettings.InstallSkillToProject(target);
            SetBanner(r.Message, r.Success);
        }

        #endregion

        #region ==================== 现代 UI Toolkit 组件构建辅助 ====================

        private void AddSectionHeader(string title, string subtitle)
        {
            var h = new Label(title);
            h.style.fontSize = 20f;
            h.style.unityFontStyleAndWeight = FontStyle.Bold;
            h.style.color = Color.white;
            _contentHost.Add(h);

            var s = new Label(subtitle);
            s.style.fontSize = 12f;
            s.style.color = TextMuted;
            s.style.marginTop = 2f;
            s.style.marginBottom = 16f;
            _contentHost.Add(s);
        }

        private VisualElement CreateCard(string title)
        {
            var card = new VisualElement();
            card.style.backgroundColor = BgCard;
            card.style.borderTopLeftRadius = card.style.borderTopRightRadius = card.style.borderBottomLeftRadius = card.style.borderBottomRightRadius = 10f;
            card.style.borderTopWidth = card.style.borderBottomWidth = card.style.borderLeftWidth = card.style.borderRightWidth = 1f;
            card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor = card.style.borderRightColor = BorderSubtle;
            card.style.paddingTop = 14f;
            card.style.paddingBottom = 14f;
            card.style.paddingLeft = 16f;
            card.style.paddingRight = 16f;
            card.style.marginBottom = 14f;

            var t = new Label(title);
            t.style.fontSize = 14f;
            t.style.unityFontStyleAndWeight = FontStyle.Bold;
            t.style.color = Color.white;
            t.style.marginBottom = 10f;
            card.Add(t);
            return card;
        }

        private static VisualElement CreateRow()
        {
            var r = new VisualElement();
            r.style.flexDirection = FlexDirection.Row;
            r.style.flexWrap = Wrap.Wrap;
            return r;
        }

        private static Button CreateAccentButton(string text, Color bg, Action onClick)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = 32f;
            btn.style.paddingLeft = 14f;
            btn.style.paddingRight = 14f;
            btn.style.marginRight = 8f;
            btn.style.marginBottom = 4f;
            btn.style.backgroundColor = bg;
            btn.style.color = Color.white;
            btn.style.unityFontStyleAndWeight = FontStyle.Bold;
            btn.style.borderTopLeftRadius = btn.style.borderTopRightRadius = btn.style.borderBottomLeftRadius = btn.style.borderBottomRightRadius = 6f;
            btn.style.borderTopWidth = btn.style.borderBottomWidth = btn.style.borderLeftWidth = btn.style.borderRightWidth = 0f;
            return btn;
        }

        private static Label CreateBadgePill(string text, Color bg)
        {
            var l = new Label(text);
            l.style.fontSize = 11f;
            l.style.unityFontStyleAndWeight = FontStyle.Bold;
            l.style.color = Color.white;
            l.style.backgroundColor = bg;
            l.style.paddingTop = 4f;
            l.style.paddingBottom = 4f;
            l.style.paddingLeft = 8f;
            l.style.paddingRight = 8f;
            l.style.borderTopLeftRadius = l.style.borderTopRightRadius = l.style.borderBottomLeftRadius = l.style.borderBottomRightRadius = 10f;
            return l;
        }

        private void SetBanner(string msg, bool ok)
        {
            if (_statusBannerLabel == null) return;
            _statusBannerLabel.text = msg;
            _statusBannerLabel.style.color = ok ? new Color(0.55f, 0.94f, 0.72f) : new Color(0.98f, 0.56f, 0.52f);
        }

        #endregion
    }
}
#endif
