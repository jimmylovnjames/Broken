using System;
using MetaLoop.Contracts.Core;
using UnityEngine;

namespace MetaLoop.Core
{
    /// <summary>
    /// Base class for scene components that consume MetaLoop services.
    ///
    /// It exists for exactly one reason: subscription lifetime. An event bus that outlives a
    /// destroyed MonoBehaviour keeps that component — and therefore its GameObject, its meshes and
    /// its textures — alive forever. Every subscription made through <see cref="Subscribe{T}"/> is
    /// released in <see cref="OnDestroy"/>, so the leak is structurally impossible rather than a
    /// code-review item.
    ///
    /// Derived classes that override <see cref="OnDestroy"/> MUST call <c>base.OnDestroy()</c>.
    /// </summary>
    public abstract class MetaLoopBehaviour : MonoBehaviour, IServiceConsumer
    {
        private DisposableBag _subscriptions;
        private IServiceResolver _services;
        private IEventBus _events;

        /// <summary>Null until the composition root has injected. Always null-check in Awake/Start.</summary>
        protected IServiceResolver Services => _services;

        protected IEventBus Events => _events;

        public bool IsMetaLoopReady { get; private set; }

        void IServiceConsumer.OnServicesReady(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            if (IsMetaLoopReady) return;   // injection is idempotent; re-injection is a no-op

            _services = services;
            _events = services.TryResolve<IEventBus>();
            IsMetaLoopReady = true;

            try
            {
                OnMetaLoopReady(services);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MetaLoop] {GetType().Name}.OnMetaLoopReady threw on '{name}'.", this);
                Debug.LogException(ex, this);
            }
        }

        /// <summary>
        /// Called once, after every service is registered and before the first Tick. Resolve
        /// dependencies and subscribe here — never in Awake, where services do not exist yet.
        /// </summary>
        protected virtual void OnMetaLoopReady(IServiceResolver services) { }

        /// <summary>Subscribes and ties the handle to this component's lifetime.</summary>
        protected void Subscribe<T>(MetaEventHandler<T> handler) where T : struct
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));

            if (_events == null)
            {
                Debug.LogError($"[MetaLoop] {GetType().Name} on '{name}' subscribed before injection. " +
                               "Move the call into OnMetaLoopReady.", this);
                return;
            }

            _subscriptions.Add(_events.Subscribe(handler));
        }

        /// <summary>Ties any other disposable (a CancellationTokenSource, a pooled handle) to this component.</summary>
        protected void TrackDisposable(IDisposable disposable) => _subscriptions.Add(disposable);

        protected virtual void OnDestroy()
        {
            _subscriptions.Dispose();
            _services = null;
            _events = null;
            IsMetaLoopReady = false;
        }
    }
}
