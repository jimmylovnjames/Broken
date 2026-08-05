using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using UnityEngine;

namespace MetaLoop.Core
{
    /// <summary>
    /// The single object that routes all inter-system communication.
    ///
    /// It is deliberately NOT a god object — it owns exactly three things:
    ///   1. a <see cref="ServiceRegistry"/> (who exists),
    ///   2. an <see cref="EventBus"/>   (how they talk),
    ///   3. an ordered system list      (when they run).
    ///
    /// Systems never reference each other's concrete types. Any A→B call goes through a contract
    /// resolved from the registry, and any A→many notification goes through the bus. That is the
    /// whole coupling story, and it is why a new subsystem can be added by an installer without
    /// editing a single existing file.
    ///
    /// Memory discipline:
    ///   * The dispatcher is the sole owner of the registry and the bus and disposes both.
    ///   * Systems are disposed in exact reverse initialization order.
    ///   * <see cref="IMetaLoopSystem.Dispose"/> MUST be idempotent — a system registered as a
    ///     service is reachable from both the system list and the registry.
    ///   * Nothing here is static, so a domain reload or a torn-down test fixture leaves no residue.
    /// </summary>
    public sealed class CentralDispatcher : IDisposable
    {
        private const int QuarantineThreshold = 3;

        private readonly ServiceRegistry _registry = new ServiceRegistry();
        private readonly EventBus _events = new EventBus();

        private readonly List<IMetaLoopSystem> _systems = new List<IMetaLoopSystem>(16);
        private readonly List<ITickable> _tickables = new List<ITickable>(16);
        private readonly List<int> _tickFailures = new List<int>(16);

        private bool _initialized;
        private bool _disposed;

        public IServiceRegistry Services
        {
            get
            {
                ThrowIfDisposed();
                return _registry;
            }
        }

        public IEventBus Events
        {
            get
            {
                ThrowIfDisposed();
                return _events;
            }
        }

        public bool IsInitialized => _initialized;
        public int SystemCount => _systems.Count;

        public CentralDispatcher()
        {
            // The bus is itself a service so consumers resolve it like anything else.
            _registry.Register<IEventBus>(_events);
        }

        /// <summary>
        /// Adds a system to the loop and, when <paramref name="contract"/>-registered by the caller,
        /// makes it resolvable. Must be called before <see cref="InitializeAll"/>.
        /// </summary>
        public void AddSystem(IMetaLoopSystem system)
        {
            if (system == null) throw new ArgumentNullException(nameof(system));
            ThrowIfDisposed();

            if (_initialized)
            {
                throw new InvalidOperationException(
                    "[MetaLoop] Systems cannot be added after InitializeAll(). Add every system from " +
                    "an installer during composition, then initialize once.");
            }

            _systems.Add(system);
        }

        /// <summary>
        /// Adds the system to the loop AND registers it under <typeparamref name="TContract"/>.
        /// Deliberately a differently-named method rather than an overload: an overload would be
        /// selected by the concrete type at the call site and silently register a system under its
        /// implementation type instead of its interface.
        /// </summary>
        public void AddSystemAs<TContract>(IMetaLoopSystem system) where TContract : class
        {
            AddSystem(system);

            if (!(system is TContract contract))
            {
                throw new ArgumentException(
                    $"[MetaLoop] '{system.GetType().Name}' does not implement '{typeof(TContract).Name}'.",
                    nameof(system));
            }

            _registry.Register(contract);
        }

        /// <summary>
        /// Sorts by <see cref="IMetaLoopSystem.InitializationOrder"/> and initializes everything.
        /// A system that throws here aborts startup — a half-built world is worse than a clean fail.
        /// </summary>
        public void InitializeAll()
        {
            ThrowIfDisposed();
            if (_initialized) return;

            // Stable sort: systems that declare the same order keep installer order, which is the
            // only ordering an installer author can reason about.
            StableSortByOrder(_systems);

            for (int i = 0; i < _systems.Count; i++)
            {
                IMetaLoopSystem system = _systems[i];
                try
                {
                    system.Initialize(_registry);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[MetaLoop] System '{system.GetType().Name}' failed to initialize. " +
                                   "Aborting MetaLoop startup.");
                    Debug.LogException(ex);
                    throw;
                }

                if (system is ITickable tickable)
                {
                    _tickables.Add(tickable);
                    _tickFailures.Add(0);
                }
            }

