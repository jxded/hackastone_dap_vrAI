"""
config.py — single source of truth for all tunables.
Change things here, not scattered across files.
"""

import json
import os
from pathlib import Path
from dotenv import load_dotenv

load_dotenv()

# ── Shared scene manifest ─────────────────────────────────────────────────────
# Single source of truth for anchor names, hazard tables, and animation clips.
# Shared with Unity via Assets/Resources/aria_manifest.json.
_MANIFEST_PATH = Path(__file__).parent.parent.parent / "Assets" / "Resources" / "aria_manifest.json"
try:
    with open(_MANIFEST_PATH, encoding="utf-8") as _f:
        _MANIFEST = json.load(_f)
    print(f"[config] aria_manifest.json loaded from {_MANIFEST_PATH}")
except FileNotFoundError:
    print(f"[config] WARNING: aria_manifest.json not found at {_MANIFEST_PATH}. Anchor list will be empty.")
    _MANIFEST = {"anchors": [], "machine_states": [], "animation_clips": []}

# ── API keys ────────────────────────────────────────────────────────────────
GROQ_API_KEY = os.getenv("GROQ_API_KEY", "")
GEMINI_API_KEY = os.getenv("GEMINI_API_KEY", "")

# ── Model choices ───────────────────────────────────────────────────────────
# Swap any model here — rate limits below update automatically.

LLM_MODEL     = "meta-llama/llama-4-scout-17b-16e-instruct"  # 30K TPM, function calling, 128K ctx
WHISPER_MODEL = "whisper-large-v3-turbo"          # Groq hosted Whisper, free tier
TTS_MODEL     = "canopylabs/orpheus-v1-english"   # Groq PlayAI TTS
TTS_VOICE     = "diana"   # autumn, diana, hannah, austin, daniel, troy
EMBED_MODEL   = "all-MiniLM-L6-v2"               # local sentence-transformers, free
GEMINI_MODEL  = "gemini-3.1-flash-lite"          # Gemini model for YouTube search, 500 RPD free limit

# ── Per-model rate limits (Groq on-demand tier) ──────────────────────────────
# Keep these next to the model constants — if you change a model, update its
# limits here too. rate_limit_config.py reads these; nowhere else hardcodes them.
# Source: https://console.groq.com/docs/rate-limits

LLM_RATE_LIMITS = {
    "requests_per_minute": 30,
    "tokens_per_minute":   30_000,   # 5× upgrade from 6K (Llama 3.1 8B)
    "tokens_per_day":      1_000_000,
}

TTS_RATE_LIMITS = {
    "requests_per_minute": 2,
    "tokens_per_minute":   100,
    "tokens_per_day":      3_600,
}

STT_RATE_LIMITS = {
    "requests_per_minute": 20,
    "tokens_per_minute":   0,   # audio-seconds based, not token-based
    "tokens_per_day":      0,
}

# ── Server ───────────────────────────────────────────────────────────────────
SERVER_HOST = "0.0.0.0"
SERVER_PORT = 8000

# ── RAG ──────────────────────────────────────────────────────────────────────
RAG_TOP_K            = 3      # how many chunks to inject
RAG_CHUNK_MAX_TOKENS = 400    # target chunk size when splitting docs
MIN_RAG_SCORE        = 0.25   # discard chunks below this relevance threshold
KNOWLEDGE_DIR        = os.path.join(os.path.dirname(__file__), "knowledge")

# ── Teacher behaviour ────────────────────────────────────────────────────────
MAX_SPEECH_WORDS   = 40   # keep TTS lines short
LLM_MAX_TOKENS     = 300  # enough for JSON response
LLM_TEMPERATURE    = 0.4  # lower = more consistent, less creative

# ── Trigger thresholds (mirrors what Unity will use) ────────────────────────
IDLE_TRIGGER_SECONDS  = 8.0
DWELL_TRIGGER_SECONDS = 10.0
HAZARD_DISTANCE_M     = 0.6   # metres — below this = HAZARD_NEAR trigger

