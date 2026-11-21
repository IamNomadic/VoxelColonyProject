using UnityEngine;
using System.Collections.Generic;

[CreateAssetMenu(fileName = "NewBlockData", menuName = "Voxel/Structure/Imported Structure")]
public class StructureDataSO : ScriptableObject
{
    [Header("Data Source")]
    public TextAsset structureJson;

    [Header("Translation Palette")]
    public List<BlockData> blockPalette;
    [Tooltip("Block names in the capture that should not be placed.")]
    public List<string> ignoredCaptureBlocks;
    [Tooltip("Coordinates of the base block in the capture. Placement and rotation use this block as the origin.")]
    public Vector3Int placementAnchor;

    [Header("Spawn Rules")]
    public int yOffset = 0;

    [Range(0f, 0.1f)]
    public float spawnDensity = 0.01f;

    [Tooltip("How much space to reserve around this structure (prevents overlapping).")]
    public int spawnRadius = 3;

    // --- NEW: PATCH SETTINGS ---
    [Header("Patch Generation")]
    [Tooltip("If true, structures spawn in clumps/forests based on noise.")]
    public bool usePatchGeneration = false;

    [Tooltip("Low value (0.01) = Huge Forests. High value (0.2) = Small clumps.")]
    public float patchScale = 0.05f;

    [Tooltip("Values > 0.5 mean patches are rarer. Values < 0.5 mean patches are common.")]
    [Range(0.1f, 0.9f)]
    public float patchThreshold = 0.5f;

    // --- CACHE ---
    private Dictionary<Vector3Int, BlockData> cachedStructure;
    internal Vector3Int MinOffset { get; private set; }
    internal Vector3Int MaxOffset { get; private set; }

    private void OnValidate() => cachedStructure = null;

    public Dictionary<Vector3Int, BlockData> GetStructure()
    {
        if (cachedStructure != null) return cachedStructure;
        cachedStructure = new Dictionary<Vector3Int, BlockData>();
        MinOffset = MaxOffset = Vector3Int.zero;
        if (structureJson == null) return cachedStructure;

        VoxelStructure data = JsonUtility.FromJson<VoxelStructure>(structureJson.text);
        if (data?.blocks == null)
        {
            Debug.LogWarning($"Structure '{name}' has no block data.", this);
            return cachedStructure;
        }

        Dictionary<string, BlockData> paletteLookup = new Dictionary<string, BlockData>();
        if (blockPalette != null)
        {
            foreach (var b in blockPalette)
                if (b != null && !string.IsNullOrEmpty(b.blockName)) paletteLookup[b.blockName] = b;
        }

        var missing = new HashSet<string>();
        foreach (var entry in data.blocks)
        {
            if (entry == null) continue;
            if (ignoredCaptureBlocks != null && ignoredCaptureBlocks.Contains(entry.blockName)) continue;
            if (!string.IsNullOrEmpty(entry.blockName) && paletteLookup.TryGetValue(entry.blockName, out BlockData block))
            {
                var offset = new Vector3Int(entry.x, entry.y, entry.z) - placementAnchor;
                MinOffset = cachedStructure.Count == 0 ? offset : Vector3Int.Min(MinOffset, offset);
                MaxOffset = cachedStructure.Count == 0 ? offset : Vector3Int.Max(MaxOffset, offset);
                cachedStructure[offset] = block;
            }
            else missing.Add(string.IsNullOrEmpty(entry.blockName) ? "<empty>" : entry.blockName);
        }

        if (missing.Count > 0)
        {
            Debug.LogWarning($"Structure '{name}' cannot spawn: its palette is missing {string.Join(", ", missing)}.", this);
            cachedStructure.Clear();
        }
        else if (placementAnchor != Vector3Int.zero && !cachedStructure.ContainsKey(Vector3Int.zero))
        {
            Debug.LogWarning($"Structure '{name}' cannot spawn: its placement anchor does not contain a block.", this);
            cachedStructure.Clear();
        }
        return cachedStructure;
    }
}