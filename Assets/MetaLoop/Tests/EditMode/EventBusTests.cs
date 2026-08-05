using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Core;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace MetaLoop.Tests
{
    [TestFixture]
    public sealed class EventBusTests
    {
        private struct Ping
        {
            public int Value;
        }

        private struct Pong
        {
            public int Value;
        }

        [Test]
        public void Publish_DeliversPayloadToSubscriber()
        {
            var bus = new EventBus();
            int received = -1;
            bus.Subscribe<Ping>((in Ping e) => received = e.Value);

            bus.Publish(new Ping { Value = 7 });

            Assert.AreEqual(7, received);
        }

        [Test]
        public void Publish_WithNoSubscribers_IsSafe()
        {
            var bus = new EventBus();
            Assert.DoesNotThrow(() => bus.Publish(new Ping { Value = 1 }));
            Assert.AreEqual(0, bus.SubscriberCount<Ping>());
        }

        [Test]
        public void Channels_AreTypeIsolated()
        {
            var bus = new EventBus();
            int pings = 0;
            int pongs = 0;

            bus.Subscribe<Ping>((in Ping _) => pings++);
            bus.Subscribe<Pong>((in Pong _) => pongs++);

            bus.Publish(new Ping());

            Assert.AreEqual(1, pings);
            Assert.AreEqual(0, pongs);
        }

        [Test]
        public void Dispose_Unsubscribes_AndIsIdempotent()
        {
            var bus = new EventBus();
            int count = 0;
            IDisposable handle = bus.Subscribe<Ping>((in Ping _) => count++);

            bus.Publish(new Ping());
            handle.Dispose();
            bus.Publish(new Ping());

            Assert.DoesNotThrow(handle.Dispose, "Double-dispose must be a no-op, not a throw.");
            Assert.AreEqual(1, count);
            Assert.AreEqual(0, bus.SubscriberCount<Ping>());
        }

        [Test]
        public void HandlersFire_InSubscriptionOrder()
        {
            // Order is observable behaviour for gameplay systems, which is why removal is
            // order-preserving rather than the cheaper swap-back.
            var bus = new EventBus();
            var order = new List<int>();

            bus.Subscribe<Ping>((in Ping _) => order.Add(1));
            IDisposable second = bus.Subscribe<Ping>((in Ping _) => order.Add(2));
            bus.Subscribe<Ping>((in Ping _) => order.Add(3));

            bus.Publish(new Ping());
            second.Dispose();
            bus.Publish(new Ping());

            CollectionAssert.AreEqual(new[] { 1, 2, 3, 1, 3 }, order);
        }

        [Test]
        public void UnsubscribeDuringDispatch_DefersRemovalToEndOfDispatch()
        {
            var bus = new EventBus();
            var fired = new List<int>();
            IDisposable second = null;

            bus.Subscribe<Ping>((in Ping _) =>
            {
                fired.Add(1);
                second.Dispose();   // remove a LATER handler mid-dispatch
            });
            second = bus.Subscribe<Ping>((in Ping _) => fired.Add(2));
            bus.Subscribe<Ping>((in Ping _) => fired.Add(3));

            bus.Publish(new Ping());
            bus.Publish(new Ping());

            // First dispatch still sees handler 2 (removal is deferred); the second does not.
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 1, 3 }, fired);
        }

        [Test]
        public void SelfUnsubscribeDuringDispatch_DoesNotSkipTheNextHandler()
        {
            // The classic bug: removing during iteration shifts the array and the handler after the
            // removed one never runs. Deferred mutation is what prevents it.
            var bus = new EventBus();
            var fired = new List<int>();
            IDisposable first = null;

            first = bus.Subscribe<Ping>((in Ping _) =>
            {
                fired.Add(1);
                first.Dispose();
            });
            bus.Subscribe<Ping>((in Ping _) => fired.Add(2));

            bus.Publish(new Ping());

            CollectionAssert.AreEqual(new[] { 1, 2 }, fired);
            Assert.AreEqual(1, bus.SubscriberCount<Ping>());
        }

        [Test]
        public void SubscribeDuringDispatch_DoesNotFireUntilNextPublish()
        {
            var bus = new EventBus();
            var fired = new List<string>();

            bus.Subscribe<Ping>((in Ping _) =>
            {
                fired.Add("outer");
                bus.Subscribe<Ping>((in Ping _) => fired.Add("inner"));
            });

            bus.Publish(new Ping());
            CollectionAssert.AreEqual(new[] { "outer" }, fired);

            bus.Publish(new Ping());
            CollectionAssert.AreEqual(new[] { "outer", "outer", "inner" }, fired);
        }

        [Test]
        public void ReentrantPublish_IsSafe()
        {
            var bus = new EventBus();
            int depth = 0;
            int maxDepth = 0;

            bus.Subscribe<Ping>((in Ping e) =>
            {
                depth++;
                maxDepth = Math.Max(maxDepth, depth);
                if (e.Value > 0) bus.Publish(new Ping { Value = e.Value - 1 });
                depth--;
            });

            Assert.DoesNotThrow(() => bus.Publish(new Ping { Value = 3 }));
            Assert.AreEqual(4, maxDepth);
        }

        [Test]
        public void ThrowingHandler_DoesNotPreventLaterHandlers()
        {
            LogAssert.ignoreFailingMessages = true;
            try
            {
                var bus = new EventBus();
                bool tail = false;

                bus.Subscribe<Ping>((in Ping _) => throw new InvalidOperationException("boom"));
                bus.Subscribe<Ping>((in Ping _) => tail = true);

                Assert.DoesNotThrow(() => bus.Publish(new Ping()));
                Assert.IsTrue(tail, "One broken subscriber must not take down the frame.");
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void SubscribeNull_Throws()
        {
            var bus = new EventBus();
            Assert.Throws<ArgumentNullException>(() => bus.Subscribe<Ping>(null));
        }

        [Test]
        public void PublishAfterDispose_IsIgnoredRatherThanThrowing()
        {
            // Teardown ordering is not fully controllable in a Unity scene unload; a publish during
            // shutdown must be benign.
            var bus = new EventBus();
            bus.Subscribe<Ping>((in Ping _) => Assert.Fail("Severed handler must not run."));
            bus.Dispose();

            Assert.DoesNotThrow(() => bus.Publish(new Ping()));
        }

        [Test]
        public void SubscribeAfterDispose_Throws()
        {
            var bus = new EventBus();
            bus.Dispose();
            Assert.Throws<ObjectDisposedException>(() => bus.Subscribe<Ping>((in Ping _) => { }));
        }

        [Test]
        public void Dispose_SeversHandlers_SoSubscribersAreNotRetained()
        {
            LogAssert.ignoreFailingMessages = true;   // dispose warns about live subscribers
            try
            {
                var bus = new EventBus();
                bus.Subscribe<Ping>((in Ping _) => { });

                Assert.AreEqual(1, bus.SubscriberCount<Ping>());
                bus.Dispose();
                Assert.AreEqual(0, bus.SubscriberCount<Ping>());
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void ManySubscribers_AllFire_AcrossChannelGrowth()
        {
            var bus = new EventBus();
            int count = 0;
            var handles = new List<IDisposable>();

            for (int i = 0; i < 200; i++) handles.Add(bus.Subscribe<Ping>((in Ping _) => count++));

            bus.Publish(new Ping());
            Assert.AreEqual(200, count);

            for (int i = 0; i < handles.Count; i++) handles[i].Dispose();

            count = 0;
            bus.Publish(new Ping());
            Assert.AreEqual(0, count);
            Assert.AreEqual(0, bus.SubscriberCount<Ping>());
        }
    }

    [TestFixture]
    public sealed class DisposableBagTests
    {
        private sealed class Tracker : IDisposable
        {
            public int Disposals;
            public void Dispose() => Disposals++;
        }

        [Test]
        public void Dispose_ReleasesEveryTrackedHandleOnce()
        {
            var bag = new DisposableBag();
            var trackers = new Tracker[10];

            for (int i = 0; i < trackers.Length; i++)
            {
                trackers[i] = new Tracker();
                bag.Add(trackers[i]);
            }

            Assert.AreEqual(10, bag.Count);
            bag.Dispose();
            bag.Dispose();   // idempotent

            for (int i = 0; i < trackers.Length; i++)
            {
                Assert.AreEqual(1, trackers[i].Disposals);
            }

            Assert.AreEqual(0, bag.Count);
        }

        [Test]
        public void AddNull_Throws()
        {
            var bag = new DisposableBag();
            Assert.Throws<ArgumentNullException>(() => bag.Add(null));
        }
    }
}
