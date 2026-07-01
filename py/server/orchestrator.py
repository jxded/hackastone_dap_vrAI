"""
orchestrator.py — ARIA's agentic decision engine.

Replaces the linear pipeline in main.py's /ask endpoint with an autonomous,
tool-routing, self-critiquing agent loop.

Architecture:
    1. Parse payload + load session context
    2. SAFETY CHECK → if HAZARD_NEAR → fast-path STOP response
    3. Classify intent (rule-based from utterance + trigger + keywords)
    4. Retrieve from RAG → evaluate score → route to tools
    5. Spin up subagent tools in parallel (YouTube, Academic Search) as needed
    6. Assemble context from tool results
    7. Generate response via LLM (Agnes 2.0 Flash / Groq)
    8. Critique: validate against pedagogical + safety + VR constraints
    9. Return TeacherResponse JSON (unchanged Unity contract)
"""

import asyncio
import json
import time
from enum import Enum
from typing import Optional

from server.config import (
    VALID_ACTIONS, MODE_ALLOWED_ACTIONS, SCENE_ANCHORS,
    MAX_SPEECH_WORDS, MIN_RAG_SCORE, MACHINE_STATES,
    INFERRED_STATES, SESSION_MODES,
)
from server.rag_retriever import retrieve, format_chunks_for_prompt
from server.response_validator import FALLBACKS, parse_and_validate
from server.groq_client import call_llm
from server.agnes_client import call_llm_agnes, call_llm_agnes_stream
import server.session_state as ss

# ── Fast-mode toggle (skip Agnes, use Groq directly for low-latency responses) ─
_fast_mode: bool = False

def get_fast_mode() -> bool:
    return _fast_mode

def set_fast_mode(enabled: bool) -> None:
    global _fast_mode
    _fast_mode = enabled
    print(f"[orchestrator] Fast mode {'ENABLED (Groq)' if enabled else 'DISABLED (Agnes)'}")


# Lazy imports for tools (avoid circular / startup cost)
_youtube_searcher = None
_academic_search = None


def _get_youtube_searcher():
    global _youtube_searcher
    if _youtube_searcher is None:
        from server.youtube_searcher import search_and_analyze_youtube
        _youtube_searcher = search_and_analyze_youtube
    return _youtube_searcher


def _get_academic_search():
    global _academic_search
    if _academic_search is None:
        from server.tools.academic_search import search_papers, format_papers_for_prompt, papers_to_sources
        _academic_search = {
            "search": search_papers,
            "format": format_papers_for_prompt,
            "to_sources": papers_to_sources,
        }
    return _academic_search


# ── Intent Classification ────────────────────────────────────────────────────

class QueryIntent(Enum):
    PROCEDURAL = "procedural"       # "how do I load powder?"
    CONCEPTUAL = "conceptual"       # "why does argon prevent oxidation?"
    FACTUAL = "factual"             # "what pressure should argon be at?"
    SAFETY = "safety"               # "is this dangerous?"
    VISUAL = "visual"               # "show me how this works"
    ACKNOWLEDGMENT = "ack"          # "ok", "got it", "yeah"
    EXPLORATION = "exploration"     # "what is this?", long dwell gaze


class ModalityDecision(Enum):
    TEXT_RAG = "text_rag"           # Answer from knowledge base
    TEXT_WEB = "text_web"           # Answer from web search + papers
    VIDEO = "video"                 # Answer with YouTube segment
    DIRECT_LLM = "direct_llm"      # Answer from model weights (no retrieval)
    HYBRID = "hybrid"              # Text answer + supplementary video


# ── Domain Keyword Clusters ──────────────────────────────────────────────────

