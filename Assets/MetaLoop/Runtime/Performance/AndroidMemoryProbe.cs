using System;
using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Authoritative Android memory source, over JNI. Works in release builds — which is the whole
    /// reason it exists.
    ///
    /// The obvious approach, <c>Profiler.GetTotalAllocatedMemoryLong()</c>, is compiled out of
    /// release players: it requires ENABLE_PROFILER and returns 0 in the build that ships. A memory
    /// governor that only works in development builds governs nothing.
    ///
    /// APIs used, all documented platform APIs:
    ///   * <c>ActivityManager.getMemoryInfo(MemoryInfo)</c> — availMem, totalMem, threshold,
    ///     lowMemory. <c>threshold</c> is the level at which the OS begins killing background
    ///     processes, so availability measured against it is a direct read on how close we are to
    ///     being killed.
    ///   * <c>Debug.getNativeHeapAllocatedSize()</c> — our own native heap, for telemetry.
    ///
    /// Deliberately measures system availability rather than our own footprint. The OS kills
    /// processes on system-wide pressure; our absolute number could look modest and still be the
    /// straw that breaks it.
    /// </summary>
    public sealed class AndroidMemoryProbe : IMemoryProbe
    {
        private readonly float _pollIntervalSeconds;

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject _activityManager;
        private AndroidJavaObject _memoryInfo;
        private AndroidJavaClass _debugClass;
#endif

        private MemorySample _current = MemorySample.Unknown;
        private float _timeSinceSample;
        private bool _available;
        private bool _disposed;

        public AndroidMemoryProbe(float pollIntervalSeconds = 1f)
        {
            _pollIntervalSeconds = Mathf.Max(0.5f, pollIntervalSeconds);
            _available = TryInitialize();
            if (_available) SampleNow();
        }

        public string Name => "Android ActivityManager";

        public bool IsAvailable => _available && !_disposed;

        public MemorySample Current => _current;

        public void Poll(float unscaledDeltaTime)
        {
            if (!IsAvailable) return;

            _timeSinceSample += unscaledDeltaTime;
            if (_timeSinceSample < _pollIntervalSeconds) return;

            _timeSinceSample = 0f;
            SampleNow();
        }

        private bool TryInitialize()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                {
                    if (activity == null) return false;

                    // Context.ACTIVITY_SERVICE == "activity"
                    _activityManager = activity.Call<AndroidJavaObject>("getSystemService", "activity");
                }

                if (_activityManager == null) return false;

                // Allocated once and reused: getMemoryInfo fills the object in place, so allocating
                // one per sample would put a Java object into gen0 every second for no reason.
                _memoryInfo = new AndroidJavaObject("android.app.ActivityManager$MemoryInfo");
                _debugClass = new AndroidJavaClass("android.os.Debug");

                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MetaLoop] AndroidMemoryProbe initialization failed; " +
                                 "falling back to the profiler probe.");
                Debug.LogException(ex);
                return false;
            }
#else
            return false;
#endif
        }

        private void SampleNow()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                _activityManager.Call("getMemoryInfo", _memoryInfo);

                long available = _memoryInfo.Get<long>("availMem");
                long threshold = _memoryInfo.Get<long>("threshold");
                long total = _memoryInfo.Get<long>("totalMem");
                bool low = _memoryInfo.Get<bool>("lowMemory");

                long nativeHeap = 0;
                try
                {
                    nativeHeap = _debugClass.CallStatic<long>("getNativeHeapAllocatedSize");
                }
                catch (Exception)
                {
                    // Telemetry only — never let it take the sample down.
                }

                _current = new MemorySample(available, threshold, total, nativeHeap, low, true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MetaLoop] Memory sample failed; disabling the Android probe.");
                Debug.LogException(ex);
                _available = false;
                _current = MemorySample.Unknown;
            }
#endif
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _available = false;

#if UNITY_ANDROID && !UNITY_EDITOR
            // Each AndroidJavaObject holds a global JNI reference until disposed.
            _memoryInfo?.Dispose();
            _memoryInfo = null;
            _activityManager?.Dispose();
            _activityManager = null;
            _debugClass?.Dispose();
            _debugClass = null;
#endif
        }
    }

    /// <summary>
    /// Editor and non-Android fallback, built on Unity's profiler counters.
    ///
    /// Non-authoritative, and honest about why: <c>GetTotalAllocatedMemoryLong</c> is zero in a
    /// release player, and there is no system-availability figure to compare against, so it
    /// synthesizes availability from a configured ceiling instead. Useful for catching a runaway
    /// allocation in the editor; not a substitute for the Android probe on device.
    /// </summary>
    public sealed class ProfilerMemoryProbe : IMemoryProbe
    {
        private const float SampleIntervalSeconds = 1f;

        private readonly long _assumedCeilingBytes;
        private float _timeSinceSample;
        private MemorySample _current = MemorySample.Unknown;

        /// <param name="assumedCeilingMb">
        /// Stand-in for a device memory ceiling. Defaults to half of system RAM, which is roughly
        /// what a foreground app can hold before Android starts objecting.
        /// </param>
        public ProfilerMemoryProbe(int assumedCeilingMb = 0)
        {
            int ceiling = assumedCeilingMb > 0 ? assumedCeilingMb : Mathf.Max(512, SystemInfo.systemMemorySize / 2);
            _assumedCeilingBytes = (long)ceiling * 1024L * 1024L;
        }

        public string Name => "Profiler counters (non-authoritative)";

        public bool IsAvailable => true;

        public MemorySample Current => _current;

        public void Poll(float unscaledDeltaTime)
        {
            _timeSinceSample += unscaledDeltaTime;
            if (_timeSinceSample < SampleIntervalSeconds) return;
            _timeSinceSample = 0f;

            long used;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            used = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
#else
            // Zero in a release player. Fall back to the managed heap, which is at least real —
            // and is exactly why this probe is marked non-authoritative.
            used = 0;
#endif
            if (used <= 0) used = GC.GetTotalMemory(false);

            long available = Math.Max(0, _assumedCeilingBytes - used);
            long threshold = _assumedCeilingBytes / 8;

            _current = new MemorySample(available, threshold, _assumedCeilingBytes, used, false, false);
        }

        public void Dispose() { }
    }
}
