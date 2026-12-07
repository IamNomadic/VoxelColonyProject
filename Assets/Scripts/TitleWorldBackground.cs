using System.Collections.Generic;
using UnityEngine;

public sealed class TitleWorldBackground : MonoBehaviour
{
    [SerializeField] private VoxelWorld previewWorld;
    [SerializeField, Min(1), Tooltip("Terrain columns generated fully visible before the first frame.")]
    private int initialChunkCount = 30;
    [SerializeField, Min(0.1f)] private float chunkInterval = 0.5f;
    [SerializeField, Min(2), Tooltip("Chunk columns per row before the path turns and starts the next row.")]
    private int rowLength = 20;
    [SerializeField, Min(0f), Tooltip("Seconds for a new column to fade in. Zero makes it appear immediately.")]
    private float chunkFadeDuration = 1f;
    [Header("Camera")]
    [SerializeField, Tooltip("Camera position relative to the center of the generated area.")]
    private Vector3 cameraOffset = new Vector3(-24f, 32f, -33f);
    [SerializeField, Tooltip("Pull back to keep the entire generated area in view.")]
    private bool fitEntireArea;
    [SerializeField, Min(0.01f), Tooltip("Base follow speed. Extra distance behind the latest terrain increases catch-up speed.")]
    private float cameraFollowSpeed = 2f;

    private sealed class FadingColumn
    {
        public readonly List<Chunk> chunks = new List<Chunk>();
        public float startTime;
    }

    private static readonly int FadeId = Shader.PropertyToID("_ChunkFade");
    private readonly List<FadingColumn> fadingColumns = new List<FadingColumn>();
    private readonly List<MeshRenderer> fadeRenderers = new List<MeshRenderer>();
    private MaterialPropertyBlock fadeProperties;

    private Vector2Int column;
    private Vector2Int minColumn;
    private Vector2Int maxColumn;
    private int step;
    private float nextChunkTime;
    private Vector3 cameraCenter;
    private Vector3 areaCenter;
    private Vector3 latestColumnCenter;
    private float cameraDistance;
    private float minHeight;
    private float maxHeight;
    private Camera previewCamera;