DOMAIN_KEYWORDS = {
    "powder": ["powder bed", "metal powder", "powder hopper", "powder spreading",
               "powder recycling", "sieving", "powder contamination", "powder morphology",
               "particle size", "particle size distribution", "flowability", "packing density"],
    "laser": ["laser power", "scan speed", "spot size", "energy density",
              "melt pool", "scan strategy", "hatch spacing", "keyhole porosity"],
    "gas": ["inert gas", "shielding gas", "argon", "nitrogen", "gas flow",
            "oxygen level", "fume extraction"],
    "safety": ["respirator", "safety gloves", "explosion risk", "reactive powder",
               "fire hazard", "grounding", "oxidation", "lid", "laser hazard"],
    "machine": ["build plate", "build chamber", "recoater", "powder hopper",
                "filter", "spatter", "soot", "build volume", "z-axis"],
    "process": ["contour scan", "hatch scan", "island scanning", "stripe scanning",
                "layer thickness", "slicing", "STL file", "CAD model", "build job"],
    "structure": ["support structures", "overhang", "part orientation", "build direction"],
    "defects": ["porosity", "lack of fusion", "keyhole porosity", "balling",
                "delamination", "warping", "cracking", "residual stress"],
    "post_processing": ["heat treatment", "stress relief", "HIP", "hot isostatic pressing",
                        "wire EDM", "sand blasting", "machining", "polishing"],
    "materials": ["titanium", "stainless steel", "cobalt-chrome", "inconel",
                  "aluminum alloy", "maraging steel", "tool steel"],
}


def classify_intent(utterance: str, trigger: str) -> QueryIntent:
    """Rule-based intent classification — no LLM needed."""
    u = utterance.lower().strip()

    # Non-speech triggers
    if trigger == "HAZARD_NEAR":
        return QueryIntent.SAFETY
    if trigger in ("IDLE", "DWELL_ON_PART"):
        return QueryIntent.EXPLORATION
    if not u:
        return QueryIntent.EXPLORATION

    # Visual intent signals
    visual_cues = ["show me", "demonstrate", "see how", "watch", "visual",
                   "animation", "video", "what does it look like", "look like"]
    if any(cue in u for cue in visual_cues):
        return QueryIntent.VISUAL

    # Acknowledgments (skip retrieval entirely)
    ack_patterns = {"ok", "got it", "yeah", "sure", "let's go", "next", "done",
                    "okay", "yes", "yep", "alright", "right", "continue", "go on"}
    if u in ack_patterns or (len(u.split()) <= 2 and u not in ("what", "why", "how")):
        return QueryIntent.ACKNOWLEDGMENT

    # Safety (always answer directly, never defer to video)
    safety_cues = ["danger", "safe", "hazard", "emergency", "hurt", "risk",
                   "toxic", "burn", "explosion", "fire", "laser hazard", "laser safety",
                   "laser exposure", "is it safe", "is this dangerous"]
    if any(cue in u for cue in safety_cues):
        return QueryIntent.SAFETY

    # Procedural vs Conceptual
    procedural_starters = ("how do", "how to", "steps to", "procedure",
                           "walk me through", "guide me", "what are the steps")
    if any(u.startswith(s) for s in procedural_starters):
        return QueryIntent.PROCEDURAL

    conceptual_starters = ("why", "what causes", "explain why", "what is the reason",
                           "how does", "what happens when", "what is the effect")
    if any(u.startswith(s) for s in conceptual_starters):
        return QueryIntent.CONCEPTUAL

    return QueryIntent.FACTUAL


def enrich_query(utterance: str) -> str:
    """Add domain-specific keywords to improve external search quality."""
    matched_keywords = []
    u_lower = utterance.lower()
    for cluster, keywords in DOMAIN_KEYWORDS.items():
        for kw in keywords:
            if kw.lower() in u_lower or any(
                word in u_lower for word in kw.lower().split() if len(word) > 3
            ):
                matched_keywords.append(kw)
    # Deduplicate while preserving order
    seen = set()
    unique = []
    for kw in matched_keywords:
        if kw.lower() not in seen:
            seen.add(kw.lower())
            unique.append(kw)
    enrichment = " ".join(unique[:3])
    return f"{utterance} {enrichment} LPBF additive manufacturing".strip()


def _is_visual_topic(utterance: str, intent: QueryIntent) -> bool:
    """Heuristic: is this the kind of topic better explained visually?"""
    if intent == QueryIntent.VISUAL:
        return True
    visual_topic_cues = ["process", "mechanism", "how it works", "printing",
                         "spreading", "recoating", "melting", "scanning",
                         "animation", "procedure"]
    u_lower = utterance.lower()
    return any(cue in u_lower for cue in visual_topic_cues)


# ── Tool Routing ─────────────────────────────────────────────────────────────

