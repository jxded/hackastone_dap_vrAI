"""
session_state.py
Durable per-session student model. Replaces the _session_cache dict in prompt_builder.py.

Tracks what the student has done, what ARIA has tried, and whether interventions worked.
Serializes to a compact YAML block injected into every LLM call so the model has
a real basis for instructional decisions rather than reacting to isolated snapshots.

Context retention is step-scoped: when the student advances to a new step, the
previous step's full intervention log is compressed to a one-line summary and
archived. The YAML block therefore stays roughly constant in token cost regardless
of session length.

Designed to be the agent's working memory when the backend transitions to an
agentic architecture — same data, richer consumer.
"""

import time
from dataclasses import dataclass, field
from typing import Optional

_MAX_INTERVENTION_LOG = 20  # max entries kept in the active step log
_MAX_STATE_SEQUENCE = 10  # inferred state trend window
_MAX_ARCHIVE_ENTRIES = 10  # max compressed step summaries retained in YAML
_SESSION_TTL_SECONDS = 3600


@dataclass
class InterventionRecord:
    trigger: str
    action: str
    speech_summary: str
    inferred_state_before: str
    timestamp: float = field(default_factory=time.time)


@dataclass
class StepRecord:
    step_index: int
    step_name: str
    first_seen: float = field(default_factory=time.time)
    interventions: int = 0
    idle_events: int = 0
    resolved: bool = False


@dataclass
class ArchivedStep:
    """
    One-line compressed summary of a completed step.
    Replaces the full StepRecord + InterventionRecord list once the student advances.
    Costs ~15-20 tokens in the YAML block regardless of how complex the step was.
    """

    step_index: int
    step_name: str
    interventions: int
    resolved: bool
    dominant_state: str  # most frequent inferred state observed during this step
    stuck: bool  # whether is_stuck() was ever True during this step


