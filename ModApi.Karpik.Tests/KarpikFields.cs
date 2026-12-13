using System.Collections.Immutable;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;

internal sealed class KarpikFields(Func<FieldValue, bool> isLive)
{
    private readonly Dictionary<(string Component, string Path), FieldType> _types = new();

    public ComponentSchema Schema(ScriptComponent component)
    {
        SchemaField[] Expand(string prefix, ImmutableDictionary<string, FieldType> fields) =>
            fields.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
            {
                var path = prefix + p.Key;
                var type = p.Value;
                _types.Add((component.Id, path), type);
                if (type.Kind == FieldKind.Struct)
                    return new SchemaField(p.Key, SchemaValue.Struct(Expand(path + ".", type.Fields)));
                var kind = type.Kind is FieldKind.Entity or FieldKind.Asset ? SchemaScalarKind.U64
                    : Enum.Parse<SchemaScalarKind>(type.Kind.ToString());
                return new SchemaField(p.Key, type.Values.IsEmpty ? SchemaValue.Scalar(kind) : SchemaValue.Enum(kind));
            }).ToArray();
        return new ComponentSchema(component.Id, 1, Expand("", component.Fields));
    }

    public void BindNative(PreparedComponentHandle handle)
    {
        if (handle.ClrType == null) return;
        foreach (var field in handle.Fields.Span)
        {
            if (!Enum.TryParse<FieldKind>(field.Kind.ToString(), out var kind)) continue;
            _types.TryAdd((handle.ComponentId, field.Name), FieldType.Scalar(kind));
            for (int i = field.Name.IndexOf('.'); i >= 0; i = field.Name.IndexOf('.', i + 1))
                _types.TryAdd((handle.ComponentId, field.Name[..i]), FieldType.NativeStruct);
        }
    }

    public FieldType Type(PreparedComponentHandle handle, string path) => _types[(handle.ComponentId, path)];

    private void Validate(FieldType type, FieldValue value)
    {
        type.Validate(value);
        if (type.Kind is FieldKind.Entity or FieldKind.Asset && !isLive(value))
            throw new InvalidDataException($"Expired {type.Kind} reference.");
    }

    public FieldValue Read(PreparedComponentHandle handle, IComponentDataView view, int i)
    {
        var type = Type(handle, handle.Fields.Span[i].Name);
        var result = type.Kind switch
        {
            FieldKind.Bool => FieldValue.FromBool(view.Read<bool>(i)),
            FieldKind.I8 => FieldValue.FromNumber(view.Read<sbyte>(i)),
            FieldKind.U8 => FieldValue.FromNumber(view.Read<byte>(i)),
            FieldKind.I16 => FieldValue.FromNumber(view.Read<short>(i)),
            FieldKind.U16 => FieldValue.FromNumber(view.Read<ushort>(i)),
            FieldKind.I32 => FieldValue.FromNumber(view.Read<int>(i)),
            FieldKind.U32 => FieldValue.FromNumber(view.Read<uint>(i)),
            FieldKind.F32 => FieldValue.FromNumber(view.Read<float>(i)),
            FieldKind.F64 => FieldValue.FromNumber(view.Read<double>(i)),
            FieldKind.I64 => FieldValue.FromInt64(view.Read<long>(i)),
            FieldKind.U64 => FieldValue.FromUInt64(view.Read<ulong>(i)),
            FieldKind.Entity or FieldKind.Asset => FieldValue.Reference(type.Kind, view.Read<ulong>(i)),
            _ => throw new NotSupportedException()
        };
        Validate(type, result);
        return result;
    }

    public void Write(PreparedComponentHandle handle, IComponentDataView view, int i, FieldValue value)
    {
        var type = Type(handle, handle.Fields.Span[i].Name);
        Validate(type, value);
        switch (type.Kind)
        {
            case FieldKind.Bool: view.Write(i, value.Boolean); break;
            case FieldKind.I8: view.Write(i, (sbyte)value.Number); break;
            case FieldKind.U8: view.Write(i, (byte)value.Number); break;
            case FieldKind.I16: view.Write(i, (short)value.Number); break;
            case FieldKind.U16: view.Write(i, (ushort)value.Number); break;
            case FieldKind.I32: view.Write(i, (int)value.Number); break;
            case FieldKind.U32: view.Write(i, (uint)value.Number); break;
            case FieldKind.F32: view.Write(i, (float)value.Number); break;
            case FieldKind.F64: view.Write(i, value.Number); break;
            case FieldKind.I64: view.Write(i, value.Signed); break;
            case FieldKind.U64: view.Write(i, value.Unsigned); break;
            case FieldKind.Entity or FieldKind.Asset: view.Write(i, value.Token); break;
            default: throw new NotSupportedException();
        }
    }
}
