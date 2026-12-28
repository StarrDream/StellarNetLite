using System;
using System.Collections.Generic;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;

namespace StellarNet.Lite.Lockstep.Server
{
    /// <summary>
    /// 帧同步服务端权威帧调度器（纯 C#，零 UnityEngine 依赖）。
    /// 负责：
    /// 1) 收集当前逻辑帧所有玩家的输入（未提交者自动补空帧，不卡死房间）；
    /// 2) 定频封帧并按 PlayerId 升序生成权威 LockstepFrameData；
    /// 3) 保存完整历史帧列表用于断线重连批量追帧与极简录像导出；
    /// 4) 比对客户端上报的周期性 StateHash，第一时间精准捕获不同步帧。
    /// </summary>
    public sealed class LockstepFrameServer
    {
        private readonly List<int> _sortedPlayerIds = new List<int>();
        private readonly Dictionary<int, LockstepPlayerInput> _pendingInputs = new Dictionary<int, LockstepPlayerInput>();
        private readonly List<LockstepFrameData> _frameHistory = new List<LockstepFrameData>(2048);
        private readonly Dictionary<int, (int FirstPlayerId, ulong Hash)> _frameHashes = new Dictionary<int, (int, ulong)>();

        public int CurrentFrameId { get; private set; }
        public int OldestRetainedFrameId { get; private set; } = 1;
        public int MaxRetainedHistoryFrames { get; set; } = 12000; // 20Hz 下约保留 10 分钟完整帧历史，防止超长对局内存无限增长
        public ulong RandomSeed { get; }
        public int LogicTickRate { get; }
        public IReadOnlyList<LockstepFrameData> FrameHistory => _frameHistory;

        public event Action<LockstepDesyncReport> OnDesyncDetected;

        public LockstepFrameServer(ulong randomSeed = 123456789UL, int logicTickRate = 20)
        {
            RandomSeed = randomSeed;
            LogicTickRate = Math.Max(1, logicTickRate);
        }

        public void RegisterPlayer(int playerId)
        {
            if (_sortedPlayerIds.Contains(playerId)) return;
            _sortedPlayerIds.Add(playerId);
            _sortedPlayerIds.Sort();
        }

        public void UnregisterPlayer(int playerId)
        {
            _sortedPlayerIds.Remove(playerId);
            _pendingInputs.Remove(playerId);
        }

        /// <summary>
        /// 接收玩家提交的下一帧操作输入（同帧多次提交以最新输入为准）。
        /// </summary>
        public void SubmitInput(LockstepPlayerInput input)
        {
            if (input == null) return;
            if (!_sortedPlayerIds.Contains(input.PlayerId))
            {
                RegisterPlayer(input.PlayerId);
            }

            _pendingInputs[input.PlayerId] = input.Clone();
        }

        /// <summary>
        /// 封装并产出当前逻辑帧的权威广播数据包。
        /// </summary>
        public LockstepFrameData SealNextFrame()
        {
            CurrentFrameId++;
            var frame = new LockstepFrameData
            {
                FrameId = CurrentFrameId,
                Inputs = new List<LockstepPlayerInput>(_sortedPlayerIds.Count)
            };

            for (int i = 0; i < _sortedPlayerIds.Count; i++)
            {
                int playerId = _sortedPlayerIds[i];
                if (_pendingInputs.TryGetValue(playerId, out LockstepPlayerInput submitted))
                {
                    frame.Inputs.Add(submitted);
                }
                else
                {
                    frame.Inputs.Add(new LockstepPlayerInput { PlayerId = playerId });
                }
            }

            _pendingInputs.Clear();
            _frameHistory.Add(frame);

            // 超长对局历史帧自动滑窗截断（防 OOM）
            if (MaxRetainedHistoryFrames > 0 && _frameHistory.Count > MaxRetainedHistoryFrames + 256)
            {
                int removeCount = _frameHistory.Count - MaxRetainedHistoryFrames;
                _frameHistory.RemoveRange(0, removeCount);
                OldestRetainedFrameId = _frameHistory.Count > 0 ? _frameHistory[0].FrameId : CurrentFrameId + 1;
            }

            // 同步清理过期帧哈希缓存（只保留最近 256 帧）
            if (_frameHashes.Count > 320)
            {
                int cutoff = CurrentFrameId - 256;
                var stale = new List<int>(64);
                foreach (var kv in _frameHashes)
                {
                    if (kv.Key < cutoff) stale.Add(kv.Key);
                }
                for (int i = 0; i < stale.Count; i++) _frameHashes.Remove(stale[i]);
            }

            return frame;
        }

