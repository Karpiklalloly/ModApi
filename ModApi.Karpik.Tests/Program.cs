using DCFApixels.DragonECS;
using Karpik.Engine.Shared.ECS.Scheduling;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;
using ModApi.Core.Services;
using ModApi.Lua;
#if !SERVER_ONLY
using ModApi.JavaScript;
#endif
using Provider = Karpik.Generated.Bindings_ModApi_002EKarpik_002ETests.GeneratedClrComponentBindingProvider;

#if !SERVER_ONLY
if (args is ["--bench-large"]) { Benchmark.Run(large: true); return; }
if (args is ["--bench"]) { Benchmark.Run(); return; }
if (args is ["--bench-tick"]) { Benchmark.Run(fullTick: true); return; }
if (args is ["--bench-tick", ..]) throw new ArgumentException("--bench-tick takes no arguments.");
#if USE_V8
if (args is ["--v8-memory"]) { Benchmark.Memory(); return; }
#endif
#endif
var catalog = ModCatalog.Discover(Path.Combine(AppContext.BaseDirectory, "Mods"));
#if SERVER_ONLY
using var session = await ModSession.PrepareAsync(catalog, ExecutionSide.Server, ["fire"], [new LuaBackend()]);
#else
await using var media = new FireMedia(catalog.Mods["fire.media"].DirectoryPath);
ScriptService[] services = [ModApi.Generated.ModBindings.Bind((IAudio)media), ModApi.Generated.ModBindings.Bind((IParticles)media)];
var hints = ServiceHints.Export(services, ExecutionSide.Client);
if (!hints.TypeScript.Contains("play(sound: soundRef") || !hints.Lua.Contains("particlesService:spawn(effect, x, y)") ||
    hints.TypeScript.Contains("shutdown") || hints.Lua.Contains("shutdown")) throw new Exception("SDK mismatch");
if (args is ["--export-sdk", var directory])
{
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "services.d.ts"), hints.TypeScript);
    File.WriteAllText(Path.Combine(directory, "services.lua"), hints.Lua);
    return;
}
// Keep the console host on the thread that owns the two services.
using var session = ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["fire.fx"],
    [new LuaBackend(), new JavaScriptBackend()], (mod, _) => mod.MetaData.Id == "fire.media",
    services: services, assetKind: media.Kind).AsTask().GetAwaiter().GetResult();
