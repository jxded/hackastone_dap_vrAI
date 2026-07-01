"""
prompt_builder.py
Assembles the messages[] list that gets sent to the LLM.

Structure:
  [system]              ARIA persona + output format + scene anchors + valid actions
                        + STUDENT MODEL (YAML block from SessionState)
  [assistant, user...]  conversation history (last N turns)
  [user]                RAG context (if any) + current sensor payload + respond trigger

The STUDENT MODEL block replaces the old _session_cache previous-speech hack.
It gives the LLM memory of what it has tried and how the student has responded.
"""

from pathlib import Path

from . import session_state as ss
from .config import MACHINE_STATES, SESSION_MODES, SYSTEM_PROMPT
from .rag_retriever import format_chunks_for_prompt, retrieve

_ALLOWED_ROLES = {"user", "assistant"}
_MAX_UTTERANCE_LEN = 500


def _sanitize_text(text: str, max_length: int = _MAX_UTTERANCE_LEN) -> str:
    """Strip non-printable characters and cap length to reduce prompt injection surface."""
    sanitized = "".join(c for c in text if c.isprintable() or c in ("\n", "\t"))
    return sanitized[:max_length]


# ── Payload → human-readable description ────────────────────────────────────

def _resolve_active_hazards(machine_state: str) -> list[str]:
    """Return the hazard_anchors list for the given machine_state, or [] if unknown."""
    return MACHINE_STATES.get(machine_state, {}).get("hazard_anchors", [])


def _describe_payload(payload: dict) -> str:
    """
    Convert the raw sensor JSON into a short natural-language situation summary.
    This is easier for the LLM to reason about than raw JSON numbers.
    We include the raw JSON too so it can parse precise values if needed.
    """
    gaze          = payload.get("gaze") or {}
    hazard        = payload.get("hazard") or {}
    step          = payload.get("current_step", "unknown")
    idle          = payload.get("idle_seconds", 0)
    utterance     = _sanitize_text(payload.get("utterance", "").strip())
    trigger       = payload.get("trigger_reason", "DEFAULT")
    machine_state = payload.get("machine_state", "idle")
    session_mode  = payload.get("session_mode", "instructional")

    active_hazards = _resolve_active_hazards(machine_state)
    state_info     = MACHINE_STATES.get(machine_state, {})
    mode_info      = SESSION_MODES.get(session_mode, {})

    lines = [f"TRIGGER: {trigger}"]

    # Machine state and session mode
    lines.append(
        f"MACHINE STATE: {machine_state} — {state_info.get('description', 'unknown state')}"
    )
    if state_info.get("aria_note"):
        lines.append(f"ARIA NOTE (machine): {state_info['aria_note']}")
    lines.append(
        f"SESSION MODE: {session_mode} — {mode_info.get('description', 'unknown mode')}"
    )
    if mode_info.get("aria_note"):
        lines.append(f"ARIA NOTE (mode): {mode_info['aria_note']}")

    # Active hazards for this state (critical for state-dependent hazard awareness)
    if active_hazards:
        lines.append(f"ACTIVE HAZARD ANCHORS (this state): {', '.join(active_hazards)}")
    else:
        lines.append("ACTIVE HAZARD ANCHORS (this state): none")

    # Step context
    lines.append(
        f"The student is on step {payload.get('step_index', '?')} of "
        f"{payload.get('total_steps', '?')}: \"{step}\"."
    )

    # Gaze
    if gaze.get("object"):
        hazard_note = " (this is a hazard object)" if gaze.get("is_hazard_object") else ""
        lines.append(
            f"They have been looking at \"{gaze['object']}\"{hazard_note} "
            f"for {gaze.get('dwell_seconds', 0):.1f} seconds."
        )

    # Idle
    if idle > 3:
        lines.append(f"They have been idle for {idle:.1f} seconds without acting.")

    # Hazard
    if hazard.get("near"):
        lines.append(
            f"⚠️  HAZARD: Student is {hazard.get('distance_meters', '?'):.2f}m "
            f"from \"{hazard.get('zone', 'unknown zone')}\"."
        )

    # Head movement
    variance = payload.get("head_rotation_variance", 0)
    if variance > 0.5:
        lines.append(f"Head rotation variance is high ({variance:.2f}) — student may be looking around uncertainly.")

    # Utterance (sanitized — raw payload below still contains the original for reference)
    if utterance:
        lines.append(f"The student said: \"{utterance}\"")

    return "\n".join(lines)


# ── History formatting ───────────────────────────────────────────────────────

def _format_history(history: list[dict]) -> list[dict]:
    """
    Convert history entries to LLM message format.
    Each entry should be {"role": "assistant"|"user", "content": "..."}.
    Entries with unrecognised roles are dropped to prevent injection.
    We cap at the last 6 turns to keep context window small.
    """
    MAX_HISTORY_TURNS = 6
    tail = history[-MAX_HISTORY_TURNS:] if len(history) > MAX_HISTORY_TURNS else history
    return [
        {"role": h["role"], "content": str(h["content"])}
        for h in tail
        if h.get("role") in _ALLOWED_ROLES
    ]


# ── Main builder ─────────────────────────────────────────────────────────────

