// ─────────────────────────────────────────────────────────────────────────────
// ARIAHUDManager.cs
//
// Manages a single central WorldSpace Canvas that follows the user's view,
// providing a unified anchor for all HUD elements (e.g., Gaze Debug, Toasts, etc.)
// ─────────────────────────────────────────────────────────────────────────────

using UnityEngine;
using UnityEngine.UI;

namespace ARIAHelper
{
    public class ARIAHUDManager : MonoBehaviour
    {
        public static ARIAHUDManager Instance { get; private set; }

        [Header("HUD Settings")]
        [SerializeField] private float distance = 2.5f;
        [SerializeField] private float smoothSpeed = 5f;
        [SerializeField] private Vector3 offset = Vector3.zero;

        [Header("Layout Offsets")]
        public Vector2 GazeDebugPos = new Vector2(20f, -20f);
        public Vector2 ToastTopLeftPos = new Vector2(20f, -200f);
        public Vector2 ToastTopRightPos = new Vector2(-20f, -20f);
        public Vector2 ToastBottomLeftPos = new Vector2(20f, 20f);
        public Vector2 ToastBottomRightPos = new Vector2(-20f, 20f);
        public Vector2 SourcePanelPos = new Vector2(-20f, 20f);

        private Canvas _hudCanvas;
        public Canvas HUDCanvas => _hudCanvas;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            BuildCanvas();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void BuildCanvas()
        {
            var canvasGO = new GameObject("[ARIA_HUD_Canvas]");
            canvasGO.transform.SetParent(transform, false);

            _hudCanvas = canvasGO.AddComponent<Canvas>();
            _hudCanvas.renderMode = RenderMode.WorldSpace;
            _hudCanvas.worldCamera = Camera.main;

            var scaler = canvasGO.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            scaler.dynamicPixelsPerUnit = 10f;

            var rt = canvasGO.GetComponent<RectTransform>();
            if (rt != null) rt.sizeDelta = new Vector2(1600f, 900f);

            canvasGO.AddComponent<GraphicRaycaster>();

            // PointableCanvas makes this canvas clickable via Meta XR RayInteractor
            var pcType = System.Type.GetType("Oculus.Interaction.PointableCanvas, Oculus.Interaction.Runtime");
            if (pcType != null) canvasGO.AddComponent(pcType);

            canvasGO.transform.localScale = new Vector3(0.0016f, 0.0016f, 0.0016f);
        }

        private void LateUpdate()
        {
            if (Camera.main == null || _hudCanvas == null) return;

            // worldCamera may have been null at Awake if XR camera initialises late
            if (_hudCanvas.worldCamera == null)
                _hudCanvas.worldCamera = Camera.main;

            Transform camTransform = Camera.main.transform;
            
            // Calculate target position and rotation
            Vector3 targetPosition = camTransform.position + camTransform.forward * distance + camTransform.TransformDirection(offset);
            Quaternion targetRotation = Quaternion.LookRotation(camTransform.forward, camTransform.up);

            // Smoothly move the canvas to the target position
            _hudCanvas.transform.position = Vector3.Lerp(_hudCanvas.transform.position, targetPosition, Time.deltaTime * smoothSpeed);
            _hudCanvas.transform.rotation = Quaternion.Slerp(_hudCanvas.transform.rotation, targetRotation, Time.deltaTime * smoothSpeed);
        }
    }
}
