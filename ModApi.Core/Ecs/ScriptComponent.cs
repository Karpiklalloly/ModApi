using System.Collections.Immutable;

namespace ModApi.Core;

public sealed record ScriptComponent(string Id, ImmutableDictionary<string, FieldType> Fields, bool IsEvent = false);