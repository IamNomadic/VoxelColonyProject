using UnityEngine;

public static class Farming
{
    public const float TillingWorkSeconds = 3f;

    public static InventorySlot FindHoe(InventorySlot[] inventory)
    {
        InventorySlot best = null;
        foreach (var slot in inventory)
            if (slot != null && !slot.IsEmpty && slot.block.toolType == ToolType.Hoe &&
                slot.durability > 0 && (best == null ||
                slot.block.toolSpeedMultiplier > best.block.toolSpeedMultiplier)) best = slot;
        return best;
    }

    public static bool IsSoilExposed(VoxelWorld world, Vector3Int soil)
        => world.IsBlockPositionLoaded(soil) && world.IsBlockPositionLoaded(soil + Vector3Int.up) &&
           world.GetBlock(soil + Vector3Int.up) == null;

    public static bool TryTill(VoxelWorld world, Vector3Int soil, InventorySlot hoe,
        InventorySlot[] inventory, out string error)
    {
        if (hoe != null && (hoe.IsEmpty || hoe.block.toolType != ToolType.Hoe || hoe.durability <= 0))
        {
            error = "The supplied tilling tool must be a usable hoe.";
            return false;
        }
        if (!IsSoilExposed(world, soil))
        {
            error = "Tilling requires loaded soil with empty space above it.";
            return false;
        }
        var block = world.GetBlock(soil);
        if (block == null || block.tilledBlock == null)
        {
            error = "Only dirt and grass can be tilled.";
            return false;
        }
        if (BlockManager.Instance == null || BlockManager.Instance.FindByKey(block.tilledBlock.name) != block.tilledBlock)
        {
            error = "The tilled soil block is not registered.";
            return false;
        }
        if (block.tillingSeeds != null)
            foreach (var seed in block.tillingSeeds)
                if (seed == null || seed.seedPlant == null || BlockManager.Instance.FindByKey(seed.name) != seed)
                {
                    error = "The soil references an invalid or unregistered seed.";
                    return false;
                }
        if (!world.TryModifyBlock(soil, block.tilledBlock, out error)) return false;
        if (hoe != null && --hoe.durability <= 0) hoe.Clear();
        if (block.tillingSeeds != null)
            foreach (var seed in block.tillingSeeds) GiveOrDrop(world, soil + Vector3Int.up, inventory, seed, 1);
        return true;
    }

    public static bool TryPlant(VoxelWorld world, Vector3Int soil, InventorySlot seed, out string error)
    {
        if (seed == null || seed.IsEmpty || seed.block.seedPlant == null)
        {
            error = "Planting requires seeds.";
            return false;
        }
        var plant = seed.block.seedPlant;
        if (BlockManager.Instance == null || BlockManager.Instance.FindByKey(seed.block.name) != seed.block ||
            BlockManager.Instance.FindByKey(plant.name) != plant || !plant.CanPlace)
        {
            error = "The seed or its crop block is invalid or unregistered.";
            return false;
        }
        if (!IsSoilExposed(world, soil) || plant.growsOn == null || world.GetBlock(soil) != plant.growsOn)
        {
            error = "Seeds must be planted on exposed, loaded tilled soil.";
            return false;
        }
        Vector3Int cell = soil + Vector3Int.up;
        foreach (var pawn in Pawn.ActivePawns)
        {
            if (pawn == null || !pawn.isActiveAndEnabled || pawn.World != world) continue;
            var position = pawn.IsPossessed && world.player != null
                ? Vector3Int.FloorToInt(world.player.position) : pawn.LogicalGridPos;
            if (position == cell || position + Vector3Int.up == cell)
            {
                error = "An animal or pawn is standing on the planting tile.";
                return false;
            }
        }
        if (!world.TryModifyBlock(cell, plant, out error)) return false;
        if (--seed.count == 0) seed.Clear();
        return true;
    }

    public static bool IsMatureCrop(BlockData crop, BlockData seed)
        => crop != null && seed != null && crop.cropSeed == seed && crop.cropHarvest != null &&
           !crop.isGrowable;

    public static bool TryHarvest(VoxelWorld world, Vector3Int soil, BlockData seed,
        InventorySlot[] inventory, out string error)
    {
        var cell = soil + Vector3Int.up;
        var crop = world.GetBlock(cell);
        if (!world.IsBlockPositionLoaded(soil) || !world.IsBlockPositionLoaded(cell) ||
            !IsMatureCrop(crop, seed) || seed.seedPlant == null ||
            world.GetBlock(soil) != seed.seedPlant.growsOn)
        {
            error = "Harvesting requires a mature selected crop on loaded growing soil.";
            return false;
        }
        if (BlockManager.Instance == null ||
            BlockManager.Instance.FindByKey(crop.cropHarvest.name) != crop.cropHarvest ||
            BlockManager.Instance.FindByKey(seed.name) != seed)
        {
            error = "The crop harvest or seed is not registered.";
            return false;
        }
        if (!world.TryModifyBlock(cell, null, out error)) return false;
        GiveOrDrop(world, cell, inventory, crop.cropHarvest, 1);
        GiveOrDrop(world, cell, inventory, seed, 1);
        return true;
    }

    internal static void GiveOrDrop(VoxelWorld world, Vector3Int cell, InventorySlot[] inventory,
        BlockData item, int count)
    {
        int remaining = InventorySlot.Store(inventory, item, count);
        while (remaining > 0)
        {
            int amount = Mathf.Min(remaining, item.maxToolUses > 0 ? 1 : 64);
            var drop = new GameObject("Farm_" + item.blockName).AddComponent<VoxelItemDrop>();
            drop.Initialize(item, (Vector3)cell + Vector3.one * 0.5f, world, amount);
            remaining -= amount;
        }
    }
}
