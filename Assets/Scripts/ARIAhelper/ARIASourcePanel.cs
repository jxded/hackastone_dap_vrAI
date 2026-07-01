// ─────────────────────────────────────────────────────────────────────────────
// ARIASourcePanel.cs — Persistent source-citation panel for ARIA responses.
//
// Displays up to 3 RAG / web source chips in the bottom-right of the player's
// view. Head-locked World Space canvas — follows the player, Quest 3 compatible.
//
// Usage:
//     ARIASourcePanel.Instance?.SetSources(response.sources);
//
// Called by ResponseDispatcher.HandleSources() instead of ARIAToast.
// Zero setup required: creates its own canvas programmatically on Awake.
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class ARIASourcePanel : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static ARIASourcePanel Instance { get; private set; }

        // ── Config (all Inspector-editable; changes take effect on next Play) ──

        [Header("Layout")]
        [SerializeField] private int   maxChips   = 3;
        [SerializeField] private float chipWidth  = 300f;
        [SerializeField] private float chipHeight = 76f;

        [Header("Font Sizes")]
        [SerializeField] private int   titleSize  = 30;
        [SerializeField] private int   badgeSize  = 24;

        private static readonly Color PanelBg     = new Color(0.949f, 0.957f, 0.980f, 0.93f);
        private static readonly Color AccentSource = new Color(0.000f, 0.686f, 0.451f);
        private static readonly Color TextPrimary  = new Color(0.055f, 0.071f, 0.110f);
        private static readonly Color TextSecondary = new Color(0.282f, 0.329f, 0.400f);

        // ── Internal state ───────────────────────────────────────────────────

        private GameObject          _canvasGO;
        private RectTransform       _container;
        private List<GameObject>    _chips = new();

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);
            BuildCanvas();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        // ── Public API ───────────────────────────────────────────────────────

        public static void ShowSources(List<ARIASourceInfo> sources)
        {
            if (Instance == null)
            {
                Debug.LogWarning("[ARIASourcePanel] No ARIASourcePanel in scene. Add the component to your ARIA Manager GameObject.");
                return;
            }
            Instance.SetSources(sources);
        }

        /// <summary>
        /// Tear down and rebuild the container using current Inspector values.
        /// Call during Play to apply layout changes without restarting.
        /// </summary>
        [ContextMenu("Rebuild Canvas")]
        public void RebuildCanvas()
        {
            foreach (var c in _chips) Destroy(c);
            _chips.Clear();

            if (_container != null) Destroy(_container.gameObject);
            _container = null;

            BuildCanvas();
        }

        public void SetSources(List<ARIASourceInfo> sources)
        {
            foreach (var c in _chips) Destroy(c);
            _chips.Clear();

            bool hasSources = sources != null && sources.Count > 0;
            _container.gameObject.SetActive(hasSources);
            if (!hasSources) return;

            foreach (var src in sources.Take(maxChips))
            {
                var chip = BuildChip(src);
                chip.transform.SetParent(_container, false);
                _chips.Add(chip);
            }
        }

        // ── Canvas construction ───────────────────────────────────────────────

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
                canvasGO = new GameObject("[ARIASourcePanel Canvas]");
                canvasGO.transform.SetParent(transform, false);

                var canvas = canvasGO.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.worldCamera = Camera.main;

                // Head-locked: parent to camera, 2m forward
                canvasGO.transform.SetParent(Camera.main.transform, false);
                canvasGO.transform.localPosition = new Vector3(0f, 0f, 2.0f);
                canvasGO.transform.localRotation = Quaternion.identity;
                canvasGO.transform.localScale = new Vector3(0.001f, 0.001f, 0.001f);

                canvasGO.AddComponent<CanvasScaler>().uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
                canvasGO.AddComponent<GraphicRaycaster>();
                var pcType = System.Type.GetType("Oculus.Interaction.PointableCanvas, Oculus.Interaction.Runtime");
                if (pcType != null) canvasGO.AddComponent(pcType);

                _canvasGO = canvasGO;
            }

            // Container — bottom-RIGHT, stacks chips upward
            var containerGO  = new GameObject("Container");
            containerGO.transform.SetParent(canvasGO.transform, false);

            _container             = containerGO.AddComponent<RectTransform>();
            _container.anchorMin   = new Vector2(1f, 0f);
            _container.anchorMax   = new Vector2(1f, 0f);
            _container.pivot       = new Vector2(1f, 0f);
            _container.anchoredPosition = ARIAHUDManager.Instance != null ? ARIAHUDManager.Instance.SourcePanelPos : new Vector2(-20f, 20f);
            _container.sizeDelta   = new Vector2(chipWidth, 0f);

            var vlg                    = containerGO.AddComponent<VerticalLayoutGroup>();
            vlg.spacing                = 6f;
            vlg.childAlignment         = TextAnchor.LowerRight;
            vlg.childControlWidth      = true;
            vlg.childControlHeight     = false;
            vlg.childForceExpandWidth  = true;
            vlg.childForceExpandHeight = false;
            vlg.reverseArrangement     = true;  // newest chip at bottom

            var fitter           = containerGO.AddComponent<ContentSizeFitter>();
            fitter.verticalFit   = ContentSizeFitter.FitMode.PreferredSize;
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;

            _container.gameObject.SetActive(false);
        }

        // ── Chip construction ─────────────────────────────────────────────────

        private GameObject BuildChip(ARIASourceInfo src)
        {
            // Root
            var root     = new GameObject("SourceChip");
            var rootRect = root.AddComponent<RectTransform>();
            rootRect.sizeDelta = new Vector2(chipWidth, chipHeight);

            var rootLayout             = root.AddComponent<LayoutElement>();
            rootLayout.preferredHeight = chipHeight;
            rootLayout.flexibleWidth   = 1f;

            var rootImage   = root.AddComponent<Image>();
            rootImage.color = PanelBg;
            var rounded     = Resources.Load<Sprite>("UI/Rounded12");
            if (rounded != null) { rootImage.sprite = rounded; rootImage.type = Image.Type.Sliced; }

            // Left accent bar
            var bar          = new GameObject("AccentBar");
            bar.transform.SetParent(root.transform, false);
            var barRect      = bar.AddComponent<RectTransform>();
            barRect.anchorMin = new Vector2(0f, 0.1f);
            barRect.anchorMax = new Vector2(0f, 0.9f);
            barRect.pivot     = new Vector2(0f, 0.5f);
            barRect.offsetMin = new Vector2(0f, 0f);
            barRect.offsetMax = new Vector2(5f, 0f);
            bar.AddComponent<Image>().color = AccentSource;

            // Icon
            var iconGO   = new GameObject("Icon");
            iconGO.transform.SetParent(root.transform, false);
            var iconRect         = iconGO.AddComponent<RectTransform>();
            iconRect.anchorMin   = new Vector2(0f, 0f);
            iconRect.anchorMax   = new Vector2(0f, 1f);
            iconRect.pivot       = new Vector2(0f, 0.5f);
            iconRect.offsetMin   = new Vector2(12f, 0f);
            iconRect.offsetMax   = new Vector2(52f, 0f);
            var iconTMP          = iconGO.AddComponent<TextMeshProUGUI>();
            iconTMP.text         = src.origin == "web" ? "🌐" : "📄";
            iconTMP.fontSize     = titleSize;
            iconTMP.alignment    = TextAlignmentOptions.Midline;

            // Title
            var titleGO  = new GameObject("Title");
            titleGO.transform.SetParent(root.transform, false);
            var titleRect        = titleGO.AddComponent<RectTransform>();
            titleRect.anchorMin  = new Vector2(0f, 0.4f);
            titleRect.anchorMax  = new Vector2(1f, 1f);
            titleRect.offsetMin  = new Vector2(58f, 0f);
            titleRect.offsetMax  = new Vector2(-10f, -5f);
            var titleTMP         = titleGO.AddComponent<TextMeshProUGUI>();
            titleTMP.text        = src.title;
            titleTMP.fontSize    = titleSize;
            titleTMP.color       = TextPrimary;
            titleTMP.fontStyle   = FontStyles.Bold;
            titleTMP.overflowMode = TextOverflowModes.Ellipsis;
            titleTMP.alignment   = TextAlignmentOptions.BottomLeft;

            // Origin badge
            var badgeGO  = new GameObject("Badge");
            badgeGO.transform.SetParent(root.transform, false);
            var badgeRect        = badgeGO.AddComponent<RectTransform>();
            badgeRect.anchorMin  = new Vector2(0f, 0f);
            badgeRect.anchorMax  = new Vector2(0f, 0.4f);
            badgeRect.pivot      = new Vector2(0f, 0f);
            badgeRect.offsetMin  = new Vector2(58f, 4f);
            badgeRect.offsetMax  = new Vector2(120f, -4f);
            var badgeBg          = badgeGO.AddComponent<Image>();
            badgeBg.color        = new Color(AccentSource.r, AccentSource.g, AccentSource.b, 0.18f);
            var badgeTMP         = new GameObject("BadgeText");
            badgeTMP.transform.SetParent(badgeGO.transform, false);
            var btRect           = badgeTMP.AddComponent<RectTransform>();
            btRect.anchorMin     = Vector2.zero;
            btRect.anchorMax     = Vector2.one;
            btRect.offsetMin     = new Vector2(4f, 0f);
            btRect.offsetMax     = new Vector2(-4f, 0f);
            var badgeText        = badgeTMP.AddComponent<TextMeshProUGUI>();
            badgeText.text       = src.origin.ToUpper();
            badgeText.fontSize   = badgeSize;
            badgeText.color      = AccentSource;
            badgeText.alignment  = TextAlignmentOptions.Midline;

            // URL button — only if reference is a URL
            bool hasUrl = !string.IsNullOrEmpty(src.reference) && src.reference.StartsWith("http");
            if (hasUrl)
            {
                var btnGO   = new GameObject("LinkBtn");
                btnGO.transform.SetParent(root.transform, false);
                var btnRect         = btnGO.AddComponent<RectTransform>();
                btnRect.anchorMin   = new Vector2(1f, 0.5f);
                btnRect.anchorMax   = new Vector2(1f, 0.5f);
                btnRect.pivot       = new Vector2(1f, 0.5f);
                btnRect.sizeDelta   = new Vector2(80f, 80f);
                btnRect.anchoredPosition = new Vector2(-4f, 0f);
                var btnImg          = btnGO.AddComponent<Image>();
                btnImg.color        = new Color(AccentSource.r, AccentSource.g, AccentSource.b, 0.15f);
                var btn             = btnGO.AddComponent<Button>();
                string url          = src.reference;
                btn.onClick.AddListener(() => Application.OpenURL(url));

                var arrowGO  = new GameObject("Arrow");
                arrowGO.transform.SetParent(btnGO.transform, false);
                var arrowRect        = arrowGO.AddComponent<RectTransform>();
                arrowRect.anchorMin  = Vector2.zero;
                arrowRect.anchorMax  = Vector2.one;
                var arrowTMP         = arrowGO.AddComponent<TextMeshProUGUI>();
                arrowTMP.text        = "→";
                arrowTMP.fontSize    = titleSize;
                arrowTMP.color       = AccentSource;
                arrowTMP.alignment   = TextAlignmentOptions.Center;
            }

            return root;
        }
    }
}
