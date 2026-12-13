# API автора мода: распространение огня

Проект для обсуждения, не реализованный API. Два варианта одного пакета `fire` для локальной игры. Загружается один из них. Имена сервисов, фаз и игровых компонентов иллюстративны, не предполагают наличия таких методов в Karpik.Engine.

## Правила игры

Игра предоставляет `game:Health` (`current`), `game:Cell` (целые `x`, `y`), тег `game:Flammable` и начальный очаг с `fire:Burning` (положительное `seconds`). Все горючие объекты имеют здоровье и клетку. За фиксированный тик огонь наносит 8 единиц урона в секунду и поджигает живых горючих соседей по четырём сторонам на 3 секунды. Даже последний неполный тик распространяет огонь. Потухший объект может загореться снова, погибший — нет.

| Когда | Система | Видимый результат |
|---|---|---|
| FixedUpdate | `Burn` | Урон сразу. Добавление и удаление компонентов, публикация событий — после успешного вызова `Burn` (см. [контракт ECS](<ECS_CONTRACT.md>)). |
| Следующий FixedUpdate | `Burn` | Новые очаги впервые наносят урон. За тик огонь проходит не больше одной клетки. |
| Ближайший Presentation | `ShowIgnition` | Одна вспышка и звук на каждое новое возгорание, даже если между кадрами прошло несколько тиков. |

## Lua

```lua
local Health = ecs.getComponent("game:Health")
local Cell = ecs.getComponent("game:Cell")
local Flammable = ecs.getComponent("game:Flammable")
local Burning = ecs.component("Burning", { seconds = types.f32 })
local Ignited = ecs.event("Ignited", { x = types.i32, y = types.i32 })
local state = mod.state({ ignitions = 0 })
local spark = assets.ref("fx/spark")
local crackle = assets.ref("audio/ignite")

ecs.system("Burn", {
    phase = "FixedUpdate",
    queries = {
        fires = { read = { Cell }, write = { Health, Burning } },
        fuel = { read = { Cell, Health }, with = { Flammable }, without = { Burning } }
    },
    structural = { Burning }, emit = { Ignited },
    execute = function(ctx)
        local hot = {}
        for e, cell, hp, fire in ctx:query("fires") do
            if hp.current > 0 then
                hot[cell.x] = hot[cell.x] or {}
                hot[cell.x][cell.y] = true
                hp.current = math.max(0, hp.current - 8 * math.min(ctx.dt, fire.seconds))
            end
            fire.seconds = math.max(0, fire.seconds - ctx.dt)
            if fire.seconds == 0 or hp.current <= 0 then
                ctx.commands:remove(e, Burning)
            end
        end
        local function lit(x, y) return hot[x] and hot[x][y] end
        for e, cell, hp in ctx:query("fuel") do
            local x, y = cell.x, cell.y
            if hp.current > 0 and (lit(x-1,y) or lit(x+1,y) or lit(x,y-1) or lit(x,y+1)) then
                ctx.commands:add(e, Burning, { seconds = 3 })
                ctx.commands:emit(Ignited, { x = x, y = y })
                state.ignitions = state.ignitions + 1
            end
        end
    end
})

ecs.system("ShowIgnition", {
    phase = "Presentation",
    events = { Ignited }, services = { "particles", "audio" },
    execute = function(ctx)
        for ev in ctx:events(Ignited) do
            ctx.services.particles:spawn(spark, ev.x, ev.y)
            ctx.services.audio:play(crackle, ev.x, ev.y)
        end
    end
})
```

## JavaScript

