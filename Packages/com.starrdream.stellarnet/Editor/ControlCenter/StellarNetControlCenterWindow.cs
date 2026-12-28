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
    /// StellarNet Lite 2.0 统一编辑器控制中心（现代克制暗色单色设计，Unity 2022.3 LTS ~ Unity 6+ 全兼容）。
    /// 信息架构（5 个职责完全不重叠的核心页）：
    /// 1. 概览 (Overview)        — 版本检查与更新、架构摘要、工程健康、快速入口
    /// 2. 配置中心 (Config)      — 单一配置源：同步架构裁剪 / 网络与端口 / 数据库 / 安全与运维
    /// 3. 服务端与热更 (Server)  — 只读消费配置中心：按需物理裁剪导出构建 + 热更 DLL 编译与控制台命令小工具
    /// 4. 联调与脚手架 (Dev)     — 同进程多端联调 (Multi-Play) + 协议/模块/房间/HTTP/DB 脚手架
    /// 5. MCP &amp; Skills           — AI 自治通道、工具目录试跑、客户端配置、权限与审计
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

        // ==================== 现代克制中性暗色设计 Token（无 AI 彩虹糖果色） ====================
        internal static readonly Color BgCanvas = new Color(0.094f, 0.094f, 0.106f);      // #18181B
        internal static readonly Color BgSidebar = new Color(0.078f, 0.078f, 0.086f);     // #141416
        internal static readonly Color BgSurface = new Color(0.125f, 0.125f, 0.141f);     // #202024
        internal static readonly Color BgInset = new Color(0.102f, 0.102f, 0.114f);       // #1A1A1D
        internal static readonly Color BgButtonSec = new Color(0.169f, 0.169f, 0.188f);   // #2B2B30
        internal static readonly Color BorderHairline = new Color(0.180f, 0.180f, 0.204f);// #2E2E34
        internal static readonly Color BorderStrong = new Color(0.245f, 0.245f, 0.275f);  // #3E3E46
        internal static readonly Color BrandPrimary = new Color(0.145f, 0.388f, 0.922f);  // #2563EB 唯一主强调色
        internal static readonly Color SemanticOk = new Color(0.133f, 0.773f, 0.369f);    // #22C55E
        internal static readonly Color SemanticWarn = new Color(0.851f, 0.467f, 0.024f);  // #D97706
        internal static readonly Color SemanticErr = new Color(0.863f, 0.149f, 0.149f);   // #DC2626
        internal static readonly Color TextPrimary = new Color(0.957f, 0.957f, 0.965f);   // #F4F4F6
        internal static readonly Color TextSecondary = new Color(0.631f, 0.631f, 0.667f); // #A1A1AA
        internal static readonly Color TextMuted = new Color(0.443f, 0.443f, 0.478f);     // #71717A

        [SerializeField] private TabId _activeTab = TabId.Overview;
        [SerializeField] private int _configSubTab;   // 0: 架构裁剪, 1: 网络与端口, 2: 数据库, 3: 安全与运维
        [SerializeField] private int _devSubTab;      // 0: Multi-Play, 1: 代码脚手架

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

        // 配置中心草稿态（跨子页切换不丢失未保存编辑）
        private NetConfig _draftNetConfig;
        private ServerProfileConfig _draftProfile;
        private DatabaseConfig _draftDbConfig;

        // 热更小工具最近编译产物状态
        private HotfixBuildResult _lastHotfixBuild;

        [MenuItem("StellarNetLite/Control Center", false, 0)]
        public static void Open()
        {
            var win = GetWindow<StellarNetControlCenterWindow>("StellarNet Lite");
            win.minSize = new Vector2(960f, 620f);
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
            root.style.backgroundColor = BgCanvas;
            root.style.color = TextPrimary;

            // ==================== 左侧极简导航栏 ====================
            var sidebar = new VisualElement();
            sidebar.style.width = 204f;
            sidebar.style.backgroundColor = BgSidebar;
            sidebar.style.borderRightWidth = 1f;
            sidebar.style.borderRightColor = BorderHairline;
            sidebar.style.paddingTop = 18f;
            sidebar.style.paddingBottom = 14f;
            sidebar.style.paddingLeft = 12f;
            sidebar.style.paddingRight = 12f;

            var brandRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, justifyContent = Justify.SpaceBetween, marginBottom = 4f } };
            var brand = new Label("StellarNet Lite");
            brand.style.fontSize = 14.5f;
            brand.style.unityFontStyleAndWeight = FontStyle.Bold;
            brand.style.color = TextPrimary;
            brandRow.Add(brand);

            var verPill = new Label("v" + StellarNetVersionUpdater.GetInstalledVersion());
            verPill.style.fontSize = 10.5f;
            verPill.style.color = TextSecondary;
            verPill.style.backgroundColor = BgButtonSec;
            verPill.style.paddingTop = 2f;
            verPill.style.paddingBottom = 2f;
            verPill.style.paddingLeft = 6f;
            verPill.style.paddingRight = 6f;
            SetRadius(verPill, 4f);
            brandRow.Add(verPill);
            sidebar.Add(brandRow);

            // MCP 状态极简一行指示器
            var mcpRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    marginTop = 4f,
                    marginBottom = 18f,
                    paddingTop = 5f,
                    paddingBottom = 5f,
                    paddingLeft = 8f,
                    paddingRight = 8f,
                    backgroundColor = BgInset
                }
            };
            SetRadius(mcpRow, 5f);
            SetBorder(mcpRow, 1f, BorderHairline);
            _sidebarMcpDot = new VisualElement { style = { width = 7f, height = 7f, marginRight = 7f, backgroundColor = SemanticOk } };
            SetRadius(_sidebarMcpDot, 4f);
            _sidebarMcpLabel = new Label($"MCP :{StellarNetMcpSettings.EffectivePort}");
            _sidebarMcpLabel.style.fontSize = 11f;
            _sidebarMcpLabel.style.color = TextSecondary;
            mcpRow.Add(_sidebarMcpDot);
            mcpRow.Add(_sidebarMcpLabel);
            sidebar.Add(mcpRow);

            _navButtons.Clear();
            AddNavItem(sidebar, TabId.Overview, "概览");
            AddNavItem(sidebar, TabId.Config, "配置中心");
            AddNavItem(sidebar, TabId.ServerAndHotfix, "服务端与热更");
            AddNavItem(sidebar, TabId.DevAndScaffold, "联调与脚手架");
            AddNavItem(sidebar, TabId.AiMcp, "MCP & Skills");

            var spacer = new VisualElement { style = { flexGrow = 1f } };
            sidebar.Add(spacer);

            var footNote = new Label("Unity 2022.3 LTS ~ 6+\n.NET 8 Headless + ALC");
            footNote.style.fontSize = 10f;
            footNote.style.color = TextMuted;
            footNote.style.paddingLeft = 4f;
            sidebar.Add(footNote);
            root.Add(sidebar);

            // ==================== 右侧主工作区 ====================
            var rightPane = new VisualElement { style = { flexGrow = 1f, flexDirection = FlexDirection.Column } };

            // 顶部极简工具条
            var topStrip = new VisualElement();
            topStrip.style.height = 42f;
            topStrip.style.backgroundColor = BgSidebar;
            topStrip.style.borderBottomWidth = 1f;
            topStrip.style.borderBottomColor = BorderHairline;
            topStrip.style.flexDirection = FlexDirection.Row;
            topStrip.style.alignItems = Align.Center;
            topStrip.style.paddingLeft = 20f;
            topStrip.style.paddingRight = 16f;

            _statusBannerLabel = new Label("就绪");
            _statusBannerLabel.style.fontSize = 11.5f;
            _statusBannerLabel.style.color = TextSecondary;
            _statusBannerLabel.style.flexGrow = 1f;
            _statusBannerLabel.style.overflow = Overflow.Hidden;
            topStrip.Add(_statusBannerLabel);

            _checkUpdateBtn = CreateSecondaryButton("检查更新", TriggerManualVersionCheck, 26f);
            topStrip.Add(_checkUpdateBtn);

            var codegenBtn = CreateSecondaryButton("刷新注册表", () =>
            {
                LiteProtocolScanner.ForceRun();
                NetPrefabScanner.ManualRun();
                SetBanner("静态协议、模块与房间组件注册表已更新", true);
            }, 26f);
            codegenBtn.style.marginRight = 0f;
            topStrip.Add(codegenBtn);
            rightPane.Add(topStrip);

            // 全局版本更新提示条（发现新版本时展开）
            _updateBanner = BuildGlobalUpdateBanner();
            rightPane.Add(_updateBanner);

            _contentHost = new ScrollView(ScrollViewMode.Vertical);
            _contentHost.style.flexGrow = 1f;
            _contentHost.style.paddingTop = 20f;
            _contentHost.style.paddingBottom = 24f;
            _contentHost.style.paddingLeft = 24f;
            _contentHost.style.paddingRight = 24f;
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
                    ? $"运行中  ·  客户端 {s.Clients.Count}  ·  延迟 {s.NetworkProfile.OneWayLatencyMs}ms  ·  抖动 ±{s.NetworkProfile.JitterMs}ms  ·  丢包 {s.NetworkProfile.PacketLossRate * 100f:F1}%"
                    : "未运行";
            }
        }

        private void AddNavItem(VisualElement sidebar, TabId id, string title)
        {
            var btn = new Button(() => SwitchTab(id)) { text = title };
            btn.style.height = 32f;
            btn.style.marginBottom = 3f;
            btn.style.paddingLeft = 10f;
            btn.style.paddingRight = 10f;
            btn.style.unityTextAlign = TextAnchor.MiddleLeft;
            btn.style.fontSize = 12.5f;
            btn.style.backgroundColor = Color.clear;
            btn.style.color = TextSecondary;
            SetBorder(btn, 0f, Color.clear);
            SetRadius(btn, 6f);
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
            bar.style.backgroundColor = new Color(0.11f, 0.16f, 0.24f);
            bar.style.borderBottomWidth = 1f;
            bar.style.borderBottomColor = new Color(0.19f, 0.34f, 0.56f);
            bar.style.paddingTop = 7f;
            bar.style.paddingBottom = 7f;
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
            }, 24f);
            bar.Add(_updateNowBtn);

            bar.Add(CreateSecondaryButton("查看版本", () =>
            {
                Application.OpenURL(StellarNetVersionUpdater.LatestRemote?.ReleaseUrl ?? "https://github.com/StarrDream/StellarNetLite/tree/v2");
            }, 24f));

            var closeBtn = CreateSecondaryButton("忽略", () =>
            {
                StellarNetVersionUpdater.DismissLatest();
                RefreshUpdateBanner();
            }, 24f);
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
            AddPageHeader("概览", "工程状态、生效服务端配置与快捷入口");

            var diag = StellarNetCodeScaffolder.DiagnoseProject();
            bool healthy = (bool)diag["healthy"];
            var prof = ServerExporter.LoadProjectServerProfile();
            var db = ServerExporter.LoadProjectDatabaseConfig();
            var remote = StellarNetVersionUpdater.LatestRemote;

            // 3 张克制单色摘要卡
            var kpiRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginBottom = 14f } };
            kpiRow.Add(CreateMetricTile("当前版本", "v" + StellarNetVersionUpdater.GetInstalledVersion(),
                remote != null ? $"GitHub 最新 v{remote.Version}" : "点击右上角检查更新",
                StellarNetVersionUpdater.HasAvailableUpdate ? BrandPrimary : SemanticOk));
            kpiRow.Add(CreateMetricTile("服务端配置", prof.Preset.ToString(),
                $"{prof.Transport.ToUpperInvariant()} · DB: {db.Provider}",
                TextSecondary));
            kpiRow.Add(CreateMetricTile("工程健康度", healthy ? "正常" : "需处理",
                healthy ? $"{((List<string>)diag["passedChecks"]).Count} 项检查全部通过" : $"{((List<string>)diag["issues"]).Count} 项待修复",
                healthy ? SemanticOk : SemanticWarn));
            _contentHost.Add(kpiRow);

            // 诊断详情（紧凑行列表）
            var diagCard = CreateSectionCard("工程检查");
            foreach (string ok in (List<string>)diag["passedChecks"])
            {
                AddStatusLine(diagCard, true, ok);
            }
            foreach (string issue in (List<string>)diag["issues"])
            {
                AddStatusLine(diagCard, false, issue);
            }
            var diagAct = CreateRow(10f);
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
            diagAct.Add(CreateSecondaryButton("前往配置中心", () => SwitchTab(TabId.Config)));
            diagCard.Add(diagAct);
            _contentHost.Add(diagCard);

            // 版本更新设置
            var verCard = CreateSectionCard("版本与 GitHub 同步");
            var autoChk = new Toggle("打开窗口时自动后台检查 GitHub 更新") { value = StellarNetVersionUpdater.AutoCheckEnabled };
            autoChk.style.marginBottom = 8f;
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

            // 官方示例快速打开
            var sampleCard = CreateSectionCard("官方示例工程");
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

        #region ==================== Page 2: 配置中心（单一事实来源） ====================

        private void BuildConfigTab()
        {
            AddPageHeader("配置中心", "统一管理服务端架构裁剪、网络参数、数据库与运维策略；导出与构建将严格读取此处配置");

            BuildSubTabStrip(
                new[] { "同步架构与模块裁剪", "网络与端口参数", "数据库配置", "安全与运维" },
                _configSubTab,
                idx => { _configSubTab = idx; SwitchTab(TabId.Config); });

            switch (_configSubTab)
            {
                case 0: BuildConfigArchitectureSubTab(); break;
                case 1: BuildConfigNetworkSubTab(); break;
                case 2: BuildConfigDatabaseSubTab(); break;
                case 3: BuildConfigSecurityOpsSubTab(); break;
            }

            // 统一底部保存操作条
            var saveBar = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.SpaceBetween,
                    marginTop = 8f,
                    paddingTop = 12f,
                    borderTopWidth = 1f,
                    borderTopColor = BorderHairline
                }
            };
            var hint = new Label($"保存路径: Assets/StreamingAssets/NetConfig/ (netconfig · server_profile · database_config)");
            hint.style.fontSize = 11f;
            hint.style.color = TextMuted;
            saveBar.Add(hint);

            var btns = CreateRow();
            btns.Add(CreateSecondaryButton("重新加载", () =>
            {
                ReloadConfigDrafts();
                SetBanner("已从磁盘重新加载配置", true);
                SwitchTab(TabId.Config);
            }));
            var saveBtn = CreatePrimaryButton("保存全部配置", SaveAllConfigs);
            saveBtn.style.marginRight = 0f;
            btns.Add(saveBtn);
            saveBar.Add(btns);
            _contentHost.Add(saveBar);
        }

        private void BuildConfigArchitectureSubTab()
        {
            var presetCard = CreateSectionCard("服务端架构模式（决定导出时物理保留哪些扩展源码）");
            var row = CreateRow();
            AddPresetCard(row, "仅帧同步 (Lockstep)", "只导出核心 + Fix64 帧同步与录像，物理剔除状态同步与 HTTP",
                _draftProfile.Preset == ServerArchitecturePreset.LockstepOnly,
                () => { _draftProfile.ApplyPreset(ServerArchitecturePreset.LockstepOnly); SwitchTab(TabId.Config); });

            AddPresetCard(row, "仅状态同步 (StateSync)", "只导出核心 + AOI/量化状态同步与 ObjectSync，剔除帧同步与 HTTP",
                _draftProfile.Preset == ServerArchitecturePreset.StateSyncOnly,
                () => { _draftProfile.ApplyPreset(ServerArchitecturePreset.StateSyncOnly); SwitchTab(TabId.Config); });

            AddPresetCard(row, "仅 HTTP 弱联网", "只导出 HTTP 业务路由与数据库层，零长连接/帧同步代码",
                _draftProfile.Preset == ServerArchitecturePreset.HttpWeakNetOnly,
                () => { _draftProfile.ApplyPreset(ServerArchitecturePreset.HttpWeakNetOnly); SwitchTab(TabId.Config); });

            AddPresetCard(row, "全栈模式 (FullStack)", "包含 Core 热更 + 帧同步 + 状态同步 + HTTP 弱联网全部模块",
                _draftProfile.Preset == ServerArchitecturePreset.FullStack,
                () => { _draftProfile.ApplyPreset(ServerArchitecturePreset.FullStack); SwitchTab(TabId.Config); });
            presetCard.Add(row);
            _contentHost.Add(presetCard);

            var modCard = CreateSectionCard("细粒度模块裁剪清单（导出时未勾选的扩展不会拷贝也不会编译）");
            AddConfigToggle(modCard, "Core 主服与 ALC 零断线热更", _draftProfile.EnableCoreHotfix, v => { _draftProfile.EnableCoreHotfix = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "Lockstep 定点数帧同步引擎 (Fix64 + 物理 + 快照)", _draftProfile.EnableLockstep, v => { _draftProfile.EnableLockstep = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "StateSync 2.0 状态同步 (AOI 网格 + 28B 量化)", _draftProfile.EnableStateSync, v => { _draftProfile.EnableStateSync = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "HttpWeakNet 弱联网业务路由 (鉴权 + 幂等)", _draftProfile.EnableHttpWeakNet, v => { _draftProfile.EnableHttpWeakNet = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "DefaultGameFlow 大厅与房间调度扩展", _draftProfile.EnableDefaultGameFlow, v => { _draftProfile.EnableDefaultGameFlow = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "RoomFlow 房间准备与配置扩展", _draftProfile.EnableRoomFlow, v => { _draftProfile.EnableRoomFlow = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "ObjectSync 实体同步扩展", _draftProfile.EnableObjectSync, v => { _draftProfile.EnableObjectSync = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "Replay 服务端录像存储扩展", _draftProfile.EnableReplay, v => { _draftProfile.EnableReplay = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });
            AddConfigToggle(modCard, "NetworkMonitoring 心跳与 Ping 监控扩展", _draftProfile.EnableNetworkMonitoring, v => { _draftProfile.EnableNetworkMonitoring = v; _draftProfile.Preset = ServerArchitecturePreset.Custom; });

            var sep = new VisualElement { style = { height = 1f, backgroundColor = BorderHairline, marginTop = 8f, marginBottom = 8f } };
            modCard.Add(sep);
            AddConfigToggle(modCard, "导出时附带官方 Demo 示例服务端（正式业务项目建议关闭以保持源码极简）", _draftProfile.IncludeDemoServers, v => _draftProfile.IncludeDemoServers = v);
            _contentHost.Add(modCard);
        }

        private void BuildConfigNetworkSubTab()
        {
            var netCard = CreateSectionCard("基础网络与房间生命周期 (netconfig.json)");
            var trChoices = new List<string> { "kcp", "tcp" };
            int trIdx = Math.Max(0, trChoices.IndexOf((_draftProfile.Transport ?? "kcp").ToLowerInvariant()));
            var trField = new PopupField<string>("默认传输层协议", trChoices, trIdx);
            trField.RegisterValueChangedCallback(e => _draftProfile.Transport = e.newValue);
            netCard.Add(trField);

            AddTextField(netCard, "监听 / 连接 IP", _draftNetConfig.Ip, v => _draftNetConfig.Ip = v.Trim());
            AddIntField(netCard, "Core 主服端口", _draftNetConfig.Port, v => _draftNetConfig.Port = (ushort)Mathf.Clamp(v, 1, 65535));
            AddIntField(netCard, "主服 Tick 频率 (Hz)", _draftNetConfig.TickRate, v => _draftNetConfig.TickRate = Mathf.Clamp(v, 10, 240));
            AddIntField(netCard, "最大连接数", _draftNetConfig.MaxConnections, v => _draftNetConfig.MaxConnections = Mathf.Max(1, v));
            AddTextField(netCard, "最低客户端版本号", _draftNetConfig.MinClientVersion, v => _draftNetConfig.MinClientVersion = v.Trim());
            AddIntField(netCard, "房间工作线程数 (0=自动)", _draftNetConfig.RoomWorkerCount, v => _draftNetConfig.RoomWorkerCount = Mathf.Max(0, v));
            AddIntField(netCard, "房间最大存活时间 (小时)", _draftNetConfig.MaxRoomLifetimeHours, v => _draftNetConfig.MaxRoomLifetimeHours = Mathf.Max(1, v));
            AddIntField(netCard, "大厅离线保留 (分钟)", _draftNetConfig.OfflineTimeoutLobbyMinutes, v => _draftNetConfig.OfflineTimeoutLobbyMinutes = Mathf.Max(1, v));
            AddIntField(netCard, "房间离线重连保留 (分钟)", _draftNetConfig.OfflineTimeoutRoomMinutes, v => _draftNetConfig.OfflineTimeoutRoomMinutes = Mathf.Max(1, v));
            AddIntField(netCard, "空房间自动销毁 (分钟)", _draftNetConfig.EmptyRoomTimeoutMinutes, v => _draftNetConfig.EmptyRoomTimeoutMinutes = Mathf.Max(1, v));
            _contentHost.Add(netCard);

            var syncCard = CreateSectionCard("同步扩展端口与参数 (server_profile.json)");
            if (_draftProfile.EnableLockstep)
            {
                AddIntField(syncCard, "Lockstep 帧同步端口", _draftProfile.LockstepPort, v => _draftProfile.LockstepPort = (ushort)Mathf.Clamp(v, 1, 65535));
                AddIntField(syncCard, "Lockstep 逻辑帧率 (Hz)", _draftProfile.LockstepTickRate, v => _draftProfile.LockstepTickRate = Mathf.Clamp(v, 10, 60));
                AddIntField(syncCard, "Lockstep 快照截断间隔 (帧)", _draftProfile.LockstepSnapshotIntervalFrames, v => _draftProfile.LockstepSnapshotIntervalFrames = Mathf.Max(20, v));
            }
            if (_draftProfile.EnableStateSync)
            {
                AddIntField(syncCard, "StateSync 状态同步端口", _draftProfile.StateSyncPort, v => _draftProfile.StateSyncPort = (ushort)Mathf.Clamp(v, 1, 65535));
                AddIntField(syncCard, "StateSync 广播频率 (Hz)", _draftProfile.StateSyncBroadcastHz, v => _draftProfile.StateSyncBroadcastHz = Mathf.Clamp(v, 10, 60));
                var aoiField = new FloatField("AOI 空间网格边长 (m)") { value = _draftProfile.StateSyncAoiCellSize };
                aoiField.RegisterValueChangedCallback(e => _draftProfile.StateSyncAoiCellSize = Mathf.Max(1f, e.newValue));
                syncCard.Add(aoiField);
            }
            if (_draftProfile.EnableHttpWeakNet)
            {
                AddIntField(syncCard, "HTTP 弱联网端口", _draftProfile.HttpPort, v => _draftProfile.HttpPort = (ushort)Mathf.Clamp(v, 1, 65535));
                AddTextField(syncCard, "HTTP 绑定地址", _draftProfile.HttpBindHost, v => _draftProfile.HttpBindHost = v.Trim());
            }
            if (!_draftProfile.EnableLockstep && !_draftProfile.EnableStateSync && !_draftProfile.EnableHttpWeakNet)
            {
                var empty = new Label("当前仅启用了 Core 主服，未启用额外同步扩展。");
                empty.style.color = TextMuted;
                syncCard.Add(empty);
            }
            _contentHost.Add(syncCard);
        }

        private void BuildConfigDatabaseSubTab()
        {
            var dbCard = CreateSectionCard("服务端数据库与 Write-Behind 缓存配置 (database_config.json)");
            var note = new Label("导出时将根据此处选定的驱动自动裁剪 NuGet 依赖（例如选择 InMemory 时不打包 MySqlConnector 与 MongoDB.Driver）。");
            note.style.fontSize = 11f;
            note.style.color = TextSecondary;
            note.style.whiteSpace = WhiteSpace.Normal;
            note.style.marginBottom = 8f;
            dbCard.Add(note);

            var providerField = new EnumField("数据库驱动 Provider", _draftDbConfig.Provider);
            var connField = new TextField("连接字符串 ConnectionString") { value = _draftDbConfig.ConnectionString ?? string.Empty };
            var nameField = new TextField("数据库名 DatabaseName") { value = _draftDbConfig.DatabaseName ?? "stellarnet" };
            var localDirField = new TextField("InMemory 本地快照目录") { value = _draftDbConfig.LocalJsonDirectory ?? string.Empty };
            var flushField = new IntegerField("Write-Behind 自动落盘间隔 (秒)") { value = _draftDbConfig.AutoFlushIntervalSeconds };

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
            tplRow.Add(CreateSecondaryButton("切换 InMemory 模板", () =>
            {
                _draftDbConfig.Provider = DatabaseProviderType.InMemory;
                _draftDbConfig.ConnectionString = string.Empty;
                SwitchTab(TabId.Config);
            }));
            tplRow.Add(CreateSecondaryButton("填充 MySQL 模板", () =>
            {
                _draftDbConfig.Provider = DatabaseProviderType.MySql;
                _draftDbConfig.ConnectionString = "Server=127.0.0.1;Port=3306;Database=stellarnet;Uid=root;Pwd=stellarnet123;SslMode=None;";
                SwitchTab(TabId.Config);
            }));
            tplRow.Add(CreateSecondaryButton("填充 MongoDB 模板", () =>
            {
                _draftDbConfig.Provider = DatabaseProviderType.MongoDb;
                _draftDbConfig.ConnectionString = "mongodb://127.0.0.1:27017";
                SwitchTab(TabId.Config);
            }));
            dbCard.Add(tplRow);
            _contentHost.Add(dbCard);
        }

        private void BuildConfigSecurityOpsSubTab()
        {
            var opsCard = CreateSectionCard("安全防护、监控探针与热更目录 (server_profile.json)");
            AddIntField(opsCard, "Admin / Prometheus 运维端口", _draftProfile.AdminPort, v => _draftProfile.AdminPort = (ushort)Mathf.Clamp(v, 0, 65535));
            AddTextField(opsCard, "Admin 绑定地址 (容器部署填 0.0.0.0)", _draftProfile.AdminBindHost, v => _draftProfile.AdminBindHost = v.Trim());
            AddConfigToggle(opsCard, "启用 Prometheus /metrics、/healthz 与 /readyz", _draftProfile.EnablePrometheusMetrics, v => _draftProfile.EnablePrometheusMetrics = v);
            AddIntField(opsCard, "单连接限流阈值 (Packets / Sec)", _draftProfile.RateLimitPacketsPerSec, v => _draftProfile.RateLimitPacketsPerSec = Mathf.Max(10, v));
            AddConfigToggle(opsCard, "启用服务端移动速度与瞬移反作弊校验", _draftProfile.EnableMovementAntiCheat, v => _draftProfile.EnableMovementAntiCheat = v);
            AddIntField(opsCard, "按天滚动日志文件保留天数", _draftProfile.LogRetentionDays, v => _draftProfile.LogRetentionDays = Mathf.Clamp(v, 1, 365));
            AddTextField(opsCard, "热更 DLL 存放目录名", _draftProfile.HotfixDirectory, v => _draftProfile.HotfixDirectory = string.IsNullOrWhiteSpace(v) ? "Hotfix" : v.Trim());
            _contentHost.Add(opsCard);
        }

        private void SaveAllConfigs()
        {
            Directory.CreateDirectory(ServerExporter.ProjectNetConfigDir);
            string netPath = Path.Combine(ServerExporter.ProjectNetConfigDir, NetConfigLoader.ConfigFileName);
            File.WriteAllText(netPath, JsonConvert.SerializeObject(_draftNetConfig, Formatting.Indented), new UTF8Encoding(false));
            ServerExporter.SaveProjectServerProfile(_draftProfile);
            ServerExporter.SaveProjectDatabaseConfig(_draftDbConfig);
            SetBanner($"全部配置已保存 ({_draftProfile.BuildSummaryLine()} · DB: {_draftDbConfig.Provider})", true);
        }

        #endregion

        #region ==================== Page 3: 服务端导出与热更小工具 ====================

        private void BuildServerAndHotfixTab()
        {
            AddPageHeader("服务端与热更", "严格按「配置中心」自动裁剪导出 .NET 8 服务端，并提供热更 DLL 编译与控制台命令小工具");

            ServerProfileConfig prof = ServerExporter.LoadProjectServerProfile();
            DatabaseConfig db = ServerExporter.LoadProjectDatabaseConfig();
            NetConfig net = NetConfigLoader.LoadRuntimeConfigSync() ?? new NetConfig();
            ServerExportOptions opts = ServerExportOptions.LoadSaved();

            // 1. 只读配置摘要栏（不再在此处重复修改网络/数据库/模块！）
            var summaryBar = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.SpaceBetween,
                    flexWrap = Wrap.Wrap,
                    backgroundColor = BgSurface,
                    paddingTop = 10f,
                    paddingBottom = 10f,
                    paddingLeft = 14f,
                    paddingRight = 14f,
                    marginBottom = 14f
                }
            };
            SetRadius(summaryBar, 6f);
            SetBorder(summaryBar, 1f, BorderHairline);

            var sumLeft = new VisualElement { style = { flexShrink = 1f } };
            var sumTitle = new Label($"生效配置: {prof.Preset}  ·  {prof.Transport.ToUpperInvariant()}  ·  DB: {db.Provider}  ·  Demo示例服: {(prof.IncludeDemoServers ? "包含" : "已精简")}");
            sumTitle.style.fontSize = 12f;
            sumTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            sumTitle.style.color = TextPrimary;
            sumLeft.Add(sumTitle);

            var sumDetail = new Label($"Core :{net.Port}  |  Lockstep {(prof.EnableLockstep ? ":" + prof.LockstepPort : "裁剪")}  |  StateSync {(prof.EnableStateSync ? ":" + prof.StateSyncPort : "裁剪")}  |  HTTP {(prof.EnableHttpWeakNet ? ":" + prof.HttpPort : "裁剪")}  |  Admin :{prof.AdminPort}");
            sumDetail.style.fontSize = 11f;
            sumDetail.style.color = TextSecondary;
            sumDetail.style.marginTop = 2f;
            sumLeft.Add(sumDetail);
            summaryBar.Add(sumLeft);

            var editCfgBtn = CreateSecondaryButton("修改配置", () => SwitchTab(TabId.Config), 26f);
            editCfgBtn.style.marginRight = 0f;
            summaryBar.Add(editCfgBtn);
            _contentHost.Add(summaryBar);

            // 2. 导出与发布卡片
            var expCard = CreateSectionCard("裁剪导出与发布 (.NET 8)");
            var outDirField = new TextField("导出目录") { value = opts.OutputDirectory };
            var bizDirsField = new TextField("业务纯 C# 目录 (分号分隔)") { value = opts.BusinessSourceDirs };
            var genToggle = new Toggle("打包 Assets/StellarNetLiteGenerated 服务端注册表") { value = opts.IncludeGeneratedRegistries };
            var bizTargetDrop = new PopupField<string>("业务代码归属", new List<string> { "Host (编译进主服)", "Hotfix (编译进热更 DLL)" }, opts.BusinessTarget == ServerBusinessTarget.Hotfix ? 1 : 0);
            var ridChoices = new List<string> { "portable", "win-x64", "linux-x64" };
            var ridDrop = new PopupField<string>("发布目标平台", ridChoices, Math.Max(0, ridChoices.IndexOf(opts.TargetRuntime)));

            expCard.Add(outDirField);
            expCard.Add(bizDirsField);
            expCard.Add(genToggle);
            expCard.Add(bizTargetDrop);
            expCard.Add(ridDrop);

            Func<ServerExportOptions> collectOpts = () =>
            {
                var o = new ServerExportOptions
                {
                    OutputDirectory = outDirField.value.Trim(),
                    BusinessSourceDirs = bizDirsField.value.Trim(),
                    IncludeGeneratedRegistries = genToggle.value,
                    BusinessTarget = bizTargetDrop.index == 1 ? ServerBusinessTarget.Hotfix : ServerBusinessTarget.Host,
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
            expRow.Add(CreateSecondaryButton("启动开发态控制台服", () =>
            {
                bool ok = StellarNetSampleBuilder.LaunchPureCSharpConsoleServer(out string info);
                SetBanner(info, ok);
            }));
            expRow.Add(CreateSecondaryButton("打开导出目录", () =>
            {
                string dir = outDirField.value.Trim();
                if (Directory.Exists(dir)) EditorUtility.RevealInFinder(dir);
                else SetBanner("目录尚未创建，请先导出。", false);
            }));
            expCard.Add(expRow);
            _contentHost.Add(expCard);

            // 3. 热更发布小工具（Unity 编译新版热更 DLL + C# 控制台命令更新 + 可选 HTTP 推送）
            var hfCard = CreateSectionCard("热更发布小工具 (Hotfix Publisher)");
            var hfDesc = new Label("编译最新业务热更 DLL 后，自动生成带时间戳版本号副本并同步至 Publish/*/Hotfix/。在运行中的 C# 控制台服务端直接输入 `hotfix`（自动载入最新）或粘贴下方完整命令即可零断线切换。");
            hfDesc.style.fontSize = 11f;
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
            hfRow.Add(CreateSecondaryButton("复制快捷命令: hotfix", () =>
            {
                EditorGUIUtility.systemCopyBuffer = "hotfix";
                SetBanner("已复制控制台命令: hotfix（粘贴到服务端窗口回车即可热更最新 DLL）", true);
            }));
            hfRow.Add(CreateSecondaryButton("打开 Hotfix 目录", () =>
            {
                string hfDir = Path.Combine(outDirField.value.Trim(), "Hotfix");
                if (Directory.Exists(hfDir)) EditorUtility.RevealInFinder(hfDir);
                else SetBanner("Hotfix 目录尚未生成，请先点击「编译新版 Hotfix DLL」。", false);
            }));
            hfCard.Add(hfRow);

            // 命令行预览框（始终可见）
            string cmdPreview = _lastHotfixBuild != null && _lastHotfixBuild.Success
                ? $"# 方式 1：服务端控制台直接输入（自动识别 Hotfix/ 最新 DLL）\nhotfix\n\n# 方式 2：指定本次编译版本（精准切换/回滚）\n{_lastHotfixBuild.ConsoleCommand}"
                : "# 点击「编译新版 Hotfix DLL」后将自动生成版本化 DLL 与对应控制台热更命令\nhotfix";

            var cmdBox = CreateCodeBox(cmdPreview);
            cmdBox.style.marginTop = 10f;
            hfCard.Add(cmdBox);

            // 远程 Admin HTTP 辅助按钮（端口自动从配置中心读取）
            var adminRow = CreateRow(10f);
            if (_lastHotfixBuild != null && _lastHotfixBuild.Success)
            {
                adminRow.Add(CreateSecondaryButton("复制本次精准命令", () =>
                {
                    EditorGUIUtility.systemCopyBuffer = _lastHotfixBuild.ConsoleCommand;
                    SetBanner("已复制: " + _lastHotfixBuild.ConsoleCommand, true);
                }));
            }
            adminRow.Add(CreateSecondaryButton($"HTTP 远程推送 (:{prof.AdminPort})", () =>
            {
                string dllPath = _lastHotfixBuild != null && _lastHotfixBuild.Success
                    ? _lastHotfixBuild.VersionedDllPath
                    : Path.Combine(outDirField.value.Trim(), "Hotfix", "StellarNet.ServerHotfix.dll");
                CallAdmin(prof.AdminPort, "hotfix", JsonConvert.SerializeObject(new { dllPath }));
            }));
            adminRow.Add(CreateSecondaryButton($"查询在线状态 (:{prof.AdminPort})", () => CallAdmin(prof.AdminPort, "status", null)));
            adminRow.Add(CreateSecondaryButton("热重载配置", () => CallAdmin(prof.AdminPort, "reload-config", "{}")));
            hfCard.Add(adminRow);

            _contentHost.Add(hfCard);
        }

        private void CallAdmin(int port, string action, string jsonBody)
        {
            try
            {
                using (var wc = new WebClient { Encoding = Encoding.UTF8 })
                {
                    string url = $"http://127.0.0.1:{port}/admin/{action}";
                    string resp = jsonBody == null
                        ? wc.DownloadString(url)
                        : UploadJson(wc, url, jsonBody);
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
            var latSlider = new SliderInt("单向延迟 (ms)", 0, 400) { value = session.NetworkProfile?.OneWayLatencyMs ?? 0, showInputField = true };
            var jitSlider = new SliderInt("随机抖动 (±ms)", 0, 150) { value = session.NetworkProfile?.JitterMs ?? 0, showInputField = true };
            var lossSlider = new Slider("丢包率 (%)", 0f, 30f) { value = (session.NetworkProfile?.PacketLossRate ?? 0f) * 100f, showInputField = true };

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
            var roomCard = CreateSectionCard("房间玩法组件 (Protocol + ServerRoomComponent + ClientRoomComponent)");
            var featName = new TextField("玩法名称") { value = "BattleArena" };
            var syncDrop = new PopupField<string>("同步模式", new List<string> { "StateSync", "Lockstep" }, 0);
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
            modCard.Add(modName);
            var mRow = CreateRow(8f);
            mRow.Add(CreatePrimaryButton("生成全局模块", () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldGlobalModule(modName.value);
                SetBanner(r.Message, r.Success);
            }));
            modCard.Add(mRow);
            _contentHost.Add(modCard);

            var httpCard = CreateSectionCard("HTTP 弱联网接口与数据库持久化实体");
            var epName = new TextField("接口名称") { value = "ClaimQuest" };
            var epRoute = new TextField("路由路径") { value = "/api/quest/claim" };
            var entName = new TextField("实体名称") { value = "PlayerBag" };
            httpCard.Add(epName);
            httpCard.Add(epRoute);
            httpCard.Add(entName);
            var hRow = CreateRow(8f);
            hRow.Add(CreateSecondaryButton("生成 HTTP 接口", () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldHttpEndpoint(epRoute.value, epName.value);
                SetBanner(r.Message, r.Success);
            }));
            hRow.Add(CreateSecondaryButton("生成 DB 实体与 CAS 仓储", () =>
            {
                var r = StellarNetCodeScaffolder.ScaffoldDbEntity(entName.value);
                SetBanner(r.Message, r.Success);
            }));
            httpCard.Add(hRow);
            _contentHost.Add(httpCard);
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
            var host = new VisualElement { style = { flexGrow = 1f } };
            _contentHost.Add(host);
            _mcpPageView.Mount(host);
        }

        #endregion

        #region ==================== 克制现代 UI 构建原语 ====================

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
            s.style.marginTop = 2f;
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
                btn.style.height = 32f;
                btn.style.paddingLeft = 12f;
                btn.style.paddingRight = 12f;
                btn.style.marginRight = 4f;
                btn.style.backgroundColor = Color.clear;
                btn.style.color = active ? TextPrimary : TextSecondary;
                btn.style.fontSize = 12f;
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
            card.style.marginBottom = 12f;

            if (!string.IsNullOrEmpty(title))
            {
                var t = new Label(title);
                t.style.fontSize = 13f;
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
            var dot = new VisualElement { style = { width = 6f, height = 6f, marginRight = 6f, backgroundColor = dotColor } };
            SetRadius(dot, 3f);
            var l = new Label(label) { style = { fontSize = 11f, color = TextSecondary } };
            top.Add(dot);
            top.Add(l);
            tile.Add(top);

            var v = new Label(value) { style = { fontSize = 16f, unityFontStyleAndWeight = FontStyle.Bold, color = TextPrimary, marginTop = 4f } };
            tile.Add(v);

            var s = new Label(sub) { style = { fontSize = 10.5f, color = TextMuted, marginTop = 2f } };
            tile.Add(s);
            return tile;
        }

        private static void AddPresetCard(VisualElement parent, string title, string desc, bool selected, Action onClick)
        {
            var btn = new Button(onClick);
            btn.style.flexGrow = 1f;
            btn.style.minWidth = 170f;
            btn.style.marginRight = 8f;
            btn.style.marginBottom = 6f;
            btn.style.paddingTop = 10f;
            btn.style.paddingBottom = 10f;
            btn.style.paddingLeft = 12f;
            btn.style.paddingRight = 12f;
            btn.style.alignItems = Align.FlexStart;
            btn.style.backgroundColor = selected ? new Color(0.145f, 0.388f, 0.922f, 0.14f) : BgInset;
            SetRadius(btn, 6f);
            SetBorder(btn, 1f, selected ? BrandPrimary : BorderHairline);

            var t = new Label(title) { style = { fontSize = 12f, unityFontStyleAndWeight = FontStyle.Bold, color = TextPrimary } };
            var d = new Label(desc) { style = { fontSize = 10.5f, color = TextSecondary, whiteSpace = WhiteSpace.Normal, marginTop = 3f } };
            btn.Add(t);
            btn.Add(d);
            parent.Add(btn);
        }

        private static void AddStatusLine(VisualElement parent, bool ok, string text)
        {
            var row = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 4f } };
            var dot = new VisualElement { style = { width = 6f, height = 6f, marginRight = 8f, backgroundColor = ok ? SemanticOk : SemanticWarn } };
            SetRadius(dot, 3f);
            var lbl = new Label(text) { style = { fontSize = 11.5f, color = ok ? TextSecondary : TextPrimary, whiteSpace = WhiteSpace.Normal } };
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
                    paddingTop = 9f,
                    paddingBottom = 9f,
                    paddingLeft = 11f,
                    paddingRight = 11f
                }
            };
            SetRadius(box, 5f);
            SetBorder(box, 1f, BorderHairline);
            var lbl = new Label(text) { style = { fontSize = 11f, color = new Color(0.82f, 0.86f, 0.92f), whiteSpace = WhiteSpace.Normal } };
            box.Add(lbl);
            return box;
        }

        private static VisualElement CreateRow(float marginTop = 0f)
        {
            var r = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginTop = marginTop } };
            return r;
        }

        private static Button CreatePrimaryButton(string text, Action onClick, float height = 30f)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = height;
            btn.style.paddingLeft = 13f;
            btn.style.paddingRight = 13f;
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
            t.style.marginBottom = 3f;
            t.RegisterValueChangedCallback(e => onChanged(e.newValue));
            parent.Add(t);
        }

        private static void AddTextField(VisualElement parent, string label, string val, Action<string> onChanged)
        {
            var f = new TextField(label) { value = val ?? string.Empty };
            f.RegisterValueChangedCallback(e => onChanged(e.newValue));
            parent.Add(f);
        }

        private static void AddIntField(VisualElement parent, string label, int val, Action<int> onChanged)
        {
            var f = new IntegerField(label) { value = val };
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
            if (_statusBannerLabel == null) return;
            _statusBannerLabel.text = msg;
            _statusBannerLabel.style.color = ok ? TextSecondary : new Color(0.95f, 0.55f, 0.55f);
        }

        #endregion
    }
}
#endif
