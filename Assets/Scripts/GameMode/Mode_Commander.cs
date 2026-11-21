using UnityEngine;
using System.Collections.Generic;

public partial class Mode_Commander : IGameMode
{
    private const KeyCode MineOrderKey = KeyCode.M;
    private const KeyCode PlaceOrderKey = KeyCode.B;
    private const KeyCode MoveOrderKey = KeyCode.V;
    private static readonly string[] simulationSpeedLabels = { "Pause [J]", "1x [K]", "2x [L]" };
    private const float SelectionDragThreshold = 6f;
    private GameModeController ctrl;
    private bool cameraLookCaptured;
    private ManagementTab? requestedManagementTab;

    // Multi-Selection State
    private List<Pawn> selectedPawns = new List<Pawn>();

    // State Machine
    private enum CommanderState
    {
        Normal,
        Menu,
        Targeting
    }

    private CommanderState currentState = CommanderState.Normal;

    // Normal State - Box Selection
    private bool isDraggingSelect = false;
    private bool selectionDragStarted;
    private Vector3 mouseSelectStart;

    // Targeting State
    private JobDef pendingJobDef = JobDef.None;
    private bool isDraggingOrder = false;
    private Vector3Int orderGridStart;
    private Vector3Int orderGridEnd;
    private Pawn settingsPawn;
    private Pawn requestedFocusPawn;
    private PawnZoneKind zoneKind;
    private bool targetingZone;
    private Vector2 rosterScroll;
    private readonly List<Pawn> roster = new List<Pawn>();
    private static readonly string[] pickupOptions = { "Off", "Each block", "After order" };
    private bool hasTargetPreview = false;
    private Vector3Int targetPreviewStart;
    private Vector3Int targetPreviewEnd;
    private BlockData selectedBlock;
    private BlockData pendingBuildBlock;
    private Vector2 inventoryScroll;
    private Pawn inventoryDragPawn;
    private InventorySlot inventoryDragStack;
    private int inventoryDragSlot;
    private Vector2 inventoryDragStart;
    private bool inventoryDragging;
    private string orderMessage;
    private float orderMessageUntil;
    private bool showCraftStation;
    private Vector3Int craftStation;
    private Vector2 craftScroll;
    private CraftingRecipe[] craftRecipes;

    public string ModeName => "Commander";
    public bool HandlesEscape => currentState != CommanderState.Normal || isDraggingSelect || showCraftStation;
    public bool IsLookingAround => cameraLookCaptured;

    public Mode_Commander(GameModeController c)
    {
        ctrl = c;
    }

    public void SetupMovement(PlayerMovement move)
    {
        move.SetFlying(true);
        move.obeysSimulationClock = false;
    }

    public void OnEnter()
    {
        selectedPawns.Clear();
        currentState = CommanderState.Normal;
        isDraggingSelect = false;
        isDraggingOrder = false;
        hasTargetPreview = false;
        selectedBlock = null;
        pendingBuildBlock = null;
        orderMessage = null;
        inventoryScroll = Vector2.zero;
        rosterScroll = Vector2.zero;
        settingsPawn = null;
        requestedFocusPawn = null;
        requestedManagementTab = null;
        targetingZone = false;
        selectedAreaFace = -1;
        showCraftStation = false;
        RefreshRoster();
    }

    public void OnExit()
    {
        ClearInventoryDrag();
        ReleaseCameraLook();
        SetZoneNameFocus(false);
        selectedPawns.Clear();
        currentState = CommanderState.Normal;
        isDraggingSelect = false;
        isDraggingOrder = false;
        hasTargetPreview = false;
        targetingZone = false;
        draggingAreaFace = -1;
        showCraftStation = false;
    }

    public void OnUpdate(Ray ray)
    {
        if (showCraftStation && Input.GetKeyDown(KeyCode.Escape))
        {
            showCraftStation = false;
            return;
        }
        if (currentState != CommanderState.Menu || managementTab != ManagementTab.Inventory)
            ClearInventoryDrag();
        if (requestedFocusPawn != null)
        {
            Pawn pawn = requestedFocusPawn;
            requestedFocusPawn = null;
            if (CanWork(pawn) && (currentState == CommanderState.Normal || currentState == CommanderState.Menu))
            {
                requestedManagementTab = null;
                selectedPawns.Clear();
                selectedPawns.Add(pawn);
                settingsPawn = pawn;
                OpenManagement(ManagementTab.Pawn);
                if (!TryFocusPawn(pawn))
                    ShowOrderMessage($"Cannot focus {PawnLabel(pawn)} until its terrain is ready.");
                return;
            }
        }

        RecoverCameraIfOutsideLoadedTerrain();

        bool overPanels = IsPointerOverPanels();
        if (draggingAreaFace >= 0 && HandleAreaFaceInput(overPanels)) return;
        if (UpdateCameraLook(overPanels)) return;

        selectedPawns.RemoveAll(pawn => !CanWork(pawn));
        if (requestedManagementTab is ManagementTab tab)
        {
            requestedManagementTab = null;
            if (currentState == CommanderState.Menu && managementTab == tab)
                CloseMenuAndReturnToNormal();
            else if (currentState == CommanderState.Normal || currentState == CommanderState.Menu)
            {
                if (tab == ManagementTab.Pawn && selectedPawns.Count == 1) settingsPawn = selectedPawns[0];
                OpenManagement(tab);
            }
        }

        if (HandleAreaFaceInput(overPanels)) return;
        bool selectingPawns = (currentState == CommanderState.Normal || currentState == CommanderState.Menu) &&
                              HandlePawnSelection(overPanels);

        if (!selectingPawns && !isDraggingOrder && !targetingZone &&
            !IsEditingZoneName())
        {
            if (Input.GetKeyDown(MineOrderKey))
            {
                BeginAreaOrder(JobDef.Mine);
                return;
            }

            if (Input.GetKeyDown(PlaceOrderKey))
            {
                BeginAreaOrder(JobDef.Place);
                return;
            }

            if (Input.GetKeyDown(MoveOrderKey))
            {
                BeginMoveOrder();
                return;
            }
        }

        // 1. HIGHLIGHT SELECTED PAWNS
        foreach (var pawn in selectedPawns)
        {
            if (pawn != null && !pawn.IsPossessed)
            {
                Debug.DrawLine(pawn.transform.position, pawn.transform.position + Vector3.up * 1.5f, Color.cyan);
            }
        }

        if (selectingPawns) return;
        switch (currentState)
        {
            case CommanderState.Normal:
                HandleNormalState();
                break;
            case CommanderState.Menu:
                HandleMenuState();
                break;
            case CommanderState.Targeting:
                HandleTargetingState(ray, overPanels);
                break;
        }
    }

    private void RecoverCameraIfOutsideLoadedTerrain()
    {
        if (ctrl.world == null || ctrl.world.IsPlayerSpawnPending) return;
        Vector3 camera = ctrl.movement.CameraPosition;
        if (ctrl.world.IsCameraPositionReady(camera)) return;
        Pawn nearest = null;
        float best = float.PositiveInfinity;
        foreach (Pawn pawn in roster)
        {
            if (!TryGetFocusTarget(pawn, out Vector3 target)) continue;
            float distance = (target - camera).sqrMagnitude;
            if (distance >= best) continue;
            best = distance;
            nearest = pawn;
        }

        if (nearest != null) TryFocusPawn(nearest);
    }

