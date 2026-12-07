using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

internal static class ItemVisuals
{
    private const int IconResolution = 64;
    private static readonly Dictionary<BlockData, RenderTexture> icons = new Dictionary<BlockData, RenderTexture>();
    private static readonly Vector3[] directions =
        { Vector3.up, Vector3.down, Vector3.left, Vector3.right, Vector3.forward, Vector3.back };
    private static Material previewMaterial;
    private static bool shaderErrorReported;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => ClearCache();

    internal static void ClearCache()
    {
        foreach (RenderTexture texture in icons.Values) Release(texture);
        icons.Clear();
        Release(previewMaterial);
        previewMaterial = null;
        shaderErrorReported = false;
    }

    private static void Release(Object value)
    {
        if (value == null) return;
        if (value is RenderTexture texture) texture.Release();
        if (Application.isPlaying) Object.Destroy(value);
        else Object.DestroyImmediate(value);
    }

    internal static bool IsTool(BlockData block) =>
        block != null && (block.itemType == ItemType.Tool || block.maxToolUses > 0);

    internal static Texture GetItemTexture(BlockData block)
    {
        BlockManager manager = BlockManager.Instance;
        Material source = block.blockMaterial;
        if (source == null && manager != null)
            source = block.isTransparent && manager.transparentMaterial != null
                ? manager.transparentMaterial : manager.worldMaterial;
        return GetBlockTexture(source);
    }

