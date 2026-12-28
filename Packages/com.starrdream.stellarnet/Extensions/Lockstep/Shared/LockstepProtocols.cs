using System;
using System.Collections.Generic;
using System.IO;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.Lockstep.Shared
{
    /// <summary>
    /// 单个玩家的单逻辑帧输入指令（全定点数整数编码，支持零反射二进制序列化）。
    /// </summary>
    [Serializable]
    public sealed class LockstepPlayerInput : ILiteNetSerializable
    {
        public int PlayerId;
        public long MoveXRaw;
        public long MoveZRaw;
        public uint ActionMask;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(PlayerId);
            writer.Write(MoveXRaw);
            writer.Write(MoveZRaw);
            writer.Write(ActionMask);
        }

        public void Deserialize(BinaryReader reader)
        {
            PlayerId = reader.ReadInt32();
            MoveXRaw = reader.ReadInt64();
            MoveZRaw = reader.ReadInt64();
            ActionMask = reader.ReadUInt32();
        }

        public LockstepPlayerInput Clone()
        {
            return new LockstepPlayerInput
            {
                PlayerId = PlayerId,
                MoveXRaw = MoveXRaw,
                MoveZRaw = MoveZRaw,
                ActionMask = ActionMask
            };
        }
    }

    /// <summary>
    /// 服务端广播的权威逻辑帧数据包（所有玩家输入严格按 PlayerId 升序排列）。
    /// 帧同步录像只需持久化此序列 + 初始随机种子，体积极小。
    /// </summary>
    [Serializable]
    public sealed class LockstepFrameData : ILiteNetSerializable
    {
        public int FrameId;
        public List<LockstepPlayerInput> Inputs = new List<LockstepPlayerInput>();

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(FrameId);
            int count = Inputs?.Count ?? 0;
            writer.Write(count);
            for (int i = 0; i < count; i++)
            {
                Inputs[i].Serialize(writer);
            }
        }

        public void Deserialize(BinaryReader reader)
        {
            FrameId = reader.ReadInt32();
            int count = reader.ReadInt32();
            Inputs = new List<LockstepPlayerInput>(System.Math.Max(0, count));
            for (int i = 0; i < count; i++)
            {
                var input = new LockstepPlayerInput();
                input.Deserialize(reader);
                Inputs.Add(input);
            }
        }
    }

    /// <summary>
    /// 帧同步不同步检测报告。
    /// </summary>
    public readonly struct LockstepDesyncReport
    {
        public int FrameId { get; }
        public int PlayerA { get; }
        public ulong HashA { get; }
        public int PlayerB { get; }
        public ulong HashB { get; }

        public LockstepDesyncReport(int frameId, int playerA, ulong hashA, int playerB, ulong hashB)
        {
            FrameId = frameId;
            PlayerA = playerA;
            HashA = hashA;
            PlayerB = playerB;
            HashB = hashB;
        }
    }
}
