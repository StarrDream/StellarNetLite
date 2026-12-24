using System;
using System.Collections.Generic;
using System.Reflection;

namespace StellarNet.Lite.Shared.Core
{
    /// <summary>
    /// 静态生成代码向只读 UPM 运行时反向注册的统一枢纽。
    /// 解决 UPM 分层 asmdef 下，Runtime/Extensions 无法直接引用用户工程 Assets/StellarNetLiteGenerated 的问题。
    /// 同时兼容纯 .NET 8 服务端（通过 ModuleInitializer / Hotfix 入口注册）与 Unity（通过 RuntimeInitializeOnLoadMethod 注册）。
    /// </summary>
    public static class GeneratedRegistryHub
    {
        private const string MessageMetaRegistryTypeName = "StellarNet.Lite.Shared.Protocol.AutoMessageMetaRegistry";
        private const string UnauthenticatedRegistryTypeName = "StellarNet.Lite.Shared.Protocol.AutoUnauthenticatedProtocolRegistry";
        private const string PrefabConstsTypeName = "StellarNet.Lite.Shared.Protocol.NetPrefabConsts";

        private static IReadOnlyDictionary<Type, NetMessageMeta> _messageTypeToMeta;
        private static IReadOnlyDictionary<int, Type> _messageIdToType;
        private static int[] _unauthenticatedGlobalC2SMsgIds;
        private static IReadOnlyDictionary<int, string> _prefabHashToPathMap;

        /// <summary>
        /// 注册协议类型与 MsgId 的双向静态元数据表。
        /// </summary>
        public static void RegisterMessageMeta(
            IReadOnlyDictionary<Type, NetMessageMeta> typeToMeta,
            IReadOnlyDictionary<int, Type> msgIdToType)
        {
            _messageTypeToMeta = typeToMeta;
            _messageIdToType = msgIdToType;
        }

        /// <summary>
        /// 注册允许未鉴权访问的 Global C2S 协议 Id 列表。
        /// </summary>
        public static void RegisterUnauthenticatedGlobalC2S(int[] msgIds)
        {
            _unauthenticatedGlobalC2SMsgIds = msgIds ?? Array.Empty<int>();
        }

        /// <summary>
        /// 注册网络预制体 Hash 到 Resources 路径的静态映射表。
        /// </summary>
        public static void RegisterPrefabPaths(IReadOnlyDictionary<int, string> hashToPathMap)
        {
            _prefabHashToPathMap = hashToPathMap;
        }

        /// <summary>
        /// 获取协议元数据表；若尚未通过启动钩子显式注册，则执行一次跨程序集兼容回退。
        /// </summary>
        public static bool TryGetMessageMetaMaps(
            out IReadOnlyDictionary<Type, NetMessageMeta> typeToMeta,
            out IReadOnlyDictionary<int, Type> msgIdToType)
        {
            if (_messageTypeToMeta == null || _messageIdToType == null)
            {
                TryResolveMessageMetaFallback();
            }

            typeToMeta = _messageTypeToMeta;
            msgIdToType = _messageIdToType;
            return typeToMeta != null && msgIdToType != null;
        }

        /// <summary>
        /// 获取允许未鉴权访问的 Global C2S 协议 Id 列表。
        /// </summary>
        public static int[] GetUnauthenticatedGlobalC2SMsgIds()
        {
            if (_unauthenticatedGlobalC2SMsgIds == null)
            {
                TryResolveUnauthenticatedFallback();
            }

            return _unauthenticatedGlobalC2SMsgIds ?? Array.Empty<int>();
        }

        /// <summary>
        /// 根据 PrefabHash 查询默认 Resources 相对路径。
        /// </summary>
        public static bool TryGetPrefabResourcePath(int prefabHash, out string resPath)
        {
            if (_prefabHashToPathMap == null)
            {
                TryResolvePrefabMapFallback();
            }

            if (_prefabHashToPathMap != null && _prefabHashToPathMap.TryGetValue(prefabHash, out resPath))
            {
                return true;
            }

            resPath = null;
            return false;
        }

        /// <summary>
        /// 在支持域重载或热更新重载时重置已注册快照。
        /// </summary>
        public static void Reset()
        {
            _messageTypeToMeta = null;
            _messageIdToType = null;
            _unauthenticatedGlobalC2SMsgIds = null;
            _prefabHashToPathMap = null;
        }

        /// <summary>
        /// 跨已加载程序集解析生成类型（仅在尚未显式反向注册时执行一次兼容回退）。
        /// </summary>
        public static Type ResolveGeneratedTypeAcrossAssemblies(string fullTypeName)
        {
            if (string.IsNullOrEmpty(fullTypeName))
            {
                return null;
            }

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Assembly assembly = assemblies[i];
                if (assembly == null)
                {
                    continue;
                }

                Type found = assembly.GetType(fullTypeName, false);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private static void TryResolveMessageMetaFallback()
        {
            Type registryType = ResolveGeneratedTypeAcrossAssemblies(MessageMetaRegistryTypeName);
            if (registryType == null)
            {
                return;
            }

            FieldInfo typeToMetaField = registryType.GetField("TypeToMeta", BindingFlags.Public | BindingFlags.Static);
            FieldInfo msgIdToTypeField = registryType.GetField("MsgIdToType", BindingFlags.Public | BindingFlags.Static);
            var typeToMeta = typeToMetaField?.GetValue(null) as IReadOnlyDictionary<Type, NetMessageMeta>;
            var msgIdToType = msgIdToTypeField?.GetValue(null) as IReadOnlyDictionary<int, Type>;
            if (typeToMeta != null && msgIdToType != null)
            {
                _messageTypeToMeta = typeToMeta;
                _messageIdToType = msgIdToType;
            }
        }

        private static void TryResolveUnauthenticatedFallback()
        {
            Type registryType = ResolveGeneratedTypeAcrossAssemblies(UnauthenticatedRegistryTypeName);
            if (registryType == null)
            {
                return;
            }

            FieldInfo field = registryType.GetField("GlobalC2SMsgIds", BindingFlags.Public | BindingFlags.Static);
            if (field?.GetValue(null) is int[] ids)
            {
                _unauthenticatedGlobalC2SMsgIds = ids;
            }
        }

        private static void TryResolvePrefabMapFallback()
        {
            Type constsType = ResolveGeneratedTypeAcrossAssemblies(PrefabConstsTypeName);
            if (constsType == null)
            {
                return;
            }

            FieldInfo field = constsType.GetField("HashToPathMap", BindingFlags.Public | BindingFlags.Static);
            if (field?.GetValue(null) is IReadOnlyDictionary<int, string> map)
            {
                _prefabHashToPathMap = map;
            }
        }
    }
}
