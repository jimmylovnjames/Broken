using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using UnityEngine;

namespace MetaLoop.Gameplay.Level
{
    /// <summary>
    /// Per-biome archetype pools, keyed by <see cref="DirectiveKind"/>.
    ///
    /// This is the designer-facing half of AI-driven scene construction: whatever produces the
    /// directives — the deterministic generator, the ione API, or a future system — may only place
    /// archetypes that appear in this table for that biome. Generation stays creative; the content
    /// it can reach stays authored and bounded.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Level/Biome Archetype Table", fileName = "BiomeArchetypeTable")]
    public sealed class BiomeArchetypeTable : ScriptableObject
    {
        [Serializable]
        public sealed class BiomeEntry
        {
            [Tooltip("Must match a biome Id in the BakedWorldManifest.")]
            public string BiomeId = "biome.unnamed";

            public string[] Spawners = Array.Empty<string>();
            public string[] Loot = Array.Empty<string>();
            public string[] Triggers = Array.Empty<string>();
            public string[] Ambient = Array.Empty<string>();
            public string[] Landmarks = Array.Empty<string>();

            [Header("Density (per chunk, before tier scaling)")]
            [Range(0, 64)] public int BaseSpawnerCount = 4;
            [Range(0, 64)] public int BaseLootCount = 3;
            [Range(0, 32)] public int BaseAmbientCount = 8;

            [Tooltip("Extra spawners at hostility 1.0, on top of the base count.")]
            [Range(0, 32)] public int HostilitySpawnerBonus = 6;

            [Tooltip("Extra loot at civilization 1.0, on top of the base count.")]
            [Range(0, 32)] public int CivilizationLootBonus = 5;
        }

        [SerializeField] private BiomeEntry[] _entries = Array.Empty<BiomeEntry>();
        [SerializeField] private BiomeEntry _fallback;

        private readonly Dictionary<int, ResolvedEntry> _byBiome = new Dictionary<int, ResolvedEntry>(32);
        private ResolvedEntry _resolvedFallback;
        private bool _built;

        internal sealed class ResolvedEntry
        {
            internal StringId[] Spawners;
            internal StringId[] Loot;
            internal StringId[] Triggers;
            internal StringId[] Ambient;
            internal StringId[] Landmarks;
            internal int BaseSpawnerCount;
            internal int BaseLootCount;
            internal int BaseAmbientCount;
            internal int HostilitySpawnerBonus;
            internal int CivilizationLootBonus;

            internal StringId[] For(DirectiveKind kind)
            {
                switch (kind)
                {
                    case DirectiveKind.Spawner: return Spawners;
                    case DirectiveKind.Loot: return Loot;
                    case DirectiveKind.Trigger: return Triggers;
                    case DirectiveKind.Ambient: return Ambient;
                    case DirectiveKind.Landmark: return Landmarks;
                    default: return Array.Empty<StringId>();
                }
            }
        }

        private void OnEnable() => Build();

        public void Build()
        {
            _byBiome.Clear();

            if (_entries != null)
            {
                for (int i = 0; i < _entries.Length; i++)
                {
                    BiomeEntry entry = _entries[i];
                    if (entry == null || string.IsNullOrWhiteSpace(entry.BiomeId)) continue;

                    int key = StringId.FromString(entry.BiomeId).Value;
                    _byBiome[key] = Resolve(entry);
                }
            }

            _resolvedFallback = _fallback != null ? Resolve(_fallback) : null;
            _built = true;
        }

        internal ResolvedEntry Get(StringId biomeId)
        {
            if (!_built) Build();
            return _byBiome.TryGetValue(biomeId.Value, out ResolvedEntry entry) ? entry : _resolvedFallback;
        }

        private static ResolvedEntry Resolve(BiomeEntry entry)
        {
            return new ResolvedEntry
            {
                Spawners = ToIds(entry.Spawners),
                Loot = ToIds(entry.Loot),
                Triggers = ToIds(entry.Triggers),
                Ambient = ToIds(entry.Ambient),
                Landmarks = ToIds(entry.Landmarks),
                BaseSpawnerCount = entry.BaseSpawnerCount,
                BaseLootCount = entry.BaseLootCount,
                BaseAmbientCount = entry.BaseAmbientCount,
                HostilitySpawnerBonus = entry.HostilitySpawnerBonus,
                CivilizationLootBonus = entry.CivilizationLootBonus
            };
        }

#if UNITY_EDITOR
        /// <summary>
        /// Editor / bake-pipeline / test write path, matching <c>BakedWorldManifest.SetBakedData</c>.
        /// Never called at runtime.
        /// </summary>
        public void SetEntries(BiomeEntry[] entries, BiomeEntry fallback = null)
        {
            _entries = entries ?? Array.Empty<BiomeEntry>();
            _fallback = fallback;
            Build();
        }
#endif

        private static StringId[] ToIds(string[] source)
        {
            if (source == null || source.Length == 0) return Array.Empty<StringId>();

            var ids = new List<StringId>(source.Length);
            for (int i = 0; i < source.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(source[i])) continue;
                ids.Add(StringId.FromString(source[i]));
            }

            return ids.ToArray();
        }
    }
}
