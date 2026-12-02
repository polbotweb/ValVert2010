using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Read-only export of the committed Val Vert world for the real-data audit (Tools/annecy/audit_core.py).
/// Opens Assets/Scenes/ValVert.unity WITHOUT saving it and writes 1 m rasters in Unity world metres to
/// &lt;VV_WORK&gt;/audit/: terrain height, building top height (max Y of building meshes), road surface coverage
/// (road meshes with upward faces + terrain asphalt layers) and the per-mesh classification used, plus building tops on
/// a grid grown by <see cref="Margin"/> (core buildings that overhang the terrains; used by Tools/annecy/bake_annecy.py).
/// Batch: unity -batchmode -nographics -quit -executeMethod ValVertWorldAudit.Export
/// </summary>
public static class ValVertWorldAudit
{
    public const string ScenePath = "Assets/Scenes/ValVert.unity";
    public const float Cell = 1f;
    /// <summary>Some core buildings overhang the core terrains: building tops are also exported on a grid grown by this
    /// margin (unity_bldtop_margin.f32), so the commune bake never duplicates them.</summary>
    public const float Margin = 150f;

    // Classification by merged-mesh name (the generators merge geometry per material: Bld_*, Store_*, StoneHouse*).
    static readonly Regex BuildingRx = new Regex(@"^(Bld_(facade|facade_chim|render_\w+|clad\w*|cladding|concrete_wall|roof_(brown|gravel\d*|slate|terracotta)|white_trim|window|glass|shopglass|coping|band_grey)|Store_(store_wall|school_wall|gym_wall|roof_flat|roof_gym|shopfront|glass|white_trim)|StoneHouse(Roof|Trim|Win)?)$");
    static readonly Regex RoadRx = new Regex(@"^(Bld_asphalt|Pave_asphalt|Store_asphalt|EastRoads|OuterRing|Parking|Parking_Aldi|demfix_Roads|Roads)$");

    public static void Export()
    {
        int code = 0;
        try { Run(); }
        catch (System.Exception e) { Debug.LogError("[VV][Audit] " + e); code = 2; }
        if (Application.isBatchMode) EditorApplication.Exit(code);
    }

    static void Run()
    {
        string outDir = ValVertPaths.Work + "audit/";
        Directory.CreateDirectory(outDir);
        EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

        var terrains = Object.FindObjectsByType<Terrain>(FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID);
        Bounds b = default; bool any = false;
        foreach (var t in terrains)
        {
            var p = t.transform.position; var s = t.terrainData.size;
            var tb = new Bounds(p + s * 0.5f, s);
            if (!any) { b = tb; any = true; } else b.Encapsulate(tb);
        }
        if (!any) throw new System.Exception("no active terrain in " + ScenePath);
        float x0 = Mathf.Floor(b.min.x), z0 = Mathf.Floor(b.min.z);
        int nx = Mathf.CeilToInt((b.max.x - x0) / Cell), nz = Mathf.CeilToInt((b.max.z - z0) / Cell);

        var ground = new float[nx * nz];
        var bld = new float[nx * nz];
        var road = new byte[nx * nz];
        for (int i = 0; i < bld.Length; i++) { bld[i] = float.NaN; ground[i] = float.NaN; }
        float mx0 = x0 - Margin, mz0 = z0 - Margin; int mnx = nx + 2 * (int)(Margin / Cell), mnz = nz + 2 * (int)(Margin / Cell);
        var bldM = new float[mnx * mnz];
        for (int i = 0; i < bldM.Length; i++) bldM[i] = float.NaN;

        // Terrain height: highest active terrain at each cell centre (terrains do not overlap in practice).
        for (int j = 0; j < nz; j++)
            for (int i = 0; i < nx; i++)
            {
                var w = new Vector3(x0 + (i + .5f) * Cell, 0, z0 + (j + .5f) * Cell);
                foreach (var t in terrains)
                {
                    var p = t.transform.position; var s = t.terrainData.size;
                    if (w.x < p.x || w.z < p.z || w.x > p.x + s.x || w.z > p.z + s.z) continue;
                    float h = t.SampleHeight(w) + p.y;
                    if (float.IsNaN(ground[j * nx + i]) || h > ground[j * nx + i]) ground[j * nx + i] = h;
                }
            }

        // Terrain asphalt layers -> road coverage.
        foreach (var t in terrains)
        {
            var td = t.terrainData; var layers = td.terrainLayers; if (layers == null || layers.Length == 0) continue;
            var asph = new List<int>();
            for (int k = 0; k < layers.Length; k++) if (layers[k] && Regex.IsMatch(layers[k].name, "asphalt", RegexOptions.IgnoreCase)) asph.Add(k);
            if (asph.Count == 0) continue;
            var am = td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight);
            var p = t.transform.position; var s = td.size;
            for (int j = 0; j < nz; j++)
                for (int i = 0; i < nx; i++)
                {
                    float wx = x0 + (i + .5f) * Cell, wz = z0 + (j + .5f) * Cell;
                    if (wx < p.x || wz < p.z || wx > p.x + s.x || wz > p.z + s.z) continue;
                    int ax = Mathf.Clamp((int)((wx - p.x) / s.x * td.alphamapWidth), 0, td.alphamapWidth - 1);
                    int az = Mathf.Clamp((int)((wz - p.z) / s.z * td.alphamapHeight), 0, td.alphamapHeight - 1);
                    float sum = 0; foreach (var k in asph) sum += am[az, ax, k];
                    if (sum > 0.5f) road[j * nx + i] |= 1;
                }
        }

