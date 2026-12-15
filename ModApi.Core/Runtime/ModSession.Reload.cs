using System.Collections.Frozen;
using System.Collections.Immutable;
using ModApi.Core.Services;

namespace ModApi.Core;

public sealed partial class ModSession
{
    // Host calls this at a tick boundary, with complete entry snapshots for changed mods only.
    // A non-null result is a retirement error AFTER publication, not a rejected revision.
    public AggregateException? Reload<T>(IReadOnlyDictionary<string, ImmutableArray<ScriptSource>> changes,
        ref T graph, Func<FrozenDictionary<string, ScriptSystem>, T> buildGraph,
        CancellationToken cancellationToken = default) where T : class, IDisposable
    {
        _barrier.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var created = new List<IScriptRuntime>();
            T? prepared = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (changes.Count == 0) return null;
                var next = new Dictionary<string, IScriptRuntime>(_instances);
                var nextSources = new Dictionary<string, ImmutableArray<ScriptSource>>(_sources, StringComparer.Ordinal);
                var retired = new List<IDisposable>();
                foreach (var resolved in _selection)
                {
                    var meta = resolved.Definition.MetaData;
                    if (!changes.TryGetValue(meta.Id, out var sources)) continue;
                    if (!_instances.TryGetValue(meta.Id, out var old) || sources.IsDefault ||
                        !sources.Select(s => s.Path).SequenceEqual(meta.EntryPoints!.For(_side)))
                        throw new InvalidDataException($"{meta.Id}: reload cannot change entry points.");
                    cancellationToken.ThrowIfCancellationRequested();
                    var state = old.CaptureState();
                    var runtime = _backends[meta.Language!].PrepareAsync(meta.Id, _side, sources, cancellationToken, state)
                        .AsTask().GetAwaiter().GetResult();
                    created.Add(runtime);
                    if (!SameSchemas(old.Components, runtime.Components))
                        throw new InvalidDataException($"{meta.Id}: component or event schema changed.");
                    runtime.CaptureState(); // Reject non-transferable data introduced by the new initializer.
                    next[meta.Id] = runtime;
                    nextSources[meta.Id] = sources;
                    retired.Add(old);
                }
                if (created.Count != changes.Count) throw new InvalidDataException("Reload contains an unselected mod.");
                var systems = ValidateBindings(next);
                cancellationToken.ThrowIfCancellationRequested();
                prepared = buildGraph(systems) ?? throw new InvalidOperationException("Missing scheduler graph.");
                if (ReferenceEquals(graph, prepared))
                {
                    prepared = null;
                    throw new InvalidOperationException("Reload requires a separate candidate graph.");
                }
                retired.Add(graph);
                cancellationToken.ThrowIfCancellationRequested();
                _sources = nextSources;
                _instances = next;
                Systems = systems;
                graph = prepared;
                prepared = null;
                created.Clear();
                retired.Reverse();
                return Release(retired);
            }
            catch (Exception error)
            {
                var cleanup = Release(prepared == null ? created.AsEnumerable().Reverse() : created.Cast<IDisposable>().Append(prepared).Reverse());
                if (cleanup != null) throw new AggregateException(error, cleanup);
                throw;
            }
        }
        finally { _barrier.ExitWriteLock(); }
    }

    private static AggregateException? Release(IEnumerable<IDisposable> resources)
    {
        List<Exception>? errors = null;
        foreach (var resource in resources)
            try { resource.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        return errors == null ? null : new AggregateException(errors);
    }

    private static bool SameSchemas(IReadOnlyList<ScriptComponent> old, IReadOnlyList<ScriptComponent> next)
    {
        static bool Fields(ImmutableDictionary<string, FieldType> a, ImmutableDictionary<string, FieldType> b) =>
            a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var other) &&
                pair.Value.Kind == other.Kind && pair.Value.Id == other.Id && Fields(pair.Value.Fields, other.Fields) &&
                pair.Value.Values.Count == other.Values.Count && pair.Value.Values.All(v => other.Values.TryGetValue(v.Key, out var n) && v.Value == n));
        var byId = next.ToDictionary(c => c.Id);
        return old.Count == next.Count && old.All(c => byId.TryGetValue(c.Id, out var other) &&
            c.IsEvent == other.IsEvent && Fields(c.Fields, other.Fields));
    }

    private static void ValidateOrder(Dictionary<string, ScriptSystem> systems)
    {
        var done = new HashSet<string>();
        var active = new HashSet<string>();
        void Visit(string id)
        {
            if (done.Contains(id)) return;
            if (!active.Add(id)) throw new InvalidDataException($"Cycle in after at {id}.");
            var system = systems[id];
            foreach (var target in system.After)
            {
                if (!systems.TryGetValue(target, out var other) || other.Phase != system.Phase)
                    throw new InvalidDataException($"{id}: invalid after target {target}.");
                Visit(target);
            }
            active.Remove(id);
            done.Add(id);
        }
        foreach (var id in systems.Keys) Visit(id);
    }
}
