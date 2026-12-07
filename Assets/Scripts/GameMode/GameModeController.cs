using UnityEngine;
using System.Collections.Generic;

[System.Serializable]
public class InventorySlot
{
    public BlockData block;
    public int count;
    public int durability;

    public int MaxStack => (block != null && block.maxToolUses > 0) ? 1 : 64;
    public bool IsEmpty => block == null || count <= 0;

    public void Clear()
    {
        block = null;
        count = 0;
        durability = 0;
    }

    public InventorySlot Clone()
    {
        return new InventorySlot { block = this.block, count = this.count, durability = this.durability };
    }

    public static int Store(InventorySlot[] slots, BlockData block, int amount, int durability = 0)
    {
        if (slots == null || block == null || amount <= 0) return amount;
        const int HotbarStartIndex = 27;
        const int HotbarEndIndex = 36;
        int hotbarStart = Mathf.Min(HotbarStartIndex, slots.Length);
        int hotbarEnd = Mathf.Min(HotbarEndIndex, slots.Length);

        for (int i = hotbarEnd - 1; i >= hotbarStart; i--)
        {
            var slot = slots[i];
            if (slot == null || slot.IsEmpty || slot.block != block || slot.count >= slot.MaxStack) continue;
            int transfer = Mathf.Min(slot.MaxStack - slot.count, amount);
            slot.count += transfer;
            amount -= transfer;
            if (amount == 0) return 0;
        }

        for (int i = slots.Length - 1; i >= 0; i--)
        {
            if (i >= HotbarStartIndex && i < HotbarEndIndex) continue;
            var slot = slots[i];
            if (slot == null || slot.IsEmpty || slot.block != block || slot.count >= slot.MaxStack) continue;
            int transfer = Mathf.Min(slot.MaxStack - slot.count, amount);
            slot.count += transfer;
            amount -= transfer;
            if (amount == 0) return 0;
        }

        for (int i = hotbarStart; i < hotbarEnd; i++)
        {
            if (slots[i] == null) slots[i] = new InventorySlot();
            var slot = slots[i];
            if (!slot.IsEmpty) continue;
            int transfer = Mathf.Min(block.maxToolUses > 0 ? 1 : 64, amount);
            slot.block = block;
            slot.count = transfer;
            slot.durability = durability > 0 ? durability : block.maxToolUses;
            amount -= transfer;
            if (amount == 0) return 0;
        }

        for (int i = 0; i < slots.Length; i++)
        {
            if (i >= HotbarStartIndex && i < HotbarEndIndex) continue;
            if (slots[i] == null) slots[i] = new InventorySlot();
            var slot = slots[i];
            if (!slot.IsEmpty) continue;
            int transfer = Mathf.Min(block.maxToolUses > 0 ? 1 : 64, amount);
            slot.block = block;
            slot.count = transfer;
            slot.durability = durability > 0 ? durability : block.maxToolUses;
            amount -= transfer;
            if (amount == 0) return 0;
        }

        return amount;
    }
}

[RequireComponent(typeof(PlayerMovement))]
public class GameModeController : MonoBehaviour
{
    [Header("Global Settings")] public float interactionRange = 100f;
    public LayerMask interactionMask;

    [Header("Hand Model Settings")] public Vector3 handOffset = new Vector3(0.4f, -0.4f, 0.7f);

    // --- DYNAMIC INVENTORY & STATS ---
    [SerializeField] private InventorySlot[] ghostInventory = new InventorySlot[36];
    private readonly InventorySlot[] builderInventory = new InventorySlot[36];

    public InventorySlot[] inventory => activeMode is Mode_Builder ? builderInventory :
        PossessedPawn != null ? PossessedPawn.inventory : ghostInventory;

    [SerializeField] private PlayerStats ghostStats;
    public PlayerStats stats => PossessedPawn != null ? PossessedPawn.stats : ghostStats;

    [HideInInspector] public VoxelWorld world;
    [HideInInspector] public PlayerMovement movement;
    [HideInInspector] public Camera mainCamera;

