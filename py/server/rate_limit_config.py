"""
rate_limit_config.py — Groq API rate limit tracking.

Combines static model limits (reference config) with live window state read
from Groq response headers. State is persisted to disk so a server or Unity
restart doesn't lose the current window position, avoiding repeated 429s.

Usage (called from groq_client.py and main.py):
    initialize()                  — call once at startup
    update_from_headers(f, h)     — call after every successful Groq response
    record_usage(f, tokens)       — call after every successful call
    check_limits(f)               — call before every Groq call
    get_status()                  — for /health endpoint
"""

import json
import re
import time
from dataclasses import dataclass, field, asdict
from pathlib import Path
from typing import Optional

from .config import (
    LLM_MODEL,     LLM_RATE_LIMITS,
    TTS_MODEL,     TTS_RATE_LIMITS,
    WHISPER_MODEL, STT_RATE_LIMITS,
)

_STATE_FILE = Path(__file__).parent / "rate_limit_state.json"

# ── Feature → model + limits ─────────────────────────────────────────────────
# Built from config.py — no model names or limit numbers live here.
# Changing a model in config.py is the only thing you need to do.

MODEL_LIMITS: dict[str, dict] = {
    "llm": {"model": LLM_MODEL,     **LLM_RATE_LIMITS},
    "tts": {"model": TTS_MODEL,     **TTS_RATE_LIMITS},
    "stt": {"model": WHISPER_MODEL, **STT_RATE_LIMITS},
}

# Warn when estimated calls remaining drops to this threshold
WARN_CALLS_REMAINING = 2


# ── Window state ─────────────────────────────────────────────────────────────

@dataclass
class _WindowState:
    limit: int   = 0    # max tokens/requests for this window
    used: int    = 0    # consumed so far
    reset_at: float = 0.0   # Unix epoch when window resets

    # Rolling average tokens per call (EMA, alpha=0.3)
    avg_per_call: float = 0.0
    call_count: int     = 0

    def remaining(self) -> int:
        return max(0, self.limit - self.used)

    def is_expired(self) -> bool:
        return self.reset_at > 0 and time.time() >= self.reset_at

    def reset_if_expired(self):
        if self.is_expired():
            self.used = 0
            self.reset_at = 0.0  # will be refreshed from next header

    def calls_remaining_estimate(self) -> float:
        if self.avg_per_call <= 0 or self.limit <= 0:
            return float("inf")
        return self.remaining() / self.avg_per_call

    def update_average(self, tokens: int):
        self.call_count += 1
        self.avg_per_call = (
            float(tokens) if self.call_count == 1
            else 0.7 * self.avg_per_call + 0.3 * tokens
        )

    def update_from_header(self, remaining: int, limit: int, reset_in_seconds: float):
        self.limit    = limit
        self.used     = max(0, limit - remaining)
        self.reset_at = time.time() + reset_in_seconds


@dataclass
class _FeatureState:
    tpm: _WindowState = field(default_factory=_WindowState)  # tokens/min
    tpd: _WindowState = field(default_factory=_WindowState)  # tokens/day
    rpm: _WindowState = field(default_factory=_WindowState)  # requests/min


# ── Runtime state ────────────────────────────────────────────────────────────

_state: dict[str, _FeatureState] = {
    "llm": _FeatureState(),
    "tts": _FeatureState(),
    "stt": _FeatureState(),
}


# ── Helpers ──────────────────────────────────────────────────────────────────

def _parse_duration(s: str) -> float:
    """'1m30.5s' → 90.5  |  '20.59s' → 20.59  |  '1m' → 60.0"""
    total = 0.0
    m = re.search(r"(\d+)m", s)
    if m:
        total += int(m.group(1)) * 60
    m = re.search(r"(\d+(?:\.\d+)?)s", s)
    if m:
        total += float(m.group(1))
    return total if total > 0 else 60.0


