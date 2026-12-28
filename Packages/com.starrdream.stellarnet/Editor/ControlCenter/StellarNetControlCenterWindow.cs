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
using StellarNet.Lite.Editor.Tools;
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
        private StellarNetMcpPageView _mcpPageView;
        private ScrollView _contentHost;
        private Label _statusBannerLabel;
        private Label _sidebarMcpPill;
        private Label _mpLiveMetricsLabel;
        private Button _checkUpdateBtn;
        private VisualElement _updateBanner;
        private Label _updateBannerLabel;
        private Button _updateNowBtn;
        private Button _viewReleaseBtn;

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

            var verSub = new Label($"v{StellarNetVersionUpdater.GetInstalledVersion()} · Unified Multiplayer Suite");
            verSub.style.fontSize = 11f;
            verSub.style.color = TextMuted;
            verSub.style.marginTop = 2f;
            verSub.style.marginBottom = 14f;
            sidebar.Add(verSub);

            _sidebarMcpPill = CreateBadgePill($"● MCP :{StellarNetMcpSettings.EffectivePort} ONLINE", AccentGreen);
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

            _checkUpdateBtn = CreateAccentButton("检查更新", new Color(0.18f, 0.24f, 0.34f), TriggerManualVersionCheck);
            _checkUpdateBtn.style.height = 26f;
            topStrip.Add(_checkUpdateBtn);

            var quickCodegenBtn = CreateAccentButton("刷新静态注册表", AccentBlue, () =>
            {
                LiteProtocolScanner.ForceRun();
                NetPrefabScanner.ManualRun();
                SetBanner("静态协议、模块、组件与网络预制体常量表已全部重新生成!", true);
            });
            quickCodegenBtn.style.height = 26f;
            topStrip.Add(quickCodegenBtn);
            rightPane.Add(topStrip);

            // UnitySkills 风格全局版本更新提示条（发现新版本时自动展开）
            _updateBanner = BuildGlobalUpdateBanner();
            rightPane.Add(_updateBanner);

            _contentHost = new ScrollView(ScrollViewMode.Vertical);
            _contentHost.style.flexGrow = 1f;
            _contentHost.style.paddingTop = 18f;
            _contentHost.style.paddingBottom = 22f;
            _contentHost.style.paddingLeft = 22f;
            _contentHost.style.paddingRight = 22f;
            rightPane.Add(_contentHost);

            root.Add(rightPane);

            SwitchTab(_activeTab);
            RefreshUpdateBanner();

            // 打开窗口时自动后台检查 GitHub 新版本（遵守 6 小时缓存，零卡顿）
            StellarNetVersionUpdater.OnStateChanged -= OnVersionUpdaterStateChanged;
            StellarNetVersionUpdater.OnStateChanged += OnVersionUpdaterStateChanged;
            if (StellarNetVersionUpdater.AutoCheckEnabled)
            {
                StellarNetVersionUpdater.CheckForUpdates(force: false);
            }

            root.schedule.Execute(RefreshLiveBadges).Every(600);
        }

        private void OnDisable()
        {
            StellarNetVersionUpdater.OnStateChanged -= OnVersionUpdaterStateChanged;
        }

        private void OnVersionUpdaterStateChanged()
        {
            EditorApplication.delayCall += () =>
            {
                if (this == null) return;
                RefreshUpdateBanner();
                if (_activeTab == TabId.Dashboard) SwitchTab(TabId.Dashboard);
            };
        }

        private VisualElement BuildGlobalUpdateBanner()
        {
            var bar = new VisualElement();
            bar.style.display = DisplayStyle.None;
            bar.style.flexDirection = FlexDirection.Row;
            bar.style.alignItems = Align.Center;
            bar.style.flexWrap = Wrap.Wrap;
            bar.style.backgroundColor = new Color(0.08f, 0.26f, 0.22f);
            bar.style.borderBottomWidth = 1f;
            bar.style.borderBottomColor = new Color(0.16f, 0.62f, 0.44f);
            bar.style.paddingTop = 7f;
            bar.style.paddingBottom = 7f;
            bar.style.paddingLeft = 18f;
            bar.style.paddingRight = 14f;

            _updateBannerLabel = new Label();
            _updateBannerLabel.style.fontSize = 12f;
            _updateBannerLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            _updateBannerLabel.style.color = new Color(0.75f, 0.98f, 0.86f);
            _updateBannerLabel.style.flexGrow = 1f;
            bar.Add(_updateBannerLabel);

            _updateNowBtn = CreateAccentButton("一键更新 (GitHub)", AccentGreen, () =>
            {
                string tag = StellarNetVersionUpdater.LatestRemote?.TagName ?? StellarNetVersionUpdater.DefaultBranch;
                ExecuteGitHubUpdate(tag);
            });
            _updateNowBtn.style.height = 25f;
            bar.Add(_updateNowBtn);

            _viewReleaseBtn = CreateAccentButton("查看版本", AccentBlue, () =>
            {
                string url = StellarNetVersionUpdater.LatestRemote?.ReleaseUrl ?? "https://github.com/StarrDream/StellarNetLite/tree/v2";
                Application.OpenURL(url);
            });
            _viewReleaseBtn.style.height = 25f;
            bar.Add(_viewReleaseBtn);

            var dismissBtn = CreateAccentButton("×", new Color(0.16f, 0.34f, 0.28f), () =>
            {
                StellarNetVersionUpdater.DismissLatest();
                RefreshUpdateBanner();
            });
            dismissBtn.style.height = 25f;
            dismissBtn.style.paddingLeft = 9f;
            dismissBtn.style.paddingRight = 9f;
            bar.Add(dismissBtn);

            return bar;
        }

        private void RefreshUpdateBanner()
        {
            if (_checkUpdateBtn != null)
            {
                _checkUpdateBtn.text = StellarNetVersionUpdater.IsChecking ? "检查中..." : "检查更新";
                _checkUpdateBtn.SetEnabled(!StellarNetVersionUpdater.IsChecking && !StellarNetVersionUpdater.IsUpdating);
            }

            if (_updateBanner == null) return;
            bool show = StellarNetVersionUpdater.HasAvailableUpdate || StellarNetVersionUpdater.IsUpdating;
            _updateBanner.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            if (!show) return;

            if (StellarNetVersionUpdater.IsUpdating)
            {
                _updateBannerLabel.text = "正在通过 Unity Package Manager 从 GitHub 拉取并更新 StellarNet Lite，请稍候...";
                _updateNowBtn?.SetEnabled(false);
                return;
            }

            var remote = StellarNetVersionUpdater.LatestRemote;
            string localVer = StellarNetVersionUpdater.GetInstalledVersion();
            _updateBannerLabel.text = $"发现 GitHub 新版本 v{remote.Version}（当前 v{localVer} · {remote.SourceLabel}）";
            _updateNowBtn?.SetEnabled(true);
        }

        private void TriggerManualVersionCheck()
        {
            SetBanner("正在连接 GitHub 检查最新版本...", true);
            RefreshUpdateBanner();
            StellarNetVersionUpdater.CheckForUpdates(force: true, (ok, summary) =>
            {
                SetBanner(summary, ok);
                RefreshUpdateBanner();
            });
        }

        private void ExecuteGitHubUpdate(string targetRef)
        {
            var src = StellarNetVersionUpdater.DetectInstallSource();
            if (src.Kind == StellarNetVersionUpdater.InstallSourceKind.LocalFileGitRepo)
            {
                int choice = EditorUtility.DisplayDialogComplex(
                    "更新 StellarNet Lite",
                    $"检测到当前包以本地 Git 仓库路径挂载：\n{src.LocalRepoRoot}\n\n请选择更新方式：",
                    "Git Pull 同步最新 v2",
                    "取消",
                    "切换为 GitHub UPM 地址更新");
                if (choice == 0)
                {
                    var pullRes = StellarNetVersionUpdater.PullLocalGitRepo(src.LocalRepoRoot);
                    SetBanner(pullRes.Message, pullRes.Success);
                    RefreshUpdateBanner();
                }
                else if (choice == 2)
                {
                    SetBanner($"正在切换并从 GitHub 更新至 {targetRef}...", true);
                    StellarNetVersionUpdater.UpdateViaUpmGitUrl(targetRef, (ok, msg) =>
                    {
                        SetBanner(msg, ok);
                        RefreshUpdateBanner();
                    });
                }
                return;
            }

            SetBanner($"正在通过 Unity Package Manager 从 GitHub 更新至 {targetRef}...", true);
            StellarNetVersionUpdater.UpdateViaUpmGitUrl(targetRef, (ok, msg) =>
            {
                SetBanner(msg, ok);
                RefreshUpdateBanner();
            });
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

            // 版本检测与 GitHub 一键更新卡片
            var updCard = CreateCard("版本管理与 GitHub 一键更新");
            string curVer = StellarNetVersionUpdater.GetInstalledVersion();
            var remoteInfo = StellarNetVersionUpdater.LatestRemote;
            var installSrc = StellarNetVersionUpdater.DetectInstallSource();
            string modeDesc = installSrc.Kind == StellarNetVersionUpdater.InstallSourceKind.GitUrl
                ? "UPM Git URL"
                : (installSrc.Kind == StellarNetVersionUpdater.InstallSourceKind.LocalFileGitRepo ? "本地 Git 仓库挂载 (file:)" : "本地包");
            string remoteStr = remoteInfo != null ? $"v{remoteInfo.Version} ({remoteInfo.SourceLabel})" : "尚未检查";

            var verLine = new Label($"当前已安装版本: v{curVer}   |   GitHub 最新版本: {remoteStr}   |   安装来源: {modeDesc}");
            verLine.style.fontSize = 12f;
            verLine.style.color = StellarNetVersionUpdater.HasAvailableUpdate ? new Color(0.55f, 0.96f, 0.72f) : TextPrimary;
            verLine.style.marginBottom = 6f;
            updCard.Add(verLine);

            var autoChkToggle = new Toggle("打开 Control Center 时自动后台检查 GitHub 更新") { value = StellarNetVersionUpdater.AutoCheckEnabled };
            autoChkToggle.style.marginBottom = 8f;
            autoChkToggle.RegisterValueChangedCallback(e => StellarNetVersionUpdater.AutoCheckEnabled = e.newValue);
            updCard.Add(autoChkToggle);

            var updRow = CreateRow();
            updRow.Add(CreateAccentButton("立即检查 GitHub 更新", AccentBlue, TriggerManualVersionCheck));
            updRow.Add(CreateAccentButton(
                StellarNetVersionUpdater.HasAvailableUpdate && remoteInfo != null
                    ? $"立即更新至 v{remoteInfo.Version}"
                    : "直接更新至 GitHub 最新 v2",
                AccentGreen,
                () => ExecuteGitHubUpdate(StellarNetVersionUpdater.HasAvailableUpdate && remoteInfo != null ? remoteInfo.TagName : StellarNetVersionUpdater.DefaultBranch)));
            updRow.Add(CreateAccentButton("打开 GitHub 仓库", BgCardSubtle, () => Application.OpenURL("https://github.com/StarrDream/StellarNetLite/tree/v2")));
            updCard.Add(updRow);
            _contentHost.Add(updCard);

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

            // 数据库配置卡片（写入工程 Assets/StreamingAssets/NetConfig/database_config.json，避免只读 PackageCache 报错）
            string dbCfgReadPath = ServerExporter.ResolveProjectDatabaseConfigPath(forWrite: false);
            string dbCfgWritePath = ServerExporter.ResolveProjectDatabaseConfigPath(forWrite: true);
            DatabaseConfig dbCfg = File.Exists(dbCfgReadPath)
                ? JsonConvert.DeserializeObject<DatabaseConfig>(File.ReadAllText(dbCfgReadPath)) ?? new DatabaseConfig()
                : new DatabaseConfig();

            var dbCard = CreateCard("服务端数据库配置 (StreamingAssets/NetConfig/database_config.json · 支持 InMemory / MySQL / MongoDB)");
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
                Directory.CreateDirectory(Path.GetDirectoryName(dbCfgWritePath));
                File.WriteAllText(dbCfgWritePath, JsonConvert.SerializeObject(dbCfg, Formatting.Indented));
                AssetDatabase.Refresh();
                SetBanner($"数据库配置已保存至工程 (Provider={dbCfg.Provider}): {dbCfgWritePath}", true);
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
            AddSectionHeader("纯 C# (.NET 8) 服务端导出、构建与零断线热更新", "自动打包框架核心 + 你的项目纯 C# 业务代码与静态协议注册表，一键导出独立发布包 / Linux / Windows / Docker");

            ServerExportOptions savedOpts = ServerExportOptions.LoadSaved();

            var runCard = CreateCard("1. 正式项目服务端导出与按需构建配置");
            var outDirField = new TextField("导出输出目录") { value = savedOpts.OutputDirectory };
            var bizDirsField = new TextField("项目业务纯 C# 目录 (分号分隔)") { value = savedOpts.BusinessSourceDirs };
            bizDirsField.tooltip = "填入你项目中不含 UnityEngine 的 Shared/Server 目录（自动跳过 Client/Editor 与 MonoBehaviour 文件）";
            var includeGenToggle = new Toggle("自动打包 Assets/StellarNetLiteGenerated 服务端协议与模块注册表") { value = savedOpts.IncludeGeneratedRegistries };
            var bizTargetDrop = new PopupField<string>("业务代码导出目标", new List<string> { "Host (编译进主服)", "Hotfix (编译为热更 DLL)" }, savedOpts.BusinessTarget == ServerBusinessTarget.Hotfix ? 1 : 0);
            var runtimeChoices = new List<string> { "portable", "win-x64", "linux-x64" };
            int runtimeIdx = Math.Max(0, runtimeChoices.IndexOf(savedOpts.TargetRuntime));
            var runtimeDrop = new PopupField<string>("发布目标平台", runtimeChoices, runtimeIdx);

            var tgStateSync = new Toggle("启用 StateSync 状态同步广场 (:7785)") { value = true };
            var tgLockstep = new Toggle("启用 Lockstep 帧同步闯关竞技场 (:7780)") { value = true };
            var tgHttp = new Toggle("启用 HTTP 弱联网与数据库接口 (:18080)") { value = true };
            var tgCore = new Toggle("启用 Core 主服与 ALC 热更管理 (:7777 / :18090)") { value = true };
            var trDrop = new PopupField<string>("传输协议", new List<string> { "kcp", "tcp" }, 0);

            runCard.Add(outDirField);
            runCard.Add(bizDirsField);
            runCard.Add(includeGenToggle);
            runCard.Add(bizTargetDrop);
            runCard.Add(runtimeDrop);
            runCard.Add(tgStateSync);
            runCard.Add(tgLockstep);
            runCard.Add(tgHttp);
            runCard.Add(tgCore);
            runCard.Add(trDrop);

            Func<ServerExportOptions> collectOpts = () =>
            {
                var o = new ServerExportOptions
                {
                    OutputDirectory = outDirField.value.Trim(),
                    BusinessSourceDirs = bizDirsField.value.Trim(),
                    IncludeGeneratedRegistries = includeGenToggle.value,
                    BusinessTarget = bizTargetDrop.index == 1 ? ServerBusinessTarget.Hotfix : ServerBusinessTarget.Host,
                    TargetRuntime = runtimeDrop.value
                };
                o.Save();
                return o;
            };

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
            row.Add(CreateAccentButton("导出并构建发布包 (dotnet publish)", AccentBlue, () =>
            {
                LiteProtocolScanner.ForceRun();
                bool ok = StellarNetSampleBuilder.BuildOnDemandConsoleServer(collectOpts(), buildProfile(), trDrop.value, out string msg);
                SetBanner(msg, ok);
            }));
            row.Add(CreateAccentButton("仅导出 .NET 8 源码工程", BgCardSubtle, () =>
            {
                LiteProtocolScanner.ForceRun();
                ServerExportResult res = ServerExporter.ExportServerProject(collectOpts());
                SetBanner(res.Message, res.Success);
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
            hrow.Add(CreateAccentButton("编译热更包 Hotfix DLL", AccentGreen, () =>
            {
                var buildRes = ServerExporter.BuildHotfixDll(outDirField.value.Trim());
                if (buildRes.Success) dllField.value = buildRes.DllPath;
                SetBanner(buildRes.Message, buildRes.Success);
            }));
            hrow.Add(CreateAccentButton("零断线推送 Hotfix DLL", AccentPurple, () => CallAdmin(adminPortField.value, "hotfix", JsonConvert.SerializeObject(new { dllPath = dllField.value }))));
            hrow.Add(CreateAccentButton("查询服务端状态", AccentBlue, () => CallAdmin(adminPortField.value, "status", null)));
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

        #region ==================== Tab 6: AI MCP & Skills (UnitySkills 风格工作台) ====================

        private void BuildAiMcpTab()
        {
            AddSectionHeader("AI MCP 自治工作台与 Skills 中心", "参考 UnitySkills 交互布局：实时状态顶栏 + 25 项工具技能目录试跑 + 客户端一键配置 + 3 档安全策略 + 审计统计");
            if (_mcpPageView == null)
            {
                _mcpPageView = new StellarNetMcpPageView(SetBanner);
            }
            var host = new VisualElement();
            host.style.flexGrow = 1f;
            _contentHost.Add(host);
            _mcpPageView.Mount(host);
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
