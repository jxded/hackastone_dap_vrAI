// ─────────────────────────────────────────────────────────────────────────────
// ARIAAutoSendToggle.cs
//
// Attach to any Button GameObject in your own ISDK World Space canvas.
// Assign the label TMP_Text in the Inspector (or it auto-finds the first
// TextMeshProUGUI in children).
//
// Toggles SessionManager.AutoSendEnabled on click and keeps the label in sync.
// ─────────────────────────────────────────────────────────────────────────────

using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    [RequireComponent(typeof(Button))]
    public class ARIAAutoSendToggle : MonoBehaviour
    {
        [SerializeField] private TextMeshProUGUI label;

        private Button _button;
        private bool   _lastKnownState = true;

        private void Start()
        {
            _button = GetComponent<Button>();
            _button.onClick.AddListener(OnClick);

            if (label == null)
                label = GetComponentInChildren<TextMeshProUGUI>();

            Refresh();
        }

        private void Update()
        {
            if (SessionManager.Instance == null) return;
            bool current = SessionManager.Instance.AutoSendEnabled;
            if (current != _lastKnownState)
            {
                _lastKnownState = current;
                Refresh();
            }
        }

        private void OnClick()
        {
            if (SessionManager.Instance == null) return;
            SessionManager.Instance.AutoSendEnabled = !SessionManager.Instance.AutoSendEnabled;
            Refresh();
        }

        private void Refresh()
        {
            if (label == null) return;
            bool on = SessionManager.Instance != null && SessionManager.Instance.AutoSendEnabled;
            label.text = on
                ? "Auto-Send: <color=green>ON</color>"
                : "Auto-Send: <color=red>PAUSED</color>";
        }
    }
}
