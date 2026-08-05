using System.Collections.Generic;
using MetaLoop.Contracts.Ai;
using MetaLoop.Contracts.Performance;
using MetaLoop.Core;
using MetaLoop.Performance;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MetaLoop.Tests
{
    [TestFixture]
    public sealed class AiTickSchedulerTests
    {
        private const float Frame = 1f / 60f;

        private static AiTickScheduler CreateScheduler(int aiTickHz, int maxAgentsPerFrame,
            out EventBus bus)
        {
            var scheduler = new AiTickScheduler();
            ServiceRegistry registry = TestServices.Create(out bus);
            scheduler.Initialize(registry);

            PerformanceProfile profile = PerformanceProfile.Fallback;
            profile.TargetFrameRate = 60;
            profile.AiTickHz = aiTickHz;
            profile.MaxAgentsPerFrame = maxAgentsPerFrame;
            scheduler.ApplyProfile(in profile);

            return scheduler;
        }

        private static void Advance(AiTickScheduler scheduler, int frames)
        {
            for (int i = 0; i < frames; i++) scheduler.Tick(Frame);
        }

        [Test]
        public void EveryAgentIsTickedExactlyOncePerSweep()
        {
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                var agents = new List<StubAiAgent>();
                for (int i = 0; i < 30; i++)
                {
                    var agent = new StubAiAgent();
                    agents.Add(agent);
                    scheduler.Register(agent);
                }

                int buckets = scheduler.BucketCount;
                Advance(scheduler, buckets);

                for (int i = 0; i < agents.Count; i++)
                {
                    Assert.AreEqual(1, agents[i].TickCount, $"Agent {i} was not ticked exactly once.");
                }

                bus.Dispose();
            }
        }

        [Test]
        public void AgentDeltaIsTimeSinceItsOwnLastTick_NotTheFrameDelta()
        {
            // The bug this guards is the one that reliably reaches production: an agent that
            // integrates against Time.deltaTime moves at 1/BucketCount speed the moment the device
            // gets hot, and the regression only appears under thermal load.
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                var agent = new StubAiAgent();
                scheduler.Register(agent);

                int buckets = scheduler.BucketCount;
                Assert.AreEqual(6, buckets, "60 fps at 10 Hz should bucket into 6 frames.");

                int frames = buckets * 4;
                Advance(scheduler, frames);

                Assert.AreEqual(4, agent.TickCount);
                Assert.AreEqual(buckets * Frame, agent.LastDelta, 0.0005f,
                    "Agent delta must be the gap between its own ticks.");

                // The invariant that actually matters: integrated agent time tracks wall time, so
                // an agent moves at the same speed whatever the sweep rate. It lags by at most one
                // sweep, because the frames since its last tick have not been credited yet.
                float wallTime = frames * Frame;
                float sweep = buckets * Frame;

                Assert.LessOrEqual(agent.TotalDelta, wallTime + 1e-4f);
                Assert.GreaterOrEqual(agent.TotalDelta, wallTime - sweep - 1e-4f);

                // Contrast: an agent handed the frame delta would have integrated only
                // TickCount * Frame (~0.067 s here) over the same 0.4 s of wall time.
                Assert.Greater(agent.TotalDelta, agent.TickCount * Frame * 2f,
                    "Agent appears to be receiving the frame delta rather than its own tick gap.");
            }
        }

        [Test]
        public void PerFrameCostStaysUnderTheCap_ByRaisingBucketCount()
        {
            // Truncating a bucket at the cap would permanently starve whichever agents sort late;
            // the scheduler raises the bucket count instead.
            using (AiTickScheduler scheduler = CreateScheduler(10, 10, out EventBus bus))
            {
                var agents = new List<StubAiAgent>();
                for (int i = 0; i < 100; i++)
                {
                    var agent = new StubAiAgent();
                    agents.Add(agent);
                    scheduler.Register(agent);
                }

                Assert.GreaterOrEqual(scheduler.BucketCount, 10,
                    "100 agents at 10 per frame needs at least 10 buckets.");

                for (int frame = 0; frame < 120; frame++)
                {
                    scheduler.Tick(Frame);
                    Assert.LessOrEqual(scheduler.LastFrameTickCount, 10,
                        $"Frame {frame} exceeded the per-frame agent cap.");
                }

                // No starvation: every agent got roughly the same number of ticks.
                int min = int.MaxValue;
                int max = 0;
                for (int i = 0; i < agents.Count; i++)
                {
                    min = Mathf.Min(min, agents[i].TickCount);
                    max = Mathf.Max(max, agents[i].TickCount);
                }

                Assert.GreaterOrEqual(min, 1, "Some agents were never ticked — starvation.");
                Assert.LessOrEqual(max - min, 1, "Tick distribution is uneven across agents.");
            }
        }

        [Test]
        public void LoweringTickRate_ReducesPerFrameWork()
        {
            using (AiTickScheduler scheduler = CreateScheduler(15, 64, out EventBus bus))
            {
                for (int i = 0; i < 60; i++) scheduler.Register(new StubAiAgent());

                int fastBuckets = scheduler.BucketCount;

                PerformanceProfile hot = PerformanceProfile.Fallback;
                hot.TargetFrameRate = 30;
                hot.AiTickHz = 3;
                hot.MaxAgentsPerFrame = 64;
                scheduler.ApplyProfile(in hot);

                Assert.Greater(scheduler.BucketCount, fastBuckets,
                    "A hotter thermal profile must spread agents across more frames.");
            }
        }

        [Test]
        public void DisabledAgents_AreSkippedButKeepTheirSlot()
        {
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                var disabled = new StubAiAgent { IsAiEnabled = false };
                var enabled = new StubAiAgent();

                scheduler.Register(disabled);
                scheduler.Register(enabled);

                Advance(scheduler, scheduler.BucketCount * 3);

                Assert.AreEqual(0, disabled.TickCount);
                Assert.AreEqual(3, enabled.TickCount);
            }
        }

        [Test]
        public void ReenabledAgent_DoesNotReceiveAHugeAccumulatedDelta()
        {
            // A disabled agent still has its clock advanced, so re-enabling must not hand it a
            // multi-second delta that teleports it across the map.
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                var agent = new StubAiAgent { IsAiEnabled = false };
                scheduler.Register(agent);

                Advance(scheduler, scheduler.BucketCount * 30);
                agent.IsAiEnabled = true;
                Advance(scheduler, scheduler.BucketCount);

                Assert.AreEqual(1, agent.TickCount);
                Assert.Less(agent.LastDelta, 0.5f,
                    "Re-enabled agent received an accumulated delta instead of one sweep's worth.");
            }
        }

        [Test]
        public void Unregister_StopsTicking_AndStaleHandlesAreIgnored()
        {
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                var agent = new StubAiAgent();
                AiAgentHandle handle = scheduler.Register(agent);

                Advance(scheduler, scheduler.BucketCount);
                Assert.AreEqual(1, agent.TickCount);

                scheduler.Unregister(handle);
                Advance(scheduler, scheduler.BucketCount * 3);
                Assert.AreEqual(1, agent.TickCount);

                Assert.DoesNotThrow(() => scheduler.Unregister(handle));
                Assert.DoesNotThrow(() => scheduler.Unregister(default));
                Assert.AreEqual(0, scheduler.RegisteredAgentCount);
            }
        }

        [Test]
        public void StaleHandle_CannotUnregisterTheAgentThatReusedItsSlot()
        {
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                var first = new StubAiAgent();
                AiAgentHandle staleHandle = scheduler.Register(first);
                scheduler.Unregister(staleHandle);

                var second = new StubAiAgent();
                scheduler.Register(second);   // reuses the freed slot

                scheduler.Unregister(staleHandle);   // must be rejected by the generation check

                Advance(scheduler, scheduler.BucketCount);
                Assert.AreEqual(1, second.TickCount,
                    "A dead agent's handle unregistered the live agent that reused its slot.");
            }
        }

        [Test]
        public void ThrowingAgent_IsUnscheduled_AndOthersKeepRunning()
        {
            LogAssert.ignoreFailingMessages = true;
            try
            {
                using (AiTickScheduler scheduler = CreateScheduler(60, 64, out EventBus bus))
                {
                    var bad = new StubAiAgent { ThrowOnTick = true };
                    var good = new StubAiAgent();

                    scheduler.Register(bad);
                    scheduler.Register(good);

                    Advance(scheduler, 10);

                    Assert.AreEqual(1, bad.TickCount, "A throwing agent must be dropped after one throw.");
                    Assert.Greater(good.TickCount, 5, "Other agents must keep running.");
                    Assert.AreEqual(1, scheduler.RegisteredAgentCount);
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void NoAgents_TickIsANoOp()
        {
            using (AiTickScheduler scheduler = CreateScheduler(10, 64, out EventBus bus))
            {
                Assert.DoesNotThrow(() => Advance(scheduler, 100));
                Assert.AreEqual(0, scheduler.LastFrameTickCount);
            }
        }

        [Test]
        public void RegistrationSurvivesInternalArrayGrowth()
        {
            using (AiTickScheduler scheduler = CreateScheduler(60, 1024, out EventBus bus))
            {
                var agents = new List<StubAiAgent>();
                for (int i = 0; i < 500; i++)   // initial capacity is 64
                {
                    var agent = new StubAiAgent();
                    agents.Add(agent);
                    scheduler.Register(agent);
                }

                Assert.AreEqual(500, scheduler.RegisteredAgentCount);
                Advance(scheduler, scheduler.BucketCount);

                for (int i = 0; i < agents.Count; i++)
                {
                    Assert.AreEqual(1, agents[i].TickCount, $"Agent {i} lost across array growth.");
                }
            }
        }
    }
}
