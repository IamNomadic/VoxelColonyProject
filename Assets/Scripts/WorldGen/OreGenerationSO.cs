using UnityEngine;

[CreateAssetMenu(fileName = "NewOre", menuName = "Voxel/Ore Generation")]
public class OreGenerationSO : ScriptableObject
{
    [Tooltip("Registered block placed in the world's deep rock.")]
    public BlockData block;
    [Min(0)] public int minY = 4;
    [Min(0)] public int maxY = 128;
    [Min(4)] public int minSurfaceDepth = 4;
    [Min(0.001f), Tooltip("Lower frequencies create larger deposits.")]
    public float noiseScale = 0.14f;
    [Range(0f, 1f), Tooltip("Higher thresholds produce rarer deposits.")]
    public float threshold = 0.7f;
    [Tooltip("Use a different salt for each ore to vary deposit locations.")]
    public int seedSalt = 178921;
}
