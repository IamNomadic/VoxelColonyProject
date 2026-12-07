using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

internal readonly struct ChunkFogTransition
{
    internal readonly Vector4 Parameters;
    internal float End => Parameters.y;

    internal ChunkFogTransition(float start, float duration, float from, float to)
    {
        Parameters = new Vector4(start, start + Mathf.Max(0f, duration) * Mathf.Abs(to - from), from, to);
    }

    internal float OpacityAt(float time) => Mathf.SmoothStep(Parameters.z, Parameters.w,
        End > Parameters.x ? Mathf.InverseLerp(Parameters.x, End, time) : 1f);
}

internal sealed class ChunkStreamingFog : IDisposable
{
    private struct Slot
    {
        public int x, y, z, occupied;
        public Vector4 transition;
    }

    private Material material;
    private Mesh quad;
    private ComputeBuffer buffer;
    private Slot[] slots;
    private int revision = -1;
    private bool hasReadyChunks;
    private bool unavailable;
    private Camera fogCamera;
    private CameraClearFlags previousClearFlags;
    private Color previousBackground;
    private UniversalAdditionalCameraData cameraData;
    private CameraOverrideOption previousDepthOption;
    private static readonly Unity.Profiling.ProfilerMarker DrawMarker =
        new Unity.Profiling.ProfilerMarker("ChunkStreamingFog.Draw");
    private static readonly Unity.Profiling.ProfilerMarker RebuildMarker =
        new Unity.Profiling.ProfilerMarker("ChunkStreamingFog.Rebuild");
    private static readonly Unity.Profiling.ProfilerMarker UploadMarker =
        new Unity.Profiling.ProfilerMarker("ChunkStreamingFog.BufferUpload");
    private static readonly int ChunkSizeId = Shader.PropertyToID("_ChunkSize");
    private static readonly int EncroachmentId = Shader.PropertyToID("_Encroachment");
    private static readonly int OpaqueDepthId = Shader.PropertyToID("_OpaqueDepth");
    private static readonly int FogTimeId = Shader.PropertyToID("_FogTime");
    private static readonly int FogColorId = Shader.PropertyToID("_FogColor");
    private static readonly int LoadedChunksId = Shader.PropertyToID("_LoadedChunks");
    private static readonly int ChunkMaskId = Shader.PropertyToID("_ChunkMask");
    private static readonly int BoundsMinId = Shader.PropertyToID("_ChunkBoundsMin");
    private static readonly int BoundsMaxId = Shader.PropertyToID("_ChunkBoundsMax");

    internal void Draw(Camera camera, Dictionary<Vector3Int, Chunk> chunks,
        Dictionary<Vector3Int, ChunkFogTransition> transitions, int chunkRevision,
        int chunkSize, Color color, float encroachment, float opaqueDepth, float time)
    {
        if (camera == null || unavailable) return;
        using var marker = DrawMarker.Auto();
        if (material == null)
        {
            var shader = Resources.Load<Shader>("StreamingFog");
            if (shader == null || !shader.isSupported)
            {
                Debug.LogWarning("Streaming fog is unavailable on the current graphics device.");
                unavailable = true;
                return;
            }
            material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            quad = new Mesh { name = "Streaming fog quad", hideFlags = HideFlags.HideAndDontSave };
            quad.vertices = new[] { new Vector3(-1, -1), new Vector3(-1, 1),
                new Vector3(1, -1), new Vector3(1, 1) };
            quad.triangles = new[] { 0, 1, 2, 2, 1, 3 };
        }

        if (fogCamera != camera)
        {
            RestoreCamera();
            fogCamera = camera;
            previousClearFlags = camera.clearFlags;
            previousBackground = camera.backgroundColor;
            cameraData = camera.GetUniversalAdditionalCameraData();
            previousDepthOption = cameraData.requiresDepthOption;
            cameraData.requiresDepthOption = CameraOverrideOption.On;
        }
        camera.clearFlags = CameraClearFlags.Skybox;
        camera.backgroundColor = new Color(color.r, color.g, color.b, 1f);

        if (revision != chunkRevision)
        {
            Rebuild(chunks, transitions);
            revision = chunkRevision;
        }
        if (!hasReadyChunks) return;

        material.SetFloat(ChunkSizeId, chunkSize);
        material.SetFloat(EncroachmentId, encroachment);
        material.SetFloat(OpaqueDepthId, opaqueDepth);
        material.SetFloat(FogTimeId, time);
        // Use the same color-space conversion as URP's camera clear.
        material.SetVector(FogColorId, CoreUtils.ConvertSRGBToActiveColorSpace(camera.backgroundColor));
        var transform = camera.transform;
        var matrix = Matrix4x4.TRS(transform.position + transform.forward * (camera.nearClipPlane + 0.1f),
            transform.rotation, Vector3.one);
        Graphics.DrawMesh(quad, matrix, material, camera.gameObject.layer, camera, 0, null,
            ShadowCastingMode.Off, false);
    }