#endif
var world = new EcsDefaultWorld();
try
{
    var clr = new ClrComponentBindings([new Provider()]);
    clr.Register<Health>("game:Health");
    clr.Register<Cell>("game:Cell");
    clr.Register<Fuel>("game:Fuel");
    clr.Register<Stats>("game:Stats");
    var schemas = new ComponentSchemaRegistry();
    var references = new Dictionary<ulong, entlong>();
    const ulong asset = 0xFEEDUL;
    var fields = new KarpikFields(value => value.Kind == FieldKind.Asset ? value.Token == asset :
        references.TryGetValue(value.Token, out var entity) && world.IsAliveSafe(entity.ID, entity.Gen));
    schemas.ValidateAndFreeze(session.Components.Select(fields.Schema).ToArray());
    using var scope = new ComponentCallbackScope();
    using var preparer = new ComponentQueryPreparer(world, clr, schemas, scope);
    preparer.Initialize();
    var setup = preparer.Prepare(new ComponentQueryDefinition("setup", [], [], [new("fire:Burning", false)]), "setup");
    var burning = setup.Components["fire:Burning"];
    var health = world.GetPool<Health>();
    int a = world.NewEntity(), b = world.NewEntity();
    health.Add(a).current = 10;
    health.Add(b).current = 20;
    scope.Enter("setup");
    burning.Add(a).WriteF32(0, 0.125f);
    scope.Exit();

    void Tick(string name)
    {
        var system = new KarpikSystem(session, name.Contains(':') ? name : "fire:" + name, preparer, fields, 0.25);
        using var scheduler = new EcsUpdateScheduler();
        scheduler.InitializeInstances([system], [system.Descriptor], EcsUpdateSchedulerMode.Deterministic);
        scheduler.Update();
    }
    var links = preparer.Prepare(new ComponentQueryDefinition("links", [], [], [new("fire:Links", false)]), "setup").Components["fire:Links"];
    int Slot(string path) => Array.FindIndex(links.Fields.ToArray(), f => f.Name == path);
    var target = world.NewEntity();
    world.GetPool<Fuel>().Add(target).value = 1;
    references.Add(1, world.GetEntityLong(target));
    scope.Enter("setup");
    var data = links.Add(a);
    data.WriteU64(Slot("target"), 1);
    data.WriteU64(Slot("icon"), asset);
    scope.Exit();
    Tick("Copy");
    long expected = 9007199254740993L;
#if !SERVER_ONLY
    Tick("fire.fx:Copy");
    expected = long.MinValue;
#endif
    scope.Enter("setup");
    data = links.Get(a);
    if (data.ReadI64(Slot("damage.serial")) != expected || data.ReadU8(Slot("damage.kind")) != 1 ||
        !data.ReadBool(Slot("damage.critical")) || data.ReadU64(Slot("target")) != 1 || data.ReadU64(Slot("icon")) != asset)
        throw new Exception("Typed component mismatch");
    scope.Exit();
    world.DelEntity(target);
    try { Tick("Copy"); throw new Exception("Dead reference accepted"); }
    catch (Exception ex) when (ex.ToString().Contains("Expired Entity reference")) { }
    Console.WriteLine("Typed fields: nested enum, bool, exact i64, opaque references and deleted target passed.");
    Tick("Burn");
    scope.Enter("setup");
    if (burning.Has(a) || health.Get(a).current != 9 || health.Get(b).current != 20) throw new Exception("Burn failed");
    scope.Exit();
    foreach (var (name, reason) in new[] { ("Readonly", "Readonly column"), ("Expired", "Expired row") })
    {
        try { Tick(name); throw new Exception("Forbidden write succeeded"); }
        catch (Exception ex) when (ex.ToString().Contains(reason, StringComparison.Ordinal)) { }
        if (health.Get(a).current != 9 || health.Get(b).current != 20) throw new Exception("Unexpected write");
    }
    Console.WriteLine("Karpik scheduler: Health 10 -> 9, Burning removed; readonly and expired writes rejected.");
#if !SERVER_ONLY
    int Target(int x, int y, bool fuel)
    {
        var e = world.NewEntity();
        health.Add(e).current = 10;
        world.GetPool<Cell>().Add(e) = new Cell { x = x, y = y };
        if (fuel) world.GetPool<Fuel>().Add(e).value = 1;
        return e;
    }
    var left = Target(1, 0, false);
    var right = Target(3, 0, false);
    var middle = Target(2, 0, true);
    var upper = Target(2, 1, true);
    var stats = world.GetPool<Stats>();
    stats.Add(a) = default;
    scope.Enter("setup");
    burning.Add(left).WriteF32(0, 3);
    burning.Add(right).WriteF32(0, 3);
    scope.Exit();
    var events = preparer.Prepare(new ComponentQueryDefinition("pending", [new("fire:Ignited")], [], []), "cleanup");
    var show = new KarpikSystem(session, "fire.fx:Show", preparer, fields, 0);
    if (!show.Descriptor.IsSequential || !show.Descriptor.Accesses.ToArray().Any(a => a.Key.DynamicId == "#service/audio"))
        throw new Exception("Missing owner-thread service access");
    using var presentation = new EcsUpdateScheduler();
    presentation.InitializeInstances([show], [show.Descriptor], EcsUpdateSchedulerMode.Deterministic);
    void Present()
    {
        presentation.Update();
        scope.Enter("cleanup");
        try
        {
            events.Capture();
            while (events.MoveNext(out var e)) world.DelEntity(e);
            events.Reset();
        }
        finally { scope.Exit(); }
    }
    Tick("Spread");
    scope.Enter("setup");
    if (!burning.Has(middle) || burning.Has(upper)) throw new Exception("Spread crossed two cells in one tick");
    scope.Exit();
    Tick("Spread");
    Tick("Show");
    var luaSounds = media.Sounds.ToArray();
    var luaFlashes = media.Flashes.ToArray();
    if (!luaSounds.OrderBy(s => s.Y).SequenceEqual([(2, 0, 5512), (2, 1, 5512)]) ||
        !luaFlashes.OrderBy(f => f.Y).SequenceEqual([(2, 0, "#ffad38"), (2, 1, "#ffad38")]))
        throw new Exception("Lua media payload mismatch");
    media.Sounds.Clear();
    media.Flashes.Clear();
    Present();
    if (!media.Sounds.SequenceEqual(luaSounds) || !media.Flashes.SequenceEqual(luaFlashes)) throw new Exception("JS media mismatch");
    if (stats.Get(a) is not { count: 2, sum: 4, active: 4, frames: 1 }) throw new Exception("Missed JS events or components");
    Present();
    if (stats.Get(a) is not { count: 2, sum: 4, active: 4, frames: 2 }) throw new Exception("Repeated events");
    Console.WriteLine("Lua -> JS: two ticks, two ignitions, four active fires, no repeats on second frame.");
    foreach (var (system, reason) in new[] { ("BadAsset", "expected sound"), ("fire.fx:BadAsset", "expected sound"),
        ("fire.fx:Fraction", "Invalid I32"), ("ExpiredService", "Expired"), ("fire.fx:ExpiredService", "Expired") })
    {
        try { Tick(system); throw new Exception("Forbidden service call succeeded"); }
        catch (Exception ex) when (ex.ToString().Contains(reason, StringComparison.Ordinal)) { }
    }
    if (media.Sounds.Count != 2 || media.Flashes.Count != 2) throw new Exception("Unexpected media command");
    media.ReplaceSpark();
    Target(2, 2, true);
    Tick("Spread");
    Present();
    if (media.Flashes.Count != 3 || media.Flashes[^1] != (2, 2, "#55ccff") || media.Sounds.Count != 3 || stats.Get(a).frames != 3)
        throw new Exception("Asset update or VM state lost");
    Console.WriteLine("Generated services: Lua/JS parity, access checks and Karpik Content replacement passed.");
#endif
}
finally { world.Destroy(); }
#if !SERVER_ONLY
ReloadChecks.Run();
#endif

public struct Health : IEcsComponent { public float current; }
public struct Cell : IEcsComponent { public int x, y; }
public struct Fuel : IEcsComponent { public int value; }
public struct Stats : IEcsComponent { public int count, sum, active, frames; }
