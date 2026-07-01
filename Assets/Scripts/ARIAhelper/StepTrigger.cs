// ─────────────────────────────────────────────────────────────────────────────
// StepTrigger.cs
//
// Drop on any interactable prefab (PPE item, control panel button, etc.).
// Set Interaction ID to match a required_interaction string in aria_manifest.json.
//
// Wire your interaction event (Meta grab, button press, collider trigger, etc.)
// to the Interact() method — either via Inspector UnityEvent or code.
//
// Can only be triggered once per step by default (re-arms when step advances).
// ─────────────────────────────────────────────────────────────────────────────

using UnityEngine;
using UnityEngine.Events;

namespace ARIAHelper
{
    public class StepTrigger : MonoBehaviour
    {
        [Tooltip("Must match a string in required_interactions in aria_manifest.json.")]
        [SerializeField] private string interactionId;

        [Tooltip("Optional: fires after the interaction is registered (for visual/audio feedback).")]
        public UnityEvent onTriggered;

        private bool _triggered;

        private void OnEnable()
        {
            if (StepManager.Instance != null)
                StepManager.Instance.OnStepAdvanced += OnStepAdvanced;
        }

        private void OnDisable()
        {
            if (StepManager.Instance != null)
                StepManager.Instance.OnStepAdvanced -= OnStepAdvanced;
        }

        /// <summary>
        /// Call this from your interaction system (Meta grab event, UnityEvent button, etc.).
        /// </summary>
        public void Interact()
        {
            if (_triggered) return;
            if (string.IsNullOrEmpty(interactionId))
            {
                Debug.LogWarning($"[StepTrigger] {gameObject.name} has no Interaction ID set.");
                return;
            }

            _triggered = true;
            StepManager.Instance?.RegisterInteraction(interactionId);
            onTriggered?.Invoke();
        }

        // Re-arm when step advances so the same prefab can be used in multiple steps
        private void OnStepAdvanced(string stepName, int index) => _triggered = false;
    }
}
