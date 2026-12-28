using System;
using System.IO;
using StellarNet.Lite.Shared.Infrastructure;

namespace StellarNet.Lite.StateSync.Shared
{
    /// <summary>
    /// 状态同步增量脏位掩码（仅编码发生变化的字段，显著降低高频同步带宽）。
    /// </summary>
    [Flags]
    public enum StateDirtyMask : byte
    {
        None = 0,
        Position = 1 << 0,
        Rotation = 1 << 1,
        Velocity = 1 << 2,
        CustomFlags = 1 << 3
    }

    /// <summary>
    /// 位置/四元数高效量化压缩工具（纯 C#，零 UnityEngine 依赖）。
    /// - 位置默认按毫米（0.001m）量化为有符号整型/短整型；
    /// - 四元数采用 Smallest-Three 编码（仅 7 字节，相比 16 字节原始四元数节省 56% 带宽）。
    /// </summary>
    public static class StateQuantizer
    {
        public const float DefaultPositionScale = 1000f; // 1mm 精度
        private const float MaxSmallestComponent = 0.70710678f; // 1 / sqrt(2)

        public static void WritePosition(BinaryWriter writer, NetVector3 pos, float scale = DefaultPositionScale)
        {
            writer.Write((int)Math.Round(pos.X * scale));
            writer.Write((int)Math.Round(pos.Y * scale));
            writer.Write((int)Math.Round(pos.Z * scale));
        }

        public static NetVector3 ReadPosition(BinaryReader reader, float scale = DefaultPositionScale)
        {
            float inv = 1f / scale;
            return new NetVector3(
                reader.ReadInt32() * inv,
                reader.ReadInt32() * inv,
                reader.ReadInt32() * inv);
        }

        public static void WriteRotationSmallestThree(BinaryWriter writer, NetQuaternion q)
        {
            float len = (float)Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
            float x = len > 1e-6f ? q.X / len : 0f;
            float y = len > 1e-6f ? q.Y / len : 0f;
            float z = len > 1e-6f ? q.Z / len : 0f;
            float w = len > 1e-6f ? q.W / len : 1f;

            float absX = Math.Abs(x), absY = Math.Abs(y), absZ = Math.Abs(z), absW = Math.Abs(w);
            byte maxIndex = 0;
            float maxVal = absX;
            float sign = x < 0f ? -1f : 1f;

            if (absY > maxVal) { maxIndex = 1; maxVal = absY; sign = y < 0f ? -1f : 1f; }
            if (absZ > maxVal) { maxIndex = 2; maxVal = absZ; sign = z < 0f ? -1f : 1f; }
            if (absW > maxVal) { maxIndex = 3; sign = w < 0f ? -1f : 1f; }

            float a, b, c;
            switch (maxIndex)
            {
                case 0: a = y * sign; b = z * sign; c = w * sign; break;
                case 1: a = x * sign; b = z * sign; c = w * sign; break;
                case 2: a = x * sign; b = y * sign; c = w * sign; break;
                default: a = x * sign; b = y * sign; c = z * sign; break;
            }

            writer.Write(maxIndex);
            writer.Write(QuantizeUnitComponent(a));
            writer.Write(QuantizeUnitComponent(b));
            writer.Write(QuantizeUnitComponent(c));
        }

        public static NetQuaternion ReadRotationSmallestThree(BinaryReader reader)
        {
            byte maxIndex = reader.ReadByte();
            float a = DequantizeUnitComponent(reader.ReadInt16());
            float b = DequantizeUnitComponent(reader.ReadInt16());
            float c = DequantizeUnitComponent(reader.ReadInt16());

            float sumSq = a * a + b * b + c * c;
            float missing = sumSq < 1f ? (float)Math.Sqrt(1f - sumSq) : 0f;

            switch (maxIndex)
            {
                case 0: return new NetQuaternion(missing, a, b, c);
                case 1: return new NetQuaternion(a, missing, b, c);
                case 2: return new NetQuaternion(a, b, missing, c);
                default: return new NetQuaternion(a, b, c, missing);
            }
        }

        private static short QuantizeUnitComponent(float value)
        {
            float normalized = value / MaxSmallestComponent;
            if (normalized < -1f) normalized = -1f;
            else if (normalized > 1f) normalized = 1f;
            return (short)Math.Round(normalized * short.MaxValue);
        }

        private static float DequantizeUnitComponent(short quantized)
        {
            return (quantized / (float)short.MaxValue) * MaxSmallestComponent;
        }
    }

    /// <summary>
    /// 状态同步 2.0 增量实体状态帧（自定义二进制零反射序列化）。
    /// </summary>
    public sealed class QuantizedEntityDelta : ILiteNetSerializable
    {
        public int NetId;
        public int ServerTick;
        public StateDirtyMask DirtyMask;
        public NetVector3 Position;
        public NetQuaternion Rotation = NetQuaternion.Identity;
        public NetVector3 Velocity;
        public int CustomFlags;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(ServerTick);
            writer.Write((byte)DirtyMask);

            if ((DirtyMask & StateDirtyMask.Position) != 0)
            {
                StateQuantizer.WritePosition(writer, Position);
            }

            if ((DirtyMask & StateDirtyMask.Rotation) != 0)
            {
                StateQuantizer.WriteRotationSmallestThree(writer, Rotation);
            }

            if ((DirtyMask & StateDirtyMask.Velocity) != 0)
            {
                StateQuantizer.WritePosition(writer, Velocity);
            }

            if ((DirtyMask & StateDirtyMask.CustomFlags) != 0)
            {
                writer.Write(CustomFlags);
            }
        }

        public void Deserialize(BinaryReader reader)
        {
            NetId = reader.ReadInt32();
            ServerTick = reader.ReadInt32();
            DirtyMask = (StateDirtyMask)reader.ReadByte();

            if ((DirtyMask & StateDirtyMask.Position) != 0)
            {
                Position = StateQuantizer.ReadPosition(reader);
            }

            if ((DirtyMask & StateDirtyMask.Rotation) != 0)
            {
                Rotation = StateQuantizer.ReadRotationSmallestThree(reader);
            }

            if ((DirtyMask & StateDirtyMask.Velocity) != 0)
            {
                Velocity = StateQuantizer.ReadPosition(reader);
            }

            if ((DirtyMask & StateDirtyMask.CustomFlags) != 0)
            {
                CustomFlags = reader.ReadInt32();
            }
        }
    }
}
