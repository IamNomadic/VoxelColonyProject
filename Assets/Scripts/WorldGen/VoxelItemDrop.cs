using System.Collections.Generic;
using UnityEngine;

public class VoxelItemDrop : MonoBehaviour
{
    public const float PickupRadius = 1.5f;
    private const float MergeRadius = 1.5f;
    private const float PickupPollInterval = 0.25f;
    private const float MergePollInterval = 0.5f;
    private static readonly HashSet<VoxelItemDrop> activeDrops = new HashSet<VoxelItemDrop>();

    private static readonly Dictionary<Vector3Int, List<VoxelItemDrop>> mergeBuckets =
        new Dictionary<Vector3Int, List<VoxelItemDrop>>();

    public static IEnumerable<VoxelItemDrop> ActiveDrops => activeDrops;
    public VoxelWorld World => world;
    public Pawn Miner => miner;

    private void OnEnable() => activeDrops.Add(this);

    private void OnDisable()
    {
        RemoveFromMergeBucket();
        activeDrops.Remove(this);
    }

    private static readonly Collider[] pickupColliderBuffer = new Collider[16];
    private static readonly RaycastHit[] visibilityHits = new RaycastHit[32];

    private static readonly Dictionary<BlockData, DropVisualData> dropVisuals =
        new Dictionary<BlockData, DropVisualData>();

    // Created lazily: Unity forbids constructing MaterialPropertyBlock in a MonoBehaviour static initializer.
    private static MaterialPropertyBlock dropMaterialProperties;

    private sealed class DropVisualData
    {
        public Mesh mesh;
        public Material material;
        public bool ownsMaterial;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        ClearVisualCache();
        activeDrops.Clear();
        mergeBuckets.Clear();
    }

    internal static void ClearVisualCache()
    {
        foreach (DropVisualData visual in dropVisuals.Values)
        {
            ReleaseVisualObject(visual.mesh);
            if (visual.ownsMaterial) ReleaseVisualObject(visual.material);
        }

        dropVisuals.Clear();
        dropMaterialProperties = null;
    }

    private static void ReleaseVisualObject(Object value)
    {
        if (value == null) return;
        if (Application.isPlaying) Destroy(value);
        else DestroyImmediate(value);
    }

    public BlockData blockData;
    public int itemCount = 1;
    public int currentDurability = 0;

    private Transform visualTransform;
    private VoxelWorld world;
    private Vector3 velocity;
    private float restHeight;
    private Pawn miner;
    public bool IsSettled { get; private set; }

    public bool IsReady => IsSettled && itemCount > 0 && IsTerrainLoaded(transform.position) &&
                           SimulationClock.Instance != null &&
                           SimulationClock.Instance.SimulationTime >= spawnTime + 0.5f;

    private float spawnTime;
    private float nextPickupPoll;
    private float nextMergePoll;
    private bool inMergeBucket;
    private Vector3Int mergeBucket;

