using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using MetaLoop.Contracts.Async;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.Performance;
using MetaLoop.Contracts.Rendering;
using MetaLoop.Contracts.World;
using MetaLoop.Core;
using UnityEngine;
using Debug = UnityEngine.Debug;

#if METALOOP_UNITASK
using GameTask = Cysharp.Threading.Tasks.UniTask;
#else
using GameTask = System.Threading.Tasks.ValueTask;
#endif

namespace MetaLoop.Gameplay.Level
{
    /// <summary>
    /// Autonomously populates streamed chunks with spawners, loot and triggers.
    ///
    /// Source chain, tried in order until one returns a non-empty batch:
    ///   ione (cached/remote)  ->  deterministic (seeded, offline)
    /// The order is configurable; what is not configurable is that the LAST source must be
    /// infallible. A chunk that fails to populate is a hole in the world, and a hole in the world
    /// caused by someone's Wi-Fi is not an acceptable failure mode.
    ///
    /// Everything it does is budgeted and cancellable:
    ///   * Spawning is time-sliced against a share of the streaming budget, so a 96-directive chunk
    ///     spreads across frames instead of costing one 40ms hitch.
    ///   * Directives declare the lowest performance tier they survive to; when the device is hot,
    ///     ambient dressing simply is not spawned. Gameplay-critical directives always are.
    ///   * A chunk unloading mid-population cancels its own work and despawns whatever landed.
    /// </summary>
    public sealed class LevelConstructor : IMetaLoopSystem, IPerformanceScalable, IMemoryTrimmable
    {
        private const float SpawnBudgetShare = 0.5f;   // of PerformanceProfile.StreamingBudgetMs
        private const int SpawnBatchSize = 4;

        private sealed class ChunkPopulation
        {
            internal ChunkCoord Coord;
            internal Transform Root;
            internal CancellationTokenSource Cts;
            internal readonly List<StringId> ArchetypeIds = new List<StringId>(32);
            internal readonly List<GameObject> Instances = new List<GameObject>(32);
            internal int Generation;
            internal bool Complete;
        }

        private readonly ILevelDirectiveSource[] _sources;
        private readonly Transform _parkedRoot;
        private readonly DirectiveBufferPool _directiveBuffers;   // optional; trimmable when supplied
        private readonly Dictionary<long, ChunkPopulation> _populations = new Dictionary<long, ChunkPopulation>(64);
        private readonly Stack<ChunkPopulation> _populationPool = new Stack<ChunkPopulation>(32);
        private readonly Stopwatch _workTimer = new Stopwatch();

        private IServiceResolver _services;
        private IWorldManifest _manifest;
        private IArchetypeFactory _factory;
        private IEventBus _events;
        private IShaderVariantController _shaders;    // optional
        private IPerformanceDirector _director;       // optional
        private IMemoryDirector _memory;              // optional

        private IDisposable _loadedSubscription;
        private IDisposable _unloadingSubscription;

        private PerformanceProfile _profile = PerformanceProfile.Fallback;
        private int _budgetFrame = -1;
        private double _budgetUsedMs;
        private int _nextGeneration = 1;
        private bool _disposed;

        public int InitializationOrder => SystemOrder.Level;

        /// <param name="sources">Ordered by preference. The last entry must never fail.</param>
        /// <param name="parkedRoot">Where despawned instances live between uses.</param>
        /// <param name="directiveBuffers">
        /// The buffer pool shared by the sources. Supplying it lets the memory director reclaim it;
        /// omitting it just means those arrays are never trimmed.
        /// </param>
        public LevelConstructor(ILevelDirectiveSource[] sources, Transform parkedRoot,
            DirectiveBufferPool directiveBuffers = null)
        {
            if (sources == null || sources.Length == 0)
            {
                throw new ArgumentException("At least one directive source is required.", nameof(sources));
            }

            _sources = sources;
            _parkedRoot = parkedRoot != null ? parkedRoot : throw new ArgumentNullException(nameof(parkedRoot));
            _directiveBuffers = directiveBuffers;
        }

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            _services = services;
            _manifest = services.Resolve<IWorldManifest>();
            _factory = services.Resolve<IArchetypeFactory>();
            _events = services.Resolve<IEventBus>();

            _shaders = services.TryResolve<IShaderVariantController>();
            _director = services.TryResolve<IPerformanceDirector>();
            _director?.Register(this);

