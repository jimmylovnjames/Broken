using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Ai;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Narrative;
using MetaLoop.Contracts.Performance;
using MetaLoop.Contracts.World;
using MetaLoop.Core;

namespace MetaLoop.Tests
{
    /// <summary>
    /// Scripted time base for the performance governor. The governor's entire value is behaviour
    /// over minutes; with a real clock those tests would take minutes to run and nobody would run
    /// them. Here 30 simulated minutes cost a few milliseconds.
    /// </summary>
    internal sealed class ManualClock
    {
        /// <summary>Seconds per tick. 1/60 keeps frame-time pressure at zero unless a test wants it.</summary>
        public float Delta = 1f / 60f;

        public float Elapsed { get; private set; }

        public float Next()
        {
            Elapsed += Delta;
            return Delta;
        }
    }

    internal sealed class ScriptedThermalProvider : IThermalProvider
    {
        public string Name => "Scripted";
        public bool IsAvailable { get; set; } = true;
        public ThermalSample Current { get; set; } = ThermalSample.Unknown;
        public int PollCount { get; private set; }

        public void Set(ThermalSeverity severity, float headroom = float.NaN, bool authoritative = true)
            => Current = new ThermalSample(severity, headroom, authoritative);

        public void Poll(float unscaledDeltaTime) => PollCount++;

        public void Dispose() { }
    }

    internal sealed class RecordingScalable : IPerformanceScalable
    {
        public readonly List<PerformanceTier> AppliedTiers = new List<PerformanceTier>();
        public PerformanceProfile Last { get; private set; }

        public void ApplyProfile(in PerformanceProfile profile)
        {
            Last = profile;
            AppliedTiers.Add(profile.Tier);
        }
    }

    internal sealed class ThrowingScalable : IPerformanceScalable
    {
        public int Calls { get; private set; }

        public void ApplyProfile(in PerformanceProfile profile)
        {
            Calls++;
            throw new InvalidOperationException("scalable blew up");
        }
    }

    internal sealed class FakeWorldManifest : IWorldManifest
    {
        private readonly Dictionary<int, BiomeMetadata> _biomes = new Dictionary<int, BiomeMetadata>();
        private readonly Dictionary<long, ChunkDescriptor> _chunks = new Dictionary<long, ChunkDescriptor>();

        public int WorldSeed { get; set; } = 20260805;
        public float ChunkSize { get; set; } = 128f;
        public int BakeVersion { get; set; } = 1;
        public int ChunkCount => _chunks.Count;

        /// <summary>When set, unmapped coords are synthesized instead of missing.</summary>
        public Func<ChunkCoord, ChunkDescriptor> Synthesizer;

        public void AddBiome(BiomeMetadata biome) => _biomes[biome.Id.Value] = biome;

        public void AddChunk(ChunkDescriptor descriptor) => _chunks[descriptor.Coord.Key] = descriptor;

        public bool TryGetChunk(ChunkCoord coord, out ChunkDescriptor descriptor)
        {
            if (_chunks.TryGetValue(coord.Key, out descriptor)) return true;

            if (Synthesizer != null)
            {
                descriptor = Synthesizer(coord);
                return true;
            }

            descriptor = default;
            return false;
        }

        public bool TryGetBiome(StringId biomeId, out BiomeMetadata biome)
            => _biomes.TryGetValue(biomeId.Value, out biome);
    }

    internal sealed class StubAiAgent : IAiAgent
    {
        public bool IsAiEnabled { get; set; } = true;
        public int TickCount { get; private set; }
        public float LastDelta { get; private set; }
        public float TotalDelta { get; private set; }
        public bool ThrowOnTick { get; set; }

        public void AiTick(float deltaTime)
        {
            TickCount++;
            LastDelta = deltaTime;
            TotalDelta += deltaTime;

            if (ThrowOnTick) throw new InvalidOperationException("agent blew up");
        }
    }

    internal sealed class RecordingDialogueSink : IDialogueContextSink
    {
        public readonly List<NarrativeContext> Pushes = new List<NarrativeContext>();

        public string Name => "Recording";
        public bool IsReady { get; set; } = true;

        public void PushContext(in NarrativeContext context) => Pushes.Add(context);
    }

    /// <summary>Builds a minimal but real dispatcher-backed resolver for systems under test.</summary>
    internal static class TestServices
    {
        public static ServiceRegistry Create(out EventBus bus)
        {
            var registry = new ServiceRegistry();
            bus = new EventBus();
            registry.Register<IEventBus>(bus);
            return registry;
        }
    }
}
