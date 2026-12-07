using System;
using System.Collections.Generic;
using UnityEngine;

public enum MiningPickupMode { Off, AfterEachBlock, AfterOrder }
public enum PawnZoneKind { Home, Avoid, Forbidden, Allowed, Hunting, ChopTrees, Grow }

[Serializable]
public sealed class PawnZone
{
    public const float DefaultTintOpacity = 0.095f;

    public PawnZoneKind kind;
    public Vector3Int min;
    public Vector3Int max;
    public string Name { get; set; }
    public Color Tint { get; set; }
    public Color OutlineColor { get; set; }
    public bool ShowTint { get; set; } = true;
    public bool TintEdgesOnly { get; set; } = true;
    public bool ShowOutline { get; set; }
    public bool IsDeleted { get; private set; }
    private readonly List<BlockData> plantSeeds = new List<BlockData>();
    public IReadOnlyList<BlockData> PlantSeeds => plantSeeds;
    public BlockData PlantSeed
    {
        get => plantSeeds.Count > 0 ? plantSeeds[0] : null;
        set => SetPlantSeeds(value == null ? Array.Empty<BlockData>() : new[] { value });
    }

    public bool SelectsSeed(BlockData seed) => seed != null && plantSeeds.Contains(seed);

    public void SetPlantSeeds(IEnumerable<BlockData> seeds)
    {
        if (seeds == null) throw new ArgumentNullException(nameof(seeds));
        var selection = new List<BlockData>();
        foreach (var seed in seeds)
        {
            if (seed == null || seed.seedPlant == null || seed.seedPlant.growsOn == null ||
                selection.Contains(seed))
                throw new ArgumentException("Crop selections require distinct, valid seeds.", nameof(seeds));
            selection.Add(seed);
        }
        plantSeeds.Clear();
        plantSeeds.AddRange(selection);
        HarvestBatchActive = false;
        nextGrowScan = 0f;
    }

    public void SetSeedSelected(BlockData seed, bool selected)
    {
        if (SelectsSeed(seed) == selected) return;
        var selection = new List<BlockData>(plantSeeds);
        if (selected) selection.Add(seed);
        else selection.Remove(seed);
        SetPlantSeeds(selection);
    }

    internal BlockData PlantingSeed(BlockData soil, Vector3Int cell, Pawn worker)
    {
        if (plantSeeds.Count == 0 || soil == null) return null;
        // Spread available selected crops across columns without mutable planting counters.
        long index = (long)cell.x - min.x + ((long)cell.z - min.z) * ((long)max.x - min.x + 1);
        int start = (int)((index % plantSeeds.Count + plantSeeds.Count) % plantSeeds.Count);
        BlockData tillingSeed = null;
        for (int i = 0; i < plantSeeds.Count; i++)
        {
            var seed = plantSeeds[(start + i) % plantSeeds.Count];
            if (soil != seed.seedPlant.growsOn && soil.tilledBlock != seed.seedPlant.growsOn) continue;
            if (worker.HasItem(seed)) return seed;
            if (tillingSeed == null && soil.tilledBlock != null) tillingSeed = seed;
        }
        return tillingSeed;
    }
    private bool waitForFullGrowth;
    public bool WaitForFullGrowth
    {
        get => waitForFullGrowth;
        set
        {
            if (waitForFullGrowth == value) return;
            waitForFullGrowth = value;
            HarvestBatchActive = false;
        }
    }
    internal bool HarvestBatchActive;
    internal readonly List<Vector3Int> growingTiles = new List<Vector3Int>();
    private float nextGrowScan;
    internal readonly HashSet<Vector3Int> treeTargets = new HashSet<Vector3Int>();
    internal readonly List<HashSet<Vector3Int>> treeGroups = new List<HashSet<Vector3Int>>();
    internal bool treeWorkStarted;
    internal readonly HashSet<Vector3Int> pendingTreeDiscovery = new HashSet<Vector3Int>();
    private float nextTreeScan;

    public void Delete() => IsDeleted = true;

    public PawnZone(PawnZoneKind kind, Vector3Int a, Vector3Int b)
    {
        this.kind = kind;
        min = Vector3Int.Min(a, b);
        max = Vector3Int.Max(a, b);
        Name = kind.ToString();
        if (kind == PawnZoneKind.Grow && BlockManager.Instance != null)
            PlantSeed = BlockManager.Instance.FindByKey("WheatSeeds");
        OutlineColor = DefaultColor(kind);
        Tint = new Color(OutlineColor.r, OutlineColor.g, OutlineColor.b, DefaultTintOpacity);
    }

