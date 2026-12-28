using System;
using System.Collections.Generic;
using StellarNet.Lite.Lockstep.Shared.Math;

namespace StellarNet.Lite.Lockstep.Shared.Physics
{
    /// <summary>
    /// 确定性碰撞体刚体模型。
    /// </summary>
    public sealed class LockstepBody
    {
        public int EntityId;
        public bool IsStatic;
        public FixVec3 Position;
        public FixVec3 Velocity;
        public Fix64 Radius;
        public FixVec3 HalfExtents;
        public bool UseBoxBounds;

        public LockstepBody Clone()
        {
            return new LockstepBody
            {
                EntityId = EntityId,
                IsStatic = IsStatic,
                Position = Position,
                Velocity = Velocity,
                Radius = Radius,
                HalfExtents = HalfExtents,
                UseBoxBounds = UseBoxBounds
            };
        }
    }

    /// <summary>
    /// 确定性碰撞事件记录。
    /// </summary>
    public readonly struct LockstepCollisionPair
    {
        public int EntityA { get; }
        public int EntityB { get; }

        public LockstepCollisionPair(int entityA, int entityB)
        {
            EntityA = entityA;
            EntityB = entityB;
        }
    }

    /// <summary>
    /// 可插拔的确定性物理世界抽象。
    /// 默认使用框架内置的 DeterministicCollisionWorld（零重型依赖），
    /// 重型 3D/2D 项目可无侵入替换为 bepuphysics1int 或定点数 Box2D 适配器。
    /// </summary>
    public interface ILockstepPhysicsWorld
    {
        void AddBody(LockstepBody body);
        bool RemoveBody(int entityId);
        LockstepBody GetBody(int entityId);
        IReadOnlyList<LockstepBody> Bodies { get; }
        IReadOnlyList<LockstepCollisionPair> LastCollisions { get; }
        void Step(Fix64 deltaTime);
        ulong ComputeStateHash();
        void Clear();
    }

    /// <summary>
    /// 内置零依赖确定性碰撞世界（纯定点数，严格按 EntityId 升序遍历，保证跨平台 100% 比特一致）。
    /// 支持球体/圆形碰撞分离、动态-静态 AABB 墙壁阻挡与 FNV-1a 状态哈希计算。
    /// </summary>
    public sealed class DeterministicCollisionWorld : ILockstepPhysicsWorld
    {
        private readonly List<LockstepBody> _sortedBodies = new List<LockstepBody>(64);
        private readonly Dictionary<int, LockstepBody> _bodyMap = new Dictionary<int, LockstepBody>(64);
        private readonly List<LockstepCollisionPair> _lastCollisions = new List<LockstepCollisionPair>(32);

        public IReadOnlyList<LockstepBody> Bodies => _sortedBodies;
        public IReadOnlyList<LockstepCollisionPair> LastCollisions => _lastCollisions;

        /// <summary>
        /// 可选世界边界（启用后动态物体自动被限制在 [MinBounds, MaxBounds] 内）。
        /// </summary>
        public bool EnableWorldBounds { get; set; }
        public FixVec3 WorldMin { get; set; } = new FixVec3(Fix64.FromInt(-50), Fix64.FromInt(-50), Fix64.FromInt(-50));
        public FixVec3 WorldMax { get; set; } = new FixVec3(Fix64.FromInt(50), Fix64.FromInt(50), Fix64.FromInt(50));

        public void AddBody(LockstepBody body)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            if (_bodyMap.ContainsKey(body.EntityId))
            {
                RemoveBody(body.EntityId);
            }

            _bodyMap[body.EntityId] = body;
            // 始终按 EntityId 严格排序插入，杜绝字典遍历非确定性。
            int insertIndex = 0;
            while (insertIndex < _sortedBodies.Count && _sortedBodies[insertIndex].EntityId < body.EntityId)
            {
                insertIndex++;
            }
            _sortedBodies.Insert(insertIndex, body);
        }

        public bool RemoveBody(int entityId)
        {
            if (!_bodyMap.Remove(entityId)) return false;
            for (int i = 0; i < _sortedBodies.Count; i++)
            {
                if (_sortedBodies[i].EntityId == entityId)
                {
                    _sortedBodies.RemoveAt(i);
                    break;
                }
            }
            return true;
        }

        public LockstepBody GetBody(int entityId)
        {
            _bodyMap.TryGetValue(entityId, out LockstepBody body);
            return body;
        }

        public void Step(Fix64 deltaTime)
        {
            _lastCollisions.Clear();

            // 1. 固定步长积分
            for (int i = 0; i < _sortedBodies.Count; i++)
            {
                LockstepBody b = _sortedBodies[i];
                if (b.IsStatic) continue;
                b.Position = b.Position + b.Velocity * deltaTime;
            }

            // 2. 确定性成对碰撞检测与最小穿透分离
            for (int i = 0; i < _sortedBodies.Count; i++)
            {
                LockstepBody a = _sortedBodies[i];
                for (int j = i + 1; j < _sortedBodies.Count; j++)
                {
                    LockstepBody b = _sortedBodies[j];
                    if (a.IsStatic && b.IsStatic) continue;

                    if (!a.UseBoxBounds && !b.UseBoxBounds)
                    {
                        ResolveSphereSphere(a, b);
                    }
                    else
                    {
                        ResolveAabbOverlap(a, b);
                    }
                }
            }

            // 3. 世界边界裁剪
            if (EnableWorldBounds)
            {
                for (int i = 0; i < _sortedBodies.Count; i++)
                {
                    LockstepBody b = _sortedBodies[i];
                    if (b.IsStatic) continue;
                    b.Position = new FixVec3(
                        Fix64.Clamp(b.Position.X, WorldMin.X, WorldMax.X),
                        Fix64.Clamp(b.Position.Y, WorldMin.Y, WorldMax.Y),
                        Fix64.Clamp(b.Position.Z, WorldMin.Z, WorldMax.Z));
                }
            }
        }

