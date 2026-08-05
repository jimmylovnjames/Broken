using System.Text;
using MetaLoop.Contracts.Ai;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Narrative;
using MetaLoop.Contracts.Performance;
using MetaLoop.Contracts.Rendering;
using MetaLoop.Contracts.World;
using MetaLoop.Core;
using UnityEngine;

namespace MetaLoop.Samples
{
    /// <summary>
    /// On-screen readout of every governed quantity. This is the instrument panel for the first
    /// device session — the numbers in docs/RISKS.md are not measurable by watching the game.
    ///
    /// It is careful not to distort what it measures. The text is rebuilt at
    /// <see cref="RefreshHz"/>, not per frame, into a reused <see cref="StringBuilder"/>; an overlay
    /// that allocates a fresh string every frame is a GC source large enough to invalidate the
    /// GC.Alloc reading it exists to help you take.
    ///
    /// OnGUI is not free either. Use it for bring-up and profiling passes, not for a shipping HUD.
    /// </summary>
    public sealed class MetaLoopDiagnosticsOverlay : MetaLoopBehaviour
    {
        private const float RefreshHz = 4f;

        [SerializeField] private bool _visible = true;
        [SerializeField] private KeyCode _toggleKey = KeyCode.F1;
        [SerializeField] private int _fontSize = 14;

        private readonly StringBuilder _builder = new StringBuilder(1024);

        private IPerformanceDirector _director;
        private IWorldStreamer _streamer;
        private IAiTickScheduler _aiScheduler;
        private IShaderVariantController _shaders;
        private INarrativeContextSource _narrative;
        private IMemoryDirector _memory;

        private GUIStyle _style;
        private string _cached = "MetaLoop: waiting for services…";
        private float _refreshTimer;
        private float _smoothedFrameMs;

        protected override void OnMetaLoopReady(IServiceResolver services)
        {
            _director = services.TryResolve<IPerformanceDirector>();
            _streamer = services.TryResolve<IWorldStreamer>();
            _aiScheduler = services.TryResolve<IAiTickScheduler>();
            _shaders = services.TryResolve<IShaderVariantController>();
            _narrative = services.TryResolve<INarrativeContextSource>();
            _memory = services.TryResolve<IMemoryDirector>();
        }

        private void Update()
        {
            if (Input.GetKeyDown(_toggleKey)) _visible = !_visible;

            float frameMs = Time.unscaledDeltaTime * 1000f;
            _smoothedFrameMs = _smoothedFrameMs <= 0f
                ? frameMs
                : Mathf.Lerp(_smoothedFrameMs, frameMs, 0.1f);

            if (!_visible || !IsMetaLoopReady) return;

            _refreshTimer += Time.unscaledDeltaTime;
            if (_refreshTimer < 1f / RefreshHz) return;
            _refreshTimer = 0f;

            Rebuild();
        }

