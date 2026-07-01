"""
rag_retriever.py
Loads pre-computed embeddings from knowledge/ and retrieves the top-k
most relevant chunks for a given query string.

Run embed_knowledge.py first to generate the .npy files.
Falls back gracefully if no embeddings exist yet (just returns empty).
"""

import json
import threading
import numpy as np
from pathlib import Path
from typing import Optional
from .config import KNOWLEDGE_DIR, RAG_TOP_K, EMBED_MODEL, MIN_RAG_SCORE

# Lazy-load the embedding model — only imported if retrieval is actually called.
_embed_model = None
_embed_model_lock = threading.Lock()

def _get_embed_model():
    global _embed_model
    if _embed_model is None:
        with _embed_model_lock:
            if _embed_model is None:
                from sentence_transformers import SentenceTransformer
                print(f"[rag] Loading embedding model: {EMBED_MODEL}")
                _embed_model = SentenceTransformer(EMBED_MODEL)
    return _embed_model


# ── Index (loaded once at startup) ──────────────────────────────────────────

class KnowledgeIndex:
    def __init__(self, name: str, embeddings: np.ndarray, chunks: list[dict]):
        self.name = name
        self.embeddings = embeddings  # shape: (N, dim)
        self.chunks = chunks          # list of {text, source, chunk_id}

    def search(self, query_embedding: np.ndarray, top_k: int) -> list[dict]:
        """Cosine similarity search. Returns top_k chunk dicts."""
        # Normalise both sides for cosine similarity
        q = query_embedding / (np.linalg.norm(query_embedding) + 1e-9)
        norms = np.linalg.norm(self.embeddings, axis=1, keepdims=True) + 1e-9
        normed = self.embeddings / norms
        scores = normed @ q
        top_indices = np.argsort(scores)[::-1][:top_k]
        return [
            {**self.chunks[i], "score": float(scores[i])}
            for i in top_indices
        ]


def _load_index(knowledge_subdir: Path) -> Optional[KnowledgeIndex]:
    embed_path = knowledge_subdir / "embeddings.npy"
    meta_path  = knowledge_subdir / "chunks.json"

    if not embed_path.exists() or not meta_path.exists():
        return None

    embeddings = np.load(str(embed_path))
    with open(meta_path, "r", encoding="utf-8") as f:
        chunks = json.load(f)

    return KnowledgeIndex(
        name=knowledge_subdir.name,
        embeddings=embeddings,
        chunks=chunks,
    )


# Load all available indices at import time
_indices: list[KnowledgeIndex] = []

def _load_all_indices():
    global _indices
    _indices = []
    kdir = Path(KNOWLEDGE_DIR)
    if not kdir.exists():
        return
    for subdir in kdir.iterdir():
        if subdir.is_dir():
            idx = _load_index(subdir)
            if idx:
                _indices.append(idx)
                print(f"[rag] Loaded index: {idx.name} ({len(idx.chunks)} chunks)")

_load_all_indices()

# Warm the embedding model at startup so the first request doesn't pay the load cost
if _indices:
    _get_embed_model()


# ── Public API ───────────────────────────────────────────────────────────────

def retrieve(query: str, top_k: int = RAG_TOP_K) -> list[dict]:
    """
    Return the top_k most relevant chunks across all knowledge indices.
    Returns [] if no embeddings have been computed yet.
    """
    if not _indices:
        return []

    model = _get_embed_model()
    query_embedding = model.encode(query, normalize_embeddings=False)

    # Gather candidates from every index, then take the global top-k
    all_candidates = []
    for idx in _indices:
        all_candidates.extend(idx.search(query_embedding, top_k=top_k))

    all_candidates.sort(key=lambda x: x["score"], reverse=True)
    all_candidates = [r for r in all_candidates if r["score"] >= MIN_RAG_SCORE]
    return all_candidates[:top_k]


def format_chunks_for_prompt(chunks: list[dict]) -> str:
    """
    Format retrieved chunks into a string block for injection into the prompt.
    """
    if not chunks:
        return ""

    lines = ["--- RELEVANT MANUAL CONTEXT ---"]
    for i, chunk in enumerate(chunks, 1):
        source = chunk.get("source", "unknown")
        text   = chunk.get("text", "").strip()
        lines.append(f"[{i}] Source: {source}\n{text}")
    lines.append("--- END CONTEXT ---")
    return "\n\n".join(lines)


def reload_indices():
    """Call this endpoint after running embed_knowledge.py to hot-reload."""
    _load_all_indices()
