
using UnityEngine;
using System.Collections.Generic;

public class Mode_Survival : IGameMode
{
    private GameModeController ctrl;
    internal const float InteractReach = 6f;
    private const float PunchReach = 2.5f;
    private static readonly int PawnLayerMask = LayerMask.GetMask("Pawn");
    private readonly RaycastHit[] pawnHits = new RaycastHit[8];
    private float interactCooldown = 0.2f;
    private float lastInteractTime = 0f;

    private Vector3Int? miningTarget = null;
    private float miningProgress = 0f;

    private bool showInventory = false;
    private bool showCrafting;
    private Vector3Int? craftingStation;
    private BlockData craftingStationBlock;
    private CraftingRecipe[] craftingRecipes;
    private CraftingRecipe activeRecipe;
    private float craftProgress;
    private Vector2 craftingScroll;
    private string craftingMessage;
    private bool reservedCraftingStation;
    private InventorySlot mouseItem = new InventorySlot();

    private bool isDragging = false;
    private int dragButton = -1;
    private HashSet<int> draggedSlots = new HashSet<int>();
    private int originalMouseItemCount = 0;

    public string ModeName => "Survival";

    public Mode_Survival(GameModeController c) { ctrl = c; }

    public void SetupMovement(PlayerMovement move)
    {
        move.SetFlying(false);
        move.obeysSimulationClock = true;
    }

    public ColonySave.Item CaptureCursorItem() => ColonySave.Item.Capture(mouseItem);

    public void RestoreCursorItem(ColonySave.Item item)
    {
        if (item == null || string.IsNullOrEmpty(item.block) || item.count <= 0) return;
        mouseItem = item.Restore();
        ToggleInventory();
    }

    public void OnEnter()
    {
        CloseCrafting();
        ResetMining();
        showInventory = false;
        mouseItem.Clear();
    }

    public void OnExit()
    {
        CloseCrafting();
        ResetMining();
        showInventory = false;
        DropItem(mouseItem.block, mouseItem.count, mouseItem.durability);
        mouseItem.Clear();
    }

    private void ResetMining() { miningTarget = null; miningProgress = 0f; }

