using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using StellarNet.Lite.Lockstep.Shared.Snapshot;
using StellarNet.Lite.Server.Persistence;
using StellarNet.Lite.Server.Security;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Shared.Network;
using StellarNet.Lite.Shared.Security;
using Xunit;

namespace StellarNet.Core.Tests
{
    [Collection("StellarNetRuntime")]
    public sealed class ProductionHardeningTests
    {
        private sealed class WalletDoc : IEntityDocument
        {
            public string Id { get; set; }
            public long Version { get; set; }
            public DateTime UpdatedAtUtc { get; set; }
            public int Gold { get; set; }
            public int Score { get; set; }
        }

        private sealed class SnapshotTestSimulation : ILockstepSimulation, ILockstepSnapshotable
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld
            {
                EnableWorldBounds = true,
                WorldMin = new FixVec3(Fix64.FromInt(-20), Fix64.Zero, Fix64.FromInt(-20)),
                WorldMax = new FixVec3(Fix64.FromInt(20), Fix64.Zero, Fix64.FromInt(20))
            };

            public SnapshotTestSimulation()
            {
                World.AddBody(new LockstepBody { EntityId = 1, Position = new FixVec3(Fix64.FromInt(-3), Fix64.Zero, Fix64.Zero), Radius = Fix64.Half });
                World.AddBody(new LockstepBody { EntityId = 2, Position = new FixVec3(Fix64.FromInt(3), Fix64.Zero, Fix64.Zero), Radius = Fix64.Half });
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput inp = frame.Inputs[i];
                    LockstepBody body = World.GetBody(inp.PlayerId);
                    if (body == null) continue;
                    body.Velocity = new FixVec3(Fix64.FromRaw(inp.MoveXRaw), Fix64.Zero, Fix64.FromRaw(inp.MoveZRaw));
                }
                World.Step(fixedDeltaTime);
            }

            public ulong ComputeStateHash() => World.ComputeStateHash();

            public byte[] CaptureSnapshot()
            {
                using var ms = new MemoryStream(64);
                using var bw = new BinaryWriter(ms);
                bw.Write(World.Bodies.Count);
                for (int i = 0; i < World.Bodies.Count; i++)
                {
                    LockstepBody b = World.Bodies[i];
                    bw.Write(b.EntityId);
                    bw.Write(b.Position.X.RawValue);
                    bw.Write(b.Position.Y.RawValue);
                    bw.Write(b.Position.Z.RawValue);
                    bw.Write(b.Velocity.X.RawValue);
                    bw.Write(b.Velocity.Y.RawValue);
                    bw.Write(b.Velocity.Z.RawValue);
                    bw.Write(b.Radius.RawValue);
                }
                return ms.ToArray();
            }

