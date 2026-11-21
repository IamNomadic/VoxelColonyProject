using UnityEngine;
using System.Collections.Generic;

[CreateAssetMenu(fileName = "NewStructureGroup", menuName = "Voxel/Structure/Structure Group")]
public class StructureGroupSO : ScriptableObject
{
    [Header("Patch Settings")]
    [Tooltip("Enable to make these structures spawn in clusters.")]
    public bool usePatchGeneration = true;

    [Tooltip("Scale of the noise. Lower = Larger forests.")]
    public float patchScale = 0.05f;

    [Tooltip("Threshold for spawning. Lower (0.3) = More forest. Higher (0.7) = More clearing.")]
    [Range(0.0f, 1.0f)]
    public float patchThreshold = 0.5f;

    [Header("Structure Variants")]
    [Tooltip("The list of structures that belong to this group.")]
    public List<StructureEntry> structures;

    [System.Serializable]
    public class StructureEntry
    {
        public StructureDataSO structure;
        [Tooltip("Relative weight. Higher = spawns more often.")]
        public float weight = 1.0f;
    }

    // Helper: Pick a random structure based on weight
    public StructureDataSO GetRandomStructure() => PickStructure(Random.value);

    public StructureDataSO PickStructure(float roll)
    {
        if (structures == null || structures.Count == 0) return null;

        float totalWeight = 0;
        foreach (var s in structures)
            if (s != null && s.structure != null && s.weight > 0) totalWeight += s.weight;
        if (totalWeight <= 0) return null;

        float remaining = Mathf.Clamp01(roll) * totalWeight;
        StructureDataSO last = null;
        foreach (var s in structures)
        {
            if (s == null || s.structure == null || s.weight <= 0) continue;
            last = s.structure;
            remaining -= s.weight;
            if (remaining <= 0) return last;
        }
        return last;
    }
}