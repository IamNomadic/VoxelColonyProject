using System.Collections.Generic;
using UnityEngine;

public enum PreySex { None, Male, Female }
public enum PreySpecies { None, WhiteTailedDeer, BighornSheep, Jackrabbit }

public class Pawn : MonoBehaviour
{
    internal const int PunchDamage = 10;
    private static readonly HashSet<Pawn> activePawns = new HashSet<Pawn>();

    private const MiningPickupMode DefaultMiningPickup = MiningPickupMode.AfterEachBlock;
    private const bool DefaultReturnHomeWhenIdle = true;
    private const int DefaultAutoEatHungerPercent = 70;

    [Header("Configuration")]
    public PawnDataSO data;
    public MiningPickupMode miningPickup = DefaultMiningPickup;
    public bool collectVisibleDropsWhenIdle;
    public bool returnHomeWhenIdle = DefaultReturnHomeWhenIdle;
    public bool buildPaths = true;
    [Range(0, 100)] public int autoEatHungerPercent = DefaultAutoEatHungerPercent;
    [SerializeField] private List<PawnZone> zones = new List<PawnZone>();

    public IReadOnlyList<PawnZone> Zones => zones;

    public void AddZone(PawnZone zone)
    {
        if (!IsControllable || zone.IsDeleted || zones.Contains(zone)) return;
        if (zone.kind == PawnZoneKind.Home) zones.RemoveAll(z => z.kind == PawnZoneKind.Home);
        zones.Add(zone);
        JobTracker?.InvalidatePath();
    }

    public void RemoveZone(int index)
    {
        zones.RemoveAt(index);
        JobTracker?.InvalidatePath();
    }

    public void SetZoneAssigned(PawnZone zone, bool assigned)
    {
        if (assigned) AddZone(zone);
        else if (zones.Remove(zone)) JobTracker?.InvalidatePath();
    }

    public bool IsAssignedTo(PawnZone zone) => zones.Contains(zone);

    public bool TryGetHome(out PawnZone home)
    {
        foreach (PawnZone zone in zones)
        {
            if (zone.IsDeleted || zone.kind != PawnZoneKind.Home) continue;
            home = zone;
            return true;
        }
        home = default;
        return false;
    }

    public bool AllowsPathCell(Vector3Int cell)
        => AllowsPathCell(cell, false);

    internal bool AllowsPathCell(Vector3Int cell, bool enteringAllowedArea)
    {
        bool restricted = false;
        bool inside = false;
        foreach (PawnZone zone in zones)
        {
            if (zone.IsDeleted) continue;
            if (zone.kind == PawnZoneKind.Forbidden && zone.Contains(cell)) return false;
            if (zone.kind != PawnZoneKind.Allowed) continue;
            restricted = true;
            inside |= zone.Contains(cell);
        }
        return enteringAllowedArea || !restricted || inside;
    }

    internal int DistanceToAllowedArea(Vector3Int cell)
    {
        int distance = int.MaxValue;
        foreach (PawnZone zone in zones)
            if (!zone.IsDeleted && zone.kind == PawnZoneKind.Allowed)
                distance = Mathf.Min(distance, zone.DistanceTo(cell));
        return distance == int.MaxValue ? 0 : distance;
    }

    internal bool HasAllowedZones => zones.Exists(zone => !zone.IsDeleted && zone.kind == PawnZoneKind.Allowed);

    public int ZonePathCost(Vector3Int cell)
    {
        foreach (PawnZone zone in zones)
            if (zone.kind == PawnZoneKind.Avoid && zone.Contains(cell)) return 50;
        return 0;
    }

    public VoxelWorld World { get; private set; }
    public PawnJobTracker JobTracker { get; private set; }

    // PAWN INVENTORY & STATS
    public InventorySlot[] inventory = new InventorySlot[36];
    public PlayerStats stats { get; private set; }

