using Lua;
using ModApi.Core;
using ModApi.Core.Services;

namespace ModApi.Lua;

internal sealed class LuaCursor(ScriptSystem system, IEcsCall call, LuaTypes types)
{
    private IEcsCall? _call = call;
    private readonly Dictionary<(string Name, bool Events), Row> _rows = new();
    private IEcsCall Active => _call ?? throw new InvalidOperationException("Expired ECS context.");

    public void Bind(LuaTable context)
    {
        context["batch"] = new LuaFunction((ctx, _) => new(ctx.Return(Open(ctx.GetArgument<string>(1), false).Batch())));
        context["query"] = new LuaFunction((ctx, _) => new(ctx.Return(Open(ctx.GetArgument<string>(1), false).Iterator())));
        context["events"] = new LuaFunction((ctx, _) => new(ctx.Return(Open(ctx.GetArgument<string>(1), true).Iterator())));
        context["commands"] = new LuaTable
        {
            ["remove"] = new LuaFunction((ctx, _) =>
            {
                var component = ctx.GetArgument<string>(2);
                var row = Target(ctx.GetArgument<LuaTable>(1), component);
                row.Cursor.Remove(row.Id, component);
                return new(ctx.Return());
            }),
            ["add"] = new LuaFunction((ctx, _) =>
            {
                var component = ctx.GetArgument<string>(2);
                var row = Target(ctx.GetArgument<LuaTable>(1), component);
                row.Cursor.Add(row.Id, component, types.Payload(ctx.GetArgument<LuaTable>(3)));
                return new(ctx.Return());
            }),
            ["emit"] = new LuaFunction((ctx, _) =>
            {
                var component = ctx.GetArgument<string>(1);
                if (!system.Emit.Contains(component)) throw new InvalidOperationException($"Undeclared emit '{component}'.");
                Active.Emit(component, types.Payload(ctx.GetArgument<LuaTable>(2)));
                return new(ctx.Return());
            })
        };
    }

    private Row Open(string name, bool events)
    {
        if (_rows.ContainsKey((name, events))) throw new InvalidOperationException($"Repeated iterator '{name}'.");
        var query = events ? null : system.Queries.FirstOrDefault(q => q.Name == name);
        if (events ? !system.Events.Contains(name) : query == null)
            throw new InvalidOperationException($"Undeclared iterator '{name}'.");
        var row = new Row(events ? Active.Events(name) : Active.Open(name), query, types, !system.Services.IsEmpty);
        _rows.Add((name, events), row);
        return row;
    }

    private Row Target(LuaTable entity, string component)
    {
        if (system.Structural.Contains(component))
            foreach (var row in _rows.Values)
                if (ReferenceEquals(row.Entity, entity)) return row;
        throw new InvalidOperationException("Invalid structural command.");
    }

    public LuaValue Copy(LuaTable table)
    {
        foreach (var row in _rows.Values)
            if (row.TryCopy(table, out var snapshot)) return types.Restore(snapshot);
        throw new InvalidOperationException("Expired row or invalid component view.");
    }

    public void Finish()
    {
        foreach (var row in _rows.Values) row.Blocks?.Finish();
    }

    public void Close()
    {
        _call = null;
        foreach (var row in _rows.Values) row.Close();
        _rows.Clear();
    }

    private sealed class Row(IEcsCursor cursor, ScriptQuery? query, LuaTypes types, bool exposeViews)
    {
        private readonly LuaTable _entityMeta = new();
        private IEcsCursor? _cursor = cursor;
        private int _step;
        private int _id;
        public int Id => _id;
        public LuaTable? Entity { get; private set; }
        public IEcsCursor Cursor => _cursor ?? throw new InvalidOperationException("Expired row.");

        private readonly LuaValue[] _values = new LuaValue[(query?.Columns.Length ?? 0) + 1];
        private readonly View?[] _roots = new View[query?.Columns.Length ?? 1];
        private Dictionary<(int, string), View>? _nested;

