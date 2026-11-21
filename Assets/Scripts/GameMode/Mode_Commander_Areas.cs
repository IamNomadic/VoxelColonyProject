using System;
using UnityEngine;

public partial class Mode_Commander
{
    private static readonly string[] areaFaceLabels = { "X-", "X+", "Y-", "Y+", "Z-", "Z+" };
    private readonly Rect[] areaHandles = new Rect[6];
    private readonly Vector2[] areaHandleAnchors = new Vector2[6];
    private int selectedAreaFace = -1;
    private int draggingAreaFace = -1;
    private Vector2 areaDragStart;
    private Vector2 areaDragDirection;
    private float areaDragPixelsPerCell;
    private Vector3Int areaPreviewMin;
    private Vector3Int areaPreviewMax;

    private bool TrySelectArea(Ray ray, bool hitWorld, RaycastHit hit)
    {
        float maxDistance = hitWorld ? hit.distance + 0.02f : ctrl.interactionRange;
        float nearest = float.PositiveInfinity;
        long smallest = long.MaxValue;
        PawnZone zoneHit = null;
        ColonyWorkOrder orderHit = null;
        bool hitTerrain = hitWorld && hit.collider.GetComponentInParent<Chunk>() != null;
        Vector3Int terrainCell = hitTerrain ? Vector3Int.FloorToInt(hit.point - hit.normal * 0.05f) : default;

        bool IsBetterHit(float distance, Vector3Int min, Vector3Int max, bool footprint)
        {
            long size = DesignationCellCount(min, max, footprint);
            if (distance > maxDistance || distance > nearest + 0.02f ||
                (Mathf.Abs(distance - nearest) <= 0.02f && size >= smallest)) return false;
            nearest = distance;
            smallest = size;
            return true;
        }

        if (showOrders)
            foreach (var order in colonyOrders)
            {
                if (order.IsCancelled || (!order.ShowTint && !order.ShowOutline) ||
                    !AreaBounds(order.Min, order.Max).IntersectRay(ray, out float distance) ||
                    !IsBetterHit(distance, order.Min, order.Max, false)) continue;
                orderHit = order;
            }

        if (showZones)
            foreach (var zone in colonyZones)
            {
                float distance = float.PositiveInfinity;
                if (zone.ShowOutline && AreaBounds(zone.min, zone.max).IntersectRay(ray, out float outlineHit))
                    distance = outlineHit;
                if (hitTerrain && zone.ShowTint && zone.Contains(terrainCell))
                    distance = Mathf.Min(distance, hit.distance);
                if (!IsBetterHit(distance, zone.min, zone.max, true)) continue;
                zoneHit = zone;
                orderHit = null;
            }

        if (zoneHit == null && orderHit == null) return false;
        selectedAreaFace = -1;
        if (zoneHit != null)
        {
            selectedZone = zoneHit;
            OpenManagement(ManagementTab.Zones);
        }
        else
        {
            selectedOrder = orderHit;
            OpenManagement(ManagementTab.Orders);
        }
        return true;
    }

    private static Bounds AreaBounds(Vector3Int min, Vector3Int max)
    {
        var bounds = new Bounds();
        bounds.SetMinMax(min, (Vector3)max + Vector3.one);
        return bounds;
    }

    private bool TryGetSelectedArea(out Vector3Int min, out Vector3Int max, out bool footprint)
    {
        min = max = default;
        footprint = managementTab == ManagementTab.Zones;
        if (currentState != CommanderState.Menu) return false;
        if (footprint && selectedZone != null)
        {
            min = selectedZone.min;
            max = selectedZone.max;
            return true;
        }
        if (managementTab != ManagementTab.Orders || selectedOrder == null || selectedOrder.IsCancelled) return false;
        min = selectedOrder.Min;
        max = selectedOrder.Max;
        return true;
    }

