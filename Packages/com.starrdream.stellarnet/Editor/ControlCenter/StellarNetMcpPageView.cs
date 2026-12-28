#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using StellarNet.Lite.Editor.Mcp;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
#if !UNITY_2023_1_OR_NEWER
using UnityEditor.UIElements;
#endif

namespace StellarNet.Lite.Editor.ControlCenter
{
    /// <summary>
    /// StellarNet 2.0 现代化 MCP &amp; AI Skills 编辑器工作台（参考 UnitySkills 交互布局）。
    /// 结构：
    /// 1) 常驻顶部状态栏：运行指示灯 + 端点 URL + 复制 + 启停开关 + 健康探活 + 中/英切换
    /// 2) 4 个横向底部高亮子标签：
    ///    - 工具与技能目录（18 Tools + 4 Resources + 3 Prompts，实时搜索/分类筛选 + 编辑器内一键试跑 JSON 预览）
    ///    - AI 客户端配置（Antigravity / Claude Code / Cursor / Codex 安装状态实时检测 + 一键安装 + .mcp.json 写入）
    ///    - 权限与安全策略（只读 / 标准开发 / 全自动 3 档预设 + 细粒度白名单 + 端口重启）
    ///    - 审计历史与统计（4 张 KPI 指标卡 + 实时审计日志表 + 筛选/清空）
    /// 3) 常驻底部状态条：版本 + 实时统计胶囊
    /// </summary>
    public sealed class StellarNetMcpPageView
    {
        private sealed class ToolCatalogEntry
        {
            public string Name;
            public string Category; // "diag" | "scaffold" | "ops" | "config" | "resource" | "prompt"
            public bool IsWrite;
            public string DescZh;
            public string DescEn;
            public string DefaultArgsJson;
        }

        private static readonly Color BgTopbar = new Color(0.114f, 0.114f, 0.129f);
        private static readonly Color BgCard = new Color(0.125f, 0.125f, 0.141f);
        private static readonly Color BgCardInset = new Color(0.102f, 0.102f, 0.114f);
        private static readonly Color BgPill = new Color(0.169f, 0.169f, 0.188f);
        private static readonly Color BorderSubtle = new Color(0.180f, 0.180f, 0.204f);
        private static readonly Color AccentBlue = new Color(0.145f, 0.388f, 0.922f);
        private static readonly Color AccentGreen = new Color(0.169f, 0.169f, 0.188f);
        private static readonly Color AccentAmber = new Color(0.169f, 0.169f, 0.188f);
        private static readonly Color AccentPurple = new Color(0.169f, 0.169f, 0.188f);
        private static readonly Color AccentRed = new Color(0.28f, 0.14f, 0.15f);
        private static readonly Color StatusOkDot = new Color(0.133f, 0.773f, 0.369f);
        private static readonly Color StatusErrDot = new Color(0.863f, 0.149f, 0.149f);
        private static readonly Color TextPrimary = new Color(0.957f, 0.957f, 0.965f);
        private static readonly Color TextMuted = new Color(0.631f, 0.631f, 0.667f);

