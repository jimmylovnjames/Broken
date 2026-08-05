using MetaLoop.Contracts.Core;
using MetaLoop.Gameplay.Ai;
using UnityEngine;

namespace MetaLoop.Samples
{
    /// <summary>
    /// Demo NPC driven by the tick scheduler rather than by Update.
    ///
    /// It doubles as the visible proof that thermal governance reaches gameplay: as the device heats
    /// and the profile drops from 15 Hz to 3 Hz AI, these agents move in visibly coarser steps while
    /// covering the same ground at the same speed. If they instead slow down, something is
    /// integrating against <c>Time.deltaTime</c> — the exact bug <see cref="OnAiTick"/>'s contract
    /// exists to prevent.
    /// </summary>
    public sealed class WanderingAiAgent : AiAgentBehaviour, IPoolResettable
    {
        [Tooltip("Metres per second. Must look identical at every AI tick rate.")]
        [Min(0f)] [SerializeField] private float _speed = 2.5f;

        [Tooltip("Radius of the patrol circle around the spawn point.")]
        [Min(0.5f)] [SerializeField] private float _patrolRadius = 6f;

        [Tooltip("Body spin, degrees per second — makes the tick cadence visible to the eye.")]
        [SerializeField] private float _spinDegreesPerSecond = 90f;

        private Vector3 _origin;
        private float _angle;
        private bool _originCaptured;

        /// <summary>In a real project the level constructor would drive this from the directive parameter.</summary>
        public float PatrolRadius
        {
            get => _patrolRadius;
            set => _patrolRadius = Mathf.Max(0.5f, value);
        }

        protected override void OnAiTick(float deltaTime)
        {
            if (!_originCaptured)
            {
                _origin = transform.position;
                _originCaptured = true;

                // Decorrelate agents spawned on the same frame, so a chunk full of NPCs does not
                // orbit in lockstep.
                _angle = Mathf.Repeat(_origin.x + _origin.z, Mathf.PI * 2f);
            }

            if (_patrolRadius <= 0.001f) return;

            // Integrate against this agent's own delta. At 3 Hz that is ~0.33 s and the agent takes
            // one large step; at 15 Hz it takes five small ones. Same speed either way.
            _angle += (_speed / _patrolRadius) * deltaTime;

            var offset = new Vector3(Mathf.Cos(_angle), 0f, Mathf.Sin(_angle)) * _patrolRadius;
            transform.position = _origin + offset;
            transform.Rotate(Vector3.up, _spinDegreesPerSecond * deltaTime, Space.Self);
        }

        /// <summary>
        /// Without this, a recycled agent keeps the origin it captured in its previous chunk and
        /// immediately teleports hundreds of metres to orbit a place it no longer occupies.
        /// </summary>
        public void ResetForReuse()
        {
            _originCaptured = false;
            _angle = 0f;
        }
    }
}
