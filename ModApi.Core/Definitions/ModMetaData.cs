namespace ModApi.Core;

public sealed record ModMetaData(
    string Id,
    string Version,
    int ApiVersion,
    string? Name = null,
    string? Author = null,
    string? Description = null,
    bool ContentOnly = false,
    bool RequiredForClient = false,
    string? Language = null,
    ModEntryPoints? EntryPoints = null,
    ModDependencies? Dependencies = null);