            _initialized = true;
        }

        /// <summary>
        /// Drives every tickable system in initialization order. Called once per frame by the
        /// composition root — MetaLoop systems are plain C# objects and never have their own Update.
        /// </summary>
        public void Tick(float deltaTime)
        {
            if (!_initialized || _disposed) return;

            for (int i = 0; i < _tickables.Count; i++)
            {
                if (_tickFailures[i] >= QuarantineThreshold) continue;

                try
                {
                    _tickables[i].Tick(deltaTime);
                    if (_tickFailures[i] != 0) _tickFailures[i] = 0;
                }
                catch (Exception ex)
                {
                    int failures = _tickFailures[i] + 1;
                    _tickFailures[i] = failures;

                    Debug.LogException(ex);

                    if (failures >= QuarantineThreshold)
                    {
                        // Log spam from a system throwing every frame costs more frame time than the
                        // system did. Quarantine it and keep the game running.
                        Debug.LogError(
                            $"[MetaLoop] System '{_tickables[i].GetType().Name}' threw {failures} times " +
                            "and has been quarantined for the rest of the session.");
                    }
                }
            }
        }

        private static void StableSortByOrder(List<IMetaLoopSystem> systems)
        {
            // Insertion sort: stable, allocation-free, and the list is a couple of dozen entries.
            for (int i = 1; i < systems.Count; i++)
            {
                IMetaLoopSystem current = systems[i];
                int order = current.InitializationOrder;
                int j = i - 1;

                while (j >= 0 && systems[j].InitializationOrder > order)
                {
                    systems[j + 1] = systems[j];
                    j--;
                }

                systems[j + 1] = current;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CentralDispatcher));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            for (int i = _systems.Count - 1; i >= 0; i--)
            {
                try
                {
                    _systems[i].Dispose();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[MetaLoop] System '{_systems[i].GetType().Name}' threw on dispose.");
                    Debug.LogException(ex);
                }
            }

            _systems.Clear();
            _tickables.Clear();
            _tickFailures.Clear();

            _registry.Dispose();
            _events.Dispose();
            _initialized = false;
        }
    }

    /// <summary>
    /// Composition extension point. Each installer contributes one coherent slice of the game
    /// (world streaming, performance, narrative...) by constructing its systems and handing them to
    /// the dispatcher.
    ///
    /// This is the seam intended for future expansion: adding a subsystem means writing one
    /// installer asset and dropping it into <c>MetaLoopConfig.Installers</c>. No existing file
    /// changes, so extensions cannot break what already works.
    /// </summary>
    public abstract class ServiceInstaller : ScriptableObject
    {
        /// <summary>Lower installs first. Only matters when one installer reads another's services.</summary>
        public virtual int InstallOrder => 0;

        /// <summary>
        /// Construct systems and call <c>dispatcher.AddSystem(...)</c>. Do NOT resolve services here —
        /// the registry is only partly populated during installation. Resolve in
        /// <see cref="IMetaLoopSystem.Initialize"/>.
        /// </summary>
        public abstract void Install(CentralDispatcher dispatcher, MetaLoopSceneContext scene);
    }

    /// <summary>
    /// The scene-side resources installers are allowed to touch: parent transforms for streamed and
    /// pooled content. Handing this in explicitly is what keeps installers — which are assets, and
    /// therefore shared across scenes — from reaching into the scene graph on their own.
    /// </summary>
    public sealed class MetaLoopSceneContext
    {
        private readonly Transform _root;

        public MetaLoopSceneContext(Transform root)
        {
            _root = root != null ? root : throw new ArgumentNullException(nameof(root));
        }

        public Transform Root => _root;

        /// <summary>Creates (or reuses) a named child of the MetaLoop root.</summary>
        public Transform CreateChild(string childName, bool active = true)
        {
            if (string.IsNullOrEmpty(childName)) throw new ArgumentException("Name required.", nameof(childName));

            Transform existing = _root.Find(childName);
            if (existing != null) return existing;

            var created = new GameObject(childName);
            created.transform.SetParent(_root, false);
            created.SetActive(active);
            return created.transform;
        }
    }
}