            _loadedSubscription = _events.Subscribe<ChunkLoadedEvent>(OnChunkLoaded);
            _unloadingSubscription = _events.Subscribe<ChunkUnloadingEvent>(OnChunkUnloading);

            _memory = services.TryResolve<IMemoryDirector>();
            if (_memory != null)
            {
                _memory.Register(this);

                // The factory owns the pools that actually hold instances; register it too rather
                // than proxying every trim call through here.
                if (_factory is IMemoryTrimmable trimmableFactory) _memory.Register(trimmableFactory);
            }
            else
            {
                // No memory governor installed — keep the bare safety net rather than losing it.
                // With one installed, the director owns Application.lowMemory so a single low-memory
                // callback does not trigger two independent, uncoordinated trims.
                Application.lowMemory += OnLowMemory;
            }
        }

        public void ApplyProfile(in PerformanceProfile profile) => _profile = profile;

        // ---- Chunk lifecycle ---------------------------------------------------------------

        private void OnChunkLoaded(in ChunkLoadedEvent evt)
        {
            if (_disposed || evt.Root == null) return;

            long key = evt.Coord.Key;
            if (_populations.ContainsKey(key)) return;   // already populated or in flight

            if (!_manifest.TryGetChunk(evt.Coord, out ChunkDescriptor descriptor)) return;

            ChunkPopulation population = RentPopulation();
            population.Coord = evt.Coord;
            population.Root = evt.Root;
            population.Cts = new CancellationTokenSource();
            population.Complete = false;
            population.Generation = _nextGeneration++;
            if (_nextGeneration == 0) _nextGeneration = 1;

            _populations[key] = population;

            Yielder.Forget(PopulateAsync(descriptor, population, population.Generation, population.Cts.Token));
        }

        private void OnChunkUnloading(in ChunkUnloadingEvent evt)
        {
            if (!_populations.TryGetValue(evt.Coord.Key, out ChunkPopulation population)) return;

            _populations.Remove(evt.Coord.Key);
            TeardownPopulation(population);
        }

        private async GameTask PopulateAsync(ChunkDescriptor descriptor, ChunkPopulation population,
            int generation, CancellationToken ct)
        {
            LevelDirectiveBatch batch = default;
            ILevelDirectiveSource owner = null;

            try
            {
                for (int i = 0; i < _sources.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    ILevelDirectiveSource source = _sources[i];
                    if (source == null) continue;

                    LevelDirectiveBatch candidate;
                    try
                    {
                        candidate = await source.RequestAsync(descriptor, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // A source that throws is a broken source, not a broken chunk. Log and try
                        // the next one; the deterministic tail will cover it.
                        Debug.LogError($"[MetaLoop] Directive source '{source.Name}' threw for " +
                                       $"chunk {descriptor.Coord}.");
                        Debug.LogException(ex);
                        continue;
                    }

                    if (candidate.IsEmpty)
                    {
                        source.ReleaseBatch(in candidate);
                        continue;
                    }

                    batch = candidate;
                    owner = source;
                    break;
                }

                if (owner == null || batch.IsEmpty)
                {
                    population.Complete = true;
                    return;
                }

                if (population.Generation != generation) return;

                await SpawnBatchAsync(batch, population, generation, ct);

                if (population.Generation != generation) return;

                population.Complete = true;
                _events.Publish(new ChunkPopulatedEvent(population.Coord, population.Instances.Count, batch.Origin));
            }
            catch (OperationCanceledException)
            {
                // Chunk streamed out mid-population; TeardownPopulation already handled cleanup.
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MetaLoop] Population of chunk {descriptor.Coord} failed.");
                Debug.LogException(ex);
            }
            finally
            {
                owner?.ReleaseBatch(in batch);
            }
        }

