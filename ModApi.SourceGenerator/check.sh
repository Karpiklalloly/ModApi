#!/usr/bin/env bash
set -eu
cd "$(dirname "$0")"
mkdir -p obj
work=$(mktemp -d obj/check.XXXXXXXX)
cat > "$work/Check.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
    <Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../ModApi.SourceGenerator.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
    <!-- Link real source to test the internal ServiceCall constructor without a public test hook. -->
    <Compile Include="../../../ModApi.Core/Ecs/*.cs;../../../ModApi.Core/Runtime/ExecutionSide.cs;../../../ModApi.Core/Services/ScriptService.cs;../../../ModApi.Core/Services/ServiceCodec.cs;../../../ModApi.Core/Services/ServiceValue.cs;../../../ModApi.Core/Services/ServiceType.cs" />
  </ItemGroup>
</Project>
XML
cat > "$work/Program.cs" <<'CS'
using ModApi.Core;
using ModApi.Core.Services;
using ModApi.Generated;
var audio = ModBindings.Bind(new Audio());
if (audio is not { Name: "audio", Methods: [{ Name: "play", Parameters: [{ Type.Name: "sound" }, { Name: "x" }] }] }) throw new Exception();
if (ModBindings.Bind((IFx)null!).Methods[0].Name != "spawn") throw new Exception();
var methods = ModBindings.Bind(new Example()).Methods.ToDictionary(m => m.Name);
ServiceValue Call(string name, params ServiceValue[] args) => methods[name].Invoke(new ServiceCall(args, [new AssetRef("ding", "sound")], _ => true));
if (Call("label").Text != "default" || !Call("label", ServiceValue.Null).IsNull || Call("label", ServiceValue.From("ok")).Text != "ok") throw new Exception();
if (!methods["label"].Parameters[0].Optional || !methods["label"].Result.Nullable || Call("defaults").Scalar.Unsigned != ulong.MaxValue) throw new Exception();
var item = ServiceValue.From(new Dictionary<string, ServiceValue> {
    ["Amount"] = ServiceValue.From(FieldValue.FromInt64(long.MinValue)), ["Tag"] = ServiceValue.Null,
    ["Kind"] = ServiceValue.From(FieldValue.FromUInt64(ulong.MaxValue)),
    ["Sound"] = ServiceValue.From(FieldValue.Asset(0)), ["Target"] = ServiceValue.From(FieldValue.Reference(FieldKind.Entity, 17)) });
var copy = Call("echo", ServiceValue.From(new[] {item})).Items.Single().Fields;
if (copy["Amount"].Scalar.Signed != long.MinValue + 1 || item.Fields["Amount"].Scalar.Signed != long.MinValue || !copy["Tag"].IsNull ||
    copy["Kind"].Scalar.Unsigned != ulong.MaxValue || copy["Target"].Scalar.Token != 17 || copy["Sound"].Scalar.AssetIndex != 0) throw new Exception();
if (!Call("echo", ServiceValue.Null).IsNull || Call("sound", item.Fields["Sound"]).Scalar.AssetIndex != 0) throw new Exception();
public interface IBase { void Play([AssetKind("sound")] AssetRef sound, int x); }
[ModApi.Core.Services.ModApi("audio")] public interface IAudio : IBase { [ModIgnore] void Shutdown(); }
class Audio : IAudio { public void Play(AssetRef sound, int x) {} public void Shutdown() {} }
[ModApi.Core.Services.ModApi("fx")] interface IFx { [ModName("spawn")] void Emit(); }
enum Kind : ulong { Fire = ulong.MaxValue }
struct Hit { public long Amount; public string? Tag; public Kind Kind; [AssetKind("sound")] public AssetRef Sound; public EntityRef Target; }
[ModApi.Core.Services.ModApi("demo")] interface IDemo {
    string? Label(string? text = "default") => text;
    Kind Defaults(Kind k = Kind.Fire, int? count = -7, float scale = 1.5f, double x = 1d) => count == -7 && scale == 1.5f && x == 1d ? k : throw new Exception();
    Hit[]? Echo(Hit[]? hits) { if (hits != null) hits[0].Amount++; return hits; }
    [return: AssetKind("sound")] AssetRef Sound([AssetKind("sound")] AssetRef value) => value;
    EntityRef[] Entities(EntityRef[] values) => values;
    Hit? Maybe(Hit? value) => value;
    bool Numbers(sbyte a, byte b, short c, ushort d, int e, uint f, long g, ulong h, float i, double j, bool k) => k;
}
class Example : IDemo { }
#if INVALID
[ModApi.Core.Services.ModApi("bad")] interface IBad {
    void Play(); void Play(int x); System.Threading.Tasks.Task Load(); void Run(AssetRef a);
    void Holes(string?[] x); int[,] Grid(); int[][] Jagged(); object Any(); void Alias(ref int x);
}
#endif
CS
dotnet run --project "$work" -c Release
if log=$(dotnet build "$work" -c Release -p:DefineConstants=INVALID -m:1 -nr:false 2>&1); then exit 1; fi
for expected in MOD001 MOD002 IBad.Load IBad.Run IBad.Holes IBad.Grid IBad.Jagged IBad.Any IBad.Alias; do
    [[ $log == *"$expected"* ]] || { echo "$log"; exit 1; }
done
echo 'Generated calls, defaults, DTO copies, arrays, references and diagnostics passed.'
