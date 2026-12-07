using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

[Serializable]
public sealed class WorldSlot
{
    public string name;
    public string id;
    public bool hasBeenSaved;
    public bool hasInitialSeed;
    public float initialWarp;
    public float initialBiome;
    public int initialSeed;

    [NonSerialized] public string savePath;
    [NonSerialized] public string metadataPath;
    [NonSerialized] public bool legacy;
}

public sealed class WorldLibrary
{
    public const int MaxWorldNameLength = 60;
    private readonly string root;

    public WorldLibrary(string persistentPath)
    {
        root = Path.Combine(persistentPath, "Worlds");
        LegacyRoot = persistentPath;
    }

    private string LegacyRoot { get; }
    public string LastWarning { get; private set; }

    public List<WorldSlot> ListWorlds()
    {
        var worlds = new List<WorldSlot>();
        LastWarning = null;
        if (Directory.Exists(root))
        {
            foreach (string directory in Directory.GetDirectories(root))
            {
                string metadata = Path.Combine(directory, "world.json");
                try
                {
                    if (!File.Exists(metadata))
                        throw new InvalidDataException("World metadata is missing: " + metadata);
                    WorldSlot slot = JsonUtility.FromJson<WorldSlot>(File.ReadAllText(metadata));
                    if (slot == null || string.IsNullOrWhiteSpace(slot.name) ||
                        !Guid.TryParseExact(slot.id, "N", out _) ||
                        !string.Equals(slot.id, Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid world metadata: " + metadata);
                    slot.metadataPath = metadata;
                    slot.savePath = Path.Combine(directory, "world.save");
                    worlds.Add(slot);
                }
                catch (IOException error) { Warn(error.Message); }
                catch (UnauthorizedAccessException error) { Warn(error.Message); }
                catch (ArgumentException error) { Warn(error.Message); }
            }
        }

        if (Directory.Exists(LegacyRoot))
        {
            foreach (string path in Directory.GetFiles(LegacyRoot, "World1*.save"))
            {
                string file = Path.GetFileName(path);
                if (!string.Equals(file, "World1.save", StringComparison.OrdinalIgnoreCase) &&
                    !System.Text.RegularExpressions.Regex.IsMatch(file, @"^World1\.chunk(8|16|32)\.save$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    continue;
                worlds.Add(new WorldSlot
                {
                    name = Path.GetFileNameWithoutExtension(path) + " (legacy)",
                    savePath = path,
                    legacy = true,
                    hasBeenSaved = true
                });
            }
        }
        worlds.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));
        return worlds;
    }

    private void Warn(string message)
    {
        Debug.LogError(message);
        LastWarning = "Some worlds could not be listed. See the console for details. " + message;
    }

    public WorldSlot CreateWorld(string name, WorldSeed? seed = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Enter a world name.");
        name = name.Trim();
        if (name.Length > MaxWorldNameLength)
            throw new ArgumentException("World names must be 60 characters or fewer.");
        foreach (char c in name)
            if (char.IsControl(c)) throw new ArgumentException("World names cannot contain control characters.");
        foreach (WorldSlot existing in ListWorlds())
            if (!existing.legacy && string.Equals(existing.name, name, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A world with that name already exists.");

        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        var slot = new WorldSlot
        {
            name = name,
            id = id,
            metadataPath = Path.Combine(directory, "world.json"),
            savePath = Path.Combine(directory, "world.save")
        };
        if (seed.HasValue)
        {
            slot.hasInitialSeed = true;
            slot.initialWarp = seed.Value.warp;
            slot.initialBiome = seed.Value.biome;
            slot.initialSeed = seed.Value.seed;
        }
        File.WriteAllText(slot.metadataPath, JsonUtility.ToJson(slot, true));
        return slot;
    }

    public static WorldSeed ReadWorldSeed(WorldSlot slot)
    {
        if (slot == null) throw new ArgumentNullException(nameof(slot));
        if (!File.Exists(slot.savePath))
        {
            if (!slot.hasBeenSaved && slot.hasInitialSeed)
                return new WorldSeed(slot.initialWarp, slot.initialBiome, slot.initialSeed);
            throw new InvalidDataException("This world has not been saved yet and has no seed to recreate.");
        }
        using (var reader = new BinaryReader(File.OpenRead(slot.savePath)))
        {
            float warp = reader.ReadSingle();
            float biome = reader.ReadSingle();
            int seed = reader.ReadInt32();
            if (float.IsNaN(warp) || float.IsInfinity(warp) || float.IsNaN(biome) || float.IsInfinity(biome))
                throw new InvalidDataException("The saved world seed is invalid.");
            return new WorldSeed(warp, biome, seed);
        }
    }

    public static void MarkSaved(WorldSlot slot)
    {
        if (slot == null || slot.legacy || slot.hasBeenSaved) return;
        slot.hasBeenSaved = true;
        string temp = slot.metadataPath + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonUtility.ToJson(slot, true));
            File.Replace(temp, slot.metadataPath, null);
        }
        catch (IOException)
        {
            slot.hasBeenSaved = false;
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            slot.hasBeenSaved = false;
            throw;
        }
    }

    public static string ThumbnailPath(WorldSlot slot)
    {
        if (slot == null || string.IsNullOrEmpty(slot.savePath))
            throw new ArgumentException("World has no save path.");
        return slot.savePath + ".png";
    }

    public void DeleteWorld(WorldSlot slot)
    {
        if (slot == null) throw new ArgumentNullException(nameof(slot));
        if (WorldSession.Active != null && !string.IsNullOrEmpty(slot.savePath) &&
            PathsEqual(WorldSession.Active.savePath, slot.savePath))
            throw new InvalidOperationException("Cannot delete the active world.");

        if (slot.legacy)
        {
            string file = Path.GetFileName(slot.savePath);
            if (!System.Text.RegularExpressions.Regex.IsMatch(file, @"^World1(?:\.chunk(?:8|16|32))?\.save$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                !PathsEqual(slot.savePath, Path.Combine(LegacyRoot, file)))
                throw new ArgumentException("Invalid legacy world path.");
            File.Delete(ThumbnailPath(slot));
            File.Delete(ThumbnailPath(slot) + ".tmp");
            File.Delete(slot.savePath + ".tmp");
            File.Delete(slot.savePath);
            return;
        }

        if (!Guid.TryParseExact(slot.id, "N", out _))
            throw new ArgumentException("Invalid world ID.");
        string directory = Path.Combine(root, slot.id);
        string save = Path.Combine(directory, "world.save");
        string metadata = Path.Combine(directory, "world.json");
        if (!PathsEqual(slot.savePath, save) || !PathsEqual(slot.metadataPath, metadata))
            throw new ArgumentException("World paths do not match its ID.");
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("World directory is missing.");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Cannot delete a linked world directory.");

        string[] allowed = { save, save + ".tmp", save + ".png", save + ".png.tmp",
            metadata, metadata + ".tmp" };
        foreach (string entry in Directory.GetFileSystemEntries(directory))
        {
            bool known = false;
            foreach (string path in allowed)
                if (PathsEqual(entry, path)) { known = true; break; }
            if (!known || Directory.Exists(entry))
                throw new IOException("World directory contains unexpected data: " + entry);
        }
        foreach (string path in allowed) File.Delete(path);
        Directory.Delete(directory);
    }

    private static bool PathsEqual(string first, string second)
    {
        return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
            StringComparison.OrdinalIgnoreCase);
    }
}

public readonly struct WorldSeed
{
    public readonly float warp;
    public readonly float biome;
    public readonly int seed;

    public WorldSeed(float warp, float biome, int seed)
    {
        this.warp = warp;
        this.biome = biome;
        this.seed = seed;
    }
}

public static class WorldSession
{
    public static WorldSlot Active { get; private set; }
    public static string TitleError { get; set; }
    public static bool CapturingThumbnail { get; set; }
    public static void Select(WorldSlot slot) => Active = slot ?? throw new ArgumentNullException(nameof(slot));
    public static void Clear() => Active = null;
}
