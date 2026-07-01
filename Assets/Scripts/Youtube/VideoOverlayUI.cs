// ─────────────────────────────────────────────────────────────────────────────
// VideoOverlayUI.cs — Floating world-space panel for ARIA video playback.
//
// Spawns 1.5m in front of the player when a play_youtube_segment action fires.
// Shows title, segment-relative progress, timestamps, and a close button.
// Controller-interactive via PointableCanvas (Meta XR SDK) — no custom pointer
// handling needed; standard Button.onClick works with controller ray trigger.
//
// Attach to the same GameObject as PlaybackManager.
// Assign Inspector slots: titleText, closeButton, videoSurface, loadingGroup,
// progressSlider, currentTimeText, endTimeText, segmentLabel.
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;

namespace ARIAHelper
{
    [RequireComponent(typeof(PlaybackManager))]
    public class VideoOverlayUI : MonoBehaviour
    {
        // ── Inspector slots ──────────────────────────────────────────────────

        [Header("Header")]
        [SerializeField] private TMP_Text titleText;
        [SerializeField] private Button   closeButton;   // 80×80 min canvas-px, Accent.Error fill

        [Header("Video Surface")]
        [SerializeField] private RawImage   videoSurface;   // RenderTexture assigned here
        [SerializeField] private GameObject loadingGroup;   // spinner + "Loading…" label

        [Header("Control Bar")]
        [SerializeField] private Slider   progressSlider;   // display-only
        [SerializeField] private TMP_Text currentTimeText;
        [SerializeField] private TMP_Text endTimeText;
        [SerializeField] private TMP_Text segmentLabel;     // "Clip: 0:45 – 2:00"

        // ── Private state ────────────────────────────────────────────────────

        private PlaybackManager _pm;
        private VideoPlayer     _vp;
        private float           _segStart;
        private float           _segEnd;
        private CanvasGroup     _cg;
        private bool            _visible;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            _pm = GetComponent<PlaybackManager>();
            _vp = _pm.videoPlayer;

            // Use a CanvasGroup to hide/show — avoids disabling the whole GO
            // which would take PlaybackManager offline with it.
            _cg = GetComponentInChildren<CanvasGroup>();
            if (_cg == null) _cg = GetComponentInChildren<Canvas>()?.gameObject.AddComponent<CanvasGroup>();

            closeButton.onClick.AddListener(OnClose);
            progressSlider.interactable = false;

            SetPanelVisible(false);
        }

        private void SetPanelVisible(bool show)
        {
            _visible = show;
            if (_cg != null)
            {
                _cg.alpha          = show ? 1f : 0f;
                _cg.interactable   = show;
                _cg.blocksRaycasts = show;
            }
        }

        private void Update()
        {
            if (!_visible || _vp == null || !_vp.isPlaying) return;

            float elapsed = Mathf.Max(0f, (float)_vp.time - _segStart);
            float range   = _segEnd - _segStart;
            if (range <= 0f) return;

            progressSlider.value     = Mathf.Clamp01(elapsed / range);
            currentTimeText.text     = FormatTime(elapsed);
        }

        // ── Called by PlaybackManager ─────────────────────────────────────────

        public void OnPlaybackStarting(string videoTitle, float startSec, float endSec)
        {
            _segStart = startSec;
            _segEnd   = endSec;

            titleText.text       = string.IsNullOrEmpty(videoTitle) ? "Video Tutorial" : videoTitle;
            segmentLabel.text    = $"Clip: {FormatTime(startSec)} – {FormatTime(endSec)}";
            currentTimeText.text = FormatTime(0f);
            endTimeText.text     = FormatTime(endSec - startSec);
            progressSlider.value = 0f;

            loadingGroup.SetActive(true);
            videoSurface.gameObject.SetActive(false);

            SetPanelVisible(true);
            PlaceInFrontOfPlayer();
        }

