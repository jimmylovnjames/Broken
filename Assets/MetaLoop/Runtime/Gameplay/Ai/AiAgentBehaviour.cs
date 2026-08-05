using MetaLoop.Contracts.Ai;
using MetaLoop.Contracts.Core;
using MetaLoop.Core;
using UnityEngine;

namespace MetaLoop.Gameplay.Ai
{
    /// <summary>
    /// Base class for scheduler-driven NPCs.
    ///
    /// Deriving from this instead of writing <c>Update()</c> is what makes an agent thermally
    /// governable. Note the contract on <see cref="OnAiTick"/>: the delta is the time since THIS
    /// agent last ticked, which at Survival tier can be a third of a second. Integrate against it;
    /// never against <c>Time.deltaTime</c>.
    ///
    /// Registration is deferred to <see cref="MetaLoopBehaviour.OnMetaLoopReady"/> and released in
    /// OnDestroy, so an agent destroyed mid-sweep cannot be ticked afterwards.
    /// </summary>
    public abstract class AiAgentBehaviour : MetaLoopBehaviour, IAiAgent
    {
        [Tooltip("Agents outside this distance from the scheduler's focus are skipped. " +
                 "0 disables the check.")]
        [SerializeField] private float _aiActiveRadius;

        private IAiTickScheduler _scheduler;
        private AiAgentHandle _handle;

        /// <summary>Set false to keep the agent registered but idle (dead, holstered, cutscene).</summary>
        public bool AiEnabled { get; set; } = true;

        bool IAiAgent.IsAiEnabled => AiEnabled && isActiveAndEnabled;

        public float AiActiveRadius => _aiActiveRadius;

        protected override void OnMetaLoopReady(IServiceResolver services)
        {
            _scheduler = services.TryResolve<IAiTickScheduler>();

            if (_scheduler == null)
            {
                Debug.LogWarning($"[MetaLoop] No IAiTickScheduler registered; '{name}' will never tick.", this);
                return;
            }

            _handle = _scheduler.Register(this);
        }

        void IAiAgent.AiTick(float deltaTime) => OnAiTick(deltaTime);

        /// <param name="deltaTime">Seconds since this agent's previous tick, not the frame delta.</param>
        protected abstract void OnAiTick(float deltaTime);

        protected override void OnDestroy()
        {
            if (_scheduler != null && _handle.IsValid)
            {
                _scheduler.Unregister(_handle);
                _handle = default;
            }

            _scheduler = null;
            base.OnDestroy();
        }
    }
}