        /// <summary>
        /// 获取指定起始帧之后的批量历史帧（用于断线重连追帧与观战/录像）。
        /// </summary>
        public List<LockstepFrameData> GetCatchUpFrames(int fromFrameIdExclusive, int maxCount = 200)
        {
            int startIdx = Math.Max(0, fromFrameIdExclusive - (OldestRetainedFrameId - 1));
            if (startIdx >= _frameHistory.Count)
            {
                return new List<LockstepFrameData>(0);
            }

            int take = Math.Min(Math.Max(1, maxCount), _frameHistory.Count - startIdx);
            var batch = new List<LockstepFrameData>(take);
            for (int i = 0; i < take; i++)
            {
                batch.Add(_frameHistory[startIdx + i]);
            }

            return batch;
        }

        /// <summary>
        /// 校验客户端上报的某帧状态哈希，发现不一致立即触发 OnDesyncDetected。
        /// </summary>
        public bool ReportClientStateHash(int frameId, int playerId, ulong stateHash, out LockstepDesyncReport desyncReport)
        {
            if (!_frameHashes.TryGetValue(frameId, out var first))
            {
                _frameHashes[frameId] = (playerId, stateHash);
                desyncReport = default;
                return true;
            }

            if (first.Hash != stateHash)
            {
                desyncReport = new LockstepDesyncReport(frameId, first.FirstPlayerId, first.Hash, playerId, stateHash);
                OnDesyncDetected?.Invoke(desyncReport);
                return false;
            }

            desyncReport = default;
            return true;
        }
    }
}

namespace StellarNet.Lite.Lockstep.Client
{
    /// <summary>
    /// 业务确定性逻辑模拟器接口（纯定点数逻辑，与渲染层彻底解耦）。
    /// </summary>
    public interface ILockstepSimulation
    {
        void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime);
        ulong ComputeStateHash();
    }

    /// <summary>
    /// 帧同步客户端推进器（支持乱序缓冲、严格按 FrameId 递增步进、断线追帧快进与渲染插值系数）。
    /// </summary>
    public sealed class LockstepSimulationRunner
    {
        private readonly ILockstepSimulation _simulation;
        private readonly SortedDictionary<int, LockstepFrameData> _frameBuffer = new SortedDictionary<int, LockstepFrameData>();
        private readonly Fix64 _fixedDeltaTime;

        public int ExecutedFrameId { get; private set; }
        public int BufferedFrameCount => _frameBuffer.Count;
        public ulong LastStateHash { get; private set; }
        public int MaxCatchUpFramesPerPump { get; set; } = 16;

        public event Action<int, ulong> OnFrameExecuted;

        public LockstepSimulationRunner(ILockstepSimulation simulation, int logicTickRate = 20)
        {
            _simulation = simulation ?? throw new ArgumentNullException(nameof(simulation));
            _fixedDeltaTime = Fix64.One / Fix64.FromInt(Math.Max(1, logicTickRate));
        }

        /// <summary>
        /// 收到服务端权威帧（或断线追帧批量包）后入缓冲队列。
        /// </summary>
        public void EnqueueFrame(LockstepFrameData frame)
        {
            if (frame == null || frame.FrameId <= ExecutedFrameId) return;
            _frameBuffer[frame.FrameId] = frame;
        }

        public void EnqueueBatch(IReadOnlyList<LockstepFrameData> frames)
        {
            if (frames == null) return;
            for (int i = 0; i < frames.Count; i++)
            {
                EnqueueFrame(frames[i]);
            }
        }

        /// <summary>
        /// 按严格顺序推进所有连续就绪帧（积压多帧时自动快进追帧）。
        /// 返回本轮实际推进的逻辑帧数。
        /// </summary>
        public int PumpAvailableFrames(int? maxFramesOverride = null)
        {
            int limit = maxFramesOverride ?? MaxCatchUpFramesPerPump;
            int executed = 0;

            while (executed < limit && _frameBuffer.TryGetValue(ExecutedFrameId + 1, out LockstepFrameData nextFrame))
            {
                _frameBuffer.Remove(nextFrame.FrameId);
                _simulation.StepFrame(nextFrame, _fixedDeltaTime);
                ExecutedFrameId = nextFrame.FrameId;
                LastStateHash = _simulation.ComputeStateHash();
                OnFrameExecuted?.Invoke(ExecutedFrameId, LastStateHash);
                executed++;
            }

            return executed;
        }
    }
}
