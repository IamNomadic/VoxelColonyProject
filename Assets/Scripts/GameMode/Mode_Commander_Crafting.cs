using System;
using UnityEngine;

public partial class Mode_Commander
{
    private CraftingBill selectedCraftBill;
    private CraftingBillMode craftBillMode;
    private string craftBillQuantity = "10";
    private string craftBillResumeAt = "5";

    private void SelectCraftBill(CraftingBill bill)
    {
        selectedCraftBill = bill;
        selectedCraftRecipe = null;
        craftBillMode = bill.Mode;
        craftBillQuantity = bill.Quantity.ToString();
        craftBillResumeAt = bill.ResumeAt.ToString();
    }

    private void DrawStationBills(BlockData station, Pawn selectedWorker)
    {
        var crafting = ctrl.world.Crafting;
        if (selectedCraftBill != null && (!crafting.Contains(selectedCraftBill) ||
                                          selectedCraftBill.Station != craftStation)) selectedCraftBill = null;
        GUILayout.Label("Station work orders (top first; unavailable bills are skipped)");
        bool any = false;
        // Buttons can reorder or delete bills while drawing this list.
        foreach (var bill in new System.Collections.Generic.List<CraftingBill>(crafting.Bills))
        {
            if (bill.Station != craftStation) continue;
            any = true;
            long stock = crafting.CountStock(bill.Recipe.output);
            bool wantsWork = bill.WantsWork(stock);
            string status = bill.Suspended ? "Suspended" :
                bill.IsComplete ? "Complete" :
                bill.Mode == CraftingBillMode.MaintainStock && !wantsWork ? $"Waiting until stock <= {bill.ResumeAt}" :
                "Active / waiting for worker or ingredients";
            string amount = bill.Mode == CraftingBillMode.MakeQuantity ? $"{bill.Quantity} items left" :
                bill.Mode == CraftingBillMode.Forever ? "Forever" : $"Stock {stock} / {bill.Quantity}";
            GUILayout.BeginVertical(GUI.skin.box);
            if (GUILayout.Button($"{bill.Recipe.output.blockName}: {amount}"))
                SelectCraftBill(bill);
            GUILayout.Label(status);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Up")) crafting.Move(bill, -1);
            if (GUILayout.Button("Down")) crafting.Move(bill, 1);
            if (GUILayout.Button(bill.Suspended ? "Resume" : "Suspend"))
            {
                bill.Suspended = !bill.Suspended;
                if (bill.Suspended) PawnJobTracker.CancelBillWork(bill);
            }

            if (GUILayout.Button("Delete"))
            {
                crafting.Delete(bill);
                if (selectedCraftBill == bill) selectedCraftBill = null;
            }

            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        if (!any) GUILayout.Label("No bills. Choose a recipe below to add one.");
        if (selectedCraftBill == null) return;
        GUILayout.Label($"Edit bill: {selectedCraftBill.Recipe.output.blockName}");
        GUILayout.Label(
            $"Worker: {(selectedCraftBill.Worker != null ? PawnLabel(selectedCraftBill.Worker) : "Any colonist")}");
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Any colonist")) crafting.AssignWorker(selectedCraftBill, null);
        bool enabled = GUI.enabled;
        GUI.enabled = enabled && selectedWorker != null;
        if (GUILayout.Button("Only selected colonist")) crafting.AssignWorker(selectedCraftBill, selectedWorker);
        GUI.enabled = enabled;
        GUILayout.EndHorizontal();
        bool valid = DrawCraftBillSettings(out int quantity, out int resumeAt);
        GUI.enabled = enabled && valid && station != null;
        if (GUILayout.Button("Apply bill settings"))
        {
            selectedCraftBill.Configure(craftBillMode, quantity, resumeAt);
            ShowOrderMessage("Bill settings updated.");
        }

        GUI.enabled = enabled;
        GUILayout.Space(10f);
    }

    private bool DrawCraftBillSettings(out int quantity, out int resumeAt)
    {
        GUILayout.Label("Order mode");
        if (GUILayout.Toggle(craftBillMode == CraftingBillMode.MakeQuantity, "Make quantity (count down items)"))
            craftBillMode = CraftingBillMode.MakeQuantity;
        if (GUILayout.Toggle(craftBillMode == CraftingBillMode.MaintainStock, "Maintain stock (persistent)"))
            craftBillMode = CraftingBillMode.MaintainStock;
        if (GUILayout.Toggle(craftBillMode == CraftingBillMode.Forever, "Make forever"))
            craftBillMode = CraftingBillMode.Forever;
        quantity = 1;
        resumeAt = 0;
        if (craftBillMode != CraftingBillMode.Forever)
        {
            GUILayout.Label(craftBillMode == CraftingBillMode.MakeQuantity
                ? "Items to make / remaining"
                : "Target stock");
            craftBillQuantity = GUILayout.TextField(craftBillQuantity, 10);
            if (!int.TryParse(craftBillQuantity, out quantity) || quantity <= 0)
            {
                GUILayout.Label("Enter a whole quantity from 1 to 2147483647.");
                return false;
            }
        }

        if (craftBillMode == CraftingBillMode.MaintainStock)
        {
            GUILayout.Label("Restart when stock is at or below");
            craftBillResumeAt = GUILayout.TextField(craftBillResumeAt, 10);
            if (!int.TryParse(craftBillResumeAt, out resumeAt) || resumeAt < 0 || resumeAt >= quantity)
            {
                GUILayout.Label("Restart stock must be zero or more and smaller than the target.");
                return false;
            }

            GUILayout.Label(
                "Refill to target, then wait for the lower restart level. Counts colonist inventories and loose items throughout this world.");
        }

        GUILayout.Label("Recipes finish whole batches; the last batch can exceed the requested items.");
        return true;
    }

    private void DrawAddCraftBill(BlockData station)
    {
        bool valid = DrawCraftBillSettings(out int quantity, out int resumeAt);
        bool enabled = GUI.enabled;
        GUI.enabled = enabled && valid && station != null && selectedCraftRecipe.IsValid(out _);
        if (GUILayout.Button("Add work order"))
        {
            try
            {
                var recipe = CraftingRecipe.Resolve(selectedCraftRecipe.name);
                var bill = ctrl.world.Crafting.Add(craftStation, recipe, craftBillMode, quantity, resumeAt);
                SelectCraftBill(bill);
                ShowOrderMessage("Station bill added. Enable Crafting in Work to assign priority.");
            }
            catch (System.IO.InvalidDataException exception)
            {
                Debug.LogError(exception.Message);
                ShowOrderMessage(exception.Message);
            }
            catch (InvalidOperationException exception)
            {
                Debug.LogWarning(exception.Message);
                ShowOrderMessage(exception.Message);
            }
        }

        GUI.enabled = enabled;
    }
}