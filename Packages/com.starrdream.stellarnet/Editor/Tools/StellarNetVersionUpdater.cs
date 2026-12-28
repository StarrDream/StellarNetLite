#if UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using Newtonsoft.Json.Linq;
using StellarNet.Lite.Editor.ServerExport;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using UnityEngine.Networking;

namespace StellarNet.Lite.Editor.Tools
{
    /// <summary>
    /// StellarNet Lite 2.0 GitHub 版本检查与 Unity 内一键自更新服务（参考 UnitySkills 设计）。
    /// 支持：
    /// 1) 打开 Control Center 时自动后台检查 GitHub 最新 Tag / v2 分支版本（6 小时缓存，零卡顿）；
    /// 2) 点击按钮手动强制检查，优先读 GitHub Tags API，限流时自动回退 raw package.json；
    /// 3) 智能识别当前安装方式（UPM Git URL / 本地 file: Git 仓库），支持在 Unity 内一键更新 GitHub 版本。
    /// </summary>
    public static class StellarNetVersionUpdater
    {
        public enum InstallSourceKind
        {
            GitUrl,
            LocalFileGitRepo,
            LocalFileNoGit,
            Other
        }

        public sealed class RemoteVersionInfo
        {
            public string Version;
            public string TagName;
            public string ReleaseUrl;
            public string SourceLabel;
        }

        public const string PackageName = "com.starrdream.stellarnet";
        public const string RepoOwner = "StarrDream";
        public const string RepoName = "StellarNetLite";
        public const string DefaultBranch = "v2";
        public const string GitUpmBaseUrl = "https://github.com/StarrDream/StellarNetLite.git?path=/Packages/com.starrdream.stellarnet";

        private const string GitHubTagsApi = "https://api.github.com/repos/StarrDream/StellarNetLite/tags?per_page=15";
        private const string RawPackageJsonUrl = "https://raw.githubusercontent.com/StarrDream/StellarNetLite/v2/Packages/com.starrdream.stellarnet/package.json";
        private const string ReleaseTagUrlPrefix = "https://github.com/StarrDream/StellarNetLite/releases/tag/";
        private const string BranchPageUrl = "https://github.com/StarrDream/StellarNetLite/tree/v2";

        private const string PrefAutoCheck = "StellarNet.Update.AutoCheck";
        private const string PrefCachedVersion = "StellarNet.Update.CachedVersion";
        private const string PrefCachedTag = "StellarNet.Update.CachedTag";
        private const string PrefCachedUrl = "StellarNet.Update.CachedUrl";
        private const string PrefLastCheckUtc = "StellarNet.Update.LastCheckUtc";
        private const string PrefDismissedVersion = "StellarNet.Update.DismissedVersion";

        private static readonly TimeSpan AutoCheckCacheDuration = TimeSpan.FromHours(6);

        private static UnityWebRequest _activeRequest;
        private static AddRequest _activeUpmAddRequest;
        private static Action<bool, string> _activeUpdateCallback;
        private static string _cachedLocalVersion;
        private static RemoteVersionInfo _latestRemote;

        public static bool IsChecking => _activeRequest != null;
        public static bool IsUpdating => _activeUpmAddRequest != null;
        public static bool LastCheckSucceeded { get; private set; }
        public static string LastCheckError { get; private set; } = string.Empty;
        public static RemoteVersionInfo LatestRemote => _latestRemote;

        public static event Action OnStateChanged;

        public static bool AutoCheckEnabled
        {
            get => EditorPrefs.GetBool(PrefAutoCheck, true);
            set => EditorPrefs.SetBool(PrefAutoCheck, value);
        }

        static StellarNetVersionUpdater()
        {
            LoadCachedRemote();
            AssemblyReloadEvents.beforeAssemblyReload += CancelPending;
            EditorApplication.quitting += CancelPending;
        }

        /// <summary>
        /// 动态读取当前已安装包的 package.json 版本号。
        /// </summary>
        public static string GetInstalledVersion()
        {
            if (!string.IsNullOrEmpty(_cachedLocalVersion)) return _cachedLocalVersion;
            try
            {
                string pkgRoot = ServerExporter.ResolvePackageRootPath();
                string pkgJson = Path.Combine(pkgRoot, "package.json");
                if (File.Exists(pkgJson))
                {
                    var obj = JObject.Parse(File.ReadAllText(pkgJson));
                    string v = obj["version"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        _cachedLocalVersion = NormalizeVersion(v);
                        return _cachedLocalVersion;
                    }
                }
            }
            catch { }
            return "2.0.2";
        }