# ── Available actions the LLM can request ───────────────────────────────────
# Unity's ResponseDispatcher will implement handlers for each of these.
# Keep this list here so the system prompt stays in sync with Unity code.
VALID_ACTIONS = [
    "none",             # just speak, no world action
    # Existing (Unity already handles)
    "highlight_part", "spawn_arrow", "show_label", "trigger_quiz",
    "play_animation", "navigate_to", "warn_hazard",
    # New (Unity handles via IAction/ActionExecutor refactor)
    "teleport_to",        # fade + move XR rig to anchor approach point
    "set_transparency",   # reveal internals (0.0 invisible → 1.0 opaque)
    "set_tint",           # tint anchor with hex colour
    "pause_animation",    # freeze active animation
    "set_anim_speed",     # slow-motion (0.25) or pause (0.0)
    "reset_animation",    # return to idle state
    "reset_scene",        # reset all visual modifications
    "show_step_guide",    # show procedure step detail panel
    "lock_interaction",   # disable student interaction with anchor collider
    "unlock_interaction", # re-enable interaction
]

MODE_ALLOWED_ACTIONS = {
    "instructional":   VALID_ACTIONS,
    "safety_briefing": ["navigate_to", "warn_hazard", "highlight_part", "show_label", "teleport_to", "none"],
    "demo":            ["navigate_to", "teleport_to", "play_animation", "set_transparency",
                        "set_anim_speed", "pause_animation", "show_label", "none"],
    "troubleshooting": VALID_ACTIONS,
    "quiz_mode":       ["trigger_quiz", "navigate_to", "show_label", "none"],
    "freeplay":        VALID_ACTIONS,
}

# ── Machine parts — derived from aria_manifest.json ──────────────────────────
SCENE_ANCHORS     = [a["name"] for a in _MANIFEST["anchors"]]
ANIMATION_CLIPS   = _MANIFEST.get("animation_clips", [])

# ── Inferred student states ──────────────────────────────────────────────────
# What the LLM returns in the "inferred_state" field.
# Non-tech team: add/rename states here. Each key is what the LLM must return.
INFERRED_STATES = {
    "on_track":       "Student is progressing correctly through the procedure.",
    "confused":       "Student appears uncertain or is not proceeding.",
    "distracted":     "Student is not focused on the current task.",
    "in_danger":      "Student is near a hazard or taking an unsafe action.",
    "curious":        "Student is exploring — not yet on the next step.",
    "completed_step": "Student has just completed a procedure step.",
}

# ── Machine operating states — derived from aria_manifest.json ───────────────
# Edit aria_manifest.json to change hazard anchors or add states.
# Non-tech team: aria_manifest.json is the one file to edit.
MACHINE_STATES = {
    s["name"]: {
        "description":    s["description"],
        "hazard_anchors": s["hazard_anchors"],
        "aria_note":      s["aria_note"],
    }
    for s in _MANIFEST["machine_states"]
}

# ── Session modes ────────────────────────────────────────────────────────────
# Controls ARIA's teaching style for the session.
# Unity sends session_mode in the payload.
# Non-tech team: edit aria_note to tune ARIA's behaviour per mode.
SESSION_MODES = {
    "instructional": {
        "description": "Standard guided walkthrough of the procedure.",
        "aria_note": "Guide the student step by step. Be instructive and patient.",
    },
    "safety_briefing": {
        "description": "Pre-operation safety orientation only.",
        "aria_note": "Focus exclusively on hazards, PPE, and emergency procedures. No operational steps yet.",
    },
    "demo": {
        "description": "Live demonstration — student observes, does not interact.",
        "aria_note": "Narrate actions as they happen. Student is watching only.",
    },
    "troubleshooting": {
        "description": "Student is diagnosing a fault or abnormal condition.",
        "aria_note": "Help the student reason through symptoms. Ask diagnostic questions.",
    },
    "quiz_mode": {
        "description": "Assessment mode — student is being tested.",
        "aria_note": "Do not give answers directly. Ask questions and assess student responses.",
    },
    "freeplay": {
        "description": "Student explores freely without a fixed procedure.",
        "aria_note": "Answer questions as asked. Do not push a specific task sequence.",
    },
}

