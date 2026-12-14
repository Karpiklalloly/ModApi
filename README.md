# ModApi

**English** · [Русский](README.ru.md)

ModApi is a .NET 10 library for writing game systems in Lua and JavaScript. A mod can define a component, change a native C# component, and publish an event that another mod handles in a different language. The game keeps its own entity-component system (ECS), scheduler, and asset pipeline.

The goal is to let game developers build gameplay and mod authors extend it through the same API. For example, a server can run a Lua fire simulation without loading the JavaScript effects or audio assets used by the client.

**Status:** working prototype with a [Karpik.Engine integration test](ModApi.Karpik.Tests/Program.cs), not a drop-in replacement for the engine's entire modding stack. Run trusted mods only. Separate VMs isolate state, not untrusted code.

## Choose a backend

| Language in the manifest | Backend | When to use it |
|---|---|---|
| `lua` | [Lua-CSharp 0.5.8](ModApi.Lua/LuaBackend.cs) | Managed runtime for gameplay, row-by-row queries, and services. |
| `javascript` | [Jint 4.18.2](ModApi.JavaScript/JavaScriptBackend.cs) | Default JS engine. Prefer it for frequent component access from JS. No native V8 dependency. |
| `javascript` | [ClearScript V8 7.5.1.1](ModApi.V8/V8Backend.cs) | Optional native backend, packaged here for Linux x64. |

Lua and JavaScript mods can run in the same session. The host chooses **one** JS backend per session; the scripts and manifests stay the same. TypeScript must be compiled to JavaScript beforehand.

Each scripted mod has its own VM per simulation. Systems in the same VM run sequentially. The host can run independent VMs in parallel when their declared access does not conflict. Hot reload can replace code and add or remove systems while component schemas and the set of mods stay fixed. ECS data and `mod.state` survive; local variables and closures are recreated. If preparation fails, the previous revision stays active.

## Write two cooperating mods

The following example uses two script packages and the existing [fire.media asset package](ModApi.Karpik.Tests/Mods/fire.media). The host supplies `game:Health` (`current`), `game:Cell` (`x`, `y`), and an entity with `fire:Burning` (`seconds`). The client also exposes the `particles` service. These are game-specific bindings, not built-in ModApi components.

### 1. Lua: apply damage and emit an event

`fire/mod_info.json`

```json
{
  "id": "fire", "version": "1.0.0", "apiVersion": 1,
  "language": "lua",
  "entryPoints": { "shared": "scripts/shared/main.lua" }
}
```

`fire/scripts/shared/main.lua`

```lua
local Health = ecs.getComponent('game:Health')
local Cell = ecs.getComponent('game:Cell')
local Burning = ecs.component('Burning', { seconds = types.f32 })
local BurnedOut = ecs.event('BurnedOut', { x = types.i32, y = types.i32 })
local state = mod.state({ extinguished = 0 })

ecs.system('Burn', {
    phase = 'FixedUpdate',
    queries = { fires = { read = { Cell }, write = { Health, Burning } } },
    structural = { Burning },
    emit = { BurnedOut },
    execute = function(ctx)
        for entity, cell, hp, fire in ctx:query('fires') do
            local elapsed = math.min(ctx.dt, fire.seconds)
            hp.current = math.max(0, hp.current - 8 * elapsed)
            fire.seconds = fire.seconds - elapsed
            if fire.seconds == 0 then
                ctx.commands:remove(entity, Burning)
                ctx.commands:emit(BurnedOut, { x = cell.x, y = cell.y })
                state.extinguished = state.extinguished + 1
            end
        end
    end
})
```

With 10 HP, 0.125 seconds of burning left, and a 0.25-second tick, the entity loses **1 HP**, not 2. Field writes are immediate. The host applies structural commands and publishes events after the system succeeds.

### 2. JavaScript: show a client-side effect

`fire.fx/mod_info.json`

```json
{
  "id": "fire.fx", "version": "1.0.0", "apiVersion": 1,
  "language": "javascript",
  "entryPoints": { "client": "scripts/client/main.js" },
  "dependencies": { "client": [{ "id": "fire" }, { "id": "fire.media" }] }
}
```

`fire.fx/scripts/client/main.js`

```js
const burnedOut = ecs.getEvent('fire:BurnedOut');
const spark = assets.ref('fire.media:fx/spark');

ecs.system('ShowLastSpark', {
    phase: 'Presentation',
    events: [burnedOut],
    services: ['particles'],
    execute(ctx) {
        for (const event of ctx.events(burnedOut)) {
            ctx.services.particles.spawn(spark, event.x, event.y);
        }
    }
});
```

