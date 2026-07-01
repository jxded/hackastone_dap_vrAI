// Restores mouse/keyboard UI input in the editor when PointableCanvasModule
// is required by the Meta SDK. Add to the EventSystem GameObject.
// Stripped from device builds — no effect on Quest.

#if UNITY_EDITOR
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;

[RequireComponent(typeof(EventSystem))]
public class EditorMouseInput : MonoBehaviour
{
    private void Awake()
    {
        // InputSystemUIInputModule handles mouse + keyboard in the new Input System.
        // PointableCanvasModule may disable it — re-enable or add it here.
        var inputModule = GetComponent<InputSystemUIInputModule>();
        if (inputModule == null)
            inputModule = gameObject.AddComponent<InputSystemUIInputModule>();

        inputModule.enabled = true;
    }
}
#endif
