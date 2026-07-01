"""
embed_knowledge.py
Run this script once whenever you add or update documents in knowledge/.
It chunks every .txt file and saves embeddings.npy + chunks.json
alongside the source files.

Usage (from the repo root py/ directory):
    python -m server.embed_knowledge
    python -m server.embed_knowledge --subdir machine_manual   # only one folder

Or from inside the server/ directory:
    python embed_knowledge.py
    python embed_knowledge.py --subdir machine_manual
"""

import json
import argparse
import numpy as np
from pathlib import Path
from sentence_transformers import SentenceTransformer

# Support both package import (python -m server.embed_knowledge) and
# direct execution (python embed_knowledge.py from inside server/).
try:
    from .config import KNOWLEDGE_DIR, EMBED_MODEL, RAG_CHUNK_MAX_TOKENS
except ImportError:
    from config import KNOWLEDGE_DIR, EMBED_MODEL, RAG_CHUNK_MAX_TOKENS


def chunk_text(text: str, source: str, max_words: int = RAG_CHUNK_MAX_TOKENS // 2) -> list[dict]:
    """
    Split text into overlapping chunks.
    Uses word count as a cheap proxy for token count (roughly 2 words ≈ 3 tokens).
    RAG_CHUNK_MAX_TOKENS // 2 converts the token budget to a word budget.
    Overlap is 20% to preserve context across boundaries.
    """
    words = text.split()
    overlap = max(1, max_words // 5)
    chunks = []
    i = 0
    chunk_id = 0
    while i < len(words):
        chunk_words = words[i : i + max_words]
        chunks.append({
            "text": " ".join(chunk_words),
            "source": source,
            "chunk_id": f"{source}_{chunk_id}",
        })
        i += max_words - overlap
        chunk_id += 1
    return chunks


def embed_subdir(subdir: Path, model: SentenceTransformer):
    txt_files = list(subdir.glob("*.txt"))
    if not txt_files:
        print(f"  [skip] No .txt files in {subdir.name}")
        return

    all_chunks = []
    for txt_file in sorted(txt_files):
        text = txt_file.read_text(encoding="utf-8").strip()
        if not text:
            continue
        chunks = chunk_text(text, source=txt_file.stem)
        all_chunks.extend(chunks)
        print(f"  {txt_file.name}: {len(chunks)} chunks")

    if not all_chunks:
        return

    texts = [c["text"] for c in all_chunks]
    print(f"  Embedding {len(texts)} chunks...")
    embeddings = model.encode(texts, show_progress_bar=True, normalize_embeddings=False)

    np.save(str(subdir / "embeddings.npy"), embeddings)
    with open(subdir / "chunks.json", "w", encoding="utf-8") as f:
        json.dump(all_chunks, f, indent=2, ensure_ascii=False)

    print(f"  Saved embeddings.npy + chunks.json to {subdir}\n")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--subdir", default=None, help="Only embed a specific subfolder")
    args = parser.parse_args()

    print(f"Loading embedding model: {EMBED_MODEL}")
    model = SentenceTransformer(EMBED_MODEL)

    kdir = Path(KNOWLEDGE_DIR)
    if args.subdir:
        subdirs = [kdir / args.subdir]
    else:
        subdirs = [d for d in kdir.iterdir() if d.is_dir()]

    for subdir in subdirs:
        print(f"\n── {subdir.name} ──")
        embed_subdir(subdir, model)

    print("Done. Restart the server or call /reload-knowledge to hot-reload.")


if __name__ == "__main__":
    main()