    public void OnUpdate(Ray ray)
    {
        if (ctrl.IsInputLocked && showInventory)
        {
            CloseCrafting();
            showInventory = false;
            if (!mouseItem.IsEmpty) DropItem(mouseItem.block, mouseItem.count, mouseItem.durability);
            mouseItem.Clear();
            return;
        }

        if (ctrl.PossessedPawn != null && Input.GetKeyDown(KeyCode.F))
        {
            ctrl.UnpossessPawn();
            return;
        }

        if (showInventory && Input.GetKeyDown(KeyCode.Escape))
        {
            ToggleInventory();
            return;
        }
        if (Input.GetKeyDown(KeyCode.C))
        {
            if (showInventory) ToggleInventory();
            OpenCrafting(null);
        }
        else if (Input.GetKeyDown(KeyCode.E) && !showInventory &&
                 Physics.Raycast(ray, out RaycastHit stationHit, InteractReach, ctrl.interactionMask,
                     QueryTriggerInteraction.Ignore) &&
                 ctrl.world.GetBlock(stationHit.point - stationHit.normal * 0.05f)?.craftingTier > 0)
            OpenCrafting(Vector3Int.FloorToInt(stationHit.point - stationHit.normal * 0.05f));
        else if (Input.GetKeyDown(KeyCode.Tab) || Input.GetKeyDown(KeyCode.E)) ToggleInventory();

        if (showCrafting && !ctrl.IsInputLocked) UpdateCrafting();

        if (showInventory || ctrl.IsInputLocked)
        {
            ResetMining();
            return;
        }

        if (SimulationClock.Instance == null || SimulationClock.Instance.GetCurrentSpeed() == SimulationClock.Speed.Paused)
        {
            return;
        }

        if (Input.GetMouseButtonDown(1) && IsHoldingFood(ctrl.HeldSlot))
        {
            if (ctrl.stats?.TryEat(ctrl.HeldSlot) == true) ResetMining();
            return;
        }

        // Drop item
        if (Input.GetKeyDown(KeyCode.Q))
        {
            InventorySlot activeSlot = ctrl.HeldSlot;
            if (activeSlot != null && !activeSlot.IsEmpty)
            {
                DropItem(activeSlot.block, 1, activeSlot.durability);
                activeSlot.count--;
                if (activeSlot.count <= 0) activeSlot.Clear();
            }
        }

        bool hitSomething = Physics.Raycast(ray, out RaycastHit hit, InteractReach, ctrl.interactionMask,
            QueryTriggerInteraction.Ignore);
        InventorySlot heldSlot = ctrl.HeldSlot;
        bool bareHanded = heldSlot == null || heldSlot.IsEmpty;
        if (bareHanded && Input.GetMouseButtonDown(0) && ctrl.PossessedPawn != null)
        {
            float reach = hitSomething ? Mathf.Min(PunchReach, hit.distance) : PunchReach;
            if (TryPunchAlongRay(ray, ctrl.PossessedPawn, reach))
            {
                ResetMining();
                return;
            }
        }

        if (hitSomething && hit.collider.GetComponentInParent<Pawn>() != null)
        {
            ResetMining();
            return;
        }

        if (hitSomething && Input.GetMouseButtonDown(1) && !bareHanded &&
            (heldSlot.block.toolType == ToolType.Hoe || heldSlot.block.seedPlant != null))
        {
            ResetMining();
            Vector3Int soil = Vector3Int.FloorToInt(hit.point - hit.normal * 0.05f);
            string error;
            bool success;
            if (hit.normal.y < 0.5f)
            {
                success = false;
                error = "Aim at the top of the soil to till or plant.";
            }
            else if (heldSlot.block.toolType == ToolType.Hoe)
                success = Farming.TryTill(ctrl.world, soil, heldSlot, ctrl.inventory, out error);
            else
            {
                var cc = ctrl.movement.GetComponent<CharacterController>();
                var bounds = new Bounds((Vector3)(soil + Vector3Int.up) + Vector3.one * 0.5f, Vector3.one * 0.95f);
                if (cc != null && cc.bounds.Intersects(bounds))
                {
                    success = false;
                    error = "Move off the tile before planting.";
                }
                else success = Farming.TryPlant(ctrl.world, soil, heldSlot, out error);
            }
            if (!success) Debug.LogWarning(error, ctrl);
            lastInteractTime = SimulationClock.Instance.SimulationTime;
            return;
        }

        // --- MINING ---
        if (Input.GetMouseButton(0))
        {
            if (hitSomething)
            {
                Vector3 breakPosFloat = hit.point - (hit.normal * 0.05f);
                Vector3Int breakPos = new Vector3Int(Mathf.FloorToInt(breakPosFloat.x), Mathf.FloorToInt(breakPosFloat.y), Mathf.FloorToInt(breakPosFloat.z));

                if (miningTarget != breakPos) { miningTarget = breakPos; miningProgress = 0f; }

                BlockData targetBlock = ctrl.world.GetBlock(breakPosFloat);
                if (targetBlock != null)
                {
                    if (targetBlock.durability < 0f) miningProgress = 0f;
                    else
                    {
                        float totalMiningSpeed = 1f;
                        InventorySlot activeSlot = heldSlot;

                        if (!bareHanded && activeSlot.block.toolType != ToolType.None)
                        {
                            if (activeSlot.block.toolType == targetBlock.preferredTool)
                                totalMiningSpeed = activeSlot.block.toolSpeedMultiplier;
                        }

                        miningProgress += SimulationClock.Instance.SimulationDeltaTime * totalMiningSpeed;

                        if (miningProgress >= targetBlock.durability)
                        {
                            if (!ctrl.world.TryModifyBlock(breakPos, null, out string error))
                            {
                                Debug.LogWarning(error, ctrl);
                                ResetMining();
                                return;
                            }
                            Vector3 spawnPos = new Vector3(breakPos.x + 0.5f, breakPos.y + 0.5f, breakPos.z + 0.5f);
                            GameObject dropObj = new GameObject("Drop_" + targetBlock.blockName);
                            VoxelItemDrop dropScript = dropObj.AddComponent<VoxelItemDrop>();

                            dropScript.Initialize(targetBlock.cropHarvest != null ? targetBlock.cropHarvest : targetBlock,
                                spawnPos, ctrl.world);
                            if (targetBlock.cropSeed != null)
                                Farming.GiveOrDrop(ctrl.world, breakPos, ctrl.inventory, targetBlock.cropSeed, 1);
                            ResetMining();
                            lastInteractTime = SimulationClock.Instance.SimulationTime;

                            if (!bareHanded && activeSlot.block.maxToolUses > 0)
                            {
                                activeSlot.durability--;
                                if (activeSlot.durability <= 0) activeSlot.Clear();
                            }
                        }
                    }
                }
            }
            else ResetMining();
        }
        else ResetMining();

        // --- PLACING ---
        if (Input.GetMouseButton(1) && SimulationClock.Instance.SimulationTime > lastInteractTime + interactCooldown)
        {
            if (hitSomething)
            {
                InventorySlot activeSlot = heldSlot;

                if (!bareHanded && !IsHoldingFood(activeSlot) && activeSlot.block.CanPlace)
                {
                    Vector3Int targetIntPos = GameModeController.GetPlacementCell(hit.point, hit.normal);
                    Vector3 blockCenter = new Vector3(targetIntPos.x + 0.5f, targetIntPos.y + 0.5f, targetIntPos.z + 0.5f);
                    Bounds blockBounds = new Bounds(blockCenter, new Vector3(0.95f, 0.95f, 0.95f));
                    CharacterController cc = ctrl.movement.GetComponent<CharacterController>();

                    if (cc == null || !cc.bounds.Intersects(blockBounds))
                    {
                        if (ctrl.world.TryModifyBlock(targetIntPos, activeSlot.block, out string error))
                        {
                            activeSlot.count--;
                            if (activeSlot.count <= 0) activeSlot.Clear();
                        }
                        else Debug.LogWarning(error, ctrl);
                        lastInteractTime = SimulationClock.Instance.SimulationTime;
                    }
                }
            }
        }
    }

