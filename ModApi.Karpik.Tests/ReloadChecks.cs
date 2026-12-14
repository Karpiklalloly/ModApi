#if !SERVER_ONLY
using System.Collections.Frozen;
using System.Collections.Immutable;
using DCFApixels.DragonECS;
using Karpik.Engine.Shared.ECS.Scheduling;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;
using ModApi.JavaScript;
using ModApi.Lua;
using Provider = Karpik.Generated.Bindings_ModApi_002EKarpik_002ETests.GeneratedClrComponentBindingProvider;

internal sealed class ReloadChecks : IDisposable
{
    private readonly EcsDefaultWorld _world = new();
    private readonly ComponentCallbackScope _scope = new();
    private readonly KarpikFields _fields = new(_ => false);
    private readonly ModSession _session;
    private readonly ComponentQueryPreparer _preparer;
    private readonly PreparedComponentHandle _burning;
    private readonly int _entity;
    private readonly Lock _tick = new();
    private KarpikGraph _graph;
    private Action<string>? _onQuery;

    private ReloadChecks(ModCatalog catalog)
    {
        _session = ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["watch"], [new LuaBackend(), new JavaScriptBackend()])
            .AsTask().GetAwaiter().GetResult();
        var clr = new ClrComponentBindings([new Provider()]);
        clr.Register<Health>("game:Health");
        clr.Register<Stats>("game:Stats");
        var schemas = new ComponentSchemaRegistry();
        schemas.ValidateAndFreeze(_session.Components.Select(_fields.Schema).ToArray());
        _preparer = new ComponentQueryPreparer(_world, clr, schemas, _scope);
        _preparer.Initialize();
        _entity = _world.NewEntity();
        _world.GetPool<Health>().Add(_entity).current = 100;
        _world.GetPool<Stats>().Add(_entity) = default;
        _burning = _preparer.Prepare(new ComponentQueryDefinition("setup", [], [], [new("fire:Burning", false)]), "setup").Components["fire:Burning"];
        _scope.Enter("setup");
        var fire = _burning.Add(_entity);
        fire.WriteU8(0, 1);
        fire.WriteF32(1, 10);
        _scope.Exit();
        _graph = Build(_session.Systems);
    }

    private KarpikGraph Build(FrozenDictionary<string, ScriptSystem> revision) =>
        new(_session, revision, _preparer, _fields, 0.25, id => _onQuery?.Invoke(id));

    private void Update()
    {
        lock (_tick) _graph.Update();
    }

    private void Replace(Dictionary<string, ImmutableArray<ScriptSource>> changes, bool cancel)
    {
        lock (_tick)
        {
            using var cts = new CancellationTokenSource();
            var error = _session.Reload(changes, ref _graph, revision =>
            {
                var graph = Build(revision);
                if (cancel) cts.Cancel();
                return graph;
            }, cts.Token);
            if (error != null) throw error;
        }
    }

    private void Tick(int ticks, int hp, int temporary, int extra)
    {
        Update();
        var stats = _world.GetPool<Stats>().Get(_entity);
        if (_world.GetPool<Health>().Get(_entity).current != hp || stats.count != ticks || stats.frames != ticks ||
            stats.sum != temporary || stats.active != extra) throw new Exception($"Revision mismatch on tick {ticks}");
        _scope.Enter("setup");
        try
        {
            if (_burning.Get(_entity).ReadF32(1) != 10 - ticks * 0.25f) throw new Exception("Dynamic component reset");
        }
        finally { _scope.Exit(); }
    }

    public static void Run()
    {
        var catalog = ModCatalog.Discover(Path.Combine(AppContext.BaseDirectory, "ReloadMods"));
        using var sim = new ReloadChecks(catalog);
        using var other = new ReloadChecks(catalog);
        const string luaPath = "scripts/shared/main.lua", jsPath = "scripts/client/main.js";
        var lua = File.ReadAllText(Path.Combine(catalog.Mods["fire"].DirectoryPath, luaPath));
        var js = File.ReadAllText(Path.Combine(catalog.Mods["watch"].DirectoryPath, jsPath));
        var next = lua.Replace("8 *", "12 *").Replace("ticks = 0", "ticks = 99, step = 1")
            .Replace("state.ticks + 1", "state.ticks + state.step").Replace("kind = kind, seconds = types.f32", "seconds = types.f32, kind = kind");
        const string extra = """

            ecs.system('Extra', { phase='FixedUpdate', after={'fire:Burn'}, queries={ rows={write={stats}} },
                execute=function(ctx) for e,s in ctx:query('rows') do s.active=s.active+1 end end })
            """;
        void Change(string fire, string? watch = null, bool cancel = false)
        {
            var changes = new Dictionary<string, ImmutableArray<ScriptSource>> { ["fire"] = [new(luaPath, fire)] };
            if (watch != null) changes["watch"] = [new(jsPath, watch)];
            sim.Replace(changes, cancel);
        }
        void Reject(string fire, string? watch, string reason)
        {
            var old = sim._graph;
            try { Change(fire, watch); throw new Exception("Invalid revision accepted"); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.Ordinal)) { }
            if (!ReferenceEquals(old, sim._graph)) throw new Exception("Scheduler changed on failure");
        }
        sim.Tick(1, 98, 1, 0);
        other.Tick(1, 98, 1, 0);
        Reject(next, "const = ;", "watch");
        Reject(next.Replace("Fire = 1", "Fire = 3"), null, "schema");
        Reject(next.Replace("'Burn'", "'Removed'"), null, "after");
        Reject(next + extra.Replace("'fire:Burn'", "'fire:Extra'"), null, "Cycle");
        try { Change(next, cancel: true); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        sim.Tick(2, 96, 2, 0);
        Change(next + extra, js.Replace("ticks: 0", "ticks: 50"));
        sim.Tick(3, 93, 1, 1);
        Change(next);
        sim.Tick(4, 90, 2, 1);
        Change(next + extra);
        sim.Tick(5, 87, 3, 2);
        other.Tick(2, 96, 2, 0);
        Console.WriteLine("Reload: damage 2 -> 3, add/remove, isolation, state, atomic rejection and cancellation passed.");

        var independent = next.Replace("hp, burning, stats", "hp, burning").Replace("s.count = state.ticks", "");
        var observe = js.Replace("after: ['fire:Burn'],", "").Replace("if (s.count !== s.frames) throw Error('Execution order or state mismatch');", "");
        Change(independent, observe);
        var timeout = TimeSpan.FromSeconds(5);
        using var both = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        using var requested = new ManualResetEventSlim();
        int luaThread = 0, jsThread = 0;
        sim._onQuery = id =>
        {
            if (id == "fire:Burn") luaThread = Environment.CurrentManagedThreadId;
            else jsThread = Environment.CurrentManagedThreadId;
            both.Signal();
            if (!release.Wait(timeout)) throw new TimeoutException("Blocked query");
        };
        var tick = Task.Run(sim.Update);
        Task reload;
        try
        {
            if (!both.Wait(timeout) || luaThread == jsThread) throw new Exception("Independent VMs did not overlap");
            reload = Task.Run(() => { requested.Set(); Change(independent); });
            if (!requested.Wait(timeout) || reload.Wait(100)) throw new Exception("Reload did not wait for both workers");
        }
        finally { release.Set(); tick.GetAwaiter().GetResult(); }
        reload.GetAwaiter().GetResult();
        // Observe kept its JS VM, but the replacement scheduler owns new workers.
        int migrated = 0;
        sim._onQuery = id => { if (id == "watch:Observe") migrated = Environment.CurrentManagedThreadId; };
        sim.Update();
        sim._onQuery = null;
        if (migrated == 0 || migrated == jsThread) throw new Exception("JS VM did not move to a new worker");
        if (sim._world.GetPool<Health>().Get(sim._entity).current != 81 || sim._world.GetPool<Stats>().Get(sim._entity).frames != 7)
            throw new Exception("Parallel tick lost writes");

        // Extra conflicts with Burn only through the VM and with Observe only through Stats.
        Change(independent + extra.Replace("after={'fire:Burn'},", ""));
        var descriptors = sim._graph.Descriptors;
        var graph = EcsUpdateGraphBuilder.BuildInstances(descriptors);
        int Index(string id) => Array.FindIndex(descriptors, d => d.SystemId == id);
        bool Edge(int a, int b) => graph.Nodes.Span[a].DependencySystemIds.Span.Contains(b) ||
            graph.Nodes.Span[b].DependencySystemIds.Span.Contains(a);
        var extraIndex = Index("fire:Extra");
        if (descriptors.Any(d => d.IsSequential) || !Edge(extraIndex, Index("fire:Burn")) || !Edge(extraIndex, Index("watch:Observe")))
            throw new Exception("Missing VM or component conflict");
        using var first = new ManualResetEventSlim();
        using var overlap = new ManualResetEventSlim();
        release.Reset();
        int active = 0;
        sim._onQuery = _ =>
        {
            if (Interlocked.Increment(ref active) != 1) overlap.Set();
            first.Set();
            if (!release.Wait(timeout)) throw new TimeoutException("Blocked conflict check");
            Interlocked.Decrement(ref active);
        };
        tick = Task.Run(sim.Update);
        try
        {
            if (!first.Wait(timeout) || overlap.Wait(100)) throw new Exception("Conflicting queries overlapped");
        }
        finally { release.Set(); tick.GetAwaiter().GetResult(); }
        sim._onQuery = null;
        for (int i = 1; i < 10; i++) sim.Update();
        if (sim._world.GetPool<Stats>().Get(sim._entity).active != 12) throw new Exception("Missed worker updates");
        Change(independent.Replace("phase =", "structural = {burning}, phase ="));
        if (!sim._graph.Descriptors.Single(d => d.SystemId == "fire:Burn").IsSequential) throw new Exception("Structural writer scheduled on worker");
        sim.Update();
        Change(independent, observe.Replace("s.sum = ++temporary;", "state.saved = e;"));
        sim.Update();
        Reject(independent, observe, "Opaque entity handle");
        using var jsPair = new Barrier(2);
        sim._onQuery = other._onQuery = id =>
        {
            if (id == "watch:Observe" && !jsPair.SignalAndWait(timeout)) throw new TimeoutException("Independent JS VMs did not overlap");
        };
        Parallel.Invoke(sim.Update, () => other.Tick(3, 94, 3, 0));
        if (jsPair.CurrentPhaseNumber != 1) throw new Exception("Expected two simultaneous JS queries");
        Console.WriteLine("Parallel: Lua/JS and JS/JS overlap, worker migration, conflicts, structural exclusion and tick barrier passed.");
    }

    public void Dispose()
    {
        _graph.Dispose();
        _preparer.Dispose();
        _scope.Dispose();
        _session.Dispose();
        _world.Destroy();
    }
}
#endif
