"""
main.py — FastAPI server, the middle ring.
Unity (or the simulator) POSTs sensor payloads to /ask and gets back
a structured JSON response it can act on immediately.

Start with:
    uvicorn server.main:app --reload --port 8000
"""

import asyncio
import re
import sys
import time
import traceback
from contextlib import asynccontextmanager
from pathlib import Path

# Force UTF-8 stdout so non-ASCII chars in logs don't crash on Windows cp1252.
# reconfigure() fails silently on piped stdout (uvicorn --reload spawns worker as subprocess);
# replacing the TextIOWrapper directly is reliable.
import io as _io
if hasattr(sys.stdout, "buffer"):
    sys.stdout = _io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True)
if hasattr(sys.stderr, "buffer"):
    sys.stderr = _io.TextIOWrapper(sys.stderr.buffer, encoding="utf-8", errors="replace", line_buffering=True)

from fastapi import FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse, Response, HTMLResponse, StreamingResponse
from fastapi.middleware.cors import CORSMiddleware
from groq import RateLimitError as GroqRateLimitError

import server.rate_limit_config as rl
import server.session_state as ss
from server.config import GROQ_API_KEY, GEMINI_API_KEY, KNOWLEDGE_DIR
from server.groq_client import call_llm, call_stt, call_tts
from server.prompt_builder import build_messages, update_session_context
from server.rag_retriever import reload_indices
from server.response_validator import FALLBACKS, parse_and_validate
from server.youtube_searcher import search_and_analyze_youtube
from server.orchestrator import run_pipeline, run_pipeline_stream

# Maximum accepted request body size (1 MB). Protects against oversized history arrays.
_MAX_BODY_BYTES = 1_000_000

# Per-session cooldown: minimum seconds between identical trigger_reason calls.
# Prevents Unity firing dozens of HAZARD_NEAR requests while the student stays in place.
_TRIGGER_COOLDOWN_SECONDS = 5.0
_last_trigger: dict[str, dict[str, float]] = {}  # {session_id: {trigger_reason: timestamp}}


# ── Rate limit tracker ───────────────────────────────────────────────────────

# Tracks when each Groq feature (llm, tts, stt) becomes usable again after a 429.
# Key: feature name. Value: (retry_at_epoch, human_message).
_rate_limited_until: dict[str, tuple[float, str]] = {}


def _parse_retry_seconds(error_str: str) -> float:
    """Extract retry-after seconds from a Groq RateLimitError message string."""
    # "Please try again in 22m0s."
    m = re.search(r"in (\d+)m(\d+(?:\.\d+)?)s", error_str)
    if m:
        return int(m.group(1)) * 60 + float(m.group(2))
    # "Please try again in 20.59s."
    m = re.search(r"in (\d+(?:\.\d+)?)s", error_str)
    if m:
        return float(m.group(1))
    return 60.0  # safe default if format changes


def _record_rate_limit(feature: str, error: GroqRateLimitError) -> JSONResponse:
    """Store the rate limit and return a structured 429 for Unity to display."""
    msg = str(error)
    retry_seconds = _parse_retry_seconds(msg)
    _rate_limited_until[feature] = (time.time() + retry_seconds, msg)
    print(f"[rate-limit] {feature} limited for {retry_seconds:.0f}s")
    return JSONResponse(
        status_code=429,
        content={
            "rate_limited": True,
            "feature": feature,
            "retry_after_seconds": int(retry_seconds),
        },
    )


def _check_rate_limit(feature: str) -> JSONResponse | None:
    """
    Check rate limit state via the rl module. Returns a 429 if blocked,
    None if safe (warning-only cases are handled via response headers).
    Also checks the legacy _rate_limited_until dict from previous 429s.
    """
    # Legacy dict (populated when a real 429 hit the server)
    entry = _rate_limited_until.get(feature)
    if entry:
        retry_at, _ = entry
        remaining = retry_at - time.time()
        if remaining > 0:
            print(f"[rate-limit] {feature} still limited for {remaining:.0f}s — skipping call")
            return JSONResponse(
                status_code=429,
                content={"rate_limited": True, "feature": feature,
                         "retry_after_seconds": int(remaining)},
            )
        del _rate_limited_until[feature]

    # Proactive check from the tracker
    result = rl.check_limits(feature)
    if result and result["blocked"]:
        return JSONResponse(
            status_code=429,
            content={"rate_limited": True, "feature": feature,
                     "retry_after_seconds": result["retry_after_seconds"]},
        )
    return None


