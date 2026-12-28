using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.StateSync.Client;
using StellarNet.Lite.StateSync.Server;
using StellarNet.Lite.StateSync.Shared;
using Xunit;

namespace StellarNet.Core.Tests
{
    public class SyncModesTests
    {
        private sealed class FakeAuthValidator : IHttpAuthValidator
        {
            public Task<(bool IsValid, string UserId, string Error)> ValidateAsync(string bearerToken, CancellationToken ct = default)
            {
                if (bearerToken == "valid-token-123")
                {
                    return Task.FromResult((true, "user_42", string.Empty));
                }

                return Task.FromResult((false, string.Empty, "Invalid token"));
            }
        }

        private sealed class BuyReq { public string ItemId; public int Count; }
        private sealed class BuyResp { public string UserId; public int TotalExecutions; }

        [Fact]
        public async Task HttpWeakNet_Auth_Idempotency_AndRealHttpListener()
        {
            var router = new HttpWeakNetRouter();
            router.AuthValidator = new FakeAuthValidator();

            int executionCount = 0;
            router.Register<BuyReq, BuyResp>("/api/shop/buy", HttpMethodType.Post, (ctx, req) =>
            {
                int current = Interlocked.Increment(ref executionCount);
                return Task.FromResult(new BuyResp { UserId = ctx.UserId, TotalExecutions = current });
            }, allowAnonymous: false);

            // 1. In-memory transport: unauthorized request rejected (401)
            var memClient = new StellarNetHttpClient(new InMemoryHttpTransportClient(router));
            HttpResult<BuyResp> unauth = await memClient.PostAsync<BuyReq, BuyResp>("/api/shop/buy", new BuyReq { ItemId = "sword", Count = 1 }, autoRetry: false);
            Assert.False(unauth.Success);
            Assert.Equal(401, unauth.StatusCode);

            // 2. Authorized + IdempotencyKey: sending twice only executes business handler ONCE
            memClient.BearerToken = "valid-token-123";
            HttpResult<BuyResp> r1 = await memClient.PostAsync<BuyReq, BuyResp>("/api/shop/buy", new BuyReq { ItemId = "sword", Count = 1 }, idempotencyKey: "order-999");
            HttpResult<BuyResp> r2 = await memClient.PostAsync<BuyReq, BuyResp>("/api/shop/buy", new BuyReq { ItemId = "sword", Count = 1 }, idempotencyKey: "order-999");
            Assert.True(r1.Success);
            Assert.True(r2.Success);
            Assert.Equal("user_42", r1.Data.UserId);
            Assert.Equal(1, r1.Data.TotalExecutions);
            Assert.Equal(1, r2.Data.TotalExecutions);
            Assert.Equal(1, executionCount);

            // 3. Real HttpListener + DotNetHttpTransportClient end-to-end
            int freePort = GetFreeTcpPort();
            using var listenerHost = new HttpWeakNetListenerHost(router, freePort);
            listenerHost.Start();

            using var httpTransport = new DotNetHttpTransportClient($"http://127.0.0.1:{freePort}");
            var realClient = new StellarNetHttpClient(httpTransport) { BearerToken = "valid-token-123" };
            HttpResult<BuyResp> r3 = await realClient.PostAsync<BuyReq, BuyResp>("/api/shop/buy", new BuyReq { ItemId = "shield", Count = 1 }, idempotencyKey: "order-1000");
            Assert.True(r3.Success, r3.ErrorMessage);
            Assert.Equal("user_42", r3.Data.UserId);
            Assert.Equal(2, r3.Data.TotalExecutions);
        }

        [Fact]
        public void StateSync2_QuantizedDelta_SpatialGridAoi_AndReconciliation()
        {
            // 1. Quantized delta binary roundtrip & accuracy
            var delta = new QuantizedEntityDelta
            {
                NetId = 77,
                ServerTick = 1234,
                DirtyMask = StateDirtyMask.Position | StateDirtyMask.Rotation,
                Position = new NetVector3(12.345f, -3.5f, 98.765f),
                Rotation = new NetQuaternion(0f, 0.70710678f, 0f, 0.70710678f)
            };

            byte[] bytes;
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                delta.Serialize(writer);
                bytes = ms.ToArray();
            }

