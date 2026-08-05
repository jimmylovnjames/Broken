using System;
using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Authoritative Android thermal source, read straight from <c>android.os.PowerManager</c> over
    /// JNI. No third-party package required.
    ///
    /// APIs used (all documented platform APIs — nothing invented):
    ///   * <c>PowerManager.getCurrentThermalStatus()</c>  — API 29 (Android 10). Returns
    ///     THERMAL_STATUS_NONE..SHUTDOWN, whose values <see cref="ThermalSeverity"/> mirrors 1:1.
    ///   * <c>PowerManager.getThermalHeadroom(int forecastSeconds)</c> — API 30 (Android 11).
    ///     Returns a normalized forecast where &ge;1.0 means throttling is expected. This is the
    ///     signal that lets the governor scale down BEFORE frames are lost, which is the whole
    ///     difference between a smooth session and a visible stutter every few minutes.
    ///
    /// Cadence: Android explicitly documents that getThermalHeadroom must not be polled faster than
    /// once per second (it returns a cached/invalid value otherwise), and thermal status does not
    /// move faster than that either. Default 1 Hz.
    ///
    /// Below API 29 (or on any non-Android platform) <see cref="IsAvailable"/> is false and the
    /// director falls back to <see cref="FrameTimeThermalProvider"/>.
    /// </summary>
    public sealed class AndroidPowerThermalProvider : IThermalProvider
    {
        private const int ThermalStatusApiLevel = 29;
        private const int ThermalHeadroomApiLevel = 30;
        private const int HeadroomForecastSeconds = 10;

        private readonly float _pollIntervalSeconds;

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject _powerManager;
        private int _sdkInt;
        private bool _supportsHeadroom;
#endif

        private ThermalSample _current = ThermalSample.Unknown;
        private float _timeSinceSample;
        private bool _available;
        private bool _disposed;

        public AndroidPowerThermalProvider(float pollIntervalSeconds = 1f)
        {
            _pollIntervalSeconds = Mathf.Max(1f, pollIntervalSeconds);
            _available = TryInitialize();

            // Sample once up front so the governor starts from real data rather than "None".
            if (_available) SampleNow();
        }

        public string Name => "Android PowerManager";

        public bool IsAvailable => _available && !_disposed;

        public ThermalSample Current => _current;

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
                using (var version = new AndroidJavaClass("android.os.Build$VERSION"))
                {
                    _sdkInt = version.GetStatic<int>("SDK_INT");
                }

                if (_sdkInt < ThermalStatusApiLevel)
                {
                    Debug.Log($"[MetaLoop] Thermal API unavailable (SDK {_sdkInt} < {ThermalStatusApiLevel}); " +
                              "falling back to frame-time heuristics.");
                    return false;
                }

                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                {
                    if (activity == null) return false;

                    // Context.POWER_SERVICE == "power"
                    _powerManager = activity.Call<AndroidJavaObject>("getSystemService", "power");
                }

                if (_powerManager == null) return false;

                _supportsHeadroom = _sdkInt >= ThermalHeadroomApiLevel;
                return true;
            }
            catch (Exception ex)
            {
                // A JNI failure here must never take the game down — thermal governance is a
                // quality-of-service feature, not a correctness one.
                Debug.LogWarning("[MetaLoop] AndroidPowerThermalProvider initialization failed; " +
                                 "falling back to frame-time heuristics.");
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
                int status = _powerManager.Call<int>("getCurrentThermalStatus");
                var severity = (ThermalSeverity)Mathf.Clamp(status, 0, (int)ThermalSeverity.Shutdown);

                float headroom = float.NaN;
                if (_supportsHeadroom)
                {
                    // Documented to return NaN when the device cannot forecast; propagate that
                    // rather than substituting a number the governor would trust.
                    headroom = _powerManager.Call<float>("getThermalHeadroom", HeadroomForecastSeconds);
                }

                _current = new ThermalSample(severity, headroom, true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MetaLoop] Thermal sample failed; disabling the Android provider.");
                Debug.LogException(ex);
                _available = false;
                _current = ThermalSample.Unknown;
            }
#endif
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _available = false;

#if UNITY_ANDROID && !UNITY_EDITOR
            // AndroidJavaObject holds a global JNI reference; failing to dispose leaks it for the
            // process lifetime.
            _powerManager?.Dispose();
            _powerManager = null;
#endif
        }
    }
}
