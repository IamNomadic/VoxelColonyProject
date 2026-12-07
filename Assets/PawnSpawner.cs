using UnityEngine;
using System.Collections.Generic;

public class PawnSpawner : MonoBehaviour
{
    public static PawnSpawner Instance;

    [Header("Dependencies")]
    [Tooltip("The prefab that contains the Pawn.cs component.")]
    public GameObject pawnPrefab;

    [Header("Initial Spawning")]
    [Min(0)] public int initialSpawnCount = 2;
    [Tooltip("How far around the player to scatter the initial pawns.")]
    public float spawnRadius = 20f;
    [Tooltip("Delay in seconds before spawning, to allow the VoxelWorld to generate terrain.")]
    public float initialSpawnDelay = 3.0f;

    [Header("Colonist Arrivals")]
    [Tooltip("Maximum living colonists spawned by arrival rules. Wildlife is not counted.")]
    [Min(0)] public int maxColonists = 4;
    [Tooltip("Spawn colonists at intervals measured in complete in-game days.")]
    public bool dailyArrivals = true;
    [Min(1)] public int daysBetweenArrivals = 1;
    [Min(1)] public int colonistsPerArrival = 1;
    [Tooltip("One-time milestones. Every enabled condition must be met. Keep IDs unique and unchanged across saves.")]
    public ArrivalRule[] arrivalRules = System.Array.Empty<ArrivalRule>();

    [System.Serializable]
    public sealed class ArrivalRule
    {
        [Tooltip("Unique, stable identifier used to remember this milestone in saves.")]
        public string id;
        [Min(1)] public int colonists = 1;
        public bool requireDays;
        [Tooltip("Number of full in-game days since the world started.")]
        [Min(1)] public int days = 1;
        public bool requireItem;
        public BlockData item;
        [Tooltip("Total held at once across the active player inventory and living colonists. Items are not consumed.")]
        [Min(1)] public int itemCount = 1;
        public bool requireWalkingDistance;
        [Tooltip("Cumulative horizontal distance walked by the player, in world units.")]
        [Min(0.01f)] public float walkingDistance = 100f;
        public bool requireBiome;
        [Tooltip("Discovered when the player enters this biome in loaded terrain.")]
        public VoxelBiomeSO biome;
    }

    [System.Serializable]
    public sealed class PendingArrival
    {
        public string id;
        public int remaining;
    }

    [System.Serializable]
    public sealed class ArrivalState
    {
        public int lastDailyInterval;
        public float walkingDistance;
        public List<string> observedItems = new List<string>();
        public List<string> discoveredBiomes = new List<string>();
        public List<PendingArrival> pendingRules = new List<PendingArrival>();
        public List<string> completedRules = new List<string>();
    }

    [Header("Wild Prey")]
    [Tooltip("Only these biomes can spawn prey. An empty list disables wildlife spawning.")]
    public VoxelBiomeSO[] preySpawnBiomes;
    [Range(0f, 1f)] public float preySpawnChance = 0.08f;

    internal bool CanSpawnPrey => isActiveAndEnabled && pawnPrefab != null &&
        preySpawnChance > 0f && preySpawnBiomes != null && preySpawnBiomes.Length > 0;

    internal PreySpecies GetPreySpecies(VoxelBiomeSO biome) =>
        biome != null && preySpawnBiomes != null && System.Array.IndexOf(preySpawnBiomes, biome) >= 0
            ? biome.preySpecies : PreySpecies.None;

    private VoxelWorld world;
    public bool InitialPawnsPending { get; private set; }
    private ArrivalState arrivalState = new ArrivalState();
    private readonly HashSet<string> invalidRuleIds = new HashSet<string>(System.StringComparer.Ordinal);
    private string lastArrivalError;
    internal const float BreedingCooldown = 120f;
    internal const float OffspringMaturityDelay = 300f;
    private float breedingScanTimer;
    private readonly List<Pawn> breedingFemales = new List<Pawn>();
    private static readonly Vector3Int[] birthDirections =
        { Vector3Int.forward, Vector3Int.back, Vector3Int.left, Vector3Int.right };

    private void Awake()
    {
        Instance = this;
    }

    private void Start()
    {
        world = FindFirstObjectByType<VoxelWorld>();
        ValidateArrivalRules();

        if (pawnPrefab == null && (initialSpawnCount > 0 || (preySpawnBiomes != null && preySpawnBiomes.Length > 0)))
        {
            Debug.LogWarning("PawnSpawner: No pawn prefab assigned.");
        }
    }

    public void ScheduleInitialPawns()
    {
        CancelInitialSpawns();
        if (initialSpawnCount <= 0) return;
        InitialPawnsPending = true;
        if (pawnPrefab == null || pawnPrefab.GetComponent<Pawn>() == null)
        {
            Debug.LogError("PawnSpawner: A pawn prefab with a Pawn component is required for initial spawning.", this);
            return;
        }
        Invoke(nameof(SpawnInitialPawns), initialSpawnDelay);
    }

