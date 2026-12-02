using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

/// <summary>
/// Commune-wide Annecy layer: real IGN/OSM data baked by Tools/annecy into 500 m tiles (StreamingAssets/Annecy),
/// streamed around the viewer with three LODs (LOD2 = geometric impostors: one oriented box per building).
///
/// * Files are read and parsed on worker threads (max <see cref="ValVertAnnecySettings.maxConcurrentReads"/>);
///   meshes are built on the main thread within <see cref="ValVertAnnecySettings.buildBudgetMs"/> per frame.
/// * Trees are GPU-instanced (Graphics.RenderMeshInstanced) only on LOD0 tiles within the tree distance; beyond, the
///   forest is in the landcover texture. Street-name plates exist only near the viewer. Terrain colliders are baked
///   off the main thread (Physics.BakeMesh) for LOD0 tiles within the collider radius.
/// * The validated 2010 core is never covered: the bake excludes its rectangle. Scene objects it replaces
///   (<see cref="ValVertAnnecySettings.supersededObjects"/>, the 2010 ortho ring) are hidden while it runs, then restored.
/// * A mountain horizon (RGE ALTI, 100 m cells, 15 km around the commune: Semnoz, Veyrier, Tournette, the lake) is loaded
///   once and kept; it sinks under the tiles and the core, so it never shows through them. Far plane: <see cref="FarClip"/>.
/// * Seasons and snow come from ValVertEventBus (ValVertSeasonChanged / ValVertWeatherChanged).
/// Created by ValVertRuntimeBootstrap when ValVertWorldConfig.annecy is set and enabled, and the data exists.
/// </summary>
public class ValVertAnnecyWorld : MonoBehaviour
{
    public ValVertAnnecySettings settings;
    public Transform viewer;
    [Tooltip("Quality controller multiplier on the LOD radii and tree distance (1 = tier 0).")]
    [Range(0.2f, 1.5f)] public float radiusScale = 1f;

    [Serializable] class TileInfo { public int i, j; public float yMin, yMax; public int buildings; }
    [Serializable] class HorizonInfo { public string file, tex; public float[] rect; }
    [Serializable] class Manifest { public int version; public float tileSize; public float[] coreRect; public int texSize; public HorizonInfo horizon; public TileInfo[] tiles; }

    sealed class Tile
    {
        public TileInfo info; public Rect rect; public string file, texFile, name; public int lod = ValVertAnnecyLod.Unloaded, want = ValVertAnnecyLod.Unloaded;
        public bool loading; public GameObject root; public Texture2D tex; public Material terrainMat;
        public Matrix4x4[][] treeBatches = Array.Empty<Matrix4x4[]>(); public byte[] treeBatchType = Array.Empty<byte>();
        public ValVertAnnecyTile.Label[] labels = Array.Empty<ValVertAnnecyTile.Label>(); public GameObject labelRoot;
        public Mesh terrainMesh; public MeshCollider collider; public Task bakeTask; public int triangles;
    }

    sealed class Parsed { public Tile tile; public int lod; public ValVertAnnecyTile.Data data; public byte[] tex; public int texW, texH; public Exception error; }

    readonly List<Tile> _tiles = new List<Tile>();
    readonly List<Renderer> _superseded = new List<Renderer>();
    Tile _horizon;                                                    // RGE ALTI ring around the commune: loaded once, never unloaded
    const float HorizonFar = 30000f;
    readonly ConcurrentQueue<Parsed> _ready = new ConcurrentQueue<Parsed>();
    int _reading;
    float _t;
    string _dir;
    Manifest _man;
    Mesh _crownMesh, _coniferMesh, _trunkMesh;
    Material _crownMat, _coniferMat, _trunkMat, _snowTerrainBase;
    readonly List<Material> _owned = new List<Material>();
    float _savedFar = -1f; Camera _farCam;
    IDisposable _seasonSub, _weatherSub;
    float _leaf = 1f, _autumn = 0f, _snow = 0f;

    public int TileCount => _tiles.Count;
    public int PendingTiles { get { int n = 0; foreach (var t in _tiles) if (t.want != t.lod) n++; return n; } }
    public int LoadedTiles { get { int n = 0; foreach (var t in _tiles) if (t.lod != ValVertAnnecyLod.Unloaded) n++; return n; } }
    public int LoadedTriangles { get { int n = 0; foreach (var t in _tiles) n += t.triangles; return n; } }
    public int CountAtLod(int lod) { int n = 0; foreach (var t in _tiles) if (t.lod == lod) n++; return n; }
    public bool Ready => _man != null;
    public float LastBuildMs { get; private set; }
    public float FirstLoadSeconds { get; private set; } = -1f;
    float _enabledAt;

