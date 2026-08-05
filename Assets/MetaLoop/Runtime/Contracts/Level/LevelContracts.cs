using System;
using System.Threading;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.World;
using UnityEngine;

#if METALOOP_UNITASK
using GameTaskBatch = Cysharp.Threading.Tasks.UniTask<MetaLoop.Contracts.Level.LevelDirectiveBatch>;
#else
using GameTaskBatch = System.Threading.Tasks.ValueTask<MetaLoop.Contracts.Level.LevelDirectiveBatch>;
#endif

namespace MetaLoop.Contracts.Level
{
    public enum DirectiveKind : byte
    {
        Spawner = 0,
        Loot = 1,
        Trigger = 2,
        Ambient = 3,
        Landmark = 4
    }

    /// <summary>Where a batch came from. Drives caching policy and QA telemetry.</summary>
    public enum DirectiveOrigin : byte
    {
        /// <summary>Produced offline by the bake pipeline. The shipping path.</summary>
        Baked = 0,
        /// <summary>Fetched from the ione API at runtime and cached to disk.</summary>
        Remote = 1,
        /// <summary>Reconstructed locally from the chunk seed. Always available, never fails.</summary>
        Deterministic = 2,
        Empty = 3
    }

    /// <summary>
    /// One placement instruction. 32 bytes, blittable — a chunk's worth of these can live in a
    /// NativeArray and be evaluated from a job without marshalling.
    /// </summary>
    [Serializable]
    public struct LevelDirective
    {
        /// <summary>Position relative to the chunk root, so directives stay valid under world origin shifts.</summary>
        public Vector3 LocalPosition;
        public float YawDegrees;

        public StringId ArchetypeId;
        public DirectiveKind Kind;

        /// <summary>0..255 selection weight, used when the spawn budget forces a subset.</summary>
        public byte Weight;

        /// <summary>Minimum performance tier at which this directive is still spawned.</summary>
        public byte MaxTierIndex;

        public byte Flags;

        /// <summary>Archetype-defined scalar (patrol radius, loot rarity roll, trigger radius...).</summary>
        public float Parameter;
    }

    /// <summary>
    /// A chunk's directives. <see cref="Directives"/> is a rented buffer that may be longer than
    /// <see cref="Count"/> — always iterate to Count, and always return it via
    /// <see cref="ILevelDirectiveSource.ReleaseBatch"/>.
    /// </summary>
    public readonly struct LevelDirectiveBatch
    {
        public readonly ChunkCoord Coord;
        public readonly LevelDirective[] Directives;
        public readonly int Count;
        public readonly DirectiveOrigin Origin;
        public readonly int RulesetVersion;

        public LevelDirectiveBatch(ChunkCoord coord, LevelDirective[] directives, int count,
            DirectiveOrigin origin, int rulesetVersion)
        {
            Coord = coord;
            Directives = directives;
            Count = count;
            Origin = origin;
            RulesetVersion = rulesetVersion;
        }

        public static LevelDirectiveBatch Empty(ChunkCoord coord)
            => new LevelDirectiveBatch(coord, Array.Empty<LevelDirective>(), 0, DirectiveOrigin.Empty, 0);

        public bool IsEmpty => Count == 0;
    }

    /// <summary>
    /// Supplies placement directives for a chunk.
    ///
    /// Contract every implementation must honour:
    ///   * NEVER blocks the main thread, and never throws for an ordinary failure — return
    ///     <see cref="LevelDirectiveBatch.Empty"/> and let the caller fall through to its next source.
    ///   * Deterministic for a given (world seed, chunk coord, ruleset version) triple, or explicitly
    ///     flagged <see cref="DirectiveOrigin.Remote"/> so the caller knows to cache the result.
    /// </summary>
    public interface ILevelDirectiveSource
    {
        string Name { get; }
        DirectiveOrigin Origin { get; }
        int RulesetVersion { get; }

        GameTaskBatch RequestAsync(ChunkDescriptor descriptor, CancellationToken ct);

        void ReleaseBatch(in LevelDirectiveBatch batch);
    }

    /// <summary>
    /// Turns an archetype id into a live, pooled GameObject. Keeps the level constructor free of
    /// any knowledge of prefabs, pools or Addressables.
    /// </summary>
    public interface IArchetypeFactory
    {
        bool CanSpawn(StringId archetypeId);

        /// <summary>Returns null when the archetype is unmapped or the pool ceiling is hit.</summary>
        GameObject Spawn(StringId archetypeId, Transform parent, Vector3 localPosition, Quaternion localRotation);

        void Despawn(StringId archetypeId, GameObject instance);

        /// <summary>Drops pooled-but-inactive instances. Called on <c>Application.lowMemory</c>.</summary>
        void TrimPools();
    }

    public readonly struct ChunkPopulatedEvent
    {
        public readonly ChunkCoord Coord;
        public readonly int SpawnedCount;
        public readonly DirectiveOrigin Origin;

        public ChunkPopulatedEvent(ChunkCoord coord, int spawnedCount, DirectiveOrigin origin)
        {
            Coord = coord;
            SpawnedCount = spawnedCount;
            Origin = origin;
        }
    }
}