    public void CancelInitialSpawns()
    {
        CancelInvoke(nameof(SpawnInitialPawns));
        InitialPawnsPending = false;
    }

    public Pawn RestorePawn(ColonySave.PawnState state, VoxelWorld targetWorld)
    {
        var pawn = Instantiate(pawnPrefab, state.position, state.rotation).GetComponent<Pawn>();
        pawn.RestoreState(state, targetWorld);
        return pawn;
    }

    private void Update()
    {
        if (GameModeController.IsWorldPauseOpen || (world != null && world.IsPlayerSpawnPending)) return;
        // Debug Hotkey: Press 'P' to spawn a pawn right in front of you
        if (Input.GetKeyDown(KeyCode.P))
        {
            Transform cam = Camera.main.transform;
            SpawnPawnAt(cam.position + cam.forward * 3f);
        }
    }

    private void LateUpdate()
    {
        if (SimulationClock.Instance != null)
        {
            TickWildlifeBreeding(SimulationClock.Instance.SimulationDeltaTime);
            if (SimulationClock.Instance.SimulationDeltaTime > 0f)
                TickArrivals(SimulationClock.Instance.SimulationTime);
        }
    }

    private void ValidateArrivalRules()
    {
        invalidRuleIds.Clear();
        var ids = new HashSet<string>(System.StringComparer.Ordinal);
        if (arrivalRules == null) return;
        foreach (var rule in arrivalRules)
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.id))
            {
                Debug.LogError("PawnSpawner: Every arrival rule needs a unique non-empty ID.", this);
                continue;
            }
            if (!ids.Add(rule.id))
            {
                invalidRuleIds.Add(rule.id);
                Debug.LogError("PawnSpawner: Duplicate arrival rule ID: " + rule.id, this);
            }
            if ((!rule.requireDays && !rule.requireItem && !rule.requireWalkingDistance && !rule.requireBiome) ||
                (rule.requireItem && rule.item == null) || (rule.requireBiome && rule.biome == null))
            {
                invalidRuleIds.Add(rule.id);
                Debug.LogError("PawnSpawner: Arrival rule '" + rule.id + "' has missing conditions or assets.", this);
            }
        }
    }

    public void RecordWalkingDistance(float distance)
    {
        if (world == null || world.IsPlayerSpawnPending || GameModeController.IsWorldPauseOpen ||
            distance <= 0f || float.IsNaN(distance) || float.IsInfinity(distance)) return;
        arrivalState.walkingDistance += distance;
    }

    public ArrivalState CaptureArrivalState() => new ArrivalState
    {
        lastDailyInterval = arrivalState.lastDailyInterval,
        walkingDistance = arrivalState.walkingDistance,
        observedItems = new List<string>(arrivalState.observedItems),
        discoveredBiomes = new List<string>(arrivalState.discoveredBiomes),
        pendingRules = arrivalState.pendingRules.ConvertAll(rule =>
            new PendingArrival { id = rule.id, remaining = rule.remaining }),
        completedRules = new List<string>(arrivalState.completedRules)
    };

    public void ResetArrivalProgress(VoxelWorld targetWorld)
    {
        world = targetWorld;
        float time = SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime : 0f;
        arrivalState = new ArrivalState { lastDailyInterval = CurrentInterval(time, world) };
    }

    public void RestoreArrivalState(ArrivalState state, float simulationTime, VoxelWorld targetWorld)
    {
        world = targetWorld;
        arrivalState = state ?? new ArrivalState { lastDailyInterval = CurrentInterval(simulationTime, targetWorld) };
        if (arrivalState.observedItems == null) arrivalState.observedItems = new List<string>();
        if (arrivalState.discoveredBiomes == null) arrivalState.discoveredBiomes = new List<string>();
        if (arrivalState.pendingRules == null) arrivalState.pendingRules = new List<PendingArrival>();
        if (arrivalState.completedRules == null) arrivalState.completedRules = new List<string>();
    }

    private int CurrentInterval(float time, VoxelWorld targetWorld) =>
        targetWorld == null ? 0 : Mathf.FloorToInt(time / targetWorld.SecondsPerDay / Mathf.Max(1, daysBetweenArrivals));

    private void TickArrivals(float simulationTime)
    {
        if (world == null || world.IsPlayerSpawnPending || InitialPawnsPending || GameModeController.IsWorldPauseOpen)
            return;
        int elapsedDays = Mathf.FloorToInt(simulationTime / world.SecondsPerDay);
        int interval = CurrentInterval(simulationTime, world);
        if (interval < arrivalState.lastDailyInterval) arrivalState.lastDailyInterval = interval;

        GameModeController controller = world.player != null ? world.player.GetComponent<GameModeController>() : null;
        if (arrivalRules != null)
            foreach (ArrivalRule rule in arrivalRules)
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.id) || invalidRuleIds.Contains(rule.id) ||
                    arrivalState.completedRules.Contains(rule.id)) continue;
                PendingArrival pending = arrivalState.pendingRules.Find(item => item.id == rule.id);
                if (pending == null && RuleMet(rule, elapsedDays, controller))
                {
                    pending = new PendingArrival { id = rule.id, remaining = Mathf.Max(1, rule.colonists) };
                    arrivalState.pendingRules.Add(pending);
                }
                if (pending == null) continue;
                pending.remaining -= TrySpawnArrival(pending.remaining);
                if (pending.remaining <= 0)
                {
                    arrivalState.pendingRules.Remove(pending);
                    arrivalState.completedRules.Add(rule.id);
                }
            }

        if (interval > arrivalState.lastDailyInterval)
        {
            long due = (long)(interval - arrivalState.lastDailyInterval) * Mathf.Max(1, colonistsPerArrival);
            arrivalState.lastDailyInterval = interval;
            if (dailyArrivals) TrySpawnArrival((int)System.Math.Min(due, int.MaxValue));
        }
    }

    private bool RuleMet(ArrivalRule rule, int elapsedDays, GameModeController controller)
    {
        if (rule.requireItem && rule.item != null && !arrivalState.observedItems.Contains(rule.id) &&
            CountItem(rule.item, controller) >= Mathf.Max(1, rule.itemCount))
            arrivalState.observedItems.Add(rule.id);
        if (rule.requireBiome && rule.biome != null && world.player != null &&
            !arrivalState.discoveredBiomes.Contains(rule.id))
        {
            Vector3 position = world.player.position;
            if (world.IsBlockPositionLoaded(Vector3Int.FloorToInt(position)) &&
                world.GetBiomeAtBlock(Mathf.FloorToInt(position.x), Mathf.FloorToInt(position.z)) == rule.biome)
                arrivalState.discoveredBiomes.Add(rule.id);
        }
        if (rule.requireDays && elapsedDays < Mathf.Max(1, rule.days)) return false;
        if (rule.requireWalkingDistance && arrivalState.walkingDistance < Mathf.Max(0.01f, rule.walkingDistance))
            return false;
        if (rule.requireItem && !arrivalState.observedItems.Contains(rule.id)) return false;
        if (rule.requireBiome && !arrivalState.discoveredBiomes.Contains(rule.id)) return false;
        return true;
    }

    private int CountItem(BlockData item, GameModeController controller)
    {
        long count = 0;
        if (controller != null && controller.PossessedPawn == null)
            count += CountSlots(controller.inventory, item);
        foreach (Pawn pawn in Pawn.ActivePawns)
            if (pawn != null && pawn.World == world && pawn.IsControllable && (pawn.stats == null || !pawn.stats.dead))
                count += CountSlots(pawn.inventory, item);
        return (int)System.Math.Min(count, int.MaxValue);
    }

    private static long CountSlots(InventorySlot[] slots, BlockData item)
    {
        long count = 0;
        if (slots != null)
            foreach (InventorySlot slot in slots)
                if (slot != null && !slot.IsEmpty && slot.block == item) count += slot.count;
        return count;
    }

    private int TrySpawnArrival(int requested)
    {
        int living = 0;
        foreach (Pawn pawn in Pawn.ActivePawns)
            if (pawn != null && pawn.World == world && pawn.IsControllable && (pawn.stats == null || !pawn.stats.dead))
                living++;
        int count = Mathf.Min(Mathf.Max(0, maxColonists - living), Mathf.Max(1, requested));
        if (count == 0) return 0;
        if (pawnPrefab == null || pawnPrefab.GetComponent<Pawn>() == null)
        {
            ReportArrivalError("PawnSpawner: Cannot spawn arrivals without a valid pawn prefab.");
            return 0;
        }
        Transform center = Camera.main != null ? Camera.main.transform : world.player;
        if (center == null)
        {
            ReportArrivalError("PawnSpawner: Cannot spawn arrivals without a player or camera.");
            return 0;
        }
        for (int i = 0; i < count; i++) SpawnPawnAt(GetSpawnPosition(center.position));
        lastArrivalError = null;
        return count;
    }

    private void ReportArrivalError(string message)
    {
        if (lastArrivalError == message) return;
        lastArrivalError = message;
        Debug.LogError(message, this);
    }

    internal void TickWildlifeBreeding(float seconds)
    {
        if (seconds <= 0f || GameModeController.IsWorldPauseOpen) return;
        breedingFemales.Clear();
        foreach (var pawn in Pawn.ActivePawns)
        {
            if (pawn == null || !pawn.isActiveAndEnabled || pawn.IsControllable || pawn.World == null ||
                pawn.World.IsPlayerSpawnPending || pawn.stats == null || pawn.stats.dead ||
                !pawn.IsBreedingGroundReady()) continue;
            pawn.BreedingCooldownSeconds = Mathf.Max(0f, pawn.BreedingCooldownSeconds - seconds);
            if (pawn.WildlifeSex == PreySex.Female && pawn.IsReadyToBreed) breedingFemales.Add(pawn);
        }
        breedingScanTimer -= seconds;
        if (breedingScanTimer > 0f) return;
        breedingScanTimer = 1f;
        foreach (var female in breedingFemales)
        {
            Pawn mate = null;
            foreach (var candidate in Pawn.ActivePawns)
                if (candidate != null && candidate.WildlifeSex == PreySex.Male &&
                    candidate.World == female.World && candidate.WildlifeSpecies == female.WildlifeSpecies &&
                    candidate.IsReadyToBreed &&
                    VoxelPathHelper.CanReachForTrade(female.LogicalGridPos, candidate.LogicalGridPos))
                {
                    mate = candidate;
                    break;
                }
            if (mate == null || !TryFindBirthCell(female, out Vector3Int cell)) continue;
            if (!SpawnWildPrey(female.World, cell, Random.value < 0.5f ? PreySex.Male : PreySex.Female,
                    female.WildlifeSpecies, OffspringMaturityDelay)) continue;
            female.BreedingCooldownSeconds = mate.BreedingCooldownSeconds = BreedingCooldown;
            female.stats.CurrentHunger -= Mathf.CeilToInt(female.stats.MaxHunger * 0.2f);
            mate.stats.CurrentHunger -= Mathf.CeilToInt(mate.stats.MaxHunger * 0.2f);
        }
    }

    private static bool TryFindBirthCell(Pawn mother, out Vector3Int cell)
    {
        foreach (var direction in birthDirections)
        for (int height = 0; height <= 2; height++)
        {
            var candidate = mother.LogicalGridPos + direction +
                Vector3Int.up * (height == 2 ? -1 : height);
            if (!mother.World.IsBlockPositionLoaded(candidate + Vector3Int.down) ||
                !mother.World.IsBlockPositionLoaded(candidate) ||
                !mother.World.IsBlockPositionLoaded(candidate + Vector3Int.up) ||
                !VoxelPathHelper.IsWalkable(mother.World, candidate)) continue;
            cell = candidate;
            return true;
        }
        cell = default;
        return false;
    }

    public void SpawnInitialPawns()
    {
        if (pawnPrefab == null || pawnPrefab.GetComponent<Pawn>() == null || world == null)
        {
            Debug.LogError("PawnSpawner: Cannot spawn initial pawns without a valid prefab and world.", this);
            return;
        }

        Transform center = Camera.main != null ? Camera.main.transform : transform;

        for (int i = 0; i < Mathf.Min(Mathf.Max(0, maxColonists), initialSpawnCount); i++)
            SpawnPawnAt(GetSpawnPosition(center.position));
        InitialPawnsPending = false;
    }

    private Vector3 GetSpawnPosition(Vector3 center)
    {
        Vector2 offset = Random.insideUnitCircle * spawnRadius;
        return center + new Vector3(offset.x, 0, offset.y);
    }

    /// <summary>
    /// Spawns a pawn at the given X/Z coordinate. 
    /// Automatically drops them from the sky so they snap to the voxel surface.
    /// </summary>
    public Pawn SpawnPawnAt(Vector3 position)
    {
        if (pawnPrefab == null) return null;

        // Spawn at the very top of the world so Pawn.SnapToGround() can trace downwards to find the floor
        Vector3 safeSpawnPos = new Vector3(position.x, Chunk.WORLD_HEIGHT - 1, position.z);

        GameObject newPawnObj = Instantiate(pawnPrefab, safeSpawnPos, Quaternion.identity);
        newPawnObj.name = $"Pawn_{Random.Range(1000, 9999)}";
        Pawn pawn = newPawnObj.GetComponent<Pawn>();
        if (pawn != null && world != null) pawn.InitializeSpawn(world);
        return pawn;
    }

    internal bool SpawnWildPrey(VoxelWorld targetWorld, Vector3Int cell, PreySex sex, PreySpecies species,
        float breedingCooldown = 0f)
    {
        if (pawnPrefab == null || !pawnPrefab.TryGetComponent(out Pawn template) || template.data == null)
        {
            Debug.LogError("PawnSpawner: Wildlife requires a pawn prefab with a data profile.", this);
            return false;
        }

        Pawn pawn = Instantiate(template, template.GetVisualPosition(cell), Quaternion.identity);
        pawn.InitializeWildPrey(targetWorld, cell, sex, species);
        pawn.BreedingCooldownSeconds = breedingCooldown;
        return true;
    }
}