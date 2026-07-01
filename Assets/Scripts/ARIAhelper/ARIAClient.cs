// ─────────────────────────────────────────────────────────────────────────────
// ARIAClient.cs — HTTP communication layer for the ARIA VR Teacher bridge.
//
// MonoBehaviour singleton that manages all network requests to the Python
// FastAPI server (POST /ask, POST /stt, GET /health). Provides cooldown
// state tracking and C# events for debug UI integration.
//
// Depends on: ARIAPayload.cs (ARIASensorPayload, ARIATeacherResponse, etc.)
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace ARIAHelper
{
    /// <summary>
    /// Singleton MonoBehaviour that handles all HTTP communication with the
    /// ARIA Python FastAPI server. Exposes coroutine-based request methods
    /// with callback-driven results and C# events for debug UI hooks.
    /// </summary>
    public class ARIAClient : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        private static ARIAClient _instance;

        /// <summary>
        /// Lazy-initialized singleton instance. Creates a new GameObject if
        /// one does not already exist in the scene.
        /// </summary>
        public static ARIAClient Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = FindFirstObjectByType<ARIAClient>();
                    if (_instance == null)
                    {
                        var go = new GameObject("[ARIAClient]");
                        _instance = go.AddComponent<ARIAClient>();
                    }
                }
                return _instance;
            }
        }

        // ── Inspector Fields ─────────────────────────────────────────────────

        [Header("Server Connection")]

        /// <summary>Base URL of the ARIA FastAPI server (no trailing slash).</summary>
        [SerializeField] private string baseUrl = "http://localhost:8000";

        /// <summary>Timeout in seconds for every HTTP request.</summary>
        [SerializeField] private float requestTimeout = 10f;

        [Header("Debug Logging")]

        /// <summary>Log outgoing request bodies to the Unity console.</summary>
        [SerializeField] private bool logRequests = true;

        /// <summary>Log incoming response bodies to the Unity console.</summary>
        [SerializeField] private bool logResponses = true;

        // ── Events (debug UI hooks) ─────────────────────────────────────────

        /// <summary>Fires with the endpoint path each time a request is sent.</summary>
        public event Action<string> OnRequestSent;

        /// <summary>Fires when a successful teacher response is received.</summary>
        public event Action<ARIATeacherResponse> OnResponseReceived;

        /// <summary>Fires with an error message when any request fails.</summary>
        public event Action<string> OnError;

        /// <summary>Fires when the server reports a Groq rate limit. Args: feature name, retry-after seconds.</summary>
        public event Action<string, int> OnRateLimitHit;

        // ── Cooldown State ───────────────────────────────────────────────────

        private float _cooldownEndTime;

        // Per-feature rate limit state from the server (tts / stt / llm).
        private readonly System.Collections.Generic.Dictionary<string, float> _rateLimitedUntil
            = new System.Collections.Generic.Dictionary<string, float>();

        /// <summary>Returns true if the given Groq feature is currently known to be rate-limited.</summary>
        public bool IsFeatureRateLimited(string feature)
            => _rateLimitedUntil.TryGetValue(feature, out float until) && Time.time < until;

        private void RecordRateLimit(string feature, int retryAfterSeconds)
        {
            _rateLimitedUntil[feature] = Time.time + retryAfterSeconds;
            string display = retryAfterSeconds >= 60
                ? $"{retryAfterSeconds / 60}m {retryAfterSeconds % 60}s"
                : $"{retryAfterSeconds}s";
            string msg = $"{feature.ToUpper()} is rate-limited — available again in {display}";
            Debug.LogWarning($"[ARIAClient] {msg}");
            OnRateLimitHit?.Invoke(feature, retryAfterSeconds);
            ARIAToast.Show("Rate Limit", msg, ToastType.Error, 10f);
        }

        // Simple struct for deserialising the 429 body from the server.
        [Serializable]
        private struct RateLimitBody
        {
            public bool   rate_limited;
            public string feature;
            public int    retry_after_seconds;
        }

        // Parsed from GET /rate-limit-status/unity
        [Serializable]
        public struct FeatureRateLimitStatus
        {
            public string status;    // "available" | "warning" | "blocked"
            public string model;
            public double reset_at;  // Unix timestamp (0 = not limited)
            public int    tpd_used;
            public int    tpd_limit;
            public int    tpm_used;
            public int    tpm_limit;
        }

        [Serializable]
        public struct RateLimitStatusPayload
        {
            public FeatureRateLimitStatus llm;
            public FeatureRateLimitStatus tts;
            public FeatureRateLimitStatus stt;
        }

        [Serializable]
        private struct RateWarningHeader
        {
            public string feature;
            public string reason;
            public int    retry_after_seconds;
        }

        private void CheckRateWarningHeader(UnityWebRequest request)
        {
            string header = request.GetResponseHeader("X-ARIA-Rate-Warning");
            if (string.IsNullOrEmpty(header)) return;

            try
            {
                var warn = JsonUtility.FromJson<RateWarningHeader>(header);
                string feat = string.IsNullOrEmpty(warn.feature) ? "API" : warn.feature.ToUpper();
                string msg  = string.IsNullOrEmpty(warn.reason)
                    ? $"{feat} is approaching its rate limit."
                    : warn.reason;

                Debug.LogWarning($"[ARIAClient] Rate-limit warning: {msg}");
                ARIAToast.Show("Rate Limit Warning", msg, ToastType.Warning, 8f);
            }
            catch { /* malformed header — ignore */ }
        }

        /// <summary>
        /// True if the client is within the cooldown window set by the last
        /// successful /ask response's <c>next_trigger_seconds</c> value.
        /// </summary>
        public bool IsOnCooldown => Time.time < _cooldownEndTime;

        /// <summary>
        /// Set the cooldown timer to the given number of seconds from now.
        /// Typically called with <c>ARIATeacherResponse.next_trigger_seconds</c>.
        /// </summary>
        /// <param name="seconds">Duration in seconds before the next trigger is allowed.</param>
        public void SetCooldown(int seconds)
        {
            _cooldownEndTime = Time.time + seconds;
        }

        /// <summary>
        /// Immediately clears the cooldown timer. Used by the HAZARD_NEAR
        /// trigger to bypass the normal cooldown window.
        /// </summary>
        public void OverrideCooldown()
        {
            _cooldownEndTime = 0f;
        }

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            // Enforce singleton — destroy duplicates.
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
        }

        // ── Public API ──────────────────────────────────────────────────────

        /// <summary>
        /// Send a sensor payload to POST /ask and receive a teacher response.
        /// <para>
        /// This method does NOT enforce cooldown — that responsibility belongs
        /// to SessionManager. It does, however, update the cooldown timer from
        /// the response's <c>next_trigger_seconds</c> on success.
        /// </para>
        /// </summary>
        /// <param name="payload">The sensor telemetry payload to send.</param>
        /// <param name="onSuccess">
        /// Callback invoked with the parsed <see cref="ARIATeacherResponse"/>
        /// on a successful (HTTP 200) response. Also invoked for fallback
        /// responses — check <c>_fallback</c> if distinction is needed.
        /// </param>
        /// <param name="onError">
        /// Callback invoked with an error message string on network failure
        /// or non-200 HTTP status.
        /// </param>
        public void SendAskRequest(
            ARIASensorPayload payload,
            Action<ARIATeacherResponse> onSuccess,
            Action<string> onError)
        {
            StartCoroutine(AskCoroutine(payload, onSuccess, onError));
        }

        /// <summary>
        /// Fetch the flat rate-limit status summary from GET /rate-limit-status/unity.
        /// Used by <see cref="ARIARateLimitHUD"/> on startup and on wake-up timers.
        /// </summary>
        public void FetchRateLimitStatus(Action<RateLimitStatusPayload> onSuccess, Action onFail = null)
        {
            StartCoroutine(FetchRateLimitStatusCoroutine(onSuccess, onFail));
        }

        private IEnumerator FetchRateLimitStatusCoroutine(
            Action<RateLimitStatusPayload> onSuccess,
            Action onFail)
        {
            string url = baseUrl + "/rate-limit-status/unity";
            using var request = UnityWebRequest.Get(url);
            request.timeout = 5;
            yield return request.SendWebRequest();

            if (request.result != UnityWebRequest.Result.Success)
            {
                onFail?.Invoke();
                yield break;
            }

            try
            {
                var payload = JsonUtility.FromJson<RateLimitStatusPayload>(request.downloadHandler.text);
                onSuccess?.Invoke(payload);
            }
            catch { onFail?.Invoke(); }
        }

        /// <summary>
        /// Send raw WAV audio bytes to POST /stt for speech-to-text transcription.
        /// </summary>
        /// <param name="wavBytes">Raw WAV file bytes (with header).</param>
        /// <param name="onSuccess">
        /// Callback invoked with the parsed <see cref="ARIASttResponse"/>.
        /// </param>
        /// <param name="onError">
        /// Callback invoked with an error message on failure.
        /// </param>
        public void SendSttRequest(
            byte[] wavBytes,
            Action<ARIASttResponse> onSuccess,
            Action<string> onError)
        {
            StartCoroutine(SttCoroutine(wavBytes, onSuccess, onError));
        }

        /// <summary>
        /// Send a TTS request to POST /tts and receive an AudioClip.
        /// <para>
        /// The server returns raw WAV bytes (16-bit PCM, mono, 22050 Hz by default).
        /// The /tts endpoint is a Phase 5 addition — until it exists, onError is
        /// called with a 501 message and <see cref="ServerTTSProvider"/> falls back
        /// to <see cref="DebugTTSProvider"/> automatically.
        /// </para>
        /// </summary>
        /// <param name="speechText">The text to synthesise.</param>
        /// <param name="onSuccess">Callback with the decoded <see cref="AudioClip"/>.</param>
        /// <param name="onError">Callback with an error message on failure.</param>
        public void SendTtsRequest(
            string speechText,
            string urgency,
            string action,
            Action<AudioClip> onSuccess,
            Action<string> onError)
        {
            StartCoroutine(TtsCoroutine(speechText, urgency, action, onSuccess, onError));
        }

        /// <summary>
        /// Ping GET /health to check if the ARIA server is reachable.
        /// </summary>
        /// <param name="callback">
        /// Receives <c>true</c> if the server returns HTTP 200, <c>false</c> otherwise.
        /// </param>
        public void CheckHealth(Action<bool> callback)
        {
            StartCoroutine(HealthCoroutine(callback));
        }

        // ── Coroutines ──────────────────────────────────────────────────────

        private IEnumerator AskCoroutine(
            ARIASensorPayload payload,
            Action<ARIATeacherResponse> onSuccess,
            Action<string> onError)
        {
            const string endpoint = "/ask";
            string url = baseUrl + endpoint;
            string json = ARIAJsonSerializer.ToJson(payload);

            if (logRequests)
                Debug.Log($"[ARIAClient] POST {endpoint}\n{json}");

            OnRequestSent?.Invoke(endpoint);

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                byte[] bodyRaw = Encoding.UTF8.GetBytes(json);
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.timeout = Mathf.CeilToInt(requestTimeout);

                yield return request.SendWebRequest();

                if (request.responseCode == 429)
                {
                    var rl = JsonUtility.FromJson<RateLimitBody>(request.downloadHandler.text);
                    RecordRateLimit(rl.feature ?? "llm", rl.retry_after_seconds > 0 ? rl.retry_after_seconds : 60);
                    onError?.Invoke("llm rate-limited");
                    yield break;
                }

                if (request.result == UnityWebRequest.Result.ConnectionError ||
                    request.result == UnityWebRequest.Result.ProtocolError)
                {
                    string serverMsg = request.downloadHandler?.text;
                    string error = $"POST {endpoint} failed: {request.error} (HTTP {request.responseCode})" +
                                   (string.IsNullOrEmpty(serverMsg) ? "" : $"\nServer said: {serverMsg}");
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                    onError?.Invoke(error);
                    yield break;
                }

                string responseBody = request.downloadHandler.text;

                if (logResponses)
                    Debug.Log($"[ARIAClient] Response {endpoint}\n{responseBody}");

                ARIATeacherResponse response;
                try
                {
                    response = ARIAJsonSerializer.ParseTeacherResponse(responseBody);
                }
                catch (Exception ex)
                {
                    string error = $"Failed to parse /ask response: {ex.Message}";
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                    onError?.Invoke(error);
                    yield break;
                }

                // Log fallback responses but still treat them as usable.
                if (response._fallback)
                {
                    Debug.Log($"[ARIAClient] Fallback response: {response._error}");
                }

                CheckRateWarningHeader(request);

                // Update cooldown timer from the response.
                SetCooldown(response.next_trigger_seconds);

                OnResponseReceived?.Invoke(response);
                onSuccess?.Invoke(response);
            }
        }

        private IEnumerator SttCoroutine(
            byte[] wavBytes,
            Action<ARIASttResponse> onSuccess,
            Action<string> onError)
        {
            if (IsFeatureRateLimited("stt"))
            {
                onError?.Invoke("stt rate-limited");
                yield break;
            }

            const string endpoint = "/stt";
            string url = baseUrl + endpoint;

            if (logRequests)
                Debug.Log($"[ARIAClient] POST {endpoint} ({wavBytes.Length} bytes)");

            OnRequestSent?.Invoke(endpoint);

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(wavBytes);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "audio/wav");
                request.timeout = Mathf.CeilToInt(requestTimeout);

                yield return request.SendWebRequest();

                if (request.responseCode == 429)
                {
                    var rl = JsonUtility.FromJson<RateLimitBody>(request.downloadHandler.text);
                    RecordRateLimit(rl.feature ?? "stt", rl.retry_after_seconds > 0 ? rl.retry_after_seconds : 60);
                    onError?.Invoke("stt rate-limited");
                    yield break;
                }

                if (request.result == UnityWebRequest.Result.ConnectionError ||
                    request.result == UnityWebRequest.Result.ProtocolError)
                {
                    string serverMsg = request.downloadHandler?.text;
                    string error = $"POST {endpoint} failed: {request.error} (HTTP {request.responseCode})" +
                                   (string.IsNullOrEmpty(serverMsg) ? "" : $"\nServer said: {serverMsg}");
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                    onError?.Invoke(error);
                    yield break;
                }

                string responseBody = request.downloadHandler.text;

                if (logResponses)
                    Debug.Log($"[ARIAClient] Response {endpoint}\n{responseBody}");

                ARIASttResponse response;
                try
                {
                    response = ARIAJsonSerializer.ParseSttResponse(responseBody);
                }
                catch (Exception ex)
                {
                    string error = $"Failed to parse /stt response: {ex.Message}";
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                    onError?.Invoke(error);
                    yield break;
                }

                CheckRateWarningHeader(request);
                onSuccess?.Invoke(response);
            }
        }

        private IEnumerator TtsCoroutine(
            string speechText,
            string urgency,
            string action,
            Action<AudioClip> onSuccess,
            Action<string> onError)
        {
            if (IsFeatureRateLimited("tts"))
            {
                onError?.Invoke("tts rate-limited");
                yield break;
            }

            const string endpoint = "/tts";
            string url = baseUrl + endpoint;
            string safeText    = speechText.Replace("\\", "\\\\").Replace("\"", "\\\"");
            string safeUrgency = (urgency ?? "normal").Replace("\"", "\\\"");
            string safeAction  = (action  ?? "none"  ).Replace("\"", "\\\"");
            string json = $"{{\"text\":\"{safeText}\",\"urgency\":\"{safeUrgency}\",\"action\":\"{safeAction}\"}}";

            if (logRequests)
                Debug.Log($"[ARIAClient] POST {endpoint} text=\"{speechText}\"");

            OnRequestSent?.Invoke(endpoint);

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler   = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(json));
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.timeout = Mathf.CeilToInt(requestTimeout);

                yield return request.SendWebRequest();

                if (request.responseCode == 429)
                {
                    var rl = JsonUtility.FromJson<RateLimitBody>(request.downloadHandler.text);
                    RecordRateLimit(rl.feature ?? "tts", rl.retry_after_seconds > 0 ? rl.retry_after_seconds : 60);
                    onError?.Invoke("tts rate-limited");
                    yield break;
                }

                if (request.result == UnityWebRequest.Result.ConnectionError ||
                    request.result == UnityWebRequest.Result.ProtocolError)
                {
                    string serverMsg = request.downloadHandler?.text;
                    string error = $"POST {endpoint} failed: {request.error} (HTTP {request.responseCode})" +
                                   (string.IsNullOrEmpty(serverMsg) ? "" : $"\nServer said: {serverMsg}");
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                    onError?.Invoke(error);
                    yield break;
                }

                byte[] wavBytes = request.downloadHandler.data;
                AudioClip clip  = WavUtility.DecodeWav(wavBytes);

                if (clip == null)
                {
                    string error = "POST /tts: failed to decode WAV response.";
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                    onError?.Invoke(error);
                    yield break;
                }

                if (logResponses)
                    Debug.Log($"[ARIAClient] TTS clip ready: {clip.length:F1}s");

                CheckRateWarningHeader(request);
                onSuccess?.Invoke(clip);
            }
        }

        private IEnumerator HealthCoroutine(Action<bool> callback)
        {
            const string endpoint = "/health";
            string url = baseUrl + endpoint;

            if (logRequests)
                Debug.Log($"[ARIAClient] GET {endpoint}");

            OnRequestSent?.Invoke(endpoint);

            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = Mathf.CeilToInt(requestTimeout);

                yield return request.SendWebRequest();

                bool healthy = request.result == UnityWebRequest.Result.Success
                            && request.responseCode == 200;

                if (!healthy)
                {
                    string error = $"GET {endpoint}: server unreachable ({request.error})";
                    Debug.LogWarning($"[ARIAClient] {error}");
                    OnError?.Invoke(error);
                }
                else if (logResponses)
                {
                    Debug.Log($"[ARIAClient] Health check OK");
                }

                callback?.Invoke(healthy);
            }
        }
    }

    // ── WAV Utility ──────────────────────────────────────────────────────────

    /// <summary>
    /// Minimal WAV decoder for standard 16-bit PCM files returned by POST /tts.
    /// Handles the common case: RIFF header, PCM format (format code 1), any
    /// sample rate, mono or stereo. Returns null if the bytes are malformed.
    /// </summary>
    internal static class WavUtility
    {
        public static AudioClip DecodeWav(byte[] wav)
        {
            if (wav == null || wav.Length < 44) return null;

            // Validate RIFF header
            if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F') return null;
            if (wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E') return null;

            int channels   = BitConverter.ToInt16(wav, 22);
            int sampleRate = BitConverter.ToInt32(wav, 24);
            int bitDepth   = BitConverter.ToInt16(wav, 34);

            // Find "data" chunk (may not start at byte 36 if metadata chunks are present)
            int dataOffset = 12;
            while (dataOffset + 8 < wav.Length)
            {
                if (wav[dataOffset]     == 'd' && wav[dataOffset + 1] == 'a' &&
                    wav[dataOffset + 2] == 't' && wav[dataOffset + 3] == 'a')
                {
                    dataOffset += 8; // skip "data" + chunk size
                    break;
                }
                int chunkSize = BitConverter.ToInt32(wav, dataOffset + 4);
                dataOffset += 8 + chunkSize;
            }

            if (dataOffset >= wav.Length) return null;

            int sampleCount = (wav.Length - dataOffset) / (bitDepth / 8) / channels;
            float[] samples = new float[sampleCount * channels];

            if (bitDepth == 16)
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    int byteIdx  = dataOffset + i * 2;
                    short raw    = BitConverter.ToInt16(wav, byteIdx);
                    samples[i]   = raw / 32768f;
                }
            }
            else
            {
                Debug.LogWarning($"[WavUtility] Unsupported bit depth: {bitDepth}. Only 16-bit PCM supported.");
                return null;
            }

            AudioClip clip = AudioClip.Create("ARIA_TTS", sampleCount, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
    }
}
