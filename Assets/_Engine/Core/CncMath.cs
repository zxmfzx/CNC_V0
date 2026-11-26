using System;
using Newtonsoft.Json;

namespace Cnc.Core
{
    [Serializable]
    public readonly struct Float2 : IEquatable<Float2>
    {
        public readonly float X;
        public readonly float Y;

        [JsonConstructor]
        public Float2(float x, float y)
        {
            X = x;
            Y = y;
        }

        public static Float2 Zero => new Float2(0f, 0f);
        public static Float2 One => new Float2(1f, 1f);

        public float LengthSquared => X * X + Y * Y;
        public float Length => (float)Math.Sqrt(LengthSquared);

        public static Float2 operator +(Float2 a, Float2 b) => new Float2(a.X + b.X, a.Y + b.Y);
        public static Float2 operator -(Float2 a, Float2 b) => new Float2(a.X - b.X, a.Y - b.Y);
        public static Float2 operator *(Float2 a, float s) => new Float2(a.X * s, a.Y * s);

        public bool Equals(Float2 other) => X.Equals(other.X) && Y.Equals(other.Y);
        public override bool Equals(object obj) => obj is Float2 other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y);
        public override string ToString() => $"({X:F2}, {Y:F2})";
    }

    [Serializable]
    public readonly struct Float3 : IEquatable<Float3>
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        [JsonConstructor]
        public Float3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Float3 Zero => new Float3(0f, 0f, 0f);
        public static Float3 Up => new Float3(0f, 1f, 0f);

        public float LengthSquared => X * X + Y * Y + Z * Z;
        public float Length => (float)Math.Sqrt(LengthSquared);

        public Float3 Normalized()
        {
            var len = Length;
            return len > 1e-6f ? new Float3(X / len, Y / len, Z / len) : Zero;
        }

        public Float3 NormalizedOrUp()
        {
            var len = Length;
            return len > 1e-6f ? new Float3(X / len, Y / len, Z / len) : Up;
        }

        public static float Dot(Float3 a, Float3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Float3 operator +(Float3 a, Float3 b) => new Float3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Float3 operator -(Float3 a, Float3 b) => new Float3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Float3 operator *(Float3 a, float s) => new Float3(a.X * s, a.Y * s, a.Z * s);

        public bool Equals(Float3 other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);
        public override bool Equals(object obj) => obj is Float3 other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
        public override string ToString() => $"({X:F2}, {Y:F2}, {Z:F2})";
    }

    [Serializable]
    public readonly struct Int2 : IEquatable<Int2>
    {
        public readonly int X;
        public readonly int Y;

        [JsonConstructor]
        public Int2(int x, int y)
        {
            X = x;
            Y = y;
        }

        public bool Equals(Int2 other) => X == other.X && Y == other.Y;
        public override bool Equals(object obj) => obj is Int2 other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y);
        public override string ToString() => $"({X}, {Y})";
    }

    [Serializable]
    public readonly struct RectF : IEquatable<RectF>
    {
        public readonly float MinX;
        public readonly float MinZ;
        public readonly float MaxX;
        public readonly float MaxZ;

        [JsonConstructor]
        public RectF(float minX, float minZ, float maxX, float maxZ)
        {
            MinX = minX;
            MinZ = minZ;
            MaxX = maxX;
            MaxZ = maxZ;
        }

        public float Width => MaxX - MinX;
        public float Height => MaxZ - MinZ;

        public bool Contains(float x, float z) => x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;

        public bool Equals(RectF other) =>
            MinX.Equals(other.MinX) && MinZ.Equals(other.MinZ) && MaxX.Equals(other.MaxX) && MaxZ.Equals(other.MaxZ);
        public override bool Equals(object obj) => obj is RectF other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(MinX, MinZ, MaxX, MaxZ);
    }
}