        private static readonly ToolCatalogEntry[] Catalog =
        {
            // 诊断与洞察 (5)
            new ToolCatalogEntry { Name = "stellarnet_inspect_project", Category = "diag", IsWrite = false, DescZh = "全面检查工程中 StellarNet 2.0 协议/模块/房间组件数、当前场景与运行模式", DescEn = "Inspect protocols, modules, room components, active scene and runtime mode", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_diagnose_setup", Category = "diag", IsWrite = false, DescZh = "一键诊断框架接入健康度（代码生成、网络配置、服务端模板）与修复建议", DescEn = "Diagnose framework setup health (codegen, netconfig, server template)", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_list_protocols", Category = "diag", IsWrite = false, DescZh = "列出所有已定义的 [NetMsg] 与 [HttpRoute] 协议、MsgId 与方向", DescEn = "List all [NetMsg] and [HttpRoute] protocol definitions", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_list_modules_components", Category = "diag", IsWrite = false, DescZh = "列出所有 [ServerModule]、[ClientModule] 与 [RoomComponent] 业务组件", DescEn = "List all ServerModule, ClientModule and RoomComponent types", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_list_net_prefabs", Category = "diag", IsWrite = false, DescZh = "列出工程中注册的网络预制体 (Resources/NetPrefabs)", DescEn = "List all registered NetPrefabs in project", DefaultArgsJson = "{}" },

            // 配置读写 (2)
            new ToolCatalogEntry { Name = "stellarnet_get_config", Category = "config", IsWrite = false, DescZh = "读取当前 netconfig.json 与 database_config.json 配置详情", DescEn = "Read active netconfig.json and database_config.json", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_update_config", Category = "config", IsWrite = true, DescZh = "更新网络端口/TickRate/最大连接数或切换 InMemory/MySQL/MongoDB", DescEn = "Update network settings or switch DB provider (InMemory/MySQL/MongoDB)", DefaultArgsJson = "{\"tickRate\":20}" },

            // 全栈脚手架 (5)
            new ToolCatalogEntry { Name = "stellarnet_scaffold_protocol", Category = "scaffold", IsWrite = true, DescZh = "生成强类型零反射 [NetMsg] 协议 C# 脚本", DescEn = "Scaffold strongly-typed [NetMsg] C# protocol script", DefaultArgsJson = "{\"protocolName\":\"C2S_Ping\",\"scope\":\"Room\",\"direction\":\"C2S\"}" },
            new ToolCatalogEntry { Name = "stellarnet_scaffold_module", Category = "scaffold", IsWrite = true, DescZh = "一键生成 Global 业务模块（Shared 协议 + ServerModule + ClientModule）", DescEn = "Scaffold full Global module (Protocol + Server + Client)", DefaultArgsJson = "{\"moduleName\":\"Shop\"}" },
            new ToolCatalogEntry { Name = "stellarnet_scaffold_room_component", Category = "scaffold", IsWrite = true, DescZh = "一键生成房间玩法组件（支持 StateSync 或 Lockstep 模板）", DescEn = "Scaffold RoomComponent pair (StateSync or Lockstep template)", DefaultArgsJson = "{\"featureName\":\"Arena\",\"syncMode\":\"Lockstep\"}" },
            new ToolCatalogEntry { Name = "stellarnet_scaffold_http_endpoint", Category = "scaffold", IsWrite = true, DescZh = "一键生成弱联网 HTTP 接口 DTO、服务端路由与客户端调用代码", DescEn = "Scaffold WeakNet HTTP endpoint DTO, server route and client call", DefaultArgsJson = "{\"endpointName\":\"ClaimReward\",\"route\":\"/api/reward/claim\"}" },
            new ToolCatalogEntry { Name = "stellarnet_scaffold_db_entity", Category = "scaffold", IsWrite = true, DescZh = "一键生成 IEntityDocument 数据库实体与 CAS 乐观锁仓储服务", DescEn = "Scaffold IEntityDocument entity & CAS repository service", DefaultArgsJson = "{\"entityName\":\"PlayerInventory\"}" },

            // 运维与联调 (6)
            new ToolCatalogEntry { Name = "stellarnet_run_codegen", Category = "ops", IsWrite = true, DescZh = "触发静态协议、模块、组件与预制体常量重新生成", DescEn = "Run static protocol, module, component and prefab codegen", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_setup_scene_launcher", Category = "ops", IsWrite = true, DescZh = "为当前场景装配 StellarNetAppManager + KCP/TCP 或打开示例场景", DescEn = "Setup scene launcher or open official sample scene", DefaultArgsJson = "{\"transport\":\"kcp\"}" },
            new ToolCatalogEntry { Name = "stellarnet_multiplay_control", Category = "ops", IsWrite = true, DescZh = "控制同进程 Multi-Play (1 Server + N Clients + 弱网滑条)", DescEn = "Control in-process Multi-Play session & weak-net parameters", DefaultArgsJson = "{\"action\":\"status\"}" },
            new ToolCatalogEntry { Name = "stellarnet_console_server_control", Category = "ops", IsWrite = true, DescZh = "运维纯 C# .NET 8 控制台服（启动 / 状态 / 配置热更 / 推送 Hotfix）", DescEn = "Operate pure C# .NET 8 console server (launch/status/reload/hotfix)", DefaultArgsJson = "{\"action\":\"status\",\"adminPort\":18090}" },
            new ToolCatalogEntry { Name = "stellarnet_export_server", Category = "ops", IsWrite = true, DescZh = "导出独立 .NET 8 服务端工程（含 Dockerfile）或构建多开示例 .exe", DescEn = "Export standalone .NET 8 server or build sample .exe", DefaultArgsJson = "{}" },
            new ToolCatalogEntry { Name = "stellarnet_get_audit_log", Category = "ops", IsWrite = false, DescZh = "获取最近 MCP 工具调用审计日志", DescEn = "Fetch recent MCP tool call audit log", DefaultArgsJson = "{\"limit\":10}" },

            // Resources (4)
            new ToolCatalogEntry { Name = "stellarnet://docs/skill", Category = "resource", IsWrite = false, DescZh = "只读资源：StellarNet 2.0 Master Skill 完整架构与开发规范", DescEn = "Resource: Master Skill guide & architecture rules" },
            new ToolCatalogEntry { Name = "stellarnet://docs/server-db", Category = "resource", IsWrite = false, DescZh = "只读资源：纯 C# 服务端、MySQL/MongoDB 与 HTTP 接入指南", DescEn = "Resource: Pure C# Server, DB & HTTP integration guide" },
            new ToolCatalogEntry { Name = "stellarnet://config/netconfig", Category = "resource", IsWrite = false, DescZh = "只读资源：当前工程运行时 netconfig.json", DescEn = "Resource: Current runtime netconfig.json" },
            new ToolCatalogEntry { Name = "stellarnet://protocols/catalog", Category = "resource", IsWrite = false, DescZh = "只读资源：当前工程全部网络协议与模块目录", DescEn = "Resource: Complete protocol & module catalog" },

            // Prompts (3)
            new ToolCatalogEntry { Name = "build_multiplayer_feature", Category = "prompt", IsWrite = false, DescZh = "专家提示词：从零构建完整多人联机玩法（诊断→脚手架→代码生成→Multi-Play）", DescEn = "Prompt: End-to-end multiplayer feature workflow" },
            new ToolCatalogEntry { Name = "add_http_api_with_db", Category = "prompt", IsWrite = false, DescZh = "专家提示词：新增带 CAS 乐观锁数据库持久化的弱联网 HTTP 接口", DescEn = "Prompt: Add HTTP WeakNet API backed by CAS DB persistence" },
            new ToolCatalogEntry { Name = "deploy_and_hotfix_server", Category = "prompt", IsWrite = false, DescZh = "专家提示词：导出纯 C# 服务端、Docker 部署与零断线热更新闭环", DescEn = "Prompt: Export server, deploy & zero-downtime hotfix workflow" }
        };

        private readonly Action<string, bool> _setBanner;
        private int _subTabIndex; // 0: Tools, 1: AI Config, 2: Permissions, 3: History
        private bool _isChinese = true;
        private string _searchQuery = string.Empty;
        private string _selectedCategory = "all";
        private string _lastTestOutput = string.Empty;
        private string _lastTestTitle = string.Empty;
        private int _configFormatIndex; // 0: Standard MCP JSON, 1: curl test

        private VisualElement _root;
        private VisualElement _topbarHost;
        private VisualElement _subTabBarHost;
        private VisualElement _bodyHost;
        private VisualElement _footerHost;

        public StellarNetMcpPageView(Action<string, bool> setBanner)
        {
            _setBanner = setBanner;
        }

        private string T(string zh, string en) => _isChinese ? zh : en;

        public void Mount(VisualElement container)
        {
            container.Clear();
            _root = new VisualElement();
            _root.style.flexDirection = FlexDirection.Column;
            _root.style.flexGrow = 1f;

            _topbarHost = new VisualElement();
            _subTabBarHost = new VisualElement();
            _bodyHost = new VisualElement();
            _bodyHost.style.flexGrow = 1f;
            _footerHost = new VisualElement();

            _root.Add(_topbarHost);
            _root.Add(_subTabBarHost);
            _root.Add(_bodyHost);
            _root.Add(_footerHost);
            container.Add(_root);

            RebuildAll();
        }

        private void RebuildAll()
        {
            BuildTopbar();
            BuildSubTabBar();
            BuildSubTabBody();
            BuildFooter();
        }

        #region ==================== 1. UnitySkills 风格常驻顶栏 ====================

        private void BuildTopbar()
        {
            _topbarHost.Clear();
            bool running = StellarNetMcpServer.IsRunning;

            var bar = new VisualElement();
            bar.style.flexDirection = FlexDirection.Row;
            bar.style.flexWrap = Wrap.Wrap;
            bar.style.alignItems = Align.Center;
            bar.style.justifyContent = Justify.SpaceBetween;
            bar.style.backgroundColor = BgTopbar;
            bar.style.borderTopLeftRadius = bar.style.borderTopRightRadius = bar.style.borderBottomLeftRadius = bar.style.borderBottomRightRadius = 10f;
            bar.style.borderTopWidth = bar.style.borderBottomWidth = bar.style.borderLeftWidth = bar.style.borderRightWidth = 1f;
            bar.style.borderTopColor = bar.style.borderBottomColor = bar.style.borderLeftColor = bar.style.borderRightColor = BorderSubtle;
            bar.style.paddingTop = 10f;
            bar.style.paddingBottom = 10f;
            bar.style.paddingLeft = 14f;
            bar.style.paddingRight = 14f;
            bar.style.marginBottom = 12f;

            // 左侧：脉冲状态点 + 标题 + Endpoint 胶囊
            var left = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexWrap = Wrap.Wrap } };

            var dot = new VisualElement();
            dot.style.width = 10f;
            dot.style.height = 10f;
            dot.style.borderTopLeftRadius = dot.style.borderTopRightRadius = dot.style.borderBottomLeftRadius = dot.style.borderBottomRightRadius = 5f;
            dot.style.backgroundColor = running ? StatusOkDot : StatusErrDot;
            dot.style.marginRight = 8f;
            left.Add(dot);

            var statusLbl = new Label(running ? T("MCP 运行中", "RUNNING") : T("MCP 已停止", "STOPPED"));
            statusLbl.style.fontSize = 13f;
            statusLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            statusLbl.style.color = TextPrimary;
            statusLbl.style.marginRight = 8f;
            left.Add(statusLbl);

            bool manualMode = StellarNetMcpSettings.UseCustomPort;
            left.Add(CreatePill(
                manualMode ? T("手动端口", "MANUAL") : "AUTO 9900-9909",
                manualMode ? new Color(0.90f, 0.58f, 0.14f, 0.28f) : new Color(0.24f, 0.56f, 0.98f, 0.28f),
                manualMode ? new Color(1.0f, 0.80f, 0.42f) : new Color(0.68f, 0.88f, 1.0f)));

            var urlPill = new Label(StellarNetMcpSettings.EndpointUrl);
            urlPill.style.fontSize = 11.5f;
            urlPill.style.color = new Color(0.78f, 0.88f, 1.00f);
            urlPill.style.backgroundColor = BgPill;
            urlPill.style.paddingTop = 4f;
            urlPill.style.paddingBottom = 4f;
            urlPill.style.paddingLeft = 10f;
            urlPill.style.paddingRight = 10f;
            urlPill.style.borderTopLeftRadius = urlPill.style.borderTopRightRadius = urlPill.style.borderBottomLeftRadius = urlPill.style.borderBottomRightRadius = 6f;
            urlPill.style.marginRight = 6f;
            left.Add(urlPill);

            // 顶栏直达手动端口输入框（可随时改端口或恢复 9900-9909 自动顺延）
            var quickPortField = new IntegerField { value = StellarNetMcpSettings.EffectivePort };
            quickPortField.style.width = 64f;
            quickPortField.style.marginRight = 4f;
            quickPortField.tooltip = T("手动填写 MCP 端口（1024-65535）", "Enter custom MCP port (1024-65535)");
            left.Add(quickPortField);

            left.Add(CreateSmallButton(T("设端口", "Set"), AccentAmber, () =>
            {
                StellarNetMcpSettings.UseCustomPort = true;
                StellarNetMcpSettings.Port = quickPortField.value;
                bool ok = StellarNetMcpServer.Restart();
                Notify(ok ? T("已切换至手动端口: ", "Switched to manual port: ") + StellarNetMcpSettings.EndpointUrl : StellarNetMcpServer.LastError, ok);
                RebuildAll();
            }));

            if (manualMode)
            {
                left.Add(CreateSmallButton(T("自动", "Auto"), BgPill, () =>
                {
                    StellarNetMcpSettings.UseCustomPort = false;
                    bool ok = StellarNetMcpServer.Restart();
                    Notify(ok ? T("已切回自动端口池 (9900-9909): ", "Switched to auto pool (9900-9909): ") + StellarNetMcpSettings.EndpointUrl : StellarNetMcpServer.LastError, ok);
                    RebuildAll();
                }));
            }

            left.Add(CreateSmallButton(T("复制 URL", "Copy URL"), BgPill, () =>
            {
                EditorGUIUtility.systemCopyBuffer = StellarNetMcpSettings.EndpointUrl;
                Notify(T("已复制 MCP 地址: ", "Copied MCP URL: ") + StellarNetMcpSettings.EndpointUrl, true);
            }));

            bar.Add(left);

            // 右侧：Ping 探活 + 启停开关 + 中/英切换
            var right = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexWrap = Wrap.Wrap } };

