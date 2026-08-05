using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Ai;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Bucketed round-robin AI scheduler — the single largest CPU lever the thermal governor has.
    ///
    /// The problem it solves: N agents each running <c>MonoBehaviour.Update</c> costs N native→managed
    /// transitions per frame before any AI logic executes, the cost is unthrottleable, and it scales
    /// with population rather than with what the player can perceive. Here, agents are partitioned
    /// into <see cref="BucketCount"/> buckets and one bucket runs per frame, so per-frame cost is
    /// flat and the sweep rate is a knob the governor turns.
    ///
    /// Two guarantees that matter for correctness:
    ///   * Agents receive the time since THEIR last tick, not the frame delta. An agent that
    ///     integrates against the frame delta will move at 1/BucketCount speed the moment the
    ///     device gets hot — a bug that reliably survives to production because it only appears
    ///     under thermal load.
    ///   * Bucket count is raised when population would exceed the per-frame cap, rather than
    ///     truncating the bucket. Truncation starves whichever agents sort late, permanently.
    /// </summary>
    public sealed class AiTickScheduler : IAiTickScheduler, IMetaLoopSystem, ITickable, IPerformanceScalable
    {
        private const int MaxBuckets = 30;

        private IAiAgent[] _agents = new IAiAgent[64];
        private int[] _generations = new int[64];
        private float[] _lastTickTime = new float[64];
        private readonly Stack<int> _freeSlots = new Stack<int>(32);

        private int _highWater;        // slots ever used; iteration bound
        private int _liveCount;
        private int _nextGeneration = 1;

        private IPerformanceDirector _director;

        private int _targetHz = 5;
        private int _maxAgentsPerFrame = 12;
        private int _targetFrameRate = 30;
        private int _bucketCount = 1;
        private int _frameCounter;
        private float _clock;
        private bool _disposed;

        public int InitializationOrder => SystemOrder.Ai;

        public int RegisteredAgentCount => _liveCount;
        public int BucketCount => _bucketCount;
        public int LastFrameTickCount { get; private set; }

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            _director = services.TryResolve<IPerformanceDirector>();
            _director?.Register(this);   // Register applies the current profile immediately
        }

        public void ApplyProfile(in PerformanceProfile profile)
        {
            _targetHz = Mathf.Max(1, profile.AiTickHz);
            _maxAgentsPerFrame = Mathf.Max(1, profile.MaxAgentsPerFrame);

            // Take the frame rate from the profile we were just handed. Reading it back off the
            // director instead means the bucket count is computed from a different profile than the
            // one being applied — and is silently wrong (a hardcoded 30) whenever no director is
            // registered at all.
            _targetFrameRate = Mathf.Max(15, profile.TargetFrameRate > 0 ? profile.TargetFrameRate : 30);

            RecomputeBuckets();
        }

        public AiAgentHandle Register(IAiAgent agent)
        {
            if (agent == null) throw new ArgumentNullException(nameof(agent));
            if (_disposed) return default;

            int slot;
            if (_freeSlots.Count > 0)
            {
                slot = _freeSlots.Pop();
            }
            else
            {
                slot = _highWater;
                if (slot >= _agents.Length) Grow();
                _highWater++;
            }

            int generation = _nextGeneration++;
            if (_nextGeneration == 0) _nextGeneration = 1;   // 0 marks an invalid handle

            _agents[slot] = agent;
            _generations[slot] = generation;
            _lastTickTime[slot] = _clock;
            _liveCount++;

            RecomputeBuckets();
            return new AiAgentHandle(slot, generation);
        }

        public void Unregister(AiAgentHandle handle)
        {
            if (!handle.IsValid) return;
            if (handle.Index < 0 || handle.Index >= _highWater) return;

            // Generation check: an agent destroyed and a new one registered into the same slot must
            // not be unregistered by the dead agent's stale handle.
            if (_generations[handle.Index] != handle.Generation) return;

            _agents[handle.Index] = null;
            _generations[handle.Index] = 0;
            _liveCount--;
            _freeSlots.Push(handle.Index);

            RecomputeBuckets();
        }

        public void Tick(float deltaTime)
        {
            if (_disposed || _liveCount == 0) return;

            _clock += deltaTime;

            int buckets = _bucketCount;
            int bucket = _frameCounter % buckets;
            _frameCounter++;
            if (_frameCounter >= int.MaxValue - 1) _frameCounter = 0;

            int ticked = 0;

            for (int i = bucket; i < _highWater; i += buckets)
            {
                IAiAgent agent = _agents[i];
                if (agent == null) continue;

                float agentDelta = _clock - _lastTickTime[i];
                _lastTickTime[i] = _clock;

                if (!agent.IsAiEnabled) continue;

                try
                {
                    agent.AiTick(agentDelta);
                }
                catch (Exception ex)
                {
                    // Drop the agent rather than let it throw every sweep for the rest of the session.
                    Debug.LogError($"[MetaLoop] AI agent '{agent.GetType().Name}' threw and was unscheduled.");
                    Debug.LogException(ex);
                    _agents[i] = null;
                    _generations[i] = 0;
                    _liveCount--;
                    _freeSlots.Push(i);
                    continue;
                }

                ticked++;
            }

            LastFrameTickCount = ticked;
        }

        private void RecomputeBuckets()
        {
            // Buckets needed to hit the target sweep rate at the profile's frame rate...
            int desired = Mathf.Clamp(Mathf.CeilToInt(_targetFrameRate / (float)_targetHz), 1, MaxBuckets);

            // ...raised if that would put more than the per-frame cap in a single bucket.
            if (_liveCount > 0)
            {
                int requiredForCap = Mathf.CeilToInt(_liveCount / (float)_maxAgentsPerFrame);
                if (requiredForCap > desired) desired = Mathf.Min(requiredForCap, MaxBuckets);
            }

            _bucketCount = Mathf.Max(1, desired);
        }

        private void Grow()
        {
            int capacity = _agents.Length * 2;
            Array.Resize(ref _agents, capacity);
            Array.Resize(ref _generations, capacity);
            Array.Resize(ref _lastTickTime, capacity);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _director?.Unregister(this);
            _director = null;

            Array.Clear(_agents, 0, _agents.Length);
            Array.Clear(_generations, 0, _generations.Length);
            _freeSlots.Clear();
            _liveCount = 0;
            _highWater = 0;
        }
    }
}
