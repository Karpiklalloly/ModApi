using System.Collections.Frozen;

namespace ModApi.Core;

public sealed class ModCatalog
{
    public FrozenDictionary<string, ModDefinition> Mods { get; }

    private ModCatalog(Dictionary<string, ModDefinition> mods) => Mods = mods.ToFrozenDictionary(StringComparer.Ordinal);

    public static ModCatalog Discover(string modsDirectory, int maxManifestBytes = 1024 * 1024)
    {
        var mods = new Dictionary<string, ModDefinition>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(modsDirectory).Order(StringComparer.Ordinal))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Linked mod directory: {directory}.");
            if (!File.Exists(Path.Combine(directory, "mod_info.json"))) continue;
            var mod = ModDefinition.Load(directory, maxManifestBytes);
            var id = mod.MetaData.Id;
            if (!mods.TryAdd(id, mod))
                throw new InvalidDataException($"Duplicate mod '{id}': {mods[id].DirectoryPath}, {directory}.");
        }
        return new ModCatalog(mods);
    }

    public IReadOnlyList<ResolvedMod> Resolve(ExecutionSide side, IEnumerable<string> roots,
        Func<ModDefinition, ExecutionSide, bool>? contentAvailable = null, IReadOnlySet<string>? disabled = null)
    {
        if (!Enum.IsDefined(side)) throw new ArgumentOutOfRangeException(nameof(side));
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var root in roots.Order(StringComparer.Ordinal))
            if (parents.TryAdd(root, null)) queue.Enqueue(root);

        string Chain(string id)
        {
            var path = new Stack<string>();
            for (string? current = id; current != null; current = parents[current]) path.Push(current);
            return $"{side}: {string.Join(" -> ", path)}";
        }

        // Only required edges may select additional packages.
        while (queue.TryDequeue(out var id))
        {
            if (disabled?.Contains(id) == true) throw new InvalidDataException($"{Chain(id)}: disabled.");
            if (!Mods.TryGetValue(id, out var mod)) throw new InvalidDataException($"{Chain(id)}: missing package.");
            if (mod.MetaData.EntryPoints?.For(side).Any() != true && contentAvailable?.Invoke(mod, side) != true)
                throw new InvalidDataException($"{Chain(id)}: no scripts or confirmed content for this side.");
            try { mod.CheckEntries(side); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"{Chain(id)}: {ex.Message}", ex);
            }
            foreach (var dep in mod.MetaData.Dependencies?.For(side) ?? [])
                if (!dep.Optional && parents.TryAdd(dep.Id, id)) queue.Enqueue(dep.Id);
        }

        var edges = new Dictionary<string, FrozenSet<string>>();
        var dependents = parents.Keys.ToDictionary(id => id, _ => new List<string>());
        foreach (var id in parents.Keys)
        {
            var direct = new List<string>();
            foreach (var dep in Mods[id].MetaData.Dependencies?.For(side) ?? [])
            {
                if (!parents.ContainsKey(dep.Id)) continue;
                var version = Version.Parse(Mods[dep.Id].MetaData.Version);
                if (dep.MinVersion != null && version < Version.Parse(dep.MinVersion) ||
                    dep.MaxVersionExclusive != null && version >= Version.Parse(dep.MaxVersionExclusive))
                    throw new InvalidDataException($"{Chain(id)} -> {dep.Id}: expected [{dep.MinVersion ?? "0.0.0"}, {dep.MaxVersionExclusive ?? "∞"}), found {version}.");
                direct.Add(dep.Id);
                dependents[dep.Id].Add(id);
            }
            edges.Add(id, direct.ToFrozenSet(StringComparer.Ordinal));
        }

        var remaining = edges.ToDictionary(p => p.Key, p => p.Value.Count);
        var ready = new PriorityQueue<string, string>(StringComparer.Ordinal);
        foreach (var (id, count) in remaining)
            if (count == 0) ready.Enqueue(id, id);
        var result = new List<ResolvedMod>();
        while (ready.TryDequeue(out var next, out _))
        {
            result.Add(new ResolvedMod(Mods[next], edges[next]));
            foreach (var dependent in dependents[next])
                if (--remaining[dependent] == 0) ready.Enqueue(dependent, dependent);
        }
        if (result.Count == remaining.Count) return result;

        // Each unresolved node still has an unresolved dependency. Follow until a node repeats.
        var path = new List<string>();
        var seen = new HashSet<string>();
        var node = remaining.First(p => p.Value > 0).Key;
        while (seen.Add(node))
        {
            path.Add(node);
            node = edges[node].Where(target => remaining[target] > 0).Min(StringComparer.Ordinal)!;
        }
        throw new InvalidDataException($"{side}: cycle: {string.Join(" -> ", path.Skip(path.IndexOf(node)).Append(node))}.");
    }
}