def build_messages(payload: dict) -> tuple[list[dict], list[dict]]:
    """
    Build the full messages[] list for the LLM call, plus RAG source metadata.

    Args:
        payload: the sensor payload dict received from Unity / simulator.

    Returns:
        (messages, sources) where:
          messages — list of {"role": ..., "content": ...} dicts for groq_client.
          sources  — list of {"title": ..., "origin": "rag", "ref": ...} dicts
                     for population into TeacherResponse.sources by main.py.
    """
    # 1. Retrieve relevant manual context.
    # Skip RAG for reactive safety triggers — the model doesn't need document lookup
    # to issue an immediate hazard warning, and the extra tokens burn rate-limit quota.
    trigger = payload.get("trigger_reason", "DEFAULT")
    _SKIP_RAG_TRIGGERS = {"HAZARD_NEAR", "STOP"}
    if trigger in _SKIP_RAG_TRIGGERS:
        chunks, rag_block = [], ""
    else:
        query = _build_rag_query(payload)
        chunks = retrieve(query)
        rag_block = format_chunks_for_prompt(chunks)

    # Build deduplicated source citations from the retrieved chunks
    sources = _chunks_to_sources(chunks)

    # 2. Start with system prompt, then incorporate session history if available
    session_mode  = payload.get("session_mode", "instructional")
    machine_state = payload.get("machine_state", "idle")
    mode_info  = SESSION_MODES.get(session_mode, {})
    state_info = MACHINE_STATES.get(machine_state, {})

    system_content = SYSTEM_PROMPT
    if mode_info.get("aria_note"):
        system_content += f"\n\nCURRENT SESSION MODE ({session_mode}): {mode_info['aria_note']}"
    if state_info.get("aria_note"):
        system_content += f"\nCURRENT MACHINE STATE ({machine_state}): {state_info['aria_note']}"

    # Inject the student model as a YAML block — replaces the old previous-speech hack.
    session_id = payload.get("session_id", "unknown")
    state = ss.get_or_create(session_id)
    system_content += f"\n\n{state.to_yaml_block()}"

    # Behavioral directives derived from the student model
    if state.is_stuck():
        interventions = state.interventions_on_current_step()
        system_content += (
            f"\n\nINSTRUCTOR DIRECTIVE: The student has been stuck on this step "
            f"for {interventions} interventions. Escalate your approach. "
            f"Try a different explanation strategy, offer to demonstrate, "
            f"or ask a diagnostic question to find the root cause of confusion."
        )
    dominant = state.dominant_recent_state()
    if dominant == "distracted":
        system_content += (
            "\n\nINSTRUCTOR DIRECTIVE: Student has been consistently distracted. "
            "Re-engage with a direct question or a brief, concrete action prompt."
        )

    messages: list[dict] = [{"role": "system", "content": system_content}]

    history = payload.get("history", [])
    messages.extend(_format_history(history))

    # 3. Final user turn: RAG context + current sensor state + respond instruction
    situation = _describe_payload(payload)
    final_content = f"{rag_block}\n\n{situation}" if rag_block else situation
    final_content += "\n\nRespond to the current situation now. Return only the JSON object."
    messages.append({"role": "user", "content": final_content})

    return messages, sources


def _chunks_to_sources(chunks: list[dict]) -> list[dict]:
    """
    Convert RAG chunk metadata into the TeacherResponse sources format.
    Deduplicates by filename so the same doc doesn't appear twice.
    Title is derived from the filename: "argon_safety.txt" → "Argon Safety".
    """
    seen: set[str] = set()
    sources: list[dict] = []
    for chunk in chunks:
        ref = chunk.get("source", "")
        if not ref or ref in seen:
            continue
        seen.add(ref)
        title = Path(ref).stem.replace("_", " ").title()
        sources.append({"title": title, "origin": "rag", "ref": ref})
    return sources


def _build_rag_query(payload: dict) -> str:
    """
    Construct the query string for RAG retrieval.
    Combines the student's utterance, current step, gaze object, and machine state.
    """
    parts = []
    utterance = _sanitize_text(payload.get("utterance", "").strip())
    if utterance:
        parts.append(utterance)
    step = payload.get("current_step", "")
    if step:
        parts.append(f"procedure: {step}")
    gaze_obj = (payload.get("gaze") or {}).get("object", "")
    if gaze_obj:
        parts.append(f"component: {gaze_obj}")
    hazard_zone = (payload.get("hazard") or {}).get("zone", "")
    if hazard_zone:
        parts.append(f"hazard: {hazard_zone}")
    machine_state = payload.get("machine_state", "")
    if machine_state and machine_state != "idle":
        parts.append(f"machine state: {machine_state}")
    return " ".join(parts) if parts else "general operation guidance"


def update_session_context(
    session_id: str,
    payload: dict,
    response_speech: str,
    response_action: str,
    response_urgency: str,
    response_inferred_state: str,
    agent_directive: str | None = None,
) -> None:
    """
    Update the SessionState after each LLM response.
    Called by main.py after parse_and_validate succeeds.

    agent_directive is forwarded so the session can mark a step resolved
    when the LLM signals advance_step.
    """
    state = ss.get_or_create(session_id)
    state.record_turn(
        payload=payload,
        response_speech=response_speech,
        response_action=response_action,
        response_urgency=response_urgency,
        response_inferred_state=response_inferred_state,
    )
    if agent_directive == "advance_step":
        state.mark_step_resolved(state.current_step_index)