    private List<IGameMode> modes = new List<IGameMode>();
    private IGameMode activeMode;
    public IGameMode ActiveMode => activeMode;
    public Mode_Commander Commander => modes.Count > 2 ? modes[2] as Mode_Commander : null;

    private bool showMenu = false;
    private bool pauseOpen;
    public static bool IsWorldPauseOpen { get; private set; }
    public bool IsInputLocked => showMenu || pauseOpen;
    private float previousTimeScale;
    private bool previousInputLock;
    private CursorLockMode previousCursorLock;
    private bool previousCursorVisible;
    private string pauseMessage;

    private enum WorldAction
    {
        None,
        Reset,
        Regenerate,
        Load
    }

    private WorldAction pendingWorldAction;

    public BlockData[] sharedHotbar = new BlockData[9];
    public int currentSlotIndex = 0;
    private bool emptyHandSelected;
    internal bool EmptyHandSelected => activeMode is Mode_Survival && PossessedPawn != null && emptyHandSelected;
    internal InventorySlot HeldSlot => EmptyHandSelected ? null : inventory[27 + currentSlotIndex];

    private GameObject highlightCursor;
    private MeshRenderer highlightRenderer;
    private GameObject heldItemModel;
    private BlockData currentHeldBlock;
    private bool showingFist;
    private Material heldItemMaterial;
    private Mesh heldItemMesh;
    private float swingIntensity = 0f;

    public Pawn PossessedPawn { get; private set; }

    public ColonySave.PlayerState CapturePlayer() => new ColonySave.PlayerState
    {
        position = transform.position,
        look = mainCamera != null ? mainCamera.transform.rotation : transform.rotation,
        mode = modes.IndexOf(activeMode), slot = currentSlotIndex,
        emptyHandSelected = EmptyHandSelected,
        possessed = PossessedPawn != null ? PossessedPawn.GetInstanceID() : 0,
        inventory = ColonySave.CaptureInventory(ghostInventory), vitals = ghostStats?.CaptureState(),
        cursorItem = (activeMode as Mode_Survival)?.CaptureCursorItem()
    };

    public void RestorePlayer(ColonySave.PlayerState state, Pawn possessed)
    {
        ColonySave.RestoreInventory(state.inventory, ghostInventory);
        ghostStats?.RestoreState(state.vitals);
        PossessedPawn = possessed != null && possessed.IsControllable ? possessed : null;
        PossessedPawn?.Possess();
        currentSlotIndex = Mathf.Clamp(state.slot, 0, 8);
        emptyHandSelected = state.emptyHandSelected;
        SwitchMode(modes[Mathf.Clamp(state.mode, 0, modes.Count - 1)]);
        movement.RestoreLook(state.look);
        (activeMode as Mode_Survival)?.RestoreCursorItem(state.cursorItem);
        stats?.RefreshHud();
    }

    void Awake()
    {
        movement = GetComponent<PlayerMovement>();
        world = FindFirstObjectByType<VoxelWorld>();
        mainCamera = movement.externalCamera != null ? movement.externalCamera.GetComponent<Camera>() : Camera.main;

        if (interactionMask == 0) interactionMask = -1;

        // Initialize Ghost Inventory
        for (int i = 0; i < 36; i++)
        {
            if (ghostInventory[i] == null) ghostInventory[i] = new InventorySlot();
            builderInventory[i] = new InventorySlot();
        }

        if (sharedHotbar == null || sharedHotbar.Length != 9) sharedHotbar = new BlockData[9];
        var creative = GetComponent<CreativeInventory>();
        if (creative == null) creative = gameObject.AddComponent<CreativeInventory>();
        creative.gameController = this;

        modes.Add(new Mode_Survival(this));
        modes.Add(new Mode_Builder(this));
        modes.Add(new Mode_Commander(this));
        modes.Add(new Mode_Scanner(this));

        SwitchMode(modes[2]);
        CreateHighlightCursor();
    }

