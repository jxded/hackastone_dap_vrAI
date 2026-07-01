"""
agnes_client.py — Agnes 2.0 Flash LLM client (OpenAI-compatible).

Drop-in replacement for groq_client.call_llm() with thinking mode.
Returns (response_text, thinking_text_or_None) — the thinking string
becomes _thinking in the orchestrator result for Unity ARIAToast.

Agnes outputs <thinking>...</thinking> before the JSON body when
enable_thinking is True. We strip the block and return it separately.
"""

import os
import re

from openai import AsyncOpenAI

_client: AsyncOpenAI | None = None


def _get_client() -> AsyncOpenAI:
    global _client
    if _client is None:
        api_key = os.getenv("AGNES_API_KEY", "")
        if not api_key:
            raise RuntimeError("AGNES_API_KEY not set in .env")
        _client = AsyncOpenAI(
            base_url="https://apihub.agnes-ai.com/v1",
            api_key=api_key,
        )
    return _client


async def call_llm_agnes_stream(messages: list[dict], thinking_budget: int | None = None):
    """
    Streaming Agnes call. Async generator yielding:
      ("thinking", chunk)   — Agnes reasoning tokens as they arrive
      ("response", text)    — complete JSON text once thinking is done

    Handles two Agnes streaming formats:
      A) reasoning_content field on delta  (separate from content — most common)
      B) inline <thinking>...</thinking> tags inside delta.content

    Format A is detected first; if any chunk has reasoning_content we switch to
    that mode and stop looking for inline tags. Otherwise we parse inline tags.
    """
    client = _get_client()
    if thinking_budget is None:
        from server.settings import get_thinking_budget
        thinking_budget = get_thinking_budget()
    stream = await client.chat.completions.create(
        model="agnes-2.0-flash",
        messages=messages,
        max_tokens=2000,
        extra_body={"chat_template_kwargs": {"enable_thinking": True, "thinking_budget": thinking_budget}},
        stream=True,
    )

    # Mode A state
    got_reasoning_field = False
    response_parts: list[str] = []

    # Mode B (inline tag) state machine
    BEFORE, IN_THINKING, IN_RESPONSE = 0, 1, 2
    state = BEFORE
    carry = ""
    thinking_chunks = 0

    async for chunk in stream:
        if not chunk.choices:
            continue
        delta = chunk.choices[0].delta

        # ── Mode A: separate reasoning_content field ──────────────────────────
        reasoning = getattr(delta, "reasoning_content", None) or ""
        if reasoning:
            got_reasoning_field = True
            thinking_chunks += 1
            yield "thinking", reasoning

        content = delta.content or ""
        if not content:
            continue

        if got_reasoning_field:
            # Already streaming thinking via reasoning_content — content is response JSON
            response_parts.append(content)
            continue

        # ── Mode B: inline <thinking> tags ────────────────────────────────────
        carry += content

        if state == BEFORE:
            if "<thinking>" in carry:
                state = IN_THINKING
                carry = carry[carry.index("<thinking>") + len("<thinking>"):]
            elif len(carry) > 200:
                # No thinking tag after 200 chars — it's direct JSON
                state = IN_RESPONSE
                response_parts.append(carry)
                carry = ""

        if state == IN_THINKING:
            if "</thinking>" in carry:
                idx = carry.index("</thinking>")
                tail = carry[:idx]
                if tail:
                    thinking_chunks += 1
                    yield "thinking", tail
                carry = carry[idx + len("</thinking>"):].strip()
                state = IN_RESPONSE
                if carry:
                    response_parts.append(carry)
                    carry = ""
            elif len(carry) >= 15:
                thinking_chunks += 1
                yield "thinking", carry
                carry = ""

        elif state == IN_RESPONSE:
            if carry:
                response_parts.append(carry)
                carry = ""

    # Flush remainder
    if carry:
        if state == IN_THINKING:
            yield "thinking", carry
        else:
            response_parts.append(carry)

    yield "response", "".join(response_parts)


async def call_llm_agnes(messages: list[dict], thinking_budget: int | None = None) -> tuple[str, str | None]:
    """
    Call Agnes 2.0 Flash with thinking mode enabled.

    Returns:
        (response_text, thinking) — response_text is the JSON string Agnes
        produced (thinking block stripped). thinking is the raw reasoning
        text, or None if Agnes produced no <thinking> block.

    Raises on network/API errors — caller should fall back to Groq.
    """
    if thinking_budget is None:
        from server.settings import get_thinking_budget
        thinking_budget = get_thinking_budget()
    client = _get_client()
    completion = await client.chat.completions.create(
        model="agnes-2.0-flash",
        messages=messages,
        max_tokens=2000,  # thinking tokens count toward limit; keep headroom for the JSON
        extra_body={"chat_template_kwargs": {"enable_thinking": True, "thinking_budget": thinking_budget}},
    )
    message = completion.choices[0].message
    text = message.content or ""

    # Some Agnes builds return thinking in a separate `reasoning_content` field;
    # others inline it as <thinking>...</thinking> before the JSON in `content`.
    thinking = getattr(message, "reasoning_content", None)
    if thinking:
        thinking = thinking.strip()

    # Fallback: parse inline <thinking> tags from the content string
    if not thinking and text:
        m = re.search(r"<thinking>(.*?)</thinking>", text, re.DOTALL)
        if m:
            thinking = m.group(1).strip()
            # Remove the thinking block so the validator sees clean JSON
            text = (text[:m.start()] + text[m.end():]).strip()

    return text, thinking or None
