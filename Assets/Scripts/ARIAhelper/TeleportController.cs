// ─────────────────────────────────────────────────────────────────────────────
// TeleportController.cs — VR-correct "see closer" locomotion.
//
// Fades to black, moves the XR rig to the anchor's _approachPoint child
// (or a computed approach if no such child exists), then fades back in.
// This is the VR replacement for camera zoom — the student moves, not the camera.
//
// Setup:
//   1. Add to a persistent GameObject.
//   2. Assign XRRig (OVRCameraRig or XR Origin root transform).
//   3. Assign FadePanel (full-screen black Image on Screen Space Overlay canvas).
//   4. For precise arrival positions, add a child named "_approachPoint" to any
//      anchor that will be teleported to.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class TeleportController : MonoBehaviour
    {
        [SerializeField] private Transform xrRig;
        [SerializeField] private Image     fadePanel;
        [SerializeField] private float     fadeDuration   = 0.25f;
        [SerializeField] private float     approachOffset = 0.8f;

        public static TeleportController Instance { get; private set; }
        public bool IsTeleporting { get; private set; }

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;

            if (xrRig == null && Camera.main != null)
                xrRig = Camera.main.transform.root;

            if (fadePanel != null)
                fadePanel.color = Color.clear;
        }

        /// <summary>
        /// Called by TeleportAction. onComplete fires when the fade-in finishes.
        /// </summary>
        public void TeleportToAnchor(string anchorName, Action onComplete = null)
        {
            if (IsTeleporting) { onComplete?.Invoke(); return; }

            var anchor = AnchorRegistry.Instance?.GetAnchor(anchorName);
            if (anchor == null)
            {
                Debug.LogWarning($"[TeleportController] Anchor not found: {anchorName}");
                onComplete?.Invoke();
                return;
            }

            Transform dest = anchor.Find("_approachPoint") ?? ComputeApproach(anchor);
            StartCoroutine(DoTeleport(dest, onComplete));
        }

        private IEnumerator DoTeleport(Transform dest, Action onComplete)
        {
            IsTeleporting = true;

            if (fadePanel != null) yield return StartCoroutine(Fade(0f, 1f));

            if (xrRig != null && Camera.main != null)
            {
                Vector3 offset = xrRig.position - Camera.main.transform.position;
                offset.y = 0f;
                xrRig.position = dest.position + offset;
                xrRig.rotation = Quaternion.Euler(0f, dest.eulerAngles.y, 0f);
            }

            yield return null; // one frame for render to update

            if (fadePanel != null) yield return StartCoroutine(Fade(1f, 0f));

            IsTeleporting = false;
            onComplete?.Invoke();
        }

        private IEnumerator Fade(float from, float to)
        {
            float elapsed = 0f;
            while (elapsed < fadeDuration)
            {
                elapsed += Time.deltaTime;
                Color c = Color.black;
                c.a = Mathf.Lerp(from, to, elapsed / fadeDuration);
                fadePanel.color = c;
                yield return null;
            }
            Color final = Color.black;
            final.a = to;
            fadePanel.color = final;
        }

        private Transform ComputeApproach(Transform anchor)
        {
            var go = new GameObject("_approachPoint_runtime");
            go.transform.position = anchor.position - anchor.forward * approachOffset;
            go.transform.LookAt(anchor.position);
            return go.transform;
        }
    }
}
