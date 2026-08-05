using System;
using System.Threading;
using MetaLoop.Contracts.Core;
using UnityEngine;

#if METALOOP_UNITASK
using GameTaskPayload = Cysharp.Threading.Tasks.UniTask<MetaLoop.Contracts.World.ChunkPayload>;
#else
using GameTaskPayload = System.Threading.Tasks.ValueTask<MetaLoop.Contracts.World.ChunkPayload>;
#endif

namespace MetaLoop.Contracts.World
{
    /// <summary>
    /// Per-biome semantics baked out of Sceelix. This is the single structure that couples
    /// procedural generation to narrative: the streamer reads it to pick payloads, and the
    /// narrative assembler reads the exact same values to build NPC dialogue context. One source,
    /// no drift.
    ///
    /// All scalars are normalized 0..1 so a designer can retune Sceelix graph outputs without
    /// touching narrative thresholds.
    /// </summary>
    [Serializable]
    public struct BiomeMetadata
    {
        public StringId Id;
        public StringId ClimateId;          // "arid", "boreal", "irradiated", ...
        public StringId DominantFactionId;
        public StringId NarrativeToneId;    // drives Baseline line-selection weighting
        public StringId AmbienceProfileId;

        public float Aridity;
        public float Elevation;
        public float Hostility;             // → enemy density + dialogue threat framing
        public float Civilization;          // → loot table richness + dialogue formality
        public float Corruption;            // narrative-only story pressure axis

        public bool IsValid => Id.IsValid;
    }

    /// <summary>
    /// Baked, immutable description of one chunk. Produced offline by the Sceelix import pipeline;
    /// never mutated at runtime.
    /// </summary>
    [Serializable]
    public struct ChunkDescriptor
    {
        public ChunkCoord Coord;
        public StringId BiomeId;
        public StringId PayloadKey;   // asset key resolved by IChunkPayloadProvider
        public int Seed;              // deterministic per-chunk seed, derived from world seed
        public float DangerRating;    // 0..1
        public byte PoiCount;
        public byte LandmarkTier;     // 0 = none, 3 = story landmark

        public bool IsValid => BiomeId.IsValid;
    }

    /// <summary>
    /// Read-only view over the baked world. Implemented by a ScriptableObject asset so it costs one
    /// load at boot and zero allocations per query.
    /// </summary>
    public interface IWorldManifest
    {
        int WorldSeed { get; }
        float ChunkSize { get; }
        int ChunkCount { get; }
        /// <summary>Bumped whenever the bake pipeline changes shape; invalidates on-disk caches.</summary>
        int BakeVersion { get; }

        bool TryGetChunk(ChunkCoord coord, out ChunkDescriptor descriptor);
        bool TryGetBiome(StringId biomeId, out BiomeMetadata biome);
    }

    /// <summary>Opaque result of an asset load. <see cref="Token"/> is owned by the provider.</summary>
    public readonly struct ChunkPayload
    {
        public readonly GameObject Prefab;
        public readonly object Token;   // provider-private release handle (e.g. an Addressables handle)

        public ChunkPayload(GameObject prefab, object token)
        {
            Prefab = prefab;
            Token = token;
        }

        public bool IsValid => Prefab != null;
    }

    /// <summary>
    /// Asset-backend seam. The streamer knows nothing about Addressables, AssetBundles or Resources;
    /// swapping backends is a one-line registry change in the composition root.
    /// </summary>
    public interface IChunkPayloadProvider
    {
        /// <summary>
        /// Must not block the main thread. Must honour <paramref name="ct"/> — a cancelled load has
        /// to release whatever it already acquired, or the streamer leaks asset references on fast
        /// player traversal.
        /// </summary>
        GameTaskPayload LoadAsync(ChunkDescriptor descriptor, CancellationToken ct);

        /// <summary>Balances every successful LoadAsync exactly once.</summary>
        void Release(in ChunkPayload payload);
    }

    /// <summary>
    /// ScriptableObject base for payload providers.
    ///
    /// It exists so the composition root can serialize a provider reference without naming a
    /// concrete backend: <c>WorldInstaller</c> holds one of these, and dropping in the Addressables
    /// provider instead of the prefab one is an inspector change rather than a code change. A bare
    /// <see cref="IChunkPayloadProvider"/> field cannot do that — Unity does not serialize interface
    /// references.
    /// </summary>
    public abstract class ChunkPayloadProviderAsset : ScriptableObject, IChunkPayloadProvider
    {
        public abstract GameTaskPayload LoadAsync(ChunkDescriptor descriptor, CancellationToken ct);

        public abstract void Release(in ChunkPayload payload);
    }

    /// <summary>Live handle to a resident chunk.</summary>
    public readonly struct ChunkHandle
    {
        public readonly ChunkCoord Coord;
        public readonly Transform Root;
        public readonly StringId BiomeId;
        public readonly int Seed;

        public ChunkHandle(ChunkCoord coord, Transform root, StringId biomeId, int seed)
        {
            Coord = coord;
            Root = root;
            BiomeId = biomeId;
            Seed = seed;
        }

        public bool IsValid => Root != null;
    }

    public interface IWorldStreamer
    {
        /// <summary>Streaming focus. Null is legal and simply pauses streaming.</summary>
        Transform Focus { get; set; }

        ChunkCoord FocusChunk { get; }
        int ResidentChunkCount { get; }
        int PendingLoadCount { get; }

        bool TryGetChunk(ChunkCoord coord, out ChunkHandle handle);

        /// <summary>Drops every resident chunk. Used on teleport/level transition.</summary>
        void FlushAll();
    }

    // ---- Events -----------------------------------------------------------------------------

    /// <summary>Raised on the frame a chunk becomes fully resident and its content is live.</summary>
    public readonly struct ChunkLoadedEvent
    {
        public readonly ChunkCoord Coord;
        public readonly StringId BiomeId;
        public readonly int Seed;
        public readonly Transform Root;

        public ChunkLoadedEvent(ChunkCoord coord, StringId biomeId, int seed, Transform root)
        {
            Coord = coord;
            BiomeId = biomeId;
            Seed = seed;
            Root = root;
        }
    }

    /// <summary>
    /// Raised immediately BEFORE a chunk's objects are returned to their pools, so subscribers get
    /// a chance to release anything they parented under it. Subscribers must not retain
    /// <see cref="Root"/> past this callback.
    /// </summary>
    public readonly struct ChunkUnloadingEvent
    {
        public readonly ChunkCoord Coord;
        public readonly StringId BiomeId;
        public readonly Transform Root;

        public ChunkUnloadingEvent(ChunkCoord coord, StringId biomeId, Transform root)
        {
            Coord = coord;
            BiomeId = biomeId;
            Root = root;
        }
    }

    /// <summary>Raised when the focus crosses a chunk boundary — the narrative sync trigger.</summary>
    public readonly struct FocusChunkChangedEvent
    {
        public readonly ChunkCoord Previous;
        public readonly ChunkCoord Current;
        public readonly StringId BiomeId;

        public FocusChunkChangedEvent(ChunkCoord previous, ChunkCoord current, StringId biomeId)
        {
            Previous = previous;
            Current = current;
            BiomeId = biomeId;
        }
    }
}
