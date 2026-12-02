"""Shared helpers for the Annecy real-data pipeline (free, reproducible, cached).

Frame
-----
The validated Val Vert core was generated in a local equirectangular frame (Tools/generators/*.py):
    x_east  = (lon - LON0) * KX        z_north = (lat - LAT0) * KZ        (metres, Unity X / Unity Z)
The commune-wide layer is produced in RGF93 / Lambert-93 (EPSG:2154) and brought into Unity with ONE
2-D similarity (rotation + uniform scale + translation) fitted on the core area, so that both layers share
Unity metres and Unity +Z keeps pointing to geographic north at the core (Lambert-93 grid north is rotated
by the meridian convergence, ~2.25 deg here). The fit residual over the core is reported by audit_core.py.
Altitudes: Unity Y = NGF-IGN69 altitude - Y0_NGF (core datum, measured against RGE ALTI by audit_core.py).

Data sources (cited in README "Sources et licences"):
  * IGN BD TOPO(R) V3 via the Geoplateforme WFS  - Licence Ouverte Etalab 2.0
  * IGN RGE ALTI(R) via the Geoplateforme WMS-R  - Licence Ouverte Etalab 2.0
  * OpenStreetMap contributors via Overpass       - ODbL 1.0
The fetch logic is a Python port of Ishaq74/valvert3 scripts/fetch-annecy-bdtopo.mjs and
fetch-annecy-terrain.mjs (commune 74010, paging, checkpoints, sequential Overpass failover), adapted to
request Lambert-93 directly and to read RGE ALTI as a float32 grid from the WMS-R.
"""
from __future__ import annotations

import hashlib
import json
import math
import os
import time
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FRAME_JSON = ROOT / "Assets/Settings/World/annecy_frame.json"

CITY_CODE = "74010"
WFS_URL = "https://data.geopf.fr/wfs/ows"
WMSR_URL = "https://data.geopf.fr/wms-r/wms"
DEM_LAYER = "ELEVATION.ELEVATIONGRIDCOVERAGE.HIGHRES"   # RGE ALTI 1 m / 5 m mosaic
OVERPASS = [
    "https://overpass-api.de/api/interpreter",
    "https://overpass.private.coffee/api/interpreter",
    "https://maps.mail.ru/osm/tools/overpass/api/interpreter",
]
PAGE = 1000
UA = "ValVert2010-pipeline/1.0 (+https://github.com/polbotweb/ValVert2010)"

# Core generator frame (Tools/generators/*.py, terrain_info.json).
LON0, LAT0 = 6.107796675787339, 45.88915585177747
KX, KZ = 77484.84777609128, 111132.9


def work_dir() -> Path:
    w = os.environ.get("VV_WORK") or "/workspace/valvert"
    p = Path(w) / "annecy"
    p.mkdir(parents=True, exist_ok=True)
    return p


def cache_dir() -> Path:
    p = work_dir() / "cache"
    p.mkdir(parents=True, exist_ok=True)
    return p


# ---------------------------------------------------------------- projection (no pyproj needed at runtime)
_A = 6378137.0
_E = math.sqrt(0.0066943800229)   # GRS80
_PHI1, _PHI2, _PHI0, _LAM0 = map(math.radians, (49.0, 44.0, 46.5, 3.0))


def _m(phi): return math.cos(phi) / math.sqrt(1 - _E * _E * math.sin(phi) ** 2)
def _t(phi): return math.tan(math.pi / 4 - phi / 2) / ((1 - _E * math.sin(phi)) / (1 + _E * math.sin(phi))) ** (_E / 2)


_N = (math.log(_m(_PHI1)) - math.log(_m(_PHI2))) / (math.log(_t(_PHI1)) - math.log(_t(_PHI2)))
_F = _m(_PHI1) / (_N * _t(_PHI1) ** _N)
_RHO0 = _A * _F * _t(_PHI0) ** _N


def to_l93(lon: float, lat: float) -> tuple[float, float]:
    """WGS84/RGF93 lon/lat (deg) -> Lambert-93 (m). Same formula as valvert3 toLambert93."""
    rho = _A * _F * _t(math.radians(lat)) ** _N
    th = _N * (math.radians(lon) - _LAM0)
    return 700000 + rho * math.sin(th), 6600000 + _RHO0 - rho * math.cos(th)


