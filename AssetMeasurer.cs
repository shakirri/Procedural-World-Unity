using System.Diagnostics;
using UnityEngine;

public class AssetMeasurer : MonoBehaviour
{
    public GameObject prefabToMeasure;

    void Start()
    {
        if (prefabToMeasure != null)
        {
            // Get the Renderer (or look in children if the parent is empty)
            Renderer rend = prefabToMeasure.GetComponentInChildren<Renderer>();

            if (rend != null)
            {
                Vector3 size = rend.bounds.size;
                //Debug.Log($"Prefab Width (X): {size.x}, Height (Y): {size.y}, Length (Z): {size.z}");
            }
        }
    }
}