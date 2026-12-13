using System.Collections.Immutable;

namespace ModApi.Core.Services;

public interface IScriptLoader
{
    string Language { get; }
    ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken);
    ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken, ServiceValue state) =>
        state.IsNull ? PrepareAsync(modId, side, entries, cancellationToken) : throw new NotSupportedException("State restore not supported.");
}