def from_l93(e: float, n: float) -> tuple[float, float]:
    dx, dy = e - 700000, _RHO0 - (n - 6600000)
    rho = math.hypot(dx, dy) * (1 if _N > 0 else -1)
    th = math.atan2(dx, dy)
    t = (rho / (_A * _F)) ** (1 / _N)
    phi = math.pi / 2 - 2 * math.atan(t)
    for _ in range(12):
        es = _E * math.sin(phi)
        phi = math.pi / 2 - 2 * math.atan(t * ((1 - es) / (1 + es)) ** (_E / 2))
    return math.degrees(th / _N + _LAM0), math.degrees(phi)


def core_to_lonlat(x: float, z: float) -> tuple[float, float]:
    return LON0 + x / KX, LAT0 + z / KZ


def lonlat_to_core(lon: float, lat: float) -> tuple[float, float]:
    return (lon - LON0) * KX, (lat - LAT0) * KZ


def fit_frame(half_x: float = 900.0, half_z: float = 600.0, step: float = 50.0) -> dict:
    """Least-squares similarity  L93 = O + s*R(theta)*(x,z)  over the core area. Returns the frame dict."""
    pts = []
    x = -half_x
    while x <= half_x + 1e-6:
        z = -half_z
        while z <= half_z + 1e-6:
            e, n = to_l93(*core_to_lonlat(x, z))
            pts.append((x, z, e, n))
            z += step
        x += step
    mx = sum(p[0] for p in pts) / len(pts); mz = sum(p[1] for p in pts) / len(pts)
    me = sum(p[2] for p in pts) / len(pts); mn = sum(p[3] for p in pts) / len(pts)
    sa = sb = ss = 0.0
    for x, z, e, n in pts:
        x -= mx; z -= mz; e -= me; n -= mn
        sa += x * e + z * n
        sb += x * n - z * e
        ss += x * x + z * z
    a, b = sa / ss, sb / ss                       # s*cos, s*sin
    oe, on = me - (a * mx - b * mz), mn - (b * mx + a * mz)
    res = [math.hypot(oe + a * x - b * z - e, on + b * x + a * z - n) for x, z, e, n in pts]
    return {"originL93": [oe, on], "a": a, "b": b, "scale": math.hypot(a, b),
            "thetaDeg": math.degrees(math.atan2(b, a)), "fitResidualMaxM": max(res),
            "fitResidualMeanM": sum(res) / len(res), "fitHalfExtentM": [half_x, half_z]}


class Frame:
    """Unity (x, z) <-> Lambert-93 (E, N) similarity + vertical datum."""

    def __init__(self, d: dict):
        self.d = d
        self.oe, self.on = d["originL93"]
        self.a, self.b = d["a"], d["b"]
        self.y0 = d.get("y0NGF", 450.2)
        k = self.a * self.a + self.b * self.b
        self.ia, self.ib = self.a / k, -self.b / k

    @classmethod
    def load(cls, path: Path = FRAME_JSON) -> "Frame":
        return cls(json.loads(Path(path).read_text()))

    def to_l93(self, x, z):
        return self.oe + self.a * x - self.b * z, self.on + self.b * x + self.a * z

    def to_unity(self, e, n):
        de, dn = e - self.oe, n - self.on
        return self.ia * de - self.ib * dn, self.ib * de + self.ia * dn


# ---------------------------------------------------------------- HTTP with on-disk cache
def http_get(url: str, cache: bool = True, timeout: int = 120, retries: int = 4, binary: bool = False, data: bytes | None = None):
    key = hashlib.sha1((url + (data.decode() if data else "")).encode()).hexdigest()
    cp = cache_dir() / "http" / key[:2] / key
    if cache and cp.exists():
        b = cp.read_bytes()
        return b if binary else b.decode("utf-8")
    last = None
    for i in range(retries):
        try:
            req = urllib.request.Request(url, data=data, headers={"User-Agent": UA})
            with urllib.request.urlopen(req, timeout=timeout) as r:
                b = r.read()
            if cache:
                cp.parent.mkdir(parents=True, exist_ok=True)
                tmp = cp.with_suffix(".tmp"); tmp.write_bytes(b); tmp.replace(cp)
            return b if binary else b.decode("utf-8")
        except Exception as e:  # noqa: BLE001 - network: retry with backoff, then fail loudly
            last = e
            time.sleep(2 * (i + 1))
    raise RuntimeError(f"GET failed after {retries} tries: {url[:160]} : {last}")


