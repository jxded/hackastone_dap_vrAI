"""
simulator.py
Sends sensor payloads to the /ask endpoint without needing Unity.
Use this to develop and test the entire server pipeline in isolation.

Usage:
    # Canned scenario
    python simulator.py --scenario confused_at_recoater

    # Override the utterance on any scenario
    python simulator.py --scenario idle --question "what does this part do?"

    # Pass a transcript from voice_input.py (used by ask.py)
    python simulator.py --scenario question --question "do I need to raise this bracket now?"

    # See full list of scenarios
    python simulator.py --list

    # Run all scenarios in sequence
    python simulator.py --all

    # Point at a different server
    python simulator.py --scenario confused_at_hopper --host http://192.168.1.42:8000
"""

import argparse
import json
import sys
import time
import requests

DEFAULT_HOST = "http://localhost:8000"

# ── Scenario library ─────────────────────────────────────────────────────────
# These mirror real Unity sensor states you'll encounter during development.
# Add new ones freely as you discover edge cases.

SCENARIOS: dict[str, dict] = {

    "confused_at_recoater": {
        "_description": "Student has been staring at the wiper recoater for 12 seconds, not acting.",
        "session_id": "sim_001",
        "machine_state": "setup",
        "current_step": "Align recoater",
        "step_index": 2,
        "total_steps": 7,
        "gaze": {"object": "wiper_recoater", "dwell_seconds": 12.4, "is_hazard_object": False},
        "idle_seconds": 8.1,
        "hazard": {"near": False, "zone": None, "distance_meters": 3.0},
        "repeated_touches": {"object": "wiper_recoater", "count": 3},
        "head_rotation_variance": 0.38,
        "utterance": "",
        "trigger_reason": "DWELL",
        "history": [
            {"role": "assistant", "content": "Step three is aligning the recoater. Move the wiper into the center position."},
            {"role": "user", "content": "ok I'm here"},
        ],
    },

    "idle": {
        "_description": "Student has been standing still for 10 seconds, no gaze focus.",
        "session_id": "sim_002",
        "machine_state": "setup",
        "current_step": "Open build chamber",
        "step_index": 1,
        "total_steps": 7,
        "gaze": {"object": None, "dwell_seconds": 0, "is_hazard_object": False},
        "idle_seconds": 10.3,
        "hazard": {"near": False, "zone": None, "distance_meters": 5.0},
        "repeated_touches": {},
        "head_rotation_variance": 0.55,
        "utterance": "",
        "trigger_reason": "IDLE",
        "history": [],
    },

    "hazard_near": {
        "_description": "Student walked close to the laser aperture during the laser positioning step.",
        "session_id": "sim_003",
        "machine_state": "purging",
        "current_step": "Laser positioning",
        "step_index": 4,
        "total_steps": 7,
        "gaze": {"object": "laser_aperture", "dwell_seconds": 2.1, "is_hazard_object": True},
        "idle_seconds": 1.0,
        "hazard": {"near": True, "zone": "laser_aperture", "distance_meters": 0.28},
        "repeated_touches": {},
        "head_rotation_variance": 0.2,
        "utterance": "",
        "trigger_reason": "HAZARD_NEAR",
        "history": [],
    },

    "step_complete": {
        "_description": "Student just used the control panel to complete setup.",
        "session_id": "sim_004",
        "machine_state": "cooldown",
        "current_step": "Use control panel",
        "step_index": 6,
        "total_steps": 7,
        "gaze": {"object": "control_panel", "dwell_seconds": 1.0, "is_hazard_object": False},
        "idle_seconds": 0.5,
        "hazard": {"near": False, "zone": None, "distance_meters": 4.0},
        "repeated_touches": {},
        "head_rotation_variance": 0.1,
        "utterance": "",
        "trigger_reason": "STEP_COMPLETE",
        "history": [
            {"role": "assistant", "content": "Use the control panel to complete the machine setup."},
            {"role": "user", "content": "done"},
        ],
    },

    "question": {
        "_description": "Student asked a question while looking at the laser protection bracket.",
        "session_id": "sim_005",
        "machine_state": "printing",
        "current_step": "Raise laser protection",
        "step_index": 5,
        "total_steps": 7,
        "gaze": {"object": "laser_protection_bracket", "dwell_seconds": 4.0, "is_hazard_object": False},
        "idle_seconds": 2.0,
        "hazard": {"near": False, "zone": None, "distance_meters": 2.5},
        "repeated_touches": {},
        "head_rotation_variance": 0.15,
        "utterance": "why do I need to raise the laser protection bracket?",
        "trigger_reason": "STUDENT_SPEAKS",
        "history": [],
    },

    "inert_gas_question": {
        "_description": "Student asks about inert gas safety — tests RAG retrieval.",
        "session_id": "sim_006",
        "machine_state": "purging",
        "current_step": "Laser positioning",
        "step_index": 4,
        "total_steps": 7,
        "gaze": {"object": "inert_gas_tanks", "dwell_seconds": 5.0, "is_hazard_object": False},
        "idle_seconds": 3.0,
        "hazard": {"near": False, "zone": None, "distance_meters": 3.0},
        "repeated_touches": {},
        "head_rotation_variance": 0.2,
        "utterance": "what gas is in those tanks and is it dangerous?",
        "trigger_reason": "STUDENT_SPEAKS",
        "history": [],
    },

    "video_request": {
        "_description": "Student asks to see a video about the recoater spreading mechanism.",
        "session_id": "sim_vid_001",
        "machine_state": "setup",
        "current_step": "Align recoater",
        "step_index": 2,
        "total_steps": 7,
        "gaze": {"object": "wiper_recoater", "dwell_seconds": 3.0, "is_hazard_object": False},
        "idle_seconds": 1.0,
        "hazard": {"near": False, "zone": None, "distance_meters": 4.0},
        "repeated_touches": {},
        "head_rotation_variance": 0.2,
        "utterance": "show me a video of how the recoater spreads powder",
        "trigger_reason": "STUDENT_SPEAKS",
        "history": [],
    },

    "academic_question": {
        "_description": "Student asks a deep technical question that should trigger academic search.",
        "session_id": "sim_acad_001",
        "machine_state": "printing",
        "current_step": "Monitor print job",
        "step_index": 8,
        "total_steps": 12,
        "gaze": {"object": "build_chamber", "dwell_seconds": 2.0, "is_hazard_object": False},
        "idle_seconds": 0.5,
        "hazard": {"near": False, "zone": None, "distance_meters": 5.0},
        "repeated_touches": {},
        "head_rotation_variance": 0.15,
        "utterance": "what causes keyhole porosity in laser powder bed fusion?",
        "trigger_reason": "STUDENT_SPEAKS",
        "history": [],
    },

    "repeated_touch": {
        "_description": "Student keeps touching the build chamber lid without opening it correctly.",
        "session_id": "sim_007",
        "machine_state": "setup",
        "current_step": "Open build chamber",
        "step_index": 1,
        "total_steps": 7,
        "gaze": {"object": "build_chamber_lid", "dwell_seconds": 8.0, "is_hazard_object": False},
        "idle_seconds": 0,
        "hazard": {"near": False, "zone": None, "distance_meters": 1.5},
        "repeated_touches": {"object": "build_chamber_lid", "count": 5},
        "head_rotation_variance": 0.3,
        "utterance": "",
        "trigger_reason": "REPEATED_TOUCH",
        "history": [
            {"role": "assistant", "content": "Open the build chamber lid to access the print bed."},
        ],
    },
}