    // Logic State
    public Vector3Int LogicalGridPos { get; private set; }
    public bool IsMoving { get; private set; }
    public bool IsPossessed { get; private set; }
    public PreySex WildlifeSex { get; private set; }
    public PreySpecies WildlifeSpecies { get; private set; }
    internal float BreedingCooldownSeconds { get; set; }
    internal bool IsReadyToBreed => !IsControllable && WildlifeSpecies != PreySpecies.None &&
        isActiveAndEnabled && !IsMoving && !waitingForSpawnGround && World != null &&
        !World.IsPlayerSpawnPending && BreedingCooldownSeconds <= 0f &&
        stats != null && !stats.dead && stats.MaxHealth > 0 && stats.MaxHunger > 0 &&
        (long)stats.CurrentHealth * 100 >= (long)stats.MaxHealth * 80 &&
        (long)stats.CurrentHunger * 100 >= (long)stats.MaxHunger * 80 &&
        IsBreedingGroundReady();

    internal bool IsBreedingGroundReady() => World != null &&
        World.IsBlockPositionLoaded(LogicalGridPos + Vector3Int.down) &&
        World.IsBlockPositionLoaded(LogicalGridPos) &&
        World.IsBlockPositionLoaded(LogicalGridPos + Vector3Int.up) &&
        VoxelPathHelper.IsWalkable(World, LogicalGridPos, checkPawns: false);
    internal BlockData WildlifeMeat => BlockManager.Instance?.FindByKey($"{WildlifeSpecies}Meat");
    public bool IsControllable => WildlifeSex == PreySex.None;
    public Pawn ManualHunter { get; private set; }
    public bool IsMarkedForHunting => !IsControllable && isActiveAndEnabled &&
        (stats == null || !stats.dead) &&
        (ManualHunter != null || (World != null && World.IsInHuntingZone(Vector3Int.FloorToInt(transform.position))));

    public bool SetManualHunter(Pawn hunter)
    {
        if (IsControllable || (stats != null && stats.dead) ||
            (hunter != null && (!hunter.IsControllable || hunter.World != World))) return false;
        ManualHunter = hunter;
        return true;
    }

    internal bool CanBeHuntedBy(Pawn hunter, bool manual)
    {
        if (!IsMarkedForHunting || hunter == null || hunter.World != World) return false;
        if (manual) return ManualHunter == hunter;
        if (ManualHunter != null) return false;
        Vector3Int location = Vector3Int.FloorToInt(transform.position);
        foreach (var zone in hunter.Zones)
            if (!zone.IsDeleted && zone.kind == PawnZoneKind.Hunting && zone.Contains(location)) return true;
        return false;
    }

    internal void PunchPreyForHunt(Pawn hunter)
    {
        if (IsControllable || stats == null || stats.dead) return;
        stats.TakeDamage(PunchDamage);
        if (stats.dead) Die(hunter);
    }

    // Visual Interpolation
    private Vector3 startVisualPos;
    private Vector3 targetVisualPos;
    private float moveProgress;
    private float moveSpeed = 6.0f;

    private Renderer[] allRenderers;
    private Collider pawnCollider;
    private bool hasYieldRequest;
    private Vector3Int yieldTarget;
    private bool waitingForSpawnGround;
    private bool deathHandled;
    private GameObject miningToolModel;
    private BlockData displayedMiningTool;
    private Mesh miningToolMesh;
    private Material miningToolMaterial;

    public static IEnumerable<Pawn> ActivePawns => activePawns;

    void OnEnable()
    {
        zones.RemoveAll(zone => zone == null || zone.IsDeleted);
        activePawns.Add(this);
    }

    void OnDisable()
    {
        activePawns.Remove(this);
        JobTracker?.PauseSharedWork();
    }

    void OnDestroy()
    {
        if (JobTracker != null) JobTracker.Dispose();
        ClearMiningToolVisual();
    }

