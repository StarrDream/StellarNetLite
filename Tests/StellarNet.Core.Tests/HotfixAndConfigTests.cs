using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.InMemory;
using StellarNet.ServerHost;
using Xunit;

namespace StellarNet.Core.Tests
{
    public sealed class C2S_RawHotfixPing { }
    public sealed class S2C_RawHotfixPong { }

    [Collection("StellarNetRuntime")]
    public class HotfixAndConfigTests
    {
        [Fact]
        public void ConfigHotReload_ValidSwap_AndInvalidRollback()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"StellarNetCfgTest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "netconfig.json");

            try
            {
                File.WriteAllText(cfgPath, "{\"Ip\":\"127.0.0.1\",\"Port\":7777,\"TickRate\":60,\"MaxConnections\":200}");

                using var store = new HotReloadableConfigStore<NetConfig>(
                    cfgPath,
                    validator: cfg => cfg.TickRate > 0 && cfg.TickRate <= 240
                        ? ConfigValidationResult.Ok()
                        : ConfigValidationResult.Fail($"Invalid TickRate: {cfg.TickRate}"),
                    enableFileWatch: false);

                Assert.Equal(60, store.Current.TickRate);
                int v1 = store.Version;

                // 1. Valid hot-reload
                File.WriteAllText(cfgPath, "{\"Ip\":\"127.0.0.1\",\"Port\":7777,\"TickRate\":120,\"MaxConnections\":500}");
                Assert.True(store.TryReload(out string err1), err1);
                Assert.Equal(120, store.Current.TickRate);
                Assert.Equal(500, store.Current.MaxConnections);
                Assert.Equal(v1 + 1, store.Version);

                // 2. Corrupted JSON -> must reject and preserve previous snapshot
                File.WriteAllText(cfgPath, "{ broken json");
                Assert.False(store.TryReload(out string err2));
                Assert.False(string.IsNullOrEmpty(err2));
                Assert.Equal(120, store.Current.TickRate);
                Assert.Equal(v1 + 1, store.Version);

                // 3. Semantic validator rejection -> must reject and preserve previous snapshot
                File.WriteAllText(cfgPath, "{\"Ip\":\"127.0.0.1\",\"Port\":7777,\"TickRate\":9999,\"MaxConnections\":500}");
                Assert.False(store.TryReload(out string err3));
                Assert.Contains("Invalid TickRate", err3);
                Assert.Equal(120, store.Current.TickRate);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Fact]
        public void CollectibleAlcHotfix_ZeroDisconnectSwap_AndOldAlcGarbageCollected()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string v1Dll = Path.Combine(repoRoot, "Tests", "HotfixFixtures", "HotfixV1", "bin", "Debug", "net8.0", "HotfixV1.dll");
            string v2Dll = Path.Combine(repoRoot, "Tests", "HotfixFixtures", "HotfixV2", "bin", "Debug", "net8.0", "HotfixV2.dll");

            Assert.True(File.Exists(v1Dll), $"HotfixV1.dll not built at {v1Dll}");
            Assert.True(File.Exists(v2Dll), $"HotfixV2.dll not built at {v2Dll}");

            // Register raw message metadata so NetMessageMapper initializes cleanly.
            GeneratedRegistryHub.RegisterMessageMeta(
                new Dictionary<Type, NetMessageMeta>
                {
                    { typeof(C2S_RawHotfixPing), new NetMessageMeta(9101, NetScope.Global, NetDir.C2S) },
                    { typeof(S2C_RawHotfixPong), new NetMessageMeta(9102, NetScope.Global, NetDir.S2C) }
                },
                new Dictionary<int, Type>
                {
                    { 9101, typeof(C2S_RawHotfixPing) },
                    { 9102, typeof(S2C_RawHotfixPong) }
                });
            NetMessageMapper.Reload();

            using var networkSwitch = new InMemoryNetworkSwitch();
            var serverTransport = networkSwitch.CreateServerTransport();
            var clientTransport = networkSwitch.CreateClientTransport();

            using var serverContext = new StellarNetServerContext(
                serverTransport,
                new NetConfig { TickRate = 60 },
                name: "HotfixTestServer");
            serverContext.Start();

            using var hotfixManager = new HotfixManager(serverContext);
            var replies = new ConcurrentQueue<string>();
            var connectedEvent = new ManualResetEventSlim(false);
            bool disconnected = false;

            using var clientContext = new StellarNetClientContext(clientTransport, clientId: "HotfixClient");
            clientContext.OnConnected += _ => connectedEvent.Set();
            clientContext.OnDisconnected += _ => disconnected = true;
            clientContext.OnPacketReceived += (_, pkt) =>
            {
                if (pkt.MsgId == 9102)
                {
                    replies.Enqueue(Encoding.UTF8.GetString(pkt.Payload, pkt.PayloadOffset, pkt.PayloadLength));
                }
            };
            clientContext.Start();
            Assert.True(connectedEvent.Wait(TimeSpan.FromSeconds(3)), "Client failed to connect");

            // Load V1 and verify reply = "V1:Hello"
            HotfixSwapResult r1 = LoadHotfixNoInline(hotfixManager, v1Dll);
            Assert.True(r1.Success, r1.Error);
            Assert.Equal("1.0.0-v1", r1.Version);

            uint seq = 0;
            SendRaw(clientTransport, ++seq, 9101, "Hello");
            Assert.Equal("V1:Hello", WaitReply(replies));

            // Hot-swap to V2 while client stays connected!
            HotfixSwapResult r2 = LoadHotfixNoInline(hotfixManager, v2Dll);
            Assert.True(r2.Success, r2.Error);
            Assert.Equal("2.0.0-v2", r2.Version);
            Assert.Equal(2, r2.Generation);
            Assert.False(disconnected, "Client must remain connected across hotfix swap!");

