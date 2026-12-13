namespace ModApi.Core;

public sealed record ModEntryPoints(string? Shared = null, string? Client = null, string? Server = null)
{
    public IEnumerable<string> For(ExecutionSide side)
    {
        if (Shared != null) yield return Shared;
        if ((side == ExecutionSide.Client ? Client : Server) is { } path) yield return path;
    }
}