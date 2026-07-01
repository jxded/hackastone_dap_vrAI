using UnityEngine;
using UnityEngine.Networking;
using System.Collections;
using System;

namespace ARIAHelper
{
    /// <summary>
    /// A standalone client for the Wizard of Oz Director mode.
    /// Polls the Python backend for manually injected fake responses
    /// and pipes them directly into the ResponseDispatcher.
    /// </summary>
    public class ARIADirectorClient : MonoBehaviour
    {
        [Tooltip("Base URL of the ARIA FastAPI server (no trailing slash).")]
        public string serverUrl = "http://localhost:8000";
        
        [Tooltip("How often to check for new director commands (seconds).")]
        public float pollInterval = 1.0f;

        private void Start()
        {
            StartCoroutine(PollRoutine());
        }

        private IEnumerator PollRoutine()
        {
            while (true)
            {
                yield return new WaitForSeconds(pollInterval);
                
                using (UnityWebRequest request = UnityWebRequest.Get(serverUrl + "/director/poll"))
                {
                    yield return request.SendWebRequest();

                    if (request.result == UnityWebRequest.Result.Success)
                    {
                        // 204 No Content means queue is empty
                        if (request.responseCode == 200 && !string.IsNullOrEmpty(request.downloadHandler.text))
                        {
                            try
                            {
                                ARIATeacherResponse response = JsonUtility.FromJson<ARIATeacherResponse>(request.downloadHandler.text);
                                
                                if (ResponseDispatcher.Instance != null)
                                {
                                    Debug.Log($"[DirectorClient] Received manual override command: {response.action} -> {response.target}");
                                    ResponseDispatcher.Instance.Dispatch(response);
                                }
                                else
                                {
                                    Debug.LogWarning("[DirectorClient] ResponseDispatcher.Instance is null! Cannot dispatch.");
                                }
                            }
                            catch (Exception e)
                            {
                                Debug.LogError("[DirectorClient] JSON Parse error: " + e.Message);
                            }
                        }
                    }
                }
            }
        }
    }
}