    public static string DataDirectory(ValVertAnnecySettings s) => Path.Combine(Application.streamingAssetsPath, s ? s.dataFolder : "Annecy");
    public static bool DataAvailable(ValVertAnnecySettings s) => s && File.Exists(Path.Combine(DataDirectory(s), "manifest.json"));

    void OnEnable()
    {
        if (!settings) { enabled = false; return; }                    // configured later by the bootstrap
        if (!Init()) { enabled = false; return; }
        ValVertServices.Register(this);
        _seasonSub = ValVertEventBus.Subscribe<ValVertSeasonChanged>(OnSeason, true);
        _weatherSub = ValVertEventBus.Subscribe<ValVertWeatherChanged>(OnWeather, true);
    }

    bool Init()
    {
        if (!DataAvailable(settings)) { Debug.LogWarning("[VV][Annecy] no baked data (run Tools/annecy/fetch_annecy.py + bake_annecy.py)"); return false; }
        _enabledAt = Time.realtimeSinceStartup; FirstLoadSeconds = -1f;
        _dir = DataDirectory(settings);
        _man = JsonUtility.FromJson<Manifest>(File.ReadAllText(Path.Combine(_dir, "manifest.json")));
        if (_man == null || _man.version != ValVertAnnecyTile.Version) { Debug.LogError("[VV][Annecy] manifest version mismatch"); _man = null; return false; }
        _tiles.Clear();
        foreach (var ti in _man.tiles)
            _tiles.Add(new Tile { info = ti, rect = new Rect(ti.i * _man.tileSize, ti.j * _man.tileSize, _man.tileSize, _man.tileSize),
                                  file = $"t_{ti.i}_{ti.j}_L{{0}}.bin", texFile = $"t_{ti.i}_{ti.j}_tex.bin", name = $"{ti.i}_{ti.j}" });
        _horizon = null;
        var hz = _man.horizon;
        if (hz != null && !string.IsNullOrEmpty(hz.file) && File.Exists(Path.Combine(_dir, hz.file)))
        {
            _horizon = new Tile { info = new TileInfo(), rect = Rect.zero, file = hz.file, texFile = hz.tex, name = "Horizon", want = 2 };
            if (Application.isPlaying) StartRead(_horizon, 2);
        }
        BuildTreeMeshes();
        HideSuperseded();
        _t = settings.updateInterval;
        Debug.Log($"[VV][Annecy] {_tiles.Count} tiles from {_dir}");
        return true;
    }

    // ------------------------------------------------------------------ synchronous API (Editor capture tools, tests)
    /// <summary>Initialise without Play Mode (no bus subscription, no service registration).</summary>
    public bool InitializeForTools(ValVertAnnecySettings s) { settings = s; return Init(); }

    /// <summary>Load every tile the viewer needs, synchronously (parse + build on the calling thread). Returns tiles built.</summary>
    public int LoadAroundSync(Vector3 viewerPos)
    {
        var p = new Vector2(viewerPos.x, viewerPos.z); int n = 0;
        foreach (var t in _tiles)
            t.want = ValVertAnnecyLod.Desired(ValVertAnnecyLod.DistanceToRect(p, t.rect), t.lod, R0, R1, R2, settings.hysteresis);
        foreach (var t in _tiles)
        {
            if (t.want == t.lod) continue;
            if (t.want == ValVertAnnecyLod.Unloaded) { Unload(t); continue; }
            var pr = new Parsed { tile = t, lod = t.want };
            LoadSync(pr); n++;
        }
        if (_horizon != null && _horizon.lod != _horizon.want && !_horizon.loading) LoadSync(new Parsed { tile = _horizon, lod = _horizon.want });
        foreach (var t in _tiles)
        {
            float d = ValVertAnnecyLod.DistanceToRect(p, t.rect);
            bool wantLabels = t.lod == 0 && d < settings.labelDistance && t.labels.Length > 0;
            if (wantLabels && !t.labelRoot) t.labelRoot = BuildLabels(t);
        }
        return n;
    }

