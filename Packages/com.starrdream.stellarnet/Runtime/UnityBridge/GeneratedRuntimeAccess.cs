using System;
using System.Reflection;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;

namespace StellarNet.Lite.Runtime
{
    /// <summary>
    /// Runtime 对生成代码的安全访问与反向注册入口。
    /// 用户工程的 Assets/StellarNetLiteGenerated 通过启动钩子主动向此处注册，
    /// 同时保留一次跨程序集反射回退，确保尚未重新生成代码的旧工程仍可平滑启动。
    /// </summary>
    public static class GeneratedRuntimeAccess
    {
        private const string AutoRegistryTypeName = "StellarNet.Lite.Shared.Binders.AutoRegistry";
        private const string RuntimeFeatureRegistryTypeName = "StellarNet.Lite.Shared.Binders.AutoRuntimeFeatureRegistry";

        private static Action<ServerApp, Func<byte[], int, int, Type, object>> _registerServer;
        private static Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>> _bindServerComponent;
        private static Action<ClientApp, Func<byte[], int, int, Type, object>> _registerClient;
        private static Action<ClientRoomComponent, ClientRoomDispatcher, Func<byte[], int, int, Type, object>> _bindClientComponent;
        private static Func<IRuntimeFeatureBridge[]> _createRuntimeFeatures;
        private static bool _autoRegistryFallbackAttempted;
        private static bool _featureFallbackAttempted;

        /// <summary>
        /// 由生成的 AutoRegistry 反向注册服务端模块与房间组件绑定器。
        /// </summary>
        public static void RegisterServerBinder(
            Action<ServerApp, Func<byte[], int, int, Type, object>> registerServer,
            Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>> bindServerComponent)
        {
            _registerServer = registerServer;
            _bindServerComponent = bindServerComponent;
        }

        /// <summary>
        /// 由生成的 AutoRegistry 反向注册客户端模块与房间组件绑定器。
        /// </summary>
        public static void RegisterClientBinder(
            Action<ClientApp, Func<byte[], int, int, Type, object>> registerClient,
            Action<ClientRoomComponent, ClientRoomDispatcher, Func<byte[], int, int, Type, object>> bindClientComponent)
        {
            _registerClient = registerClient;
            _bindClientComponent = bindClientComponent;
        }

        /// <summary>
        /// 由生成的 AutoRuntimeFeatureRegistry 反向注册扩展桥工厂。
        /// </summary>
        public static void RegisterRuntimeFeatureFactory(Func<IRuntimeFeatureBridge[]> createFeatures)
        {
            _createRuntimeFeatures = createFeatures;
        }

        /// <summary>
        /// 装配服务端全局模块与房间组件工厂。
        /// </summary>
        public static void RegisterServer(ServerApp serverApp, Func<byte[], int, int, Type, object> deserializeFunc)
        {
            EnsureAutoRegistryResolved();
            _registerServer?.Invoke(serverApp, deserializeFunc);
        }

        /// <summary>
        /// 绑定单个服务端房间组件的消息处理器。
        /// </summary>
        public static void BindServerComponent(
            ServerRoomComponent comp,
            RoomDispatcher dispatcher,
            Func<byte[], int, int, Type, object> deserializeFunc)
        {
            EnsureAutoRegistryResolved();
            _bindServerComponent?.Invoke(comp, dispatcher, deserializeFunc);
        }

        /// <summary>
        /// 装配客户端全局模块与房间组件工厂。
        /// </summary>
        public static void RegisterClient(ClientApp clientApp, Func<byte[], int, int, Type, object> deserializeFunc)
        {
            EnsureAutoRegistryResolved();
            _registerClient?.Invoke(clientApp, deserializeFunc);
        }

        /// <summary>
        /// 绑定单个客户端房间组件的消息处理器。
        /// </summary>
        public static void BindClientComponent(
            ClientRoomComponent comp,
            ClientRoomDispatcher dispatcher,
            Func<byte[], int, int, Type, object> deserializeFunc)
        {
            EnsureAutoRegistryResolved();
            _bindClientComponent?.Invoke(comp, dispatcher, deserializeFunc);
        }

