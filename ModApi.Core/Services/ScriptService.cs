using System.Collections.Immutable;

namespace ModApi.Core.Services;

[AttributeUsage(AttributeTargets.Interface)]
public sealed class ModApiAttribute(string name) : Attribute { public string Name => name; }
[AttributeUsage(AttributeTargets.Method)]
public sealed class ModIgnoreAttribute : Attribute;
[AttributeUsage(AttributeTargets.Method)]
public sealed class ModNameAttribute(string name) : Attribute { public string Name => name; }
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.ReturnValue | AttributeTargets.Field)]
public sealed class AssetKindAttribute(string kind) : Attribute { public string Kind => kind; }

public readonly record struct AssetRef(string Key, string Kind);
public readonly record struct EntityRef(ulong Token);
public sealed record ScriptService(string Name, ImmutableArray<ServiceMethod> Methods)
{
    public ExecutionSide Side { get; init; } = ExecutionSide.Client;
    public string Phase { get; init; } = "Presentation";
    /// <summary>Defaults to the registering thread. Set null only for thread-safe callbacks and entity validators.</summary>
    public int? ThreadId { get; init; } = Environment.CurrentManagedThreadId;
    public Func<EntityRef, bool>? IsAlive { get; init; }
}
public sealed record ServiceParameter(string Name, ServiceType Type, bool Optional = false);
public sealed record ServiceMethod(string Name, ImmutableArray<ServiceParameter> Parameters, ServiceType Result, Func<ServiceCall, ServiceValue> Invoke);

public readonly ref struct ServiceCall
{
    private readonly ReadOnlySpan<ServiceValue> _args;
    private readonly AssetRef[] _assets;
    private readonly Func<EntityRef, bool>? _isAlive;
    internal ServiceCall(ReadOnlySpan<ServiceValue> args, AssetRef[] assets, Func<EntityRef, bool>? isAlive)
    {
        _args = args;
        _assets = assets;
        _isAlive = isAlive;
    }
    public int Count => _args.Length;
    public ServiceValue this[int index] => _args[index];
    public AssetRef Asset(ServiceValue value) => _assets[value.Scalar.AssetIndex];
    public ServiceValue ReturnAsset(AssetRef asset)
    {
        int index = Array.IndexOf(_assets, asset);
        if (index < 0) throw new InvalidDataException("Undeclared asset.");
        return ServiceValue.From(FieldValue.Asset(index));
    }
    public EntityRef Entity(ServiceValue value)
    {
        var entity = new EntityRef(value.Scalar.Token);
        return _isAlive?.Invoke(entity) == true ? entity : throw new InvalidDataException("Expired entity.");
    }
    public ServiceValue ReturnEntity(EntityRef entity) => ServiceValue.From(FieldValue.Reference(FieldKind.Entity, entity.Token));
}
