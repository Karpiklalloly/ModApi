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
        private sealed class Row(IEcsCursor cursor, ScriptQuery? query)
        {
            private IEcsCursor? _cursor = cursor;
            public IEcsCursor Cursor => _cursor ?? throw new InvalidOperationException("Expired row.");
            public void Close() { _cursor = null; Blocks = null; }
            public ScriptQuery? Query { get; } = query;
            public int Step;
            public EcsBatch? Blocks;
        }

        private sealed class Entity(Engine engine, Row row, int step, int id) : Jint.Native.Object.ObjectInstance(engine)
        {
            public int Id => id;
            public IEcsCursor Cursor => row.Step == step ? row.Cursor : throw new InvalidOperationException("Expired row.");
        }

        private sealed class View(Runtime runtime, Row row, int step, int column, bool readOnly, string prefix)
            : Jint.Native.Object.ObjectInstance(runtime._engine)
        {
            private IEcsCursor Current => row.Step == step ? row.Cursor : throw new InvalidOperationException("Expired row.");

            public override JsValue Get(JsValue property, JsValue receiver)
            {
                var cursor = Current;
                string path = prefix + Name(property);
                if (cursor.Type(column, path).Kind == FieldKind.Struct)
                    return new View(runtime, row, step, column, readOnly, path + ".");
                var value = runtime.ToScript(cursor.Read(column, path));
                if (value.IsObject()) runtime._engine.Call(runtime._freeze, [value]);
                return value;
            }

            public override bool Set(JsValue property, JsValue value, JsValue receiver)
            {
                var cursor = Current;
                if (readOnly) throw new InvalidOperationException("Readonly column.");
                string path = prefix + Name(property);
                var field = runtime.FromScript(value);
                cursor.Write(column, path, field);
                return true;
            }

            public JsValue Snapshot() => runtime.ToScript(Current.Copy(column, prefix));
            public ServiceValue Copy(ServiceType type) => CopyView(Current, column, prefix, type);
        }
        private readonly List<Row> _rows = [];

        private JsValue? _state;
        private ServiceValue _restored;
        private readonly Dictionary<JsValue, FieldType> _types = new(ReferenceEqualityComparer.Instance);
        private readonly ConditionalWeakTable<JsValue, Reference> _references = new();
        private sealed record Reference(FieldValue Value);
        private IEcsCall? _ecs;
        private readonly JsValue _create, _freeze;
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

            IEcsCall Call() => _ecs ?? throw new InvalidOperationException("Missing ECS context.");
            _freeze = _engine.Evaluate("Object.freeze");
            _create = _engine.Evaluate("Object.create");
            _run = _engine.Call(_engine.Evaluate(JsBootstrap.Source), [modId,
                Fn("component", RegisterComponent), Fn("system", RegisterSystem), Fn("type", RegisterType),
                Fn("asset", a => ToScript(Bindings.Asset(a[0].AsString()))),
                Fn("revoke", _ => { _activeServices = null; return JsValue.Undefined; }),
                Fn("state", a =>
                {
                    if (_state != null) return _state;
                    if (a[0].GetType() != typeof(JsObject)) throw new InvalidDataException("Expected a state record.");
                    return _state = _restored.IsNull ? a[0] : ToScript(_restored.MergeDefaults(Snapshot(a[0])));
                }),
                Fn("open", a =>
                {
                    var name = a[0].AsString();
                    var query = a[1].AsBoolean() ? null : _systems[a[2].AsString()].Queries.First(q => q.Name == name);
                    _rows.Add(new Row(query == null ? Call().Events(name) : Call().Open(name), query));
                    return _rows.Count - 1;
                }),
                Fn("iterator", a => Iterator(a[0])),
                Fn("add", a =>
                {
                    var entity = (Entity)a[0];
                    entity.Cursor.Add(entity.Id, a[1].AsString(), Fields(a[2]));
                    return JsValue.Undefined;
                }),
                Fn("remove", a =>
                {
                    var entity = (Entity)a[0];
                    entity.Cursor.Remove(entity.Id, a[1].AsString());
                    return JsValue.Undefined;
                }),
                Fn("emit", a =>
                {
                    Call().Emit(a[0].AsString(), Fields(a[1]));
                    return JsValue.Undefined;
                }),
                Fn("copy", a => a.Length == 1 && a[0] is View view ? view.Snapshot() : throw new InvalidDataException("Expected a component view.")),
                Fn("nextBlock", a => NextBlock(_rows[(int)a[0].AsNumber()]))]);
        }

        private JsValue NextBlock(Row row)
        {
            var batch = row.Blocks ??= row.Cursor.Batch();
            if (batch.Next() is not { } fields) return JsValue.Null;
            var columns = new JsValue[row.Query!.Columns.Length];
            for (int i = 0; i < columns.Length; i++) columns[i] = Record();
            var readers = new Func<double[]>[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                var array = _engine.Intrinsics.Float64Array.Construct(field.Values);
                columns[field.Column].AsObject().CreateDataProperty(field.Name, array);
                readers[i] = () => array.AsFloat64Array();
            }
            batch.Stage(readers);
            return new JsArray(_engine, columns);
        }

        private JsObject Iterator(JsValue begin)
        {
            Row? row = null;
            bool done = false;
            JsObject Result(JsValue value)
            {
                var result = new JsObject(_engine);
                result.CreateDataProperty("done", done);
                result.CreateDataProperty("value", value);
                return result;
            }
            var iterator = new JsObject(_engine);
            iterator.CreateDataProperty("next", new ClrFunction(_engine, "next", (_, _) =>
            {
                if (done) return Result(JsValue.Undefined);
                done = true;
                row ??= _rows[(int)_engine.Call(begin).AsNumber()];
                var value = Next(row);
                done = value.IsUndefined();
                return Result(value);
            }));
            iterator.CreateDataProperty("return", new ClrFunction(_engine, "return", (_, args) =>
            {
                done = true;
                row?.Close();
                return Result(args.Length == 0 ? JsValue.Undefined : args[0]);
            }));
            return iterator;
        }

        private JsValue Next(Row row)
        {
            row.Step++;
            if (!row.Cursor.Next(out int id)) return JsValue.Undefined;
            if (row.Query == null) return new View(this, row, row.Step, 0, true, "");
            var columns = row.Query.Columns;
            var values = new JsValue[columns.Length + 1];
            var entity = new Entity(_engine, row, row.Step, id);
            entity.PreventExtensions();
            values[0] = entity;
            for (int i = 0; i < columns.Length; i++)
                values[i + 1] = new View(this, row, row.Step, i, columns[i].ReadOnly, "");
            return new JsArray(_engine, values);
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
                var query = new ScriptQuery(q.Get("name").AsString(), [.. read, .. write], Ids(q.Get("with")), Ids(q.Get("without")));
                queries.Add(query);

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
            if (type != null && value is View view) return view.Copy(type);
            if (value is Entity) throw new InvalidDataException("Opaque entity handle is not a record.");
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
            try
            {
                _engine.Call(_run, [system, dt, _activeServices]);
                foreach (var row in _rows) row.Blocks?.Finish();
            }
            finally
            {
                _activeServices = null;
                _ecs = null;
                foreach (var row in _rows) row.Close();
                _rows.Clear();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _engine.Dispose();
        }
    }
}
