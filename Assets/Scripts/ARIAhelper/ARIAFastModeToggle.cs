// ─────────────────────────────────────────────────────────────────────────────
// ARIAFastModeToggle.cs
//
// Attach to any Button in your ISDK canvas.
// Toggles the server between Agnes (slow, thinking) and Groq (fast, no thinking)
// by POSTing to /fast-mode on the Python backend.
//
// Label auto-found in children, or assign in Inspector.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace ARIAHelper
{
    [RequireComponent(typeof(Button))]
    public class ARIAFastModeToggle : MonoBehaviour
    {
        /// <summary>
        /// Fires whenever fast mode changes. true = Groq, false = Agnes.
        /// Subscribe from other components (e.g. ARIAThinkingBudgetSlider).
        /// </summary>
        public static event Action<bool> OnFastModeChanged;

        [SerializeField] private TextMeshProUGUI label;
        [SerializeField] private string serverUrl = "http://localhost:8000";

        private Button _button;
        private bool   _fastMode = false;
        private bool   _busy     = false;

        private void Start()
        {
            _button = GetComponent<Button>();
            _button.onClick.AddListener(OnClick);

            if (label == null)
                label = GetComponentInChildren<TextMeshProUGUI>();

            StartCoroutine(FetchInitialState());
        }

        private IEnumerator FetchInitialState()
        {
            using var req = UnityWebRequest.Get(serverUrl + "/fast-mode");
            yield return req.SendWebRequest();
            if (req.result == UnityWebRequest.Result.Success)
            {
                var data = JsonUtility.FromJson<FastModeResponse>(req.downloadHandler.text);
                _fastMode = data.fast_mode;
                OnFastModeChanged?.Invoke(_fastMode);
            }
            Refresh();
        }

        private void OnClick()
        {
            if (_busy) return;
            StartCoroutine(Toggle());
        }

        private IEnumerator Toggle()
        {
            _busy = true;
            bool desired = !_fastMode;
            string body  = $"{{\"enabled\":{(desired ? "true" : "false")}}}";
            var req = new UnityWebRequest(serverUrl + "/fast-mode", "POST");
            req.uploadHandler   = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            yield return req.SendWebRequest();

            if (req.result == UnityWebRequest.Result.Success)
            {
                _fastMode = desired;
                Refresh();
                OnFastModeChanged?.Invoke(_fastMode);
            }
            else
            {
                Debug.LogWarning("[FastModeToggle] Failed to reach server: " + req.error);
            }
            req.Dispose();
            _busy = false;
        }

        private void Refresh()
        {
            if (label == null) return;
            label.text = _fastMode
                ? "LLM: <color=green>FAST (Groq)</color>"
                : "LLM: <color=#a78bfa>AGNES</color>";
        }

        [System.Serializable]
        private class FastModeResponse { public bool fast_mode; }
    }
}
