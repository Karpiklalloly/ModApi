using System.Collections.Frozen;
using System.Collections.Immutable;
using ModApi.Core.Services;

namespace ModApi.Core;

public sealed partial class ModSession : IDisposable
{
    private Dictionary<string, IScriptRuntime> _instances = new();
    private Dictionary<string, ImmutableArray<ScriptSource>> _sources = new(StringComparer.Ordinal);
    private readonly ReaderWriterLockSlim _barrier = new();
    private readonly ExecutionSide _side;
    private readonly IReadOnlyList<ResolvedMod> _selection;
    private readonly Dictionary<string, IScriptLoader> _backends;
    private readonly Dictionary<string, ScriptService> _services;
    private readonly Func<string, string?>? _assetKind;
    private bool _disposed;
    public FrozenDictionary<string, ScriptSystem> Systems { get; private set; } = FrozenDictionary<string, ScriptSystem>.Empty;
    public IEnumerable<ScriptComponent> Components => _instances.Values.SelectMany(runtime => runtime.Components);
    private ModSession(ExecutionSide side, IReadOnlyList<ResolvedMod> selection, Dictionary<string, IScriptLoader> backends,
        IEnumerable<ScriptService>? services, Func<string, string?>? assetKind)
    {
        _side = side;
        _selection = selection;
        _backends = backends;
        _services = (services ?? []).ToDictionary(s => s.Name, StringComparer.Ordinal);
        _assetKind = assetKind;
    }

    public static async ValueTask<ModSession> PrepareAsync(ModCatalog catalog, ExecutionSide side,
        IEnumerable<string> roots, IEnumerable<IScriptLoader> loaders,
        Func<ModDefinition, ExecutionSide, bool>? contentAvailable = null,
        IReadOnlySet<string>? disabled = null, CancellationToken cancellationToken = default,
        IEnumerable<ScriptService>? services = null, Func<string, string?>? assetKind = null,
        IReadOnlyDictionary<string, ServiceValue>? initialState = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backends = loaders.ToDictionary(l => l.Language, StringComparer.Ordinal);
        var selection = catalog.Resolve(side, roots, contentAvailable, disabled);
        return await LoadAsync(side, selection, backends, services, assetKind, null, cancellationToken, initialState);
    }

