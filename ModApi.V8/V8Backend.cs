using System.Collections.Immutable;
using System.Numerics;
using Microsoft.ClearScript;
using Microsoft.ClearScript.V8;
using Microsoft.ClearScript.JavaScript;
using ModApi.Core;
using ModApi.Core.Services;
using ModApi.JavaScript;

namespace ModApi.V8;

public sealed class V8Backend : IScriptLoader
{
    public string Language => "javascript";
    public ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken) =>
        PrepareAsync(modId, side, entries, cancellationToken, ServiceValue.Null);

    public ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken, ServiceValue state)
    {
        var runtime = new Runtime();
        var path = "bootstrap";
        try
        {
            runtime.Initialize(modId, state);
            foreach (var source in entries)
            {
                path = source.Path;
                cancellationToken.ThrowIfCancellationRequested();
                runtime.Load(source);
            }
            runtime.Seal();
            return ValueTask.FromResult<IScriptRuntime>(runtime);
        }
        catch (Exception ex)
        {
            runtime.Dispose();
            if (ex is OperationCanceledException) throw;
            throw new InvalidDataException($"{side}: {modId}: {path}: {ex.Message}", ex);
        }
    }

    private const string Bridge = """
        (host, id, install) => {
            'use strict';
            const {freeze, create, getPrototypeOf, getOwnPropertyDescriptor, hasOwn} = Object;
            const {ownKeys} = Reflect, {isArray} = Array, View = Proxy, Buffer = Float64Array;
            const arrayProto = Array.prototype, objectProto = Object.prototype, Error = globalThis.Error;
            const SetType = Set, seenHas = Function.call.bind(Set.prototype.has), seenAdd = Function.call.bind(Set.prototype.add);
            function privateMap() {
                const map = new WeakMap();
                return {get:map.get.bind(map), set:map.set.bind(map), has:map.has.bind(map)};
            }
            const refs = privateMap(), types = privateMap(), handles = privateMap(), views = privateMap();
            // Track user proxies so a state snapshot never enters their traps.
            const proxies = privateMap();
            const revokePair = View.revocable;
            View.revocable = (obj, handler) => {
                const pair = revokePair(obj, handler);
                proxies.set(pair.proxy, true);
                return pair;
            };
            globalThis.Proxy = new View(View, {
                construct(_, args) {
                    const proxy = new View(args[0], args[1]);
                    proxies.set(proxy, true);
                    return proxy;
                }
            });
            const systems = create(null);
            let active, services = create(null);
            function schema(fields) {
                const result = create(null);
                for (const [k,v] of Object.entries(fields)) {
                    if (typeof v !== 'string' && !types.has(v)) throw Error('Unknown field type');
                    result[k] = types.get(v) ?? v;
                }
                return result;
            }
            function inspect(obj) {
                if (proxies.has(obj)) throw Error('Proxy is not a plain record');
                if (views.has(obj)) return 'view';
                if (handles.has(obj)) throw Error('Opaque entity handle');
                if (types.has(obj) || refs.has(obj)) throw Error('Opaque value');
                const array = isArray(obj), proto = getPrototypeOf(obj);
                if (array ? proto !== arrayProto : proto !== null && proto !== objectProto)
                    throw Error('Unexpected record prototype');
                const keys = ownKeys(obj);
                if (array && (obj.length > 4096 || keys.length !== obj.length + 1)) throw Error('Invalid array');
                if (!array && keys.length > 4096) throw Error('Oversized record');
                for (let i=0; i<keys.length; i++) {
                    const k = keys[i], d = getOwnPropertyDescriptor(obj,k);
                    if (array && k === 'length') continue;
                    if (typeof k !== 'string' || !hasOwn(d,'value') || !d.enumerable || (array && k !== ''+i))
                        throw Error('Invalid array or record property');
                }
                return array ? 'array' : 'record';
            }
            function validateState(root) {
                const seen = new SetType();
                function visit(obj, depth) {
                    if (depth > 64 || obj == null || typeof obj === 'function') throw Error('Invalid state');
                    if (typeof obj !== 'object') return;
                    if (seenHas(seen,obj) || inspect(obj) === 'view') throw Error('Cyclic, shared or opaque state');
                    seenAdd(seen,obj);
                    const keys = ownKeys(obj);
                    for (let i=0; i<keys.length; i++) visit(getOwnPropertyDescriptor(obj,keys[i]).value, depth+1);
                }
                visit(root, 0);
            }
            function live(token) { if (!token || token !== active) throw Error('Expired ECS context'); }
            function* rows(begin) {
                const token = active, {index, columns} = begin();
                while (true) {
                    live(token);
                    if (!host.next(index)) return;
                    let valid = true;
                    function check() { live(token); if (!valid) throw Error('Expired row.'); }
                    function view(col, prefix='') {
                        function path(field) {
                            check();
                            if (typeof field !== 'string' || !field.trim() || field.includes('.')) throw Error('Invalid field name');
                            return prefix + field;
                        }
                        const obj = new View(create(null), {
                            get(_, field) {
                                const key = path(field), value = host.read(index, col, key);
                                return value === undefined ? view(col, key+'.') : value;
                            },
                            set(_, field, value) { host.write(index, col, path(field), value); return true; }
                        });
                        views.set(obj, () => { check(); return host.copy(index, col, prefix); });
                        return obj;
                    }
                    try {
                        if (columns === null) yield view(0);
                        else {
                            const handle = freeze(create(null));
                            handles.set(handle, {index,check});
                            const values = [handle];
                            for (let i=0; i<columns; i++) values.push(view(i));
                            yield values;
                        }
                    } finally { valid = false; }
                }
            }
            function change(handle, name, data) {
                const row = handles.get(handle);
                if (!row) throw Error('Invalid structural command');
                row.check();
                host.change(row.index, name, data);
            }
            const execute = install(id,
                (name,fields,evt) => host.component(name,schema(fields),evt),
                (name,phase,queries,...args) => { host.system(name,phase,queries,...args); systems[name]=queries; },
                (name,values,base,fields) => {
                    host.type(name,values,base,fields && schema(fields));
                    types.set(values,name);
                    return values;
                },
                key => host.asset(key), () => {active = null;}, defaults => host.state(defaults),
                (key,evt,name) => {
                    const q = evt ? null : systems[name].find(q => q.name === key);
                    return {index:host.open(key,evt),columns:evt ? null : q.read.length+q.write.length};
                },
                rows, change, change, (name,data) => host.emit(name,data),
                obj => { if (!views.has(obj)) throw Error('Expected a component view'); return views.get(obj)(); },
                row => host.nextBlock(row.index));
            return {
                inspect, validateState, record:()=>create(null), array:()=>[], buffer:n=>new Buffer(n),
                box(value) { const obj=freeze(create(null)); refs.set(obj,value); return obj; },
                unbox:obj=>refs.get(obj),
                bind(group,name,i) {
                    const token = services;
                    (services[group] ??= create(null))[name] = (...args) => {
                        live(token);
                        return host.service(i,args);
                    };
                },
                run(name,dt) {
                    active=services;
                    services=create(null);
                    try { execute(name,dt,active); } finally { active=null; }
                }
            };
        }
        """;

    public sealed class Runtime : IScriptRuntime
    {
        internal Runtime() { }
        private readonly V8ScriptEngine _vm = new(V8ScriptEngineFlags.DisableGlobalMembers);
        private readonly List<ScriptSystem> _systems = [];
        private readonly List<ScriptComponent> _components = [];
        private readonly Dictionary<string, FieldType> _types = Enum.GetValues<FieldKind>()
            .Where(k => k != FieldKind.Struct).ToDictionary(k => k.ToString().ToLowerInvariant(), FieldType.Scalar);

        private readonly List<(IEcsCursor Cursor, ScriptQuery? Query)> _rows = [];
        private ScriptObject _api = null!;
        private ScriptObject? _state;
        private IEcsCall? _ecs;
        private ScriptSystem? _active;
        private bool _disposed;
        public ScriptBindings Bindings { get; } = new();
        public IReadOnlyList<ScriptSystem> Systems => _systems.AsReadOnly();
        public IReadOnlyList<ScriptComponent> Components => _components.AsReadOnly();
        public V8RuntimeHeapInfo HeapInfo => _vm.GetRuntimeHeapInfo();

        internal void Initialize(string id, ServiceValue restored)
        {
            var host = (ScriptObject)_vm.Evaluate("Object.create(null)");
            host["component"] = (Func<string, ScriptObject, bool, string>)((name, fields, evt) =>
            {
                if (_components.Any(c => c.Id == name)) throw new InvalidDataException(name);
                _components.Add(new ScriptComponent(name, Schema(fields), evt));
                return name;
            });
            host["type"] = (Action<string, ScriptObject, object, object>)RegisterType;
            host["system"] = (Action<string, string, ScriptObject, ScriptObject, ScriptObject, ScriptObject, ScriptObject, ScriptObject>)RegisterSystem;
            host["asset"] = (Func<string, object>)(key => ToJs(Bindings.Asset(key)));
            host["state"] = (Func<ScriptObject, ScriptObject>)(defaults =>
            {
                if (_state != null) return _state;
                var initial = Snapshot(defaults);
                if (initial.Kind != ServiceKind.Struct) throw new InvalidDataException("Expected a state record.");
                return _state = restored.IsNull ? defaults : (ScriptObject)ToJs(restored.MergeDefaults(initial))!;
            });
            host["copy"] = (Func<int, int, string, object?>)((i, col, prefix) => ToJs(_rows[i].Cursor.Copy(col, prefix)));
            host["nextBlock"] = (Func<int, object?>)NextBlock;
            host["open"] = (Func<string, bool, int>)Open;
            host["next"] = (Func<int, bool>)(i =>
            {
                bool found = _rows[i].Cursor.Next(out int id);
                _entities[i] = id;
                return found;
            });
            host["read"] = (Func<int, int, string, object>)((i, col, field) =>
            {
                var cursor = _rows[i].Cursor;
                return cursor.Type(col, field).Kind == FieldKind.Struct ? Undefined.Value : ToJs(cursor.Read(col, field));
            });
            host["write"] = (Action<int, int, string, object>)((i, col, field, raw) =>
            {
                var (cursor, query) = _rows[i];
                if (query == null || query.Columns[col].ReadOnly) throw new InvalidOperationException("Readonly column.");
                var value = Scalar(raw);
                cursor.Write(col, field, value);
            });
            host["change"] = (Action<int, string, object>)((i, name, data) =>
            {
                var cursor = _rows[i].Cursor;
                if (data is Undefined) cursor.Remove(_entities[i], name);
                else cursor.Add(_entities[i], name, Payload((ScriptObject)data));
            });
            host["emit"] = (Action<string, ScriptObject>)((name, data) => Call.Emit(name, Payload(data)));
            host["service"] = (Func<int, ScriptObject, object?>)Service;
            _api = (ScriptObject)((ScriptObject)_vm.Evaluate(Bridge)).Invoke(false, host, id, _vm.Evaluate(JsBootstrap.Source));
            _restoring = !restored.IsNull;
        }

        private readonly Dictionary<int, EcsBatch> _blocks = new();
        private readonly Dictionary<int, List<ScriptObject>> _blockHandles = new();
        private object? NextBlock(int index)
        {
            var (cursor, query) = _rows[index];
            if (!_blocks.TryGetValue(index, out var batch)) _blocks.Add(index, batch = cursor.Batch());
            if (!_blockHandles.TryGetValue(index, out var handles)) _blockHandles.Add(index, handles = []);
            BatchField[]? fields;
            try { fields = batch.Next(); }
            finally
            {
                foreach (var handle in handles) handle.Dispose();
                handles.Clear();
            }
            if (fields == null) return null;
            var result = (ScriptObject)_api.InvokeMethod("array");
            handles.Add(result);
            var columns = new ScriptObject[query!.Columns.Length];
            for (int i = 0; i < columns.Length; i++) result[i] = columns[i] = (ScriptObject)_api.InvokeMethod("record");
            handles.AddRange(columns);
            var readers = new Func<double[]>[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                var array = (ITypedArray<double>)_api.InvokeMethod("buffer", field.Values.Length);
                handles.Add((ScriptObject)array);
                ulong count = (ulong)field.Values.Length;
                if (array.Write(field.Values, 0, count, 0) != count) throw new InvalidDataException("Short batch write.");
                columns[field.Column][field.Name] = array;
                readers[i] = () => array.ToArray();
            }
            batch.Stage(readers);
            return result;
        }

        private bool _restoring;
        private readonly List<int> _entities = [];
        private IEcsCall Call => _ecs ?? throw new InvalidOperationException("Missing ECS context.");
        private int Open(string key, bool evt)
        {
            var query = evt ? null : _active!.Queries.First(q => q.Name == key);
            _rows.Add((evt ? Call.Events(key) : Call.Open(key), query));
            _entities.Add(0);
            return _rows.Count - 1;
        }

        private static string Name(string name) => !string.IsNullOrWhiteSpace(name) && !name.Contains('.')
            ? name : throw new InvalidDataException("Invalid field name.");
        private static IEnumerable<object> Items(ScriptObject array)
        {
            int count = Convert.ToInt32(array["length"]);
            for (int i = 0; i < count; i++) yield return array[i];
        }
        private static ImmutableArray<string> Ids(ScriptObject array) => [.. Items(array).Cast<string>()];
        private ImmutableDictionary<string, FieldType> Schema(ScriptObject fields)
        {
            var schema = fields.PropertyNames.ToImmutableDictionary(Name, key => _types[(string)fields[key]]);
            return schema.Count > 0 ? schema : throw new InvalidDataException("Empty schema.");
        }
        private void RegisterType(string name, ScriptObject values, object scalar, object fields)
        {
            if (scalar is Undefined) _types.Add(name, FieldType.Struct(name, Schema((ScriptObject)fields)));
            else
            {
                var type = _types[(string)scalar];
                Int128 Constant(string key)
                {
                    var n = Scalar(values[key]);
                    type.Validate(n);
                    return n.Kind switch { FieldKind.F64 => checked((Int128)n.Number), FieldKind.U64 => n.Unsigned, _ => n.Signed };
                }
                _types.Add(name, FieldType.Enum(name, type.Kind, values.PropertyNames.ToImmutableDictionary(Name, Constant)));
            }
        }
        private void RegisterSystem(string name, string phase, ScriptObject queries, ScriptObject structural,
            ScriptObject emit, ScriptObject events, ScriptObject services, ScriptObject after)
        {
            if (_systems.Any(s => s.Name == name)) throw new InvalidDataException($"Duplicate system {name}.");
            var list = ImmutableArray.CreateBuilder<ScriptQuery>();
            foreach (ScriptObject q in Items(queries))
            {
                var read = Ids((ScriptObject)q["read"]).Select(id => new QueryColumn(id, true));
                var write = Ids((ScriptObject)q["write"]).Select(id => new QueryColumn(id, false));
                var query = new ScriptQuery((string)q["name"], [.. read, .. write], Ids((ScriptObject)q["with"]), Ids((ScriptObject)q["without"]));
                list.Add(query);

            }
            _systems.Add(new ScriptSystem(name, phase) { Queries = list.ToImmutable(), Structural = Ids(structural),
                Emit = Ids(emit), Events = Ids(events), Services = Ids(services), After = Ids(after) });
        }

        private FieldValue Scalar(object value) => value switch
        {
            bool b => FieldValue.FromBool(b),
            BigInteger n => n.Sign < 0 ? FieldValue.FromInt64((long)n) : FieldValue.FromUInt64((ulong)n),
            int or uint or double or float or long => FieldValue.FromNumber(Convert.ToDouble(value)),
            ScriptObject obj when _api.InvokeMethod("unbox", obj) is FieldValue reference => reference,
            _ => throw new InvalidDataException("Expected a scalar or host reference.")
        };
        private object ToJs(FieldValue value) => value.Kind switch
        {
            FieldKind.Bool => value.Boolean,
            FieldKind.U64 => new BigInteger(value.Unsigned),
            FieldKind.I64 => new BigInteger(value.Signed),
            FieldKind.Entity or FieldKind.Asset => _api.InvokeMethod("box", value),
            _ => value.Number
        };
        private object? ToJs(ServiceValue value)
        {
            switch (value.Kind)
            {
                case ServiceKind.Void: return null;
                case ServiceKind.String: return value.Text;
                case ServiceKind.Scalar: return ToJs(value.Scalar);
                case ServiceKind.Array:
                    var array = (ScriptObject)_api.InvokeMethod("array");
                    for (int i = 0; i < value.Items.Length; i++) array[i] = ToJs(value.Items[i]);
                    return array;
                default:
                    var record = (ScriptObject)_api.InvokeMethod("record");
                    foreach (var (key, field) in value.Fields) record[key] = ToJs(field);
                    return record;
            }
        }
        private ServiceValue Snapshot(ScriptObject obj)
        {
            try
            {
                _api.InvokeMethod("validateState", obj);
                return Copy(obj, null);
            }
            catch (ScriptEngineException ex) { throw new InvalidDataException(ex.Message, ex); }
        }
        private ServiceValue Copy(object? value, ServiceType? type, int depth = 0)
        {
            if (depth > 64 || value is Undefined) throw new InvalidDataException("Invalid or excessively nested value.");
            if (value == null) return type?.Nullable == true ? ServiceValue.Null : throw new InvalidDataException("Unexpected null.");
            if (value is string text) return ServiceValue.From(text);
            if (value is not ScriptObject obj) return ServiceValue.From(Scalar(value));
            if (_api.InvokeMethod("unbox", obj) is FieldValue field) return ServiceValue.From(field);
            var kind = (string)_api.InvokeMethod("inspect", obj);
            if (kind == "array") return ServiceValue.From(Items(obj).Select(v => Copy(v, type?.Element, depth + 1)).ToArray());
            var fields = new Dictionary<string, ServiceValue>();
            if (kind == "view")
            {
                if (type?.Kind != ServiceKind.Struct) throw new InvalidDataException("Expected a struct.");
                foreach (var member in type.Fields) fields.Add(member.Name, Copy(obj[member.Name], member.Type, depth + 1));
            }
            else foreach (string key in obj.PropertyNames)
                fields.Add(Name(key), Copy(obj[key], type?.Fields.FirstOrDefault(f => f.Name == key)?.Type, depth + 1));
            return ServiceValue.From(fields);
        }
        private Dictionary<string, FieldValue> Payload(ScriptObject data)
        {
            var result = new Dictionary<string, FieldValue>();
            void Flatten(ServiceValue record, string prefix)
            {
                if (record.Kind != ServiceKind.Struct || record.Fields.Count == 0) throw new InvalidDataException("Expected a nonempty payload.");
                foreach (var (name, value) in record.Fields)
                    if (value.Kind == ServiceKind.Scalar) result.Add(prefix + name, value.Scalar);
                    else Flatten(value, prefix + name + ".");
            }
            Flatten(Copy(data, null), "");
            return result;
        }
        private object? Service(int index, ScriptObject args)
        {
            var method = Bindings.Methods(_active!.Name)[index];
            var values = Items(args).Select((v, i) => i < method.Parameters.Length ? Copy(v, method.Parameters[i].Type)
                : throw new InvalidDataException("Too many arguments.")).ToArray();
            var result = method.Invoke(values);
            return method.Result.Kind == ServiceKind.Void ? Undefined.Value : ToJs(result);
        }
        internal void Load(ScriptSource source) => _vm.Execute(source.Path, source.Text);
        internal void Seal()
        {
            _api.InvokeMethod("run");
            if (_restoring && _state == null) throw new InvalidDataException("Reload removed mod.state.");
        }
        public ServiceValue CaptureState()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active != null) throw new InvalidOperationException("Cannot capture an active system.");
            return _state == null ? ServiceValue.Null : Snapshot(_state);
        }
        public void Execute(string system, double dt, IEcsCall? ecs = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active != null) throw new InvalidOperationException("Reentrant system execution.");
            _active = _systems.First(s => s.Name == system);
            _ecs = ecs;
            try
            {
                var methods = Bindings.Methods(system);
                for (int i = 0; i < methods.Count; i++) _api.InvokeMethod("bind", methods[i].Service, methods[i].Name, i);
                _api.InvokeMethod("run", system, dt);
                foreach (var batch in _blocks.Values) batch.Finish();
            }
            finally
            {
                _active = null;
                _ecs = null;
                _rows.Clear();
                _entities.Clear();
                _blocks.Clear();
                foreach (var handles in _blockHandles.Values)
                    foreach (var handle in handles) handle.Dispose();
                _blockHandles.Clear();
            }
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _state?.Dispose();
            _api?.Dispose();
            _vm.Dispose();
        }
    }
}
