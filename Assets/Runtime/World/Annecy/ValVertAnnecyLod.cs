using UnityEngine;

/// <summary>Pure LOD decision for one 500 m tile (no Unity objects): distance from the viewer to the tile rectangle,
/// three radii (LOD0 &lt; LOD1 &lt; LOD2) scaled by the quality controller, hysteresis so a tile never flickers.</summary>
public static class ValVertAnnecyLod
{
    public const int Unloaded = -1;

    /// <summary>Horizontal distance from a point to an axis-aligned XZ rectangle (0 inside).</summary>
    public static float DistanceToRect(Vector2 p, Rect r)
    {
        float dx = Mathf.Max(Mathf.Max(r.xMin - p.x, p.x - r.xMax), 0f);
        float dz = Mathf.Max(Mathf.Max(r.yMin - p.y, p.y - r.yMax), 0f);
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Desired LOD for <paramref name="dist"/>. A tile keeps its current (finer or coarser) LOD while it is
    /// within <paramref name="hysteresis"/> metres of the boundary, so moving back and forth cannot thrash.</summary>
    public static int Desired(float dist, int current, float r0, float r1, float r2, float hysteresis = 60f)
    {
        int raw = dist <= r0 ? 0 : dist <= r1 ? 1 : dist <= r2 ? 2 : Unloaded;
        if (current == raw) return raw;
        if (current != Unloaded && raw != Unloaded && Mathf.Abs(raw - current) == 1)
        {
            // boundary between current and raw
            float edge = Mathf.Min(raw, current) == 0 ? r0 : r1;
            if (Mathf.Abs(dist - edge) < hysteresis) return current;
        }
        if (current == 2 && raw == Unloaded && dist < r2 + hysteresis) return current;
        if (current == Unloaded && raw == 2 && dist > r2 - hysteresis) return current;
        return raw;
    }
}
