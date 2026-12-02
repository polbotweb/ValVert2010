#!/usr/bin/env python3
"""Fetch the whole commune of Annecy (INSEE 74010) from open sources into <VV_WORK>/annecy/raw/ (resumable cache).

  python3 Tools/annecy/fetch_annecy.py [--force]

  * commune boundary            BDTOPO_V3:commune (CQL code_insee)
  * buildings, roads, vegetation, water surfaces/lines   BD TOPO V3, Géoplateforme WFS, Lambert-93, paged by 1000
  * terrain                     RGE ALTI, Géoplateforme WMS-R float32 grid, 5 m cells over the commune bbox
  * parks / pitches / trees     OpenStreetMap via Overpass (one query, sequential failover)
Every HTTP response is cached under <VV_WORK>/annecy/cache/http (re-runs are offline). Port of the extraction logic of
Ishaq74/valvert3 (scripts/fetch-annecy-bdtopo.mjs, fetch-annecy-terrain.mjs).
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import annecy_common as C  # noqa: E402

LAYERS = {
    "buildings": "BDTOPO_V3:batiment",
    "roads": "BDTOPO_V3:troncon_de_route",
    "vegetation": "BDTOPO_V3:zone_de_vegetation",
    "water_areas": "BDTOPO_V3:surface_hydrographique",
    "waterways": "BDTOPO_V3:troncon_hydrographique",
}
# Attributes kept (the rest of BD TOPO is dropped to keep raw files small).
KEEP = {
    "buildings": ["cleabs", "nature", "usage_1", "hauteur", "nombre_d_etages", "altitude_minimale_sol", "altitude_maximale_toit",
                  "materiaux_de_la_toiture", "materiaux_des_murs", "construction_legere", "date_creation", "etat_de_l_objet"],
    "roads": ["cleabs", "nature", "importance", "largeur_de_chaussee", "nombre_de_voies", "position_par_rapport_au_sol",
              "nom_collaboratif_gauche", "nom_collaboratif_droite", "acces_vehicule", "etat_de_l_objet"],
    "vegetation": ["cleabs", "nature"],
    "water_areas": ["cleabs", "nature", "persistance", "cpx_toponyme_de_plan_d_eau", "cpx_toponyme_de_cours_d_eau"],
    "waterways": ["cleabs", "nature", "persistance", "position_par_rapport_au_sol", "largeur", "cpx_toponyme_de_cours_d_eau"],
}
DEM_RES = 5.0
REGION_RES = 50.0          # horizon ring: RGE ALTI resampled to 50 m
REGION_PAD = 15000.0       # metres around the commune bbox (Semnoz, Veyrier, Tournette, the whole north half of the lake)


def raw_dir() -> Path:
    p = C.work_dir() / "raw"; p.mkdir(parents=True, exist_ok=True); return p


def slim(f, keep):
    p = f.get("properties") or {}
    return {"type": "Feature", "geometry": f.get("geometry"), "properties": {k: p.get(k) for k in keep}}


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--force", action="store_true"); a = ap.parse_args()
    R = raw_dir(); t0 = time.time()
    commune = C.wfs_commune()
    from shapely.geometry import shape
    from shapely.prepared import prep
    poly = shape(commune["geometry"])
    poly2d = shape({"type": commune["geometry"]["type"], "coordinates": commune["geometry"]["coordinates"]})
    (R / "commune.geojson").write_text(json.dumps(commune))
    bb = [float(np.floor(v / 10) * 10) for v in poly.bounds[:2]] + [float(np.ceil(v / 10) * 10) for v in poly.bounds[2:]]
    bb = [bb[0] - 100, bb[1] - 100, bb[2] + 100, bb[3] + 100]
    print(f"commune {commune['properties']['nom_officiel']} {poly.area/1e6:.2f} km2 bbox L93 {bb}")
    pp = prep(poly2d.buffer(50))
    stats = {}
    for key, tn in LAYERS.items():
        out = R / f"{key}.geojson"
        if out.exists() and not a.force:
            n = len(json.loads(out.read_text())["features"]); stats[key] = n; print(f"{key}: cached {n}"); continue
        # split the bbox in 4x4 blocks to keep each paged query short
        feats, seen = [], set()
        xs = np.linspace(bb[0], bb[2], 5); ys = np.linspace(bb[1], bb[3], 5)
        for i in range(4):
            for j in range(4):
                for f in C.wfs_layer(tn, (xs[i], ys[j], xs[i + 1], ys[j + 1])):
                    k = (f.get("properties") or {}).get("cleabs") or f.get("id")
                    if k in seen or not f.get("geometry"):
                        continue
                    seen.add(k)
                    if not pp.intersects(shape(f["geometry"])):
                        continue
                    feats.append(slim(f, KEEP[key]))
        out.write_text(json.dumps({"type": "FeatureCollection", "crs": "EPSG:2154", "features": feats}))
        stats[key] = len(feats); print(f"{key}: {len(feats)}")
    dem_p = R / "dem_5m.npy"
    if not dem_p.exists() or a.force:
        dem = C.dem_grid(bb, DEM_RES, max_px=2000)
        np.save(dem_p, dem)
    dem = np.load(dem_p)
    rbb = [bb[0] - REGION_PAD, bb[1] - REGION_PAD, bb[2] + REGION_PAD, bb[3] + REGION_PAD]
    rbb = [float(np.floor(v / REGION_RES) * REGION_RES) for v in rbb]
    reg_p = R / "dem_region_50m.npy"
    if not reg_p.exists() or a.force:
        np.save(reg_p, C.dem_grid(rbb, REGION_RES, max_px=1000))
    reg = np.load(reg_p)
    osm_p = R / "osm.json"
    if not osm_p.exists() or a.force:
        lon0, lat0 = C.from_l93(bb[0], bb[1]); lon1, lat1 = C.from_l93(bb[2], bb[3])
        s, w, n, e = lat0, lon0, lat1, lon1
        q = f"""[out:json][timeout:180];(
          way["leisure"~"^(park|garden|pitch|playground)$"]({s},{w},{n},{e});
          way["landuse"~"^(grass|meadow|forest|recreation_ground|cemetery|allotments|orchard|vineyard)$"]({s},{w},{n},{e});
          node["natural"="tree"]({s},{w},{n},{e});
        );out geom tags;"""
        osm = C.overpass(q)
        osm_p.write_text(json.dumps(osm))
    osm = json.loads(osm_p.read_text())
    meta = {"commune": {"insee": C.CITY_CODE, "name": commune["properties"]["nom_officiel"], "areaKm2": round(poly.area / 1e6, 2)},
            "bboxL93": bb, "demRes": DEM_RES, "demShape": list(dem.shape), "demNaN": int(np.isnan(dem).sum()),
            "regionBboxL93": rbb, "regionRes": REGION_RES, "regionShape": list(reg.shape), "regionNaN": int(np.isnan(reg).sum()),
            "counts": stats, "osmElements": len(osm["elements"]), "fetchedSeconds": round(time.time() - t0, 1),
            "sources": {"bdtopo": "IGN BD TOPO V3 — Géoplateforme WFS — Licence Ouverte Etalab 2.0",
                        "dem": "IGN RGE ALTI — Géoplateforme WMS-R ELEVATION.ELEVATIONGRIDCOVERAGE.HIGHRES — Licence Ouverte Etalab 2.0",
                        "osm": "© les contributrices et contributeurs OpenStreetMap — ODbL 1.0 (Overpass)"},
            "credit": "Extraction logic ported from Ishaq74/valvert3 (scripts/fetch-annecy-*.mjs)"}
    (R / "fetch_meta.json").write_text(json.dumps(meta, indent=1, ensure_ascii=False))
    print(json.dumps(meta, indent=1, ensure_ascii=False))


if __name__ == "__main__":
    main()