    public static Color DefaultColor(PawnZoneKind kind)
    {
        switch (kind)
        {
            case PawnZoneKind.Home: return new Color(0.20f, 0.90f, 0.35f);
            case PawnZoneKind.Allowed: return new Color(0.15f, 0.70f, 1f);
            case PawnZoneKind.Avoid: return new Color(1f, 0.75f, 0.16f);
            case PawnZoneKind.Forbidden: return new Color(1f, 0.24f, 0.25f);
            case PawnZoneKind.Hunting: return new Color(0.90f, 0.30f, 0.75f);
            case PawnZoneKind.ChopTrees: return new Color(0.65f, 0.40f, 0.16f);
            case PawnZoneKind.Grow: return new Color(0.35f, 0.85f, 0.65f);
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown zone kind.");
        }
    }

    // Zones mark map columns, so stairs and other elevations obey the same rules.
    public bool Contains(Vector3Int cell) => DistanceTo(cell) == 0;

    public bool ContainsTint(Vector3Int cell)
        => Contains(cell) && (!TintEdgesOnly || IsFootprintEdge(cell, min, max));

    public static bool IsFootprintEdge(Vector3Int cell, Vector3Int min, Vector3Int max)
        => cell.x == min.x || cell.x == max.x || cell.z == min.z || cell.z == max.z;

    internal static bool IsNaturalTreePart(VoxelWorld world, Vector3Int cell)
    {
        if (!world.IsBlockPositionLoaded(cell) || world.GetBlockOrigin(cell) != BlockOrigin.Natural) return false;
        BlockData block = world.GetBlock(cell);
        return block != null && block.isTreePart && block.durability >= 0f;
    }

    internal static bool IsNaturalTreeWood(VoxelWorld world, Vector3Int cell)
        => IsNaturalTreePart(world, cell) && !world.GetBlock(cell).isTreeLeaf;

    internal void DiscoverTrees(VoxelWorld world, float now)
    {
        if (kind != PawnZoneKind.ChopTrees || IsDeleted || now < nextTreeScan) return;
        using var marker = new Unity.Profiling.ProfilerMarker("PawnZone.DiscoverTrees").Auto();
        nextTreeScan = now + 5f;
        pendingTreeDiscovery.RemoveWhere(cell => world.IsBlockPositionLoaded(cell) && !IsNaturalTreePart(world, cell));
        var visited = new HashSet<Vector3Int>();
        foreach (Chunk chunk in world.ActiveChunks)
        {
            if (chunk == null || !chunk.HasBlocks) continue;
            Vector3Int origin = chunk.chunkCoord * chunk.Size;
            int x0 = Mathf.Max(min.x, origin.x), x1 = Mathf.Min(max.x, origin.x + chunk.Size - 1);
            int z0 = Mathf.Max(min.z, origin.z), z1 = Mathf.Min(max.z, origin.z + chunk.Size - 1);
            for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
            for (int y = origin.y; y < origin.y + chunk.Size; y++)
            {
                var cell = new Vector3Int(x, y, z);
                int lx = x - origin.x, ly = y - origin.y, lz = z - origin.z;
                if (visited.Contains(cell) || treeTargets.Contains(cell) ||
                    chunk.GetBlockOrigin(lx, ly, lz) != BlockOrigin.Natural) continue;
                BlockData block = chunk.GetBlock(lx, ly, lz);
                if (block == null || !block.isTreePart || block.durability < 0f) continue;
                CollectTree(world, cell, visited);
            }
        }
    }