    public void Initialize(BlockData data, Vector3 spawnPos, VoxelWorld world, int count = 1,
        int durability = -1, Pawn miner = null, Vector3 launchVelocity = default)
    {
        blockData = data;
        itemCount = count;
        transform.position = spawnPos;

        this.world = world;
        this.miner = miner;
        velocity = launchVelocity;
        spawnTime = SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime : 0f;
        nextPickupPoll = spawnTime + (GetInstanceID() & 15) * (PickupPollInterval / 16f);
        nextMergePoll = spawnTime + (GetInstanceID() & 15) * (MergePollInterval / 16f);

        if (durability == -1 && data.maxToolUses > 0) currentDurability = data.maxToolUses;
        else currentDurability = durability == -1 ? 0 : durability;

        gameObject.layer = 2; // Ignore Raycast

        GameObject visuals = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Collider visualCollider = visuals.GetComponent<Collider>();
        visualCollider.enabled = false;
        Destroy(visualCollider);
        visuals.layer = gameObject.layer;

        visualTransform = visuals.transform;
        visualTransform.SetParent(transform);
        visualTransform.localPosition = Vector3.zero;

        UpdateVisualScale();

        MeshFilter mf = visuals.GetComponent<MeshFilter>();
        MeshRenderer rend = visuals.GetComponent<MeshRenderer>();
        if (mf != null && rend != null)
        {
            if (!dropVisuals.TryGetValue(data, out DropVisualData visual))
            {
                visual = CreateDropVisual(data, mf);
                dropVisuals.Add(data, visual);
            }
            else
            {
                mf.sharedMesh = visual.mesh;
            }

            rend.sharedMaterial = visual.material;
            if (dropMaterialProperties == null) dropMaterialProperties = new MaterialPropertyBlock();
            dropMaterialProperties.Clear();
            Color color = data.tintWithBlockColor ? data.blockColor : Color.white;
            if (color.a == 0) color.a = 1f;
            if (visual.material != null && visual.material.HasProperty("_BaseColor")) dropMaterialProperties.SetColor("_BaseColor", color);
            if (visual.material != null && visual.material.HasProperty("_Color")) dropMaterialProperties.SetColor("_Color", color);
            rend.SetPropertyBlock(dropMaterialProperties);
        }
    }

    private static DropVisualData CreateDropVisual(BlockData data, MeshFilter meshFilter)
    {
        if (ItemVisuals.IsTool(data))
        {
            Mesh toolMesh = ItemVisuals.CreateToolMesh(data);
            meshFilter.sharedMesh = toolMesh;
            return new DropVisualData { mesh = toolMesh, material = ItemVisuals.CreateToolMaterial(data), ownsMaterial = true };
        }

        Mesh mesh = meshFilter.mesh;
        Color color = data.tintWithBlockColor ? data.blockColor : Color.white;
        if (color.a == 0) color.a = 1f;

        Color[] colors = new Color[mesh.vertexCount];
        for (int i = 0; i < colors.Length; i++) colors[i] = color;
        mesh.colors = colors;

        Vector2[] uvs = mesh.uv;
        Vector3[] normals = mesh.normals;
        float uvSize = BlockManager.Instance != null ? 1f / BlockManager.Instance.atlasGridSize : 1f;

        for (int i = 0; i < uvs.Length; i++)
        {
            Vector3 normal = new Vector3(
                Mathf.Round(normals[i].x), Mathf.Round(normals[i].y), Mathf.Round(normals[i].z));
            Vector2 gridUv = data.GetUV(normal);
            Vector2 atlasUv = new Vector2(gridUv.x * uvSize, gridUv.y * uvSize);

            float localU = uvs[i].x;
            float localV = uvs[i].y;
            if (Mathf.Abs(normal.y) > 0.5f)
            {
                localU = Mathf.Lerp(data.boundsMin.x, data.boundsMax.x, uvs[i].x);
                localV = Mathf.Lerp(data.boundsMin.z, data.boundsMax.z, uvs[i].y);
            }
            else if (Mathf.Abs(normal.z) > 0.5f)
            {
                localU = Mathf.Lerp(data.boundsMin.x, data.boundsMax.x, uvs[i].x);
                localV = Mathf.Lerp(data.boundsMin.y, data.boundsMax.y, uvs[i].y);
            }
            else
            {
                localU = Mathf.Lerp(data.boundsMin.z, data.boundsMax.z, uvs[i].x);
                localV = Mathf.Lerp(data.boundsMin.y, data.boundsMax.y, uvs[i].y);
            }

            uvs[i] = new Vector2(atlasUv.x + localU * uvSize, atlasUv.y + localV * uvSize);
        }

        mesh.uv = uvs;
        meshFilter.sharedMesh = mesh;

        BlockManager manager = BlockManager.Instance;
        Material material = data.blockMaterial;
        bool ownsMaterial = false;
        if (material == null && manager != null)
            material = data.isTransparent && manager.transparentMaterial != null
                ? manager.transparentMaterial
                : manager.worldMaterial;
        if (material == null)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            material = new Material(shader);
            ownsMaterial = true;
        }

