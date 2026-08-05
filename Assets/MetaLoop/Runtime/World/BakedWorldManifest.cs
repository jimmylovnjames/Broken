using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.World;
using UnityEngine;

namespace MetaLoop.World
{
    /// <summary>
    /// Runtime-facing, immutable world description produced by the Sceelix import pipeline.
    ///
    /// SCEELIX BOUNDARY — this is the whole of it. Sceelix is a desktop authoring tool; nothing in
    /// it ships to the device. The editor-side importer walks a Sceelix export and writes this
    /// asset. At runtime there is no Sceelix code, no graph evaluation, and no dependency to break
    /// when Sceelix changes version.
    ///
    /// Explicit chunk entries are for authored/landmark territory. Everything else is synthesized
    /// deterministically from the world seed — an open world cannot afford one serialized record
    /// per chunk, and the synthesized path is the same function the bake pipeline uses, so authored
    /// and synthesized chunks are indistinguishable to consumers.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/World/Baked World Manifest", fileName = "BakedWorldManifest")]
    public sealed class BakedWorldManifest : ScriptableObject, IWorldManifest
    {
        [Serializable]
        public sealed class BiomeDefinition
        {
            [Tooltip("Stable biome key. Hashed to a StringId at load; renaming it breaks saved games.")]
            public string Id = "biome.unnamed";

            public string ClimateId = "climate.temperate";
            public string DominantFactionId = "faction.none";
            public string NarrativeToneId = "tone.neutral";
            public string AmbienceProfileId = "ambience.default";

            [Tooltip("Default chunk payload prefab key for this biome.")]
            public string PayloadKey = "chunk.default";

            [Range(0f, 1f)] public float Aridity = 0.5f;
            [Range(0f, 1f)] public float Elevation = 0.5f;
            [Range(0f, 1f)] public float Hostility = 0.3f;
            [Range(0f, 1f)] public float Civilization = 0.3f;
            [Range(0f, 1f)] public float Corruption;

            [Tooltip("Relative frequency when synthesizing unauthored chunks.")]
            [Min(0f)] public float SelectionWeight = 1f;
        }

        [Serializable]
        public struct AuthoredChunk
        {
            public int X;
            public int Z;
            [Tooltip("Index into the Biomes array.")]
            public int BiomeIndex;
            [Tooltip("Blank falls back to the biome's default payload key.")]
            public string PayloadKeyOverride;
            [Range(0f, 1f)] public float DangerRating;
            [Range(0, 255)] public int PoiCount;
            [Range(0, 3)] public int LandmarkTier;
        }

        [Header("Identity")]
        [SerializeField] private int _worldSeed = 1337;
        [SerializeField, Min(1)] private int _bakeVersion = 1;

        [Header("Topology")]
        [SerializeField, Min(1f)] private float _chunkSize = 128f;

        [Header("Content")]
        [SerializeField] private BiomeDefinition[] _biomes = Array.Empty<BiomeDefinition>();
        [SerializeField] private AuthoredChunk[] _authoredChunks = Array.Empty<AuthoredChunk>();

        // --- Runtime indices, rebuilt on load; never serialized. ---
        private readonly Dictionary<int, BiomeMetadata> _biomesById = new Dictionary<int, BiomeMetadata>(32);
        private readonly Dictionary<long, ChunkDescriptor> _authoredByKey = new Dictionary<long, ChunkDescriptor>(256);
        private StringId[] _biomeIds = Array.Empty<StringId>();
        private StringId[] _biomePayloadKeys = Array.Empty<StringId>();
        private float[] _cumulativeWeights = Array.Empty<float>();
        private float _totalWeight;
        private bool _built;

        public int WorldSeed => _worldSeed;
        public float ChunkSize => _chunkSize;
        public int BakeVersion => _bakeVersion;
        public int ChunkCount => _authoredChunks.Length;
        public int BiomeCount => _biomes.Length;

        private void OnEnable() => Build();

