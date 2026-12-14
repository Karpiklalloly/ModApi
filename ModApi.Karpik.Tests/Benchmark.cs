#if !SERVER_ONLY
using System.Diagnostics;
using DCFApixels.DragonECS;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;
using ModApi.JavaScript;
using ModApi.Lua;
using Provider = Karpik.Generated.Bindings_ModApi_002EKarpik_002ETests.GeneratedClrComponentBindingProvider;

public struct BurnRate : IEcsComponent { public double rate; }

internal static class Benchmark
{
    private const int Warmup = 20;
    private const double Dt = 0.25;

#if USE_V8
    public static void Memory()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "BenchMods/benchjs/scripts/shared/main.js");
        var source = new ScriptSource("main.js", File.ReadAllText(path));
        var backend = new JavaScriptBackend();
        var runtimes = new List<JavaScriptBackend.Runtime>();
        using var process = Process.GetCurrentProcess();
        void Report()
        {
            var heaps = runtimes.Select(vm => vm.HeapInfo).ToArray();
            process.Refresh();
            Console.WriteLine($"{heaps.Length} {heaps.Sum(h => (long)h.UsedHeapSize)} {heaps.Sum(h => (long)h.TotalPhysicalSize)} {heaps.Sum(h => (long)h.TotalExternalSize)} {process.WorkingSet64}");
        }
        Console.WriteLine("prepared_vms used_heap physical_heap external process_rss (bytes)");
        Report();
        try
        {
            for (int i = 1; i <= 16; i++)
            {
                var vm = backend.PrepareAsync($"bench{i}", ExecutionSide.Client, [source], default).AsTask().GetAwaiter().GetResult();
                runtimes.Add((JavaScriptBackend.Runtime)vm);
                if (i is 1 or 4 or 16) Report();
            }
        }
        finally { foreach (var vm in runtimes) vm.Dispose(); }
        runtimes.Clear();
        Report();
    }
