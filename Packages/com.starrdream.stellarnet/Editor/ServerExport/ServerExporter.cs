#if UNITY_EDITOR
using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using StellarNet.Lite.Shared.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace StellarNet.Lite.Editor.ServerExport
{
    /// <summary>
    /// 服务端导出结果。
    /// </summary>
    public sealed class ServerExportResult
    {
        public bool Success;
        public string OutputDirectory;
        public string Message;
    }

    /// <summary>
    /// .NET 8 独立无头服务端导出器与热更推送工具。
    /// 将 UPM 包内纯 C# Runtime(Shared/Server/Transports) + ServerTemplate~ 导出为可独立构建和 Docker 部署的 .NET 8 工程，
    /// 并支持通过 Admin HTTP 接口向运行中的无头服务端一键推送 Hotfix DLL 与配置热更。
    /// </summary>
    public static class ServerExporter
    {
        private const string PackageName = "com.starrdream.stellarnet";

        [MenuItem("StellarNetLite/导出 .NET 8 无头服务端", false, 7)]
        public static void ExportWithFolderPicker()
        {
            string defaultDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Build", "StellarNetServer"));
            string selected = EditorUtility.SaveFolderPanel("选择 .NET 8 无头服务端导出目录", defaultDir, "StellarNetServer");
            if (string.IsNullOrEmpty(selected))
            {
                return;
            }

            ServerExportResult result = ExportServerProject(selected);
            if (result.Success)
            {
                EditorUtility.DisplayDialog("导出成功", $"已导出 .NET 8 无头服务端工程至:\n{result.OutputDirectory}\n\n可执行:\ndotnet run --project ServerHost/StellarNet.ServerHost.csproj", "确定");
            }
            else
            {
                EditorUtility.DisplayDialog("导出失败", result.Message, "确定");
            }
        }

        /// <summary>
        /// 导出独立可构建的 .NET 8 服务端工程目录（可供 Editor UI 与 MCP 直接调用）。
        /// </summary>
        public static ServerExportResult ExportServerProject(string outputDirectory)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new ServerExportResult { Success = false, Message = "导出目录为空" };
            }

            string packageRoot = ResolvePackageRootPath();
            if (string.IsNullOrEmpty(packageRoot) || !Directory.Exists(packageRoot))
            {
                return new ServerExportResult { Success = false, Message = $"无法定位 UPM 包根目录 ({PackageName})" };
            }

            string templateRoot = Path.Combine(packageRoot, "ServerTemplate~");
            if (!Directory.Exists(templateRoot))
            {
                return new ServerExportResult { Success = false, Message = $"未找到服务端模板目录: {templateRoot}" };
            }

            try
            {
                string destRoot = Path.GetFullPath(outputDirectory);
                Directory.CreateDirectory(destRoot);

                // 1. 拷贝纯 C# 运行时源码（Shared / Server / Transports）
                string destRuntime = Path.Combine(destRoot, "Runtime");
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Shared"), Path.Combine(destRuntime, "Shared"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Server"), Path.Combine(destRuntime, "Server"));
                CopyDirectoryFiltered(Path.Combine(packageRoot, "Runtime", "Transports"), Path.Combine(destRuntime, "Transports"));

                // 2. 拷贝 ServerHost、ServerHotfix、PersistenceProviders、Dockerfile
                CopyDirectoryFiltered(Path.Combine(templateRoot, "ServerHost"), Path.Combine(destRoot, "ServerHost"));
                CopyDirectoryFiltered(Path.Combine(templateRoot, "ServerHotfix"), Path.Combine(destRoot, "ServerHotfix"));
                CopyDirectoryFiltered(Path.Combine(templateRoot, "PersistenceProviders"), Path.Combine(destRoot, "PersistenceProviders"));

                string dockerSrc = Path.Combine(templateRoot, "Dockerfile");
                if (File.Exists(dockerSrc))
                {
                    File.Copy(dockerSrc, Path.Combine(destRoot, "Dockerfile"), true);
                }

                // 3. 调整导出后的 ServerHost.csproj 相对路径为导出目录结构 (..\Runtime\...)
                string exportedHostCsproj = Path.Combine(destRoot, "ServerHost", "StellarNet.ServerHost.csproj");
                if (File.Exists(exportedHostCsproj))
                {
                    string csprojText = File.ReadAllText(exportedHostCsproj, Encoding.UTF8);
                    csprojText = csprojText.Replace(@"..\..\Runtime\", @"..\Runtime\");
                    File.WriteAllText(exportedHostCsproj, csprojText, Encoding.UTF8);
                }

                // 4. 拷贝运行时配置（优先使用当前 Unity 工程的 Assets/StreamingAssets/NetConfig）
                string destConfig = Path.Combine(destRoot, "Config");
                string projectConfig = Path.Combine(Application.streamingAssetsPath, "NetConfig");
                if (Directory.Exists(projectConfig))
                {
                    CopyDirectoryFiltered(projectConfig, destConfig);
                }
                else if (Directory.Exists(Path.Combine(templateRoot, "Config")))
                {
                    CopyDirectoryFiltered(Path.Combine(templateRoot, "Config"), destConfig);
                }

                // 5. 生成快捷启动脚本
                string runScript = "@echo off\r\ndotnet run --project ServerHost\\StellarNet.ServerHost.csproj -- --transport kcp --config-dir Config --admin-port 18090\r\n";
                File.WriteAllText(Path.Combine(destRoot, "run-server.bat"), runScript, Encoding.UTF8);

                NetLogger.LogInfo("ServerExporter", $"成功导出 .NET 8 无头服务端至: {destRoot}");
                return new ServerExportResult
                {
                    Success = true,
                    OutputDirectory = destRoot,
                    Message = "导出成功"
                };
            }
            catch (Exception ex)
            {
                NetLogger.LogError("ServerExporter", $"导出服务端失败: {ex.Message}");
                return new ServerExportResult { Success = false, Message = ex.Message };
            }
        }

        /// <summary>
        /// 向运行中的 .NET 8 无头服务端推送热更新 DLL 字节流（零断线热切）。
        /// </summary>
        public static async Task<(bool Success, string ResponseBody)> PushHotfixDllAsync(string adminBaseUrl, string dllPath)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                return (false, $"热更 DLL 不存在: {dllPath}");
            }

            try
            {
                string url = $"{adminBaseUrl.TrimEnd('/')}/admin/hotfix?name={Uri.EscapeDataString(Path.GetFileNameWithoutExtension(dllPath))}";
                byte[] bytes = File.ReadAllBytes(dllPath);
                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                using (var content = new ByteArrayContent(bytes))
                {
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    HttpResponseMessage resp = await client.PostAsync(url, content);
                    string body = await resp.Content.ReadAsStringAsync();
                    return (resp.IsSuccessStatusCode, body);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// 触发运行中的 .NET 8 服务端立即重载配置文件。
        /// </summary>
        public static async Task<(bool Success, string ResponseBody)> TriggerConfigReloadAsync(string adminBaseUrl)
        {
            try
            {
                string url = $"{adminBaseUrl.TrimEnd('/')}/admin/reload-config";
                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
                {
                    HttpResponseMessage resp = await client.PostAsync(url, new StringContent("{}", Encoding.UTF8, "application/json"));
                    string body = await resp.Content.ReadAsStringAsync();
                    return (resp.IsSuccessStatusCode, body);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public static string ResolvePackageRootPath()
        {
            UnityEditor.PackageManager.PackageInfo info =
                UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ServerExporter).Assembly);
            if (info != null && !string.IsNullOrEmpty(info.resolvedPath))
            {
                return info.resolvedPath;
            }

            string fallback = Path.GetFullPath($"Packages/{PackageName}");
            return Directory.Exists(fallback) ? fallback : string.Empty;
        }

        private static void CopyDirectoryFiltered(string sourceDir, string destDir)
        {
            if (!Directory.Exists(sourceDir)) return;
            Directory.CreateDirectory(destDir);

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".meta", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".asmdef", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string name = Path.GetFileName(subDir);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CopyDirectoryFiltered(subDir, Path.Combine(destDir, name));
            }
        }
    }
}
#endif
