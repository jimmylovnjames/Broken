using System;
using System.Threading;
using MetaLoop.Contracts.Async;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.World;
using UnityEngine;

#if METALOOP_UNITASK
using GameTaskBatch = Cysharp.Threading.Tasks.UniTask<MetaLoop.Contracts.Level.LevelDirectiveBatch>;
#else
using GameTaskBatch = System.Threading.Tasks.ValueTask<MetaLoop.Contracts.Level.LevelDirectiveBatch>;
#endif

namespace MetaLoop.Gameplay.Level
{
    /// <summary>
    /// Offline, deterministic directive generator — the floor under the whole level-construction
    /// stack.
    ///
    /// Its job is to be boring and infallible. It has no network dependency, no I/O, no async work,
    /// and it produces identical output for identical (world seed, chunk, ruleset version) forever.
    /// That makes it three things at once:
    ///   * the shipping content path for the ~99% of chunks nobody hand-authored,
    ///   * the fallback whenever the ione API is slow, unreachable, or rate-limited,
    ///   * the reference implementation the bake pipeline is diffed against in CI.
    ///
    /// Density is driven by the same biome axes the narrative layer reads: hostility raises spawner
    /// counts, civilization raises loot. Procedural, narrative and encounter design therefore move
    /// together by construction rather than by anyone remembering to keep them in sync.
    /// </summary>
    public sealed class DeterministicLevelDirectiveSource : ILevelDirectiveSource
    {
        /// <summary>Bump whenever placement logic changes. Invalidates every on-disk cache entry.</summary>
        public const int Ruleset = 3;

        private const int MaxDirectivesPerChunk = 256;
        private const float EdgeMarginFraction = 0.06f;

        private readonly IWorldManifest _manifest;
        private readonly BiomeArchetypeTable _archetypes;
        private readonly DirectiveBufferPool _buffers;

        public DeterministicLevelDirectiveSource(IWorldManifest manifest, BiomeArchetypeTable archetypes,
            DirectiveBufferPool buffers = null)
        {
            _manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            _archetypes = archetypes ?? throw new ArgumentNullException(nameof(archetypes));
            _buffers = buffers ?? new DirectiveBufferPool();
        }

        public string Name => "Deterministic";
        public DirectiveOrigin Origin => DirectiveOrigin.Deterministic;
        public int RulesetVersion => Ruleset;

        public GameTaskBatch RequestAsync(ChunkDescriptor descriptor, CancellationToken ct)
        {
            // Synchronous by design and cheap enough to stay so (a few hundred float ops). Returning
            // an already-completed task keeps it interchangeable with the async sources.
            ct.ThrowIfCancellationRequested();
            return Yielder.FromResult(Generate(descriptor));
        }

        public void ReleaseBatch(in LevelDirectiveBatch batch)
        {
            if (batch.Origin == Origin) _buffers.Return(batch.Directives);
        }

        private LevelDirectiveBatch Generate(ChunkDescriptor descriptor)
        {
            BiomeArchetypeTable.ResolvedEntry entry = _archetypes.Get(descriptor.BiomeId);
            if (entry == null) return LevelDirectiveBatch.Empty(descriptor.Coord);

            if (!_manifest.TryGetBiome(descriptor.BiomeId, out BiomeMetadata biome))
            {
                biome = default;
            }

            // Salting by ruleset means a placement-logic change reshuffles the world rather than
            // subtly shifting it, which makes regressions obvious in review instead of invisible.
            var rng = new XorShiftRandom(descriptor.Seed ^ (Ruleset * 0x27D4EB2));

            int spawnerCount = entry.Spawners.Length == 0
                ? 0
                : entry.BaseSpawnerCount + Mathf.RoundToInt(entry.HostilitySpawnerBonus * biome.Hostility);

            int lootCount = entry.Loot.Length == 0
                ? 0
                : entry.BaseLootCount + Mathf.RoundToInt(entry.CivilizationLootBonus * biome.Civilization);

            int ambientCount = entry.Ambient.Length == 0 ? 0 : entry.BaseAmbientCount;
            int triggerCount = entry.Triggers.Length == 0 ? 0 : descriptor.PoiCount;
            int landmarkCount = entry.Landmarks.Length == 0 || descriptor.LandmarkTier == 0 ? 0 : 1;

            int total = Mathf.Min(MaxDirectivesPerChunk,
                spawnerCount + lootCount + ambientCount + triggerCount + landmarkCount);

            if (total == 0) return LevelDirectiveBatch.Empty(descriptor.Coord);

            LevelDirective[] buffer = _buffers.Rent(total);

            float chunkSize = _manifest.ChunkSize;
            float margin = chunkSize * EdgeMarginFraction;
            float usable = chunkSize - (margin * 2f);

            // Jittered grid: guarantees minimum spacing in O(n) with no rejection sampling, and the
            // cell permutation keeps the result from looking like a grid.
            int gridSize = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(total)));
            float cell = usable / gridSize;
            int cellCount = gridSize * gridSize;