        public void OnVideoPrepared()
        {
            var canvas = GetComponentInChildren<Canvas>();
            if (canvas != null) DisableOVROverlay(canvas);

            loadingGroup.SetActive(false);
            videoSurface.gameObject.SetActive(true);
        }

        // ── Placement ────────────────────────────────────────────────────────

        private void PlaceInFrontOfPlayer()
        {
            Camera cam = Camera.main;
            if (cam == null) cam = UnityEngine.Object.FindFirstObjectByType<Camera>();
            if (cam == null) { Debug.LogWarning("[VideoOverlayUI] No active camera found in the scene."); return; }

            // Enforce Default layer recursively so it is never culled by the VR camera's UI culling mask
            SetLayerRecursive(gameObject, 0);

            // Detach to root — eliminates any parent scale from OVR rig hierarchy.
            transform.SetParent(null, false);

            Vector3 fwd = cam.transform.forward;
            fwd.y = 0f;
            fwd.Normalize();

            // Root stays at scale 1. Scaling the root would compound onto the Canvas and
            // distort the RawImage, ruining aspect ratio and placement.
            transform.position   = cam.transform.position + fwd * 1.5f + Vector3.up * -0.1f;
            transform.rotation   = Quaternion.LookRotation(fwd);
            transform.localScale = Vector3.one;

            Debug.Log($"[VideoOverlayUI] Panel placed at {transform.position} | cam at {cam.transform.position} | fwd {fwd}");

            Canvas canvas = GetComponentInChildren<Canvas>();
            if (canvas == null) return;
            canvas.renderMode  = RenderMode.WorldSpace;
            canvas.worldCamera = cam;

            // Scale the Canvas, not the root. 0.001 means 1 canvas-pixel = 1mm in world space.
            // At 800×450 canvas size this gives a 0.8m × 0.45m physical panel.
            canvas.transform.localScale = new Vector3(0.003f, 0.003f, 0.003f);

            // Enforce 16:9 on the RawImage to match the RenderTexture (1280×720).
            // AspectRatioFitter ensures the video doesn't stretch regardless of RectTransform size.
            if (videoSurface != null)
            {
                var fitter = videoSurface.GetComponent<AspectRatioFitter>();
                if (fitter == null) fitter = videoSurface.gameObject.AddComponent<AspectRatioFitter>();
                fitter.aspectMode  = AspectRatioFitter.AspectMode.FitInParent;
                fitter.aspectRatio = 16f / 9f;
            }

            // OVROverlayCanvas bypasses Unity's render pipeline — RawImage RenderTexture won't show.
            // Disable immediately and again after a frame (Meta SDK may re-add it on the same frame).
            DisableOVROverlay(canvas);
            StartCoroutine(DisableOVROverlayNextFrame(canvas));

#if UNITY_ANDROID || UNITY_EDITOR
            if (canvas.GetComponent("PointableCanvas") == null)
                canvas.gameObject.AddComponent(
                    System.Type.GetType("Oculus.Interaction.PointableCanvas, Oculus.Interaction"));
#endif
        }

        private static void DisableOVROverlay(Canvas canvas)
        {
            var ovrOverlay = canvas.GetComponent<OVROverlayCanvas>();
            if (ovrOverlay != null) ovrOverlay.enabled = false;
        }

        private IEnumerator DisableOVROverlayNextFrame(Canvas canvas)
        {
            yield return null;
            if (canvas != null) DisableOVROverlay(canvas);
        }

        // ── Close ─────────────────────────────────────────────────────────────

        private void OnClose()
        {
            if (_vp != null) _vp.Stop();
            SetPanelVisible(false);
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static string FormatTime(float seconds)
        {
            int m = Mathf.FloorToInt(seconds / 60f);
            int s = Mathf.FloorToInt(seconds % 60f);
            return $"{m}:{s:00}";
        }

        private static void SetLayerRecursive(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform)
            {
                SetLayerRecursive(child.gameObject, layer);
            }
        }
    }
}
