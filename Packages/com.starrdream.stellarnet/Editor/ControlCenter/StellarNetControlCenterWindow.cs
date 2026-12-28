#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using StellarNet.Lite.Editor.Mcp;
using StellarNet.Lite.Editor.MultiPlay;
using StellarNet.Lite.Editor.ServerExport;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEditor;
#if !UNITY_2023_1_OR_NEWER
using UnityEditor.UIElements;
#endif
using UnityEngine;
using UnityEngine.UIElements;

namespace StellarNet.Lite.Editor.ControlCenter
{
    /// <summary>
    /// StellarNet 2.0 现代化统一控制台（基于 UI Toolkit，完整兼容 Unity 2022.3 LTS 至 Unity 6+）。
    /// 整合 7 大工作台：Dashboard / Protocols & Modules / Multi-Play / Config & DB / Server Export & Hotfix / Monitor & LoadTest / AI & MCP Settings。
    /// </summary>
    public sealed class StellarNetControlCenterWindow : EditorWindow
    {
        private enum TabId
        {
            Dashboard,
            Protocols,
            MultiPlay,
            ConfigAndDb,
            ServerExport,
            Monitor,
            AiMcpSettings
        }

        private TabId _activeTab = TabId.Dashboard;
        private VisualElement _contentRoot;
        private readonly Dictionary<TabId, Button> _navButtons = new Dictionary<TabId, Button>();
        private Label _statusBanner;

        // Multi-Play UI 状态
        private int _mpClients = 3;
        private int _mpTickRate = 60;
        private int _mpLatencyMs = 15;
        private int _mpJitterMs = 5;
        private float _mpLossRate = 0f;

        // Export & Hotfix UI 状态
        private string _exportDir;
        private string _adminUrl = "http://127.0.0.1:18090";
        private string _hotfixDllPath = string.Empty;

        [MenuItem("StellarNetLite/Control Center 控制台 (2.0)", false, -10)]
        public static void Open()
        {
            var win = GetWindow<StellarNetControlCenterWindow>("StellarNet 2.0 Control Center");
            win.minSize = new Vector2(920f, 600f);
            win.Show();
        }

        public void CreateGUI()
        {
            if (string.IsNullOrEmpty(_exportDir))
            {
                _exportDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Build", "StellarNetServer"));
            }

            VisualElement root = rootVisualElement;
            root.Clear();
            root.style.flexDirection = FlexDirection.Column;
            root.style.flexGrow = 1f;
            root.style.backgroundColor = new Color(0.14f, 0.15f, 0.17f);

            // Top Header
            var header = new VisualElement();
            header.style.flexDirection = FlexDirection.Row;
            header.style.alignItems = Align.Center;
            header.style.justifyContent = Justify.SpaceBetween;
            header.style.paddingLeft = 16;
            header.style.paddingRight = 16;
            header.style.paddingTop = 10;
            header.style.paddingBottom = 10;
            header.style.backgroundColor = new Color(0.10f, 0.11f, 0.13f);
            header.style.borderBottomWidth = 1;
            header.style.borderBottomColor = new Color(0.24f, 0.26f, 0.30f);

            var title = new Label("StellarNet 2.0 Control Center");
            title.style.fontSize = 16;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.color = new Color(0.92f, 0.95f, 1.0f);
            header.Add(title);

            _statusBanner = new Label();
            _statusBanner.style.fontSize = 12;
            _statusBanner.style.color = new Color(0.45f, 0.88f, 0.62f);
            header.Add(_statusBanner);
            root.Add(header);

            // Body: Sidebar + Main Viewport
            var body = new VisualElement();
            body.style.flexDirection = FlexDirection.Row;
            body.style.flexGrow = 1f;
            root.Add(body);

            var sidebar = new VisualElement();
            sidebar.style.width = 210;
            sidebar.style.paddingTop = 10;
            sidebar.style.paddingLeft = 8;
            sidebar.style.paddingRight = 8;
            sidebar.style.backgroundColor = new Color(0.12f, 0.13f, 0.15f);
            sidebar.style.borderRightWidth = 1;
            sidebar.style.borderRightColor = new Color(0.22f, 0.24f, 0.28f);
            body.Add(sidebar);

            _navButtons.Clear();
            AddNavButton(sidebar, TabId.Dashboard, "Dashboard 总览");
            AddNavButton(sidebar, TabId.Protocols, "Protocols & Modules");
            AddNavButton(sidebar, TabId.MultiPlay, "Multi-Play 多端联调");
            AddNavButton(sidebar, TabId.ConfigAndDb, "Config & Database");
            AddNavButton(sidebar, TabId.ServerExport, "Server Export & Hotfix");
            AddNavButton(sidebar, TabId.Monitor, "Monitor & LoadTest");
            AddNavButton(sidebar, TabId.AiMcpSettings, "AI & MCP Settings");

            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexGrow = 1f;
            scroll.style.paddingLeft = 18;
            scroll.style.paddingRight = 18;
            scroll.style.paddingTop = 14;
            scroll.style.paddingBottom = 14;
            body.Add(scroll);

            _contentRoot = scroll.contentContainer;
            SwitchTab(_activeTab);
            RefreshStatusBanner();
        }

