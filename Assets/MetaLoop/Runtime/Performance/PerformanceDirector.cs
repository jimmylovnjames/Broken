using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Continuous thermal/performance governor.
    ///
    /// It fuses three signals into one 0..1 pressure value and moves a single tier index:
    ///
    ///   1. OS thermal severity        — authoritative, reactive (the device is already hot)
    ///   2. OS thermal headroom        — authoritative, PREDICTIVE (the device is about to be hot)
    ///   3. Smoothed frame time        — always available, catches non-thermal regressions
    ///
    /// The predictive term is the one that earns its keep. Reacting to <c>THERMAL_STATUS_SEVERE</c>
    /// means reacting after the SoC governor has already clamped clocks and the player has already
    /// seen the stutter; reacting to a headroom forecast means shedding load a few seconds earlier
    /// and often never entering throttling at all.
    ///
    /// Oscillation control, in order of importance:
    ///   * Asymmetric dwell — downgrade in ~2s, upgrade in ~20s.
    ///   * A hysteresis band between the up and down thresholds, so pressure hovering at 0.5
    ///     changes nothing.
    ///   * Regret backoff — an upgrade undone within the regret window doubles the next upgrade
    ///     dwell (capped at 4x). The governor converges on the tier the device can actually sustain
    ///     instead of hunting around it forever.
    ///
    /// The governor owns no rendering state. It publishes a profile; <see cref="IPerformanceScalable"/>
    /// implementations apply it. That is what makes it unit-testable with no device and no renderer:
    /// feed it a scripted <see cref="ThermalSample"/> sequence, assert the emitted tiers.
    /// </summary>
    public sealed class PerformanceDirector : IPerformanceDirector, IMetaLoopSystem, ITickable
    {
        private const float FrameSmoothingTau = 0.75f;   // seconds
        private const float MaxUpgradeBackoff = 4f;

        /// <summary>Regretted upgrades into a tier before that tier is locked out entirely.</summary>
        private const int StrikesBeforeBlock = 2;

        /// <summary>First block length. Doubles per additional strike, so lockout escalates.</summary>
        private const float BaseBlockSeconds = 60f;

        private const int TierCount = 5;

        private readonly PerformanceProfileTable _table;
        private readonly IThermalProvider[] _providers;
        private readonly IPerformanceScalable[] _builtInScalables;
        private readonly Func<float> _unscaledDeltaProvider;
        private readonly List<IPerformanceScalable> _scalables = new List<IPerformanceScalable>(16);

        private IEventBus _events;
        private IMemoryPressureSource _memoryPressure;   // optional

        private PerformanceProfile _profile;
        private PerformanceTier _tier;
        private PerformanceTier? _override;

        private ThermalSample _sample = ThermalSample.Unknown;
        private ThermalSeverity _lastSeverity = ThermalSeverity.None;

        private float _pressure;
        private float _smoothedFrameMs;
        private bool _framePrimed;

        private float _downgradeTimer;
        private float _upgradeTimer;
        private float _upgradeBackoff = 1f;
        private float _timeSinceLastUpgrade = float.MaxValue;

        // Per-tier lockout. Global backoff alone only slows the sawtooth (measured: a 22 s cycle
        // widening to 82 s, still 46 transitions in 30 minutes) because it never learns WHICH tier
        // the device cannot sustain — it just waits longer before making the same mistake again.
        private readonly int[] _tierStrikes = new int[TierCount];
        private readonly float[] _tierBlockedUntil = new float[TierCount];
        private float _sessionClock;
        private PerformanceTier _lastUpgradeTarget;
        private bool _hasRecentUpgrade;

        private bool _disposed;

        public int InitializationOrder => SystemOrder.Performance;

        /// <param name="table">Profile + tuning asset. Required.</param>
        /// <param name="providers">
        /// Ordered by preference. The first one reporting <see cref="IThermalProvider.IsAvailable"/>
        /// wins for severity; every provider is still polled so a heuristic can supply frame-time
        /// pressure alongside an authoritative severity.
        /// </param>
        /// <param name="startingTier">
        /// Where to begin before any thermal data exists. Start at the GPU tier's natural profile,
        /// NOT at Ultra — an optimistic first 30 seconds is what heats a device into throttling for
        /// the rest of the session.
        /// </param>
        /// <param name="builtInScalables">
        /// Scalables the composition root knows about up front (quality settings, render scale).
        /// Registered during Initialize, because installers must not resolve services.
        /// </param>
        /// <param name="unscaledDeltaProvider">
        /// Source of the governor's time base. Defaults to <c>Time.unscaledDeltaTime</c>.
        ///
        /// This is injectable for one reason: without it the governor cannot be tested. Its whole
        /// value is behaviour over minutes — dwell, hysteresis, regret backoff — and a test that
        /// has to burn real wall-clock minutes to exercise that is a test nobody runs. With a
        /// scripted clock, 30 simulated minutes take milliseconds.
        /// </param>
        public PerformanceDirector(PerformanceProfileTable table, IThermalProvider[] providers,
            PerformanceTier startingTier = PerformanceTier.Balanced,
            IPerformanceScalable[] builtInScalables = null,
            Func<float> unscaledDeltaProvider = null)
        {
            _table = table != null ? table : throw new ArgumentNullException(nameof(table));
            _providers = providers ?? Array.Empty<IThermalProvider>();
            _builtInScalables = builtInScalables;
            _unscaledDeltaProvider = unscaledDeltaProvider ?? DefaultUnscaledDelta;
            _tier = startingTier;
            _profile = _table.Get(startingTier);
        }

        private static float DefaultUnscaledDelta() => Time.unscaledDeltaTime;

        public PerformanceTier CurrentTier => _tier;

        public ref readonly PerformanceProfile CurrentProfile => ref _profile;

        public float ThermalPressure01 => _pressure;

        public float SmoothedFrameMs => _smoothedFrameMs;

        public ThermalSample LastThermalSample => _sample;

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            _events = services.Resolve<IEventBus>();

            // Optional. When a MemoryDirector is installed, memory pressure joins heat in the same
            // fusion below — so a memory-constrained device shrinks its streaming ring and drops
            // mip levels through the tier machinery that already exists and is already tested,
            // rather than through a second, parallel set of scaling rules.
            _memoryPressure = services.TryResolve<IMemoryPressureSource>();

            if (_builtInScalables != null)
            {
                for (int i = 0; i < _builtInScalables.Length; i++)
                {
                    if (_builtInScalables[i] != null) _scalables.Add(_builtInScalables[i]);
                }
            }

            ApplyTier(_tier, force: true);
        }

        public void Register(IPerformanceScalable scalable)
        {
            if (scalable == null) throw new ArgumentNullException(nameof(scalable));
            if (_scalables.Contains(scalable)) return;

            _scalables.Add(scalable);

            // Apply immediately: a subsystem that registers mid-session must not run a frame on
            // stale defaults.
            SafeApply(scalable);
        }

        public void Unregister(IPerformanceScalable scalable)
        {
            if (scalable == null) return;
            _scalables.Remove(scalable);
        }

        public void OverrideTier(PerformanceTier tier)
        {
            _override = tier;
            ApplyTier(tier, force: true);
        }

        public void ClearTierOverride()
        {
            if (_override == null) return;
            _override = null;
            ResetDwell();
        }

        /// <summary>
        /// The dispatcher's (scaled) delta is ignored in favour of the unscaled delta provider: a
        /// device does not cool down because the player opened the pause menu, and a governor
        /// driven by scaled time freezes its dwell timers exactly when the phone is at its hottest.
        /// </summary>
        public void Tick(float scaledDeltaTime)
        {
            if (_disposed) return;

            float deltaTime = _unscaledDeltaProvider();
            if (deltaTime <= 0f) return;

            _sessionClock += deltaTime;

            UpdateFrameTime(deltaTime);
            UpdateThermalSample(deltaTime);

            _pressure = ComputePressure();

            if (_override.HasValue) return;

            _timeSinceLastUpgrade += deltaTime;

            // Emergency path: an authoritative severe reading bypasses every timer. There is no
            // scenario where riding out a dwell timer at THERMAL_STATUS_SEVERE is the right call.
            if (_sample.IsAuthoritative && _sample.Severity >= _table.EmergencySeverity)
            {
                if (_tier != PerformanceTier.Survival)
                {
                    RegisterRegretIfRecentUpgrade();
                    ApplyTier(PerformanceTier.Survival, force: false);
                    ResetDwell();
                }
                return;
            }

            if (_pressure >= _table.DowngradeThreshold)
            {
                _upgradeTimer = 0f;
                _downgradeTimer += deltaTime;

                if (_downgradeTimer >= _table.DowngradeDwell)
                {
                    RegisterRegretIfRecentUpgrade();
                    StepTier(+1);
                    ResetDwell();
                }
            }
            else if (_pressure <= _table.UpgradeThreshold)
            {
                _downgradeTimer = 0f;
                _upgradeTimer += deltaTime;

                if (_upgradeTimer >= _table.UpgradeDwell * _upgradeBackoff)
                {
                    if (StepTier(-1))
                    {
                        _timeSinceLastUpgrade = 0f;
                    }
                    ResetDwell();
                }
            }
            else
            {
                // Inside the hysteresis band: bleed both timers rather than hard-zeroing them, so a
                // signal flickering across a threshold still accumulates in the right direction.
                _downgradeTimer = Mathf.Max(0f, _downgradeTimer - deltaTime * 0.5f);
                _upgradeTimer = Mathf.Max(0f, _upgradeTimer - deltaTime * 0.5f);
            }
        }

        private void UpdateFrameTime(float deltaTime)
        {
            float frameMs = deltaTime * 1000f;

            if (!_framePrimed)
            {
                _smoothedFrameMs = frameMs;
                _framePrimed = true;
                return;
            }

            float alpha = 1f - Mathf.Exp(-deltaTime / FrameSmoothingTau);
            _smoothedFrameMs += (frameMs - _smoothedFrameMs) * alpha;
        }

        private void UpdateThermalSample(float deltaTime)
        {
            ThermalSample best = ThermalSample.Unknown;
            bool haveAuthoritative = false;

            for (int i = 0; i < _providers.Length; i++)
            {
                IThermalProvider provider = _providers[i];
                if (provider == null || !provider.IsAvailable) continue;

                provider.Poll(deltaTime);
                ThermalSample sample = provider.Current;

                if (sample.IsAuthoritative)
                {
                    if (!haveAuthoritative)
                    {
                        best = sample;
                        haveAuthoritative = true;
                    }
                }
                else if (!haveAuthoritative && sample.Severity > best.Severity)
                {
                    best = sample;
                }
            }

            _sample = best;

            if (best.Severity != _lastSeverity)
            {
                ThermalSeverity previous = _lastSeverity;
                _lastSeverity = best.Severity;
                _events?.Publish(new ThermalStateChangedEvent(previous, in best));
            }
        }

        private float ComputePressure()
        {
            // Severity → pressure. Critical (4) saturates; Emergency/Shutdown are handled by the
            // emergency path above, so there is no value in extending the ramp past Critical.
            float severityPressure = Mathf.Clamp01((int)_sample.Severity / 4f);
            if (!_sample.IsAuthoritative) severityPressure *= 0.75f;   // discount the heuristic

            float headroomPressure = 0f;
            if (_sample.HasHeadroom)
            {
                // getThermalHeadroom: 1.0 means "throttling expected". Start weighting it well
                // before that so the response is preemptive rather than reactive.
                headroomPressure = Mathf.Clamp01(_sample.Headroom);
            }

            float targetMs = 1000f / Mathf.Max(15, _profile.TargetFrameRate);
            float framePressure = Mathf.Clamp01((_smoothedFrameMs - targetMs) / Mathf.Max(1f, targetMs));

            float memoryPressure = _memoryPressure?.MemoryPressure01 ?? 0f;

            // Max, not average: any one of these being bad is sufficient reason to shed load, and
            // averaging lets a good signal mask a bad one.
            float worst = Mathf.Max(severityPressure, Mathf.Max(headroomPressure, framePressure));
            return Mathf.Max(worst, Mathf.Clamp01(memoryPressure));
        }

        private bool StepTier(int delta)
        {
            int next = Mathf.Clamp((int)_tier + delta, (int)PerformanceTier.Ultra, (int)PerformanceTier.Survival);
            if (next == (int)_tier) return false;

            bool isUpgrade = delta < 0;

            // A tier the device has already proved it cannot sustain is not retried until its
            // lockout expires. This is what turns "oscillate more slowly" into "stop oscillating".
            if (isUpgrade && IsTierBlocked((PerformanceTier)next)) return false;

            ApplyTier((PerformanceTier)next, force: false);

            if (isUpgrade)
            {
                _lastUpgradeTarget = (PerformanceTier)next;
                _hasRecentUpgrade = true;
            }

            return true;
        }

        /// <summary>True while <paramref name="tier"/> is locked out by accumulated strikes.</summary>
        public bool IsTierBlocked(PerformanceTier tier)
        {
            int index = (int)tier;
            if (index < 0 || index >= TierCount) return false;
            return _sessionClock < _tierBlockedUntil[index];
        }

        /// <summary>Regretted-upgrade count for a tier. Diagnostics and tests.</summary>
        public int GetTierStrikes(PerformanceTier tier)
        {
            int index = (int)tier;
            return index < 0 || index >= TierCount ? 0 : _tierStrikes[index];
        }

        /// <summary>
        /// Forgets everything learned about this device. For QA and for a genuine context change —
        /// the player plugging in, or leaving a hot car.
        /// </summary>
        public void ResetAdaptation()
        {
            System.Array.Clear(_tierStrikes, 0, TierCount);
            System.Array.Clear(_tierBlockedUntil, 0, TierCount);
            _upgradeBackoff = 1f;
            _hasRecentUpgrade = false;
            _timeSinceLastUpgrade = float.MaxValue;
        }

        private void RegisterRegretIfRecentUpgrade()
        {
            if (!_hasRecentUpgrade || _timeSinceLastUpgrade > _table.UpgradeRegretWindow) return;

            _hasRecentUpgrade = false;
            _timeSinceLastUpgrade = float.MaxValue;
            _upgradeBackoff = Mathf.Min(MaxUpgradeBackoff, _upgradeBackoff * 2f);

            // Charge the strike to the tier we upgraded INTO, not the one we are dropping to.
            // That tier is the one this device cannot hold.
            int index = (int)_lastUpgradeTarget;
            if (index < 0 || index >= TierCount) return;

            _tierStrikes[index]++;
            if (_tierStrikes[index] < StrikesBeforeBlock) return;

            float block = BaseBlockSeconds * Mathf.Pow(2f, _tierStrikes[index] - StrikesBeforeBlock + 1);
            _tierBlockedUntil[index] = _sessionClock + block;

            Debug.Log($"[MetaLoop] Tier '{_lastUpgradeTarget}' regretted {_tierStrikes[index]}x; " +
                      $"locked out for {block:0}s. The governor is converging on what this device sustains.");
        }

        private void ApplyTier(PerformanceTier tier, bool force)
        {
            if (!force && tier == _tier) return;

            PerformanceTier previous = _tier;
            _tier = tier;
            _profile = _table.Get(tier);

            for (int i = 0; i < _scalables.Count; i++)
            {
                SafeApply(_scalables[i]);
            }

            _events?.Publish(new PerformanceProfileChangedEvent(previous, in _profile, _pressure));
        }

        private void SafeApply(IPerformanceScalable scalable)
        {
            try
            {
                scalable.ApplyProfile(in _profile);
            }
            catch (Exception ex)
            {
                // One misbehaving scalable must not leave the rest on a stale profile.
                Debug.LogError($"[MetaLoop] '{scalable.GetType().Name}' threw applying tier '{_tier}'.");
                Debug.LogException(ex);
            }
        }

        private void ResetDwell()
        {
            _downgradeTimer = 0f;
            _upgradeTimer = 0f;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            for (int i = 0; i < _providers.Length; i++)
            {
                _providers[i]?.Dispose();
            }

            _scalables.Clear();
            _events = null;
            _memoryPressure = null;
        }
    }
}