@dataclass
class SessionState:
    session_id: str
    created_at: float = field(default_factory=time.time)
    last_updated: float = field(default_factory=time.time)

    current_step_index: int = 0
    current_step_name: str = ""

    # Per-step records — key is step_index; only the current step is kept live
    step_records: dict[int, StepRecord] = field(default_factory=dict)

    # Compressed archive of completed steps — bounded by _MAX_ARCHIVE_ENTRIES
    step_archive: list[ArchivedStep] = field(default_factory=list)

    # Rolling log of what ARIA has tried — scoped to the current step only
    intervention_log: list[InterventionRecord] = field(default_factory=list)

    # Recent inferred state sequence for trend detection — resets on step advance
    inferred_state_sequence: list[str] = field(default_factory=list)

    # Track topics we have already answered this session for depth escalation
    answered_topics: set[str] = field(default_factory=set)

    # Aggregate session-level counters
    total_interventions: int = 0
    total_hazard_events: int = 0
    total_student_questions: int = 0

    # Last ARIA speech — for the LLM to avoid repetition
    last_speech: str = ""
    last_action: str = "none"
    last_urgency: str = "normal"

    def _archive_current_step(self) -> None:
        """
        Compress the current step's full record into a one-line ArchivedStep
        and clear the live intervention log and state sequence.
        Called automatically when the student advances to a new step.
        """
        rec = self.step_records.get(self.current_step_index)
        if rec is None:
            return

        dominant = (
            max(
                set(self.inferred_state_sequence),
                key=self.inferred_state_sequence.count,
            )
            if self.inferred_state_sequence
            else "unknown"
        )

        archived = ArchivedStep(
            step_index=rec.step_index,
            step_name=rec.step_name,
            interventions=rec.interventions,
            resolved=rec.resolved,
            dominant_state=dominant,
            stuck=self.is_stuck(),
        )

        self.step_archive.append(archived)
        if len(self.step_archive) > _MAX_ARCHIVE_ENTRIES:
            self.step_archive = self.step_archive[-_MAX_ARCHIVE_ENTRIES:]

        # Clear live state for the new step
        self.intervention_log = []
        self.inferred_state_sequence = []

    def record_turn(
        self,
        payload: dict,
        response_speech: str,
        response_action: str,
        response_urgency: str,
        response_inferred_state: str,
    ) -> None:
        step_index = payload.get("step_index", self.current_step_index)
        step_name = payload.get("current_step", self.current_step_name)
        trigger = payload.get("trigger_reason", "DEFAULT")

        # Detect step advance and archive the previous step before updating
        if (
            step_index != self.current_step_index
            and self.current_step_index in self.step_records
        ):
            self._archive_current_step()

        self.current_step_index = step_index
        self.current_step_name = step_name
        self.last_updated = time.time()
        self.last_speech = response_speech
        self.last_action = response_action
        self.last_urgency = response_urgency

        if step_index not in self.step_records:
            self.step_records[step_index] = StepRecord(
                step_index=step_index,
                step_name=step_name,
            )
        rec = self.step_records[step_index]

        if payload.get("idle_seconds", 0) > 3:
            rec.idle_events += 1
        if trigger == "HAZARD_NEAR":
            self.total_hazard_events += 1
        if trigger == "STUDENT_SPEAKS":
            self.total_student_questions += 1

        rec.interventions += 1
        self.total_interventions += 1
        self.intervention_log.append(
            InterventionRecord(
                trigger=trigger,
                action=response_action,
                speech_summary=response_speech[:60],
                inferred_state_before=response_inferred_state,
            )
        )
        if len(self.intervention_log) > _MAX_INTERVENTION_LOG:
            self.intervention_log = self.intervention_log[-_MAX_INTERVENTION_LOG:]

        self.inferred_state_sequence.append(response_inferred_state)
        if len(self.inferred_state_sequence) > _MAX_STATE_SEQUENCE:
            self.inferred_state_sequence = self.inferred_state_sequence[
                -_MAX_STATE_SEQUENCE:
            ]

    def mark_step_resolved(self, step_index: int) -> None:
        if step_index in self.step_records:
            self.step_records[step_index].resolved = True

    def interventions_on_current_step(self) -> int:
        rec = self.step_records.get(self.current_step_index)
        return rec.interventions if rec else 0

    def is_stuck(self, threshold: int = 3) -> bool:
        rec = self.step_records.get(self.current_step_index)
        if not rec:
            return False
        return rec.interventions >= threshold and not rec.resolved

    def dominant_recent_state(self) -> Optional[str]:
        if not self.inferred_state_sequence:
            return None
        return max(
            set(self.inferred_state_sequence), key=self.inferred_state_sequence.count
        )

    def assess_learner_profile(self) -> str:
        """
        The Assessor (memory_write) logic. Evaluates the student's 
        progression phase based on aggregate session metrics.
        """
        if self.total_hazard_events >= 3:
            return "RECKLESS (needs strict safety enforcement)"
            
        completed = len(self.step_archive)
        if completed < 2:
            return "NOVICE (first few steps, needs guidance)"
            
        # Look at the last 3 completed steps
        recent_archives = self.step_archive[-3:]
        recent_interventions = sum(a.interventions for a in recent_archives)
        recent_stuck = sum(1 for a in recent_archives if a.stuck)
        
        if recent_stuck > 0 or recent_interventions > 10:
            return "STRUGGLING (frequent interventions needed)"
            
        if completed >= 5 and recent_interventions < 5:
            return "COMPETENT (advancing smoothly, reduce hand-holding)"
            
        return "INTERMEDIATE (learning, normal intervention rate)"

    def to_yaml_block(self) -> str:
        """
        Compact YAML representation for injection into the LLM context.

        Token cost is bounded regardless of session length:
        - Current step: full detail (~80-100 tokens)
        - Archive: one line per completed step, max _MAX_ARCHIVE_ENTRIES (~15-20 tokens each)
        - Recent interventions: last 5 entries from the current step only
        Total: ~150-300 tokens worst case, stable across long sessions.
        """
        rec = self.step_records.get(self.current_step_index)
        step_interventions = rec.interventions if rec else 0
        step_idle_events = rec.idle_events if rec else 0
        recent_log_lines = []
        for entry in self.intervention_log[-5:]:
            recent_log_lines.append(
                f"  - trigger: {entry.trigger} | action: {entry.action}"
                f" | state: {entry.inferred_state_before}"
                f' | said: "{entry.speech_summary}"'
            )
        recent_log = "\n".join(recent_log_lines) if recent_log_lines else "  - none"

        stuck_flag = "YES" if self.is_stuck() else "no"
        dominant = self.dominant_recent_state() or "unknown"
        state_trend = " > ".join(self.inferred_state_sequence[-5:]) or "none"
        learner_profile = self.assess_learner_profile()

        archive_lines = []
        for a in self.step_archive:
            resolved_str = "resolved" if a.resolved else "unresolved"
            stuck_str = ", was_stuck" if a.stuck else ""
            archive_lines.append(
                f'  - step {a.step_index} "{a.step_name}":'
                f" {a.interventions} interventions, {resolved_str}"
                f", dominant_state: {a.dominant_state}{stuck_str}"
            )
        archive_block = "\n".join(archive_lines) if archive_lines else "  - none"

        return f"""--- STUDENT MODEL ---
session_id: {self.session_id}
learner_profile: "{learner_profile}"
step:
  index: {self.current_step_index}
  name: "{self.current_step_name}"
  interventions_this_step: {step_interventions}
  idle_events_this_step: {step_idle_events}
  student_is_stuck: {stuck_flag}
session:
  total_interventions: {self.total_interventions}
  total_hazard_events: {self.total_hazard_events}
  total_student_questions: {self.total_student_questions}
  dominant_recent_state: {dominant}
  state_trend: [{state_trend}]
last_aria_response:
  speech: "{self.last_speech[:80]}"
  action: {self.last_action}
  urgency: {self.last_urgency}
recent_interventions:
{recent_log}
completed_steps:
{archive_block}
--- END STUDENT MODEL ---"""


# ── Registry ─────────────────────────────────────────────────────────────────

_sessions: dict[str, SessionState] = {}


def get_or_create(session_id: str) -> SessionState:
    if session_id not in _sessions:
        _sessions[session_id] = SessionState(session_id=session_id)
    return _sessions[session_id]


def evict_expired() -> int:
    now = time.time()
    expired = [
        sid
        for sid, s in _sessions.items()
        if now - s.last_updated > _SESSION_TTL_SECONDS
    ]
    for sid in expired:
        del _sessions[sid]
    return len(expired)


def active_session_count() -> int:
    return len(_sessions)
