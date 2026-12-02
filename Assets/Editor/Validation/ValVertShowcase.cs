using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Showcase renders of Val Vert (validated 2010 core + commune-wide Annecy layer) at named places, seasons and times.
/// Read-only: opens Assets/Scenes/ValVert.unity, wires the environment in memory, never saves.
/// Batch: unity -batchmode -quit -executeMethod ValVertShowcase.Run   (VV_SHOTS_OUT = output folder, VV_SHOTS_SET = final|debug)
/// Writes one PNG per shot + shots.json (place, date, time, weather, Annecy tiles per LOD, render ms).
/// </summary>
public static class ValVertShowcase
{
    struct Shot
    {
        public string name, label; public Vector3 pos, dir; public float fov, eye; public bool aerial;
        public int month, day; public float hour; public string season; public bool wantSnow;
    }

    static Camera cam; static ValVertClock clk; static ValVertSeasons sea; static ValVertStreetLights sl; static ValVertWeather w; static ValVertAnnecyWorld annecy;

    static Shot S(string name, string label, Vector3 p, Vector3 d, string season, float hour, float fov = 62f, float eye = 1.65f,
                  bool aerial = false)
    {
        var (m, dd) = season == "printemps" ? (4, 22) : season == "ete" ? (7, 14) : season == "automne" ? (10, 24) : (1, 15);
        return new Shot { name = name, label = label, pos = p, dir = d, fov = fov, eye = eye, aerial = aerial, month = m, day = dd, hour = hour, season = season, wantSnow = season == "hiver" };
    }

    static List<Shot> Final() => new List<Shot>
    {
        // entrances 9/11/13: the photo-validated porches (west facade, x 366.7) seen from 6-10 m along the path
        S("01_entree_n9_printemps_matin", "Entrée du n° 9 vue du chemin (8 m), printemps, 9 h 30", new Vector3(363.0f, 0, 114.5f), Door(363.0f, 114.5f, 122.4f), "printemps", 9.5f, 60f),
        S("02_entree_n11_ete_midi", "Entrée du n° 11 vue de la rampe (7 m), été, 13 h", new Vector3(369.5f, 0, 133.0f), Door(369.5f, 133.0f, 138.7f), "ete", 13f, 60f),
        S("03_entree_n13_automne_fin_apres_midi", "Entrée du n° 13 vue de la rampe (7 m), automne, 16 h 45 (soleil bas)", new Vector3(370.0f, 0, 150.0f), Door(370.0f, 150.0f, 156.0f), "automne", 16.75f, 60f),
        S("04_rampe_hiver_neige", "Rampe / chemin le long des entrées 9 → 13, hiver avec neige au sol, midi", new Vector3(365.6f, 0, 126.0f), new Vector3(0.02f, 0.02f, 0.99f), "hiver", 12.5f, 60f),
        S("05_pelouses_nord_ete", "Pelouses et chemin au nord des immeubles, vers le sud, été, 16 h", new Vector3(372.0f, 0, 210.0f), new Vector3(0f, 0.03f, -1f), "ete", 16f, 60f),
        S("06_chemin_du_bois_automne_matin", "Chemin du bois (haut de l'escalier en rondins), automne, 10 h", new Vector3(349.0f, 0, 134.6f), new Vector3(0.35f, 0.02f, 1f), "automne", 10f),
        S("07_trottoir_bas_du_val_vert_printemps", "Trottoir en bas du Val Vert, haie à gauche, printemps, 15 h", new Vector3(348.5f, 0, 176.0f), new Vector3(0.98f, 0.02f, 0.15f), "printemps", 15f, 55f),
        S("08_parking_arriere_hiver_nuit", "Parking arrière, nuit d'hiver avec neige, 6 h 30 avant l'aube (réverbères)", new Vector3(379.0f, 0, 190.0f), new Vector3(0f, 0.02f, -1f), "hiver", 6.5f),
        S("09_vue_annecy_ete_soir", "Vue sur Annecy depuis 120 m au-dessus du Val Vert, soir d'été, 21 h (soleil à 1-2° au-dessus de l'horizon)", new Vector3(380f, 120f, 120f), new Vector3(0.20f, -0.16f, 1f), "ete", 21f, 60f, 0, true),
        // snowy days of the simulated 2010 climate always come with a valley inversion haze (visibility a few hundred metres): a close high view
        S("10_val_vert_sous_la_neige_hiver", "Le Val Vert sous la neige vu de 40 m (la couche commune au loin reste peu enneigée), hiver, 12 h 30", new Vector3(330f, 55f, 90f), new Vector3(0.48f, -0.45f, 0.75f), "hiver", 12.5f, 60f, 0, true),
        S("11_val_vert_aerien_automne", "Val Vert vu du ciel : cœur 2010 et commune autour, automne, 15 h", new Vector3(-250f, 230f, -650f), new Vector3(0.55f, -0.42f, 0.72f), "automne", 15f, 60f, 0, true),
        S("12_rue_de_la_cite_printemps", "Rue de la Cité, juste à l'est du cœur (couche commune : bâtiments BD TOPO, plaque de rue), printemps, 11 h", new Vector3(1093f, 0, 176f), new Vector3(-0.47f, 0.03f, 0.88f), "printemps", 11f),
    };

