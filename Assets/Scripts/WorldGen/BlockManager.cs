using UnityEngine;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.Rendering;

public class BlockManager : MonoBehaviour
{
    public static BlockManager Instance;

    [Header("Configuration")]
    [Tooltip("Material for solid blocks (Dirt, Stone). Keep surface type Opaque.")]
    public Material worldMaterial;

    [Tooltip("Material for leaves/cacti. Duplicate your worldMaterial, check 'Alpha Clipping', and assign it here.")]
    public Material transparentMaterial;

    [Tooltip("How many textures fit across the atlas? (1 = single texture, 2 = 2x2 grid, 16 = 16x16 grid)")]
    public int atlasGridSize = 2;

    [Header("Debug View")]
    public List<BlockData> loadedBlocks = new List<BlockData>();

    // Stores all runtime blocks
    [HideInInspector] public List<BlockData> colorPalette = new List<BlockData>();

    private Dictionary<string, byte> nameToId = new Dictionary<string, byte>();
    private BlockData[] idToBlock;

    internal static string GetAtlasTextureProperty(Material material)
    {
        if (material == null) return null;
        Shader shader = material.shader;
        for (int i = 0; i < shader.GetPropertyCount(); i++)
        {
            if (shader.GetPropertyType(i) != ShaderPropertyType.Texture ||
                (shader.GetPropertyFlags(i) & ShaderPropertyFlags.MainTexture) == 0) continue;
            string property = shader.GetPropertyName(i);
            if (material.GetTexture(property) != null) return property;
        }
        if (material.HasProperty("_MainTex") && material.GetTexture("_MainTex") != null) return "_MainTex";
        // The voxel Shader Graph uses an unexposed atlas slot.
        const string voxelAtlas = "_SampleTexture2D_fee840bc78f3444cb4670ec8b44afe41_Texture_1_Texture2D";
        return material.HasProperty(voxelAtlas) ? voxelAtlas : null;
    }

    void Awake()
    {
        Instance = this;
        InitializeRegistry();
    }

    void InitializeRegistry()
    {
        ReleasePalette();
        nameToId.Clear();
        loadedBlocks.Clear();

        // 1. Load Standard Blocks
        BlockData[] rawData = Resources.LoadAll<BlockData>("Blocks");
        List<BlockData> allBlocks = rawData.Where(b => !b.inventoryOnly).OrderBy(b => b.name).ToList();

        // 2. Generate Runtime Palettes
        GenerateColors();
        GenerateGrayscale();

        // Add them to the main list
        allBlocks.AddRange(colorPalette);
        // Keep the original terrain IDs for legacy saves that do not carry a key table.
        allBlocks.AddRange(rawData.Where(b => b.inventoryOnly).OrderBy(b => b.name));
        // New ore blocks are appended so older saves without a key table retain their IDs.
        allBlocks.AddRange(Resources.LoadAll<BlockData>("Ores").OrderBy(b => b.name));
        // New craftable blocks must not shift older terrain IDs.
        allBlocks.AddRange(Resources.LoadAll<BlockData>("CraftedBlocks").OrderBy(b => b.name));
        allBlocks.AddRange(Resources.LoadAll<BlockData>("Farming").OrderBy(b => b.name));

        // 3. Register IDs
        idToBlock = new BlockData[256];
        byte currentID = 1;

        foreach (var block in allBlocks)
        {
            if (currentID == 255)
            {
                Debug.LogError("Max Block ID limit reached (255)! Some blocks were skipped.");
                break;
            }

            idToBlock[currentID] = block;
            nameToId[block.name] = currentID;
            loadedBlocks.Add(block);

            currentID++;
        }
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            VoxelItemDrop.ClearVisualCache();
            ItemVisuals.ClearCache();
            Instance = null;
        }
        ReleasePalette();
    }

    private void ReleasePalette()
    {
        foreach (BlockData block in colorPalette)
        {
            if (block == null) continue;
            if (Application.isPlaying) Destroy(block);
            else DestroyImmediate(block);
        }
        colorPalette.Clear();
    }

    void GenerateColors()
    {
        float[] brightnessLevels = { 1.0f, 0.75f, 0.40f, 0.20f, 0.05f };
        string[] levelNames = { "100", "75", "40", "20", "05" };

        for (int s = 0; s < brightnessLevels.Length; s++)
        {
            float val = brightnessLevels[s];
            string suffix = levelNames[s];

            for (int i = 0; i < 32; i++)
            {
                BlockData b = CreateBaseBlock($"Runtime_Color_{i}_{suffix}", $"Color_{i:00}_{suffix}%");
                float hue = (float)i / 32f;
                b.blockColor = Color.HSVToRGB(hue, 0.85f, val);
                colorPalette.Add(b);
            }
        }
    }

    void GenerateGrayscale()
    {
        for (int i = 0; i <= 10; i++)
        {
            float val = 1.0f - (i * 0.1f);
            int percentage = Mathf.RoundToInt(val * 100f);

            BlockData b = CreateBaseBlock($"Runtime_Gray_{percentage}", $"Gray_{percentage}%");
            b.blockColor = Color.HSVToRGB(0f, 0f, val);
            colorPalette.Add(b);
        }
    }

    BlockData CreateBaseBlock(string name, string uiName)
    {
        BlockData b = ScriptableObject.CreateInstance<BlockData>();
        b.name = name;
        b.blockName = uiName;

        b.blockMaterial = worldMaterial;

        // Use custom bounds instead of height
        b.boundsMin = Vector3.zero;
        b.boundsMax = Vector3.one;

        b.isLiquid = false;
        b.durability = 1.0f;
        b.isTransparent = false;

        b.tintWithBlockColor = true;
        b.textureLayout = TextureLayout.Single;
        b.mainUV = new Vector2(1, 0);

        return b;
    }

    public BlockData GetBlockData(byte id) { return (id == 0) ? null : idToBlock[id]; }

    public BlockData FindByKey(string key) => nameToId.TryGetValue(key, out byte id) ? GetBlockData(id) : null;

    public string[] CaptureBlockKeys()
    {
        var keys = new string[256];
        foreach (var entry in nameToId) keys[entry.Value] = entry.Key;
        return keys;
    }

    public byte GetBlockId(BlockData data)
    {
        if (data == null) return 0;
        if (nameToId.TryGetValue(data.name, out byte id)) return id;
        return 0;
    }
}