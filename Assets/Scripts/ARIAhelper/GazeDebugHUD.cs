// ─────────────────────────────────────────────────────────────────────────────
// GazeDebugHUD.cs
//
// Spawns a small text panel on the ARIAHUDManager canvas showing live gaze
// state: current anchor, dwell time, hazard flag.
// Always shows something — displays diagnostic messages when dependencies
// (GazeTracker, ARIAHUDManager) are missing.
//
// The auto-send toggle button has been moved to ARIAAutoSendToggle.cs so it
// can be attached to any manually-created Button in your ISDK canvas.
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

namespace ARIAHelper
{
    public class GazeDebugHUD : MonoBehaviour
    {
        private TextMeshProUGUI _debugText;

        private void Start()
        {
            StartCoroutine(InitWhenReady());
        }

        private IEnumerator InitWhenReady()
        {
            while (ARIAHUDManager.Instance == null || ARIAHUDManager.Instance.HUDCanvas == null)
                yield return null;
            BuildUI();
        }

        private void BuildUI()
        {
            Canvas canvas = ARIAHUDManager.Instance.HUDCanvas;

            GameObject panelGO = new GameObject("GazeDebugPanel");
            panelGO.transform.SetParent(canvas.transform, false);

            RectTransform panelRect = panelGO.AddComponent<RectTransform>();
            panelRect.anchorMin        = new Vector2(0f, 1f);
            panelRect.anchorMax        = new Vector2(0f, 1f);
            panelRect.pivot            = new Vector2(0f, 1f);
            panelRect.anchoredPosition = ARIAHUDManager.Instance.GazeDebugPos;
            panelRect.sizeDelta        = new Vector2(400f, 110f);

            panelGO.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0.6f);

            GameObject textGO = new GameObject("GazeDebugText");
            textGO.transform.SetParent(panelGO.transform, false);

            RectTransform textRect = textGO.AddComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(10f,  8f);
            textRect.offsetMax = new Vector2(-10f, -8f);

            _debugText           = textGO.AddComponent<TextMeshProUGUI>();
            _debugText.fontSize  = 24f;
            _debugText.color     = Color.white;
            _debugText.alignment = TextAlignmentOptions.TopLeft;
            _debugText.text      = "Gaze: initializing...";
        }

        private void Update()
        {
            if (_debugText == null) return;

            if (GazeTracker.Instance == null)
            {
                _debugText.text = "<color=yellow>GazeTracker not found</color>\nAdd GazeTracker component\nto ARIA Manager";
                return;
            }

            string id = GazeTracker.Instance.CurrentTargetId;
            string target = string.IsNullOrEmpty(id)
                ? "<color=grey>None</color>"
                : $"<color=cyan>{id}</color>";

            float dwell    = GazeTracker.Instance.DwellSeconds;
            bool  isHazard = GazeTracker.Instance.IsHazard;
            string hazard  = isHazard ? "<color=red>YES</color>" : "<color=green>No</color>";

            _debugText.text = $"Gaze:   <b>{target}</b>\n" +
                              $"Dwell:  {dwell:F1}s\n" +
                              $"Hazard: {hazard}";
        }
    }
}