def wfs_layer(type_name: str, bbox_l93, extra: dict | None = None) -> list[dict]:
    """All features of a BD TOPO layer intersecting a Lambert-93 bbox, paged (STARTINDEX), in EPSG:2154."""
    feats, seen = [], set()
    start = 0
    while True:
        q = {"SERVICE": "WFS", "VERSION": "2.0.0", "REQUEST": "GetFeature", "TYPENAMES": type_name,
             "SRSNAME": "EPSG:2154", "OUTPUTFORMAT": "application/json", "COUNT": PAGE, "STARTINDEX": start,
             "SORTBY": "cleabs",
             "BBOX": ",".join(f"{v:.2f}" for v in bbox_l93) + ",urn:ogc:def:crs:EPSG::2154"}
        if extra:
            q.update(extra)
        page = json.loads(http_get(WFS_URL + "?" + urllib.parse.urlencode(q)))
        fs = page.get("features")
        if fs is None:
            raise RuntimeError(f"WFS {type_name}: no features array")
        added = 0
        for f in fs:
            k = f.get("id") or (f.get("properties") or {}).get("cleabs")
            if k in seen:
                continue
            seen.add(k); feats.append(f); added += 1
        if len(fs) < PAGE or added == 0:
            return feats
        start += PAGE


def wfs_commune(code: str = CITY_CODE) -> dict:
    q = {"SERVICE": "WFS", "VERSION": "2.0.0", "REQUEST": "GetFeature", "TYPENAMES": "BDTOPO_V3:commune",
         "SRSNAME": "EPSG:2154", "OUTPUTFORMAT": "application/json", "CQL_FILTER": f"code_insee='{code}'"}
    fs = json.loads(http_get(WFS_URL + "?" + urllib.parse.urlencode(q)))["features"]
    if len(fs) != 1:
        raise RuntimeError(f"commune {code}: {len(fs)} features")
    return fs[0]


def dem_grid(bbox_l93, res: float, max_px: int = 2000):
    """RGE ALTI heights (m NGF) on a regular grid of cell `res` covering bbox (cell centres), row 0 = SOUTH.
    Fetched from the WMS-R as float32 BIL in blocks of at most max_px x max_px."""
    import numpy as np
    x0, y0, x1, y1 = bbox_l93
    nx = int(round((x1 - x0) / res)); ny = int(round((y1 - y0) / res))
    out = np.full((ny, nx), np.nan, dtype=np.float32)
    for by in range(0, ny, max_px):
        for bx in range(0, nx, max_px):
            w = min(max_px, nx - bx); h = min(max_px, ny - by)
            bb = (x0 + bx * res, y0 + by * res, x0 + (bx + w) * res, y0 + (by + h) * res)
            q = {"SERVICE": "WMS", "VERSION": "1.3.0", "REQUEST": "GetMap", "LAYERS": DEM_LAYER, "STYLES": "",
                 "CRS": "EPSG:2154", "BBOX": ",".join(f"{v:.3f}" for v in bb), "WIDTH": w, "HEIGHT": h,
                 "FORMAT": "image/x-bil;bits=32"}
            raw = http_get(WMSR_URL + "?" + urllib.parse.urlencode(q), binary=True)
            if len(raw) != w * h * 4:
                raise RuntimeError(f"DEM block {bb}: {len(raw)} bytes, expected {w*h*4} ({raw[:200]!r})")
            a = np.frombuffer(raw, dtype="<f4").reshape(h, w)[::-1]   # image row 0 = north -> flip to south-first
            a = np.where(a < -1000, np.nan, a)
            out[by:by + h, bx:bx + w] = a
    return out


def overpass(query: str) -> dict:
    """Sequential failover only (never parallel), as in valvert3."""
    errs = []
    for host in OVERPASS:
        try:
            body = http_get(host, data=urllib.parse.urlencode({"data": query}).encode(), timeout=200, retries=2)
            d = json.loads(body)
            if "elements" not in d:
                raise RuntimeError("no elements")
            if d.get("remark") and "error" in d["remark"].lower():
                raise RuntimeError(d["remark"])
            return d
        except Exception as e:  # noqa: BLE001
            errs.append(f"{host}: {e}")
    raise RuntimeError("Overpass failed: " + " | ".join(errs))
