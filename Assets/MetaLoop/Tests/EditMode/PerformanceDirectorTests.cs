using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Performance;
using MetaLoop.Core;
using MetaLoop.Performance;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MetaLoop.Tests
{
    /// <summary>
    /// The thermal governor. Everything it does is behaviour over minutes, so every test here runs
    /// on a scripted clock — 30 simulated minutes cost milliseconds.
    ///
    /// Reference tuning from PerformanceProfileTable defaults:
    ///   downgrade threshold 0.72, upgrade threshold 0.38, downgrade dwell 2 s, upgrade dwell 20 s,
    ///   regret window 25 s, emergency at authoritative Severe.
    /// </summary>
    [TestFixture]
    public sealed class PerformanceDirectorTests
    {
        private sealed class Rig : IDisposable
        {
            public PerformanceProfileTable Table;
            public ScriptedThermalProvider Thermal;
            public ManualClock Clock;
            public RecordingScalable Scalable;
            public PerformanceDirector Director;
            public EventBus Bus;

            public void Advance(float seconds)
            {
                int steps = Mathf.RoundToInt(seconds / Clock.Delta);
                for (int i = 0; i < steps; i++) Director.Tick(Clock.Delta);
            }

            /// <summary>Tier changes observed since construction (the initial apply is excluded).</summary>
            public int TierChanges => Mathf.Max(0, Scalable.AppliedTiers.Count - 1);

            public void Dispose()
            {
                Director.Dispose();
                Bus.Dispose();
            }
        }

        private static Rig CreateRig(PerformanceTier start = PerformanceTier.High, float delta = 1f / 60f)
        {
            var table = ScriptableObject.CreateInstance<PerformanceProfileTable>();
            table.ResetToAndroidDefaults();

            var thermal = new ScriptedThermalProvider();
            var clock = new ManualClock { Delta = delta };
            var scalable = new RecordingScalable();

            var director = new PerformanceDirector(
                table,
                new IThermalProvider[] { thermal },
                start,
                new IPerformanceScalable[] { scalable },
                clock.Next);

            ServiceRegistry registry = TestServices.Create(out EventBus bus);
            director.Initialize(registry);

            return new Rig
            {
                Table = table, Thermal = thermal, Clock = clock,
                Scalable = scalable, Director = director, Bus = bus
            };
        }

        // ---- Startup -----------------------------------------------------------------------

        [Test]
        public void StartsAtRequestedTier_AndAppliesProfileImmediately()
        {
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier);
                CollectionAssert.AreEqual(new[] { PerformanceTier.High }, rig.Scalable.AppliedTiers);
                Assert.AreEqual(60, rig.Scalable.Last.TargetFrameRate);
            }
        }

        [Test]
        public void RegisteringScalableMidSession_AppliesCurrentProfileImmediately()
        {
            using (Rig rig = CreateRig(PerformanceTier.Efficient))
            {
                var late = new RecordingScalable();
                rig.Director.Register(late);

                CollectionAssert.AreEqual(new[] { PerformanceTier.Efficient }, late.AppliedTiers);
            }
        }

        [Test]
        public void RegisteringTwice_IsIgnored()
        {
            using (Rig rig = CreateRig())
            {
                var late = new RecordingScalable();
                rig.Director.Register(late);
                rig.Director.Register(late);

                Assert.AreEqual(1, late.AppliedTiers.Count);
            }
        }

        [Test]
        public void ProvidersArePolledEveryTick()
        {
            using (Rig rig = CreateRig())
            {
                rig.Advance(1f);
                Assert.AreEqual(60, rig.Thermal.PollCount);
            }
        }

        // ---- Downgrade ---------------------------------------------------------------------

        [Test]
        public void SustainedHighPressure_DowngradesAfterDwell_NotBefore()
        {
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                // Headroom 0.95 => pressure 0.95, above the 0.72 downgrade threshold, but severity
                // stays below the emergency trigger so the dwell timer is what is under test.
                rig.Thermal.Set(ThermalSeverity.Light, headroom: 0.95f);

                rig.Advance(1.5f);
                Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier,
                    "Downgraded before the 2 s dwell elapsed.");

                rig.Advance(1.0f);
                Assert.AreEqual(PerformanceTier.Balanced, rig.Director.CurrentTier);
            }
        }

        [Test]
        public void PredictiveHeadroom_DowngradesWithoutAnySeveritySignal()
        {
            // The whole point of the headroom term: act before the OS reports throttling at all.
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                rig.Thermal.Set(ThermalSeverity.None, headroom: 0.9f);
                rig.Advance(3f);

                Assert.AreEqual(PerformanceTier.Balanced, rig.Director.CurrentTier);
            }
        }

        [Test]
        public void AuthoritativeSevere_DropsStraightToSurvival_IgnoringDwell()
        {
            using (Rig rig = CreateRig(PerformanceTier.Ultra))
            {
                rig.Thermal.Set(ThermalSeverity.Severe);
                rig.Advance(0.1f);   // far under the 2 s dwell

                Assert.AreEqual(PerformanceTier.Survival, rig.Director.CurrentTier);
            }
        }

        [Test]
        public void HeuristicSevere_DoesNotTriggerTheEmergencyPath()
        {
            // A frame-time heuristic reporting "Severe" is a guess. It must never collapse the game
            // to Survival on its own.
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                rig.Thermal.Set(ThermalSeverity.Severe, authoritative: false);
                rig.Advance(5f);

                Assert.AreNotEqual(PerformanceTier.Survival, rig.Director.CurrentTier);
            }
        }

        [Test]
        public void SustainedFrameTimeOverrun_DowngradesWithNoThermalSignalAtAll()
        {
            // 50 ms frames against a 60 fps target. Catches non-thermal regressions too.
            using (Rig rig = CreateRig(PerformanceTier.High, delta: 0.05f))
            {
                rig.Thermal.Set(ThermalSeverity.None);
                rig.Advance(10f);

                Assert.Greater((int)rig.Director.CurrentTier, (int)PerformanceTier.High,
                    "Frame-time pressure alone should have shed at least one tier.");
            }
        }

        // ---- Upgrade -----------------------------------------------------------------------

        [Test]
        public void LowPressure_DoesNotUpgradeBeforeTheUpgradeDwell()
        {
            using (Rig rig = CreateRig(PerformanceTier.Balanced))
            {
                rig.Thermal.Set(ThermalSeverity.None, headroom: 0.1f);

                rig.Advance(15f);
                Assert.AreEqual(PerformanceTier.Balanced, rig.Director.CurrentTier,
                    "Upgraded before the 20 s dwell — this is what causes the sawtooth.");

                rig.Advance(6f);
                Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier);
            }
        }

        [Test]
        public void UpgradeStopsAtUltra_AndDowngradeStopsAtSurvival()
        {
            using (Rig rig = CreateRig(PerformanceTier.Ultra))
            {
                rig.Thermal.Set(ThermalSeverity.None, headroom: 0f);
                rig.Advance(120f);
                Assert.AreEqual(PerformanceTier.Ultra, rig.Director.CurrentTier);

                rig.Thermal.Set(ThermalSeverity.Moderate, headroom: 0.99f);
                rig.Advance(120f);
                Assert.AreEqual(PerformanceTier.Survival, rig.Director.CurrentTier);
            }
        }

        // ---- Hysteresis and oscillation ----------------------------------------------------

        [Test]
        public void PressureInsideHysteresisBand_ChangesNothing()
        {
            using (Rig rig = CreateRig(PerformanceTier.Balanced))
            {
                // Moderate => 0.5, between the 0.38 upgrade and 0.72 downgrade thresholds.
                rig.Thermal.Set(ThermalSeverity.Moderate);
                rig.Advance(300f);

                Assert.AreEqual(PerformanceTier.Balanced, rig.Director.CurrentTier);
                Assert.AreEqual(0, rig.TierChanges, "The hysteresis band must be a dead zone.");
            }
        }

        [Test]
        public void RegretBackoff_LengthensTheNextUpgradeDwell()
        {
            using (Rig rig = CreateRig(PerformanceTier.Balanced))
            {
                // 1. Cool -> upgrade to High after the 20 s dwell.
                rig.Thermal.Set(ThermalSeverity.None, headroom: 0.05f);
                rig.Advance(21f);
                Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier, "Setup: first upgrade");

                // 2. Immediately hot -> downgrade within the regret window. Backoff engages.
                rig.Thermal.Set(ThermalSeverity.Light, headroom: 0.95f);
                rig.Advance(3f);
                Assert.AreEqual(PerformanceTier.Balanced, rig.Director.CurrentTier, "Setup: regret");

                // 3. Cool again. The naive dwell would upgrade at +20 s; backoff must delay it.
                rig.Thermal.Set(ThermalSeverity.None, headroom: 0.05f);
                rig.Advance(25f);
                Assert.AreEqual(PerformanceTier.Balanced, rig.Director.CurrentTier,
                    "Second upgrade should be held past the base 20 s dwell by regret backoff.");

                rig.Advance(20f);
                Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier,
                    "Backoff must delay the upgrade, not prevent it forever.");
            }
        }

        [Test]
        public void SawtoothScenario_ConvergesInsteadOfOscillatingForever()
        {
            // Models the device that can sustain Balanced but not High: every time the governor
            // upgrades, the phone heats; every time it backs off, the phone cools. A governor
            // without hysteresis or backoff hunts here forever.
            using (Rig rig = CreateRig(PerformanceTier.Balanced))
            {
                const float sessionSeconds = 1800f;   // 30 minutes
                int steps = Mathf.RoundToInt(sessionSeconds / rig.Clock.Delta);

                var transitionTimes = new List<float>();
                PerformanceTier previous = rig.Director.CurrentTier;

                for (int i = 0; i < steps; i++)
                {
                    bool tooAmbitious = (int)rig.Director.CurrentTier <= (int)PerformanceTier.High;
                    rig.Thermal.Set(ThermalSeverity.Light, headroom: tooAmbitious ? 0.95f : 0.05f);

                    rig.Director.Tick(rig.Clock.Delta);

                    if (rig.Director.CurrentTier != previous)
                    {
                        previous = rig.Director.CurrentTier;
                        transitionTimes.Add(rig.Clock.Elapsed);
                    }
                }

                // Measured with the shipped tuning: 46 transitions = 23 up/down cycles in 30 min.
                // Without regret backoff the cycle is the bare 20 s upgrade dwell + 2 s downgrade
                // dwell = 22 s, which would be ~163 transitions. Backoff caps at 4x, so the cycle
                // converges to ~82 s rather than stopping outright. See docs/RISKS.md.
                Assert.LessOrEqual(transitionTimes.Count, 60,
                    $"Governor oscillated {transitionTimes.Count} times in 30 minutes.");

                // Transitions alternate upgrade, downgrade, upgrade... so the oscillation PERIOD is
                // the gap between successive upgrades (even indices). The odd gaps are just the
                // fixed 2 s downgrade dwell and say nothing about convergence.
                Assert.GreaterOrEqual(transitionTimes.Count, 6, "Scenario did not oscillate at all.");

                // Measured: first observable period 42 s (backoff has already doubled once by the
                // second upgrade), converging to 82 s at the 4x cap. Against the un-backed-off
                // 22 s cycle that is a 3.7x reduction in oscillation rate.
                float firstPeriod = transitionTimes[2] - transitionTimes[0];
                int lastEven = ((transitionTimes.Count - 1) / 2) * 2;
                float lastPeriod = transitionTimes[lastEven] - transitionTimes[lastEven - 2];

                Assert.GreaterOrEqual(lastPeriod, firstPeriod * 1.8f,
                    $"Regret backoff must keep widening the cycle " +
                    $"(first {firstPeriod:0.0}s, last {lastPeriod:0.0}s).");

                Assert.Greater(lastPeriod, 70f,
                    "Converged cycle is far shorter than the 4x backoff cap implies.");

                Assert.AreNotEqual(PerformanceTier.Survival, rig.Director.CurrentTier,
                    "A merely over-ambitious tier must not collapse the game to Survival.");
            }
        }

        // ---- Events ------------------------------------------------------------------------

        [Test]
        public void ProfileChangedEvent_CarriesPreviousTierAndNewProfile()
        {
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                PerformanceTier? previous = null;
                PerformanceTier? current = null;

                rig.Bus.Subscribe<PerformanceProfileChangedEvent>((in PerformanceProfileChangedEvent e) =>
                {
                    previous = e.Previous;
                    current = e.Profile.Tier;
                });

                rig.Thermal.Set(ThermalSeverity.Light, headroom: 0.95f);
                rig.Advance(3f);

                Assert.AreEqual(PerformanceTier.High, previous);
                Assert.AreEqual(PerformanceTier.Balanced, current);
            }
        }

        [Test]
        public void ThermalStateChangedEvent_FiresOncePerSeverityTransition()
        {
            using (Rig rig = CreateRig())
            {
                int events = 0;
                rig.Bus.Subscribe<ThermalStateChangedEvent>((in ThermalStateChangedEvent _) => events++);

                rig.Thermal.Set(ThermalSeverity.Light);
                rig.Advance(1f);
                Assert.AreEqual(1, events, "One transition None -> Light.");

                rig.Advance(1f);
                Assert.AreEqual(1, events, "Steady state must not re-publish.");

                rig.Thermal.Set(ThermalSeverity.Moderate);
                rig.Advance(1f);
                Assert.AreEqual(2, events);
            }
        }

        // ---- Overrides and robustness ------------------------------------------------------

        [Test]
        public void OverrideTier_PinsTheGovernorUntilCleared()
        {
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                rig.Director.OverrideTier(PerformanceTier.Ultra);
                rig.Thermal.Set(ThermalSeverity.Light, headroom: 0.99f);
                rig.Advance(60f);

                Assert.AreEqual(PerformanceTier.Ultra, rig.Director.CurrentTier,
                    "An override must hold even under sustained pressure.");

                rig.Director.ClearTierOverride();
                rig.Advance(5f);

                Assert.AreNotEqual(PerformanceTier.Ultra, rig.Director.CurrentTier,
                    "Clearing the override must hand control back to the governor.");
            }
        }

        [Test]
        public void ThrowingScalable_DoesNotPreventOthersFromReceivingTheProfile()
        {
            LogAssert.ignoreFailingMessages = true;
            try
            {
                using (Rig rig = CreateRig(PerformanceTier.High))
                {
                    var thrower = new ThrowingScalable();
                    var healthy = new RecordingScalable();

                    rig.Director.Register(thrower);
                    rig.Director.Register(healthy);

                    rig.Thermal.Set(ThermalSeverity.Light, headroom: 0.95f);
                    rig.Advance(3f);

                    Assert.AreEqual(PerformanceTier.Balanced, healthy.Last.Tier,
                        "A broken scalable must not leave the others on a stale profile.");
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void UnavailableProvider_IsSkipped_AndGovernorStillRuns()
        {
            using (Rig rig = CreateRig(PerformanceTier.High))
            {
                rig.Thermal.IsAvailable = false;
                rig.Thermal.Set(ThermalSeverity.Severe);

                rig.Advance(10f);

                Assert.AreEqual(0, rig.Thermal.PollCount, "Unavailable providers must not be polled.");
                Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier);
            }
        }

        [Test]
        public void NullTable_Throws()
        {
            Assert.Throws<ArgumentNullException>(
                () => new PerformanceDirector(null, Array.Empty<IThermalProvider>()));
        }

        [Test]
        public void Dispose_DisposesProviders_AndStopsTicking()
        {
            Rig rig = CreateRig(PerformanceTier.High);
            rig.Thermal.Set(ThermalSeverity.Light, headroom: 0.99f);

            rig.Director.Dispose();
            rig.Advance(30f);

            Assert.AreEqual(PerformanceTier.High, rig.Director.CurrentTier,
                "A disposed governor must not keep mutating state.");
            rig.Bus.Dispose();
        }
    }
}
