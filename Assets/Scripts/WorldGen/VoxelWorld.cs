using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.Rendering;
#endif

public class VoxelWorld : MonoBehaviour
{
    [Serializable]
    public class CaveGenerationRange
    {
        [Tooltip("Minimum distance above world bottom (Y = 0), in blocks.")] [Min(0)]
        public int minBottomDistance = 4;

        [Tooltip("Maximum distance above world bottom, in blocks. -1 means no limit.")] [Min(-1)]
        public int maxBottomDistance = -1;

        [Tooltip("Minimum depth below each terrain column's surface, in blocks. Use 0 to allow surface openings.")]
        [Min(0)]
        public int minSurfaceDepth = 4;

        [Tooltip("Maximum depth below each terrain column's surface, in blocks. -1 means no limit.")] [Min(-1)]
        public int maxSurfaceDepth = -1;
    }

    [Header("1. Infinite Generation")] [Tooltip("Material assigned to generated chunk meshes.")]
    public Material defaultMaterial;

    [Tooltip("Block used for solid terrain below the biome's surface and subsurface layers.")]
    public BlockData bedrockBlock;

    public enum ChunkDimensions
    {
        [InspectorName("8 x 8 x 8")] Small = 8,
        [InspectorName("16 x 16 x 16")] Medium = Chunk.CHUNK_SIZE,
        [InspectorName("32 x 32 x 32")] Large = 32
    }

    [SerializeField, HideInInspector]
    [Tooltip("Blocks per side of each cubic chunk. Change outside Play Mode. Each size uses its own save file.")]
    private ChunkDimensions chunkDimensions = ChunkDimensions.Small;

    private int runtimeChunkSize;
    public int ChunkSize => runtimeChunkSize != 0 ? runtimeChunkSize : (int)chunkDimensions;

    [Header("2. Pawn View Settings")]
    [Tooltip(
        "Player transform used for spawn placement and as a temporary chunk-loading center until the first pawn is active.")]
    public Transform player;

    [InspectorName("Horizontal Pawn Radius (Chunks)")]
    [Tooltip("Horizontal radius of the ellipsoid centered on each pawn's current chunk.")]
    [Range(0, 32)]
    public int viewDistance = 8;

    [InspectorName("Vertical Pawn Radius (Chunks)")]
    [Tooltip("Base radius above and below each pawn's current chunk.")]
    [Range(0, 32)]
    public int verticalViewDistance = 8;

    [InspectorName("Extra Pawn Height Above (Chunks)")]
    [Tooltip(
        "Adds to the upward radius only. Set both vertical settings to 0 to load only the pawn's current chunk layer.")]
    [Range(0, 32)]
    public int extraPawnHeightAbove = 4;

    [Tooltip("Extra radius for keeping already-loaded chunks around each pawn, reducing reloads near the boundary.")]
    public int unloadBuffer = 2;

    [Header("Streaming Fog")] public bool showStreamingFog = true;
    public Color streamingFogColor = new Color(0.52f, 0.62f, 0.71f);

    [Tooltip("Total distance the fog extends into loaded terrain, including the opaque band, in blocks.")]
    [Range(0f, 32f)]
    public float fogEncroachment = 6f;

    [Tooltip(
        "Distance into loaded terrain that stays fully covered at the streaming boundary, in blocks. Capped by Fog Encroachment.")]
    [Range(0f, 32f)]
    public float fogOpaqueDepth = 2f;

    [Min(0f)] public float fogTransitionSeconds = 1.25f;

    [Header("Day / Night")] [SerializeField]
    private WorldDayNight dayNight = new WorldDayNight();

    [Header("Visual Weather")] [SerializeField]
    private WorldWeather weather = new WorldWeather();

    public float TimeOfDayHours => dayNight.GetHour(SimulationClock.Instance != null
        ? SimulationClock.Instance.SimulationTime
        : 0f);

    public float SecondsPerDay => dayNight.SecondsPerDay;

    private float RainIntensity => weather.GetRainIntensity(dayNight.GetTotalHours(
        SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime : 0f));

    [Header("Tile Lighting")] [Range(0, 32)]
    public int sunlightLevel = 32;

    [Range(0, 32)] public int moonlightLevel = 4;
    [Tooltip("Face-adjacent steps for indirect sky light to reach zero. Direct open sky is not attenuated.")]
    [Range(1, 32)] public int skyLightRange = 10;
    [Tooltip("Fraction of sky light transmitted through each layer of tree leaves.")]
    [Range(0f, 1f)] public float leafSkyTransmission = 0.8f;
    [Tooltip("Lowest terrain brightness, including sealed rooms and unlit tiles. Zero allows complete darkness.")]
    [Range(0f, 1f)] public float minimumTileBrightness = 0f;
    [Tooltip("Brightness curve exponent. Above one darkens gradients; below one brightens them.")]
    [Range(0.25f, 4f)] public float lightingContrast = 1f;
    [Tooltip("Multiplier for emitting blocks. Does not change their block-step range.")]
    [Range(0f, 2f)] public float blockLightBrightness = 1f;
    [Tooltip("Seconds between starting gameplay lighting rebuilds. Initial loading bypasses this delay.")]
    [Range(0f, 1f)] public float lightingUpdateInterval = 0.25f;
    [Tooltip("Gameplay lighting CPU target within the shared background budget. Initial loading uses the full budget.")]
    [Range(0.25f, 4f)] public float lightingFrameBudgetMs = 1f;
    internal int SkyPropagationRange => Mathf.Clamp(skyLightRange, 1, 32);
    internal float LeafSkyTransmission => Mathf.Clamp01(leafSkyTransmission);
    private int appliedSkyRange = -1;
    private float appliedLeafTransmission = -1f;
    public int SkyLightLevel => Mathf.RoundToInt(SkyLightBrightness * 32f);

    private float SkyLightBrightness => Mathf.Lerp(
        Mathf.Clamp(moonlightLevel, 0, 32), Mathf.Clamp(sunlightLevel, 0, 32),
        dayNight.GetDaylight(TimeOfDayHours)) / 32f;

    private readonly WorldTileLighting tileLighting = new WorldTileLighting();
    private bool tileLightingDirty = true;
    internal bool IsTitlePreview { get; set; }
    private float nextTileLightingUpdate;
    private IEnumerator<int> tileLightingWork;
    private readonly HashSet<Chunk> tileLightingMeshes = new HashSet<Chunk>();
    private readonly List<Chunk> tileLightingMeshBatch = new List<Chunk>();
    private readonly List<Vector3Int> spawnLightingAnchors = new List<Vector3Int>();
    private readonly System.Diagnostics.Stopwatch tileLightingTimer = new System.Diagnostics.Stopwatch();

    private static readonly Unity.Profiling.ProfilerMarker LightingMarker =
        new Unity.Profiling.ProfilerMarker("VoxelWorld.TileLighting");

    internal int LastLightingProcessedChunks => tileLighting.LastProcessedChunkCount;
    internal int LastLightingChangedChunks => tileLighting.LastChangedChunkCount;

    private readonly Dictionary<(Material source, bool cutout, bool liquid), Material> tileMaterials =
        new Dictionary<(Material, bool, bool), Material>();

    internal void InvalidateTileLighting()
    {
        tileLightingWork?.Dispose();
        tileLightingWork = null;
        tileLightingMeshes.Clear();
        tileLightingDirty = true;
        tileLighting.ClearRoofs();
    }

    internal void InvalidateTileLighting(Vector3Int cell)
    {
        if (IsTitlePreview) return;
        tileLightingDirty = true;
        tileLighting.InvalidateRoof(cell);
        tileLighting.Invalidate(GetChunkCoord(cell.x, cell.y, cell.z));
    }

    internal void InvalidateChunkLighting(Vector3Int coord)
    {
        if (IsTitlePreview) return;
        tileLightingDirty = true;
        tileLighting.Invalidate(coord);
        Vector3Int origin = coord * ChunkSize;
        for (int x = 0; x < ChunkSize; x++)
        for (int z = 0; z < ChunkSize; z++)
            tileLighting.InvalidateRoof(origin + new Vector3Int(x, 0, z));
    }

    internal Vector2 SampleTileLighting(Vector3Int cell) => tileLighting.Sample(this, cell);

    public float GetTileBrightness(Vector3Int cell)
    {
        RefreshLightingSettings();
        // Edit-mode queries are deterministic; gameplay reads the last completed update without stalling.
        if (!Application.isPlaying &&
            (tileLightingDirty || tileLightingWork != null || tileLightingMeshes.Count > 0))
            RebuildTileLighting();
        Vector2 value = SampleTileLighting(cell);
        return EvaluateTileBrightness(value);
    }

    internal float EvaluateTileBrightness(Vector2 light) =>
        Mathf.Lerp(Mathf.Clamp01(minimumTileBrightness), 1f,
            Mathf.Pow(Mathf.Clamp01(Mathf.Max(light.x * Mathf.Clamp(blockLightBrightness, 0f, 2f),
                light.y * SkyLightBrightness)), Mathf.Clamp(lightingContrast, 0.25f, 4f)));

    private void RefreshLightingSettings()
    {
        int range = SkyPropagationRange;
        float transmission = LeafSkyTransmission;
        if (range == appliedSkyRange && transmission == appliedLeafTransmission) return;
        bool initialized = appliedSkyRange >= 0;
        appliedSkyRange = range;
        appliedLeafTransmission = transmission;
        if (!initialized) return;
        tileLighting.InvalidateSettings();
        tileLightingDirty = true;
    }

    private void RebuildTileLighting()
    {
        do
        {
            if (tileLightingWork == null) tileLightingWork = TileLightingSteps().GetEnumerator();
            while (tileLightingWork.MoveNext())
            {
            }

            tileLightingWork.Dispose();
            tileLightingWork = null;
        } while (tileLightingDirty || tileLightingMeshes.Count > 0);
    }

    internal void QueueTileLightingMesh(Chunk chunk) => tileLightingMeshes.Add(chunk);

    private IEnumerable<int> TileLightingSteps()
    {
        if (tileLightingDirty)
        {
            tileLightingDirty = false;
            using (var work = tileLighting.RebuildSteps(this, tileLightingMeshes).GetEnumerator())
            {
                while (true)
                {
                    bool more;
                    using (LightingSolverMarker.Auto())
                    using (VoxelPerformance.Measure(VoxelCost.LightingSolver))
                        more = work.MoveNext();
                    if (!more) break;
                    yield return work.Current;
                }
            }
        }

        var meshes = tileLightingMeshBatch;
        meshes.Clear();
        meshes.AddRange(tileLightingMeshes);
        tileLightingMeshes.Clear();
        foreach (Chunk chunk in meshes)
        {
            if (chunk == null) continue;
            using (var work = chunk.RefreshTileLightingSteps().GetEnumerator())
            {
                while (true)
                {
                    bool more;
                    using (LightingVerticesMarker.Auto())
                    using (VoxelPerformance.Measure(VoxelCost.LightingVertices))
                        more = work.MoveNext();
                    if (!more) break;
                    yield return work.Current;
                }
            }
        }
    }

    private void ProcessTileLighting()
    {
        RefreshLightingSettings();
        // Finish the initial terrain batch before lighting it; generation otherwise invalidates every slice.
        if (spawnPending && !IsInitialTerrainReady()) return;
        double budget = WorldBackgroundBudget.TakeRemaining(spawnPending ? WorldBackgroundBudget.FrameBudgetMs :
            Mathf.Clamp(lightingFrameBudgetMs, 0.25f, 4f));
        if (budget <= 0) return;
        using var marker = LightingMarker.Auto();
        tileLightingTimer.Restart();
        if (tileLightingWork == null)
        {
            if (!tileLightingDirty && tileLightingMeshes.Count == 0) return;
            if (!spawnPending && tileLightingMeshes.Count == 0 && Time.unscaledTime < nextTileLightingUpdate) return;
            tileLightingWork = TileLightingSteps().GetEnumerator();
            nextTileLightingUpdate = Time.unscaledTime + Mathf.Clamp(lightingUpdateInterval, 0f, 1f);
        }

        try
        {
            do
            {
                if (tileLightingWork.MoveNext()) continue;
                tileLightingWork.Dispose();
                tileLightingWork = null;
                break;
            } while (tileLightingTimer.Elapsed.TotalMilliseconds < budget);
        }
        finally
        {
            WorldBackgroundBudget.Record(tileLightingTimer.Elapsed.TotalMilliseconds);
        }
    }

    private static readonly Unity.Profiling.ProfilerMarker LightingSolverMarker =
        new Unity.Profiling.ProfilerMarker("VoxelLighting.SolverSlice");

    private static readonly Unity.Profiling.ProfilerMarker LightingVerticesMarker =
        new Unity.Profiling.ProfilerMarker("VoxelLighting.VertexSlice");

    internal float[] GetLightingSkyColumn(int x, int z)
    {
        var levels = new float[Chunk.WORLD_HEIGHT];
        FillLightingSkyColumn(x, z, levels);
        return levels;
    }

    internal void FillLightingSkyColumn(int x, int z, float[] levels)
    {
        foreach (int step in FillLightingSkyColumnSteps(x, z, levels))
        {
        }
    }

    internal IEnumerable<int> FillLightingSkyColumnSteps(int x, int z, float[] levels)
    {
        VoxelPerformance.Count(VoxelWork.SkyColumnBuilds);
        System.Array.Clear(levels, 0, levels.Length);
        float transmission = 1f;
        int terrain = biomes != null && biomes.Length > 0 ? GetTerrainHeight(x, z) : -1;
        int size = ChunkSize;
        int scanned = 0;
        for (int top = Chunk.WORLD_HEIGHT - 1; top >= 0 && transmission > 0f; top -= size)
        {
            Vector3Int coord = GetChunkCoord(x, top, z);
            activeChunks.TryGetValue(coord, out Chunk chunk);
            savedChunkData.TryGetValue(coord, out var saved);
            int bottom = top - size + 1;
            int localX = x - coord.x * size;
            int localZ = z - coord.z * size;
            for (int y = top; y >= bottom && transmission > 0f; y--)
            {
                BlockData block = null;
                if (chunk != null)
                {
                    if (chunk.HasBlocks) block = chunk.GetBlock(localX, y - bottom, localZ);
                }
                else if (saved != null)
                {
                    int index = localX + size * (localZ + size * (y - bottom));
                    block = BlockManager.Instance.GetBlockData(saved.blocks[index]);
                }
                // Unknown terrain below its generated surface must not expose caves to the sky.
                else if (y <= terrain) transmission = 0f;

                if (WorldTileLighting.BlocksLight(block)) transmission = 0f;
                else if (block != null && block.isTreeLeaf) transmission *= LeafSkyTransmission;
                levels[y] = transmission;
                if (++scanned % 32 == 0) yield return 0;
            }
        }
    }

    internal Vector2 SampleTileLightingVertex(Vector3 position, Vector3Int normal)
    {
        Vector3 centered = position + (Vector3)normal * 0.501f - Vector3.one * 0.5f;
        Vector3Int min = Vector3Int.FloorToInt(centered);
        Vector3 blend = centered - min;
        Vector2 value = Vector2.zero;
        for (int y = 0; y < 2; y++)
        for (int z = 0; z < 2; z++)
        for (int x = 0; x < 2; x++)
        {
            float weight = (x == 0 ? 1f - blend.x : blend.x) *
                           (y == 0 ? 1f - blend.y : blend.y) * (z == 0 ? 1f - blend.z : blend.z);
            value += SampleTileLighting(min + new Vector3Int(x, y, z)) * weight;
        }

        return value;
    }

    internal void ApplyTileMaterial(MeshRenderer renderer, bool cutout, bool liquid = false)
    {
        if (renderer == null || BlockManager.Instance == null) return;
        Material source = cutout && BlockManager.Instance.transparentMaterial != null
            ? BlockManager.Instance.transparentMaterial
            : BlockManager.Instance.worldMaterial;
        if (source == null) source = defaultMaterial;
        if (source == null) return;
        var key = (source, cutout, liquid);
        if (!tileMaterials.TryGetValue(key, out Material material))
        {
            Shader shader = Resources.Load<Shader>("TileLighting");
            if (shader == null || !shader.isSupported)
            {
                Debug.LogError("Tile lighting requires the supported TileLighting shader.", this);
                return;
            }

            material = new Material(shader)
                { name = source.name + " (Tile Lighting)", hideFlags = HideFlags.HideAndDontSave };
            string atlasProperty = BlockManager.GetAtlasTextureProperty(source);
            if (atlasProperty != null)
            {
                material.SetTexture("_MainTex", source.GetTexture(atlasProperty));
                material.SetTextureScale("_MainTex", source.GetTextureScale(atlasProperty));
                material.SetTextureOffset("_MainTex", source.GetTextureOffset(atlasProperty));
            }

            material.SetFloat("_AlphaClip", cutout ? 1f : 0f);
            foreach (string property in new[] { "_SrcBlend", "_DstBlend", "_ZWrite", "_Cull", "_Cutoff" })
                if (source.HasProperty(property))
                    material.SetFloat(property, source.GetFloat(property));
            if (liquid)
            {
                material.SetOverrideTag("RenderType", "Transparent");
                material.SetFloat("_AlphaClip", 0f);
                material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0f);
                material.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }
            else
            {
                material.renderQueue = cutout ? 2450 : source.renderQueue;
            }

            tileMaterials.Add(key, material);
        }

