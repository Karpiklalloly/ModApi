using System.Collections.Immutable;

namespace ModApi.Core;

public sealed class FieldType
{
    public FieldKind Kind { get; }
    public string? Id { get; private init; }
    public ImmutableDictionary<string, FieldType> Fields { get; private init; } = ImmutableDictionary<string, FieldType>.Empty;
    public ImmutableDictionary<string, Int128> Values { get; private init; } = ImmutableDictionary<string, Int128>.Empty;
    private FieldType(FieldKind kind) => Kind = kind;
    private static readonly FieldType[] Scalars = System.Enum.GetValues<FieldKind>().Select(k => new FieldType(k)).ToArray();
    public static FieldType NativeStruct => Scalars[(int)FieldKind.Struct];
    public static FieldType Scalar(FieldKind kind) => kind is >= FieldKind.Bool and < FieldKind.Struct ? Scalars[(int)kind] : throw new ArgumentException(nameof(kind));

    public static FieldType Struct(string id, ImmutableDictionary<string, FieldType> fields)
    {
        if (string.IsNullOrWhiteSpace(id) || fields.IsEmpty || fields.Keys.Any(InvalidName))
            throw new InvalidDataException($"Invalid struct {id}.");
        return new(FieldKind.Struct) { Id = id, Fields = fields };
    }

    public static FieldType Enum(string id, FieldKind kind, ImmutableDictionary<string, Int128> values)
    {
        if (string.IsNullOrWhiteSpace(id) || kind is < FieldKind.I8 or > FieldKind.U64 || values.IsEmpty ||
            values.Keys.Any(InvalidName) || values.Values.Distinct().Count() != values.Count)
            throw new InvalidDataException($"Invalid enum {id}.");
        foreach (var value in values.Values)
            Scalar(kind).Validate(kind switch
            {
                FieldKind.I64 => FieldValue.FromInt64(checked((long)value)),
                FieldKind.U64 => FieldValue.FromUInt64(checked((ulong)value)),
                _ => FieldValue.FromNumber((double)value)
            });
        return new(kind) { Id = id, Values = values };
    }

    internal static bool InvalidName(string name) => string.IsNullOrWhiteSpace(name) || name.Contains('.');

    public void Validate(FieldValue value)
    {
        if (Kind is FieldKind.Asset or FieldKind.Entity or FieldKind.Bool)
        {
            if (value.Kind != Kind) throw new InvalidDataException($"Expected {Kind}.");
            return;
        }
        if (Kind is FieldKind.I64 or FieldKind.U64)
        {
            Int128 integer = Kind == FieldKind.I64 ? value.Signed : value.Unsigned;
            if (!Values.IsEmpty && !Values.ContainsValue(integer)) throw new InvalidDataException($"Unknown {Id} value.");
            return;
        }
        double n = value.Number;
        if (Kind == FieldKind.F64 || Kind == FieldKind.F32 && float.IsFinite((float)n)) return;
        bool fits = Kind switch
        {
            FieldKind.I8 => n is >= sbyte.MinValue and <= sbyte.MaxValue,
            FieldKind.U8 => n is >= 0 and <= byte.MaxValue,
            FieldKind.I16 => n is >= short.MinValue and <= short.MaxValue,
            FieldKind.U16 => n is >= 0 and <= ushort.MaxValue,
            FieldKind.I32 => n is >= int.MinValue and <= int.MaxValue,
            FieldKind.U32 => n is >= 0 and <= uint.MaxValue,
            _ => false
        };
        if (!fits || !double.IsInteger(n) || !Values.IsEmpty && !Values.ContainsValue((long)n))
            throw new InvalidDataException($"Invalid {Id ?? Kind.ToString()} value: {n}.");
    }
}