        private async GameTask SpawnBatchAsync(LevelDirectiveBatch batch, ChunkPopulation population,
            int generation, CancellationToken ct)
        {
            int tierIndex = (int)_profile.Tier;

            for (int i = 0; i < batch.Count;)
            {
                if (!HasSpawnBudget())
                {
                    await Yielder.NextFrame(ct);
                    if (population.Generation != generation) return;
                    continue;
                }

                _workTimer.Restart();

                int end = Mathf.Min(i + SpawnBatchSize, batch.Count);
                for (; i < end; i++)
                {
                    // A value copy, not a ref local: ref locals are illegal in async methods, and
                    // LevelDirective is deliberately small enough that the copy is free.
                    LevelDirective directive = batch.Directives[i];

                    // Tier gating: MaxTierIndex is the worst tier at which this still spawns.
                    // Ambient dressing (2) disappears once the device drops to Efficient (3).
                    if (tierIndex > directive.MaxTierIndex) continue;

                    Transform root = population.Root;
                    if (root == null) return;   // chunk destroyed under us

                    GameObject instance = _factory.Spawn(
                        directive.ArchetypeId,
                        root,
                        directive.LocalPosition,
                        Quaternion.Euler(0f, directive.YawDegrees, 0f));

                    if (instance == null) continue;   // unmapped archetype or live ceiling reached

                    _shaders?.ApplyToHierarchy(instance.transform);

                    // Spawned objects have no global to reach into, so the spawner injects. Without
                    // this an AiAgentBehaviour on a spawned NPC never reaches the tick scheduler and
                    // simply stands still, with no error to explain why.
                    ServiceInjection.Inject(instance, _services);

                    population.ArchetypeIds.Add(directive.ArchetypeId);
                    population.Instances.Add(instance);
                }

                ChargeBudget(_workTimer.Elapsed.TotalMilliseconds);
            }
        }

        private void TeardownPopulation(ChunkPopulation population)
        {
            if (population.Cts != null)
            {
                try { population.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
                population.Cts.Dispose();
                population.Cts = null;
            }

            for (int i = 0; i < population.Instances.Count; i++)
            {
                GameObject instance = population.Instances[i];
                if (instance == null) continue;
                _factory.Despawn(population.ArchetypeIds[i], instance);
            }

            population.Instances.Clear();
            population.ArchetypeIds.Clear();
            population.Root = null;
            population.Complete = false;

            unchecked { population.Generation++; }
            if (population.Generation == 0) population.Generation = 1;

            ReturnPopulation(population);
        }

        private ChunkPopulation RentPopulation()
            => _populationPool.Count > 0 ? _populationPool.Pop() : new ChunkPopulation { Generation = 1 };

        private void ReturnPopulation(ChunkPopulation population)
        {
            if (_populationPool.Count >= 64) return;
            _populationPool.Push(population);
        }

        private void OnLowMemory()
        {
            Debug.LogWarning("[MetaLoop] Application.lowMemory — trimming archetype pools.");
            _factory.TrimPools();
        }

        // ---- IMemoryTrimmable ---------------------------------------------------------------

        /// <summary>
        /// Trimmed first. These are plain managed arrays with no GameObjects behind them, so
        /// releasing them is the one reclaim that costs nothing to undo.
        /// </summary>
        public int TrimPriority => 0;

        public string TrimLabel => "directive buffers";

        public int Trim(MemoryTrimLevel level)
        {
            if (_directiveBuffers == null) return 0;
            return _directiveBuffers.Trim(level == MemoryTrimLevel.Soft ? 2 : 0);
        }

        // ---- Budget ------------------------------------------------------------------------

        private bool HasSpawnBudget()
        {
            int frame = Time.frameCount;
            if (_budgetFrame != frame)
            {
                _budgetFrame = frame;
                _budgetUsedMs = 0d;
            }

            return _budgetUsedMs < _profile.StreamingBudgetMs * SpawnBudgetShare;
        }

        private void ChargeBudget(double milliseconds) => _budgetUsedMs += milliseconds;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Application.lowMemory -= OnLowMemory;

            if (_memory != null)
            {
                _memory.Unregister(this);
                if (_factory is IMemoryTrimmable trimmableFactory) _memory.Unregister(trimmableFactory);
                _memory = null;
            }

            _loadedSubscription?.Dispose();
            _unloadingSubscription?.Dispose();
            _loadedSubscription = null;
            _unloadingSubscription = null;

            _director?.Unregister(this);

            foreach (KeyValuePair<long, ChunkPopulation> pair in _populations)
            {
                TeardownPopulation(pair.Value);
            }

            _populations.Clear();
            _populationPool.Clear();

            for (int i = 0; i < _sources.Length; i++)
            {
                (_sources[i] as IDisposable)?.Dispose();
            }

            _services = null;
            _manifest = null;
            _factory = null;
            _events = null;
            _shaders = null;
            _director = null;
        }
    }
}
