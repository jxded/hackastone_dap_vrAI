// ─────────────────────────────────────────────────────────────────────────────
// ARIAStreamClient.cs — SSE streaming client for /ask-stream.
//
// Add this component to the same GameObject as ARIAClient.
// SessionManager uses it instead of ARIAClient.SendAskRequest() when
// useStreaming is enabled, giving real-time visibility into Agnes's thinking.
//
// SSE events received:
//   {"type":"status",   "text":"..."}  → ARIAThinkingPanel.ShowStatus()
//   {"type":"thinking", "text":"..."}  → ARIAThinkingPanel.AppendThinking()
//   {"type":"response", "text":"..."}  → parses TeacherResponse, calls onComplete
//   {"type":"error",    "text":"..."}  → calls onError
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace ARIAHelper
{
    public class ARIAStreamClient : MonoBehaviour
    {
        public static ARIAStreamClient Instance { get; private set; }

        [SerializeField] private string serverUrl = "http://localhost:8000";

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        // ── Public API ────────────────────────────────────────────────────────

        public void SendStreamingAsk(
            ARIASensorPayload payload,
            Action<ARIATeacherResponse> onComplete,
            Action<string>              onError)
        {
            string json = ARIAJsonSerializer.ToJson(payload);
            StartCoroutine(StreamCoroutine(json, onComplete, onError));
        }

        // ── Stream coroutine ──────────────────────────────────────────────────

        private IEnumerator StreamCoroutine(
            string payloadJson,
            Action<ARIATeacherResponse> onComplete,
            Action<string>              onError)
        {
            ARIAThinkingPanel.Show();

            Action<ARIATeacherResponse> wrappedComplete = r =>
            {
                ARIAThinkingPanel.HidePanel();
                onComplete?.Invoke(r);
            };
            Action<string> wrappedError = msg =>
            {
                ARIAThinkingPanel.HidePanel();
                onError?.Invoke(msg);
            };

            var handler = new SSEDownloadHandler(
                line => ProcessLine(line, wrappedComplete, wrappedError));

            var req = new UnityWebRequest(serverUrl + "/ask-stream", "POST")
            {
                uploadHandler   = new UploadHandlerRaw(Encoding.UTF8.GetBytes(payloadJson)),
                downloadHandler = handler,
                timeout         = 180, // 3 min ceiling
            };
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Accept",        "text/event-stream");

            yield return req.SendWebRequest();

            if (req.result == UnityWebRequest.Result.ConnectionError
             || req.result == UnityWebRequest.Result.ProtocolError)
            {
                wrappedError?.Invoke(req.error);
            }

            req.Dispose();
        }

        // ── SSE line processor ────────────────────────────────────────────────

        private void ProcessLine(
            string line,
            Action<ARIATeacherResponse> onComplete,
            Action<string>              onError)
        {
            if (!line.StartsWith("data: ")) return;

            string json = line.Substring(6).Trim();
            if (string.IsNullOrEmpty(json) || json == "[DONE]") return;

            SSEEvent evt;
            try { evt = JsonUtility.FromJson<SSEEvent>(json); }
            catch { return; }

            switch (evt.type)
            {
                case "thinking":
                    ARIAThinkingPanel.AppendThinking(evt.text);
                    break;

                case "status":
                    ARIAThinkingPanel.ShowStatus(evt.text);
                    break;

                case "response":
                    try
                    {
                        var response = ARIAJsonSerializer.ParseTeacherResponse(evt.text);
                        onComplete?.Invoke(response);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[ARIAStreamClient] Failed to parse response: {ex.Message}");
                        onError?.Invoke($"Parse error: {ex.Message}");
                    }
                    break;

                case "error":
                    Debug.LogWarning($"[ARIAStreamClient] Server error: {evt.text}");
                    onError?.Invoke(evt.text);
                    break;
            }
        }

        // ── SSE event type ────────────────────────────────────────────────────

        [Serializable]
        private class SSEEvent
        {
            public string type;
            public string text;
        }
    }

    // ── SSEDownloadHandler ────────────────────────────────────────────────────
    // Called by Unity on the main thread as each HTTP chunk arrives.
    // Splits on newlines and calls onLine for each complete SSE line.

    internal class SSEDownloadHandler : DownloadHandlerScript
    {
        private readonly Action<string> _onLine;
        private string _incomplete = "";

        public SSEDownloadHandler(Action<string> onLine)
        {
            _onLine = onLine;
        }

        protected override bool ReceiveData(byte[] data, int dataLength)
        {
            _incomplete += Encoding.UTF8.GetString(data, 0, dataLength);

            int nl;
            while ((nl = _incomplete.IndexOf('\n')) >= 0)
            {
                string line = _incomplete.Substring(0, nl).TrimEnd('\r');
                _incomplete = _incomplete.Substring(nl + 1);
                if (line.Length > 0)
                    _onLine(line);
            }
            return true;
        }
    }
}