def _rate_warning_header(feature: str) -> dict[str, str]:
    """Return an X-ARIA-Rate-Warning header dict if approaching limits, else {}."""
    result = rl.check_limits(feature)
    if result and result.get("warn") and not result.get("blocked"):
        import json as _json
        return {"X-ARIA-Rate-Warning": _json.dumps({
            "feature": result["feature"],
            "reason": result["reason"],
            "retry_after_seconds": result["retry_after_seconds"],
        })}
    return {}


# ── Startup validation ───────────────────────────────────────────────────────

def _validate_config():
    """Validate critical configuration at startup."""
    import server.rag_retriever as rag

    issues = []

    if not GROQ_API_KEY or GROQ_API_KEY.strip() == "":
        issues.append("[ERROR] GROQ_API_KEY is empty. Add your key to .env file and restart.")

    kdir = Path(KNOWLEDGE_DIR)
    if not kdir.exists():
        issues.append(
            f"[WARN]  KNOWLEDGE_DIR does not exist: {KNOWLEDGE_DIR}\n"
            f"   RAG will return no context. If you have .txt files, run: python embed_knowledge.py"
        )
    elif not rag._indices:
        issues.append(
            "[WARN]  No RAG indices loaded (no embeddings.npy files found).\n"
            "   Run: python embed_knowledge.py to embed your .txt files."
        )

    if issues:
        for issue in issues:
            print(issue)
        if any("[ERROR]" in issue for issue in issues):
            print("\n[CRITICAL] Server will not function. Exiting.")
            raise RuntimeError("Configuration validation failed")

    print("[OK] Configuration validated successfully")
    print("   GROQ_API_KEY: set")
    if GEMINI_API_KEY and GEMINI_API_KEY.strip() != "":
            print("   GEMINI_API_KEY: set (Cloud Video Search active)")
    else:
        print("   GEMINI_API_KEY: not set (Agentic search active in Groq fallback mode)")
    print(f"   KNOWLEDGE_DIR: {KNOWLEDGE_DIR}")
    if rag._indices:
        total_chunks = sum(len(idx.chunks) for idx in rag._indices)
        print(f"   RAG indices: {len(rag._indices)} loaded ({total_chunks} chunks)")


# ── App setup ────────────────────────────────────────────────────────────────

@asynccontextmanager
async def lifespan(app: FastAPI):
    _validate_config()
    rl.initialize()
    yield


app = FastAPI(title="VR Teacher Server", version="0.1.0", lifespan=lifespan)

# Allow Unity's UnityWebRequest and the simulator to reach the server
app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"],
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.middleware("http")
async def limit_body_size(request: Request, call_next):
    content_length = request.headers.get("content-length")
    if content_length and int(content_length) > _MAX_BODY_BYTES:
        return JSONResponse(status_code=413, content={"detail": "Request body too large"})
    return await call_next(request)


# ── /ask — main endpoint ─────────────────────────────────────────────────────

