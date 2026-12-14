using System.Collections.Immutable;
using Lua;
using ModApi.Core;
using ModApi.Core.Services;

namespace ModApi.Lua;

public sealed class LuaBackend : IScriptLoader
{
    public string Language => "lua";

    public ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken) =>
        PrepareAsync(modId, side, entries, cancellationToken, ServiceValue.Null);

    public async ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken, ServiceValue state)
    {
        var runtime = new Runtime(modId, state);
        try
        {
            foreach (var source in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await runtime.Load(source, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidDataException($"{side}: {modId}: {source.Path}: {ex.Message}", ex);
                }
            }

            if (!state.IsNull && runtime.CaptureState().IsNull) throw new InvalidDataException("Cannot discard mod.state.");
            runtime.Seal();
            return runtime;
        }
        catch
        {
            runtime.Dispose();
            throw;
        }
    }

    private sealed class Runtime : IScriptRuntime
    {
        private LuaState? _vm = LuaState.Create();
        private readonly Dictionary<string, (LuaFunction Function, ScriptSystem System)> _callbacks = new();
        private readonly List<ScriptSystem> _systems = [];
        private readonly List<ScriptComponent> _components = [];
        private readonly LuaTypes _types;
        private bool _sealed;
        public ScriptBindings Bindings { get; } = new();
        public IReadOnlyList<ScriptSystem> Systems => _systems.AsReadOnly();
        public IReadOnlyList<ScriptComponent> Components => _components.AsReadOnly();

        private LuaTable? _state;
        private LuaCursor? _current;
        public ServiceValue CaptureState() => _state == null ? ServiceValue.Null : _types.Copy(_state);

        public Runtime(string modId, ServiceValue saved)
        {
            _vm.Environment["math"] = new LuaTable
            {
                ["min"] = new LuaFunction((c, _) =>
                    new(c.Return(Math.Min(c.GetArgument<double>(0), c.GetArgument<double>(1))))),
                ["max"] = new LuaFunction((c, _) =>
                    new(c.Return(Math.Max(c.GetArgument<double>(0), c.GetArgument<double>(1)))))
            };
            _types = new LuaTypes(modId);
            _vm.Environment["types"] = _types.Declarations();
            _vm.Environment["assets"] = new LuaTable
            {
                ["ref"] = new LuaFunction((ctx, _) =>
                {
                    if (_sealed) throw new InvalidOperationException("assets.ref is a declaration.");
                    return new(ctx.Return(_types.Wrap(Bindings.Asset(ctx.GetArgument<string>(0)))));
                })
            };
            _vm.Environment["mod"] = new LuaTable
            {
                ["state"] = new LuaFunction((ctx, _) =>
                {
                    if (_sealed) throw new InvalidOperationException("mod.state is a declaration.");
                    if (_state == null)
                    {
                        var defaults = ctx.GetArgument<LuaTable>(0);
                        _state = saved.IsNull ? defaults : _types.Restore(saved.MergeDefaults(_types.Copy(defaults))).Read<LuaTable>();
                        saved = default;
                    }
                    return new(ctx.Return(_state));
                })
            };

            LuaFunction Declare(bool isEvent) => new((ctx, _) =>
            {
                var name = ctx.GetArgument<string>(0);
                if (_sealed || string.IsNullOrWhiteSpace(name) || name.Contains(':'))
                    throw new InvalidDataException("Invalid component declaration.");
                var fields = _types.Fields(ctx.GetArgument<LuaTable>(1));
                var id = $"{modId}:{name}";
                if (_components.Any(c => c.Id == id)) throw new InvalidDataException(id);
                _components.Add(new ScriptComponent(id, fields, isEvent));
                return new(ctx.Return(id));
            });

            var lookup = new LuaFunction((ctx, _) => new(ctx.Return(ctx.GetArgument<string>(0))));
            _vm.Environment["ecs"] = new LuaTable
            {
                ["copy"] = new LuaFunction((ctx, _) => new(ctx.Return(
                    (_current ?? throw new InvalidOperationException("Expired ECS context.")).Copy(ctx.GetArgument<LuaTable>(0))))),
                ["getComponent"] = lookup,
                ["getEvent"] = lookup,
                ["component"] = Declare(false),
                ["event"] = Declare(true),
                ["system"] = new LuaFunction((ctx, _) =>
                {
                    if (_sealed) throw new InvalidOperationException("Cannot register systems during execution.");
                    var name = ctx.GetArgument<string>(0);
                    var spec = ctx.GetArgument<LuaTable>(1);
                    var phase = spec["phase"].Read<string>();
                    if (string.IsNullOrWhiteSpace(name) || name.Contains(':') || string.IsNullOrWhiteSpace(phase))
                        throw new InvalidDataException("Invalid system name or phase.");
                    var system = new ScriptSystem(name, phase)
                    {
                        Queries = ParseQueries(spec["queries"]),
                        Structural = Ids(spec["structural"]),
                        Emit = Ids(spec["emit"]),
                        Events = Ids(spec["events"]),
                        Services = Ids(spec["services"]),
                        After = Ids(spec["after"])
                    };
                    _callbacks.Add(name, (spec["execute"].Read<LuaFunction>(), system));
                    _systems.Add(system);
                    return new(ctx.Return());
                })
            };
        }

        private static ImmutableArray<ScriptQuery> ParseQueries(LuaValue value)
        {
            if (value.Type == LuaValueType.Nil) return [];
            var queries = ImmutableArray.CreateBuilder<ScriptQuery>();
            foreach (var entry in value.Read<LuaTable>())
            {
                var name = entry.Key.Read<string>();
                var query = entry.Value.Read<LuaTable>();
                foreach (var pair in query)
                    if (pair.Key.Read<string>() is not ("read" or "write" or "with" or "without"))
                        throw new InvalidDataException($"Unsupported filter in query '{name}'.");
                var columns = Ids(query["read"]).Select(id => new QueryColumn(id, true))
                    .Concat(Ids(query["write"]).Select(id => new QueryColumn(id, false))).ToImmutableArray();
                var with = Ids(query["with"]);
                var without = Ids(query["without"]);
                var count = columns.Length + with.Length + without.Length;
                if (string.IsNullOrWhiteSpace(name) || count == 0 ||
                    columns.Select(c => c.Id).Concat(with).Concat(without).Distinct().Count() != count)
                    throw new InvalidDataException($"Empty query or repeated component in '{name}'.");
                queries.Add(new ScriptQuery(name, columns, with, without));
            }

            return queries.ToImmutable();
        }

        private static ImmutableArray<string> Ids(LuaValue value)
        {
            if (value.Type == LuaValueType.Nil) return [];
            var table = value.Read<LuaTable>();
            return [.. Enumerable.Range(1, table.Count()).Select(i => table[i].Read<string>())];
        }

        public async ValueTask Load(ScriptSource source, CancellationToken token) =>
            await _vm!.DoStringAsync(source.Text, source.Path, cancellationToken: token);

        public void Seal()
        {
            _sealed = true;
            _types.Seal();
        }

        public void Execute(string system, double dt, IEcsCall? ecs = null)
        {
            ObjectDisposedException.ThrowIf(_vm == null, this);
            var (callback, definition) = _callbacks[system];
            var context = new LuaTable { ["dt"] = dt };
            if (ecs == null && (!definition.Queries.IsEmpty || !definition.Events.IsEmpty || !definition.Emit.IsEmpty ||
                                !definition.Structural.IsEmpty))
                throw new InvalidOperationException("Missing ECS context.");
            var cursor = ecs == null ? null : new LuaCursor(definition, ecs, _types);
            cursor?.Bind(context);
            bool active = true;
            if (!definition.Services.IsEmpty)
            {
                var services = new LuaTable();
                context["services"] = services;
                foreach (var method in Bindings.Methods(system))
                {
                    if (services[method.Service].Type == LuaValueType.Nil) services[method.Service] = new LuaTable();
                    var service = services[method.Service].Read<LuaTable>();
                    service[method.Name] = new LuaFunction((ctx, _) =>
                    {
                        if (!active || !ReferenceEquals(ctx.GetArgument<LuaTable>(0), service))
                            throw new InvalidOperationException("Expired or invalid service call.");
                        int count = ctx.ArgumentCount - 1;
                        if (count > method.Parameters.Length) throw new InvalidDataException("Too many arguments.");
                        var args = new ServiceValue[count];
                        for (int i = 0; i < count; i++) args[i] = _types.Copy(ctx.GetArgument(i + 1), method.Parameters[i].Type);
                        var result = method.Invoke(args);
                        return new(method.Result.Kind == ServiceKind.Void ? ctx.Return() : ctx.Return(_types.Restore(result)));
                    });
                }
            }
            try
            {
                _current = cursor;
                var result = _vm.CallAsync(callback, [context]);
                if (!result.IsCompleted) throw new InvalidOperationException("A system cannot suspend.");
                result.GetAwaiter().GetResult();
                cursor?.Finish();
            }
            finally
            {
                _current = null;
                active = false;
                cursor?.Close();
            }
        }

        public void Dispose()
        {
            _callbacks.Clear();
            _vm = null;
        }
    }
}