using UnityEngine;
using System.Collections;

public class SmoothRotate : MonoBehaviour
{
    public float rotationAngle = 45f;
    public float duration = 1f;

    private bool isRotating = false;

    public void RotateObject()
    {
        if (!isRotating)
        {
            StartCoroutine(RotateByAngle(rotationAngle));
        }
    }

    private IEnumerator RotateByAngle(float angle)
    {
        isRotating = true;

        Quaternion startRotation = transform.rotation;
        Quaternion endRotation = startRotation * Quaternion.Euler(0, angle, 0);

        float timeElapsed = 0f;

        while (timeElapsed < duration)
        {
            transform.rotation = Quaternion.Lerp(startRotation, endRotation, timeElapsed / duration);
            timeElapsed += Time.deltaTime;
            yield return null;
        }

        transform.rotation = endRotation;
        isRotating = false;
    }

    private void Start()
    {
        RotateObject();
    }
}
