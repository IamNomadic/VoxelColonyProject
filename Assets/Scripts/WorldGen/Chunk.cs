using UnityEngine;
using System.Collections.Generic;

public enum BlockOrigin : byte
{
    Unknown,
    Natural,
    PlayerPlaced
}

public class MeshData
{
    public List<Vector3> vertices = new List<Vector3>();
    public List<int> triangles = new List<int>();
    public List<Vector2> uvs = new List<Vector2>();
    public List<Color> colors = new List<Color>();
    public List<Vector3Int> lightCells = new List<Vector3Int>();
    public List<Vector3Int> lightOwners = new List<Vector3Int>();
    public List<Vector2> lighting = new List<Vector2>();

    internal Dictionary<(Vector3 position, Vector3Int normal), Vector2> completedLighting =
        new Dictionary<(Vector3, Vector3Int), Vector2>();

    internal LightStaging spareLighting;

    internal sealed class LightStaging
    {
        internal List<Vector2> values = new List<Vector2>();

        internal Dictionary<(Vector3 position, Vector3Int normal), Vector2> completed =
            new Dictionary<(Vector3, Vector3Int), Vector2>();
    }

    internal LightStaging RentLighting()
    {
        LightStaging staging = spareLighting;
        spareLighting = null;
        if (staging == null) staging = new LightStaging();
        staging.values.Clear();
        staging.completed.Clear();
        return staging;
    }

    internal void ReturnLighting(LightStaging staging)
    {
        // Keep at most one spare per layer; oversized transient micro-models must not pin memory.
        if (spareLighting == null && staging.values.Capacity <= 65536 && staging.completed.Count <= 65536)
            spareLighting = staging;
    }

    public void Clear()
    {
        vertices.Clear();
        triangles.Clear();
        uvs.Clear();
        colors.Clear();
        lightCells.Clear();
        lightOwners.Clear();
        lighting.Clear();
    }
}

[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider))]
public class Chunk : MonoBehaviour
{
    public const int CHUNK_SIZE = 16;
    public const int CHUNK_HEIGHT = CHUNK_SIZE;
    public const int WORLD_HEIGHT = 256;

    public int Size { get; private set; } = CHUNK_SIZE;
    internal int MeshRevision { get; private set; }
    private byte[] blocks;
    private byte[] blockOrigins;
    private byte[] fluidLevels;
    private short[] waterBodyIDs;
    private int blockCount;
    private int tickingBlockCount;
    private bool tickEligibilityNeedsRecount;
    private readonly Dictionary<Vector3Int, int> lightSources = new Dictionary<Vector3Int, int>();
    internal IEnumerable<KeyValuePair<Vector3Int, int>> LightSources => lightSources;
    internal bool HasBlocks => blockCount > 0;

    internal bool HasTickingBlocks
    {
        get
        {
            RefreshTickEligibility();
            return tickingBlockCount > 0;
        }
    }

    private MeshData terrainMesh = new MeshData(); // Layer 1: Solid
    private MeshData transparentMesh = new MeshData(); // Layer 2: Cutout (Leaves/Cacti)
    private MeshData liquidMesh = new MeshData(); // Layer 3: Translucent (Water)
    private readonly HashSet<Mesh> ownedMeshes = new HashSet<Mesh>();

    private readonly Stack<Dictionary<(Vector3 position, Vector3Int normal), Vector2>> lightingSamplePool =
        new Stack<Dictionary<(Vector3, Vector3Int), Vector2>>();

    private MeshFilter terrainFilter;
    private MeshCollider terrainCollider;

    private GameObject transparentObj;
    private MeshFilter transparentFilter;
    private MeshRenderer transparentRenderer;
    private MeshCollider transparentCollider; // Fix: Collider for transparent layer

    private GameObject liquidObj;
    private MeshFilter liquidFilter;
    private MeshRenderer liquidRenderer;

    public Vector3Int chunkCoord;
    public VoxelWorld world;
    public bool isModified = false;

    public class ChunkSaveData
    {
        public byte[] blocks;
        public byte[] blockOrigins;
        public byte[] fluidLevels;
        public short[] waterBodyIDs;
    }

    public ChunkSaveData GetSaveData()
    {
        if (blocks == null) InitializeStorage(Size);
        return new ChunkSaveData
        {
            blocks = (byte[])blocks.Clone(), blockOrigins = (byte[])blockOrigins.Clone(),
            fluidLevels = (byte[])fluidLevels.Clone(), waterBodyIDs = (short[])waterBodyIDs.Clone()
        };
    }

    public void LoadSaveData(ChunkSaveData data)
    {
        blocks = (byte[])data.blocks.Clone();
        blockOrigins = data.blockOrigins != null ? (byte[])data.blockOrigins.Clone() : new byte[blocks.Length];
        fluidLevels = (byte[])data.fluidLevels.Clone();
        waterBodyIDs = (short[])data.waterBodyIDs.Clone();
        isModified = true;
        blockCount = 0;
        tickingBlockCount = 0;
        tickEligibilityNeedsRecount = true;
        foreach (byte id in blocks)
        {
            if (id != 0) blockCount++;
        }

        RefreshTickEligibility();
        lightSources.Clear();
        for (int y = 0; y < Size; y++)
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
            TrackLightSource(x, y, z, GetBlock(x, y, z));
        world?.InvalidateChunkLighting(chunkCoord);
    }

