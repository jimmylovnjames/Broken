using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.World;
using MetaLoop.Core;
using MetaLoop.Gameplay.Level;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MetaLoop.Tests
{
    [TestFixture]
    public sealed class StringIdTests
    {
        [Test]
        public void SameString_HashesToSameId()
        {
            Assert.AreEqual(StringId.FromString("biome.arid"), StringId.FromString("biome.arid"));
        }

        [Test]
        public void DifferentStrings_HashDifferently()
        {
            Assert.AreNotEqual(StringId.FromString("biome.arid"), StringId.FromString("biome.boreal"));
        }

        [Test]
        public void NullOrEmpty_IsNone()
        {
            Assert.AreEqual(StringId.None, StringId.FromString(null));
            Assert.AreEqual(StringId.None, StringId.FromString(string.Empty));
            Assert.IsFalse(StringId.None.IsValid);
        }

        [Test]
        public void HashIsStableAcrossRuns()
        {
            // Pinned literal: StringIds are written into saved games and cached ione responses, so a
            // change to the hash function silently invalidates both. If this fails, that happened.
            Assert.AreEqual(unchecked((int)0x1DA6D9CD), StringId.FromString("biome.arid").Value,
                "The StringId hash changed. Saved games and on-disk caches are now invalid.");
        }

        [Test]
        public void NeverProducesTheReservedZeroValue()
        {
            for (int i = 0; i < 20000; i++)
            {
                Assert.AreNotEqual(0, StringId.FromString("k" + i).Value);
            }
        }

        [Test]
        public void CollisionRateIsNegligibleAcrossARealisticKeyspace()
        {
            // StringId.FromString logs an error on collision in dev builds, which would fail the
            // test before the assertion below could report the actual rate.
            LogAssert.ignoreFailingMessages = true;

            var seen = new Dictionary<int, string>(40000);
            int collisions = 0;

            string[] prefixes = { "biome.", "npc.", "loot.", "trigger.", "prop.", "mat.", "chunk." };
            for (int p = 0; p < prefixes.Length; p++)
            {
                for (int i = 0; i < 5000; i++)
                {
                    string key = prefixes[p] + "asset_" + i;
                    int hash = StringId.FromString(key).Value;

                    if (seen.TryGetValue(hash, out string existing) && existing != key) collisions++;
                    else seen[hash] = key;
                }
            }

            LogAssert.ignoreFailingMessages = false;
            Assert.LessOrEqual(collisions, 1, $"{collisions} collisions across 35k keys is too many.");
        }
    }

    [TestFixture]
    public sealed class ChunkCoordTests
    {
        [Test]
        public void KeyRoundTrips_IncludingNegatives()
        {
            int[] values = { 0, 1, -1, 127, -128, int.MaxValue, int.MinValue };

            for (int i = 0; i < values.Length; i++)
            {
                for (int j = 0; j < values.Length; j++)
                {
                    var coord = new ChunkCoord(values[i], values[j]);
                    ChunkCoord round = ChunkCoord.FromKey(coord.Key);
                    Assert.AreEqual(coord, round, $"({values[i]},{values[j]}) failed round trip");
                }
            }
        }

        [Test]
        public void FromWorld_FloorsRatherThanTruncates()
        {
            // Truncation folds -0.4 and +0.4 onto chunk 0, producing a double-width chunk at the
            // origin — a bug that only shows up in the negative quadrant of the map.
            Assert.AreEqual(new ChunkCoord(0, 0), ChunkCoord.FromWorld(new Vector3(10f, 0f, 10f), 128f));
            Assert.AreEqual(new ChunkCoord(-1, -1), ChunkCoord.FromWorld(new Vector3(-10f, 0f, -10f), 128f));
            Assert.AreEqual(new ChunkCoord(-1, 0), ChunkCoord.FromWorld(new Vector3(-1f, 0f, 1f), 128f));
        }

        [Test]
        public void RingDistanceIsChebyshev_MatchingTheSquareStreamingRing()
        {
            var origin = new ChunkCoord(0, 0);
            Assert.AreEqual(0, origin.RingDistanceTo(new ChunkCoord(0, 0)));
            Assert.AreEqual(1, origin.RingDistanceTo(new ChunkCoord(1, 1)));
            Assert.AreEqual(3, origin.RingDistanceTo(new ChunkCoord(-3, 2)));
            Assert.AreEqual(4, origin.RingDistanceTo(new ChunkCoord(1, -4)));
        }

        [Test]
        public void WorldMinAndCentre_AreConsistentWithChunkSize()
        {
            var coord = new ChunkCoord(2, -3);
            Vector3 min = coord.ToWorldMin(100f);
            Vector3 centre = coord.ToWorldCenter(100f);

            Assert.AreEqual(200f, min.x, 1e-4f);
            Assert.AreEqual(-300f, min.z, 1e-4f);
            Assert.AreEqual(250f, centre.x, 1e-4f);
            Assert.AreEqual(-250f, centre.z, 1e-4f);
        }
    }

    [TestFixture]
    public sealed class DirectiveBufferPoolTests
    {
        [Test]
        public void ReturnedBufferIsHandedBackOnNextRent()
        {
            var pool = new DirectiveBufferPool();
            LevelDirective[] first = pool.Rent(20);
            pool.Return(first);

            Assert.AreSame(first, pool.Rent(20));
        }

        [Test]
        public void RentRoundsUpToAPowerOfTwo()
        {
            var pool = new DirectiveBufferPool();
            Assert.AreEqual(32, pool.Rent(20).Length);
            Assert.AreEqual(16, pool.Rent(16).Length);
            Assert.AreEqual(16, pool.Rent(1).Length);
        }

        [Test]
        public void OversizedRequestBypassesThePool()
        {
            var pool = new DirectiveBufferPool();
            LevelDirective[] huge = pool.Rent(5000);

            Assert.AreEqual(5000, huge.Length);
            pool.Return(huge);
            Assert.AreNotSame(huge, pool.Rent(5000), "Oversized buffers must not distort the pool.");
        }

        [Test]
        public void ForeignSizedBufferIsRejectedRatherThanCorruptingABucket()
        {
            var pool = new DirectiveBufferPool();
            var foreign = new LevelDirective[20];   // not a power of two
            pool.Return(foreign);

            Assert.AreNotSame(foreign, pool.Rent(20));
        }

        [Test]
        public void ZeroLengthRentIsSafe()
        {
            var pool = new DirectiveBufferPool();
            Assert.AreEqual(0, pool.Rent(0).Length);
            Assert.DoesNotThrow(() => pool.Return(null));
            Assert.DoesNotThrow(() => pool.Return(Array.Empty<LevelDirective>()));
        }

        [Test]
        public void RetentionIsCapped_SoAPoolCannotGrowWithoutBound()
        {
            var pool = new DirectiveBufferPool();
            var rented = new List<LevelDirective[]>();

            for (int i = 0; i < 64; i++) rented.Add(pool.Rent(16));
            for (int i = 0; i < 64; i++) pool.Return(rented[i]);

            int reused = 0;
            for (int i = 0; i < 64; i++)
            {
                if (rented.Contains(pool.Rent(16))) reused++;
            }

            Assert.LessOrEqual(reused, 8, "Pool retained more buffers than its per-bucket cap.");
        }
    }

    [TestFixture]
    public sealed class XorShiftRandomTests
    {
        [Test]
        public void SameSeed_ProducesTheSameSequence()
        {
            var a = new XorShiftRandom(4242);
            var b = new XorShiftRandom(4242);

            for (int i = 0; i < 1000; i++) Assert.AreEqual(a.NextUInt(), b.NextUInt());
        }

        [Test]
        public void ZeroSeed_DoesNotCollapse()
        {
            // 0 is an absorbing state for xorshift: without the guard every draw would be 0 forever.
            var rng = new XorShiftRandom(0);
            uint first = rng.NextUInt();

            Assert.AreNotEqual(0u, first);
            Assert.AreNotEqual(first, rng.NextUInt());
        }

        [Test]
        public void Float01_StaysInRange_AndIsReasonablyUniform()
        {
            var rng = new XorShiftRandom(99);
            var buckets = new int[10];

            for (int i = 0; i < 100000; i++)
            {
                float value = rng.NextFloat01();
                Assert.GreaterOrEqual(value, 0f);
                Assert.Less(value, 1f);
                buckets[(int)(value * 10f)]++;
            }

            for (int i = 0; i < buckets.Length; i++)
            {
                Assert.Greater(buckets[i], 8000, $"Bucket {i} is badly under-filled.");
                Assert.Less(buckets[i], 12000, $"Bucket {i} is badly over-filled.");
            }
        }

        [Test]
        public void NextInt_RespectsExclusiveUpperBound()
        {
            var rng = new XorShiftRandom(7);
            for (int i = 0; i < 10000; i++)
            {
                int value = rng.NextInt(5);
                Assert.GreaterOrEqual(value, 0);
                Assert.Less(value, 5);
            }

            Assert.AreEqual(0, rng.NextInt(0));
        }
    }

    [TestFixture]
    public sealed class ServiceRegistryTests
    {
        private interface IThing { }
        private interface IFirst { }
        private interface ISecond { }
        private interface IThird { }
        private sealed class Thing : IThing { }
        private sealed class DisposableThing : IThing, IDisposable
        {
            public int Disposals;
            public void Dispose() => Disposals++;
        }

        [Test]
        public void RegisterThenResolve_ReturnsTheSameInstance()
        {
            var registry = new ServiceRegistry();
            var thing = new Thing();
            registry.Register<IThing>(thing);

            Assert.AreSame(thing, registry.Resolve<IThing>());
            Assert.AreSame(thing, registry.TryResolve<IThing>());
            Assert.IsTrue(registry.Has<IThing>());
        }

        [Test]
        public void ResolveMissing_Throws_ButTryResolveReturnsNull()
        {
            var registry = new ServiceRegistry();
            Assert.IsNull(registry.TryResolve<IThing>());
            Assert.IsFalse(registry.Has<IThing>());
            Assert.Throws<ServiceNotFoundException>(() => registry.Resolve<IThing>());
        }

        [Test]
        public void DuplicateRegistration_Throws_RatherThanSilentlyReplacing()
        {
            // Silent replacement leaves two live copies of a system, one of which nobody ticks.
            var registry = new ServiceRegistry();
            registry.Register<IThing>(new Thing());

            Assert.Throws<InvalidOperationException>(() => registry.Register<IThing>(new Thing()));
        }

        [Test]
        public void UnregisterAllowsReRegistration()
        {
            var registry = new ServiceRegistry();
            registry.Register<IThing>(new Thing());

            Assert.IsTrue(registry.Unregister<IThing>());
            Assert.IsFalse(registry.Unregister<IThing>());

            Assert.DoesNotThrow(() => registry.Register<IThing>(new Thing()));
        }

        [Test]
        public void RegisterNull_Throws()
        {
            var registry = new ServiceRegistry();
            Assert.Throws<ArgumentNullException>(() => registry.Register<IThing>(null));
        }

        [Test]
        public void Dispose_DisposesServicesInReverseRegistrationOrder()
        {
            // Reverse order matters: a system registered later may hold a reference to an earlier
            // one and must be torn down while that dependency is still valid.
            var registry = new ServiceRegistry();
            var order = new List<string>();

            registry.Register<IFirst>(new OrderedDisposable("first", order));
            registry.Register<ISecond>(new OrderedDisposable("second", order));
            registry.Register<IThird>(new OrderedDisposable("third", order));

            registry.Dispose();

            CollectionAssert.AreEqual(new[] { "third", "second", "first" }, order);
        }

        [Test]
        public void Dispose_DisposesEachRegisteredDisposableExactlyOnce()
        {
            var registry = new ServiceRegistry();
            var thing = new DisposableThing();
            registry.Register<IThing>(thing);

            registry.Dispose();
            registry.Dispose();

            Assert.AreEqual(1, thing.Disposals);
        }

        [Test]
        public void ResolveAfterDispose_ReturnsNullRatherThanAStaleInstance()
        {
            var registry = new ServiceRegistry();
            registry.Register<IThing>(new Thing());
            registry.Dispose();

            Assert.IsNull(registry.TryResolve<IThing>());
        }

        private sealed class OrderedDisposable : IFirst, ISecond, IThird, IDisposable
        {
            private readonly string _name;
            private readonly List<string> _log;

            public OrderedDisposable(string name, List<string> log)
            {
                _name = name;
                _log = log;
            }

            public void Dispose() => _log.Add(_name);
        }
    }
}
