"""
voice_input.py
Records audio from the microphone and returns a transcript via Groq Whisper.
Standalone — can be imported by ask.py or run directly to test STT.

Usage:
    # Test standalone — press Enter to start, Enter again to stop
    python voice_input.py

    # Or import:
    from voice_input import record_and_transcribe
    transcript = record_and_transcribe()

Dependencies:
    pip install groq sounddevice numpy
"""

import io
import sys
import wave
import threading
import numpy as np
import sounddevice as sd
from groq import Groq

# Use the config if running from inside the project, otherwise use env var directly
try:
    from config import GROQ_API_KEY, WHISPER_MODEL
except ImportError:
    import os
    from dotenv import load_dotenv
    load_dotenv()
    GROQ_API_KEY  = os.getenv("GROQ_API_KEY", "")
    WHISPER_MODEL = "whisper-large-v3-turbo"


# ── Audio recording ──────────────────────────────────────────────────────────

SAMPLE_RATE = 16000   # Hz — Whisper works well at 16kHz
CHANNELS    = 1       # mono

# Module-level client — avoids recreating the HTTP connection pool on every call
_groq_client: Groq | None = None

def _get_groq_client() -> Groq:
    global _groq_client
    if _groq_client is None:
        _groq_client = Groq(api_key=GROQ_API_KEY)
    return _groq_client


def record_until_enter(prompt: str = "Recording... press Enter to stop") -> np.ndarray:
    """
    Records audio from the default microphone until the user presses Enter.
    Returns a numpy array of int16 samples.
    """
    frames = []
    stop_event = threading.Event()

    def audio_callback(indata, frame_count, time_info, status):
        if status:
            print(f"[audio] {status}", file=sys.stderr)
        frames.append(indata.copy())

    stream = sd.InputStream(
        samplerate=SAMPLE_RATE,
        channels=CHANNELS,
        dtype="int16",
        callback=audio_callback,
    )

    print(f"\n🎤  {prompt}")
    with stream:
        input()  # blocks until Enter
        stop_event.set()

    if not frames:
        return np.array([], dtype=np.int16)

    audio = np.concatenate(frames, axis=0).flatten()
    return audio


def record_with_silence_detection(
    silence_threshold: float = 0.01,
    silence_duration: float = 1.5,
    max_duration: float = 20.0,
) -> np.ndarray:
    """
    Records until silence is detected for `silence_duration` seconds,
    or until `max_duration` seconds have passed.
    Better for integration — no Enter key needed.

    silence_threshold: RMS amplitude below which audio is considered silent (0–1 range)
    """
    frames = []
    silent_chunks = 0
    total_chunks   = 0
    chunk_duration = 0.1   # seconds per chunk
    chunk_samples  = int(SAMPLE_RATE * chunk_duration)
    max_chunks     = int(max_duration / chunk_duration)
    silence_chunks_needed = int(silence_duration / chunk_duration)

    print("🎤  Listening... (will stop after silence)")

    with sd.InputStream(samplerate=SAMPLE_RATE, channels=CHANNELS, dtype="int16") as stream:
        while total_chunks < max_chunks:
            chunk, _ = stream.read(chunk_samples)
            chunk = chunk.flatten()
            frames.append(chunk)
            total_chunks += 1

            # RMS amplitude check
            rms = np.sqrt(np.mean(chunk.astype(np.float32) ** 2)) / 32768.0
            if rms < silence_threshold:
                silent_chunks += 1
                if silent_chunks >= silence_chunks_needed and total_chunks > silence_chunks_needed:
                    print("  (silence detected — stopping)")
                    break
            else:
                silent_chunks = 0

    return np.concatenate(frames) if frames else np.array([], dtype=np.int16)


def audio_to_wav_bytes(audio: np.ndarray) -> bytes:
    """Convert a numpy int16 array to WAV file bytes."""
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(CHANNELS)
        wf.setsampwidth(2)  # int16 = 2 bytes
        wf.setframerate(SAMPLE_RATE)
        wf.writeframes(audio.tobytes())
    return buf.getvalue()


# ── Transcription ────────────────────────────────────────────────────────────

def transcribe(audio: np.ndarray) -> str:
    """
    Send audio to Groq Whisper and return the transcript text.
    Returns "" if audio is empty or transcription fails.
    """
    if len(audio) < SAMPLE_RATE * 0.3:
        # Less than 300ms of audio — probably silence / accidental trigger
        print("[whisper] Audio too short, skipping.")
        return ""

    wav_bytes = audio_to_wav_bytes(audio)

    client = _get_groq_client()

    # Groq's audio.transcriptions API expects a file-like object
    wav_buffer = io.BytesIO(wav_bytes)
    wav_buffer.name = "audio.wav"  # Groq needs a filename to infer format

    print(f"[whisper] Sending {len(wav_bytes)/1024:.1f}kB to Groq Whisper...")
    result = client.audio.transcriptions.create(
        model=WHISPER_MODEL,
        file=wav_buffer,
        language="en",          # set to None for auto-detect
        response_format="text",
    )

    # result is a string when response_format="text"
    transcript = result.strip() if isinstance(result, str) else result.text.strip()
    print(f"[whisper] Transcript: {transcript!r}")
    return transcript


# ── Convenience wrapper ──────────────────────────────────────────────────────

def record_and_transcribe(mode: str = "enter") -> str:
    """
    Full pipeline: record → transcribe → return transcript string.

    mode:
        "enter"   — press Enter to stop (good for dev)
        "silence" — auto-stop on silence (good for integration)
    """
    if mode == "silence":
        audio = record_with_silence_detection()
    else:
        audio = record_until_enter()

    if len(audio) == 0:
        return ""

    return transcribe(audio)


# ── Standalone test ──────────────────────────────────────────────────────────

if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description="Test STT pipeline")
    parser.add_argument("--mode", choices=["enter", "silence"], default="enter",
                        help="Recording stop mode")
    args = parser.parse_args()

    print("VR Teacher — STT test")
    print(f"Mode: {args.mode}")
    transcript = record_and_transcribe(mode=args.mode)

    if transcript:
        print(f"\n✅ Final transcript: {transcript!r}")
    else:
        print("\n❌ No transcript captured.")
