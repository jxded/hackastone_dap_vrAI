// ─────────────────────────────────────────────────────────────────────────────
// AnchorRegistry.cs
//
// Single source of truth for anchor names, hazard tables, and animation clips
// is Assets/Resources/aria_manifest.json — shared with the Python server.
//
// Setup: Add to ARIA Manager. The anchor list auto-populates from the manifest
// in the Editor — just drag GameObjects into the pre-named slots.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ARIAHelper
{
    public class AnchorRegistry : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static AnchorRegistry Instance { get; private set; }

        // ── Inspector ────────────────────────────────────────────────────────

        [Header("Anchor Mappings")]
        [Tooltip("Map each logical anchor name (from aria_manifest.json) to a scene GameObject.")]
        [SerializeField] private List<AnchorEntry> anchors = new List<AnchorEntry>();

        [Header("Machine State")]
        [SerializeField] private string currentMachineState = "idle";

        [Header("Lid State")]
        [SerializeField] private bool _lidIsOpen = false;

        // ── Events ───────────────────────────────────────────────────────────

        public event Action<string> OnMachineStateChanged;

        // ── Private state ────────────────────────────────────────────────────

        private Dictionary<string, Transform>      _anchorLookup;
        private Dictionary<string, List<string>>   _hazardTable;
        private string[]                           _knownAnchorNames;
        private string[]                           _animationClips;

        // ── Serializable types ───────────────────────────────────────────────

        [Serializable]
        public class AnchorEntry
        {
            [Tooltip("Must match a name in aria_manifest.json")]
            public string     name;
            [Tooltip("The physical part geometry (for highlights, raycast gazing, arrows)")]
            public GameObject target;
            [Tooltip("(Optional) Floor-level spot where the student should stand. Used by navigate_to.")]
            public GameObject approachPoint;
            [Tooltip("If true, the machine lid must be open before highlight_part or navigate_to can target this anchor. ActionExecutor auto-plays open_lid first.")]
            public bool       requiresLidOpen;
        }

        // JSON manifest types
        [Serializable] private class ManifestAnchor      { public string name; public string label; }
        [Serializable] private class ManifestState       { public string name; public string description; public string[] hazard_anchors; public string aria_note; }
        [Serializable] private class Manifest
        {
            public ManifestAnchor[] anchors;
            public ManifestState[]  machine_states;
            public string[]         animation_clips;
        }

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;

            LoadManifest();
            BuildAnchorLookup();
        }

        private void Start()
        {
            ValidateAnchors();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            // Read manifest directly (Resources.Load not available in OnValidate)
            string path = Path.Combine(Application.dataPath, "Resources", "aria_manifest.json");
            if (!File.Exists(path)) return;

            Manifest manifest;
            try   { manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(path)); }
            catch { return; }

            if (manifest?.anchors == null) return;

            // Build name→index map of existing entries
            var existing = new Dictionary<string, int>();
            for (int i = 0; i < anchors.Count; i++)
                if (!string.IsNullOrEmpty(anchors[i]?.name))
                    existing[anchors[i].name] = i;

            // Add any manifest anchor that isn't in the list yet
            bool dirty = false;
            foreach (var a in manifest.anchors)
            {
                if (existing.ContainsKey(a.name)) continue;
                anchors.Add(new AnchorEntry { name = a.name });
                dirty = true;
            }

            // Reorder list to match manifest order, preserving existing GameObject refs
            if (dirty || anchors.Count != manifest.anchors.Length)
            {
                var ordered = new List<AnchorEntry>();
                foreach (var a in manifest.anchors)
                {
                    var entry = anchors.Find(e => e.name == a.name) ?? new AnchorEntry { name = a.name };
                    ordered.Add(entry);
                }
                anchors.Clear();
                anchors.AddRange(ordered);
                UnityEditor.EditorUtility.SetDirty(this);
            }
        }
