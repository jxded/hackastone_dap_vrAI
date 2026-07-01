using UnityEngine;

namespace ARIAHelper
{
    public class FrameRateLimiter : MonoBehaviour
    {
        [SerializeField] private int targetFPS = 72;

        private void Awake()
        {
            QualitySettings.vSyncCount  = 0;
            Application.targetFrameRate = targetFPS;
        }
    }
}
