using UnityEngine;
using System.Collections.Generic;

public class CreativeInventory : MonoBehaviour
{
    public GameModeController gameController;
    public int iconSize = 48;
    public int padding = 4;

    public bool IsOpen { get; private set; }
    private Vector2 scrollPosition;
    private readonly List<BlockData> items = new List<BlockData>();
    private readonly List<BlockData> filteredItems = new List<BlockData>();
    private string appliedSearch;
    private string search = "";
    private BlockData draggedItem;
    private GUIStyle centeredText;
    private bool searchFocused;

    void Start()
    {
        if (gameController == null) gameController = GetComponent<GameModeController>();
    }

    void Update()
    {
        if (gameController == null) return;
        if (!(gameController.ActiveMode is Mode_Builder builder))
        {
            if (IsOpen) CloseInventory();
            return;
        }
        if (CommandConsole.IsOpen || gameController.IsInputLocked) return;
        if (!builder.SettingsOpen && (Input.GetKeyDown(KeyCode.Tab) ||
            (!searchFocused && Input.GetKeyDown(KeyCode.E))))
        {
            if (IsOpen) CloseInventory();
            else OpenInventory();
        }
    }

    private void OpenInventory()
    {
        items.Clear();
        if (BlockManager.Instance != null)
            items.AddRange(BlockManager.Instance.loadedBlocks);
        appliedSearch = null;
        IsOpen = true;
        searchFocused = false;
        scrollPosition = Vector2.zero;
        Cursor.visible = true;
        Cursor.lockState = CursorLockMode.None;
        gameController.movement.InputLocked = true;
    }

    public void CloseInventory()
    {
        if (!IsOpen) return;
        IsOpen = false;
        searchFocused = false;
        draggedItem = null;
        if (gameController == null || gameController.IsInputLocked) return;
        bool commander = gameController.ActiveMode is Mode_Commander;
        Cursor.visible = commander;
        Cursor.lockState = commander ? CursorLockMode.None : CursorLockMode.Locked;
        gameController.movement.InputLocked = false;
    }

    internal void AssignHotbar(BlockData item, int index)
    {
        if (!(gameController.ActiveMode is Mode_Builder) || item == null || index < 0 || index >= 9) return;
        var slot = gameController.inventory[27 + index];
        slot.block = item;
        slot.count = item.maxToolUses > 0 ? 1 : 64;
        slot.durability = item.maxToolUses;
    }

    void OnGUI()
    {
        if (gameController == null || !(gameController.ActiveMode is Mode_Builder builder) ||
            gameController.IsInputLocked || CommandConsole.IsOpen) return;
        GUISkin previousSkin = GUI.skin;
        try
        {
            GUI.skin = PixelUITheme.Skin;
            DrawInventory(builder);
        }
        finally { GUI.skin = previousSkin; }
    }

