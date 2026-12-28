using System;
using System.Collections.Generic;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.StateSync.Server
{
    /// <summary>
    /// 视野变更增量（进入视野的实体 + 离开视野的实体）。
    /// </summary>
    public sealed class AoiVisibilityDelta
    {
        public readonly List<int> Entered = new List<int>();
        public readonly List<int> Left = new List<int>();

        public void Clear()
        {
            Entered.Clear();
            Left.Clear();
        }
    }

    /// <summary>
    /// 兴趣管理（AOI）统一抽象接口。
    /// </summary>
    public interface IAoiManager
    {
        void UpdateEntity(int netId, NetVector3 position);
        void RemoveEntity(int netId);
        void QueryRadius(NetVector3 center, float radius, List<int> results, int excludeNetId = -1);
        void UpdateObserverVisibility(int observerNetId, float viewRadius, AoiVisibilityDelta delta);
        void Clear();
    }

    /// <summary>
    /// 基于 XZ 平面均匀网格的轻量级 AOI 空间索引（纯 C#，零 UnityEngine 依赖）。
    /// 支持 O(1) 实体位置更新、半径内邻居查询，以及基于观察者视距的 Enter/Leave 增量计算。
    /// </summary>
    public sealed class SpatialGridAoi : IAoiManager
    {
        private readonly float _cellSize;
        private readonly float _invCellSize;
        private readonly Dictionary<long, HashSet<int>> _cells = new Dictionary<long, HashSet<int>>();
        private readonly Dictionary<int, (long CellKey, NetVector3 Position)> _entities = new Dictionary<int, (long, NetVector3)>();
        private readonly Dictionary<int, HashSet<int>> _observerVisibleSets = new Dictionary<int, HashSet<int>>();
        private readonly List<int> _queryScratch = new List<int>(64);

        public int EntityCount => _entities.Count;

        public SpatialGridAoi(float cellSize = 20f)
        {
            if (cellSize <= 0.1f) throw new ArgumentOutOfRangeException(nameof(cellSize));
            _cellSize = cellSize;
            _invCellSize = 1f / cellSize;
        }

        public void UpdateEntity(int netId, NetVector3 position)
        {
            long newCellKey = ComputeCellKey(position.X, position.Z);

            if (_entities.TryGetValue(netId, out var existing))
            {
                if (existing.CellKey != newCellKey)
                {
                    RemoveFromCell(existing.CellKey, netId);
                    AddToCell(newCellKey, netId);
                }

                _entities[netId] = (newCellKey, position);
                return;
            }

            AddToCell(newCellKey, netId);
            _entities[netId] = (newCellKey, position);
        }

        public void RemoveEntity(int netId)
        {
            if (_entities.TryGetValue(netId, out var existing))
            {
                RemoveFromCell(existing.CellKey, netId);
                _entities.Remove(netId);
            }

            _observerVisibleSets.Remove(netId);
            foreach (HashSet<int> visibleSet in _observerVisibleSets.Values)
            {
                visibleSet.Remove(netId);
            }
        }

        public void QueryRadius(NetVector3 center, float radius, List<int> results, int excludeNetId = -1)
        {
            results.Clear();
            if (radius <= 0f || _entities.Count == 0) return;

            int minX = (int)Math.Floor((center.X - radius) * _invCellSize);
            int maxX = (int)Math.Floor((center.X + radius) * _invCellSize);
            int minZ = (int)Math.Floor((center.Z - radius) * _invCellSize);
            int maxZ = (int)Math.Floor((center.Z + radius) * _invCellSize);
            float radiusSq = radius * radius;

            for (int cx = minX; cx <= maxX; cx++)
            {
                for (int cz = minZ; cz <= maxZ; cz++)
                {
                    long key = PackCellCoords(cx, cz);
                    if (!_cells.TryGetValue(key, out HashSet<int> bucket)) continue;

                    foreach (int entityId in bucket)
                    {
                        if (entityId == excludeNetId) continue;
                        if (!_entities.TryGetValue(entityId, out var entry)) continue;

                        float dx = entry.Position.X - center.X;
                        float dz = entry.Position.Z - center.Z;
                        if (dx * dx + dz * dz <= radiusSq)
                        {
                            results.Add(entityId);
                        }
                    }
                }
            }
        }

        public void UpdateObserverVisibility(int observerNetId, float viewRadius, AoiVisibilityDelta delta)
        {
            delta.Clear();
            if (!_entities.TryGetValue(observerNetId, out var observer)) return;

            if (!_observerVisibleSets.TryGetValue(observerNetId, out HashSet<int> prevVisible))
            {
                prevVisible = new HashSet<int>();
                _observerVisibleSets[observerNetId] = prevVisible;
            }

            QueryRadius(observer.Position, viewRadius, _queryScratch, excludeNetId: observerNetId);
            var currentVisible = new HashSet<int>(_queryScratch);

            foreach (int id in currentVisible)
            {
                if (!prevVisible.Contains(id))
                {
                    delta.Entered.Add(id);
                }
            }

            foreach (int id in prevVisible)
            {
                if (!currentVisible.Contains(id))
                {
                    delta.Left.Add(id);
                }
            }

            _observerVisibleSets[observerNetId] = currentVisible;
        }

        public void Clear()
        {
            _cells.Clear();
            _entities.Clear();
            _observerVisibleSets.Clear();
        }

        private long ComputeCellKey(float x, float z)
        {
            int cx = (int)Math.Floor(x * _invCellSize);
            int cz = (int)Math.Floor(z * _invCellSize);
            return PackCellCoords(cx, cz);
        }

        private static long PackCellCoords(int cx, int cz)
        {
            return ((long)cx << 32) | (uint)cz;
        }

        private void AddToCell(long cellKey, int netId)
        {
            if (!_cells.TryGetValue(cellKey, out HashSet<int> bucket))
            {
                bucket = new HashSet<int>();
                _cells[cellKey] = bucket;
            }

            bucket.Add(netId);
        }

        private void RemoveFromCell(long cellKey, int netId)
        {
            if (_cells.TryGetValue(cellKey, out HashSet<int> bucket))
            {
                bucket.Remove(netId);
                if (bucket.Count == 0)
                {
                    _cells.Remove(cellKey);
                }
            }
        }
    }
}
