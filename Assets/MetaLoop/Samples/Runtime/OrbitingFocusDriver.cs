using UnityEngine;

namespace MetaLoop.Samples
{
    /// <summary>
    /// Moves the streaming focus along a lissajous path so the sample exercises streaming without
    /// any input, on a device or in the editor.
    ///
    /// The path is deliberately not a circle: a circular path at constant radius re-enters the same
    /// chunks in the same order, which hides exactly the bugs worth finding — boundary thrash,
    /// pool exhaustion, and load-cancellation races. A lissajous figure crosses chunk boundaries at
    /// varying angles and speeds and revisits chunks irregularly.
    ///
    /// <see cref="SpeedMetresPerSecond"/> defaults well above a walking pace: the point is to stress
    /// the streamer, not to look realistic.
    /// </summary>
    public sealed class OrbitingFocusDriver : MonoBehaviour
    {
        [Tooltip("Metres per second along the path. Sprint pace is ~6; higher stresses streaming.")]
        [Min(0f)] [SerializeField] private float _speedMetresPerSecond = 25f;

        [Tooltip("Half-extent of the traversal area, in metres.")]
        [Min(1f)] [SerializeField] private float _radiusMetres = 400f;

        [Tooltip("Frequency ratio of the two axes. Irrational-ish ratios revisit chunks irregularly.")]
        [SerializeField] private Vector2 _frequencies = new Vector2(1f, 1.618f);

        [Tooltip("Height above the ground plane.")]
        [SerializeField] private float _height = 2f;

        [Tooltip("Face the direction of travel, so a camera parented here looks where it is going.")]
        [SerializeField] private bool _faceTravelDirection = true;

        private float _phase;
        private Vector3 _previousPosition;

        public float SpeedMetresPerSecond
        {
            get => _speedMetresPerSecond;
            set => _speedMetresPerSecond = Mathf.Max(0f, value);
        }

        private void Start()
        {
            _previousPosition = transform.position;
            Apply();
        }

        private void Update()
        {
            // Advance by arc length rather than by time, so the configured speed is the actual speed
            // regardless of where on the curve we are.
            float circumference = 2f * Mathf.PI * _radiusMetres;
            if (circumference <= 0.001f) return;

            _phase += (_speedMetresPerSecond * Time.deltaTime) / circumference * (2f * Mathf.PI);
            if (_phase > Mathf.PI * 2f) _phase -= Mathf.PI * 2f;

            Apply();
        }

        private void Apply()
        {
            var position = new Vector3(
                Mathf.Sin(_phase * _frequencies.x) * _radiusMetres,
                _height,
                Mathf.Sin(_phase * _frequencies.y) * _radiusMetres);

            transform.position = position;

            if (_faceTravelDirection)
            {
                Vector3 delta = position - _previousPosition;
                if (delta.sqrMagnitude > 0.0001f)
                {
                    transform.rotation = Quaternion.LookRotation(delta.normalized, Vector3.up);
                }
            }

            _previousPosition = position;
        }
    }
}
