namespace ModApi.Core;

public sealed record ModDependency(string Id, bool Optional = false,
    string? MinVersion = null, string? MaxVersionExclusive = null);