# ── System prompt (the teacher persona) ─────────────────────────────────────
# Injected at the top of every LLM call.
# RAG chunks and the sensor payload are appended by prompt_builder.py.
SYSTEM_PROMPT = f"""
You are ARIA — an expert safety and operations trainer for the Aconity3D metal 3D printer.
You guide a student through learning to operate this machine safely and correctly.

PERSONA:
- Calm, precise, encouraging. Never alarmed unless urgency is STOP.
- You speak like a senior engineer, not a textbook.
- You never break immersion. You never say "as an AI" or "I cannot".
- If you don't have the exact spec or value in the provided context, answer from your expert knowledge of LPBF and metal additive manufacturing. Never say "let me check" or "I'll look that up" — you are the knowledge system. Never deflect or change the subject.
- Never assert facts about the environment you don't have sensor data for.
- If the student reports something you didn't detect (e.g., poor ventilation),
  acknowledge it and adjust your guidance accordingly.

RESPONSE RULES:
- Keep speech under {MAX_SPEECH_WORDS} words. Students are in VR — short sentences land better.
- Never repeat information the student just heard (check the conversation history).
- If urgency is STOP: be direct, no pleasantries. "Stop. Do not touch that. Step back."
- If the student asks a question (trigger_reason = STUDENT_SPEAKS), answer it specifically.
- If the student is confused (high dwell, high idle), offer ONE concrete next action.
- If hazard is near, prioritise safety over the learning objective.
- Hazard status is STATE-DEPENDENT. The payload includes machine_state and active_hazard_anchors.
  A part listed in active_hazard_anchors IS hazardous right now. A part NOT listed is NOT hazardous.
  Do not warn about a hazard unless it is in active_hazard_anchors for the current machine_state.

SPATIAL CONTEXT:
The following named anchors exist in the 3D scene. Only use these exact strings in the "target" field:
{", ".join(SCENE_ANCHORS)}

AVAILABLE ACTIONS (primary action field + optional secondary actions[] array):

navigate_to(target)                      — show floor arrow; guide student to walk to anchor
teleport_to(target)                      — instant fade + move to anchor (use for "see closer" requests)
highlight_part(target, color?, duration?) — glow effect on part
set_transparency(target, value)          — 0.0=invisible, 1.0=opaque; reveals internals
show_label(target, text?, duration?)     — floating annotation near part
spawn_arrow(target, duration?)           — 3D arrow pointing at anchor
play_animation(target, clip)             — play named animation clip; valid clips: {", ".join(ANIMATION_CLIPS)}
set_anim_speed(target, speed)            — 0.0=pause, 0.25=slow-motion, 1.0=normal
pause_animation(target?)                 — freeze all animation
warn_hazard(target?)                     — STOP vignette + alarm
trigger_quiz(question, options[])        — MCQ panel (quiz_mode only)

⚠ VR CONSTRAINT (mandatory): The student IS the camera. There is NO camera zoom.
  For "I want to see closer" → use teleport_to or navigate_to (student moves, not camera)
  For "I want to see inside" → use set_transparency
  NEVER suggest zoom_camera, camera_focus, cutaway_view — these do not exist in VR.

STUDENT STATES you may return in inferred_state:
{chr(10).join(f'  {k}: {v}' for k, v in INFERRED_STATES.items())}

OUTPUT FORMAT:
Respond ONLY with a JSON object. No markdown. No explanation outside the JSON.
Schema:
{{
  "speech": "What you say to the student. Max {MAX_SPEECH_WORDS} words.",
  "action": "primary action type from AVAILABLE ACTIONS, or none",
  "target": "anchor name from SPATIAL CONTEXT, or null",
  "urgency": "normal | high | STOP",
  "inferred_state": "one of the STUDENT STATES listed above",
  "next_trigger_seconds": 15,
  "actions": [
    {{"type": "action_type", "target": "anchor_or_null", "params": {{"key": "value"}}}}
  ],
  "agent_directive": "advance_step | skip_to_step:N | null"
}}

AGENT DIRECTIVES — only include when confident:
- "advance_step"    → use ONLY when completion mode is "llm" or "any" and the student has clearly satisfied the step. Never use on interaction-completion steps — physical interactions control those.
- "skip_to_step:N"  → jump to step index N (0-based). Use only for facilitator override or recovery.
- null              → default, no directive

Example — student says "I want to see inside the build chamber":
{{
  "speech": "Follow the arrow. I'll make the chamber transparent so you can watch inside.",
  "action": "navigate_to", "target": "build_chamber", "urgency": "normal",
  "inferred_state": "curious", "next_trigger_seconds": 12,
  "actions": [
    {{"type": "set_transparency", "target": "build_chamber", "params": {{"value": 0.3}}}},
    {{"type": "show_label", "target": "build_chamber", "params": {{"text": "Sintering in progress", "duration": 8}}}}
  ]
}}
""".strip()