    private void Start()
    {
        previewCamera = GetComponent<Camera>();
        if (previewWorld == null || previewCamera == null || BlockManager.Instance == null ||
            previewWorld.biomes == null || previewWorld.biomes.Length == 0 || previewWorld.bedrockBlock == null)
        {
            Debug.LogError("Title background requires a camera, block manager, terrain and biomes.", this);
            enabled = false;
            return;
        }

        previewWorld.IsTitlePreview = true;
        fadeProperties = new MaterialPropertyBlock();
        previewCamera.cullingMask = -1;
        previewCamera.backgroundColor = new Color(0.48f, 0.66f, 0.77f);
        previewCamera.farClipPlane = 500f;
        var sun = new GameObject("Title Background Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.intensity = 1.1f;
        sun.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
        sun.transform.SetParent(transform, true);

        for (int i = 0; i < Mathf.Max(1, initialChunkCount); i++)
        {
            if (i > 0) column = NextColumn(column, step++, Mathf.Max(2, rowLength));
            AddColumn(false);
        }
        cameraCenter = areaCenter;
        cameraDistance = GetCameraDistance();
        MoveCamera(true);
        nextChunkTime = Time.unscaledTime + Mathf.Max(0.1f, chunkInterval);
    }

    private void Update()
    {
        if (Time.unscaledTime >= nextChunkTime)
        {
            column = NextColumn(column, step++, Mathf.Max(2, rowLength));
            AddColumn();
            nextChunkTime = Time.unscaledTime + Mathf.Max(0.1f, chunkInterval);
        }
        UpdateFades();
        MoveCamera(false);
    }

    private static Vector2Int NextColumn(Vector2Int current, int index, int width)
    {
        if (index % width == width - 1) return current + Vector2Int.right;
        return current + (index / width % 2 == 0 ? Vector2Int.up : Vector2Int.down);
    }

    private void AddColumn(bool fadeIn = true)
    {
        List<Vector3Int> coordinates = previewWorld.CreateTitleTerrainColumn(column);
        if (fadeIn && chunkFadeDuration > 0f)
        {
            var fading = new FadingColumn { startTime = Time.unscaledTime };
            foreach (Vector3Int coord in coordinates)
            {
                Chunk chunk = previewWorld.GetChunkByCoord(coord.x, coord.y, coord.z);
                if (chunk != null) fading.chunks.Add(chunk);
            }
            fadingColumns.Add(fading);
            ApplyFade(fading, 0f);
        }
        minColumn = Vector2Int.Min(minColumn, column);
        maxColumn = Vector2Int.Max(maxColumn, column);
        Vector3 position = GetColumnCenter(column);
        latestColumnCenter = position;
        if (step == 0) minHeight = maxHeight = position.y;
        else
        {
            minHeight = Mathf.Min(minHeight, position.y);
            maxHeight = Mathf.Max(maxHeight, position.y);
        }
        areaCenter = AreaCenter(minColumn, maxColumn, previewWorld.ChunkSize, (minHeight + maxHeight) * 0.5f);
    }

    private Vector3 GetColumnCenter(Vector2Int coord)
    {
        float size = previewWorld.ChunkSize;
        float x = (coord.x + 0.5f) * size;
        float z = (coord.y + 0.5f) * size;
        return new Vector3(x, previewWorld.GetTerrainHeight(Mathf.FloorToInt(x), Mathf.FloorToInt(z)), z);
    }

    private void MoveCamera(bool immediately)
    {
        Vector3 direction = cameraOffset.sqrMagnitude > 0.001f ? cameraOffset.normalized : new Vector3(-1, 1, -1).normalized;
        Vector3 offset = direction * cameraDistance;
        float followSpeed = CatchUpSpeed(cameraCenter + offset, areaCenter + offset,
            latestColumnCenter, previewWorld.ChunkSize, cameraFollowSpeed);
        float followBlend = immediately ? 1f : 1f - Mathf.Exp(-followSpeed * Time.unscaledDeltaTime);
        float blend = immediately ? 1f : 1f - Mathf.Exp(-Mathf.Max(0.01f, cameraFollowSpeed) * Time.unscaledDeltaTime);
        cameraCenter = Vector3.Lerp(cameraCenter, areaCenter, followBlend);
        cameraDistance = Mathf.Lerp(cameraDistance, GetCameraDistance(), blend);
        transform.position = cameraCenter + direction * cameraDistance;
        transform.rotation = Quaternion.LookRotation(-direction);
        previewCamera.farClipPlane = Mathf.Max(500f, cameraDistance * 3f);
    }

    private static float CatchUpSpeed(Vector3 current, Vector3 desired, Vector3 latest, float chunkSize, float baseSpeed)
    {
        // Exclude the distance required by the existing framing, so world growth alone does not accelerate the camera.
        float lag = Mathf.Max(0f, Vector3.Distance(current, latest) - Vector3.Distance(desired, latest));
        return Mathf.Max(0.01f, baseSpeed) * (1f + lag / Mathf.Max(1f, chunkSize));
    }

    private static Vector3 AreaCenter(Vector2Int min, Vector2Int max, float size, float height) =>
        new Vector3((min.x + max.x + 1) * size * 0.5f, height,
            (min.y + max.y + 1) * size * 0.5f);

    private float GetCameraDistance()
    {
        if (!fitEntireArea) return cameraOffset.magnitude;
        float width = (maxColumn.x - minColumn.x + 1) * previewWorld.ChunkSize;
        float depth = (maxColumn.y - minColumn.y + 1) * previewWorld.ChunkSize;
        float diameter = Mathf.Sqrt(width * width + depth * depth +
                                    (maxHeight - minHeight) * (maxHeight - minHeight));
        float halfFov = previewCamera.fieldOfView * Mathf.Deg2Rad * 0.5f;
        float halfHorizontalFov = Mathf.Atan(Mathf.Tan(halfFov) * Mathf.Max(0.1f, previewCamera.aspect));
        float fitDistance = diameter * 0.6f / Mathf.Sin(Mathf.Min(halfFov, halfHorizontalFov));
        return Mathf.Max(cameraOffset.magnitude, fitDistance);
    }

    private void UpdateFades()
    {
        for (int i = fadingColumns.Count - 1; i >= 0; i--)
        {
            FadingColumn fading = fadingColumns[i];
            float progress = FadeProgress(Time.unscaledTime - fading.startTime, chunkFadeDuration);
            ApplyFade(fading, progress);
            if (progress >= 1f) fadingColumns.RemoveAt(i);
        }
    }

    private static float FadeProgress(float elapsed, float duration) =>
        duration <= 0f ? 1f : Mathf.Clamp01(elapsed / duration);

    private void ApplyFade(FadingColumn fading, float progress)
    {
        foreach (Chunk chunk in fading.chunks)
        {
            if (chunk == null) continue;
            fadeRenderers.Clear();
            chunk.GetComponentsInChildren(true, fadeRenderers);
            foreach (MeshRenderer renderer in fadeRenderers)
            {
                renderer.GetPropertyBlock(fadeProperties);
                fadeProperties.SetFloat(FadeId, progress);
                renderer.SetPropertyBlock(fadeProperties);
            }
        }
    }
}
