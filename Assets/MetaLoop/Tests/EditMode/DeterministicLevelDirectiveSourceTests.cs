using System.Collections.Generic;
using System.Threading;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.World;
using MetaLoop.Gameplay.Level;
using MetaLoop.World;
using NUnit.Framework;
using UnityEngine;

namespace MetaLoop.Tests
{
    /// <summary>
    /// The infallible tail of the directive source chain. Determinism here is not a nice-to-have:
    /// it is what makes an AI-driven world reproducible, and therefore what makes a bug report
    /// actionable. These tests turn that from a claim into a checked property.
    /// </summary>
    [TestFixture]
    public sealed class DeterministicLevelDirectiveSourceTests
    {
        private const string BiomeId = "biome.testwastes";

        private static LevelDirectiveBatch Request(ILevelDirectiveSource source, ChunkDescriptor descriptor)
            => source.RequestAsync(descriptor, CancellationToken.None).GetAwaiter().GetResult();

        private static BiomeArchetypeTable CreateTable(int spawnerBase = 4, int hostilityBonus = 6,
            int lootBase = 3, int civBonus = 5, int ambientBase = 8, bool empty = false)
        {
            var table = ScriptableObject.CreateInstance<BiomeArchetypeTable>();

            var entry = new BiomeArchetypeTable.BiomeEntry
            {
                BiomeId = BiomeId,
                Spawners = empty ? new string[0] : new[] { "npc.raider", "npc.scav" },
                Loot = empty ? new string[0] : new[] { "loot.crate", "loot.cache" },
                Triggers = empty ? new string[0] : new[] { "trigger.ambush" },
                Ambient = empty ? new string[0] : new[] { "prop.rock", "prop.bush" },
                Landmarks = empty ? new string[0] : new[] { "landmark.tower" },
                BaseSpawnerCount = spawnerBase,
                BaseLootCount = lootBase,
                BaseAmbientCount = ambientBase,
                HostilitySpawnerBonus = hostilityBonus,
                CivilizationLootBonus = civBonus
            };

            table.SetEntries(new[] { entry });
            return table;
        }

        private static FakeWorldManifest CreateManifest(float hostility = 0.5f, float civilization = 0.5f)
        {
            var manifest = new FakeWorldManifest { ChunkSize = 128f };
            manifest.AddBiome(new BiomeMetadata
            {
                Id = StringId.FromString(BiomeId),
                ClimateId = StringId.FromString("climate.arid"),
                DominantFactionId = StringId.FromString("faction.raiders"),
                NarrativeToneId = StringId.FromString("tone.grim"),
                Hostility = hostility,
                Civilization = civilization
            });
            return manifest;
        }

        private static ChunkDescriptor Descriptor(int x, int z, int seed = 0, byte landmarkTier = 0,
            byte poiCount = 2)
        {
            return new ChunkDescriptor
            {
                Coord = new ChunkCoord(x, z),
                BiomeId = StringId.FromString(BiomeId),
                PayloadKey = StringId.FromString("chunk.test"),
                Seed = seed != 0 ? seed : BakedWorldManifestSeed(x, z),
                DangerRating = 0.4f,
                PoiCount = poiCount,
                LandmarkTier = landmarkTier
            };
        }

        private static int BakedWorldManifestSeed(int x, int z)
            => BakedWorldManifest.DeriveChunkSeed(20260805, new ChunkCoord(x, z));

        private static LevelDirective[] Snapshot(in LevelDirectiveBatch batch)
        {
            var copy = new LevelDirective[batch.Count];
            System.Array.Copy(batch.Directives, copy, batch.Count);
            return copy;
        }

        // ---- Determinism -------------------------------------------------------------------

        [Test]
        public void SameSeed_ProducesByteIdenticalOutput()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());
            ChunkDescriptor descriptor = Descriptor(3, -4);

            LevelDirectiveBatch first = Request(source, descriptor);
            LevelDirective[] a = Snapshot(in first);

            LevelDirectiveBatch second = Request(source, descriptor);
            LevelDirective[] b = Snapshot(in second);

            Assert.AreEqual(a.Length, b.Length);
            Assert.Greater(a.Length, 0);

            for (int i = 0; i < a.Length; i++)
            {
                Assert.AreEqual(a[i].ArchetypeId, b[i].ArchetypeId, $"archetype differs at {i}");
                Assert.AreEqual(a[i].Kind, b[i].Kind, $"kind differs at {i}");
                Assert.AreEqual(a[i].LocalPosition.x, b[i].LocalPosition.x, 1e-6f, $"x differs at {i}");
                Assert.AreEqual(a[i].LocalPosition.z, b[i].LocalPosition.z, 1e-6f, $"z differs at {i}");
                Assert.AreEqual(a[i].YawDegrees, b[i].YawDegrees, 1e-6f, $"yaw differs at {i}");
                Assert.AreEqual(a[i].Weight, b[i].Weight, $"weight differs at {i}");
                Assert.AreEqual(a[i].Parameter, b[i].Parameter, 1e-6f, $"parameter differs at {i}");
            }