The client selects `fire.fx` as a root; its dependencies bring in the simulation and assets. The server selects only `fire`. JavaScript imports the Lua event by ID instead of registering it again. For a larger example with fire spreading between cells, see the [Lua producer](ModApi.Karpik.Tests/Mods/fire/scripts/shared/main.lua) and [JS consumer](ModApi.Karpik.Tests/Mods/fire.fx/scripts/client/main.js).

## Process entities

Each row yields the entity, then `read` columns, then `write` columns. Do not retain a row or component reference after advancing the iterator or leaving the system. Each named query can be consumed once per system call.

```js
ecs.system('Pair', {
    phase: 'FixedUpdate',
    queries: { targets: { read: ['game:BurnRate'], write: ['game:Health'] } },
    execute(ctx) {
        for (const [, fire, hp] of ctx.query('targets')) {
            hp.current -= fire.rate * ctx.dt;
        }
    }
});
```

`query` writes immediately. Use `ecs.copy(hp)` on a live row to keep a detached copy, including nested structures. Entity and asset references still refer to the original objects.

For bulk updates, use `batch` instead of `query` on the same declaration. Blocks contain up to 1,024 rows, `read` then `write` columns, without entity handles. The Karpik adapter supports flat `i32`, `f32` and `f64` fields.

```js
for (const [fire, hp] of ctx.batch('targets')) {
    for (let i = 0; i < hp.current.length; i++) hp.current[i] -= fire.rate[i] * ctx.dt;
}
```

```lua
for fire, hp in ctx:batch('targets') do
    for i = 1, #hp.current do hp.current[i] = hp.current[i] - fire.rate[i] * ctx.dt end
end
```

Edit the array elements, not the array bindings. Advancing commits the previous block. After `break` or `return`, pending blocks commit on successful system exit. System failure discards pending blocks. Readonly changes, invalid numbers or conflicting ECS writes reject the entire affected block. Earlier commits stand. Retained arrays are detached after commit.

## Performance

Median milliseconds per pass over `BurnRate` and `Health`. Use `--bench` for 10,000 entities and `--bench-large` for 100,000 (3 warm-up ticks and 11 measured ticks instead of 20 and 101).

| Backend | 10,000: query | 10,000: batch | 100,000: query | 100,000: batch |
|---|---:|---:|---:|---:|
| Lua | 10.55 | 2.38 | 103.76 | 24.61 |
| Jint | 22.40 | 14.16 | 199.33 | 147.79 |
| V8 | 221.59 | 2.54 | 2,215.00 | 21.96 |

Linux x64, Ryzen 5 4600H, .NET 10 Release, tiered compilation disabled, 20 warm-up ticks and 101 measured ticks. The [benchmark](ModApi.Karpik.Tests/Benchmark.cs) checks every entity. Timings exclude VM startup and scheduling; they are not frame times. In a separate idle-memory test, 16 prepared V8 isolates reported 28 MiB of physical heap in total, not total process memory. [Measurements and limitations](PLAN.md) · [Runtime notes](RUNTIMES.md) (Russian).

## Build and run

With the .NET 10 SDK, run the core and backend checks from the repository root. These do not require Karpik.Engine.

```sh
dotnet test ModApi.slnx -c Release
dotnet test ModApi.Tests -c Release -p:UseV8=true
```

The integration tests and benchmarks additionally require a **separately built Karpik.Engine** checkout. The [test project](ModApi.Karpik.Tests/ModApi.Karpik.Tests.csproj) references its Release assemblies and code generator. Set `KarpikRoot` to that checkout:

```sh
export KarpikRoot="$HOME/git/Karpik.Engine"
dotnet run --project ModApi.Karpik.Tests -c Release
DOTNET_TieredCompilation=0 dotnet run --project ModApi.Karpik.Tests -c Release -- --bench
DOTNET_TieredCompilation=0 dotnet run --project ModApi.Karpik.Tests -c Release -p:UseV8=true -- --bench
dotnet run --project ModApi.Karpik.Tests -c Release -p:UseV8=true -- --v8-memory
```

## Further reading

- [Package layout and dependencies](MOD_PACKAGES.md) · [ECS contract](ECS_CONTRACT.md) · [Service bindings](TYPE_BINDINGS.md) (Russian)
- [Integration test mods](ModApi.Karpik.Tests/Mods) · [Hot reload examples](ModApi.Karpik.Tests/ReloadMods) · [Benchmark scripts](ModApi.Karpik.Tests/BenchMods)
