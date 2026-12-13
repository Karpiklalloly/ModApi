namespace ModApi.Core;

// Transport values, not schema widths: small numeric fields travel as F64, never I64/U64.
public readonly record struct FieldValue
{
    private readonly ulong _bits;
    public FieldKind Kind { get; }
    private FieldValue(FieldKind kind, ulong bits) => (Kind, _bits) = (kind, bits);
    public double Number => Kind == FieldKind.F64 ? BitConverter.UInt64BitsToDouble(_bits) : throw WrongType();
    public bool Boolean => Kind == FieldKind.Bool ? _bits != 0 : throw WrongType();
    public long Signed => Kind switch
    {
        FieldKind.I64 => unchecked((long)_bits),
        FieldKind.U64 => checked((long)_bits),
        _ => throw WrongType()
    };
    public ulong Unsigned => Kind switch
    {
        FieldKind.I64 => checked((ulong)Signed),
        FieldKind.U64 => _bits,
        _ => throw WrongType()
    };
    private bool Symbolic { get; init; }
    internal static FieldValue Asset(int index) => new(FieldKind.Asset, (ulong)index) { Symbolic = true };
    internal int AssetIndex => Symbolic ? (int)_bits : throw new InvalidDataException("Expected assets.ref().");
    public ulong Token => !Symbolic && Kind is FieldKind.Entity or FieldKind.Asset ? _bits : throw WrongType();
    public static FieldValue FromNumber(double value) => double.IsFinite(value)
        ? new(FieldKind.F64, BitConverter.DoubleToUInt64Bits(value)) : throw new InvalidDataException("Expected a finite number.");
    public static FieldValue FromBool(bool value) => new(FieldKind.Bool, value ? 1UL : 0UL);
    public static FieldValue FromInt64(long value) => new(FieldKind.I64, unchecked((ulong)value));
    public static FieldValue FromUInt64(ulong value) => new(FieldKind.U64, value);
    public static FieldValue Reference(FieldKind kind, ulong token) => kind is FieldKind.Entity or FieldKind.Asset
        ? new(kind, token) : throw new ArgumentException("Expected a reference kind.", nameof(kind));
    private InvalidDataException WrongType() => new($"Incompatible field value: {Kind}.");
}
