using System;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Narrative;
using MetaLoop.Core;
using UnityEngine;

namespace MetaLoop.Samples
{
    /// <summary>
    /// Minimal <see cref="IAmbientWorldState"/>: a day/night cycle and a weather rota.
    ///
    /// It exists so the procedural→narrative path is actually live in the sample — without an
    /// ambient source the assembler omits time, weather and combat, and the dialogue context looks
    /// static. Replace it with your project's real day/night and weather systems; the contract is
    /// three properties.
    ///
    /// A plain C# system rather than a MonoBehaviour, because it needs to be in the service registry
    /// and the registry is written only by the composition root.
    /// </summary>
    public sealed class SampleWorldClock : IAmbientWorldState, IMetaLoopSystem, ITickable
    {
        private static readonly string[] WeatherKeys =
        {
            "weather.clear", "weather.overcast", "weather.duststorm", "weather.rain"
        };

        private readonly float _dayLengthSeconds;
        private readonly StringId[] _weatherIds;

        private float _timeOfDay01;
        private int _weatherIndex;
        private float _weatherTimer;
        private bool _disposed;

        public SampleWorldClock(float dayLengthSeconds = 240f, float startTimeOfDay01 = 0.3f)
        {
            _dayLengthSeconds = Mathf.Max(10f, dayLengthSeconds);
            _timeOfDay01 = Mathf.Repeat(startTimeOfDay01, 1f);

            _weatherIds = new StringId[WeatherKeys.Length];
            for (int i = 0; i < WeatherKeys.Length; i++)
            {
                _weatherIds[i] = StringId.FromString(WeatherKeys[i]);
            }
        }

        public int InitializationOrder => SystemOrder.Gameplay;

        /// <summary>Seconds a weather state persists. Long enough that context pushes stay rare.</summary>
        public float WeatherIntervalSeconds { get; set; } = 45f;

        public float TimeOfDay01 => _timeOfDay01;

        public StringId WeatherId => _weatherIds[_weatherIndex];

        public bool PlayerInCombat { get; set; }

        public void Initialize(IServiceResolver services)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
        }

        public void Tick(float deltaTime)
        {
            if (_disposed) return;

            _timeOfDay01 = Mathf.Repeat(_timeOfDay01 + (deltaTime / _dayLengthSeconds), 1f);

            _weatherTimer += deltaTime;
            if (_weatherTimer < WeatherIntervalSeconds) return;

            _weatherTimer = 0f;
            _weatherIndex = (_weatherIndex + 1) % _weatherIds.Length;
        }

        public void Dispose() => _disposed = true;
    }

    /// <summary>
    /// Installs the sample-only systems. Delete this installer and the sample still runs — it just
    /// loses the ambient axes in the narrative context.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Installers/Sample", fileName = "SampleInstaller")]
    public sealed class SampleInstaller : ServiceInstaller
    {
        [Tooltip("Real seconds for a full in-game day. Short so the demo visibly cycles.")]
        [Min(10f)] [SerializeField] private float _dayLengthSeconds = 240f;

        [Range(0f, 1f)] [SerializeField] private float _startTimeOfDay = 0.3f;

        public override int InstallOrder => 200;

        public override void Install(CentralDispatcher dispatcher, MetaLoopSceneContext scene)
        {
            var clock = new SampleWorldClock(_dayLengthSeconds, _startTimeOfDay);
            dispatcher.AddSystemAs<IAmbientWorldState>(clock);
        }
    }
}
