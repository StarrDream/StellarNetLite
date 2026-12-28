using System;
using System.Collections.Generic;
using StellarNet.Lite.Lockstep.Shared;

namespace StellarNet.Lite.Lockstep.Shared.Snapshot
{
    /// <summary>
    /// 可快照的确定性逻辑仿真接口。
    /// 实现此接口后，长对局（15分钟~数小时）断线重连只需下发「最近快照 + 增量帧」，
    /// 无需从第 0 帧重新追演数万帧，同时支持录像进度条毫秒级跳转。
    /// </summary>
    public interface ILockstepSnapshotable
    {
        byte[] CaptureSnapshot();
        void RestoreSnapshot(byte[] snapshotBytes);
    }

    /// <summary>
    /// 单个权威逻辑快照条目。
    /// </summary>
    public sealed class LockstepSnapshotEntry
    {
        public int FrameId { get; }
        public ulong StateHash { get; }
        public byte[] Payload { get; }

        public LockstepSnapshotEntry(int frameId, ulong stateHash, byte[] payload)
        {
            FrameId = frameId;
            StateHash = stateHash;
            Payload = payload ?? Array.Empty<byte>();
        }
    }

    /// <summary>
    /// 断线重连恢复计划（包含可选基准快照 + 其后的增量帧列表）。
    /// </summary>
    public sealed class LockstepReconnectPlan
    {
        public LockstepSnapshotEntry BaseSnapshot { get; }
        public List<LockstepFrameData> DeltaFrames { get; }

        public LockstepReconnectPlan(LockstepSnapshotEntry baseSnapshot, List<LockstepFrameData> deltaFrames)
        {
            BaseSnapshot = baseSnapshot;
            DeltaFrames = deltaFrames ?? new List<LockstepFrameData>();
        }
    }

    /// <summary>
    /// 长对局快照与帧历史截断管理器（O(1) 内存上限）。
    /// 每隔 SnapshotIntervalFrames 帧自动保存一次权威快照，并截断早于保留窗口的旧帧，
    /// 彻底解决长对局内存膨胀与断线重连追帧卡顿问题。
    /// </summary>
    public sealed class LockstepSnapshotRingBuffer
    {
        private readonly object _lock = new object();
        private readonly List<LockstepSnapshotEntry> _snapshots = new List<LockstepSnapshotEntry>(16);
        private readonly List<LockstepFrameData> _retainedFrames = new List<LockstepFrameData>(512);

        public int SnapshotIntervalFrames { get; }
        public int MaxRetainedSnapshots { get; }

        public int RetainedFrameCount
        {
            get { lock (_lock) return _retainedFrames.Count; }
        }

        public int SnapshotCount
        {
            get { lock (_lock) return _snapshots.Count; }
        }

        public LockstepSnapshotRingBuffer(int snapshotIntervalFrames = 200, int maxRetainedSnapshots = 6)
        {
            SnapshotIntervalFrames = System.Math.Max(10, snapshotIntervalFrames);
            MaxRetainedSnapshots = System.Math.Max(2, maxRetainedSnapshots);
        }

        /// <summary>
        /// 追加新封帧；当命中快照周期时自动回调捕获快照并裁剪过期帧历史。
        /// </summary>
        public bool RecordFrame(LockstepFrameData frame, ILockstepSnapshotable snapshotable = null, ulong stateHash = 0UL)
        {
            if (frame == null) return false;

            lock (_lock)
            {
                _retainedFrames.Add(frame);

                if (snapshotable != null && frame.FrameId > 0 && (frame.FrameId % SnapshotIntervalFrames) == 0)
                {
                    byte[] bytes = snapshotable.CaptureSnapshot();
                    AddSnapshotLocked(new LockstepSnapshotEntry(frame.FrameId, stateHash, bytes));
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// 手动写入一个快照点并触发旧帧截断。
        /// </summary>
        public void AddSnapshot(int frameId, ulong stateHash, byte[] payload)
        {
            lock (_lock)
            {
                AddSnapshotLocked(new LockstepSnapshotEntry(frameId, stateHash, payload));
            }
        }

        /// <summary>
        /// 为断线重连客户端或录像跳转计算最优恢复计划（优先取不大于目标帧的最近快照 + 后续增量帧）。
        /// </summary>
        public LockstepReconnectPlan BuildReconnectPlan(int clientLastConfirmedFrame = 0)
        {
            lock (_lock)
            {
                LockstepSnapshotEntry bestSnap = null;
                if (_snapshots.Count > 0)
                {
                    LockstepSnapshotEntry latest = _snapshots[_snapshots.Count - 1];
                    // 如果客户端落后超过了最新快照，直接使用最新快照一步到位，避免追演大量旧帧
                    if (latest.FrameId > clientLastConfirmedFrame)
                    {
                        bestSnap = latest;
                    }
                }

                int startAfterFrame = bestSnap != null ? bestSnap.FrameId : clientLastConfirmedFrame;
                var delta = new List<LockstepFrameData>();
                for (int i = 0; i < _retainedFrames.Count; i++)
                {
                    LockstepFrameData f = _retainedFrames[i];
                    if (f.FrameId > startAfterFrame)
                    {
                        delta.Add(f);
                    }
                }

                return new LockstepReconnectPlan(bestSnap, delta);
            }
        }

        /// <summary>
        /// 为录像进度条跳转查找 <= targetFrame 的最近快照点。
        /// </summary>
        public LockstepSnapshotEntry FindNearestSnapshotAtOrBefore(int targetFrame)
        {
            lock (_lock)
            {
                LockstepSnapshotEntry best = null;
                for (int i = 0; i < _snapshots.Count; i++)
                {
                    if (_snapshots[i].FrameId <= targetFrame)
                    {
                        best = _snapshots[i];
                    }
                    else
                    {
                        break;
                    }
                }
                return best;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _snapshots.Clear();
                _retainedFrames.Clear();
            }
        }

        private void AddSnapshotLocked(LockstepSnapshotEntry entry)
        {
            _snapshots.Add(entry);
            while (_snapshots.Count > MaxRetainedSnapshots)
            {
                _snapshots.RemoveAt(0);
            }

            // 仅保留最早留存快照之后的帧，截断更早的历史帧以保证内存恒定 O(1)
            int oldestSnapshotFrame = _snapshots[0].FrameId;
            int removeCount = 0;
            while (removeCount < _retainedFrames.Count && _retainedFrames[removeCount].FrameId <= oldestSnapshotFrame)
            {
                removeCount++;
            }
            if (removeCount > 0)
            {
                _retainedFrames.RemoveRange(0, removeCount);
            }
        }
    }
}
