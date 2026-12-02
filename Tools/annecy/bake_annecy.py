#!/usr/bin/env python3
"""Bake the fetched Annecy data into streamable Unity tiles (500 m, 3 LOD) under Assets/StreamingAssets/Annecy/.

  python3 Tools/annecy/bake_annecy.py [--out DIR] [--only i,j]

Output (gitignored, regenerated): manifest.json + t_<i>_<j>_L<lod>.bin + t_<i>_<j>_tex.bin (format: ValVertAnnecyTile.cs)
+ horizon.bin / horizon_tex.bin (RGE ALTI ring 15 km around the commune, 100 m cells, LOD2 terrain only).
Unity frame: Assets/Settings/World/annecy_frame.json (similarity fitted on the validated core + measured offset/datum).
The validated core rectangle is EXCLUDED: no commune terrain, building, road, water, tree or label is emitted inside it.

LOD0  terrain 5 m, full building footprints (walls + flat roofs, material by BD TOPO wall/roof codes), all roads,
      water, trees (OSM trees + forest fill), street-name labels
LOD1  terrain 10 m, simplified footprints (>= 30 m2), main roads, water
LOD2  terrain 25 m, geometric impostors: one oriented box per building (>= 60 m2), lake
Provenance: building height = BD TOPO `hauteur` when present, else storeys x 3 m + 1 (flag `estimated`), else 6 m (estimated).
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
import time
from collections import defaultdict
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import annecy_common as C  # noqa: E402

TILE = 500.0
LOD_STEP = (5.0, 10.0, 25.0)
CORE = (-532.0, -354.646, 964.0, 354.646)        # validated core terrains (ValVertTerrain + ValVertTerrainEast), Unity XZ
VERSION = 1
MAGIC = b"VVA1"
TEX = 128
HZ_STEP = 100.0          # horizon ring cell (m)
HZ_CHUNK = 40            # cells per horizon mesh chunk (4 km): frustum culling + < 65k vertices
HZ_TEX = 1024
HZ_SINK = 6.0            # under the commune tiles / core the horizon is an underlay (no cracks at tile edges)
# section kinds
K_TERRAIN, K_BUILDINGS, K_ROADS, K_WATER, K_TREES, K_LABELS = 1, 2, 3, 4, 5, 6
# building materials: 0..3 walls (white, beige, grey, ochre), 4..6 roofs (tiles, slate/metal, flat/gravel)
WALL_BY_CODE = {"0": 0, "1": 2, "2": 0, "3": 1, "4": 3, "5": 1, "6": 2, "7": 2, "8": 2, "9": 2}
ROOF_BY_CODE = {"1": 4, "2": 5, "3": 5, "4": 6, "0": 6, "9": 6}
ROAD_W = {"Type autoroutier": 14.0, "Route à 2 chaussées": 13.0, "Bretelle": 6.0, "Rond-point": 7.0, "Route à 1 chaussée": 5.5,
          "Route empierrée": 3.5, "Chemin": 3.0, "Sentier": 1.6}
PATHS = {"Route empierrée", "Chemin", "Sentier"}
FOREST = {"Bois", "Forêt fermée de feuillus", "Forêt fermée mixte", "Forêt fermée de conifères", "Lande ligneuse", "Peupleraie"}


def in_core(x, z, m=0.0):
    return CORE[0] - m <= x <= CORE[2] + m and CORE[1] - m <= z <= CORE[3] + m


class Dem:
    def __init__(self, raw: Path, meta: dict, frame: C.Frame, core_ground=None):
        self.g = np.load(raw / "dem_5m.npy"); self.bb = meta["bboxL93"]; self.res = meta["demRes"]; self.fr = frame
        self.core = core_ground

    def sample(self, x, z):
        x = np.asarray(x, float); z = np.asarray(z, float)
        e, n = self.fr.to_l93(x, z)
        gx = (e - self.bb[0]) / self.res - 0.5; gy = (n - self.bb[1]) / self.res - 0.5
        h, w = self.g.shape
        gx = np.clip(gx, 0, w - 1.001); gy = np.clip(gy, 0, h - 1.001)
        i = np.floor(gx).astype(int); j = np.floor(gy).astype(int); fx = gx - i; fy = gy - j
        g = self.g
        v = (g[j, i] * (1 - fx) * (1 - fy) + g[j, i + 1] * fx * (1 - fy) + g[j + 1, i] * (1 - fx) * fy + g[j + 1, i + 1] * fx * fy)
        y = v - self.fr.y0
        if self.core is not None:
            y = self.blend_core(x, z, y)
        return y

    def blend_core(self, x, z, y):
        """Inside the core rectangle sit 0.3 m under the core terrain; blend to RGE ALTI over 40 m outside it (no seam step)."""
        cg, cx0, cz0 = self.core
        dx = np.maximum(np.maximum(CORE[0] - x, x - CORE[2]), 0); dz = np.maximum(np.maximum(CORE[1] - z, z - CORE[3]), 0)
        d = np.hypot(dx, dz)
        near = d < 40
        if not np.any(near):
            return y
        px = np.clip(x, CORE[0] + 0.5, CORE[2] - 0.5); pz = np.clip(z, CORE[1] + 0.5, CORE[3] - 0.5)
        ii = np.clip((px - cx0).astype(int), 0, cg.shape[1] - 1); jj = np.clip((pz - cz0).astype(int), 0, cg.shape[0] - 1)
        ch = cg[jj, ii] - 0.3
        t = np.clip(d / 40.0, 0, 1); t = t * t * (3 - 2 * t)
        return np.where(near, ch * (1 - t) + y * t, y)


class MeshB:
    """Mesh builder with submeshes (material index -> triangle list). Positions relative to tile origin."""

    def __init__(self, ox, oz):
        self.ox, self.oz = ox, oz; self.v = []; self.uv = []; self.sub = defaultdict(list)

    def vert(self, x, y, z, u, v):
        self.v.append((x - self.ox, y, z - self.oz)); self.uv.append((u, v)); return len(self.v) - 1

    def tri(self, m, a, b, c):
        self.sub[m] += (a, b, c)

    def empty(self):
        return not self.v

    def pack(self, kind):
        v = np.asarray(self.v, "<f4"); uv = np.asarray(self.uv, "<f4"); mats = sorted(self.sub)
        out = [struct.pack("<BIB", kind, len(v), len(mats)), v.tobytes(), uv.tobytes()]
        for m in mats:
            idx = np.asarray(self.sub[m], "<u4")
            out += [struct.pack("<BI", m, len(idx)), idx.tobytes()]
        return b"".join(out)


def earcut(rings2d):
    import mapbox_earcut as me
    verts = np.concatenate([np.asarray(r, float) for r in rings2d]); ends = np.cumsum([len(r) for r in rings2d]).astype(np.uint32)
    return verts, me.triangulate_float64(verts, ends).reshape(-1, 3)


def clean_ring(r):
    r = [tuple(p[:2]) for p in r]
    if len(r) > 1 and r[0] == r[-1]:
        r = r[:-1]
    out = []
    for p in r:
        if not out or math.hypot(p[0] - out[-1][0], p[1] - out[-1][1]) > 0.05:
            out.append(p)
    return out


# BD TOPO street names are upper case with FANTOIR abbreviations ("CHE DE LA PRAIRIE"): plates show "Chemin de la Prairie".
STREET_TYPES = {"R": "Rue", "AV": "Avenue", "BD": "Boulevard", "CHE": "Chemin", "RTE": "Route", "ALL": "Allée", "IMP": "Impasse",
                "PL": "Place", "FG": "Faubourg", "QU": "Quai", "QUAI": "Quai", "PASS": "Passage", "SQ": "Square", "CRS": "Cours",
                "PROM": "Promenade", "MTE": "Montée", "SEN": "Sentier", "RPT": "Rond-point", "VC": "Voie communale", "PONT": "Pont",
                "ESP": "Esplanade", "PARV": "Parvis", "CHEM": "Chemin", "CTRE": "Centre", "LOT": "Lotissement", "RES": "Résidence"}
SMALL = {"de", "du", "des", "la", "le", "les", "et", "en", "au", "aux", "sur", "sous", "à"}


def street_name(raw):
    if not raw:
        return raw
    words = raw.strip().split()
    out = [STREET_TYPES.get(words[0], words[0].capitalize())]
    for w in words[1:]:
        lw = w.lower()
        if lw in SMALL: out.append(lw)
        elif "'" in lw:
            a, b = lw.split("'", 1); out.append(a + "'" + b.capitalize() if a in ("l", "d") else lw.capitalize())
        else: out.append("-".join(x.capitalize() for x in lw.split("-")))
    return " ".join(out)


def ring_area(r):
    return 0.5 * sum(r[i][0] * r[(i + 1) % len(r)][1] - r[(i + 1) % len(r)][0] * r[i][1] for i in range(len(r)))


# ---------------------------------------------------------------- per-layer preparation (Unity frame)
def core_overlap(ring, core_bld):
    """Fraction of a footprint (2 m samples) covered by core building meshes (ValVertWorldAudit margin raster)."""
    import shapely
    g, gx0, gz0 = core_bld
    xs = [q[0] for q in ring]; zs = [q[1] for q in ring]
    X, Z = np.meshgrid(np.arange(min(xs) + 1, max(xs), 2.0), np.arange(min(zs) + 1, max(zs), 2.0))
    if X.size == 0:
        return 0.0
    inside = shapely.contains_xy(shapely.Polygon(ring), X, Z)
    if not inside.any():
        return 0.0
    i = np.clip((X[inside] - gx0).astype(int), 0, g.shape[1] - 1); j = np.clip((Z[inside] - gz0).astype(int), 0, g.shape[0] - 1)
    return float((~np.isnan(g[j, i])).mean())


def prep_buildings(raw, fr, core_bld=None):
    """BD TOPO buildings in service, Unity frame. The validated core wins: dropped when >= 30 % under a core building mesh
    (some core buildings overhang the core terrains) or when the centroid is in the core, except buildings that straddle
    the core edge and that the core does not model (< 10 % covered): those are kept so the edge has no hole."""
    out = []; dropped = edge = 0
    for f in json.loads((raw / "buildings.geojson").read_text())["features"]:
        p = f["properties"]; g = f["geometry"]
        if p.get("etat_de_l_objet") not in (None, "En service"):
            continue
        parts = g["coordinates"] if g["type"] == "MultiPolygon" else [g["coordinates"]]
        h = p.get("hauteur"); est = False
        if not h:
            st = p.get("nombre_d_etages"); est = True
            h = st * 3.0 + 1.0 if st else (3.0 if p.get("construction_legere") else 6.0)
        wall = WALL_BY_CODE.get(str(p.get("materiaux_des_murs") or "")[:1], 0 if p.get("usage_1") == "Résidentiel" else 2)
        roof = ROOF_BY_CODE.get(str(p.get("materiaux_de_la_toiture") or "")[:1], 6 if h > 10 else 4)
        for poly in parts:
            rings = []
            for k, ring in enumerate(poly):
                r = clean_ring([fr.to_unity(c[0], c[1]) for c in ring])
                if len(r) < 3:
                    continue
                a = ring_area(r)
                if (k == 0 and a < 0) or (k > 0 and a > 0):
                    r = r[::-1]                       # outer CCW, holes CW (XZ, seen from +Y)
                rings.append(r)
            if not rings or ring_area(rings[0]) < 4:
                continue
            cx = sum(q[0] for q in rings[0]) / len(rings[0]); cz = sum(q[1] for q in rings[0]) / len(rings[0])
            if core_bld is None:
                if in_core(cx, cz):
                    continue
            elif in_core(cx, cz, 200):
                ov = core_overlap(rings[0], core_bld)
                straddles = any(not in_core(x, z, 1.0) for x, z in rings[0])
                inside = in_core(cx, cz)
                if ov >= 0.3 or (inside and (not straddles or ov >= 0.1)):
                    dropped += not inside
                    continue
                edge += inside
            out.append({"rings": rings, "h": float(h), "est": est, "wall": wall, "roof": roof, "c": (cx, cz),
                        "area": ring_area(rings[0])})
    print(f"buildings: {len(out)} kept ({edge} straddling the core edge, absent from the core), {dropped} outside the core under overhanging core buildings")
    return out


def prep_lines(features, fr, densify=4.0):
    out = []
    for f in features:
        g = f["geometry"]
        lines = g["coordinates"] if g["type"] == "MultiLineString" else [g["coordinates"]]
        for ln in lines:
            pts = [(*fr.to_unity(c[0], c[1]), (c[2] - fr.y0) if len(c) > 2 and c[2] > -1000 else None) for c in ln]
            dense = [pts[0]]
            for a, b in zip(pts, pts[1:]):
                L = math.hypot(b[0] - a[0], b[1] - a[1]); n = max(1, int(L / densify))
                for k in range(1, n + 1):
                    t = k / n
                    yz = None if a[2] is None or b[2] is None else a[2] + (b[2] - a[2]) * t
                    dense.append((a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, yz))
            out.append((f["properties"], dense))
    return out


def prep_polys(features, fr, key=None):
    out = []
    for f in features:
        g = f["geometry"]
        if not g:
            continue
        parts = g["coordinates"] if g["type"] == "MultiPolygon" else [g["coordinates"]] if g["type"] == "Polygon" else []
        for poly in parts:
            rings = [clean_ring([fr.to_unity(c[0], c[1]) for c in ring]) for ring in poly]
            rings = [r for r in rings if len(r) >= 3]
            if rings:
                out.append((f.get("properties") or {}, rings))
    return out


# ---------------------------------------------------------------- landcover texture per tile
def tile_texture(i, j, dem, layers):
    from PIL import Image, ImageDraw
    x0, z0 = i * TILE, j * TILE
    s = TEX / TILE
    img = Image.new("RGB", (TEX, TEX), (118, 132, 84))     # meadow
    d = ImageDraw.Draw(img)

    def P(r):
        return [((x - x0) * s, (TILE - (z - z0)) * s) for x, z in r]   # image row 0 = north edge of the tile

    for kind, rings in layers["urban"]:
        d.polygon(P(rings[0]), fill=(150, 146, 136))
    for kind, rings in layers["green"]:
        d.polygon(P(rings[0]), fill=(104, 138, 74) if kind != "pitch" else (96, 140, 70))
        for h in rings[1:]:
            d.polygon(P(h), fill=(118, 132, 84))
    for kind, rings in layers["forest"]:
        d.polygon(P(rings[0]), fill=(52, 78, 42) if kind != "Haie" else (70, 96, 52))
    for (props, pts) in layers["roads"]:
        w = max(1, int(ROAD_W.get(props.get("nature"), 4) * s + 0.5))
        col = (176, 162, 132) if props.get("nature") in PATHS else (86, 86, 90)
        d.line(P([(p[0], p[1]) for p in pts]), fill=col, width=w)
    for b in layers["buildings"]:
        d.polygon(P(b["rings"][0]), fill=(120, 112, 108))
    for kind, rings in layers["water"]:
        d.polygon(P(rings[0]), fill=(58, 92, 112))
    a = np.asarray(img, dtype=np.float32)
    # subtle noise so large fields do not look flat
    rng = np.random.default_rng(((i + 1000) * 7919 + (j + 1000) * 104729) & 0x7fffffff)
    a *= (0.93 + 0.14 * rng.random((TEX, TEX, 1), dtype=np.float32))
    return np.clip(a, 0, 255).astype(np.uint8)


# ---------------------------------------------------------------- geometry builders
def terrain_mesh(i, j, dem, step):
    x0, z0 = i * TILE, j * TILE
    n = int(TILE / step) + 1
    xs = x0 + np.arange(n) * step; zs = z0 + np.arange(n) * step
    X, Z = np.meshgrid(xs, zs)
    Y = dem.sample(X, Z)
    mb = MeshB(x0, z0)
    base = len(mb.v)
    for jj in range(n):
        for ii in range(n):
            mb.v.append((X[jj, ii] - x0, float(Y[jj, ii]), Z[jj, ii] - z0)); mb.uv.append((ii / (n - 1), jj / (n - 1)))
    for jj in range(n - 1):
        for ii in range(n - 1):
            qx0, qz0 = X[jj, ii], Z[jj, ii]
            if in_core(qx0, qz0, -0.01) and in_core(qx0 + step, qz0 + step, -0.01):
                continue                                         # fully inside the validated core: core terrain wins
            a = base + jj * n + ii; b = a + 1; c = a + n; d = c + 1
            mb.tri(0, a, c, b); mb.tri(0, b, c, d)
    return mb, float(Y.min()), float(Y.max())


def building_mesh(i, j, blds, dem, lod):
    mb = MeshB(i * TILE, j * TILE)
    from shapely.geometry import Polygon
    for b in blds:
        if lod == 1 and b["area"] < 30:
            continue
        if lod == 2 and b["area"] < 60:
            continue
        rings = b["rings"]
        if lod == 1:
            pg = Polygon(rings[0], rings[1:]).simplify(1.5, preserve_topology=True)
            if pg.is_empty or pg.geom_type != "Polygon":
                continue
            rings = [clean_ring(list(pg.exterior.coords))] + [clean_ring(list(h.coords))[::-1] if ring_area(clean_ring(list(h.coords))) > 0 else clean_ring(list(h.coords)) for h in pg.interiors]
            if ring_area(rings[0]) < 0:
                rings[0] = rings[0][::-1]
        if lod == 2:
            mrr = Polygon(rings[0]).minimum_rotated_rectangle
            if mrr.geom_type != "Polygon":
                continue
            r = clean_ring(list(mrr.exterior.coords))
            if ring_area(r) < 0:
                r = r[::-1]
            rings = [r]
        allp = np.array([p for r in rings for p in r])
        gy = dem.sample(allp[:, 0], allp[:, 1])
        y0 = float(gy.min()) - 0.4; top = float(gy.min()) + b["h"]
        wall = b["wall"] if lod == 0 else 2 if lod == 2 else b["wall"]
        roof = b["roof"] if lod < 2 else 6
        for r in rings:                                          # walls (outer CCW, holes CW -> outward normals)
            per = 0.0
            for k in range(len(r)):
                ax, az = r[k]; bx, bz = r[(k + 1) % len(r)]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.05:
                    continue
                u0 = per / 3.0; u1 = (per + L) / 3.0; per += L
                v0 = 0.0; v1 = (top - y0) / 3.0
                a = mb.vert(ax, y0, az, u0, v0); bb = mb.vert(bx, y0, bz, u1, v0)
                c = mb.vert(bx, top, bz, u1, v1); d = mb.vert(ax, top, az, u0, v1)
                mb.tri(wall, a, d, c); mb.tri(wall, a, c, bb)
        try:
            verts, tris = earcut(rings)
        except Exception:  # noqa: BLE001 - degenerate footprint: walls only
            continue
        base = len(mb.v)
        for (x, z) in verts:
            mb.vert(x, top, z, x / 4.0, z / 4.0)
        for t in tris:
            mb.tri(roof, base + int(t[0]), base + int(t[2]), base + int(t[1]))   # earcut CCW in XZ -> flip for +Y normal
    return mb


def ribbon(mb, mat, pts, width, dem, lift, use_z=False):
    if len(pts) < 2:
        return
    P = np.array([(p[0], p[1]) for p in pts])
    if use_z and all(p[2] is not None for p in pts):
        Y = np.array([p[2] for p in pts]) + lift
    else:
        Y = dem.sample(P[:, 0], P[:, 1]) + lift
    hw = width / 2; acc = 0.0; prev = None
    for k in range(len(P)):
        if k == 0: d = P[1] - P[0]
        elif k == len(P) - 1: d = P[-1] - P[-2]
        else: d = P[k + 1] - P[k - 1]
        L = np.hypot(*d)
        if L < 1e-6:
            continue
        nx, nz = -d[1] / L, d[0] / L
        if prev is not None:
            acc += float(np.hypot(*(P[k] - P[prev])))
        lx, lz = P[k][0] + nx * hw, P[k][1] + nz * hw; rx, rz = P[k][0] - nx * hw, P[k][1] - nz * hw
        yl = float(Y[k]); yr = float(Y[k])
        if not use_z:
            yl = float(dem.sample(lx, lz)) + lift; yr = float(dem.sample(rx, rz)) + lift
            yl = max(yl, float(Y[k]) - 0.6); yr = max(yr, float(Y[k]) - 0.6)
        a = mb.vert(lx, yl, lz, 0, acc / 4.0); b = mb.vert(rx, yr, rz, 1, acc / 4.0)
        if prev is not None:
            mb.tri(mat, a - 2, a, b - 2); mb.tri(mat, b - 2, a, b)
        prev = k


def clip_line_core(pts):
    """Split a polyline where it enters the validated core (segments inside are dropped)."""
    out, cur = [], []
    for p in pts:
        if in_core(p[0], p[1], -1.0):
            if len(cur) >= 2: out.append(cur)
            cur = []
        else:
            cur.append(p)
    if len(cur) >= 2: out.append(cur)
    return out


def road_mesh(i, j, roads, dem, lod):
    mb = MeshB(i * TILE, j * TILE)
    for props, pts in roads:
        nat = props.get("nature")
        if nat == "Escalier" or props.get("position_par_rapport_au_sol") in ("-1", "-2"):
            continue
        imp = str(props.get("importance") or "5")
        if lod == 1 and (nat in PATHS or imp not in ("1", "2", "3", "4")):
            continue
        w = props.get("largeur_de_chaussee") or ROAD_W.get(nat, 5.0)
        mat = 1 if nat in PATHS else 0
        bridge = props.get("position_par_rapport_au_sol") not in (None, "0")
        lift = 0.10 + (0.03 if mat == 0 else 0.0) + (0.02 if nat in ("Route à 2 chaussées", "Type autoroutier", "Rond-point") else 0.0)
        for seg in clip_line_core(pts):
            ribbon(mb, mat, seg, float(w), dem, lift, use_z=bridge)
    return mb


def water_mesh(i, j, waters, waterways, dem, lod):
    mb = MeshB(i * TILE, j * TILE)
    for props, rings in waters:
        if lod == 2 and props.get("nature") != "Lac":
            continue
        try:
            verts, tris = earcut(rings)
        except Exception:  # noqa: BLE001
            continue
        if props.get("nature") == "Lac":
            ys = np.full(len(verts), props["_level"])
        else:
            ys = dem.sample(verts[:, 0], verts[:, 1]) - 0.15
        base = len(mb.v)
        for (x, z), y in zip(verts, ys):
            mb.vert(x, float(y), z, x / 8.0, z / 8.0)
        for t in tris:
            if all(in_core(verts[int(k)][0], verts[int(k)][1]) for k in t):
                continue
            mb.tri(0, base + int(t[0]), base + int(t[2]), base + int(t[1]))
    if lod == 0:
        for props, pts in waterways:
            if props.get("position_par_rapport_au_sol") not in (None, "0") or props.get("persistance") == "Intermittent":
                continue
            for seg in clip_line_core(pts):
                ribbon(mb, 0, seg, float(props.get("largeur") or 1.5), dem, -0.05)
    return mb


def trees_section(i, j, trees):
    out = [struct.pack("<BI", K_TREES, len(trees))]
    for (x, y, z, s, k) in trees:
        out.append(struct.pack("<ffffB", x - i * TILE, y, z - j * TILE, s, k))
    return b"".join(out)


def labels_section(i, j, labels):
    out = [struct.pack("<BH", K_LABELS, len(labels))]
    for (name, x, y, z, hd) in labels:
        b = name.encode("utf-8")[:120]
        out.append(struct.pack("<ffffH", x - i * TILE, y, z - j * TILE, hd, len(b)) + b)
    return b"".join(out)


# ---------------------------------------------------------------- horizon ring (RGE ALTI 50 m around the commune)
def bake_horizon(raw, meta, fr, tile_rects, waters, out):
    """One file of LOD2-only terrain chunks covering REGION (commune bbox + 15 km): Semnoz, Veyrier, Tournette, the lake.
    Colour = BD TOPO water + altitude/slope classes (no landcover data is fetched that far: documented approximation).
    Under the commune tiles and the core it sinks by up to HZ_SINK m (underlay)."""
    from PIL import Image, ImageDraw
    from scipy.ndimage import distance_transform_edt
    g = np.load(raw / "dem_region_50m.npy"); rb = meta["regionBboxL93"]; res = meta["regionRes"]
    corners = [fr.to_unity(e, n) for e in (rb[0], rb[2]) for n in (rb[1], rb[3])]
    xs = sorted(c[0] for c in corners); zs = sorted(c[1] for c in corners)
    x0 = math.ceil((xs[1] + res) / HZ_STEP) * HZ_STEP; x1 = math.floor((xs[2] - res) / HZ_STEP) * HZ_STEP
    z0 = math.ceil((zs[1] + res) / HZ_STEP) * HZ_STEP; z1 = math.floor((zs[2] - res) / HZ_STEP) * HZ_STEP
    nx = int((x1 - x0) / HZ_STEP); nz = int((z1 - z0) / HZ_STEP)
    X, Z = np.meshgrid(x0 + np.arange(nx + 1) * HZ_STEP, z0 + np.arange(nz + 1) * HZ_STEP)

    def sample(x, z):
        e, n = fr.to_l93(x, z)
        gx = np.clip((e - rb[0]) / res - 0.5, 0, g.shape[1] - 1.001); gy = np.clip((n - rb[1]) / res - 0.5, 0, g.shape[0] - 1.001)
        i = np.floor(gx).astype(int); j = np.floor(gy).astype(int); fx = gx - i; fy = gy - j
        return (g[j, i] * (1 - fx) * (1 - fy) + g[j, i + 1] * fx * (1 - fy) + g[j + 1, i] * (1 - fx) * fy + g[j + 1, i + 1] * fx * fy)

    H = sample(X, Z)                                           # m NGF
    # underlay mask: inside a tile or the core, ramp 0.5 m at the edge -> HZ_SINK m 100 m inside
    cov = np.zeros(X.shape, bool)
    for rx0, rz0, rx1, rz1 in tile_rects + [CORE]:
        cov |= (X >= rx0) & (X <= rx1) & (Z >= rz0) & (Z <= rz1)
    inside = distance_transform_edt(cov) * HZ_STEP
    sink = np.where(cov, 0.5 + np.clip(inside / 100.0, 0, 1) * (HZ_SINK - 0.5), 0.0)
    Y = (H - fr.y0 - sink).astype(np.float32)

    # texture (row 0 = north), HZ_TEX^2 over [x0,x1]x[z0,z1]
    gy_, gx_ = np.gradient(H, HZ_STEP)
    slope = np.degrees(np.arctan(np.hypot(gx_, gy_)))
    img = np.zeros(H.shape + (3,), np.float32); img[:] = (118, 132, 84)                       # meadow / fields
    img[(slope > 14) & (H < 1650)] = (56, 80, 44)                                              # forested slopes
    img[(H >= 1500) & (slope <= 30)] = (128, 136, 92)                                          # alpine pasture
    img[(slope > 36) | (H > 2000)] = (132, 128, 120)                                           # rock
    tex = Image.fromarray(np.clip(img[::-1], 0, 255).astype(np.uint8)).resize((HZ_TEX, HZ_TEX), Image.BILINEAR)
    d = ImageDraw.Draw(tex)
    sx = HZ_TEX / (x1 - x0); sz = HZ_TEX / (z1 - z0)
    for props, rings in waters:
        d.polygon([((x - x0) * sx, (z1 - z) * sz) for x, z in rings[0]], fill=(58, 92, 112))
    a = np.asarray(tex, np.float32) * (0.94 + 0.12 * np.random.default_rng(74010).random((HZ_TEX, HZ_TEX, 1), dtype=np.float32))
    (out / "horizon_tex.bin").write_bytes(struct.pack("<4sHH", b"VVAX", HZ_TEX, HZ_TEX) + np.clip(a, 0, 255).astype(np.uint8)[::-1].tobytes())

    secs = []; tris = 0
    for cj in range(0, nz, HZ_CHUNK):
        for ci in range(0, nx, HZ_CHUNK):
            mb = MeshB(0.0, 0.0)
            ni = min(HZ_CHUNK, nx - ci) + 1; nj = min(HZ_CHUNK, nz - cj) + 1
            for jj in range(nj):
                for ii in range(ni):
                    x, z = X[cj + jj, ci + ii], Z[cj + jj, ci + ii]
                    mb.vert(x, float(Y[cj + jj, ci + ii]), z, (x - x0) / (x1 - x0), (z - z0) / (z1 - z0))
            for jj in range(nj - 1):
                for ii in range(ni - 1):
                    a_ = jj * ni + ii; b_ = a_ + 1; c_ = a_ + ni; d_ = c_ + 1
                    mb.tri(0, a_, c_, b_); mb.tri(0, b_, c_, d_)
            tris += 2 * (ni - 1) * (nj - 1)
            secs.append(mb.pack(K_TERRAIN))
    assert len(secs) < 256
    body = MAGIC + struct.pack("<HiiiB", VERSION, 0, 0, 2, len(secs)) + b"".join(secs)
    (out / "horizon.bin").write_bytes(body)
    return {"file": "horizon.bin", "tex": "horizon_tex.bin", "rect": [x0, z0, x1, z1], "step": HZ_STEP, "chunks": len(secs),
            "triangles": tris, "bytes": len(body) + 8 + HZ_TEX * HZ_TEX * 3, "yMin": round(float(Y.min()), 1), "yMax": round(float(Y.max()), 1)}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=str(C.ROOT / "Assets/StreamingAssets/Annecy"))
    ap.add_argument("--only", default=None, help="i,j of a single tile (debug)")
    a = ap.parse_args()
    t0 = time.time()
    raw = C.work_dir() / "raw"; meta = json.loads((raw / "fetch_meta.json").read_text())
    fr = C.Frame.load()
    core_ground = None
    ce = C.work_dir().parent / "audit"
    if (ce / "unity_export.json").exists():
        m = json.loads((ce / "unity_export.json").read_text())
        g = np.fromfile(ce / "unity_ground.f32", "<f4").reshape(m["nz"], m["nx"])
        core_ground = (g, m["x0"], m["z0"])
    core_bld = None
    if (ce / "unity_bldtop_margin.f32").exists() and "margin" in m:
        mg = m["margin"]
        core_bld = (np.fromfile(ce / "unity_bldtop_margin.f32", "<f4").reshape(mg["nz"], mg["nx"]), mg["x0"], mg["z0"])
    dem = Dem(raw, meta, fr, core_ground)
    out = Path(a.out); out.mkdir(parents=True, exist_ok=True)
    for old in out.glob("t_*.bin"):
        old.unlink()

    from shapely.geometry import shape, Polygon, Point, box
    from shapely.prepared import prep
    commune = json.loads((raw / "commune.geojson").read_text())
    cpoly = Polygon([fr.to_unity(c[0], c[1]) for c in max(commune["geometry"]["coordinates"], key=lambda p: Polygon(p[0]).area)[0]])
    blds = prep_buildings(raw, fr, core_bld)
    roads = prep_lines(json.loads((raw / "roads.geojson").read_text())["features"], fr)
    wways = prep_lines(json.loads((raw / "waterways.geojson").read_text())["features"], fr)
    waters = prep_polys(json.loads((raw / "water_areas.geojson").read_text())["features"], fr)
    for props, rings in waters:
        if props.get("nature") == "Lac":
            pts = np.array(rings[0]); inner = Polygon(rings[0]).buffer(-30)
            samp = [p for p in np.array(inner.exterior.coords)[::5]] if not inner.is_empty and inner.geom_type == "Polygon" else pts
            props["_level"] = float(np.median(dem.sample(np.array(samp)[:, 0], np.array(samp)[:, 1])))
    vege = prep_polys(json.loads((raw / "vegetation.geojson").read_text())["features"], fr)
    osm = json.loads((raw / "osm.json").read_text())["elements"]
    green, urban_like, osm_trees = [], [], []
    for e in osm:
        t = e.get("tags", {})
        if e["type"] == "node":
            x, z = fr.to_unity(*C.to_l93(e["lon"], e["lat"]))
            osm_trees.append((x, z)); continue
        if "geometry" in e and len(e["geometry"]) >= 4:
            r = clean_ring([fr.to_unity(*C.to_l93(p["lon"], p["lat"])) for p in e["geometry"]])
            if len(r) >= 3:
                kind = t.get("leisure") or t.get("landuse")
                (green if kind != "forest" else vege).append((kind, [r]) if kind != "forest" else ({"nature": "Bois"}, [r]))

    # tiles covering the commune (Unity frame)
    minx, minz, maxx, maxz = cpoly.bounds
    I0, I1 = int(math.floor(minx / TILE)), int(math.floor(maxx / TILE)); J0, J1 = int(math.floor(minz / TILE)), int(math.floor(maxz / TILE))
    cprep = prep(cpoly.buffer(300))

    def bucket_by_tile(items, xy):
        d = defaultdict(list)
        for it in items:
            x, z = xy(it); d[(int(math.floor(x / TILE)), int(math.floor(z / TILE)))].append(it)
        return d

    def bucket_lines(items):
        d = defaultdict(list)
        for props, pts in items:
            keys = set((int(math.floor(p[0] / TILE)), int(math.floor(p[1] / TILE))) for p in pts)
            for k in keys:
                sub = [p for p in pts if (int(math.floor(p[0] / TILE)), int(math.floor(p[1] / TILE))) == k]
                # keep contiguous runs inside the tile, padded by one vertex on each side for continuity
                runs, cur = [], []
                for idx, p in enumerate(pts):
                    if (int(math.floor(p[0] / TILE)), int(math.floor(p[1] / TILE))) == k:
                        if not cur and idx > 0: cur.append(pts[idx - 1])
                        cur.append(p)
                    elif cur:
                        cur.append(p); runs.append(cur); cur = []
                if cur: runs.append(cur)
                for r in runs:
                    if len(r) >= 2: d[k].append((props, r))
        return d

    def bucket_polys(items):
        d = defaultdict(list)
        for props, rings in items:
            pg = Polygon(rings[0])
            if not pg.is_valid:
                pg = pg.buffer(0)
            x0b, z0b, x1b, z1b = pg.bounds
            for ii in range(int(math.floor(x0b / TILE)), int(math.floor(x1b / TILE)) + 1):
                for jj in range(int(math.floor(z0b / TILE)), int(math.floor(z1b / TILE)) + 1):
                    cl = pg.intersection(box(ii * TILE, jj * TILE, (ii + 1) * TILE, (jj + 1) * TILE))
                    if cl.is_empty:
                        continue
                    geoms = [cl] if cl.geom_type == "Polygon" else [g for g in getattr(cl, "geoms", []) if g.geom_type == "Polygon"]
                    for g in geoms:
                        rr = [clean_ring(list(g.exterior.coords))] + [clean_ring(list(h.coords)) for h in g.interiors]
                        rr = [r for r in rr if len(r) >= 3]
                        if rr: d[(ii, jj)].append((props, rr))
        return d

    B = bucket_by_tile(blds, lambda b: b["c"])
    RD = bucket_lines(roads); WW = bucket_lines(wways); WA = bucket_polys(waters); VG = bucket_polys(vege)
    GR = bucket_polys([({"k": k}, r) for k, r in green])
    # trees: OSM single trees + deterministic fill of forests (1 per 110 m2), never inside the core
    trees = defaultdict(list)
    rng = np.random.default_rng(74010)
    for (x, z) in osm_trees:
        if not in_core(x, z):
            trees[(int(math.floor(x / TILE)), int(math.floor(z / TILE)))].append((x, z, 0.8 + 0.5 * rng.random(), 0))
    for (k, lst) in VG.items():
        for props, rings in lst:
            if props.get("nature") not in FOREST:
                continue
            pg = Polygon(rings[0], rings[1:])
            if not pg.is_valid: pg = pg.buffer(0)
            n = int(pg.area / 110)
            if n <= 0: continue
            x0b, z0b, x1b, z1b = pg.bounds; pp = prep(pg)
            cand = np.column_stack([x0b + rng.random(n * 2) * (x1b - x0b), z0b + rng.random(n * 2) * (z1b - z0b)])
            conif = props.get("nature") == "Forêt fermée de conifères"
            mixed = props.get("nature") == "Forêt fermée mixte"
            got = 0
            for x, z in cand:
                if got >= n: break
                if in_core(x, z) or not pp.contains(Point(x, z)): continue
                kind = 1 if conif or (mixed and rng.random() < 0.5) else 0
                trees[k].append((x, z, 0.75 + 0.6 * rng.random(), kind)); got += 1

    # street-name labels: per tile and per name, the midpoint of the longest named run
    labels = defaultdict(dict)
    for (k, lst) in RD.items():
        for props, pts in lst:
            name = street_name(props.get("nom_collaboratif_gauche") or props.get("nom_collaboratif_droite"))
            if not name or props.get("nature") in PATHS: continue
            inside = [p for p in pts if (int(math.floor(p[0] / TILE)), int(math.floor(p[1] / TILE))) == k and not in_core(p[0], p[1], 5)]
            if len(inside) < 3: continue
            L = sum(math.hypot(b[0] - a[0], b[1] - a[1]) for a, b in zip(inside, inside[1:]))
            if L < 40 or labels[k].get(name, (0,))[0] >= L: continue
            m = inside[len(inside) // 2]; n2 = inside[min(len(inside) - 1, len(inside) // 2 + 1)]
            hd = math.degrees(math.atan2(n2[0] - m[0], n2[1] - m[1]))
            w = props.get("largeur_de_chaussee") or ROAD_W.get(props.get("nature"), 5.0)
            labels[k][name] = (L, m[0], m[1], hd, float(w))

    tiles = []
    only = tuple(int(v) for v in a.only.split(",")) if a.only else None
    for ii in range(I0, I1 + 1):
        for jj in range(J0, J1 + 1):
            if only and (ii, jj) != only: continue
            tb = box(ii * TILE, jj * TILE, (ii + 1) * TILE, (jj + 1) * TILE)
            if not cprep.intersects(tb): continue
            if in_core(ii * TILE, jj * TILE, -0.01) and in_core((ii + 1) * TILE, (jj + 1) * TILE, -0.01): continue
            key = (ii, jj)
            tex = tile_texture(ii, jj, dem, {"urban": [], "green": [(p["k"], r) for p, r in GR.get(key, [])],
                                             "forest": [(p.get("nature"), r) for p, r in VG.get(key, [])],
                                             "roads": RD.get(key, []), "buildings": B.get(key, []),
                                             "water": [(p.get("nature"), r) for p, r in WA.get(key, [])]})
            (out / f"t_{ii}_{jj}_tex.bin").write_bytes(struct.pack("<4sHH", b"VVAX", TEX, TEX) + tex[::-1].tobytes())
            info = {"i": ii, "j": jj, "lods": []}
            ymin, ymax = 1e9, -1e9
            for lod in range(3):
                secs = []
                tm, a0, a1 = terrain_mesh(ii, jj, dem, LOD_STEP[lod]); ymin = min(ymin, a0); ymax = max(ymax, a1)
                if not tm.empty(): secs.append(tm.pack(K_TERRAIN))
                bm = building_mesh(ii, jj, B.get(key, []), dem, lod)
                if not bm.empty():
                    secs.append(bm.pack(K_BUILDINGS)); ymax = max(ymax, max(v[1] for v in bm.v))
                if lod < 2:
                    rm = road_mesh(ii, jj, RD.get(key, []), dem, lod)
                    if not rm.empty(): secs.append(rm.pack(K_ROADS))
                wm = water_mesh(ii, jj, WA.get(key, []), WW.get(key, []), dem, lod)
                if not wm.empty(): secs.append(wm.pack(K_WATER))
                ntr = nlb = 0
                if lod == 0:
                    tl = trees.get(key, [])
                    if tl:
                        arr = np.array([(x, z) for x, z, s, k in tl])
                        ys = dem.sample(arr[:, 0], arr[:, 1])
                        secs.append(trees_section(ii, jj, [(x, float(y), z, s, k) for (x, z, s, k), y in zip(tl, ys)])); ntr = len(tl)
                    lb = labels.get(key, {})
                    if lb:
                        lab = []
                        for name, (L, x, z, hd, w) in sorted(lb.items()):
                            # sign post on the right verge
                            r = math.radians(hd); ox, oz = math.cos(r) * (w / 2 + 1.2), -math.sin(r) * (w / 2 + 1.2)
                            lab.append((name, x + ox, float(dem.sample(x + ox, z + oz)), z + oz, hd))
                        secs.append(labels_section(ii, jj, lab)); nlb = len(lab)
                body = MAGIC + struct.pack("<HiiiB", VERSION, ii, jj, lod, len(secs)) + b"".join(secs)
                fn = f"t_{ii}_{jj}_L{lod}.bin"; (out / fn).write_bytes(body)
                info["lods"].append({"file": fn, "bytes": len(body), "sections": len(secs), "trees": ntr, "labels": nlb})
            info["yMin"] = round(ymin, 2); info["yMax"] = round(ymax, 2)
            info["buildings"] = len(B.get(key, []))
            info["estimatedHeights"] = sum(1 for b in B.get(key, []) if b["est"])
            tiles.append(info)
    horizon = bake_horizon(raw, meta, fr, [(t["i"] * TILE, t["j"] * TILE, (t["i"] + 1) * TILE, (t["j"] + 1) * TILE) for t in tiles], waters, out) if not only else None
    man = {"version": VERSION, "tileSize": TILE, "lodSteps": LOD_STEP, "coreRect": CORE, "texSize": TEX,
           "frame": json.loads(C.FRAME_JSON.read_text()), "commune": meta["commune"], "sources": meta["sources"],
           "credit": meta["credit"], "dataEpoch": "contemporaine (BD TOPO / OSM au moment de l'extraction) — le cœur validé reste 2010",
           "counts": {"tiles": len(tiles), "buildings": sum(t["buildings"] for t in tiles),
                      "estimatedHeights": sum(t["estimatedHeights"] for t in tiles),
                      "trees": sum(t["lods"][0]["trees"] for t in tiles), "labels": sum(t["lods"][0]["labels"] for t in tiles),
                      "bytes": sum(l["bytes"] for t in tiles for l in t["lods"]) + len(tiles) * (TEX * TEX * 3 + 8)},
           "bakeSeconds": round(time.time() - t0, 1), "horizon": horizon, "tiles": tiles}
    (out / "manifest.json").write_text(json.dumps(man, indent=1, ensure_ascii=False))
    print(json.dumps({k: man[k] for k in ("counts", "bakeSeconds", "horizon")}, indent=1))


if __name__ == "__main__":
    main()
