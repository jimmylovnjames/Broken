using System;
using MetaLoop.Contracts.Core;
using UnityEngine;

namespace MetaLoop.Core
{
    /// <summary>
    /// Typed, allocation-free event bus.
    ///
    /// Design notes that matter on device:
    ///   * One <see cref="Channel{T}"/> per event type, reached by dense integer index — no
    ///     Dictionary&lt;Type,_&gt; and no <c>typeof()</c> on the publish path.
    ///   * <c>MetaEventHandler&lt;T&gt;</c> takes <c>in T</c> where <c>T : struct</c>: no boxing,
    ///     no copy of large payloads.
    ///   * Subscribe/unsubscribe during dispatch is deferred to the end of the outermost dispatch,
    ///     so reentrancy cannot corrupt iteration or skip handlers.
    ///   * A handler that throws is logged and the remaining handlers still run. One broken
    ///     subscriber must not take down the frame.
    ///
    /// Leak policy: the bus holds strong references to subscriber delegates (and therefore to their
    /// targets). <see cref="Dispose"/> severs all of them, and in development builds it reports any
    /// channel that still had live handlers — that report is how you find the MonoBehaviour that
    /// forgot to dispose its subscription.
    /// </summary>
    public sealed class EventBus : IEventBus, IDisposable
    {
        private abstract class Channel
        {
            internal abstract int Count { get; }
            internal abstract string ContractName { get; }
            internal abstract void Clear();
        }

        private sealed class Channel<T> : Channel where T : struct
        {
            private const int InitialCapacity = 4;

            private MetaEventHandler<T>[] _handlers = new MetaEventHandler<T>[InitialCapacity];
            private int[] _ids = new int[InitialCapacity];
            private int _count;
            private int _nextId = 1;
            private int _dispatchDepth;

            // Deferred mutations, applied when the outermost dispatch unwinds.
            private MetaEventHandler<T>[] _pendingAdds;
            private int[] _pendingAddIds;
            private int _pendingAddCount;
            private int[] _pendingRemoves;
            private int _pendingRemoveCount;

            internal override int Count => _count;
            internal override string ContractName => typeof(T).Name;

            internal int Add(MetaEventHandler<T> handler)
            {
                int id = _nextId++;

                if (_dispatchDepth > 0)
                {
                    if (_pendingAdds == null)
                    {
                        _pendingAdds = new MetaEventHandler<T>[InitialCapacity];
                        _pendingAddIds = new int[InitialCapacity];
                    }
                    else if (_pendingAddCount == _pendingAdds.Length)
                    {
                        Array.Resize(ref _pendingAdds, _pendingAddCount * 2);
                        Array.Resize(ref _pendingAddIds, _pendingAddCount * 2);
                    }

                    _pendingAdds[_pendingAddCount] = handler;
                    _pendingAddIds[_pendingAddCount] = id;
                    _pendingAddCount++;
                    return id;
                }

                AppendNow(handler, id);
                return id;
            }

            private void AppendNow(MetaEventHandler<T> handler, int id)
            {
                if (_count == _handlers.Length)
                {
                    Array.Resize(ref _handlers, _count * 2);
                    Array.Resize(ref _ids, _count * 2);
                }

                _handlers[_count] = handler;
                _ids[_count] = id;
                _count++;
            }

            internal void Remove(int id)
            {
                if (id == 0) return;

                if (_dispatchDepth > 0)
                {
                    if (_pendingRemoves == null)
                    {
                        _pendingRemoves = new int[InitialCapacity];
                    }
                    else if (_pendingRemoveCount == _pendingRemoves.Length)
                    {
                        Array.Resize(ref _pendingRemoves, _pendingRemoveCount * 2);
                    }

                    _pendingRemoves[_pendingRemoveCount++] = id;
                    return;
                }

                RemoveNow(id);
            }

            private void RemoveNow(int id)
            {
                for (int i = 0; i < _count; i++)
                {
                    if (_ids[i] != id) continue;

                    // Order-preserving removal. Subscription order is observable behaviour for
                    // gameplay systems, so swap-back is not acceptable here.
                    int remaining = _count - i - 1;
                    if (remaining > 0)
                    {
                        Array.Copy(_handlers, i + 1, _handlers, i, remaining);
                        Array.Copy(_ids, i + 1, _ids, i, remaining);
                    }

                    _count--;
                    _handlers[_count] = null;
                    _ids[_count] = 0;
                    return;
                }
            }

