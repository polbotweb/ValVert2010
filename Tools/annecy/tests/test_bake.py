"""Offline tests: commune bake helpers and tile layout (no network): python3 -m unittest discover -s Tools/annecy/tests"""
import struct
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import bake_annecy as B    # noqa: E402


class Bake(unittest.TestCase):
    def test_street_names(self):
        self.assertEqual(B.street_name("CHE DE LA PRAIRIE"), "Chemin de la Prairie")
        self.assertEqual(B.street_name("R DE L'ETAIN"), "Rue de l'Etain")
        self.assertEqual(B.street_name("R SAINT-MICHEL"), "Rue Saint-Michel")
        self.assertEqual(B.street_name("AV D'AIX LES BAINS"), "Avenue d'Aix les Bains")

    def test_core_rect(self):
        self.assertTrue(B.in_core(365, 130)); self.assertFalse(B.in_core(1100, 0)); self.assertTrue(B.in_core(970, 0, 10))

    def test_mesh_section_layout(self):
        mb = B.MeshB(500.0, 1000.0)
        a = mb.vert(500, 1, 1000, 0, 0); b = mb.vert(510, 1, 1000, 1, 0); c = mb.vert(500, 1, 1010, 0, 1)
        mb.tri(4, a, c, b)
        raw = mb.pack(B.K_BUILDINGS)
        kind, vc, sm = struct.unpack_from("<BIB", raw, 0)
        self.assertEqual((kind, vc, sm), (B.K_BUILDINGS, 3, 1))
        off = 6 + vc * 12 + vc * 8
        m, ic = struct.unpack_from("<BI", raw, off)
        self.assertEqual((m, ic), (4, 3)); self.assertEqual(len(raw), off + 5 + 12)
        self.assertEqual(struct.unpack_from("<3f", raw, 6 + 12), (10.0, 1.0, 0.0))   # tile-local positions

    def test_terrain_mesh_skips_core(self):
        class FlatDem:
            def sample(self, x, z):
                import numpy as np
                return np.zeros_like(np.asarray(x, float))
        mb, lo, hi = B.terrain_mesh(0, 0, FlatDem(), 25.0)        # z 0..500: only the rows north of the core (z > 354.6) remain
        self.assertEqual(sum(len(v) for v in mb.sub.values()), 20 * 6 * 6)
        mb, lo, hi = B.terrain_mesh(2, 0, FlatDem(), 25.0)        # x 1000..1500: outside
        self.assertEqual(sum(len(v) for v in mb.sub.values()), 20 * 20 * 6)


if __name__ == "__main__":
    unittest.main()
