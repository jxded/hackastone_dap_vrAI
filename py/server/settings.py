"""
settings.py — Runtime-configurable server settings.

Values here can be changed at runtime via the /settings/* endpoints
without restarting the server. Unity can POST to change them mid-session.
"""

_thinking_budget: int = 128  # Agnes thinking tokens. 0 = no thinking. 512 = verbose.

def get_thinking_budget() -> int:
    return _thinking_budget

def set_thinking_budget(budget: int) -> None:
    global _thinking_budget
    _thinking_budget = max(0, min(1024, budget))
    print(f"[settings] thinking_budget → {_thinking_budget}")