#endif

    public static void Run(bool fullTick = false, bool large = false)
    {
#if DEBUG
        throw new InvalidOperationException("Run --bench with -c Release.");
#else
        var catalog = ModCatalog.Discover(Path.Combine(AppContext.BaseDirectory, "BenchMods"));
        if (fullTick)
        {
            var tickWorld = new EcsDefaultWorld();
            try { Compare(catalog, tickWorld, 10_000, fullTick); }
            finally { tickWorld.Destroy(); }
            return;
        }
        if (large)
        {
            var world = new EcsDefaultWorld();
            try { Compare(catalog, world, 100_000); }
            finally { world.Destroy(); }
            return;
        }
        Console.WriteLine($"Health.current -= 8 * dt (variable: 16 for odd HP; pair: BurnRate.rate); dt={Dt}; synchronous ticks, warmup={Warmup}, samples=101, .NET {Environment.Version}");
        Console.WriteLine($"JS backend: {typeof(JavaScriptBackend).FullName}");
        Console.WriteLine("rows runtime median_ms p95_ms mean_managed_bytes_per_tick (current thread)");
        foreach (int count in new[] { 1_000, 10_000 })
        {
            var world = new EcsDefaultWorld();
            try { Compare(catalog, world, count); }
            finally { world.Destroy(); }
        }
#endif
    }

    private static void Compare(ModCatalog catalog, EcsDefaultWorld world, int count, bool fullTick = false)
    {
        int warmup = count == 100_000 ? 3 : Warmup;
        int iterations = count == 100_000 ? 11 : 101;
        using var session = ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["benchlua", "benchjs"],
            [new LuaBackend(), new JavaScriptBackend()]).AsTask().GetAwaiter().GetResult();
        var clr = new ClrComponentBindings([new Provider()]);
        clr.Register<Health>("game:Health");
        clr.Register<BurnRate>("game:BurnRate");
        if (fullTick) clr.Register<Fuel>("game:Fuel");
        var schemas = new ComponentSchemaRegistry();
        schemas.ValidateAndFreeze([]);
        using var scope = new ComponentCallbackScope();
        using var preparer = new ComponentQueryPreparer(world, clr, schemas, scope);
        preparer.Initialize();
        var pool = world.GetPool<Health>();
        var rates = world.GetPool<BurnRate>();
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = world.NewEntity();
            rates.Add(ids[i]).rate = i % 2 == 0 ? 8 : 16;
            pool.Add(ids[i]).current = 1000 + i;
        }

        if (fullTick)
        {
            const int samples = 501;
            var fuel = world.GetPool<Fuel>();
            foreach (int id in ids) fuel.Add(id).value = 1000;
            using var graph = new KarpikGraph(session, session.Systems, preparer, new KarpikFields(_ => false), Dt,
                selected: ["benchlua:Consume", "benchjs:Pair", "benchjs:Damage"]);
            Console.WriteLine($"{typeof(JavaScriptBackend).FullName} FixedUpdate rows={count} warmup={Warmup} samples={samples} dt={Dt} .NET {Environment.Version}");
            var times = new double[samples];
            using var process = Process.GetCurrentProcess();
            for (int i = 0; i < Warmup; i++) graph.Update();
            Verify(Warmup);
            long before = GC.GetTotalAllocatedBytes(true);
            for (int i = 0; i < samples; i++)
            {
                long start = Stopwatch.GetTimestamp();
                graph.Update();
                times[i] = (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
            }
            double bytes = (GC.GetTotalAllocatedBytes(true) - before) / (double)samples;
            process.Refresh();
            double peak = process.PeakWorkingSet64 / 1048576d;
            Verify(Warmup + samples);
            Array.Sort(times);
            double p95 = times[(int)Math.Ceiling(samples * 0.95) - 1];
            int late = times.Count(t => t > 1000d / 60);
            Console.WriteLine(FormattableString.Invariant($"median_ms={times[samples / 2]:F3} p95_ms={p95:F3} over_budget={late}/{samples} managed_bytes_per_tick={bytes:F0} peak_rss_MiB={peak:F2}"));
            return;

            void Verify(int ticks)
            {
                for (int i = 0; i < count; i++)
                {
                    int id = ids[i], rate = i % 2 == 0 ? 8 : 16;
                    if (fuel.Get(id).value != 1000 - ticks || rates.Get(id).rate != rate ||
                        pool.Get(id).current != 1000 + i - (8 + rate) * Dt * ticks)
                        throw new InvalidOperationException($"FixedUpdate: incorrect entity {id} after {ticks} ticks");
                }
            }
        }

        const string owner = "native:Damage";
        var query = preparer.Prepare(new ComponentQueryDefinition("targets", [new("game:Health", false)], [], []), owner);
        var health = query.Components["game:Health"];
        var fields = new KarpikFields(_ => false);
        var lua = new KarpikSystem(session, "benchlua:Damage", preparer, fields, Dt);
        var js = new KarpikSystem(session, "benchjs:Damage", preparer, fields, Dt);
        foreach (var (name, reason) in new[] { ("Expired", "Expired row"), ("Break", "Expired row"),
                     ("Readonly", "Readonly column"), ("InvalidNumber", "finite number") })
        {
            var check = new KarpikSystem(session, "benchjs:" + name, preparer, fields, Dt);
            try { check.Update(); throw new Exception($"{name} write accepted"); }
            catch (Exception ex) when (ex.ToString().Contains(reason, StringComparison.Ordinal)) { }
        }
        foreach (var (id, reason) in new[] { ("benchlua:ReadonlyBlock", "Readonly column"), ("benchjs:InvalidBlock", "finite number"), ("benchjs:AbortBlock", "Abort block") })
        {
            var check = new KarpikSystem(session, id, preparer, fields, Dt);
            try { check.Update(); throw new Exception($"{id} accepted"); }
            catch (Exception ex) when (ex.ToString().Contains(reason, StringComparison.Ordinal)) { }
        }
        new KarpikSystem(session, "benchjs:Detached", preparer, fields, Dt).Update();
        new KarpikSystem(session, "benchjs:EarlyBlock", preparer, fields, Dt).Update();
        int changed = ids.Single(id => pool.Get(id).current == -1);
        pool.Get(changed).current = 1000 + Array.IndexOf(ids, changed);
        if (count < 100_000)
        {
            Measure("C#", Native);
            Measure("Lua", lua.Update);
            Measure("JS", js.Update);
            Measure("JS-variable", new KarpikSystem(session, "benchjs:Variable", preparer, fields, Dt).Update, variableDamage: true);
        }
        else Console.WriteLine($"{typeof(JavaScriptBackend).FullName}, warmup={warmup}, samples={iterations}, rows runtime median_ms p95_ms mean_managed_bytes");
        Measure("JS-pair", new KarpikSystem(session, "benchjs:Pair", preparer, fields, Dt).Update, variableDamage: true);

        Measure("Lua-pair", new KarpikSystem(session, "benchlua:Pair", preparer, fields, Dt).Update, variableDamage: true);
        Measure("Lua-batch", new KarpikSystem(session, "benchlua:Blocks", preparer, fields, Dt).Update, variableDamage: true);
        Measure("JS-batch", new KarpikSystem(session, "benchjs:Blocks", preparer, fields, Dt).Update, variableDamage: true);

        void Native()
        {
            scope.Enter(owner);
            try
            {
                query.Capture();
                while (query.MoveNext(out int entity))
                {
                    var hp = health.Get(entity);
                    hp.WriteF32(0, (float)(hp.ReadF32(0) - 8 * Dt));
                }
            }
            finally { query.Reset(); scope.Exit(); }
        }

        void Measure(string name, Action tick, bool variableDamage = false)
        {
            void VerifyAndReset(int ticks)
            {
                for (int i = 0; i < count; i++)
                {
                    ref var hp = ref pool.Get(ids[i]);
                    int damage = variableDamage && i % 2 != 0 ? 4 : 2;
                    if (rates.Get(ids[i]).rate != (i % 2 == 0 ? 8 : 16)) throw new Exception("Readonly rate changed");
                    if (hp.current != 1000 + i - damage * ticks)
                        throw new InvalidOperationException($"{name}: incorrect Health for entity {ids[i]} after {ticks} ticks: {hp.current}");
                    hp.current = 1000 + i;
                }
            }

            var elapsed = new long[iterations];
            for (int i = 0; i < warmup; i++) tick();
            VerifyAndReset(warmup);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                long start = Stopwatch.GetTimestamp();
                tick();
                elapsed[i] = Stopwatch.GetTimestamp() - start;
            }
            double bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)iterations;
            VerifyAndReset(iterations);
            Array.Sort(elapsed);
            double ms = 1000d / Stopwatch.Frequency;
            double median = elapsed[iterations / 2] * ms;
            double p95 = elapsed[(int)Math.Ceiling(iterations * 0.95) - 1] * ms;
            Console.WriteLine(FormattableString.Invariant($"{count} {name} {median:F4} {p95:F4} {bytes:F1}"));
        }
    }
}
#endif
