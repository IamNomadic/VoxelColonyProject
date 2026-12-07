using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

public partial class Mode_Commander
{
    private enum ManagementTab { Inventory, Zones, Orders, Pawn, Craft, Work }
    private static readonly string[] managementTabs = { "Inventory", "Zones", "Orders", "Pawn settings", "Craft", "Work" };
    private static readonly string[] orderPriorityOptions = { "1", "2", "3", "4" };
    private readonly List<PawnZone> colonyZones = new List<PawnZone>();
    private readonly List<ColonyWorkOrder> colonyOrders = new List<ColonyWorkOrder>();
    private readonly Dictionary<object, Dictionary<Chunk, (int revision, bool edgesOnly, Mesh mesh)>> areaTintMeshes =
        new Dictionary<object, Dictionary<Chunk, (int revision, bool edgesOnly, Mesh mesh)>>();
    private readonly List<Chunk> unloadedZoneChunks = new List<Chunk>();
    private PawnZone selectedZone;
    private ColonyWorkOrder selectedOrder;
    private ManagementTab managementTab = ManagementTab.Zones;
    private Vector2 designationScroll;
    private Vector2 detailScroll;
    private bool showZones = true;
    private bool showOrders = true;
    private bool showZoneVisuals;
    private bool zoneNameFocused;
    private int nextZoneNumber;
    private int nextOrderNumber;
    private Material zoneMaterial;
    private bool zoneTintShaderUnavailable;
    private MaterialPropertyBlock zoneProperties;
    private Mesh areaVolumeMesh;
    private static readonly int tintColorId = Shader.PropertyToID("_Color");

    public void CaptureDesignations(ColonySave save, Dictionary<PawnZone, int> zones, Dictionary<ColonyWorkOrder, int> orders)
    {
        RemoveCompletedDesignations();
        foreach (var zone in colonyZones) save.CaptureZone(zone, zones);
        foreach (var order in colonyOrders)
        {
            int id = orders.Count + 1;
            orders.Add(order, id);
            save.orders.Add(order.CaptureState(id));
        }
    }

    public void RestoreDesignations(IEnumerable<PawnZone> zones, IEnumerable<ColonyWorkOrder> orders)
    {
        colonyZones.AddRange(zones);
        if (ctrl.world != null)
            foreach (var zone in colonyZones) ctrl.world.RegisterHuntingZone(zone);
        colonyOrders.AddRange(orders);
        nextZoneNumber = Mathf.Max(nextZoneNumber, colonyZones.Count);
        nextOrderNumber = Mathf.Max(nextOrderNumber, colonyOrders.Count);
        RemoveCompletedDesignations();
    }

    internal void RemoveCompletedDesignations()
    {
        float now = SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime : Time.time;
        for (int i = colonyOrders.Count - 1; i >= 0; i--)
        {
            var order = colonyOrders[i];
            order.RefreshCompletion(now);
            if (!order.IsComplete && !order.IsCancelled) continue;
            order.Cancel();
            RemoveAreaTintMeshes(order);
            colonyOrders.RemoveAt(i);
            if (selectedOrder == order)
            {
                selectedOrder = null;
                draggingAreaFace = selectedAreaFace = -1;
            }
        }
        for (int i = colonyZones.Count - 1; i >= 0; i--)
        {
            var zone = colonyZones[i];
            if (!zone.IsDeleted && !zone.IsTreeWorkComplete(ctrl.world, now)) continue;
            RemoveZoneAssignments(zone);
            RemoveAreaTintMeshes(zone);
            colonyZones.RemoveAt(i);
            if (selectedZone == zone)
            {
                selectedZone = null;
                draggingAreaFace = selectedAreaFace = -1;
                SetZoneNameFocus(false);
            }
        }
    }
    private const int MaxDesignationCells = 16384;
    private const string ZoneNameControl = "CommanderZoneName";

    private bool IsEditingZoneName()
        => currentState == CommanderState.Menu && zoneNameFocused;

    private void SetZoneNameFocus(bool focused)
    {
        zoneNameFocused = focused;
        ctrl.movement.TextInputFocused = focused;
    }

    private void OpenManagement(ManagementTab tab)
    {
        showCraftStation = false;
        if (tab == ManagementTab.Zones) showZoneVisuals = false;
        if (tab == ManagementTab.Craft)
        {
            selectedCraftRecipe = null;
            craftScroll = Vector2.zero;
        }
        draggingAreaFace = -1;
        managementTab = tab;
        SetZoneNameFocus(false);
        designationScroll = detailScroll = Vector2.zero;
        targetingZone = false;
        currentState = CommanderState.Menu;
    }