        /// <summary>
        /// 当前是否检测到比本地更新的 GitHub 版本（且未被用户忽略）。
        /// </summary>
        public static bool HasAvailableUpdate
        {
            get
            {
                if (_latestRemote == null || string.IsNullOrWhiteSpace(_latestRemote.Version)) return false;
                string dismissed = EditorPrefs.GetString(PrefDismissedVersion, string.Empty);
                if (!string.IsNullOrEmpty(dismissed) && string.Equals(dismissed, _latestRemote.Version, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return CompareSemVer(_latestRemote.Version, GetInstalledVersion()) > 0;
            }
        }

        /// <summary>
        /// 检查 GitHub 最新版本（force=false 时遵守 6 小时自动缓存；force=true 为点击按钮立即检查）。
        /// </summary>
        public static void CheckForUpdates(bool force = false, Action<bool, string> onCompleted = null)
        {
            if (!force && !AutoCheckEnabled) return;
            if (_activeRequest != null) return;

            if (!force && _latestRemote != null && IsWithinCacheWindow())
            {
                OnStateChanged?.Invoke();
                onCompleted?.Invoke(true, BuildCheckSummary());
                return;
            }

            if (force)
            {
                // 手动检查时重置忽略记录，让用户能重新看到新版本提示
                EditorPrefs.DeleteKey(PrefDismissedVersion);
            }

            SendTagsRequest(onCompleted);
        }

        public static void DismissLatest()
        {
            if (_latestRemote == null || string.IsNullOrWhiteSpace(_latestRemote.Version)) return;
            EditorPrefs.SetString(PrefDismissedVersion, _latestRemote.Version);
            OnStateChanged?.Invoke();
        }

        /// <summary>
        /// 检测当前 Unity 工程中 StellarNet Lite 的安装来源（Git URL / 本地 file: Git 仓库等）。
        /// </summary>
        public static (InstallSourceKind Kind, string RawSpec, string LocalRepoRoot) DetectInstallSource()
        {
            try
            {
                string manifestPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Packages", "manifest.json"));
                if (File.Exists(manifestPath))
                {
                    var obj = JObject.Parse(File.ReadAllText(manifestPath));
                    string spec = obj["dependencies"]?[PackageName]?.Value<string>() ?? string.Empty;
                    if (spec.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || spec.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        || spec.StartsWith("git+", StringComparison.OrdinalIgnoreCase)
                        || spec.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
                    {
                        return (InstallSourceKind.GitUrl, spec, string.Empty);
                    }

                    if (spec.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    {
                        string localPkg = spec.Substring(5);
                        if (!Path.IsPathRooted(localPkg))
                        {
                            localPkg = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifestPath) ?? string.Empty, localPkg));
                        }
                        string gitRoot = FindGitRoot(localPkg);
                        return !string.IsNullOrEmpty(gitRoot)
                            ? (InstallSourceKind.LocalFileGitRepo, spec, gitRoot)
                            : (InstallSourceKind.LocalFileNoGit, spec, localPkg);
                    }
                }
            }
            catch { }
            return (InstallSourceKind.Other, string.Empty, string.Empty);
        }

        /// <summary>
        /// 在 Unity 内直接通过 UPM Client.Add 从 GitHub 更新到指定 Tag 或 v2 最新分支。
        /// </summary>
        public static void UpdateViaUpmGitUrl(string targetRef, Action<bool, string> onCompleted)
        {
            if (_activeUpmAddRequest != null)
            {
                onCompleted?.Invoke(false, "正在执行更新中，请稍候...");
                return;
            }

            string gitRef = string.IsNullOrWhiteSpace(targetRef) ? DefaultBranch : targetRef.Trim();
            string packageUrl = $"{GitUpmBaseUrl}#{gitRef}";

            try
            {
                _activeUpdateCallback = onCompleted;
                _activeUpmAddRequest = UnityEditor.PackageManager.Client.Add(packageUrl);
                EditorApplication.update += PollUpmAddRequest;
                OnStateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                _activeUpmAddRequest = null;
                _activeUpdateCallback = null;
                OnStateChanged?.Invoke();
                onCompleted?.Invoke(false, "启动 UPM 更新失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 当本地以 file: 方式链接本地 Git 克隆仓库时，安全执行 fast-forward pull 同步 GitHub 最新代码。
        /// </summary>
        public static (bool Success, string Message) PullLocalGitRepo(string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            {
                return (false, "未找到有效的本地 Git 仓库目录。");
            }

            var status = RunGit(repoRoot, "status --porcelain");
            if (!status.Success)
            {
                return (false, "检查本地 Git 状态失败: " + status.Output);
            }
            if (!string.IsNullOrWhiteSpace(status.Output))
            {
                return (false, "本地仓库存在未提交改动，为防覆盖已中止自动拉取；请先提交/暂存，或改用 GitHub UPM 地址更新。");
            }

            var fetch = RunGit(repoRoot, $"fetch origin {DefaultBranch} --tags");
            if (!fetch.Success)
            {
                return (false, "git fetch 失败: " + fetch.Output);
            }

            var pull = RunGit(repoRoot, $"pull --ff-only origin {DefaultBranch}");
            if (!pull.Success)
            {
                return (false, "git pull --ff-only 失败: " + pull.Output);
            }

            _cachedLocalVersion = null;
            AssetDatabase.Refresh();
            OnStateChanged?.Invoke();
            return (true, $"本地 Git 仓库已同步至 GitHub 最新 {DefaultBranch}（当前版本 v{GetInstalledVersion()}）！");
        }

        public static string BuildCheckSummary()
        {
            string localVer = GetInstalledVersion();
            if (!LastCheckSucceeded || _latestRemote == null)
            {
                return string.IsNullOrEmpty(LastCheckError)
                    ? $"检查更新失败（当前本地版本 v{localVer}）"
                    : $"检查更新失败: {LastCheckError}";
            }

            int cmp = CompareSemVer(_latestRemote.Version, localVer);
            if (cmp > 0)
            {
                return $"发现 GitHub 新版本 v{_latestRemote.Version}（当前 v{localVer}），支持一键直接更新！";
            }
            return $"当前已是最新版本 v{localVer}（GitHub 最新: v{_latestRemote.Version}）";
        }

        #region ==================== 网络请求与解析 ====================

        private static void SendTagsRequest(Action<bool, string> onCompleted)
        {
            UnityWebRequest req = null;
            try
            {
                req = UnityWebRequest.Get(GitHubTagsApi);
                req.timeout = 10;
                req.SetRequestHeader("Accept", "application/vnd.github+json");
                req.SetRequestHeader("User-Agent", "StellarNetLite-UnityEditor");
                _activeRequest = req;
                OnStateChanged?.Invoke();

                var op = req.SendWebRequest();
                op.completed += _ => HandleTagsResponse(req, onCompleted);
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_activeRequest, req)) _activeRequest = null;
                req?.Dispose();
                LastCheckSucceeded = false;
                LastCheckError = ex.Message;
                OnStateChanged?.Invoke();
                onCompleted?.Invoke(false, BuildCheckSummary());
            }
        }

        private static void HandleTagsResponse(UnityWebRequest req, Action<bool, string> onCompleted)
        {
            bool ok = req.result == UnityWebRequest.Result.Success;
            string body = ok ? req.downloadHandler?.text : string.Empty;
            string err = req.error;
            if (ReferenceEquals(_activeRequest, req)) _activeRequest = null;
            req.Dispose();

            if (ok && TryParseHighestTag(body, out RemoteVersionInfo info))
            {
                SaveAndPublishRemote(info);
                onCompleted?.Invoke(true, BuildCheckSummary());
                return;
            }

            // GitHub Tags API 失败或限流时自动回退读取 raw package.json (v2 分支)
            SendRawPackageJsonFallback(err, onCompleted);
        }

        private static void SendRawPackageJsonFallback(string primaryErr, Action<bool, string> onCompleted)
        {
            UnityWebRequest req = null;
            try
            {
                req = UnityWebRequest.Get(RawPackageJsonUrl);
                req.timeout = 10;
                req.SetRequestHeader("User-Agent", "StellarNetLite-UnityEditor");
                _activeRequest = req;

                var op = req.SendWebRequest();
                op.completed += _ =>
                {
                    bool ok = req.result == UnityWebRequest.Result.Success;
                    string body = ok ? req.downloadHandler?.text : string.Empty;
                    string err = req.error;
                    if (ReferenceEquals(_activeRequest, req)) _activeRequest = null;
                    req.Dispose();

                    if (ok && TryParseRawPackageJson(body, out RemoteVersionInfo info))
                    {
                        SaveAndPublishRemote(info);
                        onCompleted?.Invoke(true, BuildCheckSummary());
                        return;
                    }

                    LastCheckSucceeded = false;
                    LastCheckError = string.IsNullOrEmpty(err) ? primaryErr : err;
                    OnStateChanged?.Invoke();
                    onCompleted?.Invoke(false, BuildCheckSummary());
                };
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_activeRequest, req)) _activeRequest = null;
                req?.Dispose();
                LastCheckSucceeded = false;
                LastCheckError = ex.Message;
                OnStateChanged?.Invoke();
                onCompleted?.Invoke(false, BuildCheckSummary());
            }
        }

