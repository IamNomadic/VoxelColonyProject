using UnityEditor;
using UnityEngine;

internal static class VoxelPerformanceMenu
{
    [MenuItem("Voxel/Performance/Start Capture")]
    private static void StartCapture()
    {
        if (!Application.isPlaying)
        {
            Debug.LogWarning("Start Play Mode before capturing voxel performance.");
            return;
        }

        var capture = Object.FindFirstObjectByType<VoxelPerformanceCapture>(FindObjectsInactive.Include);
        if (capture == null)
        {
            var owner = new GameObject("Voxel performance capture");
            owner.SetActive(false);
            capture = owner.AddComponent<VoxelPerformanceCapture>();
            capture.world = Object.FindFirstObjectByType<VoxelWorld>();
            owner.SetActive(true);
        }
        else
        {
            capture.gameObject.SetActive(true);
            capture.enabled = true;
        }

        Selection.activeGameObject = capture.gameObject;
    }

    [MenuItem("Voxel/Performance/Report and Export Capture")]
    private static void ExportCapture()
    {
        var capture = Object.FindFirstObjectByType<VoxelPerformanceCapture>(FindObjectsInactive.Include);
        if (capture == null)
        {
            Debug.LogWarning("No voxel performance capture exists.");
            return;
        }

        capture.enabled = false;
        capture.Report();
        capture.Export();
    }
}