@app.post("/ask")
async def ask(request: Request):
    """
    Receives a sensor payload from Unity (or simulator.py) and returns
    a TeacherResponse JSON.

    Expected payload shape (all fields optional except session_id):
    {
        "session_id": "abc123",
        "timestamp": 1234567890.1,
        "machine_state": "printing",      // key from MACHINE_STATES in config.py
        "session_mode": "instructional",  // key from SESSION_MODES in config.py
        "current_step": "Raise laser protection",
        "step_index": 5,
        "total_steps": 7,
        "gaze": {
            "object": "laser_protection_bracket",
            "dwell_seconds": 12.4,
            "is_hazard_object": false
        },
        "idle_seconds": 8.1,
        "hazard": {
            "near": true,
            "zone": "laser_aperture",
            "distance_meters": 0.31
        },
        "repeated_touches": {"object": "laser_protection_bracket", "count": 3},
        "head_rotation_variance": 0.42,
        "utterance": "what does this do?",
        "trigger_reason": "STUDENT_SPEAKS",
        "history": [
            {"role": "assistant", "content": "We are now at the powder loading step."},
            {"role": "user", "content": "ok"}
        ]
    }
    """
    t0 = time.perf_counter()

    try:
        payload = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON payload")

    session_id     = payload.get("session_id", "unknown")
    trigger_reason = payload.get("trigger_reason", "DEFAULT")

    # Deduplicate: drop repeated identical triggers within the cooldown window.
    # STUDENT_SPEAKS is always allowed through (each utterance is unique).
    if trigger_reason != "STUDENT_SPEAKS":
        now = time.time()
        session_triggers = _last_trigger.setdefault(session_id, {})
        last_time = session_triggers.get(trigger_reason, 0.0)
        if now - last_time < _TRIGGER_COOLDOWN_SECONDS:
            print(f"[{session_id}] /ask — trigger={trigger_reason} suppressed (cooldown)")
            return JSONResponse(status_code=200, content={"_suppressed": True})
        session_triggers[trigger_reason] = now

    try:
        print(f"\n[{session_id}] /ask trigger={trigger_reason} "
              f"step={payload.get('current_step', '?')} "
              f"utterance={payload.get('utterance', '')!r}")
    except UnicodeEncodeError:
        print(f"\n[{session_id}] /ask trigger={trigger_reason} (log encode error)")

    limited = _check_rate_limit("llm")
    if limited:
        return limited

    try:
        # ── AGENTIC ORCHESTRATOR ──────────────────────────────────────────
        # Replaces the old linear pipeline (build_messages → call_llm → validate)
        # with the autonomous decision loop: intent classify → RAG → route tools
        # → generate → critique → respond.
        result_dict = await run_pipeline(payload)

        # Echo back the utterance so Unity can confirm what the server received
        utterance = payload.get("utterance", "").strip()
        if utterance:
            result_dict["utterance_heard"] = utterance

        elapsed = (time.perf_counter() - t0) * 1000
        routing = result_dict.get("_routing", {})
        try:
            print(f"[{session_id}] -> speech={result_dict.get('speech', '')!r} "
                  f"action={result_dict.get('action')} urgency={result_dict.get('urgency')} "
                  f"modality={routing.get('modality', '?')} ({elapsed:.0f}ms)")
        except UnicodeEncodeError:
            print(f"[{session_id}] -> {elapsed:.0f}ms (log encode error)")

        # Convert actions[].params dict → params_json string so Unity's
        # JsonUtility (which cannot deserialise arbitrary dicts) can parse it.
        import json as _json
        for act in result_dict.get("actions", []):
            if "params" in act:
                act["params_json"] = _json.dumps(act.pop("params", {}))

        return JSONResponse(
            content=result_dict,
            headers=_rate_warning_header("llm"),
        )

    except GroqRateLimitError as e:
        return _record_rate_limit("llm", e)
    except Exception as e:
        try:
            traceback.print_exc()
        except Exception:
            pass
        # Never let the server crash Unity — return a safe fallback
        fallback = FALLBACKS.get(trigger_reason, FALLBACKS["DEFAULT"])
        return JSONResponse(
            status_code=200,
            content={
                **fallback.model_dump(),
                "_error": str(e),
                "_fallback": True,
            }
        )


# ── /ask-stream — SSE streaming endpoint ─────────────────────────────────────

@app.post("/ask-stream")
async def ask_stream(request: Request):
    """
    Like /ask but streams Agnes's thinking tokens as Server-Sent Events before
    returning the final response. Unity reads this with ARIAStreamClient.cs.

    SSE event format (one per line, blank line separator):
        data: {"type": "status",   "text": "Intent: factual"}
        data: {"type": "thinking", "text": "The student is asking..."}
        data: {"type": "response", "text": "{...full TeacherResponse JSON...}"}
        data: {"type": "error",    "text": "...error message..."}
    """
    import json as _json

    try:
        payload = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON payload")

    session_id = payload.get("session_id", "unknown")

    limited = _check_rate_limit("llm")
    if limited:
        return limited

    queue: asyncio.Queue = asyncio.Queue()

    async def event_sink(event_type: str, text: str) -> None:
        await queue.put((event_type, text))

    async def run_and_signal() -> None:
        try:
            await run_pipeline_stream(payload, event_sink)
        except Exception as e:
            traceback.print_exc()
            await event_sink("error", str(e))
        finally:
            await queue.put(None)  # sentinel — tells generate() to stop

    async def generate():
        asyncio.create_task(run_and_signal())
        try:
            while True:
                item = await asyncio.wait_for(queue.get(), timeout=180.0)
                if item is None:
                    break
                evt_type, text = item
                yield f"data: {_json.dumps({'type': evt_type, 'text': text})}\n\n"
        except asyncio.TimeoutError:
            yield f"data: {_json.dumps({'type': 'error', 'text': 'Stream timed out'})}\n\n"

    return StreamingResponse(
        generate(),
        media_type="text/event-stream",
        headers={
            "Cache-Control": "no-cache",
            "X-Accel-Buffering": "no",
            "Connection": "keep-alive",
        },
    )


