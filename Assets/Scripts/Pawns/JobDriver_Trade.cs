using UnityEngine;

internal sealed class JobDriver_Trade : JobDriver
{
    private float elapsed;
    private float retry;
    private Vector3Int destination;

    internal static InventorySlot SlotAt(Pawn owner, int index)
        => owner != null && owner.IsControllable && index >= 0 && index < owner.inventory.Length ? owner.inventory[index] : null;

    internal static bool Matches(InventorySlot source, InventorySlot stack)
        => source != null && stack != null && !stack.IsEmpty && source.block == stack.block &&
           source.durability == stack.durability && source.count >= stack.count;

    internal static int SpaceFor(InventorySlot target, InventorySlot stack)
    {
        if (target == null || stack == null || stack.IsEmpty) return 0;
        if (target.IsEmpty) return stack.MaxStack;
        return stack.MaxStack > 1 && target.block == stack.block ? Mathf.Max(0, target.MaxStack - target.count) : 0;
    }

    internal static void Transfer(InventorySlot source, InventorySlot target, int amount)
    {
        if (target.IsEmpty)
        {
            target.block = source.block;
            target.durability = source.durability;
            target.count = 0;
        }
        target.count += amount;
        source.count -= amount;
        if (source.count == 0) source.Clear();
    }

    public override void Execute(float simDeltaTime)
    {
        Pawn recipient = job.TradeRecipient;
        if (recipient == null || recipient == pawn || !recipient.isActiveAndEnabled ||
            recipient.World != pawn.World || (recipient.stats != null && recipient.stats.dead))
        {
            Fail("the recipient is unavailable");
            return;
        }

        InventorySlot source = SlotAt(pawn, job.TradeSourceSlot);
        InventorySlot target = SlotAt(recipient, job.TradeTargetSlot);
        if (!Matches(source, job.TradeStack) || SpaceFor(target, job.TradeStack) < job.TradeStack.count)
        {
            Fail("the source stack or destination slot changed");
            return;
        }
        if (pawn.IsMoving) return;
        if (currentPath != null || retry > 0f || recipient.IsPossessed) elapsed += simDeltaTime;
        if (elapsed >= 30f)
        {
            Fail("the pawns could not meet");
            return;
        }
        if (recipient.IsPossessed) return;
        if (VoxelPathHelper.CanReachForTrade(pawn.LogicalGridPos, recipient.LogicalGridPos))
        {
            CancelPendingPath();
            if (recipient.IsMoving) return;
            Transfer(source, target, job.TradeStack.count);
            IsFinished = true;
            return;
        }

        Vector3Int goal = recipient.LogicalGridPos;
        retry -= simDeltaTime;
        if (currentPath == null || destination != goal || pathIndex >= currentPath.Count)
        {
            if (retry > 0f) return;
            destination = goal;
            if (!RequestPath(goal, 0, () => VoxelPathHelper.BeginTradePath(pawn, goal), out currentPath)) return;
            pathIndex = 0;
            retry = 0.5f;
        }
        if (currentPath == null || pathIndex >= currentPath.Count) return;
        if (VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
        {
            pathIndex++;
        }
        else InvalidatePath();
    }

    public override void CaptureState(ColonySave.TrackerState state)
    {
        base.CaptureState(state);
        state.progress = elapsed;
    }

    public override void RestoreState(ColonySave.TrackerState state)
    {
        base.RestoreState(state);
        elapsed = state.progress;
    }

    private void Fail(string reason)
    {
        Debug.LogWarning($"{pawn.DisplayName}'s trade was cancelled: {reason}.", pawn);
        IsFinished = true;
    }
}
