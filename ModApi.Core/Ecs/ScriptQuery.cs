using System.Collections.Immutable;

namespace ModApi.Core;

public sealed record ScriptQuery(string Name, ImmutableArray<QueryColumn> Columns,
    ImmutableArray<string> With, ImmutableArray<string> Without);