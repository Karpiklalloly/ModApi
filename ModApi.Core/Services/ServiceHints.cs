using System.Text;

namespace ModApi.Core.Services;

public static class ServiceHints
{
    public static (string TypeScript, string Lua) Export(IEnumerable<ScriptService> catalog, ExecutionSide side)
    {
        var services = catalog.Where(s => s.Side == side).OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
        var ts = new StringBuilder("interface ModContext { services: ModServices }\ninterface ModServices {\n");
        var lua = new StringBuilder("---@meta\n---@class ModContext\n---@field services ModServices\n---@class ModServices\n");
        var refs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var service in services)
        {
            var name = Id(service.Name);
            ts.AppendLine($"  {name}: {name}Service;");
            lua.AppendLine($"---@field {name} {name}Service");
        }
        ts.AppendLine("}");
        string Format(ServiceType t, bool js)
        {
            string Ref(string name) { refs.Add(Id(name)); return name; }
            var text = t.Kind switch
            {
                ServiceKind.Void => "void",
                ServiceKind.String => "string",
                ServiceKind.Array => $"({Format(t.Element!, js)})[]",
                ServiceKind.Struct => "{ " + string.Join(", ", t.Fields.Select(f => $"{Id(f.Name)}: {Format(f.Type, js)}")) + " }",
                ServiceKind.Enum when js || t.ScalarKind is not (FieldKind.I64 or FieldKind.U64) =>
                    string.Join(" | ", t.Field!.Values.Values.Order().Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        (t.ScalarKind is FieldKind.I64 or FieldKind.U64 ? "n" : ""))),
                _ => t.ScalarKind switch
                {
                    FieldKind.Asset => Ref(t.Name + "Ref"), FieldKind.Entity => Ref("EntityRef"),
                    FieldKind.Bool => "boolean",
                    FieldKind.I64 or FieldKind.U64 => js ? "bigint" : Ref(t.ScalarKind == FieldKind.I64 ? "Int64" : "UInt64"),
                    FieldKind.F32 or FieldKind.F64 => "number",
                    _ => js ? "number" : "integer"
                }
            };
            return t.Nullable ? text + (js ? " | null" : " | nil") : text;
        }
        foreach (var service in services)
        {
            var type = service.Name + "Service";
            ts.AppendLine($"interface {type} {{");
            lua.AppendLine($"---@class {type}\nlocal {type} = {{}}");
            foreach (var method in service.Methods)
            {
                var args = new List<string>();
                foreach (var p in method.Parameters)
                {
                    var name = Id(p.Name) + (p.Optional ? "?" : "");
                    args.Add($"{name}: {Format(p.Type, true)}" + (p.Type.Field == null ? "" : $" /* {p.Type.ScalarKind} */"));
                    lua.AppendLine($"---@param {name} {Format(p.Type, false)} {p.Type.Field?.Kind}");
                }
                ts.AppendLine($"  {Id(method.Name)}({string.Join(", ", args)}): {Format(method.Result, true)};");
                if (method.Result.Kind != ServiceKind.Void) lua.AppendLine($"---@return {Format(method.Result, false)}");
                lua.AppendLine($"function {type}:{method.Name}({string.Join(", ", method.Parameters.Select(p => p.Name))}) end");
            }
            ts.AppendLine("}");
        }
        foreach (var name in refs)
        {
            ts.AppendLine($"interface {name} {{ readonly __ref: '{name}' }}");
            lua.AppendLine($"---@class {name}");
        }
        return (ts.ToString(), lua.ToString());
    }

    private static string Id(string name) => name.Length > 0 && !char.IsAsciiDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? name : throw new InvalidDataException($"Invalid SDK identifier: {name}");
}
