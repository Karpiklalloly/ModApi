using System.Collections.Immutable;
using ModApi.Core;
using ModApi.Core.Services;
using ModApi.Lua;

internal static class LuaChecks
{
    public static async Task Run(string root)
    {
        void Write(string path, string body)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, body);
        }
        Write("counter/mod_info.json", """
            {"id":"counter","version":"1.0.0","apiVersion":1,"language":"lua",
             "entryPoints":{"shared":"scripts/shared/main.lua","client":"scripts/client/main.lua","server":"scripts/server/main.lua"}}
            """);
        Write("counter/scripts/shared/main.lua", """
            if initialized then duplicateShared() end
            initialized = true
            local state = mod.state({ count = 0 })
            ecs.system('Tick', {phase='FixedUpdate', execute=function(ctx)
                state.count = state.count + ctx.dt
            end})
            """);
        foreach (var side in new[] {"client", "server"})
            Write($"counter/scripts/{side}/main.lua", $$"""
                if not initialized then missingShared() end
                local state = mod.state({})
                ecs.system('{{side}}', {phase='Update', execute=function(ctx)
                    if state.count ~= ctx.dt then wrongCounter() end
                end})
                """);
        Write("media/mod_info.json", """{"id":"media","version":"1.0.0","apiVersion":1,"contentOnly":true}""");
        var catalog = ModCatalog.Discover(root);
        var loader = new TrackingLoader();
        using var client = await ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["counter", "media"], [loader], (_,_) => true);
        using var server = await ModSession.PrepareAsync(catalog, ExecutionSide.Server, ["counter"], [loader]);
        if (loader.Prepared.Count != 2 || client.Systems.Count != 2 || server.Systems.Count != 2 ||
            client.Systems["counter:Tick"].Phase != "FixedUpdate") throw new Exception("Unexpected VM or declarations");
        client.Execute("counter:Tick", 0.25);
        server.Execute("counter:Tick", 0.5);
        server.Execute("counter:server", 0.5);
        client.Execute("counter:client", 0.25);

        Write("z/mod_info.json", """{"id":"z","version":"1.0.0","apiVersion":1,"language":"lua","entryPoints":{"shared":"scripts/shared/main.lua","client":"scripts/client/bad.lua"}}""");
        Write("z/scripts/shared/main.lua", "ecs.system('Ok',{phase='Update',execute=function() end})");
        Write("z/scripts/client/bad.lua", "function broken(");
        try
        {
            using var invalid = await ModSession.PrepareAsync(ModCatalog.Discover(root), ExecutionSide.Client, ["counter", "z"], [loader]);
            throw new Exception("Broken entry accepted");
        }
        catch (InvalidDataException e) when (e.Message.Contains("z: scripts/client/bad.lua")) { }
        try { loader.Prepared[2].Execute("Tick", 1); throw new Exception("Failed session retained its VM"); }
        catch (ObjectDisposedException) { }
        client.Execute("counter:client", 0.25);
        using var original = await ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["counter"], [new LuaBackend()]);
        original.Execute("counter:Tick", 2);
        var saved = original.CaptureState();
        using (var restored = await ModSession.PrepareAsync(catalog, ExecutionSide.Client, ["counter"], [new LuaBackend()], initialState: saved))
        {
            restored.Execute("counter:client", 2);
            restored.Execute("counter:Tick", 3);
            restored.Execute("counter:client", 5);
        }
        try
        {
            using var invalid = await ModSession.PrepareAsync(catalog, ExecutionSide.Client, [], [new LuaBackend()], initialState: saved);
            throw new Exception("Unexpected saved VM accepted");
        }
        catch (InvalidDataException) { }
        using (var candidate = await original.PrepareReplacementAsync())
        {
            candidate.Execute("counter:Tick", 1);
            candidate.Execute("counter:client", 3);
        }
        using (var oversized = File.OpenWrite(Path.Combine(root, "counter/scripts/shared/main.lua")))
            oversized.SetLength(8 * 1024 * 1024); // Client entry pushes the package over budget.
        try
        {
            using var invalid = await original.PrepareReplacementAsync();
            throw new Exception("Oversized package accepted");
        }
        catch (InvalidDataException e) when (e.Message.Contains("size limit")) { }
        Write("counter/scripts/shared/main.lua", "broken(");
        var sources = original.GetAcceptedSources("counter");
        if (sources is not [{ Path: "scripts/shared/main.lua" }, { Path: "scripts/client/main.lua" }] ||
            sources[0].Text != server.GetAcceptedSources("counter")[0].Text || sources[0].Text == "broken(")
            throw new Exception("Accepted source snapshot changed after a disk edit");
        using var live = await original.PrepareRestoreAsync(saved);
        live.Execute("counter:client", 2);
        original.Execute("counter:client", 2);
        Console.WriteLine("Lua: isolated sessions, candidate state, shared/side execution, content-only and rejected preparation passed.");
    }

    private sealed class TrackingLoader : IScriptLoader
    {
        private readonly LuaBackend _backend = new();
        public string Language => _backend.Language;
        public List<IScriptRuntime> Prepared { get; } = [];
        public async ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
            ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken)
        {
            var runtime = await _backend.PrepareAsync(modId, side, entries, cancellationToken);
            Prepared.Add(runtime);
            return runtime;
        }
    }
}
