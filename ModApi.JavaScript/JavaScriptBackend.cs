using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using Jint;
using Jint.Native;
using Jint.Runtime.Interop;
using ModApi.Core;
using ModApi.Core.Services;

namespace ModApi.JavaScript;

public sealed class JavaScriptBackend : IScriptLoader
{
    public string Language => "javascript";

    public ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken) =>
        PrepareAsync(modId, side, entries, cancellationToken, ServiceValue.Null);

    public ValueTask<IScriptRuntime> PrepareAsync(string modId, ExecutionSide side,
        ImmutableArray<ScriptSource> entries, CancellationToken cancellationToken, ServiceValue state)
    {
        var runtime = new Runtime(modId, state);
        var path = "bootstrap";
        try
        {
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

    private sealed class Runtime : IScriptRuntime
    {
        private readonly Engine _engine = new();
        private readonly JsValue _run;
        private readonly Dictionary<string, ScriptSystem> _systems = new();
        private readonly List<ScriptComponent> _components = [];
        private sealed class Row(IEcsCursor cursor)
        {
            public IEcsCursor Cursor { get; } = cursor;
            public Dictionary<JsValue, (int Column, string Prefix)> Views { get; } = new(ReferenceEqualityComparer.Instance);
        }
        private readonly List<Row> _rows = [];
        private JsValue? _state;
        private ServiceValue _restored;
        private readonly Dictionary<JsValue, FieldType> _types = new(ReferenceEqualityComparer.Instance);
        private readonly ConditionalWeakTable<JsValue, Reference> _references = new();
        private sealed record Reference(FieldValue Value);
        private IEcsCall? _ecs;
        private readonly JsValue _create;
        private JsValue? _activeServices;
        private Jint.Native.Object.ObjectInstance Record() => _engine.Call(_create, [JsValue.Null]).AsObject();
        private bool _disposed;
        public ScriptBindings Bindings { get; } = new();
        public IReadOnlyList<ScriptSystem> Systems { get; private set; } = [];
        public IReadOnlyList<ScriptComponent> Components => _components.AsReadOnly();

        public Runtime(string modId, ServiceValue state)
        {
            _restored = state;
            ClrFunction Fn(string name, Func<JsValue[], JsValue> fn) => new(_engine, name, (_, a) => fn(a));
            Row Current(JsValue[] a) => _rows[(int)a[0].AsNumber()];
            IEcsCursor Cursor(JsValue[] a) => Current(a).Cursor;
            IEcsCall Call() => _ecs ?? throw new InvalidOperationException("Missing ECS context.");
            _create = _engine.Evaluate("Object.create");
            _run = _engine.Call(_engine.Evaluate(Bootstrap), [modId,
                Fn("component", RegisterComponent), Fn("system", RegisterSystem), Fn("type", RegisterType),
                Fn("asset", a => ToScript(Bindings.Asset(a[0].AsString()))),
                Fn("revoke", _ => { _activeServices = null; return JsValue.Undefined; }),
                Fn("state", a =>
                {
                    if (_state != null) return _state;
                    if (a[0].GetType() != typeof(JsObject)) throw new InvalidDataException("Expected a state record.");
                    return _state = _restored.IsNull ? a[0] : ToScript(_restored.MergeDefaults(Snapshot(a[0])));
                }),
                Fn("view", a =>
                {
                    Current(a).Views.Add(a[3], ((int)a[1].AsNumber(), a[2].AsString()));
                    return a[3];
                }),
                Fn("release", a => { Current(a).Views.Clear(); return JsValue.Undefined; }),
                Fn("open", a =>
                {
                    var name = a[0].AsString();
                    _rows.Add(new Row(a[1].AsBoolean() ? Call().Events(name) : Call().Open(name)));
                    return _rows.Count - 1;
                }),
                Fn("next", a => Cursor(a).Next(out var e) ? (JsValue)e : JsValue.Undefined),
                Fn("read", a =>
                {
                    var cursor = Cursor(a);
                    var column = (int)a[1].AsNumber();
                    var path = a[2].AsString();
                    if (cursor.Type(column, path).Kind == FieldKind.Struct) return JsValue.Undefined;
                    return ToScript(cursor.Read(column, path));
                }),
                Fn("write", a =>
                {
                    var cursor = Cursor(a);
                    var column = (int)a[1].AsNumber();
                    var path = a[2].AsString();
                    var value = FromScript(a[3]);
                    cursor.Type(column, path).Validate(value);
                    cursor.Write(column, path, value);
                    return JsValue.Undefined;
                }),
                Fn("add", a =>
                {
                    Cursor(a).Add((int)a[1].AsNumber(), a[2].AsString(), Fields(a[3]));
                    return JsValue.Undefined;
                }),
                Fn("remove", a =>
                {
                    Cursor(a).Remove((int)a[1].AsNumber(), a[2].AsString());
                    return JsValue.Undefined;
                }),
                Fn("emit", a =>
                {
                    Call().Emit(a[0].AsString(), Fields(a[1]));
                    return JsValue.Undefined;
                })]);
        }

        private JsValue ToScript(FieldValue value)
        {
            if (value.Kind is FieldKind.Entity or FieldKind.Asset)
            {
                var handle = Record();
                _references.Add(handle, new Reference(value));
                return handle;
            }
            return value.Kind switch
            {
                FieldKind.Bool => value.Boolean,
                FieldKind.I64 => new JsBigInt(value.Signed),
                FieldKind.U64 => new JsBigInt(value.Unsigned),
                _ => value.Number
            };
        }

        private FieldValue FromScript(JsValue value)
        {
            if (value.IsBoolean()) return FieldValue.FromBool(value.AsBoolean());
            if (value.IsNumber()) return FieldValue.FromNumber(value.AsNumber());
            if (value.IsBigInt())
            {
                var n = (BigInteger)value.ToObject()!;
                return n.Sign < 0 ? FieldValue.FromInt64((long)n) : FieldValue.FromUInt64((ulong)n);
            }
            if (_references.TryGetValue(value, out var reference)) return reference.Value;
            throw new InvalidDataException("Expected a number, boolean, BigInt or host reference.");
        }

        private static string Name(JsValue key)
        {
            var name = key.AsString();
            return !string.IsNullOrWhiteSpace(name) && !name.Contains('.') ? name : throw new InvalidDataException("Invalid field name.");
        }

        private Dictionary<string, FieldValue> Fields(JsValue payload)
        {
            var result = new Dictionary<string, FieldValue>(StringComparer.Ordinal);
            void Flatten(JsValue record, string prefix, int depth)
            {
                if (depth > 64 || record.IsArray()) throw new InvalidDataException("Invalid or excessively nested payload.");
                int start = result.Count;
                foreach (var (key, descriptor) in record.AsObject().GetOwnProperties())
                {
                    var path = prefix + Name(key);
                    var value = descriptor.Value;
                    if (value.IsObject() && !_references.TryGetValue(value, out _)) Flatten(value, path + ".", depth + 1);
                    else result.Add(path, FromScript(value));
                }
                if (start == result.Count) throw new InvalidDataException("Empty payload.");
            }
            Flatten(payload, "", 0);
            return result;
        }

        private static readonly Dictionary<string, FieldType> Scalars = Enum.GetValues<FieldKind>()
            .Where(k => k != FieldKind.Struct).ToDictionary(k => k.ToString().ToLowerInvariant(), FieldType.Scalar);

        private ImmutableDictionary<string, FieldType> Schema(JsValue fields) => fields.AsObject().GetOwnProperties()
            .ToImmutableDictionary(p => Name(p.Key), p => p.Value.Value.IsString()
                ? Scalars[p.Value.Value.AsString()] : _types[p.Value.Value]);

        private JsValue RegisterType(JsValue[] args)
        {
            var id = args[0].AsString();
            var handle = args[1];
            if (_types.Values.Any(t => t.Id == id)) throw new InvalidDataException($"Duplicate type {id}.");
            if (args[2].IsUndefined()) _types.Add(handle, FieldType.Struct(id, Schema(args[3])));
            else
            {
                var scalar = Scalars[args[2].AsString()];
                Int128 Constant(JsValue constant)
                {
                    var value = FromScript(constant);
                    scalar.Validate(value);
                    if (value.Kind == FieldKind.F64) return checked((Int128)value.Number);
                    return value.Kind == FieldKind.U64 ? value.Unsigned : value.Signed;
                }
                var values = handle.AsObject().GetOwnProperties().ToImmutableDictionary(p => Name(p.Key), p => Constant(p.Value.Value));
                _types.Add(handle, FieldType.Enum(id, scalar.Kind, values));
            }
            return handle;
        }

        private JsValue RegisterComponent(JsValue[] args)
        {
            var id = args[0].AsString();
            var fields = Schema(args[1]);
            if (fields.Count == 0 || _components.Any(c => c.Id == id)) throw new InvalidDataException(id);
            _components.Add(new ScriptComponent(id, fields, args[2].AsBoolean()));
            return id;
        }

        private JsValue RegisterSystem(JsValue[] args)
        {
            static ImmutableArray<string> Ids(JsValue value) => [.. value.AsArray().Select(v => v.AsString())];
            var queries = ImmutableArray.CreateBuilder<ScriptQuery>();
            foreach (var q in args[2].AsArray())
            {
                var read = Ids(q.Get("read")).Select(id => new QueryColumn(id, true));
                var write = Ids(q.Get("write")).Select(id => new QueryColumn(id, false));
                queries.Add(new ScriptQuery(q.Get("name").AsString(), [.. read, .. write],
                    Ids(q.Get("with")), Ids(q.Get("without"))));
            }
            var system = new ScriptSystem(args[0].AsString(), args[1].AsString())
            {
                Queries = queries.ToImmutable(), Structural = Ids(args[3]), Emit = Ids(args[4]), Events = Ids(args[5]),
                Services = Ids(args[6]), After = Ids(args[7])
            };
            _systems.Add(system.Name, system);
            return JsValue.Undefined;
        }

        public void Load(ScriptSource source) => _engine.Execute(source.Text, source.Path);
        public void Seal()
        {
            _engine.Call(_run);
            if (!_restored.IsNull && _state == null) throw new InvalidDataException("Reload removed mod.state.");
            _restored = ServiceValue.Null;
            Systems = _systems.Values.ToImmutableArray();
        }

        public ServiceValue CaptureState()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeServices != null) throw new InvalidOperationException("Cannot capture an active system.");
            return _state == null ? ServiceValue.Null : Snapshot(_state);
        }

        private ServiceValue Snapshot(JsValue state) => Copy(state, null, new(ReferenceEqualityComparer.Instance));

        // Read only ordinary own data descriptors. Proxy traps, accessors and inherited
        // properties must never run during service conversion or a reload barrier.
        private ServiceValue Copy(JsValue value, ServiceType? type, HashSet<JsValue>? seen = null, int depth = 0)
        {
            if (depth > 64 || value.IsUndefined()) throw new InvalidDataException("Undefined or excessively nested value.");
            if (value.IsNull()) return type?.Nullable == true ? ServiceValue.Null : throw new InvalidDataException("Unexpected null.");
            if (value.IsString()) return ServiceValue.From(value.AsString());
            if (!value.IsObject()) return ServiceValue.From(FromScript(value));
            if (_references.TryGetValue(value, out var reference))
                return seen == null ? ServiceValue.From(reference.Value) : throw new InvalidDataException("Opaque reference in state.");
            if (_types.ContainsKey(value) || seen != null && !seen.Add(value))
                throw new InvalidDataException("Opaque, cyclic or shared state object.");

            if (value.GetType() == typeof(JsArray))
            {
                var array = (JsArray)value;
                if (type != null && (type.Kind != ServiceKind.Array || type.Element!.Kind == ServiceKind.Array) ||
                    array.Length > ServiceValue.MaxItems || !ReferenceEquals(array.Prototype, _engine.Intrinsics.Array.PrototypeObject))
                    throw new InvalidDataException("Invalid or oversized array.");
                var items = new ServiceValue[array.Length];
                int count = 0;
                foreach (var (key, descriptor) in array.GetOwnProperties())
                {
                    if (!key.IsString() || !descriptor.IsDataDescriptor()) throw new InvalidDataException("Invalid array property.");
                    var name = key.AsString();
                    if (name == "length") continue;
                    if (!uint.TryParse(name, out uint i) || i >= items.Length || i.ToString() != name ||
                        type != null && descriptor.Value.IsNull()) throw new InvalidDataException("Invalid array element.");
                    items[i] = Copy(descriptor.Value, type?.Element, seen, depth + 1);
                    count++;
                }
                if (count != items.Length) throw new InvalidDataException("Sparse array.");
                return ServiceValue.From(items);
            }
            if (type != null && type.Kind != ServiceKind.Struct) throw new InvalidDataException("Unexpected object argument.");
            if (type != null && value.GetType() != typeof(JsObject))
                foreach (var row in _rows)
                    if (row.Views.TryGetValue(value, out var view))
                        return CopyView(row.Cursor, view.Column, view.Prefix, type);
            if (value.GetType() != typeof(JsObject)) throw new InvalidDataException("Expected a plain record.");
            var record = (JsObject)value;
            if (record.Prototype != null && !ReferenceEquals(record.Prototype, _engine.Intrinsics.Object.PrototypeObject))
                throw new InvalidDataException("Unexpected record prototype.");
            var fields = new Dictionary<string, ServiceValue>(StringComparer.Ordinal);
            foreach (var (key, descriptor) in record.GetOwnProperties())
            {
                if (!key.IsString() || !descriptor.IsDataDescriptor() || fields.Count >= ServiceValue.MaxItems)
                    throw new InvalidDataException("Invalid record property.");
                var name = key.AsString();
                var fieldType = type == null ? null : type.Fields.FirstOrDefault(f => f.Name == name)?.Type
                    ?? throw new InvalidDataException($"Unknown field {name}.");
                fields.Add(name, Copy(descriptor.Value, fieldType, seen, depth + 1));
            }
            return ServiceValue.From(fields);
        }

        private static ServiceValue CopyView(IEcsCursor cursor, int column, string prefix, ServiceType type)
        {
            var fields = new Dictionary<string, ServiceValue>(StringComparer.Ordinal);
            foreach (var field in type.Fields)
            {
                string path = prefix + field.Name;
                fields.Add(field.Name, field.Type.Kind == ServiceKind.Struct
                    ? CopyView(cursor, column, path + ".", field.Type)
                    : ServiceValue.From(cursor.Read(column, path)));
            }
            return ServiceValue.From(fields);
        }

        private JsValue ToScript(ServiceValue value)
        {
            switch (value.Kind)
            {
                case ServiceKind.Void: return JsValue.Null;
                case ServiceKind.String: return value.Text;
                case ServiceKind.Scalar or ServiceKind.Enum: return ToScript(value.Scalar);
                case ServiceKind.Array: return new JsArray(_engine, Array.ConvertAll(value.Items, ToScript));
                case ServiceKind.Struct:
                    var result = new JsObject(_engine);
                    foreach (var (name, field) in value.Fields) result.CreateDataProperty(name, ToScript(field));
                    return result;
                default: throw new InvalidDataException("Unsupported service result.");
            }
        }

        private JsValue Services(ScriptSystem system)
        {
            // Null prototypes keep user-defined setters out of capability construction.
            var services = Record();
            if (system.Services.IsEmpty) return services;
            foreach (var method in Bindings.Methods(system.Name))
            {
                if (!system.Services.Contains(method.Service)) throw new InvalidOperationException("Undeclared service.");
                if (services.Get(method.Service) is not Jint.Native.Object.ObjectInstance group)
                {
                    group = Record();
                    services.Set(method.Service, group, true);
                }
                group.Set(method.Name, new ClrFunction(_engine, method.Name, (_, args) =>
                {
                    if (!ReferenceEquals(_activeServices, services)) throw new InvalidOperationException("Expired service context.");
                    if (args.Length > method.Parameters.Length) throw new InvalidDataException("Too many arguments.");
                    var values = new ServiceValue[args.Length];
                    for (int i = 0; i < args.Length; i++) values[i] = Copy(args[i], method.Parameters[i].Type);
                    var result = method.Invoke(values);
                    return method.Result.Kind == ServiceKind.Void ? JsValue.Undefined : ToScript(result);
                }), true);
            }
            return services;
        }

        public void Execute(string system, double dt, IEcsCall? ecs = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeServices != null) throw new InvalidOperationException("Reentrant system execution.");
            _activeServices = Services(_systems[system]);
            _ecs = ecs;
            try { _engine.Call(_run, [system, dt, _activeServices]); }
            finally { _activeServices = null; _ecs = null; _rows.Clear(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _engine.Dispose();
        }
    }

    private const string Bootstrap = """
        (prefix, component, system, type, asset, revoke, state, view, release, open, next, read, write, add, remove, emit) => {
            'use strict';
            const systems = { __proto__: null };
            const { freeze, hasOwn, create } = Object;
            const View = Proxy;
            // Frozen handles cannot become plain records accepted by state or service conversion.
            const entityPrototype = freeze(create(null));
            let preparing = true;
            function check(ok, reason) { if (!ok) throw new Error(reason); }
            function id(value) {
                check(typeof value === 'string' && value.trim().length, 'Expected nonempty ID');
                return value;
            }
            function declaration(name) {
                check(preparing && !id(name).includes(':'), 'Invalid or late declaration');
            }
            function record(value) {
                check(value && typeof value === 'object' && !Array.isArray(value), 'Expected a record');
                return value;
            }
            function ids(values = []) {
                check(Array.isArray(values), 'Expected an array of IDs');
                return Array.from(values, id);
            }
            const declare = event => (name, fields) => {
                declaration(name);
                return component(prefix + ':' + name, record(fields), event);
            };
            globalThis.types = Object.freeze({
                bool: 'bool', i8: 'i8', u8: 'u8', i16: 'i16', u16: 'u16', i32: 'i32', u32: 'u32',
                i64: 'i64', u64: 'u64', f32: 'f32', f64: 'f64', entity: 'entity', asset: 'asset',
                enum(name, base, values) {
                    declaration(name);
                    return type(prefix + ':' + name, Object.freeze({...record(values)}), id(base));
                },
                struct(name, fields) {
                    declaration(name);
                    return type(prefix + ':' + name, Object.freeze({}), undefined, record(fields));
                }
            });
            globalThis.assets = freeze({ ref(key) {
                check(preparing, 'assets.ref is a declaration');
                return freeze(asset(id(key)));
            }});
            globalThis.mod = Object.freeze({ state(defaults) {
                check(preparing, 'mod.state is a declaration');
                return state(defaults);
            }});
            globalThis.ecs = Object.freeze({
                component: declare(false), event: declare(true), getComponent: id, getEvent: id,
                system(name, spec) {
                    declaration(name);
                    const {phase, execute} = spec;
                    check(typeof execute === 'function', 'Missing execute callback');
                    const queries = Object.entries(record(spec.queries ?? {})).map(([key, q]) => {
                        for (const field of Object.keys(record(q)))
                            check(['read','write','with','without'].includes(field), 'Unsupported query filter');
                        const query = { name: id(key), read: ids(q.read), write: ids(q.write),
                            with: ids(q.with), without: ids(q.without) };
                        const all = [...query.read, ...query.write, ...query.with, ...query.without];
                        check(all.length && new Set(all).size === all.length, 'Empty or duplicate query');
                        return query;
                    });
                    const structural = ids(spec.structural), emissions = ids(spec.emit), events = ids(spec.events);
                    const services = hasOwn(spec, 'services') ? ids(spec.services) : [];
                    const after = hasOwn(spec, 'after') ? ids(spec.after) : [];
                    system(name, id(phase), queries, structural, emissions, events, services, after);
                    systems[name] = { execute, queries, structural, emissions, events, exposeViews: services.length !== 0 };
                }
            });
            return (name, dt, services) => {
                if (preparing) { preparing = false; return; }
                const { execute, queries, structural, emissions, events, exposeViews } = systems[name];
                let active = true;
                const entities = structural.length ? new WeakMap() : null;
                const opened = new Set();
                function live() { check(active, 'Expired ECS context'); }
                function* rows(key, event) {
                    live();
                    const query = queries.find(q => q.name === key);
                    check(event ? events.includes(key) : query, 'Undeclared query or event: ' + key);
                    const token = (event ? 'event:' : 'query:') + key;
                    check(!opened.has(token), 'Repeated query: ' + key);
                    opened.add(token);
                    const cursor = open(key, event);
                    const columns = event ? 1 : query.read.length + query.write.length;
                    while (true) {
                        live();
                        const entity = next(cursor);
                        if (entity === undefined) return;
                        let current = true;
                        function validate() { live(); check(current, 'Expired row.'); }
                        function proxy(column, prefix = '') {
                            function path(field) {
                                check(!id(field).includes('.'), 'Invalid field name');
                                return prefix + field;
                            }
                            const result = new View(create(null), {
                                get(_, field) {
                                    validate();
                                    const key = path(field);
                                    const value = read(cursor, column, key);
                                    if (value === undefined) return proxy(column, key + '.');
                                    return typeof value === 'object' ? Object.freeze(value) : value;
                                },
                                set(_, field, value) {
                                    validate();
                                    check(!event && column >= query.read.length, 'Readonly column.');
                                    write(cursor, column, path(field), value);
                                    return true;
                                }
                            });
                            return exposeViews ? view(cursor, column, prefix, result) : result;
                        }
                        try {
                            if (event) yield proxy(0);
                            else {
                                const handle = freeze(create(entityPrototype));
                                if (entities) entities.set(handle, { cursor, entity, validate });
                                const row = [handle];
                                for (let i = 0; i < columns; i++) row.push(proxy(i));
                                yield row;
                            }
                        } finally { current = false; if (active && exposeViews) release(cursor); }
                    }
                }
                function change(fn, handle, type, fields) {
                    live();
                    const row = entities && entities.get(handle);
                    check(row && structural.includes(type), 'Invalid structural command');
                    row.validate();
                    fn(row.cursor, row.entity, type, fields);
                }
                const commands = {
                    add(e,t,fields) { change(add,e,t,record(fields)); },
                    remove(e,t) { change(remove,e,t); },
                    emit(t,fields) {
                        live();
                        check(emissions.includes(t), 'Undeclared event');
                        emit(t, record(fields));
                    }
                };
                let result;
                try {
                    result = execute({ dt, query: k => rows(k,false), events: k => rows(k,true), commands, services });
                } finally { active = false; revoke(); }
                check(!result?.then, 'Systems cannot suspend');
            };
        }
        """;
}
