#!/usr/bin/env python3
"""Visual 2010 check of audit candidates: IGN orthophoto 2006-2010 vs current orthophoto, footprint outlined.

  python3 Tools/annecy/ortho_check.py   ->  <VV_WORK>/annecy/audit/ortho_check.jpg (+ ortho_check.json, index -> centroid)
Orthophotos: IGN BD ORTHO (Géoplateforme WMS-R), Licence Ouverte Etalab 2.0. Reference images only (not shipped).
"""
from __future__ import annotations

import json
import sys
import urllib.parse
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import annecy_common as C  # noqa: E402

LAYERS = ("ORTHOIMAGERY.ORTHOPHOTOS2006-2010", "ORTHOIMAGERY.ORTHOPHOTOS")


def ortho(layer, e, n, half=45, px=180):
    q = {"SERVICE": "WMS", "VERSION": "1.3.0", "REQUEST": "GetMap", "LAYERS": layer, "STYLES": "", "CRS": "EPSG:2154",
         "BBOX": f"{e-half},{n-half},{e+half},{n+half}", "WIDTH": px, "HEIGHT": px, "FORMAT": "image/jpeg"}
    import io
    from PIL import Image
    return Image.open(io.BytesIO(C.http_get(C.WMSR_URL + "?" + urllib.parse.urlencode(q), binary=True))).convert("RGB")


def main():
    from PIL import Image, ImageDraw
    out = C.work_dir() / "audit"
    rep = json.loads((out / "audit_core.json").read_text())
    fr = C.Frame(C.fit_frame())
    cands = [b for b in rep["buildings"]["post2015CandidatesInCore"] if b["areaM2"] >= 100]
    cands += [dict(b, missing=True) for b in rep["buildings"]["missingList"] if b["areaM2"] >= 100]
    half, px = 45, 180
    cols = 4
    W = cols * (2 * px + 12); H = ((len(cands) + cols - 1) // cols) * (px + 18)
    sheet = Image.new("RGB", (W, H), (20, 20, 20)); d = ImageDraw.Draw(sheet)
    idx = []
    for k, b in enumerate(cands):
        e, n = fr.to_l93(*b["centroid"])
        x0 = (k % cols) * (2 * px + 12); y0 = (k // cols) * (px + 18)
        for li, lay in enumerate(LAYERS):
            im = ortho(lay, e, n, half, px)
            dd = ImageDraw.Draw(im)
            r = 3; c = px / 2
            dd.ellipse((c - r, c - r, c + r, c + r), outline=(255, 0, 0) if not b.get("missing") else (0, 160, 255), width=2)
            sheet.paste(im, (x0 + li * px, y0 + 16))
        d.text((x0 + 2, y0 + 2), f"#{k} ({b['centroid'][0]:.0f},{b['centroid'][1]:.0f}) {'MISSING ' if b.get('missing') else ''}db{b.get('dbYear','')} h{b.get('hauteurBDTOPO')}", fill=(255, 255, 0))
        idx.append({"i": k, **b})
    sheet.save(out / "ortho_check.jpg", quality=88)
    (out / "ortho_check.json").write_text(json.dumps(idx, indent=1, ensure_ascii=False))
    print(len(cands), "candidates ->", out / "ortho_check.jpg")


if __name__ == "__main__":
    main()
