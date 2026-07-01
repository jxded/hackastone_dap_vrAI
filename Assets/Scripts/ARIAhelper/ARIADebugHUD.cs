// ─────────────────────────────────────────────────────────────────────────────
// ARIADebugHUD.cs — Live session state overlay using TextMeshPro.
//
// Zero scene setup: add this component to any persistent GameObject and it
// creates its own Canvas + TMP text automatically. Toggle with the configured
// key (default: backtick `). Remove from builds before shipping.
//
// Shows: session ID, step, machine state, session mode, request in-flight,
//        cooldown countdown, last trigger, last action + target, last speech.
//
// Depends on: SessionManager.cs, ARIAClient.cs, TextMeshPro package.
// ─────────────────────────────────────────────────────────────────────────────

using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class ARIADebugHUD : MonoBehaviour
    {
        // ── Inspector ────────────────────────────────────────────────────────

        [Header("Display")]
        [Tooltip("Key to toggle the HUD on/off.")]
        [SerializeField] private Key toggleKey = Key.Backquote;

        [Tooltip("Corner of the screen to anchor the panel.")]
        [SerializeField] private Corner anchor = Corner.TopLeft;

        [Tooltip("Opacity of the background panel (0 = invisible, 1 = solid).")]
        [Range(0f, 1f)]
        [SerializeField] private float backgroundAlpha = 0.72f;

        [Tooltip("Font size for the HUD text.")]
        [SerializeField] private int fontSize = 13;

        [Tooltip("Assign a TMP_Text component to use an existing UI element instead of the auto-created one.")]
        [SerializeField] private TMP_Text externalText;

        [Header("Tracked State")]
        [Tooltip("How many characters of the last speech line to show before truncating.")]
        [SerializeField] private int speechTruncate = 52;

        public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

        // ── Runtime state ────────────────────────────────────────────────────

        private TMP_Text    _text;
        private GameObject  _panel;
        private CanvasGroup _canvasGroup;
        private bool        _visible = true;

        private string  _lastAction   = "—";
        private string  _lastTarget   = "";
        private string  _lastSpeech   = "—";
        private float   _cooldownEnd;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Start()
        {
            if (externalText != null)
            {
                _text = externalText;
            }
            else
            {
                BuildCanvas();
            }

            SubscribeToEvents();
        }

        private void OnDestroy()
        {
            UnsubscribeFromEvents();
        }

        private void Update()
        {
            if (Keyboard.current != null && Keyboard.current[toggleKey].wasPressedThisFrame)
                SetVisible(!_visible);

            if (_visible)
                RefreshText();
        }

        // ── Event subscriptions ──────────────────────────────────────────────

        private void SubscribeToEvents()
        {
            if (SessionManager.Instance == null) return;

            SessionManager.Instance.OnResponseReady += OnResponse;
        }

        private void UnsubscribeFromEvents()
        {
            if (SessionManager.Instance == null) return;

            SessionManager.Instance.OnResponseReady -= OnResponse;
        }

        private void OnResponse(ARIATeacherResponse r)
        {
            _lastAction  = r.action ?? "none";
            _lastTarget  = string.IsNullOrEmpty(r.target) ? "" : $" → {r.target}";
            _lastSpeech  = r.speech?.Length > speechTruncate
                         ? r.speech.Substring(0, speechTruncate) + "…"
                         : (r.speech ?? "");
            _cooldownEnd = Time.time + r.next_trigger_seconds;

            // Capture the trigger that caused this response from the last payload
            // (SessionManager logs it; we infer it from the echoed utterance_heard)
        }

        // ── Text refresh ─────────────────────────────────────────────────────

        private void RefreshText()
        {
            if (_text == null) return;

            var sm = SessionManager.Instance;
            if (sm == null)
            {
                _text.text = "<color=#888>SessionManager not found.</color>";
                return;
            }

            bool   inFlight  = sm.RequestInFlight;
            bool   onCooldown = ARIAClient.Instance != null && ARIAClient.Instance.IsOnCooldown;
            float  cooldownLeft = Mathf.Max(0f, _cooldownEnd - Time.time);
            string shortId   = sm.SessionId.Length > 8 ? sm.SessionId.Substring(0, 8) : sm.SessionId;

            // Colour helpers
            string Col(string text, string hex)  => $"<color=#{hex}>{text}</color>";
            string Bold(string text)             => $"<b>{text}</b>";

            string flightDot  = inFlight   ? Col("●", "FF6B6B") : Col("●", "4CAF50");
            string coolStr    = onCooldown  ? Col($"{cooldownLeft:F1}s", "FFA726") : Col("—", "888888");
            string stateCol   = StateColour(sm.MachineState);
            string modeCol    = ModeColour(sm.SessionMode);

            _text.text =
                $"{Bold(Col("ARIA  DEBUG", "AAAAAA"))}\n" +
                $"<size=10><color=#555>────────────────────</color></size>\n" +
                $"{Bold("Session")}   {Col(shortId, "BBBBBB")}\n" +
                $"{Bold("Step")}      {Col($"{sm.StepIndex + 1}/{sm.TotalSteps}", "FFFFFF")}  {Col(sm.CurrentStep, "CCCCCC")}\n" +
                $"{Bold("State")}     {Col(sm.MachineState, stateCol)}\n" +
                $"{Bold("Mode")}      {Col(sm.SessionMode, modeCol)}\n" +
                $"<size=10><color=#555>────────────────────</color></size>\n" +
                $"{Bold("In-flight")} {flightDot}\n" +
                $"{Bold("Cooldown")}  {coolStr}\n" +
                $"<size=10><color=#555>────────────────────</color></size>\n" +
                $"{Bold("Action")}    {Col(_lastAction + _lastTarget, "E0E0E0")}\n" +
                $"{Bold("Speech")}    {Col($"\"{_lastSpeech}\"", "B0C4DE")}";
        }

        // ── Colour coding ────────────────────────────────────────────────────

        private static string StateColour(string state) => state switch
        {
            "idle"      => "888888",
            "setup"     => "FFA726",
            "purging"   => "42A5F5",
            "printing"  => "EF5350",
            "cooldown"  => "AB47BC",
            "unloading" => "FF7043",
            _           => "FFFFFF"
        };

        private static string ModeColour(string mode) => mode switch
        {
            "instructional"   => "66BB6A",
            "safety_briefing" => "EF5350",
            "demo"            => "42A5F5",
            "troubleshooting" => "FFA726",
            "quiz_mode"       => "AB47BC",
            "freeplay"        => "26C6DA",
            _                 => "FFFFFF"
        };

        // ── Visibility ────────────────────────────────────────────────────────

        private void SetVisible(bool visible)
        {
            _visible = visible;
            if (_canvasGroup != null)
                _canvasGroup.alpha = visible ? 1f : 0f;
            else if (_text != null)
                _text.gameObject.SetActive(visible);
        }

        // ── Canvas construction ──────────────────────────────────────────────

        private void BuildCanvas()
        {
            // Root canvas — WorldSpace so it renders in both eyes on Quest
            var canvasGO          = new GameObject("[ARIADebugHUD Canvas]");
            canvasGO.transform.SetParent(transform, false);

            var canvas            = canvasGO.AddComponent<Canvas>();
            canvas.renderMode     = RenderMode.WorldSpace;
            canvas.worldCamera    = Camera.main;

            canvasGO.transform.SetParent(Camera.main.transform, false);
            canvasGO.transform.localPosition = new Vector3(0f, 0f, 2.5f);
            canvasGO.transform.localRotation = Quaternion.identity;
            canvasGO.transform.localScale    = new Vector3(0.0016f, 0.0016f, 0.0016f);

            var scaler             = canvasGO.AddComponent<CanvasScaler>();
            scaler.uiScaleMode     = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor     = 1f;

            canvasGO.AddComponent<GraphicRaycaster>();
            var pcType = System.Type.GetType("Oculus.Interaction.PointableCanvas, Oculus.Interaction.Runtime");
            if (pcType != null) canvasGO.AddComponent(pcType);

            // Background panel
            _panel = new GameObject("Panel");
            _panel.transform.SetParent(canvasGO.transform, false);

            var panelRect = _panel.AddComponent<RectTransform>();
            panelRect.sizeDelta = new Vector2(280, 210);
            ApplyAnchor(panelRect, anchor);

            var bg       = _panel.AddComponent<Image>();
            bg.color     = new Color(0.05f, 0.05f, 0.05f, backgroundAlpha);

            _canvasGroup        = _panel.AddComponent<CanvasGroup>();
            _canvasGroup.blocksRaycasts = false;

            // TMP text
            var textGO = new GameObject("Text");
            textGO.transform.SetParent(_panel.transform, false);

            var textRect         = textGO.AddComponent<RectTransform>();
            textRect.anchorMin   = Vector2.zero;
            textRect.anchorMax   = Vector2.one;
            textRect.offsetMin   = new Vector2(10f,  8f);
            textRect.offsetMax   = new Vector2(-8f, -8f);

            _text                        = textGO.AddComponent<TextMeshProUGUI>();
            _text.fontSize               = fontSize;
            _text.color                  = Color.white;
            _text.richText               = true;
            _text.overflowMode           = TextOverflowModes.Overflow;
            _text.textWrappingMode       = TextWrappingModes.NoWrap;
            _text.raycastTarget          = false;

            // Fit panel height to text content
            var fitter             = _panel.AddComponent<ContentSizeFitter>();
            fitter.verticalFit     = ContentSizeFitter.FitMode.PreferredSize;
            fitter.horizontalFit   = ContentSizeFitter.FitMode.Unconstrained;
        }

        private static void ApplyAnchor(RectTransform rt, Corner corner)
        {
            // Canvas-pixel offsets matching the ARIAToast WorldSpace coordinate system.
            // At scale 0.0016 and 2.5m forward: ±650px ≈ ±1.04m from view centre.
            const float offX = 650f;
            const float offY = 295f;
            rt.anchorMin = rt.anchorMax = Vector2.zero;
            switch (corner)
            {
                case Corner.TopLeft:
                    rt.pivot = new Vector2(0f, 1f);
                    rt.anchoredPosition = new Vector2(-offX, offY);
                    break;
                case Corner.TopRight:
                    rt.pivot = new Vector2(1f, 1f);
                    rt.anchoredPosition = new Vector2(offX, offY);
                    break;
                case Corner.BottomLeft:
                    rt.pivot = new Vector2(0f, 0f);
                    rt.anchoredPosition = new Vector2(-offX, -offY);
                    break;
                case Corner.BottomRight:
                    rt.pivot = new Vector2(1f, 0f);
                    rt.anchoredPosition = new Vector2(offX, -offY);
                    break;
            }
        }
    }
}
