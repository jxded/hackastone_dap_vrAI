// ─────────────────────────────────────────────────────────────────────────────
// ActionExecutor.cs — Runs multiple IAction instances concurrently.
//
// Each ARIA response produces a primary IAction (from response.action) plus
// zero or more secondary IActions (from response.actions[]).
// ActionExecutor starts all of them, tracks their completion, and fires events
// that SessionManager and ResponseDispatcher subscribe to.
//
// Setup: Add to the same GameObject as ResponseDispatcher.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ARIAHelper
{
    public class ActionExecutor : MonoBehaviour
    {
        public static ActionExecutor Instance { get; private set; }

        // Fires when any single action completes.
        public event Action<IAction> OnActionCompleted;

        // Fires when the primary action completes (the one in response.action).
        // SessionManager subscribes here to trigger re-asks after navigation/quiz.
        public event Action<string> OnPrimaryActionCompleted;

        // Fires when ALL active actions (primary + secondary) are done.
        public event Action OnAllActionsCompleted;

        private readonly List<IAction> _active = new List<IAction>();
        private IAction _primary;

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>
        /// Cancel any running actions and start a new set.
        /// Called by ResponseDispatcher on every new ARIA response.
        /// </summary>
        public void Execute(IAction primary, List<IAction> secondary)
        {
            CancelAll();

            if (NeedsLidOpen(primary))
            {
                StartCoroutine(OpenLidThenExecute(primary, secondary));
                return;
            }

            RunAll(primary, secondary);
        }

        /// <summary>Cancel all currently running actions immediately.</summary>
        public void CancelAll()
        {
            var snapshot = new List<IAction>(_active);
            foreach (var a in snapshot) a.Cancel();
            _active.Clear();
            _primary = null;
        }

        // ── Internal ──────────────────────────────────────────────────────────

        private bool NeedsLidOpen(IAction action)
        {
            if (action == null || AnchorRegistry.Instance == null) return false;
            if (AnchorRegistry.Instance.LidIsOpen) return false;
            var entry = AnchorRegistry.Instance.GetEntry(action.TargetAnchor);
            return entry != null && entry.requiresLidOpen;
        }

        private IEnumerator OpenLidThenExecute(IAction deferred, List<IAction> deferredSecondary)
        {
            var openLid = new PlayAnimationAction(null, "open_lid");
            bool done = false;
            bool cancelled = false;

            _primary = openLid;
            _active.Add(openLid);
            openLid.OnCompleted += a => { _active.Remove(a); done = true; };
            openLid.OnCancelled += a => { _active.Remove(a); cancelled = true; };
            openLid.Execute(this);

            yield return new WaitUntil(() => done || cancelled || _primary == null);

            if (cancelled || _primary == null) yield break;

            AnchorRegistry.Instance.SetLidOpen(true);
            _active.Clear();
            _primary = null;

            RunAll(deferred, deferredSecondary);
        }

        private void RunAll(IAction primary, List<IAction> secondary)
        {
            _primary = primary;

            var all = new List<IAction>();
            if (primary != null) all.Add(primary);
            if (secondary != null) all.AddRange(secondary);

            foreach (var action in all)
            {
                if (action == null) continue;
                _active.Add(action);
                action.OnCompleted += HandleCompleted;
                action.OnCancelled += HandleCancelled;
                action.Execute(this);
                // Immediate actions already called Complete() inside Execute() above —
                // HandleCompleted fired synchronously and removed them from _active.
            }

            CheckAllComplete();
        }

        private void HandleCompleted(IAction action)
        {
            _active.Remove(action);
            OnActionCompleted?.Invoke(action);

            if (action == _primary)
                OnPrimaryActionCompleted?.Invoke(action.ActionType);

            CheckAllComplete();
        }

        private void HandleCancelled(IAction action)
        {
            _active.Remove(action);
        }

        private void CheckAllComplete()
        {
            if (_active.Count == 0 && _primary != null)
                OnAllActionsCompleted?.Invoke();
        }
    }
}
