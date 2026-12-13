using System.Collections.Immutable;

namespace ModApi.Core.Services;

public sealed record ServiceType
{
    private ServiceType(ServiceKind kind) => Kind = kind;
    public ServiceKind Kind { get; }
    public FieldType? Field { get; private init; }
    public FieldKind ScalarKind => Field?.Kind ?? throw new InvalidOperationException("Not a scalar.");
    public string? Name { get; private init; }
    public bool Nullable { get; private init; }
    public ServiceType? Element { get; private init; }
    public ImmutableArray<ServiceParameter> Fields { get; private init; } = [];
    public static ServiceType Void { get; } = new(ServiceKind.Void);
    public static ServiceType String { get; } = new(ServiceKind.String);
    public static ServiceType Scalar(FieldKind kind) => new(ServiceKind.Scalar) { Field = FieldType.Scalar(kind) };
    public static ServiceType Asset(string kind) => Scalar(FieldKind.Asset) with { Name = kind };
    public static ServiceType Array(ServiceType element) => new(ServiceKind.Array) { Element = element };
    public static ServiceType Struct(string name, ImmutableArray<ServiceParameter> fields) => new(ServiceKind.Struct) { Name = name, Fields = fields };
    public static ServiceType Enum(string name, FieldKind kind, ImmutableDictionary<string, Int128> values) =>
        new(ServiceKind.Enum) { Name = name, Field = FieldType.Enum(name, kind, values) };
    public ServiceType AsNullable() => this with { Nullable = true };

    internal void Validate(ServiceValue value, ServiceCall call, string path)
    {
        if (value.IsNull && (Nullable || Kind == ServiceKind.Void)) return;
        if (value.Kind != (Kind == ServiceKind.Enum ? ServiceKind.Scalar : Kind))
            throw new InvalidDataException($"{path}: expected {Kind}, got {value.Kind}.");
        switch (Kind)
        {
            case ServiceKind.Scalar or ServiceKind.Enum:
                Field!.Validate(value.Scalar);
                if (ScalarKind == FieldKind.Asset && call.Asset(value).Kind != Name)
                    throw new InvalidDataException($"{path}: expected {Name}, got {call.Asset(value).Kind}.");
                if (ScalarKind == FieldKind.Entity) _ = call.Entity(value);
                break;
            case ServiceKind.Array:
                foreach (var item in value.Items) Element!.Validate(item, call, path);
                break;
            case ServiceKind.Struct:
                if (value.Fields.Count != Fields.Length) throw new InvalidDataException($"{path}: invalid struct.");
                foreach (var field in Fields) field.Type.Validate(value.Fields[field.Name], call, path);
                break;
        }
    }
}