    private bool IsAreaWithinLimit(bool footprintOnly)
    {
        if (DesignationCellCount(orderGridStart, orderGridEnd, footprintOnly) <= MaxDesignationCells) return true;
        ShowOrderMessage($"Select a smaller area (maximum {MaxDesignationCells:N0} cells).");
        return false;
    }

    private static long DesignationCellCount(Vector3Int min, Vector3Int max, bool footprintOnly)
    {
        long x = (long)max.x - min.x + 1;
        long y = footprintOnly ? 1 : (long)max.y - min.y + 1;
        long z = (long)max.z - min.z + 1;
        if (x > MaxDesignationCells || y > MaxDesignationCells || z > MaxDesignationCells)
            return long.MaxValue;
        return x * y * z;
    }

    private void FinishAreaTargeting()
    {
        var min = Vector3Int.Min(orderGridStart, orderGridEnd);
        orderGridEnd = Vector3Int.Max(orderGridStart, orderGridEnd);
        orderGridStart = min;
        if (targetingZone) CreateZone();
        else DispatchAreaOrder();
    }

    private Rect ManagementRect => managementTab == ManagementTab.Inventory
        ? GetInventoryRect(Screen.width, RosterRect, CommandBarRect, roster.Count)
        : managementTab == ManagementTab.Work
        ? GetWorkPrioritiesRect(Screen.width, RosterRect, ManagementBarRect)
        : GetManagementRect(Screen.width, RosterRect, ManagementBarRect);
    private float DesignationListHeight => Mathf.Min(90f, ManagementRect.height * 0.25f);

    private static Rect GetManagementRect(float screenWidth, Rect roster, Rect bar)
    {
        float width = Mathf.Clamp((screenWidth - 2f * PanelMargin) * 0.62f, 0f, 420f);
        Rect panel = GetManagementSpace(screenWidth, roster, bar);
        panel.width = width;
        return panel;
    }

    private static Rect GetWorkPrioritiesRect(float screenWidth, Rect roster, Rect bar)
    {
        Rect panel = GetManagementSpace(screenWidth, roster, bar);
        panel.width = Mathf.Min(panel.width, 200f + workPriorityTypes.Length * WorkPriorityColumnWidth);
        panel.x = Mathf.Clamp(bar.center.x - panel.width * 0.5f, PanelMargin,
            Mathf.Max(PanelMargin, screenWidth - PanelMargin - panel.width));
        float bottom = panel.yMax;
        panel.height = Mathf.Min(panel.height, 500f);
        panel.y = bottom - panel.height;
        return panel;
    }

    private static Rect GetManagementSpace(float screenWidth, Rect roster, Rect bar)
    {
        float top = roster.yMax + 8f;
        return new Rect(PanelMargin, top, Mathf.Max(0f, screenWidth - 2f * PanelMargin),
            Mathf.Max(0f, bar.yMin - 8f - top));
    }

    private void CreateZone()
    {
        if (!IsAreaWithinLimit(true)) return;
        var zone = new PawnZone(zoneKind, orderGridStart, orderGridEnd);
        zone.Name += $" #{++nextZoneNumber}";
        colonyZones.Add(zone);
        ctrl.world.RegisterHuntingZone(zone);
        if (zone.kind == PawnZoneKind.Hunting || zone.kind == PawnZoneKind.ChopTrees || zone.kind == PawnZoneKind.Grow)
            foreach (var pawn in selectedPawns)
                if (CanWork(pawn)) pawn.AddZone(zone);
        selectedZone = zone;
        selectedOrder = null;
        selectedAreaFace = -1;
        OpenManagement(ManagementTab.Zones);
        ShowOrderMessage($"{zone.Name} created. Drag a face handle to resize.");
    }

    internal void DrawZoneTints()
    {
        if (zoneTintShaderUnavailable || ctrl.world == null || ctrl.mainCamera == null) return;
        if (showZones)
            foreach (var zone in colonyZones)
                if (zone.ShowTint) DrawSurfaceTint(zone, zone.Name, zone.min, zone.max, true, zone.Tint, zone.TintEdgesOnly);
        if (!showOrders) return;
        foreach (var order in colonyOrders)
        {
            if (order.IsCancelled || !order.ShowTint) continue;
            Color tint = order.IsComplete ? Color.gray : GetJobColor(order.Kind);
            if (order.Kind == JobDef.Mine && !order.IsComplete)
            {
                tint.a = 0.38f;
                DrawSurfaceTint(order, order.Name, order.Min, order.Max, false, tint);
            }
            else
            {
                RemoveAreaTintMeshes(order);
                tint.a = order.IsComplete ? 0.09f : 0.17f;
                DrawVolumeTint(AreaBounds(order.Min, order.Max), tint);
            }
        }
    }

