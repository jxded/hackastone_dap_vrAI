using UnityEngine;
using UnityEngine.Video;
using System;
using System.Collections;
using TMPro;
// Ensure these namespaces are active once packages are imported
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;
using ARIAHelper;

public class PlaybackManager : MonoBehaviour
{
    [Header("Core Video Pipeline Components")]
    public VideoPlayer videoPlayer;
    public TMP_InputField urlInputField;

    [Header("UI Overlay")]
    [SerializeField] private VideoOverlayUI   overlayUI;
    [SerializeField] private RenderTexture    videoRenderTexture;  // assign VideoRT asset in Inspector

    [Header("Vuplex Failsafe Integration")]
    [SerializeField] private bool useVuplexFailsafe = false;
    // Drag your Vuplex Prefab into this slot in the inspector
    // public Vuplex.WebView.WebViewPrefab vuplexWebViewPrefab;

    private YoutubeClient youtubeClient;
    private float segmentStartTime = 0f;
    private float segmentEndTime = 0f;
    private bool isTrackingSegment = false;

    private void Awake()
    {
        youtubeClient = new YoutubeClient();
        if (videoPlayer == null) videoPlayer = GetComponent<VideoPlayer>();

        if (videoRenderTexture != null)
        {
            videoPlayer.renderMode    = VideoRenderMode.RenderTexture;
            videoPlayer.targetTexture = videoRenderTexture;
        }
    }

    private void Start()
    {
        videoPlayer.prepareCompleted += OnVideoPrepared;
    }

    // Call this via your agent event engine or UI button hook
    public void TriggerDynamicPlaybackBlock(string url, float startSec, float endSec, string title = "")
    {
        segmentStartTime  = startSec;
        segmentEndTime    = endSec;
        isTrackingSegment = false;

        // Force RenderTexture mode — without this, targetTexture is ignored and the
        // VideoPlayer renders directly to screen/mesh regardless of what texture is assigned.
        if (videoRenderTexture != null)
        {
            videoPlayer.renderMode    = VideoRenderMode.RenderTexture;
            videoPlayer.targetTexture = videoRenderTexture;
        }

        overlayUI?.OnPlaybackStarting(title, startSec, endSec);

        Debug.Log($"[PlaybackManager] Loading: {url}");
        StartCoroutine(ExtractLocalStreamCoroutine(url));
    }

    // UI Link Testing Button Target Hook
    public void TestButtonSubmit()
    {
        // Slices out a specific 15 second training video chunk block dynamically
        TriggerDynamicPlaybackBlock(urlInputField.text, 10f, 25f);
    }

    private IEnumerator ExtractLocalStreamCoroutine(string youtubeUrl)
    {
        string videoId = ExtractVideoId(youtubeUrl);
        if (string.IsNullOrEmpty(videoId))
        {
            Debug.LogError("[System] Invalid string payload. Aborting stream initialization.");
            ExecuteVuplexFailsafe(youtubeUrl);
            yield break;
        }

        // Run the async .NET task pipeline smoothly inside Unity's standard frame updates
        var videoTask = youtubeClient.Videos.GetAsync(videoId).AsTask();
        yield return new WaitUntil(() => videoTask.IsCompleted);

        if (videoTask.IsFaulted)
        {
            Debug.LogWarning("[System] Local scraper met string errors or restrictions. Tripping structural failsafe node.");
            ExecuteVuplexFailsafe(youtubeUrl);
            yield break;
        }

        var manifestTask = youtubeClient.Videos.Streams.GetManifestAsync(videoId).AsTask();
        yield return new WaitUntil(() => manifestTask.IsCompleted);

        if (manifestTask.IsFaulted)
        {
            Debug.LogWarning("[System] Streaming manifest block restricted by server. Diverting pipeline to webview.");
            ExecuteVuplexFailsafe(youtubeUrl);
            yield break;
        }

        try
        {
            // Select standard muxed video container holding native audio tracks simultaneously 
            var streamInfo = manifestTask.Result.GetMuxedStreams().GetWithHighestVideoQuality();
            if (streamInfo != null)
            {
                Debug.Log($"[System] Local stream verified: {streamInfo.Url}");
                videoPlayer.source = VideoSource.Url;
                videoPlayer.url = streamInfo.Url;
                videoPlayer.Prepare();
            }
            else
            {
                ExecuteVuplexFailsafe(youtubeUrl);
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[System] Stream wrapper parsing crashed: {ex.Message}");
            ExecuteVuplexFailsafe(youtubeUrl);
        }
    }

    private void OnVideoPrepared(VideoPlayer source)
    {
        source.time = segmentStartTime;
        source.Play();
        isTrackingSegment = true;
        overlayUI?.OnVideoPrepared();
        StartCoroutine(MonitorPlaybackWindowState());
    }

    private IEnumerator MonitorPlaybackWindowState()
    {
        while (isTrackingSegment && videoPlayer.isPlaying)
        {
            if (videoPlayer.time >= segmentEndTime)
            {
                Debug.Log("[System] Segment target time matrix crossed. Stopping playback engine loop.");
                videoPlayer.Stop();
                isTrackingSegment = false;
                yield break;
            }
            yield return new WaitForSeconds(0.1f);
        }
    }

    private void ExecuteVuplexFailsafe(string rawUrl)
    {
        string videoId = ExtractVideoId(rawUrl);
        Debug.LogWarning($"[Failsafe Triggered] Diverting to embedded execution environment for ID: {videoId}");

        // Format parameters straight into YouTube's specialized embedded player rules
        string embedUrl = $"https://youtube.com{videoId}?start={(int)segmentStartTime}&end={(int)segmentEndTime}&autoplay=1";
        
        if (useVuplexFailsafe)
        {
            videoPlayer.Stop(); // Kill native video player layer output
            
            /* 
            UNCOMMENT THIS ONCE VUPLEX ASSET PACKAGE IS BROUGHT INTO UNITY PROJECT
            vuplexWebViewPrefab.gameObject.SetActive(true);
            vuplexWebViewPrefab.WebView.LoadUrl(embedUrl);
            */
        //TODO the vuplex one is not needed at all right now. This is the least priority.
            Debug.Log($"[Vuplex] Webview successfully updated to follow timeline: {embedUrl}");
        }
        else
        {
            Debug.LogWarning($"[Notice] Vuplex asset is currently marked inactive or missing. URL to embed: {embedUrl}");
        }
    }

    private string ExtractVideoId(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        try
        {
            if (url.Contains("v=")) return url.Split(new string[] { "v=" }, StringSplitOptions.None)[1].Split('&')[0];
            if (url.Contains("youtu.be/")) return url.Split(new string[] { "youtu.be/" }, StringSplitOptions.None)[1].Split('?')[0];
            if (url.Contains("embed/")) return url.Split(new string[] { "embed/" }, StringSplitOptions.None)[1].Split('?')[0];
            return url; 
        }
        catch { return null; }
    }
}
