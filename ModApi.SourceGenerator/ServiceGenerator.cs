using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ModApi.SourceGenerator;

[Generator(LanguageNames.CSharp)]
public sealed class ServiceGenerator : IIncrementalGenerator
{
    private const string Api = "ModApi.Core.Services.";
    private static readonly DiagnosticDescriptor Conflict = new("MOD001", "Conflicting export",
        "Duplicate export '{0}' on '{1}'", "ModApi", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor Unsupported = new("MOD002", "Unsupported service signature",
        "Cannot export '{0}': {1}", "ModApi", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var services = context.SyntaxProvider.ForAttributeWithMetadataName(Api + "ModApiAttribute",
            static (node, _) => node is InterfaceDeclarationSyntax,
            static (ctx, _) => (INamedTypeSymbol)ctx.TargetSymbol);
        context.RegisterSourceOutput(services.Collect(), Generate);
    }

    private static AttributeData? Attribute(ISymbol symbol, string name) => symbol.GetAttributes()
        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == Api + name + "Attribute");
    private static string? Argument(AttributeData? attribute) =>
        attribute?.ConstructorArguments.FirstOrDefault().Value as string;
    private static string Quote(string text) => SymbolDisplay.FormatLiteral(text, true);
    private static string FullName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static void Generate(SourceProductionContext context, ImmutableArray<INamedTypeSymbol> services)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in services)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string? name = Argument(Attribute(service, "ModApi"));
            if (string.IsNullOrWhiteSpace(name) || !Accessible(service))
            {
                Reject(context, service, "expected a named, accessible, non-generic interface");
                continue;
            }
            if (!names.Add(name))
            {
                context.ReportDiagnostic(Diagnostic.Create(Conflict, service.Locations[0], name, service));
                continue;
            }
            var methods = new StringBuilder();
            var exports = new HashSet<string>(StringComparer.Ordinal);
            foreach (var owner in service.AllInterfaces.Prepend(service))
            foreach (var member in owner.GetMembers())
            {
                if (member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public ||
                    member is IMethodSymbol { AssociatedSymbol: not null } || Attribute(member, "ModIgnore") != null) continue;
                if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, RefKind: RefKind.None,
                    IsStatic: false, IsGenericMethod: false, IsVararg: false, IsAsync: false } method)
                {
                    Reject(context, member, "only synchronous non-generic instance methods returning by value are supported");
                    continue;
                }
                var rename = Attribute(method, "ModName");
                var export = rename == null ? JsonNamingPolicy.CamelCase.ConvertName(method.Name) : Argument(rename);
                if (string.IsNullOrWhiteSpace(export))
                {
                    Reject(context, method, "empty ModName");
                    continue;
                }
                if (!exports.Add(export))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Conflict, method.Locations[0], export, service));
                    continue;
                }
                ISymbol location = method;
                try
                {
                    var asset = method.GetReturnTypeAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == Api + "AssetKindAttribute");
                    if (method.ReturnsVoid && asset != null) throw new NotSupportedException("void cannot have an asset kind");
                    var result = method.ReturnsVoid ? null : Bind(method.ReturnType, asset);
                    var parameters = new List<string>();
                    var arguments = new List<string>();
                    bool optional = false;
                    foreach (var p in method.Parameters)
                    {
                        location = p;
                        if (p.RefKind != RefKind.None || p.IsParams || p.IsOptional != p.HasExplicitDefaultValue || optional && !p.IsOptional)
                            throw new NotSupportedException("expected a by-value parameter, with defaults only on trailing arguments");
                        optional = p.IsOptional;
                        var binding = Bind(p.Type, Attribute(p, "AssetKind"));
                        var arg = binding.Read($"call[{p.Ordinal}]");
                        if (optional) arg = $"(call.Count <= {p.Ordinal} ? {Default(p)} : {arg})";
                        parameters.Add($"new S.ServiceParameter({Quote(p.Name)}, {binding.Schema}{(optional ? ", true" : "")})");
                        arguments.Add(arg);
                    }
                    var target = SymbolEqualityComparer.Default.Equals(owner, service) ? "instance" : $"(({FullName(owner)})instance)";
                    var invoke = $"{target}.@{method.Name}({string.Join(", ", arguments)})";
                    var body = result == null ? $"{invoke}; return S.ServiceValue.Null;" : $"var result = {invoke}; return {result.Write("result")};";
                    methods.AppendLine($"            new S.ServiceMethod({Quote(export)}, [{string.Join(", ", parameters)}], {result?.Schema ?? "S.ServiceType.Void"}, call => {{ {body} }}),");
                }
                catch (NotSupportedException error) { Reject(context, location, $"{method}: {error.Message}"); }
            }
            context.AddSource($"ModBindings.{names.Count}.g.cs", $$"""
                // <auto-generated/>
                #nullable enable
                namespace ModApi.Generated;
                using S = global::ModApi.Core.Services;
                using K = global::ModApi.Core.FieldKind;
                using F = global::ModApi.Core.FieldValue;
                internal static partial class ModBindings
                {
                    public static global::{{Api}}ScriptService Bind({{FullName(service)}} instance) =>
                        new global::{{Api}}ScriptService({{Quote(name)}}, [
                {{methods}}        ]);
                }
                """);
        }
    }

    private static bool Accessible(INamedTypeSymbol service)
    {
        for (var type = service; type != null; type = type.ContainingType)
            if (type.IsGenericType || type.IsFileLocal || type.DeclaredAccessibility is not
                (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)) return false;
        return true;
    }

    private static void Reject(SourceProductionContext context, ISymbol member, string reason) =>
        context.ReportDiagnostic(Diagnostic.Create(Unsupported, member.Locations[0], member, reason));

    private static string Default(IParameterSymbol p)
    {
        if (p.ExplicitDefaultValue is not { } value)
        {
            if (p.Type.IsReferenceType && p.NullableAnnotation != NullableAnnotation.Annotated)
                throw new NotSupportedException("null default requires a nullable parameter");
            return $"default({FullName(p.Type)}{(p.Type.IsReferenceType ? "?" : "")})";
        }
        if (value is float f && !float.IsFinite(f) || value is double d && !double.IsFinite(d))
            throw new NotSupportedException("non-finite default");
        var literal = SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false);
        if (value is float) literal += "F";
        if (value is double) literal += "D";
        return $"({FullName(p.Type)})({literal})";
    }

    private sealed record Binding(string Schema, Func<string, string> Read, Func<string, string> Write);

    private static Binding Bind(ITypeSymbol type, AttributeData? asset, bool inArray = false, int depth = 0)
    {
        if (depth > 32) throw new NotSupportedException($"recursive or excessively nested DTO {type}");
        if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.None)
            throw new NotSupportedException($"missing nullable annotations for {type}; enable nullable reference types");
        var nullable = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        if (nullable || type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            var inner = nullable ? ((INamedTypeSymbol)type).TypeArguments[0] : type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            var binding = Bind(inner, asset, inArray, depth + 1);
            return new(binding.Schema + ".AsNullable()",
                v => $"({v}.IsNull ? ({FullName(inner)}?)null : {binding.Read(v)})",
                v => $"({v} is null ? S.ServiceValue.Null : {binding.Write(v + (nullable ? ".Value" : "!"))})");
        }
        if (type is IArrayTypeSymbol array)
        {
            if (!array.IsSZArray || inArray || array.ElementType.NullableAnnotation == NullableAnnotation.Annotated ||
                array.ElementType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                throw new NotSupportedException($"expected a one-dimensional array of non-null values, got {type}");
            var element = Bind(array.ElementType, asset, true, depth + 1);
            return new($"S.ServiceType.Array({element.Schema})",
                v => $"S.ServiceCodec.Map(call, {v}.Items, static (arrayCall, item) => {element.Read("item")})",
                v => $"S.ServiceValue.From(S.ServiceCodec.Map(call, {v}, static (arrayCall, item) => {element.Write("item")}))");
        }
        var call = inArray ? "arrayCall" : "call";
        var name = FullName(type);
        if (name == "global::" + Api + "AssetRef")
        {
            var kind = Argument(asset);
            if (string.IsNullOrWhiteSpace(kind)) throw new NotSupportedException("AssetRef requires [AssetKind(\"...\")]");
            return new($"S.ServiceType.Asset({Quote(kind)})", v => $"{call}.Asset({v})", v => $"{call}.ReturnAsset({v})");
        }
        if (asset != null) throw new NotSupportedException($"unexpected AssetKind for {type}");
        if (name == "global::" + Api + "EntityRef")
            return new("S.ServiceType.Scalar(K.Entity)", v => $"{call}.Entity({v})", v => $"{call}.ReturnEntity({v})");
        if (type.SpecialType == SpecialType.System_String)
            return new("S.ServiceType.String", v => v + ".Text", v => $"S.ServiceValue.From({v})");
        if (Kind(type) is { } scalar)
        {
            var (read, write) = scalar switch
            {
                "Bool" => ("Boolean", "FromBool"), "I64" => ("Signed", "FromInt64"),
                "U64" => ("Unsigned", "FromUInt64"), _ => ("Number", "FromNumber")
            };
            return new($"S.ServiceType.Scalar(K.{scalar})", v => $"({name}){v}.Scalar.{read}",
                v => $"S.ServiceValue.From(F.{write}({v}))");
        }
        if (type is not INamedTypeSymbol named || !Accessible(named) || named.IsRefLikeType || named.IsTupleType)
            throw new NotSupportedException($"unsupported type {type}");
        if (named.EnumUnderlyingType is { } underlying)
        {
            var entries = named.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToArray();
            if (entries.Length == 0 || entries.Select(f => f.ConstantValue).Distinct().Count() != entries.Length ||
                named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute"))
                throw new NotSupportedException($"expected nonempty enum without aliases or flags: {type}");
            var values = string.Concat(entries.Select(e => $".Add({Quote(e.Name)}, (global::System.Int128)({FullName(underlying)}){name}.@{e.Name})"));
            var number = Bind(underlying, null);
            return new($"S.ServiceType.Enum({Quote(named.Name)}, K.{Kind(underlying)}, global::System.Collections.Immutable.ImmutableDictionary<string, global::System.Int128>.Empty{values})",
                v => $"({name}){number.Read(v)}", v => number.Write($"({FullName(underlying)}){v}"));
        }
        var fields = named.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).ToArray();
        if (named.TypeKind != TypeKind.Struct || named.SpecialType != SpecialType.None || fields.Length == 0 ||
            fields.Any(f => f.DeclaredAccessibility != Accessibility.Public || f.IsReadOnly || f.IsFixedSizeBuffer || f.RefKind != RefKind.None) ||
            named.GetMembers().Any(m => !m.IsStatic && m is IPropertySymbol or IEventSymbol))
            throw new NotSupportedException($"expected a simple DTO with public mutable fields, got {type}");
        var parts = fields.Select(f => (Name: f.Name, Codec: Bind(f.Type, Attribute(f, "AssetKind"), inArray, depth + 1))).ToArray();
        var schema = string.Join(", ", parts.Select(p => $"new S.ServiceParameter({Quote(p.Name)}, {p.Codec.Schema})"));
        return new($"S.ServiceType.Struct({Quote(named.Name)}, [{schema}])",
            v => "new " + name + " { " + string.Join(", ", parts.Select(p => $"@{p.Name} = {p.Codec.Read(v + ".Fields[" + Quote(p.Name) + "]")} ")) + "}",
            v => "S.ServiceValue.From(new global::System.Collections.Generic.Dictionary<string, S.ServiceValue> { " +
                string.Join(", ", parts.Select(p => $"[{Quote(p.Name)}] = {p.Codec.Write(v + ".@" + p.Name)}")) + " })");
    }

    private static string? Kind(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Boolean => "Bool",
        SpecialType.System_SByte => "I8", SpecialType.System_Byte => "U8",
        SpecialType.System_Int16 => "I16", SpecialType.System_UInt16 => "U16",
        SpecialType.System_Int32 => "I32", SpecialType.System_UInt32 => "U32",
        SpecialType.System_Int64 => "I64", SpecialType.System_UInt64 => "U64",
        SpecialType.System_Single => "F32", SpecialType.System_Double => "F64",
        _ => null
    };
}
