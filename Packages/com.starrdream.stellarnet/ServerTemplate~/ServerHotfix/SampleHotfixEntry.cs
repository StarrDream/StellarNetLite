using System;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.ServerHotfix
{
    /// <summary>
    /// 可热更业务入口模板（Model 驻留宿主主域，Logic 驻留此可卸载 Hotfix DLL）。
    /// 编译后可通过 Admin 接口 POST /admin/hotfix 或控制台 hotfix 命令零断线热更。
    /// </summary>
    public sealed class SampleHotfixEntry : IServerHotfixEntry
    {
        public string Version => "2.0.0-hotfix.1";

        public void RegisterServer(
            ServerApp serverApp,
            Func<byte[], int, int, Type, object> deserializeFunc,
            HotfixScope scope)
        {
            // 在此调用静态生成的 AutoRegistry.RegisterServer(serverApp, deserializeFunc);
            // 若注册额外事件或定时器，务必挂入 scope.OnDispose(...) 以确保卸载无泄漏。
            NetLogger.LogInfo("SampleHotfixEntry", $"已装配热更业务逻辑 Version:{Version}, Gen:{scope.Generation}");
        }

        public void BindServerComponent(
            ServerRoomComponent component,
            RoomDispatcher dispatcher,
            Func<byte[], int, int, Type, object> deserializeFunc)
        {
            // 在此调用静态生成的 AutoRegistry.BindServerComponent(component, dispatcher, deserializeFunc);
        }

        public int[] GetUnauthenticatedGlobalC2SMsgIds()
        {
            return null;
        }

        public void OnHotReloaded(ServerApp serverApp, int generation, HotfixScope scope)
        {
            NetLogger.LogInfo("SampleHotfixEntry", $"热更新完成钩子触发: Version:{Version}, Gen:{generation}, ActiveSessions:{serverApp.Sessions.Count}");
        }
    }
}
