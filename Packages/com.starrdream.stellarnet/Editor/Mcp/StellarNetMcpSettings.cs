#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace StellarNet.Lite.Editor.Mcp
{
    /// <summary>
    /// StellarNet MCP 持久化配置与细粒度权限白名单（仿 UnitySkills 设置体验）。
    /// </summary>
    public static class StellarNetMcpSettings
    {
        private const string Prefix = "StellarNet.Mcp.";
        public const int DefaultPortRangeStart = 9900;
        public const int DefaultPortRangeEnd = 9909;

        public static bool AutoStart
        {
            get => EditorPrefs.GetBool(Prefix + "AutoStart", true);
            set => EditorPrefs.SetBool(Prefix + "AutoStart", value);
        }

        /// <summary>
        /// false（默认）：按 9900~9909 顺序自动挑选空闲端口（9900 被占用自动顺延 9901...）；
        /// true：严格使用用户手动指定的 Port 端口。
        /// </summary>
        public static bool UseCustomPort
        {
            get => EditorPrefs.GetBool(Prefix + "UseCustomPort", false);
            set => EditorPrefs.SetBool(Prefix + "UseCustomPort", value);
        }

        public static int Port
        {
            get => Mathf.Clamp(EditorPrefs.GetInt(Prefix + "CustomPort", DefaultPortRangeStart), 1024, 65535);
            set => EditorPrefs.SetInt(Prefix + "CustomPort", Mathf.Clamp(value, 1024, 65535));
        }

        public static int EffectivePort
        {
            get
            {
                if (StellarNetMcpServer.IsRunning && StellarNetMcpServer.ActivePort > 0)
                {
                    return StellarNetMcpServer.ActivePort;
                }
                return UseCustomPort ? Port : DefaultPortRangeStart;
            }
        }

        public static bool ReadOnlyMode
        {
            get => EditorPrefs.GetBool(Prefix + "ReadOnlyMode", false);
            set => EditorPrefs.SetBool(Prefix + "ReadOnlyMode", value);
        }

        public static bool AllowCodeGen
        {
            get => EditorPrefs.GetBool(Prefix + "AllowCodeGen", true);
            set => EditorPrefs.SetBool(Prefix + "AllowCodeGen", value);
        }

        public static bool AllowScaffold
        {
            get => EditorPrefs.GetBool(Prefix + "AllowScaffold", true);
            set => EditorPrefs.SetBool(Prefix + "AllowScaffold", value);
        }

        public static bool AllowConfigWrite
        {
            get => EditorPrefs.GetBool(Prefix + "AllowConfigWrite", true);
            set => EditorPrefs.SetBool(Prefix + "AllowConfigWrite", value);
        }

        public static bool AllowMultiPlay
        {
            get => EditorPrefs.GetBool(Prefix + "AllowMultiPlay", true);
            set => EditorPrefs.SetBool(Prefix + "AllowMultiPlay", value);
        }

        public static bool AllowServerExport
        {
            get => EditorPrefs.GetBool(Prefix + "AllowServerExport", true);
            set => EditorPrefs.SetBool(Prefix + "AllowServerExport", value);
        }

        public static bool AllowBuildAndConsole
        {
            get => EditorPrefs.GetBool(Prefix + "AllowBuildAndConsole", true);
            set => EditorPrefs.SetBool(Prefix + "AllowBuildAndConsole", value);
        }

        public static bool AuditLoggingEnabled
        {
            get => EditorPrefs.GetBool(Prefix + "AuditLoggingEnabled", true);
            set => EditorPrefs.SetBool(Prefix + "AuditLoggingEnabled", value);
        }

        public static string EndpointUrl => $"http://127.0.0.1:{EffectivePort}/mcp";
        public static string HealthUrl => $"http://127.0.0.1:{EffectivePort}/health";

        /// <summary>
        /// 返回指定 AI 客户端在当前 Unity 工程中的 Skill 目标完整路径。
        /// </summary>
        public static string GetSkillDestinationPath(string targetClient)
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string relativeDest;
            switch ((targetClient ?? string.Empty).ToLowerInvariant())
            {
                case "antigravity":
                    relativeDest = Path.Combine(".agent", "skills", "stellarnet-v2", "SKILL.md");
                    break;
                case "claude":
                    relativeDest = Path.Combine(".claude", "skills", "stellarnet-v2", "SKILL.md");
                    break;
                case "cursor":
                    relativeDest = Path.Combine(".cursor", "rules", "stellarnet-v2.mdc");
                    break;
                default:
                    relativeDest = Path.Combine(".codex", "skills", "stellarnet-v2", "SKILL.md");
                    break;
            }
            return Path.Combine(projectRoot, relativeDest);
        }

        public static bool IsSkillInstalled(string targetClient)
        {
            string path = GetSkillDestinationPath(targetClient);
            return File.Exists(path);
        }

        /// <summary>
        /// 生成标准 MCP 客户端配置 JSON 片段（兼容 Antigravity / Claude Code / Cursor / Codex）。
        /// </summary>
        public static string BuildMcpJsonSnippet()
        {
            return "{\n" +
                   "  \"mcpServers\": {\n" +
                   "    \"stellarnet\": {\n" +
                   $"      \"url\": \"{EndpointUrl}\",\n" +
                   "      \"transport\": \"streamable-http\"\n" +
                   "    }\n" +
                   "  }\n" +
                   "}";
        }

        public static string BuildCurlTestSnippet()
        {
            return $"curl -s {HealthUrl}\n\n" +
                   $"curl -s -X POST {EndpointUrl} \\\n" +
                   "  -H \"Content-Type: application/json\" \\\n" +
                   "  -d '{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}'";
        }

        /// <summary>
        /// 一键写入或合并 .mcp.json 到当前 Unity 工程根目录，方便 Claude Code / Cursor 自动发现。
        /// </summary>
        public static (bool Success, string Message) WriteProjectMcpJson()
        {
            try
            {
                string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string mcpFile = Path.Combine(projectRoot, ".mcp.json");
                File.WriteAllText(mcpFile, BuildMcpJsonSnippet(), new UTF8Encoding(false));
                return (true, $"已写入项目 MCP 配置: {mcpFile}");
            }
            catch (Exception ex)
            {
                return (false, "写入 .mcp.json 失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 一键将包内 Skills~/SKILL.md 安装到当前 Unity 工程指定 AI 客户端技能目录。
        /// </summary>
        public static (bool Success, string Message) InstallSkillToProject(string targetClient)
        {
            string pkgRoot = ServerExport.ServerExporter.ResolvePackageRootPath();
            string srcSkill = Path.Combine(pkgRoot, "Skills~", "SKILL.md");
            if (!File.Exists(srcSkill))
            {
                return (false, $"未找到技能模板文件: {srcSkill}");
            }

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string relativeDest;
            switch ((targetClient ?? string.Empty).ToLowerInvariant())
            {
                case "antigravity":
                    relativeDest = Path.Combine(".agent", "skills", "stellarnet-v2", "SKILL.md");
                    break;
                case "claude":
                    relativeDest = Path.Combine(".claude", "skills", "stellarnet-v2", "SKILL.md");
                    break;
                case "cursor":
                    relativeDest = Path.Combine(".cursor", "rules", "stellarnet-v2.mdc");
                    break;
                default:
                    relativeDest = Path.Combine(".codex", "skills", "stellarnet-v2", "SKILL.md");
                    break;
            }

            try
            {
                string destPath = Path.Combine(projectRoot, relativeDest);
                string destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                File.Copy(srcSkill, destPath, true);

                // 同时复制 references/ 下的全部进阶指南，让 AI 掌握完整开发知识库
                string srcRefs = Path.Combine(pkgRoot, "Skills~", "references");
                int refCount = 0;
                if (Directory.Exists(srcRefs) && !destPath.EndsWith(".mdc", StringComparison.OrdinalIgnoreCase))
                {
                    string destRefs = Path.Combine(destDir, "references");
                    Directory.CreateDirectory(destRefs);
                    foreach (string rf in Directory.GetFiles(srcRefs, "*.md"))
                    {
                        File.Copy(rf, Path.Combine(destRefs, Path.GetFileName(rf)), true);
                        refCount++;
                    }
                }

                return (true, $"已安装 StellarNet 2.0 完整 Skill 包 (SKILL.md + {refCount} 份专项指南) 至: {destPath}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }
    }

    /// <summary>
    /// 单条 MCP 调用审计记录。
    /// </summary>
    public sealed class McpAuditEntry
    {
        public string TimestampUtc;
        public string ToolName;
        public bool Allowed;
        public bool Success;
        public long DurationMs;
        public string Summary;
    }

    /// <summary>
    /// 线程安全的 MCP 审计日志环形缓冲区。
    /// </summary>
    public static class StellarNetMcpAuditLog
    {
        private const int MaxEntries = 200;
        private static readonly object LockObj = new object();
        private static readonly List<McpAuditEntry> Entries = new List<McpAuditEntry>(MaxEntries);

        public static void Record(string toolName, bool allowed, bool success, long durationMs, string summary)
        {
            if (!StellarNetMcpSettings.AuditLoggingEnabled) return;

            lock (LockObj)
            {
                Entries.Add(new McpAuditEntry
                {
                    TimestampUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    ToolName = toolName ?? string.Empty,
                    Allowed = allowed,
                    Success = success,
                    DurationMs = durationMs,
                    Summary = summary ?? string.Empty
                });

                if (Entries.Count > MaxEntries)
                {
                    Entries.RemoveAt(0);
                }
            }
        }

        public static List<McpAuditEntry> GetSnapshot(int limit = 50)
        {
            lock (LockObj)
            {
                int count = Math.Min(Math.Max(1, limit), Entries.Count);
                int start = Entries.Count - count;
                var list = new List<McpAuditEntry>(count);
                for (int i = Entries.Count - 1; i >= start; i--)
                {
                    list.Add(Entries[i]);
                }

                return list;
            }
        }

        public static void Clear()
        {
            lock (LockObj)
            {
                Entries.Clear();
            }
        }

        public static (int Total, int Succeeded, int Denied, int Failed, double AvgMs) GetStats()
        {
            lock (LockObj)
            {
                int total = Entries.Count;
                if (total == 0) return (0, 0, 0, 0, 0.0);
                int ok = 0, denied = 0, failed = 0;
                long sumMs = 0;
                for (int i = 0; i < Entries.Count; i++)
                {
                    McpAuditEntry e = Entries[i];
                    sumMs += e.DurationMs;
                    if (!e.Allowed) denied++;
                    else if (e.Success) ok++;
                    else failed++;
                }
                return (total, ok, denied, failed, sumMs / (double)total);
            }
        }
    }
}
#endif
