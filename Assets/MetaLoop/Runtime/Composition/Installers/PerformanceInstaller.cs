using System.Collections.Generic;
using MetaLoop.Contracts.Ai;
using MetaLoop.Contracts.Performance;
using MetaLoop.Core;
using MetaLoop.Performance;
using UnityEngine;

namespace MetaLoop.Composition.Installers
{
    /// <summary>
    /// Installs thermal governance. Runs first — every other subsystem reads a profile during its
    /// own Initialize, so the director must exist and have published one before they do.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Installers/Performance", fileName = "PerformanceInstaller")]
    public sealed class PerformanceInstaller : ServiceInstaller
    {
        [SerializeField] private PerformanceProfileTable _profileTable;

        [Tooltip("Tier used until the first thermal reading arrives. Start conservative — an " +
                 "optimistic first 30 seconds is what heats a device into throttling for the rest " +
                 "of the session.")]
        [SerializeField] private PerformanceTier _startingTier = PerformanceTier.Balanced;

        [Header("Thermal sources")]
        [Tooltip("android.os.PowerManager over JNI. Automatically inert off-device and below API 29.")]
        [SerializeField] private bool _useAndroidThermalApi = true;

        [Range(1f, 10f)] [SerializeField] private float _thermalPollSeconds = 1f;

        [Tooltip("Frame-time heuristic. Keep on — it is the only signal in the editor and on older " +
                 "devices, and it catches non-thermal regressions everywhere.")]
        [SerializeField] private bool _useFrameTimeHeuristic = true;

        [Header("Appliers")]
        [SerializeField] private bool _applyQualitySettings = true;

        [Tooltip("Scale the backbuffer via Screen.SetResolution. Leave OFF for URP projects and " +
                 "register a renderScale sink instead — see QualitySettingsScalable's docs.")]
        [SerializeField] private bool _useScreenResolutionScaling;

        [Range(360, 1080)] [SerializeField] private int _minimumRenderHeight = 540;

        [Header("AI")]
        [SerializeField] private bool _installAiTickScheduler = true;

        [Header("Memory")]
        [Tooltip("Install the memory governor. Without it nothing trims pools proactively and the " +
                 "only defence left is Application.lowMemory, which fires when it is already late.")]
        [SerializeField] private bool _installMemoryDirector = true;

        [SerializeField] private MemoryBudgetTable _memoryBudgetTable;

        [Tooltip("Stand-in ceiling for the editor/non-Android probe, in MB. 0 = half of system RAM.")]
        [Min(0)] [SerializeField] private int _editorMemoryCeilingMb;

        public override int InstallOrder => -100;

        private void InstallMemoryDirector(CentralDispatcher dispatcher)
        {
            if (!_installMemoryDirector) return;

            if (_memoryBudgetTable == null)
            {
                Debug.LogWarning($"[MetaLoop] '{name}' has no MemoryBudgetTable assigned; the memory " +
                                 "governor will not be installed and pools will only be trimmed on " +
                                 "Application.lowMemory.", this);
                return;
            }

            var probes = new IMemoryProbe[]
            {
                new AndroidMemoryProbe(),                              // authoritative, release-safe
                new ProfilerMemoryProbe(_editorMemoryCeilingMb)        // editor / non-Android fallback
            };

            var memory = new MemoryDirector(_memoryBudgetTable, probes);

            // Registered under both contracts: systems that trim resolve IMemoryDirector, while the
            // performance governor only needs the pressure reading.
            dispatcher.AddSystem(memory);
            dispatcher.Services.Register<IMemoryDirector>(memory);
            dispatcher.Services.Register<IMemoryPressureSource>(memory);
        }

        public override void Install(CentralDispatcher dispatcher, MetaLoopSceneContext scene)
        {
            if (_profileTable == null)
            {
                Debug.LogError($"[MetaLoop] '{name}' has no PerformanceProfileTable assigned; " +
                               "thermal governance will not be installed.", this);
                return;
            }

            var providers = new List<IThermalProvider>(2);

            if (_useAndroidThermalApi)
            {
                providers.Add(new AndroidPowerThermalProvider(_thermalPollSeconds));
            }

            if (_useFrameTimeHeuristic)
            {
                providers.Add(new FrameTimeThermalProvider(_profileTable.Get(_startingTier).TargetFrameRate));
            }

            var scalables = new List<IPerformanceScalable>(1);
            if (_applyQualitySettings)
            {
                IRenderScaleSink renderScaleSink = _useScreenResolutionScaling
                    ? new ScreenResolutionRenderScaleSink(_minimumRenderHeight)
                    : null;

                scalables.Add(new QualitySettingsScalable(renderScaleSink));
            }

            var director = new PerformanceDirector(
                _profileTable, providers.ToArray(), _startingTier, scalables.ToArray());

            dispatcher.AddSystemAs<IPerformanceDirector>(director);

            if (_installAiTickScheduler)
            {
                dispatcher.AddSystemAs<IAiTickScheduler>(new AiTickScheduler());
            }

            InstallMemoryDirector(dispatcher);
        }
    }
}