    internal static MeshData BuildToolMesh(BlockData block, Texture2D atlas, int gridSize)
    {
        if (atlas == null || !atlas.isReadable || gridSize <= 0 ||
            atlas.width % gridSize != 0 || atlas.height % gridSize != 0)
        {
            Debug.LogError("Tool '" + block.name + "' requires a readable texture atlas divisible by its grid size.", block);
            return null;
        }

        int width = atlas.width / gridSize;
        int height = atlas.height / gridSize;
        Vector2 tile = block.GetUV(Vector3.forward);
        int tileX = Mathf.RoundToInt(tile.x), tileY = Mathf.RoundToInt(tile.y);
        if (tile.x != tileX || tile.y != tileY || tileX < 0 || tileY < 0 ||
            tileX >= gridSize || tileY >= gridSize)
        {
            Debug.LogError("Tool '" + block.name + "' has an invalid atlas tile.", block);
            return null;
        }

        Color[] pixels = atlas.GetPixels(tileX * width, tileY * height, width, height);
        bool Solid(int x, int y) => x >= 0 && x < width && y >= 0 && y < height &&
                                    pixels[y * width + x].a >= 0.5f;
        var data = new MeshData();
        Color tint = block.tintWithBlockColor ? block.blockColor : Color.white;
        if (tint.a == 0f) tint.a = 1f;
        float depth = 1f / width;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (!Solid(x, y)) continue;
            float left = (float)x / width - 0.5f, right = (float)(x + 1) / width - 0.5f;
            float bottom = (float)y / height - 0.5f, top = (float)(y + 1) / height - 0.5f;
            float midX = (left + right) * 0.5f, midY = (bottom + top) * 0.5f;
            Vector2 uv = new Vector2((tileX * width + x + 0.5f) / atlas.width,
                (tileY * height + y + 0.5f) / atlas.height);
            Vector3 horizontal = Vector3.right * (right - left) * 0.5f;
            Vector3 vertical = Vector3.up * (top - bottom) * 0.5f;
            Vector3 halfDepth = Vector3.forward * depth * 0.5f;
            AddToolFace(data, new Vector3(midX, midY, -depth * 0.5f), -horizontal, vertical, uv, tint);
            AddToolFace(data, new Vector3(midX, midY, depth * 0.5f), horizontal, vertical, uv, tint);
            if (!Solid(x - 1, y))
                AddToolFace(data, new Vector3(left, midY, 0), halfDepth, vertical, uv, tint);
            if (!Solid(x + 1, y))
                AddToolFace(data, new Vector3(right, midY, 0), -halfDepth, vertical, uv, tint);
            if (!Solid(x, y - 1))
                AddToolFace(data, new Vector3(midX, bottom, 0), horizontal, halfDepth, uv, tint);
            if (!Solid(x, y + 1))
                AddToolFace(data, new Vector3(midX, top, 0), horizontal, -halfDepth, uv, tint);
        }
        if (data.vertices.Count == 0)
        {
            Debug.LogError("Tool '" + block.name + "' has no opaque pixels in its atlas tile.", block);
            return null;
        }
        return data;
    }

    private static void AddToolFace(MeshData data, Vector3 center, Vector3 right, Vector3 up, Vector2 uv, Color color)
    {
        int index = data.vertices.Count;
        data.vertices.Add(center - right - up);
        data.vertices.Add(center + right - up);
        data.vertices.Add(center + right + up);
        data.vertices.Add(center - right + up);
        data.triangles.Add(index); data.triangles.Add(index + 1); data.triangles.Add(index + 2);
        data.triangles.Add(index); data.triangles.Add(index + 2); data.triangles.Add(index + 3);
        for (int i = 0; i < 4; i++) { data.uvs.Add(uv); data.colors.Add(color); }
    }

    internal static Mesh CreateToolMesh(BlockData block)
    {
        int grid = BlockManager.Instance != null ? BlockManager.Instance.atlasGridSize : 1;
        MeshData data = BuildToolMesh(block, GetItemTexture(block) as Texture2D, grid);
        if (data == null) return null;
        var mesh = new Mesh { name = block.name + " tool mesh" };
        mesh.indexFormat = data.vertices.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(data.vertices);
        mesh.SetTriangles(data.triangles, 0);
        mesh.SetUVs(0, data.uvs);
        mesh.SetColors(data.colors);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    internal static Material CreateToolMaterial(BlockData block)
    {
        Shader shader = Resources.Load<Shader>("ToolCutout");
        if (shader == null || !shader.isSupported)
        {
            Debug.LogError("Tool cutout shader is missing or unsupported.", block);
            return null;
        }
        var material = new Material(shader);
        material.SetTexture("_MainTex", GetItemTexture(block));
        return material;
    }

    // Match Chunk.AddBlockFace's world-space mapping.
    internal static Vector2 FaceUV(BlockData block, Vector3 normal, Vector3 point)
    {
        Vector3 min = block.boundsMin;
        Vector3 max = block.boundsMax;
        float x = Mathf.Lerp(min.x, max.x, point.x);
        float y = Mathf.Lerp(min.y, max.y, point.y);
        float z = Mathf.Lerp(min.z, max.z, point.z);
        if (normal == Vector3.up) return new Vector2(x, z);
        if (normal == Vector3.down) return new Vector2(x, 1f - z);
        if (normal == Vector3.forward) return new Vector2(x, y);
        if (normal == Vector3.back) return new Vector2(1f - x, y);
        if (normal == Vector3.right) return new Vector2(1f - z, y);
        return new Vector2(z, y);
    }

    internal static void DrawIcon(Rect rect, BlockData block)
    {
        if (Event.current.type != EventType.Repaint) return;
        if (!icons.TryGetValue(block, out RenderTexture icon))
        {
            icon = CreateIcon(block);
            if (icon != null) icons.Add(block, icon);
        }

        Color previous = GUI.color;
        GUI.color = icon != null ? Color.white : block.blockColor;
        GUI.DrawTexture(rect, icon != null ? (Texture)icon : Texture2D.whiteTexture,
            ScaleMode.ScaleToFit, true);
        GUI.color = previous;
    }

    private static MeshData BuildIconMesh(BlockData block, float tileSize)
    {
        if (IsTool(block))
            return BuildToolMesh(block, GetItemTexture(block) as Texture2D,
                BlockManager.Instance != null ? BlockManager.Instance.atlasGridSize : 1);
        var data = new MeshData();
        if (block.voxelModel != null && !block.isLiquid)
        {
            if (!block.voxelModel.TryGetResolution(out int resolution, out string error))
            {
                block.voxelModel.ReportLoadError(error);
                return null;
            }
            float scale = 1f / resolution;
            foreach (VoxelModelSO.SurfaceFace face in block.voxelModel.GetSurfaceFaces())
                Chunk.AddMicroFace(data, face.Position, face.Direction, scale, face.Color, block, tileSize);
        }
        else
        {
            foreach (Vector3 direction in directions)
                Chunk.AddBlockFace(data, Vector3.zero, direction, block, block.boundsMin, block.boundsMax, tileSize);
        }
        return data;
    }

    private static RenderTexture CreateIcon(BlockData block)
    {
        if (previewMaterial == null)
        {
            Shader shader = Resources.Load<Shader>("InventoryPreview");
            if (shader == null || !shader.isSupported)
            {
                if (!shaderErrorReported)
                {
                    Debug.LogError("Inventory preview shader is missing or unsupported.");
                    shaderErrorReported = true;
                }
                return null;
            }
            previewMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }

        BlockManager manager = BlockManager.Instance;
        float tileSize = manager != null && manager.atlasGridSize > 0 ? 1f / manager.atlasGridSize : 1f;
        MeshData data = BuildIconMesh(block, tileSize);
        if (data == null || data.vertices.Count == 0) return null;

        var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
        mesh.indexFormat = data.vertices.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(data.vertices);
        mesh.SetTriangles(data.triangles, 0);
        mesh.SetUVs(0, data.uvs);
        mesh.SetColors(data.colors);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        Texture texture = GetItemTexture(block);
        if (texture == null && block.voxelModel == null && !block.tintWithBlockColor)
        {
            Color color = block.blockColor;
            if (color.a == 0f) color.a = 1f;
            for (int i = 0; i < data.colors.Count; i++) data.colors[i] = color;
            mesh.SetColors(data.colors);
        }

        Vector3 center = mesh.bounds.center;
        Quaternion rotation = Quaternion.LookRotation(new Vector3(-1f, -1f, 1f));
        Vector3 cameraPosition = center - rotation * Vector3.forward * 3f;
        Matrix4x4 view = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) *
                         Matrix4x4.TRS(cameraPosition, rotation, Vector3.one).inverse;
        float radius = Mathf.Max(mesh.bounds.extents.magnitude, 0.01f);
        Matrix4x4 projection = GL.GetGPUProjectionMatrix(Matrix4x4.Ortho(-radius, radius, -radius, radius, 0.01f, 10f), true);

        var icon = new RenderTexture(IconResolution, IconResolution, 24, RenderTextureFormat.ARGB32)
        {
            name = block.name + " inventory preview",
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        var properties = new MaterialPropertyBlock();
        properties.SetTexture("_MainTex", texture != null ? texture : Texture2D.whiteTexture);
        properties.SetMatrix("_PreviewVP", projection * view);
        var commands = new CommandBuffer { name = "Render inventory preview" };
        commands.SetRenderTarget(icon);
        commands.ClearRenderTarget(true, true, Color.clear);
        commands.DrawMesh(mesh, Matrix4x4.identity, previewMaterial, 0, 0, properties);
        RenderTexture previous = RenderTexture.active;
        Graphics.ExecuteCommandBuffer(commands);
        RenderTexture.active = previous;
        commands.Release();
        Release(mesh);
        return icon;
    }

    private static Texture GetBlockTexture(Material material)
    {
        string property = BlockManager.GetAtlasTextureProperty(material);
        return property != null ? material.GetTexture(property) : null;
    }
}