    private bool TryGetFocusTarget(Pawn pawn, out Vector3 target)
    {
        target = default;
        if (!CanWork(pawn) || ctrl.world == null || ctrl.world.IsPlayerSpawnPending) return false;
        target = pawn.transform.position + Vector3.up * 0.7f;
        if (ctrl.world.IsCameraPositionReady(target)) return true;
        target = pawn.transform.position + Vector3.up * 0.05f;
        return ctrl.world.IsCameraPositionReady(target);
    }

    private bool TryFocusPawn(Pawn pawn)
    {
        if (!TryGetFocusTarget(pawn, out Vector3 target)) return false;
        Transform camera = ctrl.movement.externalCamera;
        Vector3 back = camera != null ? Vector3.Cross(Vector3.up, camera.right).normalized : Vector3.back;
        Vector3 position = target;
        float best = 0f;
        for (int i = 0; i < 4; i++)
        {
            Vector3 offset = back * 4f + Vector3.up * 3f;
            Vector3 direction = offset.normalized;
            float distance = offset.magnitude;
            if (Physics.SphereCast(target, 0.12f, direction, out RaycastHit hit, distance,
                    ctrl.movement.collisionMask, QueryTriggerInteraction.Ignore))
                distance = Mathf.Max(0f, hit.distance - 0.02f);
            Vector3 candidate = ctrl.world.ClipCameraMove(target, target + direction * distance);
            float score = (candidate - target).sqrMagnitude;
            if (score > best)
            {
                best = score;
                position = candidate;
            }

            if (best >= 24f) break;
            back = Vector3.Cross(back, Vector3.up);
        }

        if (best < 0.01f) return false;
        ctrl.movement.FocusCamera(position, Quaternion.LookRotation(target - position));
        return true;
    }

    public void CancelPointerInteraction()
    {
        ClearInventoryDrag();
        isDraggingSelect = false;
        draggingAreaFace = -1;
        ReleaseCameraLook();
    }

    private void ReleaseCameraLook()
    {
        if (!cameraLookCaptured) return;
        cameraLookCaptured = false;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    private bool UpdateCameraLook(bool overPanels)
    {
        if (cameraLookCaptured && (!Input.GetMouseButton(1) || !Application.isFocused ||
                                   Input.GetKeyDown(KeyCode.Escape) || !ctrl.movement.isActiveAndEnabled))
        {
            ReleaseCameraLook();
            return true;
        }

        if (!cameraLookCaptured && Application.isFocused && ctrl.movement.isActiveAndEnabled &&
            Input.GetMouseButtonDown(1) && !overPanels && !Input.GetMouseButton(0) &&
            !isDraggingSelect && !isDraggingOrder)
        {
            cameraLookCaptured = true;
            hasTargetPreview = false;
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
            return true;
        }

        if (cameraLookCaptured)
        {
            ctrl.movement.HandleLook();
            return true;
        }

        if (Application.isFocused && (Cursor.lockState != CursorLockMode.None || !Cursor.visible))
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        return false;
    }

    public bool IsPointerOverPanels()
    {
        Vector3 mouse = Input.mousePosition;
        var point = new Vector2(mouse.x, Screen.height - mouse.y);
        return RosterRect.Contains(point) || CommandBarRect.Contains(point) ||
               (showCraftStation && currentState == CommanderState.Normal &&
                GetManagementRect(Screen.width, RosterRect, CommandBarRect).Contains(point)) ||
               (currentState == CommanderState.Menu && ManagementRect.Contains(point));
    }

    // ==========================================
    // STATE 1: NORMAL (Select, Move, Possess)
    // ==========================================
    private void HandleNormalState()
    {
        if (Input.GetKeyDown(KeyCode.F) && selectedPawns.Count == 1)
        {
            if (selectedPawns[0].JobTracker.IsCraftingAtStation)
            {
                ShowOrderMessage("Cancel crafting before possessing this colonist.");
                return;
            }
            ctrl.PossessPawn(selectedPawns[0]);
            selectedPawns.Clear();
            return;
        }

        if (Input.GetKeyDown(KeyCode.G))
        {
            OpenManagement(managementTab);
            return;
        }
    }

    private bool HandlePawnSelection(bool overPanels)
    {
        if (Input.GetMouseButtonDown(0) && !overPanels)
        {
            isDraggingSelect = true;
            selectionDragStarted = false;
            mouseSelectStart = Input.mousePosition;
        }

        if (!isDraggingSelect) return false;
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            isDraggingSelect = false;
            return true;
        }

        Vector3 mouseEnd = Input.mousePosition;
        Rect selectionRect = GetScreenRect(mouseSelectStart, mouseEnd);
        selectionDragStarted |= selectionRect.width >= SelectionDragThreshold ||
                                selectionRect.height >= SelectionDragThreshold;
        if (Input.GetMouseButtonUp(0))
        {
            isDraggingSelect = false;
            if (selectionDragStarted) SelectPawnsInBox(selectionRect);
            else if (!overPanels) SelectWorldAtPointer(mouseEnd);
        }
        else if (!Input.GetMouseButton(0)) isDraggingSelect = false;

        return true;
    }

    private void BeginMoveOrder()
    {
        if (selectedPawns.Count == 0) return;
        SetZoneNameFocus(false);
        targetingZone = false;
        pendingJobDef = JobDef.Move;
        isDraggingSelect = isDraggingOrder = hasTargetPreview = false;
        currentState = CommanderState.Targeting;
    }

    private void IssueMoveOrder(RaycastHit hit)
    {
        if (selectedPawns.Count == 0) return;
        Vector3Int target = Vector3Int.FloorToInt(hit.point + (hit.normal * 0.05f));
        bool queueJob = Input.GetKey(KeyCode.LeftShift);
        List<Vector3Int> moveTargets = GetMoveTargets(target, selectedPawns.Count);
        int assigned = 0;
        foreach (Pawn pawn in selectedPawns)
        {
            int index = moveTargets.FindIndex(pawn.AllowsPathCell);
            if (index < 0) continue;
            if (!queueJob) pawn.JobTracker.ClearJobs();
            pawn.JobTracker.QueueJob(new Job(JobDef.Move, moveTargets[index]));
            moveTargets.RemoveAt(index);
            assigned++;
        }

        ShowOrderMessage($"Ordered {assigned}/{selectedPawns.Count} pawns to move.");
    }

    private List<Vector3Int> GetMoveTargets(Vector3Int center, int count)
    {
        List<Vector3Int> targets = new List<Vector3Int>();
        VoxelWorld world = selectedPawns[0].World;
        int radius = 0;

        var usableCounts = new int[selectedPawns.Count];
        while (radius <= count * 2)
        {
            List<Vector3Int> ring = new List<Vector3Int>();
            for (int x = -radius; x <= radius; x++)
            {
                for (int z = -radius; z <= radius; z++)
                {
                    if (Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)) != radius) continue;
                    ring.Add(center + new Vector3Int(x, 0, z));
                }
            }

            ring.Sort((a, b) =>
            {
                int distanceA = Mathf.Abs(a.x - center.x) + Mathf.Abs(a.z - center.z);
                int distanceB = Mathf.Abs(b.x - center.x) + Mathf.Abs(b.z - center.z);
                return distanceA.CompareTo(distanceB);
            });