    // framing candidates (VV_SHOTS_SET=debug): entrance doors seen from 6-10 m along the path, winter ramp, summer evening view
    // framing candidates (VV_SHOTS_SET=debug): the entrance views kept in Final() were picked among these
    static List<Shot> Debug() => new List<Shot>
    {
        S("e1_n9_from_north", "", new Vector3(364.5f, 0, 130.5f), Door(364.5f, 130.5f, 122.4f), "ete", 13f, 60f),
        S("e2_n11_close", "", new Vector3(368.0f, 0, 131.0f), Door(368.0f, 131.0f, 138.7f), "ete", 13f, 60f),
        S("e3_n13_close", "", new Vector3(368.5f, 0, 148.5f), Door(368.5f, 148.5f, 156.0f), "ete", 13f, 60f),
    };

    /// <summary>Direction from a path position to the entrance porch of the given door (west facade, x 366.7, door mid-height).</summary>
    static Vector3 Door(float x, float z, float doorZ) => new Vector3(366.7f - x, 0.05f, doorZ - z);

    public static void Run()
    {
        int code = 0;
        try { Render(); }
        catch (System.Exception e) { UnityEngine.Debug.LogError("[VV][Shots] " + e); code = 2; }
        if (Application.isBatchMode) EditorApplication.Exit(code);
    }

    static void Render()
    {
        string set = System.Environment.GetEnvironmentVariable("VV_SHOTS_SET") ?? "final";
        string outDir = System.Environment.GetEnvironmentVariable("VV_SHOTS_OUT");
        if (string.IsNullOrEmpty(outDir)) outDir = ValVertPaths.Work + "annecy/shots_" + set;
        Directory.CreateDirectory(outDir);
        EditorSceneManager.OpenScene("Assets/Scenes/ValVert.unity");
        var env = ValVertEnvWire.Wire(); clk = env.GetComponent<ValVertClock>(); sea = env.GetComponent<ValVertSeasons>(); sl = env.GetComponent<ValVertStreetLights>(); w = env.GetComponent<ValVertWeather>();
        SiteDress();
        clk.UseRuntimeSkyCopies();                                    // animated sky on private copies (dusk/night shots)
        cam = new GameObject("showcase_cam").AddComponent<Camera>(); cam.nearClipPlane = 0.15f; cam.tag = "MainCamera";
        foreach (var c in Object.FindObjectsByType<Camera>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) if (c != cam) c.enabled = false;
        sl.viewer = cam.transform; w.viewer = cam.transform; w.BuildShells();
        var cfg = AssetDatabase.LoadAssetAtPath<ValVertWorldConfig>("Assets/Settings/World/ValVertWorldConfig.asset");
        if (cfg && cfg.annecy && ValVertAnnecyWorld.DataAvailable(cfg.annecy))
        {
            annecy = new GameObject("AnnecyLayer").AddComponent<ValVertAnnecyWorld>();
            annecy.enabled = false;
            if (!annecy.InitializeForTools(cfg.annecy)) annecy = null;
        }
        else UnityEngine.Debug.LogWarning("[VV][Shots] Annecy layer data missing: rendering the core only");

        // winter date with simulated snow on the ground (same search as ValVertPOV)
        w.Force(ValVertWeather.Kind.Auto);

        var log = new List<string>();
        var shots = set == "debug" ? Debug() : Final();
        string only = System.Environment.GetEnvironmentVariable("VV_SHOTS_ONLY");   // optional: comma-separated name prefixes
        if (!string.IsNullOrEmpty(only)) shots = shots.FindAll(x => System.Array.Exists(only.Split(','), o => x.name.StartsWith(o.Trim())));
        bool warm = false;
        foreach (var s0 in shots)
        {
            var s = s0; PickDate(ref s);
            Place(s);
            if (annecy) annecy.LoadAroundSync(cam.transform.position);
            if (!warm) { Render(s, outDir, "_warmup.png", log, false); warm = true; }
            Render(s, outDir, s.name + ".png", log, true);
        }
        File.WriteAllText(Path.Combine(outDir, string.IsNullOrEmpty(only) ? "shots.json" : "shots_partial.json"), "[\n" + string.Join(",\n", log) + "\n]\n");
        if (annecy) { annecy.ReleaseForTools(); Object.DestroyImmediate(annecy.gameObject); }
        w.ClearShells(); Object.DestroyImmediate(cam.gameObject);
        File.Delete(Path.Combine(outDir, "_warmup.png"));
        UnityEngine.Debug.Log("[VV][Shots] DONE " + shots.Count + " -> " + outDir);
    }

