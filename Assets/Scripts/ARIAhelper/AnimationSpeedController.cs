// ─────────────────────────────────────────────────────────────────────────────
// AnimationSpeedController.cs — Single-animator controller for ARIA actions.
//
// Setup: Add to ARIA Manager. Drag your machine's Animator into the
// Machine Animator slot. All play_animation / set_anim_speed / pause_animation
// actions route through this reference — Meta Building Block animators are
// never touched.
// ─────────────────────────────────────────────────────────────────────────────

using UnityEngine;

namespace ARIAHelper
{
    public class AnimationSpeedController : MonoBehaviour
    {
        [Header("Machine Animator")]
        [SerializeField] private Animator machineAnimator;

        private static AnimationSpeedController _instance;

        public static AnimationSpeedController Instance => _instance;
        public Animator MachineAnimator => machineAnimator;

        private void Awake()
        {
            if (_instance != null && _instance != this) { Destroy(gameObject); return; }
            _instance = this;
        }

        public static void SetSpeed(float speed)
        {
            if (_instance?.machineAnimator != null)
                _instance.machineAnimator.speed = Mathf.Max(0f, speed);
        }

        public static void PauseAll()
        {
            if (_instance?.machineAnimator != null)
                _instance.machineAnimator.speed = 0f;
        }

        public static void ResumeAll()
        {
            if (_instance?.machineAnimator != null)
                _instance.machineAnimator.speed = 1f;
        }

        public static void Reset()
        {
            if (_instance?.machineAnimator == null) return;
            _instance.machineAnimator.speed = 1f;
            _instance.machineAnimator.Rebind();
            _instance.machineAnimator.Update(0f);
        }
    }
}