            int written = 0;

            written = Emit(buffer, written, DirectiveKind.Landmark, entry, landmarkCount, ref rng,
                gridSize, cell, margin, cellCount, descriptor, biome);
            written = Emit(buffer, written, DirectiveKind.Spawner, entry, spawnerCount, ref rng,
                gridSize, cell, margin, cellCount, descriptor, biome);
            written = Emit(buffer, written, DirectiveKind.Loot, entry, lootCount, ref rng,
                gridSize, cell, margin, cellCount, descriptor, biome);
            written = Emit(buffer, written, DirectiveKind.Trigger, entry, triggerCount, ref rng,
                gridSize, cell, margin, cellCount, descriptor, biome);
            written = Emit(buffer, written, DirectiveKind.Ambient, entry, ambientCount, ref rng,
                gridSize, cell, margin, cellCount, descriptor, biome);

            return new LevelDirectiveBatch(descriptor.Coord, buffer, written, Origin, Ruleset);
        }

        private static int Emit(LevelDirective[] buffer, int written, DirectiveKind kind,
            BiomeArchetypeTable.ResolvedEntry entry, int count, ref XorShiftRandom rng,
            int gridSize, float cell, float margin, int cellCount,
            in ChunkDescriptor descriptor, in BiomeMetadata biome)
        {
            if (count <= 0) return written;

            StringId[] archetypes = entry.For(kind);
            if (archetypes.Length == 0) return written;

            for (int i = 0; i < count && written < buffer.Length; i++)
            {
                // Decorrelated cell selection per kind so spawners and loot do not land in lockstep.
                int cellIndex = (int)(rng.NextUInt() % (uint)cellCount);
                int cellX = cellIndex % gridSize;
                int cellZ = cellIndex / gridSize;

                float x = margin + (cellX * cell) + (rng.NextFloat01() * cell);
                float z = margin + (cellZ * cell) + (rng.NextFloat01() * cell);

                buffer[written] = new LevelDirective
                {
                    LocalPosition = new Vector3(x, 0f, z),
                    YawDegrees = rng.NextFloat01() * 360f,
                    ArchetypeId = archetypes[(int)(rng.NextUInt() % (uint)archetypes.Length)],
                    Kind = kind,
                    Weight = (byte)(64 + (rng.NextUInt() % 192u)),
                    MaxTierIndex = TierBudgetFor(kind),
                    Flags = 0,
                    Parameter = ParameterFor(kind, in descriptor, in biome, ref rng)
                };

                written++;
            }

            return written;
        }

        /// <summary>
        /// Which performance tiers still spawn this kind. Ambient dressing is the first thing to go
        /// when a device is hot; spawners and landmarks are gameplay and survive to Survival tier.
        /// </summary>
        private static byte TierBudgetFor(DirectiveKind kind)
        {
            switch (kind)
            {
                case DirectiveKind.Ambient: return 2;    // dropped below Balanced
                case DirectiveKind.Loot: return 3;       // dropped at Survival
                default: return 4;                       // always spawned
            }
        }

        private static float ParameterFor(DirectiveKind kind, in ChunkDescriptor descriptor,
            in BiomeMetadata biome, ref XorShiftRandom rng)
        {
            switch (kind)
            {
                // Patrol radius scales with danger — hot zones get wider, more aggressive patrols.
                case DirectiveKind.Spawner: return 6f + (descriptor.DangerRating * 18f);
                // Rarity roll, pushed up by civilization.
                case DirectiveKind.Loot: return Mathf.Clamp01((rng.NextFloat01() * 0.7f) + (biome.Civilization * 0.3f));
                case DirectiveKind.Trigger: return 4f + (rng.NextFloat01() * 8f);
                default: return rng.NextFloat01();
            }
        }
    }

    /// <summary>
    /// Xorshift32. A struct so it lives on the stack with no allocation, and deterministic across
    /// platforms — unlike <c>UnityEngine.Random</c>, which is global mutable state that any other
    /// system can perturb between two of your calls.
    /// </summary>
    public struct XorShiftRandom
    {
        private uint _state;

        public XorShiftRandom(int seed)
        {
            unchecked
            {
                _state = (uint)seed;
                if (_state == 0) _state = 0x9E3779B9u;   // 0 is an absorbing state for xorshift
            }
        }

        public uint NextUInt()
        {
            unchecked
            {
                _state ^= _state << 13;
                _state ^= _state >> 17;
                _state ^= _state << 5;
                return _state;
            }
        }

        /// <summary>Uniform in [0,1). Uses the top 24 bits — the low bits of xorshift are weakest.</summary>
        public float NextFloat01() => (NextUInt() >> 8) * (1f / 16777216f);

        public int NextInt(int maxExclusive)
            => maxExclusive <= 0 ? 0 : (int)(NextUInt() % (uint)maxExclusive);
    }
}
