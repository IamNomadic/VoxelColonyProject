using UnityEngine;

public class PawnSpawner : MonoBehaviour
{
    public static PawnSpawner Instance;

    [Header("Dependencies")]
    [Tooltip("The prefab that contains the Pawn.cs component.")]
    public GameObject pawnPrefab;

    [Header("Initial Spawning")]
    public int initialSpawnCount = 5;
    [Tooltip("How far around the player to scatter the initial pawns.")]
    public float spawnRadius = 20f;
    [Tooltip("Delay in seconds before spawning, to allow the VoxelWorld to generate terrain.")]
    public float initialSpawnDelay = 3.0f;

    [Header("Wild Prey")]
    [Tooltip("Only these biomes can spawn prey. An empty list disables wildlife spawning.")]
    public VoxelBiomeSO[] preySpawnBiomes;
    [Range(0f, 1f)] public float preySpawnChance = 0.08f;

    internal bool CanSpawnPrey => isActiveAndEnabled && pawnPrefab != null &&
        preySpawnChance > 0f && preySpawnBiomes != null && preySpawnBiomes.Length > 0;

    internal bool AllowsPreyBiome(VoxelBiomeSO biome) =>
        biome != null && preySpawnBiomes != null && System.Array.IndexOf(preySpawnBiomes, biome) >= 0;

    private VoxelWorld world;

    private void Awake()
    {
        Instance = this;
    }

    private void Start()
    {
        world = FindObjectOfType<VoxelWorld>();

        if (pawnPrefab == null && (initialSpawnCount > 0 || (preySpawnBiomes != null && preySpawnBiomes.Length > 0)))
        {
            Debug.LogWarning("PawnSpawner: No pawn prefab assigned.");
        }
    }

    public void ScheduleInitialPawns()
    {
        CancelInitialSpawns();
        if (pawnPrefab != null && initialSpawnCount > 0)
            Invoke(nameof(SpawnInitialPawns), initialSpawnDelay);
    }

    public void CancelInitialSpawns() => CancelInvoke(nameof(SpawnInitialPawns));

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

    public void SpawnInitialPawns()
    {
        if (pawnPrefab == null || world == null) return;

        Transform center = Camera.main != null ? Camera.main.transform : transform;

        for (int i = 0; i < initialSpawnCount; i++)
            SpawnPawnAt(GetSpawnPosition(center.position));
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
        return newPawnObj.GetComponent<Pawn>();
    }

    internal bool SpawnWildPrey(VoxelWorld targetWorld, Vector3Int cell, PreySex sex)
    {
        if (!pawnPrefab.TryGetComponent(out Pawn template) || template.data == null)
        {
            Debug.LogError("PawnSpawner: Wildlife requires a pawn prefab with a data profile.", this);
            return false;
        }

        Pawn pawn = Instantiate(template, template.GetVisualPosition(cell), Quaternion.identity);
        pawn.name = $"Prey_{sex}_{cell.x}_{cell.z}";
        pawn.InitializeWildPrey(targetWorld, cell, sex);
        return true;
    }
}