def _h(headers: dict, key: str) -> Optional[str]:
    """Case-insensitive header lookup (Groq may vary case)."""
    return headers.get(key) or headers.get(key.lower()) or headers.get(key.upper())


# ── Persistence ──────────────────────────────────────────────────────────────

def _load():
    if not _STATE_FILE.exists():
        return
    try:
        data = json.loads(_STATE_FILE.read_text())
        for feature, fdata in data.items():
            if feature not in _state:
                continue
            fs = _state[feature]
            for wname in ("tpm", "tpd", "rpm"):
                if wname not in fdata:
                    continue
                wd  = fdata[wname]
                ws  = getattr(fs, wname)
                ws.limit        = wd.get("limit", 0)
                ws.used         = wd.get("used", 0)
                ws.reset_at     = wd.get("reset_at", 0.0)
                ws.avg_per_call = wd.get("avg_per_call", 0.0)
                ws.call_count   = wd.get("call_count", 0)
                ws.reset_if_expired()   # honour window expiry across restarts
        print(f"[rate-limit] Loaded persisted state from {_STATE_FILE.name}")
    except Exception as e:
        print(f"[rate-limit] Could not load state: {e}")


def _save():
    try:
        data = {
            f: {wn: asdict(getattr(fs, wn)) for wn in ("tpm", "tpd", "rpm")}
            for f, fs in _state.items()
        }
        _STATE_FILE.write_text(json.dumps(data, indent=2))
    except Exception as e:
        print(f"[rate-limit] Could not save state: {e}")


# ── Public API ───────────────────────────────────────────────────────────────

def initialize():
    """Load persisted state and seed static limits. Call once at server startup."""
    _load()
    for feature, limits in MODEL_LIMITS.items():
        fs = _state[feature]
        if fs.tpm.limit == 0 and limits.get("tokens_per_minute"):
            fs.tpm.limit = limits["tokens_per_minute"]
        if fs.tpd.limit == 0 and limits.get("tokens_per_day"):
            fs.tpd.limit = limits["tokens_per_day"]
        if fs.rpm.limit == 0 and limits.get("requests_per_minute"):
            fs.rpm.limit = limits["requests_per_minute"]


def update_from_headers(feature: str, headers: dict):
    """
    Update window state from Groq response headers. Call after every
    successful API response. Headers take precedence over local tracking.
    """
    fs = _state.get(feature)
    if not fs:
        return

    # TPM
    rem = _h(headers, "x-ratelimit-remaining-tokens")
    lim = _h(headers, "x-ratelimit-limit-tokens")
    rst = _h(headers, "x-ratelimit-reset-tokens")
    if rem is not None and lim is not None:
        fs.tpm.update_from_header(int(rem), int(lim), _parse_duration(rst or "60s"))

    # RPM
    rem = _h(headers, "x-ratelimit-remaining-requests")
    lim = _h(headers, "x-ratelimit-limit-requests")
    rst = _h(headers, "x-ratelimit-reset-requests")
    if rem is not None and lim is not None:
        fs.rpm.update_from_header(int(rem), int(lim), _parse_duration(rst or "60s"))

    _save()


def record_usage(feature: str, tokens: int):
    """
    Record token consumption for one call. Updates rolling average used to
    estimate how many calls remain before the limit is hit.
    Call after every successful Groq API call.
    """
    fs = _state.get(feature)
    if not fs or tokens <= 0:
        return
    fs.tpm.used += tokens
    fs.tpm.update_average(tokens)
    fs.tpd.used += tokens
    if fs.tpd.reset_at == 0:
        fs.tpd.reset_at = time.time() + 86400  # seed 24h rolling window on first use
    fs.tpd.update_average(tokens)
    fs.rpm.used += 1
    _save()


