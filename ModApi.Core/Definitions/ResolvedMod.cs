using System.Collections.Frozen;

namespace ModApi.Core;

public sealed record ResolvedMod(ModDefinition Definition, FrozenSet<string> DirectDependencies);