using System;
using UnityEngine;

public enum MiningPickupMode { Off, AfterEachBlock, AfterOrder }
public enum PawnZoneKind { Home, Avoid, Forbidden, Allowed, Hunting }

[Serializable]
public sealed class PawnZone
{
    public const float DefaultTintOpacity = 0.095f;

    public PawnZoneKind kind;
    public Vector3Int min;
    public Vector3Int max;
    public string Name { get; set; }
    public Color Tint { get; set; }
    public Color OutlineColor { get; set; }
    public bool ShowTint { get; set; } = true;
    public bool ShowOutline { get; set; }
    public bool IsDeleted { get; private set; }

    public void Delete() => IsDeleted = true;

    public PawnZone(PawnZoneKind kind, Vector3Int a, Vector3Int b)
    {
        this.kind = kind;
        min = Vector3Int.Min(a, b);
        max = Vector3Int.Max(a, b);
        Name = kind.ToString();
        OutlineColor = DefaultColor(kind);
        Tint = new Color(OutlineColor.r, OutlineColor.g, OutlineColor.b, DefaultTintOpacity);
    }

    public static Color DefaultColor(PawnZoneKind kind)
    {
        switch (kind)
        {
            case PawnZoneKind.Home: return new Color(0.20f, 0.90f, 0.35f);
            case PawnZoneKind.Allowed: return new Color(0.15f, 0.70f, 1f);
            case PawnZoneKind.Avoid: return new Color(1f, 0.75f, 0.16f);
            case PawnZoneKind.Forbidden: return new Color(1f, 0.24f, 0.25f);
            case PawnZoneKind.Hunting: return new Color(0.90f, 0.30f, 0.75f);
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown zone kind.");
        }
    }

    // Zones mark map columns, so stairs and other elevations obey the same rules.
    public bool Contains(Vector3Int cell) => DistanceTo(cell) == 0;

    public int DistanceTo(Vector3Int cell)
    {
        return Mathf.Abs(cell.x - Mathf.Clamp(cell.x, min.x, max.x)) +
               Mathf.Abs(cell.z - Mathf.Clamp(cell.z, min.z, max.z));
    }
}
