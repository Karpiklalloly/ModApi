using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Lua;
using ModApi.Core;
using ModApi.Core.Services;

namespace ModApi.Lua;

internal sealed class LuaTypes(string modId)
{
    private static readonly Dictionary<string, FieldKind> Scalars = Enum.GetValues<FieldKind>()
        .Where(k => k != FieldKind.Struct).ToDictionary(k => k.ToString().ToLowerInvariant());
    private readonly Dictionary<LuaTable, FieldType> _named = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _names = [];
    private bool _sealed;

    // Only this VM's original table is a capability. A copied table is never a reference.
    private sealed record Box(FieldValue Value);
    private readonly ConditionalWeakTable<LuaTable, Box> _values = new();
    private readonly LuaTable _opaque = new() { ["__newindex"] = ReadOnly() };
    private static LuaFunction ReadOnly() => new((_, _) => throw new InvalidOperationException("Readonly value."));

    public LuaTable Declarations()
    {
        var types = new LuaTable
        {
            ["int64"] = new LuaFunction((ctx, _) => new(ctx.Return(Wrap(FieldValue.FromInt64(
                long.Parse(DecimalText(ctx.GetArgument(0), true), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)))))),
            ["uint64"] = new LuaFunction((ctx, _) => new(ctx.Return(Wrap(FieldValue.FromUInt64(
                ulong.Parse(DecimalText(ctx.GetArgument(0), false), NumberStyles.None, CultureInfo.InvariantCulture)))))),
            ["enum"] = new LuaFunction((ctx, _) => new(ctx.Return(DeclareEnum(
                Id(ctx.GetArgument<string>(0)), ctx.GetArgument<string>(1), ctx.GetArgument<LuaTable>(2))))),
            ["struct"] = new LuaFunction((ctx, _) =>
            {
                var type = FieldType.Struct(Id(ctx.GetArgument<string>(0)), Fields(ctx.GetArgument<LuaTable>(1)));
                var token = new LuaTable();
                _named.Add(token, type);
                return new(ctx.Return(token));
            }),
            // Returning nil for a typo would silently omit the field from a Lua table.
            Metatable = new LuaTable { ["__index"] = new LuaFunction((ctx, _) =>
                throw new InvalidDataException($"Unsupported field type: {ctx.GetArgument<string>(1)}.")) }
        };
        foreach (var name in Scalars.Keys) types[name] = name;
        return types;
    }

    private static string DecimalText(LuaValue value, bool signed)
    {
        if (value.Type != LuaValueType.String) throw new InvalidDataException("Expected a decimal string.");
        var text = value.Read<string>();
        var digits = signed && text.StartsWith('-') ? text.AsSpan(1) : text.AsSpan();
        if (digits.IsEmpty || digits.ContainsAnyExceptInRange('0', '9')) throw new InvalidDataException("Invalid decimal string.");
        return text;
    }

    public void Seal() => _sealed = true;

    private string Id(string name)
    {
        if (_sealed || string.IsNullOrWhiteSpace(name) || name.Contains(':') || !_names.Add(name))
            throw new InvalidDataException($"Invalid, late or duplicate type: {name}.");
        return $"{modId}:{name}";
    }

    private LuaTable DeclareEnum(string id, string underlying, LuaTable members)
    {
        if (!Scalars.TryGetValue(underlying, out var kind) || kind is not (FieldKind.I8 or FieldKind.U8 or
            FieldKind.I16 or FieldKind.U16 or FieldKind.I32 or FieldKind.U32 or FieldKind.I64 or FieldKind.U64))
            throw new InvalidDataException($"Expected an integer base for {id}.");
        var constants = new LuaTable();
        var values = ImmutableDictionary.CreateBuilder<string, Int128>();
        foreach (var pair in members)
        {
            var name = FieldName(pair.Key);
            var value = Unwrap(pair.Value);
            Int128 number = kind switch
            {
                FieldKind.I64 when value.Kind == kind => value.Signed,
                FieldKind.U64 when value.Kind == kind => value.Unsigned,
                FieldKind.I64 or FieldKind.U64 => throw new InvalidDataException("Use types.int64 or types.uint64."),
                _ when pair.Value.Type == LuaValueType.Number && double.IsInteger(value.Number) => checked((long)value.Number),
                _ => throw new InvalidDataException($"Invalid enum value: {id}.{name}.")
            };
            values.Add(name, number);
            constants[name] = pair.Value;
        }
        if (values.Count == 0) throw new InvalidDataException($"Empty enum: {id}.");
        var token = new LuaTable { Metatable = new LuaTable { ["__index"] = constants, ["__newindex"] = ReadOnly() } };
        _named.Add(token, FieldType.Enum(id, kind, values.ToImmutable()));
        return token;
    }

    public static string FieldName(LuaValue key)
    {
        if (key.Type != LuaValueType.String) throw new InvalidDataException("Expected a field name.");
        var name = key.Read<string>();
        if (string.IsNullOrWhiteSpace(name) || name.Contains('.')) throw new InvalidDataException($"Invalid field: {name}.");
        return name;
    }