    void LoadSync(Parsed pr)
    {
        var t = pr.tile;
        pr.data = ValVertAnnecyTile.Parse(File.ReadAllBytes(Path.Combine(_dir, string.Format(t.file, pr.lod))));
        string tf = string.IsNullOrEmpty(t.texFile) ? null : Path.Combine(_dir, t.texFile);
        if (!t.tex && tf != null && File.Exists(tf)) pr.tex = ValVertAnnecyTile.ParseTexture(File.ReadAllBytes(tf), out pr.texW, out pr.texH);
        Apply(pr);
    }

    /// <summary>Queue this frame's instanced trees (call right before Camera.Render in tools).</summary>
    public void DrawTreesNow(Transform v) => DrawTrees(v);

    public void SetSeasonState(float leafCover, float autumn, float snow) { _leaf = leafCover; _autumn = autumn; _snow = snow; ApplySeason(); }

    public void ReleaseForTools() => OnDisable();

    void OnDisable()
    {
        _seasonSub?.Dispose(); _weatherSub?.Dispose(); _seasonSub = _weatherSub = null;
        foreach (var t in _tiles) Unload(t);
        _tiles.Clear();
        if (_horizon != null) { Unload(_horizon); _horizon = null; }
        foreach (var r in _superseded) if (r) r.enabled = true;
        _superseded.Clear();
        while (_ready.TryDequeue(out _)) { }
        foreach (var m in _owned) if (m) Kill(m);
        _owned.Clear();
        if (_crownMesh) Kill(_crownMesh); if (_coniferMesh) Kill(_coniferMesh); if (_trunkMesh) Kill(_trunkMesh);
        if (_farCam && _savedFar > 0) _farCam.farClipPlane = _savedFar;
        _farCam = null; _savedFar = -1f;
        ValVertServices.Unregister(this);
    }

    void HideSuperseded()
    {
        if (settings.supersededObjects == null) return;
        foreach (var name in settings.supersededObjects)
        {
            if (string.IsNullOrEmpty(name)) continue;
            var go = GameObject.Find(name);
            if (!go) continue;
            foreach (var r in go.GetComponentsInChildren<Renderer>())
                if (r.enabled) { r.enabled = false; _superseded.Add(r); }
        }
    }

    Transform Viewer()
    {
        if (viewer) return viewer;
        var c = Camera.main; return c ? c.transform : null;
    }

    void Update()
    {
        if (_man == null) return;
        var v = Viewer();
        EnsureFarClip();
        _t += Time.unscaledDeltaTime;
        if (v && _t >= settings.updateInterval) { _t = 0f; Plan(new Vector2(v.position.x, v.position.z)); }
        Build();
        DrawTrees(v);
    }

    void EnsureFarClip()
    {
        var c = Camera.main;
        if (!c || c == _farCam) return;
        if (_farCam && _savedFar > 0) _farCam.farClipPlane = _savedFar;
        _farCam = c; _savedFar = c.farClipPlane;
        c.farClipPlane = Mathf.Max(c.farClipPlane, FarClip);
    }

    /// <summary>Camera far plane needed to see the loaded layer (commune LOD2 ring, or the mountain horizon).</summary>
    public float FarClip => _horizon != null ? HorizonFar : settings.lod2Radius * radiusScale + 1000f;

    float R0 => settings.lod0Radius * radiusScale;
    float R1 => Mathf.Max(R0 + 100f, settings.lod1Radius * radiusScale);
    float R2 => Mathf.Max(R1 + 100f, settings.lod2Radius * Mathf.Max(0.5f, radiusScale));

    /// <summary>Decide each tile's LOD and start reads, nearest first.</summary>
    public void Plan(Vector2 p)
    {
        foreach (var t in _tiles)
            t.want = ValVertAnnecyLod.Desired(ValVertAnnecyLod.DistanceToRect(p, t.rect), t.lod, R0, R1, R2, settings.hysteresis);
        _tiles.Sort((a, b) => ValVertAnnecyLod.DistanceToRect(p, a.rect).CompareTo(ValVertAnnecyLod.DistanceToRect(p, b.rect)));
        foreach (var t in _tiles)
        {
            if (t.want == t.lod || t.loading) continue;
            if (t.want == ValVertAnnecyLod.Unloaded) { Unload(t); continue; }
            if (_reading >= settings.maxConcurrentReads) break;
            StartRead(t, t.want);
        }
        foreach (var t in _tiles) UpdateNearOnly(t, p);
    }