        public bool TryCopy(LuaTable table, out ServiceValue snapshot)
        {
            for (int i = 0; i < _roots.Length; i++)
                if (_roots[i] is { } root && ReferenceEquals(table, root.Current))
                {
                    snapshot = Current(root, table).Copy(i, "");
                    return true;
                }
            if (_nested != null)
                foreach (var ((column, prefix), view) in _nested)
                    if (ReferenceEquals(table, view.Current))
                    {
                        snapshot = Current(view, table).Copy(column, prefix);
                        return true;
                    }
            snapshot = default;
            return false;
        }

        public EcsBatch? Blocks { get; private set; }
        public LuaFunction Batch() => new((next, _) =>
        {
            var cursor = Cursor;
            var batch = Blocks ??= cursor.Batch();
            if (batch.Next() is not { } fields) return new(next.Return());
            var columns = new LuaValue[query!.Columns.Length];
            for (int i = 0; i < columns.Length; i++) columns[i] = new LuaTable();
            var readers = new Func<double[]>[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                int count = field.Values.Length;
                var array = new LuaTable(count, 0);
                for (int j = 0; j < count; j++) array[j + 1] = field.Values[j];
                columns[field.Column].Read<LuaTable>()[field.Name] = array;
                readers[i] = () =>
                {
                    if (array.Count() != count) throw new InvalidDataException("Invalid batch length.");
                    var values = new double[count];
                    for (int j = 0; j < count; j++) values[j] = array[j + 1].Read<double>();
                    return values;
                };
            }
            batch.Stage(readers);
            return new(next.Return(columns));
        });

        public LuaFunction Iterator() => new((next, _) =>
        {
            _step++;
            Entity = null;
            if (!Cursor.Next(out _id)) return new(next.Return());
            if (query == null) return new(next.Return(Proxy(0)));
            Entity = new LuaTable(0, 0) { Metatable = _entityMeta };
            _values[0] = Entity;
            for (int i = 0; i < query.Columns.Length; i++) _values[i + 1] = Proxy(i);
            return new(next.Return(_values));
        });

        private sealed class View
        {
            public readonly LuaTable Meta = new();
            public LuaTable? Current;
            public int Step;
        }

        private LuaTable Proxy(int column, string prefix = "")
        {
            View? view;
            if (prefix.Length == 0) view = _roots[column] ??= CreateView(column, prefix);
            else if (!(_nested ??= new()).TryGetValue((column, prefix), out view))
            {
                view = CreateView(column, prefix);
                _nested.Add((column, prefix), view);
            }
            if (view.Step == _step) return view.Current!;
            view.Step = _step;
            var proxy = view.Current = new LuaTable(0, 0) { Metatable = view.Meta };
            if (exposeViews) Expose(view, proxy, column, prefix);
            return proxy;
        }

        private void Expose(View view, LuaTable proxy, int column, string prefix) =>
            types.Proxies.Add(proxy, name => Get(view, proxy, column, prefix + name));

        private IEcsCursor Current(View view, LuaTable proxy) => view.Step == _step && ReferenceEquals(view.Current, proxy)
            ? Cursor : throw new InvalidOperationException("Expired row.");

        private LuaValue Get(View view, LuaTable proxy, int column, string path)
        {
            var current = Current(view, proxy);
            return current.Type(column, path).Kind == FieldKind.Struct
                ? Proxy(column, path + ".") : types.Wrap(current.Read(column, path));
        }

        private View CreateView(int column, string prefix)
        {
            var view = new View();
            view.Meta["__metatable"] = false;
            view.Meta["__index"] = new LuaFunction((ctx, _) => new(ctx.Return(Get(view,
                ctx.GetArgument<LuaTable>(0), column, prefix + LuaTypes.FieldName(ctx.GetArgument(1))))));
            view.Meta["__newindex"] = new LuaFunction((ctx, _) =>
            {
                if (query == null || query.Columns[column].ReadOnly) throw new InvalidOperationException("Readonly column.");
                Current(view, ctx.GetArgument<LuaTable>(0)).Write(column, prefix + LuaTypes.FieldName(ctx.GetArgument(1)), types.Unwrap(ctx.GetArgument(2)));
                return new(ctx.Return());
            });
            return view;
        }

        public void Close() { _cursor = null; Blocks = null; }
    }
}