    public ImmutableDictionary<string, FieldType> Fields(LuaTable table)
    {
        var fields = ImmutableDictionary.CreateBuilder<string, FieldType>();
        foreach (var pair in table)
        {
            var name = FieldName(pair.Key);
            fields.Add(name, pair.Value.Type switch
            {
                LuaValueType.String when Scalars.TryGetValue(pair.Value.Read<string>(), out var kind) => FieldType.Scalar(kind),
                LuaValueType.Table when _named.TryGetValue(pair.Value.Read<LuaTable>(), out var type) => type,
                _ => throw new InvalidDataException($"Unknown type of field {name}.")
            });
        }
        if (fields.Count == 0) throw new InvalidDataException("Empty field list.");
        return fields.ToImmutable();
    }

    public LuaValue Wrap(FieldValue value)
    {
        if (value.Kind == FieldKind.Bool) return value.Boolean;
        if (value.Kind is not (FieldKind.I64 or FieldKind.U64 or FieldKind.Entity or FieldKind.Asset)) return value.Number;
        var token = new LuaTable { Metatable = _opaque };
        _values.Add(token, new Box(value));
        return token;
    }

    public FieldValue Unwrap(LuaValue value) => value.Type switch
    {
        LuaValueType.Boolean => FieldValue.FromBool(value.Read<bool>()),
        LuaValueType.Number when double.IsFinite(value.Read<double>()) => FieldValue.FromNumber(value.Read<double>()),
        LuaValueType.Table when _values.TryGetValue(value.Read<LuaTable>(), out var box) => box.Value,
        _ => throw new InvalidDataException("Expected a scalar or an original reference.")
    };

    public readonly ConditionalWeakTable<LuaTable, Func<string, LuaValue>> Proxies = new();

    public ServiceValue Copy(LuaValue value, ServiceType? type = null, int depth = 0, HashSet<LuaTable>? visited = null)
    {
        if (depth > 64) throw new InvalidDataException("Excessive nesting.");
        if (value.Type == LuaValueType.Nil) return ServiceValue.Null;
        if (value.Type == LuaValueType.String) return ServiceValue.From(value.Read<string>());
        if (value.Type != LuaValueType.Table) return ServiceValue.From(Unwrap(value));
        var table = value.Read<LuaTable>();
        if (_values.TryGetValue(table, out var box))
        {
            if (type == null && box.Value.Kind is FieldKind.Entity or FieldKind.Asset)
                throw new InvalidDataException("Reference in mod.state.");
            return ServiceValue.From(box.Value);
        }
        if (type == null && !(visited ??= new(ReferenceEqualityComparer.Instance)).Add(table))
            throw new InvalidDataException("mod.state must be a tree.");
        if (type?.Kind == ServiceKind.Struct && Proxies.TryGetValue(table, out var get))
            return ServiceValue.From(type.Fields.ToDictionary(f => f.Name, f => Copy(get(f.Name), f.Type, depth + 1)));
        if (table.Metatable != null || _named.ContainsKey(table)) throw new InvalidDataException("Expected plain table.");
        int count = table.Count();
        if (count > ServiceValue.MaxItems) throw new InvalidDataException("Table too large.");
        if (type?.Kind == ServiceKind.Array || type == null && table.Any(p => p.Key.Type == LuaValueType.Number))
        {
            var items = new ServiceValue[count];
            for (int i = 0; i < count; i++)
            {
                var item = table[i + 1];
                if (item.Type == LuaValueType.Nil) throw new InvalidDataException("Expected dense array.");
                items[i] = Copy(item, type?.Element, depth + 1, visited);
            }
            return ServiceValue.From(items);
        }
        var record = new Dictionary<string, ServiceValue>(StringComparer.Ordinal);
        if (type?.Kind == ServiceKind.Struct)
        {
            foreach (var field in type.Fields) record.Add(field.Name, Copy(table[field.Name], field.Type, depth + 1));
            if (table.Any(p => !record.ContainsKey(FieldName(p.Key)))) throw new InvalidDataException("Unexpected struct member.");
        }
        else if (type == null)
        {
            foreach (var pair in table) record.Add(pair.Key.Read<string>(), Copy(pair.Value, null, depth + 1, visited));
        }
        else throw new InvalidDataException("Unexpected table.");
        return ServiceValue.From(record);
    }

    public LuaValue Restore(ServiceValue value)
    {
        if (value.IsNull) return LuaValue.Nil;
        if (value.Kind == ServiceKind.String) return value.Text;
        if (value.Kind == ServiceKind.Scalar) return Wrap(value.Scalar);
        var table = new LuaTable();
        if (value.Kind == ServiceKind.Array)
            for (int i = 0; i < value.Items.Length; i++) table[i + 1] = Restore(value.Items[i]);
        else foreach (var (name, field) in value.Fields) table[name] = Restore(field);
        return table;
    }

    public Dictionary<string, FieldValue> Payload(LuaTable root)
    {
        var result = new Dictionary<string, FieldValue>(StringComparer.Ordinal);
        void Visit(LuaTable table, string prefix, int depth)
        {
            if (depth > 64 || table.Metatable != null || !table.Any()) throw new InvalidDataException("Invalid payload structure.");
            foreach (var pair in table)
            {
                var path = prefix + FieldName(pair.Key);
                if (pair.Value.Type == LuaValueType.Table && !_values.TryGetValue(pair.Value.Read<LuaTable>(), out _))
                    Visit(pair.Value.Read<LuaTable>(), path + ".", depth + 1);
                else result.Add(path, Unwrap(pair.Value));
            }
        }
        Visit(root, "", 0);
        return result;
    }
}