            // NetId(4) + Tick(4) + Mask(1) + Pos(12) + Smallest3Quat(7) = 28 bytes!
            Assert.Equal(28, bytes.Length);

            var decoded = new QuantizedEntityDelta();
            using (var ms = new MemoryStream(bytes))
            using (var reader = new BinaryReader(ms))
            {
                decoded.Deserialize(reader);
            }

            Assert.Equal(77, decoded.NetId);
            Assert.Equal(1234, decoded.ServerTick);
            Assert.True(NetVector3.Distance(delta.Position, decoded.Position) < 0.002f);
            Assert.True(NetQuaternion.Angle(delta.Rotation, decoded.Rotation) < 0.2f);

            // 2. SpatialGridAoi Enter / Leave delta
            var aoi = new SpatialGridAoi(cellSize: 10f);
            var visDelta = new AoiVisibilityDelta();
            aoi.UpdateEntity(1, new NetVector3(0f, 0f, 0f));
            aoi.UpdateEntity(2, new NetVector3(5f, 0f, 0f));
            aoi.UpdateEntity(3, new NetVector3(50f, 0f, 0f));

            aoi.UpdateObserverVisibility(1, viewRadius: 15f, visDelta);
            Assert.Contains(2, visDelta.Entered);
            Assert.DoesNotContain(3, visDelta.Entered);

            // Move entity 2 far away and entity 3 close
            aoi.UpdateEntity(2, new NetVector3(40f, 0f, 0f));
            aoi.UpdateEntity(3, new NetVector3(8f, 0f, 0f));
            aoi.UpdateObserverVisibility(1, viewRadius: 15f, visDelta);
            Assert.Contains(3, visDelta.Entered);
            Assert.Contains(2, visDelta.Left);

            // 3. Client Prediction + Server Reconciliation replay
            var buffer = new PredictionReconciliationBuffer<float, float>();
            float state = 0f;
            for (int tick = 1; tick <= 5; tick++)
            {
                state += 1f;
                buffer.RecordPrediction(tick, 1f, state);
            }

            // Server corrects tick 2 from 2.0 -> 1.5 (e.g. obstacle block); ticks 3,4,5 must replay => 1.5 + 3 = 4.5
            bool corrected = buffer.Reconcile(
                authoritativeTick: 2,
                authoritativeState: 1.5f,
                isWithinTolerance: (pred, auth) => Math.Abs(pred - auth) < 0.01f,
                simulateStep: (s, input) => s + input,
                out float reconciledState);

            Assert.True(corrected);
            Assert.Equal(4.5f, reconciledState, 4);
            Assert.Equal(3, buffer.PendingCount);
        }

        private sealed class DemoLockstepSim : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld { EnableWorldBounds = true };
            private readonly DeterministicRandom _rng;
            private readonly Fix64 _moveSpeed = Fix64.FromInt(6);

            public DemoLockstepSim(ulong seed)
            {
                _rng = new DeterministicRandom(seed);

                // 4 dynamic player bodies + 1 static obstacle box
                for (int id = 1; id <= 4; id++)
                {
                    World.AddBody(new LockstepBody
                    {
                        EntityId = id,
                        Position = new FixVec3(Fix64.FromInt((id - 2) * 3), Fix64.Zero, Fix64.FromInt((id % 2) * 2)),
                        Radius = Fix64.One
                    });
                }

                World.AddBody(new LockstepBody
                {
                    EntityId = 100,
                    IsStatic = true,
                    UseBoxBounds = true,
                    Position = FixVec3.Zero,
                    HalfExtents = new FixVec3(Fix64.FromInt(2), Fix64.One, Fix64.FromInt(2))
                });
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput input = frame.Inputs[i];
                    LockstepBody body = World.GetBody(input.PlayerId);
                    if (body == null) continue;

                    var dir = new FixVec3(Fix64.FromRaw(input.MoveXRaw), Fix64.Zero, Fix64.FromRaw(input.MoveZRaw));
                    if (dir.SqrMagnitude.RawValue > 0L)
                    {
                        dir = dir.Normalized;
                    }

                    // Occasional deterministic impulse on action bit 1
                    Fix64 boost = (input.ActionMask & 1u) != 0 ? Fix64.FromInt(2) : Fix64.One;
                    if ((input.ActionMask & 2u) != 0)
                    {
                        int jitter = _rng.NextRange(-1, 2);
                        dir = dir + new FixVec3(Fix64.FromInt(jitter), Fix64.Zero, Fix64.Zero);
                    }

                    body.Velocity = dir * (_moveSpeed * boost);
                }

