// App-wide settings applied at startup.
// Frame rate is capped to prevent unnecessary CPU/GPU burn on MacBook Air
// and to match Quest 3's 72Hz refresh rate target.

using UnityEngine;

namespace ARIAHelper
{
    public class ARIAAppSettings : MonoBehaviour
    {
        [SerializeField] private int targetFrameRate = 72;

        private void Awake()
        {
            Application.targetFrameRate = targetFrameRate;
            QualitySettings.vSyncCount  = 0; // let targetFrameRate take effect (vSync overrides it)
        }
    }
}