    private bool HandleAreaFaceInput(bool overPanels)
    {
        if (!TryGetSelectedArea(out var min, out var max, out bool footprint))
        {
            draggingAreaFace = -1;
            return false;
        }

        Vector2 mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        if (draggingAreaFace >= 0)
        {
            if (Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(1))
            {
                draggingAreaFace = -1;
                return true;
            }

            float pixels = Vector2.Dot(mouse - areaDragStart, areaDragDirection);
            int cells = Mathf.Abs(pixels) < SelectionDragThreshold ? 0 : Mathf.RoundToInt(pixels / areaDragPixelsPerCell);
            areaPreviewMin = min;
            areaPreviewMax = max;
            MoveAreaFace(ref areaPreviewMin, ref areaPreviewMax, draggingAreaFace, cells, footprint);
            if (Input.GetMouseButtonUp(0))
            {
                draggingAreaFace = -1;
                if (!overPanels) ApplyAreaResize(min, max, areaPreviewMin, areaPreviewMax, footprint);
            }
            else if (!Input.GetMouseButton(0)) draggingAreaFace = -1;
            return true;
        }

        if (overPanels || isDraggingSelect || !Input.GetMouseButtonDown(0)) return false;
        Bounds bounds = AreaBounds(min, max);
        LayoutAreaHandles(bounds, footprint);
        for (int face = 0; face < areaHandles.Length; face++)
        {
            if (!areaHandles[face].Contains(mouse)) continue;
            draggingAreaFace = selectedAreaFace = face;
            areaDragStart = mouse;
            areaPreviewMin = min;
            areaPreviewMax = max;
            var camera = ctrl.mainCamera;
            Vector3 center = AreaFaceCenter(bounds, face);
            Vector3 outward = Vector3.zero;
            outward[face / 2] = face % 2 == 0 ? -1 : 1;
            Vector2 projected = areaHandleAnchors[face] - AreaScreenPoint(camera.WorldToScreenPoint(center - outward));
            Vector2 unitUp = areaHandleAnchors[face] - AreaScreenPoint(camera.WorldToScreenPoint(center - camera.transform.up));
            // A face viewed head-on has no projected normal. Drag up to grow it instead.
            float projectedLength = projected.magnitude;
            float upLength = unitUp.magnitude;
            areaDragDirection = projectedLength < Mathf.Max(1f, upLength * 0.25f) ? Vector2.down : projected.normalized;
            areaDragPixelsPerCell = Mathf.Max(8f, Mathf.Max(projectedLength, upLength * 0.5f));
            return true;
        }
        return false;
    }

    private void ApplyAreaResize(Vector3Int min, Vector3Int max, Vector3Int newMin, Vector3Int newMax, bool footprint)
    {
        if (min == newMin && max == newMax) return;
        if (footprint)
        {
            selectedZone.min = newMin;
            selectedZone.max = newMax;
            RemoveAreaTintMeshes(selectedZone);
        }
        else
        {
            selectedOrder.ResizeArea(newMin, newMax);
            RemoveAreaTintMeshes(selectedOrder);
        }
    }

    private static void MoveAreaFace(ref Vector3Int min, ref Vector3Int max, int face, int cells, bool footprint)
    {
        int axis = face / 2;
        long crossSection = 1;
        for (int other = 0; other < 3; other++)
            if (other != axis && (!footprint || other != 1))
                crossSection *= (long)max[other] - min[other] + 1;
        long limit = Math.Max(1, MaxDesignationCells / crossSection);
        if (face % 2 == 0)
        {
            long lower = Math.Max(axis == 1 ? 0 : int.MinValue, max[axis] - limit + 1);
            min[axis] = (int)Math.Max(lower, Math.Min(max[axis], (long)min[axis] - cells));
        }
        else
        {
            long upper = Math.Min(axis == 1 ? Chunk.WORLD_HEIGHT - 1 : int.MaxValue, min[axis] + limit - 1);
            max[axis] = (int)Math.Min(upper, Math.Max(min[axis], (long)max[axis] + cells));
        }
    }

    private static Vector3 AreaFaceCenter(Bounds bounds, int face)
    {
        Vector3 center = bounds.center;
        int axis = face / 2;
        center[axis] = face % 2 == 0 ? bounds.min[axis] : bounds.max[axis];
        return center;
    }

