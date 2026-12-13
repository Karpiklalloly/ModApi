using System.Collections.Immutable;

namespace ModApi.Core;

public sealed record ModDependencies
{
    public ImmutableArray<ModDependency> Shared { get; init; } = [];
    public ImmutableArray<ModDependency> Client { get; init; } = [];
    public ImmutableArray<ModDependency> Server { get; init; } = [];

    public IEnumerable<ModDependency> For(ExecutionSide side) =>
        Shared.Concat(side == ExecutionSide.Client ? Client : Server);
}