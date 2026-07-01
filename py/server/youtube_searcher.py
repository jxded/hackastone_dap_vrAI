import os
import re
import json
import asyncio
import subprocess
import tempfile
import random
import urllib.request
import urllib.parse
from typing import Optional

# Safe imports for optional packages
try:
    from google import genai
    HAS_GEMINI_SDK = True
except ImportError:
    HAS_GEMINI_SDK = False

try:
    from youtube_transcript_api import YouTubeTranscriptApi
    HAS_TRANSCRIPT_SDK = True
except ImportError:
    HAS_TRANSCRIPT_SDK = False

import sys
import shutil

# Import configuration
from server.config import GROQ_API_KEY, GEMINI_API_KEY, GEMINI_MODEL

HAS_GEMINI = HAS_GEMINI_SDK and GEMINI_API_KEY.strip() != ""




# ── YouTube Scraper (Robust & Cache-Bypassing) ───────────────────────────────

def scrape_youtube_videos(query: str) -> list[dict]:
    """
    Scrapes YouTube search results for the given query without needing an API key.
    Uses randomized User-Agents and query parameter noise to bypass caching and bot-blocking.
    """
    print(f"[youtube_searcher] Scraping YouTube for query: {query!r}")
    encoded_query = urllib.parse.quote(query)
    
    # Add a random parameter to the URL to bypass intermediate caches/CDN caching
    cache_bypass = random.randint(10000, 99999)
    # CRITICAL: Removed &pbj=1 because it requires complex AJAX headers and causes 400 errors.
    # We load the standard clean HTML search results page.
    url = f"https://www.youtube.com/results?search_query={encoded_query}&cb={cache_bypass}"
    
    user_agents = [
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/115.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/116.0.0.0 Safari/537.36",
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:109.0) Gecko/20100101 Firefox/115.0"
    ]
    
    headers = {
        "User-Agent": random.choice(user_agents),
        "Accept-Language": "en-US,en;q=0.9",
        "Cache-Control": "no-cache",
        "Pragma": "no-cache"
    }
    
    try:
        req = urllib.request.Request(url, headers=headers)
        with urllib.request.urlopen(req, timeout=10) as response:
            html = response.read().decode("utf-8")
            
        # YouTube embeds its search data in a JS variable called ytInitialData
        match = re.search(r"ytInitialData\s*=\s*({.+?});", html)
        if not match:
            # Fallback regex for video IDs if JSON parsing fails
            vids = re.findall(r"\"videoId\":\"([a-zA-Z0-9_-]{11})\"", html)
            seen = set()
            vids = [v for v in vids if not (v in seen or seen.add(v))]
            results = []
            for vid in vids[:5]:
                results.append({
                    "video_id": vid,
                    "video_url": f"https://www.youtube.com/watch?v={vid}",
                    "title": f"YouTube Video {vid}",
                    "description": "No description available (fallback scraping).",
                    "duration_seconds": 300,
                    "channel": "YouTube"
                })
            return results
            
        yt_data = json.loads(match.group(1))
        videos = []
        
        try:
            # Parse standard ytInitialData search layout
            contents = yt_data["contents"]["twoColumnSearchResultsRenderer"]["primaryContents"]["sectionListRenderer"]["contents"]
            for content in contents:
                if "itemSectionRenderer" in content:
                    item_contents = content["itemSectionRenderer"]["contents"]
                    for item in item_contents:
                        if "videoRenderer" in item:
                            video_renderer = item["videoRenderer"]
                            video_id = video_renderer["videoId"]
                            
                            # Get Title
                            title = ""
                            if "title" in video_renderer and "runs" in video_renderer["title"]:
                                title = "".join([run["text"] for run in video_renderer["title"]["runs"]])
                                
                            # Get Description Snippet
                            description = ""
                            if "detailedMetadataSnippets" in video_renderer:
                                snippets = video_renderer["detailedMetadataSnippets"]
                                if snippets and "snippetText" in snippets[0] and "runs" in snippets[0]["snippetText"]:
                                    description = "".join([run["text"] for run in snippets[0]["snippetText"]["runs"]])
                            elif "descriptionSnippet" in video_renderer and "runs" in video_renderer["descriptionSnippet"]:
                                description = "".join([run["text"] for run in video_renderer["descriptionSnippet"]["runs"]])
                                
                            # Get Duration
                            duration_seconds = 0
                            if "lengthText" in video_renderer and "simpleText" in video_renderer["lengthText"]:
                                duration_str = video_renderer["lengthText"]["simpleText"]
                                try:
                                    parts = list(map(int, duration_str.split(":")))
                                    if len(parts) == 2:  # mm:ss
                                        duration_seconds = parts[0] * 60 + parts[1]
                                    elif len(parts) == 3:  # hh:mm:ss
                                        duration_seconds = parts[0] * 3600 + parts[1] * 60 + parts[2]
                                except Exception:
                                    duration_seconds = 300
                                    
                            # Get Channel
                            channel = ""
                            if "ownerText" in video_renderer and "runs" in video_renderer["ownerText"]:
                                channel = video_renderer["ownerText"]["runs"][0]["text"]
                                
                            videos.append({
                                "video_id": video_id,
                                "video_url": f"https://www.youtube.com/watch?v={video_id}",
                                "title": title,
                                "description": description,
                                "duration_seconds": duration_seconds,
                                "channel": channel
                            })
        except Exception as e:
            print(f"[youtube_searcher] Error parsing ytInitialData contents: {e}")
            
        # If parsing failed but we got some raw text, try the regex as a fallback
        if not videos:
            vids = re.findall(r"\"videoId\":\"([a-zA-Z0-9_-]{11})\"", html)
            seen = set()
            vids = [v for v in vids if not (v in seen or seen.add(v))]
            for vid in vids[:5]:
                videos.append({
                    "video_id": vid,
                    "video_url": f"https://www.youtube.com/watch?v={vid}",
                    "title": f"YouTube Video {vid}",
                    "description": "No description available (fallback scraping).",
                    "duration_seconds": 300,
                    "channel": "YouTube"
                })
                
        print(f"[youtube_searcher] Scraped {len(videos)} videos successfully")
        return videos
    except Exception as e:
        print(f"[youtube_searcher] Error scraping YouTube: {e}")
        return []


