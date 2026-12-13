namespace ModApi.Core.Services;

public interface IScriptRuntime : IDisposable
{
    ServiceValue CaptureState();
    ScriptBindings Bindings { get; }
    IReadOnlyList<ScriptSystem> Systems { get; }
    IReadOnlyList<ScriptComponent> Components { get; }
    void Execute(string system, double dt, IEcsCall? ecs = null);
}