            foreach (Vector3Int candidate in ring)
            {
                if (VoxelPathHelper.IsWalkable(world, candidate, checkPawns: false))
                {
                    targets.Add(candidate);
                    for (int i = 0; i < selectedPawns.Count; i++)
                        if (selectedPawns[i].AllowsPathCell(candidate))
                            usableCounts[i]++;
                }
            }

            if (System.Array.TrueForAll(usableCounts, usable => usable >= count)) break;
            radius++;
        }

        return targets;
    }

    private static bool IsSelectionShiftHeld => Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

    private void SelectWorldAtPointer(Vector3 mousePosition)
    {
        bool shiftHeld = IsSelectionShiftHeld;
        Ray ray = ctrl.mainCamera.ScreenPointToRay(mousePosition);
        bool hitWorld = Physics.Raycast(ray, out RaycastHit hit, ctrl.interactionRange);
        Pawn pawn = hitWorld ? hit.collider.GetComponentInParent<Pawn>() : null;
        if (pawn != null && !pawn.IsControllable)
        {
            if (selectedPawns.Count != 1 || !CanWork(selectedPawns[0]))
                ShowOrderMessage("Select one colonist, then click prey to mark it for hunting.");
            else
            {
                Pawn hunter = selectedPawns[0];
                bool cancel = pawn.ManualHunter == hunter;
                if (pawn.SetManualHunter(cancel ? null : hunter))
                    ShowOrderMessage(cancel ? $"Hunt cancelled for {pawn.DisplayName}."
                        : $"{PawnLabel(hunter)} will hunt {pawn.DisplayName}.");
            }
            return;
        }
        if (pawn == null && hitWorld && hit.collider.GetComponentInParent<Chunk>() != null)
        {
            Vector3Int cell = Vector3Int.FloorToInt(hit.point - hit.normal * 0.05f);
            BlockData block = ctrl.world.GetBlock(cell);
            if (block != null && block.craftingTier > 0)
            {
                if (currentState == CommanderState.Menu) CloseMenuAndReturnToNormal();
                craftStation = cell;
                craftRecipes = CraftingRecipe.LoadAll();
                craftScroll = Vector2.zero;
                showCraftStation = true;
                return;
            }
        }
        if (!CanWork(pawn) && TrySelectArea(ray, hitWorld, hit)) return;

        if (currentState == CommanderState.Menu)
        {
            if (managementTab == ManagementTab.Zones) selectedZone = null;
            if (managementTab == ManagementTab.Orders) selectedOrder = null;
        }
        selectedAreaFace = -1;
        SelectPawn(pawn, shiftHeld);
    }

    private void SelectPawn(Pawn pawn, bool additive)
    {
        if (!additive) selectedPawns.Clear();
        if (CanWork(pawn) && (!additive || !selectedPawns.Remove(pawn))) selectedPawns.Add(pawn);
    }

    private void SelectPawnsInBox(Rect selectionRect)
    {
        if (!IsSelectionShiftHeld) selectedPawns.Clear();
        Camera camera = ctrl.mainCamera;
        foreach (Pawn pawn in Pawn.ActivePawns)
        {
            if (!CanWork(pawn) || selectedPawns.Contains(pawn)) continue;

            Vector3 center = pawn.TryGetComponent(out Collider collider) && collider.enabled
                ? collider.bounds.center
                : pawn.transform.position;
            Vector3 screenPos = camera.WorldToScreenPoint(center);
            if (screenPos.z >= camera.nearClipPlane && screenPos.z <= camera.farClipPlane &&
                camera.pixelRect.Contains(new Vector2(screenPos.x, screenPos.y)) &&
                selectionRect.Contains(new Vector2(screenPos.x, Screen.height - screenPos.y)))
                selectedPawns.Add(pawn);
        }
    }

    // ==========================================
    // STATE 2: MENU
    // ==========================================
    private void HandleMenuState()
    {
        if (Input.GetKeyDown(KeyCode.Escape) ||
            (Input.GetKeyDown(KeyCode.G) && !IsEditingZoneName()))
        {
            CloseMenuAndReturnToNormal();
        }
    }

    private void CloseMenuAndReturnToNormal()
    {
        draggingAreaFace = selectedAreaFace = -1;
        currentState = CommanderState.Normal;
        SetZoneNameFocus(false);
    }

    private void BeginAreaOrder(JobDef job)
    {
        showCraftStation = false;
        SetZoneNameFocus(false);
        targetingZone = false;
        pendingJobDef = job;
        pendingBuildBlock = job == JobDef.Place ? selectedBlock : null;
        isDraggingSelect = false;
        isDraggingOrder = false;
        hasTargetPreview = false;
        currentState = CommanderState.Targeting;
    }

    // ==========================================
    // STATE 3: TARGETING AREA
    // ==========================================
    private void HandleTargetingState(Ray ray, bool overPanels)
    {
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            isDraggingOrder = false;
            hasTargetPreview = false;
            currentState = CommanderState.Normal;
            targetingZone = false;
            return;
        }

        bool hitValid = Physics.Raycast(ray, out RaycastHit hit, ctrl.interactionRange, ctrl.interactionMask) &&
                        !overPanels;
        hitValid = hitValid && hit.collider.GetComponentInParent<Chunk>() != null;
        if (!targetingZone && pendingJobDef == JobDef.Move)
        {
            if (hitValid && Input.GetMouseButtonDown(0))
            {
                IssueMoveOrder(hit);
                currentState = CommanderState.Normal;
            }

            return;
        }

        Vector3Int currentHoverGrid = Vector3Int.zero;

        if (hitValid)
        {
            currentHoverGrid = GetTargetGrid(hit, targetingZone ? JobDef.None : pendingJobDef);
            currentHoverGrid.y = Mathf.Clamp(currentHoverGrid.y, 0, Chunk.WORLD_HEIGHT - 1);
            targetPreviewStart = isDraggingOrder ? orderGridStart : currentHoverGrid;
            targetPreviewEnd = currentHoverGrid;
            hasTargetPreview = true;

            if (!isDraggingOrder)
            {
                DrawBoundingBox(currentHoverGrid, currentHoverGrid, GetTargetColor());
            }
        }

        if (Input.GetMouseButtonDown(0) && hitValid)
        {
            isDraggingOrder = true;
            orderGridStart = currentHoverGrid;
            orderGridEnd = currentHoverGrid;
        }

        if (isDraggingOrder && hitValid)
        {
            orderGridEnd = currentHoverGrid;
            DrawBoundingBox(orderGridStart, orderGridEnd, GetTargetColor());
        }

        if (!hitValid)
        {
            hasTargetPreview = false;
        }

        if (Input.GetMouseButtonUp(0) && isDraggingOrder)
        {
            isDraggingOrder = false;
            hasTargetPreview = false;
            if (hitValid) FinishAreaTargeting();
        }
    }

    private Color GetTargetColor() => targetingZone ? GetZoneColor(zoneKind) : GetJobColor(pendingJobDef);

    private static Color GetZoneColor(PawnZoneKind kind)
        => PawnZone.DefaultColor(kind);

    private void BeginZone(PawnZoneKind kind)
    {
        SetZoneNameFocus(false);
        zoneKind = kind;
        targetingZone = true;
        isDraggingOrder = false;
        isDraggingSelect = false;
        hasTargetPreview = false;
        currentState = CommanderState.Targeting;
    }

    private Vector3Int GetTargetGrid(RaycastHit hit, JobDef def)
    {
        if (def == JobDef.Mine)
            return Vector3Int.FloorToInt(hit.point - (hit.normal * 0.05f));
        else
            return Vector3Int.FloorToInt(hit.point + (hit.normal * 0.05f));
    }

    private Color GetJobColor(JobDef def)
    {
        if (def == JobDef.Mine) return Color.red;
        if (def == JobDef.Place) return Color.yellow;
        return Color.green;
    }

    private void DispatchAreaOrder()
    {
        if (!IsAreaWithinLimit(false)) return;
        var order = new ColonyWorkOrder(ctrl.world, pendingJobDef, pendingBuildBlock, orderGridStart, orderGridEnd);
        if (order.Total == 0)
        {
            ShowOrderMessage("No eligible loaded blocks in the selected area.");
            return;
        }

        order.Name += $" #{++nextOrderNumber}";
        foreach (Pawn pawn in selectedPawns)
            if (CanWork(pawn)) order.SetWorker(pawn.JobTracker, true);

        colonyOrders.Add(order);
        selectedOrder = order;
        selectedAreaFace = -1;
        OpenManagement(ManagementTab.Orders);
        string assignment = order.WorkerCount switch
        {
            0 => "No workers assigned.",
            1 => "1 worker assigned.",
            _ => $"{order.WorkerCount} workers assigned."
        };
        ShowOrderMessage($"{order.Name}: {assignment}" +
            (order.NeedsMaterial ? " Choose its material in Orders." : ""));
    }

    private static bool CanWork(Pawn pawn)
    {
        return pawn != null && pawn.IsControllable && pawn.isActiveAndEnabled && !pawn.IsPossessed && pawn.JobTracker != null &&
               (pawn.stats == null || !pawn.stats.dead);
    }

    private void ShowOrderMessage(string message)
    {
        orderMessage = message;
        orderMessageUntil = Time.unscaledTime + 6f;
    }

    // ==========================================
    // GUI RENDERING
    // ==========================================
    public void OnGUI()
    {
        if (isDraggingSelect && selectionDragStarted)
        {
            Rect rect = GetScreenRect(mouseSelectStart, Input.mousePosition);
            GUI.color = new Color(0, 1, 1, 0.2f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
        }

        if (currentState == CommanderState.Targeting && hasTargetPreview && Event.current.type == EventType.Repaint)
        {
            DrawTargetPreviewGUI(targetPreviewStart, targetPreviewEnd, GetTargetColor());
        }

        if (showZones && Event.current.type == EventType.Repaint)
            foreach (PawnZone zone in colonyZones)
                if (zone.ShowOutline && !(currentState == CommanderState.Menu && managementTab == ManagementTab.Zones && zone == selectedZone))
                    DrawTargetPreviewGUI(zone.min, zone.max, zone.OutlineColor);
        if (showOrders && Event.current.type == EventType.Repaint)
            foreach (var order in colonyOrders)
                if (order.ShowOutline && !order.IsCancelled &&
                    !(currentState == CommanderState.Menu && managementTab == ManagementTab.Orders && order == selectedOrder))
                    DrawTargetPreviewGUI(order.Min, order.Max, order.IsComplete ? Color.gray : GetJobColor(order.Kind));
        if (Event.current.type == EventType.Repaint) DrawSelectedArea();
        if (Event.current.type == EventType.Repaint && ctrl.mainCamera != null)
        {
            foreach (Pawn prey in Pawn.ActivePawns)
            {
                if (prey == null || prey.World != ctrl.world || !prey.IsMarkedForHunting ||
                    !ctrl.world.IsBlockPositionLoaded(prey.LogicalGridPos)) continue;
                Vector3 screen = ctrl.mainCamera.WorldToScreenPoint(prey.transform.position + Vector3.up * 1.6f);
                if (screen.z <= 0f) continue;
                Color previous = GUI.color;
                GUI.color = Color.red;
                GUI.Label(new Rect(screen.x - 30f, Screen.height - screen.y - 20f, 90f, 22f), "[HUNT]");
                GUI.color = previous;
            }
        }

        bool wasEnabled = GUI.enabled;
        GUI.enabled = wasEnabled && !cameraLookCaptured && !isDraggingSelect && draggingAreaFace < 0;
        DrawCommandBar();
        DrawPawnRoster();
        if (currentState == CommanderState.Menu) DrawManagement();
        else if (showCraftStation && currentState == CommanderState.Normal) DrawCraftStation();
        GUI.enabled = wasEnabled;
    }

    private void DrawCraftStation()
    {
        Rect panel = GetManagementRect(Screen.width, RosterRect, CommandBarRect);
        if (panel.width <= 16f || panel.height <= 12f) return;
        GUILayout.BeginArea(panel, GUI.skin.box);
        BlockData station = ctrl.world.IsBlockPositionLoaded(craftStation) ? ctrl.world.GetBlock(craftStation) : null;
        GUILayout.BeginHorizontal();
        GUILayout.Label(station != null && station.craftingTier > 0
            ? $"{station.blockName} - tier {station.craftingTier}" : "Station unavailable");
        if (GUILayout.Button("Close", GUILayout.Width(60f))) showCraftStation = false;
        GUILayout.EndHorizontal();
        Pawn worker = selectedPawns.Count == 1 && CanWork(selectedPawns[0]) ? selectedPawns[0] : null;
        GUILayout.Label(worker != null ? $"Worker: {PawnLabel(worker)}" : "Select one colonist.");
        if (worker != null)
        {
            string status = worker.JobTracker.CraftStatus(craftStation);
            if (status != null) GUILayout.Label(status);
            if (GUILayout.Button("Cancel this colonist's crafting at station"))
                ShowOrderMessage(worker.JobTracker.CancelCraft(craftStation) ? "Crafting cancelled." : "No crafting order to cancel.");
        }
        craftScroll = GUILayout.BeginScrollView(craftScroll);
        foreach (CraftingRecipe recipe in craftRecipes)
        {
            bool valid = recipe.IsValid(out string error);
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label(valid
                ? $"{recipe.name}: {recipe.outputCount} x {recipe.output.blockName} (tier {recipe.tier}, {recipe.craftSeconds:0.#}s)"
                : error);
            if (valid)
            {
                foreach (var ingredient in recipe.ingredients)
                    GUILayout.Label($"{ingredient.count} x {ingredient.item.blockName}");
                bool enabled = GUI.enabled;
                GUI.enabled = enabled && worker != null && station != null && station.craftingTier >= recipe.tier;
                if (GUILayout.Button("Craft"))
                {
                    try
                    {
                        CraftingRecipe.Resolve(recipe.name);
                        worker.JobTracker.ClearJobs();
                        worker.JobTracker.QueueJob(new Job(JobDef.Craft, craftStation)
                            { Recipe = recipe, CraftStation = station });
                        ShowOrderMessage($"{PawnLabel(worker)} ordered to craft {recipe.name}.");
                    }
                    catch (System.IO.InvalidDataException ex)
                    {
                        Debug.LogError(ex.Message);
                        ShowOrderMessage(ex.Message);
                    }
                }
                GUI.enabled = enabled;
            }
            GUILayout.EndVertical();
        }
        if (craftRecipes.Length == 0) GUILayout.Label("No recipes found in Resources/CraftingRecipes.");
        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    private static string PawnLabel(Pawn pawn) => pawn.DisplayName;

    private static void DrawPawnTint(Rect rect, Pawn pawn)
    {
        Color previous = GUI.color;
        GUI.color = Color.Lerp(new Color(0.06f, 0.08f, 0.1f), pawn.UiColor, 0.30f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = previous;
    }
    private const float RosterHeaderWidth = 94f;
    private const float RosterCardWidth = 130f;
    private const float RosterPadding = 8f;
    private const float RosterNameHeight = 36f;
    private const float RosterCardHeight = 70f;
    private static GUIStyle rosterNameStyle;
    private static GUIStyle rosterTooltipStyle;
    private Rect RosterRect => GetRosterRect(Screen.width, roster.Count);

    private static Rect GetRosterRect(float screenWidth, int pawnCount)
    {
        float width = Mathf.Min(Mathf.Max(0f, screenWidth - 20f),
            RosterHeaderWidth + pawnCount * RosterCardWidth + 2f * RosterPadding);
        return new Rect((screenWidth - width) * 0.5f, 10f, width, 96f);
    }


    private const float PanelMargin = 10f;
    private const float CommandBarHeight = 156f;
    private static Rect CommandBarRect => GetCommandBarRect(Screen.width, Screen.height);

    private static Rect GetCommandBarRect(float screenWidth, float screenHeight)
    {
        float width = Mathf.Clamp(screenWidth - 2f * PanelMargin, 0f, 700f);
        float height = Mathf.Clamp(screenHeight - 2f * PanelMargin, 0f, CommandBarHeight);
        return new Rect((screenWidth - width) * 0.5f, screenHeight - PanelMargin - height, width, height);
    }

    internal void RefreshRoster()
    {
        roster.Clear();
        foreach (Pawn pawn in Pawn.ActivePawns)
            if (pawn != null && pawn.IsControllable && (pawn.stats == null || !pawn.stats.dead))
                roster.Add(pawn);
        roster.Sort((a, b) => a.GetInstanceID().CompareTo(b.GetInstanceID()));
    }

    private void DrawPawnRoster()
    {
        Rect panel = RosterRect;
        GUI.Box(panel, "");
        GUI.Label(new Rect(panel.x + RosterPadding, panel.y + 2f, RosterHeaderWidth, 62),
            $"PAWNS ({roster.Count})\nShift-click: add\nDouble-click:\nfocus");
        if (roster.Count == 0) return;
        Rect view = new Rect(panel.x + RosterPadding + RosterHeaderWidth, panel.y + 3f,
            Mathf.Max(1f, panel.width - RosterHeaderWidth - 2f * RosterPadding), panel.height - 6f);
        Rect content = new Rect(0, 0, roster.Count * RosterCardWidth, RosterCardHeight);
        Event input = Event.current;
        Vector2 pointer = input.mousePosition;
        bool showTooltip = input.type == EventType.Repaint && view.Contains(pointer);
        string hoveredName = null;
        rosterNameStyle ??= new GUIStyle(GUI.skin.label)
        {
            wordWrap = true, clipping = TextClipping.Clip, alignment = TextAnchor.MiddleLeft,
            richText = false, padding = new RectOffset(4, 4, 0, 0)
        };
        bool rosterClick = GUI.enabled && (currentState == CommanderState.Normal || currentState == CommanderState.Menu) &&
            input.type == EventType.MouseDown && input.button == 0 && view.Contains(pointer);
        rosterScroll = GUI.BeginScrollView(view, rosterScroll, content, false, false,
            GUI.skin.horizontalScrollbar, GUIStyle.none);
        for (int i = 0; i < roster.Count; i++)
        {
            Pawn pawn = roster[i];
            Rect entry = new Rect(i * RosterCardWidth, 0, RosterCardWidth - 4f, RosterNameHeight);
            Rect card = new Rect(entry.x, 0f, entry.width, content.height);
            DrawPawnTint(card, pawn);
            if (rosterClick && input.type == EventType.MouseDown && card.Contains(input.mousePosition) && CanWork(pawn))
            {
                if (!input.shift && input.clickCount == 2) requestedFocusPawn = pawn;
                else SelectPawn(pawn, input.shift);
                input.Use();
            }

            string label = $"{(selectedPawns.Contains(pawn) ? "> " : "")}{i + 1}. {PawnLabel(pawn)}";
            var nameContent = new GUIContent(label);
            if (rosterNameStyle.CalcHeight(nameContent, entry.width) > entry.height)
            {
                if (showTooltip && card.Contains(input.mousePosition)) hoveredName = PawnLabel(pawn);
                var characters = System.Globalization.StringInfo.ParseCombiningCharacters(label);
                for (int end = characters.Length - 1; end >= 0; end--)
                {
                    nameContent.text = label.Substring(0, characters[end]).TrimEnd() + "...";
                    if (rosterNameStyle.CalcHeight(nameContent, entry.width) <= entry.height) break;
                }
            }
            GUI.Label(entry, nameContent, rosterNameStyle);

            DrawPawnVitals(pawn, new Rect(entry.x, RosterNameHeight + 1f, entry.width, 16f));
        }

        GUI.EndScrollView();
        if (hoveredName != null)
        {
            rosterTooltipStyle ??= new GUIStyle(GUI.skin.box) { wordWrap = true, richText = false };
            var tooltip = new GUIContent(hoveredName);
            float width = Mathf.Min(rosterTooltipStyle.CalcSize(tooltip).x, Screen.width - 2f * RosterPadding);
            float x = Mathf.Clamp(pointer.x, RosterPadding, Screen.width - RosterPadding - width);
            GUI.Box(new Rect(x, panel.yMax + 2f, width, rosterTooltipStyle.CalcHeight(tooltip, width)),
                tooltip, rosterTooltipStyle);
        }
    }

    private static void DrawPawnVitals(Pawn pawn, Rect row)
    {
        PlayerStats stats = pawn.stats;
        if (stats == null) return;
        DrawVital(row, "HP", stats.CurrentHealth, stats.MaxHealth, new Color(0.65f, 0.18f, 0.20f));
        row.y += row.height + 1;
        DrawVital(row, "Hunger", stats.CurrentHunger, stats.MaxHunger, new Color(0.59f, 0.34f, 0.12f));
    }

    private static void DrawVital(Rect rect, string label, int current, int max, Color tint)
    {
        Color previous = GUI.color;
        GUI.color = new Color(0.13f, 0.13f, 0.15f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = tint;
        GUI.DrawTexture(
            new Rect(rect.x, rect.y, rect.width * Mathf.Clamp01((float)current / Mathf.Max(1, max)), rect.height),
            Texture2D.whiteTexture);
        GUI.color = previous;
        GUI.Label(rect, $"{label} {Mathf.Clamp(current, 0, max)}/{max}", VitalLabelStyle);
    }

    private static GUIStyle vitalLabelStyle;

    private static GUIStyle VitalLabelStyle => vitalLabelStyle ??= new GUIStyle(GUI.skin.label)
    {
        alignment = TextAnchor.MiddleCenter,
        fontSize = 11,
        padding = new RectOffset()
    };

    private void DrawPawnSettings()
    {
        if (!CanWork(settingsPawn))
        {
            GUILayout.Label("Choose a pawn in the top roster.");
            return;
        }

        Pawn pawn = settingsPawn;
        Rect heading = GUILayoutUtility.GetRect(new GUIContent($"{PawnLabel(pawn)} settings"), GUI.skin.label);
        DrawPawnTint(heading, pawn);
        GUI.Label(heading, $"{PawnLabel(pawn)} settings");
        DrawPawnVitals(pawn, GUILayoutUtility.GetRect(100f, 16f));
        GUILayout.Space(17f);
        pawn.collectVisibleDropsWhenIdle =
            GUILayout.Toggle(pawn.collectVisibleDropsWhenIdle, "Collect visible drops while idle");
        GUILayout.Label("Mining pickup");
        MiningPickupMode pickup = (MiningPickupMode)GUILayout.SelectionGrid((int)pawn.miningPickup, pickupOptions, 3);
        if (pickup != pawn.miningPickup)
        {
            pawn.miningPickup = pickup;
            pawn.JobTracker.InvalidatePath();
        }

        bool returnHome = GUILayout.Toggle(pawn.returnHomeWhenIdle, "Return home and wander there when idle");
        if (returnHome != pawn.returnHomeWhenIdle)
        {
            pawn.returnHomeWhenIdle = returnHome;
            pawn.JobTracker.InvalidatePath();
        }

        foreach (PawnZone zone in pawn.Zones) GUILayout.Label($"Assigned: {zone.Name}");
    }

    private const float InventorySlotSize = 28f;
    private const float InventorySlotSpacing = 2f;
    private const float InventoryCardWidth = 9f * (InventorySlotSize + InventorySlotSpacing) + 14f;
    private const float InventoryCardHeight = 4f * (InventorySlotSize + InventorySlotSpacing) + 32f;
    private const float InventoryHorizontalPadding = 16f;
    private const float InventoryVerticalPadding = 58f;
    private const float InventoryScrollbarSpace = 18f;

    private static Rect GetInventoryRect(float screenWidth, Rect roster, Rect bar, int count)
    {
        Rect available = GetManagementSpace(screenWidth, roster, bar);
        Vector2Int grid = GetPawnInventoryGridSize(count);
        float width = grid.x * InventoryCardWidth + InventoryHorizontalPadding;
        float height = count == 0 ? InventoryVerticalPadding : grid.y * InventoryCardHeight + InventoryVerticalPadding;
        if (height > available.height) width += InventoryScrollbarSpace;
        if (width > available.width) height += InventoryScrollbarSpace;
        if (height > available.height)
            width = Mathf.Max(width, grid.x * InventoryCardWidth + InventoryHorizontalPadding + InventoryScrollbarSpace);
        return new Rect(available.x, available.y, Mathf.Min(width, available.width), Mathf.Min(height, available.height));
    }
    private void DrawPawnInventory(Rect panel)
    {
        float width = panel.width;
        GUI.color = new Color(0.06f, 0.08f, 0.1f, 0.94f);
        GUI.DrawTexture(panel, Texture2D.whiteTexture);
        GUI.color = Color.white;
        string selected = selectedBlock != null ? selectedBlock.blockName : "None";
        GUI.Label(new Rect(panel.x + 10, panel.y + 4, width - 80, 22),
            $"PAWN INVENTORIES ({roster.Count})  |  Build block: {selected}");
        if (selectedBlock != null && GUI.Button(new Rect(panel.xMax - 64, panel.y + 4, 54, 22), "Clear"))
            selectedBlock = null;
        if (roster.Count == 0)
        {
            GUI.Label(new Rect(panel.x + 10, panel.y + 28, width - 20, 22), "No pawns in the colony.");
            return;
        }

        Rect view = new Rect(panel.x + 8, panel.y + 30, width - InventoryHorizontalPadding,
            panel.height - InventoryVerticalPadding);
        if (view.width <= 0f || view.height <= 0f) return;
        Vector2Int grid = GetPawnInventoryGridSize(roster.Count);
        Rect content = new Rect(0, 0, grid.x * InventoryCardWidth, grid.y * InventoryCardHeight);
        string hoveredItem = null;
        Event input = Event.current;
        Vector2 pointer = input.mousePosition;
        bool pointerInView = view.Contains(pointer);
        Pawn hoveredPawn = null;
        int hoveredSlot = -1;
        inventoryScroll = GUI.BeginScrollView(view, inventoryScroll, content);
        for (int i = 0; i < roster.Count; i++)
        {
            Pawn pawn = roster[i];
            if (pawn == null) continue;
            Vector2Int cell = grid.x == 1 ? Vector2Int.zero : PawnInventoryCell(i);
            Rect card = new Rect(cell.x * InventoryCardWidth, cell.y * InventoryCardHeight,
                InventoryCardWidth, InventoryCardHeight);
            DrawPawnTint(card, pawn);
            GUI.Label(new Rect(card.x + 8f, card.y + 2f, card.width - 16f, 20f), $"{i + 1}. {PawnLabel(pawn)}");
            for (int slotIndex = 0; slotIndex < 36; slotIndex++)
            {
                InventorySlot slot = pawn.inventory[slotIndex];
                BlockData block = slot != null && !slot.IsEmpty ? slot.block : null;
                bool hotbar = slotIndex >= 27;
                float pitch = InventorySlotSize + InventorySlotSpacing;
                Rect rect = new Rect(card.x + 8f + slotIndex % 9 * pitch,
                    card.y + 22f + slotIndex / 9 * pitch + (hotbar ? 5f : 0f), InventorySlotSize, InventorySlotSize);
                Mode_Survival.DrawInventorySlot(rect, block, slot?.count ?? 0, slot?.durability ?? 0,
                    (block != null && block == selectedBlock) || (pawn == inventoryDragPawn && slotIndex == inventoryDragSlot));
                if (!pointerInView || !rect.Contains(input.mousePosition)) continue;
                hoveredPawn = pawn;
                hoveredSlot = slotIndex;
                if (block != null)
                    hoveredItem = block.maxToolUses > 0
                        ? $"{block.blockName}  |  Durability: {slot.durability}/{block.maxToolUses}"
                        : $"{block.blockName} x{slot.count}  |  {pawn.JobTracker?.CountReservedBlocks(block) ?? 0} queued by this pawn";
            }
        }

        GUI.EndScrollView();
        HandleInventoryDrag(input, pointer, hoveredPawn, hoveredSlot);
        if (inventoryDragging && inventoryDragStack != null && input.type == EventType.Repaint)
        {
            var ghost = new Rect(pointer.x + 8f, pointer.y + 8f, InventorySlotSize, InventorySlotSize);
            Mode_Survival.DrawInventorySlot(ghost, inventoryDragStack.block, inventoryDragStack.count,
                inventoryDragStack.durability, false);
        }
        bool scrollable = content.width > view.width || content.height > view.height;
        GUI.Label(new Rect(panel.x + 10, view.yMax + 3f, width - 20, 22),
            hoveredItem ?? (scrollable ? "Scroll for more inventories. Drag stacks or click a block to build."
                : "Drag stacks to move or trade them. Click a block to build."));
    }

    private void ClearInventoryDrag()
    {
        inventoryDragPawn = null;
        inventoryDragStack = null;
        inventoryDragging = false;
    }

    private void HandleInventoryDrag(Event input, Vector2 pointer, Pawn targetPawn, int targetIndex)
    {
        if (!GUI.enabled) { ClearInventoryDrag(); return; }
        InventorySlot target = JobDriver_Trade.SlotAt(targetPawn, targetIndex);
        if (input.type == EventType.MouseDown && input.button == 0 && CanWork(targetPawn) && target != null && !target.IsEmpty)
        {
            inventoryDragPawn = targetPawn;
            inventoryDragSlot = targetIndex;
            inventoryDragStack = target.Clone();
            inventoryDragStart = pointer;
            inventoryDragging = false;
            input.Use();
            return;
        }
        if (inventoryDragPawn == null || inventoryDragStack == null || input.button != 0) return;
        if (input.type == EventType.MouseDrag)
        {
            inventoryDragging |= (pointer - inventoryDragStart).sqrMagnitude >= 16f;
            input.Use();
            return;
        }
        if (input.rawType != EventType.MouseUp) return;

        if (CanWork(inventoryDragPawn) && CanWork(targetPawn) && target != null)
        {
            InventorySlot source = JobDriver_Trade.SlotAt(inventoryDragPawn, inventoryDragSlot);
            if (!JobDriver_Trade.Matches(source, inventoryDragStack))
                ShowOrderMessage("The source stack changed before the drop.");
            else if (ReferenceEquals(source, target))
            {
                if (!inventoryDragging && source.block.maxToolUses <= 0) selectedBlock = source.block;
            }
            else if (inventoryDragging && targetPawn == inventoryDragPawn)
            {
                if (!target.IsEmpty && target.block == source.block && source.MaxStack > 1)
                {
                    int amount = Mathf.Min(source.count, JobDriver_Trade.SpaceFor(target, source));
                    if (amount > 0) JobDriver_Trade.Transfer(source, target, amount);
                }
                else (targetPawn.inventory[inventoryDragSlot], targetPawn.inventory[targetIndex]) = (target, source);
            }
            else if (inventoryDragging)
            {
                if (JobDriver_Trade.SpaceFor(target, inventoryDragStack) < inventoryDragStack.count)
                    ShowOrderMessage("Trade needs an empty slot or enough room in a matching stack.");
                else
                {
                    inventoryDragPawn.JobTracker.QueueJob(new Job(JobDef.Trade)
                    {
                        TradeRecipient = targetPawn, TradeSourceSlot = inventoryDragSlot,
                        TradeTargetSlot = targetIndex, TradeStack = inventoryDragStack
                    });
                    ShowOrderMessage($"{PawnLabel(inventoryDragPawn)} will bring the stack to {PawnLabel(targetPawn)}.");
                }
            }
        }
        ClearInventoryDrag();
        if (input.type != EventType.Used) input.Use();
    }

    private static Vector2Int GetPawnInventoryGridSize(int count)
    {
        if (count <= 1) return Vector2Int.one;
        int side = Mathf.CeilToInt(Mathf.Sqrt(count));
        // A new right column starts at the top, but the previous square still occupies its rows.
        int rows = Mathf.Max(side - 1, PawnInventoryCell(count - 1).y + 1);
        return new Vector2Int(side, rows);
    }

    private static Vector2Int PawnInventoryCell(int index)
    {
        if (index < 4) return new Vector2Int(1 - index % 2, index / 2);

        // Add the right column, then wrap across the new bottom row.
        int edge = Mathf.FloorToInt(Mathf.Sqrt(index));
        int offset = index - edge * edge;
        return offset <= edge ? new Vector2Int(edge, offset) : new Vector2Int(2 * edge - offset, edge);
    }

    private void DrawCommandBar()
    {
        Rect panel = CommandBarRect;
        GUI.BeginGroup(panel);
        DrawCommandBarContent(panel.width, panel.height);
        GUI.EndGroup();
    }

    private void DrawCommandBarContent(float width, float height)
    {
        Rect panel = new Rect(0f, 0f, width, height);
        GUI.color = new Color(0.06f, 0.08f, 0.1f, 0.94f);
        GUI.DrawTexture(panel, Texture2D.whiteTexture);
        GUI.color = Color.white;

        GUIStyle heading = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 14 };
        GUI.Label(new Rect(10, 5, width - 20, 22),
            $"COMMANDER  |  {selectedPawns.Count} selected", heading);

        float gap = 6f;
        float buttonWidth = (width - 20f - gap * 3f) / 4f;
        float columnPitch = buttonWidth + gap;
        bool menuOpen = currentState == CommanderState.Menu;
        bool canOrder = selectedPawns.Count > 0;
        bool previousEnabled = GUI.enabled;

        Rect mineRect = new Rect(10f, 28f, buttonWidth, 32f);
        Rect placeRect = new Rect(10f + columnPitch, 28f, buttonWidth, 32f);
        Rect moveRect = new Rect(10f + 2f * columnPitch, 28f, buttonWidth, 32f);
        Rect possessRect = new Rect(10f + 3f * columnPitch, 28f, buttonWidth, 32f);

        if (menuOpen || currentState == CommanderState.Normal)
        {
            if (GUI.Button(mineRect, "[M] Mine area")) BeginAreaOrder(JobDef.Mine);
            if (GUI.Button(placeRect, "[B] Place area")) BeginAreaOrder(JobDef.Place);
            GUI.enabled = previousEnabled && canOrder;
            if (GUI.Button(moveRect, "[V] Move")) BeginMoveOrder();
            GUI.enabled = previousEnabled && selectedPawns.Count == 1;
            if (GUI.Button(possessRect, "[F] Possess"))
            {
                ctrl.PossessPawn(selectedPawns[0]);
                return;
            }
        }
        else
        {
            Color availableColor = canOrder ? Color.white : new Color(1f, 1f, 1f, 0.45f);
            GUI.color = currentState == CommanderState.Targeting && pendingJobDef == JobDef.Mine
                ? new Color(1f, 0.55f, 0.45f)
                : Color.white;
            GUI.Box(mineRect, "[M] Mine area");
            GUI.color = currentState == CommanderState.Targeting && pendingJobDef == JobDef.Place
                ? new Color(1f, 0.85f, 0.4f)
                : Color.white;
            GUI.Box(placeRect, "[B] Place area");
            GUI.color = availableColor;
            GUI.Box(moveRect, "[V] Move");
            GUI.color = selectedPawns.Count == 1 ? Color.white : new Color(1f, 1f, 1f, 0.45f);
            GUI.Box(possessRect, "[F] Possess");
            GUI.color = Color.white;
        }

        GUI.enabled = previousEnabled;

        for (int i = 0; i < managementTabs.Length; i++)
        {
            var tab = (ManagementTab)i;
            var rect = new Rect(10f + i * columnPitch, 65f, buttonWidth, 24f);
            GUI.enabled = previousEnabled && (menuOpen || currentState == CommanderState.Normal);
            if (GUI.Button(rect, menuOpen && managementTab == tab ? "> " + managementTabs[i] : managementTabs[i]))
                requestedManagementTab = tab;
        }
        GUI.enabled = previousEnabled;

        DrawSimulationSpeedSelector(new Rect(10f, 93f, width - 20f, 24f));

        string help;
        if (targetingZone)
            help = $"{zoneKind} zone: click or drag to create  |  Esc: cancel";
        else if (currentState == CommanderState.Targeting)
            help = pendingJobDef == JobDef.Move
                ? "Click a destination  |  Shift: queue  |  Esc: cancel"
                : pendingJobDef == JobDef.Place
                    ? $"Place {pendingBuildBlock?.blockName ?? "area (material later)"}: click or drag  |  Esc: cancel"
                    : "Mine area: click or drag  |  Esc: cancel";
        else if (menuOpen)
            help = "Click an area to select it  |  Drag to box-select pawns  |  G / Esc: close";
        else
            help = "Left-click drag: box select pawns  |  Shift: add  |  Hold RMB: look around";

        GUIStyle helpStyle = new GUIStyle(GUI.skin.label)
            { fontSize = 12, alignment = TextAnchor.UpperLeft, wordWrap = true };
        if (!string.IsNullOrEmpty(orderMessage) && Time.unscaledTime < orderMessageUntil) help = orderMessage;
        GUI.Label(new Rect(10f, 121f, width - 20f, 30f), help, helpStyle);
    }

    private static void DrawSimulationSpeedSelector(Rect row)
    {
        const float labelWidth = 48f;
        GUI.Label(new Rect(row.x, row.y, labelWidth, row.height), "Speed");
        var clock = SimulationClock.Instance;
        bool previousEnabled = GUI.enabled;
        GUI.enabled = previousEnabled && clock != null && !GameModeController.IsWorldPauseOpen;
        int current = clock != null ? (int)clock.GetCurrentSpeed() : -1;
        int selected = GUI.Toolbar(new Rect(row.x + labelWidth, row.y,
            Mathf.Min(234f, row.width - labelWidth), row.height), current, simulationSpeedLabels);
        if (GUI.enabled && selected != current) clock.SetSpeed((SimulationClock.Speed)selected);
        GUI.enabled = previousEnabled;
    }

    // ==========================================
    // UTILITIES
    // ==========================================
    private Rect GetScreenRect(Vector3 screenPosition1, Vector3 screenPosition2)
    {
        screenPosition1.y = Screen.height - screenPosition1.y;
        screenPosition2.y = Screen.height - screenPosition2.y;
        var topLeft = Vector3.Min(screenPosition1, screenPosition2);
        var bottomRight = Vector3.Max(screenPosition1, screenPosition2);
        return Rect.MinMaxRect(topLeft.x, topLeft.y, bottomRight.x, bottomRight.y);
    }

    private void DrawBoundingBox(Vector3Int start, Vector3Int end, Color color)
    {
        Vector3 min = Vector3Int.Min(start, end);
        Vector3 max = Vector3Int.Max(start, end) + Vector3.one;
        Debug.DrawLine(new Vector3(min.x, min.y, min.z), new Vector3(max.x, min.y, min.z), color);
        Debug.DrawLine(new Vector3(min.x, min.y, min.z), new Vector3(min.x, max.y, min.z), color);
        Debug.DrawLine(new Vector3(min.x, min.y, min.z), new Vector3(min.x, min.y, max.z), color);
        Debug.DrawLine(max, new Vector3(min.x, max.y, max.z), color);
        Debug.DrawLine(max, new Vector3(max.x, min.y, max.z), color);
        Debug.DrawLine(max, new Vector3(max.x, max.y, min.z), color);
        Debug.DrawLine(new Vector3(min.x, max.y, min.z), new Vector3(max.x, max.y, min.z), color);
        Debug.DrawLine(new Vector3(min.x, max.y, min.z), new Vector3(min.x, max.y, max.z), color);
        Debug.DrawLine(new Vector3(max.x, min.y, min.z), new Vector3(max.x, max.y, min.z), color);
        Debug.DrawLine(new Vector3(max.x, min.y, min.z), new Vector3(max.x, min.y, max.z), color);
        Debug.DrawLine(new Vector3(min.x, min.y, max.z), new Vector3(max.x, min.y, max.z), color);
        Debug.DrawLine(new Vector3(min.x, min.y, max.z), new Vector3(min.x, max.y, max.z), color);
    }

    private void DrawTargetPreviewGUI(Vector3Int start, Vector3Int end, Color color, float width = 2f, int highlightedFace = -1)
    {
        Vector3 min = Vector3Int.Min(start, end);
        Vector3 max = Vector3Int.Max(start, end) + Vector3.one;
        Vector3[] corners =
        {
            new Vector3(min.x, min.y, min.z), new Vector3(max.x, min.y, min.z),
            new Vector3(max.x, min.y, max.z), new Vector3(min.x, min.y, max.z),
            new Vector3(min.x, max.y, min.z), new Vector3(max.x, max.y, min.z),
            new Vector3(max.x, max.y, max.z), new Vector3(min.x, max.y, max.z)
        };

        Camera camera = ctrl.mainCamera;
        Vector3[] screenCorners = new Vector3[corners.Length];
        for (int i = 0; i < corners.Length; i++)
            screenCorners[i] = camera.WorldToScreenPoint(corners[i]);

        Color edgeColor = new Color(color.r, color.g, color.b, 0.95f);
        int faceAxis = highlightedFace < 0 ? 0 : highlightedFace / 2;
        float faceEdge = highlightedFace % 2 == 0 ? min[faceAxis] : max[faceAxis];
        int[,] edges =
        {
            { 0, 1 }, { 1, 2 }, { 2, 3 }, { 3, 0 },
            { 4, 5 }, { 5, 6 }, { 6, 7 }, { 7, 4 },
            { 0, 4 }, { 1, 5 }, { 2, 6 }, { 3, 7 }
        };

        float near = camera.nearClipPlane;
        for (int i = 0; i < edges.GetLength(0); i++)
        {
            int ai = edges[i, 0];
            int bi = edges[i, 1];
            Vector3 a = screenCorners[ai];
            Vector3 b = screenCorners[bi];
            if (a.z < near && b.z < near) continue;
            if (a.z < near)
                a = camera.WorldToScreenPoint(Vector3.Lerp(corners[ai], corners[bi], (near - a.z) / (b.z - a.z)));
            else if (b.z < near)
                b = camera.WorldToScreenPoint(Vector3.Lerp(corners[bi], corners[ai], (near - b.z) / (a.z - b.z)));
            bool highlightEdge = highlightedFace >= 0 && corners[ai][faceAxis] == faceEdge && corners[bi][faceAxis] == faceEdge;
            GUI.color = highlightEdge ? Color.yellow : edgeColor;
            DrawScreenLine(new Vector2(a.x, Screen.height - a.y), new Vector2(b.x, Screen.height - b.y),
                highlightEdge ? width + 1f : width);
        }

        GUI.color = Color.white;
    }

    private void DrawScreenLine(Vector2 start, Vector2 end, float width)
    {
        Vector2 delta = end - start;
        float length = delta.magnitude;
        float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;
        Matrix4x4 matrix = GUI.matrix;
        GUIUtility.ScaleAroundPivot(Vector2.one, start);
        GUIUtility.RotateAroundPivot(angle, start);
        GUI.DrawTexture(new Rect(start.x, start.y - width * 0.5f, length, width), Texture2D.whiteTexture);
        GUI.matrix = matrix;
    }
}