    void Awake()
    {
        // 1. Solid Layer setup
        terrainFilter = GetComponent<MeshFilter>();
        terrainCollider = GetComponent<MeshCollider>();
    }

    private void OnDestroy()
    {
        foreach (Mesh mesh in ownedMeshes)
        {
            if (mesh == null) continue;
            if (Application.isPlaying) Destroy(mesh);
            else DestroyImmediate(mesh);
        }

        ownedMeshes.Clear();
    }

    internal void InitializeStorage(int size)
    {
        Size = size;
        int volume = size * size * size;
        blocks = new byte[volume];
        lightSources.Clear();
        blockOrigins = new byte[volume];
        blockCount = 0;
        tickingBlockCount = 0;
        tickEligibilityNeedsRecount = false;
        fluidLevels = new byte[volume];
        waterBodyIDs = new short[volume];
        System.Array.Fill(waterBodyIDs, (short)-1);
    }

    void Start()
    {
        if (blocks == null) InitializeStorage(Size);
        if (BlockManager.Instance != null)
        {
            // Using sharedMaterial for better performance in a voxel game
            GetComponent<MeshRenderer>().sharedMaterial = BlockManager.Instance.worldMaterial;
            world?.ApplyTileMaterial(GetComponent<MeshRenderer>(), false);
        }
    }

    int GetIndex(int x, int y, int z)
    {
        return x + Size * (z + Size * y);
    }