    private static Vector2 AreaScreenPoint(Vector3 point) => new Vector2(point.x, Screen.height - point.y);

    private void LayoutAreaHandles(Bounds bounds, bool footprint)
    {
        var camera = ctrl.mainCamera;
        for (int face = 0; face < areaHandles.Length; face++)
        {
            areaHandles[face] = default;
            if (footprint && face / 2 == 1) continue;
            Vector3 screen = camera.WorldToScreenPoint(AreaFaceCenter(bounds, face));
            if (screen.z < camera.nearClipPlane || screen.z > camera.farClipPlane ||
                !camera.pixelRect.Contains(new Vector2(screen.x, screen.y))) continue;
            Vector2 anchor = areaHandleAnchors[face] = AreaScreenPoint(screen);
            Rect rect = new Rect(anchor.x - 15f, anchor.y - 10f, 30f, 20f);
            for (int other = 0; other < face; other++)
                if (areaHandles[other].width > 0 && rect.Overlaps(areaHandles[other]))
                {
                    rect.y = areaHandles[other].yMax + 2f;
                    other = -1;
                }
            areaHandles[face] = rect;
        }
    }

    private void DrawSelectedArea()
    {
        if (!TryGetSelectedArea(out var min, out var max, out bool footprint)) return;
        if (draggingAreaFace >= 0)
        {
            min = areaPreviewMin;
            max = areaPreviewMax;
        }
        Bounds bounds = AreaBounds(min, max);
        bool showOutline = footprint ? showZones && selectedZone.ShowOutline : showOrders && selectedOrder.ShowOutline;
        if (showOutline || draggingAreaFace >= 0)
            DrawTargetPreviewGUI(min, max, footprint ? selectedZone.OutlineColor : GetJobColor(selectedOrder.Kind),
                3f, selectedAreaFace);
        if (cameraLookCaptured) return;
        LayoutAreaHandles(bounds, footprint);
        Color previous = GUI.color;
        for (int face = 0; face < areaHandles.Length; face++)
        {
            Rect handle = areaHandles[face];
            if (handle.width == 0) continue;
            GUI.color = face == selectedAreaFace ? Color.yellow : Color.white;
            if (handle.center != areaHandleAnchors[face])
                DrawScreenLine(areaHandleAnchors[face], handle.center, 1f);
            GUI.Box(handle, areaFaceLabels[face]);
        }
        GUI.color = previous;
    }

    private void DrawAreaResizeControls(Vector3Int min, Vector3Int max, bool footprint)
    {
        if (draggingAreaFace >= 0)
        {
            min = areaPreviewMin;
            max = areaPreviewMax;
        }
        Vector3Int size = max - min + Vector3Int.one;
        string dimensions = footprint ? $"{size.x} x {size.z} (X/Z)" : $"{size.x} x {size.y} x {size.z} (X/Y/Z)";
        GUILayout.Label($"{dimensions}  |  Resize faces (- shrinks, + grows)");
        for (int side = 0; side < 2; side++)
        {
            GUILayout.BeginHorizontal();
            for (int axis = 0; axis < 3; axis++)
            {
                if (footprint && axis == 1) continue;
                int face = axis * 2 + side;
                DrawAreaResizeButton(min, max, footprint, face, -1, $"{areaFaceLabels[face]}  -");
                DrawAreaResizeButton(min, max, footprint, face, 1, $"{areaFaceLabels[face]}  +");
                if (axis < 2) GUILayout.Space(6f);
            }
            GUILayout.EndHorizontal();
        }
    }

    private void DrawAreaResizeButton(Vector3Int min, Vector3Int max, bool footprint, int face, int step, string label)
    {
        var newMin = min;
        var newMax = max;
        MoveAreaFace(ref newMin, ref newMax, face, step, footprint);
        bool wasEnabled = GUI.enabled;
        GUI.enabled = wasEnabled && (min != newMin || max != newMax);
        if (GUILayout.Button(label))
        {
            selectedAreaFace = face;
            ApplyAreaResize(min, max, newMin, newMax, footprint);
        }
        GUI.enabled = wasEnabled;
    }
}
