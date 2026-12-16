using ModApi.Core;
using ModApi.Core.Services;
using ModApi.Generated;
using ModApi.JavaScript;
using ModApi.Lua;

[ModApi.Core.Services.ModApi("demo")]
internal interface IDemo
{
    string? Label(string? text = "default");
    Hit[] Copy(Hit[] hits);
    void Check(string? label, Hit hit, int original);
}
internal enum Element : byte { Fire = 1 }
internal struct Hit { public Element kind; public int amount; public ulong mask; public long serial; }

internal sealed class ServiceChecks : IDemo
{
    private int _calls;
    public string? Label(string? text) => text;
    public Hit[] Copy(Hit[] hits)
    {
        _calls++;
        hits[0].amount++;
        return hits;
    }
    public void Check(string? label, Hit hit, int original)
    {
        if (label != (_calls == 1 ? "default" : null) || hit is not { amount: 8, kind: Element.Fire, mask: ulong.MaxValue, serial: 9007199254740993L } || original != 7)
            throw new Exception("Incorrect service conversion");
        _calls++;
    }

    public static void Run(string root)
    {
        foreach (IScriptLoader backend in new IScriptLoader[] { new LuaBackend(), new JavaScriptBackend() })
        {
            var lua = backend.Language == "lua";
            var dir = Path.Combine(root, backend.Language);
            Directory.CreateDirectory(Path.Combine(dir, "demo/scripts/client"));
            var path = lua ? "scripts/client/main.lua" : "scripts/client/main.js";
            File.WriteAllText(Path.Combine(dir, "demo/mod_info.json"), $$"""
                {"id":"demo","version":"1.0.0","apiVersion":1,"language":"{{backend.Language}}","entryPoints":{"client":"{{path}}"} }
                """);
            File.WriteAllText(Path.Combine(dir, "demo", path), lua ? """
                ecs.system('Test', {phase='Presentation', services={'demo'}, execute=function(ctx)
                    local s = ctx.services.demo
                    local h = {kind=1, amount=7, mask=types.uint64('18446744073709551615'), serial=types.int64('9007199254740993')}
                    if ctx.dt == 0 then s:copy({h,nil,h}) return end
                    if ctx.dt == 1 then h.kind=2 s:copy({h}) return end
                    local r = s:copy({h})
                    s:check(s:label(), r[1], h.amount)
                    s:check(s:label(nil), r[1], h.amount)
                end})
                """ : """
                ecs.system('Test',{phase:'Presentation',services:['demo'],execute(ctx){
                    const s=ctx.services.demo, h={kind:1, amount:7, mask:18446744073709551615n, serial:9007199254740993n};
                    if (ctx.dt===0) return s.copy([h,,h]);
                    if (ctx.dt===1) return s.copy([{...h,kind:2}]);
                    const r=s.copy([h]);
                    s.check(s.label(), r[0], h.amount);
                    s.check(s.label(null), r[0], h.amount);
                }});
                """);
            var impl = new ServiceChecks();
            var service = ModBindings.Bind(impl);
            using var session = ModSession.PrepareAsync(ModCatalog.Discover(dir), ExecutionSide.Client, ["demo"], [backend],
                services: [service]).AsTask().GetAwaiter().GetResult();
            try
            {
                Task.Factory.StartNew(() => session.Execute("demo:Test", 2), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
                throw new Exception("Thread-bound service ran on a worker");
            }
            catch (Exception ex) when (ex.ToString().Contains("Wrong thread for demo.copy")) { }
            session.Execute("demo:Test", 2);
            foreach (var dt in new[] { 0, 1 })
            {
                try { session.Execute("demo:Test", dt); throw new Exception("Invalid service input accepted"); }
                catch (Exception ex) when (ex.ToString().Contains(dt == 0 ? "array" : "Element")) { }
            }
            if (impl._calls != 3) throw new Exception("Service received invalid data");
            var worker = new ServiceChecks();
            using var portable = ModSession.PrepareAsync(ModCatalog.Discover(dir), ExecutionSide.Client, ["demo"], [backend],
                services: [ModBindings.Bind(worker) with { ThreadId = null }]).AsTask().GetAwaiter().GetResult();
            Task.Factory.StartNew(() => portable.Execute("demo:Test", 2), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
            if (worker._calls != 3) throw new Exception("Thread-safe service did not run on the simulation worker");
            var hints = ServiceHints.Export([service], ExecutionSide.Client);
            if (!hints.TypeScript.Contains("text?: string | null") || !hints.Lua.Contains("---@return string | nil")) throw new Exception("Missing SDK metadata");
        }
        Console.WriteLine("Services: defaults vs null, array copies, structs, enums, i64/u64 and rejection of holes passed.");
    }
}
