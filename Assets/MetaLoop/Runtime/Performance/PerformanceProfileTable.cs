using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Designer-authored profile per <see cref="PerformanceTier"/>, plus the governor's tuning.
    ///
    /// Keeping the tuning constants in an asset rather than in code is not cosmetic: thermal
    /// behaviour differs enough between a Snapdragon 8-series and a mid-range Dimensity that these
    /// numbers get retuned per device class during certification, and that must not require a build.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Performance/Profile Table", fileName = "PerformanceProfileTable")]
    public sealed class PerformanceProfileTable : ScriptableObject
    {
        private const int TierCount = 5;   // Ultra, High, Balanced, Efficient, Survival

        [Header("Profiles (index == PerformanceTier)")]
        [SerializeField] private PerformanceProfile[] _profiles = new PerformanceProfile[TierCount];

        [Header("Governor thresholds")]
        [Tooltip("Pressure above which the governor starts counting toward a downgrade.")]
        [Range(0f, 1f)] [SerializeField] private float _downgradeThreshold = 0.72f;

        [Tooltip("Pressure below which the governor starts counting toward an upgrade. Must be " +
                 "well under the downgrade threshold — the gap IS the hysteresis band.")]
        [Range(0f, 1f)] [SerializeField] private float _upgradeThreshold = 0.38f;

        [Header("Governor dwell (seconds)")]
        [Tooltip("Deliberately short: heat hurts immediately, so shed load quickly.")]
        [Min(0.1f)] [SerializeField] private float _downgradeDwell = 2f;

        [Tooltip("Deliberately long. Upgrading early is what causes the sawtooth every mobile " +
                 "title ships with: scale up, overheat, scale down, repeat every 30 seconds.")]
        [Min(1f)] [SerializeField] private float _upgradeDwell = 20f;

        [Tooltip("If an upgrade is undone within this window, the next upgrade dwell is doubled " +
                 "(up to 4x). Self-tunes the governor to the device it is actually running on.")]
        [Min(1f)] [SerializeField] private float _upgradeRegretWindow = 25f;

        [Header("Emergency")]
        [Tooltip("At or above this OS-reported severity the governor drops straight to Survival, " +
                 "ignoring all dwell timers.")]
        [SerializeField] private ThermalSeverity _emergencySeverity = ThermalSeverity.Severe;

        public float DowngradeThreshold => _downgradeThreshold;
        public float UpgradeThreshold => Mathf.Min(_upgradeThreshold, _downgradeThreshold - 0.05f);
        public float DowngradeDwell => _downgradeDwell;
        public float UpgradeDwell => _upgradeDwell;
        public float UpgradeRegretWindow => _upgradeRegretWindow;
        public ThermalSeverity EmergencySeverity => _emergencySeverity;

        public PerformanceProfile Get(PerformanceTier tier)
        {
            int index = (int)tier;
            if (_profiles == null || index < 0 || index >= _profiles.Length)
            {
                return PerformanceProfile.Fallback;
            }

            PerformanceProfile profile = _profiles[index];

            // An unconfigured entry serializes as all-zero, which would set targetFrameRate 0 and
            // a streaming radius of 0 — a black screen that looks like an engine bug. Detect and
            // substitute instead.
            if (profile.TargetFrameRate <= 0 || profile.StreamingRadiusChunks <= 0)
            {
                Debug.LogWarning($"[MetaLoop] Profile for tier '{tier}' in '{name}' is unconfigured; " +
                                 "using the safe fallback.", this);
                profile = PerformanceProfile.Fallback;
            }

            profile.Tier = tier;
            return profile;
        }

        private void OnValidate()
        {
            if (_profiles == null || _profiles.Length == TierCount) return;
            System.Array.Resize(ref _profiles, TierCount);
        }

        /// <summary>Fills the table with sane Android defaults. Exposed for the editor menu item.</summary>
        [ContextMenu("Reset To Android Defaults")]
        public void ResetToAndroidDefaults()
        {
            _profiles = new[]
            {
                // Ultra — flagship, cool device, plugged in or early in a session.
                new PerformanceProfile
                {
                    Tier = PerformanceTier.Ultra, TargetFrameRate = 60,
                    LodBias = 1.6f, MaximumLodLevel = 0,
                    ShadowsEnabled = true, ShadowDistance = 80f,
                    ShadowResolution = ShadowResolution.High, ShadowCascades = 2,
                    TextureMipmapLimit = 0, RenderScale = 1f,
                    AiTickHz = 15, MaxAgentsPerFrame = 40,
                    AsyncUploadTimeSliceMs = 4, AsyncUploadBufferSizeMb = 16,
                    StreamingRadiusChunks = 5, StreamingBudgetMs = 4f, MaxConcurrentChunkLoads = 3
                },
                new PerformanceProfile
                {
                    Tier = PerformanceTier.High, TargetFrameRate = 60,
                    LodBias = 1.2f, MaximumLodLevel = 0,
                    ShadowsEnabled = true, ShadowDistance = 60f,
                    ShadowResolution = ShadowResolution.Medium, ShadowCascades = 2,
                    TextureMipmapLimit = 0, RenderScale = 0.95f,
                    AiTickHz = 12, MaxAgentsPerFrame = 30,
                    AsyncUploadTimeSliceMs = 3, AsyncUploadBufferSizeMb = 16,
                    StreamingRadiusChunks = 4, StreamingBudgetMs = 3f, MaxConcurrentChunkLoads = 2
                },
                new PerformanceProfile
                {
                    Tier = PerformanceTier.Balanced, TargetFrameRate = 45,
                    LodBias = 1f, MaximumLodLevel = 0,
                    ShadowsEnabled = true, ShadowDistance = 45f,
                    ShadowResolution = ShadowResolution.Medium, ShadowCascades = 1,
                    TextureMipmapLimit = 0, RenderScale = 0.85f,
                    AiTickHz = 8, MaxAgentsPerFrame = 20,
                    AsyncUploadTimeSliceMs = 2, AsyncUploadBufferSizeMb = 8,
                    StreamingRadiusChunks = 3, StreamingBudgetMs = 2f, MaxConcurrentChunkLoads = 2
                },
                new PerformanceProfile
                {
                    Tier = PerformanceTier.Efficient, TargetFrameRate = 30,
                    LodBias = 0.7f, MaximumLodLevel = 1,
                    ShadowsEnabled = true, ShadowDistance = 30f,
                    ShadowResolution = ShadowResolution.Low, ShadowCascades = 1,
                    TextureMipmapLimit = 1, RenderScale = 0.75f,
                    AiTickHz = 5, MaxAgentsPerFrame = 12,
                    AsyncUploadTimeSliceMs = 2, AsyncUploadBufferSizeMb = 8,
                    StreamingRadiusChunks = 2, StreamingBudgetMs = 1.5f, MaxConcurrentChunkLoads = 1
                },
                // Survival — thermal emergency. Must remain playable and inputs must stay responsive.
                new PerformanceProfile
                {
                    Tier = PerformanceTier.Survival, TargetFrameRate = 30,
                    LodBias = 0.5f, MaximumLodLevel = 2,
                    ShadowsEnabled = false, ShadowDistance = 0f,
                    ShadowResolution = ShadowResolution.Low, ShadowCascades = 1,
                    TextureMipmapLimit = 2, RenderScale = 0.6f,
                    AiTickHz = 3, MaxAgentsPerFrame = 6,
                    AsyncUploadTimeSliceMs = 1, AsyncUploadBufferSizeMb = 4,
                    StreamingRadiusChunks = 2, StreamingBudgetMs = 1f, MaxConcurrentChunkLoads = 1
                }
            };
        }
    }
}