            public void RestoreSnapshot(byte[] snapshotBytes)
            {
                World.Clear();
                using var ms = new MemoryStream(snapshotBytes);
                using var br = new BinaryReader(ms);
                int count = br.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    World.AddBody(new LockstepBody
                    {
                        EntityId = br.ReadInt32(),
                        Position = new FixVec3(Fix64.FromRaw(br.ReadInt64()), Fix64.FromRaw(br.ReadInt64()), Fix64.FromRaw(br.ReadInt64())),
                        Velocity = new FixVec3(Fix64.FromRaw(br.ReadInt64()), Fix64.FromRaw(br.ReadInt64()), Fix64.FromRaw(br.ReadInt64())),
                        Radius = Fix64.FromRaw(br.ReadInt64())
                    });
                }
            }
        }

        [Fact]
        public void PacketCipher_RoundTrip_TamperAndReplayRejected()
        {
            byte[] key = PacketCipher.GenerateSessionKey();
            var sender = new PacketCipher(key);
            var receiver = new PacketCipher(key);

            byte[] plain = Encoding.UTF8.GetBytes("StellarNet-v2-Commercial-Payload");
            byte[] enc = sender.Encrypt(plain);

            // 1. 正常解密通过
            Assert.True(receiver.TryDecrypt(enc, out byte[] dec, out string err), err);
            Assert.Equal(plain, dec);

            // 2. 重放同一密文包被滑动窗口拦截
            Assert.False(receiver.TryDecrypt(enc, out _, out string replayErr));
            Assert.Contains("重放", replayErr);

            // 3. 篡改任意 1 字节被 HMAC-SHA256 拒绝
            byte[] enc2 = sender.Encrypt(plain);
            enc2[enc2.Length - 1] ^= 0xFF;
            Assert.False(receiver.TryDecrypt(enc2, out _, out string macErr));
            Assert.Contains("HMAC", macErr);
        }

        [Fact]
        public void BinarySyncCodec_StateMoveAndLockstepInput_ExactFixedSize()
        {
            byte[] moveBytes = BinarySyncCodec.EncodeStateMove(3.25f, -4.5f, 2.0f, -1.5f, 135f, 2, 12.5f);
            Assert.Equal(BinarySyncCodec.StateMovePacketBytes, moveBytes.Length);
            Assert.True(BinarySyncCodec.TryDecodeStateMove(moveBytes, out float x, out float z, out float vx, out float vz, out float yaw, out byte anim, out float t));
            Assert.Equal(3.25f, x);
            Assert.Equal(-4.5f, z);
            Assert.Equal(2.0f, vx);
            Assert.Equal(-1.5f, vz);
            Assert.Equal(135f, yaw);
            Assert.Equal((byte)2, anim);
            Assert.Equal(12.5f, t);

            long mx = Fix64.FromInt(1).RawValue;
            long mz = Fix64.FromInt(-1).RawValue;
            byte[] lsBytes = BinarySyncCodec.EncodeLockstepInput(7, mx, mz, 2u);
            Assert.Equal(BinarySyncCodec.LockstepInputPacketBytes, lsBytes.Length);
            Assert.True(BinarySyncCodec.TryDecodeLockstepInput(lsBytes, out int pid, out long dmx, out long dmz, out uint act));
            Assert.Equal(7, pid);
            Assert.Equal(mx, dmx);
            Assert.Equal(mz, dmz);
            Assert.Equal(2u, act);
        }

        [Fact]
        public void RateLimiter_DropsFloodAndKicksRepeatOffender()
        {
            var limiter = new ConnectionRateLimiter(packetsPerSecond: 10, burstCapacity: 10, maxPacketBytes: 1024, strikesBeforeKick: 3);
            long fixedTicks = DateTime.UtcNow.Ticks;

            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(RateLimitDecision.Allow, limiter.Evaluate(connId: 1, packetByteLength: 64, nowUtcTicksOverride: fixedTicks));
            }

            Assert.Equal(RateLimitDecision.Drop, limiter.Evaluate(1, 64, fixedTicks));
            Assert.Equal(RateLimitDecision.Drop, limiter.Evaluate(1, 64, fixedTicks));
            Assert.Equal(RateLimitDecision.Kick, limiter.Evaluate(1, 64, fixedTicks));
            Assert.Equal(1, limiter.TotalKicks);
        }

        [Fact]
        public void MovementAntiCheat_AcceptsNormalAndBlocksTeleportHack()
        {
            var ac = new MovementAntiCheatValidator(maxSpeedUnitsPerSec: 5f, toleranceMultiplier: 1.4f, teleportThresholdUnits: 4f, minX: -20f, maxX: 20f, minZ: -20f, maxZ: 20f);
            ac.SeedPosition(100, 0f, 0f, 1.0);

            // 正常 0.1s 移动 0.45 单位
            MoveValidationResult ok = ac.ValidateMove(100, 0.45f, 0f, 1.1);
            Assert.True(ok.Accepted);
            Assert.Equal(0.45f, ok.CorrectedX, 3);

            // 0.05s 瞬移 15 单位 -> 拒绝并拉回原位
            MoveValidationResult hack = ac.ValidateMove(100, 15.45f, 0f, 1.15);
            Assert.False(hack.Accepted);
            Assert.Equal(0.45f, hack.CorrectedX, 3);
            Assert.Equal(1, ac.TotalViolations);
        }

        [Fact]
        public void LockstepSnapshotReconnect_ProducesBitIdenticalStateHashAndTruncatesFrames()
        {
            var server = new LockstepFrameServer(logicTickRate: 20);
            server.RegisterPlayer(1);
            server.RegisterPlayer(2);

            var fullSim = new SnapshotTestSimulation();
            var ringBuffer = new LockstepSnapshotRingBuffer(snapshotIntervalFrames: 50, maxRetainedSnapshots: 3);
            Fix64 dt = Fix64.FromMilli(50);

            // 连续推进 230 帧（会触发第 50, 100, 150, 200 帧快照并自动截断早期帧）
            for (int f = 1; f <= 230; f++)
            {
                server.SubmitInput(new LockstepPlayerInput
                {
                    PlayerId = 1,
                    MoveXRaw = Fix64.FromInt((f % 20) < 10 ? 2 : -1).RawValue,
                    MoveZRaw = Fix64.FromInt((f % 30) < 15 ? 1 : -2).RawValue
                });
                server.SubmitInput(new LockstepPlayerInput
                {
                    PlayerId = 2,
                    MoveXRaw = Fix64.FromInt(-1).RawValue,
                    MoveZRaw = Fix64.FromInt(2).RawValue
                });

                LockstepFrameData sealedFrame = server.SealNextFrame();
                fullSim.StepFrame(sealedFrame, dt);
                ringBuffer.RecordFrame(sealedFrame, fullSim, fullSim.ComputeStateHash());
            }

            // 验证旧帧已截断（内存 O(1) 上限）
            Assert.Equal(3, ringBuffer.SnapshotCount);
            Assert.True(ringBuffer.RetainedFrameCount < 230);

            // 模拟断线重连客户端：使用「最近快照 (#200) + 30 帧增量」恢复，验证与全量 230 帧 100% 比特一致
            LockstepReconnectPlan plan = ringBuffer.BuildReconnectPlan(clientLastConfirmedFrame: 10);
            Assert.NotNull(plan.BaseSnapshot);
            Assert.Equal(200, plan.BaseSnapshot.FrameId);
            Assert.Equal(30, plan.DeltaFrames.Count);

            var reconnectSim = new SnapshotTestSimulation();
            reconnectSim.RestoreSnapshot(plan.BaseSnapshot.Payload);
            for (int i = 0; i < plan.DeltaFrames.Count; i++)
            {
                reconnectSim.StepFrame(plan.DeltaFrames[i], dt);
            }

            Assert.Equal(fullSim.ComputeStateHash(), reconnectSim.ComputeStateHash());
        }

        [Fact]
        public void WeakNetworkSimulator_InjectsLossAndLatencyDeterministically()
        {
            var sim = new WeakNetworkSimulator(WeakNetworkProfile.HarshSubway, seed: 12345);
            for (int i = 0; i < 200; i++)
            {
                sim.Enqueue(new byte[] { (byte)(i & 0xFF) }, nowMs: i * 10.0);
            }

            int delivered = 0;
            sim.DrainReady(nowMs: 10000.0, _ => delivered++);

            Assert.Equal(200, sim.TotalSubmitted);
            Assert.True(sim.TotalDropped > 10 && sim.TotalDropped < 60, $"Expected ~15% drop, got {sim.TotalDropped}");
            Assert.True(delivered > 140);
        }

        [Fact]
        public async Task WriteBehindEntityStore_PreventsConcurrentDoubleSpendAndFlushesDirty()
        {
            using var provider = new InMemoryDatabaseProvider();
            await provider.InitializeAsync();
            IRepository<WalletDoc> repo = provider.GetRepository<WalletDoc>("wallets");
            await repo.UpsertAsync(new WalletDoc { Id = "player_rich", Gold = 500, Score = 0 });

            using var store = new WriteBehindEntityStore<WalletDoc>(repo, lockStripes: 32);

            // 32 个并发请求同时尝试扣款 100 金币（总余额仅 500，严格只允许成功 5 次，绝不能出现负余额！）
            var tasks = new List<Task<(bool Success, WalletDoc Entity, string Error)>>();
            for (int i = 0; i < 32; i++)
            {
                tasks.Add(store.ExecuteCasWithRetryAsync("player_rich", doc =>
                {
                    if (doc.Gold < 100) return "金币不足";
                    doc.Gold -= 100;
                    return null;
                }));
            }

            var results = await Task.WhenAll(tasks);
            int successCount = 0;
            foreach (var r in results)
            {
                if (r.Success) successCount++;
            }

            Assert.Equal(5, successCount);
            WalletDoc finalDoc = await repo.GetAsync("player_rich");
            Assert.Equal(0, finalDoc.Gold);

            // 验证 Write-Behind 高频标脏合并 + FlushAllAsync
            for (int s = 1; s <= 20; s++)
            {
                finalDoc.Score = s * 10;
                store.EnqueueDirty(finalDoc);
            }
            Assert.Equal(1, store.PendingDirtyCount);
            int flushed = await store.FlushAllAsync();
            Assert.Equal(1, flushed);
            Assert.Equal(200, (await repo.GetAsync("player_rich")).Score);
        }

        [Fact]
        public void Production1000Ccu_LoginBurst_MaxConnections_AndRateLimiter_StayFastAndBounded()
        {
            var serializer = new LiteNetSerializer();
            var typeToMeta = new Dictionary<Type, NetMessageMeta>
            {
                { typeof(StellarNet.Lite.Shared.Protocol.C2S_Login), new NetMessageMeta(100, NetScope.Global, NetDir.C2S) },
                { typeof(StellarNet.Lite.Shared.Protocol.S2C_LoginResult), new NetMessageMeta(101, NetScope.Global, NetDir.S2C) },
                { typeof(StellarNet.Lite.Shared.Protocol.S2C_GlobalPlayerStateIncrementalSync), new NetMessageMeta(213, NetScope.Global, NetDir.S2C) },
                { typeof(StellarNet.Lite.Shared.Protocol.S2C_OnlinePlayerListSync), new NetMessageMeta(212, NetScope.Global, NetDir.S2C) }
            };
            var idToType = new Dictionary<int, Type>
            {
                { 100, typeof(StellarNet.Lite.Shared.Protocol.C2S_Login) },
                { 101, typeof(StellarNet.Lite.Shared.Protocol.S2C_LoginResult) },
                { 213, typeof(StellarNet.Lite.Shared.Protocol.S2C_GlobalPlayerStateIncrementalSync) },
                { 212, typeof(StellarNet.Lite.Shared.Protocol.S2C_OnlinePlayerListSync) }
            };
            GeneratedRegistryHub.RegisterMessageMeta(typeToMeta, idToType);
            GeneratedRegistryHub.RegisterUnauthenticatedGlobalC2S(new[] { 100 });
            NetMessageMapper.Reload();

            using var swSwitch = new StellarNet.Lite.Transports.InMemory.InMemoryNetworkSwitch();
            var serverTransport = swSwitch.CreateServerTransport();
            var cfg = new NetConfig { MaxConnections = 1000, TickRate = 60, MinClientVersion = "0.0.1" };
            var app = new StellarNet.Lite.Server.Core.ServerApp(serverTransport, serializer, cfg);
            try
            {
                app.ConfigureRateLimiter(packetsPerSecond: 60, maxPacketBytes: 16384, strikesBeforeKick: 10);
                app.RegisterUnauthenticatedGlobalProtocol(100);

                var userMod = new StellarNet.Lite.Server.Modules.ServerUserModule(app);
                app.RegisterGlobalModule(userMod);
                app.GlobalDispatcher.Register(100, (session, packet) =>
                {
                    if (serializer.Deserialize(packet.Payload, packet.PayloadOffset, packet.PayloadLength, typeof(StellarNet.Lite.Shared.Protocol.C2S_Login))
                        is StellarNet.Lite.Shared.Protocol.C2S_Login req)
                    {
                        userMod.OnC2S_Login(session, req);
                    }
                });

                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 1; i <= 1000; i++)
                {
                    byte[] payload = serializer.Serialize(new StellarNet.Lite.Shared.Protocol.C2S_Login
                    {
                        AccountId = $"Player_{i:D4}",
                        ClientVersion = "0.0.1"
                    });
                    app.OnReceivePacket(i, new Packet(1, 100, NetScope.Global, string.Empty, payload, 0, payload.Length));
                }
                app.FlushOutboundPackets();
                sw.Stop();

                Assert.Equal(1000, app.Sessions.Count);
                Assert.True(sw.ElapsedMilliseconds < 3000, $"1000-CCU login burst took too long: {sw.ElapsedMilliseconds}ms");

                // 第 1001 个连接必须被 MaxConnections 硬上限拒绝
                byte[] extraPayload = serializer.Serialize(new StellarNet.Lite.Shared.Protocol.C2S_Login { AccountId = "Overflow_1001", ClientVersion = "0.0.1" });
                app.OnReceivePacket(1001, new Packet(1, 100, NetScope.Global, string.Empty, extraPayload, 0, extraPayload.Length));
                Assert.Equal(1000, app.Sessions.Count);
                Assert.Equal(1, app.RejectedConnectionsCount);

                // 单连接高频刷包必须触发 RateLimiter 丢弃与踢出
                for (int f = 0; f < 150; f++)
                {
                    app.OnReceivePacket(1, new Packet((uint)(f + 2), 100, NetScope.Global, string.Empty, extraPayload, 0, extraPayload.Length));
                }
                Assert.True(app.RateLimiter.TotalDropped > 0);
                Assert.True(app.RateLimiter.TotalKicks >= 1);
            }
            finally
            {
                app.Dispose();
            }
        }

        [Fact]
        public void ServerUserModule_CustomAuthValidator_BlocksInvalidTokenAndAllowsValidToken()
        {
            var serializer = new LiteNetSerializer();
            GeneratedRegistryHub.RegisterMessageMeta(
                new Dictionary<Type, NetMessageMeta>
                {
                    { typeof(StellarNet.Lite.Shared.Protocol.C2S_Login), new NetMessageMeta(100, NetScope.Global, NetDir.C2S) },
                    { typeof(StellarNet.Lite.Shared.Protocol.S2C_LoginResult), new NetMessageMeta(101, NetScope.Global, NetDir.S2C) },
                    { typeof(StellarNet.Lite.Shared.Protocol.S2C_GlobalPlayerStateIncrementalSync), new NetMessageMeta(213, NetScope.Global, NetDir.S2C) }
                },
                new Dictionary<int, Type>
                {
                    { 100, typeof(StellarNet.Lite.Shared.Protocol.C2S_Login) },
                    { 101, typeof(StellarNet.Lite.Shared.Protocol.S2C_LoginResult) },
                    { 213, typeof(StellarNet.Lite.Shared.Protocol.S2C_GlobalPlayerStateIncrementalSync) }
                });
            NetMessageMapper.Reload();

            using var swSwitch = new StellarNet.Lite.Transports.InMemory.InMemoryNetworkSwitch();
            var serverTransport = swSwitch.CreateServerTransport();
            var app = new StellarNet.Lite.Server.Core.ServerApp(serverTransport, serializer, new NetConfig { MaxConnections = 100, MinClientVersion = "0.0.1" });
            var userMod = new StellarNet.Lite.Server.Modules.ServerUserModule(app);

            try
            {
                StellarNet.Lite.Server.Modules.ServerUserModule.CustomAuthValidator = (_, req) =>
                    req.Token == "valid-jwt-123" ? (true, null) : (false, "Token 无效");

                var badSession = new StellarNet.Lite.Server.Core.Session("s1", "UNAUTH", 1, 0f);
                app.RegisterSession(badSession);
                userMod.OnC2S_Login(badSession, new StellarNet.Lite.Shared.Protocol.C2S_Login { AccountId = "Alice", ClientVersion = "0.0.1", Token = "wrong" });
                Assert.Null(app.GetSessionByAccountId("Alice"));

                userMod.OnC2S_Login(badSession, new StellarNet.Lite.Shared.Protocol.C2S_Login { AccountId = "Alice", ClientVersion = "0.0.1", Token = "valid-jwt-123" });
                Assert.NotNull(app.GetSessionByAccountId("Alice"));
            }
            finally
            {
                StellarNet.Lite.Server.Modules.ServerUserModule.CustomAuthValidator = null;
                app.Dispose();
            }
        }

        [Fact]
        public void LockstepFrameServer_BoundedHistoryWindow_PreventsUnboundedMemoryGrowth()
        {
            var server = new LockstepFrameServer(logicTickRate: 20) { MaxRetainedHistoryFrames = 100 };
            server.RegisterPlayer(1);

            for (int f = 1; f <= 600; f++)
            {
                server.SealNextFrame();
            }

            Assert.Equal(600, server.CurrentFrameId);
            Assert.True(server.FrameHistory.Count <= 356, $"Expected bounded frame history, got {server.FrameHistory.Count}");

            List<LockstepFrameData> catchUp = server.GetCatchUpFrames(fromFrameIdExclusive: 550, maxCount: 200);
            Assert.Equal(50, catchUp.Count);
            Assert.Equal(551, catchUp[0].FrameId);
            Assert.Equal(600, catchUp[49].FrameId);
        }
    }
}
