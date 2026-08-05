using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Level;

namespace MetaLoop.Gameplay.Level
{
    /// <summary>
    /// Reuses <see cref="LevelDirective"/> arrays across chunk requests.
    ///
    /// At a streaming radius of 4 the player generates roughly 20 chunk loads per traversal minute,
    /// each wanting a directive buffer of 30-100 entries. Freshly allocating those puts a steady
    /// several-hundred-KB/minute drip into gen0 — small enough to look harmless in the profiler,
    /// large enough to schedule a collection right when the player rounds a corner into new terrain.
    ///
    /// Buckets are powers of two so a returned buffer is always reusable by a similar request.
    /// Not thread-safe: rent and return happen on the main thread inside the streaming pipeline.
    /// </summary>
    public sealed class DirectiveBufferPool
    {
        private const int MinBucketExponent = 4;    // 16
        private const int MaxBucketExponent = 10;   // 1024
        private const int MaxRetainedPerBucket = 8;

        private readonly Stack<LevelDirective[]>[] _buckets;

        public DirectiveBufferPool()
        {
            _buckets = new Stack<LevelDirective[]>[MaxBucketExponent - MinBucketExponent + 1];
            for (int i = 0; i < _buckets.Length; i++)
            {
                _buckets[i] = new Stack<LevelDirective[]>(MaxRetainedPerBucket);
            }
        }

        public LevelDirective[] Rent(int minimumLength)
        {
            if (minimumLength <= 0) return Array.Empty<LevelDirective>();

            int exponent = ExponentFor(minimumLength);
            if (exponent > MaxBucketExponent)
            {
                // Oversized requests bypass the pool entirely rather than distorting it.
                return new LevelDirective[minimumLength];
            }

            Stack<LevelDirective[]> bucket = _buckets[exponent - MinBucketExponent];
            if (bucket.Count > 0) return bucket.Pop();

            return new LevelDirective[1 << exponent];
        }

        public void Return(LevelDirective[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return;

            int exponent = ExponentFor(buffer.Length);
            if (exponent > MaxBucketExponent || (1 << exponent) != buffer.Length) return;

            Stack<LevelDirective[]> bucket = _buckets[exponent - MinBucketExponent];
            if (bucket.Count >= MaxRetainedPerBucket) return;

            // LevelDirective is blittable with no reference fields, so a stale buffer cannot pin
            // anything; clearing is unnecessary and the copy would not be free.
            bucket.Push(buffer);
        }

        public void Clear()
        {
            for (int i = 0; i < _buckets.Length; i++) _buckets[i].Clear();
        }

        /// <summary>
        /// Releases retained buffers, keeping at most <paramref name="keepPerBucket"/> of each size.
        /// Returns how many were dropped. These are plain managed arrays, so this is the cheapest
        /// thing the memory director can reclaim — hence its low trim priority.
        /// </summary>
        public int Trim(int keepPerBucket)
        {
            int dropped = 0;

            for (int i = 0; i < _buckets.Length; i++)
            {
                Stack<LevelDirective[]> bucket = _buckets[i];
                while (bucket.Count > keepPerBucket)
                {
                    bucket.Pop();
                    dropped++;
                }
            }

            return dropped;
        }

        private static int ExponentFor(int length)
        {
            int exponent = MinBucketExponent;
            while ((1 << exponent) < length && exponent <= MaxBucketExponent) exponent++;
            return exponent;
        }
    }
}
