using System;
using System.Collections.Generic;
using UnityEngine;

public enum CraftingBillMode
{
    MakeQuantity,
    MaintainStock,
    Forever
}

public sealed class CraftingBill
{
    public int Id { get; }
    public Vector3Int Station { get; }
    public BlockData StationBlock { get; }
    public CraftingRecipe Recipe { get; }
    public CraftingBillMode Mode { get; private set; }
    public int Quantity { get; private set; }
    public int ResumeAt { get; private set; }
    public bool Restocking { get; private set; } = true;
    public bool Suspended { get; set; }
    public Pawn Worker { get; internal set; }
    public bool IsComplete => Mode == CraftingBillMode.MakeQuantity && Quantity == 0;

    internal CraftingBill(int id, Vector3Int station, BlockData stationBlock, CraftingRecipe recipe,
        CraftingBillMode mode, int quantity, int resumeAt, bool allowCompleted = false)
    {
        ValidateSettings(mode, quantity, resumeAt, allowCompleted);
        Id = id;
        Station = station;
        StationBlock = stationBlock;
        Recipe = recipe;
        Mode = mode;
        Quantity = quantity;
        ResumeAt = resumeAt;
    }

    public void Configure(CraftingBillMode mode, int quantity, int resumeAt)
    {
        ValidateSettings(mode, quantity, resumeAt);
        Mode = mode;
        Quantity = quantity;
        ResumeAt = resumeAt;
        Restocking = true;
    }

