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
    /// StellarNet Lite 2.0 控制中心（现代中性暗色 · 整数清晰字号 · 插件化按需启用 · Unity 2022.3 LTS ~ Unity 6+）。
    /// </summary>
    public sealed class StellarNetControlCenterWindow : EditorWindow
    {
        private enum TabId
        {
            Overview = 0,
            Config = 1,
            ServerAndHotfix = 2,
            DevAndScaffold = 3,
            AiMcp = 4
        }

        // 高对比度中性暗色 Token（严格整数像素字号 >= 12px，杜绝模糊与低对比度）
        internal static readonly Color BgCanvas = new Color(0.118f, 0.118f, 0.125f);       // #1E1E20 (贴合 Unity 原生暗色)
        internal static readonly Color BgSidebar = new Color(0.098f, 0.098f, 0.106f);      // #19191B
        internal static readonly Color BgSurface = new Color(0.149f, 0.149f, 0.161f);      // #262629
        internal static readonly Color BgInset = new Color(0.110f, 0.110f, 0.118f);        // #1C1C1E
        internal static readonly Color BgButtonSec = new Color(0.204f, 0.204f, 0.220f);    // #343438
        internal static readonly Color BorderHairline = new Color(0.227f, 0.227f, 0.247f); // #3A3A3F
        internal static readonly Color BorderStrong = new Color(0.290f, 0.290f, 0.314f);   // #4A4A50
        internal static readonly Color BrandPrimary = new Color(0.145f, 0.388f, 0.922f);   // #2563EB
        internal static readonly Color SemanticOk = new Color(0.133f, 0.773f, 0.369f);     // #22C55E
        internal static readonly Color SemanticWarn = new Color(0.920f, 0.580f, 0.120f);   // #EB941F
        internal static readonly Color SemanticErr = new Color(0.880f, 0.240f, 0.240f);    // #E03D3D
        internal static readonly Color TextPrimary = new Color(0.960f, 0.960f, 0.970f);    // #F5F5F7
        internal static readonly Color TextSecondary = new Color(0.820f, 0.820f, 0.845f);  // #D1D1D7
        internal static readonly Color TextMuted = new Color(0.660f, 0.660f, 0.700f);      // #A8A8B3

        [SerializeField] private TabId _activeTab = TabId.Overview;
        [SerializeField] private int _configSubTab; // 0: 插件启用, 1: 网络与端口, 2: 数据库(仅启用时可见), 3: 安全与运维
        [SerializeField] private int _devSubTab;    // 0: Multi-Play, 1: 脚手架

        private readonly Dictionary<TabId, Button> _navButtons = new Dictionary<TabId, Button>();
        private StellarNetMcpPageView _mcpPageView;
        private ScrollView _contentHost;
        private Label _statusBannerLabel;
        private VisualElement _sidebarMcpDot;
        private Label _sidebarMcpLabel;
        private Label _mpLiveMetricsLabel;
        private Button _checkUpdateBtn;
        private VisualElement _updateBanner;
        private Label _updateBannerLabel;
        private Button _updateNowBtn;

        private NetConfig _draftNetConfig;
        private ServerProfileConfig _draftProfile;
        private DatabaseConfig _draftDbConfig;
        private HotfixBuildResult _lastHotfixBuild;

        [MenuItem("StellarNetLite/Control Center", false, 0)]
        public static void Open()
        {
            var win = GetWindow<StellarNetControlCenterWindow>("StellarNet Lite");
            win.minSize = new Vector2(940f, 600f);
            win.Show();
        }

        private void ReloadConfigDrafts()
        {
            _draftNetConfig = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
            _draftProfile = ServerExporter.LoadProjectServerProfile();
            _draftDbConfig = ServerExporter.LoadProjectDatabaseConfig();
        }

        private void CreateGUI()
        {
            ReloadConfigDrafts();

            VisualElement root = rootVisualElement;
            root.Clear();
            root.style.flexDirection = FlexDirection.Row;
            root.style.flexGrow = 1f;
            root.style.height = Length.Percent(100);
            root.style.overflow = Overflow.Hidden;
            root.style.backgroundColor = BgCanvas;
            root.style.color = TextPrimary;

            // ==================== 左侧导航栏 ====================
            var sidebar = new VisualElement();
            sidebar.style.width = 196f;
            sidebar.style.flexShrink = 0f;
            sidebar.style.backgroundColor = BgSidebar;
            sidebar.style.borderRightWidth = 1f;
            sidebar.style.borderRightColor = BorderHairline;
            sidebar.style.paddingTop = 16f;
            sidebar.style.paddingBottom = 14f;
            sidebar.style.paddingLeft = 12f;
            sidebar.style.paddingRight = 12f;

            var brandRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, justifyContent = Justify.SpaceBetween, marginBottom = 6f } };
            var brand = new Label("StellarNet Lite");
            brand.style.fontSize = 14f;
            brand.style.unityFontStyleAndWeight = FontStyle.Bold;
            brand.style.color = TextPrimary;
            brandRow.Add(brand);

            var verPill = new Label("v" + StellarNetVersionUpdater.GetInstalledVersion());
            verPill.style.fontSize = 12f;
            verPill.style.color = TextSecondary;
            verPill.style.backgroundColor = BgButtonSec;
            verPill.style.paddingTop = 2f;
            verPill.style.paddingBottom = 2f;
            verPill.style.paddingLeft = 6f;
            verPill.style.paddingRight = 6f;
            SetRadius(verPill, 4f);
            brandRow.Add(verPill);
            sidebar.Add(brandRow);

            var mcpRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    marginTop = 4f,
                    marginBottom = 16f,
                    paddingTop = 6f,
                    paddingBottom = 6f,
                    paddingLeft = 8f,
                    paddingRight = 8f,
                    backgroundColor = BgInset
                }
            };
            SetRadius(mcpRow, 5f);
            SetBorder(mcpRow, 1f, BorderHairline);
            _sidebarMcpDot = new VisualElement { style = { width = 8f, height = 8f, marginRight = 8f, backgroundColor = SemanticOk } };
            SetRadius(_sidebarMcpDot, 4f);
            _sidebarMcpLabel = new Label($"MCP :{StellarNetMcpSettings.EffectivePort}");
            _sidebarMcpLabel.style.fontSize = 12f;
            _sidebarMcpLabel.style.color = TextSecondary;
            mcpRow.Add(_sidebarMcpDot);
            mcpRow.Add(_sidebarMcpLabel);
            sidebar.Add(mcpRow);

            _navButtons.Clear();
            AddNavItem(sidebar, TabId.Overview, "概览");
            AddNavItem(sidebar, TabId.Config, "配置与插件");
            AddNavItem(sidebar, TabId.ServerAndHotfix, "服务端与热更");
            AddNavItem(sidebar, TabId.DevAndScaffold, "联调与脚手架");
            AddNavItem(sidebar, TabId.AiMcp, "MCP & Skills");

            var spacer = new VisualElement { style = { flexGrow = 1f } };
            sidebar.Add(spacer);

            var footNote = new Label("Unity 2022.3 ~ 6+\n.NET 8 Modular Server");
            footNote.style.fontSize = 12f;
            footNote.style.color = TextMuted;
            footNote.style.paddingLeft = 4f;
            sidebar.Add(footNote);
            root.Add(sidebar);

            // ==================== 右侧主工作区（严格约束 minHeight=0 确保鼠标滚轮顺畅滚动） ====================
            var rightPane = new VisualElement
            {
                style =
                {
                    flexGrow = 1f,
                    flexShrink = 1f,
                    minHeight = 0f,
                    overflow = Overflow.Hidden,
                    flexDirection = FlexDirection.Column
                }
            };

            var topStrip = new VisualElement();
            topStrip.style.height = 44f;
            topStrip.style.flexShrink = 0f;
            topStrip.style.backgroundColor = BgSidebar;
            topStrip.style.borderBottomWidth = 1f;
            topStrip.style.borderBottomColor = BorderHairline;
            topStrip.style.flexDirection = FlexDirection.Row;
            topStrip.style.alignItems = Align.Center;
            topStrip.style.paddingLeft = 20f;
            topStrip.style.paddingRight = 16f;

            _statusBannerLabel = new Label("就绪");
            _statusBannerLabel.style.fontSize = 12f;
            _statusBannerLabel.style.color = TextSecondary;
            _statusBannerLabel.style.flexGrow = 1f;
            _statusBannerLabel.style.overflow = Overflow.Hidden;
            topStrip.Add(_statusBannerLabel);

            _checkUpdateBtn = CreateSecondaryButton("检查更新", TriggerManualVersionCheck, 28f);
            topStrip.Add(_checkUpdateBtn);

            var codegenBtn = CreateSecondaryButton("刷新注册表", () =>
            {
                LiteProtocolScanner.ForceRun();
                NetPrefabScanner.ManualRun();
                SetBanner("静态协议、模块与房间组件注册表已更新", true);
            }, 28f);
            codegenBtn.style.marginRight = 0f;
            topStrip.Add(codegenBtn);
            rightPane.Add(topStrip);

            _updateBanner = BuildGlobalUpdateBanner();
            _updateBanner.style.flexShrink = 0f;
            rightPane.Add(_updateBanner);

            _contentHost = new ScrollView(ScrollViewMode.Vertical);
            _contentHost.style.flexGrow = 1f;
            _contentHost.style.flexShrink = 1f;
            _contentHost.style.minHeight = 0f;
            _contentHost.verticalScrollerVisibility = ScrollerVisibility.Auto;
            _contentHost.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            _contentHost.mouseWheelScrollSize = 48f;
            _contentHost.contentContainer.style.paddingTop = 20f;
            _contentHost.contentContainer.style.paddingBottom = 28f;
            _contentHost.contentContainer.style.paddingLeft = 24f;
            _contentHost.contentContainer.style.paddingRight = 24f;
            rightPane.Add(_contentHost);

            root.Add(rightPane);

            SwitchTab(_activeTab);
            RefreshUpdateBanner();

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
                if (_activeTab == TabId.Overview) SwitchTab(TabId.Overview);
            };
        }

        private void RefreshLiveBadges()
        {
            if (_sidebarMcpDot != null && _sidebarMcpLabel != null)
            {
                bool on = StellarNetMcpServer.IsRunning;
                _sidebarMcpDot.style.backgroundColor = on ? SemanticOk : SemanticErr;
                _sidebarMcpLabel.text = on ? $"MCP :{StellarNetMcpServer.ActivePort}" : "MCP 已停止";
            }

            if (_activeTab == TabId.DevAndScaffold && _devSubTab == 0 && _mpLiveMetricsLabel != null)
            {
                EditorMultiPlaySession s = StellarNetMcpServer.MultiPlaySession;
                _mpLiveMetricsLabel.text = s.IsRunning && s.NetworkProfile != null
                    ? $"运行中  |  客户端 {s.Clients.Count}  |  延迟 {s.NetworkProfile.OneWayLatencyMs}ms  |  抖动 ±{s.NetworkProfile.JitterMs}ms  |  丢包 {s.NetworkProfile.PacketLossRate * 100f:F1}%"
                    : "未运行";
            }
        }

        private void AddNavItem(VisualElement sidebar, TabId id, string title)
        {
            var btn = new Button(() => SwitchTab(id)) { text = title };
            btn.style.height = 34f;
            btn.style.marginBottom = 4f;
            btn.style.paddingLeft = 10f;
            btn.style.paddingRight = 10f;
            btn.style.unityTextAlign = TextAnchor.MiddleLeft;
            btn.style.fontSize = 13f;
            btn.style.backgroundColor = Color.clear;
            btn.style.color = TextSecondary;
            SetBorder(btn, 0f, Color.clear);
            SetRadius(btn, 5f);
            sidebar.Add(btn);
            _navButtons[id] = btn;
        }

        private void SwitchTab(TabId tab)
        {
            _activeTab = tab;
            foreach (var kv in _navButtons)
            {
                bool active = kv.Key == tab;
                kv.Value.style.backgroundColor = active ? BgButtonSec : Color.clear;
                kv.Value.style.color = active ? TextPrimary : TextSecondary;
                kv.Value.style.unityFontStyleAndWeight = active ? FontStyle.Bold : FontStyle.Normal;
            }

            _contentHost.Clear();
            _contentHost.scrollOffset = Vector2.zero;

            switch (tab)
            {
                case TabId.Overview: BuildOverviewTab(); break;
                case TabId.Config: BuildConfigTab(); break;
                case TabId.ServerAndHotfix: BuildServerAndHotfixTab(); break;
                case TabId.DevAndScaffold: BuildDevAndScaffoldTab(); break;
                case TabId.AiMcp: BuildAiMcpTab(); break;
            }
        }

        #region ==================== 全局更新提示条 ====================

        private VisualElement BuildGlobalUpdateBanner()
        {
            var bar = new VisualElement();
            bar.style.display = DisplayStyle.None;
            bar.style.flexDirection = FlexDirection.Row;
            bar.style.alignItems = Align.Center;
            bar.style.flexWrap = Wrap.Wrap;
            bar.style.backgroundColor = new Color(0.12f, 0.18f, 0.28f);
            bar.style.borderBottomWidth = 1f;
            bar.style.borderBottomColor = new Color(0.22f, 0.38f, 0.62f);
            bar.style.paddingTop = 8f;
            bar.style.paddingBottom = 8f;
            bar.style.paddingLeft = 20f;
            bar.style.paddingRight = 16f;

            _updateBannerLabel = new Label();
            _updateBannerLabel.style.fontSize = 12f;
            _updateBannerLabel.style.color = TextPrimary;
            _updateBannerLabel.style.flexGrow = 1f;
            bar.Add(_updateBannerLabel);

            _updateNowBtn = CreatePrimaryButton("立即更新", () =>
            {
                string tag = StellarNetVersionUpdater.LatestRemote?.TagName ?? StellarNetVersionUpdater.DefaultBranch;
                ExecuteGitHubUpdate(tag);
            }, 26f);
            bar.Add(_updateNowBtn);

            bar.Add(CreateSecondaryButton("查看版本", () =>
            {
                Application.OpenURL(StellarNetVersionUpdater.LatestRemote?.ReleaseUrl ?? "https://github.com/StarrDream/StellarNetLite/tree/v2");
            }, 26f));

            var closeBtn = CreateSecondaryButton("忽略", () =>
            {
                StellarNetVersionUpdater.DismissLatest();
                RefreshUpdateBanner();
            }, 26f);
            closeBtn.style.marginRight = 0f;
            bar.Add(closeBtn);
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
                _updateBannerLabel.text = "正在通过 Unity Package Manager 拉取 GitHub 更新...";
                _updateNowBtn?.SetEnabled(false);
                return;
            }

            var remote = StellarNetVersionUpdater.LatestRemote;
            _updateBannerLabel.text = $"检测到新版本 v{remote.Version}（当前 v{StellarNetVersionUpdater.GetInstalledVersion()}）";
            _updateNowBtn?.SetEnabled(true);
        }

        private void TriggerManualVersionCheck()
        {
            SetBanner("正在检查 GitHub 最新版本...", true);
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
                    $"当前工程以本地 Git 仓库挂载：\n{src.LocalRepoRoot}\n\n请选择更新方式：",
                    "Git Pull 同步最新 v2",
                    "取消",
                    "切换为 GitHub UPM 更新");
                if (choice == 0)
                {
                    var pullRes = StellarNetVersionUpdater.PullLocalGitRepo(src.LocalRepoRoot);
                    SetBanner(pullRes.Message, pullRes.Success);
                    RefreshUpdateBanner();
                }
                else if (choice == 2)
                {
                    StellarNetVersionUpdater.UpdateViaUpmGitUrl(targetRef, (ok, msg) => { SetBanner(msg, ok); RefreshUpdateBanner(); });
                }
                return;
            }

            SetBanner($"正在更新至 {targetRef}...", true);
            StellarNetVersionUpdater.UpdateViaUpmGitUrl(targetRef, (ok, msg) => { SetBanner(msg, ok); RefreshUpdateBanner(); });
        }

        #endregion

        #region ==================== Page 1: 概览 ====================

        private void BuildOverviewTab()
        {
            AddPageHeader("概览", "工程健康状态、当前已启用插件与快捷入口");

            var diag = StellarNetCodeScaffolder.DiagnoseProject();
            bool healthy = (bool)diag["healthy"];
            var prof = ServerExporter.LoadProjectServerProfile();
            var remote = StellarNetVersionUpdater.LatestRemote;
            var plugins = prof.GetEnabledPluginNames();

            var kpiRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginBottom = 14f } };
            kpiRow.Add(CreateMetricTile("当前版本", "v" + StellarNetVersionUpdater.GetInstalledVersion(),
                remote != null ? $"GitHub 最新 v{remote.Version}" : "点击右上角检查更新",
                StellarNetVersionUpdater.HasAvailableUpdate ? BrandPrimary : SemanticOk));
            kpiRow.Add(CreateMetricTile("已启用插件", $"{plugins.Count} 个",
                string.Join(" · ", plugins),
                TextSecondary));
            kpiRow.Add(CreateMetricTile("工程健康度", healthy ? "正常" : "需处理",
                healthy ? $"{((List<string>)diag["passedChecks"]).Count} 项检查通过" : $"{((List<string>)diag["issues"]).Count} 项待修复",
                healthy ? SemanticOk : SemanticWarn));
            _contentHost.Add(kpiRow);

            var diagCard = CreateSectionCard("双端能力一致性 & 工程检查");
            var parity = ServerExporter.InspectFeatureParity(prof);
            AddStatusLine(diagCard, !parity.HasAnyMismatch,
                parity.HasAnyMismatch
                    ? "检测到客户端代码引用了未在能力清单中启用的功能，请点击下方「同步双端能力」或前往配置页勾选。"
                    : $"双端能力严格一致（已扫描 {parity.ScannedFiles} 个业务脚本，模式: {(prof.EnableHotfix ? "Hotfix DLL" : "Host 直编")}）");
            foreach (string ok in (List<string>)diag["passedChecks"]) AddStatusLine(diagCard, true, ok);
            foreach (string issue in (List<string>)diag["issues"]) AddStatusLine(diagCard, false, issue);

            var diagAct = CreateRow(10f);
            diagAct.Add(CreateSecondaryButton("扫描并同步双端能力", () =>
            {
                bool changed = ServerExporter.AutoDetectUsedPluginsFromProject(_draftProfile, out string report);
                if (changed) ServerExporter.SaveProjectServerProfile(_draftProfile);
                SetBanner(report, true);
                SwitchTab(TabId.Overview);
            }));
            diagAct.Add(CreateSecondaryButton("重新生成静态注册表", () =>
            {
                LiteProtocolScanner.ForceRun();
                NetPrefabScanner.ManualRun();
                SetBanner("静态注册表已刷新", true);
                SwitchTab(TabId.Overview);
            }));
            diagAct.Add(CreateSecondaryButton("装配当前场景 AppManager", () =>
            {
                var r = StellarNetCodeScaffolder.SetupCurrentSceneLauncher(prof.Transport);
                SetBanner(r.Message, r.Success);
            }));
            diagAct.Add(CreateSecondaryButton("能力与配置", () => SwitchTab(TabId.Config)));
            diagCard.Add(diagAct);
            _contentHost.Add(diagCard);

            var verCard = CreateSectionCard("版本更新");
            var autoChk = new Toggle("打开窗口时自动后台检查 GitHub 更新") { value = StellarNetVersionUpdater.AutoCheckEnabled };
            autoChk.style.fontSize = 12f;
            autoChk.style.marginBottom = 10f;
            autoChk.RegisterValueChangedCallback(e => StellarNetVersionUpdater.AutoCheckEnabled = e.newValue);
            verCard.Add(autoChk);

            var verRow = CreateRow();
            verRow.Add(CreateSecondaryButton("检查 GitHub 更新", TriggerManualVersionCheck));
            verRow.Add(CreatePrimaryButton(
                StellarNetVersionUpdater.HasAvailableUpdate && remote != null ? $"更新至 v{remote.Version}" : "同步 GitHub v2 最新版",
                () => ExecuteGitHubUpdate(StellarNetVersionUpdater.HasAvailableUpdate && remote != null ? remote.TagName : StellarNetVersionUpdater.DefaultBranch)));
            verRow.Add(CreateSecondaryButton("打开 GitHub 仓库", () => Application.OpenURL("https://github.com/StarrDream/StellarNetLite/tree/v2")));
            verCard.Add(verRow);
            _contentHost.Add(verCard);

            var sampleCard = CreateSectionCard("官方参考示例");
            var sRow = CreateRow();
            sRow.Add(CreateSecondaryButton("打开 StateSyncDemo", () => OpenSampleScene("StateSyncDemo")));
            sRow.Add(CreateSecondaryButton("打开 LockstepDemo", () => OpenSampleScene("LockstepDemo")));
            sRow.Add(CreateSecondaryButton("构建 StateSyncDemo.exe", () =>
            {
                bool ok = StellarNetSampleBuilder.BuildStateSyncDemo(out string exe);
                SetBanner(ok ? "构建完成: " + exe : "构建失败，请查看 Console", ok);
            }));
            sRow.Add(CreateSecondaryButton("构建 LockstepDemo.exe", () =>
            {
                bool ok = StellarNetSampleBuilder.BuildLockstepDemo(out string exe);
                SetBanner(ok ? "构建完成: " + exe : "构建失败，请查看 Console", ok);
            }));
            sampleCard.Add(sRow);
            _contentHost.Add(sampleCard);
        }

        private void OpenSampleScene(string sceneName)
        {
            string path = StellarNetSampleBuilder.FindScenePath(sceneName);
            if (string.IsNullOrEmpty(path))
            {
                SetBanner($"未找到 {sceneName}.unity，请先通过 Package Manager 导入对应 Sample。", false);
                return;
            }
            EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            SetBanner("已打开场景: " + path, true);
        }

        #endregion

        #region ==================== Page 2: 配置与插件（纯插件勾选 + 自动检测 + 动态隐藏未启用插件） ====================

        private void BuildConfigTab()
        {
            AddPageHeader("配置与插件", "插件化按需启用：未勾选的插件不会出现在配置项、导出源码和编译产物中");

            // 动态构建子标签：未启用 Persistence 插件时，「数据库配置」子标签直接不出现！
            var tabIds = new List<int> { 0, 1 };
            var tabNames = new List<string> { "插件启用", "网络与端口" };
            if (_draftProfile.EnablePersistence)
            {
                tabIds.Add(2);
                tabNames.Add("数据库");
            }
            tabIds.Add(3);
            tabNames.Add("安全与运维");

            if (!tabIds.Contains(_configSubTab)) _configSubTab = 0;
            int activePos = tabIds.IndexOf(_configSubTab);

            BuildSubTabStrip(tabNames.ToArray(), activePos, pos =>
            {
                _configSubTab = tabIds[pos];
                SwitchTab(TabId.Config);
            });

            switch (_configSubTab)
            {
                case 0: BuildConfigPluginsSubTab(); break;
                case 1: BuildConfigNetworkSubTab(); break;
                case 2: BuildConfigDatabaseSubTab(); break;
                case 3: BuildConfigSecurityOpsSubTab(); break;
            }

            var saveBar = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.SpaceBetween,
                    flexWrap = Wrap.Wrap,
                    marginTop = 10f,
                    paddingTop = 12f,
                    borderTopWidth = 1f,
                    borderTopColor = BorderHairline
                }
            };
            var hint = new Label("配置落盘目录: Assets/StreamingAssets/NetConfig/");
            hint.style.fontSize = 12f;
            hint.style.color = TextMuted;
            saveBar.Add(hint);

            var btns = CreateRow();
            btns.Add(CreateSecondaryButton("放弃修改", () =>
            {
                ReloadConfigDrafts();
                SetBanner("已重新加载磁盘配置", true);
                SwitchTab(TabId.Config);
            }));
            var saveBtn = CreatePrimaryButton("保存配置", SaveAllConfigs);
            saveBtn.style.marginRight = 0f;
            btns.Add(saveBtn);
            saveBar.Add(btns);
            _contentHost.Add(saveBar);
        }

        private void BuildConfigPluginsSubTab()
        {
            var parity = ServerExporter.InspectFeatureParity(_draftProfile);
            string FormatParityTag(string key, string baseSubtitle)
            {
                var item = parity.Items.Find(x => x.Key == key);
                if (item == null) return baseSubtitle;
                if (item.HasClientServerMismatch) return "[需同步: 客户端已引用] " + baseSubtitle;
                if (item.UsedByClient && item.UsedByServer) return "[双端已引用] " + baseSubtitle;
                if (item.UsedByClient) return "[客户端已引用] " + baseSubtitle;
                if (item.UsedByServer) return "[服务端已引用] " + baseSubtitle;
                return baseSubtitle;
            }

            var detectCard = CreateSectionCard("双端统一能力清单（客户端启用什么，服务端必定配备对应处理）");

            var desc = new Label("采用清晰的三层架构：1) Core 底座永远双端常驻，统一共用 1 个游戏主端口；2) 双端对称能力包由本清单同步控制客户端与服务端；3) 服务端基础设施按需启用。");
            desc.style.fontSize = 12f;
            desc.style.color = TextSecondary;
            desc.style.whiteSpace = WhiteSpace.Normal;
            desc.style.marginBottom = 10f;
            detectCard.Add(desc);

            var scanRow = CreateRow();
            scanRow.style.marginBottom = 12f;
            scanRow.Add(CreateSecondaryButton("扫描项目代码并同步双端能力", () =>
            {
                bool found = ServerExporter.AutoDetectUsedPluginsFromProject(_draftProfile, out string report);
                SetBanner(report, found);
                SwitchTab(TabId.Config);
            }));
            detectCard.Add(scanRow);

            // Layer 1: 必选核心提示行（永远常驻）
            var coreRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    backgroundColor = BgInset,
                    paddingTop = 8f,
                    paddingBottom = 8f,
                    paddingLeft = 10f,
                    paddingRight = 10f,
                    marginBottom = 8f
                }
            };
            SetRadius(coreRow, 4f);
            SetBorder(coreRow, 1f, BorderHairline);
            var coreLbl = new Label("Layer 1 · Core 底座（双端永远常驻） —  KCP/TCP 主端口 + 登录鉴权 + 房间调度 + 心跳监控 + 安全限流");
            coreLbl.style.fontSize = 12f;
            coreLbl.style.color = TextPrimary;
            coreRow.Add(coreLbl);
            detectCard.Add(coreRow);

            // Layer 2: 双端对称能力包
            AddPluginCheckbox(detectCard, "Lockstep 帧同步（双端）",
                FormatParityTag("Lockstep", "Fix64 定点数 + 确定性碰撞 + 封帧器（运行在游戏主端口 Room 内）"),
                _draftProfile.EnableLockstep, v => _draftProfile.EnableLockstep = v);

            AddPluginCheckbox(detectCard, "StateSync 状态同步（双端）",
                FormatParityTag("StateSync", "2D 空间网格 AOI + 28B 量化 + 预测回滚（运行在游戏主端口 Room 内）"),
                _draftProfile.EnableStateSync, v => _draftProfile.EnableStateSync = v);

            AddPluginCheckbox(detectCard, "ObjectSync 实体同步（双端）",
                FormatParityTag("ObjectSync", "基于房间组件的 NetTransform / NetAnimator 自动同步"),
                _draftProfile.EnableObjectSync, v => _draftProfile.EnableObjectSync = v);

            AddPluginCheckbox(detectCard, "Replay 录像回放（双端）",
                FormatParityTag("Replay", "房间录制流、分段下载与确定性回放"),
                _draftProfile.EnableReplay, v => _draftProfile.EnableReplay = v);

            AddPluginCheckbox(detectCard, "HttpWeakNet 弱联网（双端）",
                FormatParityTag("HttpWeakNet", "HTTP 路由分发 + Token 鉴权 + 幂等防重（独立 HTTP 端口）"),
                _draftProfile.EnableHttpWeakNet, v => _draftProfile.EnableHttpWeakNet = v);

            var sep = new VisualElement { style = { height = 1f, backgroundColor = BorderHairline, marginTop = 8f, marginBottom = 8f } };
            detectCard.Add(sep);

            // Layer 3: 服务端基础设施
            AddPluginCheckbox(detectCard, "Persistence 数据库仓储（服务端）",
                FormatParityTag("Persistence", "InMemory / MySQL / MongoDB 驱动 + CAS 乐观锁 + Write-Behind"),
                _draftProfile.EnablePersistence, v => { _draftProfile.EnablePersistence = v; SwitchTab(TabId.Config); });

            AddPluginCheckbox(detectCard, "ALC 业务热更新 DLL（服务端）",
                "关闭 = 业务直接编入 ServerHost（默认最简）；开启 = 业务编入可零断线热切的热更 DLL",
                _draftProfile.EnableHotfix, v => _draftProfile.EnableHotfix = v);

            _contentHost.Add(detectCard);
        }

        private static void AddPluginCheckbox(VisualElement parent, string title, string subtitle, bool value, Action<bool> onChanged)
        {
            var row = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.SpaceBetween,
                    paddingTop = 6f,
                    paddingBottom = 6f,
                    paddingLeft = 4f,
                    paddingRight = 4f,
                    borderBottomWidth = 1f,
                    borderBottomColor = new Color(0.18f, 0.18f, 0.20f)
                }
            };

            var toggle = new Toggle(title) { value = value };
            toggle.style.fontSize = 13f;
            toggle.style.color = TextPrimary;
            toggle.style.minWidth = 240f;
            toggle.RegisterValueChangedCallback(e => onChanged(e.newValue));
            row.Add(toggle);

            var sub = new Label(subtitle);
            sub.style.fontSize = 12f;
            sub.style.color = TextMuted;
            sub.style.flexGrow = 1f;
            sub.style.whiteSpace = WhiteSpace.Normal;
            sub.style.unityTextAlign = TextAnchor.MiddleRight;
            row.Add(sub);

            parent.Add(row);
        }

        private void BuildConfigNetworkSubTab()
        {
            var netCard = CreateSectionCard("Core 网络与房间生命周期 (netconfig.json)");
            var trChoices = new List<string> { "kcp", "tcp" };
            int trIdx = Math.Max(0, trChoices.IndexOf((_draftProfile.Transport ?? "kcp").ToLowerInvariant()));
            var trField = new PopupField<string>("传输层协议", trChoices, trIdx);
            trField.style.fontSize = 12f;
            trField.RegisterValueChangedCallback(e => _draftProfile.Transport = e.newValue);
            netCard.Add(trField);

            AddTextField(netCard, "监听 / 连接 IP", _draftNetConfig.Ip, v => _draftNetConfig.Ip = v.Trim());
            AddIntField(netCard, "Core 主服端口", _draftNetConfig.Port, v => _draftNetConfig.Port = (ushort)Mathf.Clamp(v, 1, 65535));
            AddIntField(netCard, "主服 Tick 频率 (Hz)", _draftNetConfig.TickRate, v => _draftNetConfig.TickRate = Mathf.Clamp(v, 10, 240));
            AddIntField(netCard, "最大连接数", _draftNetConfig.MaxConnections, v => _draftNetConfig.MaxConnections = Mathf.Max(1, v));
            AddTextField(netCard, "最低客户端版本号", _draftNetConfig.MinClientVersion, v => _draftNetConfig.MinClientVersion = v.Trim());
            AddIntField(netCard, "房间工作线程数 (0=自动)", _draftNetConfig.RoomWorkerCount, v => _draftNetConfig.RoomWorkerCount = Mathf.Max(0, v));
            AddIntField(netCard, "房间最大存活 (小时)", _draftNetConfig.MaxRoomLifetimeHours, v => _draftNetConfig.MaxRoomLifetimeHours = Mathf.Max(1, v));
            AddIntField(netCard, "大厅离线保留 (分钟)", _draftNetConfig.OfflineTimeoutLobbyMinutes, v => _draftNetConfig.OfflineTimeoutLobbyMinutes = Mathf.Max(1, v));
            AddIntField(netCard, "房间重连保留 (分钟)", _draftNetConfig.OfflineTimeoutRoomMinutes, v => _draftNetConfig.OfflineTimeoutRoomMinutes = Mathf.Max(1, v));
            AddIntField(netCard, "空房间清理 (分钟)", _draftNetConfig.EmptyRoomTimeoutMinutes, v => _draftNetConfig.EmptyRoomTimeoutMinutes = Mathf.Max(1, v));
            _contentHost.Add(netCard);

            // 仅渲染已勾选能力包的专属参数（所有房间玩法均共用上方唯一游戏主端口，不再多开多余端口）
            if (_draftProfile.EnableLockstep)
            {
                var lsCard = CreateSectionCard("Lockstep 帧同步参数（复用游戏主端口）");
                AddIntField(lsCard, "逻辑帧率 (Hz)", _draftProfile.LockstepTickRate, v => _draftProfile.LockstepTickRate = Mathf.Clamp(v, 10, 60));
                AddIntField(lsCard, "长对局快照间隔 (帧)", _draftProfile.LockstepSnapshotIntervalFrames, v => _draftProfile.LockstepSnapshotIntervalFrames = Mathf.Max(20, v));
                _contentHost.Add(lsCard);
            }

            if (_draftProfile.EnableStateSync)
            {
                var ssCard = CreateSectionCard("StateSync 状态同步参数（复用游戏主端口）");
                AddIntField(ssCard, "广播频率 (Hz)", _draftProfile.StateSyncBroadcastHz, v => _draftProfile.StateSyncBroadcastHz = Mathf.Clamp(v, 10, 60));
                var aoiField = new FloatField("AOI 空间网格边长 (m)") { value = _draftProfile.StateSyncAoiCellSize };
                aoiField.style.fontSize = 12f;
                aoiField.RegisterValueChangedCallback(e => _draftProfile.StateSyncAoiCellSize = Mathf.Max(1f, e.newValue));
                ssCard.Add(aoiField);
                _contentHost.Add(ssCard);
            }

            if (_draftProfile.EnableHttpWeakNet)
            {
                var httpCard = CreateSectionCard("HttpWeakNet 弱联网插件参数");
                AddIntField(httpCard, "HTTP 监听端口", _draftProfile.HttpPort, v => _draftProfile.HttpPort = (ushort)Mathf.Clamp(v, 1, 65535));
                AddTextField(httpCard, "HTTP 绑定地址", _draftProfile.HttpBindHost, v => _draftProfile.HttpBindHost = v.Trim());
                _contentHost.Add(httpCard);
            }
        }

        private void BuildConfigDatabaseSubTab()
        {
            var dbCard = CreateSectionCard("Persistence 数据库插件配置 (database_config.json)");
            var note = new Label("导出时仅引入此处选定驱动的 NuGet 包（如 InMemory 不包含 MySqlConnector / MongoDB.Driver）。");
            note.style.fontSize = 12f;
            note.style.color = TextSecondary;
            note.style.whiteSpace = WhiteSpace.Normal;
            note.style.marginBottom = 10f;
            dbCard.Add(note);

            var providerField = new EnumField("数据库驱动", _draftDbConfig.Provider);
            providerField.style.fontSize = 12f;
            var connField = new TextField("连接字符串") { value = _draftDbConfig.ConnectionString ?? string.Empty };
            connField.style.fontSize = 12f;
            var nameField = new TextField("数据库名") { value = _draftDbConfig.DatabaseName ?? "stellarnet" };
            nameField.style.fontSize = 12f;
            var localDirField = new TextField("InMemory 快照目录") { value = _draftDbConfig.LocalJsonDirectory ?? string.Empty };
            localDirField.style.fontSize = 12f;
            var flushField = new IntegerField("Write-Behind 落盘间隔 (秒)") { value = _draftDbConfig.AutoFlushIntervalSeconds };
            flushField.style.fontSize = 12f;

            providerField.RegisterValueChangedCallback(e => _draftDbConfig.Provider = (DatabaseProviderType)e.newValue);
            connField.RegisterValueChangedCallback(e => _draftDbConfig.ConnectionString = e.newValue);
            nameField.RegisterValueChangedCallback(e => _draftDbConfig.DatabaseName = e.newValue);
            localDirField.RegisterValueChangedCallback(e => _draftDbConfig.LocalJsonDirectory = e.newValue);
            flushField.RegisterValueChangedCallback(e => _draftDbConfig.AutoFlushIntervalSeconds = Mathf.Max(1, e.newValue));

            dbCard.Add(providerField);
            dbCard.Add(connField);
            dbCard.Add(nameField);
            dbCard.Add(localDirField);
            dbCard.Add(flushField);

            var tplRow = CreateRow(10f);
            tplRow.Add(CreateSecondaryButton("InMemory", () => { _draftDbConfig.Provider = DatabaseProviderType.InMemory; _draftDbConfig.ConnectionString = string.Empty; SwitchTab(TabId.Config); }));
            tplRow.Add(CreateSecondaryButton("MySQL 示例串", () => { _draftDbConfig.Provider = DatabaseProviderType.MySql; _draftDbConfig.ConnectionString = "Server=127.0.0.1;Port=3306;Database=stellarnet;Uid=root;Pwd=stellarnet123;SslMode=None;"; SwitchTab(TabId.Config); }));
            tplRow.Add(CreateSecondaryButton("MongoDB 示例串", () => { _draftDbConfig.Provider = DatabaseProviderType.MongoDb; _draftDbConfig.ConnectionString = "mongodb://127.0.0.1:27017"; SwitchTab(TabId.Config); }));
            dbCard.Add(tplRow);
            _contentHost.Add(dbCard);
        }

        private void BuildConfigSecurityOpsSubTab()
        {
            var opsCard = CreateSectionCard("安全防护、监控与热更运维参数");
            AddIntField(opsCard, "Admin / Prometheus 端口", _draftProfile.AdminPort, v => _draftProfile.AdminPort = (ushort)Mathf.Clamp(v, 0, 65535));
            AddTextField(opsCard, "Admin 绑定地址 (容器填 0.0.0.0)", _draftProfile.AdminBindHost, v => _draftProfile.AdminBindHost = v.Trim());
            AddConfigToggle(opsCard, "启用 Prometheus /metrics、/healthz、/readyz", _draftProfile.EnablePrometheusMetrics, v => _draftProfile.EnablePrometheusMetrics = v);
            AddIntField(opsCard, "单连接限流阈值 (Packets/Sec)", _draftProfile.RateLimitPacketsPerSec, v => _draftProfile.RateLimitPacketsPerSec = Mathf.Max(10, v));
            if (_draftProfile.EnableStateSync)
            {
                AddConfigToggle(opsCard, "启用 StateSync 移动反作弊校验", _draftProfile.EnableMovementAntiCheat, v => _draftProfile.EnableMovementAntiCheat = v);
            }
            AddIntField(opsCard, "滚动日志文件保留天数", _draftProfile.LogRetentionDays, v => _draftProfile.LogRetentionDays = Mathf.Clamp(v, 1, 365));
            if (_draftProfile.EnableHotfix)
            {
                AddTextField(opsCard, "Hotfix DLL 目录名", _draftProfile.HotfixDirectory, v => _draftProfile.HotfixDirectory = string.IsNullOrWhiteSpace(v) ? "Hotfix" : v.Trim());
            }
            _contentHost.Add(opsCard);
        }

        private void SaveAllConfigs()
        {
            Directory.CreateDirectory(ServerExporter.ProjectNetConfigDir);
            string netPath = Path.Combine(ServerExporter.ProjectNetConfigDir, NetConfigLoader.ConfigFileName);
            File.WriteAllText(netPath, JsonConvert.SerializeObject(_draftNetConfig, Formatting.Indented), new UTF8Encoding(false));
            ServerExporter.SaveProjectServerProfile(_draftProfile);
            if (_draftProfile.EnablePersistence)
            {
                ServerExporter.SaveProjectDatabaseConfig(_draftDbConfig);
            }
            SetBanner($"配置已保存  |  {_draftProfile.BuildSummaryLine()}", true);
        }

        #endregion

        #region ==================== Page 3: 服务端导出与热更小工具 ====================

        private void BuildServerAndHotfixTab()
        {
            AddPageHeader("服务端与热更", "严格按已勾选插件物理裁剪导出 .NET 8 服务端，未勾选模块零残留");

            ServerProfileConfig prof = ServerExporter.LoadProjectServerProfile();
            DatabaseConfig db = ServerExporter.LoadProjectDatabaseConfig();
            NetConfig net = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
            ServerExportOptions opts = ServerExportOptions.LoadSaved();

            // 1. 只读插件摘要栏（仅列出已启用的插件，绝不显示未启用插件！）
            var summaryBar = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.SpaceBetween,
                    flexWrap = Wrap.Wrap,
                    backgroundColor = BgSurface,
                    paddingTop = 12f,
                    paddingBottom = 12f,
                    paddingLeft = 16f,
                    paddingRight = 14f,
                    marginBottom = 14f
                }
            };
            SetRadius(summaryBar, 6f);
            SetBorder(summaryBar, 1f, BorderHairline);

            var sumLeft = new VisualElement { style = { flexShrink = 1f } };
            var sumTitle = new Label($"已启用插件: {string.Join("  +  ", prof.GetEnabledPluginNames())}");
            sumTitle.style.fontSize = 13f;
            sumTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            sumTitle.style.color = TextPrimary;
            sumLeft.Add(sumTitle);

            var portParts = new List<string>
            {
                $"传输 {prof.Transport.ToUpperInvariant()}",
                $"游戏主端口 :{net.Port}",
                prof.EnableHotfix ? "模式 Hotfix DLL" : "模式 Host 直编"
            };
            if (prof.EnableHttpWeakNet) portParts.Add($"HTTP :{prof.HttpPort}");
            if (prof.EnablePersistence) portParts.Add($"DB {db.Provider}");
            if (prof.EnablePrometheusMetrics && prof.AdminPort > 0) portParts.Add($"Admin :{prof.AdminPort}");

            var sumDetail = new Label(string.Join("  |  ", portParts));
            sumDetail.style.fontSize = 12f;
            sumDetail.style.color = TextSecondary;
            sumDetail.style.marginTop = 3f;
            sumLeft.Add(sumDetail);
            summaryBar.Add(sumLeft);

            var editCfgBtn = CreateSecondaryButton("修改能力与配置", () => SwitchTab(TabId.Config), 28f);
            editCfgBtn.style.marginRight = 0f;
            summaryBar.Add(editCfgBtn);
            _contentHost.Add(summaryBar);

            // 2. 导出与发布
            var expCard = CreateSectionCard("导出与发布 (.NET 8)");
            var outDirField = new TextField("导出目录") { value = opts.OutputDirectory };
            outDirField.style.fontSize = 12f;
            var bizDirsField = new TextField("业务扫描目录 (默认 Assets 自动识别)") { value = opts.BusinessSourceDirs };
            bizDirsField.style.fontSize = 12f;
            var genToggle = new Toggle("打包静态服务端注册表与唯一 ServerAutoBootstrap.cs") { value = opts.IncludeGeneratedRegistries };
            genToggle.style.fontSize = 12f;
            var ridChoices = new List<string> { "portable", "win-x64", "linux-x64" };
            var ridDrop = new PopupField<string>("发布目标平台", ridChoices, Math.Max(0, ridChoices.IndexOf(opts.TargetRuntime)));
            ridDrop.style.fontSize = 12f;

            expCard.Add(outDirField);
            expCard.Add(bizDirsField);
            expCard.Add(genToggle);
            expCard.Add(ridDrop);

            Func<ServerExportOptions> collectOpts = () =>
            {
                var o = new ServerExportOptions
                {
                    OutputDirectory = outDirField.value.Trim(),
                    BusinessSourceDirs = bizDirsField.value.Trim(),
                    IncludeGeneratedRegistries = genToggle.value,
                    TargetRuntime = ridDrop.value
                };
                o.Save();
                return o;
            };

            var expRow = CreateRow(10f);
            expRow.Add(CreatePrimaryButton("导出并构建发布包 (dotnet publish)", () =>
            {
                LiteProtocolScanner.ForceRun();
                bool ok = StellarNetSampleBuilder.BuildOnDemandConsoleServer(collectOpts(), out string msg);
                SetBanner(msg, ok);
            }));
            expRow.Add(CreateSecondaryButton("仅导出 .NET 8 源码", () =>
            {
                LiteProtocolScanner.ForceRun();
                ServerExportResult r = ServerExporter.ExportServerProject(collectOpts());
                SetBanner(r.Message, r.Success);
            }));
            expRow.Add(CreateSecondaryButton("打开导出目录", () =>
            {
                string dir = outDirField.value.Trim();
                if (Directory.Exists(dir)) EditorUtility.RevealInFinder(dir);
                else SetBanner("目录尚未创建，请先导出。", false);
            }));
            expCard.Add(expRow);
            _contentHost.Add(expCard);

            // 3. 热更发布小工具（仅在配置中心勾选 EnableHotfix 时显示）
            if (prof.EnableHotfix)
            {
                var hfCard = CreateSectionCard("热更发布小工具 (Hotfix Publisher)");
                var hfDesc = new Label("编译最新热更 DLL 并自动复制至 Hotfix/ 与 Publish/*/Hotfix/。在运行中的 C# 控制台服务端输入 `hotfix` 即可零断线加载最新版本，或粘贴下方完整版本命令精准更新。");
                hfDesc.style.fontSize = 12f;
                hfDesc.style.color = TextSecondary;
                hfDesc.style.whiteSpace = WhiteSpace.Normal;
                hfDesc.style.marginBottom = 10f;
                hfCard.Add(hfDesc);

                var hfRow = CreateRow();
                hfRow.Add(CreatePrimaryButton("编译新版 Hotfix DLL", () =>
                {
                    _lastHotfixBuild = ServerExporter.BuildHotfixDll(outDirField.value.Trim(), syncBusinessCodeFirst: true);
                    SetBanner(_lastHotfixBuild.Message, _lastHotfixBuild.Success);
                    SwitchTab(TabId.ServerAndHotfix);
                }));
                hfRow.Add(CreateSecondaryButton("复制命令: hotfix", () =>
                {
                    EditorGUIUtility.systemCopyBuffer = "hotfix";
                    SetBanner("已复制控制台命令: hotfix", true);
                }));
                hfRow.Add(CreateSecondaryButton("打开 Hotfix 目录", () =>
                {
                    string hfDir = Path.Combine(outDirField.value.Trim(), "Hotfix");
                    if (Directory.Exists(hfDir)) EditorUtility.RevealInFinder(hfDir);
                    else SetBanner("Hotfix 目录尚未生成，请先编译。", false);
                }));
                hfCard.Add(hfRow);

                string cmdPreview = _lastHotfixBuild != null && _lastHotfixBuild.Success
                    ? $"# 自动加载最新 DLL\nhotfix\n\n# 精准加载本次编译版本\n{_lastHotfixBuild.ConsoleCommand}"
                    : "# 点击「编译新版 Hotfix DLL」后生成带时间戳版本 DLL 与控制台命令\nhotfix";

                var cmdBox = CreateCodeBox(cmdPreview);
                cmdBox.style.marginTop = 10f;
                hfCard.Add(cmdBox);

                var adminRow = CreateRow(10f);
                if (_lastHotfixBuild != null && _lastHotfixBuild.Success)
                {
                    adminRow.Add(CreateSecondaryButton("复制完整路径命令", () =>
                    {
                        EditorGUIUtility.systemCopyBuffer = _lastHotfixBuild.ConsoleCommand;
                        SetBanner("已复制: " + _lastHotfixBuild.ConsoleCommand, true);
                    }));
                }
                if (prof.EnablePrometheusMetrics && prof.AdminPort > 0)
                {
                    adminRow.Add(CreateSecondaryButton($"HTTP 远程推送 (:{prof.AdminPort})", () =>
                    {
                        string dllPath = _lastHotfixBuild != null && _lastHotfixBuild.Success
                            ? _lastHotfixBuild.VersionedDllPath
                            : Path.Combine(outDirField.value.Trim(), "Hotfix", "StellarNet.ServerHotfix.dll");
                        CallAdmin(prof.AdminPort, "hotfix", JsonConvert.SerializeObject(new { dllPath }));
                    }));
                    adminRow.Add(CreateSecondaryButton($"查询在线状态 (:{prof.AdminPort})", () => CallAdmin(prof.AdminPort, "status", null)));
                    adminRow.Add(CreateSecondaryButton("热重载配置", () => CallAdmin(prof.AdminPort, "reload-config", "{}")));
                }
                hfCard.Add(adminRow);
                _contentHost.Add(hfCard);
            }
        }

        private void CallAdmin(int port, string action, string jsonBody)
        {
            try
            {
                using (var wc = new WebClient { Encoding = Encoding.UTF8 })
                {
                    string url = $"http://127.0.0.1:{port}/admin/{action}";
                    string resp = jsonBody == null ? wc.DownloadString(url) : UploadJson(wc, url, jsonBody);
                    SetBanner($"Admin /{action}: {resp}", true);
                }
            }
            catch (Exception ex)
            {
                SetBanner($"连接 Admin :{port} 失败: {ex.Message}", false);
            }
        }

        private static string UploadJson(WebClient wc, string url, string jsonBody)
        {
            wc.Headers[HttpRequestHeader.ContentType] = "application/json";
            return wc.UploadString(url, "POST", jsonBody);
        }

        #endregion

        #region ==================== Page 4: 联调与脚手架 ====================

        private void BuildDevAndScaffoldTab()
        {
            AddPageHeader("联调与脚手架", "同进程多端联调 (Multi-Play) 与标准化业务代码生成");

            BuildSubTabStrip(
                new[] { "同进程多端联调 (Multi-Play)", "业务代码脚手架生成器" },
                _devSubTab,
                idx => { _devSubTab = idx; SwitchTab(TabId.DevAndScaffold); });

            if (_devSubTab == 0) BuildMultiPlaySubTab();
            else BuildScaffoldSubTab();
        }

        private void BuildMultiPlaySubTab()
        {
            EditorMultiPlaySession session = StellarNetMcpServer.MultiPlaySession;
            var card = CreateSectionCard("同进程 1 Server + N Clients 与弱网模拟");

            _mpLiveMetricsLabel = new Label("未运行");
            _mpLiveMetricsLabel.style.fontSize = 12f;
            _mpLiveMetricsLabel.style.color = TextPrimary;
            _mpLiveMetricsLabel.style.backgroundColor = BgInset;
            _mpLiveMetricsLabel.style.paddingTop = 8f;
            _mpLiveMetricsLabel.style.paddingBottom = 8f;
            _mpLiveMetricsLabel.style.paddingLeft = 10f;
            _mpLiveMetricsLabel.style.paddingRight = 10f;
            _mpLiveMetricsLabel.style.marginBottom = 10f;
            SetRadius(_mpLiveMetricsLabel, 5f);
            SetBorder(_mpLiveMetricsLabel, 1f, BorderHairline);
            card.Add(_mpLiveMetricsLabel);

            var clientCountField = new IntegerField("初始客户端数量") { value = 2 };
            clientCountField.style.fontSize = 12f;
            var latSlider = new SliderInt("单向延迟 (ms)", 0, 400) { value = session.NetworkProfile?.OneWayLatencyMs ?? 0, showInputField = true };
            latSlider.style.fontSize = 12f;
            var jitSlider = new SliderInt("随机抖动 (±ms)", 0, 150) { value = session.NetworkProfile?.JitterMs ?? 0, showInputField = true };
            jitSlider.style.fontSize = 12f;
            var lossSlider = new Slider("丢包率 (%)", 0f, 30f) { value = (session.NetworkProfile?.PacketLossRate ?? 0f) * 100f, showInputField = true };
            lossSlider.style.fontSize = 12f;

            latSlider.RegisterValueChangedCallback(e => { if (session.NetworkProfile != null) session.NetworkProfile.OneWayLatencyMs = e.newValue; });
            jitSlider.RegisterValueChangedCallback(e => { if (session.NetworkProfile != null) session.NetworkProfile.JitterMs = e.newValue; });
            lossSlider.RegisterValueChangedCallback(e => { if (session.NetworkProfile != null) session.NetworkProfile.PacketLossRate = e.newValue / 100f; });

            card.Add(clientCountField);
            card.Add(latSlider);
            card.Add(jitSlider);
            card.Add(lossSlider);

            var row = CreateRow(10f);
            row.Add(CreatePrimaryButton("启动联调", () =>
            {
                session.Start(Mathf.Clamp(clientCountField.value, 1, 8));
                SetBanner($"Multi-Play 已启动 (1 Server + {session.Clients.Count} Clients)", true);
                RefreshLiveBadges();
            }));
            row.Add(CreateSecondaryButton("追加客户端", () =>
            {
                if (!session.IsRunning) session.Start(1);
                session.AddClient();
                SetBanner($"当前客户端数: {session.Clients.Count}", true);
                RefreshLiveBadges();
            }));
            row.Add(CreateSecondaryButton("停止联调", () =>
            {
                session.Stop();
                SetBanner("Multi-Play 已停止", true);
                RefreshLiveBadges();
            }));
            card.Add(row);
            _contentHost.Add(card);
            RefreshLiveBadges();
        }

        private void BuildScaffoldSubTab()
        {
            var prof = ServerExporter.LoadProjectServerProfile();

            var roomCard = CreateSectionCard("房间玩法组件 (Protocol + ServerRoomComponent + ClientRoomComponent)");
                var featName = new TextField("玩法名称") { value = "BattleArena" };
                featName.style.fontSize = 12f;
                var modes = new List<string>();
                if (prof.EnableStateSync) modes.Add("StateSync");
                if (prof.EnableLockstep) modes.Add("Lockstep");
                if (modes.Count == 0) { modes.Add("StateSync"); modes.Add("Lockstep"); }
                var syncDrop = new PopupField<string>("同步模式", modes, 0);
                syncDrop.style.fontSize = 12f;
                roomCard.Add(featName);
                roomCard.Add(syncDrop);
                var rRow = CreateRow(8f);
                rRow.Add(CreatePrimaryButton("生成房间组件", () =>
                {
                    var r = StellarNetCodeScaffolder.ScaffoldRoomComponent(featName.value, syncDrop.value);
                    SetBanner(r.Message, r.Success);
                }));
                roomCard.Add(rRow);
                _contentHost.Add(roomCard);

            var modCard = CreateSectionCard("全局业务模块 (Protocol + ServerModule + ClientModule)");
            var modName = new TextField("模块名称") { value = "Mail" };
            modName.style.fontSize = 12f;
            modCard.Add(modName);
            var mRow = CreateRow(8f);
            mRow.Add(CreatePrimaryButton("生成全局模块", () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldGlobalModule(modName.value);
                SetBanner(r.Message, r.Success);
            }));
            modCard.Add(mRow);
            _contentHost.Add(modCard);

            if (prof.EnableHttpWeakNet || prof.EnablePersistence)
            {
                var httpCard = CreateSectionCard("弱联网 HTTP 接口与数据库实体");
                TextField epName = null, epRoute = null, entName = null;
                if (prof.EnableHttpWeakNet)
                {
                    epName = new TextField("HTTP 接口名称") { value = "ClaimQuest" };
                    epName.style.fontSize = 12f;
                    epRoute = new TextField("HTTP 路由路径") { value = "/api/quest/claim" };
                    epRoute.style.fontSize = 12f;
                    httpCard.Add(epName);
                    httpCard.Add(epRoute);
                }
                if (prof.EnablePersistence)
                {
                    entName = new TextField("数据库实体名称") { value = "PlayerBag" };
                    entName.style.fontSize = 12f;
                    httpCard.Add(entName);
                }
                var hRow = CreateRow(8f);
                if (prof.EnableHttpWeakNet)
                {
                    hRow.Add(CreateSecondaryButton("生成 HTTP 接口", () =>
                    {
                        var r = StellarNetCodeScaffolder.ScaffoldHttpEndpoint(epRoute.value, epName.value);
                        SetBanner(r.Message, r.Success);
                    }));
                }
                if (prof.EnablePersistence)
                {
                    hRow.Add(CreateSecondaryButton("生成 DB 实体与 CAS 仓储", () =>
                    {
                        var r = StellarNetCodeScaffolder.ScaffoldDbEntity(entName.value);
                        SetBanner(r.Message, r.Success);
                    }));
                }
                httpCard.Add(hRow);
                _contentHost.Add(httpCard);
            }
        }

        #endregion

        #region ==================== Page 5: MCP & Skills ====================

        private void BuildAiMcpTab()
        {
            AddPageHeader("MCP & Skills", "本地 MCP 服务通道、工具试跑、客户端配置与调用审计");
            if (_mcpPageView == null)
            {
                _mcpPageView = new StellarNetMcpPageView(SetBanner);
            }
            // 不设 flexGrow=1，让内容按自然高度撑开 ScrollView，彻底保证鼠标滚轮可上下顺畅滚动！
            var host = new VisualElement();
            _contentHost.Add(host);
            _mcpPageView.Mount(host);
        }

        #endregion

        #region ==================== 清晰高对比 UI 原语（全整数像素字号 >= 12px） ====================

        private void AddPageHeader(string title, string subtitle)
        {
            var h = new Label(title);
            h.style.fontSize = 18f;
            h.style.unityFontStyleAndWeight = FontStyle.Bold;
            h.style.color = TextPrimary;
            _contentHost.Add(h);

            var s = new Label(subtitle);
            s.style.fontSize = 12f;
            s.style.color = TextSecondary;
            s.style.marginTop = 3f;
            s.style.marginBottom = 16f;
            _contentHost.Add(s);
        }

        private void BuildSubTabStrip(string[] labels, int activeIdx, Action<int> onSelect)
        {
            var bar = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    flexWrap = Wrap.Wrap,
                    borderBottomWidth = 1f,
                    borderBottomColor = BorderHairline,
                    marginBottom = 14f
                }
            };
            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                bool active = idx == activeIdx;
                var btn = new Button(() => onSelect(idx)) { text = labels[i] };
                btn.style.height = 34f;
                btn.style.paddingLeft = 14f;
                btn.style.paddingRight = 14f;
                btn.style.marginRight = 4f;
                btn.style.backgroundColor = Color.clear;
                btn.style.color = active ? TextPrimary : TextSecondary;
                btn.style.fontSize = 13f;
                btn.style.unityFontStyleAndWeight = active ? FontStyle.Bold : FontStyle.Normal;
                btn.style.borderTopWidth = btn.style.borderLeftWidth = btn.style.borderRightWidth = 0f;
                btn.style.borderBottomWidth = active ? 2f : 0f;
                btn.style.borderBottomColor = active ? BrandPrimary : Color.clear;
                SetRadius(btn, 0f);
                bar.Add(btn);
            }
            _contentHost.Add(bar);
        }

        private static VisualElement CreateSectionCard(string title)
        {
            var card = new VisualElement();
            card.style.backgroundColor = BgSurface;
            SetRadius(card, 6f);
            SetBorder(card, 1f, BorderHairline);
            card.style.paddingTop = 14f;
            card.style.paddingBottom = 14f;
            card.style.paddingLeft = 16f;
            card.style.paddingRight = 16f;
            card.style.marginBottom = 14f;

            if (!string.IsNullOrEmpty(title))
            {
                var t = new Label(title);
                t.style.fontSize = 14f;
                t.style.unityFontStyleAndWeight = FontStyle.Bold;
                t.style.color = TextPrimary;
                t.style.marginBottom = 10f;
                card.Add(t);
            }
            return card;
        }

        private static VisualElement CreateMetricTile(string label, string value, string sub, Color dotColor)
        {
            var tile = new VisualElement
            {
                style =
                {
                    flexGrow = 1f,
                    minWidth = 180f,
                    backgroundColor = BgSurface,
                    paddingTop = 12f,
                    paddingBottom = 12f,
                    paddingLeft = 14f,
                    paddingRight = 14f,
                    marginRight = 10f,
                    marginBottom = 6f
                }
            };
            SetRadius(tile, 6f);
            SetBorder(tile, 1f, BorderHairline);

            var top = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center } };
            var dot = new VisualElement { style = { width = 7f, height = 7f, marginRight = 7f, backgroundColor = dotColor } };
            SetRadius(dot, 4f);
            var l = new Label(label) { style = { fontSize = 12f, color = TextSecondary } };
            top.Add(dot);
            top.Add(l);
            tile.Add(top);

            var v = new Label(value) { style = { fontSize = 16f, unityFontStyleAndWeight = FontStyle.Bold, color = TextPrimary, marginTop = 4f } };
            tile.Add(v);

            var s = new Label(sub) { style = { fontSize = 12f, color = TextMuted, marginTop = 3f, whiteSpace = WhiteSpace.Normal } };
            tile.Add(s);
            return tile;
        }

        private static void AddStatusLine(VisualElement parent, bool ok, string text)
        {
            var row = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 5f } };
            var dot = new VisualElement { style = { width = 7f, height = 7f, marginRight = 8f, backgroundColor = ok ? SemanticOk : SemanticWarn } };
            SetRadius(dot, 4f);
            var lbl = new Label(text) { style = { fontSize = 12f, color = ok ? TextSecondary : TextPrimary, whiteSpace = WhiteSpace.Normal } };
            row.Add(dot);
            row.Add(lbl);
            parent.Add(row);
        }

        private static VisualElement CreateCodeBox(string text)
        {
            var box = new VisualElement
            {
                style =
                {
                    backgroundColor = BgInset,
                    paddingTop = 10f,
                    paddingBottom = 10f,
                    paddingLeft = 12f,
                    paddingRight = 12f
                }
            };
            SetRadius(box, 5f);
            SetBorder(box, 1f, BorderHairline);
            var lbl = new Label(text) { style = { fontSize = 12f, color = TextPrimary, whiteSpace = WhiteSpace.Normal } };
            box.Add(lbl);
            return box;
        }

        private static VisualElement CreateRow(float marginTop = 0f)
        {
            return new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginTop = marginTop } };
        }

        private static Button CreatePrimaryButton(string text, Action onClick, float height = 30f)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = height;
            btn.style.paddingLeft = 14f;
            btn.style.paddingRight = 14f;
            btn.style.marginRight = 8f;
            btn.style.marginBottom = 4f;
            btn.style.backgroundColor = BrandPrimary;
            btn.style.color = Color.white;
            btn.style.fontSize = 12f;
            btn.style.unityFontStyleAndWeight = FontStyle.Bold;
            SetBorder(btn, 0f, Color.clear);
            SetRadius(btn, 5f);
            return btn;
        }

        private static Button CreateSecondaryButton(string text, Action onClick, float height = 30f)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = height;
            btn.style.paddingLeft = 12f;
            btn.style.paddingRight = 12f;
            btn.style.marginRight = 8f;
            btn.style.marginBottom = 4f;
            btn.style.backgroundColor = BgButtonSec;
            btn.style.color = TextPrimary;
            btn.style.fontSize = 12f;
            SetBorder(btn, 1f, BorderStrong);
            SetRadius(btn, 5f);
            return btn;
        }

        private static void AddConfigToggle(VisualElement parent, string label, bool val, Action<bool> onChanged)
        {
            var t = new Toggle(label) { value = val };
            t.style.fontSize = 12f;
            t.style.marginBottom = 4f;
            t.RegisterValueChangedCallback(e => onChanged(e.newValue));
            parent.Add(t);
        }

        private static void AddTextField(VisualElement parent, string label, string val, Action<string> onChanged)
        {
            var f = new TextField(label) { value = val ?? string.Empty };
            f.style.fontSize = 12f;
            f.RegisterValueChangedCallback(e => onChanged(e.newValue));
            parent.Add(f);
        }

        private static void AddIntField(VisualElement parent, string label, int val, Action<int> onChanged)
        {
            var f = new IntegerField(label) { value = val };
            f.style.fontSize = 12f;
            f.RegisterValueChangedCallback(e => onChanged(e.newValue));
            parent.Add(f);
        }

        private static void SetRadius(VisualElement el, float r)
        {
            el.style.borderTopLeftRadius = el.style.borderTopRightRadius = el.style.borderBottomLeftRadius = el.style.borderBottomRightRadius = r;
        }

        private static void SetBorder(VisualElement el, float width, Color color)
        {
            el.style.borderTopWidth = el.style.borderBottomWidth = el.style.borderLeftWidth = el.style.borderRightWidth = width;
            el.style.borderTopColor = el.style.borderBottomColor = el.style.borderLeftColor = el.style.borderRightColor = color;
        }

        private void SetBanner(string msg, bool ok)
        {
            // 详细日志统一输出到 Unity Console，不在 EditorWindow 顶部标题栏堆砌多行日志
            if (!string.IsNullOrWhiteSpace(msg))
            {
                if (ok) Debug.Log("[StellarNet] " + msg);
                else Debug.LogError("[StellarNet] " + msg);
            }

            if (_statusBannerLabel == null) return;
            string singleLine = string.IsNullOrWhiteSpace(msg) ? "就绪" : msg.Replace("\r", string.Empty);
            int nl = singleLine.IndexOf('\n');
            if (nl >= 0) singleLine = singleLine.Substring(0, nl);
            if (!ok && singleLine.Length > 42)
            {
                singleLine = "操作失败，详见 Unity Console 日志";
            }
            else if (singleLine.Length > 64)
            {
                singleLine = singleLine.Substring(0, 61) + "...";
            }

            _statusBannerLabel.text = singleLine;
            _statusBannerLabel.style.color = ok ? TextSecondary : new Color(0.98f, 0.58f, 0.58f);
        }

        #endregion
    }
}
#endif
