using MetaLoop.Contracts.Core;
using UnityEngine;

namespace MetaLoop.Contracts.Rendering
{
    /// <summary>
    /// Static capability class of the device's GPU. Distinct from <c>PerformanceTier</c> on purpose:
    /// GPU tier is fixed at boot and selects which *shader variants* ship into the frame; the
    /// performance tier moves continuously with heat and selects how *hard* those variants are run.
    /// Conflating the two is why mobile titles end up recompiling shaders mid-session.
    /// </summary>
    public enum GpuTier : byte
    {
        Low = 0,       // no compute, <=2GB, older Adreno 5xx / Mali-T
        Medium = 1,
        High = 2,
        Flagship = 3
    }

    public readonly struct GpuProfile
    {
        public readonly GpuTier Tier;
        public readonly string DeviceName;
        public readonly string VendorName;
        public readonly int GraphicsMemoryMb;
        public readonly int SystemMemoryMb;
        public readonly int ShaderLevel;
        public readonly int ProcessorCount;
        public readonly bool SupportsCompute;
        public readonly bool SupportsVulkan;
        public readonly bool SupportsAstc;

        public GpuProfile(GpuTier tier, string deviceName, string vendorName, int graphicsMemoryMb,
            int systemMemoryMb, int shaderLevel, int processorCount, bool supportsCompute,
            bool supportsVulkan, bool supportsAstc)
        {
            Tier = tier;
            DeviceName = deviceName;
            VendorName = vendorName;
            GraphicsMemoryMb = graphicsMemoryMb;
            SystemMemoryMb = systemMemoryMb;
            ShaderLevel = shaderLevel;
            ProcessorCount = processorCount;
            SupportsCompute = supportsCompute;
            SupportsVulkan = supportsVulkan;
            SupportsAstc = supportsAstc;
        }
    }

    public interface IGpuTierDetector
    {
        GpuProfile Detect();
    }

    /// <summary>
    /// Owns material-variant selection for the detected GPU tier. Resolution happens once at boot;
    /// runtime callers only ever ask for an already-resolved material.
    /// </summary>
    public interface IShaderVariantController
    {
        GpuProfile Gpu { get; }

        /// <summary>Tier-appropriate material for a logical material key, or null if unmapped.</summary>
        Material Resolve(StringId materialKey);

        /// <summary>
        /// Rewrites every renderer under <paramref name="root"/> whose material key is mapped.
        /// Called by the streamer on freshly instantiated chunk content, and by the level
        /// constructor on spawned props.
        /// </summary>
        int ApplyToHierarchy(Transform root);
    }

    /// <summary>
    /// Tags a renderer with a logical material key so the variant controller can rewrite it without
    /// string comparisons on material names at runtime.
    /// </summary>
    public interface IMaterialKeyProvider
    {
        StringId MaterialKey { get; }
    }

    public readonly struct GpuTierResolvedEvent
    {
        public readonly GpuProfile Profile;
        public GpuTierResolvedEvent(in GpuProfile profile) => Profile = profile;
    }
}