# ── Transcript Checkers ──────────────────────────────────────────────────────

def is_transcript_available(video_id: str) -> bool:
    """
    Quickly checks if a transcript is available for a given YouTube video ID.
    """
    if not HAS_TRANSCRIPT_SDK:
        return False
    try:
        YouTubeTranscriptApi().list(video_id)
        return True
    except Exception:
        return False

async def check_transcripts_parallel(video_ids: list[str]) -> list[bool]:
    """
    Performs parallel transcript checks on multiple video IDs to minimize latency.
    """
    tasks = [asyncio.to_thread(is_transcript_available, vid) for vid in video_ids]
    return list(await asyncio.gather(*tasks))


# ── Transcript Fetcher ───────────────────────────────────────────────────────

def fetch_video_transcript(video_id: str) -> str:
    """
    Retrieves the transcript for a given YouTube video ID.
    Returns a single string with formatted timestamps [MM:SS] or an empty string on error.
    """
    if not HAS_TRANSCRIPT_SDK:
        print("[youtube_searcher] youtube-transcript-api is not installed")
        return ""
        
    print(f"[youtube_searcher] Fetching transcript for video ID: {video_id}")
    try:
        transcript_list = YouTubeTranscriptApi().list(video_id)
        # Try English first (manually created, then generated)
        try:
            transcript = transcript_list.find_manually_created_transcript(['en'])
        except Exception:
            try:
                transcript = transcript_list.find_generated_transcript(['en'])
            except Exception:
                # Get whatever is available
                transcript = next(iter(transcript_list._manually_created_transcripts.values()))
                
        data = transcript.fetch()
        
        # Format transcript lines with timestamps
        formatted_lines = []
        for entry in data:
            start = entry.start
            minutes = int(start // 60)
            seconds = int(start % 60)
            timestamp_str = f"[{minutes:02d}:{seconds:02d}]"
            formatted_lines.append(f"{timestamp_str} {entry.text}")
            
        return "\n".join(formatted_lines)
    except Exception as e:
        print(f"[youtube_searcher] Error fetching transcript for {video_id}: {e}")
        return ""


# ── LLM Client (Gemini with Groq Fallback) ────────────────────────────────────

async def call_llm_structured(prompt: str, system_instruction: Optional[str] = None) -> dict:
    """
    Calls Gemini (if key is available) or Groq (fallback) to return a structured JSON dict.
    Ensures output is valid JSON.
    """
    if HAS_GEMINI:
        print("[youtube_searcher] Using Gemini 3.x-flash-lite for structured analysis")
        try:
            client = genai.Client(api_key=GEMINI_API_KEY)
            
            config = {"response_mime_type": "application/json"}
            if system_instruction:
                config["system_instruction"] = system_instruction
                
            # Run in thread pool since genai call is blocking
            response = await asyncio.to_thread(
                client.models.generate_content,
                model=GEMINI_MODEL,
                contents=prompt,
                config=config
            )
            
            # Parse response JSON
            res_text = response.text.strip()
            return json.loads(res_text)
        except Exception as e:
            print(f"[youtube_searcher] Gemini API call failed: {e}. Falling back to Groq.")
            # Fall back to Groq below
            
    # Groq Fallback
    if GROQ_API_KEY.strip() != "":
        print("[youtube_searcher] Using Groq (llama-3.3-70b-versatile) for structured analysis")
        try:
            from groq import AsyncGroq
            groq_client = AsyncGroq(api_key=GROQ_API_KEY)
            
            messages = []
            if system_instruction:
                messages.append({"role": "system", "content": system_instruction})
            messages.append({"role": "user", "content": prompt})
            
            response = await groq_client.chat.completions.create(
                model="llama-3.3-70b-versatile",
                messages=messages,
                response_format={"type": "json_object"},
                temperature=0.2
            )
            
            res_text = response.choices[0].message.content.strip()
            return json.loads(res_text)
        except Exception as e:
            print(f"[youtube_searcher] Groq Fallback failed: {e}")
    
    # Ultimate hardcoded fallback if everything fails
    print("[youtube_searcher] All LLM APIs failed. Returning hardcoded placeholder.")
    return {
        "title": "Tutorial Segment",
        "summary": "This segment provides a detailed guide on the requested topic.",
        "start_timestamp": 10,
        "end_timestamp": 90,
        "explanation": "Returned fallback placeholder due to LLM API errors."
    }


# ── True Multimodal Analysis via Gemini File API (Two-Stage targeted slice) ──

def run_true_multimodal_analysis(video_url: str, query: str, start_time: int, end_time: int) -> dict:
    """
    Synchronous function to download a specific targeted segment using yt-dlp,
    upload it to Gemini File API, and run visual analysis.
    This saves massive token cost and network bandwidth!
    """
    if not HAS_GEMINI_SDK or not GEMINI_API_KEY.strip():
        raise RuntimeError("Gemini API key or SDK is not available for true multimodal analysis.")
        
    client = genai.Client(api_key=GEMINI_API_KEY)
    
    # Dynamically locate yt-dlp in the virtual environment or system PATH
    python_bin_dir = os.path.dirname(sys.executable)
    yt_dlp_path = os.path.join(python_bin_dir, "yt-dlp")
    if not os.path.exists(yt_dlp_path):
        yt_dlp_path = shutil.which("yt-dlp") or "yt-dlp"
        
    with tempfile.TemporaryDirectory() as temp_dir:
        output_template = os.path.join(temp_dir, "video.%(ext)s")
        
        # Download ONLY the targeted section (e.g. from start_time to end_time) at lowest resolution.
        # We request worstvideo to get a silent, extremely tiny 144p/240p MP4 (usually < 1 MB).
        # This completely avoids downloading heavy audio tracks and removes any ffmpeg merge requirement.
        cmd = [
            yt_dlp_path,
            "-f", "worstvideo[ext=mp4]/worst[ext=mp4]",
            "--download-sections", f"*{start_time}-{end_time}",
            "-o", output_template,
            video_url
        ]
        
        print(f"[youtube_searcher] Two-Stage Downloader: downloading segment {start_time}s - {end_time}s")
        res = subprocess.run(cmd, capture_output=True, text=True, timeout=90)
        if res.returncode != 0:
            raise RuntimeError(f"yt-dlp failed: {res.stderr}")
            
        downloaded_files = [f for f in os.listdir(temp_dir) if f.startswith("video")]
        if not downloaded_files:
            raise RuntimeError("yt-dlp succeeded but video file was not found")
            
        video_path = os.path.join(temp_dir, downloaded_files[0])
        file_size = os.path.getsize(video_path)
        print(f"[youtube_searcher] Targeted clip downloaded: {video_path} ({file_size / 1024 / 1024:.2f} MB)")
        
        # Upload to Gemini File API
        print("[youtube_searcher] Uploading targeted clip to Gemini File API...")
        video_file = client.files.upload(file=video_path)
        print(f"[youtube_searcher] Upload complete. State: {video_file.state.name}")
        
        # Wait for file processing
        import time
        retries = 0
        while video_file.state.name == "PROCESSING" and retries < 20:
            time.sleep(2)
            video_file = client.files.get(name=video_file.name)
            print(f"[youtube_searcher] File processing state: {video_file.state.name}")
            retries += 1
            
        if video_file.state.name != "ACTIVE":
            raise RuntimeError(f"Gemini video file processing failed/timed out: {video_file.state.name}")
            
        # Call Gemini 2.5 Flash
        duration = end_time - start_time
        prompt = f"""
        This video clip is a cropped segment of length {duration} seconds.
        Analyze this clip and find the most relevant sub-segment (start and end timestamps in seconds, 
        relative to the beginning of this clip, where 0 is the start of the clip) that teaches or shows: "{query}".
        
        Look specifically for the "Visual Pivot"—the point in this clip where it shifts from talking/introductions
        to a helpful animation, diagram, screen recording, or physical demonstration of the task.
        
        Provide the output in the following JSON format:
        {{
            "title": "Title of the video segment",
            "summary": "Detailed summary of what is visually and verbally explained in this segment",
            "start_timestamp": 0,
            "end_timestamp": 30,
            "explanation": "Why this segment was selected, focusing on the visual pivot and instructional density"
        }}
        
        Ensure start_timestamp and end_timestamp are integers between 0 and {duration}.
        Return ONLY the JSON object. Do not include markdown wraps like ```json.
        """
        
        print("[youtube_searcher] Analyzing targeted video clip with Gemini...")
        response = client.models.generate_content(
            model=GEMINI_MODEL,
            contents=[video_file, prompt]
        )
        
        # Clean up file from Gemini cloud
        try:
            client.files.delete(name=video_file.name)
            print("[youtube_searcher] Cleaned up file from Gemini cloud storage")
        except Exception as e:
            print(f"[youtube_searcher] Error cleaning up cloud file: {e}")
            
        res_text = response.text.strip()
        # Strip markdown wrapper if present
        if res_text.startswith("```json"):
            res_text = res_text.split("```json")[1].split("```")[0].strip()
        elif res_text.startswith("```"):
            res_text = res_text.split("```")[1].split("```")[0].strip()
            
        return json.loads(res_text)


# ── Main Orchestration (Agentic Video Router + Two-Stage Filter) ──────────────

async def _route_best_video(query: str, mode: str, candidates: list[dict], is_visual_query: bool) -> dict:
    """
    Agentic Video Router (LLM Selection): The LLM reviews all candidates,
    compares relevance to the query, and filters by transcript availability.
    """
    system_instruction = (
        "You are an expert Educational Video Router. Your job is to select the single best video "
        "from a list of YouTube search results that most accurately matches a query, prioritizing "
        "videos that have transcripts available if the user requested transcript or multimodal analysis."
    )
    
    visual_guideline = ""
    if is_visual_query:
        visual_guideline = (
            "\nCRITICAL: The student is specifically looking for an active visual (e.g., 'animation', 'simulation', 'demo', or 'footage'). "
            "You MUST heavily prioritize short videos (e.g., under 1-3 minutes) that directly show the animation/visual, "
            "rather than long 10-minute explainers, lectures, or tutorials. A short, direct animation clip is vastly superior."
        )

    routing_prompt = f"""
    Search Query: "{query}"
    Requested Analysis Mode: "{mode}"
    {visual_guideline}
    
    Here are the top candidates found on YouTube:
    {json.dumps(candidates, indent=2)}
    
    Your task:
    1. Select the single best video that is highly relevant to the query.
    2. Crucially, if the Requested Analysis Mode is 'transcript' or 'multimodal', you MUST prioritize a video where 'has_transcript' is true. Only select a video with 'has_transcript': false if there is absolutely no other option, or if that video is vastly superior in relevance (e.g., has the exact term in the title, whereas the transcript-enabled ones are off-topic).
    3. Make sure to distinguish between similar technical terms. For example, if the query is "lpbf" (Laser Powder Bed Fusion), look for metal 3D printing or LPBF/SLM, and avoid generic SLS (Selective Laser Sintering) plastic printing if a better match is available.
    
    Respond with this exact JSON structure:
    {{
        "selected_video_id": "the 11-char video ID of your choice",
        "rationale": "Detailed explanation of why you selected this video over the other candidates, discussing relevance and transcript availability."
    }}
    """
    
    try:
        routing_decision = await call_llm_structured(routing_prompt, system_instruction)
        selected_id = routing_decision.get("selected_video_id")
        matched = next((v for v in candidates if v["video_id"] == selected_id), None)
        if matched:
            print(f"[youtube_searcher] Agentic Router selected: '{matched['title']}' (ID: {selected_id})")
            print(f"[youtube_searcher] Router Rationale: {routing_decision.get('rationale')}")
            return matched
    except Exception as e:
        print(f"[youtube_searcher] Agentic Video Routing failed: {e}. Defaulting to first candidate.")
    
    return candidates[0]


async def _extract_serp(video_url: str, video_title: str, video_desc: str, video_duration: int, query: str) -> dict:
    """
    Extracts the best segment based on video metadata (title, description).
    """
    print(f"[youtube_searcher] Executing SERP extraction on: '{video_title}'")
    system_instruction = "You are a video metadata summarizer. You determine the best segment of a video based ONLY on the title and description."
    prompt = f"""
    Analyze this video's metadata to find the segment (start and end in seconds) most relevant to: "{query}".
    
    Video Title: "{video_title}"
    Video Description: "{video_desc}"
    Video Duration: {video_duration} seconds
    
    If the description lists timestamps (e.g. "1:30 - How to load"), use those to extract the start and end.
    Otherwise, estimate the best segment (default to start=0, end={video_duration} or a reasonable segment if the description gives clues).
    
    Respond with this JSON structure:
    {{
        "title": "Title of the relevant segment",
        "summary": "Summary of what this segment teaches",
        "start_timestamp": 0,
        "end_timestamp": 120,
        "explanation": "Why this segment was selected from the description"
    }}
    """
    try:
        analysis = await call_llm_structured(prompt, system_instruction)
        return {
            "video_url": video_url,
            "title": video_title,
            "summary": analysis.get("summary", f"A video tutorial explaining {query}."),
            "start_timestamp": int(analysis.get("start_timestamp", 0)),
            "end_timestamp": int(analysis.get("end_timestamp", video_duration)),
            "mode_used": "serp",
            "explanation": analysis.get("explanation", "Extracted using title and description analysis.")
        }
    except Exception as e:
        print(f"[youtube_searcher] SERP LLM call failed: {e}")
        return {
            "video_url": video_url,
            "title": video_title,
            "summary": f"Video tutorial: {video_title}",
            "start_timestamp": 0,
            "end_timestamp": video_duration,
            "mode_used": "serp",
            "explanation": "Fell back to full video due to metadata extraction failure."
        }


async def _extract_transcript(video_url: str, video_title: str, video_desc: str, video_duration: int, video_id: str, query: str) -> dict:
    """
    Extracts the best segment using the video transcript text.
    Falls back directly to SERP extraction on the SAME video if transcripts are unavailable.
    """
    print(f"[youtube_searcher] Executing Transcript extraction on: '{video_title}'")
    transcript_text = await asyncio.to_thread(fetch_video_transcript, video_id)
    
    if not transcript_text:
        print("[youtube_searcher] Transcript not available. Falling back directly to SERP extraction.")
        return await _extract_serp(video_url, video_title, video_desc, video_duration, query)
        
    system_instruction = "You are an expert training assistant. You analyze video transcripts to locate the most high-value segment for a specific query."
    prompt = f"""
    Analyze the following video transcript to find the best, most educationally dense segment 
    (start and end in seconds) that teaches: "{query}".
    
    Video Title: "{video_title}"
    Video Description: "{video_desc}"
    Video Duration: {video_duration} seconds
    
    Transcript (with timestamps [MM:SS]):
    {transcript_text[:12000]}
    
    Locate the specific timestamps in the transcript where the topic is explained. Convert the [MM:SS] timestamps to absolute seconds.
    
    Respond with this JSON structure:
    {{
        "title": "Title of the segment",
        "summary": "Summary of what is taught in this segment",
        "start_timestamp": 45,
        "end_timestamp": 150,
        "explanation": "Why this segment was selected, citing the transcript timestamps"
    }}
    """
    try:
        analysis = await call_llm_structured(prompt, system_instruction)
        return {
            "video_url": video_url,
            "title": video_title,
            "summary": analysis.get("summary", f"Transcript segment explaining {query}."),
            "start_timestamp": int(analysis.get("start_timestamp", 0)),
            "end_timestamp": int(analysis.get("end_timestamp", video_duration)),
            "mode_used": "transcript",
            "explanation": analysis.get("explanation", "Extracted using transcript time-matching.")
        }
    except Exception as e:
        print(f"[youtube_searcher] Transcript LLM call failed: {e}. Falling back directly to SERP.")
        return await _extract_serp(video_url, video_title, video_desc, video_duration, query)


async def _extract_multimodal(video_url: str, video_title: str, video_desc: str, video_duration: int, video_id: str, query: str, force_multimodal: bool) -> dict:
    """
    Extracts the best segment using multimodal (visual pivot) analysis.
    If force_multimodal is True, runs two-stage segment cropping and Gemini upload.
    Otherwise, runs Virtual Multimodal (transcript-cues visual pivot) for fast responses (< 2s).
    """
    print(f"[youtube_searcher] Executing Multimodal extraction on: '{video_title}'")
    
    if force_multimodal and HAS_GEMINI:
        print("[youtube_searcher] Running TWO-STAGE Multimodal analysis...")
        try:
            # Stage 1: Run transcript extraction directly on this video to narrow down bounds
            print("[youtube_searcher] [Stage 1] Narrowing down segment using transcript...")
            stage1_res = await _extract_transcript(video_url, video_title, video_desc, video_duration, video_id, query)
            
            start_t = stage1_res.get("start_timestamp", 0)
            end_t = stage1_res.get("end_timestamp", video_duration)
            
            # Cap at 3 minutes to keep download under 1 MB
            if end_t <= start_t:
                end_t = min(start_t + 60, video_duration)
            if end_t - start_t > 180:
                print(f"[youtube_searcher] Segment is too wide ({end_t - start_t}s). Capping to 180s.")
                end_t = start_t + 180
                
            print(f"[youtube_searcher] [Stage 1] Narrowed search window to: {start_t}s - {end_t}s")
            
            # Stage 2: Download and upload ONLY this segment
            print(f"[youtube_searcher] [Stage 2] Downloading and analyzing segment {start_t}s - {end_t}s...")
            analysis = await asyncio.to_thread(
                run_true_multimodal_analysis, video_url, query, start_t, end_t
            )
            
            # Offset relative timestamps back to absolute seconds
            clip_start = analysis.get("start_timestamp", 0)
            clip_end = analysis.get("end_timestamp", end_t - start_t)
            
            absolute_start = start_t + clip_start
            absolute_end = start_t + clip_end
            
            print(f"[youtube_searcher] [Stage 2] Gemini refined segment to: {absolute_start}s - {absolute_end}s")
            
            return {
                "video_url": video_url,
                "title": video_title,
                "summary": analysis.get("summary", stage1_res.get("summary")),
                "start_timestamp": int(absolute_start),
                "end_timestamp": int(absolute_end),
                "mode_used": "multimodal (true, two-stage)",
                "explanation": (
                    f"Stage 1 (Transcript) narrowed clip to {start_t}s-{end_t}s. "
                    f"Stage 2 (Gemini Multimodal) identified the precise visual pivot at absolute {absolute_start}s-{absolute_end}s. "
                    f"Gemini rationale: {analysis.get('explanation', '')}"
                )
            }
        except Exception as e:
            print(f"[youtube_searcher] Two-stage multimodal analysis failed: {e}. Falling back to virtual multimodal.")
            
    # Virtual Multimodal
    print("[youtube_searcher] Running VIRTUAL Multimodal analysis (Transcript Visual Pivot)...")
    transcript_text = await asyncio.to_thread(fetch_video_transcript, video_id)
    
    if not transcript_text:
        print("[youtube_searcher] Transcript not available for virtual multimodal. Falling back directly to SERP.")
        return await _extract_serp(video_url, video_title, video_desc, video_duration, query)
        
    system_instruction = (
        "You are a Visual Cognitive Trainer. Your job is to analyze video transcripts to identify the "
        "precise 'Visual Pivot'—the moment the video transitions from a talking-head intro to an active "
        "visual demonstration, animation, diagram, or screen recording."
    )
    prompt = f"""
    Analyze the transcript of the video "{video_title}" to find the most relevant segment for "{query}".
    
    You must look specifically for the "Visual Pivot"—where the presenter references active visuals. 
    Identify verbal cues in the transcript like:
    - "As you can see here..."
    - "Look at this animation..."
    - "I've put together a diagram..."
    - "Let me show you on the machine..."
    - "Notice this part..."
    
    Use these cues to find the start and end of the visual segment. Convert the [MM:SS] timestamps to absolute seconds.
    
    Video Title: "{video_title}"
    Video Description: "{video_desc}"
    Video Duration: {video_duration} seconds
    
    Transcript:
    {transcript_text[:12000]}
    
    Respond with this JSON structure:
    {{
        "title": "Title of the visual demonstration segment",
        "summary": "Summary of what is visually and verbally explained in this segment",
        "start_timestamp": 45,
        "end_timestamp": 120,
        "explanation": "Identify the visual pivot verbal cues (e.g. 'Look at this animation' at [01:15]) and why this segment has the highest instructional density."
    }}
    """
    try:
        analysis = await call_llm_structured(prompt, system_instruction)
        return {
            "video_url": video_url,
            "title": video_title,
            "summary": analysis.get("summary", ""),
            "start_timestamp": int(analysis.get("start_timestamp", 0)),
            "end_timestamp": int(analysis.get("end_timestamp", video_duration)),
            "mode_used": "multimodal (virtual)",
            "explanation": analysis.get("explanation", "Extracted via transcript-cues visual pivot analysis.")
        }
    except Exception as e:
        print(f"[youtube_searcher] Virtual multimodal LLM call failed: {e}. Falling back directly to transcript.")
        return await _extract_transcript(video_url, video_title, video_desc, video_duration, video_id, query)


async def search_and_analyze_youtube(
    query: str, 
    mode: str = "transcript", 
    force_multimodal: bool = False
) -> dict:
    """
    Search YouTube for a query, find a relevant video, and analyze it.
    
    Optimized:
      1. Query Rationalization: Visual queries (animation/demo) automatically bypass
         transcript mode and use SERP/visual mode.
      2. Single-pass Search & Routing: Scrapes, checks transcripts, and calls the
         Agentic Video Router exactly ONCE.
      3. Separated Extraction: Evaluates the chosen mode directly on the selected video.
         If a mode fails, it falls back to a simpler extraction mode on the SAME video
         without repeating the search or routing stage.
    """
    # 1. Query Rationalization
    visual_keywords = ["animation", "demo", "demonstration", "simulation", "visual", "diagram", "footage"]
    query_lower = query.lower()
    is_visual_query = any(kw in query_lower for kw in visual_keywords)
    
    if is_visual_query and mode == "transcript":
        print(f"[youtube_searcher] Rationalization: Query '{query}' is visual. Overriding mode 'transcript' -> 'serp'")
        mode = "serp"
        
    # 2. Scrape YouTube (Exactly Once)
    raw_videos = await asyncio.to_thread(scrape_youtube_videos, query)
    
    if not raw_videos:
        print("[youtube_searcher] YouTube scraping failed completely. Returning fallback.")
        return {
            "video_url": "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            "title": "YouTube Search Failed",
            "summary": "Could not find any relevant videos for this search term.",
            "start_timestamp": 0,
            "end_timestamp": 10,
            "mode_used": mode,
            "explanation": "A fallback search result was returned because the scraping service failed."
        }
        
    candidates = raw_videos[:5]
    
    # 3. Check transcripts in parallel (Exactly Once)
    video_ids = [v["video_id"] for v in candidates]
    transcript_states = await check_transcripts_parallel(video_ids)
    for i, candidate in enumerate(candidates):
        candidate["has_transcript"] = transcript_states[i]
        
    print(f"[youtube_searcher] Candidates enriched: {[{v['title'][:25]: v['has_transcript']} for v in candidates]}")
    
    # 4. Agentic Routing (Exactly Once)
    selected_video = await _route_best_video(query, mode, candidates, is_visual_query)
    
    # Extract details
    video_url = selected_video["video_url"]
    video_id = selected_video["video_id"]
    video_title = selected_video["title"]
    video_desc = selected_video.get("description", "")
    video_duration = selected_video.get("duration_seconds", 300)
    
    # 5. Extract Segment (No search/routing recursion)
    if mode == "serp":
        return await _extract_serp(video_url, video_title, video_desc, video_duration, query)
    elif mode == "transcript":
        return await _extract_transcript(video_url, video_title, video_desc, video_duration, video_id, query)
    elif mode == "multimodal":
        return await _extract_multimodal(video_url, video_title, video_desc, video_duration, video_id, query, force_multimodal)

    else:
        return await _extract_transcript(video_url, video_title, video_desc, video_duration, video_id, query)
