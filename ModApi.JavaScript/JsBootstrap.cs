namespace ModApi.JavaScript;

internal static class JsBootstrap
{
    internal const string Source = """
        (prefix, component, system, type, asset, revoke, state, open, iterator, add, remove, emit, copy, nextBlock) => {
            'use strict';
            const systems = { __proto__: null };
            const { freeze, hasOwn } = Object;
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
                component: declare(false), event: declare(true), getComponent: id, getEvent: id, copy,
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
                    systems[name] = { execute, queries, structural, emissions, events };
                }
            });
            return (name, dt, services) => {
                if (preparing) { preparing = false; return; }
                const { execute, queries, structural, emissions, events } = systems[name];
                let active = true;
                const opened = new Set();
                function live() { check(active, 'Expired ECS context'); }
                function begin(key, event) {
                    live();
                    const query = queries.find(q => q.name === key);
                    check(event ? events.includes(key) : query, 'Undeclared query or event: ' + key);
                    const token = (event ? 'event:' : 'query:') + key;
                    check(!opened.has(token), 'Repeated query: ' + key);
                    opened.add(token);
                    return open(key, event, name);
                }
                function rows(key, event) {
                    const it = iterator(() => begin(key, event));
                    it[Symbol.iterator] = function() { return this; };
                    return it;
                }
                function batch(key) {
                    const row = begin(key, false);
                    let done = false;
                    return {
                        [Symbol.iterator]() { return this; },
                        next() {
                            live();
                            if (done) return {done};
                            done = true;
                            const value = nextBlock(row);
                            done = value == null;
                            return {done, value};
                        },
                        return() { done = true; return {done}; }
                    };
                }
                function change(fn, handle, type, fields) {
                    live();
                    check(structural.includes(type), 'Invalid structural command');
                    fn(handle, type, fields);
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
                    result = execute({ dt, batch, query: k => rows(k,false), events: k => rows(k,true), commands, services });
                } finally { active = false; revoke(); }
                check(!result?.then, 'Systems cannot suspend');
            };
        }
        """;
}
