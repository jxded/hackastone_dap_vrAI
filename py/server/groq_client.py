"""
groq_client.py
Thin async wrapper around the Groq Python SDK.
Swap this file to change LLM providers — nothing else needs to change.

All three functions use with_raw_response to capture rate-limit headers
and forward them to rate_limit_config for accurate window tracking.
"""

import io

from groq import AsyncGroq
from .config import GROQ_API_KEY, LLM_MODEL, LLM_MAX_TOKENS, LLM_TEMPERATURE, WHISPER_MODEL, TTS_MODEL, TTS_VOICE
from . import rate_limit_config as rl


_client = AsyncGroq(api_key=GROQ_API_KEY)


async def call_stt(wav_bytes: bytes) -> str:
    """
    Send raw WAV bytes to Groq Whisper and return the transcript string.
    Raises on API errors — caller should catch and return a 502.
    """
    buf = io.BytesIO(wav_bytes)
    buf.name = "audio.wav"
    raw = await _client.audio.transcriptions.with_raw_response.create(
        model=WHISPER_MODEL,
        file=buf,
        language="en",
        response_format="text",
    )
    rl.update_from_headers("stt", dict(raw.headers))
    # parse() is a coroutine; with response_format="text" the result is a
    # Transcription object whose .text holds the transcript string.
    transcription = await raw.parse()
    # response_format="text" → parse() returns a plain str directly
    transcript = transcription if isinstance(transcription, str) else transcription.text
    transcript = transcript.strip()
    # STT doesn't have a meaningful token count — record 1 request unit
    rl.record_usage("stt", 1)
    return transcript


async def call_tts(text: str, direction: str = "") -> bytes:
    """
    Send text to Groq PlayAI TTS and return raw WAV bytes.
    direction: optional Groq style tag e.g. "[urgent]", "[authoritatively]", "[professionally]"
    Raises on API errors — caller should return a 502.
    """
    input_text = f"{direction} {text}".strip() if direction else text
    # audio.speech.create already returns AsyncBinaryAPIResponse which has .headers
    response = await _client.audio.speech.create(
        model=TTS_MODEL,
        voice=TTS_VOICE,
        input=input_text,
        response_format="wav",
    )
    rl.update_from_headers("tts", dict(response.headers))
    wav_bytes = await response.read()
    # Approximate token count: Groq TTS charges ~1 token per character
    rl.record_usage("tts", len(input_text))
    return wav_bytes


async def call_llm(messages: list[dict]) -> str:
    """
    Send a messages[] list to Groq and return the raw text response.

    Returns raw string — caller is responsible for JSON parsing.
    Raises on network/API errors so the server can return a 502.
    """
    raw = await _client.chat.completions.with_raw_response.create(
        model=LLM_MODEL,
        messages=messages,
        max_tokens=LLM_MAX_TOKENS,
        temperature=LLM_TEMPERATURE,
        response_format={"type": "json_object"},
    )
    rl.update_from_headers("llm", dict(raw.headers))
    completion = await raw.parse()
    tokens_used = completion.usage.total_tokens if completion.usage else 0
    rl.record_usage("llm", tokens_used)
    return completion.choices[0].message.content
