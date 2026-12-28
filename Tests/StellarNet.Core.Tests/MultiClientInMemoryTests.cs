using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.InMemory;
using Xunit;

namespace StellarNet.Core.Tests
{
    public sealed class C2S_EchoTest
    {
        public string Sender;
        public string Payload;
    }

    public sealed class S2C_EchoTest
    {
        public string Reply;
        public int ConnectionId;
    }

    [Collection("StellarNetRuntime")]
    public class MultiClientInMemoryTests
    {
        private static void RegisterTestProtocols()
        {
            var typeToMeta = new Dictionary<Type, NetMessageMeta>
            {
                { typeof(C2S_EchoTest), new NetMessageMeta(9001, NetScope.Global, NetDir.C2S) },
                { typeof(S2C_EchoTest), new NetMessageMeta(9002, NetScope.Global, NetDir.S2C) }
            };
            var idToType = new Dictionary<int, Type>
            {
                { 9001, typeof(C2S_EchoTest) },
                { 9002, typeof(S2C_EchoTest) }
            };

            GeneratedRegistryHub.RegisterMessageMeta(typeToMeta, idToType);
            GeneratedRegistryHub.RegisterUnauthenticatedGlobalC2S(new[] { 9001 });
            NetMessageMapper.Reload();
        }

        [Fact]
        public void PureDotNet8_ServerAndThreeClients_ExchangeMessagesOverInMemorySwitch()
        {
            RegisterTestProtocols();

            using var networkSwitch = new InMemoryNetworkSwitch();
            networkSwitch.Profile.OneWayLatencyMs = 5;

            var serverTransport = networkSwitch.CreateServerTransport();
            var config = new NetConfig { TickRate = 60 };

            using var serverContext = new StellarNetServerContext(
                serverTransport,
                config,
                registerServerAction: (serverApp, deserialize) =>
                {
                    serverApp.GlobalDispatcher.Register(9001, (session, packet) =>
                    {
                        var req = (C2S_EchoTest)deserialize(packet.Payload, packet.PayloadOffset, packet.PayloadLength, typeof(C2S_EchoTest));
                        serverApp.SendMessageToSession(session, new S2C_EchoTest
                        {
                            Reply = $"Echo:{req.Sender}:{req.Payload}",
                            ConnectionId = session.ConnectionId
                        });
                    });
                },
                unauthenticatedMsgIds: new[] { 9001 },
                name: "TestServer");

            serverContext.Start();

            const int clientCount = 3;
            var clients = new List<StellarNetClientContext>(clientCount);
            var receivedReplies = new ConcurrentDictionary<string, string>();
            var connectedCount = 0;

            try
            {
                for (int i = 0; i < clientCount; i++)
                {
                    string clientName = $"Bot_{i + 1}";
                    var clientTransport = networkSwitch.CreateClientTransport();
                    var clientContext = new StellarNetClientContext(
                        clientTransport,
                        registerClientAction: (clientApp, deserialize) =>
                        {
                            clientApp.GlobalDispatcher.Register(9002, packet =>
                            {
                                var resp = (S2C_EchoTest)deserialize(packet.Payload, packet.PayloadOffset, packet.PayloadLength, typeof(S2C_EchoTest));
                                receivedReplies[clientName] = resp.Reply;
                            });
                        },
                        clientId: clientName);

                    clientContext.OnConnected += ctx =>
                    {
                        Interlocked.Increment(ref connectedCount);
                        ctx.Send(new C2S_EchoTest { Sender = ctx.ClientId, Payload = "HelloV2" });
                    };

                    clients.Add(clientContext);
                    clientContext.Start();
                }

                // Wait up to 3 seconds for all 3 clients to connect and receive echo replies.
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && receivedReplies.Count < clientCount)
                {
                    Thread.Sleep(15);
                }

                Assert.Equal(clientCount, connectedCount);
                Assert.Equal(clientCount, receivedReplies.Count);
                Assert.Equal("Echo:Bot_1:HelloV2", receivedReplies["Bot_1"]);
                Assert.Equal("Echo:Bot_2:HelloV2", receivedReplies["Bot_2"]);
                Assert.Equal("Echo:Bot_3:HelloV2", receivedReplies["Bot_3"]);
            }
            finally
            {
                for (int i = 0; i < clients.Count; i++)
                {
                    clients[i].Dispose();
                }
            }
        }

        [Fact]
        public void NetMath_PureCSharpTypes_WorkWithoutUnityEngine()
        {
            var a = new NetVector3(0f, 0f, 0f);
            var b = new NetVector3(3f, 4f, 0f);
            Assert.Equal(5f, NetVector3.Distance(a, b), 4);
            Assert.Equal(new NetVector3(1.5f, 2f, 0f), NetVector3.Lerp(a, b, 0.5f));
            Assert.Equal(0f, NetQuaternion.Angle(NetQuaternion.Identity, NetQuaternion.Identity), 4);
        }
    }
}
