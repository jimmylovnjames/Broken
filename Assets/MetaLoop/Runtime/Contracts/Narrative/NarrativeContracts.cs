using System;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.World;

namespace MetaLoop.Contracts.Narrative
{
    /// <summary>
    /// The procedural→narrative payload. Every field originates in baked Sceelix metadata or in
    /// observable world state; nothing here is authored twice.
    ///
    /// Deliberately a flat, blittable struct: it is diffed every time the player crosses a chunk
    /// boundary and pushed into the dialogue engine, so it must not allocate.
    /// </summary>
    public struct NarrativeContext : IEquatable<NarrativeContext>
    {
        // --- Identity (straight from BiomeMetadata) ---
        public StringId BiomeId;
        public StringId ClimateId;
        public StringId DominantFactionId;
        public StringId NarrativeToneId;

        // --- Continuous world axes, 0..1 ---
        public float Hostility;
        public float Civilization;
        public float Corruption;
        public float Aridity;
        public float Elevation;

        // --- Local chunk state ---
        public ChunkCoord PlayerChunk;
        public float LocalDanger;
        public byte LandmarkTier;

        // --- Volatile world state ---
        public float TimeOfDay01;
        public StringId WeatherId;
        public bool PlayerInCombat;

        /// <summary>Monotonic; lets sinks cheaply reject out-of-order pushes.</summary>
        public int Version;

        /// <summary>
        /// Coarse threat bucket derived from the continuous axes. Dialogue authors write against
        /// buckets, systems reason with floats — this keeps both honest.
        /// </summary>
        public int ThreatBucket
        {
            get
            {
                float threat = (Hostility * 0.6f) + (LocalDanger * 0.4f) + (PlayerInCombat ? 0.25f : 0f);
                if (threat < 0.2f) return 0;
                if (threat < 0.45f) return 1;
                if (threat < 0.7f) return 2;
                return 3;
            }
        }

        /// <summary>Version is excluded — two contexts are equal if their *semantics* are equal.</summary>
        public bool Equals(NarrativeContext other)
        {
            return BiomeId == other.BiomeId
                   && ClimateId == other.ClimateId
                   && DominantFactionId == other.DominantFactionId
                   && NarrativeToneId == other.NarrativeToneId
                   && WeatherId == other.WeatherId
                   && PlayerChunk == other.PlayerChunk
                   && LandmarkTier == other.LandmarkTier
                   && PlayerInCombat == other.PlayerInCombat
                   && NearlyEqual(Hostility, other.Hostility)
                   && NearlyEqual(Civilization, other.Civilization)
                   && NearlyEqual(Corruption, other.Corruption)
                   && NearlyEqual(Aridity, other.Aridity)
                   && NearlyEqual(Elevation, other.Elevation)
                   && NearlyEqual(LocalDanger, other.LocalDanger)
                   && NearlyEqual(TimeOfDay01, other.TimeOfDay01, 0.02f);
        }

        private static bool NearlyEqual(float a, float b, float epsilon = 0.01f)
            => (a > b ? a - b : b - a) <= epsilon;

        public override bool Equals(object obj) => obj is NarrativeContext other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = BiomeId.Value;
                hash = (hash * 397) ^ DominantFactionId.Value;
                hash = (hash * 397) ^ PlayerChunk.GetHashCode();
                hash = (hash * 397) ^ LandmarkTier;
                return hash;
            }
        }
    }

    /// <summary>
    /// Produces the current narrative context. One implementation (NarrativeContextAssembler) owns
    /// the world→narrative translation; anything that wants context reads it from here rather than
    /// re-deriving it from biome data.
    /// </summary>
    public interface INarrativeContextSource
    {
        ref readonly NarrativeContext Current { get; }

        /// <summary>Forces a rebuild + push on the next tick, e.g. after a scripted world change.</summary>
        void Invalidate();
    }

    /// <summary>
    /// Adapter seam onto Baseline Engine's NPC dialogue context.
    ///
    /// ASSUMPTION: Baseline's public API is not vendored in this repository, so this interface
    /// defines the contract MetaLoop guarantees and <c>BaselineDialogueContextSink</c> is the single
    /// file that must be bound to the real SDK. No Baseline type names are invented anywhere else.
    /// </summary>
    public interface IDialogueContextSink
    {
        string Name { get; }

        /// <summary>False while the dialogue backend is still starting up; pushes are dropped.</summary>
        bool IsReady { get; }

        /// <summary>
        /// Called only when the context actually changed (the assembler diffs first). Implementations
        /// must be non-blocking — this runs on the main thread inside the gameplay tick.
        /// </summary>
        void PushContext(in NarrativeContext context);
    }

    /// <summary>
    /// Volatile world state the assembler folds into narrative context. Kept separate from biome
    /// data because it changes continuously and comes from gameplay, not from the bake.
    ///
    /// Projects supply their own implementation over whatever day/night and weather systems they
    /// already have. When none is registered the assembler simply omits these axes.
    /// </summary>
    public interface IAmbientWorldState
    {
        /// <summary>0 = midnight, 0.5 = noon.</summary>
        float TimeOfDay01 { get; }

        StringId WeatherId { get; }

        bool PlayerInCombat { get; }
    }

    public readonly struct NarrativeContextChangedEvent
    {
        public readonly NarrativeContext Context;
        public NarrativeContextChangedEvent(in NarrativeContext context) => Context = context;
    }
}
