using System;
using System.Collections.Generic;

namespace StellarNet.Lite.StateSync.Client
{
    /// <summary>
    /// 通用客户端输入预测与服务端权威回滚校正缓冲（Reconciliation Buffer，纯 C# 零 UnityEngine 依赖）。
    /// 工作流：
    /// 1) 本地每个 Tick 调用 RecordPrediction(tick, input, predictedState) 记录预测轨迹；
    /// 2) 收到服务端权威快照 (serverTick, authoritativeState) 后调用 Reconcile(...)；
    /// 3) 若预测误差超出阈值，自动回退到 authoritativeState 并按序重放所有 tick > serverTick 的未确认输入。
    /// </summary>
    public sealed class PredictionReconciliationBuffer<TInput, TState>
    {
        private struct PredictionRecord
        {
            public int Tick;
            public TInput Input;
            public TState PredictedState;
        }

        private readonly List<PredictionRecord> _history = new List<PredictionRecord>(128);
        private readonly int _maxHistoryLength;

        public int PendingCount => _history.Count;
        public int TotalReconciliations { get; private set; }

        public PredictionReconciliationBuffer(int maxHistoryLength = 256)
        {
            _maxHistoryLength = Math.Max(16, maxHistoryLength);
        }

        public void RecordPrediction(int tick, TInput input, TState predictedState)
        {
            _history.Add(new PredictionRecord
            {
                Tick = tick,
                Input = input,
                PredictedState = predictedState
            });

            if (_history.Count > _maxHistoryLength)
            {
                _history.RemoveAt(0);
            }
        }

        /// <summary>
        /// 用服务端权威快照校验并按需重放未确认输入。
        /// 返回是否发生了回滚校正，以及最终校正后的当前状态。
        /// </summary>
        public bool Reconcile(
            int authoritativeTick,
            TState authoritativeState,
            Func<TState, TState, bool> isWithinTolerance,
            Func<TState, TInput, TState> simulateStep,
            out TState reconciledState)
        {
            if (isWithinTolerance == null) throw new ArgumentNullException(nameof(isWithinTolerance));
            if (simulateStep == null) throw new ArgumentNullException(nameof(simulateStep));

            int matchIndex = -1;
            for (int i = 0; i < _history.Count; i++)
            {
                if (_history[i].Tick == authoritativeTick)
                {
                    matchIndex = i;
                    break;
                }
            }

            // 丢弃所有 <= authoritativeTick 的已确认历史输入，保留其后的未确认输入。
            if (matchIndex >= 0)
            {
                TState recordedAtTick = _history[matchIndex].PredictedState;
                bool matched = isWithinTolerance(recordedAtTick, authoritativeState);
                _history.RemoveRange(0, matchIndex + 1);

                if (matched)
                {
                    reconciledState = _history.Count > 0 ? _history[_history.Count - 1].PredictedState : authoritativeState;
                    return false;
                }
            }
            else
            {
                _history.RemoveAll(r => r.Tick <= authoritativeTick);
            }

            // 预测偏离阈值：从服务端权威态开始，逐帧重放所有未确认输入！
            TState current = authoritativeState;
            for (int i = 0; i < _history.Count; i++)
            {
                PredictionRecord rec = _history[i];
                current = simulateStep(current, rec.Input);
                rec.PredictedState = current;
                _history[i] = rec;
            }

            TotalReconciliations++;
            reconciledState = current;
            return true;
        }

        public void Clear()
        {
            _history.Clear();
        }
    }
}
