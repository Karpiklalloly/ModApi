namespace ModApi.Core.Services;

public sealed class ScriptBindings
{
    private readonly List<string> _keys = [];
    private readonly Dictionary<string, BoundMethod[]> _methods = new();
    private bool _bound;

    public FieldValue Asset(string key)
    {
        if (_bound) throw new InvalidOperationException("assets.ref is a declaration.");
        _keys.Add(key);
        return FieldValue.Asset(_keys.Count - 1);
    }

    public IReadOnlyList<BoundMethod> Methods(string system) => _methods.GetValueOrDefault(system) ?? [];

    internal void Bind(ResolvedMod mod, ExecutionSide side, IReadOnlyList<ScriptSystem> systems,
        IReadOnlyDictionary<string, ScriptService> services, Func<string, string?>? assetKind)
    {
        _bound = true;
        var owner = mod.Definition.MetaData.Id;
        var assets = new AssetRef[_keys.Count];
        for (int i = 0; i < _keys.Count; i++)
        {
            var key = _keys[i];
            int colon = key.IndexOf(':');
            var source = colon < 0 ? owner : key[..colon];
            var path = key[(colon + 1)..];
            if (source != owner && !mod.DirectDependencies.Contains(source) || path.Contains(':') || path.Contains('\\') ||
                path.Any(char.IsControl) || path.Split('/').Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
                throw new InvalidDataException($"{owner}: invalid asset key or missing direct dependency: {key}");
            var full = $"{source}:{path}";
            var kind = assetKind?.Invoke(full);
            if (string.IsNullOrWhiteSpace(kind)) throw new InvalidDataException($"{owner}: unknown asset {full}");
            assets[i] = new(full, kind);
        }
        foreach (var system in systems)
        {
            if (system.Services.IsEmpty) continue;
            var methods = new List<BoundMethod>();
            var names = new HashSet<string>();
            foreach (var name in system.Services)
            {
                if (!names.Add(name) || !services.TryGetValue(name, out var service) || service.Side != side || service.Phase != system.Phase)
                    throw new InvalidDataException($"{owner}:{system.Name}: unavailable or duplicate service {name} ({side}/{system.Phase}).");
                foreach (var method in service.Methods) methods.Add(new BoundMethod(service, method, assets));
            }
            _methods.Add(system.Name, methods.ToArray());
        }
    }
}

public sealed class BoundMethod
{
    private readonly ScriptService _service;
    private readonly ServiceMethod _method;
    private readonly AssetRef[] _assets;
    internal BoundMethod(ScriptService service, ServiceMethod method, AssetRef[] assets) =>
        (_service, _method, _assets) = (service, method, assets);
    public string Service => _service.Name;
    public string Name => _method.Name;

    public System.Collections.Immutable.ImmutableArray<ServiceParameter> Parameters => _method.Parameters;
    public ServiceType Result => _method.Result;
    public ServiceValue Invoke(ReadOnlySpan<ServiceValue> args)
    {
        if (_service.ThreadId is int owner && Environment.CurrentManagedThreadId != owner) throw new InvalidOperationException($"Wrong thread for {Service}.{Name}.");
        if (args.Length > Parameters.Length || args.Length < Parameters.Length && !Parameters[args.Length].Optional)
            throw new InvalidDataException($"{Service}.{Name}: invalid argument count.");
        var call = new ServiceCall(args, _assets, _service.IsAlive);
        for (int i = 0; i < args.Length; i++) Parameters[i].Type.Validate(args[i], call, Parameters[i].Name);
        var result = _method.Invoke(call);
        Result.Validate(result, call, Name);
        return result;
    }
}