        private void Rebuild()
        {
            _builder.Clear();

            _builder.Append("FRAME  ").Append(_smoothedFrameMs.ToString("0.0")).Append(" ms  (")
                    .Append((1000f / Mathf.Max(0.01f, _smoothedFrameMs)).ToString("0")).Append(" fps)")
                    .Append("   target ").Append(Application.targetFrameRate).Append('\n');

            if (_shaders != null)
            {
                GpuProfile gpu = _shaders.Gpu;
                _builder.Append("GPU    ").Append(gpu.Tier).Append("  ").Append(gpu.DeviceName)
                        .Append("  vram ").Append(gpu.GraphicsMemoryMb).Append("MB")
                        .Append("  ram ").Append(gpu.SystemMemoryMb).Append("MB\n");
            }

            if (_director != null)
            {
                ThermalSample sample = _director.LastThermalSample;
                ref readonly PerformanceProfile profile = ref _director.CurrentProfile;

                _builder.Append("TIER   ").Append(_director.CurrentTier)
                        .Append("   pressure ").Append(_director.ThermalPressure01.ToString("0.00"))
                        .Append("   thermal ").Append(sample.Severity)
                        .Append(sample.IsAuthoritative ? " (os)" : " (heuristic)");

                if (sample.HasHeadroom)
                {
                    _builder.Append("   headroom ").Append(sample.Headroom.ToString("0.00"));
                }

                _builder.Append('\n');

                _builder.Append("SCALE  lod ").Append(profile.LodBias.ToString("0.0"))
                        .Append("/max ").Append(profile.MaximumLodLevel)
                        .Append("   shadow ").Append(profile.ShadowsEnabled ? profile.ShadowDistance.ToString("0") : "off")
                        .Append("   mip ").Append(profile.TextureMipmapLimit)
                        .Append("   rscale ").Append(profile.RenderScale.ToString("0.00"))
                        .Append("   upload ").Append(profile.AsyncUploadTimeSliceMs).Append("ms\n");
            }

            if (_streamer != null)
            {
                _builder.Append("WORLD  chunk ").Append(_streamer.FocusChunk)
                        .Append("   resident ").Append(_streamer.ResidentChunkCount)
                        .Append("   pending ").Append(_streamer.PendingLoadCount);

                if (_director != null)
                {
                    _builder.Append("   radius ").Append(_director.CurrentProfile.StreamingRadiusChunks)
                            .Append("   budget ").Append(_director.CurrentProfile.StreamingBudgetMs.ToString("0.0"))
                            .Append("ms");
                }

                _builder.Append('\n');
            }

            if (_aiScheduler != null)
            {
                _builder.Append("AI     agents ").Append(_aiScheduler.RegisteredAgentCount)
                        .Append("   buckets ").Append(_aiScheduler.BucketCount)
                        .Append("   ticked/frame ").Append(_aiScheduler.LastFrameTickCount).Append('\n');
            }

            if (_narrative != null)
            {
                ref readonly NarrativeContext context = ref _narrative.Current;

                _builder.Append("STORY  ").Append(context.BiomeId)
                        .Append("   faction ").Append(context.DominantFactionId)
                        .Append("   tone ").Append(context.NarrativeToneId).Append('\n');

                _builder.Append("       hostility ").Append(context.Hostility.ToString("0.00"))
                        .Append("  civ ").Append(context.Civilization.ToString("0.00"))
                        .Append("  danger ").Append(context.LocalDanger.ToString("0.00"))
                        .Append("  threat ").Append(context.ThreatBucket)
                        .Append("  tod ").Append(context.TimeOfDay01.ToString("0.00"))
                        .Append("  ").Append(context.WeatherId)
                        .Append("  v").Append(context.Version).Append('\n');
            }

            if (_memory != null)
            {
                MemorySample mem = _memory.LastSample;

                _builder.Append("MEM    ").Append(_memory.CurrentStage)
                        .Append("   pressure ").Append(_memory.MemoryPressure01.ToString("0.00"))
                        .Append("   trims ").Append(_memory.TrimCount);

                if (mem.HasAvailability)
                {
                    _builder.Append("   avail ").Append(mem.AvailableBytes / (1024 * 1024)).Append("MB")
                            .Append("/thr ").Append(mem.LowMemoryThresholdBytes / (1024 * 1024)).Append("MB");
                }

                if (!mem.IsAuthoritative) _builder.Append("  (estimated)");
                _builder.Append('\n');
            }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            // Profiler counters are compiled out of release players, which is exactly why the
            // memory governor above reads system availability instead of these.
            long total = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
            long mono = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            _builder.Append("HEAP   total ").Append(total / (1024 * 1024)).Append("MB")
                    .Append("   mono ").Append(mono / (1024 * 1024)).Append("MB\n");
#endif

            _builder.Append("[").Append(_toggleKey).Append("] toggle");

            _cached = _builder.ToString();
        }

        private void OnGUI()
        {
            if (!_visible) return;

            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label)
                {
                    fontSize = _fontSize,
                    alignment = TextAnchor.UpperLeft,
                    richText = false
                };
                _style.normal.textColor = Color.white;
            }

            const int pad = 10;
            var area = new Rect(pad, pad, Screen.width - (pad * 2), 220f);

            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.Box(area, GUIContent.none);
            GUI.color = Color.white;

            GUI.Label(new Rect(area.x + 8, area.y + 6, area.width - 16, area.height - 12), _cached, _style);
        }
    }
}
