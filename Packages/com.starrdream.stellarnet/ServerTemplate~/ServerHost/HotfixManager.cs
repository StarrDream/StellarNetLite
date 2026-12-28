using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.ServerHost
{
    /// <summary>
    /// 单次热更新执行结果（包含旧 ALC 的弱引用，便于审计与测试验证 GC 卸载）。
    /// </summary>
    public sealed class HotfixSwapResult
    {
        public bool Success { get; init; }
        public int Generation { get; init; }
        public string Version { get; init; } = string.Empty;
        public string Error { get; init; } = string.Empty;
        public WeakReference PreviousAlcWeakRef { get; init; }
    }

    /// <summary>
    /// 服务端可卸载 ALC 热更新管理器。
    /// 负责加载新版本 Hotfix.dll、定位 IServerHotfixEntry、在不断线状态下原子切换服务端分发器，
    /// 并释放旧 ALC 引用供 GC 回收。
    /// </summary>
    public sealed class HotfixManager : IDisposable
    {
        private readonly object _swapLock = new object();
        private readonly StellarNetServerContext _serverContext;

        private HotfixAssemblyLoadContext _currentAlc;
        private HotfixScope _currentScope;
        private WeakReference _lastUnloadedAlcRef;
        private int _generation;
        private bool _disposed;

        public int CurrentGeneration => _generation;
        public string CurrentVersion { get; private set; } = "none";
        public DateTime LastSwapUtc { get; private set; } = DateTime.MinValue;
        public bool IsPreviousAlcCollected => _lastUnloadedAlcRef == null || !_lastUnloadedAlcRef.IsAlive;

        public HotfixManager(StellarNetServerContext serverContext)
        {
            _serverContext = serverContext ?? throw new ArgumentNullException(nameof(serverContext));
        }

        /// <summary>
        /// 从磁盘路径读取 DLL（与同名 PDB 若存在）并执行热更新。
        /// </summary>
        public HotfixSwapResult LoadFromFile(string dllPath)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                return new HotfixSwapResult
                {
                    Success = false,
                    Generation = _generation,
                    Version = CurrentVersion,
                    Error = $"热更 DLL 不存在: {dllPath}"
                };
            }

            byte[] dllBytes = File.ReadAllBytes(dllPath);
            string pdbPath = Path.ChangeExtension(dllPath, ".pdb");
            byte[] pdbBytes = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;
            return LoadFromBytes(dllBytes, pdbBytes, Path.GetFileNameWithoutExtension(dllPath), dllPath);
        }

        /// <summary>
        /// 从字节流加载热更 DLL 并执行零断线原子热切。
        /// 标记 NoInlining 防止调用帧在栈上意外延长旧 ALC 生命周期。
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public HotfixSwapResult LoadFromBytes(byte[] dllBytes, byte[] pdbBytes = null, string label = "Hotfix", string optionalDiskPath = null)
        {
            lock (_swapLock)
            {
                if (_disposed)
                {
                    return new HotfixSwapResult { Success = false, Error = "HotfixManager 已释放" };
                }

                int nextGen = _generation + 1;
                HotfixAssemblyLoadContext newAlc = null;
                HotfixScope newScope = null;

                try
                {
                    newAlc = new HotfixAssemblyLoadContext($"{label}_Gen{nextGen}", optionalDiskPath);
                    Assembly hotfixAssembly = newAlc.LoadFromBytes(dllBytes, pdbBytes);

                    Type entryType = FindHotfixEntryType(hotfixAssembly);
                    if (entryType == null)
                    {
                        throw new InvalidOperationException(
                            $"热更程序集 {hotfixAssembly.GetName().Name} 中未找到实现 {nameof(IServerHotfixEntry)} 的公开无参类。");
                    }

                    if (Activator.CreateInstance(entryType) is not IServerHotfixEntry entry)
                    {
                        throw new InvalidOperationException($"无法实例化热更入口类型: {entryType.FullName}");
                    }

                    newScope = new HotfixScope(nextGen, hotfixAssembly.GetName().Name ?? label);

                    HotfixAssemblyLoadContext oldAlc = _currentAlc;
                    HotfixScope oldScope = _currentScope;

                    // 关键步骤：在服务端宿主线程上原子替换分发器并释放旧 Scope。
                    _serverContext.HotSwapEntry(entry, newScope, oldScope);

                    _currentAlc = newAlc;
                    _currentScope = newScope;
                    _generation = nextGen;
                    CurrentVersion = string.IsNullOrEmpty(entry.Version) ? $"gen-{nextGen}" : entry.Version;
                    LastSwapUtc = DateTime.UtcNow;

                    WeakReference oldAlcRef = null;
                    if (oldAlc != null)
                    {
                        oldAlcRef = new WeakReference(oldAlc, trackResurrection: true);
                        _lastUnloadedAlcRef = oldAlcRef;
                        oldAlc.Unload();
                    }

                    NetLogger.LogInfo(
                        "HotfixManager",
                        $"热更成功: Version:{CurrentVersion}, Gen:{_generation}, PreviousAlcRequestedUnload:{oldAlc != null}");

                    return new HotfixSwapResult
                    {
                        Success = true,
                        Generation = _generation,
                        Version = CurrentVersion,
                        PreviousAlcWeakRef = oldAlcRef
                    };
                }
                catch (Exception ex)
                {
                    newScope?.Dispose();
                    newAlc?.Unload();
                    NetLogger.LogError("HotfixManager", $"热更失败，已回滚保持旧版本({CurrentVersion}): {ex.Message}");
                    return new HotfixSwapResult
                    {
                        Success = false,
                        Generation = _generation,
                        Version = CurrentVersion,
                        Error = ex.Message
                    };
                }
            }
        }

        /// <summary>
        /// 触发完整 GC 并检测上一次卸载的 ALC 是否已被彻底回收。
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool ForceCollectAndVerifyUnload(int maxAttempts = 6)
        {
            for (int i = 0; i < maxAttempts && !IsPreviousAlcCollected; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            return IsPreviousAlcCollected;
        }

        private static Type FindHotfixEntryType(Assembly assembly)
        {
            var candidates = assembly.GetExportedTypes()
                .Where(t =>
                    t.IsClass &&
                    !t.IsAbstract &&
                    typeof(IServerHotfixEntry).IsAssignableFrom(t) &&
                    t.GetConstructor(Type.EmptyTypes) != null)
                .ToList();

            if (candidates.Count == 0) return null;

            // 优先使用项目自定义或自动生成的入口（如 AutoGeneratedHotfixEntry），避免被默认占位模板 SampleHotfixEntry 抢占
            Type preferred = candidates.FirstOrDefault(t =>
                !string.Equals(t.Name, "SampleHotfixEntry", StringComparison.Ordinal));
            return preferred ?? candidates[0];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Dispose()
        {
            lock (_swapLock)
            {
                if (_disposed) return;
                _disposed = true;

                _currentScope?.Dispose();
                _currentScope = null;

                if (_currentAlc != null)
                {
                    _lastUnloadedAlcRef = new WeakReference(_currentAlc, trackResurrection: true);
                    _currentAlc.Unload();
                    _currentAlc = null;
                }
            }
        }
    }
}
