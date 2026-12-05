using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>
/// Developer aid for measuring the runtime. APOCZ_PERF_STATS=1 prints, every 5 seconds: frames per second,
/// the average and worst frame interval, the main thread's CPU time per frame, managed allocations and
/// collections, and GPU resources created. With the install-time switch APOCZ_PERF_COUNTERS=1 the relinker
/// also routes the game's draw, render-target, clear, effect-apply and GetData calls through the counters
/// below (their counts per frame are printed too). Without the switches nothing here runs.
/// </summary>
public static class PerfStats
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("APOCZ_PERF_STATS") == "1";
    const double Every = 5;

    // Counted by the install-time redirects (main thread only, so plain increments).
    public static long Draws, Primitives, UserDraws, RenderTargets, Clears, Applies, SetValues, GetDatas, SetDatas;
    static long _resources;

    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static double _windowStart, _last, _worst;
    static int _frames;
    static TimeSpan _cpuStart;
    static long _allocStart;
    static int _gen0, _gen1, _gen2;
    static long _d, _p, _u, _rt, _c, _a, _sv, _gd, _sd, _res;
    static bool _attached;

    /// <summary>Main thread, once per frame (GameHooks.EndDraw).</summary>
    public static void Frame(Game game)
    {
        if (!Enabled) return;
        if (!_attached)
        {
            _attached = true;
            game.GraphicsDevice.ResourceCreated += (_, _) => Interlocked.Increment(ref _resources);
            Start();
            return;
        }
        double now = Clock.Elapsed.TotalSeconds;
        _worst = Math.Max(_worst, now - _last);
        _last = now;
        _frames++;
        if (now - _windowStart < Every) return;

        double span = now - _windowStart;
        double cpu = (ThreadCpu() - _cpuStart).TotalMilliseconds;
        long alloc = GC.GetTotalAllocatedBytes() - _allocStart;
        double f = Math.Max(1, _frames);
        string line = FormattableString.Invariant(
            $"[perf] t={now:0}s fps={_frames / span:0.0} frame={span * 1000 / f:0.00}ms worst={_worst * 1000:0.0}ms main-cpu={cpu / f:0.00}ms/frame ")
            + FormattableString.Invariant(
            $"alloc={alloc / span / 1024:0}KB/s gc={GC.CollectionCount(0) - _gen0}/{GC.CollectionCount(1) - _gen1}/{GC.CollectionCount(2) - _gen2} new-resources={Interlocked.Read(ref _resources) - _res}");
        if (Draws + Applies + SetValues > 0)
            line += FormattableString.Invariant(
                $" | per frame: draws={(Draws - _d) / f:0} prims={(Primitives - _p) / f:0} user-draws={(UserDraws - _u) / f:0} rt={(RenderTargets - _rt) / f:0.0} ")
                + FormattableString.Invariant(
                $"clears={(Clears - _c) / f:0.0} applies={(Applies - _a) / f:0} setvalue={(SetValues - _sv) / f:0} getdata={(GetDatas - _gd) / f:0.00} setdata={(SetDatas - _sd) / f:0.00}");
        Console.Error.WriteLine(line + TopAllocations());
        Start();
    }

    static void Start()
    {
        _windowStart = _last = Clock.Elapsed.TotalSeconds;
        _worst = 0;
        _frames = 0;
        _cpuStart = ThreadCpu();
        _allocStart = GC.GetTotalAllocatedBytes();
        (_gen0, _gen1, _gen2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        (_d, _p, _u, _rt, _c, _a, _sv, _gd, _sd, _res) = (Draws, Primitives, UserDraws, RenderTargets, Clears, Applies, SetValues, GetDatas, SetDatas, Interlocked.Read(ref _resources));
    }

    /// <summary>APOCZ_PERF_ALLOC=1: samples allocations (the runtime's AllocationTick event, about one per
    /// 100 KB allocated) by type and prints the top types with each stats line.</summary>
    sealed class AllocListener : System.Diagnostics.Tracing.EventListener
    {
        public readonly Dictionary<string, long> ByType = [];
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (e.EventName?.StartsWith("GCAllocationTick") != true || e.Payload == null) return;
            int ti = e.PayloadNames!.IndexOf("TypeName"), ai = e.PayloadNames.IndexOf("AllocationAmount64");
            string type = ti >= 0 ? e.Payload[ti]?.ToString() ?? "?" : "?";
            long amount = ai >= 0 ? Convert.ToInt64(e.Payload[ai]) : 100_000;
            lock (ByType) ByType[type] = ByType.GetValueOrDefault(type) + amount;
        }
    }
    static readonly AllocListener? Allocs = Enabled && Environment.GetEnvironmentVariable("APOCZ_PERF_ALLOC") == "1" ? new() : null;

    static string TopAllocations()
    {
        if (Allocs == null) return "";
        lock (Allocs.ByType)
        {
            var top = Allocs.ByType.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key}={kv.Value / 1024}KB");
            string s = "\n[perf]   allocations: " + string.Join(", ", top);
            Allocs.ByType.Clear();
            return s;
        }
    }

    /// <summary>CPU time of the calling thread (Linux: /proc/thread-self/stat; elsewhere the process).</summary>
    static TimeSpan ThreadCpu()
    {
        try
        {
            string s = File.ReadAllText("/proc/thread-self/stat");
            var f = s[(s.LastIndexOf(')') + 2)..].Split(' ');
            return TimeSpan.FromSeconds((long.Parse(f[11]) + long.Parse(f[12])) / 100.0);
        }
        catch { return Process.GetCurrentProcess().TotalProcessorTime; }
    }

    // --- Counting wrappers (only referenced by the game when installed with APOCZ_PERF_COUNTERS=1) ---

    public static void DrawIndexedPrimitives(GraphicsDevice d, PrimitiveType t, int baseVertex, int minVertex, int numVertices, int startIndex, int primitiveCount)
    { Draws++; Primitives += primitiveCount; d.DrawIndexedPrimitives(t, baseVertex, minVertex, numVertices, startIndex, primitiveCount); }
    public static void DrawPrimitives(GraphicsDevice d, PrimitiveType t, int start, int primitiveCount)
    { Draws++; Primitives += primitiveCount; d.DrawPrimitives(t, start, primitiveCount); }
    public static void DrawInstancedPrimitives(GraphicsDevice d, PrimitiveType t, int baseVertex, int minVertex, int numVertices, int startIndex, int primitiveCount, int instances)
    { Draws++; Primitives += (long)primitiveCount * instances; d.DrawInstancedPrimitives(t, baseVertex, minVertex, numVertices, startIndex, primitiveCount, instances); }
    public static void DrawUserPrimitives<T>(GraphicsDevice d, PrimitiveType t, T[] data, int offset, int primitiveCount) where T : struct, IVertexType
    { UserDraws++; Primitives += primitiveCount; d.DrawUserPrimitives(t, data, offset, primitiveCount); }
    public static void DrawUserIndexedPrimitives<T>(GraphicsDevice d, PrimitiveType t, T[] data, int vOffset, int numVertices, short[] indices, int iOffset, int primitiveCount) where T : struct, IVertexType
    { UserDraws++; Primitives += primitiveCount; d.DrawUserIndexedPrimitives(t, data, vOffset, numVertices, indices, iOffset, primitiveCount); }
    public static void DrawUserIndexedPrimitives<T>(GraphicsDevice d, PrimitiveType t, T[] data, int vOffset, int numVertices, int[] indices, int iOffset, int primitiveCount) where T : struct, IVertexType
    { UserDraws++; Primitives += primitiveCount; d.DrawUserIndexedPrimitives(t, data, vOffset, numVertices, indices, iOffset, primitiveCount); }
    public static void SetRenderTarget(GraphicsDevice d, RenderTarget2D target) { RenderTargets++; d.SetRenderTarget(target); }
    public static void SetRenderTargets(GraphicsDevice d, RenderTargetBinding[] targets) { RenderTargets++; d.SetRenderTargets(targets); }
    public static void Clear(GraphicsDevice d, Color color) { Clears++; d.Clear(color); }
    public static void Clear(GraphicsDevice d, ClearOptions o, Color color, float depth, int stencil) { Clears++; d.Clear(o, color, depth, stencil); }
    public static void Clear(GraphicsDevice d, ClearOptions o, Vector4 color, float depth, int stencil) { Clears++; d.Clear(o, color, depth, stencil); }
    public static void Apply(EffectPass pass) { Applies++; pass.Apply(); }
    public static void CountSetValue() => SetValues++;
    public static void CountRenderTarget() => RenderTargets++;
    public static void CountGetData() => GetDatas++;
    public static void CountSetData() => SetDatas++;
}
