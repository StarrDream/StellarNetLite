using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace StellarNet.ServerHost
{
    /// <summary>
    /// 可卸载的业务热更新程序集加载上下文（isCollectible: true）。
    /// 通过内存流加载 DLL/PDB，避免 Windows 锁文件，允许直接覆盖推送新热更包。
    /// 主域核心程序集（StellarNet / Newtonsoft / kcp2k）强制委托给 Default ALC，保证类型统一。
    /// </summary>
    public sealed class HotfixAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public HotfixAssemblyLoadContext(string name, string optionalMainAssemblyPath = null)
            : base(name, isCollectible: true)
        {
            if (!string.IsNullOrEmpty(optionalMainAssemblyPath) && File.Exists(optionalMainAssemblyPath))
            {
                _resolver = new AssemblyDependencyResolver(optionalMainAssemblyPath);
            }
        }

        /// <summary>
        /// 从字节数组加载热更程序集（不锁定磁盘文件）。
        /// </summary>
        public Assembly LoadFromBytes(byte[] dllBytes, byte[] pdbBytes = null)
        {
            if (dllBytes == null || dllBytes.Length == 0)
            {
                throw new ArgumentException("热更 DLL 字节为空", nameof(dllBytes));
            }

            using var dllStream = new MemoryStream(dllBytes, writable: false);
            if (pdbBytes != null && pdbBytes.Length > 0)
            {
                using var pdbStream = new MemoryStream(pdbBytes, writable: false);
                return LoadFromStream(dllStream, pdbStream);
            }

            return LoadFromStream(dllStream);
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            if (assemblyName == null || string.IsNullOrEmpty(assemblyName.Name))
            {
                return null;
            }

            // 共享契约与宿主程序集必须沿用主域默认上下文，避免同一接口被判定为不同类型。
            foreach (Assembly loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            string resolvedPath = _resolver?.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                byte[] bytes = File.ReadAllBytes(resolvedPath);
                using var ms = new MemoryStream(bytes, writable: false);
                return LoadFromStream(ms);
            }

            return null;
        }
    }
}