    /// <summary>The photo-matched site dress (stair approach, log stairs, ramp 9-13, rear park, entrances 9/11/13 and their forecourt),
    /// rebuilt in memory exactly as ValVertSiteCompare does: the committed scene only carries the first part of it.</summary>
    static void SiteDress()
    {
        foreach (var n in new[] { "V3_StairApproach", "V3_LogStairsDress", "V3_Ramp9to13", "V3_RearPark91113", "V3_Batch2Dress", "V3_Entrances" })
        { var o = GameObject.Find(n); if (o) Object.DestroyImmediate(o); }
        if (ValVertWoods.MATS == null) ValVertWoods.MATS = new Dictionary<string, Material>();
        var rock = AssetDatabase.LoadAssetAtPath<Material>("Assets/World/Materials/rock.mat");
        if (rock) { ValVertWoods.EnsureUrp(rock); ValVertWoods.MATS["rock"] = rock; }
        ValVertWoods.StairApproach();
    }

    /// <summary>Auto weather (the simulated 2010 climate): first day of the season's months whose weather at that hour is
    /// clear (winter: a thick snow cover, preferably under a clear sky, never while it is snowing).</summary>
    static void PickDate(ref Shot s)
    {
        int[] months = s.season == "printemps" ? new[] { 4, 5 } : s.season == "ete" ? new[] { 7, 8 } : s.season == "automne" ? new[] { 10, 11 } : new[] { 1, 2, 12 };
        for (int pass = 0; pass < (s.wantSnow ? 5 : 1); pass++)
            foreach (int mo in months)
                for (int d = s.month == mo ? s.day : 1; d <= System.DateTime.DaysInMonth(2010, mo); d++)
                {
                    clk.Set(mo, d, s.hour); w.Settle(clk.Now);
                    // aerial views need a clear sky first (winter inversions fog the basin), ground views a thick cover first
                    bool clear = w.Current == ValVertWeather.Kind.Clear, dry = w.Current != ValVertWeather.Kind.Snow;
                    bool ok = !s.wantSnow ? clear
                            : pass == 0 ? w.SnowCover > 0.8f && clear
                            : pass == 1 ? (s.aerial ? w.SnowCover > 0.2f && dry && w.Fog < 0.02f && Mathf.Max(w.Rain, w.Snowfall) < 0.02f : w.SnowCover > 0.8f && dry && w.Current != ValVertWeather.Kind.Fog)
                            : pass == 2 ? w.SnowCover > 0.8f && dry && w.Current != ValVertWeather.Kind.Fog
                            : pass == 3 ? w.SnowCover > 0.8f && dry
                            : w.SnowCover > 0.6f && dry;
                    if (ok) { s.month = mo; s.day = d; return; }
                }
    }