        private void AddNavButton(VisualElement sidebar, TabId tab, string label)
        {
            var btn = new Button(() => SwitchTab(tab)) { text = label };
            btn.style.height = 32;
            btn.style.marginBottom = 4;
            btn.style.unityTextAlign = TextAnchor.MiddleLeft;
            btn.style.paddingLeft = 10;
            btn.style.borderTopLeftRadius = 4;
            btn.style.borderTopRightRadius = 4;
            btn.style.borderBottomLeftRadius = 4;
            btn.style.borderBottomRightRadius = 4;
            sidebar.Add(btn);
            _navButtons[tab] = btn;
        }

        private void SwitchTab(TabId tab)
        {
            _activeTab = tab;
            foreach (KeyValuePair<TabId, Button> kv in _navButtons)
            {
                bool active = kv.Key == tab;
                kv.Value.style.backgroundColor = active
                    ? new Color(0.20f, 0.42f, 0.72f)
                    : new Color(0.17f, 0.18f, 0.21f);
            }

            _contentRoot.Clear();
            RefreshStatusBanner();

            switch (tab)
            {
                case TabId.Dashboard: BuildDashboardTab(); break;
                case TabId.Protocols: BuildProtocolsTab(); break;
                case TabId.MultiPlay: BuildMultiPlayTab(); break;
                case TabId.ConfigAndDb: BuildConfigAndDbTab(); break;
                case TabId.ServerExport: BuildServerExportTab(); break;
                case TabId.Monitor: BuildMonitorTab(); break;
                case TabId.AiMcpSettings: BuildAiMcpSettingsTab(); break;
            }
        }

        private void RefreshStatusBanner()
        {
            if (_statusBanner == null) return;
            string mcpState = StellarNetMcpServer.IsRunning
                ? $"MCP ON (:{StellarNetMcpServer.ActivePort})"
                : "MCP OFF";
            string mpState = StellarNetMcpServer.MultiPlaySession.IsRunning
                ? $"Multi-Play ON ({StellarNetMcpServer.MultiPlaySession.Clients.Count} Clients)"
                : "Multi-Play Idle";
            _statusBanner.text = $"Unity {Application.unityVersion}  |  {mcpState}  |  {mpState}";
        }