    private void CollectTree(VoxelWorld world, Vector3Int start, HashSet<Vector3Int> visited)
    {
        const int maxTreeBlocks = 65536;
        var component = new List<Vector3Int>();
        var pending = new Queue<Vector3Int>();
        pending.Enqueue(start);
        visited.Add(start);
        bool incomplete = false;
        while (pending.Count > 0)
        {
            Vector3Int cell = pending.Dequeue();
            component.Add(cell);
            if (component.Count > maxTreeBlocks)
            {
                pendingTreeDiscovery.Add(start);
                Debug.LogWarning($"Chop-tree zone '{Name}' found a connected tree group larger than {maxTreeBlocks} blocks; it was not harvested.");
                return;
            }
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (dx == 0 && dy == 0 && dz == 0) continue;
                var next = cell + new Vector3Int(dx, dy, dz);
                if (next.y < 0 || next.y >= Chunk.WORLD_HEIGHT || visited.Contains(next)) continue;
                if (!world.IsBlockPositionLoaded(next)) { incomplete = true; continue; }
                if (!IsNaturalTreePart(world, next)) continue;
                visited.Add(next);
                pending.Enqueue(next);
            }
        }
        if (incomplete)
        {
            pendingTreeDiscovery.Add(start);
            return;
        }
        pendingTreeDiscovery.ExceptWith(component);
        var wood = new HashSet<Vector3Int>();
        foreach (var cell in component)
            if (IsNaturalTreeWood(world, cell) && !treeTargets.Contains(cell)) wood.Add(cell);
        AddWoodGroups(wood);
    }

    internal void AddWoodGroups(HashSet<Vector3Int> wood)
    {
        if (wood.Count > 0) treeWorkStarted = true;
        while (wood.Count > 0)
        {
            Vector3Int start = default;
            foreach (var cell in wood) { start = cell; break; }
            var group = new HashSet<Vector3Int> { start };
            var pending = new Queue<Vector3Int>();
            wood.Remove(start);
            pending.Enqueue(start);
            while (pending.Count > 0)
            {
                var cell = pending.Dequeue();
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dy == 0 && dz == 0) continue;
                    var next = cell + new Vector3Int(dx, dy, dz);
                    if (!wood.Remove(next)) continue;
                    group.Add(next);
                    pending.Enqueue(next);
                }
            }
            treeGroups.Add(group);
            treeTargets.UnionWith(group);
        }
    }

    internal void RefreshTreeGroups(VoxelWorld world)
    {
        treeTargets.RemoveWhere(cell => world.IsBlockPositionLoaded(cell) && !IsNaturalTreeWood(world, cell));
        var ungrouped = new HashSet<Vector3Int>(treeTargets);
        foreach (var group in treeGroups)
        {
            group.IntersectWith(treeTargets);
            ungrouped.ExceptWith(group);
        }
        treeGroups.RemoveAll(group => group.Count == 0);
        AddWoodGroups(ungrouped);
    }

    internal bool IsTreeWorkComplete(VoxelWorld world, float now)
    {
        if (kind != PawnZoneKind.ChopTrees || IsDeleted || world == null || now < nextTreeScan) return false;
        DiscoverTrees(world, now);
        RefreshTreeGroups(world);
        return treeWorkStarted && treeTargets.Count == 0 && pendingTreeDiscovery.Count == 0;
    }

    internal void DiscoverGrowingTiles(VoxelWorld world, float now)
    {
        if (kind != PawnZoneKind.Grow || IsDeleted || now < nextGrowScan) return;
        nextGrowScan = now + 2f;
        growingTiles.RemoveAll(cell => !Contains(cell) || world.IsBlockPositionLoaded(cell));
        if (plantSeeds.Count == 0) return;
        foreach (var chunk in world.ActiveChunks)
        {
            if (chunk == null || !chunk.HasBlocks) continue;
            var origin = chunk.chunkCoord * chunk.Size;
            int x0 = Mathf.Max(min.x, origin.x), x1 = Mathf.Min(max.x, origin.x + chunk.Size - 1);
            int z0 = Mathf.Max(min.z, origin.z), z1 = Mathf.Min(max.z, origin.z + chunk.Size - 1);
            for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
            for (int y = origin.y; y < origin.y + chunk.Size; y++)
            {
                var cell = new Vector3Int(x, y, z);
                var soil = world.GetBlock(cell);
                if (soil == null || !world.IsBlockPositionLoaded(cell + Vector3Int.up)) continue;
                var crop = world.GetBlock(cell + Vector3Int.up);
                foreach (var seed in plantSeeds)
                {
                    if (soil != seed.seedPlant.growsOn && soil.tilledBlock != seed.seedPlant.growsOn) continue;
                    if (crop != null && crop != seed.seedPlant &&
                        crop != seed.seedPlant.growsIntoBlock && crop.cropSeed != seed) continue;
                    growingTiles.Add(cell);
                    break;
                }
            }
        }
    }

    internal void RefreshHarvestBatch(VoxelWorld world)
    {
        if (!WaitForFullGrowth) { HarvestBatchActive = false; return; }
        bool allMature = growingTiles.Count > 0;
        bool anyMature = false;
        foreach (var cell in growingTiles)
        {
            if (!Contains(cell)) continue;
            if (!world.IsBlockPositionLoaded(cell) || !world.IsBlockPositionLoaded(cell + Vector3Int.up))
                return;
            bool mature = IsSelectedMatureCrop(world.GetBlock(cell + Vector3Int.up));
            allMature &= mature;
            anyMature |= mature;
        }
        // Once ready, finish the harvest even as harvested tiles become empty or replanted.
        HarvestBatchActive = anyMature && (HarvestBatchActive || allMature);
    }

    internal bool CanHarvest(VoxelWorld world, Vector3Int soil)
        => (!WaitForFullGrowth || HarvestBatchActive) &&
           IsSelectedMatureCrop(world.GetBlock(soil + Vector3Int.up));

    private bool IsSelectedMatureCrop(BlockData crop)
        => crop != null && SelectsSeed(crop.cropSeed) && Farming.IsMatureCrop(crop, crop.cropSeed);

    public int DistanceTo(Vector3Int cell)
    {
        return Mathf.Abs(cell.x - Mathf.Clamp(cell.x, min.x, max.x)) +
               Mathf.Abs(cell.z - Mathf.Clamp(cell.z, min.z, max.z));
    }
}
