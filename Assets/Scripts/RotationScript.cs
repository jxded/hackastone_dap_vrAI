using UnityEngine;

public class RotationScript : MonoBehaviour
{
    public GameObject Lid;
    // Start is called once before the first execution of Update after the MonoBehaviour is created
    void Start()
    {
        Lid.transform.localPosition = new Vector3(5, 0, 0);
    }

    // Update is called once per frame
    void Update()
    {
        
    }
}
