using System;
using UnityEngine;

namespace MetaLoop.Contracts.Performance
{
    /// <summary>
    /// Mirrors android.os.PowerManager THERMAL_STATUS_* (API 29+) exactly, so the raw JNI int can
    /// be cast without a translation table. Non-Android providers map their own signals onto it.
    /// </summary>
    public enum ThermalSeverity : byte
    {
        None = 0,
        Light = 1,
        Moderate = 2,
        Severe = 3,      // OS has begun throttling; user-visible frame loss starts here
        Critical = 4,
        Emergency = 5,
        Shutdown = 6
    }

    public readonly struct ThermalSample
    {
        /// <summary>OS-reported severity.</summary>
        public readonly ThermalSeverity Severity;

        /// <summary>
        /// PowerManager.getThermalHeadroom forecast (API 30+): &lt;1 is headroom remaining,
        /// &ge;1 means throttling is expected. <see cref="float.NaN"/> when unavailable —
        /// always test with <see cref="HasHeadroom"/> before using it.
        /// </summary>
        public readonly float Headroom;

        /// <summary>True when the sample came from a real OS signal rather than a heuristic.</summary>
        public readonly bool IsAuthoritative;

        public ThermalSample(ThermalSeverity severity, float headroom, bool isAuthoritative)
        {
            Severity = severity;
            Headroom = headroom;
            IsAuthoritative = isAuthoritative;
        }

        public bool HasHeadroom => !float.IsNaN(Headroom);

        public static ThermalSample Unknown => new ThermalSample(ThermalSeverity.None, float.NaN, false);
    }

    /// <summary>
    /// Source of thermal truth. Implementations poll on the main thread at a low, fixed cadence —
    /// JNI round-trips are ~microseconds but they are not free, and thermal state does not change
    /// meaningfully faster than ~1 Hz.
    /// </summary>
    public interface IThermalProvider : IDisposable
    {
        string Name { get; }

        /// <summary>False when this backend cannot run here (wrong platform, too old an API level).</summary>
        bool IsAvailable { get; }

        ThermalSample Current { get; }

        /// <summary>Called by the director every frame; the provider decides when to actually sample.</summary>
        void Poll(float unscaledDeltaTime);
    }

    public enum PerformanceTier : byte
    {
        Ultra = 0,
        High = 1,
        Balanced = 2,
        Efficient = 3,
        Survival = 4   // thermal emergency floor — must stay playable, not pretty
    }

    /// <summary>
    /// The complete set of knobs the director controls. Every subsystem reads this struct and
    /// nothing else, which is what makes the governor testable without a device: feed it samples,
    /// assert on emitted profiles.
    /// </summary>
    [Serializable]
    public struct PerformanceProfile
    {
        public PerformanceTier Tier;

        [Header("Frame")]
        public int TargetFrameRate;

        [Header("Geometry")]
        public float LodBias;
        public int MaximumLodLevel;

        [Header("Shadows")]
        public bool ShadowsEnabled;
        public float ShadowDistance;
        public UnityEngine.ShadowResolution ShadowResolution;
        public int ShadowCascades;

        [Header("Textures")]
        [Tooltip("Mip levels to drop globally. 0 = full res.")]
        public int TextureMipmapLimit;

        [Header("Resolution")]
        [Range(0.5f, 1f)] public float RenderScale;

        [Header("AI")]
        [Tooltip("Target logic updates per second per agent. The scheduler buckets agents to hit it.")]
        public int AiTickHz;
        public int MaxAgentsPerFrame;

        [Header("Texture upload")]
        [Tooltip("Main-thread milliseconds per frame the engine may spend uploading texture and " +
                 "mesh data. Unity clamps to 1..33.")]
        public int AsyncUploadTimeSliceMs;

        [Tooltip("Async upload ring buffer, MB. Too small and large textures upload in many slow " +
                 "chunks; too large and it is memory permanently unavailable to content. " +
                 "Unity clamps to 2..512.")]
        public int AsyncUploadBufferSizeMb;

        [Header("Streaming")]
        public int StreamingRadiusChunks;
        [Tooltip("Main-thread milliseconds the streamer may spend per frame building chunk content.")]
        public float StreamingBudgetMs;
        public int MaxConcurrentChunkLoads;

        /// <summary>Conservative defaults — safe on any device if a profile table is missing.</summary>
        public static PerformanceProfile Fallback => new PerformanceProfile
        {
            Tier = PerformanceTier.Efficient,
            TargetFrameRate = 30,
            LodBias = 0.7f,
            MaximumLodLevel = 1,
            ShadowsEnabled = true,
            ShadowDistance = 35f,
            ShadowResolution = UnityEngine.ShadowResolution.Low,
            ShadowCascades = 1,
            TextureMipmapLimit = 1,
            RenderScale = 0.8f,
            AiTickHz = 5,
            MaxAgentsPerFrame = 12,
            AsyncUploadTimeSliceMs = 2,
            AsyncUploadBufferSizeMb = 8,
            StreamingRadiusChunks = 2,
            StreamingBudgetMs = 1.5f,
            MaxConcurrentChunkLoads = 1
        };
    }

    /// <summary>
    /// Implemented by anything that reacts to a profile change. Registered subsystems are applied
    /// in deterministic order by the director; loose consumers can instead subscribe to
    /// <see cref="PerformanceProfileChangedEvent"/>.
    /// </summary>
    public interface IPerformanceScalable
    {
        /// <summary>Must be idempotent — it is called on registration and on every tier change.</summary>
        void ApplyProfile(in PerformanceProfile profile);
    }

    /// <summary>
    /// Render-scale seam. A URP project implements this over
    /// <c>UniversalRenderPipelineAsset.renderScale</c>; the core package does not reference URP,
    /// so the render pipeline stays a project choice rather than a package dependency.
    /// </summary>
    public interface IRenderScaleSink
    {
        void SetRenderScale(float scale01);
    }

    public interface IPerformanceDirector
    {
        PerformanceTier CurrentTier { get; }

        /// <summary>Returned by reference — the profile is large enough that copies matter at call rate.</summary>
        ref readonly PerformanceProfile CurrentProfile { get; }

        /// <summary>0 = cold and comfortable, 1 = fully thermally constrained.</summary>
        float ThermalPressure01 { get; }

        /// <summary>Exponentially smoothed unscaled frame time, milliseconds.</summary>
        float SmoothedFrameMs { get; }

        ThermalSample LastThermalSample { get; }

        void Register(IPerformanceScalable scalable);
        void Unregister(IPerformanceScalable scalable);

        /// <summary>Debug/QA pin. The governor stops adjusting until <see cref="ClearTierOverride"/>.</summary>
        void OverrideTier(PerformanceTier tier);
        void ClearTierOverride();
    }

    // ---- Events -----------------------------------------------------------------------------

    public readonly struct PerformanceProfileChangedEvent
    {
        public readonly PerformanceTier Previous;
        public readonly PerformanceProfile Profile;
        public readonly float ThermalPressure01;

        public PerformanceProfileChangedEvent(PerformanceTier previous, in PerformanceProfile profile, float pressure)
        {
            Previous = previous;
            Profile = profile;
            ThermalPressure01 = pressure;
        }
    }

    public readonly struct ThermalStateChangedEvent
    {
        public readonly ThermalSeverity Previous;
        public readonly ThermalSample Sample;

        public ThermalStateChangedEvent(ThermalSeverity previous, in ThermalSample sample)
        {
            Previous = previous;
            Sample = sample;
        }
    }
}
