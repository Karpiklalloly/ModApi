namespace ModApi.Core.Services;

public enum ServiceKind { Void, Scalar, String, Array, Struct, Enum }

public readonly struct ServiceValue
{
    public const int MaxItems = 4096;
    private readonly object? _data;
    public ServiceKind Kind { get; }
    public FieldValue Scalar { get; }
    public bool IsNull => Kind == ServiceKind.Void;
    public string Text => (string)_data!;
    public ServiceValue[] Items => (ServiceValue[])_data!;
    public IReadOnlyDictionary<string, ServiceValue> Fields => (IReadOnlyDictionary<string, ServiceValue>)_data!;
    private ServiceValue(ServiceKind kind, object? data, FieldValue scalar = default) => (Kind, _data, Scalar) = (kind, data, scalar);
    public static ServiceValue Null => default;
    public static ServiceValue From(FieldValue value) => new(ServiceKind.Scalar, null, value);
    public static ServiceValue From(string value) => new(ServiceKind.String, value ?? throw new ArgumentNullException(nameof(value)));
    public static ServiceValue From(ServiceValue[] items) => items.Length <= MaxItems ? new(ServiceKind.Array, items) : throw new InvalidDataException("Array too large.");
    public static ServiceValue From(IReadOnlyDictionary<string, ServiceValue> fields) => fields.Count <= MaxItems ? new(ServiceKind.Struct, fields) : throw new InvalidDataException("Record too large.");

    public ServiceValue MergeDefaults(ServiceValue defaults)
    {
        if (Kind != ServiceKind.Struct || defaults.Kind != ServiceKind.Struct) return this;
        var merged = new Dictionary<string, ServiceValue>(defaults.Fields, StringComparer.Ordinal);
        foreach (var (key, value) in Fields)
            merged[key] = merged.TryGetValue(key, out var initial) ? value.MergeDefaults(initial) : value;
        return From(merged);
    }
}
