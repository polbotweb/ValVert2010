using UnityEngine;

/// <summary>Authored settings of the commune-wide Annecy layer (SOURCE data: Assets/Settings/World/AnnecyLayer.asset).
/// Materials are project-owned URP Lit materials (no Asset Store content). Distances are the quality tier 0 values;
/// ValVertQualityController scales them down at runtime.</summary>
[CreateAssetMenu(menuName = "ValVert/Annecy Layer Settings", fileName = "AnnecyLayer")]
public class ValVertAnnecySettings : ScriptableObject
{
    public bool enabled = true;
    [Tooltip("Folder under StreamingAssets written by Tools/annecy/bake_annecy.py.")]
    public string dataFolder = "Annecy";

    [Header("LOD radii (m, distance viewer -> tile rectangle)")]
    public float lod0Radius = 650f;
    public float lod1Radius = 1800f;
    public float lod2Radius = 16000f;
    public float hysteresis = 60f;
    public float treeDistance = 450f;
    public float labelDistance = 220f;
    public float colliderRadius = 260f;

    [Header("Budgets")]
    [Tooltip("Main-thread milliseconds per frame spent turning parsed tiles into meshes.")]
    public float buildBudgetMs = 4f;
    public int maxConcurrentReads = 4;
    public float updateInterval = 0.25f;

    [Header("Scene")]
    [Tooltip("Scene objects (by name) that the commune layer replaces while it is active: their renderers are switched off and restored when the layer stops. OuterRing = the 2010 ortho-draped ring around the core.")]
    public string[] supersededObjects = { "OuterRing" };

    [Header("Materials (indices match bake_annecy.py)")]
    public Material terrain;
    [Tooltip("0 white, 1 beige, 2 grey, 3 ochre render")] public Material[] walls = new Material[4];
    [Tooltip("4 tiles, 5 slate/metal, 6 flat/gravel")] public Material[] roofs = new Material[3];
    [Tooltip("0 asphalt, 1 path")] public Material[] roads = new Material[2];
    public Material water;
    public Material treeCrown;
    public Material treeConifer;
    public Material treeTrunk;
    public Material signPlate;
    public Font labelFont;

    public Material MaterialFor(ValVertAnnecyTile.Kind kind, int index)
    {
        switch (kind)
        {
            case ValVertAnnecyTile.Kind.Terrain: return terrain;
            case ValVertAnnecyTile.Kind.Buildings: return index < 4 ? Pick(walls, index) : Pick(roofs, index - 4);
            case ValVertAnnecyTile.Kind.Roads: return Pick(roads, index);
            case ValVertAnnecyTile.Kind.Water: return water;
        }
        return null;
    }

    static Material Pick(Material[] a, int i) => a != null && a.Length > 0 ? a[Mathf.Clamp(i, 0, a.Length - 1)] : null;
}
