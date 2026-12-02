using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Creates (idempotently, GUIDs kept on re-run) the project-owned assets of the Annecy layer: URP Lit materials,
/// two procedural textures (facade bay, roof tiles; generated here, no third-party source) and
/// Assets/Settings/World/AnnecyLayer.asset, then links it from ValVertWorldConfig.annecy.
/// Batch: unity -batchmode -nographics -quit -executeMethod ValVertAnnecyAssets.Create
/// </summary>
public static class ValVertAnnecyAssets
{
    const string Dir = "Assets/World/Annecy/";
    const string SettingsPath = "Assets/Settings/World/AnnecyLayer.asset";
    const string ConfigPath = "Assets/Settings/World/ValVertWorldConfig.asset";

    public static void Create()
    {
        Directory.CreateDirectory(Dir + "Materials"); Directory.CreateDirectory(Dir + "Textures");
        var facade = Tex("annecy_facade.png", FacadePixels(), true);
        var roof = Tex("annecy_roof_tiles.png", RoofPixels(), true);
        var s = AssetDatabase.LoadAssetAtPath<ValVertAnnecySettings>(SettingsPath);
        if (!s) { s = ScriptableObject.CreateInstance<ValVertAnnecySettings>(); AssetDatabase.CreateAsset(s, SettingsPath); }
        s.terrain = Mat("annecy_terrain", Color.white, 0.05f, null);
        s.walls = new[]
        {
            Mat("annecy_wall_white", new Color(0.93f, 0.92f, 0.88f), 0.1f, facade),
            Mat("annecy_wall_beige", new Color(0.88f, 0.80f, 0.66f), 0.1f, facade),
            Mat("annecy_wall_grey", new Color(0.72f, 0.72f, 0.72f), 0.1f, facade),
            Mat("annecy_wall_ochre", new Color(0.86f, 0.68f, 0.45f), 0.1f, facade),
        };
        s.roofs = new[]
        {
            Mat("annecy_roof_tiles", new Color(0.72f, 0.42f, 0.30f), 0.15f, roof),
            Mat("annecy_roof_slate", new Color(0.36f, 0.38f, 0.42f), 0.3f, roof),
            Mat("annecy_roof_flat", new Color(0.55f, 0.54f, 0.52f), 0.05f, null),
        };
        s.roads = new[] { Mat("annecy_road_asphalt", new Color(0.30f, 0.30f, 0.32f), 0.15f, null), Mat("annecy_road_path", new Color(0.70f, 0.64f, 0.52f), 0.05f, null) };
        s.water = Mat("annecy_water", new Color(0.18f, 0.32f, 0.40f), 0.92f, null);
        s.treeCrown = Mat("annecy_tree_crown", new Color(0.26f, 0.40f, 0.18f), 0.05f, null, true);
        s.treeConifer = Mat("annecy_tree_conifer", new Color(0.13f, 0.26f, 0.14f), 0.05f, null, true);
        s.treeTrunk = Mat("annecy_tree_trunk", new Color(0.30f, 0.24f, 0.18f), 0.05f, null, true);
        s.signPlate = Mat("annecy_sign_plate", new Color(0.10f, 0.22f, 0.55f), 0.4f, null);
        EditorUtility.SetDirty(s);
        var cfg = AssetDatabase.LoadAssetAtPath<ValVertWorldConfig>(ConfigPath);
        if (cfg && cfg.annecy != s) { cfg.annecy = s; EditorUtility.SetDirty(cfg); }
        AssetDatabase.SaveAssets();
        Debug.Log("[VV][Annecy] assets ready: " + SettingsPath);
    }

    static Material Mat(string name, Color c, float smooth, Texture2D tex, bool instancing = false)
    {
        string p = Dir + "Materials/" + name + ".mat";
        var m = AssetDatabase.LoadAssetAtPath<Material>(p);
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (!m) { m = new Material(sh); AssetDatabase.CreateAsset(m, p); }
        m.shader = sh;
        m.SetColor("_BaseColor", c); m.SetFloat("_Smoothness", smooth); m.SetFloat("_Metallic", 0f);
        m.SetTexture("_BaseMap", tex);
        m.enableInstancing = instancing;
        EditorUtility.SetDirty(m);
        return m;
    }

    static Texture2D Tex(string name, Color32[] px, bool repeat)
    {
        string p = Dir + "Textures/" + name;
        var t = new Texture2D(128, 128, TextureFormat.RGBA32, false); t.SetPixels32(px); t.Apply();
        File.WriteAllBytes(p, t.EncodeToPNG()); Object.DestroyImmediate(t);
        AssetDatabase.ImportAsset(p);
        var imp = (TextureImporter)AssetImporter.GetAtPath(p);
        imp.wrapMode = repeat ? TextureWrapMode.Repeat : TextureWrapMode.Clamp; imp.mipmapEnabled = true; imp.anisoLevel = 4;
        imp.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Texture2D>(p);
    }

    /// <summary>One 3 m x 3 m facade bay: rendered wall, a window with frame and sill (white = tinted by the material).</summary>
    static Color32[] FacadePixels()
    {
        var px = new Color32[128 * 128];
        for (int y = 0; y < 128; y++)
            for (int x = 0; x < 128; x++)
            {
                byte n = (byte)(236 + ((x * 31 + y * 17) % 13));
                Color32 c = new Color32(n, n, n, 255);
                bool frame = x >= 36 && x < 92 && y >= 38 && y < 104;
                bool glass = x >= 40 && x < 88 && y >= 42 && y < 100;
                if (frame) c = new Color32(205, 205, 205, 255);
                if (glass) { byte g = (byte)(60 + (y - 42) / 2); c = new Color32((byte)(g * 0.55f), (byte)(g * 0.62f), (byte)(g * 0.72f), 255); }
                if (glass && (x == 63 || x == 64)) c = new Color32(190, 190, 190, 255);
                if (y >= 33 && y < 38 && x >= 32 && x < 96) c = new Color32(180, 180, 180, 255);           // sill
                if (y < 3) c = new Color32(200, 200, 200, 255);                                           // floor band
                px[y * 128 + x] = c;
            }
        return px;
    }

    static Color32[] RoofPixels()
    {
        var px = new Color32[128 * 128];
        for (int y = 0; y < 128; y++)
            for (int x = 0; x < 128; x++)
            {
                int row = y / 8; int xo = (x + (row % 2) * 8) % 16;
                byte v = (byte)(215 + (y % 8) * 4 - (xo == 0 ? 60 : 0) - ((y % 8) == 0 ? 50 : 0));
                px[y * 128 + x] = new Color32(v, v, v, 255);
            }
        return px;
    }
}
