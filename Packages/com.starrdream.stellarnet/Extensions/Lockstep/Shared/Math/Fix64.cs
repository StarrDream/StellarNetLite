using System;
using System.IO;

namespace StellarNet.Lite.Lockstep.Shared.Math
{
    /// <summary>
    /// 跨平台 100% 确定性 Q32.32 定点数（纯 C# 9.0，零 UnityEngine 依赖，严格禁止运行时浮点运算）。
    /// 支持与 FixedMathSharp 互操作（直接通过 RawValue 无损转换）。
    /// </summary>
    [Serializable]
    public readonly struct Fix64 : IEquatable<Fix64>, IComparable<Fix64>
    {
        public const int FractionalBits = 32;
        public const long OneRaw = 1L << FractionalBits;
        public const long HalfRaw = 1L << (FractionalBits - 1);

        public static readonly Fix64 Zero = new Fix64(0L);
        public static readonly Fix64 One = new Fix64(OneRaw);
        public static readonly Fix64 Half = new Fix64(HalfRaw);
        public static readonly Fix64 NegOne = new Fix64(-OneRaw);
        public static readonly Fix64 Epsilon = new Fix64(1L);

        /// <summary>
        /// 底层 Q32.32 原始整数表示（用于网络序列化与 StateHash 校验）。
        /// </summary>
        public readonly long RawValue;

        private Fix64(long rawValue)
        {
            RawValue = rawValue;
        }

        public static Fix64 FromRaw(long rawValue) => new Fix64(rawValue);
        public static Fix64 FromInt(int value) => new Fix64((long)value << FractionalBits);
        public static Fix64 FromMilli(long milli) => new Fix64((milli << FractionalBits) / 1000L);

        /// <summary>
        /// 仅用于表现层渲染转换，禁止在确定性逻辑内使用浮点结果回写。
        /// </summary>
        public float ToFloat() => (float)(RawValue / (double)OneRaw);
        public double ToDouble() => RawValue / (double)OneRaw;
        public int ToInt() => (int)(RawValue >> FractionalBits);

        public static Fix64 operator +(Fix64 a, Fix64 b) => new Fix64(a.RawValue + b.RawValue);
        public static Fix64 operator -(Fix64 a, Fix64 b) => new Fix64(a.RawValue - b.RawValue);
        public static Fix64 operator -(Fix64 a) => new Fix64(-a.RawValue);

        public static Fix64 operator *(Fix64 a, Fix64 b)
        {
            long xl = a.RawValue;
            long yl = b.RawValue;

            ulong xlo = (ulong)xl & 0x00000000FFFFFFFFUL;
            long xhi = xl >> FractionalBits;
            ulong ylo = (ulong)yl & 0x00000000FFFFFFFFUL;
            long yhi = yl >> FractionalBits;

            ulong lolo = xlo * ylo;
            long lohi = (long)xlo * yhi;
            long hilo = xhi * (long)ylo;
            long hihi = xhi * yhi;

            ulong loResult = lolo >> FractionalBits;
            long midResult1 = lohi;
            long midResult2 = hilo;
            long hiResult = hihi << FractionalBits;

            long sum = (long)loResult + midResult1 + midResult2 + hiResult;
            return new Fix64(sum);
        }

        public static Fix64 operator /(Fix64 a, Fix64 b)
        {
            if (b.RawValue == 0L) throw new DivideByZeroException("Fix64 除数为 0");
            if (a.RawValue == 0L) return Zero;

            bool negative = (a.RawValue < 0L) ^ (b.RawValue < 0L);
            ulong dividend = a.RawValue < 0L ? (ulong)(-a.RawValue) : (ulong)a.RawValue;
            ulong divisor = b.RawValue < 0L ? (ulong)(-b.RawValue) : (ulong)b.RawValue;

            // 长除法计算 (dividend << 32) / divisor，全整数 100% 确定性。
            ulong quotient = 0UL;
            ulong remainder = 0UL;

            // 先处理高 64 位 (dividend)，再处理低 32 位补零，共 96 位。
            for (int bit = 63; bit >= 0; bit--)
            {
                remainder = (remainder << 1) | ((dividend >> bit) & 1UL);
                if (remainder >= divisor)
                {
                    remainder -= divisor;
                    if (bit <= 31) quotient |= 1UL << (bit + 32);
                }
            }

            for (int bit = 31; bit >= 0; bit--)
            {
                remainder <<= 1;
                if (remainder >= divisor)
                {
                    remainder -= divisor;
                    quotient |= 1UL << bit;
                }
            }

            long signed = (long)quotient;
            return new Fix64(negative ? -signed : signed);
        }

        public static bool operator ==(Fix64 a, Fix64 b) => a.RawValue == b.RawValue;
        public static bool operator !=(Fix64 a, Fix64 b) => a.RawValue != b.RawValue;
        public static bool operator <(Fix64 a, Fix64 b) => a.RawValue < b.RawValue;
        public static bool operator >(Fix64 a, Fix64 b) => a.RawValue > b.RawValue;
        public static bool operator <=(Fix64 a, Fix64 b) => a.RawValue <= b.RawValue;
        public static bool operator >=(Fix64 a, Fix64 b) => a.RawValue >= b.RawValue;

        public static Fix64 Abs(Fix64 value) => value.RawValue < 0L ? new Fix64(-value.RawValue) : value;
        public static Fix64 Min(Fix64 a, Fix64 b) => a.RawValue <= b.RawValue ? a : b;
        public static Fix64 Max(Fix64 a, Fix64 b) => a.RawValue >= b.RawValue ? a : b;

        public static Fix64 Clamp(Fix64 value, Fix64 min, Fix64 max)
        {
            if (value.RawValue < min.RawValue) return min;
            if (value.RawValue > max.RawValue) return max;
            return value;
        }

        /// <summary>
        /// 位级确定性整数平方根（基于牛顿/逐位逼近，零浮点依赖）。
        /// </summary>
        public static Fix64 Sqrt(Fix64 value)
        {
            if (value.RawValue <= 0L) return Zero;

            ulong num = (ulong)value.RawValue;
            ulong result = 0UL;
            ulong bit = 1UL << 62;

            while (bit > num) bit >>= 2;

            for (int i = 0; i < 2; i++)
            {
                while (bit != 0UL)
                {
                    if (num >= result + bit)
                    {
                        num -= result + bit;
                        result = (result >> 1) + bit;
                    }
                    else
                    {
                        result >>= 1;
                    }

                    bit >>= 2;
                }

                if (i == 0)
                {
                    if (num > (1UL << 32) - 1UL)
                    {
                        num -= result;
                        num = (num << 32) - 0x80000000UL;
                        result = (result << 32) + 0x80000000UL;
                    }
                    else
                    {
                        num <<= 32;
                        result <<= 32;
                    }

                    bit = 1UL << 30;
                }
            }

            if (num > result) result++;
            return new Fix64((long)result);
        }

        public bool Equals(Fix64 other) => RawValue == other.RawValue;
        public override bool Equals(object obj) => obj is Fix64 other && RawValue == other.RawValue;
        public override int GetHashCode() => RawValue.GetHashCode();
        public int CompareTo(Fix64 other) => RawValue.CompareTo(other.RawValue);
        public override string ToString() => ToDouble().ToString("F4");
    }

