using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace ValVert.Tests.EditMode
{
    /// <summary>Commune layer: tile format, LOD policy, committed settings, and a synthetic tile loaded through the real streamer.</summary>
    public class AnnecyLayerTests
    {
        internal static byte[] SyntheticTile(int i, int j, int lod)
        {
            using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("VVA1")); w.Write((ushort)1); w.Write(i); w.Write(j); w.Write(lod); w.Write((byte)3);
            // terrain: one quad, 4 vertices, submesh 0
            w.Write((byte)1); w.Write(4u); w.Write((byte)1);
            foreach (var v in new[] { new Vector3(0, 0, 0), new Vector3(500, 0, 0), new Vector3(0, 0, 500), new Vector3(500, 0, 500) }) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
            foreach (var u in new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) }) { w.Write(u.x); w.Write(u.y); }
            w.Write((byte)0); w.Write(6u); foreach (var k in new uint[] { 0, 2, 1, 1, 2, 3 }) w.Write(k);
            // trees: 2
            w.Write((byte)5); w.Write(2u);
            for (int t = 0; t < 2; t++) { w.Write(100f + t); w.Write(0f); w.Write(200f); w.Write(1f); w.Write((byte)t); }
            // labels: 1
            w.Write((byte)6); w.Write((ushort)1); w.Write(250f); w.Write(0f); w.Write(250f); w.Write(90f);
            var txt = Encoding.UTF8.GetBytes("Rue de la Cité"); w.Write((ushort)txt.Length); w.Write(txt);
            return ms.ToArray();
        }

        internal static string WriteSyntheticDataset()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vv_annecy_test_" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"),
                "{\"version\":1,\"tileSize\":500,\"coreRect\":[-532,-354.6,964,354.6],\"texSize\":2,\"tiles\":[{\"i\":4,\"j\":4,\"yMin\":0,\"yMax\":10,\"buildings\":0}]}");
            for (int l = 0; l < 3; l++) File.WriteAllBytes(Path.Combine(dir, $"t_4_4_L{l}.bin"), SyntheticTile(4, 4, l));
            var tex = new byte[8 + 2 * 2 * 3]; Encoding.ASCII.GetBytes("VVAX").CopyTo(tex, 0); tex[4] = 2; tex[6] = 2;
            File.WriteAllBytes(Path.Combine(dir, "t_4_4_tex.bin"), tex);
            return dir;
        }

        [Test] public void Tile_RoundTrip()
        {
            var d = ValVertAnnecyTile.Parse(SyntheticTile(3, -2, 1));
            Assert.AreEqual((3, -2, 1), (d.i, d.j, d.lod));
            Assert.AreEqual(1, d.meshes.Count); Assert.AreEqual(ValVertAnnecyTile.Kind.Terrain, d.meshes[0].kind);
            Assert.AreEqual(2, d.TriangleCount); Assert.AreEqual(2, d.trees.Length); Assert.AreEqual(1, d.trees[1].type);
            Assert.AreEqual("Rue de la Cité", d.labels[0].text); Assert.AreEqual(new Vector3(500, 0, 500), d.meshes[0].positions[3]);
        }

        [Test] public void Tile_RejectsBadMagicVersionAndIndices()
        {
            var b = SyntheticTile(0, 0, 0); b[0] = (byte)'X';
            Assert.Throws<InvalidDataException>(() => ValVertAnnecyTile.Parse(b));
            b = SyntheticTile(0, 0, 0); b[4] = 9;
            Assert.Throws<InvalidDataException>(() => ValVertAnnecyTile.Parse(b));
            b = SyntheticTile(0, 0, 0); b[4 + 2 + 12 + 1 + 1 + 4 + 1 + 48 + 32 + 5] = 77;   // first index out of range
            Assert.Throws<InvalidDataException>(() => ValVertAnnecyTile.Parse(b));
        }

        [Test] public void Texture_SizeChecked()
        {
            var t = new byte[8 + 12]; Encoding.ASCII.GetBytes("VVAX").CopyTo(t, 0); t[4] = 2; t[6] = 2;
            ValVertAnnecyTile.ParseTexture(t, out int w, out int h); Assert.AreEqual((2, 2), (w, h));
            Assert.Throws<InvalidDataException>(() => ValVertAnnecyTile.ParseTexture(new byte[10], out _, out _));
        }

        [Test] public void Lod_DistanceAndHysteresis()
        {
            var r = new Rect(0, 0, 500, 500);
            Assert.AreEqual(0f, ValVertAnnecyLod.DistanceToRect(new Vector2(10, 10), r));
            Assert.AreEqual(5f, ValVertAnnecyLod.DistanceToRect(new Vector2(503, 504), r), 1e-4f);
            Assert.AreEqual(0, ValVertAnnecyLod.Desired(100, ValVertAnnecyLod.Unloaded, 650, 1800, 16000));
            Assert.AreEqual(1, ValVertAnnecyLod.Desired(1000, ValVertAnnecyLod.Unloaded, 650, 1800, 16000));
            Assert.AreEqual(ValVertAnnecyLod.Unloaded, ValVertAnnecyLod.Desired(20000, 2, 650, 1800, 16000));
            Assert.AreEqual(0, ValVertAnnecyLod.Desired(680, 0, 650, 1800, 16000, 60));   // inside hysteresis: keep LOD0
            Assert.AreEqual(1, ValVertAnnecyLod.Desired(720, 0, 650, 1800, 16000, 60));
            Assert.AreEqual(2, ValVertAnnecyLod.Desired(16030, 2, 650, 1800, 16000, 60)); // keep until r2 + hysteresis
        }

        [Test] public void CommittedSettings_AreLinkedAndValid()
        {
            var cfg = AssetDatabase.LoadAssetAtPath<ValVertWorldConfig>("Assets/Settings/World/ValVertWorldConfig.asset");
            Assert.IsNotNull(cfg); Assert.IsNotNull(cfg.annecy, "ValVertWorldConfig.annecy unset");
            CollectionAssert.IsEmpty(cfg.Validate());
            foreach (var m in cfg.annecy.walls) Assert.IsNotNull(m);
            foreach (var m in cfg.annecy.roofs) Assert.IsNotNull(m);
            Assert.IsNotNull(cfg.annecy.MaterialFor(ValVertAnnecyTile.Kind.Roads, 1));
        }

        [Test] public void Config_RejectsBadRadii()
        {
            var cfg = ScriptableObject.CreateInstance<ValVertWorldConfig>();
            var s = Object.Instantiate(AssetDatabase.LoadAssetAtPath<ValVertAnnecySettings>("Assets/Settings/World/AnnecyLayer.asset"));
            try
            {
                cfg.annecy = s; s.lod1Radius = s.lod0Radius - 1;
                Assert.That(cfg.Validate(), Has.Some.Contains("LOD radii"));
            }
            finally { Object.DestroyImmediate(s); Object.DestroyImmediate(cfg); }
        }

        [Test] public void Streamer_LoadsSyntheticTile_AndReleasesEverything()
        {
            string dir = WriteSyntheticDataset();
            var s = Object.Instantiate(AssetDatabase.LoadAssetAtPath<ValVertAnnecySettings>("Assets/Settings/World/AnnecyLayer.asset"));
            s.dataFolder = dir; s.supersededObjects = new string[0];
            var go = new GameObject("annecy_test"); var w = go.AddComponent<ValVertAnnecyWorld>();
            try
            {
                Assert.IsTrue(w.InitializeForTools(s));
                Assert.AreEqual(1, w.TileCount);
                Assert.AreEqual(1, w.LoadAroundSync(new Vector3(2250, 0, 2250)));
                Assert.AreEqual(1, w.CountAtLod(0)); Assert.AreEqual(2, w.LoadedTriangles);
                Assert.IsNotNull(go.transform.Find("Annecy_4_4_L0/Terrain"));
                Assert.AreEqual(0, w.LoadAroundSync(new Vector3(2250, 0, 2250)));   // nothing to do
                w.LoadAroundSync(new Vector3(2000 + 500 + 1000, 0, 2250));           // ~1 km away -> LOD1
                Assert.AreEqual(1, w.CountAtLod(1));
                w.LoadAroundSync(new Vector3(60000, 0, 0));                           // far away -> unloaded
                Assert.AreEqual(0, w.LoadedTiles);
                w.ReleaseForTools();
                Assert.AreEqual(0, go.transform.childCount);
            }
            finally { Object.DestroyImmediate(go); Object.DestroyImmediate(s); Directory.Delete(dir, true); }
        }
    }
}
