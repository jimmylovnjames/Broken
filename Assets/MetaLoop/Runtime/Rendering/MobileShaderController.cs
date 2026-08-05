using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Rendering;
using UnityEngine;

namespace MetaLoop.Rendering
{
    /// <summary>
    /// Swaps material variants by detected GPU tier, and warms the resulting shader variants before
    /// gameplay starts.
    ///
    /// Two things here are the difference between "works" and "ships":
    ///
    /// 1. It writes <c>sharedMaterials</c>, never <c>materials</c>. Touching <c>Renderer.material</c>
    ///    clones the material — per renderer. On a streamed world that is thousands of leaked
    ///    Material objects and a steadily climbing memory graph that looks like a mysterious leak
    ///    right up until someone profiles it.
    ///
    /// 2. It warms the variant collection at boot. Mobile GPUs compile shader variants on first use;
    ///    the frame a new variant first renders costs 100-300ms on mid-range Android. Swapping
    ///    materials at runtime without warming just moves that hitch to a worse moment.
    ///
    /// GPU tier is resolved exactly once and never changes at runtime. Thermal scaling is the
    /// PerformanceDirector's job — re-resolving materials when a device heats up would trigger the
    /// very compile hitches this class exists to avoid.
    /// </summary>
    public sealed class MobileShaderController : IShaderVariantController, IMetaLoopSystem
    {
        private static readonly List<Renderer> RendererBuffer = new List<Renderer>(256);
        private static readonly List<MaterialKeyTag> TagBuffer = new List<MaterialKeyTag>(256);

        private readonly IGpuTierDetector _detector;
        private readonly ShaderVariantSet _variants;
        private readonly bool _warmUpAtBoot;

        private IEventBus _events;
        private GpuProfile _profile;
        private Material[] _slotScratch = new Material[8];
        private bool _disposed;

        public int InitializationOrder => SystemOrder.Rendering;

        public MobileShaderController(IGpuTierDetector detector, ShaderVariantSet variants,
            bool warmUpAtBoot = true)
        {
            _detector = detector ?? throw new ArgumentNullException(nameof(detector));
            _variants = variants ?? throw new ArgumentNullException(nameof(variants));
            _warmUpAtBoot = warmUpAtBoot;
        }

        public GpuProfile Gpu => _profile;

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            _events = services.Resolve<IEventBus>();

            _profile = _detector.Detect();

            // Global LOD cap catches every material the variant set does not map — including
            // third-party and engine materials.
            Shader.globalMaximumLOD = _variants.GlobalShaderLodFor(_profile.Tier);

            ApplyTierKeywords(_profile.Tier);

            if (_warmUpAtBoot) WarmUp();

            _events.Publish(new GpuTierResolvedEvent(in _profile));
        }

        public Material Resolve(StringId materialKey)
        {
            return _variants.TryResolve(materialKey, _profile.Tier, out Material material) ? material : null;
        }

        public int ApplyToHierarchy(Transform root)
        {
            if (root == null) return 0;

            int rewritten = 0;

            // GetComponentsInChildren into a reusable list: the array-returning overload allocates
            // a fresh array per chunk, and this runs on every streamed chunk.
            root.GetComponentsInChildren(true, TagBuffer);

            for (int i = 0; i < TagBuffer.Count; i++)
            {
                MaterialKeyTag tag = TagBuffer[i];
                if (tag == null) continue;

                if (!_variants.TryResolve(tag.MaterialKey, _profile.Tier, out Material material)) continue;

                var renderer = tag.GetComponent<Renderer>();
                if (renderer == null) continue;

                if (RewriteRenderer(renderer, material, tag.MaterialSlot)) rewritten++;
            }

            TagBuffer.Clear();
            return rewritten;
        }

        private bool RewriteRenderer(Renderer renderer, Material material, int slot)
        {
            // sharedMaterials returns a fresh array every call; the write-back below is what
            // actually applies changes, so there is no way to avoid the array. Keep the scratch
            // buffer for the assignment path and accept one array per rewritten renderer.
            Material[] current = renderer.sharedMaterials;
            if (current == null || current.Length == 0) return false;

            if (_slotScratch.Length < current.Length)
            {
                _slotScratch = new Material[current.Length];
            }

            bool changed = false;

            for (int i = 0; i < current.Length; i++)
            {
                bool targeted = slot < 0 || slot == i;
                Material desired = targeted ? material : current[i];

                if (!ReferenceEquals(desired, current[i])) changed = true;
                _slotScratch[i] = desired;
            }

            if (!changed) return false;

            // Assigning a longer scratch array would add empty submesh slots; copy out exactly.
            var applied = new Material[current.Length];
            Array.Copy(_slotScratch, applied, current.Length);
            renderer.sharedMaterials = applied;

            return true;
        }

        /// <summary>
        /// Global shader keywords let a single shader branch on tier without a separate material —
        /// the right tool for cheap, uniform switches (fog quality, specular on/off).
        /// </summary>
        private static void ApplyTierKeywords(GpuTier tier)
        {
            Shader.DisableKeyword("METALOOP_TIER_LOW");
            Shader.DisableKeyword("METALOOP_TIER_MEDIUM");
            Shader.DisableKeyword("METALOOP_TIER_HIGH");
            Shader.DisableKeyword("METALOOP_TIER_FLAGSHIP");

            switch (tier)
            {
                case GpuTier.Low: Shader.EnableKeyword("METALOOP_TIER_LOW"); break;
                case GpuTier.Medium: Shader.EnableKeyword("METALOOP_TIER_MEDIUM"); break;
                case GpuTier.High: Shader.EnableKeyword("METALOOP_TIER_HIGH"); break;
                default: Shader.EnableKeyword("METALOOP_TIER_FLAGSHIP"); break;
            }
        }

        private void WarmUp()
        {
            ShaderVariantCollection collection = _variants.WarmUpCollection;
            if (collection == null)
            {
                Debug.LogWarning("[MetaLoop] No ShaderVariantCollection assigned. Expect first-use " +
                                 "shader compile hitches on device. Record one via " +
                                 "Graphics Settings > Shader Loading > Save to asset after a full playthrough.");
                return;
            }

            // Synchronous and slow by design — it belongs on the loading screen, which is the only
            // moment in the session where a few hundred milliseconds costs nothing.
            collection.WarmUp();
            Debug.Log($"[MetaLoop] Warmed {collection.variantCount} shader variants for tier {_profile.Tier}.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            RendererBuffer.Clear();
            TagBuffer.Clear();
            _events = null;
        }
    }
}
