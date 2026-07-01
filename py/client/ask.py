"""
ask.py
The unified dev tool that ties everything together:
    1. Get a question (typed or spoken via Whisper STT)
    2. Build a realistic sensor payload around it
    3. Send to the /ask server endpoint
    4. Print the teacher's response

This is what you use to test the full pipeline (STT → server → LLM → response)
before Unity exists.

Usage:
    # Type a question
    python ask.py --text "what pressure should the argon be at?"

    # Speak a question (press Enter when done)
    python ask.py --voice

    # Speak with auto silence detection
    python ask.py --voice --mode silence

    # Specify the current machine step context
    python ask.py --voice --step "load_metal_powder" --step-index 3

    # Simulate a hazard context with a spoken question
    python ask.py --voice --hazard laser_aperture

    # Full conversation loop — keep asking questions
    python ask.py --voice --loop
"""

import argparse
import json
import sys
import time
import requests
from datetime import datetime

DEFAULT_HOST = "http://localhost:8000"

# ── Step definitions (subset — add all 12 when known) ────────────────────────
STEPS = [
    "safety_briefing",
    "machine_startup_check",
    "prepare_build_chamber",
    "load_metal_powder",
    "configure_build_parameters",
    "verify_argon_flow",
    "close_build_chamber",
    "start_build",
    "monitor_build",
    "build_complete_cooldown",
    "powder_recovery",
    "shutdown_procedure",
]


def build_question_payload(
    utterance: str,
    step_name: str = "",
    step_index: int = 3,
    hazard_zone: str = None,
    history: list = None,
    session_id: str = None,
) -> dict:
    """
    Build a realistic payload for a student asking a question.
    Defaults are sensible for early-stage testing.
    """
    return {
        "session_id": session_id or f"ask_{int(time.time())}",
        "timestamp": time.time(),
        "current_step": step_name,
        "step_index": step_index,
        "total_steps": len(STEPS),
        "gaze": {
            "object": None,
            "dwell_seconds": 0,
            "is_hazard_object": bool(hazard_zone),
        },
        "idle_seconds": 2.0,
        "hazard": {
            "near": bool(hazard_zone),
            "zone": hazard_zone,
            "distance_meters": 0.3 if hazard_zone else 5.0,
        },
        "repeated_touches": {},
        "head_rotation_variance": 0.2,
        "utterance": utterance,
        "trigger_reason": "HAZARD_NEAR" if hazard_zone else "STUDENT_SPEAKS",
        "history": history or [],
    }


def send_and_print(payload: dict, host: str, raw: bool = False) -> dict:
    url = f"{host}/ask"
    t0 = time.perf_counter()
    try:
        r = requests.post(url, json=payload, timeout=15)
        r.raise_for_status()
        response = r.json()
    except requests.exceptions.ConnectionError:
        print(f"\n[ERROR] Cannot connect to {host}. Is the server running?")
        sys.exit(1)
    elapsed = (time.perf_counter() - t0) * 1000

    print(f"\n{'─'*60}")
    if payload.get("utterance"):
        print(f"You said  : {payload['utterance']!r}")
    print(f"{'─'*60}")
    print(f"🔊 ARIA    : {response.get('speech')}")
    print(f"⚡ Action  : {response.get('action')}  →  {response.get('target')}")
    print(f"🚨 Urgency : {response.get('urgency')}")
    print(f"🧠 State   : {response.get('inferred_state')}")
    print(f"⏱  ({elapsed:.0f}ms)")
    if response.get("_fallback"):
        print("⚠️  [Fallback response — check server logs]")
    if raw:
        print("\nFull JSON:")
        print(json.dumps(response, indent=2))
    print()
    return response


def conversation_loop(args, host: str):
    """Keep asking questions and maintain conversation history."""
    history = []
    session_id = f"ask_{int(time.time())}"
    step_index = args.step_index
    step_name  = args.step

    print(f"\n🤖  ARIA conversation loop — step: {step_name}")
    print(f"Type 'quit' to exit. Use --voice mode for spoken input.\n")

    while True:
        # Get input
        if args.voice:
            from voice_input import record_and_transcribe
            utterance = record_and_transcribe(mode=args.mode)
            if not utterance:
                print("(nothing captured, try again)")
                continue
        else:
            try:
                utterance = input("You: ").strip()
            except (EOFError, KeyboardInterrupt):
                print("\nGoodbye.")
                break

        if utterance.lower() in ("quit", "exit", "q"):
            print("Goodbye.")
            break

        if not utterance:
            continue

        payload = build_question_payload(
            utterance=utterance,
            step_name=step_name,
            step_index=step_index,
            hazard_zone=args.hazard,
            history=history,
            session_id=session_id,
        )

        response = send_and_print(payload, host, raw=args.raw)

        # Maintain conversation history for the next turn
        history.append({"role": "user",      "content": utterance})
        history.append({"role": "assistant", "content": response.get("speech", "")})

        # Cap history to last 8 turns
        if len(history) > 8:
            history = history[-8:]


def main():
    parser = argparse.ArgumentParser(description="Ask ARIA a question and get a teacher response")
    parser.add_argument("--text",  default=None,    help="Type your question directly")
    parser.add_argument("--voice", action="store_true", help="Record voice input via Whisper STT")
    parser.add_argument("--mode",  default="enter", choices=["enter", "silence"],
                        help="Voice recording stop mode (default: enter)")
    parser.add_argument("--step",  default="load_metal_powder",
                        help="Current machine step name")
    parser.add_argument("--step-index", type=int, default=3, dest="step_index",
                        help="Current step index (0-based)")
    parser.add_argument("--hazard", default=None,
                        help="Simulate proximity to a hazard zone (e.g. laser_aperture)")
    parser.add_argument("--loop",  action="store_true",
                        help="Keep asking questions in a conversation loop")
    parser.add_argument("--host",  default=DEFAULT_HOST, help="Server URL")
    parser.add_argument("--raw",   action="store_true",  help="Print full JSON response")
    args = parser.parse_args()

    if not args.text and not args.voice:
        parser.error("Specify --text 'your question' or --voice")

    if args.loop:
        conversation_loop(args, args.host)
        return

    # Single question
    if args.voice:
        from voice_input import record_and_transcribe
        utterance = record_and_transcribe(mode=args.mode)
        if not utterance:
            print("Nothing captured. Exiting.")
            sys.exit(0)
    else:
        utterance = args.text

    payload = build_question_payload(
        utterance=utterance,
        step_name=args.step,
        step_index=args.step_index,
        hazard_zone=args.hazard,
    )

    send_and_print(payload, args.host, raw=args.raw)


if __name__ == "__main__":
    main()