    void Awake()
    {
        for (int i = 0; i < inventory.Length; i++) inventory[i] = new InventorySlot();
        stats = GetComponent<PlayerStats>();
        if (stats == null) stats = gameObject.AddComponent<PlayerStats>();
        if (!IsControllable) stats.UseSimpleHunger();
    }

    internal void ConfigurePrey(PreySex sex, PreySpecies species)
    {
        if (sex == PreySex.None) return;
        WildlifeSex = sex;
        WildlifeSpecies = species;
        string speciesName = species switch
        {
            PreySpecies.BighornSheep => "bighorn sheep",
            PreySpecies.Jackrabbit => "jackrabbit",
            _ => "white-tailed deer"
        };
        name = $"{sex} {speciesName}";
        displayName = name;
        uiColor = new Color(0.65f, 0.45f, 0.25f);
        zones.Clear();
        returnHomeWhenIdle = false;
        collectVisibleDropsWhenIdle = false;
        miningPickup = MiningPickupMode.Off;
        inventory = System.Array.Empty<InventorySlot>();
        if (stats != null) stats.UseSimpleHunger();
    }

    void Start()
    {
        if (JobTracker != null) return;
        InitializeSpawn(FindFirstObjectByType<VoxelWorld>());
    }

    internal void InitializeSpawn(VoxelWorld world)
    {
        InitializeRuntime(world);

        int spawnX = Mathf.FloorToInt(transform.position.x);
        int spawnZ = Mathf.FloorToInt(transform.position.z);
        LogicalGridPos = new Vector3Int(spawnX,
            Mathf.Clamp(World.GetTerrainHeight(spawnX, spawnZ) + 1, 1, Chunk.WORLD_HEIGHT - 1), spawnZ);
        waitingForSpawnGround = !SnapToGround();
        UpdateColor();
    }

    private void InitializeRuntime(VoxelWorld world)
    {
        EnsureUiIdentity();
        World = world;
        JobTracker = new PawnJobTracker(this);
        allRenderers = GetComponentsInChildren<Renderer>();
        pawnCollider = GetComponent<Collider>();
    }

    internal void InitializeWildPrey(VoxelWorld world, Vector3Int cell, PreySex sex, PreySpecies species)
    {
        ConfigurePrey(sex, species);
        InitializeRuntime(world);
        LogicalGridPos = cell;
        UpdateColor();
    }

    private static string[] namePool;
    private static readonly System.Random IdentityRandom = new System.Random();
    private string displayName;
    private Color uiColor;

    public string DisplayName
    {
        get { EnsureUiIdentity(); return displayName; }
    }

    public string FirstName
    {
        get
        {
            string fullName = DisplayName;
            int end = 0;
            while (end < fullName.Length && !char.IsWhiteSpace(fullName[end])) end++;
            return fullName.Substring(0, end);
        }
    }

    public Color UiColor
    {
        get { EnsureUiIdentity(); return uiColor; }
    }

    private void EnsureUiIdentity()
    {
        if (!string.IsNullOrEmpty(displayName)) return;
        namePool ??= LoadNamePool();
        displayName = namePool.Length > 0
            ? $"{namePool[IdentityRandom.Next(namePool.Length)]} {namePool[IdentityRandom.Next(namePool.Length)]}"
            : "Unnamed pawn";
        uiColor = Color.HSVToRGB((float)IdentityRandom.NextDouble(), 0.55f, 0.95f);
    }

    private static string[] LoadNamePool()
    {
        using var marker = new Unity.Profiling.ProfilerMarker("Pawn.LoadNamePool").Auto();
        var names = new List<string>();
        var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        AddNames("PawnGivenNames", names, seen);
        AddNames("PawnFamilyNames", names, seen);
        return names.ToArray();
    }

