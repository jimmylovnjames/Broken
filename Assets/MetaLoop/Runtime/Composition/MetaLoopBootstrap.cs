using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.World;
using MetaLoop.Core;
using UnityEngine;

namespace MetaLoop.Composition
{
    /// <summary>
    /// The composition root. The ONE place in the project that knows which concrete class satisfies
    /// which contract.
    ///
    /// It is a MonoBehaviour because something has to own the frame — but note what it is not: it is
    /// not a singleton, exposes no static instance, and nothing resolves services through it. Two
    /// bootstraps in two scenes produce two completely independent MetaLoop graphs, which is what
    /// makes play-mode tests possible without a teardown ritual.
    ///
    /// Startup order, and why:
    ///   Awake  — build the dispatcher, run installers, initialize systems, inject scene consumers.
    ///   Start  — bind the streaming focus. Deferred to Start so the player rig can finish its own
    ///            Awake (spawn point placement, save-game restore) before streaming reads a position.
    ///   Update — one tick, in declared order.
    ///   OnDestroy — full teardown, in exact reverse.
    /// </summary>
    [DefaultExecutionOrder(-10000)]
    [DisallowMultipleComponent]
    public sealed class MetaLoopBootstrap : MonoBehaviour
    {
        [Header("Composition")]
        [Tooltip("Installers run in InstallOrder. Adding a subsystem to the game means adding an " +
                 "installer asset here — no existing file needs to change.")]
        [SerializeField] private ServiceInstaller[] _installers = Array.Empty<ServiceInstaller>();

        [Header("Streaming")]
        [Tooltip("Usually the player camera or character root. May be assigned later via SetStreamingFocus.")]
        [SerializeField] private Transform _streamingFocus;

        [Header("Injection")]
        [Tooltip("Sweep the scene once at Awake and inject every IServiceConsumer. Objects spawned " +
                 "later must be injected explicitly via Inject().")]
        [SerializeField] private bool _injectSceneConsumersOnAwake = true;

        private readonly List<MonoBehaviour> _sceneSweepBuffer = new List<MonoBehaviour>(256);

        private CentralDispatcher _dispatcher;
        private MetaLoopSceneContext _sceneContext;
        private bool _initialized;

        /// <summary>Null until Awake completes. Public for tests and editor tooling only.</summary>
        public IServiceResolver Services => _dispatcher?.Services;

        public IEventBus Events => _dispatcher?.Events;

        private void Awake()
        {
            try
            {
                BuildGraph();
                _initialized = true;
            }
            catch (Exception ex)
            {
                Debug.LogError("[MetaLoop] Bootstrap failed; MetaLoop is disabled for this session.", this);
                Debug.LogException(ex, this);

                _dispatcher?.Dispose();
                _dispatcher = null;
                enabled = false;
            }
        }

        private void BuildGraph()
        {
            _dispatcher = new CentralDispatcher();
            _sceneContext = new MetaLoopSceneContext(transform);

            // Sort a copy: mutating the serialized array would reorder it in the inspector, which
            // makes the asset look like it changed every time the scene runs.
            var ordered = new List<ServiceInstaller>(_installers.Length);
            for (int i = 0; i < _installers.Length; i++)
            {
                if (_installers[i] == null)
                {
                    Debug.LogWarning($"[MetaLoop] Installer slot {i} on '{name}' is empty; skipped.", this);
                    continue;
                }

                ordered.Add(_installers[i]);
            }

            ordered.Sort(static (a, b) => a.InstallOrder.CompareTo(b.InstallOrder));

            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].Install(_dispatcher, _sceneContext);
            }

            _dispatcher.InitializeAll();

            if (_injectSceneConsumersOnAwake) InjectSceneConsumers();
        }

        private void Start()
        {
            if (!_initialized) return;

            var streamer = _dispatcher.Services.TryResolve<IWorldStreamer>();
            if (streamer == null) return;

            if (_streamingFocus == null)
            {
                Debug.LogWarning("[MetaLoop] No streaming focus assigned; the world will not stream " +
                                 "until SetStreamingFocus is called.", this);
                return;
            }

            streamer.Focus = _streamingFocus;
        }

        private void Update()
        {
            if (!_initialized) return;
            _dispatcher.Tick(Time.deltaTime);
        }

        /// <summary>Rebinds streaming to a new focus — level transitions, camera swaps, respawns.</summary>
        public void SetStreamingFocus(Transform focus)
        {
            _streamingFocus = focus;

            var streamer = _dispatcher?.Services.TryResolve<IWorldStreamer>();
            if (streamer != null) streamer.Focus = focus;
        }

        /// <summary>
        /// Injects services into a runtime-spawned hierarchy. Spawners must call this — there is no
        /// global for a new object to reach into, which is the entire point of the design.
        /// </summary>
        public void Inject(GameObject target)
        {
            if (target == null || !_initialized) return;

            target.GetComponentsInChildren(true, _sceneSweepBuffer);
            InjectBuffer();
        }

        private void InjectSceneConsumers()
        {
            // One-time cost at boot. FindObjectsByType cannot filter by interface, so this sweeps
            // MonoBehaviours and filters — acceptable once, never per frame.
#if UNITY_2022_2_OR_NEWER
            MonoBehaviour[] behaviours = FindObjectsByType<MonoBehaviour>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
#else
            MonoBehaviour[] behaviours = FindObjectsOfType<MonoBehaviour>(true);
#endif

            _sceneSweepBuffer.Clear();
            for (int i = 0; i < behaviours.Length; i++)
            {
                if (behaviours[i] is IServiceConsumer) _sceneSweepBuffer.Add(behaviours[i]);
            }

            InjectBuffer();
        }

        private void InjectBuffer()
        {
            IServiceResolver services = _dispatcher.Services;

            for (int i = 0; i < _sceneSweepBuffer.Count; i++)
            {
                if (!(_sceneSweepBuffer[i] is IServiceConsumer consumer)) continue;

                try
                {
                    consumer.OnServicesReady(services);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[MetaLoop] Injection threw on '{_sceneSweepBuffer[i].name}'.",
                        _sceneSweepBuffer[i]);
                    Debug.LogException(ex, _sceneSweepBuffer[i]);
                }
            }

            _sceneSweepBuffer.Clear();
        }

        private void OnDestroy()
        {
            _initialized = false;
            _dispatcher?.Dispose();
            _dispatcher = null;
            _sceneContext = null;
            _sceneSweepBuffer.Clear();
        }

        private void OnApplicationPause(bool paused)
        {
            // Coming back from background is the single most common moment for a device to be hot
            // and for the OS to have reclaimed graphics memory behind our back.
            if (!paused && _initialized)
            {
                Debug.Log("[MetaLoop] Resumed from background.");
            }
        }
    }
}
