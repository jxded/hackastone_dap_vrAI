// ─────────────────────────────────────────────────────────────────────────────
// SensorCollector.cs — Sensor abstraction layer for the ARIA VR Teacher bridge.
//
// Defines ISensorProvider and ships two implementations:
//   SimulatedSensorProvider — fully Inspector-driven, keyboard shortcuts,
//                             no VR hardware needed. Default for prototyping.
//   OpenXRSensorProvider    — stub class. Wire up OpenXR inputs here later.
//
// SensorCollector.Update() polls the active provider for trigger conditions
// and calls SessionManager.TriggerAsk() when thresholds are crossed.
// Thresholds mirror config.py so both sides stay in sync.
//
// Depends on: ARIAPayload.cs, SessionManager.cs
// ─────────────────────────────────────────────────────────────────────────────

using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace ARIAHelper
{
    // ── Interface ────────────────────────────────────────────────────────────

    /// <summary>
    /// Contract that all sensor backends must satisfy.
    /// SessionManager and SensorCollector only talk through this interface,
    /// so switching from simulated to real XR inputs requires no other changes.
    /// </summary>
    public interface ISensorProvider
    {
        ARIAGazeInfo          GetGazeInfo();
        float                 GetIdleSeconds();
        ARIAHazardInfo        GetHazardInfo();
        ARIARepeatedTouchInfo GetRepeatedTouchInfo();
        float                 GetHeadRotationVariance();

        /// <summary>Called by SensorCollector after a REPEATED_TOUCH trigger fires.</summary>
        void ResetTouchCount();
    }

    // ── SensorCollector MonoBehaviour ────────────────────────────────────────

    /// <summary>
    /// MonoBehaviour that owns the active <see cref="ISensorProvider"/>,
    /// polls it every frame, and fires session triggers when thresholds are crossed.
    /// Attach to the same GameObject as SessionManager, or any persistent object.
    /// </summary>
    public class SensorCollector : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static SensorCollector Instance { get; private set; }

        // ── Inspector Fields ─────────────────────────────────────────────────

        [Header("Provider Selection")]

        [Tooltip("Which backend to use for sensor data.")]
        [SerializeField] private SensorBackend backend = SensorBackend.Simulated;

        [Header("Trigger Thresholds (mirrors config.py)")]

        [Tooltip("Idle seconds before the IDLE trigger fires.")]
        [SerializeField] private float idleTriggerSeconds = 8f;

        [Tooltip("Gaze dwell seconds before the DWELL trigger fires.")]
        [SerializeField] private float dwellTriggerSeconds = 10f;

        [Tooltip("Hazard distance in metres below which HAZARD_NEAR fires immediately.")]
        [SerializeField] private float hazardDistanceMetres = 0.6f;

        [Tooltip("Number of repeated touches before the REPEATED_TOUCH trigger fires.")]
        [SerializeField] private int repeatedTouchThreshold = 3;

        [Header("Simulated Provider Settings")]

        [SerializeField] private SimulatedSensorSettings simulatedSettings = new SimulatedSensorSettings();

        // ── Enum ─────────────────────────────────────────────────────────────

        public enum SensorBackend { Simulated, OpenXR }

        // ── Public State ─────────────────────────────────────────────────────

        /// <summary>The currently active sensor provider.</summary>
        public ISensorProvider Provider { get; private set; }

        // ── Private State ────────────────────────────────────────────────────

        private SimulatedSensorProvider _simProvider;
        private bool _idleTriggeredThisCycle;
        private bool _dwellTriggeredThisCycle;
        private bool _touchTriggeredThisCycle;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;

            InitProvider();
        }

        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
        }

        private void Update()
        {
            if (Provider == null || SessionManager.Instance == null) return;

            PollTriggers();
            _simProvider?.HandleKeyboardInput();
        }

        // ── Debug Gizmos ─────────────────────────────────────────────────────
        // All gizmos are derived from the same thresholds and state that drive
        // the actual trigger logic — no separate config.

