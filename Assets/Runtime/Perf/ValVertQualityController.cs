using UnityEngine;

/// <summary>Quality tiers driven by the frame p95. C# port of valvert3 <c>src/engine/qualityController.ts</c>
/// (Ishaq74/valvert3): lower the internal resolution first, then the streaming / LOD distances — never the geometry or
/// the real topography. Budget 16.7 ms, recover below 14 ms, 3 consecutive evaluations of hysteresis. Pure (testable).</summary>
public static class ValVertQualityController
{
    public enum Mode { Auto, Manual }

    public struct Tier
    {
        /// <summary>Dynamic-resolution scale (ScalableBufferManager; no effect where the platform has none).</summary>
        public float renderScale;
        /// <summary>Multiplier on the commune LOD radii / tree distance and on the core terrain detail/tree distances.</summary>
        public float distanceScale;
        public Tier(float r, float d) { renderScale = r; distanceScale = d; }
    }

    public struct State { public int tier; public Mode mode; public int aboveBudget, belowBudget; }

    public static readonly Tier[] Tiers =
    {
        new Tier(1.00f, 1.00f),
        new Tier(0.85f, 1.00f),
        new Tier(0.85f, 0.80f),
        new Tier(0.70f, 0.60f),
        new Tier(0.55f, 0.45f),
    };

    public const float FrameBudgetMs = 16.7f;
    public const float RecoverMs = 14f;
    public const int Hysteresis = 3;

    public static State Initial() => new State { tier = 0, mode = Mode.Auto };

    public static State Next(ValVertFrameTelemetry.Stats stats, State s)
    {
        if (s.mode == Mode.Manual || stats.sampleCount == 0) return s;
        if (stats.p95Ms > FrameBudgetMs)
        {
            int above = s.aboveBudget + 1;
            if (above >= Hysteresis && s.tier < Tiers.Length - 1) return new State { tier = s.tier + 1, mode = s.mode };
            return new State { tier = s.tier, mode = s.mode, aboveBudget = above };
        }
        if (stats.p95Ms < RecoverMs)
        {
            int below = s.belowBudget + 1;
            if (below >= Hysteresis && s.tier > 0) return new State { tier = s.tier - 1, mode = s.mode };
            return new State { tier = s.tier, mode = s.mode, belowBudget = below };
        }
        return new State { tier = s.tier, mode = s.mode };
    }

    public static State SetManual(State s, int tier) => new State { tier = Mathf.Clamp(tier, 0, Tiers.Length - 1), mode = Mode.Manual };
    public static State SetAuto(State s) => new State { tier = s.tier, mode = Mode.Auto };
}
