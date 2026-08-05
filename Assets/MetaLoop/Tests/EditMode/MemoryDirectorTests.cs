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
    /// The memory governor. Like the thermal one, everything it does is behaviour over minutes, so
    /// it runs on a scripted clock and a scripted probe.
    ///
    /// Reference tuning from MemoryBudgetTable defaults:
    ///   comfort 4x threshold, stages at 0.50 / 0.75 / 0.92, recovery band 0.12 over 12 s,
    ///   re-trim interval 20 s.
    /// </summary>
    [TestFixture]
    public sealed class MemoryDirectorTests
    {
        private const long MB = 1024L * 1024L;
        private const long Threshold = 200 * MB;

        private sealed class Rig : IDisposable
        {
            public ScriptedMemoryProbe Probe;
            public ManualClock Clock;
            public RecordingTrimmable Cheap;
            public RecordingTrimmable Expensive;
            public MemoryDirector Director;
            public EventBus Bus;

            public void Advance(float seconds)
            {
                int steps = Mathf.RoundToInt(seconds / Clock.Delta);
                for (int i = 0; i < steps; i++) Director.Tick(Clock.Delta);
            }

            public void Dispose()
            {
                Director.Dispose();
                Bus.Dispose();
            }
        }

        private static Rig CreateRig()
        {
            var table = ScriptableObject.CreateInstance<MemoryBudgetTable>();
            var probe = new ScriptedMemoryProbe();
            var clock = new ManualClock();

            var director = new MemoryDirector(table, new IMemoryProbe[] { probe }, clock.Next);

            ServiceRegistry registry = TestServices.Create(out EventBus bus);
            director.Initialize(registry);

            var cheap = new RecordingTrimmable(0, "buffers");
            var expensive = new RecordingTrimmable(20, "chunk pool");

            // Registered out of priority order on purpose — the director must sort them.
            director.Register(expensive);
            director.Register(cheap);

            return new Rig
            {
                Probe = probe, Clock = clock, Cheap = cheap,
                Expensive = expensive, Director = director, Bus = bus
            };
        }

        /// <summary>Sets available memory as a multiple of the low-memory threshold.</summary>
        private static void SetHeadroom(Rig rig, float multipleOfThreshold, bool authoritative = true)
        {
            rig.Probe.Sample = new MemorySample(
                (long)(Threshold * multipleOfThreshold), Threshold, 4096 * MB, 512 * MB,
                false, authoritative);
        }

        // ---- Pressure ----------------------------------------------------------------------

        [Test]
        public void PlentyOfHeadroom_IsZeroPressure_AndNoStage()
        {
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 6f);   // well past the 4x comfort point
                rig.Advance(5f);

                Assert.AreEqual(0f, rig.Director.MemoryPressure01, 0.001f);
                Assert.AreEqual(MemoryStage.Normal, rig.Director.CurrentStage);
                Assert.AreEqual(0, rig.Cheap.Calls);
            }
        }

        [Test]
        public void AtTheThreshold_PressureSaturates()
        {
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 1f);   // available == threshold: the OS is about to start killing
                rig.Advance(2f);

                Assert.AreEqual(1f, rig.Director.MemoryPressure01, 0.001f);
            }
        }

        [Test]
        public void PressureRampsLinearlyBetweenComfortAndThreshold()
        {
            using (Rig rig = CreateRig())
            {
                // Midway between 4x (comfortable) and 1x (threshold) is 2.5x => pressure 0.5.
                SetHeadroom(rig, 2.5f);
                rig.Advance(2f);

                Assert.AreEqual(0.5f, rig.Director.MemoryPressure01, 0.02f);
            }
        }

        [Test]
        public void NonAuthoritativeProbe_IsDiscounted_AndCannotReachCritical()
        {
            // The editor probe synthesizes its numbers. It may raise a warning; it must never
            // trigger the Critical path, which costs a guaranteed multi-hundred-millisecond hitch.
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 1f, authoritative: false);
                rig.Advance(10f);

                Assert.AreEqual(0.75f, rig.Director.MemoryPressure01, 0.01f);
                Assert.AreNotEqual(MemoryStage.Critical, rig.Director.CurrentStage);
            }
        }

        [Test]
        public void NoUsableSample_MeansNoPressureRatherThanAGuess()
        {
            using (Rig rig = CreateRig())
            {
                rig.Probe.Sample = MemorySample.Unknown;
                rig.Advance(5f);

                Assert.AreEqual(0f, rig.Director.MemoryPressure01, 0.001f);
                Assert.AreEqual(MemoryStage.Normal, rig.Director.CurrentStage);
            }
        }

        // ---- Escalation --------------------------------------------------------------------

        [Test]
        public void CrossingIntoElevated_TrimsSoftImmediately()
        {
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 2.5f);   // pressure 0.5 => Elevated
                rig.Advance(1f);

                Assert.AreEqual(MemoryStage.Elevated, rig.Director.CurrentStage);
                Assert.AreEqual(1, rig.Cheap.Calls);
                Assert.AreEqual(MemoryTrimLevel.Soft, rig.Cheap.LastLevel);
            }
        }

        [Test]
        public void EscalationIsImmediate_NotDwelled()
        {
            // Heat can wait two seconds. Memory cannot — by the time the OS acts, it has killed you.
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 1.2f);   // deep into Critical
                rig.Advance(1.1f);        // barely past one probe poll

                Assert.AreEqual(MemoryStage.Critical, rig.Director.CurrentStage);
            }
        }

        [Test]
        public void HigherStages_UseHarderTrimLevels()
        {
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 2.5f);
                rig.Advance(1f);
                Assert.AreEqual(MemoryTrimLevel.Soft, rig.Cheap.LastLevel);

                SetHeadroom(rig, 1.6f);   // ~0.8 => High
                rig.Advance(1.5f);
                Assert.AreEqual(MemoryStage.High, rig.Director.CurrentStage);
                Assert.AreEqual(MemoryTrimLevel.Hard, rig.Cheap.LastLevel);

                SetHeadroom(rig, 1.1f);
                rig.Advance(1.5f);
                Assert.AreEqual(MemoryStage.Critical, rig.Director.CurrentStage);
                Assert.AreEqual(MemoryTrimLevel.Critical, rig.Cheap.LastLevel);
            }
        }

        [Test]
        public void TrimmablesRunInPriorityOrder_CheapestFirst()
        {
            using (Rig rig = CreateRig())
            {
                var order = new List<string>();
                rig.Cheap.OnTrim = () => order.Add("buffers");
                rig.Expensive.OnTrim = () => order.Add("chunk pool");

                SetHeadroom(rig, 2.5f);
                rig.Advance(1f);

                CollectionAssert.AreEqual(new[] { "buffers", "chunk pool" }, order,
                    "The free reclaim must be exhausted before anything expensive is touched.");
            }
        }

        // ---- Pacing ------------------------------------------------------------------------

        [Test]
        public void SustainedPressure_DoesNotRetrimEveryFrame()
        {
            // Every trim destroys pooled instances that must be re-instantiated. Trimming on a tight
            // loop turns a memory problem into a frame-time problem.
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 2.5f);
                rig.Advance(1f);
                Assert.AreEqual(1, rig.Cheap.Calls);

                rig.Advance(15f);   // still under the 20 s re-trim interval
                Assert.AreEqual(1, rig.Cheap.Calls, "Re-trimmed before the pacing interval elapsed.");

                rig.Advance(8f);
                Assert.AreEqual(2, rig.Cheap.Calls, "Should re-trim once the interval passes.");
            }
        }

        // ---- Recovery ----------------------------------------------------------------------

        [Test]
        public void Recovery_RequiresClearingTheBandForTheDwell()
        {
            using (Rig rig = CreateRig())
            {
                SetHeadroom(rig, 2.5f);
                rig.Advance(1f);
                Assert.AreEqual(MemoryStage.Elevated, rig.Director.CurrentStage);

                // Just below the 0.50 entry threshold but inside the 0.12 recovery band.
                SetHeadroom(rig, 2.6f);
                rig.Advance(20f);
                Assert.AreEqual(MemoryStage.Elevated, rig.Director.CurrentStage,
                    "Stepped down while still inside the hysteresis band.");

                // Now clearly clear of it.
                SetHeadroom(rig, 3.6f);
                rig.Advance(3f);
                Assert.AreEqual(MemoryStage.Elevated, rig.Director.CurrentStage,
                    "Stepped down before the recovery dwell elapsed.");

                rig.Advance(12f);
                Assert.AreEqual(MemoryStage.Normal, rig.Director.CurrentStage);
            }
        }

        [Test]
        public void OscillatingAroundAThreshold_DoesNotThrash()
        {
            using (Rig rig = CreateRig())
            {
                int stageChanges = 0;
                rig.Bus.Subscribe<MemoryStageChangedEvent>((in MemoryStageChangedEvent _) => stageChanges++);

                // Alternate either side of the Elevated entry point every few seconds for 5 minutes.
                for (int i = 0; i < 60; i++)
                {
                    SetHeadroom(rig, (i % 2 == 0) ? 2.45f : 2.65f);
                    rig.Advance(5f);
                }

                Assert.LessOrEqual(stageChanges, 2,
                    $"Stage thrashed {stageChanges} times around a single threshold.");
            }
        }

        // ---- Emergency ---------------------------------------------------------------------

        [Test]
        public void SystemReportedLowMemory_SaturatesPressureRegardlessOfHeadroom()
        {
            using (Rig rig = CreateRig())
            {
                rig.Probe.Sample = new MemorySample(
                    Threshold * 8, Threshold, 4096 * MB, 0, true, true);
                rig.Advance(1.5f);

                Assert.AreEqual(1f, rig.Director.MemoryPressure01, 0.001f);
                Assert.AreEqual(MemoryStage.Critical, rig.Director.CurrentStage);
            }
        }

        // ---- Manual + robustness -----------------------------------------------------------

        [Test]
        public void TrimNow_HitsEveryTrimmable_AndPublishes()
        {
            using (Rig rig = CreateRig())
            {
                MemoryTrimLevel? seen = null;
                rig.Bus.Subscribe<MemoryTrimmedEvent>((in MemoryTrimmedEvent e) => seen = e.Level);

                int released = rig.Director.TrimNow(MemoryTrimLevel.Hard);

                Assert.AreEqual(rig.Cheap.ReleaseCount + rig.Expensive.ReleaseCount, released);
                Assert.AreEqual(MemoryTrimLevel.Hard, seen);
            }
        }

        [Test]
        public void ThrowingTrimmable_DoesNotStopTheOthers()
        {
            LogAssert.ignoreFailingMessages = true;
            try
            {
                using (Rig rig = CreateRig())
                {
                    var bad = new RecordingTrimmable(5, "broken") { Throw = true };
                    rig.Director.Register(bad);

                    Assert.DoesNotThrow(() => rig.Director.TrimNow(MemoryTrimLevel.Soft));
                    Assert.AreEqual(1, rig.Expensive.Calls,
                        "A broken cache must not prevent the others from releasing.");
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void UnregisteredTrimmable_IsNotCalled()
        {
            using (Rig rig = CreateRig())
            {
                rig.Director.Unregister(rig.Cheap);
                rig.Director.TrimNow(MemoryTrimLevel.Soft);

                Assert.AreEqual(0, rig.Cheap.Calls);
                Assert.AreEqual(1, rig.Expensive.Calls);
            }
        }

        [Test]
        public void RegisteringTwice_IsIgnored()
        {
            using (Rig rig = CreateRig())
            {
                rig.Director.Register(rig.Cheap);
                rig.Director.TrimNow(MemoryTrimLevel.Soft);

                Assert.AreEqual(1, rig.Cheap.Calls);
            }
        }

        [Test]
        public void NullTable_Throws()
        {
            Assert.Throws<ArgumentNullException>(
                () => new MemoryDirector(null, Array.Empty<IMemoryProbe>()));
        }

        [Test]
        public void Dispose_StopsTicking_AndDisposesProbes()
        {
            var table = ScriptableObject.CreateInstance<MemoryBudgetTable>();
            var probe = new ScriptedMemoryProbe();
            var clock = new ManualClock();
            var director = new MemoryDirector(table, new IMemoryProbe[] { probe }, clock.Next);

            ServiceRegistry registry = TestServices.Create(out EventBus bus);
            director.Initialize(registry);
            director.Dispose();

            probe.Sample = new MemorySample(Threshold, Threshold, 4096 * MB, 0, false, true);
            for (int i = 0; i < 300; i++) director.Tick(clock.Delta);

            Assert.AreEqual(MemoryStage.Normal, director.CurrentStage);
            Assert.IsTrue(probe.Disposed);
            bus.Dispose();
        }
    }

    internal sealed class ScriptedMemoryProbe : IMemoryProbe
    {
        public string Name => "Scripted";
        public bool IsAvailable { get; set; } = true;
        public MemorySample Sample { get; set; } = MemorySample.Unknown;
        public bool Disposed { get; private set; }

        public MemorySample Current => Sample;

        public void Poll(float unscaledDeltaTime) { }

        public void Dispose() => Disposed = true;
    }

    internal sealed class RecordingTrimmable : IMemoryTrimmable
    {
        public RecordingTrimmable(int priority, string label)
        {
            TrimPriority = priority;
            TrimLabel = label;
        }

        public int TrimPriority { get; }
        public string TrimLabel { get; }

        public int Calls { get; private set; }
        public MemoryTrimLevel LastLevel { get; private set; }
        public int ReleaseCount { get; set; } = 3;
        public bool Throw { get; set; }
        public Action OnTrim { get; set; }

        public int Trim(MemoryTrimLevel level)
        {
            Calls++;
            LastLevel = level;
            OnTrim?.Invoke();

            if (Throw) throw new InvalidOperationException("trimmable blew up");
            return ReleaseCount;
        }
    }
}