# ── Send a payload ────────────────────────────────────────────────────────────

def send_payload(payload: dict, host: str, quiet: bool = False) -> dict:
    url = f"{host}/ask"
    try:
        r = requests.post(url, json=payload, timeout=15)
        r.raise_for_status()
        return r.json()
    except requests.exceptions.ConnectionError:
        print(f"\n[ERROR] Cannot connect to {host}. Is the server running?")
        sys.exit(1)
    except requests.exceptions.HTTPError as e:
        print(f"\n[ERROR] HTTP {e.response.status_code}: {e.response.text}")
        sys.exit(1)


def print_response(scenario_name: str, payload: dict, response: dict, elapsed_ms: float):
    print(f"\n{'='*60}")
    print(f"Scenario : {scenario_name}")
    desc = payload.get("_description", "")
    if desc:
        print(f"Situation: {desc}")
    print(f"Trigger  : {payload.get('trigger_reason')}")
    if payload.get("utterance"):
        print(f"Utterance: {payload['utterance']!r}")
    print(f"{'─'*60}")
    print(f"SPEECH    : {response.get('speech')}")
    print(f"ACTION    : {response.get('action')}  target={response.get('target')}")
    print(f"URGENCY   : {response.get('urgency')}")
    print(f"STATE     : {response.get('inferred_state')}")
    print(f"NEXT TRIG : {response.get('next_trigger_seconds')}s")
    print(f"LATENCY   : {elapsed_ms:.0f}ms")

    routing = response.get("_routing", {})
    if routing:
        print(f"ROUTING   : intent={routing.get('intent')} modality={routing.get('modality')} "
              f"rag={routing.get('rag_max_score', 0):.2f} tools={routing.get('tools_used')}")

    if response.get("_thinking"):
        thinking_preview = response["_thinking"][:120].replace("\n", " ")
        print(f"THINKING  : {thinking_preview}{'...' if len(response['_thinking']) > 120 else ''}")

    # Secondary actions (e.g. play_youtube_segment)
    actions = response.get("actions", [])
    if actions:
        print(f"ACTIONS   : ({len(actions)} secondary)")
        for act in actions:
            params = act.get("params_json") or act.get("params", {})
            if isinstance(params, str):
                try:
                    params = json.loads(params)
                except Exception:
                    pass
            print(f"  [{act.get('type')}] target={act.get('target')}  params={params}")

    # Source chips (RAG / YouTube / academic)
    sources = response.get("sources", [])
    if sources:
        print(f"SOURCES   : ({len(sources)} citations)")
        for src in sources:
            print(f"  [{src.get('origin', '?')}] {src.get('title')}  {src.get('reference', '')[:60]}")

    if response.get("_fallback"):
        print(f"WARNING   : FALLBACK used — {response.get('_error', 'LLM output invalid')}")
    print(f"{'='*60}")


