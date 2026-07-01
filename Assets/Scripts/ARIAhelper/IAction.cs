// ─────────────────────────────────────────────────────────────────────────────
// IAction.cs — Contract and implementations for all ARIA action behaviours.
//
// Lifecycle per action:
//   1. ActionFactory.Create() → IAction instance
//   2. ActionExecutor calls Execute(host) → action begins
//   3. Action monitors its own completion criterion (coroutine or polling)
//   4. Criterion met → fires OnCompleted(this)
//   5. ActionExecutor removes from active list
//   6. OR Cancel() called → fires OnCancelled(this), cleans up immediately
//
// To add a new action type: add a subclass below + a case in ActionFactory.Create().
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ARIAHelper
{
    // ── Core Interface ────────────────────────────────────────────────────────

    public interface IAction
    {
        string ActionType   { get; }
        string TargetAnchor { get; }

        /// <summary>
        /// True if this action completes the same frame it executes
        /// (e.g. set_transparency, set_anim_speed). ActionExecutor does not
        /// wait on immediate actions for the "all complete" signal.
        /// </summary>
        bool IsImmediate  { get; }

        bool IsComplete   { get; }
        bool IsCancelled  { get; }

        void Execute(MonoBehaviour host);
        void Cancel();

        event Action<IAction> OnCompleted;
        event Action<IAction> OnCancelled;
    }

    // ── Abstract base — handles boilerplate ──────────────────────────────────

    public abstract class BaseAction : IAction
    {
        public abstract string ActionType   { get; }
        public string  TargetAnchor { get; protected set; }
        public virtual bool IsImmediate { get; } = false;
        public bool    IsComplete  { get; protected set; }
        public bool    IsCancelled { get; protected set; }

        public event Action<IAction> OnCompleted;
        public event Action<IAction> OnCancelled;

        protected MonoBehaviour Host;

        protected BaseAction(string target) => TargetAnchor = target;

        public virtual void Execute(MonoBehaviour host)
        {
            Host        = host;
            IsComplete  = false;
            IsCancelled = false;
            OnExecute();
        }

        protected abstract void OnExecute();

        protected void Complete()
        {
            if (IsComplete || IsCancelled) return;
            IsComplete = true;
            OnCleanup();
            OnCompleted?.Invoke(this);
        }

        public virtual void Cancel()
        {
            if (IsCancelled) return;
            IsCancelled = true;
            OnCleanup();
            OnCancelled?.Invoke(this);
        }

        protected virtual void OnCleanup() { }

        protected Transform ResolveAnchor()
        {
            if (string.IsNullOrEmpty(TargetAnchor)) return null;
            var t = AnchorRegistry.Instance?.GetAnchor(TargetAnchor);
            if (t == null)
                Debug.LogWarning($"[{ActionType}] Anchor not found: {TargetAnchor}");
            return t;
        }
    }

    // ── Immediate base — completes inside Execute() ───────────────────────────

    public abstract class ImmediateAction : BaseAction
    {
        public override bool IsImmediate => true;
        protected ImmediateAction(string target) : base(target) { }

        protected override void OnExecute()
        {
            Run();
            Complete();
        }

        protected abstract void Run();
    }

    // ── Timer base — completes after a fixed duration ─────────────────────────

    public abstract class TimedAction : BaseAction
    {
        protected float Duration;

        protected TimedAction(string target, float duration) : base(target)
            => Duration = duration;

        protected override void OnExecute()
            => Host.StartCoroutine(TimerCoroutine());

        private IEnumerator TimerCoroutine()
        {
            yield return DoEffect();
            yield return new WaitForSeconds(Duration);
            if (!IsCancelled) Complete();
        }

        protected abstract IEnumerator DoEffect();
    }

    // ── Proximity base — completes when student walks within range ────────────

    public abstract class ProximityAction : BaseAction
    {
        protected float ArrivalDistance;
        protected float MaxDuration;

        protected ProximityAction(string target, float arrivalDist = 1.5f, float maxDuration = 20f) : base(target)
        {
            ArrivalDistance = arrivalDist;
            MaxDuration = maxDuration;
        }

        protected Transform ResolveApproachPoint()
        {
            if (string.IsNullOrEmpty(TargetAnchor)) return null;
            var t = AnchorRegistry.Instance?.GetApproachPoint(TargetAnchor);
            if (t == null)
                Debug.LogWarning($"[{ActionType}] Approach Point not found: {TargetAnchor}");
            return t;
        }

        protected override void OnExecute()
        {
            Transform anchor = ResolveApproachPoint();
            if (anchor == null) { Complete(); return; }

            // Gracefully ignore navigation if student is already within the proximity threshold
            float dist = Vector2.Distance(
                new Vector2(Camera.main ? Camera.main.transform.position.x : 0f, Camera.main ? Camera.main.transform.position.z : 0f),
                new Vector2(anchor.position.x, anchor.position.z)
            );

            if (dist <= ArrivalDistance)
            {
                Debug.Log($"[{ActionType}] Student is already at {TargetAnchor} (dist: {dist:F2}m). Gracefully completing immediately.");
                Complete();
                return;
            }

            DoEffect();
            Host.StartCoroutine(ProximityCoroutine(anchor));
        }

        protected abstract void DoEffect();

        private IEnumerator ProximityCoroutine(Transform anchor)
        {
            float elapsed = 0f;
            while (!IsCancelled && elapsed < MaxDuration)
            {
                // Only consider horizontal distance (X and Z) so height differences don't break completion
                float dist = Vector2.Distance(
                    new Vector2(Camera.main ? Camera.main.transform.position.x : 0f, Camera.main ? Camera.main.transform.position.z : 0f),
                    new Vector2(anchor.position.x, anchor.position.z)
                );
                
                if (dist <= ArrivalDistance) break;
                
                elapsed += 0.25f;
                yield return new WaitForSeconds(0.25f);
            }
            
            if (!IsCancelled)
            {
                if (elapsed >= MaxDuration)
                    Debug.Log($"[{ActionType}] Timed out after {MaxDuration}s waiting for student.");
                Complete();
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // CONCRETE ACTION IMPLEMENTATIONS
    // ═════════════════════════════════════════════════════════════════════════

    // ── navigate_to ───────────────────────────────────────────────────────────

    public class NavigateToAction : ProximityAction
    {
        private readonly GameObject _navIndicator;
        public override string ActionType => "navigate_to";

        public NavigateToAction(string target, GameObject navIndicator, float duration)
            : base(target, 1.5f, duration) => _navIndicator = navIndicator;

        protected override void DoEffect()
        {
            Transform anchor = ResolveApproachPoint();
            if (anchor == null || _navIndicator == null) return;

            _navIndicator.SetActive(true);
            _navIndicator.transform.position = anchor.position;

            if (Camera.main != null)
            {
                Vector3 dir = anchor.position - Camera.main.transform.position;
                dir.y = 0f;
                if (dir != Vector3.zero)
                    _navIndicator.transform.rotation = Quaternion.LookRotation(dir);
            }
        }

        protected override void OnCleanup()
        {
            if (_navIndicator != null) _navIndicator.SetActive(false);
        }
    }

    // ── teleport_to ───────────────────────────────────────────────────────────

    public class TeleportAction : BaseAction
    {
        public override string ActionType => "teleport_to";
        public TeleportAction(string target) : base(target) { }

        protected override void OnExecute()
            => Host.StartCoroutine(DoTeleport());

        private IEnumerator DoTeleport()
        {
            bool done = false;
            if (TeleportController.Instance != null)
                TeleportController.Instance.TeleportToAnchor(TargetAnchor, () => done = true);
            else
            {
                Debug.LogWarning("[TeleportAction] No TeleportController in scene.");
                done = true;
            }
            yield return new WaitUntil(() => done || IsCancelled);
            if (!IsCancelled) Complete();
        }
    }

    // ── highlight_part ────────────────────────────────────────────────────────

    public class HighlightAction : TimedAction
    {
        private readonly Material _highlightMat;
        private Renderer _renderer;
        private Material[] _originals;
        public override string ActionType => "highlight_part";

        public HighlightAction(string target, Material mat, float duration)
            : base(target, duration) => _highlightMat = mat;

        protected override IEnumerator DoEffect()
        {
            Transform anchor = ResolveAnchor();
            if (anchor == null || _highlightMat == null) yield break;

            _renderer = anchor.GetComponentInChildren<Renderer>();
            if (_renderer == null) yield break;

            _originals = _renderer.materials;
            var swapped = new Material[_originals.Length];
            for (int i = 0; i < swapped.Length; i++) swapped[i] = _highlightMat;
            _renderer.materials = swapped;
        }

        protected override void OnCleanup()
        {
            if (_renderer != null && _originals != null)
                _renderer.materials = _originals;
        }
    }

    // ── show_label ────────────────────────────────────────────────────────────

    public class ShowLabelAction : TimedAction
    {
        private readonly GameObject _prefab;
        private readonly string     _text;
        private readonly float      _heightOffset;
        private GameObject _instance;
        public override string ActionType => "show_label";

        public ShowLabelAction(string target, GameObject prefab, string text, float duration, float heightOffset = 0.3f)
            : base(target, duration)
        {
            _prefab = prefab; _text = text; _heightOffset = heightOffset;
        }

        protected override IEnumerator DoEffect()
        {
            Transform anchor = ResolveAnchor();
            if (anchor == null || _prefab == null) yield break;

            Vector3 pos = anchor.position + Vector3.up * _heightOffset;
            _instance = UnityEngine.Object.Instantiate(_prefab, pos, Quaternion.identity);

            var tmp    = _instance.GetComponentInChildren<TMPro.TMP_Text>();
            if (tmp != null) tmp.text = _text ?? TargetAnchor;

            var legacy = _instance.GetComponentInChildren<UnityEngine.UI.Text>();
            if (legacy != null) legacy.text = _text ?? TargetAnchor;
        }

        protected override void OnCleanup()
        {
            if (_instance != null) UnityEngine.Object.Destroy(_instance);
        }
    }

    // ── spawn_arrow ───────────────────────────────────────────────────────────

    public class SpawnArrowAction : TimedAction
    {
        private readonly GameObject _prefab;
        private GameObject _instance;
        public override string ActionType => "spawn_arrow";

        public SpawnArrowAction(string target, GameObject prefab, float duration)
            : base(target, duration) => _prefab = prefab;

        protected override IEnumerator DoEffect()
        {
            Transform anchor = ResolveAnchor();
            if (anchor == null || _prefab == null) yield break;
            _instance = UnityEngine.Object.Instantiate(_prefab, anchor.position, anchor.rotation);
            yield break;
        }

        protected override void OnCleanup()
        {
            if (_instance != null) UnityEngine.Object.Destroy(_instance);
        }
    }

    // ── set_transparency ─────────────────────────────────────────────────────────

    public class SetTransparencyAction : TimedAction
    {
        private readonly float _alpha;
        public override string ActionType => "set_transparency";
        public SetTransparencyAction(string target, float alpha, float duration) : base(target, duration) => _alpha = alpha;
        
        protected override IEnumerator DoEffect()
        {
            ScenePropertyController.SetTransparency(TargetAnchor, _alpha);
            yield break;
        }

        protected override void OnCleanup()
        {
            ScenePropertyController.ResetAnchor(TargetAnchor);
        }
    }

    // ── set_tint ─────────────────────────────────────────────────────────────────

    public class SetTintAction : TimedAction
    {
        private readonly Color _color;
        public override string ActionType => "set_tint";
        public SetTintAction(string target, Color color, float duration) : base(target, duration) => _color = color;
        
        protected override IEnumerator DoEffect()
        {
            ScenePropertyController.SetTint(TargetAnchor, _color);
            yield break;
        }

        protected override void OnCleanup()
        {
            ScenePropertyController.ResetAnchor(TargetAnchor);
        }
    }

    // ── play_animation ────────────────────────────────────────────────────────

    public class PlayAnimationAction : BaseAction
    {
        private readonly string _clip;
        private Animator _anim;
        public override string ActionType => "play_animation";

        public PlayAnimationAction(string target, string clip) : base(target) => _clip = clip;

        protected override void OnExecute()
        {
            _anim = AnimationSpeedController.Instance?.MachineAnimator;

            if (_anim == null || string.IsNullOrEmpty(_clip)) { Complete(); return; }

            _anim.Play(_clip);
            Host.StartCoroutine(WaitForClip());
        }

        private IEnumerator WaitForClip()
        {
            yield return null;
            while (!IsCancelled)
            {
                var info = _anim.GetCurrentAnimatorStateInfo(0);
                if (info.IsName(_clip) && info.normalizedTime >= 1f) break;
                yield return null;
            }
            if (!IsCancelled) Complete();
        }
    }

    // ── set_anim_speed — IMMEDIATE ────────────────────────────────────────────

    public class SetAnimSpeedAction : ImmediateAction
    {
        private readonly float _speed;
        public override string ActionType => "set_anim_speed";
        public SetAnimSpeedAction(string target, float speed) : base(target) => _speed = speed;
        protected override void Run() => AnimationSpeedController.SetSpeed(_speed);
    }

    // ── pause_animation — IMMEDIATE ───────────────────────────────────────────

    public class PauseAnimationAction : ImmediateAction
    {
        public override string ActionType => "pause_animation";
        public PauseAnimationAction(string target) : base(target) { }
        protected override void Run() => AnimationSpeedController.PauseAll();
    }

    // ── warn_hazard ───────────────────────────────────────────────────────────
    // Active until student moves > 2m away from the hazard anchor.

    public class WarnHazardAction : BaseAction
    {
        public override string ActionType => "warn_hazard";
        public WarnHazardAction(string target) : base(target) { }

        protected override void OnExecute()
        {
            Debug.LogWarning($"[WarnHazard] Hazard at anchor: {TargetAnchor}");
            Host.StartCoroutine(WaitForClearance());
        }

        private IEnumerator WaitForClearance()
        {
            Transform anchor = ResolveAnchor();
            if (anchor == null) { Complete(); yield break; }

            while (!IsCancelled)
            {
                float dist = Vector3.Distance(
                    Camera.main ? Camera.main.transform.position : Vector3.zero,
                    anchor.position);
                if (dist > 2.0f) break;
                yield return new WaitForSeconds(0.5f);
            }
            if (!IsCancelled) Complete();
        }
    }

    // ── trigger_quiz ──────────────────────────────────────────────────────────
    // Shows quiz panel. Completes when QuizPanel calls the answered callback.

    public class TriggerQuizAction : TimedAction
    {
        private readonly string   _question;
        private readonly string[] _options;
        public override string ActionType => "trigger_quiz";

        public TriggerQuizAction(string question, string[] options, float duration) : base(null, duration)
        {
            _question = question; _options = options;
        }

        protected override IEnumerator DoEffect()
        {
            if (QuizPanel.Instance != null)
                QuizPanel.Instance.ShowQuiz(_question, _options, NotifyAnswered);
            else
            {
                Debug.LogWarning("[TriggerQuizAction] No QuizPanel in scene.");
                Complete();
            }
            yield break;
        }

        public void NotifyAnswered() => Complete();

        protected override void OnCleanup()
        {
            if (QuizPanel.Instance != null) QuizPanel.Instance.Hide();
        }
    }

    // ── play_youtube_segment ──────────────────────────────────────────────────

    public class PlayYoutubeSegmentAction : BaseAction
    {
        private readonly string _url;
        private readonly float _startSec;
        private readonly float _endSec;
        private readonly string _title;
        
        public override string ActionType => "play_youtube_segment";

        public PlayYoutubeSegmentAction(string url, float startSec, float endSec, string title) : base(null)
        {
            _url = url;
            _startSec = startSec;
            _endSec = endSec;
            _title = title;
        }

        protected override void OnExecute()
        {
            var pm = UnityEngine.Object.FindFirstObjectByType<PlaybackManager>();
            if (pm != null)
            {
                pm.TriggerDynamicPlaybackBlock(_url, _startSec, _endSec, _title);
            }
            else
            {
                Debug.LogWarning("[PlayYoutubeSegmentAction] No PlaybackManager found in scene.");
            }
            Complete();
        }
    }

    // ── NoOpAction — unknown action types ────────────────────────────────────

    public class NoOpAction : ImmediateAction
    {
        private readonly string _type;
        public override string ActionType => _type;
        public NoOpAction(string type) : base(null) => _type = type;
        protected override void Run()
            => Debug.LogWarning($"[ActionFactory] Unknown action type: {_type}");
    }

    // ═════════════════════════════════════════════════════════════════════════
    // ACTION FACTORY
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates IAction instances from action type strings and ARIAActionItem params.
    /// ResponseDispatcher calls this to build the action list from each server response.
    /// To add a new action type: add a subclass above + a case here.
    /// </summary>
    public static class ActionFactory
    {
        // Set once in ResponseDispatcher.Start() from Inspector slots.
        public static Material   HighlightMaterial;
        public static GameObject ArrowPrefab;
        public static GameObject LabelPrefab;
        public static GameObject NavIndicator;
        public static float      DefaultHighlightDuration = 20f;
        public static float      DefaultArrowDuration     = 20f;
        public static float      DefaultLabelDuration     = 20f;
        public static float      DefaultActionDuration    = 20f;
        public static float      LabelHeightOffset        = 0.3f;

        public static IAction Create(string type, string target, ARIAActionItem item = null)
        {
            if (string.IsNullOrEmpty(type) || type == "none")
                return null;

            float duration = item?.GetParamDuration(DefaultActionDuration) ?? DefaultActionDuration;
            string text    = item?.GetParam("text") ?? target;
            string clip    = item?.GetParam("clip") ?? "";
            float value    = item?.GetParamFloat("value", 1f) ?? 1f;
            float speed    = item?.GetParamFloat("speed", 1f) ?? 1f;

            return type switch
            {
                "navigate_to"      => new NavigateToAction(target, NavIndicator, duration),
                "teleport_to"      => new TeleportAction(target),
                "highlight_part"   => new HighlightAction(target, HighlightMaterial, duration),
                "show_label"       => new ShowLabelAction(target, LabelPrefab, text, duration, LabelHeightOffset),
                "spawn_arrow"      => new SpawnArrowAction(target, ArrowPrefab, duration),
                "set_transparency" => new SetTransparencyAction(target, value, duration),
                "set_tint"         => new SetTintAction(target, ParseColor(item?.GetParam("color")), duration),
                "play_animation"   => new PlayAnimationAction(target, clip),
                "set_anim_speed"   => new SetAnimSpeedAction(target, speed),
                "pause_animation"  => new PauseAnimationAction(target),
                "warn_hazard"      => new WarnHazardAction(target),
                "trigger_quiz"     => new TriggerQuizAction(
                                          item?.GetParam("question") ?? text,
                                          ParseOptions(item?.GetParam("options")),
                                          duration),
                "play_youtube_segment" => new PlayYoutubeSegmentAction(
                                            item?.GetParam("url") ?? target,
                                            item?.GetParamFloat("start_sec", 0f) ?? 0f,
                                            item?.GetParamFloat("end_sec", 0f) ?? 0f,
                                            item?.GetParam("title") ?? "Video Tutorial"),
                _                  => new NoOpAction(type)
            };
        }

        private static Color ParseColor(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return Color.white;
            ColorUtility.TryParseHtmlString(hex.StartsWith("#") ? hex : "#" + hex, out var c);
            return c;
        }

        private static string[] ParseOptions(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            return json.Trim('[', ']', ' ').Split(',');
        }
    }
}