        private void BuildDashboardTab()
        {
            AddSectionTitle("工程与框架健康总览");
            var card = AddCard();
            int protoCount = TypeCache.GetTypesWithAttribute<NetMsgAttribute>().Count;
            int httpCount = TypeCache.GetTypesWithAttribute<HttpRouteAttribute>().Count;
            int compCount = TypeCache.GetTypesWithAttribute<RoomComponentAttribute>().Count;
            int sModCount = TypeCache.GetTypesWithAttribute<ServerModuleAttribute>().Count;
            int cModCount = TypeCache.GetTypesWithAttribute<ClientModuleAttribute>().Count;

            card.Add(new Label($"UPM 包名: com.starrdream.stellarnet  |  版本: 2.0.0-alpha.1"));
            card.Add(new Label($"支持同步模式: HTTP 弱联网 / StateSync 2.0 (AOI+量化+校正) / Lockstep (Q32.32 定点数+确定性碰撞)"));
            card.Add(new Label($"扫描统计: [NetMsg]={protoCount}  |  [HttpRoute]={httpCount}  |  [RoomComponent]={compCount}  |  Modules={sModCount}S/{cModCount}C"));

            AddSectionTitle("常用快捷操作");
            var row = AddRow();
            row.Add(MakePrimaryButton("强制重新生成协议与组件表", () =>
            {
                LiteProtocolScanner.ForceRun();
                SwitchTab(TabId.Dashboard);
            }));
            row.Add(MakeButton("生成网络预制体常量表", () => NetPrefabScanner.ManualRun()));
            row.Add(MakeButton("一键导出 .NET 8 服务端", () => SwitchTab(TabId.ServerExport)));
            row.Add(MakeButton("打开 AI & MCP 设置", () => SwitchTab(TabId.AiMcpSettings)));
        }