    void Update()
    {
        if (WorldSession.CapturingThumbnail) return;
        if (world != null && world.IsPlayerSpawnPending) return;
        if (!IsWorldPauseOpen && world != null && !world.IsPlayerSpawnPending)
            Commander?.RemoveCompletedDesignations();
        // Block input if command console is open
        if (CommandConsole.IsOpen)
        {
            (activeMode as Mode_Commander)?.CancelPointerInteraction();
            return;
        }

        bool escape = Input.GetKeyDown(KeyCode.Escape);
        if (!pauseOpen && !showMenu && escape && activeMode is Mode_Builder &&
            GetComponent<CreativeInventory>().IsOpen)
        {
            GetComponent<CreativeInventory>().CloseInventory();
            return;
        }

        if (pauseOpen)
        {
            if (Input.GetKeyDown(KeyCode.F10) || escape)
            {
                if (pendingWorldAction != WorldAction.None) pendingWorldAction = WorldAction.None;
                else SetPauseOpen(false);
            }

            return;
        }

        bool modeHandlesEscape = showMenu || movement.InputLocked ||
                                 (activeMode is Mode_Commander commander && commander.HandlesEscape) ||
                                 (activeMode is Mode_Builder builder && builder.SettingsOpen);
        if (Input.GetKeyDown(KeyCode.F10) || (escape && !modeHandlesEscape))
        {
            SetPauseOpen(true);
            return;
        }

        // Eject if the pawn we are controlling dies!
        if (PossessedPawn != null && stats != null && stats.dead)
        {
            UnpossessPawn();
        }

        // Sync visual hotbar to whatever inventory is currently active
        for (int i = 0; i < 9; i++) sharedHotbar[i] = inventory[27 + i].block;

        bool canSelectFists =
            activeMode is Mode_Survival && PossessedPawn != null && !showMenu && !movement.InputLocked;
        if (canSelectFists && Input.GetKeyDown(KeyCode.Alpha0)) emptyHandSelected = true;
        for (int i = 0; i < 9; i++)
            if (Input.GetKeyDown(KeyCode.Alpha1 + i))
            {
                currentSlotIndex = i;
                if (!movement.InputLocked) emptyHandSelected = false;
            }

        if (activeMode is Mode_Commander rosterCommander) rosterCommander.RefreshRoster();

        if (!showMenu && !(activeMode is Mode_Commander scrollCommander && scrollCommander.IsPointerOverPanels()))
        {
            float scroll = Input.GetAxis("Mouse ScrollWheel");
            if (scroll != 0f)
            {
                int count = canSelectFists ? 10 : 9;
                int current = canSelectFists && EmptyHandSelected ? 9 : currentSlotIndex;
                int next = (current + (scroll > 0f ? -1 : 1) + count) % count;
                if (!movement.InputLocked) emptyHandSelected = next == 9;
                if (next < 9) currentSlotIndex = next;
            }
        }

        if (Input.GetKeyDown(KeyCode.BackQuote))
        {
            if (activeMode is Mode_Builder) GetComponent<CreativeInventory>().CloseInventory();
            (activeMode as Mode_Commander)?.CancelPointerInteraction();
            showMenu = !showMenu;
            UpdateModeCursor();
            movement.InputLocked = showMenu;
        }

        UpdateHighlightPosition();
        UpdateHandModel();

        if (showMenu) return;

        if (activeMode != null)
        {
            activeMode.OnUpdate(GetInteractionRay());
        }
    }

    private void LateUpdate()
    {
        if (activeMode is Mode_Commander commander) commander.DrawZoneTints();
    }

    private void OnDestroy()
    {
        ClearHandModel();
        if (pauseOpen) SetPauseOpen(false);
        foreach (var mode in modes)
            if (mode is Mode_Commander commander)
                commander.DisposeDesignations();
    }

    private void OnApplicationFocus(bool focused)
    {
        if (!focused) (activeMode as Mode_Commander)?.CancelPointerInteraction();
    }

    private void UpdateModeCursor()
    {
        bool showCursor = showMenu || pauseOpen || activeMode is Mode_Commander;
        Cursor.lockState = showCursor ? CursorLockMode.None : CursorLockMode.Locked;
        Cursor.visible = showCursor;
    }