#if UNITY_EDITOR
        // Cached to avoid allocating new GUIStyle every frame
        private GUIStyle _hazardLabelStyle;
        private GUIStyle _gazeLabelStyle;
        private GUIStyle _idleLabelStyle;

        private void OnDrawGizmos()
        {
            _hazardLabelStyle ??= new GUIStyle { fontSize = 10, fontStyle = FontStyle.Bold };
            _gazeLabelStyle   ??= new GUIStyle { fontSize = 10 };
            _idleLabelStyle   ??= new GUIStyle { fontSize = 10 };

            DrawHazardZones();
            DrawGazeRay();
            DrawIdleIndicator();
        }

        private void DrawHazardZones()
        {
            var registry = AnchorRegistry.Instance;
            if (registry == null) return;

            var hazardInfo   = Provider?.GetHazardInfo();
            bool hazardActive = hazardInfo != null && hazardInfo.near;

            foreach (var anchorName in registry.GetActiveHazards())
            {
                Transform anchor = registry.GetAnchor(anchorName);
                if (anchor == null) continue;

                // Outer ring — the trigger threshold radius
                Gizmos.color = hazardActive
                    ? new Color(1f, 0.1f, 0.1f, 0.25f)   // red fill when triggered
                    : new Color(1f, 0.5f, 0f,  0.12f);    // orange fill when dormant

                Gizmos.DrawSphere(anchor.position, hazardDistanceMetres);

                Gizmos.color = hazardActive
                    ? new Color(1f, 0.1f, 0.1f, 0.9f)
                    : new Color(1f, 0.55f, 0f, 0.7f);

                Gizmos.DrawWireSphere(anchor.position, hazardDistanceMetres);

                // Label
                _hazardLabelStyle.normal.textColor = hazardActive ? Color.red : new Color(1f, 0.6f, 0f);
                UnityEditor.Handles.Label(
                    anchor.position + Vector3.up * (hazardDistanceMetres + 0.1f),
                    $"⚠ {anchorName}\n{(hazardActive ? "TRIGGERED" : $"r={hazardDistanceMetres:F1}m")}",
                    _hazardLabelStyle
                );
            }
        }

        private void DrawGazeRay()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            var gazeInfo = Provider?.GetGazeInfo();
            float dwell  = gazeInfo?.dwell_seconds ?? 0f;
            float t      = Mathf.Clamp01(dwell / Mathf.Max(dwellTriggerSeconds, 0.01f));

            // Ray colour shifts green → yellow → red as dwell builds
            Color rayColor = Color.Lerp(Color.green, Color.red, t);
            Gizmos.color   = rayColor;

            Vector3 origin = cam.transform.position;
            Vector3 dir    = cam.transform.forward;
            float   len    = 3f;

            Gizmos.DrawRay(origin, dir * len);
            Gizmos.DrawWireSphere(origin + dir * len, 0.04f);

            if (dwell > 0.5f)
            {
                _gazeLabelStyle.normal.textColor = rayColor;
                UnityEditor.Handles.Label(
                    origin + dir * (len + 0.1f),
                    $"👁 {(gazeInfo?.objectName ?? "—")}  {dwell:F1}s / {dwellTriggerSeconds:F0}s",
                    _gazeLabelStyle
                );
            }
        }

        private void DrawIdleIndicator()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            float idle = Provider?.GetIdleSeconds() ?? 0f;
            if (idle < 1f) return;

            float t = Mathf.Clamp01(idle / Mathf.Max(idleTriggerSeconds, 0.01f));
            Color c = Color.Lerp(Color.cyan, Color.yellow, t);

            _idleLabelStyle.normal.textColor = c;
            UnityEditor.Handles.Label(
                cam.transform.position + Vector3.up * 0.3f,
                $"💤 idle {idle:F1}s / {idleTriggerSeconds:F0}s",
                _idleLabelStyle
            );
        }