    static void Place(Shot s)
    {
        cam.orthographic = false; cam.fieldOfView = s.fov; cam.farClipPlane = 3000f; cam.nearClipPlane = s.aerial ? 1f : 0.15f;
        if (s.aerial) { cam.transform.position = s.pos; }
        else
        {
            float gy = Ground(s.pos);
            cam.transform.position = new Vector3(s.pos.x, gy + s.eye, s.pos.z);
        }
        cam.transform.rotation = Quaternion.LookRotation(s.dir.normalized);
        // lens buried in a collider just ahead (bush, wall): step back, as ValVertSiteCompare does
        if (!s.aerial && Physics.Raycast(cam.transform.position, cam.transform.forward, out var hit, 1.5f))
            cam.transform.position -= cam.transform.forward * (1.6f - hit.distance);
        if (annecy) cam.farClipPlane = Mathf.Max(3000f, annecy.FarClip);
    }

    static float Ground(Vector3 p)
    {
        foreach (var t in Terrain.activeTerrains)
        {
            var tp = t.transform.position; var sz = t.terrainData.size;
            if (p.x >= tp.x && p.x <= tp.x + sz.x && p.z >= tp.z && p.z <= tp.z + sz.z) return t.SampleHeight(p) + tp.y;
        }
        // outside the core: Annecy terrain (raycast down on the generated meshes' bounds is not available: sample by ray)
        Physics.SyncTransforms();
        if (annecy)
        {
            var best = float.NegativeInfinity;
            foreach (var mf in annecy.GetComponentsInChildren<MeshFilter>())
            {
                if (mf.name != "Terrain" || !mf.sharedMesh) continue;
                var b = mf.GetComponent<Renderer>().bounds;
                if (p.x < b.min.x || p.x > b.max.x || p.z < b.min.z || p.z > b.max.z) continue;
                var col = mf.gameObject.AddComponent<MeshCollider>(); col.sharedMesh = mf.sharedMesh;
                if (col.Raycast(new Ray(new Vector3(p.x, 5000f, p.z), Vector3.down), out var hit, 10000f)) best = Mathf.Max(best, hit.point.y);
                Object.DestroyImmediate(col);
            }
            if (!float.IsNegativeInfinity(best)) return best;
        }
        return 0f;
    }

    static void Render(Shot s, string dir, string file, List<string> log, bool record)
    {
        clk.Set(s.month, s.day, s.hour); w.Tick(); sea.Tick(); clk.Apply(); sl.Tick(); w.Prewarm(4f);
        float doy = clk.YearFraction * 365f;
        ValVertSeasons.Phenology(doy, out var leaf, out var aut, out _, out _);
        if (annecy) { annecy.SetSeasonState(leaf, aut, w.SnowCover); annecy.DrawTreesNow(cam.transform); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rt = new RenderTexture(1600, 900, 24); cam.targetTexture = rt; cam.Render();
        RenderTexture.active = rt; var tx = new Texture2D(1600, 900, TextureFormat.RGB24, false); tx.ReadPixels(new Rect(0, 0, 1600, 900), 0, 0); tx.Apply();
        string ms = sw.Elapsed.TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllBytes(Path.Combine(dir, file), tx.EncodeToPNG());
        RenderTexture.active = null; cam.targetTexture = null; Object.DestroyImmediate(rt); Object.DestroyImmediate(tx);
        if (!record) return;
        int hh = (int)s.hour, mm = Mathf.RoundToInt((s.hour - hh) * 60);
        string lod = annecy ? $"{annecy.CountAtLod(0)}/{annecy.CountAtLod(1)}/{annecy.CountAtLod(2)}" : "-";
        log.Add($"  {{\"file\":\"{file}\",\"label\":\"{s.label}\",\"date\":\"2010-{s.month:00}-{s.day:00}\",\"time\":\"{hh:00}:{mm:00}\",\"weather\":\"{w.Current}\",\"sunAltDeg\":{clk.SunAltitudeDeg:F1},\"snowCover\":{w.SnowCover:F2},\"fog\":{w.Fog:F2},\"precip\":{Mathf.Max(w.Rain, w.Snowfall):F2},\"leafCover\":{leaf:F2},\"camera\":[{cam.transform.position.x:F1},{cam.transform.position.y:F1},{cam.transform.position.z:F1}],\"annecyTilesL0L1L2\":\"{lod}\",\"annecyTriangles\":{(annecy ? annecy.LoadedTriangles : 0)},\"renderMs\":{ms}}}");
        UnityEngine.Debug.Log($"[VV][Shots] {file} {s.label} lod={lod} ms={ms}");
    }
}