            // Send again on the SAME connection and verify reply = "V2:Hello"
            SendRaw(clientTransport, ++seq, 9101, "Hello");
            Assert.Equal("V2:Hello", WaitReply(replies));

            // Prove V1 AssemblyLoadContext is actually unloaded and garbage-collected!
            bool collected = hotfixManager.ForceCollectAndVerifyUnload(maxAttempts: 10);
            Assert.True(collected, "Previous HotfixV1 AssemblyLoadContext leaked and was not collected by GC!");
            Assert.NotNull(r2.PreviousAlcWeakRef);
            Assert.False(r2.PreviousAlcWeakRef.IsAlive);
        }

        private sealed class FakeLoginReq { public string AccountId; public string ClientVersion; }
        private sealed class FakeLoginResp { public bool Success; public string SessionId; }

        private sealed class LateRegisterLoginHotfixEntry : IServerHotfixEntry
        {
            public string Version => "login-hotfix-1";

            public void RegisterServer(StellarNet.Lite.Server.Core.ServerApp serverApp, Func<byte[], int, int, Type, object> deserializeFunc, HotfixScope scope)
            {
                GeneratedRegistryHub.RegisterMessageMeta(
                    new Dictionary<Type, NetMessageMeta>
                    {
                        { typeof(FakeLoginReq), new NetMessageMeta(100, NetScope.Global, NetDir.C2S) },
                        { typeof(FakeLoginResp), new NetMessageMeta(101, NetScope.Global, NetDir.S2C) }
                    },
                    new Dictionary<int, Type>
                    {
                        { 100, typeof(FakeLoginReq) },
                        { 101, typeof(FakeLoginResp) }
                    });
                GeneratedRegistryHub.RegisterUnauthenticatedGlobalC2S(new[] { 100 });

                serverApp.GlobalDispatcher.Register(100, (session, packet) =>
                {
                    if (deserializeFunc(packet.Payload, packet.PayloadOffset, packet.PayloadLength, typeof(FakeLoginReq)) is FakeLoginReq req)
                    {
                        serverApp.SendMessageToSession(session, new FakeLoginResp { Success = true, SessionId = req.AccountId });
                    }
                });
            }

            public void BindServerComponent(StellarNet.Lite.Server.Core.ServerRoomComponent component, StellarNet.Lite.Server.Core.RoomDispatcher dispatcher, Func<byte[], int, int, Type, object> deserializeFunc) { }
            public int[] GetUnauthenticatedGlobalC2SMsgIds() => new[] { 100 };
            public void OnHotReloaded(StellarNet.Lite.Server.Core.ServerApp serverApp, int generation, HotfixScope scope) { }
        }

        [Fact]
        public void HotfixMode_LateProtocolAndUnauthRegistration_AllowsClientLoginWithoutHang()
        {
            // Simulate Host starting BEFORE hotfix DLL loads (0 protocols initially registered)
            GeneratedRegistryHub.RegisterMessageMeta(new Dictionary<Type, NetMessageMeta>(), new Dictionary<int, Type>());
            GeneratedRegistryHub.RegisterUnauthenticatedGlobalC2S(Array.Empty<int>());
            NetMessageMapper.Reload();

            using var networkSwitch = new InMemoryNetworkSwitch();
            var serverTransport = networkSwitch.CreateServerTransport();
            var clientTransport = networkSwitch.CreateClientTransport();

            using var serverContext = new StellarNetServerContext(
                serverTransport,
                new NetConfig { TickRate = 60 },
                name: "LateLoginServer");
            serverContext.Start();

            // Hot-swap in entry that registers MsgId 100 (unauthenticated C2S_Login) & 101 (S2C_LoginResult)
            var scope = new HotfixScope(1, "LateLogin");
            serverContext.HotSwapEntry(new LateRegisterLoginHotfixEntry(), scope, null);

            var loginDone = new ManualResetEventSlim(false);
            FakeLoginResp receivedResp = null;

            using var clientContext = new StellarNetClientContext(
                clientTransport,
                registerClientAction: (clientApp, deserialize) =>
                {
                    clientApp.GlobalDispatcher.Register(101, packet =>
                    {
                        receivedResp = deserialize(packet.Payload, packet.PayloadOffset, packet.PayloadLength, typeof(FakeLoginResp)) as FakeLoginResp;
                        loginDone.Set();
                    });
                },
                clientId: "LoginClient");
            clientContext.OnConnected += ctx => ctx.Send(new FakeLoginReq { AccountId = "Pilot_01", ClientVersion = "0.0.1" });
            clientContext.Start();

            Assert.True(loginDone.Wait(TimeSpan.FromSeconds(3)), "Client hung on login authentication after hotfix swap!");
            Assert.NotNull(receivedResp);
            Assert.True(receivedResp.Success);
            Assert.Equal("Pilot_01", receivedResp.SessionId);
            scope.Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static HotfixSwapResult LoadHotfixNoInline(HotfixManager manager, string dllPath)
        {
            return manager.LoadFromFile(dllPath);
        }

        private static void SendRaw(InMemoryClientTransport clientTransport, uint seq, int msgId, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            clientTransport.SendToServer(new Packet(seq, msgId, NetScope.Global, string.Empty, payload, 0, payload.Length));
        }

        private static string WaitReply(ConcurrentQueue<string> replies)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                if (replies.TryDequeue(out string item))
                {
                    return item;
                }
                Thread.Sleep(10);
            }

            throw new TimeoutException("Timed out waiting for hotfix echo reply.");
        }
    }
}