    private bool PrepareAreaTint(Color tint)
    {
        if (zoneTintShaderUnavailable) return false;
        if (zoneMaterial == null)
        {
            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null)
            {
                zoneTintShaderUnavailable = true;
                Debug.LogWarning("Area tint shader is unavailable.");
                ShowOrderMessage("Area tint shader is unavailable.");
                return false;
            }
            zoneMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            zoneProperties = new MaterialPropertyBlock();
        }
        zoneProperties.SetColor(tintColorId, tint);
        return true;
    }

    private void DrawSurfaceTint(object area, string name, Vector3Int min, Vector3Int max, bool footprint, Color color,
        bool edgesOnly = false)
    {
        if (!PrepareAreaTint(color)) return;
        if (!areaTintMeshes.TryGetValue(area, out var meshes))
            areaTintMeshes.Add(area, meshes = new Dictionary<Chunk, (int revision, bool edgesOnly, Mesh mesh)>());
        foreach (var entry in meshes)
            if (entry.Key == null)
            {
                if (entry.Value.mesh != null) Object.Destroy(entry.Value.mesh);
                unloadedZoneChunks.Add(entry.Key);
            }
        foreach (Chunk chunk in unloadedZoneChunks) meshes.Remove(chunk);
        unloadedZoneChunks.Clear();
        foreach (Chunk chunk in ctrl.world.ActiveChunks)
        {
            if (chunk == null || chunk.MeshRevision == 0) continue;
            Vector3Int origin = chunk.chunkCoord * chunk.Size;
            if (max.x < origin.x || min.x >= origin.x + chunk.Size ||
                max.z < origin.z || min.z >= origin.z + chunk.Size) continue;
            if (!meshes.TryGetValue(chunk, out var tint) || tint.revision != chunk.MeshRevision || tint.edgesOnly != edgesOnly)
            {
                if (tint.mesh != null) Object.Destroy(tint.mesh);
                tint = (chunk.MeshRevision, edgesOnly, chunk.CreateAreaTintMesh(name, min, max, footprint, edgesOnly));
                meshes[chunk] = tint;
            }
            if (tint.mesh != null) DrawTintMesh(tint.mesh, chunk.transform.localToWorldMatrix);
        }
    }

    private void DrawVolumeTint(Bounds bounds, Color tint)
    {
        if (!PrepareAreaTint(tint)) return;
        if (areaVolumeMesh == null)
        {
            areaVolumeMesh = new Mesh { name = "Area tint volume", hideFlags = HideFlags.HideAndDontSave };
            areaVolumeMesh.vertices = new[]
            {
                Vector3.zero, Vector3.right, Vector3.right + Vector3.forward, Vector3.forward,
                Vector3.up, Vector3.up + Vector3.right, Vector3.one, Vector3.up + Vector3.forward
            };
            areaVolumeMesh.colors32 = new Color32[] { Color.white, Color.white, Color.white, Color.white,
                Color.white, Color.white, Color.white, Color.white };
            areaVolumeMesh.triangles = new[]
            {
                0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6, 0, 4, 5, 0, 5, 1,
                3, 2, 6, 3, 6, 7, 0, 3, 7, 0, 7, 4, 1, 5, 6, 1, 6, 2
            };
        }
        DrawTintMesh(areaVolumeMesh, Matrix4x4.TRS(bounds.min, Quaternion.identity, bounds.size));
    }

    private void DrawTintMesh(Mesh mesh, Matrix4x4 matrix)
        => Graphics.DrawMesh(mesh, matrix, zoneMaterial, 0, ctrl.mainCamera, 0, zoneProperties, ShadowCastingMode.Off, false);

    private void RemoveAreaTintMeshes(object area)
    {
        if (!areaTintMeshes.TryGetValue(area, out var meshes)) return;
        foreach (var tint in meshes.Values)
            if (tint.mesh != null) Object.Destroy(tint.mesh);
        areaTintMeshes.Remove(area);
    }

    public void DisposeDesignations()
    {
        foreach (var order in colonyOrders)
        {
            order.Cancel();
            RemoveAreaTintMeshes(order);
        }
        foreach (var zone in colonyZones)
        {
            RemoveZoneAssignments(zone);
            RemoveAreaTintMeshes(zone);
        }
        if (zoneMaterial != null) Object.Destroy(zoneMaterial);
        if (areaVolumeMesh != null) Object.Destroy(areaVolumeMesh);
        colonyZones.Clear();
        colonyOrders.Clear();
        selectedZone = null;
        selectedOrder = null;
        draggingAreaFace = selectedAreaFace = -1;
    }

    private void RemoveZoneAssignments(PawnZone zone)
    {
        if (ctrl.world != null) ctrl.world.RemoveHuntingZone(zone);
        zone.Delete();
        foreach (var pawn in Pawn.ActivePawns) pawn.SetZoneAssigned(zone, false);
    }

    private void DrawManagement()
    {
        if (managementTab == ManagementTab.Craft)
        {
            DrawCraftStation(true);
            return;
        }
        Rect panel = ManagementRect;
        if (panel.width <= 16f || panel.height <= 12f) return;
        Event input = Event.current;
        if (zoneNameFocused && (cameraLookCaptured ||
            (input.type == EventType.MouseDown && !panel.Contains(input.mousePosition)) ||
            (input.type == EventType.KeyDown && (input.keyCode == KeyCode.Return || input.keyCode == KeyCode.KeypadEnter))))
        {
            GUI.FocusControl(null);
            SetZoneNameFocus(false);
        }
        if (managementTab == ManagementTab.Inventory)
        {
            DrawPawnInventory(panel);
            return;
        }
        GUI.Box(panel, "");
        GUILayout.BeginArea(new Rect(panel.x + 8, panel.y + 6, panel.width - 16, panel.height - 12));
        switch (managementTab)
        {
            case ManagementTab.Zones: DrawZones(); break;
            case ManagementTab.Orders: DrawOrders(); break;
            case ManagementTab.Work: DrawWorkPriorities(); break;
            case ManagementTab.Pawn:
                detailScroll = GUILayout.BeginScrollView(detailScroll);
                DrawPawnSettings();
                GUILayout.EndScrollView();
                break;
        }
        SetZoneNameFocus(currentState == CommanderState.Menu &&
            (managementTab == ManagementTab.Zones || managementTab == ManagementTab.Orders) &&
            GUI.GetNameOfFocusedControl() == ZoneNameControl);
        GUILayout.EndArea();
    }

    private void DrawZones()
    {
        showZones = GUILayout.Toggle(showZones, "Show zone overlays");
        showOrders = GUILayout.Toggle(showOrders, "Show mining and placement overlays");
        designationScroll = GUILayout.BeginScrollView(designationScroll, GUILayout.Height(DesignationListHeight));
        foreach (var zone in colonyZones)
            if (GUILayout.Button($"{(zone == selectedZone ? "> " : "")}{zone.Name} ({zone.kind})"))
            {
                if (selectedZone != zone) showZoneVisuals = false;
                selectedZone = zone;
                selectedOrder = null;
                selectedAreaFace = -1;
                detailScroll = Vector2.zero;
            }
        foreach (var order in colonyOrders)
            DrawOrderListEntry(order);
        GUILayout.EndScrollView();
        if (selectedOrder != null)
        {
            DrawOrderDetails();
            return;
        }
        if (selectedZone == null)
        {
            GUILayout.Label("Draw a zone, then assign it to one or more pawns.");
            return;
        }
        var selected = selectedZone;
        Vector3Int size = selected.max - selected.min + Vector3Int.one;
        GUILayout.Label($"Outline: {size.x} x {size.y} x {size.z} (X/Y/Z). Drag faces to resize.");
        detailScroll = GUILayout.BeginScrollView(detailScroll);
        GUILayout.Label("Zone rules and surface tint apply at all heights; Y handles adjust the outline.");
        GUILayout.Label(selected.kind == PawnZoneKind.Home
            ? "Assigning this home replaces that pawn's current home."
            : selected.kind == PawnZoneKind.Allowed
                ? "Assigned pawns stay inside any of their allowed zones."
                : selected.kind == PawnZoneKind.Hunting
                    ? "Assigned hunters punch prey inside and collect the meat. Prey lose their zone mark when they leave."
                : selected.kind == PawnZoneKind.ChopTrees
                    ? "Assigned pawns harvest connected natural wood and leaves when any part is inside. Touching trees may be harvested together."
                : selected.kind == PawnZoneKind.Grow
                    ? "Assigned pawns till exposed dirt/grass by hand (faster with a hoe), collect seeds from grass, and plant the selected seeds from their inventories."
                : $"{selected.kind} zone");
        if (selected.kind == PawnZoneKind.Grow)
        {
            GUILayout.Label($"Crops selected: {selected.PlantSeeds.Count} (select any combination)");
            if (BlockManager.Instance != null)
                foreach (var seed in BlockManager.Instance.loadedBlocks)
                    if (seed.seedPlant != null)
                        selected.SetSeedSelected(seed, GUILayout.Toggle(selected.SelectsSeed(seed),
                            seed.seedPlant.blockName));
            GUILayout.Label("Available selected seeds are spread across the plot. No selection pauses growing.");
            selected.WaitForFullGrowth = GUILayout.Toggle(selected.WaitForFullGrowth,
                "Wait until the whole plot is mature before harvesting");
            GUILayout.Label(selected.WaitForFullGrowth
                ? "All usable growing tiles must be planted and mature. Pawns then harvest the batch and replant."
                : "Pawns harvest each crop as it matures and replant using recovered seeds.");
            GUILayout.Label("Harvests and seeds go into pawn inventories; overflow is dropped beside the crop.");
        }
        GUI.SetNextControlName(ZoneNameControl);
        selected.Name = GUILayout.TextField(selected.Name, 48);
        if (GUILayout.Button(showZoneVisuals ? "[-] Zone visuals" : "[+] Zone visuals"))
            showZoneVisuals = !showZoneVisuals;
        if (showZoneVisuals)
        {
            selected.ShowOutline = GUILayout.Toggle(selected.ShowOutline, "Show outline");
            selected.OutlineColor = DrawZoneColor(selected.OutlineColor, selected.ShowOutline, false);
            selected.ShowTint = GUILayout.Toggle(selected.ShowTint, "Show surface tint");
            if (!selected.ShowTint) RemoveAreaTintMeshes(selected);
            bool wasEnabled = GUI.enabled;
            GUI.enabled = wasEnabled && selected.ShowTint;
            selected.TintEdgesOnly = GUILayout.Toggle(selected.TintEdgesOnly, "Tint edge blocks only");
            GUI.enabled = wasEnabled;
            selected.Tint = DrawZoneColor(selected.Tint, selected.ShowTint, true);
        }
        GUILayout.Label(selected.kind == PawnZoneKind.Hunting ? "Assigned hunters" : "Assigned pawns");
        for (int i = 0; i < roster.Count; i += 2)
        {
            GUILayout.BeginHorizontal();
            for (int j = i; j < Mathf.Min(i + 2, roster.Count); j++)
            {
                Pawn pawn = roster[j];
                bool assigned = pawn.IsAssignedTo(selected);
                if (DrawPawnAssignmentButton(pawn, assigned, PawnLabel(pawn)))
                    pawn.SetZoneAssigned(selected, !assigned);
            }
            if (i + 1 >= roster.Count) GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
        bool remove = GUILayout.Button("Delete zone");
        GUILayout.EndScrollView();
        if (!remove) return;
        RemoveZoneAssignments(selected);
        RemoveAreaTintMeshes(selected);
        colonyZones.Remove(selected);
        selectedZone = null;
    }

    private static Color DrawZoneColor(Color color, bool enabled, bool showOpacity)
    {
        bool wasEnabled = GUI.enabled;
        GUI.enabled = wasEnabled && enabled;
        color.r = DrawTintSlider("Red", color.r);
        color.g = DrawTintSlider("Green", color.g);
        color.b = DrawTintSlider("Blue", color.b);
        if (showOpacity) color.a = DrawTintSlider("Opacity", color.a, 0.06f);
        GUI.enabled = wasEnabled;
        return color;
    }

    private static float DrawTintSlider(string label, float value, float min = 0f)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, GUILayout.Width(60));
        float result = GUILayout.HorizontalSlider(value, min, 1f);
        GUILayout.EndHorizontal();
        return result;
    }

    private void DrawOrders()
    {
        showOrders = GUILayout.Toggle(showOrders, "Show work areas");
        designationScroll = GUILayout.BeginScrollView(designationScroll, GUILayout.Height(DesignationListHeight));
        foreach (var order in colonyOrders)
            DrawOrderListEntry(order);
        GUILayout.EndScrollView();
        if (selectedOrder == null) { GUILayout.Label("Create a mine or place area in Zones, or use [M] / [B]."); return; }
        DrawOrderDetails();
    }

    private void DrawOrderListEntry(ColonyWorkOrder order)
    {
        string status = order.IsComplete ? "Done" : order.NeedsMaterial ? "Needs material"
            : order.WorkerCount == 0 ? "Unassigned" : $"{order.Remaining} left";
        if (!GUILayout.Button($"{(order == selectedOrder ? "> " : "")}{order.Name} ({order.Kind}, P{order.Priority}) | {status}")) return;
        selectedOrder = order;
        selectedZone = null;
        selectedAreaFace = -1;
        detailScroll = Vector2.zero;
    }

    private static bool DrawPawnAssignmentButton(Pawn pawn, bool assigned, string label)
    {
        Color background = GUI.backgroundColor;
        GUI.backgroundColor = Color.Lerp(Color.white, pawn.UiColor, 0.7f);
        bool clicked = GUILayout.Button($"{(assigned ? "[Assigned] " : "")}{label}", GUILayout.Height(30f));
        GUI.backgroundColor = background;
        return clicked;
    }

    private void DrawOrderDetails()
    {
        var selected = selectedOrder;
        Vector3Int size = selected.Max - selected.Min + Vector3Int.one;
        GUILayout.Label($"Area: {size.x} x {size.y} x {size.z} (X/Y/Z). Drag faces to resize.");
        detailScroll = GUILayout.BeginScrollView(detailScroll);
        GUI.SetNextControlName(ZoneNameControl);
        selected.Name = GUILayout.TextField(selected.Name, 48);
        GUILayout.Label("Order priority (1 is highest; compared within the same work type)");
        GUILayout.BeginHorizontal();
        for (int i = 0; i < orderPriorityOptions.Length; i++)
            if (GUILayout.Button(selected.Priority == i + 1 ? $"[{orderPriorityOptions[i]}]" : orderPriorityOptions[i],
                    PriorityStyle(i + 1), GUILayout.ExpandWidth(true)))
                selected.Priority = i + 1;
        GUILayout.EndHorizontal();
        selected.ShowOutline = GUILayout.Toggle(selected.ShowOutline, "Show outline");
        selected.ShowTint = GUILayout.Toggle(selected.ShowTint, "Show tint");
        if (!selected.ShowTint) RemoveAreaTintMeshes(selected);
        GUILayout.Label($"{selected.Name}: {selected.Total - selected.Remaining}/{selected.Total} complete");
        if (selected.NeedsMaterial)
        {
            GUILayout.Label("Choose a block in Inventory, then assign it here.");
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && selectedBlock != null;
            if (GUILayout.Button($"Assign material: {selectedBlock?.blockName ?? "None"}"))
            {
                if (selected.TryAssignMaterial(selectedBlock))
                    ShowOrderMessage($"{selectedBlock.blockName} assigned to {selected.Name}.");
                else ShowOrderMessage("This order cannot accept that material.");
            }
            GUI.enabled = enabled;
        }
        if (!selected.IsComplete)
        {
            GUILayout.Label("Workers (change assignments at any time)");
            if (selected.Material != null) GUILayout.Label("Builders use materials from their own inventory.");
            for (int i = 0; i < roster.Count; i += 2)
            {
                GUILayout.BeginHorizontal();
                for (int j = i; j < Mathf.Min(i + 2, roster.Count); j++)
                {
                    var pawn = roster[j];
                    var tracker = pawn.JobTracker;
                    if (tracker == null) continue;
                    bool assigned = selected.IsAssigned(tracker);
                    string label = PawnLabel(pawn);
                    if (selected.Material != null) label += $" ({pawn.CountItem(selected.Material)} materials)";
                    if (pawn.IsPossessed) label += " (possessed)";
                    if (DrawPawnAssignmentButton(pawn, assigned, label)) selected.SetWorker(tracker, !assigned);
                }
                if (i + 1 >= roster.Count) GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }
        }
        bool remove = GUILayout.Button(selected.IsComplete ? "Dismiss order" : "Cancel remaining work");
        GUILayout.EndScrollView();
        if (!remove) return;
        selected.Cancel();
        RemoveAreaTintMeshes(selected);
        colonyOrders.Remove(selected);
        selectedOrder = null;
    }
}