            right.Add(CreateSmallButton("Ping /health", AccentBlue, PingHealthEndpoint));

            right.Add(CreateSmallButton(
                running ? T("停止服务", "Stop") : T("启动服务", "Start"),
                running ? AccentRed : AccentGreen,
                () =>
                {
                    if (running)
                    {
                        StellarNetMcpServer.Stop();
                        Notify(T("MCP Server 已停止", "MCP Server stopped"), true);
                    }
                    else
                    {
                        bool ok = StellarNetMcpServer.Start();
                        Notify(ok ? T("MCP Server 已启动: ", "MCP Server started: ") + StellarNetMcpSettings.EndpointUrl : StellarNetMcpServer.LastError, ok);
                    }
                    RebuildAll();
                }));

            right.Add(CreateSmallButton(_isChinese ? "EN" : "中文", new Color(0.24f, 0.28f, 0.38f), () =>
            {
                _isChinese = !_isChinese;
                RebuildAll();
            }));

            bar.Add(right);
            _topbarHost.Add(bar);
        }

        private void PingHealthEndpoint()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using (var wc = new WebClient { Encoding = Encoding.UTF8 })
                {
                    string json = wc.DownloadString(StellarNetMcpSettings.HealthUrl);
                    sw.Stop();
                    _lastTestTitle = $"GET {StellarNetMcpSettings.HealthUrl}  ({sw.ElapsedMilliseconds}ms)";
                    _lastTestOutput = json;
                    Notify(T($"MCP 健康检查通过 ({sw.ElapsedMilliseconds}ms)!", $"MCP Health OK ({sw.ElapsedMilliseconds}ms)!"), true);
                    if (_subTabIndex == 0) BuildSubTabBody();
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                Notify(T("MCP 健康检查失败: ", "MCP Health Ping Failed: ") + ex.Message, false);
            }
        }

        #endregion

        #region ==================== 2. 横向底部高亮子标签栏 ====================

        private void BuildSubTabBar()
        {
            _subTabBarHost.Clear();
            var bar = new VisualElement();
            bar.style.flexDirection = FlexDirection.Row;
            bar.style.flexWrap = Wrap.Wrap;
            bar.style.borderBottomWidth = 1f;
            bar.style.borderBottomColor = BorderSubtle;
            bar.style.marginBottom = 14f;

            string[] labels =
            {
                T("工具与技能 (25)", "Tools & Skills (25)"),
                T("AI 客户端配置", "AI Config"),
                T("权限与安全", "Permissions"),
                T("历史与统计", "History & Analytics")
            };

            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                bool active = idx == _subTabIndex;
                var btn = new Button(() =>
                {
                    _subTabIndex = idx;
                    BuildSubTabBar();
                    BuildSubTabBody();
                })
                {
                    text = labels[i]
                };

                btn.style.height = 34f;
                btn.style.paddingLeft = 14f;
                btn.style.paddingRight = 14f;
                btn.style.marginRight = 6f;
                btn.style.backgroundColor = active ? new Color(0.24f, 0.56f, 0.98f, 0.14f) : Color.clear;
                btn.style.color = active ? Color.white : TextMuted;
                btn.style.unityFontStyleAndWeight = active ? FontStyle.Bold : FontStyle.Normal;
                btn.style.borderTopWidth = btn.style.borderLeftWidth = btn.style.borderRightWidth = 0f;
                btn.style.borderBottomWidth = active ? 2.5f : 0f;
                btn.style.borderBottomColor = active ? AccentBlue : Color.clear;
                btn.style.borderTopLeftRadius = btn.style.borderTopRightRadius = 6f;
                btn.style.borderBottomLeftRadius = btn.style.borderBottomRightRadius = 0f;
                bar.Add(btn);
            }

            _subTabBarHost.Add(bar);
        }

        private void BuildSubTabBody()
        {
            _bodyHost.Clear();
            switch (_subTabIndex)
            {
                case 0: BuildToolsAndSkillsTab(); break;
                case 1: BuildAiConfigTab(); break;
                case 2: BuildPermissionsTab(); break;
                case 3: BuildHistoryAndAnalyticsTab(); break;
            }
        }

        #endregion

        #region ==================== Sub-Tab 1: 工具与技能目录 ====================

        private void BuildToolsAndSkillsTab()
        {
            // 搜索框 + 分类筛选胶囊
            var filterCard = CreateCard(null);
            filterCard.style.paddingTop = 10f;
            filterCard.style.paddingBottom = 10f;

            var searchField = new TextField(T("搜索工具 / 资源 / Prompt", "Search Tools / Resources"))
            {
                value = _searchQuery
            };
            searchField.RegisterValueChangedCallback(e =>
            {
                _searchQuery = e.newValue ?? string.Empty;
                BuildSubTabBody();
            });
            filterCard.Add(searchField);

            var chipRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginTop = 8f } };
            (string key, string zh, string en)[] cats =
            {
                ("all", "全部 (25)", "All (25)"),
                ("diag", "诊断 (5)", "Diag (5)"),
                ("scaffold", "脚手架 (5)", "Scaffold (5)"),
                ("ops", "运维与联调 (6)", "Ops (6)"),
                ("config", "配置 (2)", "Config (2)"),
                ("resource", "Resources (4)", "Resources (4)"),
                ("prompt", "Prompts (3)", "Prompts (3)")
            };
            foreach (var c in cats)
            {
                string key = c.key;
                bool active = _selectedCategory == key;
                var chip = CreateSmallButton(T(c.zh, c.en), active ? AccentBlue : BgPill, () =>
                {
                    _selectedCategory = key;
                    BuildSubTabBody();
                });
                chip.style.marginBottom = 4f;
                chipRow.Add(chip);
            }
            filterCard.Add(chipRow);
            _bodyHost.Add(filterCard);

            // 筛选后的卡片列表
            string q = (_searchQuery ?? string.Empty).Trim().ToLowerInvariant();
            int shown = 0;
            for (int i = 0; i < Catalog.Length; i++)
            {
                ToolCatalogEntry entry = Catalog[i];
                if (_selectedCategory != "all" && entry.Category != _selectedCategory) continue;
                if (!string.IsNullOrEmpty(q))
                {
                    bool hit = entry.Name.ToLowerInvariant().Contains(q)
                        || entry.DescZh.ToLowerInvariant().Contains(q)
                        || entry.DescEn.ToLowerInvariant().Contains(q);
                    if (!hit) continue;
                }

                shown++;
                _bodyHost.Add(BuildToolItemCard(entry));
            }

            if (shown == 0)
            {
                var empty = new Label(T("没有匹配的工具或技能，请尝试其他关键词。", "No matching tools or skills found."));
                empty.style.color = TextMuted;
                empty.style.marginTop = 8f;
                _bodyHost.Add(empty);
            }

            // 实时测试输出抽屉
            if (!string.IsNullOrEmpty(_lastTestOutput))
            {
                var outCard = CreateCard(T("最近试跑输出 — ", "Last Test Output — ") + _lastTestTitle);
                var outRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginBottom = 6f } };
                outRow.Add(CreateSmallButton(T("复制 JSON", "Copy Output"), AccentBlue, () =>
                {
                    EditorGUIUtility.systemCopyBuffer = _lastTestOutput;
                    Notify(T("已复制输出结果", "Copied output"), true);
                }));
                outRow.Add(CreateSmallButton(T("收起", "Dismiss"), BgPill, () =>
                {
                    _lastTestOutput = string.Empty;
                    BuildSubTabBody();
                }));
                outCard.Add(outRow);

                string preview = _lastTestOutput.Length > 2600 ? _lastTestOutput.Substring(0, 2600) + "\n... (truncated)" : _lastTestOutput;
                var codeBox = CreateCodeBlock(preview);
                outCard.Add(codeBox);
                _bodyHost.Add(outCard);
            }
        }

        private VisualElement BuildToolItemCard(ToolCatalogEntry entry)
        {
            var card = new VisualElement();
            card.style.flexDirection = FlexDirection.Row;
            card.style.alignItems = Align.Center;
            card.style.justifyContent = Justify.SpaceBetween;
            card.style.backgroundColor = BgCard;
            card.style.borderTopLeftRadius = card.style.borderTopRightRadius = card.style.borderBottomLeftRadius = card.style.borderBottomRightRadius = 8f;
            card.style.borderTopWidth = card.style.borderBottomWidth = card.style.borderLeftWidth = card.style.borderRightWidth = 1f;
            card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor = card.style.borderRightColor = BorderSubtle;
            card.style.paddingTop = 9f;
            card.style.paddingBottom = 9f;
            card.style.paddingLeft = 12f;
            card.style.paddingRight = 12f;
            card.style.marginBottom = 6f;

            var info = new VisualElement { style = { flexGrow = 1f, flexShrink = 1f, marginRight = 10f } };

            var header = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexWrap = Wrap.Wrap } };
            var nameLbl = new Label(entry.Name);
            nameLbl.style.fontSize = 12.5f;
            nameLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            nameLbl.style.color = TextPrimary;
            nameLbl.style.marginRight = 8f;
            header.Add(nameLbl);

            header.Add(CreatePill(entry.Category.ToUpperInvariant(), BgPill, new Color(0.75f, 0.85f, 1f)));

            if (entry.Category != "resource" && entry.Category != "prompt")
            {
                header.Add(CreatePill(
                    entry.IsWrite ? "WRITE" : "READ",
                    entry.IsWrite ? new Color(0.90f, 0.58f, 0.14f, 0.24f) : new Color(0.14f, 0.72f, 0.46f, 0.24f),
                    entry.IsWrite ? new Color(1.0f, 0.78f, 0.40f) : new Color(0.45f, 0.94f, 0.68f)));
            }

            info.Add(header);

            var desc = new Label(T(entry.DescZh, entry.DescEn));
            desc.style.fontSize = 11.5f;
            desc.style.color = TextMuted;
            desc.style.whiteSpace = WhiteSpace.Normal;
            desc.style.marginTop = 3f;
            info.Add(desc);

            card.Add(info);

            // 右侧操作按钮
            var actions = new VisualElement { style = { flexDirection = FlexDirection.Row, flexShrink = 0f } };
            if (entry.Category == "resource")
            {
                actions.Add(CreateSmallButton(T("预览", "Preview"), AccentPurple, () =>
                {
                    _lastTestTitle = entry.Name;
                    _lastTestOutput = StellarNetMcpServer.ReadResourcePreviewForUi(entry.Name);
                    Notify(T("已加载资源预览: ", "Loaded resource: ") + entry.Name, true);
                    BuildSubTabBody();
                }));
            }
            else if (entry.Category == "prompt")
            {
                actions.Add(CreateSmallButton(T("复制名称", "Copy"), BgPill, () =>
                {
                    EditorGUIUtility.systemCopyBuffer = entry.Name;
                    Notify(T("已复制 Prompt 名称: ", "Copied prompt: ") + entry.Name, true);
                }));
            }
            else if (!entry.IsWrite)
            {
                actions.Add(CreateSmallButton(T("试跑", "Run"), AccentBlue, () =>
                {
                    var res = StellarNetMcpServer.InvokeToolForEditorUi(entry.Name, entry.DefaultArgsJson);
                    _lastTestTitle = $"{entry.Name} ({res.ElapsedMs}ms)";
                    _lastTestOutput = res.FormattedJson;
                    Notify(res.Success
                        ? T($"试跑 {entry.Name} 成功 ({res.ElapsedMs}ms)", $"Ran {entry.Name} OK ({res.ElapsedMs}ms)")
                        : T($"试跑 {entry.Name} 被拒绝或出错", $"Run {entry.Name} failed"), res.Success);
                    BuildFooter();
                    BuildSubTabBody();
                }));
            }
            else
            {
                actions.Add(CreateSmallButton(T("复制名", "Copy"), BgPill, () =>
                {
                    EditorGUIUtility.systemCopyBuffer = entry.Name;
                    Notify(T("已复制工具名: ", "Copied tool name: ") + entry.Name, true);
                }));
            }

            card.Add(actions);
            return card;
        }

        #endregion

        #region ==================== Sub-Tab 2: AI 客户端配置 ====================

        private void BuildAiConfigTab()
        {
            var clientsCard = CreateCard(T("一键安装 AI Skills 知识库（含 SKILL.md + 4 份专项实战指南）", "One-Click AI Skills Installer (SKILL.md + 4 Reference Guides)"));

            (string id, string title, Color accent, string hintZh, string hintEn)[] clients =
            {
                ("antigravity", "Antigravity", AccentPurple, "写入 .agent/skills/stellarnet-v2/", "Installs to .agent/skills/stellarnet-v2/"),
                ("claude", "Claude Code", AccentBlue, "写入 .claude/skills/stellarnet-v2/", "Installs to .claude/skills/stellarnet-v2/"),
                ("cursor", "Cursor", AccentGreen, "写入 .cursor/rules/stellarnet-v2.mdc", "Installs to .cursor/rules/stellarnet-v2.mdc"),
                ("codex", "Codex CLI", AccentAmber, "写入 .codex/skills/stellarnet-v2/", "Installs to .codex/skills/stellarnet-v2/")
            };

            foreach (var c in clients)
            {
                bool installed = StellarNetMcpSettings.IsSkillInstalled(c.id);
                string destPath = StellarNetMcpSettings.GetSkillDestinationPath(c.id);

                var row = new VisualElement();
                row.style.flexDirection = FlexDirection.Row;
                row.style.alignItems = Align.Center;
                row.style.justifyContent = Justify.SpaceBetween;
                row.style.backgroundColor = BgCardInset;
                row.style.borderTopLeftRadius = row.style.borderTopRightRadius = row.style.borderBottomLeftRadius = row.style.borderBottomRightRadius = 8f;
                row.style.paddingTop = 10f;
                row.style.paddingBottom = 10f;
                row.style.paddingLeft = 12f;
                row.style.paddingRight = 12f;
                row.style.marginBottom = 8f;

                var left = new VisualElement { style = { flexGrow = 1f, flexShrink = 1f } };
                var titleRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center } };
                var nameLbl = new Label(c.title);
                nameLbl.style.fontSize = 13f;
                nameLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
                nameLbl.style.color = TextPrimary;
                nameLbl.style.marginRight = 8f;
                titleRow.Add(nameLbl);

                titleRow.Add(CreatePill(
                    installed ? T("✓ 已安装", "✓ Installed") : T("未安装", "Not Installed"),
                    installed ? new Color(0.14f, 0.72f, 0.46f, 0.25f) : BgPill,
                    installed ? new Color(0.45f, 0.94f, 0.68f) : TextMuted));
                left.Add(titleRow);

                var subLbl = new Label(T(c.hintZh, c.hintEn));
                subLbl.style.fontSize = 11f;
                subLbl.style.color = TextMuted;
                subLbl.style.marginTop = 2f;
                left.Add(subLbl);
                row.Add(left);

                var btns = new VisualElement { style = { flexDirection = FlexDirection.Row, flexShrink = 0f } };
                string targetId = c.id;
                btns.Add(CreateSmallButton(installed ? T("更新 Skill", "Update") : T("一键安装", "Install"), c.accent, () =>
                {
                    var r = StellarNetMcpSettings.InstallSkillToProject(targetId);
                    Notify(r.Message, r.Success);
                    BuildSubTabBody();
                }));

                if (installed)
                {
                    btns.Add(CreateSmallButton(T("定位文件", "Reveal"), BgPill, () =>
                    {
                        EditorUtility.RevealInFinder(destPath);
                    }));
                }
                row.Add(btns);
                clientsCard.Add(row);
            }
            _bodyHost.Add(clientsCard);

            // MCP Streamable HTTP 配置代码预览卡片
            var cfgCard = CreateCard(T("MCP Streamable HTTP 客户端连接配置", "MCP Streamable HTTP Connection Config"));
            var fmtRow = new VisualElement { style = { flexDirection = FlexDirection.Row, marginBottom = 8f } };
            fmtRow.Add(CreateSmallButton("MCP JSON", _configFormatIndex == 0 ? AccentBlue : BgPill, () => { _configFormatIndex = 0; BuildSubTabBody(); }));
            fmtRow.Add(CreateSmallButton("curl 调试命令", _configFormatIndex == 1 ? AccentBlue : BgPill, () => { _configFormatIndex = 1; BuildSubTabBody(); }));
            cfgCard.Add(fmtRow);

            string snippet = _configFormatIndex == 0
                ? StellarNetMcpSettings.BuildMcpJsonSnippet()
                : StellarNetMcpSettings.BuildCurlTestSnippet();
            cfgCard.Add(CreateCodeBlock(snippet));

            var actRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginTop = 10f } };
            actRow.Add(CreateSmallButton(T("复制配置内容", "Copy Config"), AccentBlue, () =>
            {
                EditorGUIUtility.systemCopyBuffer = snippet;
                Notify(T("已复制到剪贴板!", "Copied to clipboard!"), true);
            }));
            actRow.Add(CreateSmallButton(T("一键写入工程根目录 .mcp.json", "Write .mcp.json to Project"), AccentGreen, () =>
            {
                var r = StellarNetMcpSettings.WriteProjectMcpJson();
                Notify(r.Message, r.Success);
            }));
            cfgCard.Add(actRow);
            _bodyHost.Add(cfgCard);
        }

        #endregion

        #region ==================== Sub-Tab 3: 权限与安全策略 ====================

        private void BuildPermissionsTab()
        {
            // 3 档安全运行模式快捷预设（参考 UnitySkills OperatingMode）
            var presetCard = CreateCard(T("安全运行模式预设 (Security Mode)", "Security Mode Presets"));
            int mode = DetectCurrentSecurityPreset();
            var presetRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap } };

            presetRow.Add(CreatePresetButton(
                T("只读保护 (Read-Only)", "Read-Only Safe"),
                T("仅允许诊断/读取，禁止一切写入", "Read & inspect only; block writes"),
                mode == 0, AccentAmber, () => ApplySecurityPreset(0)));

            presetRow.Add(CreatePresetButton(
                T("标准研发 (Dev Balanced)", "Dev Balanced"),
                T("允许脚手架/代码生成/联调，保护构建导出", "CodeGen, Scaffold & Multi-Play; lock export"),
                mode == 1, AccentBlue, () => ApplySecurityPreset(1)));

            presetRow.Add(CreatePresetButton(
                T("全自动自治 (Full Auto)", "Full Autonomous"),
                T("开放全部 18 个工具，AI 全链路自主开发", "Unlock all 18 tools for autonomous workflow"),
                mode == 2, AccentGreen, () => ApplySecurityPreset(2)));

            presetCard.Add(presetRow);
            _bodyHost.Add(presetCard);

            // 细粒度白名单 + 端口配置（默认 9900~9909 自动顺延，同时支持手动指定端口）
            var detailCard = CreateCard(T("服务监听端口与细粒度权限白名单", "Listener Port & Granular Allowlist"));

            var portHint = new Label(T(
                "默认模式自动在 9900–9909 范围内顺延选择首个空闲端口（9900 被占用则启用 9901...，多开 Unity 零冲突）；勾选下方开关或直接填写端口即可手动固定端口。",
                "Default mode automatically picks the first free port in 9900–9909 (if 9900 is occupied, falls back to 9901...). Enable manual mode below to bind a specific port."));
            portHint.style.fontSize = 11f;
            portHint.style.color = TextMuted;
            portHint.style.whiteSpace = WhiteSpace.Normal;
            portHint.style.marginBottom = 6f;
            detailCard.Add(portHint);

            var customPortToggle = new Toggle(T("手动指定端口 (关闭则自动使用 9900–9909 空闲端口)", "Use Custom Manual Port (unchecked = Auto 9900–9909)"))
            {
                value = StellarNetMcpSettings.UseCustomPort
            };
            detailCard.Add(customPortToggle);

            var portField = new IntegerField(T("手动端口号 (127.0.0.1)", "Manual Port (127.0.0.1)")) { value = StellarNetMcpSettings.Port };
            portField.SetEnabled(StellarNetMcpSettings.UseCustomPort);
            customPortToggle.RegisterValueChangedCallback(e =>
            {
                StellarNetMcpSettings.UseCustomPort = e.newValue;
                portField.SetEnabled(e.newValue);
            });
            detailCard.Add(portField);

            AddPermToggle(detailCard, T("打开 Unity 时自动启动 MCP (AutoStart)", "Auto-Start MCP with Unity Editor"), StellarNetMcpSettings.AutoStart, v => StellarNetMcpSettings.AutoStart = v);
            AddPermToggle(detailCard, T("记录 MCP 审计日志 (AuditLogging)", "Enable Audit Logging"), StellarNetMcpSettings.AuditLoggingEnabled, v => StellarNetMcpSettings.AuditLoggingEnabled = v);
            AddPermToggle(detailCard, T("全局只读保护 (ReadOnlyMode)", "Global Read-Only Mode"), StellarNetMcpSettings.ReadOnlyMode, v => { StellarNetMcpSettings.ReadOnlyMode = v; BuildSubTabBody(); });
            AddPermToggle(detailCard, T("允许触发代码生成 (AllowCodeGen)", "Allow Static Code Generation"), StellarNetMcpSettings.AllowCodeGen, v => StellarNetMcpSettings.AllowCodeGen = v);
            AddPermToggle(detailCard, T("允许生成业务脚手架 (AllowScaffold)", "Allow Code Scaffolding"), StellarNetMcpSettings.AllowScaffold, v => StellarNetMcpSettings.AllowScaffold = v);
            AddPermToggle(detailCard, T("允许修改网络/数据库配置 (AllowConfigWrite)", "Allow Config Write"), StellarNetMcpSettings.AllowConfigWrite, v => StellarNetMcpSettings.AllowConfigWrite = v);
            AddPermToggle(detailCard, T("允许控制 Multi-Play 联调 (AllowMultiPlay)", "Allow Multi-Play Control"), StellarNetMcpSettings.AllowMultiPlay, v => StellarNetMcpSettings.AllowMultiPlay = v);
            AddPermToggle(detailCard, T("允许导出服务端与控制构建 (AllowServerExport)", "Allow Server Export & Build"), StellarNetMcpSettings.AllowServerExport, v => { StellarNetMcpSettings.AllowServerExport = v; StellarNetMcpSettings.AllowBuildAndConsole = v; });

            var btnRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginTop = 10f } };
            btnRow.Add(CreateSmallButton(T("应用端口配置并重启 MCP", "Apply Port & Restart MCP"), AccentGreen, () =>
            {
                StellarNetMcpSettings.UseCustomPort = customPortToggle.value;
                if (customPortToggle.value)
                {
                    StellarNetMcpSettings.Port = portField.value;
                }
                bool ok = StellarNetMcpServer.Restart();
                Notify(ok ? T("MCP 已重启于: ", "MCP restarted at: ") + StellarNetMcpSettings.EndpointUrl : StellarNetMcpServer.LastError, ok);
                RebuildAll();
            }));
            btnRow.Add(CreateSmallButton(T("恢复默认自动端口 (9900–9909)", "Reset to Auto 9900–9909"), AccentBlue, () =>
            {
                StellarNetMcpSettings.UseCustomPort = false;
                bool ok = StellarNetMcpServer.Restart();
                Notify(ok ? T("已恢复自动端口池并启动于: ", "Reset to auto port pool at: ") + StellarNetMcpSettings.EndpointUrl : StellarNetMcpServer.LastError, ok);
                RebuildAll();
            }));
            detailCard.Add(btnRow);
            _bodyHost.Add(detailCard);
        }

        private static int DetectCurrentSecurityPreset()
        {
            if (StellarNetMcpSettings.ReadOnlyMode) return 0;
            if (StellarNetMcpSettings.AllowServerExport && StellarNetMcpSettings.AllowBuildAndConsole) return 2;
            return 1;
        }

        private void ApplySecurityPreset(int preset)
        {
            if (preset == 0)
            {
                StellarNetMcpSettings.ReadOnlyMode = true;
                StellarNetMcpSettings.AllowCodeGen = false;
                StellarNetMcpSettings.AllowScaffold = false;
                StellarNetMcpSettings.AllowConfigWrite = false;
                StellarNetMcpSettings.AllowMultiPlay = false;
                StellarNetMcpSettings.AllowServerExport = false;
                StellarNetMcpSettings.AllowBuildAndConsole = false;
            }
            else if (preset == 1)
            {
                StellarNetMcpSettings.ReadOnlyMode = false;
                StellarNetMcpSettings.AllowCodeGen = true;
                StellarNetMcpSettings.AllowScaffold = true;
                StellarNetMcpSettings.AllowConfigWrite = true;
                StellarNetMcpSettings.AllowMultiPlay = true;
                StellarNetMcpSettings.AllowServerExport = false;
                StellarNetMcpSettings.AllowBuildAndConsole = false;
            }
            else
            {
                StellarNetMcpSettings.ReadOnlyMode = false;
                StellarNetMcpSettings.AllowCodeGen = true;
                StellarNetMcpSettings.AllowScaffold = true;
                StellarNetMcpSettings.AllowConfigWrite = true;
                StellarNetMcpSettings.AllowMultiPlay = true;
                StellarNetMcpSettings.AllowServerExport = true;
                StellarNetMcpSettings.AllowBuildAndConsole = true;
            }

            Notify(T("已切换 MCP 安全策略预设", "Applied MCP security preset"), true);
            BuildSubTabBody();
        }

        private VisualElement CreatePresetButton(string title, string sub, bool active, Color accent, Action onClick)
        {
            var btn = new Button(onClick);
            btn.style.flexGrow = 1f;
            btn.style.minWidth = 175f;
            btn.style.marginRight = 8f;
            btn.style.marginBottom = 6f;
            btn.style.paddingTop = 10f;
            btn.style.paddingBottom = 10f;
            btn.style.paddingLeft = 12f;
            btn.style.paddingRight = 12f;
            btn.style.alignItems = Align.FlexStart;
            btn.style.backgroundColor = active ? new Color(accent.r, accent.g, accent.b, 0.22f) : BgCardInset;
            btn.style.borderTopWidth = btn.style.borderBottomWidth = btn.style.borderLeftWidth = btn.style.borderRightWidth = active ? 1.5f : 1f;
            btn.style.borderTopColor = btn.style.borderBottomColor = btn.style.borderLeftColor = btn.style.borderRightColor = active ? accent : BorderSubtle;
            btn.style.borderTopLeftRadius = btn.style.borderTopRightRadius = btn.style.borderBottomLeftRadius = btn.style.borderBottomRightRadius = 8f;

            var tLbl = new Label(title);
            tLbl.style.fontSize = 12.5f;
            tLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            tLbl.style.color = active ? Color.white : TextPrimary;
            btn.Add(tLbl);

            var sLbl = new Label(sub);
            sLbl.style.fontSize = 10.5f;
            sLbl.style.color = TextMuted;
            sLbl.style.whiteSpace = WhiteSpace.Normal;
            sLbl.style.marginTop = 3f;
            btn.Add(sLbl);

            return btn;
        }

        private static void AddPermToggle(VisualElement parent, string label, bool initial, Action<bool> onChanged)
        {
            var t = new Toggle(label) { value = initial };
            t.style.marginTop = 4f;
            t.RegisterValueChangedCallback(e => onChanged(e.newValue));
            parent.Add(t);
        }

        #endregion

        #region ==================== Sub-Tab 4: 历史与统计 ====================

        private void BuildHistoryAndAnalyticsTab()
        {
            var stats = StellarNetMcpAuditLog.GetStats();
            double successRate = stats.Total > 0 ? (stats.Succeeded * 100.0 / stats.Total) : 100.0;

            // 4 张 KPI 统计卡
            var kpiRow = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap, marginBottom = 12f } };
            kpiRow.Add(CreateKpiCard(T("总调用次数", "Total Calls"), stats.Total.ToString(), AccentBlue));
            kpiRow.Add(CreateKpiCard(T("调用成功率", "Success Rate"), $"{successRate:F0}%", AccentGreen));
            kpiRow.Add(CreateKpiCard(T("平均耗时", "Avg Latency"), $"{stats.AvgMs:F1} ms", AccentPurple));
            kpiRow.Add(CreateKpiCard(T("服务运行时长", "Server Uptime"), FormatUptime(StellarNetMcpServer.UptimeSeconds), AccentAmber));
            _bodyHost.Add(kpiRow);

            // 审计日志列表卡
            var logCard = CreateCard(T("实时 MCP 调用审计日志", "Live MCP Call Audit Log"));
            var toolBar = new VisualElement { style = { flexDirection = FlexDirection.Row, marginBottom = 10f } };
            toolBar.Add(CreateSmallButton(T("刷新日志", "Refresh"), AccentBlue, () => { BuildSubTabBody(); BuildFooter(); }));
            toolBar.Add(CreateSmallButton(T("清空历史", "Clear History"), AccentRed, () =>
            {
                StellarNetMcpAuditLog.Clear();
                Notify(T("已清空 MCP 审计日志", "Cleared MCP audit log"), true);
                BuildSubTabBody();
                BuildFooter();
            }));
            logCard.Add(toolBar);

            var entries = StellarNetMcpAuditLog.GetSnapshot(30);
            if (entries.Count == 0)
            {
                var empty = new Label(T("暂无调用记录。你可以在「工具与技能」页点击「▶ 试跑」或让外部 AI 客户端连接后查看实时记录。", "No calls recorded yet. Click Run on any tool or connect an AI agent."));
                empty.style.color = TextMuted;
                empty.style.whiteSpace = WhiteSpace.Normal;
                logCard.Add(empty);
            }
            else
            {
                foreach (var e in entries)
                {
                    var row = new VisualElement();
                    row.style.flexDirection = FlexDirection.Row;
                    row.style.alignItems = Align.Center;
                    row.style.backgroundColor = BgCardInset;
                    row.style.borderTopLeftRadius = row.style.borderTopRightRadius = row.style.borderBottomLeftRadius = row.style.borderBottomRightRadius = 6f;
                    row.style.paddingTop = 6f;
                    row.style.paddingBottom = 6f;
                    row.style.paddingLeft = 10f;
                    row.style.paddingRight = 10f;
                    row.style.marginBottom = 4f;

                    string statusText = !e.Allowed ? "DENIED" : (e.Success ? "OK" : "ERR");
                    Color pillBg = !e.Allowed
                        ? new Color(0.90f, 0.58f, 0.14f, 0.28f)
                        : (e.Success ? new Color(0.14f, 0.72f, 0.46f, 0.28f) : new Color(0.84f, 0.28f, 0.28f, 0.28f));
                    Color pillFg = !e.Allowed
                        ? new Color(1.0f, 0.78f, 0.40f)
                        : (e.Success ? new Color(0.45f, 0.94f, 0.68f) : new Color(0.98f, 0.56f, 0.52f));

                    row.Add(CreatePill(statusText, pillBg, pillFg));

                    string shortTime = e.TimestampUtc != null && e.TimestampUtc.Length >= 19 ? e.TimestampUtc.Substring(11, 8) : e.TimestampUtc;
                    var textLbl = new Label($"[{shortTime}]  {e.ToolName}  ({e.DurationMs}ms)  —  {e.Summary}");
                    textLbl.style.fontSize = 11f;
                    textLbl.style.color = TextPrimary;
                    textLbl.style.flexShrink = 1f;
                    textLbl.style.whiteSpace = WhiteSpace.Normal;
                    row.Add(textLbl);

                    logCard.Add(row);
                }
            }

            _bodyHost.Add(logCard);
        }

        private static VisualElement CreateKpiCard(string title, string value, Color accent)
        {
            var card = new VisualElement();
            card.style.flexGrow = 1f;
            card.style.minWidth = 130f;
            card.style.backgroundColor = BgCard;
            card.style.borderTopLeftRadius = card.style.borderTopRightRadius = card.style.borderBottomLeftRadius = card.style.borderBottomRightRadius = 8f;
            card.style.borderTopWidth = card.style.borderBottomWidth = card.style.borderLeftWidth = card.style.borderRightWidth = 1f;
            card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor = card.style.borderRightColor = BorderSubtle;
            card.style.borderLeftWidth = 3f;
            card.style.borderLeftColor = accent;
            card.style.paddingTop = 10f;
            card.style.paddingBottom = 10f;
            card.style.paddingLeft = 12f;
            card.style.paddingRight = 12f;
            card.style.marginRight = 8f;
            card.style.marginBottom = 6f;

            var tLbl = new Label(title);
            tLbl.style.fontSize = 11f;
            tLbl.style.color = TextMuted;
            card.Add(tLbl);

            var vLbl = new Label(value);
            vLbl.style.fontSize = 18f;
            vLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            vLbl.style.color = Color.white;
            vLbl.style.marginTop = 2f;
            card.Add(vLbl);

            return card;
        }

        #endregion

        #region ==================== 3. 常驻底栏与 UI 辅助 ====================

        private void BuildFooter()
        {
            _footerHost.Clear();
            var stats = StellarNetMcpAuditLog.GetStats();

            var footer = new VisualElement();
            footer.style.flexDirection = FlexDirection.Row;
            footer.style.justifyContent = Justify.SpaceBetween;
            footer.style.alignItems = Align.Center;
            footer.style.flexWrap = Wrap.Wrap;
            footer.style.borderTopWidth = 1f;
            footer.style.borderTopColor = BorderSubtle;
            footer.style.paddingTop = 8f;
            footer.style.marginTop = 10f;

            var ver = new Label("StellarNet MCP v2.0.3  •  18 Tools · 4 Resources · 3 Prompts");
            ver.style.fontSize = 11f;
            ver.style.color = TextMuted;
            footer.Add(ver);

            string portTag = StellarNetMcpSettings.UseCustomPort
                ? $"{StellarNetMcpSettings.EffectivePort} (Manual)"
                : $"{StellarNetMcpSettings.EffectivePort} (Auto 9900-9909)";
            var pill = CreatePill(
                $"Calls: {stats.Total}  |  Avg: {stats.AvgMs:F1}ms  |  Port: {portTag}",
                BgPill,
                new Color(0.75f, 0.88f, 1f));
            footer.Add(pill);

            _footerHost.Add(footer);
        }

        private static VisualElement CreateCard(string title)
        {
            var card = new VisualElement();
            card.style.backgroundColor = BgCard;
            card.style.borderTopLeftRadius = card.style.borderTopRightRadius = card.style.borderBottomLeftRadius = card.style.borderBottomRightRadius = 10f;
            card.style.borderTopWidth = card.style.borderBottomWidth = card.style.borderLeftWidth = card.style.borderRightWidth = 1f;
            card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor = card.style.borderRightColor = BorderSubtle;
            card.style.paddingTop = 12f;
            card.style.paddingBottom = 12f;
            card.style.paddingLeft = 14f;
            card.style.paddingRight = 14f;
            card.style.marginBottom = 12f;

            if (!string.IsNullOrEmpty(title))
            {
                var t = new Label(title);
                t.style.fontSize = 13.5f;
                t.style.unityFontStyleAndWeight = FontStyle.Bold;
                t.style.color = Color.white;
                t.style.marginBottom = 10f;
                card.Add(t);
            }
            return card;
        }

        private static VisualElement CreateCodeBlock(string code)
        {
            var box = new VisualElement();
            box.style.backgroundColor = new Color(0.06f, 0.08f, 0.11f);
            box.style.borderTopLeftRadius = box.style.borderTopRightRadius = box.style.borderBottomLeftRadius = box.style.borderBottomRightRadius = 6f;
            box.style.borderTopWidth = box.style.borderBottomWidth = box.style.borderLeftWidth = box.style.borderRightWidth = 1f;
            box.style.borderTopColor = box.style.borderBottomColor = box.style.borderLeftColor = box.style.borderRightColor = BorderSubtle;
            box.style.paddingTop = 8f;
            box.style.paddingBottom = 8f;
            box.style.paddingLeft = 10f;
            box.style.paddingRight = 10f;

            var lbl = new Label(code);
            lbl.style.fontSize = 11f;
            lbl.style.color = new Color(0.76f, 0.90f, 0.80f);
            lbl.style.whiteSpace = WhiteSpace.Normal;
            box.Add(lbl);
            return box;
        }

        private static Button CreateSmallButton(string text, Color bg, Action onClick)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = 26f;
            btn.style.paddingLeft = 10f;
            btn.style.paddingRight = 10f;
            btn.style.marginRight = 6f;
            btn.style.backgroundColor = bg;
            btn.style.color = Color.white;
            btn.style.fontSize = 11.5f;
            btn.style.unityFontStyleAndWeight = FontStyle.Bold;
            btn.style.borderTopWidth = btn.style.borderBottomWidth = btn.style.borderLeftWidth = btn.style.borderRightWidth = 1f;
            btn.style.borderTopColor = btn.style.borderBottomColor = btn.style.borderLeftColor = btn.style.borderRightColor = new Color(0.245f, 0.245f, 0.275f);
            btn.style.borderTopLeftRadius = btn.style.borderTopRightRadius = btn.style.borderBottomLeftRadius = btn.style.borderBottomRightRadius = 5f;
            return btn;
        }

        private static Label CreatePill(string text, Color bg, Color fg)
        {
            var l = new Label(text);
            l.style.fontSize = 10.5f;
            l.style.unityFontStyleAndWeight = FontStyle.Bold;
            l.style.color = fg;
            l.style.backgroundColor = bg;
            l.style.paddingTop = 2f;
            l.style.paddingBottom = 2f;
            l.style.paddingLeft = 7f;
            l.style.paddingRight = 7f;
            l.style.marginRight = 6f;
            l.style.borderTopLeftRadius = l.style.borderTopRightRadius = l.style.borderBottomLeftRadius = l.style.borderBottomRightRadius = 8f;
            return l;
        }

        private static string FormatUptime(double sec)
        {
            int s = Mathf.Max(0, Mathf.FloorToInt((float)sec));
            int h = s / 3600;
            int m = (s % 3600) / 60;
            int rem = s % 60;
            return h > 0 ? $"{h}h {m:D2}m" : $"{m:D2}m {rem:D2}s";
        }

        private void Notify(string msg, bool ok) => _setBanner?.Invoke(msg, ok);

        #endregion
    }
}
#endif
