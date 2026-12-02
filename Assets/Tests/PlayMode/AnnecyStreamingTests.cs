#if UNITY_EDITOR
using System.Collections;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>The commune layer streams a synthetic dataset in Play Mode: worker-thread parse, budgeted build, LOD switch, unload.</summary>
public class AnnecyStreamingTests
{
    static byte[] Tile(int i, int j, int lod)
    {
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("VVA1")); w.Write((ushort)1); w.Write(i); w.Write(j); w.Write(lod); w.Write((byte)1);
        w.Write((byte)1); w.Write(4u); w.Write((byte)1);
        foreach (var v in new[] { new Vector3(0, 0, 0), new Vector3(500, 0, 0), new Vector3(0, 0, 500), new Vector3(500, 0, 500) }) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        for (int k = 0; k < 4; k++) { w.Write(0f); w.Write(0f); }
        w.Write((byte)0); w.Write(6u); foreach (var k in new uint[] { 0, 2, 1, 1, 2, 3 }) w.Write(k);
        return ms.ToArray();
    }

    [UnityTest] public IEnumerator StreamsLoadsSwitchesLodAndUnloads()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vv_annecy_play_" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"version\":1,\"tileSize\":500,\"texSize\":0,\"tiles\":[{\"i\":4,\"j\":4},{\"i\":5,\"j\":4}]}");
        foreach (var (i, j) in new[] { (4, 4), (5, 4) }) for (int l = 0; l < 3; l++) File.WriteAllBytes(Path.Combine(dir, $"t_{i}_{j}_L{l}.bin"), Tile(i, j, l));
        var s = Object.Instantiate(AssetDatabase.LoadAssetAtPath<ValVertAnnecySettings>("Assets/Settings/World/AnnecyLayer.asset"));
        s.dataFolder = dir; s.supersededObjects = new string[0]; s.updateInterval = 0f;
        var viewer = new GameObject("viewer").transform; viewer.position = new Vector3(2250, 0, 2250);
        var go = new GameObject("annecy_play"); go.SetActive(false);
        var w = go.AddComponent<ValVertAnnecyWorld>(); w.settings = s; w.viewer = viewer;
        try
        {
            go.SetActive(true);
            Assert.IsTrue(w.enabled && w.Ready);
            float t0 = Time.realtimeSinceStartup;
            while (w.CountAtLod(0) < 2 && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            Assert.AreEqual(2, w.CountAtLod(0)); Assert.AreEqual(4, w.LoadedTriangles);
            yield return null;
            Assert.GreaterOrEqual(w.FirstLoadSeconds, 0f);
            viewer.position = new Vector3(2250, 0, 2250 + 1500);             // ~1.25 km from both tiles -> LOD1
            t0 = Time.realtimeSinceStartup;
            while (w.CountAtLod(1) < 2 && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            Assert.AreEqual(2, w.CountAtLod(1));
            viewer.position = new Vector3(90000, 0, 0);
            t0 = Time.realtimeSinceStartup;
            while (w.LoadedTiles > 0 && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            Assert.AreEqual(0, w.LoadedTiles);
        }
        finally { Object.Destroy(go); Object.Destroy(viewer.gameObject); Object.Destroy(s); }
        yield return null;
        Directory.Delete(dir, true);
    }
}
#endif
