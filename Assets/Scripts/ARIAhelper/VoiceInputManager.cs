// ─────────────────────────────────────────────────────────────────────────────
// VoiceInputManager.cs — Microphone → STT → ask pipeline for ARIA.
//
// Two modes selectable in the Inspector:
//
//   PushToTalk  — hold a key/button to record mic audio, release to send to
//                 POST /stt, then fire SessionManager.TriggerAsk("STUDENT_SPEAKS").
//
//   TextInput   — type a question into a UI Input Field and press Enter.
//                 Skips the mic entirely. Use this for testing without a mic.
//
// HOW TO SET UP:
//   1. Add this component to a persistent GameObject in your scene.
//   2. Choose an Input Mode in the Inspector.
//   3. PushToTalk: set the recordKey (default Space) and optionally assign
//      a UI Text label to show recording state.
//   4. TextInput: assign the simulatedInputField (a Unity UI InputField).
//
// Depends on: ARIAPayload.cs, ARIAClient.cs, SessionManager.cs
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using TMPro;

namespace ARIAHelper
{
    public class VoiceInputManager : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────────────

        public static VoiceInputManager Instance { get; private set; }

        // ── Mode ─────────────────────────────────────────────────────────────

        public enum InputMode { PushToTalk, TextInput }

        [Header("Input Mode")]
        [Tooltip("PushToTalk: hold a key to record mic audio, release to send for transcription.\n" +
                 "TextInput: type into a UI InputField and press Enter — no mic needed.")]
        [SerializeField] private InputMode inputMode = InputMode.TextInput;

        // ── Push-to-Talk ──────────────────────────────────────────────────────

        [Header("Push to Talk")]
        [Tooltip("Hold this key to record (keyboard / editor). Release to send audio for STT.")]
        [SerializeField] private Key recordKey = Key.Space;

        [Tooltip("Quest controller button to hold for PTT. Set to None to disable controller input.")]
        [SerializeField] private OVRInput.Button controllerButton = OVRInput.Button.PrimaryHandTrigger;

        [Tooltip("Which controller(s) to listen on for the PTT button.")]
        [SerializeField] private OVRInput.Controller controllerMask = OVRInput.Controller.All;

        [Tooltip("Maximum recording duration in seconds. Recording stops automatically at this limit.")]
        [SerializeField] private float maxRecordSeconds = 10f;

        [Tooltip("Optional: a UI Text label shown to the student while recording is active.")]
        [SerializeField] private TextMeshProUGUI recordingStatusLabel;

        [Tooltip("Text shown in recordingStatusLabel while the mic is active.")]
        [SerializeField] private string recordingText = "● Recording…";

        [Tooltip("Text shown while the audio is being transcribed.")]
        [SerializeField] private string processingText = "Transcribing…";

        // ── Text Input (Simulated) ────────────────────────────────────────────

        [Header("Text Input (No Mic)")]
        [Tooltip("A UI InputField where the student types their question.\n" +
                 "Press Enter (or Submit) to send directly to ARIA without STT.")]
        [SerializeField] private InputField simulatedInputField;

        // ── Transcript Display ────────────────────────────────────────────────

        [Header("Transcript Display (optional)")]
        [Tooltip("A UI Text element that shows what ARIA heard after STT.\n" +
                 "Leave empty to log to Console only.")]
        [SerializeField] private TextMeshProUGUI transcriptLabel;

        [Tooltip("How long (seconds) the transcript label stays visible before clearing.")]
        [SerializeField] private float transcriptDisplaySeconds = 4f;

        // ── Private State ─────────────────────────────────────────────────────

        private bool      _isRecording;
        private AudioClip _recordingClip;
        private string    _micDevice;
        private Coroutine _autoStopCoroutine;

