// Dev-only locomotion for desktop testing with OVRCameraRig.
// Attach to ANY GameObject — it moves Camera.main.transform.root (the OVR rig).
// Remove from scene before Quest build.
//
// WASD   — move (follows Camera.main look direction)
// Q / E  — down / up
// Shift  — sprint

using UnityEngine;
using UnityEngine.InputSystem;

public class FlyCamera : MonoBehaviour
{
    [SerializeField] private float moveSpeed  = 3f;
    [SerializeField] private float sprintMult = 3f;

    private void Update()
    {
        Transform cam = Camera.main?.transform;
        if (cam == null) return;

        Transform rig = cam.root;

        var kb    = Keyboard.current;
        if (kb == null) return;

        float speed = moveSpeed * (kb.leftShiftKey.isPressed ? sprintMult : 1f);

        Vector3 forward = Vector3.ProjectOnPlane(cam.forward, Vector3.up).normalized;
        Vector3 right   = Vector3.ProjectOnPlane(cam.right,   Vector3.up).normalized;

        Vector3 dir = Vector3.zero;
        if (kb.wKey.isPressed) dir += forward;
        if (kb.sKey.isPressed) dir -= forward;
        if (kb.aKey.isPressed) dir -= right;
        if (kb.dKey.isPressed) dir += right;
        if (kb.eKey.isPressed) dir += Vector3.up;
        if (kb.qKey.isPressed) dir -= Vector3.up;

        rig.position += dir.normalized * (speed * Time.deltaTime);
    }
}
