using System.Collections.Frozen;
using Karpik.Engine.Core;
using Karpik.Engine.Shared.ECS.Scheduling;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;
using ModApi.Core.Services;

internal sealed class KarpikSystem : ISystemUpdate, IEcsCall
{
    private readonly ModSession _session;
    private readonly string _id;
    private readonly double _dt;
    private readonly ComponentCallbackScope _scope;
    private readonly StructuralCommandBuffer _commands;
    private readonly Dictionary<string, Cursor> _queries = new(), _events = new();
    private readonly Dictionary<string, PreparedComponentHandle> _structural = new(), _emit = new();
    public EcsUpdateSystemDescriptor Descriptor { get; }

    private readonly KarpikFields _fields;
    private readonly FrozenDictionary<string, ScriptSystem> _revision;
    public KarpikSystem(ModSession session, string id, ComponentQueryPreparer preparer, KarpikFields fields, double fixedDt,
        FrozenDictionary<string, ScriptSystem>? revision = null)
    {
        _revision = revision ?? session.Systems;
        _fields = fields;
        _session = session;
        _id = id;
        _dt = fixedDt;
        _scope = preparer.CallbackScope;
        _commands = preparer.GetCommands(new StructuralCommandOptions());
        var system = _revision[id];
        if (system.Phase is not ("FixedUpdate" or "Presentation")) throw new NotSupportedException(system.Phase);
        var accesses = new Dictionary<EcsComponentAccessKey, EcsAccessMode>();
        PreparedComponentQuery Prepare(ComponentQueryDefinition definition)
        {
            var prepared = preparer.Prepare(definition, id);
            foreach (var h in prepared.Components.Values)
            {
                fields.BindNative(h);
                var key = h.ClrType is { } type ? EcsComponentAccessKey.ForClr(type) : EcsComponentAccessKey.ForDynamic(h.ComponentId);
                if (!h.Readonly) accesses[key] = EcsAccessMode.Write;
                else accesses.TryAdd(key, EcsAccessMode.Read);
            }
            return prepared;
        }
        foreach (var q in system.Queries)
        {
            var inc = q.Columns.Select(c => new ComponentQueryEntry(c.Id, c.ReadOnly))
                .Concat(q.With.Select(c => new ComponentQueryEntry(c))).ToArray();
            var prepared = Prepare(new(q.Name, inc, q.Without.Select(c => new ComponentQueryEntry(c)).ToArray(), []));
            _queries.Add(q.Name, new Cursor(this, prepared, q.Columns.Select(c => prepared.Components[c.Id]).ToArray()));
        }
        foreach (var evt in system.Events)
        {
            var prepared = Prepare(new(evt, [new(evt)], [], []));
            _events.Add(evt, new Cursor(this, prepared, [prepared.Components[evt]], true));
        }
        foreach (var component in system.Structural.Concat(system.Emit))
        {
            var prepared = Prepare(new(component, [], [], [new(component, false)]));
            (system.Emit.Contains(component) ? _emit : _structural).Add(component, prepared.Components[component]);
        }
        accesses[EcsComponentAccessKey.ForDynamic("#vm/" + id[..id.IndexOf(':')])] = EcsAccessMode.Write;
        foreach (var name in system.Services)
            accesses[EcsComponentAccessKey.ForDynamic("#service/" + name)] = EcsAccessMode.Write;
        // A shared root has only one callback scope. Only per-VM domains may run on workers.
        bool exclusive = revision == null || system.Phase != "FixedUpdate" || !system.Services.IsEmpty ||
            !system.Structural.IsEmpty || !system.Emit.IsEmpty;
        Descriptor = new EcsUpdateSystemDescriptor(GetType(), exclusive,
            accesses.Select(a => new EcsComponentAccessDescriptor(a.Key, a.Value)).ToArray(),
            system.After.Select(target => new EcsSystemOrderDescriptor(target, EcsOrderKind.After)).ToArray(), id);
    }

    public void Update()
    {
        if (!ReferenceEquals(_revision, _session.Systems)) throw new InvalidOperationException("Inactive scheduler revision.");
        _scope.Enter(_id);
        try
        {
            _commands.Begin(_id);
            try
            {
                _session.ExecuteScheduled(_revision, _id, _dt, this);
                _commands.Complete();
            }
            finally
            {
                foreach (var cursor in _queries.Values) cursor.Reset();
                foreach (var cursor in _events.Values) cursor.Reset();
                _commands.End();
            }
        }
        finally { _scope.Exit(); }
    }

    internal Action<string>? OnQuery { get; init; }
    public IEcsCursor Open(string name)
    {
        var cursor = _queries[name].Open();
        OnQuery?.Invoke(_id);
        return cursor;
    }
    public IEcsCursor Events(string component) => _events[component].Open();
    public void Emit(string component, IReadOnlyDictionary<string, FieldValue> fields)
    {
        var handle = _emit[component];
        var snapshot = Snapshot(handle, fields);
        _commands.Add(handle, _commands.Create(), snapshot);
    }

    private ComponentSnapshot Snapshot(PreparedComponentHandle handle, IReadOnlyDictionary<string, FieldValue> fields)
    {
        var snapshot = handle.NewSnapshot();
        if (handle.Fields.Length != fields.Count) throw new InvalidDataException(handle.ComponentId);
        for (int i = 0; i < handle.Fields.Length; i++)
            _fields.Write(handle, snapshot, i, fields[handle.Fields.Span[i].Name]);
        return snapshot;
    }

    private sealed class Cursor(KarpikSystem owner, PreparedComponentQuery query, PreparedComponentHandle[] columns,
        bool eventOnly = false) : IEcsCursor
    {
        private int _entity;
        private bool _opened, _valid;
        public Cursor Open()
        {
            if (_opened) throw new InvalidOperationException("Repeated query.");
            query.Capture();
            _opened = true;
            return this;
        }
        public void Reset() { query.Reset(); _opened = _valid = false; }
        public bool Next(out int entity)
        {
            _valid = query.MoveNext(out _entity);
            entity = _entity;
            return _valid;
        }
        private int Slot(int column, string field)
        {
            if (!_valid) throw new InvalidOperationException("Expired row.");
            var fields = columns[column].Fields.Span;
            for (int i = 0; i < fields.Length; i++) if (fields[i].Name == field) return i;
            throw new InvalidDataException($"Unknown field {columns[column].ComponentId}.{field}");
        }
        public FieldType Type(int column, string field) => owner._fields.Type(columns[column], field);
        public FieldValue Read(int column, string field)
        {
            int index = Slot(column, field);
            return owner._fields.Read(columns[column], columns[column].Get(_entity), index);
        }
        public void Write(int column, string field, FieldValue value)
        {
            int index = Slot(column, field);
            owner._fields.Write(columns[column], columns[column].Get(_entity), index, value);
        }
        private PreparedComponentHandle Target(int entity, string component)
        {
            if (!_valid || eventOnly || entity != _entity) throw new InvalidOperationException("Wrong entity.");
            return owner._structural[component];
        }
        public void Remove(int entity, string component) => owner._commands.Del(Target(entity, component), entity);
        public void Add(int entity, string component, IReadOnlyDictionary<string, FieldValue> fields)
        {
            var handle = Target(entity, component);
            owner._commands.Add(handle, entity, owner.Snapshot(handle, fields));
        }
    }
}