        var report = new StringBuilder();
        report.Append("{\"scene\":\"").Append(ScenePath).Append("\",\"cell\":").Append(Cell)
              .Append(",\"x0\":").Append(x0).Append(",\"z0\":").Append(z0).Append(",\"nx\":").Append(nx).Append(",\"nz\":").Append(nz)
              .Append(",\"margin\":{\"x0\":").Append(mx0).Append(",\"z0\":").Append(mz0).Append(",\"nx\":").Append(mnx).Append(",\"nz\":").Append(mnz).Append('}')
              .Append(",\"terrains\":[");
        for (int k = 0; k < terrains.Length; k++)
        {
            var t = terrains[k]; var p = t.transform.position; var s = t.terrainData.size;
            report.Append(k > 0 ? "," : "").Append($"{{\"name\":\"{t.name}\",\"pos\":[{p.x},{p.y},{p.z}],\"size\":[{s.x},{s.y},{s.z}],\"res\":{t.terrainData.heightmapResolution}}}");
        }
        report.Append("],\"meshes\":[");
        bool first = true; int nb = 0, nr = 0;
        foreach (var mf in Object.FindObjectsByType<MeshFilter>(FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID))
        {
            var mr = mf.GetComponent<MeshRenderer>();
            if (!mf.sharedMesh || !mr || !mr.enabled) continue;
            string n = mf.name; bool isB = BuildingRx.IsMatch(n), isR = RoadRx.IsMatch(n);
            if (!isB && !isR) continue;
            var v = mf.sharedMesh.vertices; var tri = mf.sharedMesh.triangles; var m = mf.transform.localToWorldMatrix;
            for (int q = 0; q < v.Length; q++) v[q] = m.MultiplyPoint3x4(v[q]);
            for (int q = 0; q < tri.Length; q += 3)
            {
                Vector3 a = v[tri[q]], c = v[tri[q + 1]], d = v[tri[q + 2]];
                if (isR) { var nrm = Vector3.Cross(c - a, d - a); if (Mathf.Abs(nrm.normalized.y) < 0.7f) continue; }
                Raster(a, c, d, x0, z0, nx, nz, isB ? bld : null, isR ? road : null);
                if (isB) Raster(a, c, d, mx0, mz0, mnx, mnz, bldM, null);
            }
            if (isB) nb++; else nr++;
            report.Append(first ? "" : ",").Append($"{{\"name\":\"{n}\",\"class\":\"{(isB ? "building" : "road")}\",\"tris\":{tri.Length / 3}}}");
            first = false;
        }
        report.Append("]}");

        WriteF(outDir + "unity_ground.f32", ground); WriteF(outDir + "unity_bldtop.f32", bld);
        WriteF(outDir + "unity_bldtop_margin.f32", bldM);
        File.WriteAllBytes(outDir + "unity_road.u8", road);
        File.WriteAllText(outDir + "unity_export.json", report.ToString());
        Debug.Log($"[VV][Audit] exported {nx}x{nz} @ {Cell} m from ({x0},{z0}); building meshes {nb}, road meshes {nr} -> {outDir}");
    }

    static void WriteF(string path, float[] a)
    {
        var bytes = new byte[a.Length * 4]; System.Buffer.BlockCopy(a, 0, bytes, 0, bytes.Length); File.WriteAllBytes(path, bytes);
    }

    // Conservative XZ rasterisation of one triangle (cell centres inside the triangle, plus its vertices' cells).
    static void Raster(Vector3 a, Vector3 b, Vector3 c, float x0, float z0, int nx, int nz, float[] top, byte[] road)
    {
        int i0 = Mathf.Max(0, Mathf.FloorToInt((Mathf.Min(a.x, Mathf.Min(b.x, c.x)) - x0) / Cell));
        int i1 = Mathf.Min(nx - 1, Mathf.FloorToInt((Mathf.Max(a.x, Mathf.Max(b.x, c.x)) - x0) / Cell));
        int j0 = Mathf.Max(0, Mathf.FloorToInt((Mathf.Min(a.z, Mathf.Min(b.z, c.z)) - z0) / Cell));
        int j1 = Mathf.Min(nz - 1, Mathf.FloorToInt((Mathf.Max(a.z, Mathf.Max(b.z, c.z)) - z0) / Cell));
        float ymax = Mathf.Max(a.y, Mathf.Max(b.y, c.y));
        float area = (b.x - a.x) * (c.z - a.z) - (c.x - a.x) * (b.z - a.z);
        for (int j = j0; j <= j1; j++)
            for (int i = i0; i <= i1; i++)
            {
                float px = x0 + (i + .5f) * Cell, pz = z0 + (j + .5f) * Cell;
                bool inside;
                if (Mathf.Abs(area) < 1e-6f) inside = (i1 - i0) <= 1 && (j1 - j0) <= 1; // vertical wall: thin sliver
                else
                {
                    float w0 = (b.x - px) * (c.z - pz) - (c.x - px) * (b.z - pz);
                    float w1 = (c.x - px) * (a.z - pz) - (a.x - px) * (c.z - pz);
                    float w2 = (a.x - px) * (b.z - pz) - (b.x - px) * (a.z - pz);
                    inside = area > 0 ? (w0 >= 0 && w1 >= 0 && w2 >= 0) : (w0 <= 0 && w1 <= 0 && w2 <= 0);
                }
                if (!inside) continue;
                int k = j * nx + i;
                if (top != null && (float.IsNaN(top[k]) || ymax > top[k])) top[k] = ymax;
                if (road != null) road[k] |= 2;
            }
    }
}