    private static void AddNames(string resourceName, List<string> names, HashSet<string> seen)
    {
        var source = Resources.Load<TextAsset>(resourceName);
        bool hasEntries = false;
        if (source != null)
        {
            using var reader = new System.IO.StringReader(source.text);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                string entry = line.Trim();
                if (entry.Length == 0 || entry[0] == '#') continue;
                hasEntries = true;
                if (seen.Add(entry)) names.Add(FormatPawnName(entry));
            }
        }
        if (!hasEntries) Debug.LogError($"Pawn name list is missing or empty: {resourceName}.txt");
    }

    private static string FormatPawnName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var result = new System.Text.StringBuilder(value.Length);
        string trimmed = value.Trim();
        int start = 0;
        while (start < trimmed.Length)
        {
            if (char.IsWhiteSpace(trimmed[start]))
            {
                result.Append(trimmed[start++]);
                continue;
            }
            int end = start;
            bool hasLowercase = false;
            while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
            {
                hasLowercase |= char.IsLower(trimmed[end]);
                end++;
            }
            result.Append(char.ToUpperInvariant(trimmed[start]));
            for (int i = start + 1; i < end; i++)
                result.Append(hasLowercase ? trimmed[i] : char.ToLowerInvariant(trimmed[i]));
            start = end;
        }
        return result.ToString();
    }

    public ColonySave.PawnState CaptureState(Dictionary<PawnZone, int> zoneIds, Dictionary<ColonyWorkOrder, int> orderIds)
    {
        var state = new ColonySave.PawnState
        {
            id = GetInstanceID(), name = name,
            displayName = DisplayName, uiColor = UiColor,
            preySex = WildlifeSex, preySpecies = WildlifeSpecies, waitingForSpawnGround = waitingForSpawnGround,
            breedingCooldownSeconds = BreedingCooldownSeconds,
            manualHunter = ManualHunter != null && ManualHunter.isActiveAndEnabled &&
                (ManualHunter.stats == null || !ManualHunter.stats.dead) ? ManualHunter.GetInstanceID() : 0,
            position = transform.position, rotation = transform.rotation, grid = LogicalGridPos,
            moving = IsMoving, moveFrom = startVisualPos, moveTo = targetVisualPos, moveProgress = moveProgress,
            yieldRequested = hasYieldRequest, yieldTarget = yieldTarget,
            hasCurrentIdleAndPickupDefaults = true, returnHome = returnHomeWhenIdle,
            collectVisible = collectVisibleDropsWhenIdle, miningPickup = miningPickup,
            hasPathBuildingSetting = true, buildPaths = buildPaths,
            hasAutoEatSetting = true, autoEatHungerPercent = Mathf.Clamp(autoEatHungerPercent, 0, 100),
            inventory = ColonySave.CaptureInventory(inventory), vitals = stats?.CaptureState(),
            jobs = JobTracker.CaptureState(orderIds)
        };
        foreach (var zone in zones) state.zones.Add(zoneIds[zone]);
        return state;
    }

    public void RestoreState(ColonySave.PawnState state, VoxelWorld world)
    {
        name = state.name;
        displayName = state.preySex == PreySex.None ? FormatPawnName(state.displayName) : state.displayName;
        uiColor = state.uiColor;
        InitializeRuntime(world);
        LogicalGridPos = state.grid;
        IsMoving = state.moving;
        startVisualPos = state.moveFrom;
        targetVisualPos = state.moveTo;
        moveProgress = state.moveProgress;
        hasYieldRequest = state.yieldRequested;
        yieldTarget = state.yieldTarget;
        returnHomeWhenIdle = state.hasCurrentIdleAndPickupDefaults ? state.returnHome : DefaultReturnHomeWhenIdle;
        collectVisibleDropsWhenIdle = state.collectVisible;
        miningPickup = state.hasCurrentIdleAndPickupDefaults ? state.miningPickup : DefaultMiningPickup;
        buildPaths = !state.hasPathBuildingSetting || state.buildPaths;
        autoEatHungerPercent = state.hasAutoEatSetting
            ? Mathf.Clamp(state.autoEatHungerPercent, 0, 100) : DefaultAutoEatHungerPercent;
        waitingForSpawnGround = state.waitingForSpawnGround;
        BreedingCooldownSeconds = state.breedingCooldownSeconds;
        // Older saves only supported forest wildlife and did not record species.
        ConfigurePrey(state.preySex, state.preySpecies == PreySpecies.None
            ? PreySpecies.WhiteTailedDeer : state.preySpecies);
        ColonySave.RestoreInventory(state.inventory, inventory);
        stats?.RestoreState(state.vitals);
        UpdateColor();
    }

    void Update()
    {
        if (GameModeController.IsWorldPauseOpen) return;
        if (waitingForSpawnGround)
        {
            waitingForSpawnGround = !SnapToGround();
            return;
        }

        if (stats != null && stats.dead)
        {
            Die();
            return;
        }

        if (IsPossessed || (World != null && !World.IsBlockPositionLoaded(LogicalGridPos))) return;
        if (SimulationClock.Instance == null) return;

        float simDelta = SimulationClock.Instance.SimulationDeltaTime;
        if (simDelta > 0f) TryAutoEat();
        if (!IsControllable && stats != null)
        {
            stats.TickVitals(simDelta);
            if (stats.dead)
            {
                Die();
                return;
            }
        }

        // --- NEW: PAWN GRAVITY LOGIC ---
        // If the pawn isn't moving and the block directly below it is empty, make it fall!
        if (!IsMoving && World != null)
        {
            Vector3Int below = LogicalGridPos + Vector3Int.down;
            if ((IsControllable || World.IsBlockPositionLoaded(below)) && World.GetBlock(below) == null)
            {
                StartMovingTo(below);
            }
        }

        if (hasYieldRequest && !IsMoving && simDelta > 0f && !JobTracker.IsCraftingAtStation)
        {
            hasYieldRequest = false;
            TryStepAway(yieldTarget);
        }

        JobTracker.ExecuteTracker(simDelta);

        if (IsMoving)
        {
            float speed = JobTracker.IsHunting ? moveSpeed * 1.5f : moveSpeed;
            moveProgress += speed * simDelta;
            if (moveProgress >= 1f)
            {
                moveProgress = 1f;
                IsMoving = false;
                transform.position = targetVisualPos;
            }
            else
            {
                transform.position = Vector3.Lerp(startVisualPos, targetVisualPos, moveProgress);
            }
        }
    }

    void LateUpdate()
    {
        BlockData tool = IsPossessed || !IsControllable || (stats != null && stats.dead) ||
                         World == null || !World.IsBlockPositionLoaded(LogicalGridPos)
            ? null : JobTracker?.MiningTool;
        if (tool != displayedMiningTool)
        {
            ClearMiningToolVisual();
            if (tool != null)
            {
                displayedMiningTool = tool;
                miningToolMesh = ItemVisuals.CreateToolMesh(tool);
                miningToolMaterial = ItemVisuals.CreateToolMaterial(tool);
                if (miningToolMesh != null && miningToolMaterial != null)
                {
                    miningToolModel = new GameObject("Mining Tool");
                    miningToolModel.transform.SetParent(transform, false);
                    miningToolModel.AddComponent<MeshFilter>().sharedMesh = miningToolMesh;
                    miningToolModel.AddComponent<MeshRenderer>().sharedMaterial = miningToolMaterial;
                }
            }
        }

        if (miningToolModel == null) return;
        Vector3 direction = (Vector3)JobTracker.MiningTarget + Vector3.one * 0.5f - transform.position;
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.001f) direction = transform.forward;
        direction.Normalize();
        Vector3 right = Vector3.Cross(Vector3.up, direction);
        miningToolModel.transform.position = transform.position + direction * 0.4f + right * 0.3f;
        float swing = SimulationClock.Instance != null && SimulationClock.Instance.SimulationDeltaTime > 0f
            ? Mathf.Sin(SimulationClock.Instance.SimulationTime * 12f) : 0f;
        miningToolModel.transform.rotation = Quaternion.LookRotation(direction) *
                                             Quaternion.Euler(swing * -45f, 35f, -30f);
        miningToolModel.transform.localScale = Vector3.one * 0.5f;
    }

    private void ClearMiningToolVisual()
    {
        if (miningToolModel != null)
        {
            miningToolModel.SetActive(false);
            if (Application.isPlaying) Destroy(miningToolModel);
            else DestroyImmediate(miningToolModel);
        }
        if (miningToolMesh != null)
        {
            if (Application.isPlaying) Destroy(miningToolMesh);
            else DestroyImmediate(miningToolMesh);
        }
        if (miningToolMaterial != null)
        {
            if (Application.isPlaying) Destroy(miningToolMaterial);
            else DestroyImmediate(miningToolMaterial);
        }
        miningToolModel = null;
        miningToolMesh = null;
        miningToolMaterial = null;
        displayedMiningTool = null;
    }

    private void TryAutoEat()
    {
        if (!IsControllable || IsPossessed || stats == null || stats.dead ||
            stats.MaxHunger <= 0 || stats.CurrentHunger >= stats.MaxHunger ||
            (long)stats.CurrentHunger * 100 > (long)stats.MaxHunger * Mathf.Clamp(autoEatHungerPercent, 0, 100))
            return;

        foreach (InventorySlot slot in inventory)
        {
            if (slot == null || slot.IsEmpty || !slot.block.IsFood || slot.block.hungerRestored <= 0) continue;
            if (stats.TryEat(slot)) return;
        }
    }

    public void RequestStepAway(Vector3Int target)
    {
        if (!IsControllable || IsPossessed || JobTracker?.IsCraftingAtStation == true ||
            (stats != null && stats.dead)) return;
        yieldTarget = target;
        hasYieldRequest = true;
    }

    private void TryStepAway(Vector3Int target)
    {
        Vector3Int[] directions = { Vector3Int.forward, Vector3Int.back, Vector3Int.left, Vector3Int.right };
        Vector3Int best = LogicalGridPos;
        int bestDistance = int.MinValue;
        bool canStepUp = World.GetBlock(LogicalGridPos + Vector3Int.up * 2) == null;
        foreach (Vector3Int direction in directions)
        {
            Vector3Int next = LogicalGridPos + direction;
            Vector3Int[] candidates = { next, next + Vector3Int.up, next + Vector3Int.down };
            foreach (Vector3Int candidate in candidates)
            {
                if (candidate == target || candidate + Vector3Int.up == target ||
                    (candidate.y > LogicalGridPos.y && !canStepUp) ||
                    !World.IsBlockPositionLoaded(candidate) || !AllowsPathCell(candidate) ||
                    !VoxelPathHelper.IsWalkable(World, candidate)) continue;
                int distance = Mathf.Abs(candidate.x - target.x) + Mathf.Abs(candidate.y - target.y) +
                    Mathf.Abs(candidate.z - target.z) - ZonePathCost(candidate);
                if (distance > bestDistance)
                {
                    best = candidate;
                    bestDistance = distance;
                }
            }
        }
        if (best != LogicalGridPos)
        {
            JobTracker.InvalidatePath();
            StartMovingTo(best);
        }
    }

    // --- INVENTORY HELPERS ---
    public bool HasItem(BlockData block)
    {
        foreach (var slot in inventory)
        {
            if (!slot.IsEmpty && slot.block == block) return true;
        }
        return false;
    }

    public int CountItem(BlockData block)
    {
        int count = 0;
        foreach (var slot in inventory)
        {
            if (!slot.IsEmpty && slot.block == block) count += slot.count;
        }

        return count;
    }

    public bool CanStoreItem(BlockData block)
    {
        if (!IsControllable || block == null) return false;
        foreach (var slot in inventory)
            if (slot.IsEmpty || (slot.block == block && slot.count < slot.MaxStack)) return true;
        return false;
    }

    public void ConsumeItem(BlockData block)
    {
        foreach (var slot in inventory)
        {
            if (!slot.IsEmpty && slot.block == block)
            {
                slot.count--;
                if (slot.count <= 0) slot.Clear();
                return;
            }
        }
    }

    public int StoreItem(BlockData block, int amount, int incomingDurability = 0)
    {
        if (!IsControllable || block == null || amount <= 0) return amount;
        return InventorySlot.Store(inventory, block, amount, incomingDurability);
    }

    private void Die(Pawn meatCollector = null)
    {
        if (deathHandled) return;
        deathHandled = true;
        if (!IsControllable && World != null)
        {
            BlockData meat = WildlifeMeat;
            if (meat != null)
            {
                int remaining = meatCollector != null ? meatCollector.StoreItem(meat, 1) : 1;
                if (remaining > 0) DropItem(meat, remaining, 0);
            }
            else
                Debug.LogError($"No meat item registered for {WildlifeSpecies}.", this);
        }
        foreach (var slot in inventory)
        {
            if (!slot.IsEmpty)
                DropItem(slot.block, slot.count, slot.durability);
        }
        Destroy(gameObject);
    }

    private void DropItem(BlockData item, int count, int durability)
    {
        var drop = new GameObject("Drop_" + item.blockName).AddComponent<VoxelItemDrop>();
        drop.Initialize(item, transform.position + Vector3.up * 0.5f, World, count, durability);
    }

    public void Possess()
    {
        if (!IsControllable || JobTracker?.IsCraftingAtStation == true) return;
        JobTracker?.PauseSharedWork();
        IsPossessed = true;
        hasYieldRequest = false;
        if (IsMoving)
        {
            transform.position = targetVisualPos;
            IsMoving = false;
        }

        if (allRenderers != null) foreach (var rend in allRenderers) rend.enabled = false;
        if (pawnCollider != null) pawnCollider.enabled = false;
    }

    public void Unpossess(Vector3 dropPos)
    {
        if (!IsControllable) return;
        transform.position = dropPos;
        SnapToGround();
        // Keep job progress and queued orders, but replan from the player's drop position.
        JobTracker.InvalidatePath();

        if (allRenderers != null) foreach (var rend in allRenderers) rend.enabled = true;
        if (pawnCollider != null) pawnCollider.enabled = true;

        IsPossessed = false;
    }

    public void StartMovingTo(Vector3Int nextGridPos)
    {
        if (IsMoving) return;

        LogicalGridPos = nextGridPos;
        startVisualPos = transform.position;
        targetVisualPos = GetVisualPosition(nextGridPos);

        moveProgress = 0f;
        IsMoving = true;
    }

    public Vector3 GetVisualPosition(Vector3Int gridPos)
    {
        return new Vector3(gridPos.x + 0.5f, gridPos.y + data.verticalOffset, gridPos.z + 0.5f);
    }

    private bool SnapToGround()
    {
        int startX = Mathf.FloorToInt(transform.position.x);
        int startZ = Mathf.FloorToInt(transform.position.z);
        int startY = Mathf.FloorToInt(transform.position.y);

        for (int y = startY; y >= 0; y--)
        {
            var feet = new Vector3Int(startX, y, startZ);
            if (World.IsBlockPositionLoaded(feet + Vector3Int.down) &&
                World.IsBlockPositionLoaded(feet) &&
                World.IsBlockPositionLoaded(feet + Vector3Int.up) &&
                VoxelPathHelper.IsWalkable(World, feet, checkPawns: false))
            {
                LogicalGridPos = new Vector3Int(startX, y, startZ);
                transform.position = GetVisualPosition(LogicalGridPos);
                return true;
            }
        }
        return false;
    }

    private void UpdateColor()
    {
        if (allRenderers != null && allRenderers.Length > 0)
        {
            allRenderers[0].material.color = IsControllable ? data.debugColor : UiColor;
        }
    }
}