# ── /tts ─────────────────────────────────────────────────────────────────────

def _tts_direction(urgency: str, action: str) -> str:
    """Map urgency + action to a Groq TTS style direction tag."""
    if urgency in ("high", "STOP"):
        return "[urgent]"
    if action and action not in ("none", ""):
        return "[authoritatively]"
    return "[professionally]"


@app.post("/tts")
async def tts_synthesise(request: Request):
    """
    Text-to-speech endpoint. Unity POSTs JSON {"text": "...", "urgency": "...", "action": "..."}
    and receives raw WAV bytes back, which it decodes into an AudioClip via WavUtility.
    Uses Groq PlayAI TTS (model: playai-tts, voice: orpheus-v1-english).
    Direction tags are prepended based on urgency/action to shape vocal delivery.
    """
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON payload")

    text    = body.get("text", "").strip()
    urgency = body.get("urgency", "normal")
    action  = body.get("action", "none")

    if not text:
        raise HTTPException(status_code=400, detail="Missing 'text' field")

    direction = _tts_direction(urgency, action)

    limited = _check_rate_limit("tts")
    if limited:
        return limited

    try:
        t0        = time.perf_counter()
        wav_bytes = await call_tts(text, direction)
        elapsed   = (time.perf_counter() - t0) * 1000
        print(f"[tts] {elapsed:.0f}ms | {len(wav_bytes)} bytes | direction={direction!r} | {text[:60]!r}")
        return Response(content=wav_bytes, media_type="audio/wav",
                        headers=_rate_warning_header("tts"))
    except GroqRateLimitError as e:
        return _record_rate_limit("tts", e)
    except Exception as e:
        traceback.print_exc()
        raise HTTPException(status_code=502, detail=f"TTS failed: {e}")


# ── /health ──────────────────────────────────────────────────────────────────

@app.get("/health")
def health():
    evicted = ss.evict_expired()
    return {
        "status": "ok",
        "active_sessions": ss.active_session_count(),
        "evicted_sessions": evicted,
    }

@app.get("/tester", response_class=HTMLResponse)
def get_tester():
    """Returns a standalone HTML UI for testing the /ask endpoint."""
    with open("server/tester.html", "r", encoding="utf-8") as f:
        return f.read()

@app.get("/manifest")
def get_manifest():
    """Exposes the aria_manifest.json truth table to the web simulator."""
    from server.config import _MANIFEST
    return _MANIFEST


# ── /sessions — debug ────────────────────────────────────────────────────────

@app.get("/sessions")
def list_sessions():
    """List all active session IDs."""
    return {"active": list(ss._sessions.keys()), "count": ss.active_session_count()}


@app.get("/session/{session_id}/state")
def session_state_debug(session_id: str):
    """Return the YAML student model block exactly as the LLM sees it."""
    state = ss._sessions.get(session_id)
    if not state:
        raise HTTPException(status_code=404, detail=f"Session '{session_id}' not found")
    return Response(content=state.to_yaml_block(), media_type="text/plain")


@app.get("/rate-limit-status")
def rate_limit_status():
    """Full rate limit state for all Groq features. For monitoring/debugging."""
    return rl.get_status()


@app.get("/rate-limit-status/unity")
def rate_limit_status_unity():
    """Flat, Unity-parseable summary. Called by ARIARateLimitHUD on startup."""
    return rl.get_unity_status()


# ── /reload-knowledge ────────────────────────────────────────────────────────

@app.post("/reload-knowledge")
def reload_knowledge():
    """
    Hot-reload RAG embeddings after running embed_knowledge.py.
    No server restart needed.
    """
    reload_indices()
    return {"status": "reloaded"}


# ── /stt ─────────────────────────────────────────────────────────────────────