        return new DropVisualData { mesh = mesh, material = material, ownsMaterial = ownsMaterial };
    }

    void Update()
    {
        if (GameModeController.IsWorldPauseOpen || SimulationClock.Instance == null) return;
        if (!IsTerrainLoaded(transform.position))
        {
            RemoveFromMergeBucket();
            return;
        }

        float deltaTime = SimulationClock.Instance.SimulationDeltaTime;
        if (deltaTime <= 0f) return;
        UpdateMotion(deltaTime);
        if (visualTransform != null)
        {
            visualTransform.Rotate(Vector3.up, 90f * deltaTime, Space.World);
            float newY = Mathf.Sin((SimulationClock.Instance.SimulationTime - spawnTime) * 3f) * 0.1f;
            visualTransform.localPosition = new Vector3(0, newY, 0);
        }

        if (!IsReady)
        {
            RemoveFromMergeBucket();
            return;
        }

        UpdateMergeBucket();
        float now = SimulationClock.Instance.SimulationTime;
        if (now >= nextMergePoll)
        {
            nextMergePoll = now + MergePollInterval;
            MergeNearby();
        }

        if (now < nextPickupPoll) return;
        nextPickupPoll = now + PickupPollInterval;
        using var marker = new Unity.Profiling.ProfilerMarker("VoxelItemDrop.ProximityPickup").Auto();
        int hitCount = Physics.OverlapSphereNonAlloc(transform.position, PickupRadius, pickupColliderBuffer);
        Collider[] hits = pickupColliderBuffer;
        if (hitCount == pickupColliderBuffer.Length)
        {
            hits = Physics.OverlapSphere(transform.position, PickupRadius);
            hitCount = hits.Length;
        }

        for (int i = 0; i < hitCount; i++)
        {
            GameModeController playerCtrl = hits[i].GetComponentInParent<GameModeController>();
            if (playerCtrl != null && playerCtrl.ActiveMode is Mode_Survival)
            {
                itemCount = playerCtrl.StoreItem(blockData, itemCount, currentDurability);
                if (itemCount == 0)
                {
                    Destroy(gameObject);
                    return;
                }
            }

            // Mining drops are collected by the miner's tracker, not by NPC proximity.
            if (miner != null) continue;
            Pawn pawn = hits[i].GetComponentInParent<Pawn>();
            if (pawn != null && pawn.IsControllable && !pawn.collectVisibleDropsWhenIdle && !pawn.IsPossessed &&
                (pawn.stats == null || !pawn.stats.dead))
            {
                itemCount = pawn.StoreItem(blockData, itemCount, currentDurability);
                if (itemCount == 0)
                {
                    Destroy(gameObject);
                    return;
                }
            }
        }
    }

    private void UpdateVisualScale()
    {
        if (visualTransform == null || blockData == null) return;
        Vector3 extents = blockData.boundsMax - blockData.boundsMin;
        float scale = 0.25f + (Mathf.Clamp(itemCount, 1, 64) / 64f) * 0.15f;
        visualTransform.localScale = new Vector3(scale * extents.x, scale * extents.y, scale * extents.z);
        restHeight = visualTransform.localScale.y * 0.5f + 0.1f;
    }

    private void UpdateMergeBucket()
    {
        Vector3 position = transform.position / MergeRadius;
        Vector3Int cell = Vector3Int.FloorToInt(position);
        if (inMergeBucket && cell == mergeBucket) return;
        RemoveFromMergeBucket();
        if (!mergeBuckets.TryGetValue(cell, out var bucket))
            mergeBuckets.Add(cell, bucket = new List<VoxelItemDrop>());
        bucket.Add(this);
        mergeBucket = cell;
        inMergeBucket = true;
        if (SimulationClock.Instance != null)
        {
            float now = SimulationClock.Instance.SimulationTime;
            if (nextPickupPoll <= now) nextPickupPoll = now + (GetInstanceID() & 15) * (PickupPollInterval / 16f);
            if (nextMergePoll <= now) nextMergePoll = now + (GetInstanceID() & 15) * (MergePollInterval / 16f);
        }
    }

    private void RemoveFromMergeBucket()
    {
        if (!inMergeBucket) return;
        if (mergeBuckets.TryGetValue(mergeBucket, out var bucket))
        {
            bucket.Remove(this);
            if (bucket.Count == 0) mergeBuckets.Remove(mergeBucket);
        }

        inMergeBucket = false;
    }

    private void MergeNearby()
    {
        using var marker = new Unity.Profiling.ProfilerMarker("VoxelItemDrop.MergeNearby").Auto();
        if (blockData == null || itemCount >= (blockData.maxToolUses > 0 ? 1 : 64)) return;
        for (int x = -1; x <= 1; x++)
        for (int y = -1; y <= 1; y++)
        for (int z = -1; z <= 1; z++)
        {
            if (!mergeBuckets.TryGetValue(mergeBucket + new Vector3Int(x, y, z), out var bucket)) continue;
            for (int i = bucket.Count - 1; i >= 0; i--)
            {
                var other = bucket[i];
                if (other == this || !other.IsReady ||
                    (other.transform.position - transform.position).sqrMagnitude > MergeRadius * MergeRadius) continue;
                MergeFrom(other);
                if (itemCount >= (blockData.maxToolUses > 0 ? 1 : 64)) return;
            }
        }
    }

    private void MergeFrom(VoxelItemDrop other)
    {
        if (other == null || other == this || blockData == null || other.blockData != blockData ||
            other.world != world || other.miner != miner || other.currentDurability != currentDurability ||
            itemCount <= 0 || other.itemCount <= 0 ||
            (miner != null && miner.JobTracker != null && !miner.JobTracker.CanMergeMiningDrops(this, other))) return;
        int transfer = Mathf.Min(other.itemCount, (blockData.maxToolUses > 0 ? 1 : 64) - itemCount);
        if (transfer <= 0) return;
        itemCount += transfer;
        other.itemCount -= transfer;
        UpdateVisualScale();
        other.UpdateVisualScale();
        if (other.itemCount > 0) return;
        if (miner != null && miner.JobTracker != null) miner.JobTracker.ForgetMergedMiningDrop(other);
        other.RemoveFromMergeBucket();
        Destroy(other.gameObject);
    }

    private bool IsTerrainLoaded(Vector3 position)
    {
        if (world == null) return true;
        Vector3Int cell = Vector3Int.FloorToInt(position);
        // Drops can arc above the top layer; use that layer's chunk while they are above it.
        cell.y = Mathf.Min(cell.y, Chunk.WORLD_HEIGHT - 1);
        return !world.IsPlayerSpawnPending && world.IsBlockPositionLoaded(cell);
    }

    public static bool IsInPickupRange(Vector3 pawnPosition, Vector3 itemPosition)
        => (pawnPosition - itemPosition).sqrMagnitude <= PickupRadius * PickupRadius;

    public bool TryCollectMiningDrop(Pawn pawn)
    {
        if (pawn != miner || !IsReady || !IsInPickupRange(pawn.transform.position, transform.position)) return false;
        itemCount = pawn.StoreItem(blockData, itemCount, currentDurability);
        if (itemCount == 0) Destroy(gameObject);
        return true; // An inventory without space leaves the remainder on the ground.
    }

    public bool IsVisibleFrom(Vector3 origin)
    {
        Vector3 offset = transform.position - origin;
        if (offset.sqrMagnitude < 0.0001f) return true;
        int count = Physics.RaycastNonAlloc(origin, offset.normalized, visibilityHits, offset.magnitude,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        RaycastHit[] hits = visibilityHits;
        if (count == visibilityHits.Length)
        {
            hits = Physics.RaycastAll(origin, offset.normalized, offset.magnitude,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            count = hits.Length;
        }

        for (int i = 0; i < count; i++)
            if (hits[i].collider.GetComponentInParent<Chunk>() != null)
                return false;
        return true;
    }

    public bool TryCollectVisibleDrop(Pawn pawn)
    {
        if (!IsReady || !IsInPickupRange(pawn.transform.position, transform.position) ||
            !IsVisibleFrom(pawn.transform.position)) return false;
        int remaining = pawn.StoreItem(blockData, itemCount, currentDurability);
        if (remaining == itemCount) return false;
        itemCount = remaining;
        if (itemCount == 0) Destroy(gameObject);
        return true;
    }

    public ColonySave.DropState CaptureState() => new ColonySave.DropState
    {
        id = GetInstanceID(), miner = miner != null ? miner.GetInstanceID() : 0,
        item = new ColonySave.Item
            { block = ColonySave.Key(blockData), count = itemCount, durability = currentDurability },
        position = transform.position, velocity = velocity, settled = IsSettled,
        age = SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime - spawnTime : 0f
    };

    public static VoxelItemDrop RestoreState(ColonySave.DropState state, VoxelWorld world, Pawn miner)
    {
        BlockData block = ColonySave.Block(state.item.block);
        var drop = new GameObject("Drop_" + block.blockName).AddComponent<VoxelItemDrop>();
        drop.Initialize(block, state.position, world, state.item.count, state.item.durability, miner, state.velocity);
        drop.spawnTime -= state.age;
        drop.IsSettled = state.settled;
        return drop;
    }

    private void UpdateMotion(float deltaTime)
    {
        if (world == null)
        {
            IsSettled = true;
            return;
        }

        Vector3 position = transform.position;
        if (IsSettled)
        {
            if (position.y <= restHeight || TryGetSurface(position - Vector3.up * (restHeight + 0.01f), out _))
                return;
            IsSettled = false;
        }

        // Sweep short steps through voxel data, independent of pawn colliders and chunk mesh rebuilds.
        int steps = Mathf.CeilToInt(deltaTime / 0.02f);
        float dt = deltaTime / steps;
        for (int i = 0; i < steps; i++)
        {
            Vector3 previousVelocity = velocity;
            velocity = Vector3.ClampMagnitude(velocity + Physics.gravity * dt, 20f);
            Vector3 next = position + velocity * dt;
            BlockData ahead = world.GetBlock(new Vector3(next.x, position.y, next.z));
            BlockData current = world.GetBlock(position);
            if (ahead != null && !ahead.isLiquid && (current == null || current.isLiquid))
            {
                next.x = position.x;
                next.z = position.z;
                velocity.x = velocity.z = 0f;
            }

            float support = 0f;
            bool landed = velocity.y <= 0f && (next.y <= restHeight ||
                                               (TryGetSurface(next - Vector3.up * restHeight, out support) &&
                                                next.y <= support + restHeight && position.y >= support));
            if (landed) next.y = support + restHeight;
            if (!IsTerrainLoaded(next))
            {
                velocity = previousVelocity;
                break;
            }

            position = next;
            if (landed)
            {
                velocity = Vector3.zero;
                IsSettled = true;
                break;
            }
        }

        transform.position = position;
    }

    private bool TryGetSurface(Vector3 point, out float height)
    {
        Vector3Int cell = Vector3Int.FloorToInt(point);
        BlockData block = world.GetBlock(cell);
        height = cell.y;
        if (block == null || block.isLiquid) return false;
        Vector3 local = point - cell;
        height += block.voxelModel != null ? 1f : block.boundsMax.y;
        return local.x >= block.boundsMin.x && local.x <= block.boundsMax.x &&
               local.z >= block.boundsMin.z && local.z <= block.boundsMax.z;
    }
}