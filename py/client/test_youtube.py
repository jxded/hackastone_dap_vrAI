import argparse
import requests
import json
import sys

def main():
    parser = argparse.ArgumentParser(description="Test ARIA's YouTube Search and Segment Extraction Endpoint")
    parser.add_argument("--query", type=str, default="how to load powder in Aconity3D",
                        help="The search query for YouTube (default: 'how to load powder in Aconity3D')")
    parser.add_argument("--mode", type=str, choices=["serp", "transcript", "multimodal"], default="transcript",
                        help="The analysis mode: 'serp' (metadata-only), 'transcript' (text-based), or 'multimodal' (visual pivot) (default: 'transcript')")
    parser.add_argument("--force-multimodal", action="store_true",
                        help="For multimodal mode, run the two-stage filter (downloads only the targeted segment and uploads to Gemini) instead of transcript simulation")
    parser.add_argument("--host", type=str, default="http://localhost:8000",
                        help="The server host address (default: http://localhost:8000)")
    
    args = parser.parse_args()
    
    url = f"{args.host}/youtube_search"
    payload = {
        "query": args.query,
        "mode": args.mode,
        "force_multimodal": args.force_multimodal
    }
    
    print(f"Sending request to {url}...")
    print(f"Payload: {json.dumps(payload, indent=2)}")
    print("-" * 50)
    
    try:
        response = requests.post(url, json=payload, timeout=120)
        if response.status_code == 200:
            result = response.json()
            print("SUCCESS! Response received:")
            print(json.dumps(result, indent=2))
            print("-" * 50)
            
            # Print a neat summary for the user
            print(f"Video Title: {result.get('title')}")
            print(f"Video URL  : {result.get('video_url')}")
            print(f"Segment    : {result.get('start_timestamp')}s to {result.get('end_timestamp')}s")
            print(f"Mode Used  : {result.get('mode_used')}")
            print(f"Summary    : {result.get('summary')}")
            print(f"Rationale  : {result.get('explanation')}")
            print("-" * 50)
            
            # Show a sample Unity C# copy-paste structure
            print("\n[Unity tip] You can open this video segment in a browser or webview with:")
            start = result.get('start_timestamp', 0)
            url_with_time = f"{result.get('video_url')}&t={start}s"
            print(f"Application.OpenURL(\"{url_with_time}\");")
            
        else:
            print(f"Error {response.status_code}: {response.text}", file=sys.stderr)
    except requests.exceptions.ConnectionError:
        print(f"Connection Error: Is the FastAPI server running on {args.host}?", file=sys.stderr)
    except Exception as e:
        print(f"Failed to execute test: {e}", file=sys.stderr)

if __name__ == "__main__":
    main()
