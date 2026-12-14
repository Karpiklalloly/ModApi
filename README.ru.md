# ModApi

[English](README.md) · **Русский**

ModApi — библиотека для .NET 10, с которой можно писать игровые системы на Lua и JavaScript. Мод может объявить свой компонент, изменить существующий C#-компонент игры и опубликовать событие, которое обработает другой мод на другом языке. Игра продолжает использовать свою ECS, планировщик и систему загрузки ассетов.

Цель проекта — дать разработчикам игры и авторам модов один API для игровой логики. Например, сервер может рассчитывать распространение огня на Lua, не загружая клиентские эффекты на JavaScript и звуковые файлы.

**Статус:** рабочий прототип с [интеграционными тестами Karpik.Engine](ModApi.Karpik.Tests/Program.cs). Полная замена штатного моддинга движка ещё не завершена. Запускайте только доверенные моды: отдельные виртуальные машины изолируют состояние, но не защищают от вредоносного кода.

## Выбор бэкенда

| Язык в манифесте | Бэкенд | Когда выбирать |
|---|---|---|
| `lua` | [Lua-CSharp 0.5.8](ModApi.Lua/LuaBackend.cs) | Управляемая среда для игровой логики, построчных запросов и вызовов сервисов. |
| `javascript` | [Jint 4.18.2](ModApi.JavaScript/JavaScriptBackend.cs) | Основной JS-движок. Подходит для частых обращений к компонентам из JS. Не требует нативной библиотеки V8. |
| `javascript` | [ClearScript V8 7.5.1.1](ModApi.V8/V8Backend.cs) | Опциональный нативный бэкенд. В проекте подключена версия для Linux x64. |

Моды на Lua и JavaScript могут работать в одной сессии. Для JavaScript хост выбирает **один движок на сессию**. При смене движка менять скрипты или манифесты не нужно. TypeScript необходимо заранее собрать в JavaScript.

У каждого скриптового мода своя виртуальная машина (VM) на каждую симуляцию. Системы одной VM работают по очереди. Независимые VM хост может запускать параллельно, если права доступа систем не конфликтуют. Горячая перезагрузка позволяет менять код, добавлять и удалять системы без изменения схем компонентов и состава модов. Данные ECS и `mod.state` сохраняются, локальные переменные и замыкания создаются заново. Если подготовка обновления не удалась, продолжает работать прежняя версия.

## Два мода, которые работают вместе

Для примера нужны два пакета со скриптами и готовый [пакет ассетов fire.media](ModApi.Karpik.Tests/Mods/fire.media). Игра предоставляет `game:Health` с полем `current`, `game:Cell` с координатами `x`, `y` и сущность с компонентом `fire:Burning` и полем `seconds`. На клиенте игра также открывает сервис `particles`. Это API конкретной игры, а не встроенные компоненты ModApi.

### 1. Lua: нанести урон и отправить событие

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

Если у сущности 10 HP, до конца горения осталось 0,125 с, а тик длится 0,25 с, сущность потеряет **1 HP**, а не 2. Запись в поля действует сразу. Хост применяет структурные команды и публикует события после успешного завершения системы.

### 2. JavaScript: показать эффект на клиенте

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

На клиенте достаточно выбрать корневой пакет `fire.fx`: симуляция и ассеты загрузятся как его зависимости. На сервере выбирается только `fire`. JavaScript получает объявленное в Lua событие по ID, не регистрируя его повторно. Более подробный пример с распространением огня между клетками: [источник событий на Lua](ModApi.Karpik.Tests/Mods/fire/scripts/shared/main.lua) и [обработчик на JS](ModApi.Karpik.Tests/Mods/fire.fx/scripts/client/main.js).

## Как обрабатывать сущности

В строке сначала идёт сущность, затем компоненты из `read`, после них — из `write`. Не используйте ссылки на строку или компонент после перехода к следующей строке или выхода из системы. Во время одного вызова системы каждый именованный запрос можно обойти один раз.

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

`query` записывает изменения сразу. Вызовите `ecs.copy(hp)` внутри строки, чтобы сохранить независимую копию, включая вложенные структуры. Ссылки на сущности и ассеты остаются ссылками, не копиями этих объектов.

Для массовой обработки вместо `query` можно обойти тот же запрос через `batch`. В блоке до 1024 строк, без дескрипторов сущностей. Порядок — `read`, затем `write`. Адаптер Karpik поддерживает плоские компоненты с полями `i32`, `f32`, `f64`.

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

Меняйте элементы выданных массивов, не заменяйте сами массивы. Следующий шаг итератора записывает изменённые значения предыдущего блока. При `break` и `return` незавершённый блок записывается при успешном выходе из системы. Ошибка системы отбрасывает незавершённые блоки. Изменение readonly-поля, недопустимое число или конфликт с новой записью в ECS отклоняет блок целиком. Завершённые блоки не откатываются. Сохранённые массивы после записи не связаны с ECS.

## Производительность

Медиана одного прохода по `BurnRate` и `Health`, мс. Для 10 000 сущностей использован `--bench`, для 100 000 — `--bench-large` (3 тика прогрева и 11 измерений вместо 20 и 101).

| Бэкенд | 10 000: query | 10 000: batch | 100 000: query | 100 000: batch |
|---|---:|---:|---:|---:|
| Lua | 10,55 | 2,38 | 103,76 | 24,61 |
| Jint | 22,40 | 14,16 | 199,33 | 147,79 |
| V8 | 221,59 | 2,54 | 2 215,00 | 21,96 |

Linux x64, Ryzen 5 4600H, .NET 10 Release, многоуровневая компиляция отключена. После 20 тиков прогрева измерен 101 тик. [Бенчмарк](ModApi.Karpik.Tests/Benchmark.cs) проверяет результат для каждой сущности. Загрузка VM и планировщик не входят в замер — это не время кадра. В отдельном тесте без тиков физический размер куч 16 подготовленных VM V8 составил суммарно 28 МиБ. Это не вся память процесса. [Замеры и ограничения](PLAN.md) · [Сравнение сред исполнения](RUNTIMES.md).

## Сборка и запуск

Установите .NET 10 SDK. Из корня репозитория запустите проверки ядра и бэкендов. Для них не нужен Karpik.Engine.

```sh
dotnet test ModApi.slnx -c Release
dotnet test ModApi.Tests -c Release -p:UseV8=true
```

Для интеграционных тестов и бенчмарков понадобится **отдельно собранный Karpik.Engine**. [Тестовый проект](ModApi.Karpik.Tests/ModApi.Karpik.Tests.csproj) использует Release-сборки движка и его генератор кода. Укажите путь к репозиторию движка в `KarpikRoot`:

```sh
export KarpikRoot="$HOME/git/Karpik.Engine"
dotnet run --project ModApi.Karpik.Tests -c Release
DOTNET_TieredCompilation=0 dotnet run --project ModApi.Karpik.Tests -c Release -- --bench
DOTNET_TieredCompilation=0 dotnet run --project ModApi.Karpik.Tests -c Release -p:UseV8=true -- --bench
dotnet run --project ModApi.Karpik.Tests -c Release -p:UseV8=true -- --v8-memory
```

## Документация и примеры

- [Формат пакетов и зависимости](MOD_PACKAGES.md) · [Контракт ECS](ECS_CONTRACT.md) · [Привязки сервисов](TYPE_BINDINGS.md)
- [Моды интеграционных тестов](ModApi.Karpik.Tests/Mods) · [Горячая перезагрузка](ModApi.Karpik.Tests/ReloadMods) · [Скрипты бенчмарка](ModApi.Karpik.Tests/BenchMods)
