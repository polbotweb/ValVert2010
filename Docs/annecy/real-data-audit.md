# Audit of the Val Vert core against real data (IGN BD TOPO, RGE ALTI, orthophotos)

Reproducible, read-only, free. Nothing in the validated scene is modified by the audit.

```bash
# 1. export the committed world (1 m rasters: terrain, building tops, road coverage) -> <VV_WORK>/audit/
Unity -batchmode -nographics -quit -projectPath . -executeMethod ValVertWorldAudit.Export
# 2. compare with IGN data (Géoplateforme WFS/WMS-R, cached under <VV_WORK>/annecy/cache)
python3 Tools/annecy/audit_core.py [--write-frame]      # -> <VV_WORK>/annecy/audit/audit_core.json + overlays
python3 Tools/annecy/ortho_check.py                     # contact sheet 2006-2010 vs current orthophotos
```

`pip install -r Tools/annecy/requirements.txt` (numpy, shapely, pyproj for the tests, mapbox-earcut, pillow, scipy).

## Frame

The generators use a local equirectangular frame (LON0 6.107796675787339, LAT0 45.88915585177747, KX 77484.85 m/°, KZ 111132.9 m/°;
Unity +X east, +Z north). A similarity transform Unity ⇄ Lambert-93 (EPSG:2154) is fitted over the core:
rotation **2.255°** (meridian convergence at Annecy), scale **1.000334**, residual max **0.87 m**, mean **0.44 m**
(part of it because KX is ~0.18 % small: the core is ~1.9 m compressed east–west over its width; not corrected, the art is validated).
The measured offset and datum below are written to `Assets/Settings/World/annecy_frame.json`, used by everything outside the core.

## Findings (numbers from `audit_core.json`)

| Item | Result |
|---|---|
| Vertical datum | Unity Y = NGF − **450.49 m** (median over the core; older notes said 450.2) |
| Orientation | correct: terrain RMS as built **1.01 m** vs 43.9 m (rotated 180°), 9.25 m (mirror N–S), 43.8 m (mirror E–W). FBX Y=180° and the non-flipped heightmap are right |
| Terrain vs RGE ALTI, all | RMS **0.97 m**, p95 **1.82 m**, max 7.0 m |
| main terrain (ValVertTerrain) | RMS 1.01 m, p95 3.16 m |
| east terrain (ValVertTerrainEast) | bias **−0.78 m** (Unity higher than IGN), RMS 0.84 m |
| worst terrain area | band of ~19 700 m² along avenue d'Aix-les-Bains around (−229, −139): Unity ~4 m too high; smaller patches ~3.9 m |
| Horizontal offset | buildings: best shift **1 m north** (IoU 0.78 → **0.81**); terrain: best shift 2 m east (RMS 0.94 m). 1 m N retained |
| Buildings (551 in BD TOPO over the core) | 457 matched, 68 missing (52 built after 2010; most others are partial footprints at the terrain edges), 5 Unity buildings with no BD TOPO building |
| Building heights (Unity − BD TOPO, n=451) | median +0.16 m, mean |Δ| 1.96 m, p90 4.18 m, 77 over 3 m, 25 over 6 m |
| Roads (19.4 km drivable BD TOPO) | **93.4 %** within 2 m of a Unity road surface (2×2 lanes 100 %, ramps 100 %, roundabouts 99.7 %, 1 lane 92.7 %, gravel 76.1 %); median distance 0 m, p90 1 m |

### Anachronisms (main finding, not fixed here)

The 2006-2010 and 2011-2015 orthophotos show that ~50 buildings of the core are **post-2015** (BD TOPO creation ≥ 2016,
fields in the 2010 photo), e.g. the north cluster (−50…70, 170…310: ~11 blocks, BD TOPO ~22 m, Unity 4–10 m),
(139…253, −74…−86), (94, −246), (−6, 55), (−47, 73). The 2010 buildings at some of those places (a long bar, a small square
building) are missing. Fixing this rewrites validated art, streets and parking, so it is left to a dedicated, reviewed
change with the evidence sheet (`ortho_check.jpg`) — none of these areas touch the entrances (x ≈ 350–380).

## What was fixed

- The datum (450.49) and the 1 m north offset are measured and stored in `annecy_frame.json`; the commune layer is aligned
  on them (its terrain blends to the core heights over 40 m, so no step at the seam).
- The core itself is unchanged (validated art).

Sources: IGN BD TOPO V3, RGE ALTI, ORTHOIMAGERY.ORTHOPHOTOS2006-2010 / 2011-2015 — Géoplateforme, Licence Ouverte Etalab 2.0.
