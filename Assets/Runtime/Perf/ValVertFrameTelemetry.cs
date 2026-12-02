using System;

/// <summary>Frame time over a sliding window (mean, p95), engine-independent. C# port of valvert3
/// <c>src/engine/frameTelemetry.ts</c> (Ishaq74/valvert3): same window (300), same p95 rank (ceil(0.95 n)), invalid samples ignored.</summary>
public sealed class ValVertFrameTelemetry
{
    public struct Counters { public int drawCalls, triangles, pendingTiles; }

    public struct Stats
    {
        public int sampleCount; public float meanMs, p95Ms; public Counters counters;
        public float Fps => meanMs > 0f ? 1000f / meanMs : 0f;
    }

    readonly float[] _ring; readonly float[] _sorted;
    int _count, _head;

    public ValVertFrameTelemetry(int windowSize = 300)
    {
        if (windowSize < 1) throw new ArgumentOutOfRangeException(nameof(windowSize), "windowSize must be > 0");
        _ring = new float[windowSize]; _sorted = new float[windowSize];
    }

    public int WindowSize => _ring.Length;
    public int Count => _count;

    public void Push(float frameMs)
    {
        if (float.IsNaN(frameMs) || float.IsInfinity(frameMs) || frameMs < 0f) return;
        _ring[_head] = frameMs; _head = (_head + 1) % _ring.Length;
        if (_count < _ring.Length) _count++;
    }

    public void Clear() { _count = 0; _head = 0; }

    public Stats Snapshot(Counters counters = default)
    {
        var s = new Stats { sampleCount = _count, counters = counters };
        if (_count == 0) return s;
        double total = 0;
        int start = (_head - _count + _ring.Length) % _ring.Length;
        for (int k = 0; k < _count; k++) { float v = _ring[(start + k) % _ring.Length]; _sorted[k] = v; total += v; }
        Array.Sort(_sorted, 0, _count);
        int rank = Math.Max(1, (int)Math.Ceiling(_count * 0.95));
        s.meanMs = (float)(total / _count); s.p95Ms = _sorted[rank - 1];
        return s;
    }
}
