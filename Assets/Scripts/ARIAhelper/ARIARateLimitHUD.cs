// ─────────────────────────────────────────────────────────────────────────────
// ARIARateLimitHUD.cs — Always-visible overlay showing Groq API feature status.
//
// Zero setup: add this component to any persistent GameObject. It creates its
// own Canvas, fetches /rate-limit-status/unity on startup, and self-schedules
// wake-up timers at each feature's reset_at — no polling, no Update() checks.
//
// Status colours:
//   Green  — available
//   Orange — approaching limit (warning)
//   Red    — rate-limited, countdown shown
//
// Reacts to ARIAClient.OnRateLimitHit immediately (no fetch needed for that
// transition — we already know the feature just got blocked).
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class ARIARateLimitHUD : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static ARIARateLimitHUD Instance { get; private set; }

        // ── Layout constants ─────────────────────────────────────────────────

        private const float PanelW      = 180f;
        private const float RowH        = 26f;
        private const float DotSize     = 10f;
        private const float Padding     = 8f;
        private const int   FontSize    = 11;
        private const float MarginRight = 12f;
        private const float MarginTop   = 12f;

        private static readonly Color ColAvailable = new Color(0.20f, 0.80f, 0.35f);
        private static readonly Color ColWarning   = new Color(1.00f, 0.65f, 0.20f);
        private static readonly Color ColBlocked   = new Color(0.90f, 0.20f, 0.20f);
        private static readonly Color ColUnknown   = new Color(0.45f, 0.45f, 0.45f);
        private static readonly Color BgColor      = new Color(0.05f, 0.05f, 0.05f, 0.75f);

        // ── Feature rows ─────────────────────────────────────────────────────

        private static readonly string[] Features = { "llm", "tts", "stt" };
        private static readonly string[] Labels   = { "LLM", "TTS", "STT" };

        private struct Row
        {
            public Image  dot;
            public Text   label;
            public string status;   // "available" | "warning" | "blocked" | "unknown"
            public double resetAt;  // Unix timestamp
            public Coroutine wakeUp;
        }

        private Row[] _rows;
        private Font  _font;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            _font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                 ?? Resources.GetBuiltinResource<Font>("Arial.ttf");

            BuildCanvas();
            SetAllUnknown();
        }

        private void Start()
        {
            // Subscribe to live rate-limit events from ARIAClient
            if (ARIAClient.Instance != null)
                ARIAClient.Instance.OnRateLimitHit += OnFeatureLimited;

            // Fetch initial state from server (reads the persisted JSON file)
            FetchStatus();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (ARIAClient.Instance != null)
                ARIAClient.Instance.OnRateLimitHit -= OnFeatureLimited;
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>Force a fresh fetch from the server (e.g. after reconnect).</summary>
        public void FetchStatus()
        {
            if (ARIAClient.Instance == null) return;
            ARIAClient.Instance.FetchRateLimitStatus(ApplyPayload, SetAllUnknown);
        }

        // ── Event handlers ────────────────────────────────────────────────────

        private void OnFeatureLimited(string feature, int retryAfterSeconds)
        {
            int idx = FeatureIndex(feature);
            if (idx < 0) return;

            double resetAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + retryAfterSeconds;
            SetRow(idx, "blocked", resetAt);
            ScheduleWakeUp(idx, retryAfterSeconds);
        }

        // ── Fetch & apply ────────────────────────────────────────────────────

        private void ApplyPayload(ARIAClient.RateLimitStatusPayload payload)
        {
            ApplyFeature(0, payload.llm);
            ApplyFeature(1, payload.tts);
            ApplyFeature(2, payload.stt);
        }

        private void ApplyFeature(int idx, ARIAClient.FeatureRateLimitStatus fs)
        {
            SetRow(idx, fs.status ?? "unknown", fs.reset_at);

            if (fs.status == "blocked" && fs.reset_at > 0)
            {
                double now       = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                float  waitSecs  = Mathf.Max(1f, (float)(fs.reset_at - now));
                ScheduleWakeUp(idx, waitSecs);
            }
        }

        // ── Wake-up timer ────────────────────────────────────────────────────

        private void ScheduleWakeUp(int idx, float waitSeconds)
        {
            if (_rows[idx].wakeUp != null)
                StopCoroutine(_rows[idx].wakeUp);
            _rows[idx].wakeUp = StartCoroutine(WakeUpAt(idx, waitSeconds));
        }

        private IEnumerator WakeUpAt(int idx, float waitSeconds)
        {
            yield return new WaitForSeconds(waitSeconds);

            // Re-fetch to get the authoritative state from the server
            if (ARIAClient.Instance != null)
            {
                ARIAClient.Instance.FetchRateLimitStatus(
                    payload =>
                    {
                        ApplyPayload(payload);
                        // Show a toast so the user knows a feature came back
                        string feat = Features[idx].ToUpper();
                        ARIAToast.Show(
                            $"{feat} Available",
                            $"{feat} rate limit has reset — feature is available again.",
                            ToastType.Info, 5f);
                    },
                    null);
            }
        }

        // ── Row state ────────────────────────────────────────────────────────

        private void SetRow(int idx, string status, double resetAt)
        {
            if (idx < 0 || idx >= _rows.Length) return;
            _rows[idx].status  = status;
            _rows[idx].resetAt = resetAt;

            Color dotColor;
            string labelSuffix = "";

            switch (status)
            {
                case "available":
                    dotColor = ColAvailable;
                    break;
                case "warning":
                    dotColor = ColWarning;
                    labelSuffix = " ⚠";
                    break;
                case "blocked":
                    dotColor = ColBlocked;
                    double remaining = resetAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    labelSuffix = remaining > 0
                        ? $" {FormatDuration((int)remaining)}"
                        : " —";
                    // Tick the countdown every second while blocked
                    if (_rows[idx].wakeUp == null)
                        StartCoroutine(TickCountdown(idx));
                    break;
                default:
                    dotColor = ColUnknown;
                    break;
            }

            _rows[idx].dot.color   = dotColor;
            _rows[idx].label.text  = Labels[idx] + labelSuffix;
            _rows[idx].label.color = dotColor;
        }

        private IEnumerator TickCountdown(int idx)
        {
            while (_rows[idx].status == "blocked")
            {
                yield return new WaitForSeconds(1f);
                if (_rows[idx].status != "blocked") break;

                double remaining = _rows[idx].resetAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (remaining <= 0)
                {
                    _rows[idx].label.text = Labels[idx] + " —";
                    break;
                }
                _rows[idx].label.text = Labels[idx] + " " + FormatDuration((int)remaining);
            }
        }

        private void SetAllUnknown()
        {
            for (int i = 0; i < _rows.Length; i++)
                SetRow(i, "unknown", 0);
        }

        // ── Canvas construction ──────────────────────────────────────────────

        private void BuildCanvas()
        {
            // Canvas — WorldSpace so it renders in both eyes on Quest
            var canvasGO          = new GameObject("[ARIARateLimitHUD Canvas]");
            canvasGO.transform.SetParent(transform, false);
            var canvas            = canvasGO.AddComponent<Canvas>();
            canvas.renderMode     = RenderMode.WorldSpace;
            canvas.worldCamera    = Camera.main;

            canvasGO.transform.SetParent(Camera.main.transform, false);
            canvasGO.transform.localPosition = new Vector3(0f, 0f, 2.5f);
            canvasGO.transform.localRotation = Quaternion.identity;
            canvasGO.transform.localScale    = new Vector3(0.0016f, 0.0016f, 0.0016f);

            var scaler             = canvasGO.AddComponent<CanvasScaler>();
            scaler.uiScaleMode     = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor     = 1f;

            canvasGO.AddComponent<GraphicRaycaster>();
            var pcType = System.Type.GetType("Oculus.Interaction.PointableCanvas, Oculus.Interaction.Runtime");
            if (pcType != null) canvasGO.AddComponent(pcType);

            // Background panel — top-right area in canvas-pixel space
            float panelH = Padding * 2 + RowH * Features.Length;
            var panelGO  = new GameObject("Panel");
            panelGO.transform.SetParent(canvasGO.transform, false);

            var panelRect          = panelGO.AddComponent<RectTransform>();
            panelRect.anchorMin    = Vector2.zero;
            panelRect.anchorMax    = Vector2.zero;
            panelRect.pivot        = new Vector2(1f, 1f);
            panelRect.anchoredPosition = new Vector2(650f, 295f);  // top-right in WorldSpace coords
            panelRect.sizeDelta    = new Vector2(PanelW, panelH);

            var panelImg   = panelGO.AddComponent<Image>();
            panelImg.color = BgColor;

            // Rows
            _rows = new Row[Features.Length];
            for (int i = 0; i < Features.Length; i++)
            {
                float y = -(Padding + RowH * i + RowH * 0.5f);
                _rows[i] = BuildRow(panelGO, i, y);
            }
        }

        private Row BuildRow(GameObject parent, int idx, float yOffset)
        {
            var row = new Row();

            // Dot
            var dotGO    = new GameObject("Dot_" + Features[idx]);
            dotGO.transform.SetParent(parent.transform, false);
            var dotRect          = dotGO.AddComponent<RectTransform>();
            dotRect.anchorMin    = new Vector2(0f, 1f);
            dotRect.anchorMax    = new Vector2(0f, 1f);
            dotRect.pivot        = new Vector2(0.5f, 0.5f);
            dotRect.anchoredPosition = new Vector2(Padding + DotSize * 0.5f, yOffset);
            dotRect.sizeDelta    = new Vector2(DotSize, DotSize);
            row.dot              = dotGO.AddComponent<Image>();
            row.dot.color        = ColUnknown;

            // Label
            var lblGO    = new GameObject("Label_" + Features[idx]);
            lblGO.transform.SetParent(parent.transform, false);
            var lblRect          = lblGO.AddComponent<RectTransform>();
            lblRect.anchorMin    = new Vector2(0f, 1f);
            lblRect.anchorMax    = new Vector2(1f, 1f);
            lblRect.pivot        = new Vector2(0f, 0.5f);
            lblRect.anchoredPosition = new Vector2(Padding + DotSize + 6f, yOffset);
            lblRect.sizeDelta    = new Vector2(-(Padding * 2 + DotSize + 6f), RowH);
            var lbl              = lblGO.AddComponent<Text>();
            lbl.font             = _font;
            lbl.fontSize         = FontSize;
            lbl.color            = ColUnknown;
            lbl.alignment        = TextAnchor.MiddleLeft;
            lbl.text             = Labels[idx];
            row.label            = lbl;

            return row;
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static int FeatureIndex(string feature)
        {
            for (int i = 0; i < Features.Length; i++)
                if (Features[i] == feature) return i;
            return -1;
        }

        private static string FormatDuration(int seconds)
        {
            return seconds >= 60
                ? $"{seconds / 60}m{seconds % 60:D2}s"
                : $"{seconds}s";
        }
    }
}
