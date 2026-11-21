using UnityEngine;
using System.Collections.Generic;

public class LiquidSimulator : MonoBehaviour
{
    public static LiquidSimulator Instance;

    [Header("Settings")]
    public float flowSpeed = 15f;
    public byte minLiquidLevel = 5;
    public byte dropletThreshold = 20;

    [Header("Testing")]
    [Tooltip("The block to use for flowing water (Must NOT be a Source!)")]
    public BlockData waterReference;

    [Header("Smart Flow")]
    [Range(0, 8)] public int scanRadius = 5;

    [Header("Fatigue")]
    public int maxMovesBeforeDeath = 25;

    public int maxUpdatesPerFrame = 2000;
    public bool isRunningUpdate = false;

    // --- CLASSES ---
    class LiquidNode { public Chunk c; public int x, y, z; public int moves; }
    class SourceNode { public Chunk c; public int x, y, z; }

    // --- LISTS ---
    private List<LiquidNode> activeNodes = new List<LiquidNode>();
    private HashSet<string> activeUnique = new HashSet<string>();
    private List<LiquidNode> inboxNodes = new List<LiquidNode>();
    private HashSet<string> inboxUnique = new HashSet<string>();
    private HashSet<Chunk> dirtyChunks = new HashSet<Chunk>();
    private List<SourceNode> waterSources = new List<SourceNode>();

    private float timer;
    private VoxelWorld world;