    private void Rebuild(Dictionary<Vector3Int, Chunk> chunks,
        Dictionary<Vector3Int, ChunkFogTransition> transitions)
    {
        using var marker = RebuildMarker.Auto();
        int capacity = Mathf.NextPowerOfTwo(Mathf.Max(2, chunks.Count * 2));
        if (slots == null || slots.Length < capacity)
        {
            buffer?.Release();
            slots = new Slot[capacity];
            buffer = new ComputeBuffer(capacity, sizeof(int) * 4 + sizeof(float) * 4);
            material.SetBuffer(LoadedChunksId, buffer);
            material.SetFloat(ChunkMaskId, capacity - 1);
        }
        else Array.Clear(slots, 0, slots.Length);

        hasReadyChunks = false;
        Vector3Int min = default;
        Vector3Int max = default;
        uint mask = (uint)(slots.Length - 1);
        foreach (var entry in chunks)
        {
            if (entry.Value == null || entry.Value.MeshRevision == 0) continue;
            var cell = entry.Key;
            min = hasReadyChunks ? Vector3Int.Min(min, cell) : cell;
            max = hasReadyChunks ? Vector3Int.Max(max, cell) : cell;
            hasReadyChunks = true;
            uint slot = Hash(cell) & mask;
            while (slots[slot].occupied != 0) slot = (slot + 1) & mask;
            slots[slot] = new Slot
            {
                x = cell.x, y = cell.y, z = cell.z, occupied = 1,
                transition = transitions.TryGetValue(cell, out var fade) ? fade.Parameters : Vector4.zero
            };
        }
        using (UploadMarker.Auto())
        using (VoxelPerformance.Measure(VoxelCost.FogUpload))
            buffer.SetData(slots);
        VoxelPerformance.Count(VoxelWork.FogUploadBytes, (long)slots.Length * 32);
        if (hasReadyChunks)
        {
            material.SetVector(BoundsMinId, (Vector3)min);
            material.SetVector(BoundsMaxId, (Vector3)(max + Vector3Int.one));
        }
    }

    // Keep in sync with ChunkHash in StreamingFog.shader.
    private static uint Hash(Vector3Int cell)
    {
        unchecked
        {
            uint hash = (uint)cell.x * 73856093u ^ (uint)cell.y * 19349663u ^ (uint)cell.z * 83492791u;
            hash ^= hash >> 16;
            hash *= 0x7feb352du;
            return hash ^ (hash >> 15);
        }
    }

    private void RestoreCamera()
    {
        if (cameraData != null) cameraData.requiresDepthOption = previousDepthOption;
        if (fogCamera == null) return;
        fogCamera.clearFlags = previousClearFlags;
        fogCamera.backgroundColor = previousBackground;
    }

    public void Dispose()
    {
        RestoreCamera();
        buffer?.Release();
        if (material != null) UnityEngine.Object.Destroy(material);
        if (quad != null) UnityEngine.Object.Destroy(quad);
    }
}
