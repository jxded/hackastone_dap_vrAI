// ─────────────────────────────────────────────────────────────────────────────
// ARIAThinkingBudgetSlider.cs
//
// Inspector slider that controls Agnes's thinking_budget at runtime.
// Disabled automatically (greyed out, label updated) when Fast Mode (Groq) is
// active, because thinking budget has no effect on Groq responses.
//
// HOW TO SET UP:
//   1. Add this component to any persistent GameObject (e.g. the ARIA Manager).
//   2. Create a UI Slider in your inspector panel Canvas. Set:
//        Min Value = 0, Max Value = 512, Whole Numbers = true
//   3. Drag the Slider into the "Budget Slider" slot.
//   4. Optionally drag a TMP label into "Value Label" — it shows the current value.
//   5. Optionally drag a CanvasGroup into "Slider Group" for proper greying-out.
//
// Depends on: ARIAFastModeToggle.OnFastModeChanged (static event)
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class ARIAThinkingBudgetSlider : MonoBehaviour
    {
        [Header("UI References")]
        [Tooltip("The Slider. Set Min=0, Max=512, Whole Numbers=true in its Inspector.")]
        [SerializeField] private Slider budgetSlider;

        [Tooltip("TMP label showing current budget / disabled state.")]
        [SerializeField] private TextMeshProUGUI valueLabel;

        [Tooltip("CanvasGroup wrapping the slider row. Used to grey out when Groq is active. " +
                 "Leave empty and the slider's interactable flag is used instead.")]
        [SerializeField] private CanvasGroup sliderGroup;

        [Header("Server")]
        [SerializeField] private string serverUrl = "http://localhost:8000";

        [Header("Behaviour")]
        [Tooltip("Seconds to wait after the slider stops moving before sending to the server. " +
                 "Prevents a flood of requests while dragging.")]
        [SerializeField] private float sendDelay = 0.4f;

        // ── Private state ─────────────────────────────────────────────────────

        private bool  _agnesActive = true;   // inverse of fast mode
        private bool  _busy        = false;
        private float _pendingSend  = -1f;   // Time.time when we should send

        // ── Lifecycle ─────────────────────────────────────────────────────────

        private void Start()
        {
            if (budgetSlider != null)
                budgetSlider.onValueChanged.AddListener(OnSliderMoved);

            // Listen for fast-mode changes from the toggle button
            ARIAFastModeToggle.OnFastModeChanged += OnFastModeChanged;

            // Fetch initial state from server (fast-mode + current budget)
            StartCoroutine(FetchInitialState());
        }

        private void OnDestroy()
        {
            ARIAFastModeToggle.OnFastModeChanged -= OnFastModeChanged;
        }

        private void Update()
        {
            // Debounced send — fires sendDelay seconds after the last slider move
            if (_pendingSend > 0f && Time.time >= _pendingSend && !_busy)
            {
                _pendingSend = -1f;
                StartCoroutine(SendBudgetToServer((int)budgetSlider.value));
            }
        }

        // ── Fast-mode listener ────────────────────────────────────────────────

        private void OnFastModeChanged(bool isFastMode)
        {
            _agnesActive = !isFastMode;
            SetInteractable(_agnesActive);
            RefreshLabel();
        }

        // ── Slider callback ───────────────────────────────────────────────────

        private void OnSliderMoved(float value)
        {
            if (!_agnesActive) return;
            RefreshLabel();
            _pendingSend = Time.time + sendDelay;  // reset debounce window
        }

        // ── Initial state ─────────────────────────────────────────────────────

        private IEnumerator FetchInitialState()
        {
            // 1. Fast-mode state
            using (var req = UnityWebRequest.Get(serverUrl + "/fast-mode"))
            {
                req.timeout = 5;
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success)
                {
                    var data = JsonUtility.FromJson<FastModeResponse>(req.downloadHandler.text);
                    _agnesActive = !data.fast_mode;
                }
            }

            // 2. Current thinking budget
            using (var req = UnityWebRequest.Get(serverUrl + "/settings/thinking-budget"))
            {
                req.timeout = 5;
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success && budgetSlider != null)
                {
                    var data = JsonUtility.FromJson<BudgetResponse>(req.downloadHandler.text);
                    // Suppress the onValueChanged callback while setting programmatically
                    budgetSlider.onValueChanged.RemoveListener(OnSliderMoved);
                    budgetSlider.value = Mathf.Clamp(data.thinking_budget, budgetSlider.minValue, budgetSlider.maxValue);
                    budgetSlider.onValueChanged.AddListener(OnSliderMoved);
                }
            }

            SetInteractable(_agnesActive);
            RefreshLabel();
        }

        // ── Server POST ───────────────────────────────────────────────────────

        private IEnumerator SendBudgetToServer(int budget)
        {
            _busy = true;
            string body = $"{{\"budget\":{budget}}}";
            var req = new UnityWebRequest(serverUrl + "/settings/thinking-budget", "POST");
            req.uploadHandler   = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = 5;
            yield return req.SendWebRequest();

            if (req.result != UnityWebRequest.Result.Success)
                Debug.LogWarning($"[ThinkingBudgetSlider] Failed to set budget: {req.error}");
            else
                Debug.Log($"[ThinkingBudgetSlider] thinking_budget → {budget}");

            req.Dispose();
            _busy = false;
        }

        // ── UI helpers ────────────────────────────────────────────────────────

        private void SetInteractable(bool interactable)
        {
            if (sliderGroup != null)
            {
                sliderGroup.alpha          = interactable ? 1f : 0.35f;
                sliderGroup.interactable   = interactable;
                sliderGroup.blocksRaycasts = interactable;
            }
            else if (budgetSlider != null)
            {
                budgetSlider.interactable = interactable;
            }
        }

        private void RefreshLabel()
        {
            if (valueLabel == null) return;

            if (!_agnesActive)
            {
                valueLabel.text = "Thinking: <color=green>N/A (Fast Mode)</color>";
                return;
            }

            int budget = budgetSlider != null ? (int)budgetSlider.value : 0;
            string description = budget switch
            {
                0       => "<color=grey>off</color>",
                <= 32   => "<color=#94a3b8>minimal</color>",
                <= 128  => "<color=#a78bfa>standard</color>",
                <= 256  => "<color=#818cf8>thorough</color>",
                _       => "<color=#6366f1>maximum</color>",
            };
            valueLabel.text = $"Thinking: <color=white>{budget}</color> tok — {description}";
        }

        // ── Response types ────────────────────────────────────────────────────

        [System.Serializable] private class FastModeResponse { public bool fast_mode; }
        [System.Serializable] private class BudgetResponse   { public int  thinking_budget; }
    }
}