        private void BuildProtocolsTab()
        {
            AddSectionTitle("协议与模块实时索引");
            string filter = string.Empty;
            var searchField = new TextField("搜索筛选");
            _contentRoot.Add(searchField);

            var listBox = AddCard();
            void RenderList(string kw)
            {
                listBox.Clear();
                var protos = TypeCache.GetTypesWithAttribute<NetMsgAttribute>()
                    .Select(t => (Type: t, Attr: t.GetCustomAttribute<NetMsgAttribute>()))
                    .Where(x => string.IsNullOrEmpty(kw) || x.Type.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(x => x.Attr.Id)
                    .Take(80)
                    .ToList();

                listBox.Add(new Label($"已匹配 [NetMsg] 协议 ({protos.Count} 条):"));
                foreach (var item in protos)
                {
                    var line = new Label($"  [{item.Attr.Id}] ({item.Attr.Scope}/{item.Attr.Dir}) {item.Type.Name}");
                    line.style.fontSize = 12;
                    listBox.Add(line);
                }
            }

            searchField.RegisterValueChangedCallback(evt => { filter = evt.newValue; RenderList(filter); });
            RenderList(filter);

            var row = AddRow();
            row.Add(MakePrimaryButton("刷新并强制生成静态绑定", () => { LiteProtocolScanner.ForceRun(); RenderList(filter); }));
            row.Add(MakeButton("打开脚手架生成器", () => EditorApplication.ExecuteMenuItem("StellarNetLite/脚手架生成器")));
        }

        private void BuildMultiPlayTab()
        {
            AddSectionTitle("同进程多端联调 (1 Server + N Clients over InMemorySwitch)");
            EditorMultiPlaySession session = StellarNetMcpServer.MultiPlaySession;

            var card = AddCard();
            var clientSlider = new SliderInt("客户端数量", 1, 16) { value = _mpClients };
            clientSlider.RegisterValueChangedCallback(e => _mpClients = e.newValue);
            var tickSlider = new SliderInt("TickRate", 15, 120) { value = _mpTickRate };
            tickSlider.RegisterValueChangedCallback(e => _mpTickRate = e.newValue);
            var latencySlider = new SliderInt("单向延迟 (ms)", 0, 300) { value = _mpLatencyMs };
            latencySlider.RegisterValueChangedCallback(e =>
            {
                _mpLatencyMs = e.newValue;
                if (session.NetworkProfile != null) session.NetworkProfile.OneWayLatencyMs = _mpLatencyMs;
            });
            var jitterSlider = new SliderInt("抖动 (ms)", 0, 100) { value = _mpJitterMs };
            jitterSlider.RegisterValueChangedCallback(e =>
            {
                _mpJitterMs = e.newValue;
                if (session.NetworkProfile != null) session.NetworkProfile.JitterMs = _mpJitterMs;
            });
            var lossSlider = new Slider("模拟丢包率", 0f, 0.5f) { value = _mpLossRate };
            lossSlider.RegisterValueChangedCallback(e =>
            {
                _mpLossRate = e.newValue;
                if (session.NetworkProfile != null) session.NetworkProfile.PacketLossRate = _mpLossRate;
            });

            card.Add(clientSlider);
            card.Add(tickSlider);
            card.Add(latencySlider);
            card.Add(jitterSlider);
            card.Add(lossSlider);

            var row = AddRow();
            if (!session.IsRunning)
            {
                row.Add(MakePrimaryButton("启动同进程多端联调", () =>
                {
                    session.Start(_mpClients, _mpTickRate, _mpLatencyMs, _mpJitterMs, _mpLossRate);
                    SwitchTab(TabId.MultiPlay);
                }));
            }
            else
            {
                row.Add(MakePrimaryButton("追加 1 个客户端", () => { session.AddClient(); SwitchTab(TabId.MultiPlay); }));
                row.Add(MakeButton("刷新状态", () => SwitchTab(TabId.MultiPlay)));
                row.Add(MakeDangerButton("停止全部实例", () => { session.Stop(); SwitchTab(TabId.MultiPlay); }));
            }

            if (session.IsRunning)
            {
                var statusCard = AddCard();
                statusCard.Add(new Label($"Server Running | Sessions: {session.Server?.App?.Sessions.Count ?? 0} | Rooms: {session.Server?.App?.Rooms.Count ?? 0}"));
                for (int i = 0; i < session.Clients.Count; i++)
                {
                    var c = session.Clients[i];
                    statusCard.Add(new Label($"  • {c.ClientId} | Connected: {c.IsConnected} | State: {c.App?.State} | Room: {c.App?.CurrentRoom?.RoomId ?? "-"}"));
                }
            }
        }

        private void BuildConfigAndDbTab()
        {
            AddSectionTitle("核心网络配置 (NetConfig) & 服务端数据库配置 (DatabaseConfig)");
            NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync();

            var card = AddCard();
            var ipField = new TextField("Server IP") { value = cfg.Ip };
            var portField = new IntegerField("Server Port") { value = cfg.Port };
            var tickField = new IntegerField("TickRate") { value = cfg.TickRate };
            var maxConnField = new IntegerField("MaxConnections") { value = cfg.MaxConnections };

            card.Add(ipField);
            card.Add(portField);
            card.Add(tickField);
            card.Add(maxConnField);

            var row = AddRow();
            row.Add(MakePrimaryButton("保存 NetConfig 到 StreamingAssets", () =>
            {
                cfg.Ip = ipField.value;
                cfg.Port = (ushort)Mathf.Clamp(portField.value, 1, 65535);
                cfg.TickRate = Mathf.Clamp(tickField.value, 10, 240);
                cfg.MaxConnections = Mathf.Clamp(maxConnField.value, 1, 100000);
                string dir = Path.Combine(Application.streamingAssetsPath, "NetConfig");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "netconfig.json"), JsonConvert.SerializeObject(cfg, Formatting.Indented));
                AssetDatabase.Refresh();
                EditorUtility.DisplayDialog("保存成功", "已保存 netconfig.json", "确定");
            }));
            row.Add(MakeButton("打开完整三合一配置窗口", () => NetConfigEditorWindow.ShowWindow()));

            AddSectionTitle("数据库配置 (导出 .NET 8 服务端生效，客户端零依赖)");
            var dbCard = AddCard();
            string dbCfgPath = Path.Combine(Application.streamingAssetsPath, "NetConfig", "database_config.json");
            DatabaseConfig dbCfg = File.Exists(dbCfgPath)
                ? (JsonConvert.DeserializeObject<DatabaseConfig>(File.ReadAllText(dbCfgPath)) ?? new DatabaseConfig())
                : new DatabaseConfig();

