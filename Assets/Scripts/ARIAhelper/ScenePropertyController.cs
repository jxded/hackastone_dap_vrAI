// ─────────────────────────────────────────────────────────────────────────────
// ScenePropertyController.cs — Controls transparency and tint on anchor objects.
//
// Uses MaterialPropertyBlock — never creates new Material instances (GC safe).
// Required by SetTransparencyAction and SetTintAction in IAction.cs.
//
// Setup: Add to the ARIA Manager GameObject. No Inspector wiring needed.
// ─────────────────────────────────────────────────────────────────────────────

using System.Collections.Generic;
using UnityEngine;

namespace ARIAHelper
{
    public class ScenePropertyController : MonoBehaviour
    {
        public static ScenePropertyController Instance { get; private set; }

        private readonly List<Renderer> _modified = new List<Renderer>();

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
        }

        public static void SetTransparency(string anchorName, float alpha)
        {
            if (!Validate()) return;
            Apply(anchorName, alpha: Mathf.Clamp01(alpha));
        }

        public static void SetTint(string anchorName, Color color)
        {
            if (!Validate()) return;
            Apply(anchorName, tint: color);
        }

        public static void ResetAll()
        {
            if (Instance == null) return;
            foreach (var r in Instance._modified)
                if (r) r.SetPropertyBlock(null);
            Instance._modified.Clear();
        }

        public static void ResetAnchor(string anchorName)
        {
            var anchor = AnchorRegistry.Instance?.GetAnchor(anchorName);
            if (anchor == null || Instance == null) return;

            foreach (var r in anchor.GetComponentsInChildren<Renderer>())
            {
                if (r)
                {
                    r.SetPropertyBlock(null);
                    Instance._modified.Remove(r);
                }
            }
        }

        private static void Apply(string anchorName, float? alpha = null, Color? tint = null)
        {
            var anchor = AnchorRegistry.Instance?.GetAnchor(anchorName);
            if (anchor == null)
            {
                Debug.LogWarning($"[ScenePropertyController] Anchor not found: {anchorName}");
                return;
            }

            foreach (var r in anchor.GetComponentsInChildren<Renderer>())
            {
                var block = new MaterialPropertyBlock();
                r.GetPropertyBlock(block);

                Color c = block.GetColor("_BaseColor");
                if (c == Color.clear) c = Color.white;

                if (alpha.HasValue) c.a = alpha.Value;
                if (tint.HasValue)
                {
                    c   = tint.Value;
                    if (alpha.HasValue) c.a = alpha.Value;
                }

                block.SetColor("_BaseColor", c);
                block.SetColor("_Color", c); // legacy RP fallback
                r.SetPropertyBlock(block);

                if (!Instance._modified.Contains(r)) Instance._modified.Add(r);
            }
        }

        private static bool Validate()
        {
            if (Instance != null) return true;
            Debug.LogWarning("[ScenePropertyController] No instance in scene. Add it to the ARIA Manager.");
            return false;
        }
    }
}