        ApplyLightingSettings(material);
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        renderer.receiveShadows = false;
    }

    private void ApplyLightingSettings(Material material)
    {
        material.SetFloat("_TileSkyBrightness", SkyLightBrightness * weather.GetSkyBrightnessMultiplier(RainIntensity));
        material.SetFloat("_TileMinimumBrightness", Mathf.Clamp01(minimumTileBrightness));
        material.SetFloat("_TileLightingContrast", Mathf.Clamp(lightingContrast, 0.25f, 4f));
        material.SetFloat("_TileBlockBrightness", Mathf.Clamp(blockLightBrightness, 0f, 2f));
    }

    [Header("3. Biome Strategy (Voronoi)")]
    [Tooltip(
        "Available biomes, selected using temperature and Voronoi regions. Also defines their terrain blocks and features.")]
    public VoxelBiomeSO[] biomes;

    [Tooltip("Size of Voronoi biome cells, in chunks. Higher values create larger biome regions.")]
    public int biomeCellSize = 15;

    [Tooltip(
        "Frequency of the temperature map used to select biomes. Lower values create broader temperature regions.")]
    public float temperatureScale = 0.002f;

    [Tooltip(
        "Coordinate offset for biome temperature and height noise. Randomized further for new worlds and restored from saves.")]
    public float biomeOffset = 5000f;

    [Header("4. Generation Noise")]
    [Tooltip(
        "Maximum horizontal displacement, in blocks, applied to terrain noise coordinates. Higher values distort terrain more.")]
    public float warpStrength = 15f;

    [Tooltip("Frequency of horizontal terrain distortion. Lower values produce broader, gentler distortions.")]
    public float warpScale = 0.03f;

    [Tooltip("Frequency of the additional world-wide height noise. Lower values produce broader hills.")]
    public float globalScale = 0.005f;

    [Tooltip("Maximum added height, in blocks, from world-wide height noise.")]
    public int globalAmplitude = 30;

    [Tooltip("Base elevation, in blocks, added to biome terrain and world-wide height noise.")]
    public int globalHeightOffset = 64;

    [Header("4.1 Water Pools")]
    [Tooltip("Generate small, contained pools in newly generated terrain.")]
    public bool generateWaterPools = true;

    private BlockData poolWater;
    private bool poolWaterErrorReported;

    [Header("4.1 Ore Generation")]
    [Tooltip("Generate deposits from the definitions in Resources/Ores in newly generated rock.")]
    public bool generateOres = true;

    private OreGenerationSO[] oreDefinitions;

    [Header("4.1 Cave Generation")]
    [Tooltip(
        "Master switch for all cave carving, including noise caverns and cylindrical tunnels. Affects newly generated terrain.")]
    public bool generateCaves = true;

    [Tooltip(
        "Shared minimum distance above world bottom (Y = 0), in blocks. Used by cave types without a range override.")]
    [InspectorName("Cave Min Bottom Distance"), Min(0)]
    public int caveMinY = 4;

    [Tooltip("Shared maximum distance above world bottom, in blocks. -1 means no limit.")]
    [InspectorName("Cave Max Bottom Distance"), Min(-1)]
    public int caveMaxY = -1;

    [Tooltip(
        "Shared minimum depth below each terrain column's surface, in blocks. Use 0 to allow entrances. Never bypassed by entrances.")]
    [InspectorName("Cave Min Surface Depth"), Min(0)]
    public int caveSurfaceDepth = 4;

    [Tooltip("Shared maximum depth below each terrain column's surface, in blocks. -1 means no limit.")] [Min(-1)]
    public int caveMaxSurfaceDepth = -1;

    [Header("4.1.1 Caverns")]
    [Tooltip("Add irregular noise caverns alongside the cylindrical tunnels. Requires Generate Caves.")]
    public bool generateCaverns = false;

    [Tooltip("Use Cavern Range instead of the four shared cave range limits.")]
    public bool overrideCavernRange = false;

    [Tooltip(
        "Independent cavern limits. All four constraints must be satisfied. Only used when Override Cavern Range is enabled.")]
    public CaveGenerationRange cavernRange = new CaveGenerationRange();

    [Tooltip(
        "Noise cutoff for irregular caverns only. Lower values carve larger, more frequent caverns; higher values carve fewer.")]
    [Range(0.5f, 0.9f)]
    public float caveThreshold = 0.66f;

    [Tooltip("Main noise frequency for irregular caverns only. Lower values create larger cavern features.")]
    [Min(0.001f)]
    public float caveNoiseScale = 0.035f;

    [Tooltip(
        "Detail noise frequency for irregular caverns only. Higher values create finer variations in cavern walls.")]
    [Min(0.001f)]
    public float caveDetailScale = 0.08f;

    [Header("4.2 Thin Tunnel Generation")]
    [Tooltip(
        "Carve cylindrical passages along winding paths. Requires Generate Caves and respects the selected tunnel range.")]
    public bool generateThinTunnels = true;

    [Tooltip("Use Tunnel Range instead of the four shared cave range limits.")]
    public bool overrideTunnelRange = false;

    [Tooltip(
        "Independent tunnel limits. All four constraints must be satisfied, including at entrances. Only used when Override Tunnel Range is enabled.")]
    public CaveGenerationRange tunnelRange = new CaveGenerationRange();

    [Tooltip(
        "Slope the first branch upward from its central chamber toward the surface, where the selected range allows openings. Never bypasses range limits.")]
    public bool tunnelSurfaceEntrances = true;

    [Tooltip("Radius of the circular tunnel cross-section, in blocks.")] [Min(1f)]
    public float tunnelRadius = 2.5f;

    [Tooltip("Path length of each winding tunnel, in blocks. Higher values also increase generation work.")] [Min(4f)]
    public float tunnelLength = 160f;

    [Tooltip(
        "Size of each cave-network cell, in blocks, with one central chamber per cell. Lower values create denser networks and more generation work.")]
    [Min(16)]
    public int tunnelCellSize = 80;

    [Tooltip(
        "Radius of each spherical central chamber, in blocks. Uses the tunnel range, independently of Generate Caverns. Shrinks to fit narrow vertical ranges, but never below the tunnel radius.")]
    [Min(1f)]
    public float centralCavernRadius = 8f;

    [Tooltip("Number of tunnels radiating from each central chamber. More branches increase generation work.")]
    [Range(1, 12)]
    public int tunnelBranchCount = 4;

    [Tooltip(
        "Optional additional maximum underground tunnel center elevation, in blocks. -1 disables this cap. Entrance ramps may start above it, but never bypass the selected carving range.")]
    [Min(-1)]
    public int tunnelMaxY = -1;

    [Tooltip("Maximum horizontal turn per path step, in degrees. Lower values produce straighter tunnels.")]
    [Range(0f, 90f)]
    public float tunnelTurnAngle = 17.2f;

    [Tooltip("Maximum underground uphill or downhill slope, in degrees.")] [Range(0f, 80f)]
    public float tunnelSlopeAngle = 17.2f;

    [Tooltip("Uphill angle of the first branch toward a surface entrance, in degrees.")] [Range(1f, 80f)]
    public float tunnelEntranceAngle = 34.4f;

    [Tooltip(
        "Distance between tunnel path points, in blocks. Lower values create smoother bends but increase generation work.")]
    [Range(0.5f, 8f)]
    public float tunnelStepLength = 4f;

    [Tooltip("Frequency of changes in tunnel direction along the path. Lower values create longer, gentler bends.")]
    [Min(0.001f)]
    public float tunnelBendScale = 0.08f;

    [Header("5. Main Thread Streaming Budget")]
    [Tooltip(
        "Time budget in milliseconds per frame for queued chunk generation and meshing. Individual operations can exceed it; higher values load faster but may reduce frame rate.")]
    public float maxMsPerFrame = 8f;

    [Header("6. Save / Load System")]
    [Tooltip("World save filename without an extension. Stored as a .save file in Application.persistentDataPath.")]
    public string saveFileName = "World1";

    [Tooltip("Load the named world save on startup if it exists; otherwise generate a new world.")]
    public bool loadOnStart = true;