        private static bool TryParseHighestTag(string json, out RemoteVersionInfo best)
        {
            best = null;
            try
            {
                var arr = JArray.Parse(json);
                foreach (JToken token in arr)
                {
                    string tag = token["name"]?.Value<string>() ?? string.Empty;
                    string ver = NormalizeVersion(tag);
                    if (!IsValidSemVer(ver)) continue;
                    if (best == null || CompareSemVer(ver, best.Version) > 0)
                    {
                        best = new RemoteVersionInfo
                        {
                            Version = ver,
                            TagName = tag,
                            ReleaseUrl = ReleaseTagUrlPrefix + tag,
                            SourceLabel = "GitHub Tag"
                        };
                    }
                }
                return best != null;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseRawPackageJson(string json, out RemoteVersionInfo info)
        {
            info = null;
            try
            {
                var obj = JObject.Parse(json);
                string ver = NormalizeVersion(obj["version"]?.Value<string>() ?? string.Empty);
                if (!IsValidSemVer(ver)) return false;
                info = new RemoteVersionInfo
                {
                    Version = ver,
                    TagName = DefaultBranch,
                    ReleaseUrl = BranchPageUrl,
                    SourceLabel = "GitHub v2 Branch"
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void SaveAndPublishRemote(RemoteVersionInfo info)
        {
            _latestRemote = info;
            LastCheckSucceeded = true;
            LastCheckError = string.Empty;
            EditorPrefs.SetString(PrefCachedVersion, info.Version);
            EditorPrefs.SetString(PrefCachedTag, info.TagName);
            EditorPrefs.SetString(PrefCachedUrl, info.ReleaseUrl);
            EditorPrefs.SetString(PrefLastCheckUtc, DateTime.UtcNow.ToString("O"));
            OnStateChanged?.Invoke();
        }

        private static void LoadCachedRemote()
        {
            string ver = EditorPrefs.GetString(PrefCachedVersion, string.Empty);
            if (string.IsNullOrWhiteSpace(ver)) return;
            _latestRemote = new RemoteVersionInfo
            {
                Version = ver,
                TagName = EditorPrefs.GetString(PrefCachedTag, "v" + ver),
                ReleaseUrl = EditorPrefs.GetString(PrefCachedUrl, BranchPageUrl),
                SourceLabel = "Cached"
            };
            LastCheckSucceeded = true;
        }

        private static bool IsWithinCacheWindow()
        {
            string raw = EditorPrefs.GetString(PrefLastCheckUtc, string.Empty);
            if (DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                return (DateTime.UtcNow - dt) < AutoCheckCacheDuration;
            }
            return false;
        }

        private static void PollUpmAddRequest()
        {
            if (_activeUpmAddRequest == null)
            {
                EditorApplication.update -= PollUpmAddRequest;
                return;
            }

            if (!_activeUpmAddRequest.IsCompleted) return;

            EditorApplication.update -= PollUpmAddRequest;
            AddRequest req = _activeUpmAddRequest;
            Action<bool, string> cb = _activeUpdateCallback;
            _activeUpmAddRequest = null;
            _activeUpdateCallback = null;

            if (req.Status == StatusCode.Success)
            {
                _cachedLocalVersion = req.Result?.version;
                OnStateChanged?.Invoke();
                cb?.Invoke(true, $"已成功从 GitHub 更新至 StellarNet Lite v{req.Result?.version}！");
            }
            else
            {
                string err = req.Error?.message ?? "未知 UPM 错误";
                OnStateChanged?.Invoke();
                cb?.Invoke(false, "UPM GitHub 更新失败: " + err);
            }
        }

        private static void CancelPending()
        {
            if (_activeRequest != null)
            {
                try { _activeRequest.Abort(); _activeRequest.Dispose(); } catch { }
                _activeRequest = null;
            }
        }

        #endregion

        #region ==================== 工具函数 ====================

        private static string FindGitRoot(string startDir)
        {
            string dir = startDir;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                if (Directory.Exists(Path.Combine(dir, ".git"))) return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return string.Empty;
        }

        private static (bool Success, string Output) RunGit(string workDir, string args)
        {
            try
            {
                string safeArg = $"-c safe.directory=\"{workDir.Replace('\\', '/')}\" {args}";
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = safeArg,
                    WorkingDirectory = workDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    string combined = (stdout + "\n" + stderr).Trim();
                    return (p.ExitCode == 0, combined);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public static string NormalizeVersion(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            return s;
        }

        private static bool IsValidSemVer(string ver)
        {
            return Version.TryParse(ver, out _);
        }

        public static int CompareSemVer(string a, string b)
        {
            string na = NormalizeVersion(a);
            string nb = NormalizeVersion(b);
            if (!Version.TryParse(na, out Version va)) return -1;
            if (!Version.TryParse(nb, out Version vb)) return 1;
            return va.CompareTo(vb);
        }

        #endregion
    }
}
#endif
