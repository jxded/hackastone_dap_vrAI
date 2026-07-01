// ─────────────────────────────────────────────────────────────────────────────
// GazeTracker.cs
//
// Performs a physics raycast from the main camera to detect objects with an
// ARIAGazeTarget component. Maintains the current target and dwell time, and
// checks if the target is an active hazard.
// ─────────────────────────────────────────────────────────────────────────────

using UnityEngine;

namespace ARIAHelper
{
    public class GazeTracker : MonoBehaviour
    {
        public static GazeTracker Instance { get; private set; }

        [Header("Settings")]
        [SerializeField] private float maxDistance = 10f;
        [SerializeField] private LayerMask layerMask = Physics.DefaultRaycastLayers;
        [Tooltip("Beyond this distance a part hit still counts as 'looking at the machine' but not at any specific anchor. Tune based on your machine's size.")]
        [SerializeField] private float meaningfulGazeDistance = 2.5f;

        private string _currentTargetId = null;
        private float _dwellSeconds = 0f;
        private bool _isHazard = false;

        public string CurrentTargetId => _currentTargetId;
        public float DwellSeconds => _dwellSeconds;
        public bool IsHazard => _isHazard;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (Camera.main == null) return;

            Ray ray = new Ray(Camera.main.transform.position, Camera.main.transform.forward);
            if (Physics.Raycast(ray, out RaycastHit hit, maxDistance, layerMask))
            {
                ARIAGazeTarget target = hit.collider.GetComponent<ARIAGazeTarget>();
                if (target != null && !string.IsNullOrEmpty(target.AnchorId) && hit.distance <= meaningfulGazeDistance)
                {
                    if (_currentTargetId == target.AnchorId)
                    {
                        _dwellSeconds += Time.deltaTime;
                    }
                    else
                    {
                        _currentTargetId = target.AnchorId;
                        _dwellSeconds = 0f;
                        CheckHazard();
                    }
                    return;
                }
            }

            // Raycast hit nothing or hit something without ARIAGazeTarget
            _currentTargetId = null;
            _dwellSeconds = 0f;
            _isHazard = false;
        }

        private void CheckHazard()
        {
            if (AnchorRegistry.Instance != null && !string.IsNullOrEmpty(_currentTargetId))
            {
                _isHazard = AnchorRegistry.Instance.IsActiveHazard(_currentTargetId);
            }
            else
            {
                _isHazard = false;
            }
        }
    }
}