# ── CLI ───────────────────────────────────────────────────────────────────────

def main():
    parser = argparse.ArgumentParser(description="VR Teacher payload simulator")
    parser.add_argument("--scenario", default="confused_at_hopper",
                        help="Scenario name to send")
    parser.add_argument("--question", default=None,
                        help="Override the utterance field (e.g. a voice transcript)")
    parser.add_argument("--host", default=DEFAULT_HOST,
                        help=f"Server URL (default: {DEFAULT_HOST})")
    parser.add_argument("--list", action="store_true",
                        help="List all available scenarios and exit")
    parser.add_argument("--all", action="store_true",
                        help="Run all scenarios in sequence")
    parser.add_argument("--raw", action="store_true",
                        help="Also print raw JSON response")
    args = parser.parse_args()

    if args.list:
        print("\nAvailable scenarios:\n")
        for name, payload in SCENARIOS.items():
            print(f"  {name:<25} {payload.get('_description', '')}")
        print()
        return

    scenarios_to_run = list(SCENARIOS.keys()) if args.all else [args.scenario]

    for scenario_name in scenarios_to_run:
        if scenario_name not in SCENARIOS:
            print(f"[ERROR] Unknown scenario: {scenario_name!r}")
            print(f"Run with --list to see available scenarios.")
            sys.exit(1)

        payload = dict(SCENARIOS[scenario_name])  # copy
        payload.pop("_description", None)

        if args.question:
            payload["utterance"] = args.question
            payload["trigger_reason"] = "STUDENT_SPEAKS"

        t0 = time.perf_counter()
        response = send_payload(payload, args.host)
        elapsed = (time.perf_counter() - t0) * 1000

        print_response(scenario_name, SCENARIOS[scenario_name], response, elapsed)

        if args.raw:
            print("\nRaw JSON response:")
            print(json.dumps(response, indent=2))

        if args.all and scenario_name != scenarios_to_run[-1]:
            time.sleep(1)  # small gap between scenarios


if __name__ == "__main__":
    main()