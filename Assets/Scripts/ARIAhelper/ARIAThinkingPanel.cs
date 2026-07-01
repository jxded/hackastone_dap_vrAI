// ─────────────────────────────────────────────────────────────────────────────
// ARIAThinkingPanel.cs — World-space panel that streams Agnes's reasoning live.
//
// Auto-creates its own Canvas. Zero scene setup needed.
// Call Show() when a streaming request starts, AppendThinking() for each chunk,
// ShowStatus() for status updates, HidePanel() when the response arrives.
//
// Panel appears upper-left of view at 2m so it doesn't block the main scene.
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class ARIAThinkingPanel : MonoBehaviour
    {
        public static ARIAThinkingPanel Instance { get; private set; }

        // Max characters kept in the display buffer (prevent unbounded growth)
        private const int MaxDisplayChars = 3000;

        private const float PanelWidth   = 900f;
        private const float PanelHeight  = 520f;
        private const float CanvasScale  = 0.00115f;

        // Head-locked offset from camera: left-of-centre, slightly up, 2m forward
        private static readonly Vector3 LocalOffset = new Vector3(-0.52f, 0.18f, 2.1f);

        // ── UI refs ──────────────────────────────────────────────────────────
        private Canvas         _canvas;
        private CanvasGroup    _canvasGroup;
        private TextMeshProUGUI _headerText;
        private TextMeshProUGUI _bodyText;
        private TextMeshProUGUI _statusText;

        // ── State ────────────────────────────────────────────────────────────
        private readonly StringBuilder _buffer = new StringBuilder();
        private float  _startTime;
        private bool   _visible;
        private Coroutine _fadeCoroutine;

        // ── Singleton ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);
            BuildPanel();
            _canvasGroup.alpha = 0f;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (_visible && _headerText != null)
            {
                float elapsed = Time.time - _startTime;
                _headerText.text = $"ARIA is thinking... [{elapsed:F0}s]";
            }
        }

        // ── Public API ────────────────────────────────────────────────────────

        public static void Show()
        {
            EnsureInstance();
            Instance._Show();
        }

        public static void AppendThinking(string chunk)
        {
            EnsureInstance();
            Instance._AppendThinking(chunk);
        }

        public static void ShowStatus(string status)
        {
            EnsureInstance();
            Instance._ShowStatus(status);
        }

        public static void HidePanel()
        {
            if (Instance != null) Instance._Hide();
        }

        // ── Private impl ─────────────────────────────────────────────────────

        private void _Show()
        {
            _buffer.Clear();
            _startTime = Time.time;
            _visible   = true;

            if (_bodyText   != null) _bodyText.text   = "";
            if (_statusText != null) _statusText.text = "";
            if (_headerText != null) _headerText.text = "ARIA is thinking...";

            Fade(1f, 0.25f);
        }

        private void _AppendThinking(string chunk)
        {
            _buffer.Append(chunk);

            // Trim if over limit (keep tail — most recent reasoning)
            if (_buffer.Length > MaxDisplayChars)
            {
                string full = _buffer.ToString();
                _buffer.Clear();
                _buffer.Append(full.Substring(full.Length - MaxDisplayChars));
            }

            if (_bodyText != null)
                _bodyText.text = _buffer.ToString();
        }

        private void _ShowStatus(string status)
        {
            if (_statusText != null)
                _statusText.text = status;
        }

        private void _Hide()
        {
            _visible = false;
            Fade(0f, 0.6f);
        }

        private void Fade(float target, float duration)
        {
            if (_fadeCoroutine != null) StopCoroutine(_fadeCoroutine);
            _fadeCoroutine = StartCoroutine(FadeCoroutine(target, duration));
        }

        private IEnumerator FadeCoroutine(float target, float duration)
        {
            float start   = _canvasGroup.alpha;
            float elapsed = 0f;
            while (elapsed < duration)
            {
                elapsed         += Time.deltaTime;
                _canvasGroup.alpha = Mathf.Lerp(start, target, elapsed / duration);
                yield return null;
            }
            _canvasGroup.alpha = target;
        }

        // ── Canvas construction ───────────────────────────────────────────────

        private void BuildPanel()
        {
            var canvasGO = new GameObject("[ARIAThinkingPanel Canvas]");
            canvasGO.transform.SetParent(transform, false);

            _canvas            = canvasGO.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.WorldSpace;

            _canvasGroup = canvasGO.AddComponent<CanvasGroup>();

            canvasGO.AddComponent<CanvasScaler>();
            canvasGO.AddComponent<GraphicRaycaster>();

            // Head-lock: parent to camera
            if (Camera.main != null)
            {
                canvasGO.transform.SetParent(Camera.main.transform, false);
                _canvas.worldCamera = Camera.main;
            }
            canvasGO.transform.localPosition = LocalOffset;
            canvasGO.transform.localRotation = Quaternion.identity;
            canvasGO.transform.localScale    = Vector3.one * CanvasScale;

            var rt       = canvasGO.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(PanelWidth, PanelHeight);

            // Background
            var bg      = new GameObject("Background");
            bg.transform.SetParent(canvasGO.transform, false);
            var bgRect  = bg.AddComponent<RectTransform>();
            bgRect.anchorMin   = Vector2.zero;
            bgRect.anchorMax   = Vector2.one;
            bgRect.offsetMin   = Vector2.zero;
            bgRect.offsetMax   = Vector2.zero;
            var bgImg   = bg.AddComponent<Image>();
            bgImg.color = new Color(0.06f, 0.07f, 0.10f, 0.93f);

            // Left accent bar (teal)
            var bar       = new GameObject("AccentBar");
            bar.transform.SetParent(canvasGO.transform, false);
            var barRect   = bar.AddComponent<RectTransform>();
            barRect.anchorMin  = new Vector2(0f, 0f);
            barRect.anchorMax  = new Vector2(0f, 1f);
            barRect.pivot      = new Vector2(0f, 0.5f);
            barRect.offsetMin  = Vector2.zero;
            barRect.offsetMax  = new Vector2(5f, 0f);
            bar.AddComponent<Image>().color = new Color(0f, 0.749f, 0.737f); // teal

            // Header row
            const float headerH = 48f;
            _headerText = MakeTMP(canvasGO.transform, "Header",
                anchorMin: new Vector2(0f, 1f), anchorMax: new Vector2(1f, 1f),
                pivot: new Vector2(0.5f, 1f),
                offsetMin: new Vector2(18f, -headerH), offsetMax: new Vector2(-12f, -4f),
                fontSize: 28, bold: true, color: new Color(0f, 0.9f, 0.87f));

            // Divider
            var divGO   = new GameObject("Divider");
            divGO.transform.SetParent(canvasGO.transform, false);
            var divRect = divGO.AddComponent<RectTransform>();
            divRect.anchorMin  = new Vector2(0f, 1f);
            divRect.anchorMax  = new Vector2(1f, 1f);
            divRect.pivot      = new Vector2(0.5f, 1f);
            divRect.offsetMin  = new Vector2(12f, -(headerH + 6f));
            divRect.offsetMax  = new Vector2(-12f, -(headerH + 4f));
            divGO.AddComponent<Image>().color = new Color(0f, 0.749f, 0.737f, 0.35f);

            // Status line (bottom)
            const float statusH = 32f;
            _statusText = MakeTMP(canvasGO.transform, "Status",
                anchorMin: new Vector2(0f, 0f), anchorMax: new Vector2(1f, 0f),
                pivot: new Vector2(0.5f, 0f),
                offsetMin: new Vector2(18f, 6f), offsetMax: new Vector2(-12f, 6f + statusH),
                fontSize: 20, bold: false, color: new Color(0.4f, 0.45f, 0.5f));

            // Body — thinking text
            _bodyText = MakeTMP(canvasGO.transform, "Body",
                anchorMin: Vector2.zero, anchorMax: Vector2.one,
                pivot: new Vector2(0.5f, 0.5f),
                offsetMin: new Vector2(18f, statusH + 10f),
                offsetMax: new Vector2(-12f, -(headerH + 14f)),
                fontSize: 21, bold: false, color: new Color(0.78f, 0.82f, 0.87f));
            _bodyText.enableWordWrapping = true;
            _bodyText.overflowMode       = TextOverflowModes.Truncate;
            _bodyText.verticalAlignment  = VerticalAlignmentOptions.Bottom;
        }

        private static TextMeshProUGUI MakeTMP(
            Transform parent,
            string name,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot,
            Vector2 offsetMin, Vector2 offsetMax,
            int fontSize, bool bold, Color color)
        {
            var go   = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rect        = go.AddComponent<RectTransform>();
            rect.anchorMin  = anchorMin;
            rect.anchorMax  = anchorMax;
            rect.pivot      = pivot;
            rect.offsetMin  = offsetMin;
            rect.offsetMax  = offsetMax;
            var tmp         = go.AddComponent<TextMeshProUGUI>();
            tmp.fontSize    = fontSize;
            tmp.fontStyle   = bold ? FontStyles.Bold : FontStyles.Normal;
            tmp.color       = color;
            tmp.alignment   = TextAlignmentOptions.TopLeft;
            tmp.overflowMode = TextOverflowModes.Overflow;
            return tmp;
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static void EnsureInstance()
        {
            if (Instance != null) return;
            var go = new GameObject("[ARIAThinkingPanel]");
            go.AddComponent<ARIAThinkingPanel>();
        }

        private void LateUpdate()
        {
            // Assign worldCamera late in case XR camera isn't tagged MainCamera at Awake
            if (_canvas != null && _canvas.worldCamera == null)
                _canvas.worldCamera = Camera.main;

            // Re-parent to camera if it changed (e.g. XR rig init)
            if (_canvas != null && Camera.main != null
                && _canvas.transform.parent != Camera.main.transform)
            {
                _canvas.transform.SetParent(Camera.main.transform, false);
                _canvas.transform.localPosition = LocalOffset;
                _canvas.transform.localRotation = Quaternion.identity;
            }
        }
    }
}