async def route_question(
    utterance: str,
    intent: QueryIntent,
    rag_chunks: list[dict],
    step_context: str,
    session: ss.SessionState,
) -> tuple[ModalityDecision, dict, Optional[str]]:
    """
    Core decision tree — decides text vs video vs web vs hybrid.
    Returns (modality, context_data, detected_topic).
    """
    max_score = max((c["score"] for c in rag_chunks), default=0.0)
    
    # Extract the main topic concept for depth tracking
    detected_topic = None
    u_lower = utterance.lower()
    for cluster, keywords in DOMAIN_KEYWORDS.items():
        if any(kw.lower() in u_lower for kw in keywords):
            detected_topic = cluster
            break
            
    is_repeat_topic = detected_topic and detected_topic in session.answered_topics

    # Safety: always RAG or direct LLM, never external
    if intent == QueryIntent.SAFETY:
        if rag_chunks:
            return ModalityDecision.TEXT_RAG, {"rag_chunks": rag_chunks}, detected_topic
        return ModalityDecision.DIRECT_LLM, {}, detected_topic

    # Acknowledgment: no retrieval needed
    if intent == QueryIntent.ACKNOWLEDGMENT:
        return ModalityDecision.DIRECT_LLM, {}, detected_topic

    # Exploration (IDLE/DWELL): use RAG if available, else direct LLM
    if intent == QueryIntent.EXPLORATION:
        if rag_chunks:
            return ModalityDecision.TEXT_RAG, {"rag_chunks": rag_chunks}, detected_topic
        return ModalityDecision.DIRECT_LLM, {}, detected_topic

    # ── Depth Escalation ─────────────────────────────────────────────────────
    # If the student is asking about a concept we've already covered, 
    # force escalation to external tools for deeper context.
    escalate = is_repeat_topic and intent in (QueryIntent.CONCEPTUAL, QueryIntent.FACTUAL, QueryIntent.PROCEDURAL)

    # High-quality RAG match — answer from knowledge base (unless escalating)
    if max_score >= 0.55 and not escalate:
        return ModalityDecision.TEXT_RAG, {"rag_chunks": rag_chunks}, detected_topic

    # Visual intent, procedural (weak RAG), or escalating a procedural/visual topic
    if intent in (QueryIntent.VISUAL, QueryIntent.PROCEDURAL) or (escalate and _is_visual_topic(utterance, intent)):
        enriched = enrich_query(utterance)
        try:
            youtube_fn = _get_youtube_searcher()
            video = await youtube_fn(enriched, mode="transcript")
            if video and video.get("video_url"):
                if max_score >= 0.25 and not escalate:
                    return ModalityDecision.HYBRID, {"rag_chunks": rag_chunks, "video": video}, detected_topic
                return ModalityDecision.VIDEO, {"video": video}, detected_topic
        except Exception as e:
            print(f"[orchestrator] YouTube search failed: {e}")

    # Conceptual or factual (weak RAG), or escalating a conceptual/factual topic
    # Only call Semantic Scholar if the query contains actual LPBF domain terms —
    # procedure questions like "what is step 1" should never hit the academic API.
    if (max_score < 0.25 or escalate) and intent in (QueryIntent.CONCEPTUAL, QueryIntent.FACTUAL):
        enriched = enrich_query(utterance)
        has_domain_terms = " ".join(enriched.split()) != f"{utterance} LPBF additive manufacturing"
        if has_domain_terms:
            try:
                academic = _get_academic_search()
                result = await academic["search"](enriched, limit=3)
                if result.get("papers"):
                    return ModalityDecision.TEXT_WEB, {"academic": result}, detected_topic
            except Exception as e:
                print(f"[orchestrator] Academic search failed: {e}")

    # Weak RAG match (0.25-0.55) or fallback — use what we have
    if rag_chunks:
        return ModalityDecision.TEXT_RAG, {"rag_chunks": rag_chunks}, detected_topic

    return ModalityDecision.DIRECT_LLM, {}, detected_topic


# ── Pedagogical Critic (Rule-Based Gate) ─────────────────────────────────────

class CritiqueResult:
    def __init__(self, passed: bool, issues: list[str]):
        self.passed = passed
        self.issues = issues


