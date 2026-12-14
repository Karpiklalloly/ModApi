using ModApi.Core;
using ModApi.Core.Services;
using ModApi.JavaScript;
using ModApi.Lua;

internal static class MixedChecks
{
    public static async Task Run(string root)
    {
        void Write(string path, string body)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, body);
        }
        Write("fire/mod_info.json", """{"id":"fire","version":"1.0.0","apiVersion":1,"language":"lua","entryPoints":{"shared":"scripts/shared/main.lua"}}""");
        Write("fire/scripts/shared/main.lua", "ecs.event('Ignited', { x = types.i32 })");
        const string fx = """{"id":"fx","version":"1.0.0","apiVersion":1,"language":"javascript","entryPoints":{"client":"scripts/client/main.js"}}""";
        Write("fx/mod_info.json", fx);
        Write("fx/scripts/client/main.js", """
            const event = ecs.getEvent('fire:Ignited');
            const state = mod.state({calls:0});
            ecs.system('Show',{phase:'Presentation',events:[event],execute(ctx){
                if (++state.calls !== ctx.dt) throw Error('state not retained');
            }});
            """);
        IScriptLoader[] backends = [new LuaBackend(), new JavaScriptBackend()];
        try
        {
            using var invalid = await ModSession.PrepareAsync(ModCatalog.Discover(root), ExecutionSide.Client, ["fx", "fire"], backends);
            throw new Exception("Undeclared dependency accepted");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("missing direct dependency")) { }
        Write("fx/mod_info.json", fx[..^1] + ""","dependencies":{"client":[{"id":"fire"}]}}""");
        using var session = await ModSession.PrepareAsync(ModCatalog.Discover(root), ExecutionSide.Client, ["fx"], backends);
        session.Execute("fx:Show", 1);
        session.Execute("fx:Show", 2);
        foreach (var backend in backends)
        {
            var source = backend.Language == "lua" ? """
                local Kind = types.enum('Kind', types.u8, { Fire = 1 })
                local Damage = types.struct('Damage', { kind = Kind, amount = types.i64 })
                local Mask = types.enum('Mask', types.u64, { All = types.uint64('18446744073709551615') })
                ecs.component('Test', { damage = Damage, mask = Mask })
                """ : """
                const Kind = types.enum('Kind', types.u8, { Fire: 1 });
                const Damage = types.struct('Damage', { kind: Kind, amount: types.i64 });
                const Mask = types.enum('Mask', types.u64, { All: 18446744073709551615n });
                ecs.component('Test', { damage: Damage, mask: Mask });
                """;
            using var runtime = await backend.PrepareAsync("test", ExecutionSide.Client, [new ScriptSource("test", source)], default);
            var fields = runtime.Components.Single().Fields;
            fields["mask"].Validate(FieldValue.FromUInt64(ulong.MaxValue));
            var damage = fields["damage"];
            if (damage.Id != "test:Damage" || damage.Fields["kind"].Values["Fire"] != 1 || damage.Fields["amount"].Kind != FieldKind.I64)
                throw new Exception("Mismatched type schema");
            source = backend.Language == "lua" ? "types.enum('Bad', types.u8, { X = 256 })" : "types.enum('Bad', types.u8, { X: 256 })";
            try
            {
                using var invalid = await backend.PrepareAsync("test", ExecutionSide.Client, [new ScriptSource("test", source)], default);
                throw new Exception("Out-of-range enum accepted");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("test")) { }
        }
        foreach (var (kind, value) in new[] {
            (FieldKind.U32, FieldValue.FromNumber(-1)), (FieldKind.I8, FieldValue.FromNumber(0.1)),
            (FieldKind.I64, FieldValue.FromNumber(9007199254740992)), (FieldKind.Bool, FieldValue.FromNumber(1)),
            (FieldKind.Asset, FieldValue.Reference(FieldKind.Entity, 1)), (FieldKind.F32, FieldValue.FromNumber(double.MaxValue)) })
        {
            try { FieldType.Scalar(kind).Validate(value); throw new Exception($"Invalid {kind} accepted"); }
            catch (InvalidDataException) { }
        }
        foreach (var (script, reason) in new[] {
            ("assets.ref('other:audio/ignite');", "missing direct dependency"),
            ("assets.ref('fire:audio/unknown');", "unknown asset"),
            ("ecs.system('Fx',{phase:'Presentation',services:['audio'],execute(){}});", "unavailable") })
        {
            Write("fx/scripts/client/main.js", script);
            try
            {
                using var invalid = await ModSession.PrepareAsync(ModCatalog.Discover(root), ExecutionSide.Client, ["fx"], backends);
                throw new Exception("Unresolved binding accepted");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason)) { }
        }
        session.Execute("fx:Show", 3);
        using var snapshot = await backends[1].PrepareAsync("test", ExecutionSide.Client, [new ScriptSource("state.js", """
            const state = mod.state({ ticks: 0 });
            let calls = 0;
            function trap() { calls++; throw Error('Snapshot executed user code'); }
            ecs.system('Save', { phase:'FixedUpdate', execute(ctx) {
                if (calls) throw Error('Snapshot executed user code');
                state.ticks++;
                if (ctx.dt === 1) state.bad = new Proxy({}, { ownKeys: trap });
                else if (ctx.dt === 2) state.bad = {get value() { trap(); }};
                else delete state.bad;
            }});
            """)], default);
        foreach (int dt in new[] { 1, 2 })
        {
            snapshot.Execute("Save", dt);
            try { snapshot.CaptureState(); throw new Exception("Unsafe state accepted"); }
            catch (InvalidDataException) { }
        }
        snapshot.Execute("Save", 3);
        if (snapshot.CaptureState().Fields["ticks"].Scalar.Number != 3) throw new Exception("State lost after rejection");
        Console.WriteLine("Mixed checks: imports, state, nested schemas, strict conversions and binding failures passed.");
    }
}