    private void SetPauseOpen(bool open)
    {
        pauseOpen = open;
        IsWorldPauseOpen = open;
        if (open)
        {
            (activeMode as Mode_Commander)?.CancelPointerInteraction();
            previousTimeScale = Time.timeScale;
            previousInputLock = movement.InputLocked;
            previousCursorLock = Cursor.lockState;
            previousCursorVisible = Cursor.visible;
            Time.timeScale = 0f;
            movement.InputLocked = true;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            pauseMessage = null;
            pendingWorldAction = WorldAction.None;
        }
        else
        {
            Time.timeScale = previousTimeScale;
            if (movement != null) movement.InputLocked = previousInputLock;
            Cursor.lockState = previousCursorLock;
            Cursor.visible = previousCursorVisible;
        }
    }

    public void PrepareForWorldReplacement()
    {
        PossessedPawn = null;
        showMenu = false;
        foreach (var mode in modes)
            if (mode is Mode_Commander commander)
                commander.DisposeDesignations();
        SwitchMode(modes[2]);
        movement.InputLocked = false;
        foreach (var slot in ghostInventory) slot.Clear();
    }

    public void PossessPawn(Pawn targetPawn)
    {
        if (targetPawn == null || !targetPawn.IsControllable ||
            targetPawn.JobTracker?.IsCraftingAtStation == true) return;
        PossessedPawn = targetPawn;

        CharacterController cc = movement.GetComponent<CharacterController>();
        if (cc != null) cc.enabled = false;

        transform.position = targetPawn.transform.position;
        Physics.SyncTransforms();

        if (cc != null) cc.enabled = true;

        targetPawn.Possess();
        emptyHandSelected = true;
        SwitchMode(modes[0]);
    }

    public void UnpossessPawn()
    {
        if (PossessedPawn == null) return;

        CharacterController cc = movement.GetComponent<CharacterController>();
        if (cc != null) cc.enabled = false;

        PossessedPawn.Unpossess(transform.position);
        PossessedPawn = null;

        transform.position += Vector3.up * 2f;
        Physics.SyncTransforms();

        if (cc != null) cc.enabled = true;

        SwitchMode(modes[2]);
    }

    public void SwitchMode(IGameMode newMode)
    {
        if (activeMode != null) activeMode.OnExit();
        activeMode = newMode;
        activeMode.OnEnter();
        activeMode.SetupMovement(movement);
        movement.CommanderFlightWorld = activeMode is Mode_Commander ? world : null;
        movement.AutomaticMouseLook = !(activeMode is Mode_Commander);
        UpdateModeCursor();
    }