#if UNITY_EDITOR
    [Header("7. Cave Debug Preview (Editor Only)")]
    [Tooltip("Network cell to inspect. World X/Z location is this coordinate multiplied by Tunnel Cell Size.")]
    public Vector2Int caveDebugCell = Vector2Int.zero;

    [Tooltip(
        "Tunnel seed for edit-mode previews. Play-mode previews always use the running world's seed. Terrain noise uses the current world settings.")]
    public int caveDebugSeed = 17;

    [Tooltip("Show the last preview through terrain in the Scene view. Enable the Scene view Gizmos toggle.")]
    public bool caveDebugXRay = true;

    [Tooltip("World Y elevation of the horizontal slice. Refresh the preview after changing this.")] [Min(0)]
    public int caveDebugSliceY = 32;

    [Tooltip(
        "Width and depth of the slice in blocks, centered on the selected network's origin. Resolution is one pixel per block.")]
    [Range(32, 256)]
    public int caveDebugSliceSize = 128;

    private List<TunnelSegment> caveDebugSegments;
    private Bounds caveDebugBounds;
    private bool caveDebugStale;

    [ContextMenu("Cave Debug/Preview Selected Network")]
    public void PreviewCaveGeneration()
    {
        if (biomes == null || biomes.Length == 0 || biomes.Any(b => b == null))
        {
            Debug.LogWarning("Assign valid biomes before previewing cave generation.", this);
            return;
        }

        int previousSeed = seedOffset;
        Texture2D slice = null;
        try
        {
            if (!Application.isPlaying) seedOffset = caveDebugSeed;
            caveDebugSegments = generateCaves && generateThinTunnels
                ? BuildTunnelNetwork(caveDebugCell.x, caveDebugCell.y)
                : new List<TunnelSegment>();
            int cellSize = Mathf.Max(16, tunnelCellSize);
            int pathSeed = seedOffset ^ 0x1B56C4E9;
            Vector3 origin = new Vector3(
                (caveDebugCell.x + HashCaveNoise(caveDebugCell.x, 0, caveDebugCell.y, pathSeed)) * cellSize,
                caveDebugSliceY,
                (caveDebugCell.y + HashCaveNoise(caveDebugCell.x, 2, caveDebugCell.y, pathSeed)) * cellSize);
            caveDebugBounds = new Bounds(origin, Vector3.one * 16f);
            foreach (TunnelSegment segment in caveDebugSegments)
            {
                caveDebugBounds.Encapsulate(new Bounds(segment.a, Vector3.one * segment.radius * 2f));
                caveDebugBounds.Encapsulate(new Bounds(segment.b, Vector3.one * segment.radius * 2f));
            }

            int size = Mathf.Clamp(caveDebugSliceSize, 32, 256);
            int startX = Mathf.FloorToInt(origin.x) - size / 2;
            int startZ = Mathf.FloorToInt(origin.z) - size / 2;
            int sliceY = Mathf.Clamp(caveDebugSliceY, 0, Chunk.WORLD_HEIGHT - 1);
            var pixels = new Color[size * size];
            int carved = 0;
            for (int z = 0; z < size; z++)
            {
                for (int x = 0; x < size; x++)
                {
                    int surface = GetTerrainHeight(startX + x, startZ + z);
                    Vector3 position = new Vector3(startX + x + 0.5f, sliceY + 0.5f, startZ + z + 0.5f);
                    Color color = sliceY > surface ? new Color(0.25f, 0.35f, 0.45f) : new Color(0.12f, 0.12f, 0.12f);
                    bool cave = false;
                    if (sliceY <= surface && generateCaves)
                    {
                        if (ShouldCarveCave(startX + x, sliceY, startZ + z, surface))
                        {
                            color = new Color(0.65f, 0.3f, 0.85f);
                            cave = true;
                        }

                        if (IsWithinCaveRange(sliceY, surface, true))
                        {
                            for (int i = 0; i < caveDebugSegments.Count; i++)
                            {
                                TunnelSegment segment = caveDebugSegments[i];
                                Vector3 direction = segment.b - segment.a;
                                float t = direction.sqrMagnitude > 0f
                                    ? Mathf.Clamp01(Vector3.Dot(position - segment.a, direction) /
                                                    direction.sqrMagnitude)
                                    : 0f;
                                if ((position - segment.a - direction * t).sqrMagnitude >
                                    segment.radius * segment.radius) continue;
                                color = i == 0 ? Color.yellow : Color.cyan;
                                cave = true;
                                break;
                            }
                        }
                    }

                    if (cave) carved++;
                    pixels[z * size + x] = color;
                }
            }

            slice = new Texture2D(size, size, TextureFormat.RGB24, false)
                { filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            slice.SetPixels(pixels);
            slice.Apply();
            caveDebugStale = false;
            CaveGenerationDebugWindow.ShowPreview(slice,
                $"Cell {caveDebugCell} | Seed {seedOffset} | Y {sliceY}\n" +
                $"X {startX}..{startX + size - 1}, Z {startZ}..{startZ + size - 1} | Carved pixels: {carved}\n" +
                $"Network segments: {caveDebugSegments.Count} (includes central chamber)");
            slice = null; // The window owns the texture until refreshed or closed.
            SceneView.RepaintAll();
            if (caveDebugSegments.Count == 0 && generateCaves && generateThinTunnels)
                Debug.LogWarning(
                    "No connected network fits this cell's terrain and range limits. Try another cell or widen the ranges.",
                    this);
        }
        finally
        {
            seedOffset = previousSeed;
            tunnelTerrainHeights.Clear();
            if (slice != null) DestroyImmediate(slice);
        }
    }

    [ContextMenu("Cave Debug/Frame Preview in Scene View")]
    public void FrameCavePreview()
    {
        if (caveDebugSegments == null || caveDebugStale) PreviewCaveGeneration();
        if (caveDebugSegments == null) return;
        if (SceneView.lastActiveSceneView != null)
            SceneView.lastActiveSceneView.Frame(caveDebugBounds, false);
        else
            Debug.LogWarning("Open a Scene view to frame the cave preview.", this);
    }

    void OnDrawGizmos()
    {
        if (!caveDebugXRay || caveDebugSegments == null) return;
        CompareFunction previousDepth = Handles.zTest;
        Color previousColor = Handles.color;
        try
        {
            Handles.zTest = CompareFunction.Always;
            for (int i = 0; i < caveDebugSegments.Count; i++)
            {
                TunnelSegment segment = caveDebugSegments[i];
                Handles.color = caveDebugStale ? Color.gray : i == 0 ? Color.yellow : Color.cyan;
                if (i == 0)
                {
                    Handles.DrawWireDisc(segment.a, Vector3.up, segment.radius);
                    Handles.DrawWireDisc(segment.a, Vector3.right, segment.radius);
                    Handles.DrawWireDisc(segment.a, Vector3.forward, segment.radius);
                    Handles.Label(segment.a,
                        caveDebugStale ? "Cave preview OUTDATED - refresh" : $"Central cavern {caveDebugCell}");
                }
                else
                {
                    Handles.DrawLine(segment.a, segment.b);
                    Handles.DrawWireDisc(segment.b, (segment.b - segment.a).normalized, segment.radius);
                }
            }
        }
        finally
        {
            Handles.zTest = previousDepth;
            Handles.color = previousColor;
        }
    }
#endif

    // --- INTERNAL DATA ---
    struct TunnelSegment
    {
        public Vector3 a, b;
        public float radius;

        public TunnelSegment(Vector3 a, Vector3 b, float radius)
        {
            this.a = a;
            this.b = b;
            this.radius = radius;
        }
    }

    private readonly Dictionary<Vector2Int, List<TunnelSegment>> tunnelNetworks =
        new Dictionary<Vector2Int, List<TunnelSegment>>();

    private readonly Queue<Vector2Int> tunnelNetworkOrder = new Queue<Vector2Int>();
    private readonly Dictionary<Vector2Int, int> tunnelTerrainHeights = new Dictionary<Vector2Int, int>();
    private Dictionary<Vector3Int, Chunk> activeChunks = new Dictionary<Vector3Int, Chunk>();

    // Chunk Save Data Dictionary
    private Dictionary<Vector3Int, Chunk.ChunkSaveData> savedChunkData =
        new Dictionary<Vector3Int, Chunk.ChunkSaveData>();

    // Queues
    private HashSet<Vector3Int> chunksDataQueued = new HashSet<Vector3Int>();
    private HashSet<Vector3Int> chunksMeshQueued = new HashSet<Vector3Int>();
    private readonly HashSet<Vector3Int> liquidOnlyMeshesQueued = new HashSet<Vector3Int>();
    private List<Vector3Int> creationList = new List<Vector3Int>();
    private List<Chunk> meshingList = new List<Chunk>();
    private bool meshingListNeedsSort;
    private Vector3 lastMeshPriorityPosition;
    private readonly Dictionary<Chunk, float> meshPriorities = new Dictionary<Chunk, float>();

    private static readonly Unity.Profiling.ProfilerMarker MeshSortMarker =
        new Unity.Profiling.ProfilerMarker("VoxelWorld.SortMeshQueue");

    public int PendingGenerationCount => creationList.Count;
    public int PendingMeshCount => meshingList.Count;
    public int PendingLightingMeshCount => tileLightingMeshes.Count;
    public bool IsLightingPending => tileLightingDirty || tileLightingWork != null || tileLightingMeshes.Count > 0;
    public int GeneratedChunkCount { get; private set; }
    public int FirstMeshCount { get; private set; }
    public int RemeshCount { get; private set; }
    public int LiquidMeshRequestCount { get; private set; }

    private float warpNoiseOffset;
    private int seedOffset; // For deterministic biome seeds
    private HashSet<Vector3Int> lastPawnChunkCoords = new HashSet<Vector3Int>();
    private HashSet<Vector3Int> nextPawnChunkCoords = new HashSet<Vector3Int>();
    private readonly List<Vector3Int> loadChunkOffsets = new List<Vector3Int>();
    private readonly List<Vector3Int> chunksToUnload = new List<Vector3Int>();
    private readonly Dictionary<Vector3Int, int> chunkPriorities = new Dictionary<Vector3Int, int>();
    private readonly HashSet<Vector3Int> spawnChunks = new HashSet<Vector3Int>();
    private bool spawnChunksDirty;

    private static readonly Unity.Profiling.ProfilerMarker GenerateChunkMarker =
        new Unity.Profiling.ProfilerMarker("VoxelWorld.GenerateChunk");

    private static readonly Unity.Profiling.ProfilerMarker MeshChunkMarker =
        new Unity.Profiling.ProfilerMarker("VoxelWorld.MeshChunk");

    private static readonly Unity.Profiling.ProfilerMarker TunnelNetworkMarker =
        new Unity.Profiling.ProfilerMarker("VoxelWorld.BuildTunnelNetwork");

    private static readonly Unity.Profiling.ProfilerMarker FinishSpawnMarker =
        new Unity.Profiling.ProfilerMarker("VoxelWorld.FinishSpawn");

    private int cachedLoadRadius = -1;
    private int cachedVerticalRadius = -1;
    private int cachedUpperRadius = -1;
    private int cachedUnloadBuffer = -1;
    private ChunkStreamingFog streamingFog;
    private int fogChunkRevision;

    private readonly Dictionary<Vector3Int, ChunkFogTransition> fogTransitions =
        new Dictionary<Vector3Int, ChunkFogTransition>();

    private readonly HashSet<Vector3Int> fadingOutChunks = new HashSet<Vector3Int>();

    private void LateUpdate()
    {
        ProcessTileLighting();
        foreach (Material material in tileMaterials.Values)
            ApplyLightingSettings(material);
        Color fogColor = dayNight.Apply(TimeOfDayHours, streamingFogColor);
        var clock = SimulationClock.Instance;
        float simulationSeconds = clock != null ? clock.SimulationTime : 0f;
        float rain = weather.GetRainIntensity(dayNight.GetTotalHours(simulationSeconds));
        fogColor = dayNight.ApplyWeather(fogColor, rain, simulationSeconds, weather.GetSkyBrightnessMultiplier(rain));
        float weatherSpeed = clock != null
            ? (Time.deltaTime > 0f ? clock.SimulationDeltaTime / Time.deltaTime : 0f)
            : (GameModeController.IsWorldPauseOpen ? 0f : 1f);
        weather.UpdateRain(Camera.main, rain, weatherSpeed);
        if (!showStreamingFog)
        {
            ReleaseStreamingFog();
            return;
        }

        if (streamingFog == null) streamingFog = new ChunkStreamingFog();
        float encroachment = Mathf.Clamp(fogEncroachment, 0f, 32f);
        streamingFog.Draw(Camera.main, activeChunks, fogTransitions, fogChunkRevision, ChunkSize,
            fogColor, encroachment, Mathf.Clamp(fogOpaqueDepth, 0f, encroachment), Time.time);
    }

    private void OnDisable()
    {
        tileLightingWork?.Dispose();
        tileLightingWork = null;
        tileLightingDirty = true;
        tileLighting.ClearRoofs();
        ReleaseStreamingFog();
        dayNight.Restore();
        weather.Dispose();
    }

    private void OnDestroy()
    {
        foreach (Material material in tileMaterials.Values)
        {
            if (Application.isPlaying) Destroy(material);
            else DestroyImmediate(material);
        }

        tileMaterials.Clear();
    }

    private void ReleaseStreamingFog()
    {
        streamingFog?.Dispose();
        streamingFog = null;
    }

    private bool creationListNeedsSort;
    private bool hasTrackedPawns;
    private bool spawnPending;
    private PlayerMovement spawningMovement;
    private CharacterController spawningController;
    private bool movementWasEnabled;
    private bool controllerWasEnabled;
    private ColonySave pendingColonyRestore;
    private StationCrafting crafting;
    public StationCrafting Crafting => crafting ??= new StationCrafting(this);
    private readonly HashSet<Vector2Int> preySpawnColumns = new HashSet<Vector2Int>();
    private readonly Queue<Vector3Int> preySpawnQueue = new Queue<Vector3Int>();
    private readonly HashSet<PawnZone> huntingZones = new HashSet<PawnZone>();

    internal void RegisterHuntingZone(PawnZone zone)
    {
        if (zone.kind == PawnZoneKind.Hunting) huntingZones.Add(zone);
    }

    internal void RemoveHuntingZone(PawnZone zone) => huntingZones.Remove(zone);

    internal bool IsInHuntingZone(Vector3Int cell)
    {
        foreach (var zone in huntingZones)
            if (!zone.IsDeleted && zone.Contains(cell))
                return true;
        return false;
    }

    private static SceneReloadRequest pendingSceneReload;

    private sealed class SceneReloadRequest
    {
        public string scenePath;
        public bool loadSave;
        public bool keepSeed;
        public float warp;
        public float biome;
        public int seed;
    }

    public void ReloadScene(bool loadSavedWorld, bool generateNewSeeds)
    {
        pendingSceneReload = new SceneReloadRequest
        {
            scenePath = gameObject.scene.path,
            loadSave = loadSavedWorld,
            keepSeed = !loadSavedWorld && !generateNewSeeds,
            warp = warpNoiseOffset,
            biome = biomeOffset,
            seed = seedOffset
        };
        SceneManager.LoadScene(gameObject.scene.path);
    }

    public bool IsGenerating { get; private set; }
    public IEnumerable<Chunk> ActiveChunks => activeChunks.Values;

    private string WorldSavePath => WorldSession.Active != null ? WorldSession.Active.savePath :
        Path.Combine(Application.persistentDataPath,
            ChunkSize == Chunk.CHUNK_SIZE ? saveFileName + ".save" : $"{saveFileName}.chunk{ChunkSize}.save");

    public bool HasWorldSave => File.Exists(WorldSavePath);
    public bool IsPlayerSpawnPending => spawnPending;
    public bool IsInitialLightingPending => spawnPending && IsInitialTerrainReady() &&
        (tileLightingDirty || tileLightingWork != null || tileLightingMeshes.Count > 0);

    void Start()
    {
        runtimeChunkSize = (int)chunkDimensions;
        SceneReloadRequest reload = pendingSceneReload;
        pendingSceneReload = null;
        if (reload != null && reload.scenePath != gameObject.scene.path) reload = null;
        ValidateCaveRanges();
        if (player == null)
        {
            var pm = FindFirstObjectByType<PlayerMovement>();
            if (pm != null) player = pm.transform;
            else if (Camera.main != null) player = Camera.main.transform;
        }

        BeginPlayerSpawn();

        string path = WorldSavePath;
        bool selectedWorld = WorldSession.Active != null;
        bool shouldLoad = reload != null ? reload.loadSave : selectedWorld || loadOnStart;
        if (shouldLoad && File.Exists(path))
        {
            if (!TryLoadWorld(out string message, replacingWorld: false))
            {
                if (selectedWorld) { ReturnAfterLoadFailure(message); return; }
                Debug.LogWarning(message);
                StartNewWorld();
            }
        }
        else if (selectedWorld && shouldLoad &&
                 (WorldSession.Active.hasBeenSaved || (reload != null && reload.loadSave)))
        {
            ReturnAfterLoadFailure("The world save is missing: " + path);
            return;
        }
        else if (reload != null && reload.keepSeed)
        {
            warpNoiseOffset = reload.warp;
            biomeOffset = reload.biome;
            seedOffset = reload.seed;
            StartCoroutine(ProcessWorldQueues());
        }
        else if (reload == null && selectedWorld && WorldSession.Active.hasInitialSeed)
        {
            warpNoiseOffset = WorldSession.Active.initialWarp;
            biomeOffset = WorldSession.Active.initialBiome;
            seedOffset = WorldSession.Active.initialSeed;
            StartCoroutine(ProcessWorldQueues());
        }
        else StartNewWorld();
    }

    private void ReturnAfterLoadFailure(string message)
    {
        Debug.LogError(message);
        WorldSession.TitleError = message;
        SceneManager.LoadScene("Title");
    }

    private void StartNewWorld()
    {
        warpNoiseOffset = UnityEngine.Random.Range(0f, 10000f);
        biomeOffset += UnityEngine.Random.Range(0f, 10000f);
        seedOffset = UnityEngine.Random.Range(0, 100000);
        StartCoroutine(ProcessWorldQueues());
    }

    void Update()
    {
        if (WorldSession.CapturingThumbnail) return;
        bool loadRadiusChanged = EnsureLoadChunkOffsets();
        if (spawnChunksDirty) RefreshSpawnChunks();
        nextPawnChunkCoords.Clear();
        if (spawnPending && pendingColonyRestore != null)
        {
            foreach (var pawn in pendingColonyRestore.pawns)
                if (pawn.preySex == PreySex.None)
                    nextPawnChunkCoords.Add(GetChunkCoord(pawn.grid.x, pawn.grid.y, pawn.grid.z));
        }
        else if (!spawnPending)
        {
            foreach (Pawn pawn in Pawn.ActivePawns)
            {
                if (pawn == null || pawn.World != this || !pawn.IsControllable) continue;
                nextPawnChunkCoords.Add(GetPawnChunkCoord(pawn));
            }
        }

        if (!spawnPending && nextPawnChunkCoords.Count > 0) hasTrackedPawns = true;
        if ((spawnPending || !hasTrackedPawns) && player != null)
        {
            Vector3 position = SavedSpawnPosition;
            int x = Mathf.FloorToInt(position.x);
            int z = Mathf.FloorToInt(position.z);
            int y = pendingColonyRestore != null && pendingColonyRestore.hasPlayer
                ? Mathf.FloorToInt(position.y)
                : GetTerrainHeight(x, z);
            nextPawnChunkCoords.Add(GetChunkCoord(x, Mathf.Clamp(y, 0, Chunk.WORLD_HEIGHT - 1), z));
        }

        if (loadRadiusChanged || !nextPawnChunkCoords.SetEquals(lastPawnChunkCoords))
        {
            HashSet<Vector3Int> previousCenters = lastPawnChunkCoords;
            lastPawnChunkCoords = nextPawnChunkCoords;
            nextPawnChunkCoords = previousCenters;
            creationListNeedsSort = creationList.Count > 0;
            UpdateVisibleChunks(lastPawnChunkCoords);
        }

        FinishChunkUnloads();

        // Save/Load/Regen Hotkeys
        if (!GameModeController.IsWorldPauseOpen && Input.GetKey(KeyCode.RightControl))
        {
            if (Input.GetKeyDown(KeyCode.R)) RegenerateWorld(true); // True = Wipe everything and randomize
            if (Input.GetKeyDown(KeyCode.S)) SaveWorld();
            if (Input.GetKeyDown(KeyCode.L)) LoadWorld();
        }
    }

    // --- SAVE / LOAD LOGIC ---
    public void SaveWorld()
    {
        if (!TrySaveWorld(out string message)) Debug.LogError(message);
    }

    public bool TryReturnToTitle(out string message, GameObject hideDuringCapture = null)
    {
        if (WorldSession.CapturingThumbnail)
        {
            message = "A return to title is already in progress.";
            return false;
        }
        if (!Application.CanStreamedLevelBeLoaded("Title"))
        {
            message = "Cannot return to title: Title scene is not in the build settings.";
            return false;
        }
        if (!TrySaveWorld(out message)) return false;
        StartCoroutine(CaptureThumbnailAndReturn(hideDuringCapture));
        return true;
    }

    private IEnumerator CaptureThumbnailAndReturn(GameObject hideDuringCapture)
    {
        float previousScale = Time.timeScale;
        Time.timeScale = 0f;
        WorldSession.CapturingThumbnail = true;
        bool wasActive = hideDuringCapture != null && hideDuringCapture.activeSelf;
        if (wasActive) hideDuringCapture.SetActive(false);
        yield return null;
        yield return new WaitForEndOfFrame();

        Texture2D screenshot = null;
        Texture2D thumbnail = null;
        RenderTexture target = null;
        RenderTexture previousTarget = RenderTexture.active;
        try
        {
            screenshot = ScreenCapture.CaptureScreenshotAsTexture();
            if (screenshot == null) throw new IOException("Screen capture returned no image.");
            float scale = Mathf.Min(1f, 320f / screenshot.width, 180f / screenshot.height);
            int width = Mathf.Max(1, Mathf.RoundToInt(screenshot.width * scale));
            int height = Mathf.Max(1, Mathf.RoundToInt(screenshot.height * scale));
            target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(screenshot, target);
            RenderTexture.active = target;
            thumbnail = new Texture2D(width, height, TextureFormat.RGB24, false);
            thumbnail.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            thumbnail.Apply();
            string path = WorldSavePath + ".png";
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, thumbnail.EncodeToPNG());
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        catch (IOException error) { ReportThumbnailFailure(error.Message); }
        catch (UnauthorizedAccessException error) { ReportThumbnailFailure(error.Message); }
        catch (UnityException error) { ReportThumbnailFailure(error.Message); }
        finally
        {
            RenderTexture.active = previousTarget;
            if (target != null) RenderTexture.ReleaseTemporary(target);
            if (screenshot != null) Destroy(screenshot);
            if (thumbnail != null) Destroy(thumbnail);
            WorldSession.CapturingThumbnail = false;
            if (wasActive && hideDuringCapture != null) hideDuringCapture.SetActive(true);
            Time.timeScale = previousScale;
        }
        SceneManager.LoadScene("Title");
    }

    private void ReportThumbnailFailure(string details)
    {
        string warning = "World saved, but its screenshot could not be saved: " + details;
        Debug.LogWarning(warning);
        WorldSession.TitleError = warning;
    }

    public bool TrySaveWorld(out string message)
    {
        if (spawnPending)
        {
            message = "Wait for the world to finish loading before saving.";
            return false;
        }

        string path = WorldSavePath;
        string tempPath = path + ".tmp";
        try
        {
            WriteWorldSave(tempPath);
            if (File.Exists(path)) File.Replace(tempPath, path, null);
            else File.Move(tempPath, path);
            WorldLibrary.MarkSaved(WorldSession.Active);
            message = $"World saved to: {path}";
            Debug.Log(message);
            return true;
        }
        catch (IOException error)
        {
            message = $"Could not save world: {error.Message}";
        }
        catch (UnauthorizedAccessException error)
        {
            message = $"Could not save world: {error.Message}";
        }

        try
        {
            File.Delete(tempPath);
        }
        catch (IOException error)
        {
            Debug.LogWarning($"Could not remove temporary world save: {error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            Debug.LogWarning($"Could not remove temporary world save: {error.Message}");
        }

        return false;
    }

    private void WriteWorldSave(string path)
    {
        var controller = player != null ? player.GetComponent<GameModeController>() : null;
        var snapshot = ColonySave.Capture(this, controller);
        using (BinaryWriter writer = new BinaryWriter(File.Open(path, FileMode.Create)))
        {
            writer.Write(warpNoiseOffset);
            writer.Write(biomeOffset);
            writer.Write(seedOffset);
            writer.Write(ColonySave.FormatMarker);
            writer.Write(ColonySave.Version);
            writer.Write(ChunkSize);
            writer.Write(JsonUtility.ToJson(snapshot));

            foreach (var kvp in activeChunks)
            {
                if (kvp.Value != null)
                {
                    savedChunkData[kvp.Key] = kvp.Value.GetSaveData();
                }
            }

            writer.Write(savedChunkData.Count);

            int arrayLength = ChunkSize * ChunkSize * ChunkSize;
            int shortArrayByteLength = arrayLength * 2;

            foreach (var kvp in savedChunkData)
            {
                writer.Write(kvp.Key.x);
                writer.Write(kvp.Key.y);
                writer.Write(kvp.Key.z);
                writer.Write(kvp.Value.blocks);
                writer.Write(kvp.Value.fluidLevels);

                byte[] waterBytes = new byte[shortArrayByteLength];
                Buffer.BlockCopy(kvp.Value.waterBodyIDs, 0, waterBytes, 0, shortArrayByteLength);
                writer.Write(waterBytes);
                writer.Write(kvp.Value.blockOrigins);
            }
        }
    }

    public void LoadWorld()
    {
        if (!TryLoadWorld(out string message)) Debug.LogWarning(message);
    }

    public bool TryLoadWorld(out string message, bool replacingWorld = true)
    {
        try
        {
            ReadWorldSave(WorldSavePath);
            if (replacingWorld) RegenerateWorld(false);
            else
            {
                if (pendingColonyRestore != null) BeginPlayerSpawn();
                StartCoroutine(ProcessWorldQueues());
            }

            message = $"World loaded from: {WorldSavePath}";
            Debug.Log(message);
            return true;
        }
        catch (InvalidDataException error)
        {
            message = $"Could not load world: {error.Message}";
        }
        catch (IOException error)
        {
            message = $"Could not load world: {error.Message}";
        }
        catch (UnauthorizedAccessException error)
        {
            message = $"Could not load world: {error.Message}";
        }
        catch (ArgumentException error)
        {
            message = $"Could not load world: {error.Message}";
        }

        return false;
    }

    private void ReadWorldSave(string path)
    {
        float loadedWarp, loadedBiome;
        int loadedSeed;
        ColonySave snapshot = null;
        var loadedChunks = new Dictionary<Vector3Int, Chunk.ChunkSaveData>();
        bool cubicChunkData = false;
        bool hasBlockOrigins = false;
        using (BinaryReader reader = new BinaryReader(File.OpenRead(path)))
        {
            loadedWarp = reader.ReadSingle();
            loadedBiome = reader.ReadSingle();
            loadedSeed = reader.ReadInt32();

            int chunkCount = reader.ReadInt32();
            int savedChunkSize = Chunk.CHUNK_SIZE;
            byte[] blockRemap = null;
            if (chunkCount == ColonySave.FormatMarker)
            {
                int saveVersion = reader.ReadInt32();
                if (saveVersion < 1 || saveVersion > ColonySave.Version)
                    throw new InvalidDataException("Unsupported colony save version.");
                cubicChunkData = saveVersion >= 2;
                hasBlockOrigins = saveVersion >= 8;
                if (saveVersion >= 3) savedChunkSize = reader.ReadInt32();
                ValidateSavedChunkSize(savedChunkSize);
                snapshot = JsonUtility.FromJson<ColonySave>(reader.ReadString());
                if (snapshot == null) throw new InvalidDataException("Missing colony data.");
                snapshot.Validate();
                if (saveVersion < 5)
                {
                    snapshot.preySpawnColumns = new List<Vector2Int>();
                    foreach (var pawn in snapshot.pawns)
                    {
                        if (pawn.preySex == PreySex.None) continue;
                        Vector3Int chunk = GetChunkCoord(pawn.grid.x, pawn.grid.y, pawn.grid.z);
                        snapshot.preySpawnColumns.Add(new Vector2Int(chunk.x, chunk.z));
                    }
                }

                if ((snapshot.pawns.Count > 0 || snapshot.initialPawnsPending) &&
                    (PawnSpawner.Instance == null || PawnSpawner.Instance.pawnPrefab == null ||
                     PawnSpawner.Instance.pawnPrefab.GetComponent<Pawn>() == null))
                    throw new InvalidDataException("The pawn prefab is required to load this colony.");
                if (snapshot.terrainBlockKeys?.Length == 256 && BlockManager.Instance != null)
                {
                    blockRemap = new byte[256];
                    for (int id = 1; id < blockRemap.Length; id++)
                    {
                        string key = snapshot.terrainBlockKeys[id];
                        if (!string.IsNullOrEmpty(key))
                            blockRemap[id] = BlockManager.Instance.GetBlockId(BlockManager.Instance.FindByKey(key));
                    }
                }

                chunkCount = reader.ReadInt32();
            }
            else ValidateSavedChunkSize(savedChunkSize);

            long remainingBytes = reader.BaseStream.Length - reader.BaseStream.Position;
            if (chunkCount < 0 || (chunkCount == 0 && remainingBytes != 0) ||
                (chunkCount > 0 && remainingBytes % chunkCount != 0))
                throw new InvalidDataException("World save has an invalid chunk count or data length.");

            int recordLength = chunkCount > 0 ? (int)(remainingBytes / chunkCount) : 0;
            int chunkArrayLength = ChunkSize * ChunkSize * ChunkSize;
            int chunkWaterByteLength = chunkArrayLength * 2;
            int legacyBytesPerHeight = Chunk.CHUNK_SIZE * Chunk.CHUNK_SIZE * 4;
            int legacySourceHeight = cubicChunkData || chunkCount == 0 ? 0 : (recordLength - 8) / legacyBytesPerHeight;
            if (chunkCount > 0 && cubicChunkData && recordLength != 12 + chunkArrayLength * (hasBlockOrigins ? 5 : 4))
                throw new InvalidDataException("World save has an invalid cubic chunk record length.");
            if (chunkCount > 0 && !cubicChunkData &&
                (recordLength < 8 || (recordLength - 8) % legacyBytesPerHeight != 0 ||
                 legacySourceHeight <= 0 || legacySourceHeight > Chunk.WORLD_HEIGHT))
                throw new InvalidDataException(
                    "Legacy world save chunk height is invalid or exceeds the supported world height.");

            for (int i = 0; i < chunkCount; i++)
            {
                int cx = reader.ReadInt32();
                int cy = cubicChunkData ? reader.ReadInt32() : 0;
                int cz = reader.ReadInt32();
                int sourceArrayLength = cubicChunkData
                    ? chunkArrayLength
                    : Chunk.CHUNK_SIZE * legacySourceHeight * Chunk.CHUNK_SIZE;
                int sourceWaterByteLength = sourceArrayLength * 2;
                byte[] sourceBlocks = reader.ReadBytes(sourceArrayLength);
                byte[] sourceFluidLevels = reader.ReadBytes(sourceArrayLength);
                if (sourceBlocks.Length != sourceArrayLength || sourceFluidLevels.Length != sourceArrayLength)
                    throw new InvalidDataException("World save contains incomplete chunk data.");
                if (blockRemap != null)
                    for (int index = 0; index < sourceBlocks.Length; index++)
                    {
                        byte id = sourceBlocks[index];
                        if (id == 0) continue;
                        if (blockRemap[id] == 0)
                            throw new InvalidDataException(
                                $"Missing terrain block '{snapshot.terrainBlockKeys[id]}' (ID {id}).");
                        sourceBlocks[index] = blockRemap[id];
                    }

                byte[] waterBytes = reader.ReadBytes(sourceWaterByteLength);
                if (waterBytes.Length != sourceWaterByteLength)
                    throw new InvalidDataException("World save contains incomplete water data.");

                if (cubicChunkData)
                {
                    Chunk.ChunkSaveData data = CreateEmptyChunkSaveData();
                    Array.Copy(sourceBlocks, data.blocks, chunkArrayLength);
                    Array.Copy(sourceFluidLevels, data.fluidLevels, chunkArrayLength);
                    Buffer.BlockCopy(waterBytes, 0, data.waterBodyIDs, 0, chunkWaterByteLength);
                    if (hasBlockOrigins)
                    {
                        byte[] origins = reader.ReadBytes(chunkArrayLength);
                        if (origins.Length != chunkArrayLength)
                            throw new InvalidDataException("World save contains incomplete block origin data.");
                        for (int index = 0; index < origins.Length; index++)
                            if (origins[index] > (byte)BlockOrigin.PlayerPlaced ||
                                (sourceBlocks[index] == 0 && origins[index] != (byte)BlockOrigin.Unknown))
                                throw new InvalidDataException("World save contains invalid block origin data.");
                        data.blockOrigins = origins;
                    }

                    loadedChunks[new Vector3Int(cx, cy, cz)] = data;
                }
                else
                {
                    for (int slice = 0; slice < legacySourceHeight; slice += Chunk.CHUNK_SIZE)
                    {
                        Vector3Int coord = new Vector3Int(cx, slice / Chunk.CHUNK_SIZE, cz);
                        Chunk.ChunkSaveData data = CreateEmptyChunkSaveData();
                        int sliceHeight = Mathf.Min(Chunk.CHUNK_SIZE, legacySourceHeight - slice);
                        for (int y = 0; y < sliceHeight; y++)
                        for (int z = 0; z < Chunk.CHUNK_SIZE; z++)
                        for (int x = 0; x < Chunk.CHUNK_SIZE; x++)
                        {
                            int sourceIndex = x + z * Chunk.CHUNK_SIZE +
                                              (slice + y) * Chunk.CHUNK_SIZE * Chunk.CHUNK_SIZE;
                            int targetIndex = x + z * Chunk.CHUNK_SIZE + y * Chunk.CHUNK_SIZE * Chunk.CHUNK_SIZE;
                            data.blocks[targetIndex] = sourceBlocks[sourceIndex];
                            data.fluidLevels[targetIndex] = sourceFluidLevels[sourceIndex];
                            data.waterBodyIDs[targetIndex] = BitConverter.ToInt16(waterBytes, sourceIndex * 2);
                        }

                        loadedChunks[coord] = data;
                    }
                }
            }
        }

        warpNoiseOffset = loadedWarp;
        biomeOffset = loadedBiome;
        seedOffset = loadedSeed;
        savedChunkData = loadedChunks;
        pendingColonyRestore = snapshot;
        preySpawnColumns.Clear();
        if (snapshot?.preySpawnColumns != null) preySpawnColumns.UnionWith(snapshot.preySpawnColumns);
    }

    private void ValidateSavedChunkSize(int savedSize)
    {
        if (savedSize != ChunkSize)
            throw new InvalidDataException(
                $"Save uses {savedSize}-block chunks, but the world is configured for {ChunkSize}-block chunks.");
    }

    // --- CHUNK MANAGEMENT ---
    void UpdateVisibleChunks(HashSet<Vector3Int> centers)
    {
        foreach (Vector3Int coord in spawnChunks) QueueChunkData(coord);
        foreach (Vector3Int center in centers)
        {
            foreach (Vector3Int offset in loadChunkOffsets)
            {
                Vector3Int coord = center + offset;
                if (coord.y < 0 || coord.y >= Chunk.WORLD_HEIGHT / ChunkSize) continue;
                QueueChunkData(coord);
            }
        }

        chunksToUnload.Clear();
        int buffer = Mathf.Max(0, unloadBuffer);
        int horizontal = Mathf.Max(0, viewDistance) + buffer;
        int below = Mathf.Max(0, verticalViewDistance);
        int above = below + Mathf.Max(0, extraPawnHeightAbove);

        foreach (var kvp in activeChunks)
        {
            Vector3Int coord = kvp.Key;
            if (spawnChunks.Contains(coord) ||
                IsChunkInRangeOfAnyCenter(coord, centers, horizontal, below + buffer, above + buffer))
            {
                if (fadingOutChunks.Remove(coord)) SetChunkFogTarget(coord, 0f, 1f);
            }
            else if (showStreamingFog && fogTransitionSeconds > 0f && kvp.Value != null && kvp.Value.MeshRevision > 0)
            {
                if (fadingOutChunks.Add(coord)) SetChunkFogTarget(coord, 1f, 0f);
            }
            else chunksToUnload.Add(coord);
        }

        foreach (var coord in chunksToUnload) UnloadChunk(coord);
    }

    private void QueueChunkData(Vector3Int coord)
    {
        if (activeChunks.ContainsKey(coord) || !chunksDataQueued.Add(coord)) return;
        creationList.Add(coord);
        creationListNeedsSort = true;
    }

    private void SetChunkFogTarget(Vector3Int coord, float target, float defaultOpacity)
    {
        float now = Time.time;
        float current = fogTransitions.TryGetValue(coord, out var previous) ? previous.OpacityAt(now) : defaultOpacity;
        fogTransitions[coord] = new ChunkFogTransition(now, fogTransitionSeconds, current, target);
        fogChunkRevision++;
    }

    private void FinishChunkUnloads()
    {
        if (fadingOutChunks.Count == 0) return;
        chunksToUnload.Clear();
        foreach (var coord in fadingOutChunks)
            if (!showStreamingFog || fogTransitionSeconds <= 0f || fogTransitions[coord].End <= Time.time)
                chunksToUnload.Add(coord);
        foreach (var coord in chunksToUnload) UnloadChunk(coord);
    }

    private void UnloadChunk(Vector3Int coord)
    {
        fadingOutChunks.Remove(coord);
        fogTransitions.Remove(coord);
        if (activeChunks.TryGetValue(coord, out Chunk chunk))
        {
            bool hadBlocks = chunk != null && chunk.HasBlocks;
            if (chunk != null)
            {
                savedChunkData[coord] = chunk.GetSaveData();
                LiquidSimulator.Instance?.UnregisterChunk(chunk);
                meshingList.Remove(chunk);
                meshPriorities.Remove(chunk);
                Destroy(chunk.gameObject);
            }

            activeChunks.Remove(coord);
            InvalidateChunkLighting(coord);
            fogChunkRevision++;
            chunksDataQueued.Remove(coord);
            chunksMeshQueued.Remove(coord);
            liquidOnlyMeshesQueued.Remove(coord);
            if (hadBlocks) QueueNeighborChunkMeshes(coord, occupiedOnly: true);
        }
    }

    // --- ASYNC PROCESSOR ---
    IEnumerator ProcessWorldQueues()
    {
        System.Diagnostics.Stopwatch timer = new System.Diagnostics.Stopwatch();
        bool meshFirst = false;

        while (true)
        {
            if (spawnPending && IsInitialTerrainReady())
            {
                TryFinishPlayerSpawn();
                yield return null;
                continue;
            }
            double availableBudget = WorldBackgroundBudget.TakeRemaining(Mathf.Min(2f, Mathf.Max(0.1f, maxMsPerFrame)));
            if (availableBudget <= 0)
            {
                yield return null;
                continue;
            }

            timer.Restart();
            double budget = availableBudget;

            if (creationListNeedsSort && creationList.Count > 0)
            {
                chunkPriorities.Clear();
                foreach (Vector3Int coord in creationList)
                    chunkPriorities[coord] = spawnChunks.Contains(coord)
                        ? -1
                        : GetNearestCenterDistanceSquared(coord, lastPawnChunkCoords);
                creationList.Sort((a, b) =>
                    chunkPriorities[b].CompareTo(chunkPriorities[a]));
                creationListNeedsSort = false;
            }

            bool generatedChunk = false;
            while (tileLightingWork == null && !meshFirst && creationList.Count > 0 &&
                   (!generatedChunk || timer.Elapsed.TotalMilliseconds <
                       (meshingList.Count > 0 ? budget * 0.5f : budget)))
            {
                int lastIndex = creationList.Count - 1;
                Vector3Int coord = creationList[lastIndex];
                // Publish the spawn meshes before spending the budget on background chunks.
                if (spawnPending && !spawnChunks.Contains(coord)) break;
                creationList.RemoveAt(lastIndex);

                if (IsChunkInLoadRange(coord) && generateCaves && generateThinTunnels &&
                    !savedChunkData.ContainsKey(coord))
                {
                    foreach (Vector2Int key in GetTunnelNetworkCells(coord.x * ChunkSize, coord.z * ChunkSize))
                    {
                        if (tunnelNetworks.ContainsKey(key)) continue;
                        if (timer.Elapsed.TotalMilliseconds >= budget)
                        {
                            WorldBackgroundBudget.Record(timer.Elapsed.TotalMilliseconds);
                            yield return null;
                            while ((budget = WorldBackgroundBudget.TakeRemaining(
                                       Mathf.Min(2f, Mathf.Max(0.1f, maxMsPerFrame)))) <= 0) yield return null;
                            timer.Restart();
                            if (!IsChunkInLoadRange(coord)) break;
                        }

                        GetTunnelNetwork(key);
                    }
                }

                chunksDataQueued.Remove(coord);
                if (!IsChunkInLoadRange(coord)) continue;

                IsGenerating = true;
                using (GenerateChunkMarker.Auto())
                {
                    CreateChunkObject(coord);
                    Chunk chunk = activeChunks[coord];
                    if (savedChunkData.TryGetValue(coord, out Chunk.ChunkSaveData data))
                    {
                        chunk.LoadSaveData(data);
                    }
                    else
                    {
                        GenerateChunkTerrainData(coord);
                        GenerateStructuresForChunk(coord);
                        chunk.isModified = false;
                    }

                    LiquidSimulator.Instance?.RegisterLoadedChunk(chunk);
                    if (chunk.HasBlocks) QueueNeighborChunkMeshes(coord, occupiedOnly: true);
                    QueueChunkMesh(coord);
                    GeneratedChunkCount++;
                }

                IsGenerating = false;
                generatedChunk = true;
                if (creationListNeedsSort) break; // Streaming centers may have changed during tunnel preparation.
            }

            if (meshingList.Count > 0)
            {
                SortMeshQueue();

                bool meshedChunk = false;
                for (int i = meshingList.Count - 1; i >= 0; i--)
                {
                    if ((!meshFirst || meshedChunk) && timer.Elapsed.TotalMilliseconds >= budget) break;

                    Chunk c = meshingList[i];
                    if (c == null)
                    {
                        meshingList.RemoveAt(i);
                        continue;
                    }

                    if (!activeChunks.ContainsKey(c.chunkCoord))
                    {
                        meshingList.RemoveAt(i);
                        continue;
                    }

                    bool firstMesh = c.MeshRevision == 0;
                    bool liquidOnly = liquidOnlyMeshesQueued.Remove(c.chunkCoord) && !firstMesh;
                    using (MeshChunkMarker.Auto())
                    {
                        if (liquidOnly) c.RegenerateLiquidMesh();
                        else c.RegenerateMesh();
                    }
                    if (firstMesh) FirstMeshCount++;
                    else RemeshCount++;
                    if (firstMesh)
                    {
                        if (PawnSpawner.Instance != null && PawnSpawner.Instance.CanSpawnPrey)
                            preySpawnQueue.Enqueue(c.chunkCoord);
                        if (showStreamingFog && fogTransitionSeconds > 0f) SetChunkFogTarget(c.chunkCoord, 0f, 1f);
                        else fogChunkRevision++;
                    }

                    chunksMeshQueued.Remove(c.chunkCoord);
                    meshingList.RemoveAt(i);
                    meshedChunk = true;
                }
            }

            // Give queued meshes a turn if generation consumed the frame's budget.
            meshFirst = !meshFirst && meshingList.Count > 0 && timer.Elapsed.TotalMilliseconds >= budget;
            if (spawnPending)
            {
                using (FinishSpawnMarker.Auto()) TryFinishPlayerSpawn();
            }

            if (!spawnPending && !GameModeController.IsWorldPauseOpen)
            {
                var spawner = PawnSpawner.Instance;
                if (spawner == null || !spawner.CanSpawnPrey) preySpawnQueue.Clear();
                else
                {
                    // Give wildlife a turn even when chunk generation consumes the frame budget.
                    int remaining = 8;
                    while (preySpawnQueue.Count > 0 && remaining-- > 0)
                    {
                        TrySpawnPreyInChunk(preySpawnQueue.Dequeue(), spawner);
                        if (timer.Elapsed.TotalMilliseconds >= budget) break;
                    }
                }
            }

            WorldBackgroundBudget.Record(timer.Elapsed.TotalMilliseconds);
            yield return null;
        }
    }

    private void SortMeshQueue()
    {
        if (player == null) return;
        Vector3 position = player.position;
        if (!meshingListNeedsSort && position == lastMeshPriorityPosition) return;
        using (MeshSortMarker.Auto())
        {
            meshPriorities.Clear();
            foreach (Chunk chunk in meshingList)
                if (chunk != null)
                    meshPriorities[chunk] = ((Vector3)(chunk.chunkCoord * ChunkSize) - position).sqrMagnitude;
            meshingList.Sort(CompareMeshPriority);
            meshingListNeedsSort = false;
            lastMeshPriorityPosition = position;
        }
    }

    private int CompareMeshPriority(Chunk a, Chunk b)
    {
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;
        int spawn = spawnChunks.Contains(a.chunkCoord).CompareTo(spawnChunks.Contains(b.chunkCoord));
        if (spawn != 0) return spawn;
        return meshPriorities[b].CompareTo(meshPriorities[a]);
    }

    internal void CapturePreySpawnColumns(List<Vector2Int> target) => target.AddRange(preySpawnColumns);

    private void TrySpawnPreyInChunk(Vector3Int coord, PawnSpawner spawner)
    {
        if (biomes == null || biomes.Length == 0) return;
        var column = new Vector2Int(coord.x, coord.z);
        int salt = seedOffset ^ 0x37A5C921;
        if (preySpawnColumns.Contains(column) || !IsCameraChunkReady(coord) ||
            (spawner.preySpawnChance < 1f && HashCaveNoise(coord.x, 0, coord.z, salt) >= spawner.preySpawnChance))
            return;

        for (int i = 1; i <= 4; i++)
        {
            int x = coord.x * ChunkSize + Mathf.Min(ChunkSize - 1,
                (int)(HashCaveNoise(coord.x, i * 2, coord.z, salt) * ChunkSize));
            int z = coord.z * ChunkSize + Mathf.Min(ChunkSize - 1,
                (int)(HashCaveNoise(coord.x, i * 2 + 1, coord.z, salt) * ChunkSize));
            VoxelBiomeSO biome = GetBiomeAtBlock(x, z);
            PreySpecies species = spawner.GetPreySpecies(biome);
            if (species == PreySpecies.None) continue;

            var ground = new Vector3Int(x, GetTerrainHeight(x, z), z);
            Vector3Int feet = ground + Vector3Int.up;
            Vector3Int head = feet + Vector3Int.up;
            if (ground.y < 0 || head.y >= Chunk.WORLD_HEIGHT) continue;
            Vector3Int groundChunk = GetChunkCoord(x, ground.y, z);
            Vector3Int feetChunk = GetChunkCoord(x, feet.y, z);
            Vector3Int headChunk = GetChunkCoord(x, head.y, z);
            if ((coord != groundChunk && coord != feetChunk && coord != headChunk) ||
                !IsCameraChunkReady(groundChunk) || !IsCameraChunkReady(feetChunk) || !IsCameraChunkReady(headChunk))
                continue;

            BlockData surface = GetBlock(ground);
            if (surface == null || surface.isLiquid || !VoxelPathHelper.IsWalkable(this, feet)) continue;
            PreySex sex = ((preySpawnColumns.Count ^ seedOffset) & 1) == 0 ? PreySex.Male : PreySex.Female;
            if (spawner.SpawnWildPrey(this, feet, sex, species)) preySpawnColumns.Add(column);
            return;
        }
    }

    void BeginPlayerSpawn()
    {
        if (player == null)
        {
            Debug.LogWarning("Cannot place the player at the world center: no player was found.");
            return;
        }

        if (!spawnPending)
        {
            spawningMovement = player.GetComponent<PlayerMovement>();
            spawningController = player.GetComponent<CharacterController>();
            movementWasEnabled = spawningMovement != null && spawningMovement.enabled;
            controllerWasEnabled = spawningController != null && spawningController.enabled;
            if (spawningMovement != null) spawningMovement.enabled = false;
            if (spawningController != null) spawningController.enabled = false;
        }

        spawnPending = true;
        spawnChunksDirty = true;
        Vector3 position = SavedSpawnPosition;
        MoveSpawningPlayer(new Vector3(position.x, Chunk.WORLD_HEIGHT + 2f, position.z));
    }

    void TryFinishPlayerSpawn()
    {
        if (player == null)
        {
            Debug.LogError("Cannot finish spawning the player: the player no longer exists.");
            CompletePlayerSpawn();
            return;
        }

        if (!IsInitialTerrainReady() || tileLightingDirty || tileLightingWork != null ||
            tileLightingMeshes.Count > 0) return;

        if (pendingColonyRestore != null && pendingColonyRestore.hasPlayer)
        {
            var snapshot = pendingColonyRestore;
            Vector3 positionToRestore = SavedSpawnPosition;
            if (!IsSpawnPositionReady(positionToRestore)) return;
            foreach (var pawn in snapshot.pawns)
                if (pawn.preySex == PreySex.None && !IsSpawnPositionReady(pawn.grid))
                    return;

            pendingColonyRestore = null;
            MoveSpawningPlayer(positionToRestore);
            if (spawningController != null) spawningController.enabled = controllerWasEnabled;
            if (spawningMovement != null) spawningMovement.enabled = movementWasEnabled;
            CompletePlayerSpawn();
            snapshot.Restore(this, player.GetComponent<GameModeController>());
            if (snapshot.initialPawnsPending && PawnSpawner.Instance != null)
                PawnSpawner.Instance.ScheduleInitialPawns();
            return;
        }

        float radius = spawningController != null ? spawningController.radius : 0f;
        Vector3 position = SavedSpawnPosition;
        int minX = Mathf.FloorToInt(position.x - radius);
        int maxX = Mathf.FloorToInt(position.x + radius);
        int minZ = Mathf.FloorToInt(position.z - radius);
        int maxZ = Mathf.FloorToInt(position.z + radius);

        if (spawnChunksDirty || spawnChunks.Count == 0) return;
        foreach (Vector3Int coord in spawnChunks)
            if (!IsSpawnChunkReady(coord))
                return;

        float surfaceHeight = float.NegativeInfinity;
        for (int x = minX; x <= maxX; x++)
        {
            for (int z = minZ; z <= maxZ; z++)
            {
                for (int y = Chunk.WORLD_HEIGHT - 1; y >= 0; y--)
                {
                    BlockData block = GetBlockDataOnly(x, y, z);
                    if (block == null || block.isLiquid) continue;
                    float top = y + (block.voxelModel != null ? 1f : block.boundsMax.y);
                    surfaceHeight = Mathf.Max(surfaceHeight, top);
                    break;
                }
            }
        }

        if (float.IsNegativeInfinity(surfaceHeight))
        {
            Debug.LogError("Cannot place the player at the world center: no solid terrain was generated.");
        }
        else
        {
            float bottomOffset = spawningController != null
                ? spawningController.height * 0.5f - spawningController.center.y + spawningController.skinWidth
                : 0f;
            MoveSpawningPlayer(new Vector3(0f, surfaceHeight + bottomOffset, 0f));
        }

        if (spawningController != null) spawningController.enabled = controllerWasEnabled;
        if (spawningMovement != null) spawningMovement.enabled = movementWasEnabled;
        CompletePlayerSpawn();
        if (pendingColonyRestore != null)
        {
            var snapshot = pendingColonyRestore;
            pendingColonyRestore = null;
            snapshot.Restore(this, player.GetComponent<GameModeController>());
            if (snapshot.initialPawnsPending && PawnSpawner.Instance != null)
                PawnSpawner.Instance.ScheduleInitialPawns();
        }
        else if (PawnSpawner.Instance != null) PawnSpawner.Instance.ScheduleInitialPawns();
    }

    private Vector3 SavedSpawnPosition =>
        pendingColonyRestore != null && pendingColonyRestore.hasPlayer
            ? pendingColonyRestore.player.position
            : Vector3.zero;

    private Vector3Int GetSpawnChunkCoord(Vector3 position) =>
        GetChunkCoord(Mathf.FloorToInt(position.x),
            Mathf.Clamp(Mathf.FloorToInt(position.y), 0, Chunk.WORLD_HEIGHT - 1), Mathf.FloorToInt(position.z));

    private bool IsSpawnPositionReady(Vector3 position) => IsSpawnChunkReady(GetSpawnChunkCoord(position));

    private bool IsSpawnChunkReady(Vector3Int coord) =>
        activeChunks.TryGetValue(coord, out Chunk chunk) && chunk != null &&
        chunk.MeshRevision > 0 && !chunksMeshQueued.Contains(coord);

    private bool IsInitialTerrainReady()
    {
        if (pendingColonyRestore != null && pendingColonyRestore.hasPlayer)
        {
            if (!IsSpawnPositionReady(SavedSpawnPosition)) return false;
            foreach (var pawn in pendingColonyRestore.pawns)
                if (pawn.preySex == PreySex.None && !IsSpawnPositionReady(pawn.grid)) return false;
        }
        else if (spawnChunksDirty || spawnChunks.Count == 0) return false;

        foreach (Vector3Int coord in spawnChunks)
            if (!IsSpawnChunkReady(coord)) return false;
        return true;
    }

    private void RefreshSpawnChunks()
    {
        meshingListNeedsSort = true;
        spawnChunksDirty = false;
        spawnChunks.Clear();
        if (!spawnPending) return;
        if (pendingColonyRestore != null)
            foreach (var pawn in pendingColonyRestore.pawns)
                if (pawn.preySex == PreySex.None)
                    spawnChunks.Add(GetSpawnChunkCoord(pawn.grid));

        Vector3 position = SavedSpawnPosition;
        if (pendingColonyRestore != null && pendingColonyRestore.hasPlayer)
            spawnChunks.Add(GetSpawnChunkCoord(position));
        else
        {
            float radius = spawningController != null ? spawningController.radius : 0f;
            for (int x = Mathf.FloorToInt(position.x - radius); x <= Mathf.FloorToInt(position.x + radius); x++)
            for (int z = Mathf.FloorToInt(position.z - radius); z <= Mathf.FloorToInt(position.z + radius); z++)
            {
                int y = Mathf.Clamp(GetTerrainHeight(x, z), 0, Chunk.WORLD_HEIGHT - 1);
                spawnChunks.Add(GetChunkCoord(x, y, z));
            }
        }

        // Load a small visible/light-sampling neighbourhood before releasing the player or saved colony.
        spawnLightingAnchors.Clear();
        spawnLightingAnchors.AddRange(spawnChunks);
        int lightingRadius = Mathf.Min(Mathf.Max(0, viewDistance), Mathf.CeilToInt((float)SkyPropagationRange / ChunkSize));
        foreach (Vector3Int anchor in spawnLightingAnchors)
        for (int x = -lightingRadius; x <= lightingRadius; x++)
        for (int z = -lightingRadius; z <= lightingRadius; z++)
        for (int y = -1; y <= 1; y++)
        {
            Vector3Int coord = anchor + new Vector3Int(x, y, z);
            if (coord.y >= 0 && coord.y < Chunk.WORLD_HEIGHT / ChunkSize) spawnChunks.Add(coord);
        }
        foreach (Vector3Int coord in spawnChunks) QueueChunkData(coord);
        creationListNeedsSort = true;
    }

    private void CompletePlayerSpawn()
    {
        meshingListNeedsSort = true;
        spawnPending = false;
        spawnChunks.Clear();
        creationListNeedsSort = creationList.Count > 0;
    }

    void MoveSpawningPlayer(Vector3 position)
    {
        if (spawningMovement != null) spawningMovement.Teleport(position);
        else
        {
            player.position = position;
            Physics.SyncTransforms();
        }
    }

    // --- INFINITE VORONOI BIOMES ---
    private const int BiomeCacheLimit = 4096;
    private readonly Dictionary<Vector2Int, VoxelBiomeSO> biomeCache = new Dictionary<Vector2Int, VoxelBiomeSO>();
    private int cachedBiomeSeed, cachedBiomeCellSize;
    private float cachedBiomeOffset, cachedTemperatureScale;

    VoxelBiomeSO GetBiomeVoronoi(int chunkX, int chunkZ)
    {
        // Editor previews may change biome assets or temporarily use a different seed.
        if (!Application.isPlaying) return CalculateBiomeVoronoi(chunkX, chunkZ);
        if (cachedBiomeSeed != seedOffset || cachedBiomeCellSize != biomeCellSize ||
            cachedBiomeOffset != biomeOffset || cachedTemperatureScale != temperatureScale)
        {
            biomeCache.Clear();
            cachedBiomeSeed = seedOffset;
            cachedBiomeCellSize = biomeCellSize;
            cachedBiomeOffset = biomeOffset;
            cachedTemperatureScale = temperatureScale;
        }

        var key = new Vector2Int(chunkX, chunkZ);
        if (biomeCache.TryGetValue(key, out VoxelBiomeSO biome)) return biome;
        biome = CalculateBiomeVoronoi(chunkX, chunkZ);
        if (biomeCache.Count >= BiomeCacheLimit) biomeCache.Clear();
        biomeCache.Add(key, biome);
        return biome;
    }

    VoxelBiomeSO CalculateBiomeVoronoi(int chunkX, int chunkZ)
    {
        int cellScale = Mathf.Max(1, biomeCellSize);
        int cellX = Mathf.FloorToInt((float)chunkX / cellScale);
        int cellZ = Mathf.FloorToInt((float)chunkZ / cellScale);

        float minDist = float.MaxValue;
        Vector2Int bestSeed = Vector2Int.zero;
        var randomState = UnityEngine.Random.state;

        for (int i = -1; i <= 1; i++)
        {
            for (int j = -1; j <= 1; j++)
            {
                int cx = cellX + i;
                int cz = cellZ + j;

                UnityEngine.Random.InitState((cx * 8901) + (cz * 2345) + seedOffset);
                int localX = UnityEngine.Random.Range(0, cellScale);
                int localZ = UnityEngine.Random.Range(0, cellScale);

                Vector2Int seedPos = new Vector2Int(cx * cellScale + localX, cz * cellScale + localZ);
                float dist = Vector2Int.Distance(new Vector2Int(chunkX, chunkZ), seedPos);

                if (dist < minDist)
                {
                    minDist = dist;
                    bestSeed = seedPos;
                }
            }
        }

        UnityEngine.Random.state = randomState;

        float noise = Mathf.PerlinNoise((bestSeed.x + biomeOffset) * temperatureScale,
            (bestSeed.y + biomeOffset) * temperatureScale);
        return PickBiomeForTemperature(noise);
    }

    VoxelBiomeSO PickBiomeForTemperature(float temp)
    {
        VoxelBiomeSO bestBiome = biomes[0];
        float minDiff = 100f;
        foreach (var b in biomes)
        {
            if (temp >= b.optimalTemperature - b.temperatureTolerance &&
                temp <= b.optimalTemperature + b.temperatureTolerance)
                return b;

            float diff = Mathf.Abs(temp - b.optimalTemperature);
            if (diff < minDiff)
            {
                minDiff = diff;
                bestBiome = b;
            }
        }

        return bestBiome;
    }

    // --- TERRAIN GENERATION ---
    private const int PoolCellSize = 48;
    private const int PoolReach = 6;

    private struct WaterPool
    {
        public int x, z, level;
        public float radiusX, radiusZ, phase;

        private float Distance(int worldX, int worldZ)
        {
            float dx = (worldX - x) / radiusX, dz = (worldZ - z) / radiusZ;
            float angle = Mathf.Atan2(dz, dx);
            float edge = 1f + 0.2f * Mathf.Sin(3f * angle + phase) +
                         0.1f * Mathf.Cos(2f * angle - phase);
            return Mathf.Sqrt(dx * dx + dz * dz) / edge;
        }

        public bool Contains(int worldX, int worldZ) => Distance(worldX, worldZ) <= 1f;

        public int Depth(int worldX, int worldZ)
        {
            float distance = Distance(worldX, worldZ);
            return 1 + (distance < 0.7f ? 1 : 0) + (distance < 0.35f ? 1 : 0);
        }

        public bool Touches(int worldX, int worldZ) =>
            Contains(worldX, worldZ) || Contains(worldX - 1, worldZ) || Contains(worldX + 1, worldZ) ||
            Contains(worldX, worldZ - 1) || Contains(worldX, worldZ + 1);
    }

    private bool HasPoolWater()
    {
        if (!generateWaterPools) return false;
        if (poolWater == null) poolWater = Resources.Load<BlockData>("Blocks/Water");
        if (poolWater != null && poolWater.isLiquid && !poolWater.isWaterSource &&
            BlockManager.Instance != null && BlockManager.Instance.GetBlockId(poolWater) != 0) return true;
        if (!poolWaterErrorReported)
        {
            Debug.LogError("Water pool generation requires a registered, non-source liquid at Resources/Blocks/Water.", this);
            poolWaterErrorReported = true;
        }
        return false;
    }

    private List<WaterPool> GetWaterPools(int startX, int startZ, int size, int minY, int maxY)
    {
        var pools = new List<WaterPool>();
        if (!HasPoolWater()) return pools;

        int salt = seedOffset ^ 0x34A2C91D;
        for (int cx = ToChunkAxis(startX, PoolCellSize); cx <= ToChunkAxis(startX + size - 1, PoolCellSize); cx++)
        for (int cz = ToChunkAxis(startZ, PoolCellSize); cz <= ToChunkAxis(startZ + size - 1, PoolCellSize); cz++)
        {
            if (HashCaveNoise(cx, 0, cz, salt) >= 0.75f) continue;
            int x = cx * PoolCellSize + 6 + Mathf.Min(35, (int)(HashCaveNoise(cx, 1, cz, salt) * 36));
            int z = cz * PoolCellSize + 6 + Mathf.Min(35, (int)(HashCaveNoise(cx, 2, cz, salt) * 36));
            var pool = new WaterPool
            {
                x = x, z = z,
                radiusX = 3f + HashCaveNoise(cx, 3, cz, salt),
                radiusZ = 3f + HashCaveNoise(cx, 4, cz, salt),
                phase = HashCaveNoise(cx, 5, cz, salt) * Mathf.PI * 2f
            };
            if (x + PoolReach < startX || x - PoolReach >= startX + size ||
                z + PoolReach < startZ || z - PoolReach >= startZ + size) continue;

            int centerHeight = GetTerrainHeight(x, z);
            if (centerHeight < 2 || centerHeight >= Chunk.WORLD_HEIGHT - 2 ||
                centerHeight + 3 < minY || centerHeight - 6 > maxY) continue;

            int minHeight = centerHeight, maxHeight = centerHeight;
            for (int dx = -PoolReach; dx <= PoolReach; dx++)
            for (int dz = -PoolReach; dz <= PoolReach; dz++)
            {
                if (!pool.Touches(x + dx, z + dz)) continue;
                int height = GetTerrainHeight(x + dx, z + dz);
                minHeight = Mathf.Min(minHeight, height);
                maxHeight = Mathf.Max(maxHeight, height);
            }

            if (minHeight < 3 || maxHeight - minHeight > 3) continue;
            pool.level = minHeight;
            pools.Add(pool);
        }
        return pools;
    }

    void GenerateChunkTerrainData(Vector3Int coord)
    {
        if (!activeChunks.TryGetValue(coord, out Chunk chunk)) return;

        if (generateOres && oreDefinitions == null)
        {
            var validOres = new List<OreGenerationSO>();
            foreach (OreGenerationSO ore in Resources.LoadAll<OreGenerationSO>("Ores").OrderBy(ore => ore.name))
                if (ore.block == null || BlockManager.Instance.GetBlockId(ore.block) == 0)
                    Debug.LogError($"Ore definition '{ore.name}' has no registered block.", ore);
                else validOres.Add(ore);
            oreDefinitions = validOres.ToArray();
        }

        int startX = coord.x * ChunkSize;
        int startY = coord.y * ChunkSize;
        int startZ = coord.z * ChunkSize;
        VoxelBiomeSO chunkBiome = GetBiomeAtBlock(startX, startZ);
        VoxelBiomeSO[,] biomeTiles = GetAdditionalBiomeTiles(startX, startZ, chunkBiome);
        bool[,,] tunnelMask = generateCaves && generateThinTunnels ? GenerateTunnelMask(startX, startY, startZ) : null;
        List<WaterPool> pools = GetWaterPools(startX, startZ, ChunkSize, startY, startY + ChunkSize - 1);

        for (int x = 0; x < ChunkSize; x++)
        {
            for (int z = 0; z < ChunkSize; z++)
            {
                int worldX = startX + x;
                int worldZ = startZ + z;
                VoxelBiomeSO biome = biomeTiles == null
                    ? chunkBiome
                    : biomeTiles[x / Chunk.CHUNK_SIZE, z / Chunk.CHUNK_SIZE];

                int finalHeight = GetTerrainHeight(worldX, worldZ);
                bool inPool = false, inRim = false;
                int poolLevel = 0, poolFloor = 0;
                foreach (WaterPool pool in pools)
                {
                    int dx = worldX - pool.x, dz = worldZ - pool.z;
                    if (Mathf.Abs(dx) > PoolReach || Mathf.Abs(dz) > PoolReach ||
                        !pool.Touches(worldX, worldZ)) continue;
                    inPool = pool.Contains(worldX, worldZ);
                    inRim = !inPool;
                    poolLevel = pool.level;
                    if (inPool) poolFloor = pool.level - pool.Depth(worldX, worldZ);
                    break;
                }

                for (int localY = 0; localY < ChunkSize; localY++)
                {
                    int worldY = startY + localY;
                    if (inPool && worldY > poolFloor)
                    {
                        if (worldY <= poolLevel) chunk.SetBlock(x, localY, z, poolWater);
                        continue;
                    }
                    if (worldY > finalHeight || worldY >= Chunk.WORLD_HEIGHT) continue;
                    bool poolSeal = (inPool || inRim) && worldY >= poolLevel - 3 && worldY <= poolLevel;
                    if (!poolSeal && generateCaves &&
                        ((tunnelMask != null && tunnelMask[x, localY, z] &&
                          IsWithinCaveRange(worldY, finalHeight, true)) ||
                         ShouldCarveCave(worldX, worldY, worldZ, finalHeight)))
                        continue;

                    BlockData block = null;
                    if (poolSeal) block = biome.subSurfaceBlock != null
                        ? biome.subSurfaceBlock : bedrockBlock;
                    else if (worldY == finalHeight) block = biome.surfaceBlock;
                    else if (worldY > finalHeight - 4) block = biome.subSurfaceBlock;
                    else
                    {
                        block = bedrockBlock;
                        if (block != null && generateOres)
                            foreach (OreGenerationSO ore in oreDefinitions)
                            {
                                if (worldY < ore.minY || worldY > ore.maxY ||
                                    finalHeight - worldY < ore.minSurfaceDepth) continue;
                                if (SampleCaveNoise(worldX, worldY, worldZ, Mathf.Max(0.001f, ore.noiseScale),
                                        seedOffset ^ ore.seedSalt) < ore.threshold) continue;
                                block = ore.block;
                                break;
                            }
                    }
                    if (block != null) chunk.SetBlock(x, localY, z, block);
                }
            }
        }
    }

    public int GetTerrainHeight(int worldX, int worldZ)
    {
        float wX = (Mathf.PerlinNoise((worldX + warpNoiseOffset) * warpScale, (worldZ + warpNoiseOffset) * warpScale) *
            2f - 1f) * warpStrength;
        float wZ = (Mathf.PerlinNoise((worldZ + warpNoiseOffset) * warpScale, (worldX + warpNoiseOffset) * warpScale) *
            2f - 1f) * warpStrength;
        float sX = worldX + wX;
        float sZ = worldZ + wZ;
        float biomeHeight = GetSmoothInfiniteBiomeHeight(sX, sZ);
        float globalNoise = Mathf.PerlinNoise(sX * globalScale, sZ * globalScale) * globalAmplitude;
        return Mathf.RoundToInt(biomeHeight + globalNoise + globalHeightOffset);
    }

    private static readonly Vector3Int[] titleColumnNeighbors =
        { Vector3Int.left, Vector3Int.right, Vector3Int.forward, Vector3Int.back };

    internal List<Vector3Int> CreateTitleTerrainColumn(Vector2Int column)
    {
        int x0 = column.x * ChunkSize;
        int z0 = column.y * ChunkSize;
        int minHeight = Chunk.WORLD_HEIGHT - 1;
        int maxHeight = 0;
        for (int x = 0; x < ChunkSize; x++)
        for (int z = 0; z < ChunkSize; z++)
        {
            int height = Mathf.Clamp(GetTerrainHeight(x0 + x, z0 + z), 0, Chunk.WORLD_HEIGHT - 1);
            minHeight = Mathf.Min(minHeight, height);
            maxHeight = Mathf.Max(maxHeight, height);
        }

        int bottom = Mathf.Max(0, minHeight / ChunkSize - 1);
        int top = Mathf.Min((Chunk.WORLD_HEIGHT - 1) / ChunkSize, (maxHeight + ChunkSize) / ChunkSize);
        var created = new List<Vector3Int>();
        for (int y = bottom; y <= top; y++)
        {
            var coord = new Vector3Int(column.x, y, column.y);
            CreateChunkObject(coord);
            GenerateChunkTerrainData(coord);
            GenerateStructuresForChunk(coord);
            created.Add(coord);
        }
        foreach (var coord in created)
        {
            activeChunks[coord].RegenerateMesh();
            foreach (var offset in titleColumnNeighbors)
                if (activeChunks.TryGetValue(coord + offset, out Chunk neighbor) && neighbor != null)
                    neighbor.RegenerateMesh();
        }
        tileLightingMeshes.Clear();
        return created;
    }

    internal void RemoveTitleTerrainColumn(List<Vector3Int> coords)
    {
        foreach (Vector3Int coord in coords)
            if (activeChunks.TryGetValue(coord, out Chunk chunk))
            {
                activeChunks.Remove(coord);
                tileLightingMeshes.Remove(chunk);
                if (chunk != null) Destroy(chunk.gameObject);
            }
        foreach (Vector3Int coord in coords)
            foreach (Vector3Int offset in titleColumnNeighbors)
                if (activeChunks.TryGetValue(coord + offset, out Chunk neighbor) && neighbor != null)
                    neighbor.RegenerateMesh();
        tileLightingMeshes.Clear();
    }

    bool ShouldCarveCave(int worldX, int y, int worldZ, int surfaceHeight)
    {
        if (!generateCaverns || !IsWithinCaveRange(y, surfaceHeight, false)) return false;

        float caveShape = SampleCaveNoise(worldX, y, worldZ, caveNoiseScale, seedOffset);
        float caveDetail = SampleCaveNoise(worldX, y, worldZ, caveDetailScale, seedOffset ^ 0x5F3759DF);
        return caveShape * 0.75f + caveDetail * 0.25f >= caveThreshold;
    }

    void GetCaveRange(int surfaceHeight, bool tunnel, out int minY, out int maxY)
    {
        CaveGenerationRange range = tunnel
            ? (overrideTunnelRange ? tunnelRange : null)
            : (overrideCavernRange ? cavernRange : null);
        int bottomMin = range != null ? range.minBottomDistance : caveMinY;
        int bottomMax = range != null ? range.maxBottomDistance : caveMaxY;
        int surfaceMin = range != null ? range.minSurfaceDepth : caveSurfaceDepth;
        int surfaceMax = range != null ? range.maxSurfaceDepth : caveMaxSurfaceDepth;
        minY = Mathf.Max(0, bottomMin);
        if (surfaceMax >= 0) minY = Mathf.Max(minY, surfaceHeight - surfaceMax);
        maxY = Mathf.Min(Chunk.WORLD_HEIGHT - 1, surfaceHeight - Mathf.Max(0, surfaceMin));
        if (bottomMax >= 0) maxY = Mathf.Min(maxY, bottomMax);
    }

    bool IsWithinCaveRange(int y, int surfaceHeight, bool tunnel)
    {
        GetCaveRange(surfaceHeight, tunnel, out int minY, out int maxY);
        return y >= minY && y <= maxY;
    }

    void OnValidate()
    {
        biomeCache.Clear();
        ClearTunnelCache();
        ValidateCaveRanges();
    }

    void ClearTunnelCache()
    {
#if UNITY_EDITOR
        caveDebugStale = true;
#endif
        tunnelNetworks.Clear();
        tunnelNetworkOrder.Clear();
        tunnelTerrainHeights.Clear();
    }

#if UNITY_EDITOR
    [CustomEditor(typeof(VoxelWorld))]
    public class VoxelWorldDebugInspector : Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            using (new EditorGUI.DisabledScope(Application.isPlaying))
                EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(chunkDimensions)),
                    new GUIContent("Chunk Size"));
            serializedObject.ApplyModifiedProperties();
            DrawDefaultInspector();
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Preview is explicit, not rebuilt on every slider change. It shows the selected network plus noise caverns, not adjacent networks or saved block edits. Edit-mode terrain may differ from a randomized play-mode world.",
                MessageType.Info);
            var world = (VoxelWorld)target;
            if (GUILayout.Button("3D Cave Layer Size Comparison"))
                CaveLayerSizeWindow.Open(world);
            if (GUILayout.Button("Preview Cave Network + Horizontal Slice"))
                world.PreviewCaveGeneration();
            if (GUILayout.Button("Frame Cave Preview in Scene View"))
                world.FrameCavePreview();
        }
    }

    public class CaveLayerSizeWindow : EditorWindow
    {
        enum Layer
        {
            CentralChambers,
            TunnelBranches,
            ConnectedNetworks,
            NoiseCaverns
        }

        class Example
        {
            public List<TunnelSegment> segments;
            public HashSet<Vector3Int> voxels;
            public float size;
            public string label;
            public bool clipped;
        }

        private VoxelWorld world;
        private Layer layer;
        private PreviewRenderUtility preview;
        private Material material;
        private Mesh smallest, largest;
        private string smallLabel, largeLabel, status = "Choose a layer and build the comparison.";
        private Vector2 orbit = new Vector2(30f, -35f);
        private float zoom = 1f;
        private float commonRadius = 1f;

        public static void Open(VoxelWorld targetWorld)
        {
            var window = GetWindow<CaveLayerSizeWindow>("Cave Layers 3D");
            window.world = targetWorld;
            window.minSize = new Vector2(700f, 450f);
            window.Show();
        }

        void OnGUI()
        {
            EditorGUI.BeginChangeCheck();
            world = (VoxelWorld)EditorGUILayout.ObjectField("World Generator", world, typeof(VoxelWorld), true);
            layer = (Layer)EditorGUILayout.EnumPopup("Cave Layer", layer);
            if (EditorGUI.EndChangeCheck())
            {
                ReleaseMeshes();
                status = "Selection changed. Build the comparison to preview this layer.";
            }

            EditorGUILayout.HelpBox(
                "Uses current generator settings, seed and Debug Cell. Samples a 3x3 group of cells. Both views share scale and orbit: drag to rotate, scroll to zoom. Refresh after changing settings.\nNoise caverns are connected voxel regions in 48-block sample cubes; boundary-touching regions are marked clipped. These are sampled extremes, not guaranteed global bounds. Fixed-size settings may give identical examples.",
                MessageType.Info);
            using (new EditorGUI.DisabledScope(world == null))
                if (GUILayout.Button("Build Smallest / Largest 3D Examples"))
                    Build();
            EditorGUILayout.LabelField(status, EditorStyles.wordWrappedLabel, GUILayout.Height(48f));
            Rect area = GUILayoutUtility.GetRect(100f, 10000f, 100f, 10000f);
            if (Event.current.type == EventType.MouseDrag && area.Contains(Event.current.mousePosition))
            {
                orbit += Event.current.delta * 0.5f;
                Event.current.Use();
                Repaint();
            }

            if (Event.current.type == EventType.ScrollWheel && area.Contains(Event.current.mousePosition))
            {
                zoom = Mathf.Clamp(zoom * Mathf.Exp(Event.current.delta.y * 0.08f), 0.2f, 5f);
                Event.current.Use();
                Repaint();
            }

            float width = area.width * 0.5f;
            DrawExample(new Rect(area.x, area.y, width - 3f, area.height), smallest, "Smallest sampled", smallLabel);
            DrawExample(new Rect(area.x + width + 3f, area.y, width - 3f, area.height), largest, "Largest sampled",
                largeLabel);
        }

        void Build()
        {
            if (world.biomes == null || world.biomes.Length == 0 || world.biomes.Any(b => b == null))
            {
                status = "Assign valid biomes on the world generator first.";
                Debug.LogWarning(status, world);
                return;
            }

            ReleaseMeshes();
            if (!world.generateCaves ||
                (layer == Layer.NoiseCaverns ? !world.generateCaverns : !world.generateThinTunnels))
            {
                status = "This layer is disabled in the world generator. Enable it before previewing.";
                return;
            }

            int previousSeed = world.seedOffset;
            Example min = null, max = null;
            int count = 0, exampleCount = 0;
            maxNoise = 0f;
            validVoxels = 0;
            try
            {
                if (!Application.isPlaying) world.seedOffset = world.caveDebugSeed;
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int cx = world.caveDebugCell.x + dx, cz = world.caveDebugCell.y + dz;
                        if (EditorUtility.DisplayCancelableProgressBar("Cave layer 3D samples", $"Cell ({cx}, {cz})",
                                count / 9f))
                        {
                            status = "Comparison cancelled. No world terrain was changed.";
                            return;
                        }

                        List<Example> examples =
                            layer == Layer.NoiseCaverns ? SampleNoise(cx, cz) : SampleNetwork(cx, cz);
                        foreach (Example example in examples)
                        {
                            exampleCount++;
                            if (min == null || example.size < min.size) min = example;
                            if (max == null || example.size > max.size) max = example;
                        }

                        count++;
                    }
                }

                if (min == null)
                {
                    status = layer != Layer.NoiseCaverns
                        ? "No examples fit these settings in the sampled cells. Check range limits or choose another Debug Cell."
                        : validVoxels == 0
                            ? "Cavern depth range is empty in the sampled cells. Check the cavern range limits."
                            : $"No cavern noise reached Cave Threshold {world.caveThreshold:F2} in {validVoxels:N0} valid voxels " +
                              $"(highest {maxNoise:F3}). Cave Noise Scale {world.caveNoiseScale:0.###} makes features ~{1f / world.caveNoiseScale:F0} blocks apart" +
                              (1f / world.caveNoiseScale > 3 * Mathf.Max(16, world.tunnelCellSize)
                                  ? " (larger than the sampled area) - raise Cave Noise Scale (default 0.035) or lower Cave Threshold."
                                  : ". Lower Cave Threshold or choose another Debug Cell/Seed.");
                    Debug.LogWarning(status, world);
                    return;
                }

                smallest = BuildMesh(min);
                largest = BuildMesh(max);
                smallLabel = Describe(min, smallest);
                largeLabel = Describe(max, largest);
                commonRadius = Mathf.Max(1f,
                    Mathf.Max(smallest.bounds.extents.magnitude, largest.bounds.extents.magnitude));
                zoom = 1f;
                status =
                    $"Snapshot of {layer} | Seed {world.seedOffset} | {exampleCount} examples in 9 sampled cells | " +
                    (layer == Layer.NoiseCaverns
                        ? "Ranked by carved voxel count. Clipped samples may extend farther."
                        :
                        layer == Layer.TunnelBranches
                            ?
                            "Ranked by actual generated path length; radius is fixed by Tunnel Radius."
                            :
                            layer == Layer.CentralChambers
                                ? "Ranked by fitted chamber radius."
                                : "Ranked by total generated tunnel path length.");
            }
            finally
            {
                world.seedOffset = previousSeed;
                world.tunnelTerrainHeights.Clear();
                EditorUtility.ClearProgressBar();
            }

            Repaint();
        }

        List<Example> SampleNetwork(int cx, int cz)
        {
            var result = new List<Example>();
            List<TunnelSegment> network = world.BuildTunnelNetwork(cx, cz);
            if (network.Count == 0) return result;
            string cell = $"Cell ({cx}, {cz})";
            if (layer == Layer.CentralChambers)
            {
                result.Add(new Example
                {
                    segments = new List<TunnelSegment> { network[0] }, size = network[0].radius,
                    label = $"{cell} | Radius {network[0].radius:F1} blocks"
                });
            }
            else if (layer == Layer.ConnectedNetworks)
            {
                result.Add(new Example
                    { segments = network, size = network.Sum(s => Vector3.Distance(s.a, s.b)), label = cell });
            }
            else
            {
                Example branch = null;
                int branchIndex = 0;
                for (int i = 1; i < network.Count; i++)
                {
                    TunnelSegment segment = network[i];
                    if (branch == null || segment.a == network[0].a)
                    {
                        branch = new Example
                        {
                            segments = new List<TunnelSegment>(),
                            label = $"{cell}, branch {++branchIndex} | Radius {segment.radius:F1} blocks"
                        };
                        result.Add(branch);
                    }

                    branch.segments.Add(segment);
                    branch.size += Vector3.Distance(segment.a, segment.b);
                }
            }

            return result;
        }

        float maxNoise;
        long validVoxels;

        List<Example> SampleNoise(int cx, int cz)
        {
            // Scan the whole cell footprint through every valid cavern depth so sparse noise is not missed.
            int size = Mathf.Max(16, world.tunnelCellSize);
            int startX = cx * size;
            int startZ = cz * size;
            var result = new List<Example>();
            var remaining = new HashSet<Vector3Int>();
            for (int x = 0; x < size; x++)
            for (int z = 0; z < size; z++)
            {
                int worldX = startX + x, worldZ = startZ + z;
                int surface = world.GetTerrainHeight(worldX, worldZ);
                world.GetCaveRange(surface, false, out int floor, out int ceiling);
                for (int y = Mathf.Max(0, floor); y <= ceiling && y < Chunk.WORLD_HEIGHT; y++)
                {
                    validVoxels++;
                    float noise = SampleCaveNoise(worldX, y, worldZ, world.caveNoiseScale, world.seedOffset) * 0.75f +
                                  SampleCaveNoise(worldX, y, worldZ, world.caveDetailScale,
                                      world.seedOffset ^ 0x5F3759DF) * 0.25f;
                    if (noise > maxNoise) maxNoise = noise;
                    if (noise >= world.caveThreshold) remaining.Add(new Vector3Int(worldX, y, worldZ));
                }
            }

            var queue = new Queue<Vector3Int>();
            while (remaining.Count > 0)
            {
                Vector3Int first = remaining.First();
                var example = new Example
                    { voxels = new HashSet<Vector3Int>(), label = $"Cell ({cx}, {cz}) | Noise region" };
                remaining.Remove(first);
                queue.Enqueue(first);
                while (queue.Count > 0)
                {
                    Vector3Int p = queue.Dequeue();
                    example.voxels.Add(p);
                    if (p.x == startX || p.x == startX + size - 1 || p.z == startZ || p.z == startZ + size - 1)
                        example.clipped = true;
                    foreach (Vector3Int direction in FaceDirections)
                        if (remaining.Remove(p + direction))
                            queue.Enqueue(p + direction);
                }

                example.size = example.voxels.Count;
                result.Add(example);
            }

            return result;
        }

        static readonly Vector3Int[] FaceDirections =
        {
            Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down, Vector3Int.forward, Vector3Int.back
        };

        static Mesh BuildMesh(Example example)
        {
            float step = 1f;
            HashSet<Vector3Int> voxels = example.voxels;
            Vector3 origin = Vector3.zero;
            if (voxels == null)
            {
                Bounds bounds = new Bounds(example.segments[0].a, Vector3.zero);
                foreach (TunnelSegment segment in example.segments)
                {
                    bounds.Encapsulate(new Bounds(segment.a, Vector3.one * segment.radius * 2f));
                    bounds.Encapsulate(new Bounds(segment.b, Vector3.one * segment.radius * 2f));
                }

                // Bound preview resolution without changing the generation itself.
                step = Mathf.Max(0.5f, Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z)) / 96f);
                origin = bounds.min;
                voxels = new HashSet<Vector3Int>();
                foreach (TunnelSegment segment in example.segments)
                {
                    Vector3 min = (Vector3.Min(segment.a, segment.b) - Vector3.one * segment.radius - origin) / step;
                    Vector3 max = (Vector3.Max(segment.a, segment.b) + Vector3.one * segment.radius - origin) / step;
                    Vector3 direction = segment.b - segment.a;
                    for (int x = Mathf.FloorToInt(min.x); x <= Mathf.CeilToInt(max.x); x++)
                    for (int y = Mathf.FloorToInt(min.y); y <= Mathf.CeilToInt(max.y); y++)
                    for (int z = Mathf.FloorToInt(min.z); z <= Mathf.CeilToInt(max.z); z++)
                    {
                        Vector3 offset = origin + (new Vector3(x, y, z) + Vector3.one * 0.5f) * step - segment.a;
                        float t = direction.sqrMagnitude > 0f
                            ? Mathf.Clamp01(Vector3.Dot(offset, direction) / direction.sqrMagnitude)
                            : 0f;
                        if ((offset - direction * t).sqrMagnitude <= segment.radius * segment.radius)
                            voxels.Add(new Vector3Int(x, y, z));
                    }
                }
            }

            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            foreach (Vector3Int p in voxels)
            foreach (Vector3Int normal in FaceDirections)
            {
                if (voxels.Contains(p + normal)) continue;
                Vector3 n = normal;
                Vector3 u = Mathf.Abs(n.y) > 0f ? Vector3.right : Vector3.up;
                Vector3 v = Vector3.Cross(n, u);
                Vector3 center = origin + ((Vector3)p + Vector3.one * 0.5f + n * 0.5f) * step;
                int index = vertices.Count;
                vertices.Add(center + (-u - v) * (step * 0.5f));
                vertices.Add(center + (u - v) * (step * 0.5f));
                vertices.Add(center + (u + v) * (step * 0.5f));
                vertices.Add(center + (-u + v) * (step * 0.5f));
                triangles.Add(index);
                triangles.Add(index + 1);
                triangles.Add(index + 2);
                triangles.Add(index);
                triangles.Add(index + 2);
                triangles.Add(index + 3);
            }

            var mesh = new Mesh { indexFormat = IndexFormat.UInt32, hideFlags = HideFlags.HideAndDontSave };
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        string Describe(Example example, Mesh mesh)
        {
            Vector3 size = mesh.bounds.size;
            string measure = layer == Layer.NoiseCaverns ? $"{example.size:F0} carved blocks" :
                layer == Layer.CentralChambers ? $"Radius {example.size:F1} blocks" :
                $"Path length {example.size:F1} blocks";
            return $"{example.label}\nSize: {size.x:F1} x {size.y:F1} x {size.z:F1} blocks (X/Y/Z)\n" +
                   measure + (example.clipped ? " | CLIPPED at sample boundary" : "");
        }

        void DrawExample(Rect rect, Mesh mesh, string title, string details)
        {
            GUI.Box(rect, GUIContent.none);
            if (mesh == null)
            {
                GUI.Label(rect, title + "\nNo generated example.");
                return;
            }

            Rect image = new Rect(rect.x, rect.y + 75f, rect.width, Mathf.Max(1f, rect.height - 75f));
            if (Event.current.type == EventType.Repaint)
            {
                if (preview == null)
                {
                    preview = new PreviewRenderUtility();
                    preview.camera.fieldOfView = 30f;
                    preview.lights[0].intensity = 1.2f;
                    preview.lights[0].transform.rotation = Quaternion.Euler(40f, 40f, 0f);
                    preview.lights[1].intensity = 0.8f;
                    preview.ambientColor = Color.gray;
                    Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                    if (shader == null)
                    {
                        Debug.LogError("No compatible shader is available for cave previews.");
                        preview.Cleanup();
                        preview = null;
                        return;
                    }

                    material = new Material(shader)
                        { hideFlags = HideFlags.HideAndDontSave, color = new Color(0.2f, 0.8f, 0.85f) };
                }

                preview.BeginPreview(image, GUIStyle.none);
                Quaternion rotation = Quaternion.Euler(orbit.y, orbit.x, 0f);
                float aspect = image.width / image.height;
                float distance = commonRadius / Mathf.Sin(15f * Mathf.Deg2Rad) * zoom / Mathf.Min(1f, aspect);
                preview.camera.transform.position = rotation * new Vector3(0f, 0f, -distance);
                preview.camera.transform.rotation = rotation;
                preview.camera.nearClipPlane = Mathf.Max(0.01f, distance - commonRadius * 2f);
                preview.camera.farClipPlane = distance + commonRadius * 3f;
                preview.DrawMesh(mesh, Matrix4x4.Translate(-mesh.bounds.center), material, 0);
                preview.Render(true);
                GUI.DrawTexture(image, preview.EndPreview(), ScaleMode.StretchToFill, false);
            }

            GUI.Label(new Rect(rect.x + 5f, rect.y + 4f, rect.width - 10f, 70f), title + "\n" + details,
                EditorStyles.wordWrappedLabel);
        }

        void ReleaseMeshes()
        {
            if (smallest != null) DestroyImmediate(smallest);
            if (largest != null) DestroyImmediate(largest);
            smallest = largest = null;
        }

        void OnDisable()
        {
            ReleaseMeshes();
            if (material != null) DestroyImmediate(material);
            preview?.Cleanup();
            preview = null;
        }
    }

    public class CaveGenerationDebugWindow : EditorWindow
    {
        private Texture2D slice;
        private string description;

        public static void ShowPreview(Texture2D texture, string details)
        {
            var window = GetWindow<CaveGenerationDebugWindow>("Cave Slice");
            if (window.slice != null) DestroyImmediate(window.slice);
            window.slice = texture;
            window.description = details;
            window.minSize = new Vector2(360f, 420f);
            window.Repaint();
        }

        void OnGUI()
        {
            EditorGUILayout.HelpBox(
                "Snapshot: refresh from VoxelWorld after changing generation settings.\nYellow: central chamber | Cyan: tunnels | Purple: noise caverns\nDark: solid terrain | Blue-gray: above surface\nTop = +Z, right = +X. Selected network only; neighboring networks and saved edits are excluded.",
                MessageType.Info);
            if (slice == null)
            {
                EditorGUILayout.LabelField("Select VoxelWorld and click Preview Cave Network + Horizontal Slice.");
                return;
            }

            EditorGUILayout.LabelField(description, EditorStyles.wordWrappedLabel, GUILayout.Height(64f));
            float side = Mathf.Max(1f, Mathf.Min(position.width - 16f, position.height - 185f));
            Rect rect = GUILayoutUtility.GetRect(side, side, GUILayout.ExpandWidth(false));
            GUI.DrawTexture(rect, slice, ScaleMode.ScaleToFit, false);
        }

        void OnDisable()
        {
            if (slice != null) DestroyImmediate(slice);
            slice = null;
        }
    }
