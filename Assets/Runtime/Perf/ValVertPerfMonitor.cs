using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Profiling;

/// <summary>
/// Frame telemetry (p95) + automatic quality tiers + developer HUD. Added by ValVertRuntimeBootstrap.
/// F3: show/hide the HUD.  F4: cycle quality Auto → tier 0 … 4 (manual) → Auto.
/// Every <see cref="evaluateInterval"/> s the p95 of the last 300 frames drives <see cref="ValVertQualityController"/>;
/// a tier scales the commune layer radii (ValVertAnnecyWorld.radiusScale), the core terrains' detail/tree distances
/// (scene instances, restored on disable) and the dynamic-resolution scale where the platform supports it.
/// Nothing project-level (QualitySettings, URP asset) is touched, so Play Mode never rewrites settings.
/// </summary>
public class ValVertPerfMonitor : MonoBehaviour
{
    public bool hudVisible;
    public float evaluateInterval = 1f;
    public bool adaptiveQuality = true;

    readonly ValVertFrameTelemetry _telemetry = new ValVertFrameTelemetry();
    ValVertQualityController.State _state = ValVertQualityController.Initial();
    ValVertFrameTelemetry.Stats _last;
    float _t; int _appliedTier = -1;
    ProfilerRecorder _draws, _tris;
    readonly Dictionary<Terrain, (float detail, float tree)> _terrainBase = new Dictionary<Terrain, (float, float)>();
    GUIStyle _style;

    public ValVertQualityController.State State => _state;
    public ValVertFrameTelemetry.Stats LastStats => _last;
    public ValVertFrameTelemetry Telemetry => _telemetry;

    void OnEnable()
    {
        _draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
        _tris = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
        _telemetry.Clear(); _state = ValVertQualityController.Initial(); _appliedTier = -1; _t = 0f;
    }

    void OnDisable()
    {
        _draws.Dispose(); _tris.Dispose();
        Apply(0);                                   // leave the scene as authored
        _terrainBase.Clear(); _appliedTier = -1;
    }

    void Update()
    {
        _telemetry.Push(Time.unscaledDeltaTime * 1000f);
        var kb = Keyboard.current;
        if (kb != null)
        {
            if (kb.f3Key.wasPressedThisFrame) hudVisible = !hudVisible;
            if (kb.f4Key.wasPressedThisFrame) CycleQuality();
        }
        _t += Time.unscaledDeltaTime;
        if (_t < evaluateInterval) return;
        _t = 0f;
        var annecy = ValVertRuntimeBootstrap.Primary ? ValVertRuntimeBootstrap.Primary.Annecy : null;
        _last = _telemetry.Snapshot(new ValVertFrameTelemetry.Counters
        {
            drawCalls = _draws.Valid ? (int)_draws.LastValue : -1,
            triangles = _tris.Valid ? (int)_tris.LastValue : -1,
            pendingTiles = annecy ? annecy.PendingTiles : 0,
        });
        if (adaptiveQuality) _state = ValVertQualityController.Next(_last, _state);
        if (_state.tier != _appliedTier) Apply(_state.tier);
    }

    public void CycleQuality()
    {
        if (_state.mode == ValVertQualityController.Mode.Auto) _state = ValVertQualityController.SetManual(_state, 0);
        else if (_state.tier < ValVertQualityController.Tiers.Length - 1) _state = ValVertQualityController.SetManual(_state, _state.tier + 1);
        else _state = ValVertQualityController.SetAuto(_state);
        Apply(_state.tier);
    }

    void Apply(int tier)
    {
        var t = ValVertQualityController.Tiers[Mathf.Clamp(tier, 0, ValVertQualityController.Tiers.Length - 1)];
        var annecy = ValVertRuntimeBootstrap.Primary ? ValVertRuntimeBootstrap.Primary.Annecy : null;
        if (annecy) annecy.radiusScale = t.distanceScale;
        foreach (var terr in Terrain.activeTerrains)
        {
            if (!terr) continue;
            if (!_terrainBase.TryGetValue(terr, out var b)) { b = (terr.detailObjectDistance, terr.treeDistance); _terrainBase[terr] = b; }
            terr.detailObjectDistance = b.detail * t.distanceScale; terr.treeDistance = b.tree * t.distanceScale;
        }
        var cam = Camera.main;
        if (cam) cam.allowDynamicResolution = t.renderScale < 1f;
        ScalableBufferManager.ResizeBuffers(t.renderScale, t.renderScale);
        _appliedTier = tier;
    }

    void OnGUI()
    {
        if (!hudVisible) return;
        _style ??= new GUIStyle(GUI.skin.box) { alignment = TextAnchor.UpperLeft, fontSize = 13, richText = true };
        var annecy = ValVertRuntimeBootstrap.Primary ? ValVertRuntimeBootstrap.Primary.Annecy : null;
        var s = _last;
        string q = _state.mode == ValVertQualityController.Mode.Auto ? $"auto (tier {_state.tier})" : $"manuel tier {_state.tier}";
        var tier = ValVertQualityController.Tiers[_state.tier];
        string txt =
            $"<b>{s.Fps:F0} FPS</b>  moy {s.meanMs:F1} ms  p95 {s.p95Ms:F1} ms  ({s.sampleCount} images)\n" +
            $"qualité {q}  résolution ×{tier.renderScale:F2}  distances ×{tier.distanceScale:F2}   [F3 HUD, F4 qualité]\n" +
            $"draw calls {(s.counters.drawCalls >= 0 ? s.counters.drawCalls.ToString() : "n/a")}  triangles {(s.counters.triangles >= 0 ? (s.counters.triangles / 1000) + " k" : "n/a")}\n" +
            (annecy ? $"commune : tuiles L0/L1/L2 {annecy.CountAtLod(0)}/{annecy.CountAtLod(1)}/{annecy.CountAtLod(2)}  en attente {annecy.PendingTiles}  {annecy.LoadedTriangles / 1000} k tri  build {annecy.LastBuildMs:F1} ms  1er chargement {(annecy.FirstLoadSeconds >= 0 ? annecy.FirstLoadSeconds.ToString("F1") + " s" : "…")}\n" : "commune : non chargée\n") +
            $"mémoire {Profiler.GetTotalAllocatedMemoryLong() / 1048576} / {Profiler.GetTotalReservedMemoryLong() / 1048576} Mo  GC {System.GC.GetTotalMemory(false) / 1048576} Mo  GPU {SystemInfo.graphicsDeviceName}";
        GUI.Box(new Rect(8, 8, 760, 96), txt, _style);
    }
}