```js
const Health = ecs.getComponent("game:Health");
const Cell = ecs.getComponent("game:Cell");
const Flammable = ecs.getComponent("game:Flammable");
const Burning = ecs.component("Burning", { seconds: types.f32 });
const Ignited = ecs.event("Ignited", { x: types.i32, y: types.i32 });
const state = mod.state({ ignitions: 0 });
const spark = assets.ref("fx/spark");
const crackle = assets.ref("audio/ignite");

ecs.system("Burn", {
    phase: "FixedUpdate",
    queries: {
        fires: { read: [Cell], write: [Health, Burning] },
        fuel: { read: [Cell, Health], with: [Flammable], without: [Burning] }
    },
    structural: [Burning], emit: [Ignited],
    execute(ctx) {
        const hot = new Map();
        for (const [e, cell, hp, fire] of ctx.query("fires")) {
            if (hp.current > 0) {
                if (!hot.has(cell.x)) hot.set(cell.x, new Set());
                hot.get(cell.x).add(cell.y);
                hp.current = Math.max(0, hp.current - 8 * Math.min(ctx.dt, fire.seconds));
            }
            fire.seconds = Math.max(0, fire.seconds - ctx.dt);
            if (fire.seconds === 0 || hp.current <= 0) ctx.commands.remove(e, Burning);
        }
        const lit = (x, y) => hot.get(x)?.has(y);
        for (const [e, cell, hp] of ctx.query("fuel")) {
            const { x, y } = cell;
            if (hp.current > 0 && (lit(x-1,y) || lit(x+1,y) || lit(x,y-1) || lit(x,y+1))) {
                ctx.commands.add(e, Burning, { seconds: 3 });
                ctx.commands.emit(Ignited, { x, y });
                state.ignitions++;
            }
        }
    }
});

ecs.system("ShowIgnition", {
    phase: "Presentation",
    events: [Ignited], services: ["particles", "audio"],
    execute(ctx) {
        for (const ev of ctx.events(Ignited)) {
            ctx.services.particles.spawn(spark, ev.x, ev.y);
            ctx.services.audio.play(crackle, ev.x, ev.y);
        }
    }
});
```

## Что обязан гарантировать адаптер

1. **Подготовка.** `ecs.component`, `ecs.event` и `ecs.system` добавляют декларации с префиксом пакета. `ecs.getComponent` и `assets.ref` возвращают символические ссылки. До активации проверяются зависимости, схемы, ключи ресурсов и доступность сервисов для стороны и фазы. Живые сервисы не вызываются. `assets.ref` не читает файл синхронно; движок разрешает ключ относительно пакета и управляет временем жизни ресурса.
2. **Запрос.** Строка результата: сущность, затем `read` в порядке объявления, затем `write`. `with` и `without` только фильтруют. Доступ `write` разрешает чтение. Внутри `fuel` запись в Health запрещена, хотя `fires` её разрешает. Для планировщика доступ всей системы к Health — запись. Ссылки на строки и компоненты действуют только до следующей итерации или выхода из вызова. В `hot` копируются числа, не прокси.
3. **Изменения.** Запись поля меняет существующий компонент. Структурные операции и события копируют данные в буфер ECS. Попытка использовать необъявленный ресурс — ошибка с ID мода и системы. В примере `Burn` — единственный структурный писатель `Burning`. Вместо перебора всех пар строится индекс горящих клеток, затем каждая цель проверяется один раз, даже между двумя очагами.
4. **События.** `ecs.event` описывает компонент-событие хоста, не отдельную шину. Для этого сценария необходима доставка до следующей фазы представления каждому читателю один раз. Координаты копируются сразу: объект может исчезнуть до показа. Это требование к адаптеру, а не утверждение о текущем сроке жизни событий Karpik. Если ECS очищает события в конце тика, нужен перенос данных средствами хоста. Сетевая доставка не подразумевается.
5. **Исполнение.** `ctx.dt` — секунды. Планировщик учитывает доступы к ECS, сервисам и эксклюзивный доступ к VM. `ctx.services` выдаёт только объявленные сервисы. Главный поток задаётся ограничениями сервиса, а не языком мода.
6. **Reload уровня 2.** `Burning`, ожидающие события ECS и `state.ignitions` сохраняются. Локальный индекс `hot` вычисляется заново. Изменение урона применяется на следующем тике. Смена схемы `Ignited` отклоняется до переключения. Для вынесения представления в отдельный JS-мод нужен импорт описания события по `fire:Ignited` из зависимости вместо повторной регистрации, а также собственные ключи ассетов.

## Сценарий приёмки

- При `dt = 0.25` два очага на `(-1,0)` и `(1,0)` с `seconds = 0.125` и здоровьем 10 теряют по 1 HP и гаснут. Живая цель в `(0,0)` получает один `Burning`, не теряет здоровье в этом тике, счётчик растёт на 1. Цель `(0,1)` пока не горит.
- Следующий тик без промежуточного кадра: центр теряет 2 HP и зажигает `(0,1)`. Если исходные очаги тоже горючие, они загораются снова. В первом кадре показываются все накопленные возгорания, во втором без новых тиков — ни одного.
- Между тиками поменять урон с 8 на 12. При оставшемся времени не меньше 0.25 цель теряет 3 HP, а не 2. Счётчик не сбрасывается. Затем изменить схему события и убедиться, что продолжает работать версия с уроном 12.
