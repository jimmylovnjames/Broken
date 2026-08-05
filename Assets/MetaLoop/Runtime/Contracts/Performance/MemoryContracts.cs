using System;

namespace MetaLoop.Contracts.Performance
{
    /// <summary>
    /// How hard a trim should hit. Each level costs more to recover from, so the director escalates
    /// rather than reaching for the biggest hammer first.
    /// </summary>
    public enum MemoryTrimLevel : byte
    {
        /// <summary>Drop surplus pooled instances. Invisible; refills cost one Instantiate each.</summary>
        Soft = 0,

        /// <summary>Drop every pooled instance. Visible as a brief hitch when content next spawns.</summary>
        Hard = 1,

        /// <summary>
        /// Everything, plus unloading unused assets and forcing a collection. Costs hundreds of
        /// milliseconds — a guaranteed hitch, taken only because the alternative is the OS killing
        /// the process.
        /// </summary>
        Critical = 2
    }

    public enum MemoryStage : byte
    {
        Normal = 0,
        Elevated = 1,
        High = 2,
        Critical = 3
    }

    /// <summary>
    /// A memory reading.
    ///
    /// <see cref="AvailableBytes"/> vs <see cref="LowMemoryThresholdBytes"/> is the signal that
    /// actually matters and the only one available in a release build on Android. Measuring our own
    /// footprint is both harder and less useful: the OS kills processes based on system-wide
    /// pressure, not on whether our number looks large.
    /// </summary>
    public readonly struct MemorySample
    {
        /// <summary>System-wide available memory. 0 when unknown.</summary>
        public readonly long AvailableBytes;

        /// <summary>Below this, the OS starts killing background processes. 0 when unknown.</summary>
        public readonly long LowMemoryThresholdBytes;

        /// <summary>Total physical memory. 0 when unknown.</summary>
        public readonly long TotalBytes;

        /// <summary>Our own native heap, for telemetry only. 0 when unknown.</summary>
        public readonly long NativeHeapBytes;

        /// <summary>The OS has told us it is under pressure right now.</summary>
        public readonly bool SystemReportsLowMemory;

        /// <summary>False when the numbers are guesses rather than OS-reported.</summary>
        public readonly bool IsAuthoritative;

        public MemorySample(long availableBytes, long lowMemoryThresholdBytes, long totalBytes,
            long nativeHeapBytes, bool systemReportsLowMemory, bool isAuthoritative)
        {
            AvailableBytes = availableBytes;
            LowMemoryThresholdBytes = lowMemoryThresholdBytes;
            TotalBytes = totalBytes;
            NativeHeapBytes = nativeHeapBytes;
            SystemReportsLowMemory = systemReportsLowMemory;
            IsAuthoritative = isAuthoritative;
        }

        public bool HasAvailability => AvailableBytes > 0 && LowMemoryThresholdBytes > 0;

        public static MemorySample Unknown => default;
    }

    /// <summary>
    /// Source of memory truth. Polled at ~1 Hz — the Android implementation crosses JNI, and
    /// available memory does not move meaningfully faster than that.
    /// </summary>
    public interface IMemoryProbe : IDisposable
    {
        string Name { get; }
        bool IsAvailable { get; }
        MemorySample Current { get; }
        void Poll(float unscaledDeltaTime);
    }

    /// <summary>
    /// Something holding reclaimable memory — a pool, a cache, an atlas.
    ///
    /// Implementations must be cheap to call when there is nothing to release, because the director
    /// re-trims on a timer while pressure persists.
    /// </summary>
    public interface IMemoryTrimmable
    {
        /// <summary>
        /// Lower trims first. Give the cheapest-to-refill caches the lowest numbers, so the director
        /// exhausts the free options before touching anything the player will notice.
        /// </summary>
        int TrimPriority { get; }

        /// <summary>Human-readable, for the trim log. Keep it short.</summary>
        string TrimLabel { get; }

        /// <summary>Returns how many items were released — used for the log, not for accounting.</summary>
        int Trim(MemoryTrimLevel level);
    }

    /// <summary>
    /// Lets the performance governor fold memory pressure into its existing tier machinery instead
    /// of growing a second, parallel set of scaling rules. Streaming radius and texture mip limit
    /// are already the two biggest levers on resident memory, and the governor already owns both.
    /// </summary>
    public interface IMemoryPressureSource
    {
        /// <summary>0 = comfortable, 1 = the OS is about to start killing processes.</summary>
        float MemoryPressure01 { get; }
    }

    public interface IMemoryDirector : IMemoryPressureSource
    {
        MemoryStage CurrentStage { get; }
        MemorySample LastSample { get; }

        /// <summary>Total trims performed this session. A number that climbs steadily is a leak.</summary>
        int TrimCount { get; }

        void Register(IMemoryTrimmable trimmable);
        void Unregister(IMemoryTrimmable trimmable);

        /// <summary>Trim now, outside the escalation ladder. For level transitions and QA.</summary>
        int TrimNow(MemoryTrimLevel level);
    }

    public readonly struct MemoryStageChangedEvent
    {
        public readonly MemoryStage Previous;
        public readonly MemoryStage Current;
        public readonly float Pressure01;
        public readonly MemorySample Sample;

        public MemoryStageChangedEvent(MemoryStage previous, MemoryStage current, float pressure01,
            in MemorySample sample)
        {
            Previous = previous;
            Current = current;
            Pressure01 = pressure01;
            Sample = sample;
        }
    }

    public readonly struct MemoryTrimmedEvent
    {
        public readonly MemoryTrimLevel Level;
        public readonly int ItemsReleased;
        public readonly float Pressure01;

        public MemoryTrimmedEvent(MemoryTrimLevel level, int itemsReleased, float pressure01)
        {
            Level = level;
            ItemsReleased = itemsReleased;
            Pressure01 = pressure01;
        }
    }
}