#endif

    int GetTunnelTerrainHeight(int x, int z)
    {
        var key = new Vector2Int(x, z);
        if (!tunnelTerrainHeights.TryGetValue(key, out int height))
        {
            height = GetTerrainHeight(x, z);
            tunnelTerrainHeights.Add(key, height);
        }

        return height;
    }

    void ValidateCaveRanges()
    {
        ValidateCaveRange("Shared cave range", caveMinY, caveMaxY, caveSurfaceDepth, caveMaxSurfaceDepth);
        if (overrideCavernRange && cavernRange != null)
            ValidateCaveRange("Cavern range", cavernRange.minBottomDistance, cavernRange.maxBottomDistance,
                cavernRange.minSurfaceDepth, cavernRange.maxSurfaceDepth);
        if (overrideTunnelRange && tunnelRange != null)
            ValidateCaveRange("Tunnel range", tunnelRange.minBottomDistance, tunnelRange.maxBottomDistance,
                tunnelRange.minSurfaceDepth, tunnelRange.maxSurfaceDepth);
        if ((overrideCavernRange && cavernRange == null) || (overrideTunnelRange && tunnelRange == null))
            Debug.LogWarning("A cave range override is missing its range settings. Shared limits will be used.", this);
    }

    void ValidateCaveRange(string label, int bottomMin, int bottomMax, int surfaceMin, int surfaceMax)
    {
        if (bottomMin < 0 || surfaceMin < 0 || bottomMax < -1 || surfaceMax < -1 ||
            (bottomMax >= 0 && bottomMax < bottomMin) || (surfaceMax >= 0 && surfaceMax < surfaceMin) ||
            bottomMin >= Chunk.WORLD_HEIGHT)
            Debug.LogWarning(
                label + " has invalid or empty limits. Caves cannot generate where the limits do not overlap.", this);
    }

    IEnumerable<Vector2Int> GetTunnelNetworkCells(int startX, int startZ)
    {
        float radius = Mathf.Max(1f, tunnelRadius);
        float length = Mathf.Max(4f, tunnelLength);
        int cellSize = Mathf.Max(16, tunnelCellSize);

        // Include origins outside this chunk whose paths could reach it, including at negative coordinates.
        float reach = length + Mathf.Max(radius, centralCavernRadius);
        int minCellX = Mathf.FloorToInt((startX - reach) / cellSize);
        int maxCellX = Mathf.FloorToInt((startX + ChunkSize + reach) / cellSize);
        int minCellZ = Mathf.FloorToInt((startZ - reach) / cellSize);
        int maxCellZ = Mathf.FloorToInt((startZ + ChunkSize + reach) / cellSize);

        for (int cx = minCellX; cx <= maxCellX; cx++)
        {
            for (int cz = minCellZ; cz <= maxCellZ; cz++)
                yield return new Vector2Int(cx, cz);
        }
    }

    List<TunnelSegment> GetTunnelNetwork(Vector2Int key)
    {
        if (!tunnelNetworks.TryGetValue(key, out List<TunnelSegment> segments))
        {
            using (TunnelNetworkMarker.Auto()) segments = BuildTunnelNetwork(key.x, key.y);
            // Bound memory while travelling through an infinite world.
            if (tunnelNetworks.Count >= 512)
                tunnelNetworks.Remove(tunnelNetworkOrder.Dequeue());
            tunnelNetworks.Add(key, segments);
            tunnelNetworkOrder.Enqueue(key);
        }

        return segments;
    }

    bool[,,] GenerateTunnelMask(int startX, int startY, int startZ)
    {
        var mask = new bool[ChunkSize, ChunkSize, ChunkSize];
        foreach (Vector2Int key in GetTunnelNetworkCells(startX, startZ))
        {
            foreach (TunnelSegment segment in GetTunnelNetwork(key))
            {
                if (Mathf.Max(segment.a.y, segment.b.y) + segment.radius < startY ||
                    Mathf.Min(segment.a.y, segment.b.y) - segment.radius > startY + ChunkSize)
                    continue;
                if (Mathf.Max(segment.a.x, segment.b.x) + segment.radius < startX ||
                    Mathf.Min(segment.a.x, segment.b.x) - segment.radius > startX + ChunkSize ||
                    Mathf.Max(segment.a.z, segment.b.z) + segment.radius < startZ ||
                    Mathf.Min(segment.a.z, segment.b.z) - segment.radius > startZ + ChunkSize)
                    continue;
                CarveTunnelSegment(mask, startX, startY, startZ, segment.a, segment.b, segment.radius);
            }
        }

        return mask;
    }

    List<TunnelSegment> BuildTunnelNetwork(int cx, int cz)
    {
        var segments = new List<TunnelSegment>();
        tunnelTerrainHeights.Clear();
        float radius = Mathf.Max(1f, tunnelRadius);
        float length = Mathf.Max(4f, tunnelLength);
        int cellSize = Mathf.Max(16, tunnelCellSize);
        float pathStep = Mathf.Clamp(tunnelStepLength, 0.5f, 8f);
        int pathSeed = seedOffset ^ 0x1B56C4E9;
        Vector3 point = new Vector3(
            (cx + HashCaveNoise(cx, 0, cz, pathSeed)) * cellSize,
            0f,
            (cz + HashCaveNoise(cx, 2, cz, pathSeed)) * cellSize);
        int entranceHeight = GetTunnelTerrainHeight(Mathf.FloorToInt(point.x), Mathf.FloorToInt(point.z));
        GetCaveRange(entranceHeight, true, out int floor, out int ceiling);
        float chamberRadius = Mathf.Min(Mathf.Max(radius, centralCavernRadius), (ceiling + 1f - floor) * 0.5f);
        if (chamberRadius < radius) return segments;
        float minY = floor + chamberRadius;
        float maxY = tunnelMaxY >= 0
            ? Mathf.Min(tunnelMaxY, ceiling + 1f - chamberRadius)
            : ceiling + 1f - chamberRadius;
        if (maxY < minY) return segments;
        point.y = Mathf.Lerp(minY, maxY, HashCaveNoise(cx, 1, cz, pathSeed));
        Vector3 center = point;
        if (!CanCarveTunnelSegment(center, center, chamberRadius)) return segments;
        segments.Add(new TunnelSegment(center, center, chamberRadius));
        bool hasEntrance = tunnelSurfaceEntrances && IsWithinCaveRange(entranceHeight, entranceHeight, true);
        float initialYaw = HashCaveNoise(cx, 3, cz, pathSeed) * Mathf.PI * 2f;
        int branchCount = Mathf.Clamp(tunnelBranchCount, 1, 12);

        for (int branch = 0; branch < branchCount; branch++)
        {
            point = center;
            float yaw = initialYaw + branch * Mathf.PI * 2f / branchCount;
            int branchSeed = pathSeed ^ (branch * 7919);
            for (float distance = 0f; distance < length; distance += pathStep)
            {
                float step = Mathf.Min(pathStep, length - distance);
                // Keep exits radial until they have cleared the central chamber.
                if (distance > chamberRadius + radius)
                    yaw += (SampleCaveNoise(cx, distance, cz, tunnelBendScale, branchSeed) * 2f - 1f) *
                        tunnelTurnAngle * Mathf.Deg2Rad * step / 4f;
                bool ascendingToEntrance = hasEntrance && branch == 0;
                float pitch = ascendingToEntrance
                    ? tunnelEntranceAngle * Mathf.Deg2Rad
                    : (SampleCaveNoise(cx, distance, cz, tunnelBendScale, branchSeed ^ 0x68E31DA4) * 2f - 1f) *
                      tunnelSlopeAngle * Mathf.Deg2Rad;
                Vector3 next = point + new Vector3(
                    Mathf.Cos(yaw) * Mathf.Cos(pitch), Mathf.Sin(pitch),
                    Mathf.Sin(yaw) * Mathf.Cos(pitch)) * step;
                int nextSurface = GetTunnelTerrainHeight(Mathf.FloorToInt(next.x), Mathf.FloorToInt(next.z));
                GetCaveRange(nextSurface, true, out floor, out ceiling);
                minY = floor + radius;
                maxY = tunnelMaxY >= 0 ? Mathf.Min(tunnelMaxY, ceiling + 1f - radius) : ceiling + 1f - radius;
                if (maxY < minY) break;
                if (!ascendingToEntrance) next.y = Mathf.Clamp(next.y, minY, maxY);
                // Reject a whole segment rather than clipping it into disconnected pockets.
                if (!CanCarveTunnelSegment(point, next, radius)) break;
                segments.Add(new TunnelSegment(point, next, radius));
                point = next;
            }
        }

        tunnelTerrainHeights.Clear();
        return segments;
    }

    bool CanCarveTunnelSegment(Vector3 a, Vector3 b, float radius)
    {
        Vector3 segment = b - a;
        float lengthSquared = segment.sqrMagnitude;
        int minY = Mathf.FloorToInt(Mathf.Min(a.y, b.y) - radius);
        int maxY = Mathf.CeilToInt(Mathf.Max(a.y, b.y) + radius);
        for (int x = Mathf.FloorToInt(Mathf.Min(a.x, b.x) - radius);
             x <= Mathf.CeilToInt(Mathf.Max(a.x, b.x) + radius);
             x++)
        {
            for (int z = Mathf.FloorToInt(Mathf.Min(a.z, b.z) - radius);
                 z <= Mathf.CeilToInt(Mathf.Max(a.z, b.z) + radius);
                 z++)
            {
                int surface = GetTunnelTerrainHeight(x, z);
                GetCaveRange(surface, true, out int floor, out int ceiling);
                // Only protected terrain can invalidate a segment; skip distance tests in permitted air.
                if (minY > surface || (minY >= floor && maxY <= ceiling)) continue;
                for (int y = minY; y <= maxY; y++)
                {
                    if (y > surface || (y >= floor && y <= ceiling)) continue;
                    Vector3 offset = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) - a;
                    float t = lengthSquared > 0f ? Mathf.Clamp01(Vector3.Dot(offset, segment) / lengthSquared) : 0f;
                    if ((offset - segment * t).sqrMagnitude > radius * radius) continue;
                    return false;
                }
            }
        }

        return true;
    }

    void CarveTunnelSegment(bool[,,] mask, int startX, int startY, int startZ, Vector3 a, Vector3 b, float radius)
    {
        int minX = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, b.x) - radius - startX));
        int maxX = Mathf.Min(ChunkSize - 1, Mathf.CeilToInt(Mathf.Max(a.x, b.x) + radius - startX));
        int minY = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, b.y) - radius - startY));
        int maxY = Mathf.Min(ChunkSize - 1, Mathf.CeilToInt(Mathf.Max(a.y, b.y) + radius - startY));
        int minZ = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.z, b.z) - radius - startZ));
        int maxZ = Mathf.Min(ChunkSize - 1, Mathf.CeilToInt(Mathf.Max(a.z, b.z) + radius - startZ));
        Vector3 segment = b - a;
        float lengthSquared = segment.sqrMagnitude;

        for (int x = minX; x <= maxX; x++)
        {
            for (int y = minY; y <= maxY; y++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    Vector3 offset = new Vector3(startX + x + 0.5f, startY + y + 0.5f, startZ + z + 0.5f) - a;
                    float t = lengthSquared > 0f ? Mathf.Clamp01(Vector3.Dot(offset, segment) / lengthSquared) : 0f;
                    if ((offset - segment * t).sqrMagnitude <= radius * radius)
                        mask[x, y, z] = true;
                }
            }
        }
    }

    static float SampleCaveNoise(float x, float y, float z, float scale, int seed)
    {
        float sampleX = x * scale;
        float sampleY = y * scale;
        float sampleZ = z * scale;
        int x0 = Mathf.FloorToInt(sampleX);
        int y0 = Mathf.FloorToInt(sampleY);
        int z0 = Mathf.FloorToInt(sampleZ);
        float tx = SmoothStep(sampleX - x0);
        float ty = SmoothStep(sampleY - y0);
        float tz = SmoothStep(sampleZ - z0);

        float c00 = Mathf.Lerp(HashCaveNoise(x0, y0, z0, seed), HashCaveNoise(x0 + 1, y0, z0, seed), tx);
        float c10 = Mathf.Lerp(HashCaveNoise(x0, y0 + 1, z0, seed), HashCaveNoise(x0 + 1, y0 + 1, z0, seed), tx);
        float c01 = Mathf.Lerp(HashCaveNoise(x0, y0, z0 + 1, seed), HashCaveNoise(x0 + 1, y0, z0 + 1, seed), tx);
        float c11 = Mathf.Lerp(HashCaveNoise(x0, y0 + 1, z0 + 1, seed), HashCaveNoise(x0 + 1, y0 + 1, z0 + 1, seed),
            tx);

        return Mathf.Lerp(Mathf.Lerp(c00, c10, ty), Mathf.Lerp(c01, c11, ty), tz);
    }

    static float SmoothStep(float value)
    {
        return value * value * (3f - 2f * value);
    }

    static float HashCaveNoise(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint hash = (uint)x * 374761393u + (uint)y * 668265263u + (uint)z * 2147483647u + (uint)seed;
            hash = (hash ^ (hash >> 13)) * 1274126177u;
            hash ^= hash >> 16;
            return (hash & 0x00FFFFFFu) / 16777215f;
        }
    }

    float GetSmoothInfiniteBiomeHeight(float x, float z)
    {
        float u = x / Chunk.CHUNK_SIZE;
        float v = z / Chunk.CHUNK_SIZE;

        int x0 = Mathf.FloorToInt(u);
        int z0 = Mathf.FloorToInt(v);

        float s = u - x0;
        float t = v - z0;

        VoxelBiomeSO b00 = GetBiomeVoronoi(x0, z0);
        VoxelBiomeSO b10 = GetBiomeVoronoi(x0 + 1, z0);
        VoxelBiomeSO b01 = GetBiomeVoronoi(x0, z0 + 1);
        VoxelBiomeSO b11 = GetBiomeVoronoi(x0 + 1, z0 + 1);
        float h00 = GetBiomeHeightAtPos(b00, x, z);
        float h10 = ReferenceEquals(b00, b10) ? h00 : GetBiomeHeightAtPos(b10, x, z);
        float h01 = ReferenceEquals(b00, b01) ? h00 : ReferenceEquals(b10, b01) ? h10 : GetBiomeHeightAtPos(b01, x, z);
        float h11 = ReferenceEquals(b00, b11) ? h00 :
            ReferenceEquals(b10, b11) ? h10 :
            ReferenceEquals(b01, b11) ? h01 : GetBiomeHeightAtPos(b11, x, z);

        return Mathf.Lerp(Mathf.Lerp(h00, h10, s), Mathf.Lerp(h01, h11, s), t);
    }

    float GetBiomeHeightAtPos(VoxelBiomeSO b, float worldX, float worldZ)
    {
        float vHeightNoise = Mathf.PerlinNoise((worldX + biomeOffset + 1000f) * b.varianceNoiseScale,
            (worldZ + biomeOffset + 1000f) * b.varianceNoiseScale) * 2f - 1f;
        float vAmpNoise = Mathf.PerlinNoise((worldX + biomeOffset + 2000f) * b.varianceNoiseScale,
            (worldZ + biomeOffset + 2000f) * b.varianceNoiseScale) * 2f - 1f;
        float vScaleNoise = Mathf.PerlinNoise((worldX + biomeOffset + 3000f) * b.varianceNoiseScale,
            (worldZ + biomeOffset + 3000f) * b.varianceNoiseScale) * 2f - 1f;

        float finalBaseHeight = b.baseHeight + (vHeightNoise * b.baseHeightVariance);
        float finalAmplitude = b.terrainAmplitude + (vAmpNoise * b.terrainAmplitudeVariance);
        float finalScale = b.terrainScale + (vScaleNoise * b.terrainScaleVariance);

        return finalBaseHeight + (Mathf.PerlinNoise(worldX * finalScale, worldZ * finalScale) * finalAmplitude);
    }

    // --- STRUCTURES ---
    public VoxelBiomeSO GetBiomeAtBlock(int x, int z) => GetBiomeVoronoi(
        ToChunkAxis(x, Chunk.CHUNK_SIZE), ToChunkAxis(z, Chunk.CHUNK_SIZE));

    VoxelBiomeSO[,] GetAdditionalBiomeTiles(int startX, int startZ, VoxelBiomeSO firstBiome)
    {
        int tileCount = ChunkSize / Chunk.CHUNK_SIZE;
        if (tileCount <= 1) return null;

        var tiles = new VoxelBiomeSO[tileCount, tileCount];
        for (int x = 0; x < tileCount; x++)
        for (int z = 0; z < tileCount; z++)
            tiles[x, z] = x == 0 && z == 0
                ? firstBiome
                : GetBiomeAtBlock(startX + x * Chunk.CHUNK_SIZE, startZ + z * Chunk.CHUNK_SIZE);
        return tiles;
    }

    private int structureReach = -1;
    private const int StructureTileCacheLimit = 256;

    private readonly Dictionary<Vector2Int, Dictionary<Vector3Int, List<(Vector3Int cell, BlockData block)>>>
        structureTiles =
            new Dictionary<Vector2Int, Dictionary<Vector3Int, List<(Vector3Int cell, BlockData block)>>>();

    private readonly Queue<Vector2Int> structureTileOrder = new Queue<Vector2Int>();

    private int GetStructureReach()
    {
        if (structureReach >= 0) return structureReach;
        foreach (var biome in biomes)
        {
            if (biome == null || biome.structureGroups == null) continue;
            foreach (var group in biome.structureGroups)
            {
                if (group == null || group.structures == null) continue;
                foreach (var entry in group.structures)
                {
                    if (entry?.structure == null || entry.weight <= 0 ||
                        entry.structure.GetStructure().Count == 0) continue;
                    Vector3Int min = entry.structure.MinOffset;
                    Vector3Int max = entry.structure.MaxOffset;
                    structureReach = Mathf.Max(structureReach,
                        Mathf.Max(Mathf.Max(Mathf.Abs(min.x), Mathf.Abs(max.x)),
                            Mathf.Max(Mathf.Abs(min.z), Mathf.Abs(max.z))));
                }
            }
        }

        return structureReach;
    }

    void GenerateStructuresForChunk(Vector3Int coord)
    {
        if (!activeChunks.TryGetValue(coord, out Chunk chunk)) return;
        int reach = GetStructureReach();
        if (reach < 0) return;
        Vector3Int origin = coord * ChunkSize;
        List<WaterPool> pools = GetWaterPools(origin.x, origin.z, ChunkSize, 0, Chunk.WORLD_HEIGHT - 1);
        // A destination chunk owns its writes, including pieces whose roots are not loaded.
        int minX = ToChunkAxis(origin.x - reach, Chunk.CHUNK_SIZE);
        int maxX = ToChunkAxis(origin.x + ChunkSize - 1 + reach, Chunk.CHUNK_SIZE);
        int minZ = ToChunkAxis(origin.z - reach, Chunk.CHUNK_SIZE);
        int maxZ = ToChunkAxis(origin.z + ChunkSize - 1 + reach, Chunk.CHUNK_SIZE);
        for (int x = minX; x <= maxX; x++)
        for (int z = minZ; z <= maxZ; z++)
        {
            if (!GetStructureTile(new Vector2Int(x, z)).TryGetValue(coord, out var blocks)) continue;
            foreach (var (cell, block) in blocks)
            {
                if (pools.Exists(pool => cell.y >= pool.level && pool.Contains(cell.x, cell.z))) continue;
                chunk.SetBlock(cell.x - origin.x, cell.y - origin.y, cell.z - origin.z, block);
            }
        }
    }

    private Dictionary<Vector3Int, List<(Vector3Int cell, BlockData block)>> GetStructureTile(Vector2Int tile)
    {
        if (structureTiles.TryGetValue(tile, out var result)) return result;
        result = new Dictionary<Vector3Int, List<(Vector3Int cell, BlockData block)>>();
        if (structureTiles.Count >= StructureTileCacheLimit)
            structureTiles.Remove(structureTileOrder.Dequeue());
        structureTiles.Add(tile, result);
        structureTileOrder.Enqueue(tile);

        int startX = tile.x * Chunk.CHUNK_SIZE;
        int startZ = tile.y * Chunk.CHUNK_SIZE;
        VoxelBiomeSO biome = GetBiomeAtBlock(startX, startZ);
        if (biome.surfaceBlock == null || biome.structureGroups == null) return result;
        List<WaterPool> pools = GetWaterPools(startX, startZ, Chunk.CHUNK_SIZE, 0, Chunk.WORLD_HEIGHT - 1);
        for (int x = startX; x < startX + Chunk.CHUNK_SIZE; x++)
        for (int z = startZ; z < startZ + Chunk.CHUNK_SIZE; z++)
        {
            if (pools.Exists(pool => pool.Contains(x, z))) continue;
            for (int i = 0; i < biome.structureGroups.Count; i++)
            {
                var group = biome.structureGroups[i];
                if (group == null) continue;
                float chance = 1f;
                if (group.usePatchGeneration)
                {
                    float offset = warpNoiseOffset + HashCaveNoise(i, 0, 0, seedOffset) * 4096f;
                    float noise = Mathf.PerlinNoise((x + offset) * group.patchScale, (z + offset) * group.patchScale);
                    chance = Mathf.Clamp01((noise - group.patchThreshold) /
                                           Mathf.Max(0.0001f, 1f - group.patchThreshold));
                }

                if (chance <= 0.001f) continue;
                int salt = unchecked(seedOffset + i * 982451653);
                var structure = group.PickStructure(HashCaveNoise(x, 0, z, salt));
                if (structure == null || HashCaveNoise(x, 1, z, salt) >= structure.spawnDensity * chance) continue;
                var blocks = structure.GetStructure();
                if (blocks.Count == 0) continue;
                int y = GetTerrainHeight(x, z);
                if (y <= 0 || y >= Chunk.WORLD_HEIGHT || IsCarvedStructureSurface(x, y, z)) break;
                var root = new Vector3Int(x, y + 1 + structure.yOffset, z);
                if (!FitsStructureHeight(root.y, structure)) continue;
                int rotation = Mathf.Min(3, (int)(HashCaveNoise(x, 2, z, salt) * 4f));
                foreach (var entry in blocks)
                {
                    Vector3Int cell = root + RotatePoint(entry.Key, rotation);
                    Vector3Int destination = GetChunkCoord(cell.x, cell.y, cell.z);
                    if (!result.TryGetValue(destination, out var writes))
                        result.Add(destination, writes = new List<(Vector3Int cell, BlockData block)>());
                    writes.Add((cell, entry.Value));
                }

                break;
            }
        }

        return result;
    }

    private bool IsCarvedStructureSurface(int x, int y, int z)
    {
        if (!generateCaves) return false;
        if (ShouldCarveCave(x, y, z, y)) return true;
        if (!generateThinTunnels || !IsWithinCaveRange(y, y, true)) return false;
        Vector3Int origin = GetChunkCoord(x, y, z) * ChunkSize;
        Vector3 center = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
        foreach (var key in GetTunnelNetworkCells(origin.x, origin.z))
        foreach (var segment in GetTunnelNetwork(key))
        {
            Vector3 direction = segment.b - segment.a;
            Vector3 offset = center - segment.a;
            float t = direction.sqrMagnitude > 0
                ? Mathf.Clamp01(Vector3.Dot(offset, direction) / direction.sqrMagnitude)
                : 0f;
            if ((offset - direction * t).sqrMagnitude <= segment.radius * segment.radius) return true;
        }

        return false;
    }

    private static bool FitsStructureHeight(int rootY, StructureDataSO structure) =>
        rootY + structure.MinOffset.y >= 0 && rootY + structure.MaxOffset.y < Chunk.WORLD_HEIGHT;

    // --- UTILITIES ---
    void QueueNeighborChunkMeshes(Vector3Int coord, bool occupiedOnly = false)
    {
        foreach (Vector3Int direction in ChunkDirections)
        {
            Vector3Int neighbor = coord + direction;
            if (neighbor.y < 0 || neighbor.y >= Chunk.WORLD_HEIGHT / ChunkSize) continue;
            if (occupiedOnly && (!activeChunks.TryGetValue(neighbor, out Chunk chunk) || chunk == null ||
                                 !chunk.HasBlocks)) continue;
            QueueChunkMesh(neighbor);
        }
    }

    bool IsChunkInLoadRange(Vector3Int coord)
    {
        int below = Mathf.Max(0, verticalViewDistance);
        int above = below + Mathf.Max(0, extraPawnHeightAbove);
        return coord.y >= 0 && coord.y < Chunk.WORLD_HEIGHT / ChunkSize &&
               (spawnChunks.Contains(coord) ||
                IsChunkInRangeOfAnyCenter(coord, lastPawnChunkCoords, Mathf.Max(0, viewDistance), below, above));
    }

    private bool EnsureLoadChunkOffsets()
    {
        int loadRadius = Mathf.Max(0, viewDistance);
        int below = Mathf.Max(0, verticalViewDistance);
        int above = below + Mathf.Max(0, extraPawnHeightAbove);
        int buffer = Mathf.Max(0, unloadBuffer);
        if (cachedLoadRadius == loadRadius && cachedVerticalRadius == below && cachedUpperRadius == above &&
            cachedUnloadBuffer == buffer)
            return false;

        cachedLoadRadius = loadRadius;
        cachedVerticalRadius = below;
        cachedUpperRadius = above;
        cachedUnloadBuffer = buffer;
        loadChunkOffsets.Clear();
        for (int x = -loadRadius; x <= loadRadius; x++)
        for (int y = -below; y <= above; y++)
        for (int z = -loadRadius; z <= loadRadius; z++)
        {
            var offset = new Vector3Int(x, y, z);
            if (IsInsidePawnRange(offset, loadRadius, below, above)) loadChunkOffsets.Add(offset);
        }

        return true;
    }

    private Vector3Int GetPawnChunkCoord(Pawn pawn)
    {
        if (pawn.IsPossessed && player != null)
            return GetChunkCoord(Mathf.FloorToInt(player.position.x), Mathf.FloorToInt(player.position.y),
                Mathf.FloorToInt(player.position.z));
        return GetChunkCoord(pawn.LogicalGridPos.x, pawn.LogicalGridPos.y, pawn.LogicalGridPos.z);
    }

    private static bool IsInsidePawnRange(Vector3Int offset, int horizontal, int below, int above)
    {
        int vertical = offset.y < 0 ? below : above;
        long xz = (long)offset.x * offset.x + (long)offset.z * offset.z;
        long y = (long)offset.y * offset.y;
        long h2 = (long)horizontal * horizontal;
        long v2 = (long)vertical * vertical;
        if (xz > h2 || y > v2) return false;
        return horizontal == 0 || vertical == 0 || xz * v2 + y * h2 <= h2 * v2;
    }

    private static bool IsChunkInRangeOfAnyCenter(Vector3Int coord, HashSet<Vector3Int> centers, int horizontal,
        int below, int above)
    {
        foreach (Vector3Int center in centers)
        {
            if (IsInsidePawnRange(coord - center, horizontal, below, above)) return true;
        }

        return false;
    }

    private static int GetNearestCenterDistanceSquared(Vector3Int coord, HashSet<Vector3Int> centers)
    {
        if (centers.Count == 0) return int.MaxValue;
        int nearestDistance = int.MaxValue;
        foreach (Vector3Int center in centers)
        {
            Vector3Int delta = coord - center;
            nearestDistance = Mathf.Min(nearestDistance, delta.x * delta.x + delta.y * delta.y + delta.z * delta.z);
        }

        return nearestDistance;
    }

    void CreateChunkObject(Vector3Int coord)
    {
        if (activeChunks.ContainsKey(coord)) return;
        GameObject go = new GameObject($"Chunk_{coord.x}_{coord.y}_{coord.z}");
        go.transform.parent = transform;
        go.transform.position = new Vector3(coord.x * ChunkSize, coord.y * ChunkSize, coord.z * ChunkSize);
        Chunk chunk = go.AddComponent<Chunk>();
        chunk.InitializeStorage(ChunkSize);
        chunk.chunkCoord = coord;
        chunk.world = this;
        activeChunks[coord] = chunk;
        InvalidateChunkLighting(coord);
    }

    // Call this specifically when dropping structures (like trees from saplings) dynamically during gameplay
    public bool TryGrowStructure(Vector3Int plantCell, StructureDataSO structureData)
    {
        var blocks = structureData.GetStructure();
        Vector3Int root = plantCell + Vector3Int.up * structureData.yOffset;
        if (blocks.Count == 0 || !FitsStructureHeight(root.y, structureData) || !IsBlockPositionLoaded(plantCell))
            return false;
        int rotation = UnityEngine.Random.Range(0, 4);
        HashSet<Vector3Int> chunksToUpdate = new HashSet<Vector3Int>();
        foreach (var entry in blocks)
        {
            Vector3Int cell = root + RotatePoint(entry.Key, rotation);
            if (!IsBlockPositionLoaded(cell)) return false;
            chunksToUpdate.Add(GetChunkCoord(cell.x, cell.y, cell.z));
        }

        ModifyBlock(plantCell, null);
        foreach (var entry in blocks)
        {
            Vector3Int cell = root + RotatePoint(entry.Key, rotation);
            SetBlockDataOnly(cell.x, cell.y, cell.z, entry.Value);
        }

        foreach (var c in chunksToUpdate)
        {
            QueueChunkMesh(c);
            QueueNeighborChunkMeshes(c);
            QueueLowerDiagonalLiquidMeshes(c);
        }

        return true;
    }

    Vector3Int RotatePoint(Vector3Int p, int rotation)
    {
        if (rotation == 0) return p;
        if (rotation == 1) return new Vector3Int(p.z, p.y, -p.x);
        if (rotation == 2) return new Vector3Int(-p.x, p.y, -p.z);
        return new Vector3Int(-p.z, p.y, p.x);
    }

    public void ModifyBlock(Vector3 worldPos, BlockData newBlock, BlockOrigin origin = BlockOrigin.PlayerPlaced)
    {
        if (!TryModifyBlock(worldPos, newBlock, out string error, origin))
            Debug.LogWarning(error, this);
    }

    public bool TryModifyBlock(Vector3 worldPos, BlockData newBlock, out string error,
        BlockOrigin origin = BlockOrigin.PlayerPlaced)
    {
        error = null;
        if (newBlock != null && newBlock.inventoryOnly)
        {
            error = $"{newBlock.blockName} cannot be placed in terrain.";
            return false;
        }

        int x = Mathf.FloorToInt(worldPos.x);
        int y = Mathf.FloorToInt(worldPos.y);
        int z = Mathf.FloorToInt(worldPos.z);
        var cell = new Vector3Int(x, y, z);
        if (!IsBlockPositionLoaded(cell))
        {
            error = $"Cannot modify unloaded terrain at {cell}.";
            return false;
        }

        if (BlockManager.Instance == null)
        {
            error = "Cannot modify terrain before the block registry is available.";
            return false;
        }

        if (newBlock != null && BlockManager.Instance.GetBlockId(newBlock) == 0)
        {
            error = $"Cannot place unregistered block '{newBlock.name}'.";
            return false;
        }

        if (newBlock != null && newBlock.voxelModel != null &&
            !newBlock.voxelModel.TryGetResolution(out _, out error)) return false;
        BlockData previous = GetBlockDataOnly(x, y, z);
        if (previous == newBlock && (newBlock == null || GetBlockOrigin(cell) == origin))
            return true;

        SetBlockDataOnly(x, y, z, newBlock, origin);
        crafting?.OnBlockChanged(cell, newBlock);
        Vector3Int coord = GetChunkCoord(x, y, z);
        QueueChunkMesh(coord);
        int lx = x - coord.x * ChunkSize;
        int ly = y - coord.y * ChunkSize;
        int lz = z - coord.z * ChunkSize;
        if (lx == 0) QueueChunkMesh(coord + Vector3Int.left);
        else if (lx == ChunkSize - 1) QueueChunkMesh(coord + Vector3Int.right);
        if (ly == 0) QueueChunkMesh(coord + Vector3Int.down);
        else if (ly == ChunkSize - 1) QueueChunkMesh(coord + Vector3Int.up);
        if (lz == 0) QueueChunkMesh(coord + new Vector3Int(0, 0, -1));
        else if (lz == ChunkSize - 1) QueueChunkMesh(coord + new Vector3Int(0, 0, 1));
        if (ly == 0 && ((previous != null && previous.isLiquid) || (newBlock != null && newBlock.isLiquid)))
        {
            if (lx == 0) QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.left);
            else if (lx == ChunkSize - 1) QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.right);
            if (lz == 0) QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.back);
            else if (lz == ChunkSize - 1) QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.forward);
        }
        return true;
    }

    public bool IsBlockPositionLoaded(Vector3Int position)
    {
        return position.y >= 0 && position.y < Chunk.WORLD_HEIGHT &&
               activeChunks.TryGetValue(GetChunkCoord(position.x, position.y, position.z), out Chunk chunk) &&
               chunk != null;
    }

    internal bool IsCameraPositionReady(Vector3 position)
        => IsCameraChunkReady(GetChunkCoord(Mathf.FloorToInt(position.x), Mathf.FloorToInt(position.y),
            Mathf.FloorToInt(position.z)));

    private bool IsCameraChunkReady(Vector3Int cell)
        => activeChunks.TryGetValue(cell, out Chunk chunk) && chunk != null && chunk.MeshRevision > 0;

    internal Vector3 ClipCameraMove(Vector3 start, Vector3 end)
    {
        int size = ChunkSize;
        Vector3Int cell = Vector3Int.FloorToInt(start / size);
        if (!IsCameraChunkReady(cell)) return start;
        Vector3Int destination = Vector3Int.FloorToInt(end / size);
        Vector3 delta = end - start;
        Vector3Int step = new Vector3Int(delta.x > 0 ? 1 : -1, delta.y > 0 ? 1 : -1, delta.z > 0 ? 1 : -1);
        while (cell != destination)
        {
            float x = Crossing(0), y = Crossing(1), z = Crossing(2);
            float next = Mathf.Min(x, Mathf.Min(y, z));
            if (x == next) cell.x += step.x;
            if (y == next) cell.y += step.y;
            if (z == next) cell.z += step.z;
            if (!IsCameraChunkReady(cell))
                return start + delta * Mathf.Max(0f, next - 0.01f / delta.magnitude);
        }

        return end;

        float Crossing(int axis) => cell[axis] == destination[axis]
            ? float.PositiveInfinity
            : ((cell[axis] + (step[axis] > 0 ? 1 : 0)) * size - start[axis]) / delta[axis];
    }

    void SetBlockDataOnly(int x, int y, int z, BlockData data, BlockOrigin origin = BlockOrigin.Natural)
    {
        if (y < 0 || y >= Chunk.WORLD_HEIGHT) return;
        Vector3Int coord = GetChunkCoord(x, y, z);
        if (activeChunks.TryGetValue(coord, out Chunk chunk))
        {
            int lx = x - coord.x * ChunkSize;
            int ly = y - coord.y * ChunkSize;
            int lz = z - coord.z * ChunkSize;
            chunk.SetBlock(lx, ly, lz, data, origin: origin);
        }
    }

    BlockData GetBlockDataOnly(int x, int y, int z)
    {
        if (y < 0 || y >= Chunk.WORLD_HEIGHT) return null;
        Vector3Int coord = GetChunkCoord(x, y, z);
        if (activeChunks.TryGetValue(coord, out Chunk chunk))
        {
            int lx = x - coord.x * ChunkSize;
            int ly = y - coord.y * ChunkSize;
            int lz = z - coord.z * ChunkSize;
            return chunk.GetBlock(lx, ly, lz);
        }

        return null;
    }

    public BlockData GetBlock(Vector3 worldPos)
    {
        return GetBlockDataOnly(Mathf.FloorToInt(worldPos.x), Mathf.FloorToInt(worldPos.y),
            Mathf.FloorToInt(worldPos.z));
    }

    public BlockOrigin GetBlockOrigin(Vector3Int position)
    {
        Vector3Int coord = GetChunkCoord(position.x, position.y, position.z);
        if (!IsBlockPositionLoaded(position)) return BlockOrigin.Unknown;
        return activeChunks[coord].GetBlockOrigin(position.x - coord.x * ChunkSize,
            position.y - coord.y * ChunkSize, position.z - coord.z * ChunkSize);
    }

    int GetSurfaceHeightAt(int x, int z)
    {
        for (int y = Chunk.WORLD_HEIGHT - 1; y > 0; y--)
        {
            if (GetBlockDataOnly(x, y, z) != null) return y;
        }

        return 0;
    }

    static readonly Vector3Int[] ChunkDirections =
    {
        Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down,
        new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1)
    };

    internal void QueueSimulationMesh(Chunk chunk)
    {
        LiquidMeshRequestCount++;
        if (chunk == null || !activeChunks.TryGetValue(chunk.chunkCoord, out Chunk current) || current != chunk)
            return;
        if (chunksMeshQueued.Add(chunk.chunkCoord))
        {
            liquidOnlyMeshesQueued.Add(chunk.chunkCoord);
            meshingList.Add(chunk);
            meshingListNeedsSort = true;
        }
    }

    private void QueueLiquidMeshAt(Vector3Int coord)
    {
        if (activeChunks.TryGetValue(coord, out Chunk chunk) && chunk != null) QueueSimulationMesh(chunk);
    }

    private void QueueLowerDiagonalLiquidMeshes(Vector3Int coord)
    {
        QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.left);
        QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.right);
        QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.back);
        QueueLiquidMeshAt(coord + Vector3Int.down + Vector3Int.forward);
    }

    void QueueChunkMesh(Vector3Int coord)
    {
        liquidOnlyMeshesQueued.Remove(coord);
        if (activeChunks.TryGetValue(coord, out Chunk chunk) && chunk != null && chunksMeshQueued.Add(coord))
        {
            meshingList.Add(chunk);
            meshingListNeedsSort = true;
        }
    }

    public Chunk GetChunkByCoord(int cx, int cy, int cz)
    {
        if (activeChunks.TryGetValue(new Vector3Int(cx, cy, cz), out Chunk chunk)) return chunk;
        return null;
    }

    Vector3Int GetChunkCoord(int x, int y, int z)
    {
        return new Vector3Int(
            ToChunkAxis(x, ChunkSize),
            ToChunkAxis(y, ChunkSize),
            ToChunkAxis(z, ChunkSize));
    }

    private static int ToChunkAxis(int block, int size) =>
        block / size - (block % size < 0 ? 1 : 0);

    Chunk.ChunkSaveData CreateEmptyChunkSaveData()
    {
        int length = ChunkSize * ChunkSize * ChunkSize;
        var data = new Chunk.ChunkSaveData
        {
            blocks = new byte[length],
            blockOrigins = new byte[length],
            fluidLevels = new byte[length],
            waterBodyIDs = new short[length]
        };
        for (int i = 0; i < length; i++) data.waterBodyIDs[i] = -1;
        return data;
    }

    public void ResetWorld(bool generateNewSeeds)
    {
        pendingColonyRestore = null;
        savedChunkData.Clear();
        RegenerateWorld(generateNewSeeds);
    }

    public void RegenerateWorld(bool generateNewSeeds = true)
    {
        if (generateNewSeeds) pendingColonyRestore = null;
        if (pendingColonyRestore == null) preySpawnColumns.Clear();
        preySpawnQueue.Clear();
        huntingZones.Clear();
        crafting?.Clear();
        StopAllCoroutines();
        IsGenerating = false;
        spawnChunks.Clear();
        biomeCache.Clear();
        LiquidSimulator.Instance?.ResetWorldState();
        ClearTunnelCache();
        structureTiles.Clear();
        structureTileOrder.Clear();
        structureReach = -1;
        chunksMeshQueued.Clear();
        liquidOnlyMeshesQueued.Clear();
        chunksDataQueued.Clear();
        creationList.Clear();
        meshingList.Clear();
        meshPriorities.Clear();
        meshingListNeedsSort = true;
        GeneratedChunkCount = FirstMeshCount = RemeshCount = LiquidMeshRequestCount = 0;

        if (PawnSpawner.Instance != null) PawnSpawner.Instance.CancelInitialSpawns();
        if (pendingColonyRestore == null && PawnSpawner.Instance != null)
            PawnSpawner.Instance.ResetArrivalProgress(this);
        var controller = player != null ? player.GetComponent<GameModeController>() : null;
        if (controller != null) controller.PrepareForWorldReplacement();
        BeginPlayerSpawn();

        Pawn[] allPawns = FindObjectsByType<Pawn>(FindObjectsSortMode.None);
        foreach (Pawn p in allPawns)
        {
            if (p != null && p.World == this) Destroy(p.gameObject);
        }

        foreach (var drop in VoxelItemDrop.ActiveDrops.ToArray())
            if (drop.World == this)
                Destroy(drop.gameObject);

        if (generateNewSeeds)
        {
            savedChunkData.Clear();
            warpNoiseOffset = UnityEngine.Random.Range(0f, 10000f);
            biomeOffset = UnityEngine.Random.Range(0f, 10000f);
            seedOffset = UnityEngine.Random.Range(0, 100000);
        }

        foreach (var c in activeChunks.Values)
            if (c != null)
                Destroy(c.gameObject);
        activeChunks.Clear();
        InvalidateTileLighting();
        fogTransitions.Clear();
        fadingOutChunks.Clear();
        fogChunkRevision++;

        lastPawnChunkCoords.Clear();
        nextPawnChunkCoords.Clear();
        creationListNeedsSort = false;
        hasTrackedPawns = false;
        StartCoroutine(ProcessWorldQueues());
    }
}