            var providerField = new EnumField("Provider", dbCfg.Provider);
            var connField = new TextField("ConnectionString") { value = dbCfg.ConnectionString };
            var dbNameField = new TextField("DatabaseName") { value = dbCfg.DatabaseName };
            dbCard.Add(providerField);
            dbCard.Add(connField);
            dbCard.Add(dbNameField);
            dbCard.Add(MakePrimaryButton("保存 database_config.json", () =>
            {
                dbCfg.Provider = (DatabaseProviderType)providerField.value;
                dbCfg.ConnectionString = connField.value;
                dbCfg.DatabaseName = dbNameField.value;
                string dir = Path.Combine(Application.streamingAssetsPath, "NetConfig");
                Directory.CreateDirectory(dir);
                File.WriteAllText(dbCfgPath, JsonConvert.SerializeObject(dbCfg, Formatting.Indented));
                AssetDatabase.Refresh();
                EditorUtility.DisplayDialog("保存成功", "已保存 database_config.json", "确定");
            }));
        }

        private void BuildServerExportTab()
        {
            AddSectionTitle("导出独立 .NET 8 无头服务端（含 ALC 热更与 MySQL/MongoDB 支持）");
            var card = AddCard();
            var dirField = new TextField("导出目标目录") { value = _exportDir };
            dirField.RegisterValueChangedCallback(e => _exportDir = e.newValue);
            card.Add(dirField);

            var row = AddRow();
            row.Add(MakePrimaryButton("一键导出 .NET 8 无头服务端", () =>
            {
                ServerExportResult res = ServerExporter.ExportServerProject(_exportDir);
                EditorUtility.DisplayDialog(res.Success ? "导出成功" : "导出失败", res.Success ? res.OutputDirectory : res.Message, "确定");
            }));
            card.Add(row);

            AddSectionTitle("在线热更新推送 (对接 .NET 8 ServerHost Admin HTTP)");
            var hfCard = AddCard();
            var urlField = new TextField("Admin URL") { value = _adminUrl };
            urlField.RegisterValueChangedCallback(e => _adminUrl = e.newValue);
            var dllField = new TextField("Hotfix DLL 路径") { value = _hotfixDllPath };
            dllField.RegisterValueChangedCallback(e => _hotfixDllPath = e.newValue);
            hfCard.Add(urlField);
            hfCard.Add(dllField);

            var pushRow = AddRow();
            pushRow.Add(MakeButton("选择 Hotfix.dll", () =>
            {
                string picked = EditorUtility.OpenFilePanel("选择编译后的 Hotfix DLL", _exportDir, "dll");
                if (!string.IsNullOrEmpty(picked)) { _hotfixDllPath = picked; dllField.value = picked; }
            }));
            pushRow.Add(MakePrimaryButton("零断线推送 Hotfix DLL", async () =>
            {
                var res = await ServerExporter.PushHotfixDllAsync(_adminUrl, _hotfixDllPath);
                EditorUtility.DisplayDialog(res.Success ? "热更推送成功" : "热更推送失败", res.ResponseBody, "确定");
            }));
            pushRow.Add(MakeButton("触发服务端配置热更", async () =>
            {
                var res = await ServerExporter.TriggerConfigReloadAsync(_adminUrl);
                EditorUtility.DisplayDialog(res.Success ? "配置热更成功" : "配置热更失败", res.ResponseBody, "确定");
            }));
            hfCard.Add(pushRow);
        }

        private void BuildMonitorTab()
        {
            AddSectionTitle("运行时监控与压测工具入口");
            var card = AddCard();
            card.Add(new Label("通过下方快捷入口打开服务端监控与独立多房间压测窗口："));
            var row = AddRow();
            row.Add(MakePrimaryButton("打开服务端监控窗口", () => EditorApplication.ExecuteMenuItem("StellarNetLite/服务端监控")));
            row.Add(MakeButton("打开压测工具窗口", () => LoadTestWindow.Open()));
            card.Add(row);
        }

