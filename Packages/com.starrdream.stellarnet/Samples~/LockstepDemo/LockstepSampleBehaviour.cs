using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using UnityEngine;

namespace StellarNet.Lite.Samples.LockstepDemo
{
    /// <summary>
    /// 挂到任意空 GameObject 即可在 Unity Editor 中直观体验：
    /// 帧同步确定性定点数 (Fix64) + DeterministicCollisionWorld + 双端 StateHash 实时校验。
    /// </summary>
    public sealed class LockstepSampleBehaviour : MonoBehaviour
    {
        private sealed class ArenaSimulation : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld { EnableWorldBounds = true };
            private readonly Fix64 _speed = Fix64.FromInt(5);

            public ArenaSimulation()
            {
                World.AddBody(new LockstepBody { EntityId = 1, Position = new FixVec3(Fix64.FromInt(-2), Fix64.Zero, Fix64.Zero), Radius = Fix64.One });
                World.AddBody(new LockstepBody { EntityId = 2, Position = new FixVec3(Fix64.FromInt(2), Fix64.Zero, Fix64.Zero), Radius = Fix64.One });
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput input = frame.Inputs[i];
                    LockstepBody body = World.GetBody(input.PlayerId);
                    if (body == null) continue;
                    var dir = new FixVec3(Fix64.FromRaw(input.MoveXRaw), Fix64.Zero, Fix64.FromRaw(input.MoveZRaw));
                    body.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _speed;
                }

                World.Step(fixedDeltaTime);
            }

            public ulong ComputeStateHash() => World.ComputeStateHash();
        }

        private LockstepFrameServer _server;
        private ArenaSimulation _simA;
        private ArenaSimulation _simB;
        private LockstepSimulationRunner _runnerA;
        private LockstepSimulationRunner _runnerB;
        private float _accumulator;
        private const float FixedStepSec = 0.05f; // 20Hz 逻辑帧

        private void Start()
        {
            _server = new LockstepFrameServer(randomSeed: 2026UL, logicTickRate: 20);
            _server.RegisterPlayer(1);
            _server.RegisterPlayer(2);
            _server.OnDesyncDetected += report =>
                Debug.LogError($"[LockstepDemo] Desync at Frame {report.FrameId}: P{report.PlayerA}={report.HashA:X16} vs P{report.PlayerB}={report.HashB:X16}");

            _simA = new ArenaSimulation();
            _simB = new ArenaSimulation();
            _runnerA = new LockstepSimulationRunner(_simA, 20);
            _runnerB = new LockstepSimulationRunner(_simB, 20);
        }

        private void Update()
        {
            _accumulator += Time.deltaTime;
            while (_accumulator >= FixedStepSec)
            {
                _accumulator -= FixedStepSec;

                int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                _server.SubmitInput(new LockstepPlayerInput
                {
                    PlayerId = 1,
                    MoveXRaw = Fix64.FromInt(h).RawValue,
                    MoveZRaw = Fix64.FromInt(v).RawValue
                });
                _server.SubmitInput(new LockstepPlayerInput
                {
                    PlayerId = 2,
                    MoveXRaw = Fix64.FromInt(-h).RawValue,
                    MoveZRaw = Fix64.FromInt(-v).RawValue
                });

                LockstepFrameData frame = _server.SealNextFrame();
                _runnerA.EnqueueFrame(frame);
                _runnerB.EnqueueFrame(frame);
                _runnerA.PumpAvailableFrames();
                _runnerB.PumpAvailableFrames();

                if (frame.FrameId % 20 == 0)
                {
                    _server.ReportClientStateHash(frame.FrameId, 1, _runnerA.LastStateHash, out _);
                    _server.ReportClientStateHash(frame.FrameId, 2, _runnerB.LastStateHash, out _);
                    LockstepBody p1 = _simA.World.GetBody(1);
                    Debug.Log($"[LockstepDemo] Frame={frame.FrameId}, Hash={_runnerA.LastStateHash:X16} (Match={_runnerA.LastStateHash == _runnerB.LastStateHash}), P1=({p1.Position.X.ToFloat():F2}, {p1.Position.Z.ToFloat():F2})");
                }
            }
        }
    }
}
