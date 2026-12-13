using System.Collections.Immutable;

namespace ModApi.Core;

public sealed record ScriptSystem(string Name, string Phase)
{
    public ImmutableArray<ScriptQuery> Queries { get; init; } = [];
    public ImmutableArray<string> Structural { get; init; } = [];
    public ImmutableArray<string> Emit { get; init; } = [];
    public ImmutableArray<string> After { get; init; } = [];
    public ImmutableArray<string> Services { get; init; } = [];
    public ImmutableArray<string> Events { get; init; } = [];
}