#endif

        // ── Provider Initialisation ──────────────────────────────────────────

        private void InitProvider()
        {
            switch (backend)
            {
                case SensorBackend.Simulated:
                    _simProvider = new SimulatedSensorProvider(simulatedSettings);
                    Provider     = _simProvider;
                    Debug.Log("[SensorCollector] Using SimulatedSensorProvider. " +
                              "Keys: H=Hazard I=Idle G=Gaze T=Touch R=Reset");
                    break;

                case SensorBackend.OpenXR:
                    Provider = new OpenXRSensorProvider();
                    Debug.Log("[SensorCollector] Using OpenXRSensorProvider (stub).");
                    break;
            }
        }

        /// <summary>
        /// Swap the active backend at runtime — useful for toggling sim↔XR in the editor.
        /// </summary>
        public void SetBackend(SensorBackend newBackend)
        {
            backend = newBackend;
            InitProvider();
        }

        // ── Trigger Polling ──────────────────────────────────────────────────

        private void PollTriggers()
        {
            // HAZARD_NEAR — highest priority, bypasses cooldown
            ARIAHazardInfo hazard = Provider.GetHazardInfo();
            if (hazard != null && hazard.near && hazard.distance_meters <= hazardDistanceMetres)
            {
                SessionManager.Instance.TriggerAsk("HAZARD_NEAR");
                _simProvider?.ClearHazard(); // one-shot in sim mode — don't re-fire every frame
                return;
            }

            // IDLE
            float idle = Provider.GetIdleSeconds();
            if (idle >= idleTriggerSeconds)
            {
                if (!_idleTriggeredThisCycle)
                {
                    _idleTriggeredThisCycle = true;
                    SessionManager.Instance.TriggerAsk("IDLE");
                }
            }
            else
            {
                _idleTriggeredThisCycle = false;
            }

            // DWELL
            ARIAGazeInfo gaze = Provider.GetGazeInfo();
            if (gaze != null && gaze.dwell_seconds >= dwellTriggerSeconds)
            {
                if (!_dwellTriggeredThisCycle)
                {
                    _dwellTriggeredThisCycle = true;
                    SessionManager.Instance.TriggerAsk("DWELL");
                }
            }
            else
            {
                _dwellTriggeredThisCycle = false;
            }

            // REPEATED_TOUCH
            ARIARepeatedTouchInfo touch = Provider.GetRepeatedTouchInfo();
            if (touch != null && touch.count >= repeatedTouchThreshold)
            {
                if (!_touchTriggeredThisCycle)
                {
                    _touchTriggeredThisCycle = true;
                    Provider.ResetTouchCount();
                    SessionManager.Instance.TriggerAsk("REPEATED_TOUCH");
                }
            }
            else
            {
                _touchTriggeredThisCycle = false;
            }
        }
    }

    // ── Simulated Provider ───────────────────────────────────────────────────

    /// <summary>
    /// Serialisable settings block for SimulatedSensorProvider, exposed
    /// in the SensorCollector Inspector.
    /// </summary>
    [Serializable]
    public class SimulatedSensorSettings
    {
        [Header("Gaze")]
        public string gazeObject        = "build_chamber_lid";
        public float  gazeDwellSeconds  = 0f;
        public bool   gazeIsHazard      = false;

        [Header("Idle")]
        public float idleSeconds = 0f;

        [Header("Hazard")]
        public bool   hazardNear          = false;
        public string hazardZone          = "";
        public float  hazardDistanceMeters = 5f;

        [Header("Touch")]
        public string touchObject = "";
        public int    touchCount  = 0;

        [Header("Head Rotation")]
        public float headRotationVariance = 0f;

        [Header("Keyboard Shortcuts (Play Mode)")]
        [Tooltip("Press to simulate HAZARD_NEAR (distance snaps to 0.3 m).")]
        public Key keyHazard = Key.H;
        [Tooltip("Press to simulate IDLE (sets idle to 10 s).")]
        public Key keyIdle   = Key.I;
        [Tooltip("Press to simulate DWELL (sets dwell to 12 s).")]
        public Key keyGaze   = Key.G;
        [Tooltip("Press to increment touch count.")]
        public Key keyTouch  = Key.T;
        [Tooltip("Press to reset all simulated values to default.")]
        public Key keyReset  = Key.R;
    }

    /// <summary>
    /// Inspector-driven sensor provider for prototyping without VR hardware.
    /// Values are set via the <see cref="SimulatedSensorSettings"/> block, and
    /// keyboard shortcuts let testers quickly simulate trigger conditions.
    /// </summary>
    public class SimulatedSensorProvider : ISensorProvider
    {
        private readonly SimulatedSensorSettings _s;

        // Cached objects — reused every frame to avoid per-frame GC allocations
        private readonly ARIAGazeInfo          _gazeInfo    = new ARIAGazeInfo();
        private readonly ARIAHazardInfo        _hazardInfo  = new ARIAHazardInfo();
        private readonly ARIARepeatedTouchInfo _touchInfo   = new ARIARepeatedTouchInfo();

        public SimulatedSensorProvider(SimulatedSensorSettings settings)
        {
            _s = settings;
        }

        public ARIAGazeInfo GetGazeInfo()
        {
            _gazeInfo.objectName       = _s.gazeObject;
            _gazeInfo.dwell_seconds    = _s.gazeDwellSeconds;
            _gazeInfo.is_hazard_object = _s.gazeIsHazard;
            return _gazeInfo;
        }

        public float GetIdleSeconds() => _s.idleSeconds;

        public ARIAHazardInfo GetHazardInfo()
        {
            _hazardInfo.near            = _s.hazardNear;
            _hazardInfo.zone            = _s.hazardZone;
            _hazardInfo.distance_meters = _s.hazardDistanceMeters;
            return _hazardInfo;
        }

        public ARIARepeatedTouchInfo GetRepeatedTouchInfo()
        {
            _touchInfo.objectName = _s.touchObject;
            _touchInfo.count      = _s.touchCount;
            return _touchInfo;
        }

        public float GetHeadRotationVariance() => _s.headRotationVariance;

        public void ResetTouchCount()
        {
            _s.touchCount  = 0;
            _s.touchObject = "";
        }

        // Called by SensorCollector after HAZARD_NEAR fires so the flag doesn't re-trigger every frame
        public void ClearHazard()
        {
            _s.hazardNear           = false;
            _s.hazardZone           = "";
            _s.hazardDistanceMeters = 5f;
        }

        /// <summary>
        /// Called by SensorCollector.Update() — handles keyboard shortcuts for
        /// simulating sensor events without physical VR hardware.
        /// </summary>
        public void HandleKeyboardInput()
        {
            var kb = Keyboard.current;
            if (kb == null) return;

            if (kb[_s.keyHazard].wasPressedThisFrame)
            {
                _s.hazardNear           = true;
                _s.hazardZone           = "laser_aperture";
                _s.hazardDistanceMeters = 0.3f;
                Debug.Log("[SimSensor] Hazard simulated (H key).");
            }

            if (kb[_s.keyIdle].wasPressedThisFrame)
            {
                _s.idleSeconds = 10f;
                Debug.Log("[SimSensor] Idle simulated (I key).");
            }

            if (kb[_s.keyGaze].wasPressedThisFrame)
            {
                _s.gazeDwellSeconds = 12f;
                Debug.Log("[SimSensor] Gaze dwell simulated (G key).");
            }

            if (kb[_s.keyTouch].wasPressedThisFrame)
            {
                _s.touchCount++;
                if (string.IsNullOrEmpty(_s.touchObject))
                    _s.touchObject = _s.gazeObject;
                Debug.Log($"[SimSensor] Touch count → {_s.touchCount} on \"{_s.touchObject}\" (T key).");
            }

            if (kb[_s.keyReset].wasPressedThisFrame)
            {
                _s.idleSeconds          = 0f;
                _s.gazeDwellSeconds     = 0f;
                _s.hazardNear           = false;
                _s.hazardZone           = "";
                _s.hazardDistanceMeters = 5f;
                _s.touchCount           = 0;
                _s.touchObject          = "";
                Debug.Log("[SimSensor] All values reset (R key).");
            }
        }
    }

    // ── OpenXR Provider (stub) ───────────────────────────────────────────────

    /// <summary>
    /// Placeholder OpenXR sensor provider. Wire up XR Input subsystem calls here
    /// when real VR hardware support is needed. Until then, use Simulated.
    /// </summary>
    public class OpenXRSensorProvider : ISensorProvider
    {
        public ARIAGazeInfo GetGazeInfo()
        {
            if (GazeTracker.Instance != null)
            {
                return new ARIAGazeInfo
                {
                    objectName = GazeTracker.Instance.CurrentTargetId,
                    dwell_seconds = GazeTracker.Instance.DwellSeconds,
                    is_hazard_object = GazeTracker.Instance.IsHazard
                };
            }
            return new ARIAGazeInfo { objectName = null, dwell_seconds = 0f, is_hazard_object = false };
        }

        public float GetIdleSeconds()
        {
            // TODO: track controller/head motion magnitude
            return 0f;
        }

        public ARIAHazardInfo GetHazardInfo()
        {
            // TODO: read from physics overlap or XR proximity API
            return new ARIAHazardInfo { near = false, zone = "", distance_meters = 99f };
        }

        public ARIARepeatedTouchInfo GetRepeatedTouchInfo()
        {
            // TODO: count XR controller trigger events on labelled colliders
            return new ARIARepeatedTouchInfo { objectName = null, count = 0 };
        }

        public float GetHeadRotationVariance()
        {
            // TODO: measure head rotation delta over a sliding window
            return 0f;
        }

        public void ResetTouchCount() { }
    }
}
