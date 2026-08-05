using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Non-authoritative fallback for the editor, for pre-Android-10 devices, and for any platform
    /// without an OS thermal API.
    ///
    /// It infers thermal pressure from sustained frame-time regression: a device that has been
    /// missing its target for tens of seconds is, in practice, throttling. It is deliberately slow
    /// to react — a heuristic that reacts fast is a heuristic that fights the governor.
    ///
    /// <see cref="ThermalSample.IsAuthoritative"/> is always false so the governor can weight this
    /// signal lower and never trigger its emergency path from a heuristic alone.
    /// </summary>
    public sealed class FrameTimeThermalProvider : IThermalProvider
    {
        private const float SlowTau = 8f;          // seconds; long-window frame-time average
        private const float SampleIntervalSeconds = 1f;

        private readonly float _targetFrameMs;

        private float _slowFrameMs;
        private float _timeSinceSample;
        private bool _primed;
        private ThermalSample _current = ThermalSample.Unknown;

        public FrameTimeThermalProvider(int targetFrameRate = 60)
        {
            _targetFrameMs = 1000f / Mathf.Max(15, targetFrameRate);
        }

        public string Name => "Frame-time heuristic";

        public bool IsAvailable => true;   // always usable; just never authoritative

        public ThermalSample Current => _current;

        public void Poll(float unscaledDeltaTime)
        {
            if (unscaledDeltaTime <= 0f) return;

            float frameMs = unscaledDeltaTime * 1000f;

            if (!_primed)
            {
                _slowFrameMs = frameMs;
                _primed = true;
            }
            else
            {
                // Time-constant-based smoothing, so the window is a real number of seconds instead
                // of a frame count that changes meaning whenever the frame rate does.
                float alpha = 1f - Mathf.Exp(-unscaledDeltaTime / SlowTau);
                _slowFrameMs += (frameMs - _slowFrameMs) * alpha;
            }

            _timeSinceSample += unscaledDeltaTime;
            if (_timeSinceSample < SampleIntervalSeconds) return;
            _timeSinceSample = 0f;

            float overrun = (_slowFrameMs - _targetFrameMs) / _targetFrameMs;

            ThermalSeverity severity;
            if (overrun < 0.10f) severity = ThermalSeverity.None;
            else if (overrun < 0.25f) severity = ThermalSeverity.Light;
            else if (overrun < 0.50f) severity = ThermalSeverity.Moderate;
            else severity = ThermalSeverity.Severe;

            _current = new ThermalSample(severity, Mathf.Clamp01(0.5f + overrun), false);
        }

        public void Dispose() { }
    }
}
