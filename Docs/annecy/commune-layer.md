# Commune-wide Annecy layer (INSEE 74010)

The validated 2010 core (Val Vert, ~1.5 × 0.7 km, hand-checked art) stays the detailed centre. Around it, the whole commune
of Annecy (69.76 km²) is rebuilt from open data by a free, reproducible pipeline, baked into streamed tiles, and drawn
with three LODs. Nothing of it is committed: it is regenerated (`restore_world.py --annecy`, or the two commands below).

```bash
pip install -r Tools/annecy/requirements.txt
python3 Tools/annecy/fetch_annecy.py      # ~9 min the first time, then offline (HTTP cache in <VV_WORK>/annecy/cache)
Unity -batchmode -nographics -quit -projectPath . -executeMethod ValVertWorldAudit.Export   # core heights/buildings for the seam
python3 Tools/annecy/bake_annecy.py       # ~45 s -> Assets/StreamingAssets/Annecy (gitignored)
python3 -m unittest discover -s Tools/annecy/tests
```

`<VV_WORK>` = `$VV_WORK` or `/workspace/valvert`.

## Sources and licences

| Data | Source | Licence |
|---|---|---|
| commune boundary, 30 527 buildings (footprint, height, use, material), 13 711 road segments (width, nature, names), 3 182 vegetation zones, 126 water surfaces (incl. the whole Lac d'Annecy), 293 waterways | IGN **BD TOPO V3**, Géoplateforme WFS `BDTOPO_V3:*`, Lambert-93 | Licence Ouverte **Etalab 2.0** |
| terrain 5 m over the commune, 50 m over a 15 km ring (Semnoz, Veyrier, Tournette, the lake) | IGN **RGE ALTI**, Géoplateforme WMS-R `ELEVATION.ELEVATIONGRIDCOVERAGE.HIGHRES` (float32) | Licence Ouverte **Etalab 2.0** |
| parks, pitches, gardens, isolated trees | **OpenStreetMap** via Overpass (sequential failover) | © OpenStreetMap contributors, **ODbL 1.0** |

The extraction logic (WFS paging, commune CQL filter, DEM blocks, Overpass failover) is ported from
[Ishaq74/valvert3](https://github.com/Ishaq74/valvert3) (`scripts/fetch-annecy-*.mjs`), credited here.

**Epoch:** BD TOPO and OSM are *contemporary* (extraction date), not 2010. The core is 2010; the commune around it is today's
city. The manifest says so (`dataEpoch`).

## Frame

Lambert-93 ⇄ Unity uses the similarity fitted on the core (`Assets/Settings/World/annecy_frame.json`: rotation 2.255°,
scale 1.000334, measured 1 m north offset, datum Unity Y = NGF − 450.49). See `real-data-audit.md`.

## Bake (`bake_annecy.py`)

- 500 m tiles on the Unity grid, 439 tiles intersecting the commune; the core rectangle (−532…964, −354.6…354.6) is excluded.
- Terrain blends to the core terrain heights over 40 m outside it (no step at the seam), and sits 0.3 m under it inside.
- Buildings: BD TOPO footprint extruded to `hauteur` (else storeys × 3 m, else 6 m; 641 estimated), wall/roof material from
  BD TOPO material codes. The core wins: a BD TOPO building is dropped if ≥ 30 % of it lies under a core building mesh or its
  centroid is in the core; the 13 buildings that straddle the core edge and that the core does not model are kept.
- Per tile and LOD (`t_i_j_L{0,1,2}.bin`, format in `ValVertAnnecyTile.cs`):
  - **LOD0** (≤ 650 m): 5 m terrain, every building, roads/paths as ribbons with BD TOPO widths, water, trees (instanced),
    street-name plates (BD TOPO names expanded: "CHE DE LA PRAIRIE" → "Chemin de la Prairie").
  - **LOD1** (≤ 1.8 km): 10 m terrain, footprints ≥ 30 m² simplified, main roads.
  - **LOD2** (≤ 16 km): 25 m terrain + **impostors** (one oriented box per building ≥ 60 m², roof colour) + the lake.
- One 128 px landcover texture per tile (meadow, parks, forest, roads, building ground, water).
- **Horizon** (`horizon.bin`): RGE ALTI 100 m mesh over the 15 km ring, 120 chunks (358 k triangles), coloured by BD TOPO water +
  altitude/slope classes (no landcover is fetched that far: approximation). It sinks up to 6 m under the tiles and the core
  (underlay: no crack at tile edges, never visible through them).
- Totals: 28 009 buildings, 407 029 trees, 1 932 plates, 354 MB of tiles + 11 MB horizon, ~45 s.

## Runtime (`Assets/Runtime/World/Annecy`)

- `ValVertAnnecyWorld`: created by `ValVertRuntimeBootstrap` when `ValVertWorldConfig.annecy` is set, enabled and the data
  exists (a clone without the bake runs core-only, no error).
- Files are read and parsed on worker threads (≤ 4 at once); meshes are built on the main thread within 4 ms per frame;
  nearest tiles first; LOD hysteresis 60 m (`ValVertAnnecyLod`).
- Trees: `Graphics.RenderMeshInstanced` (crown / conifer / trunk) on LOD0 tiles within 450 m. Plates within 220 m.
  Terrain colliders for LOD0 tiles within 260 m, baked off the main thread (`Physics.BakeMesh`).
- Seasons and snow follow `ValVertSeasonChanged` / `ValVertWeatherChanged` (ground tint, autumn crowns, snow).
- While active it hides the 2010 ortho-draped ring around the core (`supersededObjects`: `OuterRing`), restored on stop.
- Camera far plane raised to 30 km while the horizon is loaded (clear-weather haze lowered accordingly in `ValVertClock`).
- Settings: `Assets/Settings/World/AnnecyLayer.asset` (radii, budgets, materials). Materials and procedural façade/roof
  textures are generated by `ValVertAnnecyAssets.Create` (no vendor content).

## Limits (honest)

- Contemporary data around a 2010 core; BD TOPO heights are roof heights (no roof shapes); façades are one procedural
  texture per material class; LOD2 boxes are crude up close (they only exist beyond 1.8 km).
- Landcover outside the commune is inferred from altitude/slope.
- No occlusion culling for runtime-built meshes (Unity bakes occlusion only for static scene geometry); culling is
  frustum + LOD distance.
