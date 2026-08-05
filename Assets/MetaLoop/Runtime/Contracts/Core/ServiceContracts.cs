using System;

namespace MetaLoop.Contracts.Core
{
    /// <summary>
    /// Read-only side of the service locator. Everything that consumes MetaLoop services depends
    /// on this and nothing else — there is no ambient static, no <c>Instance</c> property, and no
    /// way to reach a service that was not explicitly installed by the composition root.
    /// </summary>
    public interface IServiceResolver
    {
        /// <summary>Returns the installed service, or null when absent. Never throws.</summary>
        T TryResolve<T>() where T : class;

        /// <summary>Returns the installed service or throws <see cref="ServiceNotFoundException"/>.</summary>
        T Resolve<T>() where T : class;

        bool Has<T>() where T : class;
    }

    /// <summary>Write side of the service locator. Only the composition root should hold this.</summary>
    public interface IServiceRegistry : IServiceResolver
    {
        /// <summary>
        /// Installs <paramref name="service"/> under contract <typeparamref name="T"/>.
        /// Re-registering the same contract throws — silent overwrite is how stale references leak.
        /// </summary>
        void Register<T>(T service) where T : class;

        /// <summary>Removes the binding. Returns false when nothing was bound.</summary>
        bool Unregister<T>() where T : class;
    }

    public sealed class ServiceNotFoundException : Exception
    {
        public ServiceNotFoundException(Type contract)
            : base($"[MetaLoop] No service registered for contract '{contract.FullName}'. " +
                   "Register it in the composition root (MetaLoopBootstrap) before first resolve.")
        {
            Contract = contract;
        }

        public Type Contract { get; }
    }

    /// <summary>
    /// Lifecycle contract for every long-lived MetaLoop subsystem. The dispatcher owns the calls;
    /// subsystems never self-initialize, which keeps startup order explicit and testable.
    /// </summary>
    public interface IMetaLoopSystem : IDisposable
    {
        /// <summary>Lower runs first. Use <see cref="SystemOrder"/> constants.</summary>
        int InitializationOrder { get; }

        /// <summary>
        /// Called once, on the main thread, after every service is registered. Resolve dependencies
        /// and subscribe here — never in a constructor, where the registry is only partly populated.
        /// </summary>
        void Initialize(IServiceResolver services);
    }

    /// <summary>Opt-in per-frame tick, driven by the dispatcher in a single deterministic order.</summary>
    public interface ITickable
    {
        void Tick(float deltaTime);
    }

    /// <summary>Canonical initialization ordering. Gaps left intentionally for future subsystems.</summary>
    public static class SystemOrder
    {
        public const int Diagnostics = -1000;
        public const int Performance = 0;     // must publish a profile before anyone reads one
        public const int Rendering = 100;
        public const int World = 200;
        public const int Ai = 300;
        public const int Level = 400;
        public const int Narrative = 500;
        public const int Gameplay = 1000;
    }

    /// <summary>
    /// Implemented by MonoBehaviours that need services. The composition root pushes the resolver
    /// in; components never pull from a global. Runtime-spawned objects are injected by whoever
    /// spawned them (see LevelConstructor).
    /// </summary>
    public interface IServiceConsumer
    {
        void OnServicesReady(IServiceResolver services);
    }
}