@app.post("/stt")
async def stt(request: Request):
    """
    Speech-to-text endpoint. Unity POSTs raw WAV bytes (Content-Type: audio/wav
    or application/octet-stream), receives a transcript string back.

    Unity flow:
        1. Record mic → WAV bytes
        2. POST /stt  → { "transcript": "what does this do?", "duration_ms": 820 }
        3. Display transcript in debug UI ("ARIA heard: ...")
        4. Build sensor payload with utterance = transcript
        5. POST /ask  → normal TeacherResponse

    Sending an empty body returns an empty transcript without error, so Unity
    can always call this endpoint regardless of whether the student spoke.
    """
    t0 = time.perf_counter()
    wav_bytes = await request.body()

    if not wav_bytes:
        return {"transcript": "", "duration_ms": 0}

    limited = _check_rate_limit("stt")
    if limited:
        return limited

    try:
        transcript = await call_stt(wav_bytes)
        elapsed = round((time.perf_counter() - t0) * 1000)

        # Whisper hallucinates these phrases on short/silent audio.
        # Unity-side already guards with a min-sample threshold, but
        # this catches any that slip through (e.g. from remote STT tests).
        _WHISPER_HALLUCINATIONS = {
            "thank you", "thanks", "you", ".", "", "thank you.",
            "thanks.", "you.", "bye", "bye.", "goodbye",
        }
        if transcript.lower().strip(" .,!?") in _WHISPER_HALLUCINATIONS:
            print(f"[stt] filtered hallucination: {transcript!r}")
            transcript = ""

        print(f"[stt] transcript={transcript!r} ({elapsed}ms)")
        return JSONResponse(
            content={"transcript": transcript, "duration_ms": elapsed},
            headers=_rate_warning_header("stt"),
        )
    except GroqRateLimitError as e:
        return _record_rate_limit("stt", e)
    except Exception as e:
        traceback.print_exc()
        raise HTTPException(status_code=502, detail=f"STT failed: {e}")


# ── /youtube_search ──────────────────────────────────────────────────────────

from pydantic import BaseModel

class YouTubeSearchRequest(BaseModel):
    query: str
    mode: str = "transcript"  # "serp", "transcript", or "multimodal"
    force_multimodal: bool = False

@app.post("/youtube_search")
async def youtube_search(request_data: YouTubeSearchRequest):
    """
    Search YouTube for a query, find a relevant video, and analyze it using
    one of three modes: 'serp' (metadata), 'transcript' (text), or 'multimodal' (visual pivot).
    Returns a structured JSON response with start/end timestamps and a summary.
    """
    try:
        result = await search_and_analyze_youtube(
            query=request_data.query,
            mode=request_data.mode,
            force_multimodal=request_data.force_multimodal
        )
        return JSONResponse(content=result)
    except Exception as e:
        traceback.print_exc()
        raise HTTPException(status_code=500, detail=f"YouTube search and analysis failed: {e}")

# -- /director � Wizard of Oz Mode --------------------------------------------

_director_queue = []

@app.post("/director/enqueue")
async def director_enqueue(request: Request):
    data = await request.json()
    _director_queue.append(data)
    return {"status": "enqueued", "queue_size": len(_director_queue)}

@app.get("/director/poll")
def director_poll():
    if _director_queue:
        return _director_queue.pop(0)
    return Response(status_code=204)

@app.get("/director", response_class=HTMLResponse)
def get_director():
    with open("server/director.html", "r", encoding="utf-8") as f:
        return f.read()


# -- /fast-mode — runtime LLM toggle ------------------------------------------

@app.get("/fast-mode")
def fast_mode_status():
    from server.orchestrator import get_fast_mode
    return {"fast_mode": get_fast_mode(), "llm": "groq" if get_fast_mode() else "agnes"}

@app.post("/fast-mode")
async def fast_mode_set(request: Request):
    data = await request.json()
    from server.orchestrator import set_fast_mode
    enabled = bool(data.get("enabled", True))
    set_fast_mode(enabled)
    return {"fast_mode": enabled, "llm": "groq" if enabled else "agnes"}


@app.get("/settings/thinking-budget")
def get_thinking_budget():
    import server.settings as s
    return {"thinking_budget": s.get_thinking_budget()}

@app.post("/settings/thinking-budget")
async def set_thinking_budget(request: Request):
    """
    Set Agnes thinking_budget at runtime. Unity can call this to tune verbosity.
    POST {"budget": 128}  — 0 disables thinking, 512 is very verbose.
    """
    data = await request.json()
    budget = int(data.get("budget", 128))
    import server.settings as s
    s.set_thinking_budget(budget)
    return {"thinking_budget": s.get_thinking_budget()}


@app.get("/config", response_class=HTMLResponse)
def get_config():
    with open("server/config.html", "r", encoding="utf-8") as f:
        return f.read()

@app.post("/config/save")
async def save_config(req: Request):
    """Saves the modified JSON directly to aria_manifest.json"""
    from server.config import _MANIFEST_PATH
    import json
    try:
        data = await req.json()
        with open(_MANIFEST_PATH, "w", encoding="utf-8") as f:
            json.dump(data, f, indent=4)
        return {"status": "success", "message": "Manifest saved! Restart Python server to apply."}
    except Exception as e:
        raise HTTPException(status_code=400, detail=str(e))