    private void DrawInventory(Mode_Builder builder)
    {
        centeredText ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true };
        float size = Mathf.Clamp(iconSize, 24, 64);
        float gap = Mathf.Max(2, padding);
        float hotbarSize = Mathf.Min(size, Mathf.Max(16f, (Screen.width - 40f) / 9f - gap));
        float hotbarWidth = 9 * (hotbarSize + gap) - gap;
        float hotbarX = (Screen.width - hotbarWidth) * 0.5f;
        float hotbarY = Screen.height - hotbarSize - 20;
        string hovered = null;
        if (IsOpen)
        {
            float width = Mathf.Min(1000f, Screen.width - 24f);
            float top = 48f;
            float height = Mathf.Max(80f, hotbarY - top - 42f);
            Rect panel = new Rect((Screen.width - width) * 0.5f, top, width, height);
            GUI.Box(panel, "CREATIVE INVENTORY - unlimited items");
            GUI.Label(new Rect(panel.x + 12, panel.y + 27, 55, 24), "Search:");
            GUI.SetNextControlName("CreativeSearch");
            search = GUI.TextField(new Rect(panel.x + 70, panel.y + 27, panel.width - 154, 24), search);
            searchFocused = GUI.GetNameOfFocusedControl() == "CreativeSearch";
            if (GUI.Button(new Rect(panel.xMax - 76, panel.y + 27, 64, 24), "Close")) CloseInventory();
            Rect view = new Rect(panel.x + 12, panel.y + 60, panel.width - 24, Mathf.Max(1, panel.height - 94));
            int columns = Mathf.Max(1, Mathf.FloorToInt((view.width - 20) / (size + gap)));
            if (appliedSearch != search)
            {
                scrollPosition = Vector2.zero;
                filteredItems.Clear();
                foreach (BlockData item in items)
                    if (Matches(item)) filteredItems.Add(item);
                appliedSearch = search;
            }
            int count = filteredItems.Count;
            int rows = Mathf.CeilToInt((float)count / columns);
            bool pointerInView = view.Contains(Event.current.mousePosition);
            scrollPosition = GUI.BeginScrollView(view, scrollPosition,
                new Rect(0, 0, Mathf.Max(1, view.width - 20), rows * (size + gap)));
            int first = Mathf.Max(0, Mathf.FloorToInt(scrollPosition.y / (size + gap)) * columns);
            int last = Mathf.Min(count, first + (Mathf.CeilToInt(view.height / (size + gap)) + 1) * columns);
            for (int index = first; index < last; index++)
            {
                BlockData item = filteredItems[index];
                Rect cell = new Rect(index % columns * (size + gap), index / columns * (size + gap), size, size);
                Mode_Survival.DrawInventorySlot(cell, item, 1, item.maxToolUses, false);
                if (pointerInView && cell.Contains(Event.current.mousePosition))
                {
                    hovered = item.blockName;
                    Event input = Event.current;
                    if (input.type == EventType.MouseDown && input.button == 0)
                    {
                        draggedItem = item;
                        AssignHotbar(item, gameController.currentSlotIndex);
                        input.Use();
                    }
                    if (input.type == EventType.KeyDown && input.keyCode >= KeyCode.Alpha1 && input.keyCode <= KeyCode.Alpha9)
                    {
                        AssignHotbar(item, input.keyCode - KeyCode.Alpha1);
                        input.Use();
                    }
                }
            }
            GUI.EndScrollView();
            GUI.Label(new Rect(panel.x + 12, panel.yMax - 29, panel.width - 24, 25),
                "Click: equip  |  Drag to hotbar / hover + 1-9: assign  |  Right-click hotbar: clear");
        }

        if (!builder.SettingsOpen)
        {
            GUI.Box(new Rect(hotbarX - 10, hotbarY - 10, hotbarWidth + 20, hotbarSize + 20), "");
            for (int i = 0; i < 9; i++)
            {
                var slot = gameController.inventory[27 + i];
                Rect cell = new Rect(hotbarX + i * (hotbarSize + gap), hotbarY, hotbarSize, hotbarSize);
                Mode_Survival.DrawInventorySlot(cell, slot.block, slot.IsEmpty ? 0 : 1, slot.durability,
                    i == gameController.currentSlotIndex);
                GUI.Label(new Rect(cell.x + 3, cell.y + 1, 18, 18), (i + 1).ToString());
                if (!slot.IsEmpty) GUI.Label(new Rect(cell.x, cell.yMax - 20, cell.width, 20), "Inf", centeredText);
                if (!IsOpen || !cell.Contains(Event.current.mousePosition)) continue;
                hovered = slot.block != null ? slot.block.blockName : "Empty";
                Event input = Event.current;
                if (input.type == EventType.MouseUp && input.button == 0 && draggedItem != null)
                {
                    AssignHotbar(draggedItem, i);
                    draggedItem = null;
                    input.Use();
                }
                else if (input.type == EventType.MouseDown)
                {
                    if (input.button == 1) slot.Clear();
                    else if (input.button == 0) gameController.currentSlotIndex = i;
                    input.Use();
                }
            }
            BlockData held = gameController.HeldSlot?.block;
            GUI.Label(new Rect(hotbarX, hotbarY - 30, hotbarWidth, 24),
                held != null ? held.blockName + (held.CanPlace ? "" : " (not placeable)") :
                    "Choose an item with E / Tab", centeredText);
        }
        if (Event.current.type == EventType.MouseUp) draggedItem = null;
        if (!string.IsNullOrEmpty(hovered))
        {
            Vector2 mouse = Event.current.mousePosition;
            GUI.Box(new Rect(Mathf.Clamp(mouse.x + 14, 0, Mathf.Max(0, Screen.width - 230)),
                Mathf.Min(mouse.y + 18, Screen.height - 30), 230, 28), hovered);
        }
    }

    private bool Matches(BlockData item) => item != null &&
        (string.IsNullOrEmpty(search) || (item.blockName ?? item.name)
            .IndexOf(search, System.StringComparison.OrdinalIgnoreCase) >= 0);
}