    /// <summary>
    /// 确定性三维定点数向量。
    /// </summary>
    [Serializable]
    public struct FixVec3 : IEquatable<FixVec3>
    {
        public Fix64 X;
        public Fix64 Y;
        public Fix64 Z;

        public static readonly FixVec3 Zero = new FixVec3(Fix64.Zero, Fix64.Zero, Fix64.Zero);

        public FixVec3(Fix64 x, Fix64 y, Fix64 z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public Fix64 SqrMagnitude => X * X + Y * Y + Z * Z;
        public Fix64 Magnitude => Fix64.Sqrt(SqrMagnitude);

        public FixVec3 Normalized
        {
            get
            {
                Fix64 mag = Magnitude;
                if (mag.RawValue <= 0L) return Zero;
                return new FixVec3(X / mag, Y / mag, Z / mag);
            }
        }

        public static Fix64 Dot(FixVec3 a, FixVec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static Fix64 Distance(FixVec3 a, FixVec3 b) => (a - b).Magnitude;

        public static FixVec3 operator +(FixVec3 a, FixVec3 b) => new FixVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static FixVec3 operator -(FixVec3 a, FixVec3 b) => new FixVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static FixVec3 operator *(FixVec3 a, Fix64 s) => new FixVec3(a.X * s, a.Y * s, a.Z * s);

        public void Write(BinaryWriter writer)
        {
            writer.Write(X.RawValue);
            writer.Write(Y.RawValue);
            writer.Write(Z.RawValue);
        }

        public static FixVec3 Read(BinaryReader reader)
        {
            return new FixVec3(
                Fix64.FromRaw(reader.ReadInt64()),
                Fix64.FromRaw(reader.ReadInt64()),
                Fix64.FromRaw(reader.ReadInt64()));
        }

        public bool Equals(FixVec3 other) => X == other.X && Y == other.Y && Z == other.Z;
        public override bool Equals(object obj) => obj is FixVec3 other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = X.GetHashCode();
                hash = (hash * 397) ^ Y.GetHashCode();
                hash = (hash * 397) ^ Z.GetHashCode();
                return hash;
            }
        }

        public override string ToString() => $"({X}, {Y}, {Z})";
    }

    /// <summary>
    /// 跨平台位级确定性随机数生成器（SplitMix64，支持状态快照保存与恢复）。
    /// </summary>
    public sealed class DeterministicRandom
    {
        public ulong State { get; set; }

        public DeterministicRandom(ulong seed)
        {
            State = seed == 0UL ? 0x9E3779B97F4A7C15UL : seed;
        }

        public ulong NextUInt64()
        {
            ulong z = (State += 0x9E3779B97F4A7C15UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public int NextRange(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive) return minInclusive;
            ulong span = (ulong)(maxExclusive - minInclusive);
            return minInclusive + (int)(NextUInt64() % span);
        }

        public Fix64 NextFix64ZeroToOne()
        {
            ulong frac = NextUInt64() >> 32;
            return Fix64.FromRaw((long)frac);
        }
    }
}
