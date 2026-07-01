"""
response_validator.py
Defines the expected LLM response shape and provides a safe fallback
so Unity never receives malformed data regardless of what the LLM returns.
"""

import json
import re
from typing import Literal, Optional
from pydantic import BaseModel, field_validator, ValidationError
from .config import VALID_ACTIONS, SCENE_ANCHORS, INFERRED_STATES


# ── Action item model (secondary actions[] array) ────────────────────────────

class ActionItem(BaseModel):
    type: str = "none"
    target: Optional[str] = None
    params: dict = {}

    @field_validator("type")
    @classmethod
    def validate_type(cls, v):
        from server.config import VALID_ACTIONS
        return v if v in VALID_ACTIONS else "none"

    @field_validator("target")
    @classmethod
    def validate_target(cls, v):
        from server.config import SCENE_ANCHORS
        return v if (v is None or v in SCENE_ANCHORS) else None


# ── Response model ───────────────────────────────────────────────────────────

class TeacherResponse(BaseModel):
    speech: str
    # action is validated against VALID_ACTIONS at runtime so the two stay in sync
    action: str = "none"
    target: Optional[str] = None
    urgency: Literal["normal", "high", "STOP"] = "normal"
    # inferred_state validated against INFERRED_STATES dict — add new states in config.py
    inferred_state: str = "on_track"
    next_trigger_seconds: int = 15
    utterance_heard: Optional[str] = None  # echoed back from payload for debug

    # Multi-action support — secondary simultaneous actions alongside the primary.
    # Unity processes all of them concurrently via ActionExecutor.
    actions: list[ActionItem] = []

    # Phase 5 fields — surfaced to Unity for citation chips and future agent directives.
    # The LLM does not return these; main.py injects them after the LLM call.
    # Both are backwards-compatible: Unity ignores null/empty safely.
    sources: list[dict] = []           # [{"title": "...", "origin": "rag", "ref": "..."}]
    agent_directive: Optional[str] = None  # future: "skip_to_step:7", "switch_mode:quiz_mode"

    @field_validator("speech")
    @classmethod
    def speech_not_empty(cls, v):
        v = v.strip()
        if not v:
            raise ValueError("speech cannot be empty")
        return v

    @field_validator("inferred_state")
    @classmethod
    def inferred_state_must_be_valid(cls, v):
        if v not in INFERRED_STATES:
            return "on_track"
        return v

    @field_validator("action")
    @classmethod
    def action_must_be_valid(cls, v):
        # Silently fall back to "none" rather than crashing on an unknown action.
        # This keeps VALID_ACTIONS in config as the single source of truth.
        if v not in VALID_ACTIONS:
            return "none"
        return v

    @field_validator("target")
    @classmethod
    def target_must_be_known_anchor(cls, v):
        if v is not None and v not in SCENE_ANCHORS:
            # Don't crash — just clear it. LLM hallucinated an unknown part.
            return None
        return v

    @field_validator("next_trigger_seconds")
    @classmethod
    def clamp_trigger(cls, v):
        return max(5, min(v, 120))


# ── Fallback responses by trigger reason ────────────────────────────────────

FALLBACKS = {
    "STUDENT_SPEAKS": TeacherResponse(
        speech="Sorry, I didn't quite catch that. Could you repeat your question?",
        action="none", urgency="normal", inferred_state="confused",
        next_trigger_seconds=10,
    ),
    "HAZARD_NEAR": TeacherResponse(
        speech="Please step back from that area. It may be hazardous.",
        action="warn_hazard", urgency="STOP", inferred_state="in_danger",
        next_trigger_seconds=5,
    ),
    "IDLE": TeacherResponse(
        speech="Take your time. Let me know if you need a hint.",
        action="none", urgency="normal", inferred_state="confused",
        next_trigger_seconds=20,
    ),
    "DEFAULT": TeacherResponse(
        speech="I'm here if you need guidance. Keep going.",
        action="none", urgency="normal", inferred_state="on_track",
        next_trigger_seconds=15,
    ),
}


# ── Parser ───────────────────────────────────────────────────────────────────

def _extract_json(raw: str) -> dict:
    """
    Try to extract JSON from LLM output even if there's surrounding text.
    Groq is usually clean but occasionally adds a sentence before the JSON.
    """
    raw = raw.strip()

    # Case 1: entire response is JSON
    try:
        return json.loads(raw)
    except json.JSONDecodeError:
        pass

    # Case 2: JSON wrapped in markdown code fences
    fence = re.search(r"```(?:json)?\s*(\{.*?\})\s*```", raw, re.DOTALL)
    if fence:
        try:
            return json.loads(fence.group(1))
        except json.JSONDecodeError:
            pass

    # Case 3: first {...} block in the string
    brace = re.search(r"\{.*\}", raw, re.DOTALL)
    if brace:
        try:
            return json.loads(brace.group(0))
        except json.JSONDecodeError:
            pass

    raise ValueError(f"No valid JSON found in LLM output: {raw[:200]!r}")


def parse_and_validate(
    raw_llm_output: str,
    trigger_reason: str = "DEFAULT",
) -> tuple["TeacherResponse", bool]:
    """
    Parse the raw LLM string into a TeacherResponse.

    Returns:
        (response, is_fallback)
        is_fallback=True means the LLM output was unusable and we used a safe default.
    """
    try:
        data = _extract_json(raw_llm_output)
        response = TeacherResponse(**data)
        return response, False
    except (ValueError, ValidationError, KeyError) as e:
        print(f"[validator] Parse failed ({type(e).__name__}: {e}). Using fallback.")
        # Return a fresh copy so callers can mutate it (e.g. set utterance_heard)
        # without corrupting the shared singleton in FALLBACKS.
        fallback = FALLBACKS.get(trigger_reason, FALLBACKS["DEFAULT"])
        return fallback.model_copy(), True
