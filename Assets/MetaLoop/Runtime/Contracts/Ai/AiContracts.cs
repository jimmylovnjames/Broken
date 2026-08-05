using System;

namespace MetaLoop.Contracts.Ai
{
    /// <summary>
    /// An agent whose logic is driven by the scheduler rather than by its own Update().
    ///
    /// The whole point: 400 MonoBehaviour.Update calls cost more in engine-side marshalling than the
    /// AI itself, and they cannot be throttled when the device gets hot. Agents implement this,
    /// register once, and get ticked at whatever rate the PerformanceDirector currently allows.
    /// </summary>
    public interface IAiAgent
    {
        /// <summary>
        /// Skipped agents still count against the round-robin, so an agent that flickers this flag
        /// does not distort other agents' cadence.
        /// </summary>
        bool IsAiEnabled { get; }

        /// <summary>
        /// <paramref name="deltaTime"/> is the time since THIS agent was last ticked, not the frame
        /// delta — agents must integrate against it or they will move at the wrong speed whenever
        /// the tick rate changes.
        /// </summary>
        void AiTick(float deltaTime);
    }

    /// <summary>Opaque registration handle. Default value is safe to unregister.</summary>
    public readonly struct AiAgentHandle : IEquatable<AiAgentHandle>
    {
        public readonly int Index;
        public readonly int Generation;

        public AiAgentHandle(int index, int generation)
        {
            Index = index;
            Generation = generation;
        }

        public bool IsValid => Generation != 0;

        public bool Equals(AiAgentHandle other) => Index == other.Index && Generation == other.Generation;
        public override bool Equals(object obj) => obj is AiAgentHandle other && Equals(other);
        public override int GetHashCode() => (Index * 397) ^ Generation;
    }

    /// <summary>
    /// Round-robin bucketed tick scheduler. Agents are spread across N frames so per-frame cost is
    /// flat; N is derived from the active profile's AiTickHz and the current frame rate.
    /// </summary>
    public interface IAiTickScheduler
    {
        int RegisteredAgentCount { get; }

        /// <summary>Frames a full sweep currently takes.</summary>
        int BucketCount { get; }

        /// <summary>Agents actually ticked on the previous frame. Diagnostics/telemetry.</summary>
        int LastFrameTickCount { get; }

        AiAgentHandle Register(IAiAgent agent);

        /// <summary>Idempotent; a stale or default handle is ignored rather than throwing.</summary>
        void Unregister(AiAgentHandle handle);
    }
}
