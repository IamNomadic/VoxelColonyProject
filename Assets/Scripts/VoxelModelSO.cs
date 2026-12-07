using UnityEngine;
using System.Collections.Generic;

[CreateAssetMenu(fileName = "NewVoxelModel", menuName = "Voxel/Voxel Model")]
public class VoxelModelSO : ScriptableObject
{
    [Header("Data Source")]
    public TextAsset modelJson;

    // --- RUNTIME DATA ---
    public int resolution = 8;
    private Color32[] cachedVoxels;
    private string loadError;
    private bool errorReported;
    private List<SurfaceFace> cachedFaces;

    internal readonly struct SurfaceFace
    {
        internal readonly Vector3 Position;
        internal readonly Vector3 Direction;
        internal readonly Color32 Color;

        internal SurfaceFace(Vector3 position, Vector3 direction, Color32 color)
        {
            Position = position;
            Direction = direction;
            Color = color;
        }
    }

    private static readonly Vector3Int[] FaceDirections =
    {
        Vector3Int.up, Vector3Int.down, Vector3Int.left,
        Vector3Int.right, Vector3Int.forward, Vector3Int.back
    };

    internal IReadOnlyList<SurfaceFace> GetSurfaceFaces()
    {
        int size = Resolution;
        if (cachedFaces != null) return cachedFaces;
        using var marker = new Unity.Profiling.ProfilerMarker("VoxelModel.BuildSurfaceCache").Auto();
        cachedFaces = new List<SurfaceFace>();
        float scale = 1f / size;
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        for (int z = 0; z < size; z++)
        {
            Color32 color = GetVoxel(x, y, z);
            if (color.a == 0) continue;
            foreach (Vector3Int direction in FaceDirections)
                if (GetVoxel(x + direction.x, y + direction.y, z + direction.z).a == 0)
                    cachedFaces.Add(new SurfaceFace(new Vector3(x, y, z) * scale, direction, color));
        }
        return cachedFaces;
    }
    public int Resolution
    {
        get
        {
            if (cachedVoxels == null) LoadModel();
            return resolution;
        }
    }

    private void OnValidate()
    {
        cachedVoxels = null;
        cachedFaces = null;
        loadError = null;
        errorReported = false;
    }

    public bool TryGetResolution(out int value, out string error)
    {
        if (cachedVoxels == null && loadError == null)
        {
            try { LoadModel(); }
            catch (System.IO.InvalidDataException exception) { loadError = exception.Message; }
            catch (System.ArgumentException exception)
            {
                loadError = $"Voxel model '{name}' contains invalid JSON: {exception.Message}";
            }
        }
        value = cachedVoxels != null ? resolution : 0;
        error = loadError;
        return cachedVoxels != null;
    }

    internal void ReportLoadError(string error)
    {
        if (errorReported) return;
        Debug.LogError(error, this);
        errorReported = true;
    }

    public Color32 GetVoxel(int x, int y, int z)
    {
        if (cachedVoxels == null) LoadModel();

        // Safety for different resolutions
        if (x < 0 || x >= resolution || y < 0 || y >= resolution || z < 0 || z >= resolution)
            return new Color32(0, 0, 0, 0);

        // Dynamic Indexing: x + (y * Width) + (z * Width * Height)
        int index = x + (y * resolution) + (z * resolution * resolution);

        if (index < 0 || index >= cachedVoxels.Length) return new Color32(0, 0, 0, 0);

        return cachedVoxels[index];
    }

    private void LoadModel()
    {
        cachedFaces = null;
        if (modelJson == null)
        {
            throw new System.IO.InvalidDataException($"Voxel model '{name}' has no JSON source.");
        }

        MicroModelData data = JsonUtility.FromJson<MicroModelData>(modelJson.text);

        if (data != null && data.voxels != null)
        {
            int loadedResolution;
            if (data.resolution != 0)
            {
                long square = (long)data.resolution * data.resolution;
                if (data.resolution < 1 || square > data.voxels.Length ||
                    square * data.resolution != data.voxels.Length)
                    throw new System.IO.InvalidDataException(
                        $"Voxel model '{name}' resolution {data.resolution} does not match its voxel count: {data.voxels.Length}.");
                loadedResolution = data.resolution;
            }
            else
            {
                // Fallback: Calculate resolution from array length
                // 512 = 8^3, 4096 = 16^3, 32768 = 32^3
                int len = data.voxels.Length;
                if (len == 32768) loadedResolution = 32;
                else if (len == 4096) loadedResolution = 16;
                else if (len == 512) loadedResolution = 8;
                else throw new System.IO.InvalidDataException($"Voxel model '{name}' has an invalid voxel count: {len}.");
            }
            resolution = loadedResolution;
            cachedVoxels = data.voxels;
        }
        else throw new System.IO.InvalidDataException($"Voxel model '{name}' has no voxel data.");
    }
}

[System.Serializable]
public class MicroModelData
{
    public int resolution;
    public Color32[] voxels;
}