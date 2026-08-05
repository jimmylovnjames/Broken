using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using MetaLoop.Contracts.Async;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Performance;
using MetaLoop.Contracts.Rendering;
using MetaLoop.Contracts.World;
using UnityEngine;
using Debug = UnityEngine.Debug;

#if METALOOP_UNITASK
using GameTask = Cysharp.Threading.Tasks.UniTask;
#else
using GameTask = System.Threading.Tasks.ValueTask;
#endif

namespace MetaLoop.World
{
    /// <summary>
    /// Fully asynchronous, non-blocking chunk streamer.
    ///
    /// Frame-cost model — the only thing that matters on Android:
    ///   * The synchronous per-frame work is bounded: one focus-chunk test, one ring sweep on
    ///     change, and a bounded pump of in-flight loads. No LINQ, no per-frame allocation.
    ///   * All asset loading is awaited, never waited on. There is no <c>WaitForCompletion</c>,
    ///     no <c>Resources.Load</c>, and no synchronous <c>Instantiate</c> of an active hierarchy.
    ///   * Content activation is charged against <see cref="PerformanceProfile.StreamingBudgetMs"/>
    ///     and spills to the next frame when the budget is gone. A hot device gets a smaller budget
    ///     and streams more slowly instead of dropping frames.
    ///
    /// Cancellation: every in-flight load owns a CancellationTokenSource that is cancelled and
    /// disposed the moment its chunk leaves the ring. A player sprinting along a chunk boundary is
    /// the pathological case, and the generation counter on each slot means a late-completing load
    /// for a recycled slot releases its payload rather than resurrecting a dead chunk.
    ///
    /// Prefab authoring requirement: chunk prefab roots must be saved ACTIVE with their top-level
    /// children saved INACTIVE. That is what makes budgeted activation possible — Unity fires
    /// Awake/OnEnable when each child is enabled, so the cost can be spread. A prefab that ignores
    /// this still works; it just costs its whole activation on one frame.
    /// </summary>
    public sealed class WorldStreamer : IWorldStreamer, IMetaLoopSystem, ITickable, IPerformanceScalable,
        IMemoryTrimmable
    {
        private enum SlotState : byte
        {
            Free = 0,
            Loading = 1,
            Activating = 2,
            Resident = 3
        }

        private sealed class ChunkSlot
        {
            public ChunkCoord Coord;
            public SlotState State;
            public StringId BiomeId;
            public StringId PayloadKey;
            public int Seed;
            public GameObject Instance;
            public Transform Root;
            public ChunkPayload Payload;
            public CancellationTokenSource Cts;

            /// <summary>Incremented on every release so late async continuations can detect reuse.</summary>
            public int Generation;
        }

        private const int UnloadHysteresisChunks = 1;
        private const int ActivationBatchSize = 4;

        private readonly Transform _chunkRoot;
        private readonly Transform _pooledRoot;
        private readonly ChunkInstancePool _pool;
        private readonly ChunkIndexMap _index = new ChunkIndexMap(512);

        private readonly List<ChunkSlot> _slots = new List<ChunkSlot>(128);
        private readonly Stack<int> _freeSlots = new Stack<int>(64);
        private readonly List<long> _loadQueue = new List<long>(256);
        private readonly List<int> _unloadScratch = new List<int>(64);

        private readonly Stopwatch _workTimer = new Stopwatch();

        private IWorldManifest _manifest;
        private IChunkPayloadProvider _payloads;
        private IEventBus _events;
        private IShaderVariantController _shaders;      // optional
        private IPerformanceDirector _director;         // optional
        private IMemoryDirector _memory;                // optional

        private PerformanceProfile _profile = PerformanceProfile.Fallback;
        private Transform _focus;
        private ChunkCoord _focusChunk;
        private bool _hasFocusChunk;
        private bool _ringDirty = true;

        private int _activeLoads;
        private int _loadCursor;
        private int _budgetFrame = -1;
        private double _budgetUsedMs;
        private bool _disposed;

        public int InitializationOrder => SystemOrder.World;

        public WorldStreamer(Transform chunkRoot, Transform pooledRoot, int maxPooledInstancesPerKey = 4)
        {
            _chunkRoot = chunkRoot != null
                ? chunkRoot
                : throw new ArgumentNullException(nameof(chunkRoot));
            _pooledRoot = pooledRoot != null
                ? pooledRoot
                : throw new ArgumentNullException(nameof(pooledRoot));

            _pool = new ChunkInstancePool(_pooledRoot, maxPooledInstancesPerKey);
        }

        // ---- IWorldStreamer ---------------------------------------------------------------

        public Transform Focus
        {
            get => _focus;
            set
            {
                if (ReferenceEquals(_focus, value)) return;
                _focus = value;
                _hasFocusChunk = false;
                _ringDirty = true;
            }
        }

        public ChunkCoord FocusChunk => _focusChunk;

        public int ResidentChunkCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _slots.Count; i++)
                {
                    if (_slots[i].State == SlotState.Resident) count++;
                }
                return count;
            }
        }

        public int PendingLoadCount => (_loadQueue.Count - _loadCursor) + _activeLoads;

        public bool TryGetChunk(ChunkCoord coord, out ChunkHandle handle)
        {
            if (_index.TryGetValue(coord.Key, out int slotIndex))
            {
                ChunkSlot slot = _slots[slotIndex];
                if (slot.State == SlotState.Resident)
                {
                    handle = new ChunkHandle(slot.Coord, slot.Root, slot.BiomeId, slot.Seed);
                    return true;
                }
            }

            handle = default;
            return false;
        }

        public void FlushAll()
        {
            _loadQueue.Clear();
            _loadCursor = 0;

            for (int i = 0; i < _slots.Count; i++)
            {
                if (_slots[i].State != SlotState.Free) ReleaseSlot(i);
            }

            _index.Clear();
            _hasFocusChunk = false;
            _ringDirty = true;
        }

        // ---- IMetaLoopSystem --------------------------------------------------------------

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            _manifest = services.Resolve<IWorldManifest>();
            _payloads = services.Resolve<IChunkPayloadProvider>();
            _events = services.Resolve<IEventBus>();

            // Optional collaborators: the streamer degrades cleanly without either of them.
            _shaders = services.TryResolve<IShaderVariantController>();
            _director = services.TryResolve<IPerformanceDirector>();
            _memory = services.TryResolve<IMemoryDirector>();
            _memory?.Register(this);

            if (_director != null)
            {
                _director.Register(this);   // Register() applies the current profile immediately
            }
            else
            {
                Debug.LogWarning("[MetaLoop] WorldStreamer running without a PerformanceDirector; " +
                                 "using fallback streaming budgets.");
            }
        }

        public void ApplyProfile(in PerformanceProfile profile)
        {
            int previousRadius = _profile.StreamingRadiusChunks;
            _profile = profile;

            if (previousRadius != profile.StreamingRadiusChunks) _ringDirty = true;
        }

        // ---- Tick -------------------------------------------------------------------------

        public void Tick(float deltaTime)
        {
            if (_disposed) return;

            ResetFrameBudget();

            if (_focus == null)
            {
                // Focus is legitimately null during loading screens and cutscenes. Not an error;
                // streaming simply idles and keeps whatever is already resident.
                return;
            }

            UpdateFocusChunk();

            if (_ringDirty)
            {
                EvaluateUnloads();
                RebuildLoadQueue();
                _ringDirty = false;
            }

            PumpLoadQueue();
        }

        private void UpdateFocusChunk()
        {
            ChunkCoord current = ChunkCoord.FromWorld(_focus.position, _manifest.ChunkSize);
            if (_hasFocusChunk && current == _focusChunk) return;

            ChunkCoord previous = _focusChunk;
            _focusChunk = current;
            _hasFocusChunk = true;
            _ringDirty = true;

            StringId biomeId = _manifest.TryGetChunk(current, out ChunkDescriptor descriptor)
                ? descriptor.BiomeId
                : StringId.None;

            // This is the procedural→narrative trigger: crossing a chunk boundary is what makes the
            // narrative assembler rebuild NPC dialogue context.
            _events.Publish(new FocusChunkChangedEvent(previous, current, biomeId));
        }

        private void EvaluateUnloads()
        {
            int unloadRadius = _profile.StreamingRadiusChunks + UnloadHysteresisChunks;

            _unloadScratch.Clear();
            for (int i = 0; i < _slots.Count; i++)
            {
                ChunkSlot slot = _slots[i];
                if (slot.State == SlotState.Free) continue;
                if (slot.Coord.RingDistanceTo(_focusChunk) <= unloadRadius) continue;

                _unloadScratch.Add(i);
            }

            // Two passes: mutating _index while scanning slots is legal here, but keeping the scan
            // read-only makes the invariant obvious and survives future edits.
            for (int i = 0; i < _unloadScratch.Count; i++)
            {
                ReleaseSlot(_unloadScratch[i]);
            }

            _unloadScratch.Clear();
        }

        private void RebuildLoadQueue()
        {
            _loadQueue.Clear();
            _loadCursor = 0;

            int radius = Mathf.Max(0, _profile.StreamingRadiusChunks);

            // Ring-by-ring outward walk gives distance ordering for free — no sort, no comparer,
            // no allocation. Nearest chunks are always requested first.
            for (int ring = 0; ring <= radius; ring++)
            {
                if (ring == 0)
                {
                    TryEnqueue(_focusChunk);
                    continue;
                }

                int min = -ring;
                int max = ring;

                for (int x = min; x <= max; x++)
                {
                    TryEnqueue(new ChunkCoord(_focusChunk.X + x, _focusChunk.Z + min));
                    TryEnqueue(new ChunkCoord(_focusChunk.X + x, _focusChunk.Z + max));
                }

                for (int z = min + 1; z <= max - 1; z++)
                {
                    TryEnqueue(new ChunkCoord(_focusChunk.X + min, _focusChunk.Z + z));
                    TryEnqueue(new ChunkCoord(_focusChunk.X + max, _focusChunk.Z + z));
                }
            }
        }

        private void TryEnqueue(ChunkCoord coord)
        {
            if (_index.ContainsKey(coord.Key)) return;   // already resident or in flight
            _loadQueue.Add(coord.Key);
        }

        private void PumpLoadQueue()
        {
            int maxConcurrent = Mathf.Max(1, _profile.MaxConcurrentChunkLoads);

            // Cursor instead of RemoveAt(0): the queue holds (2r+1)^2 entries and shifting it on
            // every dequeue is pure waste on the frame that matters most (a fresh ring rebuild).
            while (_activeLoads < maxConcurrent && _loadCursor < _loadQueue.Count && HasStreamingBudget())
            {
                long key = _loadQueue[_loadCursor++];

                var coord = ChunkCoord.FromKey(key);

                // The queue was built against a previous focus; re-validate before spending on it.
                if (coord.RingDistanceTo(_focusChunk) > _profile.StreamingRadiusChunks) continue;
                if (_index.ContainsKey(key)) continue;

                if (!_manifest.TryGetChunk(coord, out ChunkDescriptor descriptor) || !descriptor.IsValid)
                {
                    continue;   // outside the authored world; legitimately nothing to stream
                }

                BeginLoad(descriptor);
            }
        }

        private void BeginLoad(ChunkDescriptor descriptor)
        {
            int slotIndex = AcquireSlot();
            ChunkSlot slot = _slots[slotIndex];

            slot.Coord = descriptor.Coord;
            slot.State = SlotState.Loading;
            slot.BiomeId = descriptor.BiomeId;
            slot.PayloadKey = descriptor.PayloadKey;
            slot.Seed = descriptor.Seed;
            slot.Cts = new CancellationTokenSource();

            _index.Set(descriptor.Coord.Key, slotIndex);
            _activeLoads++;

            Yielder.Forget(LoadChunkAsync(descriptor, slotIndex, slot.Generation, slot.Cts.Token));
        }

        private async GameTask LoadChunkAsync(ChunkDescriptor descriptor, int slotIndex, int generation,
            CancellationToken ct)
        {
            ChunkPayload payload = default;
            bool payloadOwned = false;

            try
            {
                payload = await _payloads.LoadAsync(descriptor, ct);
                payloadOwned = payload.IsValid;

                ct.ThrowIfCancellationRequested();

                if (!payload.IsValid)
                {
                    // The provider already logged the reason. Free the slot so the coord can be
                    // retried if the player comes back.
                    return;
                }

                ChunkSlot slot = _slots[slotIndex];
                if (slot.Generation != generation)
                {
                    // Slot was recycled while we were loading — the chunk is no longer wanted.
                    return;
                }

                // Wait for a frame with streaming budget left before touching the scene graph.
                while (!HasStreamingBudget())
                {
                    await Yielder.NextFrame(ct);
                    if (_slots[slotIndex].Generation != generation) return;
                }

                _workTimer.Restart();

                Vector3 localPosition = descriptor.Coord.ToWorldMin(_manifest.ChunkSize);
                GameObject instance = _pool.Rent(descriptor.PayloadKey.Value, payload.Prefab, localPosition, _chunkRoot);

                if (instance == null)
                {
                    ChargeBudget(_workTimer.Elapsed.TotalMilliseconds);
                    return;
                }

                slot.Instance = instance;
                slot.Root = instance.transform;
                slot.Payload = payload;
                slot.State = SlotState.Activating;
                payloadOwned = false;   // ownership transferred to the slot

                // Rewrite materials to the GPU tier BEFORE anything renders, so the frame the chunk
                // appears is never the frame a new shader variant compiles.
                _shaders?.ApplyToHierarchy(slot.Root);

                ChargeBudget(_workTimer.Elapsed.TotalMilliseconds);

                await ActivateBudgetedAsync(slotIndex, generation, ct);

                if (_slots[slotIndex].Generation != generation) return;

                slot.State = SlotState.Resident;
                _events.Publish(new ChunkLoadedEvent(slot.Coord, slot.BiomeId, slot.Seed, slot.Root));
            }
            catch (OperationCanceledException)
            {
                // Normal: the player moved away mid-load.
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MetaLoop] Chunk {descriptor.Coord} failed to stream.");
                Debug.LogException(ex);
            }
            finally
            {
                _activeLoads--;

                if (payloadOwned) _payloads.Release(in payload);

                // Release the slot only if it is still ours AND never became resident.
                if (slotIndex < _slots.Count)
                {
                    ChunkSlot slot = _slots[slotIndex];
                    if (slot.Generation == generation && slot.State != SlotState.Resident)
                    {
                        ReleaseSlot(slotIndex);
                    }
                }
            }
        }

        /// <summary>
        /// Enables the chunk's top-level children in budgeted batches. Each SetActive fires that
        /// subtree's Awake/OnEnable, which is where the real per-chunk cost lives.
        /// </summary>
        private async GameTask ActivateBudgetedAsync(int slotIndex, int generation, CancellationToken ct)
        {
            ChunkSlot slot = _slots[slotIndex];
            Transform root = slot.Root;
            if (root == null) return;

            int childCount = root.childCount;

            for (int i = 0; i < childCount;)
            {
                if (!HasStreamingBudget())
                {
                    await Yielder.NextFrame(ct);
                    if (_slots[slotIndex].Generation != generation) return;

                    root = _slots[slotIndex].Root;
                    if (root == null) return;
                    continue;
                }

                _workTimer.Restart();

                int end = Mathf.Min(i + ActivationBatchSize, childCount);
                for (; i < end; i++)
                {
                    Transform child = root.GetChild(i);
                    if (!child.gameObject.activeSelf) child.gameObject.SetActive(true);
                }

                ChargeBudget(_workTimer.Elapsed.TotalMilliseconds);
            }

            if (slot.Instance != null && !slot.Instance.activeSelf) slot.Instance.SetActive(true);
        }

        // ---- Slots ------------------------------------------------------------------------

        private int AcquireSlot()
        {
            if (_freeSlots.Count > 0)
            {
                int reused = _freeSlots.Pop();
                return reused;
            }

            _slots.Add(new ChunkSlot { Generation = 1 });
            return _slots.Count - 1;
        }

        private void ReleaseSlot(int slotIndex)
        {
            ChunkSlot slot = _slots[slotIndex];
            if (slot.State == SlotState.Free) return;

            if (slot.State == SlotState.Resident && slot.Root != null)
            {
                // Announce BEFORE teardown so subscribers can unparent whatever they added.
                _events.Publish(new ChunkUnloadingEvent(slot.Coord, slot.BiomeId, slot.Root));
            }

            if (slot.Cts != null)
            {
                // Cancel then dispose: an undisposed CTS with a registered callback is a genuine
                // managed leak, and at streaming rates it is thousands per session.
                try { slot.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
                slot.Cts.Dispose();
                slot.Cts = null;
            }

            if (slot.Instance != null)
            {
                _pool.Return(slot.PayloadKey.Value, slot.Instance);
            }

            if (slot.Payload.IsValid)
            {
                _payloads.Release(in slot.Payload);
            }

            _index.Remove(slot.Coord.Key);

            slot.State = SlotState.Free;
            slot.Instance = null;
            slot.Root = null;
            slot.Payload = default;
            slot.BiomeId = StringId.None;
            slot.PayloadKey = StringId.None;
            slot.Seed = 0;

            unchecked { slot.Generation++; }
            if (slot.Generation == 0) slot.Generation = 1;   // 0 is reserved for "never used"

            _freeSlots.Push(slotIndex);
        }

        // ---- Frame budget -----------------------------------------------------------------

        private void ResetFrameBudget()
        {
            int frame = Time.frameCount;
            if (_budgetFrame == frame) return;

            _budgetFrame = frame;
            _budgetUsedMs = 0d;
        }

        private bool HasStreamingBudget()
        {
            // Async continuations resume after Tick within the same frame, so re-check the frame
            // stamp here rather than trusting Tick to have run first.
            int frame = Time.frameCount;
            if (_budgetFrame != frame)
            {
                _budgetFrame = frame;
                _budgetUsedMs = 0d;
            }

            return _budgetUsedMs < _profile.StreamingBudgetMs;
        }

        private void ChargeBudget(double milliseconds) => _budgetUsedMs += milliseconds;


        // ---- IMemoryTrimmable ---------------------------------------------------------------

        /// <summary>Trimmed after the free caches: rebuilding a chunk hierarchy costs an Instantiate.</summary>
        public int TrimPriority => 20;

        public string TrimLabel => "chunk pool";

        public int Trim(MemoryTrimLevel level)
        {
            // Soft keeps one hierarchy per payload key, so backtracking one chunk is still free.
            // Hard and Critical give everything back and accept the re-instantiate cost.
            int keepPerKey = level == MemoryTrimLevel.Soft ? 1 : 0;
            return _pool.Trim(keepPerKey);
        }

        // ---- Teardown ---------------------------------------------------------------------

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _director?.Unregister(this);
            _memory?.Unregister(this);
            _memory = null;

            FlushAll();
            _pool.Dispose();

            _slots.Clear();
            _freeSlots.Clear();
            _loadQueue.Clear();

            _manifest = null;
            _payloads = null;
            _events = null;
            _shaders = null;
            _director = null;
            _focus = null;
        }
    }
}