    void UpdateHandModel()
    {
        if (mainCamera == null) return;

        InventorySlot slot = HeldSlot;
        BlockData expectedBlock = slot == null || slot.IsEmpty ? null : slot.block;
        bool showFist = activeMode is Mode_Survival && PossessedPawn != null && expectedBlock == null;

        if (expectedBlock != currentHeldBlock || showFist != showingFist)
        {
            ClearHandModel();
            currentHeldBlock = expectedBlock;
            showingFist = showFist;

            if (showingFist)
            {
                CreateHandModel();
                Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                heldItemMaterial = new Material(shader) { color = new Color(0.72f, 0.50f, 0.36f) };
                heldItemModel.GetComponent<MeshRenderer>().sharedMaterial = heldItemMaterial;
            }

            if (currentHeldBlock != null)
            {
                CreateHandModel();

                MeshFilter mf = heldItemModel.GetComponent<MeshFilter>();
                if (ItemVisuals.IsTool(currentHeldBlock))
                {
                    heldItemMesh = ItemVisuals.CreateToolMesh(currentHeldBlock);
                    mf.sharedMesh = heldItemMesh;
                }
                else if (mf != null && mf.mesh != null)
                {
                    Mesh m = mf.mesh;
                    heldItemMesh = m;

                    // --- 1. Vertex Colors ---
                    Color[] colors = new Color[m.vertices.Length];
                    Color c = currentHeldBlock.tintWithBlockColor ? currentHeldBlock.blockColor : Color.white;
                    if (c.a == 0) c.a = 1f;
                    for (int i = 0; i < colors.Length; i++) colors[i] = c;
                    m.colors = colors;

                    // --- 2. UV Mapping (Fixes the Atlas Issue) ---
                    Vector2[] uvs = m.uv;
                    Vector3[] normals = m.normals;
                    Vector3[] vertices = m.vertices;
                    float uvSz = BlockManager.Instance != null ? 1f / BlockManager.Instance.atlasGridSize : 1f;

                    for (int i = 0; i < uvs.Length; i++)
                    {
                        Vector3 norm = new Vector3(Mathf.Round(normals[i].x), Mathf.Round(normals[i].y),
                            Mathf.Round(normals[i].z));
                        Vector2 gridUV = currentHeldBlock.GetUV(norm);
                        Vector2 atlasUV = new Vector2(gridUV.x * uvSz, gridUV.y * uvSz);

                        Vector2 localUV = ItemVisuals.FaceUV(currentHeldBlock, norm, vertices[i] + Vector3.one * 0.5f);
                        uvs[i] = atlasUV + localUV * uvSz;
                    }

                    m.uv = uvs;
                }

                MeshRenderer rend = heldItemModel.GetComponent<MeshRenderer>();
                Material mat;

                if (ItemVisuals.IsTool(currentHeldBlock))
                {
                    mat = ItemVisuals.CreateToolMaterial(currentHeldBlock);
                }
                else if (currentHeldBlock.blockMaterial != null)
                {
                    mat = new Material(currentHeldBlock.blockMaterial);
                }
                else if (currentHeldBlock.isTransparent && BlockManager.Instance != null &&
                         BlockManager.Instance.transparentMaterial != null)
                {
                    mat = new Material(BlockManager.Instance.transparentMaterial);
                }
                else if (BlockManager.Instance != null && BlockManager.Instance.worldMaterial != null)
                {
                    mat = new Material(BlockManager.Instance.worldMaterial);
                }
                else
                {
                    Shader urpShader = Shader.Find("Universal Render Pipeline/Lit");
                    mat = urpShader != null ? new Material(urpShader) : new Material(Shader.Find("Standard"));
                }

                Color matColor = currentHeldBlock.tintWithBlockColor ? currentHeldBlock.blockColor : Color.white;
                if (matColor.a == 0) matColor.a = 1f;
                if (mat != null && mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", matColor);
                if (mat != null && mat.HasProperty("_Color")) mat.SetColor("_Color", matColor);

                heldItemMaterial = mat;
                rend.sharedMaterial = mat;
            }
        }

        if (heldItemModel != null)
        {
            bool isInteracting = (Input.GetMouseButton(0) || (!showingFist && Input.GetMouseButton(1))) &&
                                 !IsInputLocked && !movement.InputLocked && SimulationClock.Instance != null &&
                                 SimulationClock.Instance.GetCurrentSpeed() != SimulationClock.Speed.Paused;
            swingIntensity = Mathf.Lerp(swingIntensity, isInteracting ? 1f : 0f, Time.deltaTime * 15f);

            float swingAnim = Mathf.Sin(Time.time * 15f) * swingIntensity;
            float breathe = Mathf.Sin(Time.time * 2f) * 0.02f;

            heldItemModel.transform.localPosition = handOffset + new Vector3(
                0f,
                breathe - Mathf.Abs(swingAnim) * 0.15f,
                swingAnim * 0.3f
            );

            bool isTool = ItemVisuals.IsTool(currentHeldBlock);

            if (showingFist)
            {
                heldItemModel.transform.localRotation = Quaternion.Euler(swingAnim * -25f, -15f, 8f);
                heldItemModel.transform.localScale = new Vector3(0.18f, 0.18f, 0.35f);
            }
            else if (isTool)
            {
                heldItemModel.transform.localRotation = Quaternion.Euler(swingAnim * -70f, 70f, -30f);
                heldItemModel.transform.localScale = Vector3.one * 0.4f;
            }
            else
            {
                // Normal 3D Block rendering
                heldItemModel.transform.localRotation = Quaternion.Euler(swingAnim * -50f, -20f, 0f);
                heldItemModel.transform.localScale = new Vector3(0.25f, 0.25f, 0.25f);
            }
        }
    }

    private void CreateHandModel()
    {
        heldItemModel = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Collider collider = heldItemModel.GetComponent<Collider>();
        collider.enabled = false;
        Destroy(collider);
        heldItemModel.transform.SetParent(mainCamera.transform, false);
        heldItemModel.layer = 2;
    }

    private void ClearHandModel()
    {
        if (heldItemModel != null)
        {
            heldItemModel.SetActive(false);
            Destroy(heldItemModel);
        }

        if (heldItemMaterial != null) Destroy(heldItemMaterial);
        if (heldItemMesh != null) Destroy(heldItemMesh);
        heldItemModel = null;
        heldItemMaterial = null;
        heldItemMesh = null;
    }

    public void AddItem(BlockData block, int amount, int incomingDurability = 0)
        => StoreItem(block, amount, incomingDurability);

    public int StoreItem(BlockData block, int amount, int incomingDurability = 0)
    {
        if (block == null || amount <= 0) return amount;

        for (int i = 35; i >= 0; i--)
        {
            if (!inventory[i].IsEmpty && inventory[i].block == block && inventory[i].count < inventory[i].MaxStack)
            {
                int space = inventory[i].MaxStack - inventory[i].count;
                int transfer = Mathf.Min(space, amount);
                inventory[i].count += transfer;
                amount -= transfer;
                if (amount <= 0) return 0;
            }
        }

        for (int i = 27; i < 36; i++)
        {
            if (inventory[i].IsEmpty)
            {
                int transfer = Mathf.Min(block.maxToolUses > 0 ? 1 : 64, amount);
                inventory[i].block = block;
                inventory[i].count = transfer;
                inventory[i].durability = incomingDurability > 0 ? incomingDurability : block.maxToolUses;
                amount -= transfer;
                if (amount <= 0) return 0;
            }
        }

        for (int i = 0; i < 27; i++)
        {
            if (inventory[i].IsEmpty)
            {
                int transfer = Mathf.Min(block.maxToolUses > 0 ? 1 : 64, amount);
                inventory[i].block = block;
                inventory[i].count = transfer;
                inventory[i].durability = incomingDurability > 0 ? incomingDurability : block.maxToolUses;
                amount -= transfer;
                if (amount <= 0) return 0;
            }
        }

        return amount;
    }

    void CreateHighlightCursor()
    {
        highlightCursor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        highlightCursor.name = "BlockHighlight";
        Destroy(highlightCursor.GetComponent<Collider>());
        highlightRenderer = highlightCursor.GetComponent<MeshRenderer>();
        Material mat = new Material(Shader.Find("Sprites/Default"));
        mat.color = new Color(1f, 1f, 1f, 0.4f);
        highlightRenderer.material = mat;
        highlightCursor.transform.localScale = Vector3.one * 1.01f;
    }

    internal static Vector3Int GetPlacementCell(Vector3 hitPoint, Vector3 hitNormal)
    {
        return Vector3Int.FloorToInt(hitPoint - hitNormal * 0.001f) + Vector3Int.RoundToInt(hitNormal);
    }

    private Ray GetInteractionRay() => activeMode is Mode_Commander
        ? mainCamera.ScreenPointToRay(Input.mousePosition)
        : new Ray(mainCamera.transform.position, mainCamera.transform.forward);

    void UpdateHighlightPosition()
    {
        if (highlightCursor == null) return;
        if (activeMode is Mode_Commander commander &&
            (showMenu || commander.IsLookingAround || commander.IsPointerOverPanels()))
        {
            highlightCursor.SetActive(false);
            return;
        }

        Ray ray = GetInteractionRay();

        if (Physics.Raycast(ray, out RaycastHit hit, interactionRange, interactionMask))
        {
            Vector3 target = hit.point - (hit.normal * 0.05f);
            highlightCursor.transform.position = new Vector3(Mathf.FloorToInt(target.x) + 0.5f,
                Mathf.FloorToInt(target.y) + 0.5f, Mathf.FloorToInt(target.z) + 0.5f);
            highlightCursor.transform.rotation = Quaternion.identity;
            if (!highlightCursor.activeSelf) highlightCursor.SetActive(true);
        }
        else if (highlightCursor.activeSelf) highlightCursor.SetActive(false);
    }

    void OnGUI()
    {
        if (WorldSession.CapturingThumbnail) return;
        GUISkin previousSkin = GUI.skin;
        try
        {
            GUI.skin = PixelUITheme.Skin;
            DrawGameUI();
        }
        finally
        {
            GUI.skin = previousSkin;
        }
    }

    private void DrawGameUI()
    {
        if (world != null && world.IsPlayerSpawnPending)
        {
            Color oldColor = GUI.color;
            GUI.color = Color.black;
            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = oldColor;
            GUI.Box(new Rect((Screen.width - 300) * 0.5f, (Screen.height - 70) * 0.5f, 300, 70),
                world.IsInitialLightingPending
                    ? "Loading world: lighting terrain..."
                    : "Loading world: preparing terrain...");
            return;
        }

        if (pauseOpen)
        {
            DrawWorldPauseMenu();
            return;
        }

        if (showMenu)
        {
            GUI.Box(new Rect(10, 10, 160, 20 + (modes.Count * 40)), "SELECT MODE");
            for (int i = 0; i < modes.Count; i++)
            {
                if (GUI.Button(new Rect(20, 35 + (i * 40), 140, 30), modes[i].ModeName))
                {
                    SwitchMode(modes[i]);
                    showMenu = false;
                    movement.InputLocked = false;
                    UpdateModeCursor();
                }
            }
        }

        if (!showMenu && activeMode != null) activeMode.OnGUI();
    }

    private void DrawWorldPauseMenu()
    {
        Color oldColor = GUI.color;
        GUI.color = new Color(0f, 0f, 0f, 0.72f);
        GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Texture2D.whiteTexture);
        GUI.color = oldColor;
        float width = Mathf.Min(380, Screen.width - 20);
        var panel = new Rect((Screen.width - width) / 2f, (Screen.height - 330) / 2f, width, 330);
        GUI.Box(panel, "WORLD PAUSED");
        GUILayout.BeginArea(new Rect(panel.x + 14, panel.y + 32, panel.width - 28, panel.height - 44));
        if (pendingWorldAction == WorldAction.None)
        {
            if (GUILayout.Button("Resume", GUILayout.Height(28))) SetPauseOpen(false);
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && world != null;
            if (GUILayout.Button("Save World", GUILayout.Height(28)))
                pauseMessage = world.TrySaveWorld(out string message) ? "World and colony saved." : message;
            GUI.enabled = enabled && world != null && world.HasWorldSave;
            if (GUILayout.Button("Load Saved World")) pendingWorldAction = WorldAction.Load;
            GUI.enabled = enabled && world != null;
            if (GUILayout.Button("Reset World (same seed)")) pendingWorldAction = WorldAction.Reset;
            if (GUILayout.Button("Regenerate World (new seed)")) pendingWorldAction = WorldAction.Regenerate;
            if (GUILayout.Button("Save and Quit to Title", GUILayout.Height(28)))
            {
                if (!world.TryReturnToTitle(out string message)) pauseMessage = message;
            }

            GUI.enabled = enabled;
            GUILayout.Label("Saves terrain, pawns, items, zones, and orders.");
            if (!string.IsNullOrEmpty(pauseMessage)) GUILayout.Label(pauseMessage);
        }
        else
        {
            GUILayout.Label(
                "Replace the current world? Unsaved terrain changes and current colony state will be lost.");
            if (GUILayout.Button("Cancel")) pendingWorldAction = WorldAction.None;
            if (GUILayout.Button("Confirm")) ApplyWorldAction();
        }

        GUILayout.EndArea();
    }

    private void ApplyWorldAction()
    {
        WorldAction action = pendingWorldAction;
        pendingWorldAction = WorldAction.None;
        if (action == WorldAction.None) return;
        if (action == WorldAction.Load && !world.HasWorldSave)
        {
            pauseMessage = "The saved world no longer exists.";
            return;
        }

        SetPauseOpen(false);
        movement.InputLocked = false;
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
        world.ReloadScene(action == WorldAction.Load, action == WorldAction.Regenerate);
    }
}