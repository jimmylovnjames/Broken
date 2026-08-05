using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Rendering;
using UnityEngine;

namespace MetaLoop.Rendering
{
    /// <summary>
    /// Maps a logical material key to one concrete <see cref="Material"/> per <see cref="GpuTier"/>.
    ///
    /// Authoring rule that keeps this honest: the four variants of a key must be visually
    /// interchangeable (same albedo, same silhouette) and differ only in shader cost — normal maps
    /// dropped, detail layers removed, parallax off. If a Low variant looks like a different
    /// material, the game looks broken on the devices that most need the saving.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Rendering/Shader Variant Set", fileName = "ShaderVariantSet")]
    public sealed class ShaderVariantSet : ScriptableObject
    {
        [Serializable]
        public sealed class VariantGroup
        {
            [Tooltip("Logical key, e.g. 'mat.terrain.rock'. Referenced by MaterialKeyTag components.")]
            public string MaterialKey = "mat.unnamed";

            [Tooltip("Index matches GpuTier: 0=Low, 1=Medium, 2=High, 3=Flagship. " +
                     "Empty slots fall back to the nearest lower populated tier.")]
            public Material[] PerTier = new Material[4];
        }

        [SerializeField] private VariantGroup[] _groups = Array.Empty<VariantGroup>();

        [Header("Warm-up")]
        [Tooltip("Pre-compiled variants warmed at boot. Without this, the first frame each variant " +
                 "appears costs a shader compile — a 100-300ms hitch on mid-range Android.")]
        [SerializeField] private ShaderVariantCollection _warmUpCollection;

        [Header("Global tier caps")]
        [Tooltip("Shader.globalMaximumLOD per tier. Cheap, global, and applies to materials this " +
                 "set does not map at all.")]
        [SerializeField] private int[] _globalShaderLodPerTier = { 200, 300, 400, 600 };

        private readonly Dictionary<int, Material[]> _byKey = new Dictionary<int, Material[]>(64);
        private bool _built;

        public ShaderVariantCollection WarmUpCollection => _warmUpCollection;

        private void OnEnable() => Build();

        public void Build()
        {
            _byKey.Clear();
            if (_groups == null) return;

            for (int i = 0; i < _groups.Length; i++)
            {
                VariantGroup group = _groups[i];
                if (group == null || string.IsNullOrWhiteSpace(group.MaterialKey)) continue;

                int key = StringId.FromString(group.MaterialKey).Value;
                if (_byKey.ContainsKey(key))
                {
                    Debug.LogError($"[MetaLoop] Duplicate material key '{group.MaterialKey}' in '{name}'.", this);
                    continue;
                }

                Material[] resolved = ResolveWithFallback(group);
                if (resolved != null) _byKey[key] = resolved;
            }

            _built = true;
        }

        /// <summary>
        /// Fills empty tier slots from the nearest lower populated tier, so a designer only has to
        /// author the variants that actually differ.
        /// </summary>
        private Material[] ResolveWithFallback(VariantGroup group)
        {
            var resolved = new Material[4];
            Material carried = null;

            for (int tier = 0; tier < 4; tier++)
            {
                Material authored = group.PerTier != null && tier < group.PerTier.Length
                    ? group.PerTier[tier]
                    : null;

                if (authored != null) carried = authored;
                resolved[tier] = carried;
            }

            if (carried == null)
            {
                Debug.LogError($"[MetaLoop] Material key '{group.MaterialKey}' in '{name}' has no " +
                               "material assigned for any tier and will be ignored.", this);
                return null;
            }

            // Anything still null after the forward pass is a Low slot with no material below it;
            // back-fill from the first populated tier.
            Material firstPopulated = resolved[0];
            if (firstPopulated == null)
            {
                for (int tier = 0; tier < 4 && firstPopulated == null; tier++)
                {
                    firstPopulated = resolved[tier];
                }

                for (int tier = 0; tier < 4 && resolved[tier] == null; tier++)
                {
                    resolved[tier] = firstPopulated;
                }
            }

            return resolved;
        }

        public bool TryResolve(StringId materialKey, GpuTier tier, out Material material)
        {
            if (!_built) Build();

            if (_byKey.TryGetValue(materialKey.Value, out Material[] variants))
            {
                material = variants[Mathf.Clamp((int)tier, 0, 3)];
                return material != null;
            }

            material = null;
            return false;
        }

        public int GlobalShaderLodFor(GpuTier tier)
        {
            if (_globalShaderLodPerTier == null || _globalShaderLodPerTier.Length < 4) return 600;
            return _globalShaderLodPerTier[Mathf.Clamp((int)tier, 0, 3)];
        }
    }

    /// <summary>
    /// Tags a renderer with its logical material key.
    ///
    /// A component rather than a name convention on purpose: matching materials by name at runtime
    /// means string comparisons on every streamed renderer, and it silently stops working the first
    /// time an artist renames an asset.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MaterialKeyTag : MonoBehaviour, IMaterialKeyProvider
    {
        [SerializeField] private string _materialKey = "mat.unnamed";

        [Tooltip("Which sub-mesh slot to rewrite. -1 rewrites every slot on the renderer.")]
        [SerializeField] private int _materialSlot = -1;

        private StringId _cached;
        private bool _hasCached;

        public StringId MaterialKey
        {
            get
            {
                if (!_hasCached)
                {
                    _cached = StringId.FromString(_materialKey);
                    _hasCached = true;
                }

                return _cached;
            }
        }

        public int MaterialSlot => _materialSlot;

        private void OnValidate() => _hasCached = false;
    }
}
