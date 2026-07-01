// ─────────────────────────────────────────────────────────────────────────────
// ARIAToast.cs — Lightweight runtime toast notification overlay.
//
// Zero setup required: ARIAToast creates its own Canvas programmatically when
// first called. No prefabs, no scene objects. Just call:
//
//     ARIAToast.Show("Title", "Body text here", ToastType.Info);
//
// Toasts appear in four head-locked corners — each ToastType routes to its
// own corner so different notification categories never stack on each other:
//
//   TopLeft     — Thinking        (teal)   ARIA deliberation previews
//   TopRight    — AgentDirective  (purple) system meta-commands
//   BottomLeft  — Info / Warning / Error   operational feedback (default)
//   BottomRight — reserved
//
// Canvas is World Space at 2m forward (VR-correct; no stereo split).
// Source citations route through ARIASourcePanel, not this class.
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public enum ToastType
    {
        Info,           // blue   — general feedback              → BottomLeft
        AgentDirective, // purple — agent meta-command received   → TopRight
        Warning,        // orange — non-critical issue            → BottomLeft
        Error,          // red    — something went wrong          → BottomLeft
        Thinking        // teal   — Agnes internal reasoning block → TopLeft
    }

    public class ARIAToast : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static ARIAToast Instance { get; private set; }

        // ── Config (all Inspector-editable; changes take effect on next Play) ──

        [Header("Layout")]
        [SerializeField] private float toastWidth         = 500f;
        [SerializeField] private float toastHeight        = 88f;
        [SerializeField] private float thinkingToastWidth = 700f;
        [SerializeField] private int   maxVisiblePerCorner = 2;

        [Header("Font Sizes")]
        [SerializeField] private int titleFontSize        = 32;
        [SerializeField] private int bodyFontSize         = 25;
        [SerializeField] private int thinkingBodyFontSize = 22;

        [Header("Timing")]
        [SerializeField] private float fadeInTime  = 0.18f;
        [SerializeField] private float fadeOutTime = 0.35f;

        private const float DefaultDuration = 4f;

        private static readonly Color PanelBg = new Color(0.949f, 0.957f, 0.980f, 0.93f);

        private static readonly Dictionary<ToastType, Color> AccentColors = new Dictionary<ToastType, Color>
        {
            { ToastType.Info,           new Color(0.216f, 0.490f, 1.000f) }, // blue
            { ToastType.AgentDirective, new Color(0.529f, 0.294f, 1.000f) }, // purple
            { ToastType.Warning,        new Color(1.000f, 0.620f, 0.110f) }, // orange
            { ToastType.Error,          new Color(0.843f, 0.196f, 0.196f) }, // red
            { ToastType.Thinking,       new Color(0.000f, 0.749f, 0.737f) }, // teal
        };

        // ── Corner routing ───────────────────────────────────────────────────

        private enum Corner { BottomLeft, TopLeft, TopRight, BottomRight }

        private static readonly Dictionary<ToastType, Corner> TypeToCorner = new Dictionary<ToastType, Corner>
        {
            { ToastType.Info,           Corner.BottomLeft },
            { ToastType.Warning,        Corner.BottomLeft },
            { ToastType.Error,          Corner.BottomLeft },
            { ToastType.AgentDirective, Corner.TopRight   },
            { ToastType.Thinking,       Corner.TopLeft    },
        };

        // ── Internal state ───────────────────────────────────────────────────

        private GameObject _canvasGO;
        private readonly Dictionary<Corner, RectTransform> _containers
            = new Dictionary<Corner, RectTransform>();
        private readonly Dictionary<Corner, Queue<(string title, string body, ToastType type, float duration)>> _queues
            = new Dictionary<Corner, Queue<(string, string, ToastType, float)>>();
        private readonly Dictionary<Corner, int> _visibleCounts
            = new Dictionary<Corner, int>();

        // ── Bootstrap ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            foreach (Corner c in System.Enum.GetValues(typeof(Corner)))
            {
                _queues[c]        = new Queue<(string, string, ToastType, float)>();
                _visibleCounts[c] = 0;
            }

            BuildCanvas();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>
        /// Show a toast. ARIAToast must be present in the scene — add it to your
        /// ARIA Manager GameObject so Inspector layout values are respected.
        /// </summary>
        public static void Show(
            string    title,
            string    body,
            ToastType type     = ToastType.Info,
            float     duration = DefaultDuration)
        {
            if (Instance == null)
            {
                Debug.LogWarning("[ARIAToast] No ARIAToast in scene. Add the component to your ARIA Manager GameObject.");
                return;
            }
            Instance.Enqueue(title, body, type, duration);
        }

        /// <summary>
        /// Tear down and rebuild all containers using current Inspector values.
        /// Call during Play to apply layout changes without restarting.
        /// </summary>
        [ContextMenu("Rebuild Canvas")]
        public void RebuildCanvas()
        {
            // Destroy all existing container GOs
            foreach (var kvp in _containers)
                if (kvp.Value != null) Destroy(kvp.Value.gameObject);
            _containers.Clear();

            foreach (Corner c in System.Enum.GetValues(typeof(Corner)))
            {
                _queues[c]        = new Queue<(string, string, ToastType, float)>();
                _visibleCounts[c] = 0;
            }

            BuildCanvas();
        }

        // ── Queue management ─────────────────────────────────────────────────

        private void Enqueue(string title, string body, ToastType type, float duration)
        {
            Corner corner = TypeToCorner.TryGetValue(type, out var c) ? c : Corner.BottomLeft;

            if (_visibleCounts[corner] >= maxVisiblePerCorner)
            {
                _queues[corner].Enqueue((title, body, type, duration));
                return;
            }

            StartCoroutine(ShowToastCoroutine(title, body, type, duration, corner));
        }

        private void OnToastDismissed(Corner corner)
        {
            _visibleCounts[corner]--;
            if (_queues[corner].Count > 0)
            {
                var (t, b, type, dur) = _queues[corner].Dequeue();
                StartCoroutine(ShowToastCoroutine(t, b, type, dur, corner));
            }
        }

        // ── Toast coroutine ──────────────────────────────────────────────────

        private IEnumerator ShowToastCoroutine(string title, string body, ToastType type, float duration, Corner corner)
        {
            _visibleCounts[corner]++;
            GameObject toast = CreateToastGO(title, body, type, _containers[corner]);
            CanvasGroup cg   = toast.AddComponent<CanvasGroup>();
            cg.alpha = 0f;

            // Fade in
            float t = 0f;
            while (t < fadeInTime)
            {
                t        += Time.deltaTime;
                cg.alpha  = Mathf.Clamp01(t / fadeInTime);
                yield return null;
            }
            cg.alpha = 1f;

            // Hold
            yield return new WaitForSeconds(duration);

            // Fade out
            t = 0f;
            while (t < fadeOutTime)
            {
                t        += Time.deltaTime;
                cg.alpha  = Mathf.Clamp01(1f - t / fadeOutTime);
                yield return null;
            }

            Destroy(toast);
            OnToastDismissed(corner);
        }

        // ── Canvas construction ──────────────────────────────────────────────

        private void BuildCanvas()
        {
            GameObject canvasGO;
            if (ARIAHUDManager.Instance != null && ARIAHUDManager.Instance.HUDCanvas != null)
            {
                canvasGO = ARIAHUDManager.Instance.HUDCanvas.gameObject;
            }
            else if (_canvasGO != null)
            {
                // Reuse existing canvas on rebuild — don't create a duplicate
                canvasGO = _canvasGO;
            }
            else
            {
                canvasGO = new GameObject("[ARIAToast Canvas]");
                canvasGO.transform.SetParent(transform, false);
                var canvas = canvasGO.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.worldCamera = Camera.main;

                canvasGO.transform.SetParent(Camera.main.transform, false);
                canvasGO.transform.localPosition = new Vector3(0f, 0f, 2.5f);
                canvasGO.transform.localRotation = Quaternion.identity;
                canvasGO.transform.localScale = new Vector3(0.0016f, 0.0016f, 0.0016f);

                var scaler = canvasGO.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
                scaler.scaleFactor = 1f;

                canvasGO.AddComponent<GraphicRaycaster>();
                AddPointableCanvas(canvasGO);
                _canvasGO = canvasGO;
            }

            // One container per corner. pivot determines which corner is "fixed"
            // and which direction the stack grows when new toasts are added:
            Vector2 pbl = ARIAHUDManager.Instance != null ? ARIAHUDManager.Instance.ToastBottomLeftPos : new Vector2(20f, 20f);
            Vector2 ptl = ARIAHUDManager.Instance != null ? ARIAHUDManager.Instance.ToastTopLeftPos : new Vector2(20f, -200f);
            Vector2 ptr = ARIAHUDManager.Instance != null ? ARIAHUDManager.Instance.ToastTopRightPos : new Vector2(-20f, -20f);
            Vector2 pbr = ARIAHUDManager.Instance != null ? ARIAHUDManager.Instance.ToastBottomRightPos : new Vector2(-20f, 20f);

            _containers[Corner.BottomLeft]  = MakeContainer(canvasGO, "BottomLeft",  pbl, new Vector2(0f, 0f), new Vector2(0f, 0f), TextAnchor.LowerLeft, toastWidth);
            _containers[Corner.TopLeft]     = MakeContainer(canvasGO, "TopLeft",     ptl, new Vector2(0f, 1f), new Vector2(0f, 1f), TextAnchor.UpperLeft,  thinkingToastWidth);
            _containers[Corner.TopRight]    = MakeContainer(canvasGO, "TopRight",    ptr, new Vector2(1f, 1f), new Vector2(1f, 1f), TextAnchor.UpperLeft,  toastWidth);
            _containers[Corner.BottomRight] = MakeContainer(canvasGO, "BottomRight", pbr, new Vector2(1f, 0f), new Vector2(1f, 0f), TextAnchor.LowerLeft,  toastWidth);
        }

        // Reflection-based so this compiles even if Meta XR Interaction SDK is absent
        private static void AddPointableCanvas(GameObject go)
        {
            var t = System.Type.GetType("Oculus.Interaction.PointableCanvas, Oculus.Interaction.Runtime");
            if (t != null) go.AddComponent(t);
        }

        private RectTransform MakeContainer(
            GameObject  canvasGO,
            string      name,
            Vector2     pos,
            Vector2     anchor,
            Vector2     pivot,
            TextAnchor  alignment,
            float       containerWidth)
        {
            var go = new GameObject($"Container_{name}");
            go.transform.SetParent(canvasGO.transform, false);

            var rt               = go.AddComponent<RectTransform>();
            rt.anchorMin         = anchor;
            rt.anchorMax         = anchor;
            rt.pivot             = pivot;
            rt.anchoredPosition  = pos;
            rt.sizeDelta         = new Vector2(containerWidth, 0f);

            var vlg                    = go.AddComponent<VerticalLayoutGroup>();
            vlg.spacing                = 6f;
            vlg.childAlignment         = alignment;
            vlg.childControlWidth      = true;
            vlg.childControlHeight     = false;
            vlg.childForceExpandWidth  = true;
            vlg.childForceExpandHeight = false;
            vlg.padding                = new RectOffset(0, 0, 0, 0);

            var fitter           = go.AddComponent<ContentSizeFitter>();
            fitter.verticalFit   = ContentSizeFitter.FitMode.PreferredSize;
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;

            return rt;
        }

        // ── Toast GO construction ─────────────────────────────────────────────

        private GameObject CreateToastGO(string title, string body, ToastType type, RectTransform parent)
        {
            Color accent    = AccentColors[type];
            bool isThinking = type == ToastType.Thinking;
            float width     = isThinking ? thinkingToastWidth : toastWidth;

            var root = new GameObject("Toast");
            root.transform.SetParent(parent, false);

            var rootRect       = root.AddComponent<RectTransform>();
            rootRect.sizeDelta = new Vector2(width, isThinking ? 0f : toastHeight);

            var rootLayout           = root.AddComponent<LayoutElement>();
            rootLayout.flexibleWidth = 1f;
            if (!isThinking) rootLayout.preferredHeight = toastHeight;

            // For thinking toasts, let a VerticalLayoutGroup + ContentSizeFitter drive height
            if (isThinking)
            {
                var vlg                    = root.AddComponent<VerticalLayoutGroup>();
                vlg.padding                = new RectOffset(16, 10, 8, 10);
                vlg.spacing                = 4f;
                vlg.childControlWidth      = true;
                vlg.childControlHeight     = true;
                vlg.childForceExpandWidth  = true;
                vlg.childForceExpandHeight = false;
                var fitter           = root.AddComponent<ContentSizeFitter>();
                fitter.verticalFit   = ContentSizeFitter.FitMode.PreferredSize;
                fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            }

            var rootImage  = root.AddComponent<Image>();
            rootImage.color = PanelBg;
            var roundedSprite = Resources.Load<Sprite>("UI/Rounded12");
            if (roundedSprite != null) { rootImage.sprite = roundedSprite; rootImage.type = Image.Type.Sliced; }

            // Left accent bar (skip for thinking — layout group controls positioning)
            if (!isThinking)
            {
                var bar           = new GameObject("AccentBar");
                bar.transform.SetParent(root.transform, false);
                var barRect       = bar.AddComponent<RectTransform>();
                barRect.anchorMin = new Vector2(0f, 0.1f);
                barRect.anchorMax = new Vector2(0f, 0.9f);
                barRect.pivot     = new Vector2(0f, 0.5f);
                barRect.offsetMin = new Vector2(0f, 0f);
                barRect.offsetMax = new Vector2(5f, 0f);
                bar.AddComponent<Image>().color = accent;
            }

            if (isThinking)
            {
                // Title row — thinking type uses a simple label in the layout group
                var titleGO  = new GameObject("Title");
                titleGO.transform.SetParent(root.transform, false);
                var titleLE       = titleGO.AddComponent<LayoutElement>();
                titleLE.flexibleWidth = 1f;
                var titleTMP      = titleGO.AddComponent<TextMeshProUGUI>();
                titleTMP.text     = title;
                titleTMP.fontSize = titleFontSize;
                titleTMP.fontStyle   = FontStyles.Bold;
                titleTMP.color       = accent;
                titleTMP.alignment   = TextAlignmentOptions.TopLeft;
                titleTMP.overflowMode = TextOverflowModes.Overflow;
                titleTMP.enableWordWrapping = false;

                // Body — full text, word-wrapped, auto-height
                var bodyGO  = new GameObject("Body");
                bodyGO.transform.SetParent(root.transform, false);
                var bodyLE       = bodyGO.AddComponent<LayoutElement>();
                bodyLE.flexibleWidth = 1f;
                var bodyTMP      = bodyGO.AddComponent<TextMeshProUGUI>();
                bodyTMP.text     = body;
                bodyTMP.fontSize = thinkingBodyFontSize;
                bodyTMP.color    = new Color(0.282f, 0.329f, 0.400f);
                bodyTMP.alignment = TextAlignmentOptions.TopLeft;
                bodyTMP.overflowMode = TextOverflowModes.Overflow;
                bodyTMP.enableWordWrapping = true;
            }
            else
            {
                // Standard fixed-height toast layout (title top-half, body bottom-half)
                var titleGO        = new GameObject("Title");
                titleGO.transform.SetParent(root.transform, false);
                var titleRect      = titleGO.AddComponent<RectTransform>();
                titleRect.anchorMin = new Vector2(0f, 0.5f);
                titleRect.anchorMax = new Vector2(1f, 1f);
                titleRect.offsetMin = new Vector2(16f, 0f);
                titleRect.offsetMax = new Vector2(-10f, -5f);
                var titleTMP       = titleGO.AddComponent<TextMeshProUGUI>();
                titleTMP.text      = title;
                titleTMP.fontSize  = titleFontSize;
                titleTMP.fontStyle = FontStyles.Bold;
                titleTMP.color     = accent;
                titleTMP.alignment = TextAlignmentOptions.BottomLeft;
                titleTMP.overflowMode = TextOverflowModes.Ellipsis;

                var bodyGO         = new GameObject("Body");
                bodyGO.transform.SetParent(root.transform, false);
                var bodyRect       = bodyGO.AddComponent<RectTransform>();
                bodyRect.anchorMin = new Vector2(0f, 0f);
                bodyRect.anchorMax = new Vector2(1f, 0.5f);
                bodyRect.offsetMin = new Vector2(16f, 5f);
                bodyRect.offsetMax = new Vector2(-10f, 0f);
                var bodyTMP        = bodyGO.AddComponent<TextMeshProUGUI>();
                bodyTMP.text       = body;
                bodyTMP.fontSize   = bodyFontSize;
                bodyTMP.color      = new Color(0.282f, 0.329f, 0.400f);
                bodyTMP.alignment  = TextAlignmentOptions.TopLeft;
                bodyTMP.overflowMode = TextOverflowModes.Ellipsis;
            }

            return root;
        }
    }
}
