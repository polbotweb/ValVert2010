using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

/// <summary>
/// Reproducible benchmark (Docs/annecy/benchmark.md). Opens Assets/Scenes/ValVert.unity (never saved), wires the
/// environment, then for a fixed camera path renders N frames (default 5 at 640x360, env overrides) and reports mean / p95 frame time
/// (ValVertFrameTelemetry), FPS, triangles, memory and the commune layer load time, in three configurations:
/// core only, core + commune (tier 0), core + commune (tier 3 distances).
/// Batch (needs a GPU device, i.e. without -nographics):
///   Unity -batchmode -quit -projectPath . -executeMethod ValVertBenchmark.Run      -> &lt;VV_WORK&gt;/annecy/benchmark.json
/// A frame here = Camera.Render + read-back of one pixel (forces the GPU to finish), so it measures CPU + GPU work.
/// </summary>
public static class ValVertBenchmark
{
    // llvmpipe (CPU rasteriser) needs seconds per frame: keep the default small; VV_BENCH_FRAMES / VV_BENCH_WIDTH override it.
    static int Frames => int.TryParse(System.Environment.GetEnvironmentVariable("VV_BENCH_FRAMES"), out var f) ? f : 5;
    static int W => int.TryParse(System.Environment.GetEnvironmentVariable("VV_BENCH_WIDTH"), out var w) ? w : 640;
    static int H => W * 9 / 16;

    static readonly (string name, Vector3 pos, Vector3 dir, bool aerial)[] Path =
    {
        ("entrance_n9", new Vector3(361.0f, 0, 112.5f), new Vector3(0.25f, 0.03f, 1f), false),
        ("woods_path", new Vector3(349.0f, 0, 134.6f), new Vector3(0.35f, 0.02f, 1f), false),
        ("rear_parking", new Vector3(379.0f, 0, 190.0f), new Vector3(0f, 0.02f, -1f), false),
        ("street_east", new Vector3(1093f, 0, 176f), new Vector3(-0.47f, 0.03f, 0.88f), false),
        ("over_valvert_120m", new Vector3(380f, 120f, 120f), new Vector3(0.20f, -0.16f, 1f), true),
        ("over_annecy_180m", new Vector3(300f, 180f, 200f), new Vector3(0.42f, -0.17f, 1f), true),
    };

    public static void Run()
    {
        int code = 0;
        try { Bench(); }
        catch (System.Exception e) { Debug.LogError("[VV][Bench] " + e); code = 2; }
        if (Application.isBatchMode) EditorApplication.Exit(code);
    }