    internal static void ValidateSettings(CraftingBillMode mode, int quantity, int resumeAt,
        bool allowCompleted = false)
    {
        if (!Enum.IsDefined(typeof(CraftingBillMode), mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (quantity < (allowCompleted && mode == CraftingBillMode.MakeQuantity ? 0 : 1))
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be a positive whole number.");
        if (resumeAt < 0 || (mode == CraftingBillMode.MaintainStock
                ? resumeAt >= quantity : resumeAt != 0))
            throw new ArgumentOutOfRangeException(nameof(resumeAt),
                "Restart stock must be zero or more and below the target.");
    }

    internal bool WantsWork(long stock)
    {
        if (Mode == CraftingBillMode.MaintainStock)
        {
            if (stock >= Quantity) Restocking = false;
            else if (stock <= ResumeAt) Restocking = true;
        }

        return !Suspended && !IsComplete && (Mode != CraftingBillMode.MaintainStock || Restocking);
    }

    internal void Produced(long stock)
    {
        if (Mode == CraftingBillMode.MakeQuantity)
            Quantity = Math.Max(0, Quantity - Recipe.outputCount);
        WantsWork(stock);
    }

    internal ColonySave.CraftingBillState Capture() => new ColonySave.CraftingBillState
    {
        id = Id, station = Station, stationBlock = ColonySave.Key(StationBlock),
        recipe = Recipe.name, mode = Mode, quantity = Quantity, resumeAt = ResumeAt,
        restocking = Restocking, suspended = Suspended,
        worker = Worker != null ? Worker.GetInstanceID() : 0
    };

    internal static CraftingBill Restore(ColonySave.CraftingBillState state, Dictionary<int, Pawn> pawns)
    {
        var bill = new CraftingBill(state.id, state.station, ColonySave.Block(state.stationBlock),
            CraftingRecipe.Resolve(state.recipe), state.mode, state.quantity, state.resumeAt, true)
        {
            Quantity = state.quantity, Restocking = state.restocking, Suspended = state.suspended
        };
        if (state.worker != 0) bill.Worker = pawns[state.worker];
        return bill;
    }
}

public sealed class StationCrafting
{
    private readonly HashSet<Vector3Int> manualStations = new HashSet<Vector3Int>();
    internal bool IsManualStationOccupied(Vector3Int station) => manualStations.Contains(station);
    internal bool TryReserveManualStation(Vector3Int station) =>
        !PawnJobTracker.IsCraftStationOccupiedInWorld(world, station) && manualStations.Add(station);
    internal void ReleaseManualStation(Vector3Int station) => manualStations.Remove(station);

    private readonly VoxelWorld world;
    private readonly List<CraftingBill> bills = new List<CraftingBill>();
    private int nextId = 1;
    public IReadOnlyList<CraftingBill> Bills => bills;

    public StationCrafting(VoxelWorld world) => this.world = world;

    public CraftingBill Add(Vector3Int station, CraftingRecipe recipe, CraftingBillMode mode,
        int quantity, int resumeAt, Pawn worker = null)
    {
        var block = world.IsBlockPositionLoaded(station) ? world.GetBlock(station) : null;
        if (recipe == null || !recipe.IsValid(out _) || recipe.tier == 0 || !recipe.CanCraftAt(block))
            throw new InvalidOperationException("The selected recipe cannot be made at this loaded station.");
        if (CraftingRecipe.Resolve(recipe.name) != recipe)
            throw new InvalidOperationException("Station bills require a registered recipe asset.");
        if (worker != null && (!worker.IsControllable || worker.World != world))
            throw new InvalidOperationException("The bill worker must be a colonist in this world.");
        if (nextId == int.MaxValue) throw new InvalidOperationException("The crafting bill ID limit was reached.");
        var bill = new CraftingBill(nextId, station, block, recipe, mode, quantity, resumeAt) { Worker = worker };
        nextId++;
        bills.Add(bill);
        return bill;
    }

    public CraftingBill Find(int id) => bills.Find(bill => bill.Id == id);
    public bool Contains(CraftingBill bill) => bill != null && bills.Contains(bill);

    public void Delete(CraftingBill bill)
    {
        PawnJobTracker.CancelBillWork(bill);
        bills.Remove(bill);
    }

    public void AssignWorker(CraftingBill bill, Pawn worker)
    {
        if (!Contains(bill)) throw new InvalidOperationException("This bill no longer exists.");
        if (worker != null && (!worker.IsControllable || worker.World != world))
            throw new InvalidOperationException("The bill worker must be a colonist in this world.");
        PawnJobTracker.CancelBillWork(bill);
        bill.Worker = worker;
    }

    public void Move(CraftingBill bill, int direction)
    {
        if (direction != -1 && direction != 1) throw new ArgumentOutOfRangeException(nameof(direction));
        int index = bills.IndexOf(bill);
        if (index < 0) throw new InvalidOperationException("This bill no longer exists.");
        for (int other = index + direction; other >= 0 && other < bills.Count; other += direction)
        {
            if (bills[other].Station != bill.Station) continue;
            (bills[index], bills[other]) = (bills[other], bills[index]);
            return;
        }
    }

    public void Clear()
    {
        manualStations.Clear();
        foreach (var bill in bills) PawnJobTracker.CancelBillWork(bill);
        bills.Clear();
        nextId = 1;
    }

    internal void OnBlockChanged(Vector3Int cell, BlockData block)
    {
        for (int i = bills.Count - 1; i >= 0; i--)
            if (bills[i].Station == cell && bills[i].StationBlock != block)
                Delete(bills[i]);
    }

    public long CountStock(BlockData item)
    {
        long count = 0;
        foreach (var pawn in Pawn.ActivePawns)
        {
            if (pawn == null || !pawn.isActiveAndEnabled || !pawn.IsControllable || pawn.World != world ||
                (pawn.stats != null && pawn.stats.dead)) continue;
            foreach (var slot in pawn.inventory)
                if (slot != null && !slot.IsEmpty && slot.block == item &&
                    (item.maxToolUses <= 0 || slot.durability > 0))
                    count += slot.count;
        }

        foreach (var drop in VoxelItemDrop.ActiveDrops)
            if (drop != null && drop.World == world && drop.blockData == item && drop.itemCount > 0 &&
                (item.maxToolUses <= 0 || drop.currentDurability > 0))
                count += drop.itemCount;
        return count;
    }

    internal bool CanWork(CraftingBill bill, Pawn worker)
    {
        if (!Contains(bill) || worker == null || worker.World != world ||
            (bill.Worker != null && bill.Worker != worker) ||
            !world.IsBlockPositionLoaded(bill.Station) || world.GetBlock(bill.Station) != bill.StationBlock ||
            !bill.Recipe.CanCraftAt(bill.StationBlock)) return false;
        long stock = CountStock(bill.Recipe.output);
        if (!bill.WantsWork(stock)) return false;
        return bill.Mode != CraftingBillMode.MaintainStock ||
               stock + PawnJobTracker.InFlightCraftOutput(world, bill.Recipe.output, worker.JobTracker) < bill.Quantity;
    }

    internal Job FindJob(Pawn worker, Func<CraftingBill, bool> deferred)
    {
        CraftingBill best = null;
        float distance = float.PositiveInfinity;
        var visited = new HashSet<Vector3Int>();
        foreach (var bill in bills)
        {
            if (visited.Contains(bill.Station) || deferred(bill) ||
                !CanWork(bill, worker) || PawnJobTracker.IsCraftStationClaimed(worker.JobTracker, bill.Station) ||
                !JobDriver_Craft.TryTakeIngredients(bill.Recipe, world, bill.Station, false, worker)) continue;
            visited.Add(bill.Station);
            float candidateDistance = ((Vector3)bill.Station - worker.LogicalGridPos).sqrMagnitude;
            if (candidateDistance >= distance) continue;
            distance = candidateDistance;
            best = bill;
        }

        return best == null
            ? null
            : new Job(JobDef.Craft, best.Station)
                { Recipe = best.Recipe, CraftStation = best.StationBlock, Bill = best };
    }

    internal void Complete(CraftingBill bill)
    {
        if (!Contains(bill)) throw new InvalidOperationException("A deleted crafting bill cannot complete.");
        bill.Produced(CountStock(bill.Recipe.output));
    }

    internal void Restore(IEnumerable<ColonySave.CraftingBillState> states, Dictionary<int, Pawn> pawns)
    {
        Clear();
        if (states == null) return;
        foreach (var state in states)
        {
            bills.Add(CraftingBill.Restore(state, pawns));
            nextId = Math.Max(nextId, checked(state.id + 1));
        }
    }
}