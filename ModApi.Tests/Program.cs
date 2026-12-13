using ModApi.Core;
using static ModApi.Core.ExecutionSide;

var root = Directory.CreateTempSubdirectory("modapi-");
try
{
    const string fire = """{"id":"fire","version":"1.2.0","apiVersion":1,"language":"lua","entryPoints":{"shared":"scripts/shared/main.lua"}}""";
    const string fx = """{"id":"fire.fx","version":"1.0.0","apiVersion":1,"language":"javascript","entryPoints":{"client":"scripts/client/main.js"},"dependencies":{"client":[{"id":"fire","minVersion":"1.2.0","maxVersionExclusive":"2.0.0"},{"id":"fire.media"},{"id":"weather","optional":true}]}}""";
    const string media = """{"id":"fire.media","version":"1.0.0","apiVersion":1,"contentOnly":true}""";
    const string weather = """{"id":"weather","version":"1.0.0","apiVersion":1,"contentOnly":true,"dependencies":{"client":[{"id":"fire.fx"}]}}""";
    foreach (var reverse in new[] { false, true })
    {
        var dir = root.CreateSubdirectory(reverse.ToString()).FullName;
        void Write(string name, string text, string file = "mod_info.json")
        {
            var path = Path.Combine(dir, name, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        var a = reverse ? "z" : "a";
        var b = reverse ? "a" : "z";
        Write(a, fire);
        Write(a, "", "scripts/shared/main.lua");
        Write(b, fx);
        Write("other", weather);
        ModCatalog Scan() => ModCatalog.Discover(dir);
        static bool Content(ModDefinition mod, ExecutionSide side) => side == Client && mod.MetaData.ContentOnly;
        var partial = Scan();
        Check(partial.Resolve(Server, ["fire"]).Single().Definition.MetaData.Id == "fire");
        Reject(() => partial.Resolve(Client, ["fire.fx"]), "main.js");
        Write(b, "", "scripts/client/main.js");
        Reject(() => Scan().Resolve(Client, ["fire.fx"]), "fire.fx -> fire.media");
        Write("media", media);
        var catalog = Scan();
        Reject(() => catalog.Resolve(Client, ["fire.fx"]), "confirmed content");
        var result = catalog.Resolve(Client, ["fire.fx"], Content);
        Check(result.Select(m => m.Definition.MetaData.Id).SequenceEqual(["fire", "fire.media", "fire.fx"]));
        Check(result.Last().DirectDependencies.SetEquals(["fire", "fire.media"]));
        Reject(() => catalog.Resolve(Client, ["fire.fx", "weather"], Content), "fire.fx -> weather -> fire.fx");
        Reject(() => catalog.Resolve(Client, ["fire.fx"], Content, new HashSet<string>{"fire"}), "disabled");
        foreach (var v in new[]{"1.1.9", "2.0.0"})
        {
            Write(a, fire.Replace("1.2.0", v));
            Reject(() => Scan().Resolve(Client, ["fire.fx"], Content), $"found {v}");
        }
        Write(a, media);
        Reject(() => Scan(), "Duplicate mod");
        Write(a, fire.Replace("main.lua", "../escape.lua"));
        Reject(() => Scan(), "entryPoints.shared");
        Write(a, fire.Replace("\"id\":", "\"id\":\"x\",\"id\":"));
        Reject(() => Scan(), "mod_info.json");
        Write(a, fire.Replace("apiVersion", "extra"));
        Reject(() => Scan(), "extra");
        if (!OperatingSystem.IsWindows())
        {
            Write(a, fire.Replace("main.lua", "link.lua"));
            File.CreateSymbolicLink(Path.Combine(dir,a,"scripts/shared/link.lua"), "../../mod_info.json");
            Reject(() => Scan().Resolve(Server,["fire"]), "Links");
        }
    }
    Console.WriteLine("ModCatalog: all checks passed (Client, Server, both directory orders).");
    await LuaChecks.Run(root.CreateSubdirectory("lua").FullName);
    await MixedChecks.Run(root.CreateSubdirectory("mixed").FullName);
    ServiceChecks.Run(root.CreateSubdirectory("services").FullName);
}
finally { root.Delete(recursive: true); }

static void Check(bool success)
{
    if (!success) throw new Exception("Unexpected catalog result");
}

static void Reject(Action action, string reason)
{
    try { action(); }
    catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.Ordinal)) { return; }
    throw new Exception($"Expected rejection: {reason}");
}
