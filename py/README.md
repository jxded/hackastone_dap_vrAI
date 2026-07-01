# ARIA Python Server

FastAPI backend for the ARIA VR teacher 

## Stack

| Layer | Tech |
|---|---|
| API | FastAPI + uvicorn |
| Primary LLM | Groq — Llama 4 Scout 17B |
| Reasoning LLM | Agnes 2.0 Flash (thinking mode, falls back to Groq) |
| STT | Groq Whisper large-v3-turbo |
| TTS | Groq Orpheus v1 (diana voice) |
| YouTube analysis | Gemini 3.1 Flash Lite |
| Academic search | OpenAlex (free, no key) |
| RAG | sentence-transformers all-MiniLM-L6-v2 (local) |

## Structure

```
py/
  .env                    ← API keys 
  requirements.txt
  server/
    main.py               ← FastAPI app, all HTTP endpoints
    orchestrator.py       ← agentic pipeline: intent → RAG → tools → LLM → critique
    groq_client.py        ← Groq LLM / STT / TTS calls
    agnes_client.py       ← Agnes 2.0 Flash with thinking mode
    prompt_builder.py     ← assembles messages[] for LLM
    response_validator.py ← Pydantic response model + safe fallbacks
    rag_retriever.py      ← embed query → top-k knowledge chunks
    embed_knowledge.py    ← run once to pre-compute embeddings
    rate_limit_config.py  ← tracks Groq rate limits, persisted to disk
    session_state.py      ← per-session context and turn history
    config.py             ← all tunables in one place
    youtube_searcher.py   ← yt-dlp + Gemini for video Q&A
    knowledge/            ← .txt files → embedded into RAG index
    tools/
      academic_search.py  ← OpenAlex API wrapper
```

## Setup

```bash
cd py
python -m venv .venv
.venv\Scripts\activate        # Windows
# source .venv/bin/activate   # Mac/Linux
pip install -r requirements.txt
```

Add keys to `.env`:
```
GROQ_API_KEY=gsk_...
GEMINI_API_KEY=...
AGNES_API_KEY=sk-...
```

## Start server

Always run from the `py` folder:
```bash
cd py
.venv\Scripts\activate
uvicorn server.main:app --reload --port 8000
```

## Key endpoints

| Method | Path | Purpose |
|---|---|---|
| POST | `/ask` | Main ARIA query — Unity sends sensor payload + utterance |
| POST | `/stt` | WAV bytes → transcript |
| POST | `/tts` | Text → WAV bytes |
| GET | `/rate-limit-status/unity` | Groq feature availability for HUD |
| POST | `/youtube_search` | Find and analyse a YouTube video |
| GET | `/health` | Liveness check |

## Orchestrator pipeline

1. Parse payload + load session
2. HAZARD fast-path → immediate STOP if student is near active hazard
3. Classify intent (rule-based)
4. RAG retrieval → score chunks
5. Route to tools: YouTube / OpenAlex academic search (only for domain queries)
6. Assemble context, call Agnes → fall back to Groq on error
7. Critique response against pedagogical + safety + VR constraints
8. Return `TeacherResponse` JSON 