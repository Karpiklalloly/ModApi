#if !SERVER_ONLY
using System.Diagnostics;
using DCFApixels.DragonECS;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;
using ModApi.JavaScript;
using ModApi.Lua;
using Provider = Karpik.Generated.Bindings_ModApi_002EKarpik_002ETests.GeneratedClrComponentBindingProvider;

internal static class Benchmark
{
    private const int Warmup = 20, Samples = 101;
    private const double Dt = 0.25;

    public static void Run()
    {
#if DEBUG
        throw new InvalidOperationException("Run --bench with -c Release.");
#else
        var catalog = ModCatalog.Discover(Path.Combine(AppContext.BaseDirectory, "BenchMods"));
        Console.WriteLine($"Health.current -= 8 * dt; dt={Dt}; synchronous ticks, warmup={Warmup}, samples={Samples}, .NET {Environment.Version}");
        Console.WriteLine("rows runtime median_ms p95_ms mean_managed_bytes_per_tick (current thread)");
        foreach (int count in new[] { 1_000, 10_000 })
        {
            var world = new EcsDefaultWorld();
            try { Compare(catalog, world, count); }
            finally { world.Destroy(); }
        }
#endif
    }

    private static void Compare(ModCatalog catalog, EcsDefaultWorld world, int count)
    {
        using var session = ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["benchlua", "benchjs"],
            [new LuaBackend(), new JavaScriptBackend()]).AsTask().GetAwaiter().GetResult();
        var clr = new ClrComponentBindings([new Provider()]);
        clr.Register<Health>("game:Health");
        var schemas = new ComponentSchemaRegistry();
        schemas.ValidateAndFreeze([]);
        using var scope = new ComponentCallbackScope();
        using var preparer = new ComponentQueryPreparer(world, clr, schemas, scope);
        preparer.Initialize();
        var pool = world.GetPool<Health>();
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = world.NewEntity();
            pool.Add(ids[i]).current = 1000 + i;
        }

        const string owner = "native:Damage";
        var query = preparer.Prepare(new ComponentQueryDefinition("targets", [new("game:Health", false)], [], []), owner);
        var health = query.Components["game:Health"];
        var fields = new KarpikFields(_ => false);
        var lua = new KarpikSystem(session, "benchlua:Damage", preparer, fields, Dt);
        var js = new KarpikSystem(session, "benchjs:Damage", preparer, fields, Dt);
        Measure("C#", Native);
        Measure("Lua", lua.Update);
        Measure("JS", js.Update);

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

        void Measure(string name, Action tick)
        {
            void VerifyAndReset(int ticks)
            {
                for (int i = 0; i < count; i++)
                {
                    ref var hp = ref pool.Get(ids[i]);
                    if (hp.current != 1000 + i - 2 * ticks)
                        throw new InvalidOperationException($"{name}: incorrect Health for entity {ids[i]} after {ticks} ticks: {hp.current}");
                    hp.current = 1000 + i;
                }
            }

            var elapsed = new long[Samples];
            for (int i = 0; i < Warmup; i++) tick();
            VerifyAndReset(Warmup);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Samples; i++)
            {
                long start = Stopwatch.GetTimestamp();
                tick();
                elapsed[i] = Stopwatch.GetTimestamp() - start;
            }
            double bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Samples;
            VerifyAndReset(Samples);
            Array.Sort(elapsed);
            double ms = 1000d / Stopwatch.Frequency;
            double median = elapsed[Samples / 2] * ms;
            double p95 = elapsed[(int)Math.Ceiling(Samples * 0.95) - 1] * ms;
            Console.WriteLine(FormattableString.Invariant($"{count} {name} {median:F4} {p95:F4} {bytes:F1}"));
        }
    }
}
#endif