        /// <summary>
        /// 从生成注册表中创建全部 RuntimeFeatureBridge 实例。
        /// </summary>
        public static IRuntimeFeatureBridge[] CreateRuntimeFeatureBridges()
        {
            if (_createRuntimeFeatures == null && !_featureFallbackAttempted)
            {
                _featureFallbackAttempted = true;
                TryResolveRuntimeFeatureFallback();
            }

            return _createRuntimeFeatures != null
                ? (_createRuntimeFeatures() ?? Array.Empty<IRuntimeFeatureBridge>())
                : Array.Empty<IRuntimeFeatureBridge>();
        }

        /// <summary>
        /// 读取允许未鉴权访问的 Global C2S 协议 Id 列表。
        /// </summary>
        public static int[] GetUnauthenticatedGlobalC2SMsgIds()
        {
            return GeneratedRegistryHub.GetUnauthenticatedGlobalC2SMsgIds();
        }

        /// <summary>
        /// 重置反向注册缓存（用于域重载或服务端热更切换）。
        /// </summary>
        public static void Reset()
        {
            _registerServer = null;
            _bindServerComponent = null;
            _registerClient = null;
            _bindClientComponent = null;
            _createRuntimeFeatures = null;
            _autoRegistryFallbackAttempted = false;
            _featureFallbackAttempted = false;
        }

        private static void EnsureAutoRegistryResolved()
        {
            if ((_registerServer != null && _registerClient != null) || _autoRegistryFallbackAttempted)
            {
                return;
            }

            _autoRegistryFallbackAttempted = true;
            Type registryType = GeneratedRegistryHub.ResolveGeneratedTypeAcrossAssemblies(AutoRegistryTypeName);
            if (registryType == null)
            {
                return;
            }

            MethodInfo regServer = registryType.GetMethod("RegisterServer", BindingFlags.Public | BindingFlags.Static);
            MethodInfo bindServer = registryType.GetMethod("BindServerComponent", BindingFlags.Public | BindingFlags.Static);
            MethodInfo regClient = registryType.GetMethod("RegisterClient", BindingFlags.Public | BindingFlags.Static);
            MethodInfo bindClient = registryType.GetMethod("BindClientComponent", BindingFlags.Public | BindingFlags.Static);

            if (regServer != null && _registerServer == null)
            {
                _registerServer = (Action<ServerApp, Func<byte[], int, int, Type, object>>)
                    Delegate.CreateDelegate(typeof(Action<ServerApp, Func<byte[], int, int, Type, object>>), regServer);
            }

            if (bindServer != null && _bindServerComponent == null)
            {
                _bindServerComponent = (Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>>)
                    Delegate.CreateDelegate(typeof(Action<ServerRoomComponent, RoomDispatcher, Func<byte[], int, int, Type, object>>), bindServer);
            }

            if (regClient != null && _registerClient == null)
            {
                _registerClient = (Action<ClientApp, Func<byte[], int, int, Type, object>>)
                    Delegate.CreateDelegate(typeof(Action<ClientApp, Func<byte[], int, int, Type, object>>), regClient);
            }

            if (bindClient != null && _bindClientComponent == null)
            {
                _bindClientComponent = (Action<ClientRoomComponent, ClientRoomDispatcher, Func<byte[], int, int, Type, object>>)
                    Delegate.CreateDelegate(typeof(Action<ClientRoomComponent, ClientRoomDispatcher, Func<byte[], int, int, Type, object>>), bindClient);
            }
        }

        private static void TryResolveRuntimeFeatureFallback()
        {
            Type registryType = GeneratedRegistryHub.ResolveGeneratedTypeAcrossAssemblies(RuntimeFeatureRegistryTypeName);
            if (registryType == null)
            {
                return;
            }

            MethodInfo method = registryType.GetMethod(
                "CreateFeatures",
                BindingFlags.Public | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null);
            if (method == null)
            {
                return;
            }

            _createRuntimeFeatures = (Func<IRuntimeFeatureBridge[]>)
                Delegate.CreateDelegate(typeof(Func<IRuntimeFeatureBridge[]>), method);
        }
    }
}
