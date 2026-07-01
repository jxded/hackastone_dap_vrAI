using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace ARIAHelper
{
    /// <summary>
    /// Debugging and testing utility to trigger the FastAPI /youtube_search endpoint from Unity.
    /// Deserializes the structured response and feeds it directly into PlaybackManager to run in VR/AR.
    /// </summary>
    public class ARIASearchTester : MonoBehaviour
    {
        public enum SearchMode
        {
            serp,
            transcript,
            multimodal
        }

        [Header("YouTube Search Parameters")]
        [Tooltip("The search query to send to the FastAPI server.")]
        public string query = "how to load powder in Aconity3D";

        [Tooltip("The segment extraction mode: serp (metadata-only), transcript (text-only), or multimodal (visual pivot).")]
        public SearchMode mode = SearchMode.transcript;

        [Tooltip("For multimodal mode, download the clip and run true visual analysis on Gemini. If false, uses fast transcript cues.")]
        public bool forceMultimodal = false;

        [Header("Connection Settings")]
        [Tooltip("The full URL of the FastAPI /youtube_search endpoint.")]
        [SerializeField] private string endpointUrl = "http://localhost:8000/youtube_search";

        [Header("Scene References")]
        [Tooltip("Reference to the PlaybackManager in your scene. If left unassigned, it will attempt to find it automatically.")]
        public PlaybackManager playbackManager;

        [Header("State")]
        [SerializeField] private bool requestInFlight = false;

        [Serializable]
        public class YouTubeSearchResult
        {
            public string video_url;
            public string title;
            public string summary;
            public int start_timestamp;
            public int end_timestamp;
            public string mode_used;
            public string explanation;
        }

        [Serializable]
        private class SearchRequestPayload
        {
            public string query;
            public string mode;
            public bool force_multimodal;
        }

        /// <summary>
        /// Call this method from a UI Button event, a developer console, or keyboard shortcut to trigger search.
        /// </summary>
        [ContextMenu("Trigger Search")]
        public void TriggerSearch()
        {
            if (requestInFlight)
            {
                Debug.LogWarning("[ARIASearchTester] A search request is already in flight.");
                return;
            }

            if (string.IsNullOrEmpty(query))
            {
                Debug.LogError("[ARIASearchTester] Query string cannot be empty.");
                ARIAToast.Show("Search Error", "Search query is empty.", ToastType.Warning, 3f);
                return;
            }

            StartCoroutine(SendSearchRequestCoroutine());
        }

        private IEnumerator SendSearchRequestCoroutine()
        {
            requestInFlight = true;
            Debug.Log($"[ARIASearchTester] Initiating search: '{query}' | Mode: {mode} | Force Multimodal: {forceMultimodal}");
            
            ARIAToast.Show("YouTube Search", $"Searching for '{query}' ({mode})...", ToastType.Info, 2.5f);

            var payload = new SearchRequestPayload
            {
                query = this.query,
                mode = this.mode.ToString(),
                force_multimodal = this.forceMultimodal
            };

            string json = JsonUtility.ToJson(payload);
            byte[] bodyRaw = Encoding.UTF8.GetBytes(json);

            using (var request = new UnityWebRequest(endpointUrl, "POST"))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.timeout = 120; // Allow enough time for potential video downloads in multimodal mode

                yield return request.SendWebRequest();

                requestInFlight = false;

                if (request.result != UnityWebRequest.Result.Success)
                {
                    string errMsg = $"Search failed: {request.error}\nServer said: {request.downloadHandler?.text}";
                    Debug.LogError($"[ARIASearchTester] {errMsg}");
                    ARIAToast.Show("Search Failed", "Could not reach server or query failed.", ToastType.Warning, 4f);
                    yield break;
                }

                string responseJson = request.downloadHandler.text;
                Debug.Log($"[ARIASearchTester] Raw Response: {responseJson}");

                YouTubeSearchResult result;
                try
                {
                    result = JsonUtility.FromJson<YouTubeSearchResult>(responseJson);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[ARIASearchTester] Failed to parse response JSON: {ex.Message}");
                    ARIAToast.Show("Parsing Error", "Failed to parse server response.", ToastType.Warning, 4f);
                    yield break;
                }

                if (string.IsNullOrEmpty(result.video_url))
                {
                    Debug.LogWarning("[ARIASearchTester] Server returned an empty video URL.");
                    ARIAToast.Show("No Results", "No relevant videos found.", ToastType.Warning, 3f);
                    yield break;
                }

                // 1. Log detailed results and show UI toast
                Debug.Log($"[ARIASearchTester] SUCCESS!\n" +
                          $"Video: {result.title}\n" +
                          $"URL: {result.video_url}\n" +
                          $"Segment: {result.start_timestamp}s - {result.end_timestamp}s\n" +
                          $"Mode Used: {result.mode_used}\n" +
                          $"Summary: {result.summary}\n" +
                          $"Rationale: {result.explanation}");

                ARIAToast.Show(
                    "Video Found!", 
                    $"Playing segment: {result.start_timestamp}s - {result.end_timestamp}s\nMode: {result.mode_used}", 
                    ToastType.Info, 
                    4f
                );

                // 2. Play the video in the scene using PlaybackManager
                PlaybackManager pm = playbackManager != null ? playbackManager : UnityEngine.Object.FindFirstObjectByType<PlaybackManager>();
                if (pm != null)
                {
                    pm.TriggerDynamicPlaybackBlock(
                        result.video_url, 
                        result.start_timestamp, 
                        result.end_timestamp, 
                        result.title
                    );
                }
                else
                {
                    Debug.LogWarning("[ARIASearchTester] PlaybackManager not found in scene. Opening URL in external browser.");
                    string browserUrl = $"{result.video_url}&t={result.start_timestamp}s";
                    Application.OpenURL(browserUrl);
                }
            }
        }
    }
}

#if UNITY_EDITOR
namespace ARIAHelper
{
    using UnityEditor;

    [CustomEditor(typeof(ARIASearchTester))]
    public class ARIASearchTesterEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            ARIASearchTester tester = (ARIASearchTester)target;

            GUILayout.Space(15);
            
            // Web requests require the coroutine runner to be active (Play Mode)
            GUI.enabled = Application.isPlaying;
            
            if (GUILayout.Button("Trigger YouTube Search", GUILayout.Height(40)))
            {
                tester.TriggerSearch();
            }
            
            if (!Application.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode to enable the search trigger.", MessageType.Info);
            }
            
            GUI.enabled = true;
        }
    }
}
#endif