        private void BuildAiMcpSettingsTab()
        {
            AddSectionTitle("StellarNet 现代化 MCP Server（仿 UnitySkills 设置面板）");
            var srvCard = AddCard();

            var statusLabel = new Label(StellarNetMcpServer.IsRunning
                ? $"状态: 运行中  |  MCP: {StellarNetMcpSettings.EndpointUrl}  |  Health: {StellarNetMcpSettings.HealthUrl}"
                : $"状态: 已停止  |  LastError: {StellarNetMcpServer.LastError}");
            statusLabel.style.color = StellarNetMcpServer.IsRunning ? new Color(0.45f, 0.90f, 0.60f) : new Color(0.95f, 0.55f, 0.45f);
            srvCard.Add(statusLabel);

            var autoStartToggle = new Toggle("Unity 启动时自动开启 MCP Server") { value = StellarNetMcpSettings.AutoStart };
            autoStartToggle.RegisterValueChangedCallback(e => StellarNetMcpSettings.AutoStart = e.newValue);
            var portField = new IntegerField("监听端口 (仅 127.0.0.1)") { value = StellarNetMcpSettings.Port };
            portField.RegisterValueChangedCallback(e => StellarNetMcpSettings.Port = e.newValue);
            srvCard.Add(autoStartToggle);
            srvCard.Add(portField);

            var ctrlRow = AddRow();
            if (!StellarNetMcpServer.IsRunning)
            {
                ctrlRow.Add(MakePrimaryButton("启动 MCP Server", () => { StellarNetMcpServer.Start(); SwitchTab(TabId.AiMcpSettings); }));
            }
            else
            {
                ctrlRow.Add(MakeButton("重启 MCP Server", () => { StellarNetMcpServer.Restart(); SwitchTab(TabId.AiMcpSettings); }));
                ctrlRow.Add(MakeDangerButton("停止 MCP Server", () => { StellarNetMcpServer.Stop(); SwitchTab(TabId.AiMcpSettings); }));
            }
            srvCard.Add(ctrlRow);

            AddSectionTitle("安全策略与权限白名单");
            var permCard = AddCard();
            AddPrefToggle(permCard, "只读模式 (ReadOnlyMode - 拦截全部写入/导出/生成操作)", StellarNetMcpSettings.ReadOnlyMode, v => StellarNetMcpSettings.ReadOnlyMode = v);
            AddPrefToggle(permCard, "允许触发静态代码生成 (stellarnet_run_codegen)", StellarNetMcpSettings.AllowCodeGen, v => StellarNetMcpSettings.AllowCodeGen = v);
            AddPrefToggle(permCard, "允许协议脚手架生成 (stellarnet_scaffold_protocol)", StellarNetMcpSettings.AllowScaffold, v => StellarNetMcpSettings.AllowScaffold = v);
            AddPrefToggle(permCard, "允许控制多端联调 (stellarnet_multiplay_control)", StellarNetMcpSettings.AllowMultiPlay, v => StellarNetMcpSettings.AllowMultiPlay = v);
            AddPrefToggle(permCard, "允许导出无头服务端 (stellarnet_export_server)", StellarNetMcpSettings.AllowServerExport, v => StellarNetMcpSettings.AllowServerExport = v);
            AddPrefToggle(permCard, "记录 MCP 审计日志 (Audit Logging)", StellarNetMcpSettings.AuditLoggingEnabled, v => StellarNetMcpSettings.AuditLoggingEnabled = v);

            AddSectionTitle("一键配置 AI 客户端 & 安装 StellarNet 2.0 Skill");
            var aiCard = AddCard();
            var aiRow = AddRow();
            aiRow.Add(MakePrimaryButton("安装 Antigravity Skill", () => ShowInstallResult(StellarNetMcpSettings.InstallSkillToProject("antigravity"))));
            aiRow.Add(MakeButton("安装 Claude Code Skill", () => ShowInstallResult(StellarNetMcpSettings.InstallSkillToProject("claude"))));
            aiRow.Add(MakeButton("安装 Cursor Rule", () => ShowInstallResult(StellarNetMcpSettings.InstallSkillToProject("cursor"))));
            aiRow.Add(MakeButton("复制 MCP JSON 配置", () =>
            {
                EditorGUIUtility.systemCopyBuffer = StellarNetMcpSettings.BuildMcpJsonSnippet();
                EditorUtility.DisplayDialog("已复制", "已复制标准 MCP Streamable HTTP JSON 配置到剪贴板！", "确定");
            }));
            aiCard.Add(aiRow);

            var snippetLabel = new Label(StellarNetMcpSettings.BuildMcpJsonSnippet());
            snippetLabel.style.marginTop = 6;
            snippetLabel.style.paddingLeft = 8;
            snippetLabel.style.paddingTop = 6;
            snippetLabel.style.paddingBottom = 6;
            snippetLabel.style.backgroundColor = new Color(0.09f, 0.10f, 0.12f);
            snippetLabel.style.fontSize = 11;
            aiCard.Add(snippetLabel);

            AddSectionTitle("MCP 调用审计日志");
            var auditCard = AddCard();
            var auditRow = AddRow();
            auditRow.Add(MakeButton("刷新日志", () => SwitchTab(TabId.AiMcpSettings)));
            auditRow.Add(MakeButton("清空日志", () => { StellarNetMcpAuditLog.Clear(); SwitchTab(TabId.AiMcpSettings); }));
            auditCard.Add(auditRow);

            List<McpAuditEntry> logs = StellarNetMcpAuditLog.GetSnapshot(20);
            if (logs.Count == 0)
            {
                auditCard.Add(new Label("暂无 MCP 调用记录。"));
            }
            else
            {
                foreach (McpAuditEntry entry in logs)
                {
                    string badge = !entry.Allowed ? "DENIED" : (entry.Success ? "OK" : "ERR");
                    var lbl = new Label($"[{entry.TimestampUtc}] [{badge}] {entry.ToolName} ({entry.DurationMs}ms) - {entry.Summary}");
                    lbl.style.fontSize = 11;
                    auditCard.Add(lbl);
                }
            }
        }

