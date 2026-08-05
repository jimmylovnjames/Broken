using System;

namespace MetaLoop.Contracts.Core
{
    /// <summary>
    /// Event handler delegate. <c>in</c> avoids copying large payload structs; the
    /// <c>struct</c> constraint makes boxing impossible on the publish path.
    /// </summary>
    public delegate void MetaEventHandler<T>(in T evt) where T : struct;

    /// <summary>
    /// Typed, allocation-free publish/subscribe.
    ///
    /// Leak policy, enforced by the implementation rather than by convention:
    ///   * Subscribe returns an <see cref="IDisposable"/>; that handle is the ONLY way to unsubscribe.
    ///   * The bus keeps a live count per channel, asserted to be zero at shutdown in dev builds.
    ///   * Disposing the bus severs every delegate, so a leaked handle cannot keep a scene object
    ///     (or its whole hierarchy) alive past teardown.
    /// </summary>
    public interface IEventBus
    {
        /// <summary>
        /// Subscribes to <typeparamref name="T"/>. Dispose the returned handle to unsubscribe —
        /// double-dispose is safe, disposing during dispatch is safe (applied after the frame's
        /// dispatch completes).
        /// </summary>
        IDisposable Subscribe<T>(MetaEventHandler<T> handler) where T : struct;

        /// <summary>
        /// Synchronously invokes every handler for <typeparamref name="T"/>. Zero allocations.
        /// Handler exceptions are caught and logged so one bad subscriber cannot abort the rest.
        /// </summary>
        void Publish<T>(in T evt) where T : struct;

        /// <summary>Live handler count for <typeparamref name="T"/>. Diagnostics only.</summary>
        int SubscriberCount<T>() where T : struct;
    }

    /// <summary>
    /// Collects subscription handles so a consumer can release all of them in one call.
    /// A struct so holding one costs nothing; it grows its backing array lazily.
    /// </summary>
    public struct DisposableBag : IDisposable
    {
        private IDisposable[] _items;
        private int _count;

        public int Count => _count;

        public void Add(IDisposable disposable)
        {
            if (disposable == null) throw new ArgumentNullException(nameof(disposable));

            if (_items == null)
            {
                _items = new IDisposable[4];
            }
            else if (_count == _items.Length)
            {
                var grown = new IDisposable[_count * 2];
                Array.Copy(_items, grown, _count);
                _items = grown;
            }

            _items[_count++] = disposable;
        }

        public void Dispose()
        {
            if (_items == null) return;

            for (int i = 0; i < _count; i++)
            {
                _items[i]?.Dispose();
                _items[i] = null;
            }

            _count = 0;
        }
    }
}
