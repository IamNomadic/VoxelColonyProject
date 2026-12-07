using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

[CreateAssetMenu(fileName = "NewRecipe", menuName = "Voxel/Crafting Recipe")]
public sealed class CraftingRecipe : ScriptableObject
{
    [Serializable]
    public struct Ingredient
    {
        public BlockData item;
        [Min(1)] public int count;
    }

    [Min(0), Tooltip("Tier 0 can be crafted without a station.")] public int tier = 1;
    public CraftingStationType stationType;
    [Min(0.1f)] public float craftSeconds = 5f;
    public Ingredient[] ingredients;
    public BlockData output;
    [Min(1)] public int outputCount = 1;

    public bool IsValid(out string error)
    {
        if (tier < 0 || !Enum.IsDefined(typeof(CraftingStationType), stationType) ||
            craftSeconds <= 0f || float.IsNaN(craftSeconds) || float.IsInfinity(craftSeconds) ||
            output == null || outputCount < 1 || ingredients == null || ingredients.Length == 0)
        {
            error = $"Recipe '{name}' has an invalid tier, duration, output, or ingredient list.";
            return false;
        }
        var counts = new Dictionary<BlockData, long>();
        foreach (var ingredient in ingredients)
        {
            if (ingredient.item == null || ingredient.count < 1)
            {
                error = $"Recipe '{name}' has an invalid ingredient.";
                return false;
            }
            counts.TryGetValue(ingredient.item, out long count);
            counts[ingredient.item] = count + ingredient.count;
            if (counts[ingredient.item] > int.MaxValue)
            {
                error = $"Recipe '{name}' requires too many of one ingredient.";
                return false;
            }
        }
        error = null;
        return true;
    }

    public static CraftingRecipe[] LoadAll()
    {
        var recipes = Resources.LoadAll<CraftingRecipe>("CraftingRecipes");
        Array.Sort(recipes, (a, b) => string.CompareOrdinal(a.name, b.name));
        return recipes;
    }

    public bool CanCraftAt(BlockData station)
        => tier == 0 ? station == null : station != null &&
           station.craftingTier >= tier && station.stationType == stationType;

    public static CraftingRecipe Resolve(string key)
    {
        if (string.IsNullOrEmpty(key)) throw new InvalidDataException("A crafting job is missing its recipe.");
        CraftingRecipe result = null;
        foreach (var recipe in LoadAll())
            if (recipe.name == key)
            {
                if (result != null) throw new InvalidDataException($"Duplicate crafting recipe name '{key}'.");
                result = recipe;
            }
        if (result == null) throw new InvalidDataException($"Unknown crafting recipe '{key}'.");
        if (!result.IsValid(out string error)) throw new InvalidDataException(error);
        if (BlockManager.Instance == null || BlockManager.Instance.FindByKey(result.output.name) != result.output)
            throw new InvalidDataException($"Recipe '{key}' has an unregistered output item.");
        foreach (var ingredient in result.ingredients)
            if (BlockManager.Instance.FindByKey(ingredient.item.name) != ingredient.item)
                throw new InvalidDataException($"Recipe '{key}' has an unregistered ingredient '{ingredient.item.name}'.");
        return result;
    }

    public Dictionary<BlockData, int> RequiredItems()
    {
        var required = new Dictionary<BlockData, int>();
        foreach (var ingredient in ingredients)
        {
            required.TryGetValue(ingredient.item, out int count);
            required[ingredient.item] = checked(count + ingredient.count);
        }
        return required;
    }

    public bool TryTakeInventoryIngredients(InventorySlot[] inventory, bool consume)
    {
        if (!IsValid(out string error)) throw new InvalidOperationException(error);
        if (inventory == null) throw new ArgumentNullException(nameof(inventory));
        var needed = RequiredItems();
        foreach (var slot in inventory)
            if (slot != null && !slot.IsEmpty && needed.TryGetValue(slot.block, out int count))
                needed[slot.block] = Math.Max(0, count - slot.count);
        foreach (int count in needed.Values)
            if (count > 0) return false;
        if (!consume) return true;
        needed = RequiredItems();
        foreach (var slot in inventory)
        {
            if (slot == null || slot.IsEmpty || !needed.TryGetValue(slot.block, out int count)) continue;
            int amount = Math.Min(count, slot.count);
            needed[slot.block] -= amount;
            slot.count -= amount;
            if (slot.count == 0) slot.Clear();
        }
        return true;
    }
}