            source.ReleaseBatch(in first);
            source.ReleaseBatch(in second);
        }

        [Test]
        public void FreshSourceInstance_ProducesTheSameWorld()
        {
            // Determinism must survive process restart, not just repeated calls on one instance.
            ChunkDescriptor descriptor = Descriptor(11, 11);

            var sourceA = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());
            var sourceB = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());

            LevelDirective[] a = Snapshot(Request(sourceA, descriptor));
            LevelDirective[] b = Snapshot(Request(sourceB, descriptor));

            Assert.AreEqual(a.Length, b.Length);
            for (int i = 0; i < a.Length; i++)
            {
                Assert.AreEqual(a[i].ArchetypeId, b[i].ArchetypeId);
                Assert.AreEqual(a[i].LocalPosition.x, b[i].LocalPosition.x, 1e-6f);
            }
        }

        [Test]
        public void DifferentChunks_ProduceDifferentLayouts()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());

            LevelDirective[] a = Snapshot(Request(source, Descriptor(0, 0)));
            LevelDirective[] b = Snapshot(Request(source, Descriptor(1, 0)));

            bool anyDifference = a.Length != b.Length;
            for (int i = 0; i < Mathf.Min(a.Length, b.Length) && !anyDifference; i++)
            {
                if (!Mathf.Approximately(a[i].LocalPosition.x, b[i].LocalPosition.x) ||
                    !Mathf.Approximately(a[i].LocalPosition.z, b[i].LocalPosition.z))
                {
                    anyDifference = true;
                }
            }

            Assert.IsTrue(anyDifference, "Adjacent chunks generated an identical layout.");
        }

        // ---- Bounds and content integrity --------------------------------------------------

        [Test]
        public void AllPositionsFallInsideTheChunk()
        {
            FakeWorldManifest manifest = CreateManifest();
            var source = new DeterministicLevelDirectiveSource(manifest, CreateTable());

            for (int x = -2; x <= 2; x++)
            {
                for (int z = -2; z <= 2; z++)
                {
                    LevelDirectiveBatch batch = Request(source, Descriptor(x, z));

                    for (int i = 0; i < batch.Count; i++)
                    {
                        Vector3 p = batch.Directives[i].LocalPosition;
                        Assert.GreaterOrEqual(p.x, 0f);
                        Assert.LessOrEqual(p.x, manifest.ChunkSize);
                        Assert.GreaterOrEqual(p.z, 0f);
                        Assert.LessOrEqual(p.z, manifest.ChunkSize);
                    }

                    source.ReleaseBatch(in batch);
                }
            }
        }

        [Test]
        public void EveryArchetypeComesFromTheAuthoredTable()
        {
            var allowed = new HashSet<int>
            {
                StringId.FromString("npc.raider").Value,
                StringId.FromString("npc.scav").Value,
                StringId.FromString("loot.crate").Value,
                StringId.FromString("loot.cache").Value,
                StringId.FromString("trigger.ambush").Value,
                StringId.FromString("prop.rock").Value,
                StringId.FromString("prop.bush").Value,
                StringId.FromString("landmark.tower").Value
            };

            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());

            for (int x = 0; x < 8; x++)
            {
                LevelDirectiveBatch batch = Request(source, Descriptor(x, x, landmarkTier: 1));
                for (int i = 0; i < batch.Count; i++)
                {
                    Assert.IsTrue(allowed.Contains(batch.Directives[i].ArchetypeId.Value),
                        $"Unauthored archetype {batch.Directives[i].ArchetypeId} was placed.");
                }
                source.ReleaseBatch(in batch);
            }
        }

        [Test]
        public void YawIsAlwaysAValidAngle()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());
            LevelDirectiveBatch batch = Request(source, Descriptor(7, 7));

            for (int i = 0; i < batch.Count; i++)
            {
                float yaw = batch.Directives[i].YawDegrees;
                Assert.IsFalse(float.IsNaN(yaw));
                Assert.GreaterOrEqual(yaw, 0f);
                Assert.LessOrEqual(yaw, 360f);
            }
        }

        // ---- Biome coupling ----------------------------------------------------------------

        [Test]
        public void HigherHostility_PlacesMoreSpawners()
        {
            // The procedural->encounter coupling claim, checked rather than asserted in a comment.
            int calm = CountOfKind(hostility: 0.0f, civilization: 0.5f, DirectiveKind.Spawner);
            int hostile = CountOfKind(hostility: 1.0f, civilization: 0.5f, DirectiveKind.Spawner);

            Assert.Greater(hostile, calm,
                "Biome hostility must drive spawner density, or narrative and encounter design drift.");
        }

        [Test]
        public void HigherCivilization_PlacesMoreLoot()
        {
            int wild = CountOfKind(hostility: 0.5f, civilization: 0.0f, DirectiveKind.Loot);
            int settled = CountOfKind(hostility: 0.5f, civilization: 1.0f, DirectiveKind.Loot);

            Assert.Greater(settled, wild);
        }

        private static int CountOfKind(float hostility, float civilization, DirectiveKind kind)
        {
            var source = new DeterministicLevelDirectiveSource(
                CreateManifest(hostility, civilization), CreateTable());

            LevelDirectiveBatch batch = Request(source, Descriptor(0, 0));

            int count = 0;
            for (int i = 0; i < batch.Count; i++)
            {
                if (batch.Directives[i].Kind == kind) count++;
            }

            source.ReleaseBatch(in batch);
            return count;
        }

        // ---- Tier gating -------------------------------------------------------------------

        [Test]
        public void AmbientDressingIsGatedToHigherTiersThanGameplayContent()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());
            LevelDirectiveBatch batch = Request(source, Descriptor(0, 0, landmarkTier: 1));

            byte ambientTier = 255;
            byte spawnerTier = 0;

            for (int i = 0; i < batch.Count; i++)
            {
                LevelDirective directive = batch.Directives[i];
                if (directive.Kind == DirectiveKind.Ambient) ambientTier = directive.MaxTierIndex;
                if (directive.Kind == DirectiveKind.Spawner) spawnerTier = directive.MaxTierIndex;
            }

            Assert.Less(ambientTier, spawnerTier,
                "Ambient dressing must drop out before gameplay content when the device is hot.");

            source.ReleaseBatch(in batch);
        }

        [Test]
        public void LandmarksAppearOnlyWhereTheManifestDeclaresThem()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());

            Assert.AreEqual(0, CountKind(Request(source, Descriptor(0, 0, landmarkTier: 0)),
                DirectiveKind.Landmark));
            Assert.AreEqual(1, CountKind(Request(source, Descriptor(0, 0, landmarkTier: 2)),
                DirectiveKind.Landmark));
        }

        private static int CountKind(in LevelDirectiveBatch batch, DirectiveKind kind)
        {
            int count = 0;
            for (int i = 0; i < batch.Count; i++)
            {
                if (batch.Directives[i].Kind == kind) count++;
            }
            return count;
        }

        // ---- Degenerate inputs -------------------------------------------------------------

        [Test]
        public void EmptyArchetypeTable_ReturnsEmptyBatchWithoutThrowing()
        {
            var source = new DeterministicLevelDirectiveSource(
                CreateManifest(), CreateTable(empty: true));

            LevelDirectiveBatch batch = Request(source, Descriptor(0, 0));

            Assert.IsTrue(batch.IsEmpty);
            Assert.AreEqual(DirectiveOrigin.Empty, batch.Origin);
        }

        [Test]
        public void UnknownBiome_DoesNotThrow()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());

            ChunkDescriptor descriptor = Descriptor(0, 0);
            descriptor.BiomeId = StringId.FromString("biome.doesnotexist");

            Assert.DoesNotThrow(() => Request(source, descriptor));
        }

        [Test]
        public void BatchIsStampedWithOriginAndRuleset()
        {
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable());
            LevelDirectiveBatch batch = Request(source, Descriptor(0, 0));

            Assert.AreEqual(DirectiveOrigin.Deterministic, batch.Origin);
            Assert.AreEqual(DeterministicLevelDirectiveSource.Ruleset, batch.RulesetVersion);
            source.ReleaseBatch(in batch);
        }

        [Test]
        public void ReleasedBuffersAreRecycled()
        {
            var pool = new DirectiveBufferPool();
            var source = new DeterministicLevelDirectiveSource(CreateManifest(), CreateTable(), pool);

            LevelDirectiveBatch first = Request(source, Descriptor(0, 0));
            LevelDirective[] rented = first.Directives;
            source.ReleaseBatch(in first);

            LevelDirectiveBatch second = Request(source, Descriptor(0, 0));

            Assert.AreSame(rented, second.Directives,
                "Directive buffers must be recycled, not reallocated per chunk.");
            source.ReleaseBatch(in second);
        }
    }
}