#endif

        // ── Manifest loading ─────────────────────────────────────────────────

        private void LoadManifest()
        {
            var asset = Resources.Load<TextAsset>("aria_manifest");
            if (asset == null)
            {
                Debug.LogError("[AnchorRegistry] aria_manifest.json not found in Resources. Hazard table and anchor validation disabled.");
                _knownAnchorNames = Array.Empty<string>();
                _animationClips   = Array.Empty<string>();
                _hazardTable      = new Dictionary<string, List<string>>();
                return;
            }

            var manifest = JsonUtility.FromJson<Manifest>(asset.text);

            // Known anchor names
            _knownAnchorNames = new string[manifest.anchors.Length];
            for (int i = 0; i < manifest.anchors.Length; i++)
                _knownAnchorNames[i] = manifest.anchors[i].name;

            // Animation clips
            _animationClips = manifest.animation_clips ?? Array.Empty<string>();

            // Hazard table
            _hazardTable = new Dictionary<string, List<string>>();
            foreach (var state in manifest.machine_states)
            {
                var hazards = new List<string>(state.hazard_anchors ?? Array.Empty<string>());
                _hazardTable[state.name] = hazards;
            }

            Debug.Log($"[AnchorRegistry] Manifest loaded — {_knownAnchorNames.Length} anchors, {_hazardTable.Count} machine states, {_animationClips.Length} animation clips.");
        }

        // ── Public API — Anchors ─────────────────────────────────────────────

        public Transform GetAnchor(string anchorName)
        {
            if (_anchorLookup != null && _anchorLookup.TryGetValue(anchorName, out Transform t))
                return t;
            Debug.LogWarning($"[AnchorRegistry] Unknown anchor: \"{anchorName}\"");
            return null;
        }

        public Transform GetApproachPoint(string anchorName)
        {
            if (_anchorLookup != null && _anchorLookup.TryGetValue(anchorName, out Transform t))
            {
                // Find the entry to check if it has a specific approach point
                var entry = anchors.Find(e => e.name == anchorName);
                if (entry != null && entry.approachPoint != null)
                    return entry.approachPoint.transform;
                // Fallback to the target itself
                return t;
            }
            Debug.LogWarning($"[AnchorRegistry] Unknown anchor for approach point: \"{anchorName}\"");
            return null;
        }

        public bool TryGetAnchor(string anchorName, out Transform t)
        {
            t = null;
            return _anchorLookup != null && _anchorLookup.TryGetValue(anchorName, out t);
        }

        public bool HasAnchor(string anchorName) =>
            _anchorLookup != null && _anchorLookup.ContainsKey(anchorName);

        public AnchorEntry GetEntry(string anchorName) =>
            string.IsNullOrEmpty(anchorName) ? null : anchors.Find(e => e.name == anchorName);

        // ── Public API — Machine State & Hazards ─────────────────────────────

        public void SetMachineState(string state)
        {
            if (!_hazardTable.ContainsKey(state))
                Debug.LogWarning($"[AnchorRegistry] Unknown machine state: \"{state}\". Valid: {string.Join(", ", _hazardTable.Keys)}");

            currentMachineState = state;
            OnMachineStateChanged?.Invoke(state);
        }

        public string GetMachineState() => currentMachineState;

        public bool LidIsOpen => _lidIsOpen;

        public void SetLidOpen(bool open)
        {
            _lidIsOpen = open;
            Debug.Log($"[AnchorRegistry] Lid state -> {(open ? "OPEN" : "CLOSED")}");
        }

        public bool IsActiveHazard(string anchorName)
        {
            return _hazardTable.TryGetValue(currentMachineState, out var hazards) && hazards.Contains(anchorName);
        }

        public List<string> GetActiveHazards()
        {
            return _hazardTable.TryGetValue(currentMachineState, out var hazards)
                ? new List<string>(hazards)
                : new List<string>();
        }

        // ── Public API — Animation Clips ─────────────────────────────────────

        public string[] GetAnimationClips() => _animationClips;

        public bool IsValidClip(string clip)
        {
            foreach (var c in _animationClips)
                if (c == clip) return true;
            return false;
        }

        // ── Private helpers ──────────────────────────────────────────────────

        private void BuildAnchorLookup()
        {
            _anchorLookup = new Dictionary<string, Transform>(anchors.Count);
            foreach (var entry in anchors)
            {
                if (string.IsNullOrEmpty(entry.name) || entry.target == null) continue;
                if (!_anchorLookup.ContainsKey(entry.name))
                    _anchorLookup[entry.name] = entry.target.transform;
            }
        }

        private void ValidateAnchors()
        {
            var registered = new HashSet<string>(_anchorLookup.Keys);
            var missing    = new List<string>();

            foreach (var name in _knownAnchorNames)
                if (!registered.Contains(name))
                    missing.Add(name);

            if (missing.Count > 0)
                Debug.LogWarning($"[AnchorRegistry] {missing.Count}/{_knownAnchorNames.Length} anchors not yet wired in Inspector: {string.Join(", ", missing)}");
            else
                Debug.Log($"[AnchorRegistry] All {_knownAnchorNames.Length} anchors wired.");
        }
    }
}
