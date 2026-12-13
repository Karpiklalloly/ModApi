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
        context["query"] = new LuaFunction((ctx, _) => new(ctx.Return(Open(ctx.GetArgument<string>(1), false))));
        context["events"] = new LuaFunction((ctx, _) => new(ctx.Return(Open(ctx.GetArgument<string>(1), true))));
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

    private LuaFunction Open(string name, bool events)
    {
        if (_rows.ContainsKey((name, events))) throw new InvalidOperationException($"Repeated iterator '{name}'.");
        var query = events ? null : system.Queries.FirstOrDefault(q => q.Name == name);
        if (events ? !system.Events.Contains(name) : query == null)
            throw new InvalidOperationException($"Undeclared iterator '{name}'.");
        var row = new Row(events ? Active.Events(name) : Active.Open(name), query, types, !system.Services.IsEmpty);
        _rows.Add((name, events), row);
        return row.Iterator();
    }

    private Row Target(LuaTable entity, string component)
    {
        if (system.Structural.Contains(component))
            foreach (var row in _rows.Values)
                if (ReferenceEquals(row.Entity, entity)) return row;
        throw new InvalidOperationException("Invalid structural command.");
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

        public LuaFunction Iterator() => new((next, _) =>
        {
            _step++;
            Entity = null;
            if (!Cursor.Next(out _id)) return new(next.Return());
            if (query == null) return new(next.Return(Proxy(0, _step)));
            var values = new LuaValue[query.Columns.Length + 1];
            Entity = new LuaTable { Metatable = _entityMeta };
            values[0] = Entity;
            for (int i = 0; i < query.Columns.Length; i++) values[i + 1] = Proxy(i, _step);
            return new(next.Return(values));
        });

        // ponytail: immutable per-row proxies preserve stale-reference checks; benchmark before replacing with userdata.
        private LuaTable Proxy(int column, int step, string prefix = "")
        {
            IEcsCursor Current() => step == _step ? Cursor : throw new InvalidOperationException("Expired row.");
            LuaValue Get(string name)
            {
                var current = Current();
                var path = prefix + name;
                return current.Type(column, path).Kind == FieldKind.Struct
                    ? Proxy(column, step, path + ".") : types.Wrap(current.Read(column, path));
            }
            var proxy = new LuaTable { Metatable = new LuaTable
            {
                ["__index"] = new LuaFunction((ctx, _) => new(ctx.Return(Get(LuaTypes.FieldName(ctx.GetArgument(1)))))),
                ["__newindex"] = new LuaFunction((ctx, _) =>
                {
                    if (query == null || query.Columns[column].ReadOnly) throw new InvalidOperationException("Readonly column.");
                    Current().Write(column, prefix + LuaTypes.FieldName(ctx.GetArgument(1)), types.Unwrap(ctx.GetArgument(2)));
                    return new(ctx.Return());
                })
            }};
            if (exposeViews) types.Proxies.Add(proxy, Get);
            return proxy;
        }

        public void Close() => _cursor = null;
    }
}
