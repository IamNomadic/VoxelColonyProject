using UnityEngine;

public enum JobDef
{
    None,
    Wander,
    Move,
    Mine,
    Place,
    Trade,
    Hunt,
    Craft,
    Grow
}

public enum PawnWorkType
{
    Hunt,
    Mine,
    Build,
    ChopTrees,
    Grow,
    Craft
}

public class Job
{
    public JobDef Def;
    public Vector3Int TargetGrid;
    public BlockData BlockToPlace; // Used exclusively for Place jobs
    public int FailCount = 0;      // Tracks how many times the job was unreachable
    public int BuildOrder = 0;
    public int BuildPlanId = 0;
    public int BuildPhase = 0;
    public int MiningOrderId;
    public ColonyWorkOrder WorkOrder { get; internal set; }
    internal PawnZone TreeZone;
    internal PawnZone GrowZone;
    internal bool HarvestCrop;
    public float MiningProgress { get; set; }
    public BlockData MiningProgressBlock { get; set; }
    internal Pawn TradeRecipient;
    internal int TradeSourceSlot, TradeTargetSlot;
    internal InventorySlot TradeStack;
    internal Pawn HuntTarget;
    internal bool ManualHunt;
    internal CraftingRecipe Recipe;
    internal BlockData CraftStation;
    internal CraftingBill Bill;

    public Job(JobDef def, Vector3Int targetGrid = default, BlockData blockToPlace = null, int buildOrder = 0, int buildPlanId = 0, int buildPhase = 0)
    {
        Def = def;
        TargetGrid = targetGrid;
        BlockToPlace = blockToPlace;
        FailCount = 0;
        BuildOrder = buildOrder;
        BuildPlanId = buildPlanId;
        BuildPhase = buildPhase;
    }
}