def critique_response(
    response: dict,
    payload: dict,
    intent: QueryIntent,
    session_mode: str,
) -> CritiqueResult:
    """
    Rule-based pedagogical critic. Validates the draft response against
    safety, VR, and pedagogical constraints before it reaches the student.
    """
    issues = []

    # 1. Speech length check
    speech = response.get("speech", "")
    word_count = len(speech.split())
    if word_count > MAX_SPEECH_WORDS + 10:  # allow small buffer
        issues.append(f"Speech too long ({word_count} words, max {MAX_SPEECH_WORDS})")

    # 2. Primary action validity
    action = response.get("action", "none")
    allowed = MODE_ALLOWED_ACTIONS.get(session_mode, VALID_ACTIONS)
    if action not in allowed:
        issues.append(f"Action '{action}' not allowed in mode '{session_mode}'")

    # 3. Target validity
    target = response.get("target")
    if target and target not in SCENE_ANCHORS and target != "null":
        issues.append(f"Target '{target}' is not a valid scene anchor")

    # 4. Safety invariant: HAZARD_NEAR must have urgency STOP or high
    trigger = payload.get("trigger_reason", "")
    if trigger == "HAZARD_NEAR":
        urgency = response.get("urgency", "normal")
        if urgency not in ("STOP", "high"):
            issues.append(f"HAZARD_NEAR trigger but urgency is '{urgency}' (must be STOP or high)")

    # 5. VR constraint: no camera zoom
    forbidden_actions = {"zoom_camera", "camera_focus", "cutaway_view"}
    if action in forbidden_actions:
        issues.append(f"VR constraint violated: '{action}' does not exist in VR")
    for secondary in response.get("actions", []):
        if secondary.get("type") in forbidden_actions:
            issues.append(f"Secondary action VR constraint violated: '{secondary['type']}'")

    # 6. Secondary action target validity
    for secondary in response.get("actions", []):
        sec_target = secondary.get("target")
        if sec_target and sec_target not in SCENE_ANCHORS and sec_target != "null":
            issues.append(f"Secondary action target '{sec_target}' is not a valid anchor")

    # 7. Intent-action mismatch: navigational primary action on a factual/conceptual question
    # is almost always wrong — it means the LLM deflected instead of answering.
    trigger = payload.get("trigger_reason", "")
    utterance = payload.get("utterance", "").strip()
    if (intent in (QueryIntent.FACTUAL, QueryIntent.CONCEPTUAL)
            and trigger == "STUDENT_SPEAKS"
            and utterance
            and action in ("navigate_to", "teleport_to")):
        issues.append(
            f"Primary action '{action}' is navigational but the student asked a factual/conceptual "
            f"question. Answer the question — use 'none', 'highlight_part', or 'show_label'."
        )

    # 8. Deflection language: LLM should never redirect away from a direct student question
    if trigger == "STUDENT_SPEAKS" and utterance:
        deflection_markers = [
            "let me check the manual", "let's begin with the safety",
            "let's start with the safety", "safety briefing", "begin with the safety",
        ]
        speech_lower = speech.lower()
        if any(marker in speech_lower for marker in deflection_markers):
            issues.append(
                "Response deflects or changes subject instead of answering the student's question. "
                "Provide a direct answer."
            )

    return CritiqueResult(passed=len(issues) == 0, issues=issues)


# ── Context Assembly ─────────────────────────────────────────────────────────

def _build_modality_context(
    modality: ModalityDecision,
    context_data: dict,
) -> str:
    """Build additional context string based on routing modality."""
    parts = []

    if modality in (ModalityDecision.TEXT_RAG, ModalityDecision.HYBRID):
        chunks = context_data.get("rag_chunks", [])
        if chunks:
            parts.append(format_chunks_for_prompt(chunks))

    if modality in (ModalityDecision.VIDEO, ModalityDecision.HYBRID):
        video = context_data.get("video")
        if video:
            parts.append(
                f"--- YOUTUBE VIDEO FOUND ---\n"
                f"Title: {video.get('title', 'Unknown')}\n"
                f"URL: {video.get('video_url', '')}\n"
                f"Segment: {video.get('start_timestamp', 0)}s – {video.get('end_timestamp', 0)}s\n"
                f"Summary: {video.get('summary', '')}\n"
                f"INSTRUCTION: Your speech will be spoken by TTS FIRST, then the video plays. "
                f"Write ONE sentence of 10–15 words max that introduces the video — e.g. "
                f"'Here is a short clip showing exactly how the recoater spreads the powder.' "
                f"Do NOT summarise the video content — the student is about to watch it. "
                f"Do NOT exceed 15 words.\n"
                f"--- END VIDEO ---"
            )

    if modality == ModalityDecision.TEXT_WEB:
        academic = context_data.get("academic")
        if academic:
            academic_mod = _get_academic_search()
            parts.append(academic_mod["format"](academic))

    return "\n\n".join(parts)


