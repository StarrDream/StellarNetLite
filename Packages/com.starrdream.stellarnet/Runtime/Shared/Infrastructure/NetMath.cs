using System;

namespace StellarNet.Lite.Shared.Infrastructure
{
    /// <summary>
    /// 纯 C# 三维向量，零 UnityEngine 依赖。
    /// 用于纯服务端逻辑、协议数据结构及状态同步核心。
    /// </summary>
    [Serializable]
    public struct NetVector3 : IEquatable<NetVector3>
    {
        public float X;
        public float Y;
        public float Z;

        public static readonly NetVector3 Zero = new NetVector3(0f, 0f, 0f);
        public static readonly NetVector3 One = new NetVector3(1f, 1f, 1f);
        public static readonly NetVector3 Up = new NetVector3(0f, 1f, 0f);
        public static readonly NetVector3 Forward = new NetVector3(0f, 0f, 1f);

        public NetVector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public float SqrMagnitude => X * X + Y * Y + Z * Z;

        public float Magnitude => (float)Math.Sqrt(SqrMagnitude);

        public NetVector3 Normalized
        {
            get
            {
                float mag = Magnitude;
                return mag > 1e-6f ? new NetVector3(X / mag, Y / mag, Z / mag) : Zero;
            }
        }

        public static float Distance(NetVector3 a, NetVector3 b)
        {
            float dx = a.X - b.X;
            float dy = a.Y - b.Y;
            float dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public static float SqrDistance(NetVector3 a, NetVector3 b)
        {
            float dx = a.X - b.X;
            float dy = a.Y - b.Y;
            float dz = a.Z - b.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        public static NetVector3 Lerp(NetVector3 a, NetVector3 b, float t)
        {
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            return new NetVector3(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
        }

        public static NetVector3 operator +(NetVector3 a, NetVector3 b) => new NetVector3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static NetVector3 operator -(NetVector3 a, NetVector3 b) => new NetVector3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static NetVector3 operator *(NetVector3 a, float d) => new NetVector3(a.X * d, a.Y * d, a.Z * d);
        public static NetVector3 operator /(NetVector3 a, float d) => new NetVector3(a.X / d, a.Y / d, a.Z / d);

        public bool Equals(NetVector3 other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);
        public override bool Equals(object obj) => obj is NetVector3 other && Equals(other);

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

        public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3})";
    }

    /// <summary>
    /// 纯 C# 四元数，零 UnityEngine 依赖。
    /// </summary>
    [Serializable]
    public struct NetQuaternion : IEquatable<NetQuaternion>
    {
        public float X;
        public float Y;
        public float Z;
        public float W;

        public static readonly NetQuaternion Identity = new NetQuaternion(0f, 0f, 0f, 1f);

        public NetQuaternion(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public static float Dot(NetQuaternion a, NetQuaternion b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        public static float Angle(NetQuaternion a, NetQuaternion b)
        {
            float dot = Math.Abs(Dot(a, b));
            if (dot > 1f) dot = 1f;
            return (float)(Math.Acos(dot) * 2.0 * (180.0 / Math.PI));
        }

        public bool Equals(NetQuaternion other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z) && W.Equals(other.W);
        public override bool Equals(object obj) => obj is NetQuaternion other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = X.GetHashCode();
                hash = (hash * 397) ^ Y.GetHashCode();
                hash = (hash * 397) ^ Z.GetHashCode();
                hash = (hash * 397) ^ W.GetHashCode();
                return hash;
            }
        }

        public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3}, {W:F3})";
    }
}
