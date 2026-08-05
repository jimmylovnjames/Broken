using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Narrative;
using MetaLoop.Contracts.World;
using UnityEngine;

namespace MetaLoop.Gameplay.Narrative
{
    /// <summary>
    /// THE procedural→narrative coupling point.
    ///
    /// Sceelix biome metadata reaches NPC dialogue through exactly one path: the streamer publishes
    /// <see cref="FocusChunkChangedEvent"/>, this assembler reads the biome the player is standing
    /// in straight out of the baked manifest, folds in volatile world state, and pushes the result
    /// into every registered <see cref="IDialogueContextSink"/>. There is no second path and no
    /// parallel copy of biome semantics anywhere in the codebase — if a Sceelix graph retunes a
    /// biome's hostility, the dialogue shifts on the next bake with no narrative-side edit.
    ///
    /// Push discipline:
    ///   * Rebuilt at most <see cref="RebuildHz"/> times per second, not per frame.
    ///   * Diffed before pushing (<see cref="NarrativeContext.Equals"/> uses epsilons, so float
    ///     jitter in the ambient state does not spam the dialogue engine).
    ///   * Version-stamped so a sink can reject an out-of-order push.
    /// </summary>
    public sealed class NarrativeContextAssembler : INarrativeContextSource, IMetaLoopSystem, ITickable
    {
        private const float RebuildHz = 4f;

        private readonly List<IDialogueContextSink> _sinks = new List<IDialogueContextSink>(4);

        private IWorldManifest _manifest;
        private IWorldStreamer _streamer;
        private IEventBus _events;
        private IAmbientWorldState _ambient;      // optional
        private IDisposable _focusSubscription;

        private NarrativeContext _context;
        private ChunkCoord _currentChunk;
        private bool _hasChunk;
        private float _rebuildAccumulator;
        private bool _dirty = true;
        private bool _disposed;

        public int InitializationOrder => SystemOrder.Narrative;

        /// <param name="sinks">
        /// Dialogue backends. Multiple is legitimate — a Baseline sink plus a debug overlay sink
        /// is the normal development configuration.
        /// </param>
        public NarrativeContextAssembler(IEnumerable<IDialogueContextSink> sinks)
        {
            if (sinks == null) return;

            foreach (IDialogueContextSink sink in sinks)
            {
                if (sink != null) _sinks.Add(sink);
            }
        }

        public ref readonly NarrativeContext Current => ref _context;

        public void Invalidate() => _dirty = true;

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            _manifest = services.Resolve<IWorldManifest>();
            _events = services.Resolve<IEventBus>();
            _streamer = services.TryResolve<IWorldStreamer>();
            _ambient = services.TryResolve<IAmbientWorldState>();

            if (_ambient == null)
            {
                Debug.Log("[MetaLoop] No IAmbientWorldState registered; narrative context will omit " +
                          "time-of-day, weather and combat axes.");
            }

            // Held explicitly rather than in a bag: this system's lifetime is the dispatcher's, and
            // an undisposed subscription here would pin the whole narrative graph.
            _focusSubscription = _events.Subscribe<FocusChunkChangedEvent>(OnFocusChunkChanged);

            if (_sinks.Count == 0)
            {
                Debug.LogWarning("[MetaLoop] NarrativeContextAssembler has no dialogue sinks; " +
                                 "procedural context will be computed and discarded.");
            }
        }

        private void OnFocusChunkChanged(in FocusChunkChangedEvent evt)
        {
            _currentChunk = evt.Current;
            _hasChunk = true;
            _dirty = true;   // rebuild on the next tick, not inside the publish call
        }

        public void Tick(float deltaTime)
        {
            if (_disposed) return;

            _rebuildAccumulator += deltaTime;
            if (_rebuildAccumulator < 1f / RebuildHz) return;
            _rebuildAccumulator = 0f;

            // Ambient state drifts continuously, so rebuild on the timer even when no chunk changed.
            if (!_dirty && _ambient == null) return;
            _dirty = false;

            if (!_hasChunk)
            {
                if (_streamer == null) return;
                _currentChunk = _streamer.FocusChunk;
                _hasChunk = true;
            }

            NarrativeContext rebuilt = Build(_currentChunk);

            if (rebuilt.Equals(_context)) return;

            rebuilt.Version = _context.Version + 1;
            _context = rebuilt;

            PushToSinks();
            _events.Publish(new NarrativeContextChangedEvent(in _context));
        }

        private NarrativeContext Build(ChunkCoord chunk)
        {
            var context = new NarrativeContext { PlayerChunk = chunk };

            if (_manifest.TryGetChunk(chunk, out ChunkDescriptor descriptor))
            {
                context.LocalDanger = descriptor.DangerRating;
                context.LandmarkTier = descriptor.LandmarkTier;

                if (_manifest.TryGetBiome(descriptor.BiomeId, out BiomeMetadata biome))
                {
                    // Straight copy. No reinterpretation, no narrative-side tuning curve — a second
                    // curve here is exactly how procedural and narrative drift apart over a project.
                    context.BiomeId = biome.Id;
                    context.ClimateId = biome.ClimateId;
                    context.DominantFactionId = biome.DominantFactionId;
                    context.NarrativeToneId = biome.NarrativeToneId;
                    context.Hostility = biome.Hostility;
                    context.Civilization = biome.Civilization;
                    context.Corruption = biome.Corruption;
                    context.Aridity = biome.Aridity;
                    context.Elevation = biome.Elevation;
                }
                else
                {
                    Debug.LogWarning($"[MetaLoop] Chunk {chunk} references biome " +
                                     $"'{descriptor.BiomeId}' which is not in the manifest.");
                }
            }

            if (_ambient != null)
            {
                context.TimeOfDay01 = Mathf.Repeat(_ambient.TimeOfDay01, 1f);
                context.WeatherId = _ambient.WeatherId;
                context.PlayerInCombat = _ambient.PlayerInCombat;
            }

            return context;
        }

        private void PushToSinks()
        {
            for (int i = 0; i < _sinks.Count; i++)
            {
                IDialogueContextSink sink = _sinks[i];
                if (sink == null || !sink.IsReady) continue;

                try
                {
                    sink.PushContext(in _context);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[MetaLoop] Dialogue sink '{sink.Name}' threw on context push.");
                    Debug.LogException(ex);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _focusSubscription?.Dispose();
            _focusSubscription = null;

            _sinks.Clear();
            _manifest = null;
            _streamer = null;
            _events = null;
            _ambient = null;
        }
    }
}