    private Vector3Int[] neighborOffsets = new Vector3Int[]
    {
        new Vector3Int(1, 0, 0), new Vector3Int(-1, 0, 0),
        new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1)
    };

    void Awake() { Instance = this; }
    void Start() { world = FindObjectOfType<VoxelWorld>(); }

    void Update()
    {
        // SAFETY: Do not simulate liquids while the world is still loading
        if (world != null && (world.IsGenerating || world.IsPlayerSpawnPending)) return;

        timer += Time.deltaTime;
        if (timer > (1f / flowSpeed))
        {
            isRunningUpdate = true;
            SimulateStep();
            isRunningUpdate = false;
            timer = 0;
        }
    }

    // --- SOURCE API ---
    public void ResetWorldState()
    {
        activeNodes.Clear();
        activeUnique.Clear();
        inboxNodes.Clear();
        inboxUnique.Clear();
        dirtyChunks.Clear();
        waterSources.Clear();
        timer = 0f;
    }

    public void RegisterRestoredSources(Chunk chunk)
    {
        int size = chunk.Size;
        for (int y = 0; y < size; y++)
        for (int z = 0; z < size; z++)
        for (int x = 0; x < size; x++)
            if (chunk.GetBlock(x, y, z)?.isWaterSource == true) AddSource(chunk, x, y, z);
    }

    public void AddSource(Chunk c, int x, int y, int z) { waterSources.Add(new SourceNode { c = c, x = x, y = y, z = z }); }
    public void RemoveSource(Chunk c, int x, int y, int z) { waterSources.RemoveAll(n => n.c == c && n.x == x && n.y == y && n.z == z); }

    void ProcessSources()
    {
        if (waterReference == null) return;
        for (int i = waterSources.Count - 1; i >= 0; i--)
        {
            var s = waterSources[i];
            if (s.c == null) { waterSources.RemoveAt(i); continue; }

            if (GetNeighborBlock(s.c, s.x, s.y - 1, s.z, out Chunk belowChunk, out int targetX, out int targetY, out int targetZ))
            {
                BlockData below = belowChunk.GetBlock(targetX, targetY, targetZ);
                byte levelBelow = belowChunk.GetFluidLevel(targetX, targetY, targetZ);

                if (below == null || (below.isLiquid && levelBelow < 255))
                {
                    if (below == null) belowChunk.SetBlock(targetX, targetY, targetZ, waterReference, true);
                    belowChunk.SetFluidLevel(targetX, targetY, targetZ, 255);
                    WakeUpArea(belowChunk, targetX, targetY, targetZ);
                    if (!dirtyChunks.Contains(belowChunk)) dirtyChunks.Add(belowChunk);
                }
            }
        }
    }

    public void WakeUpArea(Chunk chunk, int x, int y, int z)
    {
        // Safety: If generating, do not process wake ups
        if (world != null && world.IsGenerating) return;

        short bodyID = chunk.GetBodyID(x, y, z);
        if (bodyID != -1) chunk.SetBodyID(x, y, z, -1);
        AddToInbox(chunk, x, y, z, 0);
        WakeNeighborsInternalInInbox(chunk, x, y, z);
    }

    void WakeNeighborsInternalInInbox(Chunk c, int x, int y, int z)
    {
        AddToInbox(c, x + 1, y, z, 0); AddToInbox(c, x - 1, y, z, 0);
        AddToInbox(c, x, y + 1, z, 0); AddToInbox(c, x, y - 1, z, 0);
        AddToInbox(c, x, y, z + 1, 0); AddToInbox(c, x, y, z - 1, 0);
    }

    public void AddToSimulation(Chunk c, int x, int y, int z) { AddToInbox(c, x, y, z, 0); }

    void AddToInbox(Chunk c, int x, int y, int z, int moves)
    {
        if (GetNeighborBlock(c, x, y, z, out Chunk targetC, out int tx, out int ty, out int tz))
        {
            short bID = targetC.GetBodyID(tx, ty, tz);
            if (bID != -1) targetC.SetBodyID(tx, ty, tz, -1);

            string key = $"{targetC.GetInstanceID()}_{tx}_{ty}_{tz}";
            if (!inboxUnique.Contains(key))
            {
                inboxUnique.Add(key);
                inboxNodes.Add(new LiquidNode { c = targetC, x = tx, y = ty, z = tz, moves = moves });
            }
        }
    }

    void SimulateStep()
    {
        ProcessSources();

        if (inboxNodes.Count > 0)
        {
            foreach (var node in inboxNodes)
            {
                string key = $"{node.c.GetInstanceID()}_{node.x}_{node.y}_{node.z}";
                if (!activeUnique.Contains(key))
                {
                    activeUnique.Add(key);
                    activeNodes.Add(node);
                }
            }
            inboxNodes.Clear(); inboxUnique.Clear();
        }

        if (activeNodes.Count == 0) return;

        int updates = 0;
        dirtyChunks.Clear();

        List<LiquidNode> nextPass = new List<LiquidNode>();
        HashSet<string> nextUnique = new HashSet<string>();

        foreach (var node in activeNodes)
        {
            if (updates > maxUpdatesPerFrame)
            {
                AddNodeDirect(node.c, node.x, node.y, node.z, node.moves, nextPass, nextUnique);
                continue;
            }
            if (node.c == null) continue;

            bool changed = Flow(node.c, node.x, node.y, node.z, node.moves, nextPass, nextUnique);
            if (changed)
            {
                updates++;
                if (!dirtyChunks.Contains(node.c)) dirtyChunks.Add(node.c);
            }
        }

        foreach (var c in dirtyChunks) if (c != null) c.RegenerateMesh();
        activeNodes = nextPass;
        activeUnique = nextUnique;
    }

    bool Flow(Chunk chunk, int x, int y, int z, int currentMoves, List<LiquidNode> nextList, HashSet<string> nextSet)
    {
        byte myLevel = chunk.GetFluidLevel(x, y, z);
        BlockData block = chunk.GetBlock(x, y, z);
        if (block == null || !block.isLiquid || myLevel <= 0) return false;

        bool changed = false;
        bool stillActive = false;

        // 0. EVAPORATION
        if (myLevel < dropletThreshold && currentMoves > maxMovesBeforeDeath)
        {
            chunk.SetBlock(x, y, z, null, true);
            chunk.SetFluidLevel(x, y, z, 0);
            WakeNeighborsInternal(chunk, x, y, z, nextList, nextSet);
            return true;
        }

        // 1. GRAVITY
        {
            if (GetNeighborBlock(chunk, x, y - 1, z, out Chunk belowC, out int bx, out int by, out int bz))
            {
                BlockData below = belowC.GetBlock(bx, by, bz);
                byte levelBelow = (below == null) ? (byte)0 : belowC.GetFluidLevel(bx, by, bz);
                int spaceBelow = (below == null || below.isLiquid) ? (255 - levelBelow) : 0;
                if (below != null && !below.isLiquid) spaceBelow = 0;

                if (spaceBelow > 0)
                {
                    byte moveAmount = (byte)Mathf.Min(myLevel, spaceBelow);
                    if (moveAmount > 0)
                    {
                        if (below == null) belowC.SetBlock(bx, by, bz, waterReference ?? block, true);

                        belowC.SetFluidLevel(bx, by, bz, (byte)(levelBelow + moveAmount));
                        myLevel -= moveAmount;
                        chunk.SetFluidLevel(x, y, z, myLevel);

                        AddNodeDirect(belowC, bx, by, bz, 0, nextList, nextSet);
                        if (!dirtyChunks.Contains(belowC)) dirtyChunks.Add(belowC);

                        WakeNeighborsInternal(chunk, x, y, z, nextList, nextSet);
                        changed = true; stillActive = true;

                        if (myLevel == 0) return true;
                    }
                }
            }
        }

        // 2. SIDEWAYS
        if (myLevel > minLiquidLevel)
        {
            int prioritizedIndex = -1;
            if (scanRadius > 0) prioritizedIndex = ScanForElevationDrop(chunk, x, y, z);

            ShuffleOffsets();
            List<Vector3Int> checkOrder = new List<Vector3Int>();
            Vector3Int smartVector = Vector3Int.zero;
            if (prioritizedIndex != -1)
            {
                if (prioritizedIndex == 0) smartVector = new Vector3Int(1, 0, 0);
                if (prioritizedIndex == 1) smartVector = new Vector3Int(-1, 0, 0);
                if (prioritizedIndex == 2) smartVector = new Vector3Int(0, 0, 1);
                if (prioritizedIndex == 3) smartVector = new Vector3Int(0, 0, -1);
                checkOrder.Add(smartVector);
            }
            foreach (var off in neighborOffsets) if (off != smartVector) checkOrder.Add(off);

            foreach (Vector3Int offset in checkOrder)
            {
                if (myLevel <= minLiquidLevel) break;

                if (GetNeighborBlock(chunk, x + offset.x, y, z + offset.z, out Chunk nChunk, out int nX, out int nY, out int nZ))
                {
                    BlockData nBlock = nChunk.GetBlock(nX, nY, nZ);

                    if (nBlock == null || nBlock.isLiquid)
                    {
                        byte nLevel = (nBlock == null) ? (byte)0 : nChunk.GetFluidLevel(nX, nY, nZ);
                        if (myLevel > nLevel)
                        {
                            int difference = myLevel - nLevel;
                            int flowAmt = difference / 2;
                            if (flowAmt == 0 && difference > 0) flowAmt = 1;
                            if (flowAmt > myLevel) flowAmt = myLevel;
                            if (nLevel + flowAmt > 255) flowAmt = 255 - nLevel;

                            byte amountToGive = (byte)flowAmt;
                            if (amountToGive > 0)
                            {
                                if (nBlock == null) nChunk.SetBlock(nX, nY, nZ, waterReference ?? block, true);

                                nChunk.SetFluidLevel(nX, nY, nZ, (byte)(nLevel + amountToGive));
                                myLevel -= amountToGive;
                                chunk.SetFluidLevel(x, y, z, myLevel);

                                AddNodeDirect(nChunk, nX, nY, nZ, currentMoves + 1, nextList, nextSet);
                                if (!dirtyChunks.Contains(nChunk)) dirtyChunks.Add(nChunk);

                                WakeNeighborsInternal(chunk, x, y, z, nextList, nextSet);
                                changed = true; stillActive = true;
                                if (myLevel == 0) break;
                            }
                        }
                    }
                }
            }
        }

        // Cleanup empty blocks
        if (chunk.GetFluidLevel(x, y, z) <= minLiquidLevel)
        {
            chunk.SetBlock(x, y, z, null, true);
            chunk.SetFluidLevel(x, y, z, 0);
            WakeNeighborsInternal(chunk, x, y, z, nextList, nextSet);
            changed = true; stillActive = false;
        }

        if (stillActive || changed) AddNodeDirect(chunk, x, y, z, currentMoves, nextList, nextSet);
        return changed;
    }

    void WakeNeighborsInternal(Chunk c, int x, int y, int z, List<LiquidNode> list, HashSet<string> set)
    {
        AddNodeDirect(c, x + 1, y, z, 0, list, set);
        AddNodeDirect(c, x - 1, y, z, 0, list, set);
        AddNodeDirect(c, x, y + 1, z, 0, list, set);
        AddNodeDirect(c, x, y - 1, z, 0, list, set);
        AddNodeDirect(c, x, y, z + 1, 0, list, set);
        AddNodeDirect(c, x, y, z - 1, 0, list, set);
    }

    int ScanForElevationDrop(Chunk originChunk, int startX, int startY, int startZ)
    {
        int bestDir = -1;
        float shortestDistSq = 9999f;
        for (int x = -scanRadius; x <= scanRadius; x++)
        {
            for (int z = -scanRadius; z <= scanRadius; z++)
            {
                if (x == 0 && z == 0) continue;
                if ((x * x + z * z) > (scanRadius * scanRadius)) continue;
                if (GetNeighborBlock(originChunk, startX + x, startY - 1, startZ + z, out Chunk nC, out int nX, out int nY, out int nZ))
                {
                    BlockData b = nC.GetBlock(nX, nY, nZ);
                    if (b == null || (b.isLiquid && nC.GetFluidLevel(nX, nY, nZ) < 200))
                    {
                        float distSq = x * x + z * z;
                        if (distSq < shortestDistSq)
                        {
                            shortestDistSq = distSq;
                            if (Mathf.Abs(x) > Mathf.Abs(z)) bestDir = (x > 0) ? 0 : 1;
                            else bestDir = (z > 0) ? 2 : 3;
                        }
                    }
                }
            }
        }
        return bestDir;
    }

    void ShuffleOffsets()
    {
        for (int i = 0; i < neighborOffsets.Length; i++)
        {
            int rnd = Random.Range(i, neighborOffsets.Length);
            Vector3Int temp = neighborOffsets[rnd];
            neighborOffsets[rnd] = neighborOffsets[i];
            neighborOffsets[i] = temp;
        }
    }

    void AddNodeDirect(Chunk c, int x, int y, int z, int moves, List<LiquidNode> list, HashSet<string> set)
    {
        if (GetNeighborBlock(c, x, y, z, out Chunk targetC, out int tx, out int ty, out int tz))
        {
            short bID = targetC.GetBodyID(tx, ty, tz);
            if (bID != -1) targetC.SetBodyID(tx, ty, tz, -1);

            string key = $"{targetC.GetInstanceID()}_{tx}_{ty}_{tz}";
            if (!set.Contains(key))
            {
                set.Add(key);
                list.Add(new LiquidNode { c = targetC, x = tx, y = ty, z = tz, moves = moves });
            }
        }
    }

    bool GetNeighborBlock(Chunk currentChunk, int x, int y, int z, out Chunk targetChunk, out int targetX, out int targetY, out int targetZ)
    {
        int size = currentChunk.Size;
        targetChunk = currentChunk;
        targetX = x; targetY = y; targetZ = z;
        int worldY = currentChunk.chunkCoord.y * size + y;
        if (worldY < 0 || worldY >= Chunk.WORLD_HEIGHT) return false;
        if (x >= 0 && x < size && y >= 0 && y < size && z >= 0 && z < size) return true;

        Vector3Int currentCoord = currentChunk.chunkCoord;
        int nextCX = currentCoord.x; int nextCY = currentCoord.y; int nextCZ = currentCoord.z;
        if (x < 0) { nextCX--; targetX = size - 1; }
        else if (x >= size) { nextCX++; targetX = 0; }
        if (y < 0) { nextCY--; targetY = size - 1; }
        else if (y >= size) { nextCY++; targetY = 0; }
        if (z < 0) { nextCZ--; targetZ = size - 1; }
        else if (z >= size) { nextCZ++; targetZ = 0; }

        if (world != null)
        {
            targetChunk = world.GetChunkByCoord(nextCX, nextCY, nextCZ);
            return targetChunk != null;
        }
        return false;
    }
}