def check_limits(feature: str) -> Optional[dict]:
    """
    Check if this feature is at or approaching its rate limits.

    Returns None if safe to proceed.
    Returns a dict with:
        blocked (bool)  — True = don't make the call, False = call but warn
        reason  (str)   — human-readable explanation
        retry_after_seconds (int) — 0 if just a warning
        feature (str), window (str), used (int), limit (int)
    """
    fs = _state.get(feature)
    if not fs:
        return None

    for ws in (fs.tpm, fs.tpd, fs.rpm):
        ws.reset_if_expired()

    windows = [("tpm", fs.tpm), ("tpd", fs.tpd), ("rpm", fs.rpm)]

    # Hard block — already at or over limit
    for wname, ws in windows:
        if ws.limit <= 0 or ws.used < ws.limit:
            continue
        retry = max(0.0, ws.reset_at - time.time())
        msg = (f"{feature.upper()} {wname.upper()} limit reached "
               f"({ws.used}/{ws.limit}) — retry in {int(retry)}s")
        print(f"[rate-limit] BLOCK {msg}")
        return {
            "blocked": True, "warn": True,
            "reason": msg,
            "retry_after_seconds": int(retry),
            "feature": feature, "window": wname,
            "used": ws.used, "limit": ws.limit,
        }

    # Soft warn — 2 more average-sized calls would breach the limit
    for wname, ws in [("tpm", fs.tpm), ("tpd", fs.tpd)]:
        if ws.limit <= 0 or ws.avg_per_call <= 0:
            continue
        calls_left = ws.calls_remaining_estimate()
        if calls_left > WARN_CALLS_REMAINING:
            continue
        msg = (f"{feature.upper()} {wname.upper()} approaching limit — "
               f"~{calls_left:.1f} calls remaining "
               f"(avg {ws.avg_per_call:.0f} tok/call, "
               f"{ws.remaining()}/{ws.limit} tokens left)")
        print(f"[rate-limit] WARN {msg}")
        return {
            "blocked": False, "warn": True,
            "reason": msg,
            "retry_after_seconds": 0,
            "feature": feature, "window": wname,
            "used": ws.used, "limit": ws.limit,
        }

    return None


def get_status() -> dict:
    """Full status for all features — used by /rate-limit-status (debug/monitoring)."""
    result = {}
    for feature, fs in _state.items():
        result[feature] = {
            "model": MODEL_LIMITS[feature]["model"],
            "tpm": {
                "used": fs.tpm.used, "limit": fs.tpm.limit,
                "reset_at": fs.tpm.reset_at,
                "avg_per_call": round(fs.tpm.avg_per_call, 1),
            },
            "tpd": {
                "used": fs.tpd.used, "limit": fs.tpd.limit,
                "reset_at": fs.tpd.reset_at,
            },
            "rpm": {
                "used": fs.rpm.used, "limit": fs.rpm.limit,
                "reset_at": fs.rpm.reset_at,
            },
        }
    return result


def get_unity_status() -> dict:
    """
    Flat, fixed-key summary for Unity's JsonUtility parser.
    Returns one entry per feature with status + reset_at for HUD display.

    status values: "available" | "warning" | "blocked"
    reset_at: Unix timestamp when the blocked window opens again (0 if available).
    """
    out = {}
    for feature, fs in _state.items():
        for ws in (fs.tpm, fs.tpd, fs.rpm):
            ws.reset_if_expired()

        status   = "available"
        reset_at = 0.0

        # Blocked — at or over a hard limit
        for ws in (fs.tpm, fs.tpd, fs.rpm):
            if ws.limit > 0 and ws.used >= ws.limit:
                status   = "blocked"
                reset_at = max(reset_at, ws.reset_at)

        # Warning — approaching (only if not already blocked)
        if status == "available":
            warn = check_limits(feature)
            if warn and warn.get("warn") and not warn.get("blocked"):
                status = "warning"

        out[feature] = {
            "status":    status,
            "model":     MODEL_LIMITS[feature]["model"],
            "reset_at":  reset_at,
            "tpd_used":  fs.tpd.used,
            "tpd_limit": fs.tpd.limit,
            "tpm_used":  fs.tpm.used,
            "tpm_limit": fs.tpm.limit,
        }
    return out
