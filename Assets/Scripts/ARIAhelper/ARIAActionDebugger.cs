// ─────────────────────────────────────────────────────────────────────────────
// ARIAActionDebugger.cs — Play-mode action tester for ResponseDispatcher.
//
// Add to any GameObject in the scene. All fields are set in the Inspector.
// Fires fake ARIATeacherResponses directly into ResponseDispatcher.Dispatch()
// so the full pipeline (urgency, TTS, world action) runs as in production.
//
// Keybinds (active in Play mode):
//   H  — highlight_part     on Target Anchor
//   J  — spawn_arrow        on Target Anchor
//   K  — show_label         on Target Anchor  (uses Label Text if set)
//   N  — navigate_to        on Target Anchor
//   W  — warn_hazard        on Target Anchor  (urgency = STOP)
//   P  — play_animation     using Anim Clip Name
//   T  — speak              Test Speech  (urgency = normal)
//   Y  — speak              Test Speech  (urgency = high)
//   U  — speak              Test Speech  (urgency = STOP)
//
// Depends on: ResponseDispatcher.cs, ARIAPayload.cs
// ─────────────────────────────────────────────────────────────────────────────

using UnityEngine;
using UnityEngine.InputSystem;

namespace ARIAHelper
{
    public class ARIAActionDebugger : MonoBehaviour
    {
        [Header("Target")]
        [Tooltip("Anchor name sent as the 'target' field. Must be in AnchorRegistry.")]
        [SerializeField] private string targetAnchor = "build_chamber";

        [Tooltip("Text shown by show_label. Falls back to Target Anchor if empty.")]
        [SerializeField] private string labelText = "";

        [Tooltip("Animation clip name used by play_animation.")]
        [SerializeField] private string animClipName = "idle";

        [Header("Speech Test")]
        [Tooltip("Text spoken by the T / Y / U keys (normal / high / STOP urgency).")]
        [SerializeField] private string testSpeech = "This is a test of the ARIA speech system.";

        [Header("Keybinds")]
        [SerializeField] private Key keyHighlight  = Key.H;
        [SerializeField] private Key keyArrow      = Key.J;
        [SerializeField] private Key keyLabel      = Key.K;
        [SerializeField] private Key keyNavigate   = Key.N;
        [SerializeField] private Key keyWarn       = Key.W;
        [SerializeField] private Key keyAnimate    = Key.P;
        [SerializeField] private Key keySpeakNormal = Key.T;
        [SerializeField] private Key keySpeakHigh  = Key.Y;
        [SerializeField] private Key keySpeakStop  = Key.U;

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb == null) return;

            if (kb[keyHighlight ].wasPressedThisFrame) Fire("highlight_part",  targetAnchor, "normal");
            if (kb[keyArrow     ].wasPressedThisFrame) Fire("spawn_arrow",      targetAnchor, "normal");
            if (kb[keyLabel     ].wasPressedThisFrame) Fire("show_label",       targetAnchor, "normal");
            if (kb[keyNavigate  ].wasPressedThisFrame) Fire("navigate_to",      targetAnchor, "normal");
            if (kb[keyWarn      ].wasPressedThisFrame) Fire("warn_hazard",      targetAnchor, "STOP");
            if (kb[keyAnimate   ].wasPressedThisFrame) Fire("play_animation",   animClipName,  "normal");
            if (kb[keySpeakNormal].wasPressedThisFrame) FireSpeech("normal");
            if (kb[keySpeakHigh ].wasPressedThisFrame) FireSpeech("high");
            if (kb[keySpeakStop ].wasPressedThisFrame) FireSpeech("STOP");
        }

        private void Fire(string action, string target, string urgency)
        {
            if (ResponseDispatcher.Instance == null)
            {
                Debug.LogWarning("[ARIAActionDebugger] No ResponseDispatcher in scene.");
                return;
            }

            // For show_label, prefer the labelText field if filled in
            string resolvedTarget = (action == "show_label" && !string.IsNullOrEmpty(labelText))
                ? labelText
                : target;

            var response = new ARIATeacherResponse
            {
                speech   = $"This is the Hopper Lid. Move to the highlighted part, and interact with it to open the lid.",
                action   = action,
                target   = resolvedTarget,
                urgency  = urgency,
                inferred_state       = "on_track",
                next_trigger_seconds = 5,
            };

            Debug.Log($"[ARIAActionDebugger] Dispatching: action={action} target={resolvedTarget} urgency={urgency}");
            ResponseDispatcher.Instance.Dispatch(response);
        }

        private void FireSpeech(string urgency)
        {
            if (ResponseDispatcher.Instance == null)
            {
                Debug.LogWarning("[ARIAActionDebugger] No ResponseDispatcher in scene.");
                return;
            }

            var response = new ARIATeacherResponse
            {
                speech   = testSpeech,
                action   = "none",
                target   = null,
                urgency  = urgency,
                inferred_state       = "on_track",
                next_trigger_seconds = 5,
            };

            Debug.Log($"[ARIAActionDebugger] Speech [{urgency.ToUpper()}]: \"{testSpeech}\"");
            ResponseDispatcher.Instance.Dispatch(response);
        }
    }
}