def _build_video_actions(video: dict) -> list[dict]:
    """Convert a YouTube search result into Unity secondary actions."""
    if not video:
        return []
    return [{
        "type": "play_youtube_segment",
        "target": "null",
        "params": {
            "url": video.get("video_url", ""),
            "start_sec": video.get("start_timestamp", 0),
            "end_sec": video.get("end_timestamp", 0),
            "title": video.get("title", ""),
        }
    }]


def _build_sources(modality: ModalityDecision, context_data: dict) -> list[dict]:
    """Build source attribution list for the TeacherResponse."""
    sources = []

    if modality in (ModalityDecision.TEXT_RAG, ModalityDecision.HYBRID):
        for chunk in context_data.get("rag_chunks", [])[:2]:
            sources.append({
                "title": chunk.get("source", "Machine Manual"),
                "origin": "kb",
                "reference": "",
            })

    if modality in (ModalityDecision.VIDEO, ModalityDecision.HYBRID):
        video = context_data.get("video")
        if video:
            sources.append({
                "title": video.get("title", "YouTube Video"),
                "origin": "youtube",
                "reference": video.get("video_url", ""),
            })

    if modality == ModalityDecision.TEXT_WEB:
        academic = context_data.get("academic")
        if academic:
            academic_mod = _get_academic_search()
            sources.extend(academic_mod["to_sources"](academic))

    return sources


# ── Main Pipeline ────────────────────────────────────────────────────────────

MAX_CRITIQUE_ITERATIONS = 2


