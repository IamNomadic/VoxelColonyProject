using System.Collections.Generic;
using UnityEngine;

[CreateAssetMenu(fileName = "PatchHistory", menuName = "Voxel Colony/Patch History")]
public class PatchHistory : ScriptableObject
{
    public List<PatchEntry> patches = new List<PatchEntry>();
}
