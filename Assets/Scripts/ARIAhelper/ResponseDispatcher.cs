// ─────────────────────────────────────────────────────────────────────────────
// ResponseDispatcher.cs — Thin router between SessionManager and ActionExecutor.
//
// Responsibilities (only these three):
//   1. Urgency effects (vignette flash + alarm sound)
//   2. TTS speech
//   3. Build IAction list from server response → hand to ActionExecutor
//
// All action logic lives in IAction.cs subclasses. This file no longer contains
// any DoHighlight / DoNavigateTo / etc. methods.
//
// HOW TO SET UP:
//   1. Add this component and ActionExecutor to the same persistent GameObject.
//   2. Drag prefabs and references into Inspector slots.
//   3. SessionManager.OnResponseReady → Dispatch() is wired automatically in Start().
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    // ── TTS Interface & Providers ────────────────────────────────────────────

    public interface ITTSProvider
    {
        void Speak(string text, string urgency, string action, Action onComplete);
        void StopSpeaking();
    }

    public class DebugTTSProvider : ITTSProvider
    {
        public void Speak(string text, string urgency, string action, Action onComplete)
        {
            Debug.Log($"[ARIA Speech] [{urgency.ToUpper()}] \"{text}\"");
            onComplete?.Invoke();
        }

        public void StopSpeaking() { }
    }

    public class ServerTTSProvider : ITTSProvider
    {
        private readonly AudioSource     _audioSource;
        private readonly DebugTTSProvider _fallback = new DebugTTSProvider();
        private Coroutine   _speakCoroutine;
        private MonoBehaviour _host;

        public ServerTTSProvider(AudioSource source, MonoBehaviour host)
        {
            _audioSource = source;
            _host        = host;
        }

        public void Speak(string text, string urgency, string action, Action onComplete)
        {
            if (_audioSource == null || _host == null)
            {
                Debug.LogWarning("[ServerTTS] No AudioSource assigned — falling back to Debug TTS.");
                _fallback.Speak(text, urgency, action, onComplete);
                return;
            }
            _speakCoroutine = _host.StartCoroutine(SpeakCoroutine(text, urgency, action, onComplete));
        }

        public void StopSpeaking()
        {
            if (_speakCoroutine != null && _host != null)
                _host.StopCoroutine(_speakCoroutine);
            if (_audioSource != null && _audioSource.isPlaying)
                _audioSource.Stop();
        }

        private IEnumerator SpeakCoroutine(string text, string urgency, string action, Action onComplete)
        {
            bool done = false, error = false;

            ARIAClient.Instance.SendTtsRequest(
                text, urgency, action,
                clip => { _audioSource.clip = clip; _audioSource.Play(); done = true; },
                err  =>
                {
                    Debug.LogWarning($"[ServerTTS] /tts failed ({err}) — falling back.");
                    _fallback.Speak(text, urgency, action, null);
                    error = true; done = true;
                }
            );

            yield return new WaitUntil(() => done);
            if (!error && _audioSource.isPlaying)
                yield return new WaitWhile(() => _audioSource.isPlaying);

            onComplete?.Invoke();
        }
    }

    // ── ResponseDispatcher ───────────────────────────────────────────────────

    public class ResponseDispatcher : MonoBehaviour
    {
        public static ResponseDispatcher Instance { get; private set; }

        // ── TTS ──────────────────────────────────────────────────────────────

        [Header("TTS — Text to Speech")]
        [SerializeField] private TTSMode    ttsMode = TTSMode.DebugLog;
        [SerializeField] private AudioSource ttsAudioSource;
        public enum TTSMode { DebugLog, ServerTTS }

        // ── Highlight ────────────────────────────────────────────────────────

        [Header("Highlight Part")]
        [SerializeField] private Material highlightMaterial;
        [SerializeField] private float    highlightDuration = 5f;

        // ── Arrow ────────────────────────────────────────────────────────────

        [Header("Spawn Arrow")]
        [SerializeField] private GameObject arrowPrefab;
        [SerializeField] private float      arrowDuration = 8f;

        // ── Label ────────────────────────────────────────────────────────────

        [Header("Show Label")]
        [SerializeField] private GameObject labelPrefab;
        [SerializeField] private float      labelHeightOffset = 0.3f;
        [SerializeField] private float      labelDuration     = 6f;

        // ── Navigation ───────────────────────────────────────────────────────

        [Header("Navigate To")]
        [SerializeField] private GameObject navIndicator;

        // ── Urgency Effects ──────────────────────────────────────────────────

        [Header("Urgency Effects")]
        [SerializeField] private Image      vignetteImage;
        [SerializeField] private AudioSource urgencyAudioSource;
        [SerializeField] private AudioClip  warningChime;
        [SerializeField] private AudioClip  stopAlarm;

        // ── Private ───────────────────────────────────────────────────────────

        private ITTSProvider _tts;

        // ── Lifecycle ────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;

            _tts = ttsMode == TTSMode.ServerTTS
                ? (ITTSProvider)new ServerTTSProvider(ttsAudioSource, this)
                : new DebugTTSProvider();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Start()
        {
            if (SessionManager.Instance != null)
                SessionManager.Instance.OnResponseReady += Dispatch;
            else
                Debug.LogWarning("[ResponseDispatcher] SessionManager not found — call Dispatch() manually.");

            // Wire ActionFactory with our Inspector references so IAction subclasses
            // can instantiate prefabs and apply materials without knowing about the Inspector.
            ActionFactory.HighlightMaterial        = highlightMaterial;
            ActionFactory.ArrowPrefab              = arrowPrefab;
            ActionFactory.LabelPrefab              = labelPrefab;
            ActionFactory.NavIndicator             = navIndicator;
            ActionFactory.DefaultHighlightDuration = highlightDuration;
            ActionFactory.DefaultArrowDuration     = arrowDuration;
            ActionFactory.DefaultLabelDuration     = labelDuration;
            ActionFactory.LabelHeightOffset        = labelHeightOffset;

            // Re-ask ARIA after navigation/quiz completes so the student gets the next cue.
            if (ActionExecutor.Instance != null)
                ActionExecutor.Instance.OnPrimaryActionCompleted += OnPrimaryComplete;
        }

        // ── Public API ────────────────────────────────────────────────────────

        public void Dispatch(ARIATeacherResponse response)
        {
            if (response == null) return;

            // 1. Urgency effects (vignette + alarm)
            HandleUrgency(response.urgency);

            // 2/3. Build action list — defer play_youtube_segment until after TTS so the
            //      intro sentence always plays before the video starts.
            IAction primary = null;
            var secondary   = new List<IAction>();
            var afterSpeech = new List<IAction>();

            if (!string.IsNullOrEmpty(response.action) && response.action != "none")
                primary = ActionFactory.Create(response.action, response.target, null);

            if (response.HasActions)
                foreach (var act in response.actions)
                {
                    var built = ActionFactory.Create(act.type, act.target, act);
                    if (act.type == "play_youtube_segment")
                        afterSpeech.Add(built);
                    else
                        secondary.Add(built);
                }

            ActionExecutor.Instance?.Execute(primary, secondary);

            // 2. TTS speech — placed here so afterSpeech list is in scope.
            //    If video actions exist, they fire only once speech finishes.
            Action onSpeechDone = afterSpeech.Count > 0
                ? () => { foreach (var a in afterSpeech) a.Execute(this); }
                : (Action)null;
            HandleSpeech(response.speech, response.urgency, response.action, onSpeechDone);

            // 4. Source citation chips
            HandleSources(response.sources);

            // 5. Agent directive is already processed by SessionManager.HandleResponse()
            //    before OnResponseReady fires. Show a toast for visibility only.
            if (response.HasAgentDirective)
                ARIAToast.Show("Agent Directive", response.agent_directive, ToastType.AgentDirective, 5f);
        }

        // ── Urgency ───────────────────────────────────────────────────────────

        private void HandleUrgency(string urgency)
        {
            switch (urgency)
            {
                case "STOP":
                    _tts.StopSpeaking();
                    PlayUrgencyClip(stopAlarm, "stopAlarm");
                    FlashVignette(Color.red, 0.55f);
                    break;

                case "high":
                    PlayUrgencyClip(warningChime, "warningChime");
                    FlashVignette(new Color(1f, 0.85f, 0f), 0.35f);
                    break;
            }
        }

        private void PlayUrgencyClip(AudioClip clip, string slotName)
        {
            if (urgencyAudioSource == null)
            {
                Debug.LogWarning($"[ResponseDispatcher] No 'Urgency Audio Source' assigned.");
                return;
            }
            if (clip == null)
            {
                Debug.LogWarning($"[ResponseDispatcher] No clip in '{slotName}' slot.");
                return;
            }
            urgencyAudioSource.PlayOneShot(clip);
        }

        private void FlashVignette(Color color, float alpha)
        {
            if (vignetteImage == null) return;
            color.a = alpha;
            vignetteImage.color = color;
            StartCoroutine(FadeVignette());
        }

        private IEnumerator FadeVignette()
        {
            float elapsed = 0f;
            Color start   = vignetteImage.color;
            while (elapsed < 1.5f)
            {
                elapsed += Time.deltaTime;
                Color c = start;
                c.a = Mathf.Lerp(start.a, 0f, elapsed / 1.5f);
                vignetteImage.color = c;
                yield return null;
            }
            vignetteImage.color = Color.clear;
        }

        // ── Speech ────────────────────────────────────────────────────────────

        private void HandleSpeech(string speech, string urgency, string action, Action onComplete = null)
        {
            if (string.IsNullOrEmpty(speech))
            {
                onComplete?.Invoke();
                return;
            }
            _tts.Speak(speech, urgency, action, onComplete);
        }

        // ── Source Attribution ────────────────────────────────────────────────

        private void HandleSources(List<ARIASourceInfo> sources)
        {
            // Sources display in the dedicated bottom-right panel — not in the toast stack
            ARIASourcePanel.ShowSources(sources);
        }

        // ── Action completion → re-ask ────────────────────────────────────────

        private void OnPrimaryComplete(string actionType)
        {
            bool shouldReAsk = actionType is "navigate_to" or "teleport_to" or "trigger_quiz";
            if (shouldReAsk) StartCoroutine(DelayedReAsk(1.5f));
        }

        private IEnumerator DelayedReAsk(float delay)
        {
            yield return new WaitForSeconds(delay);
            SessionManager.Instance?.TriggerAsk("IDLE");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static void SetTMPText(GameObject go, string text)
        {
            var tmp = go.GetComponentInChildren<TMPro.TMP_Text>();
            if (tmp != null) tmp.text = text;
        }
    }
}