async def run_pipeline(payload: dict) -> dict:
    """
    The agentic orchestrator. Replaces the linear pipeline in main.py.

    Flow:
        1. Session state + safety fast-path
        2. Intent classification (rule-based, no LLM)
        3. RAG retrieval (local, no LLM)
        4. Modality routing (tool selection based on scores + intent)
        5. Context assembly + LLM generation
        6. Critique loop (max 2 iterations)
        7. Return TeacherResponse dict
    """
    session_id = payload.get("session_id", "unknown")
    trigger = payload.get("trigger_reason", "DEFAULT")
    utterance = payload.get("utterance", "").strip()
    session_mode = payload.get("session_mode", "instructional")
    step_context = payload.get("current_step", "")

    # 1. Session state
    session = ss.get_or_create(session_id)

    # 2. SAFETY FAST-PATH — HAZARD_NEAR → immediate STOP, no LLM call
    if trigger == "HAZARD_NEAR":
        hazard_target = None
        machine_state = payload.get("machine_state", "idle")
        if machine_state in MACHINE_STATES:
            hazard_anchors = MACHINE_STATES[machine_state].get("hazard_anchors", [])
            if hazard_anchors:
                hazard_target = hazard_anchors[0]

        response = FALLBACKS["HAZARD_NEAR"].model_dump()
        if hazard_target:
            response["target"] = hazard_target
        response["actions"] = [{
            "type": "warn_hazard",
            "target": hazard_target,
            "params": {},
        }]

        # Record in session
        session.record_turn(
            payload=payload,
            response_speech=response["speech"],
            response_action=response["action"],
            response_urgency=response["urgency"],
            response_inferred_state=response["inferred_state"],
        )
        print(f"[orchestrator] HAZARD fast-path -> STOP")
        return response

    # 3. Intent classification (rule-based, zero LLM tokens)
    intent = classify_intent(utterance, trigger)
    print(f"[orchestrator] Intent: {intent.value} | Trigger: {trigger}")

    # 4. RAG retrieval (local embedding, zero API calls)
    rag_chunks = retrieve(utterance if utterance else step_context)
    max_score = max((c["score"] for c in rag_chunks), default=0.0)
    print(f"[orchestrator] RAG: {len(rag_chunks)} chunks, max_score={max_score:.3f}")

    # 5. Modality routing (may call YouTube/Academic tools)
    modality, context_data, detected_topic = await route_question(
        utterance, intent, rag_chunks, step_context, session
    )
    print(f"[orchestrator] Modality: {modality.value}")

    # 6. Build context and generate response with critique loop
    extra_context = _build_modality_context(modality, context_data)
    session_yaml = session.to_yaml_block()

    # Build the prompt
    from server.prompt_builder import build_messages
    messages, _sources = build_messages(payload)

    # Inject modality-specific context into the last system message
    if extra_context:
        for msg in messages:
            if msg["role"] == "system":
                msg["content"] += f"\n\n{extra_context}"
                break

    # When no retrieval context exists, explicitly tell the LLM to use its parametric knowledge.
    # Without this, models fill the vacuum with scripted/deflecting behavior.
    if modality == ModalityDecision.DIRECT_LLM and intent in (
        QueryIntent.FACTUAL, QueryIntent.CONCEPTUAL, QueryIntent.PROCEDURAL
    ):
        for msg in messages:
            if msg["role"] == "system":
                msg["content"] += (
                    "\n\nNO RETRIEVAL CONTEXT: The knowledge base returned no matching chunks "
                    "and external search was unavailable. Answer the student's question directly "
                    "from your expert knowledge of LPBF / metal additive manufacturing. "
                    "Do NOT navigate them somewhere else. Do NOT start a safety briefing. "
                    "Do NOT say you will check something. Just answer the question."
                )
                break

    # Generate-and-critique loop
    critique_notes = None
    result = None
    thinking_text: str | None = None

    for attempt in range(MAX_CRITIQUE_ITERATIONS):
        # Inject critique feedback if this is a retry
        if critique_notes:
            critique_injection = (
                f"\n\nCRITIQUE FEEDBACK — fix these issues before responding:\n"
                + "\n".join(f"- {issue}" for issue in critique_notes)
            )
            for msg in messages:
                if msg["role"] == "system":
                    if "CRITIQUE FEEDBACK" not in msg["content"]:
                        msg["content"] += critique_injection
                    break

        # Call LLM — decide whether Agnes adds value for this modality.
        # VIDEO: speech is trivial ("here's a video"). Skip Agnes, use Groq.
        # ACKNOWLEDGMENT/EXPLORATION: lightweight intents, no thinking needed.
        # Complex intents (CONCEPTUAL/FACTUAL with web/academic): full Agnes budget.
        _skip_agnes_for_modality = modality in (ModalityDecision.VIDEO,)
        _low_budget_intents = {QueryIntent.ACKNOWLEDGMENT, QueryIntent.EXPLORATION, QueryIntent.VISUAL}
        thinking_budget: int | None = None  # None → use server default from settings.py
        if intent in _low_budget_intents:
            thinking_budget = 32  # minimal thinking for simple responses

        thinking_text = None
        try:
            if _fast_mode or _skip_agnes_for_modality:
                raw_output = await call_llm(messages)
                mode_label = "fast mode" if _fast_mode else f"Groq ({modality.value} modality)"
                print(f"[orchestrator] Groq responded ({mode_label})")
            else:
                raw_output, thinking_text = await call_llm_agnes(messages, thinking_budget=thinking_budget)
                if not raw_output:
                    # Agnes exhausted token budget on thinking — fall back to Groq
                    print(f"[orchestrator] Agnes returned empty output (token budget exceeded), falling back to Groq")
                    thinking_text = None
                    raw_output = await call_llm(messages)
                else:
                    print(f"[orchestrator] Agnes responded (thinking={'yes' if thinking_text else 'no'})")
        except Exception as agnes_err:
            print(f"[orchestrator] LLM call failed, falling back to Groq: {agnes_err}")
            try:
                raw_output = await call_llm(messages)
            except Exception as e:
                print(f"[orchestrator] LLM call failed: {e}")
                fallback = FALLBACKS.get(trigger, FALLBACKS["DEFAULT"])
                result = fallback.model_dump()
                break

        try:
            response, is_fallback = parse_and_validate(raw_output, trigger)
            result = response.model_dump()

            if is_fallback:
                print(f"[orchestrator] LLM returned unparseable output, using fallback")
                break

            # Critique the response
            critique = critique_response(result, payload, intent, session_mode)
            if critique.passed:
                print(f"[orchestrator] Critique PASSED on attempt {attempt + 1}")
                break
            else:
                critique_notes = critique.issues
                print(f"[orchestrator] Critique FAILED (attempt {attempt + 1}): {critique.issues}")

        except Exception as e:
            print(f"[orchestrator] Parse/critique error: {e}")
            fallback = FALLBACKS.get(trigger, FALLBACKS["DEFAULT"])
            result = fallback.model_dump()
            break

    if result is None:
        result = FALLBACKS.get(trigger, FALLBACKS["DEFAULT"]).model_dump()

    # Attach Agnes thinking block if present (Unity ARIAToast displays it)
    if thinking_text:
        result["_thinking"] = thinking_text

    # 7. Inject video actions if modality includes video
    if modality in (ModalityDecision.VIDEO, ModalityDecision.HYBRID):
        video = context_data.get("video")
        video_actions = _build_video_actions(video)
        result.setdefault("actions", []).extend(video_actions)

    # 8. Attach sources
    result["sources"] = _build_sources(modality, context_data)

    # 9. Record in session state (non-blocking intent)
    session.record_turn(
        payload=payload,
        response_speech=result.get("speech", ""),
        response_action=result.get("action", "none"),
        response_urgency=result.get("urgency", "normal"),
        response_inferred_state=result.get("inferred_state", "on_track"),
    )
    if detected_topic:
        session.answered_topics.add(detected_topic)

    # 10. Tag the response with routing metadata (for debugging/analytics)
    result["_routing"] = {
        "intent": intent.value,
        "modality": modality.value,
        "rag_max_score": round(max_score, 3),
        "tools_used": _tools_used(modality, context_data),
    }

    return result