            internal void Publish(in T evt)
            {
                _dispatchDepth++;
                try
                {
                    // _count is stable for the whole loop because mutations are deferred above.
                    for (int i = 0; i < _count; i++)
                    {
                        try
                        {
                            _handlers[i](in evt);
                        }
                        catch (Exception ex)
                        {
                            Debug.LogError($"[MetaLoop] Handler for '{typeof(T).Name}' threw; continuing.");
                            Debug.LogException(ex);
                        }
                    }
                }
                finally
                {
                    _dispatchDepth--;
                    if (_dispatchDepth == 0) FlushPending();
                }
            }

            private void FlushPending()
            {
                for (int i = 0; i < _pendingRemoveCount; i++)
                {
                    RemoveNow(_pendingRemoves[i]);
                    _pendingRemoves[i] = 0;
                }
                _pendingRemoveCount = 0;

                for (int i = 0; i < _pendingAddCount; i++)
                {
                    AppendNow(_pendingAdds[i], _pendingAddIds[i]);
                    _pendingAdds[i] = null;
                    _pendingAddIds[i] = 0;
                }
                _pendingAddCount = 0;
            }

            internal override void Clear()
            {
                Array.Clear(_handlers, 0, _handlers.Length);
                Array.Clear(_ids, 0, _ids.Length);
                _count = 0;
                _pendingAddCount = 0;
                _pendingRemoveCount = 0;
                if (_pendingAdds != null) Array.Clear(_pendingAdds, 0, _pendingAdds.Length);
            }
        }

        private sealed class Subscription<T> : IDisposable where T : struct
        {
            private Channel<T> _channel;
            private int _id;

            internal Subscription(Channel<T> channel, int id)
            {
                _channel = channel;
                _id = id;
            }

            public void Dispose()
            {
                // Null out first so a double-dispose is a no-op and the handle stops retaining
                // the channel (and transitively every other subscriber's delegate).
                Channel<T> channel = _channel;
                int id = _id;
                _channel = null;
                _id = 0;
                channel?.Remove(id);
            }
        }

        private Channel[] _channels = new Channel[64];
        private bool _disposed;

        public IDisposable Subscribe<T>(MetaEventHandler<T> handler) where T : struct
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            ThrowIfDisposed();

            Channel<T> channel = GetOrCreateChannel<T>();
            int id = channel.Add(handler);
            return new Subscription<T>(channel, id);
        }

        public void Publish<T>(in T evt) where T : struct
        {
            if (_disposed) return;   // publishing during teardown is benign, not an error

            int index = TypeIndex<T>.Value;
            if (index >= _channels.Length) return;

            // No subscribers => no channel => nothing to do. This is the common case for most
            // event types and costs one bounds check plus one null check.
            if (_channels[index] is Channel<T> channel)
            {
                channel.Publish(in evt);
            }
        }

        public int SubscriberCount<T>() where T : struct
        {
            int index = TypeIndex<T>.Value;
            if (index >= _channels.Length) return 0;
            return _channels[index] is Channel<T> channel ? channel.Count : 0;
        }

        private Channel<T> GetOrCreateChannel<T>() where T : struct
        {
            int index = TypeIndex<T>.Value;

            if (index >= _channels.Length)
            {
                int capacity = _channels.Length;
                while (capacity <= index) capacity *= 2;
                Array.Resize(ref _channels, capacity);
            }

            if (_channels[index] is Channel<T> existing) return existing;

            var created = new Channel<T>();
            _channels[index] = created;
            return created;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EventBus));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            for (int i = 0; i < _channels.Length; i++)
            {
                Channel channel = _channels[i];
                if (channel == null) continue;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (channel.Count > 0)
                {
                    Debug.LogWarning(
                        $"[MetaLoop] EventBus disposed with {channel.Count} live subscriber(s) on " +
                        $"'{channel.ContractName}'. The bus has severed them, but the owning consumer " +
                        "should be disposing its own subscription handle (see MetaLoopBehaviour).");
                }
#endif
                channel.Clear();
                _channels[i] = null;
            }
        }
    }
}
