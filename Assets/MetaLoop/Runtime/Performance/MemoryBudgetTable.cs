using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Tuning for <see cref="MemoryDirector"/>.
    ///
    /// In an asset rather than in code for the same reason as the thermal table: the numbers that
    /// work on a 4 GB Dimensity are not the numbers that work on a 12 GB flagship, and they get
    /// retuned per device class during certification.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Performance/Memory Budget Table", fileName = "MemoryBudgetTable")]
    public sealed class MemoryBudgetTable : ScriptableObject
    {
        [Header("Comfort band")]
        [Tooltip("Available memory is considered comfortable at this multiple of the OS low-memory " +
                 "threshold. Pressure ramps from 0 here to 1 at the threshold itself.")]
        [Range(1.5f, 12f)] [SerializeField] private float _comfortMultiplier = 4f;

        [Header("Stage thresholds (pressure 0..1)")]
        [Range(0f, 1f)] [SerializeField] private float _elevatedAt = 0.50f;
        [Range(0f, 1f)] [SerializeField] private float _highAt = 0.75f;
        [Range(0f, 1f)] [SerializeField] private float _criticalAt = 0.92f;

        [Header("Hysteresis")]
        [Tooltip("Pressure must fall this far below a stage's threshold before the director steps " +
                 "back down. Without it, a value hovering on a boundary re-trims forever.")]
        [Range(0f, 0.4f)] [SerializeField] private float _recoveryBand = 0.12f;

        [Tooltip("...and must stay there this long. Recovery is not urgent; getting it wrong is.")]
        [Min(1f)] [SerializeField] private float _recoveryDwellSeconds = 12f;

        [Header("Trim pacing")]
        [Tooltip("Minimum gap between trims at the same stage. Every trim destroys pooled instances " +
                 "that must be re-instantiated later, so trimming on a tight loop trades a memory " +
                 "problem for a frame-time one.")]
        [Min(1f)] [SerializeField] private float _retrimIntervalSeconds = 20f;

        [Header("Critical stage")]
        [Tooltip("Also call Resources.UnloadUnusedAssets and force a collection at Critical. Costs " +
                 "hundreds of milliseconds — a guaranteed hitch, justified only against an OOM kill.")]
        [SerializeField] private bool _unloadUnusedAtCritical = true;

        [Tooltip("Minimum gap between unloads. Two in quick succession is all cost and no benefit.")]
        [Min(10f)] [SerializeField] private float _unloadCooldownSeconds = 60f;

        public float ComfortMultiplier => _comfortMultiplier;
        public float RecoveryBand => _recoveryBand;
        public float RecoveryDwellSeconds => _recoveryDwellSeconds;
        public float RetrimIntervalSeconds => _retrimIntervalSeconds;
        public bool UnloadUnusedAtCritical => _unloadUnusedAtCritical;
        public float UnloadCooldownSeconds => _unloadCooldownSeconds;

        /// <summary>Entry pressure for a stage. Monotonic by construction, whatever the inspector says.</summary>
        public float ThresholdFor(MemoryStage stage)
        {
            switch (stage)
            {
                case MemoryStage.Elevated: return _elevatedAt;
                case MemoryStage.High: return Mathf.Max(_highAt, _elevatedAt + 0.01f);
                case MemoryStage.Critical: return Mathf.Max(_criticalAt, _highAt + 0.01f);
                default: return 0f;
            }
        }

        public static MemoryTrimLevel TrimLevelFor(MemoryStage stage)
        {
            switch (stage)
            {
                case MemoryStage.High: return MemoryTrimLevel.Hard;
                case MemoryStage.Critical: return MemoryTrimLevel.Critical;
                default: return MemoryTrimLevel.Soft;
            }
        }
    }
}