async def run_pipeline_stream(payload: dict, event_sink) -> None:
    """
    Streaming variant of run_pipeline(). Instead of returning a dict, it calls
    event_sink(type, text) for each event:
      ("status",   text)   — brief status update during setup
      ("thinking", chunk)  — Agnes reasoning token chunk
      ("response", json)   — final TeacherResponse JSON string

    event_sink is an async callable. The caller (SSE endpoint) drains these
    into the HTTP response as Server-Sent Events.
    """
    import json as _json

    trigger = payload.get("trigger_reason", "DEFAULT")
    utterance = payload.get("utterance", "").strip()
    session_mode = payload.get("session_mode", "instructional")
    step_context = payload.get("current_step", "")
    session_id = payload.get("session_id", "unknown")

    session = ss.get_or_create(session_id)

    # Safety fast-path — no LLM needed, respond immediately
    if trigger == "HAZARD_NEAR":
        machine_state = payload.get("machine_state", "idle")
        hazard_target = None
        if machine_state in MACHINE_STATES:
            anchors = MACHINE_STATES[machine_state].get("hazard_anchors", [])
            if anchors:
                hazard_target = anchors[0]
        response = FALLBACKS["HAZARD_NEAR"].model_dump()
        if hazard_target:
            response["target"] = hazard_target
        response["actions"] = [{"type": "warn_hazard", "target": hazard_target, "params": {}}]
        session.record_turn(
            payload=payload,
            response_speech=response["speech"],
            response_action=response["action"],
            response_urgency=response["urgency"],
            response_inferred_state=response["inferred_state"],
        )
        await event_sink("response", _json.dumps(response))
        return

    # ── Setup: intent → RAG → routing → messages ─────────────────────────────
    intent = classify_intent(utterance, trigger)
    await event_sink("status", f"Intent: {intent.value}")
    print(f"[stream] Intent: {intent.value} | Trigger: {trigger}")

    rag_chunks = retrieve(utterance if utterance else step_context)
    max_score = max((c["score"] for c in rag_chunks), default=0.0)
    print(f"[stream] RAG: {len(rag_chunks)} chunks, max_score={max_score:.3f}")

    modality, context_data, detected_topic = await route_question(
        utterance, intent, rag_chunks, step_context, session
    )
    await event_sink("status", f"{modality.value} | {len(rag_chunks)} chunks")
    print(f"[stream] Modality: {modality.value}")

    extra_context = _build_modality_context(modality, context_data)
    from server.prompt_builder import build_messages
    messages, _ = build_messages(payload)

    if extra_context:
        for msg in messages:
            if msg["role"] == "system":
                msg["content"] += f"\n\n{extra_context}"
                break

    if modality == ModalityDecision.DIRECT_LLM and intent in (
        QueryIntent.FACTUAL, QueryIntent.CONCEPTUAL, QueryIntent.PROCEDURAL
    ):
        for msg in messages:
            if msg["role"] == "system":
                msg["content"] += (
                    "\n\nNO RETRIEVAL CONTEXT: The knowledge base returned no matching chunks "
                    "and external search was unavailable. Answer the student's question directly "
                    "from your expert knowledge of LPBF / metal additive manufacturing. "
                    "Do NOT navigate them somewhere else. Do NOT start a safety briefing. "
                    "Do NOT say you will check something. Just answer the question."
                )
                break

    # ── LLM call ─────────────────────────────────────────────────────────────
    _skip_agnes_for_modality = modality in (ModalityDecision.VIDEO,)
    _low_budget_intents = {QueryIntent.ACKNOWLEDGMENT, QueryIntent.EXPLORATION, QueryIntent.VISUAL}
    thinking_budget: int | None = None
    if intent in _low_budget_intents:
        thinking_budget = 32

    thinking_text = ""
    raw_output = ""

    try:
        if _fast_mode or _skip_agnes_for_modality:
            mode_label = "fast mode" if _fast_mode else f"Groq ({modality.value})"
            await event_sink("status", f"Groq responding ({mode_label})...")
            raw_output = await call_llm(messages)
        else:
            await event_sink("status", "Agnes thinking...")
            async for evt_type, text in call_llm_agnes_stream(messages, thinking_budget=thinking_budget):
                if evt_type == "thinking":
                    thinking_text += text
                    await event_sink("thinking", text)
                elif evt_type == "response":
                    raw_output = text
    except Exception as e:
        print(f"[stream] LLM error ({e}), falling back to Groq")
        await event_sink("status", "Falling back to Groq...")
        try:
            raw_output = await call_llm(messages)
        except Exception as e2:
            print(f"[stream] Groq also failed: {e2}")

    if not raw_output:
        print("[stream] Empty output, using Groq fallback")
        raw_output = await call_llm(messages)

    # ── Parse + finalize ──────────────────────────────────────────────────────
    response, _ = parse_and_validate(raw_output, trigger)
    result = response.model_dump()

    if thinking_text:
        result["_thinking"] = thinking_text

    if modality in (ModalityDecision.VIDEO, ModalityDecision.HYBRID):
        video = context_data.get("video")
        result.setdefault("actions", []).extend(_build_video_actions(video))

    result["sources"] = _build_sources(modality, context_data)

    session.record_turn(
        payload=payload,
        response_speech=result.get("speech", ""),
        response_action=result.get("action", "none"),
        response_urgency=result.get("urgency", "normal"),
        response_inferred_state=result.get("inferred_state", "on_track"),
    )
    if detected_topic:
        session.answered_topics.add(detected_topic)

    result["_routing"] = {
        "intent": intent.value,
        "modality": modality.value,
        "rag_max_score": round(max_score, 3),
        "tools_used": _tools_used(modality, context_data),
    }

    # params dict → JSON string for Unity JsonUtility
    for act in result.get("actions", []):
        if "params" in act:
            act["params_json"] = _json.dumps(act.pop("params", {}))

    await event_sink("response", _json.dumps(result))


def _tools_used(modality: ModalityDecision, context_data: dict) -> list[str]:
    """List which tools were actually invoked for analytics."""
    tools = []
    if modality in (ModalityDecision.TEXT_RAG, ModalityDecision.HYBRID):
        tools.append("rag_search")
    if modality in (ModalityDecision.VIDEO, ModalityDecision.HYBRID):
        tools.append("youtube_search")
    if modality == ModalityDecision.TEXT_WEB:
        tools.append("academic_search")
    if modality == ModalityDecision.DIRECT_LLM:
        tools.append("direct_llm")
    return tools
