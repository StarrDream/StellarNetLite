using System;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Core;

namespace HotfixV2
{
    public sealed class HotfixV2Entry : IServerHotfixEntry
    {
        public string Version => "2.0.0-v2";

        public void RegisterServer(
            ServerApp serverApp,
            Func<byte[], int, int, Type, object> deserializeFunc,
            HotfixScope scope)
        {
            serverApp.GlobalDispatcher.Register(9101, (session, packet) =>
            {
                string text = System.Text.Encoding.UTF8.GetString(packet.Payload, packet.PayloadOffset, packet.PayloadLength);
                byte[] replyBytes = System.Text.Encoding.UTF8.GetBytes($"V2:{text}");
                serverApp.SendRawPacket(session, 9102, NetScope.Global, string.Empty, replyBytes, 0, replyBytes.Length);
            });
        }

        public void BindServerComponent(
            ServerRoomComponent component,
            RoomDispatcher dispatcher,
            Func<byte[], int, int, Type, object> deserializeFunc)
        {
        }

        public int[] GetUnauthenticatedGlobalC2SMsgIds() => new[] { 9101 };

        public void OnHotReloaded(ServerApp serverApp, int generation, HotfixScope scope)
        {
        }
    }
}
