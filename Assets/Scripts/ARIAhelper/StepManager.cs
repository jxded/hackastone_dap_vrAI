// ─────────────────────────────────────────────────────────────────────────────
// StepManager.cs
//
// Owns procedure step state. Step definitions are loaded from aria_manifest.json.
//
// Completion modes (set per step in the manifest):
//   "interaction" — all required_interactions must be registered before advancing
//   "llm"         — LLM sends agent_directive "advance_step" to advance
//   "any"         — either interactions complete OR LLM directive advances it
//
// How to wire physical interactions:
//   Add StepTrigger to any interactable prefab → set its Interaction ID to match
//   a string in required_interactions for the relevant step.
//   When the student interacts with it, StepTrigger calls RegisterInteraction().
//
// SessionManager reads CurrentStep / StepIndex from here for the ARIA payload.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ARIAHelper
{
    public class StepManager : MonoBehaviour
    {
        public static StepManager Instance { get; private set; }

        // ── Events ───────────────────────────────────────────────────────────

        public event Action<string, int>  OnStepAdvanced;       // (stepName, newIndex)
        public event Action<string>       OnInteractionRegistered; // (interactionId)
        public event Action               OnAllStepsComplete;

        // ── Runtime state ────────────────────────────────────────────────────

        private List<StepDefinition>  _steps        = new List<StepDefinition>();
        private int                   _currentIndex = 0;
        private HashSet<string>       _completedInteractions = new HashSet<string>();

        // ── Public API ───────────────────────────────────────────────────────

        public string CurrentStepName =>
            _steps.Count > 0 ? _steps[_currentIndex].name : "—";

        public int StepIndex   => _currentIndex;
        public int TotalSteps  => _steps.Count;

        public IReadOnlyList<StepDefinition> Steps => _steps;

        public IReadOnlyCollection<string> CompletedInteractions => _completedInteractions;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            LoadSteps();
        }

        // ── Loading ──────────────────────────────────────────────────────────

        private void LoadSteps()
        {
            string path = Path.Combine(Application.dataPath, "Resources", "aria_manifest.json");
            if (!File.Exists(path))
            {
                // Fallback to Resources.Load at runtime (Quest build)
                var asset = Resources.Load<TextAsset>("aria_manifest");
                if (asset == null) { Debug.LogError("[StepManager] aria_manifest.json not found."); return; }
                ParseManifest(asset.text);
                return;
            }
            ParseManifest(File.ReadAllText(path));
        }

        private void ParseManifest(string json)
        {
            var manifest = JsonUtility.FromJson<ManifestWrapper>(json);
            if (manifest?.procedure_steps == null)
            {
                Debug.LogError("[StepManager] No procedure_steps found in aria_manifest.json.");
                return;
            }
            _steps = new List<StepDefinition>(manifest.procedure_steps);
            Debug.Log($"[StepManager] Loaded {_steps.Count} steps. Current: {CurrentStepName}");
        }

        // ── Interaction registration ─────────────────────────────────────────

        /// <summary>
        /// Called by StepTrigger when a student interacts with a prefab.
        /// If the interaction satisfies the current step's requirements, advances automatically.
        /// </summary>
        public void RegisterInteraction(string interactionId)
        {
            if (_currentIndex >= _steps.Count) return;

            _completedInteractions.Add(interactionId);
            OnInteractionRegistered?.Invoke(interactionId);

            Debug.Log($"[StepManager] Interaction registered: \"{interactionId}\"");

            var step = _steps[_currentIndex];
            bool isInteractionStep = step.completion == "interaction" || step.completion == "any";
            if (isInteractionStep && AreInteractionsMet(step))
            {
                Debug.Log($"[StepManager] All interactions met for \"{step.name}\" → advancing.");
                Advance();
            }
        }

        /// <summary>
        /// Called when the LLM returns agent_directive "advance_step".
        /// Only advances if the current step's completion mode allows it.
        /// </summary>
        public void RequestAdvanceFromLLM()
        {
            if (_currentIndex >= _steps.Count) return;

            var step = _steps[_currentIndex];
            if (step.completion == "llm" || step.completion == "any")
            {
                Debug.Log($"[StepManager] LLM requested advance on \"{step.name}\" → advancing.");
                Advance();
            }
            else
            {
                Debug.Log($"[StepManager] LLM requested advance on \"{step.name}\" but completion mode is \"{step.completion}\". Ignored — waiting for interactions: {string.Join(", ", MissingInteractions(step))}");
            }
        }

        /// <summary>Force-advance regardless of completion mode (facilitator override).</summary>
        public void ForceAdvance() => Advance();

        /// <summary>Jump to a specific step index (facilitator override or skip_to_step directive).</summary>
        public void JumpToStep(int index)
        {
            index = Mathf.Clamp(index, 0, _steps.Count - 1);
            _currentIndex = index;
            _completedInteractions.Clear();
            Debug.Log($"[StepManager] Jumped to step {index}: {CurrentStepName}");
            OnStepAdvanced?.Invoke(CurrentStepName, _currentIndex);
        }

        /// <summary>Returns interaction IDs still needed for the current step.</summary>
        public List<string> MissingInteractionsForCurrentStep() =>
            MissingInteractions(_steps.Count > 0 ? _steps[_currentIndex] : null);

        // ── Private ──────────────────────────────────────────────────────────

        private void Advance()
        {
            if (_currentIndex >= _steps.Count - 1)
            {
                Debug.Log("[StepManager] All steps complete.");
                OnAllStepsComplete?.Invoke();
                return;
            }

            _currentIndex++;
            _completedInteractions.Clear();
            Debug.Log($"[StepManager] → Step {_currentIndex}: {CurrentStepName}");
            OnStepAdvanced?.Invoke(CurrentStepName, _currentIndex);
        }

        private bool AreInteractionsMet(StepDefinition step)
        {
            if (step.required_interactions == null || step.required_interactions.Length == 0)
                return true;
            foreach (var id in step.required_interactions)
                if (!_completedInteractions.Contains(id)) return false;
            return true;
        }

        private List<string> MissingInteractions(StepDefinition step)
        {
            var missing = new List<string>();
            if (step?.required_interactions == null) return missing;
            foreach (var id in step.required_interactions)
                if (!_completedInteractions.Contains(id)) missing.Add(id);
            return missing;
        }

        // ── Serializable types ───────────────────────────────────────────────

        [Serializable]
        public class StepDefinition
        {
            public string   name;
            public string   description;
            public string   completion;           // "interaction" | "llm" | "any"
            public string[] required_interactions;
        }

        [Serializable]
        private class ManifestWrapper
        {
            public StepDefinition[] procedure_steps;
        }
    }
}
