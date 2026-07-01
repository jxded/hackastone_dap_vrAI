// ─────────────────────────────────────────────────────────────────────────────
// ARIAGazeTarget.cs
//
// Attach this to any GameObject with a Collider that you want ARIA to track
// when the user looks at it. The AnchorId must match a registered anchor
// in aria_manifest.json.
// ─────────────────────────────────────────────────────────────────────────────

using UnityEngine;

namespace ARIAHelper
{
    public class ARIAGazeTarget : MonoBehaviour
    {
        [Tooltip("The ID of the anchor this object represents (e.g., 'build_chamber'). Must match an entry in aria_manifest.json.")]
        [SerializeField] private string anchorId;

        public string AnchorId => anchorId;
    }
}