        // ── Lifecycle ─────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (_isRecording) StopRecording(send: false);
        }

        private void Start()
        {
            SetStatusLabel(null);

            if (inputMode == InputMode.TextInput && simulatedInputField != null)
            {
                simulatedInputField.onSubmit.AddListener(OnSimulatedSubmit);
                Debug.Log("[VoiceInputManager] Text input mode active. Type in the input field and press Enter.");
            }
            else if (inputMode == InputMode.PushToTalk)
            {
                _micDevice = Microphone.devices.Length > 0 ? Microphone.devices[0] : null;
                if (_micDevice == null)
                    Debug.LogWarning("[VoiceInputManager] No microphone detected. " +
                                     "Switch to TextInput mode or connect a mic.");
                else
                {
                    string ctrlInfo = controllerButton != OVRInput.Button.None
                        ? $" | controller: [{controllerButton}]" : "";
                    Debug.Log($"[VoiceInputManager] Push-to-talk ready. Hold [{recordKey}]{ctrlInfo} to speak. Mic: {_micDevice}");
                }
            }
        }

        private void Update()
        {
            if (inputMode != InputMode.PushToTalk || _micDevice == null) return;

            bool pressedThisFrame  = false;
            bool releasedThisFrame = false;

            var kb = Keyboard.current;
            if (kb != null)
            {
                pressedThisFrame  |= kb[recordKey].wasPressedThisFrame;
                releasedThisFrame |= kb[recordKey].wasReleasedThisFrame;
            }

            if (controllerButton != OVRInput.Button.None)
            {
                pressedThisFrame  |= OVRInput.GetDown(controllerButton, controllerMask);
                releasedThisFrame |= OVRInput.GetUp(controllerButton, controllerMask);
            }

            if (pressedThisFrame && !_isRecording)
                StartRecording();

            if (releasedThisFrame && _isRecording)
                StopRecording(send: true);
        }

        // ── Push-to-Talk ──────────────────────────────────────────────────────

        private void StartRecording()
        {
            if (_isRecording) return;

            _recordingClip = Microphone.Start(_micDevice, false, Mathf.CeilToInt(maxRecordSeconds), 16000);
            _isRecording   = true;

            SetStatusLabel(recordingText);
            Debug.Log("[VoiceInputManager] Recording started.");

            // Auto-stop when the max duration is reached
            _autoStopCoroutine = StartCoroutine(AutoStopAfter(maxRecordSeconds));
        }

        private void StopRecording(bool send)
        {
            if (!_isRecording) return;

            if (_autoStopCoroutine != null)
            {
                StopCoroutine(_autoStopCoroutine);
                _autoStopCoroutine = null;
            }

            // Capture how many samples were actually recorded before stopping
            int samplesRecorded = Microphone.GetPosition(_micDevice);
            Microphone.End(_micDevice);
            _isRecording = false;

            Debug.Log($"[VoiceInputManager] Recording stopped ({samplesRecorded} samples).");

            // Require at least 0.6s of audio. Whisper hallucinates ("thank you", "you")
            // on very short or silent clips — this is the primary guard against that.
            int minSamples = Mathf.CeilToInt(_recordingClip.frequency * 0.6f);
            if (!send || samplesRecorded < minSamples || _recordingClip == null)
            {
                if (samplesRecorded > 0 && samplesRecorded < minSamples)
                    Debug.Log($"[VoiceInputManager] Recording too short ({samplesRecorded} samples < {minSamples} min) — discarded.");
                SetStatusLabel(null);
                return;
            }

            SetStatusLabel(processingText);

            // Trim the clip to the actual recorded length
            float[] samples = new float[samplesRecorded * _recordingClip.channels];
            _recordingClip.GetData(samples, 0);

            byte[] wavBytes = EncodeToWav(samples, _recordingClip.channels, _recordingClip.frequency);
            SendForTranscription(wavBytes);
        }

        private IEnumerator AutoStopAfter(float seconds)
        {
            yield return new WaitForSeconds(seconds);
            if (_isRecording)
            {
                Debug.Log("[VoiceInputManager] Max recording duration reached — stopping.");
                StopRecording(send: true);
            }
        }

        // ── Text Input ────────────────────────────────────────────────────────

        private void OnSimulatedSubmit(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            simulatedInputField.text = "";
            simulatedInputField.ActivateInputField();

            ShowTranscript(text);
            DispatchUtterance(text);
        }

        // ── STT → Dispatch ────────────────────────────────────────────────────

        private void SendForTranscription(byte[] wavBytes)
        {
            ARIAClient.Instance.SendSttRequest(
                wavBytes,
                onSuccess: response =>
                {
                    SetStatusLabel(null);

                    if (!response.HasTranscript)
                    {
                        Debug.Log("[VoiceInputManager] STT returned empty transcript.");
                        return;
                    }

                    ShowTranscript(response.transcript);
                    DispatchUtterance(response.transcript);
                },
                onError: error =>
                {
                    SetStatusLabel(null);
                    Debug.LogWarning($"[VoiceInputManager] STT failed: {error}");
                }
            );
        }

        private void DispatchUtterance(string transcript)
        {
            if (SessionManager.Instance == null)
            {
                Debug.LogWarning("[VoiceInputManager] SessionManager not found — cannot send utterance.");
                return;
            }

            SessionManager.Instance.TriggerAsk("STUDENT_SPEAKS", utterance: transcript);
        }

        // ── UI Helpers ────────────────────────────────────────────────────────

        private void SetStatusLabel(string text)
        {
            if (recordingStatusLabel == null) return;
            recordingStatusLabel.text    = text ?? "";
            recordingStatusLabel.enabled = !string.IsNullOrEmpty(text);
        }

        private void ShowTranscript(string text)
        {
            Debug.Log($"[VoiceInputManager] ARIA heard: \"{text}\"");

            ARIAToast.Show("Student said", $"\"{text}\"", ToastType.Info, 3.5f);

            if (transcriptLabel == null) return;

            transcriptLabel.text    = $"ARIA heard: \"{text}\"";
            transcriptLabel.enabled = true;

            StartCoroutine(ClearTranscriptAfter(transcriptDisplaySeconds));
        }

        private IEnumerator ClearTranscriptAfter(float delay)
        {
            yield return new WaitForSeconds(delay);
            if (transcriptLabel != null)
            {
                transcriptLabel.text    = "";
                transcriptLabel.enabled = false;
            }
        }

        // ── WAV Encoding ──────────────────────────────────────────────────────

        /// <summary>
        /// Encode raw PCM float samples into a standard 16-bit WAV byte array
        /// suitable for POST /stt. Handles mono and stereo.
        /// </summary>
        private static byte[] EncodeToWav(float[] samples, int channels, int sampleRate)
        {
            const int headerSize    = 44;
            int       byteDepth     = 2; // 16-bit
            int       dataBytes     = samples.Length * byteDepth;
            byte[]    wav           = new byte[headerSize + dataBytes];
            int       byteRate      = sampleRate * channels * byteDepth;
            int       blockAlign    = channels * byteDepth;

            // RIFF header
            WriteString(wav, 0,  "RIFF");
            WriteInt32(wav,  4,  headerSize + dataBytes - 8);
            WriteString(wav, 8,  "WAVE");

            // fmt chunk
            WriteString(wav, 12, "fmt ");
            WriteInt32(wav,  16, 16);           // chunk size
            WriteInt16(wav,  20, 1);            // PCM format
            WriteInt16(wav,  22, (short)channels);
            WriteInt32(wav,  24, sampleRate);
            WriteInt32(wav,  28, byteRate);
            WriteInt16(wav,  32, (short)blockAlign);
            WriteInt16(wav,  34, (short)(byteDepth * 8));

            // data chunk
            WriteString(wav, 36, "data");
            WriteInt32(wav,  40, dataBytes);

            // PCM samples
            for (int i = 0; i < samples.Length; i++)
            {
                short s = (short)Mathf.Clamp(Mathf.RoundToInt(samples[i] * 32767f), -32768, 32767);
                wav[headerSize + i * 2]     = (byte)(s & 0xFF);
                wav[headerSize + i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }

            return wav;
        }

        private static void WriteString(byte[] buf, int offset, string s)
        {
            for (int i = 0; i < s.Length; i++)
                buf[offset + i] = (byte)s[i];
        }

        private static void WriteInt32(byte[] buf, int offset, int v)
        {
            buf[offset]     = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8)  & 0xFF);
            buf[offset + 2] = (byte)((v >> 16) & 0xFF);
            buf[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static void WriteInt16(byte[] buf, int offset, short v)
        {
            buf[offset]     = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
        }
    }
}
