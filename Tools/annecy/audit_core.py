#!/usr/bin/env python3
"""Audit the validated Val Vert core against real data (IGN BD TOPO V3 + RGE ALTI).

Inputs : <VV_WORK>/audit/unity_* written by the Unity exporter ValVertWorldAudit.Export (read-only scene export)
Output : <VV_WORK>/annecy/audit/audit_core.json + PNG overlays, and (with --write-frame) the measured datum and
         horizontal offset into Assets/Settings/World/annecy_frame.json (the only thing this audit may change:
         the validated core geometry itself is never modified).

  python3 Tools/annecy/audit_core.py [--write-frame]
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import annecy_common as C  # noqa: E402

ROAD_NATURES_DRIVABLE = {"Route à 1 chaussée", "Route à 2 chaussées", "Rond-point", "Bretelle", "Type autoroutier",
                         "Route empierrée", "Place"}


def load_unity():
    a = C.work_dir().parent / "audit"
    meta = json.loads((a / "unity_export.json").read_text())
    nx, nz = meta["nx"], meta["nz"]
    g = np.fromfile(a / "unity_ground.f32", "<f4").reshape(nz, nx)
    b = np.fromfile(a / "unity_bldtop.f32", "<f4").reshape(nz, nx)
    r = np.fromfile(a / "unity_road.u8", "u1").reshape(nz, nx)
    return meta, g, b, r


def bilinear(grid, gx, gy):
    """grid row 0 = south; gx, gy fractional cell-centre indices."""
    h, w = grid.shape
    gx = np.clip(gx, 0, w - 1.001); gy = np.clip(gy, 0, h - 1.001)
    i = np.floor(gx).astype(int); j = np.floor(gy).astype(int); fx = gx - i; fy = gy - j
    return (grid[j, i] * (1 - fx) * (1 - fy) + grid[j, i + 1] * fx * (1 - fy)
            + grid[j + 1, i] * (1 - fx) * fy + grid[j + 1, i + 1] * fx * fy)


def raster_polys(polys, x0, z0, nx, nz, values=None):
    """Rasterise Unity-frame polygons (list of rings lists) at 1 m cell centres. Returns int id grid (-1 = none)."""
    from PIL import Image, ImageDraw
    img = Image.new("I", (nx, nz), -1)
    d = ImageDraw.Draw(img)
    for k, rings in enumerate(polys):
        for ri, ring in enumerate(rings):
            pts = [((x - x0) - 0.5, (z - z0) - 0.5) for x, z in ring]
            if len(pts) >= 3:
                d.polygon(pts, fill=(k if ri == 0 else -1))
    return np.array(img, dtype=np.int32)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--write-frame", action="store_true")
    args = ap.parse_args()

    out = C.work_dir() / "audit"; out.mkdir(parents=True, exist_ok=True)
    meta, ug, ub, ur = load_unity()
    x0, z0, nx, nz = meta["x0"], meta["z0"], meta["nx"], meta["nz"]
    fr = C.Frame(C.fit_frame())   # pure geometric fit (no measured offset yet)

    # Lambert-93 bbox of the Unity export area (+120 m margin for the shift search)
    cs = [fr.to_l93(x, z) for x in (x0, x0 + nx) for z in (z0, z0 + nz)]
    m = 120
    bb = (min(c[0] for c in cs) - m, min(c[1] for c in cs) - m, max(c[0] for c in cs) + m, max(c[1] for c in cs) + m)
    bb = tuple(float(np.floor(v)) for v in bb)
    print("L93 bbox", bb)

    # ------------------------------------------------------------ terrain vs RGE ALTI (1 m)
    dem = C.dem_grid(bb, 1.0)
    X, Z = np.meshgrid(x0 + 0.5 + np.arange(nx), z0 + 0.5 + np.arange(nz))

    def sample_dem(dx=0.0, dz=0.0):
        E, N = fr.to_l93(X + dx, Z + dz)
        return bilinear(dem, (E - bb[0]) - 0.5, (N - bb[1]) - 0.5)

    bmask = ~np.isnan(ub)
    from scipy import ndimage
    near_b = ndimage.binary_dilation(bmask, iterations=4)
    ring = np.zeros_like(bmask); ring[:12] = ring[-12:] = True; ring[:, :12] = ring[:, -12:] = True
    valid = (~near_b) & (~ring)
    core_t = valid & (X < 532)
    east_t = valid & (X >= 532)
    d0 = sample_dem()
    y0 = float(np.nanmedian((d0 - ug)[valid]))

    def terr_stats(dem_s, mask):
        e = (dem_s - y0 - ug)[mask]; e = e[~np.isnan(e)]
        return {"n": int(e.size), "meanM": float(e.mean()), "rmsM": float(np.sqrt((e ** 2).mean())),
                "p95AbsM": float(np.percentile(np.abs(e), 95)), "maxAbsM": float(np.abs(e).max())}

    terrain = {"y0NGF_median": y0, "all": terr_stats(d0, valid), "coreTerrain": terr_stats(d0, core_t),
               "eastTerrain": terr_stats(d0, east_t)}
    # horizontal shift search on the terrain (RMS after re-fitting the datum)
    best = (1e9, 0, 0)
    for dx in range(-12, 13, 2):
        for dz in range(-12, 13, 2):
            ds = sample_dem(dx, dz); e = (ds - ug)[valid]; e = e[~np.isnan(e)]
            r = float(np.sqrt(((e - np.median(e)) ** 2).mean()))
            if r < best[0]:
                best = (r, dx, dz)
    terrain["bestShiftM"] = {"dx": best[1], "dz": best[2], "rmsM": best[0]}
    # orientation hypotheses on the main (FBX-derived) terrain only: as built / rotated 180 / mirrored N-S / mirrored E-W
    core_cols = X[0] < 532
    sub_u = ug[:, core_cols]; sub_d = d0[:, core_cols]; sub_v = core_t[:, core_cols]
    def orient_rms(u):
        e = (sub_d - u)[sub_v]; e = e[~np.isnan(e)]; return float(np.sqrt(((e - np.median(e)) ** 2).mean()))
    terrain["orientationRmsM"] = {"asBuilt": orient_rms(sub_u), "rot180": orient_rms(sub_u[::-1, ::-1]),
                                  "mirrorNS": orient_rms(sub_u[::-1]), "mirrorEW": orient_rms(sub_u[:, ::-1])}
    err = np.where(valid, d0 - y0 - ug, np.nan)
    np.save(out / "terrain_err.npy", err.astype(np.float32))

    # ------------------------------------------------------------ buildings vs BD TOPO batiment
    blds = C.wfs_layer("BDTOPO_V3:batiment", bb)
    polys, props = [], []
    for f in blds:
        g = f["geometry"]
        if not g:
            continue
        parts = g["coordinates"] if g["type"] == "MultiPolygon" else [g["coordinates"]]
        for p in parts:
            polys.append([[fr.to_unity(c[0], c[1]) for c in ring] for ring in p])
            props.append(f["properties"])
    ids = raster_polys(polys, x0, z0, nx, nz)
    bd = ids >= 0
    def iou(a, b): return float((a & b).sum() / max(1, (a | b).sum()))
    inner = ~ring
    biou0 = iou(bd & inner, bmask & inner)
    bestb = (biou0, 0, 0)
    for dx in range(-10, 11):
        for dz in range(-10, 11):
            sh = np.roll(np.roll(bmask, -dz, 0), -dx, 1)   # unity mask moved by (-dx,-dz) == real moved by (+dx,+dz)
            v = iou(bd & inner, sh & inner)
            if v > bestb[0]:
                bestb = (v, dx, dz)
    per = []
    for k, p in enumerate(props):
        cells = ids == k
        n = int(cells.sum())
        if n < 15:
            continue
        cov = float((cells & bmask).sum() / n)
        hb = p.get("hauteur")
        hu = None
        inside = cells & bmask
        if inside.sum() >= 5:
            hu = float(np.nanmedian((ub - ug)[inside]))
        year = None
        for key in ("date_d_apparition", "date_creation"):
            v = p.get(key)
            if v:
                try: year = int(str(v)[:4])
                except ValueError: pass
                break
        per.append({"cleabs": p.get("cleabs"), "areaM2": n, "coverage": round(cov, 3), "hauteurBDTOPO": hb,
                    "hauteurUnity": None if hu is None else round(hu, 2), "usage": p.get("usage_1"),
                    "nbEtages": p.get("nombre_d_etages"), "apparition": p.get("date_d_apparition"), "year": year,
                    "dbYear": int(str(p.get("date_creation") or "0000")[:4]),
                    "centroid": [round(float(X[cells].mean()), 1), round(float(Z[cells].mean()), 1)]})
    matched = [b for b in per if b["coverage"] >= 0.5]
    missing = [b for b in per if b["coverage"] < 0.2]
    missing_post2010 = [b for b in missing if b["year"] and b["year"] > 2010]
    # BD TOPO objects first captured in 2016+ (the national base was rebuilt in 2012-2014): candidates for buildings
    # that did not exist in 2010. Each one is checked against the IGN 2006-2010 orthophoto (ortho_check.py).
    anachron = [b for b in matched if b["dbYear"] >= 2016]
    hd = [b["hauteurUnity"] - b["hauteurBDTOPO"] for b in matched if b["hauteurBDTOPO"] and b["hauteurUnity"] is not None]
    hd = np.array(hd) if hd else np.zeros(1)
    # Unity building blobs with no BD TOPO building (extras)
    lab, nl = ndimage.label(bmask & inner)
    extras = []
    for k in range(1, nl + 1):
        c = lab == k; n = int(c.sum())
        if n < 25:
            continue
        ov = float((c & ndimage.binary_dilation(bd, iterations=2)).sum() / n)
        if ov < 0.2:
            extras.append({"areaM2": n, "centroid": [round(float(X[c].mean()), 1), round(float(Z[c].mean()), 1)],
                           "topHeightM": round(float(np.nanmedian((ub - ug)[c])), 1)})
    buildings = {"bdtopoCount": len(per), "iouAtFrame": biou0, "bestShift": {"dx": bestb[1], "dz": bestb[2], "iou": bestb[0]},
                 "matched": len(matched), "missing": len(missing), "missingAppearedAfter2010": len(missing_post2010),
                 "heightDiffUnityMinusBDTOPO": {"n": int(hd.size), "medianM": float(np.median(hd)), "meanAbsM": float(np.abs(hd).mean()),
                                                "p90AbsM": float(np.percentile(np.abs(hd), 90)),
                                                "over3m": int((np.abs(hd) > 3).sum()), "over6m": int((np.abs(hd) > 6).sum())},
                 "extrasWithoutBDTOPO": extras,
                 "post2015CandidatesInCore": anachron,
                 "worstHeights": sorted([b for b in matched if b["hauteurBDTOPO"] and b["hauteurUnity"] is not None],
                                        key=lambda b: -abs(b["hauteurUnity"] - b["hauteurBDTOPO"]))[:15],
                 "missingList": sorted(missing, key=lambda b: -b["areaM2"])[:40]}

    # ------------------------------------------------------------ roads vs BD TOPO troncon_de_route
    roads = C.wfs_layer("BDTOPO_V3:troncon_de_route", bb)
    umask = ur > 0
    dist = ndimage.distance_transform_edt(~umask)
    tot = cov = 0.0; dists = []; by_nat = {}
    for f in roads:
        p = f["properties"]; g = f["geometry"]
        if not g or p.get("nature") not in ROAD_NATURES_DRIVABLE:
            continue
        lines = g["coordinates"] if g["type"] == "MultiLineString" else [g["coordinates"]]
        for ln in lines:
            pts = [fr.to_unity(c[0], c[1]) for c in ln]
            for (ax, az), (bx, bz) in zip(pts, pts[1:]):
                L = float(np.hypot(bx - ax, bz - az)); n = max(1, int(L))
                for t in (np.arange(n) + 0.5) / n:
                    x = ax + (bx - ax) * t; z = az + (bz - az) * t
                    i = int(x - x0); j = int(z - z0)
                    if not (14 <= i < nx - 14 and 14 <= j < nz - 14):
                        continue
                    seg = L / n; tot += seg
                    dd = float(dist[j, i]); dists.append(dd)
                    ok = dd <= 2.0; cov += seg if ok else 0
                    s = by_nat.setdefault(p.get("nature"), [0.0, 0.0]); s[0] += seg; s[1] += seg if ok else 0
    dists = np.array(dists) if dists else np.zeros(1)
    roadsr = {"bdtopoDrivableLengthM": round(tot), "coveredWithin2mPct": round(100 * cov / max(tot, 1), 1),
              "distanceToUnityRoadM": {"median": float(np.median(dists)), "p90": float(np.percentile(dists, 90)),
                                       "over5mPct": round(100 * float((dists > 5).mean()), 1)},
              "byNature": {k: {"lengthM": round(v[0]), "coveredPct": round(100 * v[1] / max(v[0], 1), 1)} for k, v in by_nat.items()}}

    frame = C.fit_frame()
    report = {"frame": frame, "terrain": terrain, "buildings": buildings, "roads": roadsr,
              "sources": {"bdtopo": "IGN BD TOPO V3 (Géoplateforme WFS), Licence Ouverte Etalab 2.0",
                          "dem": "IGN RGE ALTI (Géoplateforme WMS-R, ELEVATION.ELEVATIONGRIDCOVERAGE.HIGHRES), Licence Ouverte Etalab 2.0"}}
    (out / "audit_core.json").write_text(json.dumps(report, indent=1, ensure_ascii=False))
    overlay(out, bd, bmask, umask, err, valid)
    print(json.dumps({k: report[k] for k in ("terrain", "roads")}, indent=1, ensure_ascii=False))
    print(json.dumps({k: v for k, v in buildings.items() if k not in ("worstHeights", "missingList", "extrasWithoutBDTOPO")}, indent=1))
    print("extras", len(extras))

    if args.write_frame:
        # Measured horizontal offset (building IoU optimum) is applied to the Annecy layer so it lines up with
        # the validated core as built; the datum is the terrain median.
        dx, dz = buildings["bestShift"]["dx"], buildings["bestShift"]["dz"]
        f2 = dict(frame)
        oe, on = fr.to_l93(-dx, -dz)          # real data translated by (+dx, +dz) in Unity metres
        f2["originL93"] = [oe, on]
        f2["coreOffsetAppliedM"] = {"dx": dx, "dz": dz, "why": "IGN data is translated by (+dx, +dz) Unity metres from the pure geometric fit "
                                    "so that it matches the validated core as built (best BD TOPO footprint IoU)"}
        f2["y0NGF"] = round(y0, 2)
        f2["source"] = "Tools/annecy/audit_core.py --write-frame"
        C.FRAME_JSON.parent.mkdir(parents=True, exist_ok=True)
        C.FRAME_JSON.write_text(json.dumps(f2, indent=1) + "\n")
        print("wrote", C.FRAME_JSON)


def overlay(out, bd, bmask, umask, err, valid):
    from PIL import Image
    h, w = bd.shape
    img = np.full((h, w, 3), 30, "u1")
    img[umask] = (90, 90, 90)
    img[bd & ~bmask] = (40, 120, 255)     # BD TOPO only (blue)
    img[bmask & ~bd] = (255, 60, 40)      # Unity only (red)
    img[bd & bmask] = (240, 240, 240)     # both (white)
    Image.fromarray(img[::-1]).save(out / "buildings_overlay.png")
    e = np.nan_to_num(err)
    t = np.zeros((h, w, 3), "u1")
    t[..., 0] = np.clip(e / 6 * 255, 0, 255).astype("u1")      # Unity too low -> red
    t[..., 2] = np.clip(-e / 6 * 255, 0, 255).astype("u1")     # Unity too high -> blue
    t[~valid] = (0, 0, 0)
    Image.fromarray(t[::-1]).save(out / "terrain_error.png")


if __name__ == "__main__":
    main()
