using MetaLoop.Contracts.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace MetaLoop.Rendering
{
    /// <summary>
    /// Classifies the device GPU into a <see cref="GpuTier"/> from <c>SystemInfo</c> alone.
    ///
    /// Deliberately capability-based rather than a device allow-list. A shipped allow-list is stale
    /// the week after launch and cannot classify a phone released after your last patch; capability
    /// thresholds keep classifying new hardware correctly forever, and are wrong in the safe
    /// direction (a new flagship briefly reads as High rather than Flagship) instead of the unsafe
    /// one.
    ///
    /// A per-device override table is still the right escape hatch for the handful of phones that
    /// lie about their capabilities — see <see cref="GpuTierOverride"/>.
    /// </summary>
    public sealed class GpuTierDetector : IGpuTierDetector
    {
        private readonly GpuTierOverride _overrides;

        public GpuTierDetector(GpuTierOverride overrides = null)
        {
            _overrides = overrides;
        }

        public GpuProfile Detect()
        {
            string deviceName = SystemInfo.graphicsDeviceName ?? "unknown";
            string vendor = SystemInfo.graphicsDeviceVendor ?? "unknown";

            int graphicsMemoryMb = SystemInfo.graphicsMemorySize;
            int systemMemoryMb = SystemInfo.systemMemorySize;
            int shaderLevel = SystemInfo.graphicsShaderLevel;
            int cores = SystemInfo.processorCount;
            bool compute = SystemInfo.supportsComputeShaders;
            bool vulkan = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Vulkan;
            bool astc = SystemInfo.SupportsTextureFormat(TextureFormat.ASTC_6x6);

            GpuTier tier = Classify(graphicsMemoryMb, systemMemoryMb, shaderLevel, cores, compute, vulkan);

            if (_overrides != null && _overrides.TryGetOverride(deviceName, out GpuTier overridden))
            {
                Debug.Log($"[MetaLoop] GPU tier override applied for '{deviceName}': {tier} -> {overridden}");
                tier = overridden;
            }

            var profile = new GpuProfile(tier, deviceName, vendor, graphicsMemoryMb, systemMemoryMb,
                shaderLevel, cores, compute, vulkan, astc);

            Debug.Log($"[MetaLoop] GPU '{deviceName}' ({vendor}) -> tier {tier} " +
                      $"[vram {graphicsMemoryMb}MB, ram {systemMemoryMb}MB, sm{shaderLevel}, " +
                      $"{cores} cores, compute={compute}, vulkan={vulkan}, astc={astc}]");

            return profile;
        }

        private static GpuTier Classify(int graphicsMemoryMb, int systemMemoryMb, int shaderLevel,
            int cores, bool supportsCompute, bool supportsVulkan)
        {
            // No compute or SM < 4.5 means an old GLES3.0-class part. Nothing else matters.
            if (!supportsCompute || shaderLevel < 45) return GpuTier.Low;

            // Android reports graphicsMemorySize as a driver-declared figure that is often just a
            // share of system RAM. Use it as a hint, never as the sole discriminator.
            int effectiveMemoryMb = Mathf.Max(graphicsMemoryMb, systemMemoryMb / 2);

            if (supportsVulkan && shaderLevel >= 50 && effectiveMemoryMb >= 3500 && cores >= 8)
            {
                return GpuTier.Flagship;
            }

            if (shaderLevel >= 46 && effectiveMemoryMb >= 2000 && cores >= 6)
            {
                return GpuTier.High;
            }

            if (effectiveMemoryMb >= 1200 && cores >= 4)
            {
                return GpuTier.Medium;
            }

            return GpuTier.Low;
        }
    }

    /// <summary>
    /// Per-device tier corrections. Matching is a case-insensitive substring test against
    /// <c>SystemInfo.graphicsDeviceName</c> — driver strings vary by ROM, so exact matching does not
    /// survive contact with real devices.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Rendering/GPU Tier Overrides", fileName = "GpuTierOverrides")]
    public sealed class GpuTierOverride : ScriptableObject
    {
        [System.Serializable]
        public struct Rule
        {
            [Tooltip("Case-insensitive substring of SystemInfo.graphicsDeviceName, e.g. 'Adreno (TM) 610'.")]
            public string DeviceNameContains;
            public GpuTier Tier;
        }

        [SerializeField] private Rule[] _rules = System.Array.Empty<Rule>();

        public bool TryGetOverride(string deviceName, out GpuTier tier)
        {
            tier = GpuTier.Low;
            if (string.IsNullOrEmpty(deviceName) || _rules == null) return false;

            for (int i = 0; i < _rules.Length; i++)
            {
                string needle = _rules[i].DeviceNameContains;
                if (string.IsNullOrWhiteSpace(needle)) continue;

                if (deviceName.IndexOf(needle, System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    tier = _rules[i].Tier;
                    return true;
                }
            }

            return false;
        }
    }
}
