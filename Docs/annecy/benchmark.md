# Performance: telemetry, quality tiers, HUD, benchmark protocol

## In game

- `ValVertPerfMonitor` (added by `ValVertRuntimeBootstrap`): frame time over the last 300 frames (`ValVertFrameTelemetry`,
  mean + p95, port of valvert3 `frameTelemetry.ts`), evaluated every second by `ValVertQualityController`
  (port of valvert3 `qualityController.ts`: budget 16.7 ms, recover < 14 ms, 3 evaluations of hysteresis).
- Tiers, best → most frugal (resolution first, then distances; never geometry or topography):

  | tier | dynamic resolution | distances (commune LOD radii, tree distance, core terrain detail/tree distance) |
  |---|---|---|
  | 0 | 1.00 | 1.00 |
  | 1 | 0.85 | 1.00 |
  | 2 | 0.85 | 0.80 |
  | 3 | 0.70 | 0.60 |
  | 4 | 0.55 | 0.45 |

  Dynamic resolution only acts where the platform supports it (ScalableBufferManager); nothing project-level
  (QualitySettings, URP asset) is modified, terrain distances are restored when the monitor stops.
- **F3** dev HUD: FPS, mean/p95, tier, draw calls and triangles (ProfilerRecorder), commune tiles per LOD / pending /
  triangles / build ms / first load, memory (allocated / reserved / GC), GPU name. **F4** cycles Auto → tier 0…4 → Auto.
- Streaming budgets: ≤ 4 concurrent tile reads (worker threads), 4 ms of mesh building per frame, LOD hysteresis 60 m,
  trees only on LOD0 tiles within 450 m, plates within 220 m, colliders within 260 m (baked off the main thread).
- Culling: frustum + LOD distance + per-chunk bounds (the horizon is 120 chunks). Unity occlusion culling only works on
  baked static scene geometry, so it does not apply to runtime-built tiles (stated limit).

## Benchmark protocol

```bash
Unity -batchmode -quit -projectPath . -executeMethod ValVertBenchmark.Run    # needs a graphics device (no -nographics)
# VV_BENCH_FRAMES (default 5) and VV_BENCH_WIDTH (default 640) override the sample size -> <VV_WORK>/annecy/benchmark.json
```

Fixed path of 6 views (entrance n°9, woods path, rear parking, street east of the core, 120 m over Val Vert, 180 m over
Annecy), 1 warm-up + N frames each; a frame = `Camera.Render` + one-pixel read-back (forces the GPU to finish). Three
configurations: core only, core + commune (tier 0), core + commune (tier 3 distances).

## Measured on this machine (2026-12-02) — CPU-only rendering

Machine: 8-core Xeon, 16 GB, **no GPU**: OpenGL Core on **llvmpipe** (Mesa software rasteriser). These numbers measure the
software rasteriser, not what a player sees on any GPU; use the F3 HUD on real hardware.

| configuration | mean frame | p95 | allocated / reserved memory | commune load |
|---|---|---|---|---|
| core only | 5.5 s | 14.4 s | 1162 / 1649 MB | — |
| core + commune, tier 0 | 5.5 s | 14.5 s | 1247 / 1768 MB (+85 MB) | 439 tiles in **1.20 s** (synchronous, ~0.97 M triangles loaded) |
| core + commune, tier 3 | 5.8 s | 15.0 s | 1250 / 1772 MB | re-plan 0.03 s (~0.71 M triangles) |

Per view (tier 0 vs core only): ground views in the core 8.2–14.2 s (unchanged: the core's vegetation and shadows dominate);
street east of the core 0.43 s (0.32 s); 120 m over Val Vert 1.54 s (1.42 s); 180 m over Annecy 0.50 s (0.23 s).
So the whole commune costs ~+0.1–0.3 s per frame on the software rasteriser and ~85 MB, and nothing at street level in
the core. Tier 3 does not help on llvmpipe because the cost is the core's per-pixel/vegetation work, not distance; the
in-game load is spread over frames by the 4 ms build budget instead of the 1.2 s synchronous load above.
Scene open: 4.7 s.