    private static bool IsHoldingFood(InventorySlot slot) => slot != null && !slot.IsEmpty && slot.block.IsFood;

    internal bool TryPunchAlongRay(Ray ray, Pawn attacker, float reach)
    {
        if (attacker == null || !attacker.IsPossessed || attacker.stats?.dead == true) return false;
        reach = Mathf.Min(reach, PunchReach);
        int mask = PawnLayerMask | ctrl.interactionMask.value;
        int count = Physics.RaycastNonAlloc(ray, pawnHits, reach, mask, QueryTriggerInteraction.Collide);
        RaycastHit[] hits = pawnHits;
        if (count == pawnHits.Length)
        {
            hits = Physics.RaycastAll(ray, reach, mask, QueryTriggerInteraction.Collide);
            count = hits.Length;
        }

        Pawn closest = null;
        float distance = float.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            Pawn candidate = hits[i].collider.GetComponentInParent<Pawn>();
            if (candidate == null || candidate == attacker || candidate.World != attacker.World ||
                candidate.stats == null || candidate.stats.dead || hits[i].distance >= distance) continue;
            closest = candidate;
            distance = hits[i].distance;
        }
        if (closest == null) return false;
        TryPunch(attacker, closest, distance);
        return true;
    }

    internal static void TryPunch(Pawn attacker, Pawn target, float distance)
    {
        if (attacker == null || target == null || target == attacker || !attacker.IsPossessed ||
            attacker.stats?.dead == true || target.World != attacker.World ||
            !target.isActiveAndEnabled || distance > PunchReach) return;
        target.stats?.TakeDamage(Pawn.PunchDamage);
    }

    private void ToggleInventory()
    {
        CloseCrafting();
        showInventory = !showInventory;
        ctrl.movement.InputLocked = showInventory;
        Cursor.visible = showInventory;
        Cursor.lockState = showInventory ? CursorLockMode.None : CursorLockMode.Locked;

        if (!showInventory && !mouseItem.IsEmpty)
        {
            DropItem(mouseItem.block, mouseItem.count, mouseItem.durability);
            mouseItem.Clear();
        }
    }

    private void DropItem(BlockData block, int count, int durability = -1)
    {
        if (block == null || count <= 0) return;
        Vector3 spawnPos = ctrl.mainCamera.transform.position + ctrl.mainCamera.transform.forward * 1.5f;

        GameObject dropObj = new GameObject("Drop_" + block.blockName);
        VoxelItemDrop dropScript = dropObj.AddComponent<VoxelItemDrop>();
        dropScript.Initialize(block, spawnPos, ctrl.world, count, durability,
            launchVelocity: ctrl.mainCamera.transform.forward * 12f);
    }

    public void OnGUI()
    {
        DrawSurvivalStatus();

        if (showInventory)
        {
            if (showCrafting) DrawCrafting();
            else DrawMinecraftInventory();
            return;
        }

        float slotSize = Mathf.Min(48f, Mathf.Max(20f, (Screen.width - 72f) / 9f));
        float spacing = 4f;
        float hotbarWidth = (9 * slotSize) + (8 * spacing);
        float startX = (Screen.width - hotbarWidth) / 2f;
        float startY = Screen.height - slotSize - 20f;

        GUI.Box(new Rect(startX - 10, startY - 10, hotbarWidth + 20, slotSize + 20), "");

        for (int i = 0; i < 9; i++)
        {
            Rect r = new Rect(startX + i * (slotSize + spacing), startY, slotSize, slotSize);
            DrawSlot(27 + i, r);
            GUI.Label(new Rect(r.x + 3, r.y + 1, 18, 18), (i + 1).ToString());
        }

        InventorySlot activeSlot = ctrl.HeldSlot;
        bool bareHanded = activeSlot == null || activeSlot.IsEmpty;
        string blockName = bareHanded ? (ctrl.PossessedPawn != null ? "Bare hands" : "") : activeSlot.block.blockName;
        GUIStyle centerText = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 16, fontStyle = FontStyle.Bold };
        GUI.Label(new Rect(startX, startY - 30, hotbarWidth, 30), $"<color=white>{blockName}</color>", centerText);

        GUIStyle hintStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 12 };
        GUI.Label(new Rect(startX, startY - 50, hotbarWidth, 20), "E: use station / inventory  |  C: craft  |  Tab: inventory  |  Q: drop", hintStyle);
        string actionHint = !bareHanded && activeSlot.block.toolType == ToolType.Hoe ? "LMB: mine  |  RMB: till dirt / grass"
            : !bareHanded && activeSlot.block.seedPlant != null ? "LMB: mine  |  RMB: plant on tilled soil"
            : IsHoldingFood(activeSlot) ? "LMB: mine  |  RMB: eat"
            : ctrl.PossessedPawn == null ? "LMB: mine  |  RMB: place"
            : bareHanded ? "LMB: punch / hold to break blocks" : "LMB: mine  |  RMB: place  |  0: bare hands";
        GUI.Label(new Rect(startX, startY - 70, hotbarWidth, 20), actionHint, hintStyle);

        if (miningTarget.HasValue && miningProgress > 0f)
        {
            BlockData targetBlock = ctrl.world.GetBlock(new Vector3(miningTarget.Value.x, miningTarget.Value.y, miningTarget.Value.z));
            if (targetBlock != null && targetBlock.durability > 0f)
            {
                float pct = Mathf.Clamp01(miningProgress / targetBlock.durability);
                float xPos = (Screen.width / 2f) - 60f;
                float yPos = (Screen.height / 2f) + 30f;

                GUI.color = new Color(0.1f, 0.1f, 0.1f, 0.8f);
                GUI.DrawTexture(new Rect(xPos, yPos, 120, 10), Texture2D.whiteTexture);
                GUI.color = Color.Lerp(Color.red, Color.green, pct);
                GUI.DrawTexture(new Rect(xPos, yPos, 120 * pct, 10), Texture2D.whiteTexture);
                GUI.color = Color.white;
            }
        }
    }

    private void CloseCrafting()
    {
        showCrafting = false;
        StopCrafting();
        craftingStation = null;
        craftingStationBlock = null;
    }

    private void StopCrafting()
    {
        if (reservedCraftingStation && craftingStation.HasValue)
            ctrl.world.Crafting.ReleaseManualStation(craftingStation.Value);
        reservedCraftingStation = false;
        activeRecipe = null;
        craftProgress = 0f;
    }

    private void OpenCrafting(Vector3Int? station)
    {
        CloseCrafting();
        ResetMining();
        craftingStation = station;
        craftingStationBlock = station.HasValue ? ctrl.world.GetBlock(station.Value) : null;
        craftingRecipes = CraftingRecipe.LoadAll();
        craftingMessage = null;
        showCrafting = showInventory = true;
        ctrl.movement.InputLocked = true;
        Cursor.visible = true;
        Cursor.lockState = CursorLockMode.None;
    }

    private bool CanUseCraftingStation() => !craftingStation.HasValue ||
        (ctrl.world.IsBlockPositionLoaded(craftingStation.Value) &&
         ctrl.world.GetBlock(craftingStation.Value) == craftingStationBlock &&
         Vector3.Distance(ctrl.mainCamera.transform.position, (Vector3)craftingStation.Value + Vector3.one * 0.5f)
             <= InteractReach + 1f &&
         !PawnJobTracker.IsCraftStationOccupiedInWorld(ctrl.world, craftingStation.Value) &&
         (reservedCraftingStation || !ctrl.world.Crafting.IsManualStationOccupied(craftingStation.Value)));

    private void CraftingError(string message)
    {
        StopCrafting();
        craftingMessage = message;
        Debug.LogWarning(message, ctrl);
    }

    private static float CraftingSpeed(bool possessing) => possessing ? 2f : 1f;

    private void UpdateCrafting()
    {
        if (activeRecipe == null) return;
        if (!CanUseCraftingStation())
        {
            CraftingError("Crafting stopped: the station is unavailable, occupied, or out of reach.");
            return;
        }
        if (!activeRecipe.CanCraftAt(craftingStationBlock) ||
            !activeRecipe.TryTakeInventoryIngredients(ctrl.inventory, false))
        {
            CraftingError("Crafting stopped: the recipe or inventory ingredients are no longer available.");
            return;
        }
        float delta = SimulationClock.Instance != null ? SimulationClock.Instance.SimulationDeltaTime : 0f;
        craftProgress += delta * CraftingSpeed(ctrl.PossessedPawn != null);
        if (craftProgress < activeRecipe.craftSeconds) return;
        if (!activeRecipe.TryTakeInventoryIngredients(ctrl.inventory, true))
        {
            CraftingError("Crafting stopped: missing inventory ingredients.");
            return;
        }
        Farming.GiveOrDrop(ctrl.world, Vector3Int.FloorToInt(ctrl.movement.transform.position), ctrl.inventory,
            activeRecipe.output, activeRecipe.outputCount);
        craftingMessage = $"Crafted {activeRecipe.outputCount} x {activeRecipe.output.blockName}.";
        StopCrafting();
    }

    private void DrawCrafting()
    {
        float width = Mathf.Min(500f, Screen.width - 20f);
        float height = Mathf.Min(540f, Screen.height - 20f);
        GUILayout.BeginArea(new Rect((Screen.width - width) * 0.5f, (Screen.height - height) * 0.5f,
            width, height), GUI.skin.box);
        GUILayout.Label(craftingStation.HasValue ? $"Crafting: {craftingStationBlock.blockName}" : "Hand crafting (tier 0)");
        GUILayout.Label($"Uses your inventory | {CraftingSpeed(ctrl.PossessedPawn != null):0}x speed");
        GUILayout.Label("Ingredients are used on completion. Closing cancels the batch.");
        if (!CanUseCraftingStation()) GUILayout.Label("Station unavailable, occupied, or out of reach.");
        if (activeRecipe != null)
        {
            GUILayout.Label($"{activeRecipe.name}: {Mathf.Clamp01(craftProgress / activeRecipe.craftSeconds):P0}");
            if (GUILayout.Button("Cancel")) StopCrafting();
        }
        if (!string.IsNullOrEmpty(craftingMessage)) GUILayout.Label(craftingMessage);
        craftingScroll = GUILayout.BeginScrollView(craftingScroll);
        foreach (var recipe in craftingRecipes)
        {
            if (!recipe.CanCraftAt(craftingStationBlock)) continue;
            if (!recipe.IsValid(out string error)) { GUILayout.Label(error); continue; }
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label($"{recipe.outputCount} x {recipe.output.blockName} | {recipe.craftSeconds / CraftingSpeed(ctrl.PossessedPawn != null):0.#}s");
            foreach (var ingredient in recipe.ingredients)
                GUILayout.Label($"{ingredient.count} x {ingredient.item.blockName}");
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && activeRecipe == null && CanUseCraftingStation() &&
                          recipe.TryTakeInventoryIngredients(ctrl.inventory, false);
            if (GUILayout.Button("Craft"))
            {
                try
                {
                    activeRecipe = CraftingRecipe.Resolve(recipe.name);
                    if (craftingStation.HasValue)
                    {
                        reservedCraftingStation = ctrl.world.Crafting.TryReserveManualStation(craftingStation.Value);
                        if (!reservedCraftingStation)
                            throw new System.InvalidOperationException("The station is occupied.");
                    }
                    craftProgress = 0f;
                    craftingMessage = null;
                }
                catch (System.IO.InvalidDataException exception) { CraftingError(exception.Message); }
                catch (System.InvalidOperationException exception) { CraftingError(exception.Message); }
            }
            GUI.enabled = enabled;
            GUILayout.EndVertical();
        }
        GUILayout.EndScrollView();
        if (GUILayout.Button("Close")) ToggleInventory();
        GUILayout.EndArea();
    }

    private void DrawSurvivalStatus()
    {
        float height = ctrl.stats != null ? 134f : 30f;
        if (ctrl.PossessedPawn != null) height += 23f;
        InventorySlot held = ctrl.HeldSlot;
        bool showEat = ctrl.stats != null && IsHoldingFood(held);
        if (showEat) height += 23f;
        GUI.Box(new Rect(10, 10, 240, height), "");

        GUIStyle heading = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 14 };
        GUI.Label(new Rect(20, 15, 220, 22), "SURVIVAL", heading);
        if (ctrl.stats != null)
        {
            DrawStatBar(new Rect(20, 39, 220, 20), "Health", ctrl.stats.CurrentHealth, ctrl.stats.MaxHealth, new Color(0.75f, 0.2f, 0.2f));
            DrawStatBar(new Rect(20, 65, 220, 20), "Hunger", ctrl.stats.CurrentHunger, ctrl.stats.MaxHunger, new Color(0.78f, 0.48f, 0.13f));
            string saturation = ctrl.stats.CurrentHunger == ctrl.stats.MaxHunger ? "" : " banked";
            GUI.Label(new Rect(20, 87, 220, 20), $"Saturation: {Mathf.CeilToInt(ctrl.stats.HungerSaturationSeconds)}s{saturation}");
            string drain = ctrl.stats.HungerDrainSeconds > 0f
                ? $"{ctrl.stats.HungerDrainMultiplier:0.##}x ({Mathf.CeilToInt(ctrl.stats.HungerDrainSeconds)}s)"
                : "Normal";
            GUI.Label(new Rect(20, 109, 220, 20), $"Hunger drain: {drain}");
        }

        float labelY = ctrl.stats != null ? 132f : 30f;
        if (ctrl.PossessedPawn != null)
        {
            GUI.Label(new Rect(20, labelY, 220, 22), $"Controlling: {ctrl.PossessedPawn.name}  [F] Eject");
            labelY += 23f;
        }
        if (showEat) GUI.Label(new Rect(20, labelY, 220, 22), $"[RMB] Eat {held.block.blockName}");
    }

    private void DrawStatBar(Rect rect, string label, int current, int maximum, Color color)
    {
        GUI.color = new Color(0.15f, 0.16f, 0.18f, 1f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        float fraction = maximum > 0 ? Mathf.Clamp01((float)current / maximum) : 0f;
        GUI.color = color;
        GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width * fraction, rect.height), Texture2D.whiteTexture);
        GUI.color = Color.white;
        GUI.Label(new Rect(rect.x + 5, rect.y, rect.width - 10, rect.height), $"{label}  {current} / {maximum}");
    }

    private void DrawMinecraftInventory()
    {
        float slotSize = 48f;
        float spacing = 4f;
        float w = (9 * slotSize) + (8 * spacing) + 40f;
        float h = (4 * slotSize) + (3 * spacing) + 80f;

        float cx = (Screen.width / 2f) - (w / 2f);
        float cy = (Screen.height / 2f) - (h / 2f);

        Rect windowRect = new Rect(cx, cy, w, h);
        GUI.Box(windowRect, "<b>Inventory</b>");
        if (GUI.Button(new Rect(cx + w - 180f, cy + 5f, 160f, 28f), "Hand crafting [C]"))
        {
            if (!mouseItem.IsEmpty)
            {
                DropItem(mouseItem.block, mouseItem.count, mouseItem.durability);
                mouseItem.Clear();
            }
            OpenCrafting(null);
            return;
        }

        Event e = Event.current;
        int hoveredSlotIndex = -1;

        for (int i = 0; i < 27; i++)
        {
            int col = i % 9;
            int row = i / 9;
            Rect r = new Rect(cx + 20 + col * (slotSize + spacing), cy + 40 + row * (slotSize + spacing), slotSize, slotSize);
            if (r.Contains(e.mousePosition)) hoveredSlotIndex = i;
            DrawSlot(i, r);
        }

        float hotbarOffset = (w - ((9 * slotSize) + (8 * spacing))) / 2f;
        for (int i = 0; i < 9; i++)
        {
            Rect r = new Rect(cx + hotbarOffset + i * (slotSize + spacing), cy + h - slotSize - 20, slotSize, slotSize);
            if (r.Contains(e.mousePosition)) hoveredSlotIndex = 27 + i;
            DrawSlot(27 + i, r);
        }

        switch (e.type)
        {
            case EventType.MouseDown:
                if (hoveredSlotIndex != -1)
                {
                    if (e.button == 0 && e.clickCount >= 2 && !mouseItem.IsEmpty)
                    {
                        GatherItemsToMouse();
                        isDragging = false;
                        draggedSlots.Clear();
                        e.Use();
                    }
                    else
                    {
                        isDragging = true;
                        dragButton = e.button;
                        draggedSlots.Clear();
                        draggedSlots.Add(hoveredSlotIndex);
                        originalMouseItemCount = mouseItem.count;
                    }
                }
                else if (!windowRect.Contains(e.mousePosition) && !mouseItem.IsEmpty)
                {
                    DropItem(mouseItem.block, mouseItem.count, mouseItem.durability);
                    mouseItem.Clear();
                }
                break;

            case EventType.MouseDrag:
                if (isDragging && hoveredSlotIndex != -1) draggedSlots.Add(hoveredSlotIndex);
                break;

            case EventType.MouseUp:
                if (isDragging)
                {
                    if (draggedSlots.Count == 1) DoClick(hoveredSlotIndex, dragButton);
                    else DoDrag();
                    isDragging = false;
                    draggedSlots.Clear();
                }
                break;

            case EventType.KeyDown:
                if (hoveredSlotIndex != -1 && hoveredSlotIndex < 27 && e.keyCode >= KeyCode.Alpha1 && e.keyCode <= KeyCode.Alpha9)
                {
                    int targetHotbar = 27 + (e.keyCode - KeyCode.Alpha1);
                    InventorySlot temp = ctrl.inventory[hoveredSlotIndex].Clone();

                    ctrl.inventory[hoveredSlotIndex].block = ctrl.inventory[targetHotbar].block;
                    ctrl.inventory[hoveredSlotIndex].count = ctrl.inventory[targetHotbar].count;
                    ctrl.inventory[hoveredSlotIndex].durability = ctrl.inventory[targetHotbar].durability;

                    ctrl.inventory[targetHotbar].block = temp.block;
                    ctrl.inventory[targetHotbar].count = temp.count;
                    ctrl.inventory[targetHotbar].durability = temp.durability;
                    e.Use();
                }
                break;
        }

        if (!mouseItem.IsEmpty)
        {
            Rect mouseRect = new Rect(e.mousePosition.x - slotSize / 2, e.mousePosition.y - slotSize / 2, slotSize, slotSize);
            ItemVisuals.DrawIcon(new Rect(mouseRect.x + 8, mouseRect.y + 8, mouseRect.width - 16, mouseRect.height - 16), mouseItem.block);
            GUI.color = Color.white;

            if (mouseItem.block.maxToolUses > 0)
            {
                float durPct = (float)mouseItem.durability / mouseItem.block.maxToolUses;
                Rect bg = new Rect(mouseRect.x + 4, mouseRect.y + mouseRect.height - 8, mouseRect.width - 8, 4);
                Rect fg = new Rect(mouseRect.x + 4, mouseRect.y + mouseRect.height - 8, (mouseRect.width - 8) * durPct, 4);
                GUI.color = Color.black; GUI.DrawTexture(bg, Texture2D.whiteTexture);
                GUI.color = Color.Lerp(Color.red, Color.green, durPct); GUI.DrawTexture(fg, Texture2D.whiteTexture);
                GUI.color = Color.white;
            }
            else
            {
                GUIStyle textStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerRight, fontSize = 14, fontStyle = FontStyle.Bold };
                GUI.Label(mouseRect, $"<color=yellow>{mouseItem.count}</color>", textStyle);
            }
        }
    }

    private void DrawSlot(int index, Rect rect)
    {
        InventorySlot slot = ctrl.inventory[index];
        BlockData renderBlock = slot.block;
        int renderCount = slot.count;
        int renderDur = slot.durability;

        if (isDragging && draggedSlots.Contains(index) && !mouseItem.IsEmpty)
        {
            if (slot.IsEmpty || slot.block == mouseItem.block)
            {
                renderBlock = mouseItem.block;
                renderDur = mouseItem.durability;
                if (dragButton == 0) renderCount += (originalMouseItemCount / draggedSlots.Count);
                else if (dragButton == 1) renderCount += 1;
            }
        }

        DrawInventorySlot(rect, renderBlock, renderCount, renderDur, !ctrl.EmptyHandSelected && index == 27 + ctrl.currentSlotIndex);
    }

    internal static void DrawInventorySlot(Rect rect, BlockData block, int count, int durability, bool highlighted)
    {
        Color previous = GUI.color;
        GUI.Box(rect, "");

        if (highlighted)
        {
            GUI.color = new Color(1, 1, 0, 0.4f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
        }

        if (block != null && count > 0)
        {
            float inset = rect.width / 6f;
            Rect iconRect = new Rect(rect.x + inset, rect.y + inset, rect.width - 2 * inset, rect.height - 2 * inset);
            ItemVisuals.DrawIcon(iconRect, block);
            GUI.color = Color.white;

            if (block.maxToolUses > 0)
            {
                float durPct = Mathf.Clamp01((float)durability / block.maxToolUses);
                Rect bg = new Rect(rect.x + inset * 0.5f, rect.yMax - inset, rect.width - inset, inset * 0.5f);
                Rect fg = new Rect(bg.x, bg.y, bg.width * durPct, bg.height);

                GUI.color = Color.black;
                GUI.DrawTexture(bg, Texture2D.whiteTexture);
                GUI.color = Color.Lerp(Color.red, Color.green, durPct);
                GUI.DrawTexture(fg, Texture2D.whiteTexture);
                GUI.color = Color.white;
            }
            else if (count > 1)
            {
                slotCountStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerRight, fontStyle = FontStyle.Bold };
                slotCountStyle.fontSize = Mathf.Clamp(Mathf.RoundToInt(rect.width * 14f / 48f), 9, 14);
                GUI.Label(rect, $"<color=yellow>{count}</color>", slotCountStyle);
            }
        }
        GUI.color = previous;
    }

    private static GUIStyle slotCountStyle;

    private void DoClick(int index, int button)
    {
        if (index == -1) return;
        InventorySlot slot = ctrl.inventory[index];

        if (mouseItem.IsEmpty)
        {
            if (!slot.IsEmpty)
            {
                if (button == 0) { mouseItem = slot.Clone(); slot.Clear(); }
                else if (button == 1) { mouseItem = slot.Clone(); mouseItem.count = Mathf.CeilToInt(slot.count / 2f); slot.count -= mouseItem.count; if (slot.count == 0) slot.Clear(); }
            }
        }
        else
        {
            if (slot.IsEmpty)
            {
                if (button == 0) { slot.block = mouseItem.block; slot.count = mouseItem.count; slot.durability = mouseItem.durability; mouseItem.Clear(); }
                else if (button == 1) { slot.block = mouseItem.block; slot.count = 1; slot.durability = mouseItem.durability; mouseItem.count--; if (mouseItem.count == 0) mouseItem.Clear(); }
            }
            else if (slot.block == mouseItem.block && slot.block.maxToolUses <= 0)
            {
                if (button == 0)
                {
                    int space = slot.MaxStack - slot.count;
                    int transfer = Mathf.Min(space, mouseItem.count);
                    slot.count += transfer; mouseItem.count -= transfer;
                    if (mouseItem.count == 0) mouseItem.Clear();
                }
                else if (button == 1)
                {
                    if (slot.count < slot.MaxStack) { slot.count++; mouseItem.count--; if (mouseItem.count == 0) mouseItem.Clear(); }
                }
            }
            else if (button == 0)
            {
                InventorySlot temp = slot.Clone();
                slot.block = mouseItem.block; slot.count = mouseItem.count; slot.durability = mouseItem.durability;
                mouseItem = temp;
            }
        }
    }

    private void DoDrag()
    {
        if (mouseItem.IsEmpty || mouseItem.block.maxToolUses > 0) return;

        List<InventorySlot> validSlots = new List<InventorySlot>();
        foreach (int i in draggedSlots)
        {
            InventorySlot slot = ctrl.inventory[i];
            if (slot.IsEmpty || slot.block == mouseItem.block) validSlots.Add(slot);
        }

        if (validSlots.Count == 0) return;

        if (dragButton == 0)
        {
            int amountPerSlot = originalMouseItemCount / validSlots.Count;
            if (amountPerSlot > 0)
            {
                foreach (var slot in validSlots)
                {
                    int space = slot.IsEmpty ? 64 : slot.MaxStack - slot.count;
                    int transfer = Mathf.Min(amountPerSlot, space);
                    if (slot.IsEmpty) { slot.block = mouseItem.block; slot.durability = mouseItem.durability; }
                    slot.count += transfer;
                    mouseItem.count -= transfer;
                }
            }
        }
        else if (dragButton == 1)
        {
            foreach (var slot in validSlots)
            {
                if (mouseItem.count <= 0) break;
                int space = slot.IsEmpty ? 64 : slot.MaxStack - slot.count;
                if (space > 0)
                {
                    if (slot.IsEmpty) { slot.block = mouseItem.block; slot.durability = mouseItem.durability; }
                    slot.count += 1;
                    mouseItem.count -= 1;
                }
            }
        }
        if (mouseItem.count <= 0) mouseItem.Clear();
    }

    private void GatherItemsToMouse()
    {
        if (mouseItem.IsEmpty || mouseItem.block.maxToolUses > 0) return;

        int needed = mouseItem.MaxStack - mouseItem.count;
        if (needed <= 0) return;

        for (int i = 0; i < 36; i++)
        {
            InventorySlot slot = ctrl.inventory[i];
            if (slot.IsEmpty || slot.block != mouseItem.block) continue;

            int amountToTake = Mathf.Min(needed, slot.count);
            mouseItem.count += amountToTake;
            slot.count -= amountToTake;
            needed -= amountToTake;

            if (slot.count <= 0) slot.Clear();
            if (needed <= 0) break;
        }
    }
}