        /// <summary>Idempotent. Public so the editor importer can rebuild after writing new data.</summary>
        public void Build()
        {
            _biomesById.Clear();
            _authoredByKey.Clear();

            int biomeCount = _biomes?.Length ?? 0;
            _biomeIds = new StringId[biomeCount];
            _biomePayloadKeys = new StringId[biomeCount];
            _cumulativeWeights = new float[biomeCount];
            _totalWeight = 0f;

            for (int i = 0; i < biomeCount; i++)
            {
                BiomeDefinition definition = _biomes[i];
                if (definition == null || string.IsNullOrWhiteSpace(definition.Id))
                {
                    Debug.LogError($"[MetaLoop] '{name}' biome #{i} has no Id and was skipped.", this);
                    _cumulativeWeights[i] = _totalWeight;
                    continue;
                }

                StringId id = StringId.FromString(definition.Id);
                _biomeIds[i] = id;
                _biomePayloadKeys[i] = StringId.FromString(
                    string.IsNullOrWhiteSpace(definition.PayloadKey) ? "chunk.default" : definition.PayloadKey);

                _biomesById[id.Value] = new BiomeMetadata
                {
                    Id = id,
                    ClimateId = StringId.FromString(definition.ClimateId),
                    DominantFactionId = StringId.FromString(definition.DominantFactionId),
                    NarrativeToneId = StringId.FromString(definition.NarrativeToneId),
                    AmbienceProfileId = StringId.FromString(definition.AmbienceProfileId),
                    Aridity = definition.Aridity,
                    Elevation = definition.Elevation,
                    Hostility = definition.Hostility,
                    Civilization = definition.Civilization,
                    Corruption = definition.Corruption
                };

                _totalWeight += Mathf.Max(0f, definition.SelectionWeight);
                _cumulativeWeights[i] = _totalWeight;
            }

            if (_authoredChunks != null)
            {
                for (int i = 0; i < _authoredChunks.Length; i++)
                {
                    AuthoredChunk authored = _authoredChunks[i];
                    if (authored.BiomeIndex < 0 || authored.BiomeIndex >= biomeCount)
                    {
                        Debug.LogError(
                            $"[MetaLoop] '{name}' authored chunk ({authored.X},{authored.Z}) references " +
                            $"biome index {authored.BiomeIndex}, which does not exist. Skipped.", this);
                        continue;
                    }

                    var coord = new ChunkCoord(authored.X, authored.Z);
                    StringId payloadKey = string.IsNullOrWhiteSpace(authored.PayloadKeyOverride)
                        ? _biomePayloadKeys[authored.BiomeIndex]
                        : StringId.FromString(authored.PayloadKeyOverride);

                    _authoredByKey[coord.Key] = new ChunkDescriptor
                    {
                        Coord = coord,
                        BiomeId = _biomeIds[authored.BiomeIndex],
                        PayloadKey = payloadKey,
                        Seed = DeriveChunkSeed(_worldSeed, coord),
                        DangerRating = authored.DangerRating,
                        PoiCount = (byte)Mathf.Clamp(authored.PoiCount, 0, 255),
                        LandmarkTier = (byte)Mathf.Clamp(authored.LandmarkTier, 0, 3)
                    };
                }
            }

            _built = true;
        }

        public bool TryGetBiome(StringId biomeId, out BiomeMetadata biome)
        {
            if (!_built) Build();
            return _biomesById.TryGetValue(biomeId.Value, out biome);
        }

        public bool TryGetChunk(ChunkCoord coord, out ChunkDescriptor descriptor)
        {
            if (!_built) Build();

            if (_authoredByKey.TryGetValue(coord.Key, out descriptor)) return true;

            if (_biomeIds.Length == 0)
            {
                descriptor = default;
                return false;
            }

            descriptor = Synthesize(coord);
            return true;
        }

        /// <summary>
        /// Deterministic biome selection for unauthored territory. Pure function of
        /// (world seed, coord) — the bake pipeline, the runtime streamer and the level constructor
        /// all call it and must agree, or a chunk's props will not match its terrain.
        /// </summary>
        private ChunkDescriptor Synthesize(ChunkCoord coord)
        {
            int seed = DeriveChunkSeed(_worldSeed, coord);

            // Two decorrelated draws from the same seed: one selects biome, one perturbs danger.
            float selector = Normalize01(Hash(seed, 0x9E3779B9)) * _totalWeight;

            int biomeIndex = 0;
            for (int i = 0; i < _cumulativeWeights.Length; i++)
            {
                if (selector <= _cumulativeWeights[i])
                {
                    biomeIndex = i;
                    break;
                }
            }

            BiomeDefinition definition = _biomes[biomeIndex];
            float dangerJitter = (Normalize01(Hash(seed, 0x85EBCA6B)) - 0.5f) * 0.3f;

            return new ChunkDescriptor
            {
                Coord = coord,
                BiomeId = _biomeIds[biomeIndex],
                PayloadKey = _biomePayloadKeys[biomeIndex],
                Seed = seed,
                DangerRating = Mathf.Clamp01((definition?.Hostility ?? 0.3f) + dangerJitter),
                PoiCount = (byte)(Hash(seed, 0xC2B2AE35) % 4),
                LandmarkTier = 0
            };
        }

        /// <summary>Stable per-chunk seed. Must match the editor bake pipeline exactly.</summary>
        public static int DeriveChunkSeed(int worldSeed, ChunkCoord coord)
        {
            unchecked
            {
                uint h = (uint)worldSeed;
                h = (h ^ (uint)coord.X) * 0x9E3779B1u;
                h ^= h >> 15;
                h = (h ^ (uint)coord.Z) * 0x85EBCA77u;
                h ^= h >> 13;
                int seed = (int)h;
                return seed == 0 ? 1 : seed;
            }
        }

        private static uint Hash(int seed, uint salt)
        {
            unchecked
            {
                uint h = (uint)seed ^ salt;
                h ^= h >> 16;
                h *= 0x7FEB352Du;
                h ^= h >> 15;
                h *= 0x846CA68Bu;
                h ^= h >> 16;
                return h;
            }
        }

        private static float Normalize01(uint value) => (value & 0x00FFFFFF) / 16777215f;

#if UNITY_EDITOR
        /// <summary>Editor/bake-pipeline write path. Never called at runtime.</summary>
        public void SetBakedData(int worldSeed, float chunkSize, int bakeVersion,
            BiomeDefinition[] biomes, AuthoredChunk[] authoredChunks)
        {
            _worldSeed = worldSeed;
            _chunkSize = Mathf.Max(1f, chunkSize);
            _bakeVersion = Mathf.Max(1, bakeVersion);
            _biomes = biomes ?? Array.Empty<BiomeDefinition>();
            _authoredChunks = authoredChunks ?? Array.Empty<AuthoredChunk>();
            Build();
        }
#endif
    }
}
