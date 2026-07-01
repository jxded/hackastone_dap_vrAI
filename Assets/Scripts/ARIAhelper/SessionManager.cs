// ─────────────────────────────────────────────────────────────────────────────
// SessionManager.cs — Unity-side orchestrator for the ARIA VR Teacher bridge.
//
// Owns session identity, procedure state, conversation history, and the
// trigger→send→dispatch pipeline. All external systems (SensorCollector,
// VoiceInputManager, UI) talk through this singleton.
//
// Depends on: ARIAPayload.cs, ARIAClient.cs, AnchorRegistry.cs
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ARIAHelper
{
    /// <summary>
    /// Singleton MonoBehaviour that orchestrates ARIA sessions on the Unity side.
    /// Assembles sensor payloads, maintains conversation history, enforces
    /// cooldowns, and routes server responses to downstream systems.
    /// </summary>
    public class SessionManager : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static SessionManager Instance { get; private set; }

        // ── Inspector Fields ─────────────────────────────────────────────────

        [Header("Session Config")]

        [Tooltip("Maximum history turns kept in the payload (server trims to 6 internally).")]
        [SerializeField] private int maxHistoryTurns = 8;

        [Tooltip("Starting machine state — should match the scene's initial condition.")]
        [SerializeField] private string initialMachineState = "idle";

        [Tooltip("Starting session mode.")]
        [SerializeField] private string initialSessionMode = "instructional";

        // Steps are loaded from aria_manifest.json by StepManager.

        [Header("Streaming")]

        [Tooltip("Use /ask-stream for real-time thinking visibility. Requires ARIAStreamClient on the same GameObject.")]
        [SerializeField] private bool useStreaming = true;

        [Header("Debug")]

        [Tooltip("Log every TriggerAsk call and reason to the Console.")]
        [SerializeField] private bool logTriggers = true;

        // ── Events ───────────────────────────────────────────────────────────

        /// <summary>Fires when a teacher response has been received and is ready to dispatch.</summary>
        public event Action<ARIATeacherResponse> OnResponseReady;

        /// <summary>Fires when the current step advances, passing the new step name and index.</summary>
        public event Action<string, int> OnStepAdvanced;

        /// <summary>Fires when the session is reset, passing the new session ID.</summary>
        public event Action<string> OnSessionReset;

        /// <summary>Fires when machine state changes.</summary>
        public event Action<string> OnMachineStateChanged;

        /// <summary>Fires when session mode changes.</summary>
        public event Action<string> OnSessionModeChanged;

        /// <summary>Fires when the agent directive "flag_safety_incident" is received.</summary>
        public event Action<string, int> OnSafetyIncident;

        // ── Session State ────────────────────────────────────────────────────

        private string _sessionId;
        private string _machineState;
        private string _sessionMode;
        private bool   _requestInFlight;
        private float  _hazardCooldownEnd;
        private float  _lastTriggerTime = -99f;
        private bool   _stepProgressionLocked;

        private const float HazardCooldownSeconds = 12f; // extended: response-based, not send-based
        private const float MinTriggerGapSeconds  = 2f;  // global floor between any two triggers

        private readonly List<ARIAHistoryItem> _history = new List<ARIAHistoryItem>();

        // ── Public Read-Only State ───────────────────────────────────────────

        public bool AutoSendEnabled { get; set; } = true;

        public string SessionId       => _sessionId;
        public string MachineState    => _machineState;
        public string SessionMode     => _sessionMode;
        public int    StepIndex       => StepManager.Instance?.StepIndex ?? 0;
        public bool   RequestInFlight => _requestInFlight;

        public string CurrentStep  => StepManager.Instance?.CurrentStepName ?? "—";
        public int    TotalSteps   => StepManager.Instance?.TotalSteps ?? 0;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;

            _machineState = initialMachineState;
            _sessionMode  = initialSessionMode;
            _sessionId    = Guid.NewGuid().ToString();

            // Bubble StepManager events through SessionManager so existing subscribers don't break
            if (StepManager.Instance != null)
                StepManager.Instance.OnStepAdvanced += (name, idx) => OnStepAdvanced?.Invoke(name, idx);
        }

        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
        }

        private void Start()
        {
            if (ActionExecutor.Instance != null)
                ActionExecutor.Instance.OnPrimaryActionCompleted += HandlePrimaryActionCompleted;
        }

        // ── Public API — Triggers ────────────────────────────────────────────

        /// <summary>
        /// Assemble a sensor payload from the current session state and sensor
        /// readings, then fire a POST /ask request via ARIAClient.
        /// <para>
        /// Blocked silently if: a request is already in-flight, or the client
        /// is on cooldown (unless <paramref name="reason"/> is "HAZARD_NEAR").
        /// </para>
        /// </summary>
        /// <param name="reason">
        /// Trigger reason string matching the server's vocabulary:
        /// "IDLE", "DWELL", "HAZARD_NEAR", "REPEATED_TOUCH", "STUDENT_SPEAKS", "DEFAULT".
        /// </param>
        /// <param name="utterance">
        /// The student's spoken text, if <paramref name="reason"/> is "STUDENT_SPEAKS".
        /// </param>
        /// <param name="sensorOverride">
        /// Optional pre-assembled sensor data. If null, SessionManager pulls
        /// from SensorCollector.Instance (if present).
        /// </param>
        public void TriggerAsk(
            string reason,
            string utterance = "",
            ARIASensorPayload sensorOverride = null)
        {
            if (!AutoSendEnabled && reason != "STUDENT_SPEAKS")
            {
                if (logTriggers)
                    Debug.Log($"[SessionManager] TriggerAsk({reason}) blocked — AutoSend is PAUSED.");
                return;
            }

            if (_requestInFlight)
            {
                if (logTriggers)
                    Debug.Log($"[SessionManager] TriggerAsk({reason}) blocked — request in flight.");
                return;
            }

            // Global minimum gap — prevents any two triggers firing within 2s of each other
            if (Time.time - _lastTriggerTime < MinTriggerGapSeconds)
            {
                if (logTriggers)
                    Debug.Log($"[SessionManager] TriggerAsk({reason}) blocked — minimum gap not met ({Time.time - _lastTriggerTime:F1}s < {MinTriggerGapSeconds}s).");
                return;
            }

            bool isHazard = reason == "HAZARD_NEAR";

            if (isHazard)
            {
                if (Time.time < _hazardCooldownEnd)
                {
                    return;
                }
                // Cooldown stamped on response received, not here — see HandleResponse
                ARIAClient.Instance.OverrideCooldown();
            }
            else if (ARIAClient.Instance.IsOnCooldown)
            {
                if (logTriggers)
                    Debug.Log($"[SessionManager] TriggerAsk({reason}) blocked — cooldown active.");
                return;
            }

            _lastTriggerTime = Time.time;

            ARIASensorPayload payload = sensorOverride ?? BuildPayload(reason, utterance);

            if (logTriggers)
                Debug.Log($"[SessionManager] TriggerAsk → reason={reason} step={CurrentStep}({StepIndex}) state={_machineState}");

            ToastType toastType = reason == "HAZARD_NEAR" ? ToastType.Warning : ToastType.Info;
            ARIAToast.Show(
                $"→ ARIA  [{reason}]",
                $"Step {StepIndex + 1}/{TotalSteps}: {CurrentStep}  ·  {_machineState}  ·  {_sessionMode}",
                toastType,
                2.5f
            );

            _requestInFlight = true;

            if (useStreaming && ARIAStreamClient.Instance != null)
            {
                ARIAStreamClient.Instance.SendStreamingAsk(
                    payload,
                    onComplete: response => HandleResponse(response, utterance),
                    onError:    error    =>
                    {
                        _requestInFlight = false;
                        Debug.LogWarning($"[SessionManager] /ask-stream failed: {error}");
                    }
                );
            }
            else
            {
                ARIAClient.Instance.SendAskRequest(
                    payload,
                    onSuccess: response => HandleResponse(response, utterance),
                    onError:   error    =>
                    {
                        _requestInFlight = false;
                        Debug.LogWarning($"[SessionManager] /ask failed: {error}");
                    }
                );
            }
        }

        // ── Public API — Session Control ─────────────────────────────────────

        /// <summary>
        /// Reset the session: new GUID, clear history, step back to 0.
        /// Does NOT reset machine state or session mode.
        /// </summary>
        public void ResetSession()
        {
            _sessionId         = Guid.NewGuid().ToString();
            _requestInFlight   = false;
            _hazardCooldownEnd = 0f;
            _lastTriggerTime   = -99f;
            _history.Clear();

            StepManager.Instance?.JumpToStep(0);
            ARIAClient.Instance.OverrideCooldown();

            Debug.Log($"[SessionManager] Session reset. New ID: {_sessionId}");
            OnSessionReset?.Invoke(_sessionId);
        }

        /// <summary>Request step advance (delegates to StepManager — may be ignored if completion mode doesn't allow it).</summary>
        public void AdvanceStep()
        {
            if (_stepProgressionLocked)
            {
                Debug.Log("[SessionManager] AdvanceStep: locked.");
                ARIAToast.Show("Locked", "Complete the current task first.", ToastType.Warning, 2f);
                return;
            }
            StepManager.Instance?.ForceAdvance();
        }

        /// <summary>Jump to a specific step index.</summary>
        public void SetStep(int index)
        {
            StepManager.Instance?.JumpToStep(index);
            Debug.Log($"[SessionManager] Step set → [{StepIndex}] {CurrentStep}");
            OnStepAdvanced?.Invoke(CurrentStep, StepIndex);
        }

        /// <summary>Update the machine state and sync it to AnchorRegistry.</summary>
        public void SetMachineState(string state)
        {
            _machineState = state;

            if (AnchorRegistry.Instance != null)
                AnchorRegistry.Instance.SetMachineState(state);

            OnMachineStateChanged?.Invoke(state);
        }

        /// <summary>Update the session mode (instructional, quiz_mode, freeplay, etc.).</summary>
        public void SetSessionMode(string mode)
        {
            _sessionMode = mode;
            OnSessionModeChanged?.Invoke(mode);
        }

        /// <summary>
        /// Append a history turn manually. Useful for injecting utterances before
        /// the server round-trip completes, or seeding history on load.
        /// </summary>
        public void AppendHistory(string role, string content)
        {
            _history.Add(new ARIAHistoryItem(role, content));
            TrimHistory();
        }

        // ── Private — Payload Assembly ───────────────────────────────────────

        private ARIASensorPayload BuildPayload(string reason, string utterance)
        {
            var payload = new ARIASensorPayload
            {
                session_id     = _sessionId,
                machine_state  = _machineState,
                session_mode   = _sessionMode,
                current_step   = CurrentStep,
                step_index     = StepIndex,
                total_steps    = TotalSteps,
                utterance      = utterance ?? "",
                trigger_reason = reason,
                history        = new List<ARIAHistoryItem>(_history)
            };

            payload.StampNow();

            // Pull live sensor readings from SensorCollector if available
            if (SensorCollector.Instance != null)
            {
                ISensorProvider sensors = SensorCollector.Instance.Provider;
                if (sensors != null)
                {
                    payload.gaze                   = sensors.GetGazeInfo();
                    payload.idle_seconds           = sensors.GetIdleSeconds();
                    payload.hazard                 = sensors.GetHazardInfo();
                    payload.repeated_touches       = sensors.GetRepeatedTouchInfo();
                    payload.head_rotation_variance = sensors.GetHeadRotationVariance();
                }
            }

            return payload;
        }

        // ── Private — Response Handling ──────────────────────────────────────

        private void HandleResponse(ARIATeacherResponse response, string studentUtterance)
        {
            _requestInFlight = false;

            // Stamp hazard cooldown here (response-based), not at send time.
            // This prevents re-triggering while TTS is still playing.
            _hazardCooldownEnd = Time.time + HazardCooldownSeconds;
            _lastTriggerTime   = Time.time;

            // Append this exchange to history
            if (!string.IsNullOrEmpty(studentUtterance))
                _history.Add(new ARIAHistoryItem("user", studentUtterance));

            if (!string.IsNullOrEmpty(response.speech))
                _history.Add(new ARIAHistoryItem("assistant", response.speech));

            TrimHistory();

            // Handle agent directive before firing the event so downstream
            // systems see an already-processed session state.
            if (response.HasAgentDirective)
                ProcessAgentDirective(response.agent_directive);

            OnResponseReady?.Invoke(response);
        }

        private void TrimHistory()
        {
            int excess = _history.Count - maxHistoryTurns;
            if (excess > 0)
                _history.RemoveRange(0, excess);
        }

        // ── Private — Agent Directive ────────────────────────────────────────

        private void ProcessAgentDirective(string directive)
        {
            if (string.IsNullOrEmpty(directive)) return;

            // skip_to_step:N
            if (directive.StartsWith("skip_to_step:", StringComparison.OrdinalIgnoreCase))
            {
                string indexStr = directive.Substring("skip_to_step:".Length).Trim();
                if (int.TryParse(indexStr, out int targetIndex))
                {
                    Debug.Log($"[ARIA Agent] Directive: skip_to_step → {targetIndex}");
                    SetStep(targetIndex);
                }
                else
                {
                    Debug.LogWarning($"[ARIA Agent] skip_to_step: invalid index \"{indexStr}\"");
                }
                return;
            }

            // switch_mode:X
            if (directive.StartsWith("switch_mode:", StringComparison.OrdinalIgnoreCase))
            {
                string mode = directive.Substring("switch_mode:".Length).Trim();
                Debug.Log($"[ARIA Agent] Directive: switch_mode → {mode}");
                SetSessionMode(mode);
                return;
            }

            // start_timer:N
            if (directive.StartsWith("start_timer:", StringComparison.OrdinalIgnoreCase))
            {
                string secStr = directive.Substring("start_timer:".Length).Trim();
                if (int.TryParse(secStr, out int sec))
                    Debug.Log($"[ARIA Agent] Timer started: {sec}s (wire CountdownTimer.cs to display)");
                return;
            }

            switch (directive)
            {
                case "advance_step":
                    // LLM requests step advance — StepManager decides if completion mode allows it
                    StepManager.Instance?.RequestAdvanceFromLLM();
                    break;

                case "lock_step_progression":
                    _stepProgressionLocked = true;
                    Debug.Log("[ARIA Agent] Step progression locked.");
                    break;

                case "unlock_step_progression":
                    _stepProgressionLocked = false;
                    Debug.Log("[ARIA Agent] Step progression unlocked.");
                    break;

                case "reset_scene":
                    ScenePropertyController.ResetAll();
                    AnimationSpeedController.Reset();
                    ActionExecutor.Instance?.CancelAll();
                    Debug.Log("[ARIA Agent] Scene reset.");
                    break;

                case "flag_safety_incident":
                    Debug.LogWarning($"[ARIA Agent] Safety incident flagged at step {CurrentStep} ({StepIndex}).");
                    OnSafetyIncident?.Invoke(CurrentStep, StepIndex);
                    break;

                default:
                    Debug.Log($"[ARIA Agent] Unknown directive: {directive}");
                    break;
            }
        }

        // ── Private — Action Lifecycle ───────────────────────────────────────

        /// <summary>
        /// Called by ActionExecutor when the PRIMARY action completes.
        /// Note: navigate_to re-ask is also handled by ResponseDispatcher to keep
        /// coroutine lifetime scoped there. This hook is reserved for future
        /// analytics and step-completion logic.
        /// </summary>
        private void HandlePrimaryActionCompleted(string actionType)
        {
            Debug.Log($"[SessionManager] Primary action completed: {actionType}");
        }

        private IEnumerator ReAskAfterDelay(float delay, string reason)
        {
            yield return new WaitForSeconds(delay);
            if (!_requestInFlight) TriggerAsk(reason);
        }
    }
}
