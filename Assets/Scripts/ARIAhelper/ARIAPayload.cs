// ─────────────────────────────────────────────────────────────────────────────
// ARIAPayload.cs — Data layer for the ARIA VR Teacher JSON contract.
//
// Pure C# [Serializable] classes with no MonoBehaviour dependency.
// Every field name matches the Python server's snake_case JSON keys exactly
// because Unity's JsonUtility uses field names as JSON keys.
//
// This file defines:
//   REQUEST  → ARIASensorPayload  (POST /ask body)
//   RESPONSE → ARIATeacherResponse (POST /ask return)
//   STT      → ARIASttResponse     (POST /stt return)
//
// Agent-ready: includes optional fields (sources, agent_directive) that the
// current RAG server does not send yet. They deserialize to null/empty safely.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace ARIAHelper
{
    // ── REQUEST: Sensor Payload ──────────────────────────────────────────────

    /// <summary>
    /// The complete sensor/telemetry payload sent to POST /ask.
    /// All fields are optional except session_id.
    /// </summary>
    [Serializable]
    public class ARIASensorPayload
    {
        public string session_id = "";
        public double timestamp;

        public string machine_state = "idle";
        public string session_mode  = "instructional";

        public string current_step = "";
        public int    step_index;
        public int    total_steps = 12;

        public ARIAGazeInfo          gaze;
        public float                 idle_seconds;
        public ARIAHazardInfo        hazard;
        public ARIARepeatedTouchInfo repeated_touches;
        public float                 head_rotation_variance;

        public string utterance      = "";
        public string trigger_reason = "DEFAULT";

        // JsonUtility cannot serialize List<T> at root level, but handles it
        // fine as a field on a [Serializable] class.
        public List<ARIAHistoryItem> history = new List<ARIAHistoryItem>();

        /// <summary>
        /// Set the Unix timestamp to the current time.
        /// </summary>
        public void StampNow()
        {
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        }
    }

    /// <summary>
    /// Gaze tracking data — which anchor the student is looking at and for how long.
    /// </summary>
    [Serializable]
    public class ARIAGazeInfo
    {
        // Named "object" in the JSON spec, but "object" is a C# keyword.
        // We use a custom serialization workaround in ARIAClient.
        [SerializeField]
        private string _object;

        public float dwell_seconds;
        public bool  is_hazard_object;

        /// <summary>The anchor name the student is gazing at, or null.</summary>
        public string objectName
        {
            get => _object;
            set => _object = value;
        }

        public string ToJsonFragment()
        {
            if (string.IsNullOrEmpty(_object)) return "null";
            string hazard = is_hazard_object ? "true" : "false";
            return "{\"object\":\""  + ARIAJsonSerializer.EscapeJson(_object) +
                   "\",\"dwell_seconds\":"  + dwell_seconds.ToString("F1", CultureInfo.InvariantCulture) +
                   ",\"is_hazard_object\":" + hazard + "}";
        }
    }

    /// <summary>
    /// Proximity hazard data — is the student near an active hazard zone?
    /// </summary>
    [Serializable]
    public class ARIAHazardInfo
    {
        public bool   near;
        public string zone = "";
        public float  distance_meters = 99f;

        public string ToJsonFragment()
        {
            string nearStr = near ? "true" : "false";
            string zoneStr = string.IsNullOrEmpty(zone)
                ? "null"
                : "\"" + ARIAJsonSerializer.EscapeJson(zone) + "\"";
            return "{\"near\":"  + nearStr +
                   ",\"zone\":"  + zoneStr +
                   ",\"distance_meters\":" + distance_meters.ToString("F2", CultureInfo.InvariantCulture) + "}";
        }
    }

    /// <summary>
    /// Repeated touch tracking — how many times the student touched the same anchor.
    /// </summary>
    [Serializable]
    public class ARIARepeatedTouchInfo
    {
        // Also uses "object" in JSON, same workaround as ARIAGazeInfo.
        [SerializeField]
        private string _object;

        public int count;

        public string objectName
        {
            get => _object;
            set => _object = value;
        }

        public string ToJsonFragment()
        {
            if (count <= 0 || string.IsNullOrEmpty(_object)) return "null";
            return "{\"object\":\"" + ARIAJsonSerializer.EscapeJson(_object) +
                   "\",\"count\":"  + count + "}";
        }
    }

    /// <summary>
    /// A single conversation history turn (role = "user" or "assistant").
    /// </summary>
    [Serializable]
    public class ARIAHistoryItem
    {
        public string role;
        public string content;

        public ARIAHistoryItem() { }

        public ARIAHistoryItem(string role, string content)
        {
            this.role    = role;
            this.content = content;
        }
    }

    // ── RESPONSE: Teacher Response ───────────────────────────────────────────

    /// <summary>
    /// The structured JSON response from POST /ask.
    /// All fields mirror the Python TeacherResponse Pydantic model.
    /// </summary>
    [Serializable]
    public class ARIATeacherResponse
    {
        public string speech = "";
        public string action = "none";
        public string target;           // anchor name or null
        public string urgency = "normal";
        public string inferred_state = "on_track";
        public int    next_trigger_seconds = 6;
        public string utterance_heard;  // echo of student utterance (debug)

        // ── Multi-action support ─────────────────────────────────────────

        /// <summary>
        /// Secondary simultaneous actions alongside the primary action/target.
        /// Processed concurrently by ActionExecutor. Empty list is safe.
        /// </summary>
        public List<ARIAActionItem> actions;

        /// <summary>Does this response carry secondary actions?</summary>
        public bool HasActions => actions != null && actions.Count > 0;

        // ── Agent-ready fields (not sent by current RAG server) ──────────

        /// <summary>
        /// Source citations for the response. Currently empty — will be
        /// populated when the server surfaces RAG chunk metadata.
        /// </summary>
        public List<ARIASourceInfo> sources = new List<ARIASourceInfo>();

        /// <summary>
        /// Agent meta-command. Currently always null. When the server
        /// graduates to an agentic framework, this carries directives like
        /// "skip_to_step:7" or "switch_mode:quiz_mode".
        /// </summary>
        public string agent_directive;

        // ── Fallback/error fields (only present when server had issues) ──

        /// <summary>
        /// Agnes 2.0 Flash internal reasoning block, stripped from the model's
        /// thinking mode output before JSON generation. Shown in VR as a toast
        /// so the student can see ARIA deliberating before it speaks.
        /// Null when using Groq fallback (thinking mode not available).
        /// </summary>
        public string _thinking;

        /// <summary>True if the server used a fallback response due to LLM failure.</summary>
        public bool _fallback;

        /// <summary>Error message from the server (only set when _fallback is true).</summary>
        public string _error;

        /// <summary>Did Agnes include a thinking block with this response?</summary>
        public bool HasThinking => !string.IsNullOrEmpty(_thinking);

        /// <summary>Is this a valid, non-fallback response?</summary>
        public bool IsValid => !_fallback && !string.IsNullOrEmpty(speech);

        /// <summary>Does this response have an urgency level that should interrupt?</summary>
        public bool IsUrgent => urgency == "high" || urgency == "STOP";

        /// <summary>Is this an emergency stop?</summary>
        public bool IsStop => urgency == "STOP";

        /// <summary>Does this response carry a non-null agent directive?</summary>
        public bool HasAgentDirective => !string.IsNullOrEmpty(agent_directive);

        /// <summary>Does this response have source citations?</summary>
        public bool HasSources => sources != null && sources.Count > 0;
    }

    /// <summary>
    /// A single entry in the secondary actions[] array on ARIATeacherResponse.
    /// params arrive pre-serialised as a JSON string (params_json) because
    /// JsonUtility cannot deserialise arbitrary dictionaries.
    /// Use GetParam() helpers to extract values by key.
    /// </summary>
    [Serializable]
    public class ARIAActionItem
    {
        public string type;
        public string target;
        public string params_json; // e.g. "{\"value\":0.3}" or "{\"clip\":\"laser_sintering\"}"

        public bool HasTarget => !string.IsNullOrEmpty(target);

        public string GetParam(string key)
        {
            if (string.IsNullOrEmpty(params_json)) return null;
            return ARIAJsonSerializer.ExtractFieldFromJson(params_json, key);
        }

        public float GetParamFloat(string key, float fallback = 0f)
        {
            var s = GetParam(key);
            return float.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        public int GetParamInt(string key, int fallback = 0)
        {
            var s = GetParam(key);
            return int.TryParse(s, out var v) ? v : fallback;
        }

        public float GetParamDuration(float defaultDuration = 6f) =>
            GetParamFloat("duration", defaultDuration);
    }

    /// <summary>
    /// A single source citation for the response.
    /// </summary>
    [Serializable]
    public class ARIASourceInfo
    {
        /// <summary>Human-readable title of the source (e.g., "Argon Safety Sheet").</summary>
        public string title;

        /// <summary>
        /// Where this source came from: "rag", "web", "manual", "skill".
        /// Currently only "rag" is used.
        /// </summary>
        public string origin;

        /// <summary>
        /// Reference identifier — filename for RAG ("argon_safety.txt"),
        /// URL for web ("https://nasa.gov/..."), etc.
        /// </summary>
        // Named "ref" in the JSON spec, but "ref" is a C# keyword.
        // JsonUtility will serialize this as "reference" — ARIAClient handles remapping.
        public string reference;
    }

    // ── RESPONSE: Speech-to-Text ─────────────────────────────────────────────

    /// <summary>
    /// Response from POST /stt (speech-to-text).
    /// </summary>
    [Serializable]
    public class ARIASttResponse
    {
        public string transcript = "";
        public int    duration_ms;

        /// <summary>Did the STT return a non-empty transcript?</summary>
        public bool HasTranscript => !string.IsNullOrEmpty(transcript);
    }

    // ── HELPER: JSON Serialization ───────────────────────────────────────────

    /// <summary>
    /// Builds the correct JSON payload for POST /ask, handling the "object"
    /// keyword issue and nested object serialization that JsonUtility struggles with.
    /// </summary>
    public static class ARIAJsonSerializer
    {
        /// <summary>
        /// Serialize an ARIASensorPayload to a JSON string suitable for POST /ask.
        /// All floats are formatted with CultureInfo.InvariantCulture so that
        /// machines with non-English locales never produce comma decimal separators.
        /// </summary>
        public static string ToJson(ARIASensorPayload payload)
        {
            var ic = CultureInfo.InvariantCulture;

            // Build history array
            string historyJson = "[]";
            if (payload.history != null && payload.history.Count > 0)
            {
                var items = new List<string>();
                foreach (var h in payload.history)
                {
                    items.Add("{\"role\":\"" + EscapeJson(h.role) +
                              "\",\"content\":\"" + EscapeJson(h.content) + "\"}");
                }
                historyJson = "[" + string.Join(",", items) + "]";
            }

            // Build the JSON manually to handle "object" keyword fields.
            var parts = new List<string>
            {
                "\"session_id\":\""     + EscapeJson(payload.session_id) + "\"",
                "\"timestamp\":"        + payload.timestamp.ToString("F3", ic),
                "\"machine_state\":\""  + EscapeJson(payload.machine_state) + "\"",
                "\"session_mode\":\""   + EscapeJson(payload.session_mode) + "\"",
                "\"current_step\":\""   + EscapeJson(payload.current_step) + "\"",
                "\"step_index\":"       + payload.step_index,
                "\"total_steps\":"      + payload.total_steps,
                "\"gaze\":"             + (payload.gaze != null ? payload.gaze.ToJsonFragment() : "null"),
                "\"idle_seconds\":"     + payload.idle_seconds.ToString("F1", ic),
                "\"hazard\":"           + (payload.hazard != null ? payload.hazard.ToJsonFragment() : "null"),
                "\"repeated_touches\":" + (payload.repeated_touches != null ? payload.repeated_touches.ToJsonFragment() : "null"),
                "\"head_rotation_variance\":" + payload.head_rotation_variance.ToString("F2", ic),
                "\"utterance\":\""      + EscapeJson(payload.utterance) + "\"",
                "\"trigger_reason\":\"" + EscapeJson(payload.trigger_reason) + "\"",
                "\"history\":"          + historyJson
            };

            return "{" + string.Join(",", parts) + "}";
        }

        /// <summary>
        /// Deserialize a TeacherResponse JSON string. Handles the "ref" keyword
        /// by post-processing the sources array.
        /// </summary>
        public static ARIATeacherResponse ParseTeacherResponse(string json)
        {
            // JsonUtility handles most fields fine
            var response = JsonUtility.FromJson<ARIATeacherResponse>(json);

            // If sources contain "ref" keys, manually extract them
            // (JsonUtility maps to "reference" but server sends "ref")
            if (response.sources != null)
            {
                foreach (var source in response.sources)
                {
                    if (string.IsNullOrEmpty(source.reference))
                    {
                        source.reference = ExtractFieldFromJson(json, "ref");
                    }
                }
            }

            return response;
        }

        /// <summary>
        /// Parse an STT response JSON string.
        /// </summary>
        public static ARIASttResponse ParseSttResponse(string json)
        {
            return JsonUtility.FromJson<ARIASttResponse>(json);
        }

        /// <summary>
        /// Escape a string for safe embedding in a JSON string literal.
        /// Covers all JSON-unsafe characters:
        ///   - The six named escapes: " \ / \b \f \n \r \t
        ///   - Every remaining C0 control character (U+0000–U+001F) as \uXXXX
        ///   - U+2028 (line separator) and U+2029 (paragraph separator),
        ///     which are valid Unicode but illegal raw inside JSON strings.
        /// internal so ToJsonFragment() helpers in data classes can call it.
        /// </summary>
        internal static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";

            var sb = new StringBuilder(s.Length + 4);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"':  sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n");  break;
                    case '\r': sb.Append("\\r");  break;
                    case '\t': sb.Append("\\t");  break;
                    case '\b': sb.Append("\\b");  break;
                    case '\f': sb.Append("\\f");  break;
                    default:
                        if (c == '\u2028')
                            sb.Append("\\u2028");
                        else if (c == '\u2029')
                            sb.Append("\\u2029");
                        else if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Lightweight extraction of a field value from raw JSON.
        /// Handles both string values ("foo") and number/boolean values (30, true).
        /// </summary>
        internal static string ExtractFieldFromJson(string json, string fieldName)
        {
            string pattern = "\"" + fieldName + "\"";
            int idx = json.IndexOf(pattern, StringComparison.Ordinal);
            if (idx < 0) return null;

            idx += pattern.Length;
            while (idx < json.Length && (json[idx] == ' ' || json[idx] == ':')) idx++;

            if (idx >= json.Length) return null;

            if (json[idx] == '"')
            {
                // String value — read until closing quote
                idx++;
                int end = json.IndexOf('"', idx);
                if (end < 0) return null;
                return json.Substring(idx, end - idx);
            }
            else
            {
                // Number / boolean / null — read until delimiter
                int end = idx;
                while (end < json.Length && json[end] != ',' && json[end] != '}' && json[end] != ']')
                    end++;
                return json.Substring(idx, end - idx).Trim();
            }
        }
    }
}
