using System;
using System.Collections.Generic;
using UnityEngine;

public sealed class WorldNameGenerator
{
    private readonly string[] descriptors;
    private readonly string[] landmarks;
    private readonly System.Random random;

    public WorldNameGenerator(string descriptorsText, string landmarksText, System.Random random)
    {
        descriptors = ParsePool(descriptorsText, "descriptors");
        landmarks = ParsePool(landmarksText, "landmarks");
        this.random = random ?? throw new ArgumentNullException(nameof(random));
    }

    public static WorldNameGenerator Load()
    {
        TextAsset descriptors = Resources.Load<TextAsset>("WorldDescriptors");
        TextAsset landmarks = Resources.Load<TextAsset>("WorldLandmarkNames");
        if (descriptors == null || landmarks == null)
            throw new InvalidOperationException("World name resources are missing. Enter a name manually.");
        return new WorldNameGenerator(descriptors.text, landmarks.text, new System.Random());
    }

    public string Generate(IEnumerable<WorldSlot> existingWorlds, string previousName = null)
    {
        if (existingWorlds == null) throw new ArgumentNullException(nameof(existingWorlds));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WorldSlot world in existingWorlds)
            if (world != null && !string.IsNullOrWhiteSpace(world.name) && !world.legacy)
                used.Add(world.name.Trim());

        int total = checked(descriptors.Length * landmarks.Length);
        int start = random.Next(total);
        for (int i = 0; i < total; i++)
        {
            int index = (start + i) % total;
            string name = descriptors[index / landmarks.Length] + " " + landmarks[index % landmarks.Length];
            if (name.Length <= WorldLibrary.MaxWorldNameLength && !used.Contains(name) &&
                !string.Equals(name, previousName, StringComparison.OrdinalIgnoreCase))
                return name;
        }
        throw new InvalidOperationException("No unused world name is available. Enter a name manually.");
    }

    private static string[] ParsePool(string text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("World name " + label + " are empty. Enter a name manually.");
        var items = new List<string>();
        foreach (string line in text.Split('\n'))
        {
            string item = line.Trim();
            if (item.Length == 0) continue;
            foreach (char character in item)
                if (char.IsControl(character))
                    throw new InvalidOperationException("World name " + label + " contain invalid characters.");
            items.Add(item);
        }
        if (items.Count == 0)
            throw new InvalidOperationException("World name " + label + " are empty. Enter a name manually.");
        return items.ToArray();
    }
}
