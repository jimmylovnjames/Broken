using System;
using System.Collections.Generic;
using MetaLoop.Contracts.World;
using MetaLoop.World;
using NUnit.Framework;

namespace MetaLoop.Tests
{
    /// <summary>
    /// The streamer's resident-chunk index. A probe, rehash or tombstone bug here does not throw —
    /// it silently loses a chunk, which surfaces later as a hole in the world or a double-load.
    /// These tests exist because that class of bug is invisible in play testing.
    /// </summary>
    [TestFixture]
    public sealed class ChunkIndexMapTests
    {
        [Test]
        public void SetThenGet_RoundTrips()
        {
            var map = new ChunkIndexMap(16);
            map.Set(new ChunkCoord(3, -7).Key, 42);

            Assert.IsTrue(map.TryGetValue(new ChunkCoord(3, -7).Key, out int value));
            Assert.AreEqual(42, value);
            Assert.AreEqual(1, map.Count);
        }

        [Test]
        public void MissingKey_ReturnsFalseAndDoesNotThrow()
        {
            var map = new ChunkIndexMap(16);
            Assert.IsFalse(map.TryGetValue(new ChunkCoord(1, 1).Key, out int value));
            Assert.AreEqual(0, value);
        }

        [Test]
        public void NegativeCoordinates_DoNotCollide()
        {
            // ChunkCoord packs two signed ints into a long via unsigned casts. Sign handling is the
            // first thing to get wrong, and (-1,0) vs (0,-1) is the pair that exposes it.
            var map = new ChunkIndexMap(16);

            map.Set(new ChunkCoord(-1, 0).Key, 1);
            map.Set(new ChunkCoord(0, -1).Key, 2);
            map.Set(new ChunkCoord(-1, -1).Key, 3);
            map.Set(new ChunkCoord(1, 1).Key, 4);

            Assert.AreEqual(4, map.Count);
            Assert.IsTrue(map.TryGetValue(new ChunkCoord(-1, 0).Key, out int a) && a == 1);
            Assert.IsTrue(map.TryGetValue(new ChunkCoord(0, -1).Key, out int b) && b == 2);
            Assert.IsTrue(map.TryGetValue(new ChunkCoord(-1, -1).Key, out int c) && c == 3);
            Assert.IsTrue(map.TryGetValue(new ChunkCoord(1, 1).Key, out int d) && d == 4);
        }

        [Test]
        public void Overwrite_ReplacesValueWithoutGrowingCount()
        {
            var map = new ChunkIndexMap(16);
            long key = new ChunkCoord(5, 5).Key;

            map.Set(key, 1);
            map.Set(key, 2);

            Assert.AreEqual(1, map.Count);
            Assert.IsTrue(map.TryGetValue(key, out int value));
            Assert.AreEqual(2, value);
        }

        [Test]
        public void Remove_EvictsAndReportsCorrectly()
        {
            var map = new ChunkIndexMap(16);
            long key = new ChunkCoord(2, 2).Key;

            map.Set(key, 9);
            Assert.IsTrue(map.Remove(key));
            Assert.IsFalse(map.Remove(key), "Removing twice must report false, not corrupt the table.");
            Assert.IsFalse(map.TryGetValue(key, out _));
            Assert.AreEqual(0, map.Count);
        }

        [Test]
        public void RemoveThenReinsert_IsFoundAgain()
        {
            // Reinsertion into a tombstoned slot is where linear probing most often breaks: the
            // tombstone must be reused, and the probe for the reinserted key must still terminate.
            var map = new ChunkIndexMap(16);
            long key = new ChunkCoord(4, 4).Key;

            map.Set(key, 1);
            map.Remove(key);
            map.Set(key, 2);

            Assert.AreEqual(1, map.Count);
            Assert.IsTrue(map.TryGetValue(key, out int value));
            Assert.AreEqual(2, value);
        }

        [Test]
        public void GrowsThroughManyRehashes_RetainingEveryEntry()
        {
            // 4225 entries from a 16-slot table forces roughly eight rehashes.
            var map = new ChunkIndexMap(16);
            var expected = new Dictionary<long, int>();

            int index = 0;
            for (int x = -32; x <= 32; x++)
            {
                for (int z = -32; z <= 32; z++)
                {
                    long key = new ChunkCoord(x, z).Key;
                    map.Set(key, index);
                    expected[key] = index;
                    index++;
                }
            }

            Assert.AreEqual(expected.Count, map.Count);

            foreach (KeyValuePair<long, int> pair in expected)
            {
                Assert.IsTrue(map.TryGetValue(pair.Key, out int value), $"Lost key {pair.Key}");
                Assert.AreEqual(pair.Value, value);
            }
        }

        [Test]
        public void RandomisedChurn_MatchesReferenceDictionary()
        {
            // The real workload: the streamer adds and removes chunks continuously, so the table
            // lives permanently under tombstone pressure. Differential-test it against Dictionary.
            var map = new ChunkIndexMap(32);
            var reference = new Dictionary<long, int>();
            var rng = new Random(12345);
            var liveKeys = new List<long>();

            for (int op = 0; op < 40000; op++)
            {
                bool remove = liveKeys.Count > 0 && rng.Next(100) < 45;

                if (remove)
                {
                    int slot = rng.Next(liveKeys.Count);
                    long key = liveKeys[slot];
                    liveKeys.RemoveAt(slot);

                    Assert.AreEqual(reference.Remove(key), map.Remove(key), $"op {op}");
                }
                else
                {
                    long key = new ChunkCoord(rng.Next(-200, 200), rng.Next(-200, 200)).Key;
                    int value = rng.Next(0, 100000);

                    if (!reference.ContainsKey(key)) liveKeys.Add(key);
                    reference[key] = value;
                    map.Set(key, value);
                }

                Assert.AreEqual(reference.Count, map.Count, $"Count diverged at op {op}");
            }

            foreach (KeyValuePair<long, int> pair in reference)
            {
                Assert.IsTrue(map.TryGetValue(pair.Key, out int value), $"Lost key {pair.Key}");
                Assert.AreEqual(pair.Value, value);
            }
        }

        [Test]
        public void Clear_EmptiesAndRemainsUsable()
        {
            var map = new ChunkIndexMap(16);
            for (int i = 0; i < 100; i++) map.Set(new ChunkCoord(i, i).Key, i);

            map.Clear();
            Assert.AreEqual(0, map.Count);
            Assert.IsFalse(map.TryGetValue(new ChunkCoord(5, 5).Key, out _));

            map.Set(new ChunkCoord(5, 5).Key, 7);
            Assert.IsTrue(map.TryGetValue(new ChunkCoord(5, 5).Key, out int value));
            Assert.AreEqual(7, value);
        }

        [Test]
        public void NegativeValue_IsRejected()
        {
            // Negative values are the table's internal empty/tombstone markers. Storing one would
            // corrupt the table silently, so it must throw.
            var map = new ChunkIndexMap(16);
            Assert.Throws<ArgumentOutOfRangeException>(() => map.Set(new ChunkCoord(0, 0).Key, -1));
        }
    }
}
