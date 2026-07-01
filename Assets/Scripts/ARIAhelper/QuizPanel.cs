// ─────────────────────────────────────────────────────────────────────────────
// QuizPanel.cs — MCQ panel driven by trigger_quiz action.
//
// Replaces the previous stub. ShowQuiz() is called by TriggerQuizAction, which
// passes a completion callback so the action knows when the student answered.
//
// Setup:
//   1. Build a UI panel with a question Text + 2-4 option Buttons.
//   2. Assign panelRoot, questionText, optionButtons, optionLabels in Inspector.
//   3. Ensure this MonoBehaviour is on a persistent GameObject.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class QuizPanel : MonoBehaviour
    {
        [SerializeField] private GameObject            panelRoot;
        [SerializeField] private TextMeshProUGUI       questionText;
        [SerializeField] private List<Button>          optionButtons;
        [SerializeField] private List<TextMeshProUGUI> optionLabels;

        public static QuizPanel Instance { get; private set; }

        private Action _onAnswered;

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            Hide();
        }

        /// <summary>
        /// Show the quiz panel. onAnswered is called by TriggerQuizAction when the
        /// student submits, so the action lifecycle can complete.
        /// </summary>
        public void ShowQuiz(string question, string[] options, Action onAnswered = null)
        {
            _onAnswered = onAnswered;

            if (questionText != null) questionText.text = question;

            options ??= new[] { "True", "False" };

            for (int i = 0; i < optionButtons.Count; i++)
            {
                bool visible = i < options.Length;
                optionButtons[i].gameObject.SetActive(visible);
                if (!visible) continue;

                string answer = options[i];
                if (i < optionLabels.Count && optionLabels[i] != null)
                    optionLabels[i].text = answer;

                optionButtons[i].onClick.RemoveAllListeners();
                optionButtons[i].onClick.AddListener(() => OnAnswerSelected(answer));
            }

            if (panelRoot != null) panelRoot.SetActive(true);
        }

        public void Hide()
        {
            if (panelRoot != null) panelRoot.SetActive(false);
        }

        private void OnAnswerSelected(string answer)
        {
            Hide();
            _onAnswered?.Invoke(); // notify TriggerQuizAction → fires OnCompleted
            SessionManager.Instance?.TriggerAsk("STUDENT_SPEAKS", $"My answer is: {answer}");
        }
    }
}
