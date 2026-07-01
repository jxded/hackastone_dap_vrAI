"""
academic_search.py — OpenAlex API wrapper for ARIA's agentic orchestrator.

OpenAlex is a fully open, keyless academic search index (200M+ works).
No shared rate limit — each IP gets its own generous allowance.
Docs: https://docs.openalex.org/
"""

import re
import httpx

_BASE_URL = "https://api.openalex.org"
_TIMEOUT  = 10.0


def _reconstruct_abstract(inverted_index: dict | None) -> str:
    """OpenAlex stores abstracts as {word: [positions]} for copyright reasons."""
    if not inverted_index:
        return ""
    pairs = [(pos, word) for word, positions in inverted_index.items() for pos in positions]
    pairs.sort()
    return " ".join(word for _, word in pairs)


async def search_papers(query: str, limit: int = 3) -> dict:
    """
    Search OpenAlex for academic papers relevant to the query.

    Returns:
        {
            "papers": [
                {
                    "title": "...",
                    "authors": ["Author A", "Author B"],
                    "url": "https://...",
                    "abstract": "...",
                    "year": 2024,
                    "citation_count": 42,
                    "doi": "10.1234/..."
                },
                ...
            ],
            "total_results": 150,
            "query_used": "keyhole porosity LPBF laser power"
        }
    """
    try:
        # OpenAlex uses Lucene query syntax. The default 'search' parameter does not support
        # wildcards (*, ?) and will throw an HTTP 400 if they are present.
        # We strip them out to prevent crashes when the user's utterance contains question marks.
        safe_query = re.sub(r'[?*~^()\[\]{}":]', '', query).strip()
        if not safe_query:
            return {"papers": [], "total_results": 0, "query_used": query}

        async with httpx.AsyncClient(timeout=_TIMEOUT) as client:
            response = await client.get(
                f"{_BASE_URL}/works",
                params={
                    "search":    safe_query,
                    "per-page":  limit,
                    "select":    "title,authorships,publication_year,cited_by_count,doi,abstract_inverted_index,primary_location",
                    "sort":      "cited_by_count:desc",
                },
            )
            response.raise_for_status()
            data = response.json()

            papers = []
            for work in data.get("results", []):
                authors = [
                    a["author"]["display_name"]
                    for a in work.get("authorships", [])
                    if a.get("author", {}).get("display_name")
                ]

                doi_raw = work.get("doi") or ""
                doi = doi_raw.replace("https://doi.org/", "").replace("http://doi.org/", "")
                url = (
                    work.get("primary_location", {}).get("landing_page_url")
                    or doi_raw
                    or ""
                )

                abstract = _reconstruct_abstract(work.get("abstract_inverted_index"))

                papers.append({
                    "title":          work.get("title") or "Untitled",
                    "authors":        authors,
                    "url":            url,
                    "abstract":       abstract[:500],
                    "year":           work.get("publication_year"),
                    "citation_count": work.get("cited_by_count", 0),
                    "doi":            doi,
                })

            return {
                "papers":        papers,
                "total_results": data.get("meta", {}).get("count", 0),
                "query_used":    query,
            }

    except httpx.TimeoutException:
        print(f"[academic_search] Timeout for: {query!r}")
        return {"papers": [], "total_results": 0, "query_used": query, "error": "timeout"}
    except httpx.HTTPStatusError as e:
        print(f"[academic_search] HTTP {e.response.status_code} for: {query!r}")
        return {"papers": [], "total_results": 0, "query_used": query, "error": str(e)}
    except Exception as e:
        print(f"[academic_search] Unexpected error: {e}")
        return {"papers": [], "total_results": 0, "query_used": query, "error": str(e)}


def format_papers_for_prompt(result: dict) -> str:
    papers = result.get("papers", [])
    if not papers:
        return ""

    lines = ["--- ACADEMIC LITERATURE ---"]
    for i, paper in enumerate(papers, 1):
        authors_str = ", ".join(paper["authors"][:3])
        if len(paper["authors"]) > 3:
            authors_str += " et al."
        year       = f" ({paper['year']})" if paper.get("year") else ""
        cite_count = f" [Cited {paper['citation_count']}x]" if paper.get("citation_count") else ""

        lines.append(f"[{i}] {paper['title']}{year}{cite_count}")
        lines.append(f"    Authors: {authors_str}")
        if paper.get("abstract"):
            lines.append(f"    Abstract: {paper['abstract'][:200]}...")
        if paper.get("url"):
            lines.append(f"    URL: {paper['url']}")
    lines.append("--- END LITERATURE ---")
    return "\n".join(lines)


def papers_to_sources(result: dict) -> list[dict]:
    sources = []
    for paper in result.get("papers", [])[:3]:
        authors_str = ", ".join(paper["authors"][:2])
        if len(paper["authors"]) > 2:
            authors_str += " et al."
        year = f" ({paper['year']})" if paper.get("year") else ""

        sources.append({
            "title":     paper["title"],
            "origin":    "scholar",
            "reference": f"{authors_str}{year}",
            "url":       paper.get("url", ""),
        })
    return sources