    static void Bench()
    {
        var sw = Stopwatch.StartNew();
        EditorSceneManager.OpenScene("Assets/Scenes/ValVert.unity");
        float sceneOpen = (float)sw.Elapsed.TotalSeconds;
        var env = ValVertEnvWire.Wire();
        var clk = env.GetComponent<ValVertClock>(); var sea = env.GetComponent<ValVertSeasons>(); var sl = env.GetComponent<ValVertStreetLights>(); var w = env.GetComponent<ValVertWeather>();
        var cam = new GameObject("bench_cam").AddComponent<Camera>(); cam.tag = "MainCamera"; cam.nearClipPlane = 0.15f;
        foreach (var c in Object.FindObjectsByType<Camera>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) if (c != cam) c.enabled = false;
        sl.viewer = cam.transform; w.viewer = cam.transform;
        w.Force(ValVertWeather.Kind.Clear); clk.Set(7, 14, 14f); w.Tick(); sea.Tick(); clk.Apply(); sl.Tick();

        var cfg = AssetDatabase.LoadAssetAtPath<ValVertWorldConfig>("Assets/Settings/World/ValVertWorldConfig.asset");
        var json = new StringBuilder("{\n");
        json.Append($" \"gpu\":\"{SystemInfo.graphicsDeviceName}\",\"graphicsApi\":\"{SystemInfo.graphicsDeviceType}\",\"cpu\":\"{SystemInfo.processorType}\",\"cores\":{SystemInfo.processorCount},\"ramMB\":{SystemInfo.systemMemorySize},\n");
        json.Append($" \"resolution\":\"{W}x{H}\",\"framesPerView\":{Frames},\"sceneOpenSeconds\":{sceneOpen:F1},\n \"runs\":[\n");

        var rt = new RenderTexture(W, H, 24); var px = new Texture2D(1, 1, TextureFormat.RGB24, false);
        long memBase = Profiler.GetTotalAllocatedMemoryLong();
        string RunPath(string label, ValVertAnnecyWorld annecy, float loadSeconds)
        {
            var tel = new ValVertFrameTelemetry(Frames * Path.Length);
            var per = new StringBuilder();
            foreach (var v in Path)
            {
                Place(cam, v.pos, v.dir, v.aerial, annecy);
                if (annecy) annecy.LoadAroundSync(cam.transform.position);
                cam.farClipPlane = annecy ? annecy.FarClip : 3000f;
                var viewTel = new ValVertFrameTelemetry(Frames);
                cam.targetTexture = rt;
                for (int f = -1; f < Frames; f++)                        // 1 warm-up frame
                {
                    var t = Stopwatch.StartNew();
                    if (annecy) annecy.DrawTreesNow(cam.transform);
                    cam.Render();
                    RenderTexture.active = rt; px.ReadPixels(new Rect(0, 0, 1, 1), 0, 0); RenderTexture.active = null;
                    float ms = (float)t.Elapsed.TotalMilliseconds;
                    if (f >= 0) { tel.Push(ms); viewTel.Push(ms); }
                }
                cam.targetTexture = null;
                var vs = viewTel.Snapshot();
                per.Append($"{(per.Length > 0 ? "," : "")}{{\"view\":\"{v.name}\",\"meanMs\":{vs.meanMs:F1},\"p95Ms\":{vs.p95Ms:F1},\"fps\":{vs.Fps:F1},\"annecyTriangles\":{(annecy ? annecy.LoadedTriangles : 0)}}}");
                Debug.Log($"[VV][Bench] {label} {v.name} mean={vs.meanMs:F1}ms p95={vs.p95Ms:F1}ms fps={vs.Fps:F1}");
            }
            var s = tel.Snapshot();
            long mem = Profiler.GetTotalAllocatedMemoryLong();
            return $"  {{\"config\":\"{label}\",\"meanMs\":{s.meanMs:F1},\"p95Ms\":{s.p95Ms:F1},\"fps\":{s.Fps:F1},\"annecyLoadSeconds\":{loadSeconds:F2}," +
                   $"\"allocatedMB\":{mem / 1048576},\"reservedMB\":{Profiler.GetTotalReservedMemoryLong() / 1048576},\"deltaVsCoreMB\":{(mem - memBase) / 1048576},\"views\":[{per}]}}";
        }

        var runs = new List<string> { RunPath("core_only", null, 0f) };
        if (cfg && cfg.annecy && ValVertAnnecyWorld.DataAvailable(cfg.annecy))
        {
            var annecy = new GameObject("AnnecyLayer").AddComponent<ValVertAnnecyWorld>(); annecy.enabled = false;
            var lt = Stopwatch.StartNew();
            annecy.InitializeForTools(cfg.annecy);
            Place(cam, Path[0].pos, Path[0].dir, false, null);
            int built = annecy.LoadAroundSync(cam.transform.position);
            float load = (float)lt.Elapsed.TotalSeconds;
            Debug.Log($"[VV][Bench] commune layer: {built} tiles loaded synchronously in {load:F2} s");
            runs.Add(RunPath("core_plus_commune_tier0", annecy, load));
            annecy.radiusScale = ValVertQualityController.Tiers[3].distanceScale;
            var lt3 = Stopwatch.StartNew(); annecy.LoadAroundSync(cam.transform.position);
            runs.Add(RunPath("core_plus_commune_tier3", annecy, (float)lt3.Elapsed.TotalSeconds));
            annecy.ReleaseForTools(); Object.DestroyImmediate(annecy.gameObject);
        }
        json.Append(string.Join(",\n", runs)).Append("\n ]\n}\n");
        Object.DestroyImmediate(rt); Object.DestroyImmediate(px); Object.DestroyImmediate(cam.gameObject);
        string outp = ValVertPaths.Work + "annecy/benchmark.json";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outp));
        File.WriteAllText(outp, json.ToString());
        Debug.Log("[VV][Bench] DONE -> " + outp);
    }

    static void Place(Camera cam, Vector3 p, Vector3 dir, bool aerial, ValVertAnnecyWorld annecy)
    {
        cam.fieldOfView = 60f; cam.nearClipPlane = aerial ? 1f : 0.15f;
        if (!aerial)
        {
            float y = 0f;
            foreach (var t in Terrain.activeTerrains)
            {
                var tp = t.transform.position; var sz = t.terrainData.size;
                if (p.x >= tp.x && p.x <= tp.x + sz.x && p.z >= tp.z && p.z <= tp.z + sz.z) { y = t.SampleHeight(p) + tp.y; break; }
            }
            if (y == 0f && annecy && Physics.Raycast(new Vector3(p.x, 3000f, p.z), Vector3.down, out var hit, 6000f)) y = hit.point.y;
            p.y = y + 1.65f;
        }
        cam.transform.position = p; cam.transform.rotation = Quaternion.LookRotation(dir.normalized);
    }
}
