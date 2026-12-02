"""Offline tests: Lambert-93 projection and the Unity frame (no network): python3 -m unittest discover -s Tools/annecy/tests"""
import json
import math
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import annecy_common as C  # noqa: E402


class Projection(unittest.TestCase):
    def test_matches_pyproj(self):
        try:
            from pyproj import Transformer
        except ImportError:
            self.skipTest("pyproj not installed")
        t = Transformer.from_crs("EPSG:4326", "EPSG:2154", always_xy=True)
        for lon, lat in [(6.1078, 45.8892), (6.13, 45.90), (2.35, 48.85), (-1.5, 43.5)]:
            e, n = C.to_l93(lon, lat); pe, pn = t.transform(lon, lat)
            self.assertLess(math.hypot(e - pe, n - pn), 0.01)

    def test_round_trip(self):
        for lon, lat in [(6.1078, 45.8892), (6.2, 45.95)]:
            e, n = C.to_l93(lon, lat); lo, la = C.from_l93(e, n)
            self.assertAlmostEqual(lo, lon, places=9); self.assertAlmostEqual(la, lat, places=9)


class FrameFile(unittest.TestCase):
    def test_committed_frame(self):
        d = json.loads(C.FRAME_JSON.read_text())
        self.assertAlmostEqual(d["thetaDeg"], 2.255, places=2)
        self.assertAlmostEqual(math.hypot(d["a"], d["b"]), 1.0, delta=0.001)
        self.assertAlmostEqual(d["y0NGF"], 450.49, places=2)

    def test_frame_round_trip_and_core_agreement(self):
        fr = C.Frame.load()
        for x, z in [(0, 0), (365, 130), (-500, -300), (5000, 8000)]:
            e, n = fr.to_l93(x, z); x2, z2 = fr.to_unity(e, n)
            self.assertAlmostEqual(x, x2, places=6); self.assertAlmostEqual(z, z2, places=6)
        # the similarity agrees with the generators' equirectangular frame within ~2 m over the core (+1 m N offset)
        for x, z in [(0, 0), (365, 130), (-500, -300), (900, 300)]:
            e, n = C.to_l93(*C.core_to_lonlat(x, z)); x2, z2 = fr.to_unity(e, n)
            self.assertLess(math.hypot(x2 - x, z2 - z), 2.5)


if __name__ == "__main__":
    unittest.main()