    public byte GetBlockID(int x, int y, int z)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size) return 0;
        return blocks[GetIndex(x, y, z)];
    }

    public BlockData GetBlock(int x, int y, int z)
    {
        return BlockManager.Instance.GetBlockData(GetBlockID(x, y, z));
    }

    public BlockOrigin GetBlockOrigin(int x, int y, int z)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size || blockOrigins == null)
            return BlockOrigin.Unknown;
        return (BlockOrigin)blockOrigins[GetIndex(x, y, z)];
    }

    public byte GetFluidLevel(int x, int y, int z)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size) return 0;
        return fluidLevels[GetIndex(x, y, z)];
    }

    public void SetFluidLevel(int x, int y, int z, byte level)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size) return;
        fluidLevels[GetIndex(x, y, z)] = level;
        isModified = true;
    }

    public short GetBodyID(int x, int y, int z)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size) return -1;
        return waterBodyIDs[GetIndex(x, y, z)];
    }

    public void SetBodyID(int x, int y, int z, short id)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size) return;
        waterBodyIDs[GetIndex(x, y, z)] = id;
        isModified = true;
    }

    public void WakeNeighbors(int x, int y, int z)
    {
        LiquidSimulator.Instance?.WakeForTerrainChange(this, x, y, z);
    }

    public void SetBlock(int x, int y, int z, BlockData block, bool isSimulation = false,
        BlockOrigin origin = BlockOrigin.Natural)
    {
        if (x < 0 || x >= Size || y < 0 || y >= Size || z < 0 || z >= Size) return;

        int index = GetIndex(x, y, z);
        byte prevID = blocks[index];
        byte newID = BlockManager.Instance.GetBlockId(block);

        if (block != null && newID == 0) return;

        RefreshTickEligibility();
        BlockData previous = BlockManager.Instance.GetBlockData(prevID);
        if (NeedsRandomTicks(previous)) tickingBlockCount--;
        if (NeedsRandomTicks(block)) tickingBlockCount++;
        if (prevID != 0)
        {
            BlockData prevData = BlockManager.Instance.GetBlockData(prevID);
            if (prevData != null && prevData.isWaterSource) LiquidSimulator.Instance?.RemoveSource(this, x, y, z);
        }

        if (prevID == 0 && newID != 0) blockCount++;
        else if (prevID != 0 && newID == 0) blockCount--;
        blocks[index] = newID;
        blockOrigins[index] = block == null ? (byte)BlockOrigin.Unknown : (byte)origin;
        waterBodyIDs[index] = -1;
        isModified = true;
        TrackLightSource(x, y, z, block);
        if (prevID != newID && (WorldTileLighting.Opacity(previous) != WorldTileLighting.Opacity(block) ||
                                (previous != null ? previous.lightIntensity : 0) !=
                                (block != null ? block.lightIntensity : 0)))
            world?.InvalidateTileLighting(chunkCoord * Size + new Vector3Int(x, y, z));

        if (!isSimulation)
        {
            if (block == null) fluidLevels[index] = 0;
            else if (block.isLiquid) fluidLevels[index] = 255;
            else fluidLevels[index] = 255;
        }
        else
        {
            if (block == null || block.isLiquid) fluidLevels[index] = 0;
        }

        if (!isSimulation && block != null && block.isWaterSource) LiquidSimulator.Instance?.AddSource(this, x, y, z);
        if (prevID != newID && (LiquidSimulator.Instance == null || !LiquidSimulator.Instance.isRunningUpdate))
            WakeNeighbors(x, y, z);
    }

    private static bool NeedsRandomTicks(BlockData block) =>
        block != null && (block.isGrowable || block.isTreeLeaf || block.grassDirt != null);

    private void TrackLightSource(int x, int y, int z, BlockData block)
    {
        Vector3Int cell = chunkCoord * Size + new Vector3Int(x, y, z);
        if (block != null && block.lightIntensity > 0)
            lightSources[cell] = Mathf.Clamp(block.lightIntensity, 0, WorldTileLighting.MaxIntensity);
        else lightSources.Remove(cell);
    }

    private void RefreshTickEligibility()
    {
        if (!tickEligibilityNeedsRecount || BlockManager.Instance == null) return;
        tickingBlockCount = 0;
        foreach (byte id in blocks)
            if (NeedsRandomTicks(BlockManager.Instance.GetBlockData(id)))
                tickingBlockCount++;
        tickEligibilityNeedsRecount = false;
    }

    public void RegenerateMesh()
    {
        using var marker = GeometryMarker.Auto();
        using var cost = VoxelPerformance.Measure(VoxelCost.MeshGeometry);
        terrainMesh.Clear();
        transparentMesh.Clear();
        liquidMesh.Clear();
        if (!HasBlocks)
        {
            UpdateMeshes();
            return;
        }

        BlockManager mgr = BlockManager.Instance;

        for (int y = 0; y < Size; y++)
        {
            for (int z = 0; z < Size; z++)
            {
                for (int x = 0; x < Size; x++)
                {
                    byte id = blocks[GetIndex(x, y, z)];
                    if (id == 0) continue;

                    BlockData block = mgr.GetBlockData(id);
                    if (block == null) continue;

                    Vector3 pos = new Vector3(x, y, z);

                    if (block.isLiquid)
                    {
                        AddLiquidBlock(x, y, z, block);
                        continue;
                    }

                    if (block.voxelModel != null && !block.isLiquid)
                    {
                        AddMicroMesh(terrainMesh, pos, block.voxelModel, block);
                        continue;
                    }

                    // Assign to proper render layer
                    MeshData targetMesh;
                    if (block.isTransparent) targetMesh = transparentMesh;
                    else targetMesh = terrainMesh;

                    Vector3 bMin = block.boundsMin;
                    Vector3 bMax = block.boundsMax;

                    if (bMax.y - bMin.y <= 0.01f) continue;

                    if (ShouldDrawFace(x, y + 1, z, bMin, bMax, Vector3.up, block))
                        AddFace(targetMesh, pos, Vector3.up, block, bMin, bMax);
                    if (ShouldDrawFace(x, y - 1, z, bMin, bMax, Vector3.down, block))
                        AddFace(targetMesh, pos, Vector3.down, block, bMin, bMax);
                    if (ShouldDrawFace(x - 1, y, z, bMin, bMax, Vector3.left, block))
                        AddFace(targetMesh, pos, Vector3.left, block, bMin, bMax);
                    if (ShouldDrawFace(x + 1, y, z, bMin, bMax, Vector3.right, block))
                        AddFace(targetMesh, pos, Vector3.right, block, bMin, bMax);
                    if (ShouldDrawFace(x, y, z + 1, bMin, bMax, Vector3.forward, block))
                        AddFace(targetMesh, pos, Vector3.forward, block, bMin, bMax);
                    if (ShouldDrawFace(x, y, z - 1, bMin, bMax, Vector3.back, block))
                        AddFace(targetMesh, pos, Vector3.back, block, bMin, bMax);
                }
            }
        }

        UpdateMeshes();
    }

    // Rebuild only liquid geometry; terrain meshes and colliders remain untouched.
    internal void RegenerateLiquidMesh()
    {
        using var marker = GeometryMarker.Auto();
        using var cost = VoxelPerformance.Measure(VoxelCost.MeshGeometry);
        liquidMesh.Clear();
        if (HasBlocks)
        {
            BlockManager mgr = BlockManager.Instance;
            for (int y = 0; y < Size; y++)
            for (int z = 0; z < Size; z++)
            for (int x = 0; x < Size; x++)
            {
                byte id = blocks[GetIndex(x, y, z)];
                if (id == 0) continue;
                BlockData block = mgr.GetBlockData(id);
                if (block != null && block.isLiquid) AddLiquidBlock(x, y, z, block);
            }
        }

        UploadLiquidLayer();
        MeshRevision++;
        if (Application.isPlaying && world != null)
        {
            world.QueueTileLightingMesh(this);
            world.ApplyTileMaterial(liquidRenderer, false, true);
        }
        else
        {
            var samples = new Dictionary<(Vector3 position, Vector3Int normal), Vector2>();
            foreach (int step in RefreshTileLightingSteps(liquidFilter, liquidMesh, samples)) { }
        }
    }

    private void AddLiquidBlock(int x, int y, int z, BlockData block)
    {
        Vector3 pos = new Vector3(x, y, z);
        Vector3 bMin = block.boundsMin;
        Vector3 bMax = block.boundsMax;
        bMin.y = 0f;
        bMax.y = GetLiquidHeight(x, y, z);
        if (bMax.y <= bMin.y) return;

        if (ShouldDrawFace(x, y + 1, z, bMin, bMax, Vector3.up, block))
            AddFace(liquidMesh, pos, Vector3.up, block, bMin, bMax);
        if (ShouldDrawFace(x, y - 1, z, bMin, bMax, Vector3.down, block))
            AddFace(liquidMesh, pos, Vector3.down, block, bMin, bMax);
        AddLiquidSide(x, y, z, Vector3.left, block, bMin, bMax);
        AddLiquidSide(x, y, z, Vector3.right, block, bMin, bMax);
        AddLiquidSide(x, y, z, Vector3.forward, block, bMin, bMax);
        AddLiquidSide(x, y, z, Vector3.back, block, bMin, bMax);
    }

    private void AddLiquidSide(int x, int y, int z, Vector3 dir, BlockData block, Vector3 bMin, Vector3 bMax)
    {
        int nx = x + (int)dir.x;
        int nz = z + (int)dir.z;
        bool touchesBoundary = (dir == Vector3.left && bMin.x <= 0f) ||
                               (dir == Vector3.right && bMax.x >= 1f) ||
                               (dir == Vector3.back && bMin.z <= 0f) ||
                               (dir == Vector3.forward && bMax.z >= 1f);
        BlockData neighbor = touchesBoundary ? GetNeighborBlock(nx, y, nz) : null;
        if (neighbor != null && neighbor.isLiquid)
        {
            bMin.y = Mathf.Max(bMin.y, GetLiquidHeight(nx, y, nz));
            if (bMin.y >= bMax.y) return;
        }
        else if (!ShouldDrawFace(nx, y, nz, bMin, bMax, dir, block)) return;

        AddFace(liquidMesh, new Vector3(x, y, z), dir, block, bMin, bMax);
    }

    private float GetLiquidHeight(int x, int y, int z)
    {
        BlockData above = GetNeighborBlock(x, y + 1, z);
        if (above != null && above.isLiquid) return 1f;
        if (x >= 0 && x < Size && y >= 0 && y < Size && z >= 0 && z < Size)
            return GetFluidLevel(x, y, z) / 255f;
        if (world == null) return 0f;

        int cx = Mathf.FloorToInt((float)x / Size);
        int cy = Mathf.FloorToInt((float)y / Size);
        int cz = Mathf.FloorToInt((float)z / Size);
        Chunk neighbor = world.GetChunkByCoord(chunkCoord.x + cx, chunkCoord.y + cy, chunkCoord.z + cz);
        return neighbor != null
            ? neighbor.GetFluidLevel(x - cx * Size, y - cy * Size, z - cz * Size) / 255f
            : 0f;
    }

    void AddMicroMesh(MeshData target, Vector3 blockPos, VoxelModelSO model, BlockData block)
    {
        if (!model.TryGetResolution(out int res, out string error))
        {
            model.ReportLoadError(error);
            return;
        }

        float scale = 1f / res;
        IReadOnlyList<VoxelModelSO.SurfaceFace> faces = model.GetSurfaceFaces();
        for (int i = 0; i < faces.Count; i++)
        {
            VoxelModelSO.SurfaceFace face = faces[i];
            AddMicroFace(target, blockPos + face.Position, face.Direction, scale, face.Color, block,
                1f / BlockManager.Instance.atlasGridSize);
            RecordLightFace(target, blockPos, face.Direction);
        }
    }

    internal static void AddMicroFace(MeshData target, Vector3 pos, Vector3 dir, float scale, Color32 color,
        BlockData block, float uvSz)
    {
        Vector3 tl = Vector3.zero, tr = Vector3.zero, bl = Vector3.zero, br = Vector3.zero;
        if (dir == Vector3.up)
        {
            tl = pos + new Vector3(0, scale, 1 * scale);
            tr = pos + new Vector3(1 * scale, scale, 1 * scale);
            bl = pos + new Vector3(0, scale, 0);
            br = pos + new Vector3(1 * scale, scale, 0);
        }
        else if (dir == Vector3.down)
        {
            tl = pos + new Vector3(0, 0, 0);
            tr = pos + new Vector3(1 * scale, 0, 0);
            bl = pos + new Vector3(0, 0, 1 * scale);
            br = pos + new Vector3(1 * scale, 0, 1 * scale);
        }
        else if (dir == Vector3.forward)
        {
            tl = pos + new Vector3(0, 1 * scale, 1 * scale);
            tr = pos + new Vector3(1 * scale, 1 * scale, 1 * scale);
            bl = pos + new Vector3(0, 0, 1 * scale);
            br = pos + new Vector3(1 * scale, 0, 1 * scale);
        }
        else if (dir == Vector3.back)
        {
            tl = pos + new Vector3(1 * scale, 1 * scale, 0);
            tr = pos + new Vector3(0, 1 * scale, 0);
            bl = pos + new Vector3(1 * scale, 0, 0);
            br = pos + new Vector3(0, 0, 0);
        }
        else if (dir == Vector3.right)
        {
            tl = pos + new Vector3(1 * scale, 1 * scale, 1 * scale);
            tr = pos + new Vector3(1 * scale, 1 * scale, 0);
            bl = pos + new Vector3(1 * scale, 0, 1 * scale);
            br = pos + new Vector3(1 * scale, 0, 0);
        }
        else
        {
            tl = pos + new Vector3(0, 1 * scale, 0);
            tr = pos + new Vector3(0, 1 * scale, 1 * scale);
            bl = pos + new Vector3(0, 0, 0);
            br = pos + new Vector3(0, 0, 1 * scale);
        }

        int vCount = target.vertices.Count;
        target.vertices.Add(tl);
        target.vertices.Add(tr);
        target.vertices.Add(bl);
        target.vertices.Add(br);

        if (dir == Vector3.up || dir == Vector3.down)
        {
            target.triangles.Add(vCount);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 3);
        }
        else
        {
            target.triangles.Add(vCount);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 3);
        }

        target.colors.Add(color);
        target.colors.Add(color);
        target.colors.Add(color);
        target.colors.Add(color);
        Vector2 gridUV = block.GetUV(dir);
        Vector2 uv00 = (gridUV + Vector2.one * 0.5f) * uvSz;
        target.uvs.Add(uv00);
        target.uvs.Add(uv00);
        target.uvs.Add(uv00);
        target.uvs.Add(uv00);
    }

    bool ShouldDrawFace(int x, int y, int z, Vector3 bMin, Vector3 bMax, Vector3 faceDir, BlockData myBlock)
    {
        // 1. Inset Check: If the face is shaped inside the cell boundary, it NEVER touches a neighbor! 
        if (faceDir == Vector3.up && bMax.y < 1.0f) return true;
        if (faceDir == Vector3.down && bMin.y > 0.0f) return true;
        if (faceDir == Vector3.right && bMax.x < 1.0f) return true;
        if (faceDir == Vector3.left && bMin.x > 0.0f) return true;
        if (faceDir == Vector3.forward && bMax.z < 1.0f) return true;
        if (faceDir == Vector3.back && bMin.z > 0.0f) return true;

        BlockData neighbor = GetNeighborBlock(x, y, z);
        if (neighbor == null) return true;
        if (myBlock.isLiquid)
        {
            if (neighbor.isLiquid) return false;

            if (neighbor.isTransparent) return true;
        }
        else
        {
            if (neighbor.isLiquid) return true;
            if (neighbor.isTransparent)
            {
                if (myBlock == neighbor && myBlock.cullSameTransparent)
                {
                    /* Allow bounds check below to cull it */
                }
                else return true;
            }

            if (neighbor.voxelModel != null) return true;
        }

        // 2. Neighbor Precision Check: Does the solid neighbor completely cover this face?
        Vector3 nMin = neighbor.boundsMin;
        Vector3 nMax = neighbor.boundsMax;
        if ((faceDir == Vector3.up && nMin.y > 0f) ||
            (faceDir == Vector3.down && nMax.y < 1f) ||
            (faceDir == Vector3.right && nMin.x > 0f) ||
            (faceDir == Vector3.left && nMax.x < 1f) ||
            (faceDir == Vector3.forward && nMin.z > 0f) ||
            (faceDir == Vector3.back && nMax.z < 1f)) return true;

        if (faceDir == Vector3.up || faceDir == Vector3.down)
        {
            if (nMin.x <= bMin.x && nMax.x >= bMax.x && nMin.z <= bMin.z && nMax.z >= bMax.z) return false;
        }
        else if (faceDir == Vector3.forward || faceDir == Vector3.back)
        {
            if (nMin.x <= bMin.x && nMax.x >= bMax.x && nMin.y <= bMin.y && nMax.y >= bMax.y) return false;
        }
        else if (faceDir == Vector3.right || faceDir == Vector3.left)
        {
            if (nMin.z <= bMin.z && nMax.z >= bMax.z && nMin.y <= bMin.y && nMax.y >= bMax.y) return false;
        }

        return true;
    }

    BlockData GetNeighborBlock(int x, int y, int z)
    {
        if (x >= 0 && x < Size && y >= 0 && y < Size && z >= 0 && z < Size)
            return BlockManager.Instance.GetBlockData(blocks[GetIndex(x, y, z)]);
        if (world == null) return null;
        int worldX = chunkCoord.x * Size + x;
        int worldY = chunkCoord.y * Size + y;
        int worldZ = chunkCoord.z * Size + z;
        return world.GetBlock(new Vector3(worldX, worldY, worldZ));
    }

    void AddFace(MeshData target, Vector3 pos, Vector3 dir, BlockData block, Vector3 bMin, Vector3 bMax)
    {
        AddBlockFace(target, pos, dir, block, bMin, bMax, 1f / BlockManager.Instance.atlasGridSize);
        RecordLightFace(target, pos, dir);
    }

    private void RecordLightFace(MeshData target, Vector3 pos, Vector3 dir)
    {
        Vector3Int owner = chunkCoord * Size + Vector3Int.FloorToInt(pos);
        target.lightOwners.Add(owner);
        target.lightCells.Add(owner + Vector3Int.RoundToInt(dir));
    }

    internal void RefreshTileLighting()
    {
        foreach (int step in RefreshTileLightingSteps())
        {
        }
    }

    internal IEnumerable<int> RefreshTileLightingSteps()
    {
        int revision = MeshRevision;
        var samples = lightingSamplePool.Count > 0
            ? lightingSamplePool.Pop()
            : new Dictionary<(Vector3 position, Vector3Int normal), Vector2>();
        samples.Clear();
        try
        {
            foreach (int step in RefreshTileLightingSteps(terrainFilter, terrainMesh, samples)) yield return step;
            if (this == null || revision != MeshRevision) yield break;
            foreach (int step in RefreshTileLightingSteps(transparentFilter, transparentMesh, samples))
                yield return step;
            if (this == null || revision != MeshRevision) yield break;
            foreach (int step in RefreshTileLightingSteps(liquidFilter, liquidMesh, samples)) yield return step;
        }
        finally
        {
            if (samples.Count <= 65536 && lightingSamplePool.Count == 0)
            {
                samples.Clear();
                lightingSamplePool.Push(samples);
            }
        }
    }

    private IEnumerable<int> RefreshTileLightingSteps(MeshFilter filter, MeshData data,
        Dictionary<(Vector3 position, Vector3Int normal), Vector2> samples)
    {
        if (world == null || filter == null || filter.sharedMesh == null || data.lightCells.Count == 0) yield break;
        int revision = MeshRevision;
        Mesh mesh = filter.sharedMesh;
        var staging = data.RentLighting();
        var lighting = staging.values;
        var completed = staging.completed;
        try
        {
            if (lighting.Capacity < data.vertices.Count) lighting.Capacity = data.vertices.Count;
            for (int i = 0; i < data.lightCells.Count; i++)
            {
                if (this == null || world == null || filter == null) yield break;
                if (revision != MeshRevision)
                {
                    VoxelPerformance.Count(VoxelWork.StaleLightUploads);
                    world.QueueTileLightingMesh(this);
                    yield break;
                }

                Vector2 owner = world.SampleTileLighting(data.lightOwners[i]);
                Vector3Int normal = data.lightCells[i] - data.lightOwners[i];
                BlockData block = world.GetBlock(data.lightOwners[i]);
                for (int vertex = 0; vertex < 4; vertex++)
                {
                    Vector3 position = (Vector3)(chunkCoord * Size) + data.vertices[i * 4 + vertex];
                    var key = (position, normal);
                    if (!samples.TryGetValue(key, out Vector2 value))
                    {
                        value = world.SampleTileLightingVertex(position, normal);
                        samples.Add(key, value);
                    }

                    if (block != null && block.lightIntensity > 0) value.x = Mathf.Max(value.x, owner.x);
                    lighting.Add(value);
                    completed[(data.vertices[i * 4 + vertex], normal)] = value;
                }

                if (i % 32 == 31) yield return 0;
            }

            if (this == null || world == null || filter == null) yield break;
            if (revision != MeshRevision || filter.sharedMesh != mesh)
            {
                VoxelPerformance.Count(VoxelWork.StaleLightUploads);
                world.QueueTileLightingMesh(this);
                yield break;
            }

            using (LightingUploadMarker.Auto())
            using (VoxelPerformance.Measure(VoxelCost.LightingUpload))
                mesh.SetUVs(1, lighting);
            VoxelPerformance.Count(VoxelWork.LightVertices, lighting.Count);
            VoxelPerformance.Count(VoxelWork.LightUploadBytes, (long)lighting.Count * sizeof(float) * 2);
            staging.values = data.lighting;
            staging.completed = data.completedLighting;
            data.lighting = lighting;
            data.completedLighting = completed;
            world.ApplyTileMaterial(filter.GetComponent<MeshRenderer>(), filter == transparentFilter,
                filter == liquidFilter);
        }
        finally
        {
            data.ReturnLighting(staging);
        }
    }

    internal static void AddBlockFace(MeshData target, Vector3 pos, Vector3 dir, BlockData block, Vector3 bMin,
        Vector3 bMax, float uvSz)
    {
        Vector3 tl = Vector3.zero, tr = Vector3.zero, bl = Vector3.zero, br = Vector3.zero;

        if (dir == Vector3.up)
        {
            tl = pos + new Vector3(bMin.x, bMax.y, bMax.z);
            tr = pos + new Vector3(bMax.x, bMax.y, bMax.z);
            bl = pos + new Vector3(bMin.x, bMax.y, bMin.z);
            br = pos + new Vector3(bMax.x, bMax.y, bMin.z);
        }
        else if (dir == Vector3.down)
        {
            tl = pos + new Vector3(bMin.x, bMin.y, bMin.z);
            tr = pos + new Vector3(bMax.x, bMin.y, bMin.z);
            bl = pos + new Vector3(bMin.x, bMin.y, bMax.z);
            br = pos + new Vector3(bMax.x, bMin.y, bMax.z);
        }
        else if (dir == Vector3.forward)
        {
            tl = pos + new Vector3(bMin.x, bMax.y, bMax.z);
            tr = pos + new Vector3(bMax.x, bMax.y, bMax.z);
            bl = pos + new Vector3(bMin.x, bMin.y, bMax.z);
            br = pos + new Vector3(bMax.x, bMin.y, bMax.z);
        }
        else if (dir == Vector3.back)
        {
            tl = pos + new Vector3(bMax.x, bMax.y, bMin.z);
            tr = pos + new Vector3(bMin.x, bMax.y, bMin.z);
            bl = pos + new Vector3(bMax.x, bMin.y, bMin.z);
            br = pos + new Vector3(bMin.x, bMin.y, bMin.z);
        }
        else if (dir == Vector3.right)
        {
            tl = pos + new Vector3(bMax.x, bMax.y, bMax.z);
            tr = pos + new Vector3(bMax.x, bMax.y, bMin.z);
            bl = pos + new Vector3(bMax.x, bMin.y, bMax.z);
            br = pos + new Vector3(bMax.x, bMin.y, bMin.z);
        }
        else
        {
            tl = pos + new Vector3(bMin.x, bMax.y, bMin.z);
            tr = pos + new Vector3(bMin.x, bMax.y, bMax.z);
            bl = pos + new Vector3(bMin.x, bMin.y, bMin.z);
            br = pos + new Vector3(bMin.x, bMin.y, bMax.z);
        }

        int vCount = target.vertices.Count;
        target.vertices.Add(tl);
        target.vertices.Add(tr);
        target.vertices.Add(bl);
        target.vertices.Add(br);

        if (dir == Vector3.up || dir == Vector3.down)
        {
            target.triangles.Add(vCount);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 3);
        }
        else
        {
            target.triangles.Add(vCount);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 1);
            target.triangles.Add(vCount + 2);
            target.triangles.Add(vCount + 3);
        }

        Color c = block.tintWithBlockColor ? block.blockColor : Color.white;
        if (c.a == 0) c.a = 1f;
        target.colors.Add(c);
        target.colors.Add(c);
        target.colors.Add(c);
        target.colors.Add(c);

        // --- PRECISE MAPPING to prevent squishing ---
        Vector2 gridUV = block.GetUV(dir);
        Vector2 baseUV = new Vector2(gridUV.x * uvSz, gridUV.y * uvSz);

        Vector2 uvTL, uvTR, uvBL, uvBR;

        if (dir == Vector3.up)
        {
            uvTL = new Vector2(bMin.x, bMax.z);
            uvTR = new Vector2(bMax.x, bMax.z);
            uvBL = new Vector2(bMin.x, bMin.z);
            uvBR = new Vector2(bMax.x, bMin.z);
        }
        else if (dir == Vector3.down)
        {
            uvTL = new Vector2(bMin.x, 1f - bMin.z);
            uvTR = new Vector2(bMax.x, 1f - bMin.z);
            uvBL = new Vector2(bMin.x, 1f - bMax.z);
            uvBR = new Vector2(bMax.x, 1f - bMax.z);
        }
        else if (dir == Vector3.forward)
        {
            uvTL = new Vector2(bMin.x, bMax.y);
            uvTR = new Vector2(bMax.x, bMax.y);
            uvBL = new Vector2(bMin.x, bMin.y);
            uvBR = new Vector2(bMax.x, bMin.y);
        }
        else if (dir == Vector3.back)
        {
            uvTL = new Vector2(1f - bMax.x, bMax.y);
            uvTR = new Vector2(1f - bMin.x, bMax.y);
            uvBL = new Vector2(1f - bMax.x, bMin.y);
            uvBR = new Vector2(1f - bMin.x, bMin.y);
        }
        else if (dir == Vector3.right)
        {
            uvTL = new Vector2(1f - bMax.z, bMax.y);
            uvTR = new Vector2(1f - bMin.z, bMax.y);
            uvBL = new Vector2(1f - bMax.z, bMin.y);
            uvBR = new Vector2(1f - bMin.z, bMin.y);
        }
        else
        {
            uvTL = new Vector2(bMin.z, bMax.y);
            uvTR = new Vector2(bMax.z, bMax.y);
            uvBL = new Vector2(bMin.z, bMin.y);
            uvBR = new Vector2(bMax.z, bMin.y);
        }

        target.uvs.Add(new Vector2(baseUV.x + uvTL.x * uvSz, baseUV.y + uvTL.y * uvSz));
        target.uvs.Add(new Vector2(baseUV.x + uvTR.x * uvSz, baseUV.y + uvTR.y * uvSz));
        target.uvs.Add(new Vector2(baseUV.x + uvBL.x * uvSz, baseUV.y + uvBL.y * uvSz));
        target.uvs.Add(new Vector2(baseUV.x + uvBR.x * uvSz, baseUV.y + uvBR.y * uvSz));
    }

    public void UpdateMeshes()
    {
        ApplyMeshLayer(terrainFilter, terrainCollider, terrainMesh);

        if (transparentFilter == null && transparentMesh.vertices.Count > 0)
        {
            transparentObj = new GameObject("TransparentLayer");
            transparentObj.transform.SetParent(transform, false);
            transparentFilter = transparentObj.AddComponent<MeshFilter>();
            transparentRenderer = transparentObj.AddComponent<MeshRenderer>();
            transparentCollider = transparentObj.AddComponent<MeshCollider>();
            var manager = BlockManager.Instance;
            if (manager != null)
                transparentRenderer.sharedMaterial = manager.transparentMaterial != null
                    ? manager.transparentMaterial
                    : manager.worldMaterial;
        }

        if (transparentFilter != null) ApplyMeshLayer(transparentFilter, transparentCollider, transparentMesh);

        UploadLiquidLayer();
        MeshRevision++;
        if (Application.isPlaying && world != null)
        {
            world.QueueTileLightingMesh(this);
            world.ApplyTileMaterial(GetComponent<MeshRenderer>(), false);
            world.ApplyTileMaterial(transparentRenderer, true);
            world.ApplyTileMaterial(liquidRenderer, false, true);
        }
        else RefreshTileLighting();
    }

    private void UploadLiquidLayer()
    {
        if (liquidFilter == null && liquidMesh.vertices.Count > 0)
        {
            liquidObj = new GameObject("LiquidLayer");
            liquidObj.transform.SetParent(transform, false);
            liquidFilter = liquidObj.AddComponent<MeshFilter>();
            liquidRenderer = liquidObj.AddComponent<MeshRenderer>();
            if (BlockManager.Instance != null) liquidRenderer.sharedMaterial = BlockManager.Instance.worldMaterial;
        }

        if (liquidFilter != null) ApplyMeshLayer(liquidFilter, null, liquidMesh);
    }

    private void ApplyMeshLayer(MeshFilter filter, MeshCollider collider, MeshData data)
    {
        using var marker = MeshUploadMarker.Auto();
        using var cost = VoxelPerformance.Measure(VoxelCost.MeshUpload);
        Mesh mesh = filter.sharedMesh;
        if (data.vertices.Count == 0)
        {
            if (collider != null) collider.sharedMesh = null;
            if (mesh != null && ownedMeshes.Contains(mesh))
            {
                if (mesh.vertexCount > 0) mesh.Clear();
            }
            else filter.sharedMesh = null;

            return;
        }

        if (collider != null) collider.sharedMesh = null;
        if (mesh == null || !ownedMeshes.Contains(mesh))
        {
            mesh = new Mesh();
            ownedMeshes.Add(mesh);
            filter.sharedMesh = mesh;
        }

        ApplyMeshData(mesh, data);
        if (world != null)
        {
            // Geometry uploads clear UV1. Restore completed values by vertex, never by stale vertex index.
            data.lighting.Clear();
            for (int face = 0; face < data.lightCells.Count; face++)
            {
                Vector3Int normal = data.lightCells[face] - data.lightOwners[face];
                Vector2 fallbackLighting = world.SampleTileLighting(data.lightOwners[face]);

                for (int vertex = 0; vertex < 4; vertex++)
                {
                    Vector2 light = data.completedLighting.TryGetValue(
                        (data.vertices[face * 4 + vertex], normal), out Vector2 completedLight)
                        ? completedLight
                        : fallbackLighting;
                    data.lighting.Add(light);
                }
            }

            mesh.SetUVs(1, data.lighting);
        }

        if (collider != null)
        {
            using var colliderMarker = ColliderMarker.Auto();
            using var colliderCost = VoxelPerformance.Measure(VoxelCost.Collider);
            collider.sharedMesh = mesh;
        }
    }

    private static readonly Unity.Profiling.ProfilerMarker GeometryMarker =
        new Unity.Profiling.ProfilerMarker("Chunk.GeometryAndUpload");

    private static readonly Unity.Profiling.ProfilerMarker MeshUploadMarker =
        new Unity.Profiling.ProfilerMarker("Chunk.MeshUpload");

    private static readonly Unity.Profiling.ProfilerMarker ColliderMarker =
        new Unity.Profiling.ProfilerMarker("Chunk.ColliderAssignment");

    private static readonly Unity.Profiling.ProfilerMarker LightingUploadMarker =
        new Unity.Profiling.ProfilerMarker("VoxelLighting.UVUpload");

    internal Mesh CreateAreaTintMesh(string areaName, Vector3Int min, Vector3Int max, bool footprint, bool edgesOnly)
    {
        var vertices = new List<Vector3>();
        var triangles = new List<int>();
        Vector3Int origin = chunkCoord * Size;
        var source = terrainMesh;
        // Terrain meshing emits four vertices and six indices per visible face.
        for (int face = 0, index = 0; index < source.triangles.Count; face += 4, index += 6)
        {
            Vector3 a = source.vertices[face];
            Vector3 b = source.vertices[source.triangles[index + 1]];
            Vector3 c = source.vertices[source.triangles[index + 2]];
            Vector3 normal = Vector3.Cross(b - a, c - a).normalized;
            Vector3 center = (a + source.vertices[face + 1] + source.vertices[face + 2] + source.vertices[face + 3]) *
                             0.25f;
            // Step inside the face to identify its owning block at voxel boundaries.
            Vector3Int cell = origin + Vector3Int.FloorToInt(center - normal * 0.001f);
            if (cell.x < min.x || cell.x > max.x || cell.z < min.z || cell.z > max.z ||
                (!footprint && (cell.y < min.y || cell.y > max.y)) ||
                (edgesOnly && !PawnZone.IsFootprintEdge(cell, min, max))) continue;

            int first = vertices.Count;
            for (int i = 0; i < 4; i++) vertices.Add(source.vertices[face + i] + normal * 0.002f);
            for (int i = 0; i < 6; i++) triangles.Add(first + source.triangles[index + i] - face);
        }

        if (vertices.Count == 0) return null;

        var mesh = new Mesh { name = areaName, hideFlags = HideFlags.HideAndDontSave };
        mesh.indexFormat = vertices.Count > ushort.MaxValue
            ? UnityEngine.Rendering.IndexFormat.UInt32
            : UnityEngine.Rendering.IndexFormat.UInt16;
        var colors = new Color32[vertices.Count];
        for (int i = 0; i < colors.Length; i++) colors[i] = new Color32(255, 255, 255, 255);
        mesh.SetVertices(vertices);
        mesh.colors32 = colors;
        mesh.SetTriangles(triangles, 0);
        return mesh;
    }

    static void ApplyMeshData(Mesh mesh, MeshData data)
    {
        mesh.Clear();
        mesh.indexFormat = data.vertices.Count > ushort.MaxValue
            ? UnityEngine.Rendering.IndexFormat.UInt32
            : UnityEngine.Rendering.IndexFormat.UInt16;
        mesh.SetVertices(data.vertices);
        mesh.SetTriangles(data.triangles, 0);
        mesh.SetUVs(0, data.uvs);
        mesh.SetColors(data.colors);
        mesh.RecalculateNormals();
    }
}