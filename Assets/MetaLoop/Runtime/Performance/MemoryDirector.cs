using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Proactive memory governor: watches how close the OS is to killing the process, and sheds
    /// reclaimable memory in escalating stages before it does.
    ///
    /// The failure it exists to prevent is not a slowdown. Android reclaims memory by killing
    /// processes; to the player the game "crashed", it will not reproduce on the reviewer's
    /// flagship, and there is no stack trace. By the time <c>Application.lowMemory</c> fires you are
    /// already in the blast radius — so that callback is treated as the emergency floor here, not as
    /// the primary signal.
    ///
    /// Two deliberate design choices:
    ///
    /// 1. **It measures system availability, not our own footprint.** The OS decides on system-wide
    ///    pressure. Our absolute number can look modest and still be the straw that breaks it. It
    ///    also happens to be the only figure available in a release build.
    ///
    /// 2. **It does not invent a second scaling system.** Streaming radius and texture mip limit are
    ///    the two biggest levers on resident memory, and the PerformanceDirector already owns both.
    ///    So this exposes <see cref="IMemoryPressureSource"/>, the performance governor folds that
    ///    into the same pressure fusion it already runs for heat, and memory pressure shrinks the
    ///    streaming ring through machinery that is already tested. What lives here is only the part
    ///    the tier system cannot express: trimming pools.
    ///
    /// Escalation is paced. Every trim destroys pooled instances that must be re-instantiated later,
    /// so trimming on a tight loop trades a memory problem for a frame-time one.
    /// </summary>
    public sealed class MemoryDirector : IMemoryDirector, IMetaLoopSystem, ITickable
    {
        private readonly MemoryBudgetTable _table;
        private readonly IMemoryProbe[] _probes;
        private readonly List<IMemoryTrimmable> _trimmables = new List<IMemoryTrimmable>(8);
        private readonly Func<float> _unscaledDeltaProvider;

        private IEventBus _events;

        private MemorySample _sample = MemorySample.Unknown;
        private MemoryStage _stage = MemoryStage.Normal;
        private float _pressure;

        private float _sessionClock;
        private float _lastTrimTime = float.NegativeInfinity;
        private float _lastUnloadTime = float.NegativeInfinity;
        private float _recoveryTimer;
        private bool _lowMemoryCallbackPending;
        private bool _disposed;

        public int InitializationOrder => SystemOrder.Performance - 1;   // before the tier governor

        /// <param name="probes">Ordered by preference; the first authoritative one wins.</param>
        /// <param name="unscaledDeltaProvider">
        /// Injectable for the same reason as the thermal governor: staged escalation over minutes is
        /// untestable on a real clock.
        /// </param>
        public MemoryDirector(MemoryBudgetTable table, IMemoryProbe[] probes,
            Func<float> unscaledDeltaProvider = null)
        {
            _table = table != null ? table : throw new ArgumentNullException(nameof(table));
            _probes = probes ?? Array.Empty<IMemoryProbe>();
            _unscaledDeltaProvider = unscaledDeltaProvider ?? DefaultUnscaledDelta;
        }

        private static float DefaultUnscaledDelta() => Time.unscaledDeltaTime;

        public MemoryStage CurrentStage => _stage;
        public MemorySample LastSample => _sample;
        public float MemoryPressure01 => _pressure;
        public int TrimCount { get; private set; }

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            _events = services.Resolve<IEventBus>();

            Application.lowMemory += OnSystemLowMemory;
        }

        public void Register(IMemoryTrimmable trimmable)
        {
            if (trimmable == null) throw new ArgumentNullException(nameof(trimmable));
            if (_trimmables.Contains(trimmable)) return;

            _trimmables.Add(trimmable);

            // Insertion sort by priority: the list is tiny and stays sorted, so TrimNow never has to.
            for (int i = _trimmables.Count - 1; i > 0; i--)
            {
                if (_trimmables[i - 1].TrimPriority <= _trimmables[i].TrimPriority) break;

                IMemoryTrimmable swap = _trimmables[i - 1];
                _trimmables[i - 1] = _trimmables[i];
                _trimmables[i] = swap;
            }
        }

        public void Unregister(IMemoryTrimmable trimmable)
        {
            if (trimmable == null) return;
            _trimmables.Remove(trimmable);
        }

        public void Tick(float scaledDeltaTime)
        {
            if (_disposed) return;

            float deltaTime = _unscaledDeltaProvider();
            if (deltaTime <= 0f) return;

            _sessionClock += deltaTime;

            UpdateSample(deltaTime);
            _pressure = ComputePressure();

            // Application.lowMemory arrives on the main thread but outside our tick; handling it here
            // keeps all stage transitions on one code path.
            if (_lowMemoryCallbackPending)
            {
                _lowMemoryCallbackPending = false;
                Debug.LogWarning("[MetaLoop] Application.lowMemory — escalating to Critical.");
                EnterStage(MemoryStage.Critical, force: true);
                return;
            }

            MemoryStage target = StageForPressure(_pressure);

            if (target > _stage)
            {
                // Escalate immediately. Memory pressure does not reward patience.
                _recoveryTimer = 0f;
                EnterStage(target, force: false);
                return;
            }

            if (target < _stage)
            {
                // De-escalate only once pressure has cleared the recovery band for the dwell.
                float exitAt = _table.ThresholdFor(_stage) - _table.RecoveryBand;
                if (_pressure <= exitAt)
                {
                    _recoveryTimer += deltaTime;
                    if (_recoveryTimer >= _table.RecoveryDwellSeconds)
                    {
                        _recoveryTimer = 0f;
                        MemoryStage previous = _stage;
                        _stage = target;
                        PublishStageChange(previous);
                    }
                }
                else
                {
                    _recoveryTimer = 0f;
                }

                return;
            }

            // Holding station under pressure: re-trim, but only on the pacing interval.
            if (_stage != MemoryStage.Normal &&
                _sessionClock - _lastTrimTime >= _table.RetrimIntervalSeconds)
            {
                TrimNow(MemoryBudgetTable.TrimLevelFor(_stage));
            }
        }

        private void UpdateSample(float deltaTime)
        {
            MemorySample best = MemorySample.Unknown;
            bool haveAuthoritative = false;

            for (int i = 0; i < _probes.Length; i++)
            {
                IMemoryProbe probe = _probes[i];
                if (probe == null || !probe.IsAvailable) continue;

                probe.Poll(deltaTime);
                MemorySample sample = probe.Current;

                if (sample.IsAuthoritative)
                {
                    if (!haveAuthoritative)
                    {
                        best = sample;
                        haveAuthoritative = true;
                    }
                }
                else if (!haveAuthoritative && sample.HasAvailability)
                {
                    best = sample;
                }
            }

            _sample = best;
        }

        private float ComputePressure()
        {
            if (_sample.SystemReportsLowMemory) return 1f;
            if (!_sample.HasAvailability) return 0f;

            float threshold = _sample.LowMemoryThresholdBytes;
            float comfortable = threshold * _table.ComfortMultiplier;
            if (comfortable <= threshold) return 0f;

            float available = _sample.AvailableBytes;
            float pressure = Mathf.Clamp01((comfortable - available) / (comfortable - threshold));

            // A non-authoritative probe is a guess. Let it raise a warning; never let it drive the
            // Critical path, which costs a guaranteed hitch.
            if (!_sample.IsAuthoritative) pressure *= 0.75f;

            return pressure;
        }

        private MemoryStage StageForPressure(float pressure)
        {
            if (pressure >= _table.ThresholdFor(MemoryStage.Critical)) return MemoryStage.Critical;
            if (pressure >= _table.ThresholdFor(MemoryStage.High)) return MemoryStage.High;
            if (pressure >= _table.ThresholdFor(MemoryStage.Elevated)) return MemoryStage.Elevated;
            return MemoryStage.Normal;
        }

        private void EnterStage(MemoryStage stage, bool force)
        {
            if (!force && stage == _stage) return;

            MemoryStage previous = _stage;
            _stage = stage;

            PublishStageChange(previous);
            TrimNow(MemoryBudgetTable.TrimLevelFor(stage));
        }

        private void PublishStageChange(MemoryStage previous)
        {
            if (previous == _stage) return;

            Debug.Log($"[MetaLoop] Memory stage {previous} -> {_stage} " +
                      $"(pressure {_pressure:0.00}, available {_sample.AvailableBytes / (1024 * 1024)}MB)");

            _events?.Publish(new MemoryStageChangedEvent(previous, _stage, _pressure, in _sample));
        }

        public int TrimNow(MemoryTrimLevel level)
        {
            if (_disposed) return 0;

            _lastTrimTime = _sessionClock;
            TrimCount++;

            int released = 0;
            for (int i = 0; i < _trimmables.Count; i++)
            {
                IMemoryTrimmable trimmable = _trimmables[i];
                try
                {
                    released += trimmable.Trim(level);
                }
                catch (Exception ex)
                {
                    // One broken cache must not stop the others from releasing.
                    Debug.LogError($"[MetaLoop] Trimmable '{trimmable.TrimLabel}' threw during a " +
                                   $"{level} trim.");
                    Debug.LogException(ex);
                }
            }

            if (level == MemoryTrimLevel.Critical) RunCriticalReclaim();

            Debug.Log($"[MetaLoop] {level} trim released {released} item(s) across " +
                      $"{_trimmables.Count} pool(s).");

            _events?.Publish(new MemoryTrimmedEvent(level, released, _pressure));
            return released;
        }

        private void RunCriticalReclaim()
        {
            if (!_table.UnloadUnusedAtCritical) return;
            if (_sessionClock - _lastUnloadTime < _table.UnloadCooldownSeconds) return;

            _lastUnloadTime = _sessionClock;

            // Both of these are expensive and synchronous-feeling. They belong only here, where the
            // alternative is the process being killed.
            Resources.UnloadUnusedAssets();
            GC.Collect();

            Debug.LogWarning("[MetaLoop] Critical reclaim: unloaded unused assets and forced a " +
                             "collection. Expect a frame spike.");
        }

        private void OnSystemLowMemory() => _lowMemoryCallbackPending = true;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Application.lowMemory -= OnSystemLowMemory;

            for (int i = 0; i < _probes.Length; i++)
            {
                _probes[i]?.Dispose();
            }

            _trimmables.Clear();
            _events = null;
        }
    }
}