    /// <summary>Entry points used by the current VM, in execution order. Never reads pending disk edits.</summary>
    public ImmutableArray<ScriptSource> GetAcceptedSources(string modId)
    {
        _barrier.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _sources[modId];
        }
        finally { _barrier.ExitReadLock(); }
    }

    public IReadOnlyDictionary<string, ServiceValue> CaptureState()
    {
        _barrier.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _instances.ToDictionary(p => p.Key, p => p.Value.CaptureState(), StringComparer.Ordinal);
        }
        finally { _barrier.ExitWriteLock(); }
    }

    // A save restores state, not pending code edits. Use only the last accepted entry snapshots.
    public ValueTask<ModSession> PrepareRestoreAsync(IReadOnlyDictionary<string, ServiceValue> state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        Dictionary<string, ImmutableArray<ScriptSource>> sources;
        _barrier.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            sources = _sources;
        }
        finally { _barrier.ExitReadLock(); }
        return LoadAsync(_side, _selection, _backends, _services.Values, _assetKind, null,
            cancellationToken, state, sources);
    }

    // The host pauses ticks until it either swaps sessions or discards the candidate.
    // Code reload keeps the resolved package set, entry points and component layouts.
    public ValueTask<ModSession> PrepareReplacementAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = new Dictionary<string, (ServiceValue State, ScriptComponent[] Components)>();
        _barrier.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var (id, runtime) in _instances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                snapshot.Add(id, (runtime.CaptureState(), runtime.Components.ToArray()));
            }
        }
        finally { _barrier.ExitWriteLock(); }
        return LoadAsync(_side, _selection, _backends, _services.Values, _assetKind, snapshot, cancellationToken);
    }

    private static async ValueTask<ModSession> LoadAsync(ExecutionSide side, IReadOnlyList<ResolvedMod> selection,
        Dictionary<string, IScriptLoader> backends, IEnumerable<ScriptService>? services, Func<string, string?>? assetKind,
        Dictionary<string, (ServiceValue State, ScriptComponent[] Components)>? snapshot, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, ServiceValue>? initialState = null,
        Dictionary<string, ImmutableArray<ScriptSource>>? acceptedSources = null)
    {
        if (selection.Count > 256) throw new InvalidDataException("Mod selection exceeds 256 packages.");
        int remaining = 64 * 1024 * 1024;
        var scripts = new List<(string Id, IScriptLoader Loader, ImmutableArray<ScriptSource> Entries)>();
        foreach (var resolved in selection)
        {
            var mod = resolved.Definition;
            var meta = mod.MetaData;
            if (meta.EntryPoints?.For(side).Any() != true) continue;
            if (!backends.TryGetValue(meta.Language!, out var loader))
                throw new InvalidDataException($"{side}: {meta.Id}: missing backend for {meta.Language}.");
            if (acceptedSources != null)
            {
                scripts.Add((meta.Id, loader, acceptedSources[meta.Id]));
                continue;
            }
            var entries = ImmutableArray.CreateBuilder<ScriptSource>();
            int package = ModDefinition.MaxScriptBytes;
            foreach (var path in meta.EntryPoints.For(side))
            {
                var (entry, size) = await mod.ReadEntryAsync(side, path, Math.Min(remaining, package), cancellationToken);
                remaining -= size;
                package -= size;
                entries.Add(entry);
            }
            // Reject edits between observations before executing any top-level code.
            foreach (var entry in entries)
                if (entry != await mod.ReadEntryAsync(side, entry.Path, cancellationToken))
                    throw new InvalidDataException($"{meta.Id}: {entry.Path} changed during capture.");
            scripts.Add((meta.Id, loader, entries.ToImmutable()));
        }

        if (initialState != null && !scripts.Select(s => s.Id).ToHashSet(StringComparer.Ordinal).SetEquals(initialState.Keys))
            throw new InvalidDataException("Saved state does not match the selected script set.");
        var session = new ModSession(side, selection, backends, services, assetKind);
        try
        {
            foreach (var (id, loader, entries) in scripts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var runtime = snapshot == null && initialState == null
                    ? await loader.PrepareAsync(id, side, entries, cancellationToken)
                    : await loader.PrepareAsync(id, side, entries, cancellationToken, snapshot != null ? snapshot[id].State : initialState![id]);
                session._instances.Add(id, runtime);
                session._sources.Add(id, entries);
                if (snapshot == null && initialState == null) continue;
                if (snapshot != null && !SameSchemas(snapshot[id].Components, runtime.Components))
                    throw new InvalidDataException($"{id}: component or event schema changed.");
                runtime.CaptureState();
            }
            session.Systems = session.ValidateBindings(session._instances);
            cancellationToken.ThrowIfCancellationRequested();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private FrozenDictionary<string, ScriptSystem> ValidateBindings(Dictionary<string, IScriptRuntime> instances)
    {
        var systems = new Dictionary<string, ScriptSystem>();
        var schemas = instances.Values.SelectMany(r => r.Components).ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var schema in schemas.Values)
            if (schema.Fields.IsEmpty || schema.Fields.Keys.Any(FieldType.InvalidName))
                throw new InvalidDataException($"Invalid fields in {schema.Id}.");
        foreach (var resolved in _selection)
        {
            var owner = resolved.Definition.MetaData.Id;
            if (!instances.TryGetValue(owner, out var runtime)) continue;
            if (ReferenceEquals(instances, _instances) || !ReferenceEquals(_instances[owner], runtime))
                runtime.Bindings.Bind(resolved, _side, runtime.Systems, _services, _assetKind);
            foreach (var system in runtime.Systems)
            {
                systems.Add($"{owner}:{system.Name}", system);
                foreach (var target in system.After)
                {
                    var source = target.Split(':', 2)[0];
                    if (source != owner && !resolved.DirectDependencies.Contains(source))
                        throw new InvalidDataException($"{owner}:{system.Name}: missing dependency for after {target}.");
                }
                foreach (var query in system.Queries)
                {
                    var seen = new HashSet<string>();
                    foreach (var id in query.Columns.Select(c => c.Id).Concat(query.With).Concat(query.Without))
                    {
                        if (!seen.Add(id)) throw new InvalidDataException($"{owner}:{system.Name}: duplicate {id}");
                        Check(id, false);
                    }
                }
                foreach (var id in system.Structural) Check(id, false);
                foreach (var id in system.Events.Concat(system.Emit)) Check(id, true);

                void Check(string id, bool isEvent)
                {
                    if (!schemas.TryGetValue(id, out var schema))
                    {
                        if (isEvent) throw new InvalidDataException($"{owner}:{system.Name}: unknown event {id}");
                        return; // Native component IDs are resolved by the host.
                    }
                    var source = id[..id.IndexOf(':')];
                    if (source != owner && !resolved.DirectDependencies.Contains(source))
                        throw new InvalidDataException($"{owner}:{system.Name}: missing direct dependency on {source} for {id}");
                    if (schema.IsEvent != isEvent) throw new InvalidDataException($"{owner}:{system.Name}: wrong schema kind for {id}");
                }
            }
        }
        ValidateOrder(systems);
        return systems.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public void Execute(string systemId, double dt, IEcsCall? ecs = null)
    {
        _barrier.EnterWriteLock();
        try { Invoke(systemId, dt, ecs); }
        finally { _barrier.ExitWriteLock(); }
    }

    // Only for a host scheduler enforcing component, service and structural conflicts.
    // The host must also exclude graph replacement for the entire scheduler tick.
    public void ExecuteScheduled(FrozenDictionary<string, ScriptSystem> revision, string systemId, double dt, IEcsCall ecs)
    {
        _barrier.EnterReadLock();
        try
        {
            if (!ReferenceEquals(revision, Systems)) throw new InvalidOperationException("Inactive scheduler revision.");
            Invoke(systemId, dt, ecs);
        }
        finally { _barrier.ExitReadLock(); }
    }

    private void Invoke(string systemId, double dt, IEcsCall? ecs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var system = Systems[systemId];
        var runtime = _instances[systemId[..systemId.IndexOf(':')]];
        lock (runtime) runtime.Execute(system.Name, dt, ecs);
    }

    public void Dispose()
    {
        _barrier.EnterWriteLock();
        try
        {
            if (_disposed) return;
            _disposed = true;
            var errors = Release(_instances.Values.Reverse());
            _instances.Clear();
            if (errors != null) throw errors;
        }
        finally { _barrier.ExitWriteLock(); }
    }
}