        private static void ShowInstallResult((bool Success, string Message) result)
        {
            EditorUtility.DisplayDialog(result.Success ? "安装成功" : "安装失败", result.Message, "确定");
        }

        private static void AddPrefToggle(VisualElement parent, string label, bool current, Action<bool> setter)
        {
            var toggle = new Toggle(label) { value = current };
            toggle.RegisterValueChangedCallback(e => setter(e.newValue));
            parent.Add(toggle);
        }

        private void AddSectionTitle(string text)
        {
            var lbl = new Label(text);
            lbl.style.fontSize = 14;
            lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            lbl.style.marginTop = 10;
            lbl.style.marginBottom = 6;
            lbl.style.color = new Color(0.85f, 0.90f, 0.98f);
            _contentRoot.Add(lbl);
        }

        private VisualElement AddCard()
        {
            var card = new VisualElement();
            card.style.paddingLeft = 12;
            card.style.paddingRight = 12;
            card.style.paddingTop = 10;
            card.style.paddingBottom = 10;
            card.style.marginBottom = 10;
            card.style.backgroundColor = new Color(0.18f, 0.19f, 0.22f);
            card.style.borderTopLeftRadius = 6;
            card.style.borderTopRightRadius = 6;
            card.style.borderBottomLeftRadius = 6;
            card.style.borderBottomRightRadius = 6;
            _contentRoot.Add(card);
            return card;
        }

        private static VisualElement AddRow()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.flexWrap = Wrap.Wrap;
            row.style.marginTop = 6;
            row.style.marginBottom = 4;
            return row;
        }

        private static Button MakeButton(string text, Action onClick)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = 28;
            btn.style.marginRight = 6;
            btn.style.marginBottom = 4;
            return btn;
        }

        private static Button MakePrimaryButton(string text, Action onClick)
        {
            Button btn = MakeButton(text, onClick);
            btn.style.backgroundColor = new Color(0.18f, 0.48f, 0.80f);
            btn.style.color = Color.white;
            return btn;
        }

        private static Button MakeDangerButton(string text, Action onClick)
        {
            Button btn = MakeButton(text, onClick);
            btn.style.backgroundColor = new Color(0.70f, 0.22f, 0.22f);
            btn.style.color = Color.white;
            return btn;
        }
    }
}
#endif