        /// <summary>
        /// 对全部排序刚体的原始 RawValue 计算 64 位 FNV-1a 确定性哈希，用于帧同步不同步检测。
        /// </summary>
        public ulong ComputeStateHash()
        {
            const ulong FnvOffset = 14695981039346656037UL;
            const ulong FnvPrime = 1099511628211UL;
            ulong hash = FnvOffset;

            for (int i = 0; i < _sortedBodies.Count; i++)
            {
                LockstepBody b = _sortedBodies[i];
                hash = Mix(hash, (ulong)b.EntityId, FnvPrime);
                hash = Mix(hash, (ulong)b.Position.X.RawValue, FnvPrime);
                hash = Mix(hash, (ulong)b.Position.Y.RawValue, FnvPrime);
                hash = Mix(hash, (ulong)b.Position.Z.RawValue, FnvPrime);
                hash = Mix(hash, (ulong)b.Velocity.X.RawValue, FnvPrime);
                hash = Mix(hash, (ulong)b.Velocity.Y.RawValue, FnvPrime);
                hash = Mix(hash, (ulong)b.Velocity.Z.RawValue, FnvPrime);
            }

            return hash;
        }

        public void Clear()
        {
            _sortedBodies.Clear();
            _bodyMap.Clear();
            _lastCollisions.Clear();
        }

        private void ResolveSphereSphere(LockstepBody a, LockstepBody b)
        {
            Fix64 minDist = a.Radius + b.Radius;
            FixVec3 delta = b.Position - a.Position;
            Fix64 sqrDist = delta.SqrMagnitude;
            Fix64 minDistSq = minDist * minDist;
            if (sqrDist >= minDistSq) return;

            _lastCollisions.Add(new LockstepCollisionPair(a.EntityId, b.EntityId));

            Fix64 dist = Fix64.Sqrt(sqrDist);
            FixVec3 normal = dist.RawValue > 0L
                ? new FixVec3(delta.X / dist, delta.Y / dist, delta.Z / dist)
                : new FixVec3(Fix64.One, Fix64.Zero, Fix64.Zero);

            Fix64 penetration = minDist - dist;
            if (!a.IsStatic && !b.IsStatic)
            {
                FixVec3 push = normal * (penetration * Fix64.Half);
                a.Position = a.Position - push;
                b.Position = b.Position + push;
            }
            else if (!a.IsStatic)
            {
                a.Position = a.Position - normal * penetration;
            }
            else if (!b.IsStatic)
            {
                b.Position = b.Position + normal * penetration;
            }
        }

        private void ResolveAabbOverlap(LockstepBody a, LockstepBody b)
        {
            FixVec3 extA = a.UseBoxBounds ? a.HalfExtents : new FixVec3(a.Radius, a.Radius, a.Radius);
            FixVec3 extB = b.UseBoxBounds ? b.HalfExtents : new FixVec3(b.Radius, b.Radius, b.Radius);

            Fix64 dx = b.Position.X - a.Position.X;
            Fix64 overlapX = (extA.X + extB.X) - Fix64.Abs(dx);
            if (overlapX <= Fix64.Zero) return;

            Fix64 dz = b.Position.Z - a.Position.Z;
            Fix64 overlapZ = (extA.Z + extB.Z) - Fix64.Abs(dz);
            if (overlapZ <= Fix64.Zero) return;

            _lastCollisions.Add(new LockstepCollisionPair(a.EntityId, b.EntityId));

            FixVec3 push;
            if (overlapX < overlapZ)
            {
                Fix64 sign = dx.RawValue < 0L ? Fix64.NegOne : Fix64.One;
                push = new FixVec3(overlapX * sign, Fix64.Zero, Fix64.Zero);
            }
            else
            {
                Fix64 sign = dz.RawValue < 0L ? Fix64.NegOne : Fix64.One;
                push = new FixVec3(Fix64.Zero, Fix64.Zero, overlapZ * sign);
            }

            if (!a.IsStatic && !b.IsStatic)
            {
                FixVec3 halfPush = push * Fix64.Half;
                a.Position = a.Position - halfPush;
                b.Position = b.Position + halfPush;
            }
            else if (!a.IsStatic)
            {
                a.Position = a.Position - push;
            }
            else if (!b.IsStatic)
            {
                b.Position = b.Position + push;
            }
        }

        private static ulong Mix(ulong hash, ulong value, ulong prime)
        {
            hash ^= value;
            hash *= prime;
            return hash;
        }
    }
}