                World.Step(fixedDeltaTime);
            }

            public ulong ComputeStateHash() => World.ComputeStateHash() ^ _rng.State;
        }

        [Fact]
        public void Lockstep_1000Frames_TwoClients_BitExactHash_AndReconnectCatchUp()
        {
            const ulong seed = 20261228UL;
            const int totalFrames = 1000;

            var server = new LockstepFrameServer(randomSeed: seed, logicTickRate: 20);
            for (int p = 1; p <= 4; p++) server.RegisterPlayer(p);

            var simA = new DemoLockstepSim(seed);
            var simB = new DemoLockstepSim(seed);
            var runnerA = new LockstepSimulationRunner(simA, logicTickRate: 20);
            var runnerB = new LockstepSimulationRunner(simB, logicTickRate: 20);

            var inputGen = new DeterministicRandom(9999UL);
            bool desyncFired = false;
            server.OnDesyncDetected += _ => desyncFired = true;

            for (int f = 1; f <= totalFrames; f++)
            {
                for (int p = 1; p <= 4; p++)
                {
                    int mx = inputGen.NextRange(-1, 2);
                    int mz = inputGen.NextRange(-1, 2);
                    uint action = (uint)inputGen.NextRange(0, 4);
                    server.SubmitInput(new LockstepPlayerInput
                    {
                        PlayerId = p,
                        MoveXRaw = Fix64.FromInt(mx).RawValue,
                        MoveZRaw = Fix64.FromInt(mz).RawValue,
                        ActionMask = action
                    });
                }

                LockstepFrameData authFrame = server.SealNextFrame();
                runnerA.EnqueueFrame(authFrame);
                runnerB.EnqueueFrame(authFrame);

                Assert.Equal(1, runnerA.PumpAvailableFrames());
                Assert.Equal(1, runnerB.PumpAvailableFrames());
                Assert.Equal(runnerA.LastStateHash, runnerB.LastStateHash);

                if (f % 50 == 0)
                {
                    Assert.True(server.ReportClientStateHash(f, 1, runnerA.LastStateHash, out _));
                    Assert.True(server.ReportClientStateHash(f, 2, runnerB.LastStateHash, out _));
                }
            }

            Assert.False(desyncFired);
            Assert.Equal(totalFrames, runnerA.ExecutedFrameId);

            // 3rd client reconnects/joins late at frame 1000 -> downloads serialized frames & fast-forwards!
            List<LockstepFrameData> catchUp = server.GetCatchUpFrames(0, totalFrames);
            Assert.Equal(totalFrames, catchUp.Count);

            var simC = new DemoLockstepSim(seed);
            var runnerC = new LockstepSimulationRunner(simC, logicTickRate: 20);
            foreach (LockstepFrameData frame in catchUp)
            {
                // Roundtrip binary serialization to prove wire fidelity
                using var ms = new MemoryStream();
                using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) frame.Serialize(w);
                ms.Position = 0;
                var wireFrame = new LockstepFrameData();
                using (var r = new BinaryReader(ms)) wireFrame.Deserialize(r);
                runnerC.EnqueueFrame(wireFrame);
            }

            int replayed = runnerC.PumpAvailableFrames(maxFramesOverride: totalFrames);
            Assert.Equal(totalFrames, replayed);
            Assert.Equal(runnerA.LastStateHash, runnerC.LastStateHash);

            // Verify desync detector immediately flags a tampered hash
            bool hashOk = server.ReportClientStateHash(totalFrames, 3, runnerC.LastStateHash ^ 0xFFUL, out LockstepDesyncReport report);
            Assert.False(hashOk);
            Assert.True(desyncFired);
            Assert.Equal(totalFrames, report.FrameId);
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