    void StartRead(Tile t, int lod)
    {
        t.loading = true; _reading++;
        string f = Path.Combine(_dir, string.Format(t.file, lod));
        string tf = t.tex || string.IsNullOrEmpty(t.texFile) ? null : Path.Combine(_dir, t.texFile);
        Task.Run(() =>
        {
            var p = new Parsed { tile = t, lod = lod };
            try
            {
                p.data = ValVertAnnecyTile.Parse(File.ReadAllBytes(f));
                if (tf != null && File.Exists(tf)) p.tex = ValVertAnnecyTile.ParseTexture(File.ReadAllBytes(tf), out p.texW, out p.texH);
            }
            catch (Exception e) { p.error = e; }
            _ready.Enqueue(p);
        });
    }

    void Build()
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalMilliseconds < settings.buildBudgetMs && _ready.TryDequeue(out var p))
        {
            _reading--; p.tile.loading = false;
            if (!this || !enabled) return;
            if (p.error != null) { Debug.LogError($"[VV][Annecy] tile {p.tile.name}: {p.error.Message}"); p.tile.lod = p.lod; continue; }
            if (p.tile.want != p.lod) continue;                       // stale: the viewer moved on
            Apply(p);
        }
        LastBuildMs = (float)sw.Elapsed.TotalMilliseconds;
        if (FirstLoadSeconds < 0 && _tiles.Count > 0 && PendingTiles == 0 && _reading == 0) FirstLoadSeconds = Time.realtimeSinceStartup - _enabledAt;
    }

    void Apply(Parsed p)
    {
        var t = p.tile;
        if (p.tex != null && !t.tex)
        {
            t.tex = new Texture2D(p.texW, p.texH, TextureFormat.RGB24, true) { wrapMode = TextureWrapMode.Clamp, name = "annecy_tex_" + t.name, anisoLevel = 2 };
            t.tex.SetPixelData(p.tex, 0); t.tex.Apply(true, true);
        }
        var old = t.root; var oldCol = t.collider;
        var root = new GameObject($"Annecy_{t.name}_L{p.lod}");
        root.transform.SetParent(transform, false);
        root.transform.localPosition = new Vector3(t.rect.xMin, 0, t.rect.yMin);
        int tris = 0; Mesh terrain = null;
        foreach (var s in p.data.meshes)
        {
            var go = new GameObject(s.kind.ToString());
            go.transform.SetParent(root.transform, false);
            var mesh = new Mesh { name = $"annecy_{s.kind}_{t.name}_L{p.lod}" };
            if (s.positions.Length > 65000) mesh.indexFormat = IndexFormat.UInt32;
            mesh.SetVertices(s.positions); mesh.SetUVs(0, s.uv);
            mesh.subMeshCount = s.indices.Length;
            var mats = new Material[s.indices.Length];
            for (int k = 0; k < s.indices.Length; k++)
            {
                mesh.SetTriangles(s.indices[k], k, false);
                mats[k] = s.kind == ValVertAnnecyTile.Kind.Terrain ? TerrainMaterial(t) : settings.MaterialFor(s.kind, s.materials[k]);
            }
            mesh.RecalculateNormals(); mesh.RecalculateBounds();
            mesh.UploadMeshData(false);                                  // keep readable: colliders + tests
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>(); mr.sharedMaterials = mats;
            mr.shadowCastingMode = s.kind == ValVertAnnecyTile.Kind.Buildings && p.lod == 0 ? ShadowCastingMode.On : ShadowCastingMode.Off;
            mr.receiveShadows = p.lod == 0;
            mr.lightProbeUsage = LightProbeUsage.Off; mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            tris += s.TriangleCount;
            if (s.kind == ValVertAnnecyTile.Kind.Terrain) terrain = mesh;
        }
        if (old) DestroyTileObjects(old);
        if (oldCol) { Kill(oldCol.gameObject); t.collider = null; }
        t.root = root; t.terrainMesh = terrain; t.lod = p.lod; t.triangles = tris;
        if (p.lod == 0) SetTrees(t, p.data.trees); else { t.treeBatches = Array.Empty<Matrix4x4[]>(); t.treeBatchType = Array.Empty<byte>(); }
        t.labels = p.lod == 0 ? p.data.labels : Array.Empty<ValVertAnnecyTile.Label>();
        if (t.labelRoot) { Kill(t.labelRoot); t.labelRoot = null; }
    }

    static void Kill(UnityEngine.Object o) { if (!o) return; if (Application.isPlaying) Destroy(o); else DestroyImmediate(o); }

    static void DestroyTileObjects(GameObject root)
    {
        foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true)) if (mf.sharedMesh) Kill(mf.sharedMesh);
        Kill(root);
    }

    Material TerrainMaterial(Tile t)
    {
        if (t.terrainMat) return t.terrainMat;
        t.terrainMat = new Material(settings.terrain) { name = "annecy_terrain_" + t.name };
        if (t.tex) { t.terrainMat.SetTexture("_BaseMap", t.tex); t.terrainMat.mainTexture = t.tex; }
        ApplySeasonTo(t.terrainMat, true);
        return t.terrainMat;
    }

    void Unload(Tile t)
    {
        if (t.root) DestroyTileObjects(t.root);
        if (t.collider) Kill(t.collider.gameObject);
        if (t.labelRoot) Kill(t.labelRoot);
        if (t.terrainMat) Kill(t.terrainMat);
        if (t.tex) Kill(t.tex);
        t.root = null; t.collider = null; t.labelRoot = null; t.terrainMat = null; t.tex = null; t.terrainMesh = null;
        t.treeBatches = Array.Empty<Matrix4x4[]>(); t.labels = Array.Empty<ValVertAnnecyTile.Label>();
        t.lod = ValVertAnnecyLod.Unloaded; t.triangles = 0;
    }

    // ------------------------------------------------------------------ near-viewer extras (labels, colliders)
    void UpdateNearOnly(Tile t, Vector2 p)
    {
        float d = ValVertAnnecyLod.DistanceToRect(p, t.rect);
        bool wantLabels = t.lod == 0 && d < settings.labelDistance && t.labels.Length > 0;
        if (wantLabels && !t.labelRoot) t.labelRoot = BuildLabels(t);
        else if (!wantLabels && t.labelRoot) { Kill(t.labelRoot); t.labelRoot = null; }

        bool wantCol = t.lod == 0 && d < settings.colliderRadius && t.terrainMesh;
        if (wantCol && !t.collider && t.bakeTask == null)
        {
            int id = t.terrainMesh.GetInstanceID(); var mesh = t.terrainMesh;
            t.bakeTask = Task.Run(() => Physics.BakeMesh(id, false));
            StartCoroutineSafe(t, mesh);
        }
        else if (!wantCol && t.collider) { Kill(t.collider.gameObject); t.collider = null; }
    }

    void StartCoroutineSafe(Tile t, Mesh mesh) => StartCoroutine(AttachCollider(t, mesh));

    System.Collections.IEnumerator AttachCollider(Tile t, Mesh mesh)
    {
        while (t.bakeTask != null && !t.bakeTask.IsCompleted) yield return null;
        t.bakeTask = null;
        if (!this || t.terrainMesh != mesh || !t.root || t.collider) yield break;
        var go = new GameObject($"AnnecyCollider_{t.info.i}_{t.info.j}");
        go.transform.SetParent(transform, false); go.transform.localPosition = t.root.transform.localPosition;
        t.collider = go.AddComponent<MeshCollider>(); t.collider.sharedMesh = mesh;
    }

    GameObject BuildLabels(Tile t)
    {
        var root = new GameObject($"AnnecyLabels_{t.info.i}_{t.info.j}");
        root.transform.SetParent(transform, false); root.transform.localPosition = new Vector3(t.rect.xMin, 0, t.rect.yMin);
        foreach (var l in t.labels)
        {
            var post = new GameObject(l.text);
            post.transform.SetParent(root.transform, false);
            post.transform.localPosition = l.position;
            post.transform.localRotation = Quaternion.Euler(0, l.heading + 90f, 0);
            var pole = GameObject.CreatePrimitive(PrimitiveType.Cylinder); Kill(pole.GetComponent<Collider>());
            pole.transform.SetParent(post.transform, false); pole.transform.localPosition = new Vector3(0, 1.3f, 0); pole.transform.localScale = new Vector3(0.06f, 1.3f, 0.06f);
            pole.GetComponent<MeshRenderer>().sharedMaterial = settings.treeTrunk;
            var plate = GameObject.CreatePrimitive(PrimitiveType.Cube); Kill(plate.GetComponent<Collider>());
            plate.transform.SetParent(post.transform, false); plate.transform.localPosition = new Vector3(0, 2.75f, 0);
            float w = Mathf.Clamp(0.12f * l.text.Length + 0.3f, 0.8f, 3.2f);
            plate.transform.localScale = new Vector3(w, 0.32f, 0.03f);
            plate.GetComponent<MeshRenderer>().sharedMaterial = settings.signPlate;
            for (int side = 0; side < 2; side++)
            {
                var txt = new GameObject("text" + side);
                txt.transform.SetParent(post.transform, false);
                txt.transform.localPosition = new Vector3(0, 2.75f, side == 0 ? -0.02f : 0.02f);
                txt.transform.localRotation = Quaternion.Euler(0, side == 0 ? 0 : 180, 0);
                var tm = txt.AddComponent<TextMesh>();
                tm.text = l.text; tm.anchor = TextAnchor.MiddleCenter; tm.alignment = TextAlignment.Center;
                tm.characterSize = 0.05f; tm.fontSize = 48; tm.color = Color.white;
                var font = settings.labelFont ? settings.labelFont : Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                if (font) { tm.font = font; txt.GetComponent<MeshRenderer>().sharedMaterial = font.material; }
                float sc = Mathf.Min(1f, (w - 0.15f) / Mathf.Max(0.1f, 0.026f * l.text.Length * 1.0f));
                txt.transform.localScale = new Vector3(sc, sc, sc);
            }
        }
        return root;
    }

    // ------------------------------------------------------------------ trees (instanced)
    void SetTrees(Tile t, ValVertAnnecyTile.Tree[] trees)
    {
        var lists = new List<Matrix4x4>[2] { new List<Matrix4x4>(), new List<Matrix4x4>() };
        var origin = new Vector3(t.rect.xMin, 0, t.rect.yMin);
        foreach (var tr in trees)
        {
            float rot = (tr.position.x * 12.9898f + tr.position.z * 78.233f) % 360f;
            lists[tr.type == 1 ? 1 : 0].Add(Matrix4x4.TRS(origin + tr.position, Quaternion.Euler(0, rot, 0), Vector3.one * tr.scale));
        }
        var batches = new List<Matrix4x4[]>(); var types = new List<byte>();
        for (int k = 0; k < 2; k++)
            for (int s = 0; s < lists[k].Count; s += 1023)
            { batches.Add(lists[k].GetRange(s, Mathf.Min(1023, lists[k].Count - s)).ToArray()); types.Add((byte)k); }
        t.treeBatches = batches.ToArray(); t.treeBatchType = types.ToArray();
    }

    void DrawTrees(Transform v)
    {
        if (!v || !_crownMat) return;
        var p = new Vector2(v.position.x, v.position.z);
        float td = settings.treeDistance * radiusScale;
        var rpCrown = new RenderParams(_crownMat) { shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true };
        var rpCon = new RenderParams(_coniferMat) { shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true };
        var rpTrunk = new RenderParams(_trunkMat) { shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true };
        foreach (var t in _tiles)
        {
            if (t.lod != 0 || t.treeBatches.Length == 0 || ValVertAnnecyLod.DistanceToRect(p, t.rect) > td) continue;
            for (int b = 0; b < t.treeBatches.Length; b++)
            {
                var m = t.treeBatches[b];
                if (t.treeBatchType[b] == 1) Graphics.RenderMeshInstanced(rpCon, _coniferMesh, 0, m);
                else if (_leaf > 0.05f || _autumn > 0.05f) Graphics.RenderMeshInstanced(rpCrown, _crownMesh, 0, m);
                Graphics.RenderMeshInstanced(rpTrunk, _trunkMesh, 0, m);
            }
        }
    }

    void BuildTreeMeshes()
    {
        _crownMesh = Blob(new Vector3(0, 6.5f, 0), new Vector3(3.2f, 3.6f, 3.2f), "annecy_tree_crown");
        _coniferMesh = Cone(0.9f, 14f, 2.8f, "annecy_tree_conifer");
        _trunkMesh = Cone(0f, 4.2f, 0.28f, "annecy_tree_trunk", true);
        _crownMat = Own(settings.treeCrown); _coniferMat = Own(settings.treeConifer); _trunkMat = Own(settings.treeTrunk);
        foreach (var m in new[] { _crownMat, _coniferMat, _trunkMat }) if (m) m.enableInstancing = true;
        ApplySeason();
    }

    Material Own(Material m) { if (!m) return null; var c = new Material(m); _owned.Add(c); return c; }

    static Mesh Blob(Vector3 c, Vector3 r, string name)
    {
        // low-poly ellipsoid (8 x 5)
        var v = new List<Vector3>(); var tri = new List<int>(); int seg = 8, ring = 5;
        for (int y = 0; y <= ring; y++) for (int s = 0; s <= seg; s++)
        {
            float a = Mathf.PI * y / ring, b = 2 * Mathf.PI * s / seg;
            v.Add(c + Vector3.Scale(r, new Vector3(Mathf.Sin(a) * Mathf.Cos(b), Mathf.Cos(a), Mathf.Sin(a) * Mathf.Sin(b))));
        }
        for (int y = 0; y < ring; y++) for (int s = 0; s < seg; s++)
        { int a = y * (seg + 1) + s, b = a + seg + 1; tri.AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 }); }
        var m = new Mesh { name = name }; m.SetVertices(v); m.SetTriangles(tri, 0); m.RecalculateNormals(); m.RecalculateBounds(); return m;
    }

    static Mesh Cone(float y0, float h, float r, string name, bool cylinder = false)
    {
        var v = new List<Vector3>(); var tri = new List<int>(); int seg = 7;
        for (int s = 0; s <= seg; s++)
        {
            float b = 2 * Mathf.PI * s / seg; var d = new Vector3(Mathf.Cos(b), 0, Mathf.Sin(b));
            v.Add(d * r + Vector3.up * y0); v.Add(cylinder ? d * r * 0.7f + Vector3.up * (y0 + h) : Vector3.up * (y0 + h));
        }
        for (int s = 0; s < seg; s++) { int a = s * 2; tri.AddRange(new[] { a, a + 1, a + 2, a + 2, a + 1, a + 3 }); }
        var m = new Mesh { name = name }; m.SetVertices(v); m.SetTriangles(tri, 0); m.RecalculateNormals(); m.RecalculateBounds(); return m;
    }

    // ------------------------------------------------------------------ seasons
    void OnSeason(ValVertSeasonChanged e)
    {
        if (e.LeafCover >= 0) _leaf = e.LeafCover;
        else { float yf = e.YearFraction; _leaf = Mathf.Clamp01(Mathf.Min((yf - 0.24f) / 0.08f, (0.86f - yf) / 0.06f)); }
        _autumn = e.Autumn >= 0 ? e.Autumn : 0f;
        ApplySeason();
    }

    void OnWeather(ValVertWeatherChanged e) { _snow = Mathf.Clamp01(e.Snow); ApplySeason(); }

    void ApplySeason()
    {
        if (!settings) return;
        if (_crownMat && settings.treeCrown)
        {
            var summer = settings.treeCrown.color; var autumn = new Color(0.72f, 0.42f, 0.16f);
            var c = Color.Lerp(summer, autumn, _autumn);
            c = Color.Lerp(c, new Color(0.9f, 0.92f, 0.95f), _snow * 0.6f);
            _crownMat.color = c;
        }
        if (_coniferMat && settings.treeConifer) _coniferMat.color = Color.Lerp(settings.treeConifer.color, new Color(0.85f, 0.88f, 0.9f), _snow * 0.45f);
        foreach (var t in _tiles) if (t.terrainMat) ApplySeasonTo(t.terrainMat, true);
        if (_horizon != null && _horizon.terrainMat) ApplySeasonTo(_horizon.terrainMat, true);
    }

    void ApplySeasonTo(Material m, bool terrain)
    {
        if (!terrain || !settings.terrain) return;
        var baseC = settings.terrain.color;
        var winter = new Color(0.86f, 0.84f, 0.78f);                 // dormant grass, bare fields
        var c = Color.Lerp(winter, baseC, Mathf.Clamp01(_leaf * 0.8f + 0.2f));
        c = Color.Lerp(c, new Color(1.25f, 1.27f, 1.32f), _snow * 0.85f);
        m.color = c;
    }
}
