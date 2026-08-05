using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace MetaLoop.Contracts.World
{
    /// <summary>
    /// Integer chunk address on the XZ plane. Blittable and hashable to a single long, which lets
    /// the streamer keep its working set in flat arrays instead of a Dictionary&lt;ChunkCoord,_&gt;
    /// with a boxing comparer.
    /// </summary>
    [Serializable]
    public readonly struct ChunkCoord : IEquatable<ChunkCoord>
    {
        public readonly int X;
        public readonly int Z;

        public ChunkCoord(int x, int z)
        {
            X = x;
            Z = z;
        }

        /// <summary>Lossless packing of both axes; the streamer's set/map key.</summary>
        public long Key
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ((long)(uint)X << 32) | (uint)Z;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ChunkCoord FromKey(long key) => new ChunkCoord((int)(key >> 32), (int)(uint)key);

        /// <summary>World-space position of the chunk's minimum corner.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector3 ToWorldMin(float chunkSize) => new Vector3(X * chunkSize, 0f, Z * chunkSize);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector3 ToWorldCenter(float chunkSize)
            => new Vector3((X + 0.5f) * chunkSize, 0f, (Z + 0.5f) * chunkSize);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ChunkCoord FromWorld(Vector3 worldPosition, float chunkSize)
        {
            // Floor, not truncate: truncation folds -0.4 and +0.4 onto the same chunk.
            return new ChunkCoord(
                Mathf.FloorToInt(worldPosition.x / chunkSize),
                Mathf.FloorToInt(worldPosition.z / chunkSize));
        }

        /// <summary>Chebyshev distance in chunks — matches the square streaming ring.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int RingDistanceTo(ChunkCoord other)
            => Mathf.Max(Mathf.Abs(X - other.X), Mathf.Abs(Z - other.Z));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ChunkCoord other) => X == other.X && Z == other.Z;

        public override bool Equals(object obj) => obj is ChunkCoord other && Equals(other);

        public override int GetHashCode()
        {
            unchecked { return (X * 397) ^ Z; }
        }

        public static bool operator ==(ChunkCoord a, ChunkCoord b) => a.Equals(b);
        public static bool operator !=(ChunkCoord a, ChunkCoord b) => !a.Equals(b);

        public override string ToString() => $"({X},{Z})";
    }
}
