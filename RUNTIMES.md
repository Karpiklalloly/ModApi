# Рантаймы для первого прототипа

Берём [Lua-CSharp](https://github.com/nuskey8/Lua-CSharp) и [Jint](https://github.com/sebastienros/jint) в отдельных сборках. Оба управляемые, без поставки Lua/V8 по платформам. Core не зависит от них. Выбор относится к первому прототипу, не к гарантированному бюджету кадра.

## Опциональный V8 (Linux x64)

[ModApi.V8](<ModApi.V8/ModApi.V8.csproj>) — отдельная сборка ClearScript 7.5.1.1. Хост передаёт `new ModApi.V8.V8Backend()` вместо `new ModApi.JavaScript.JavaScriptBackend()` в `ModSession.PrepareAsync`. Оба обслуживают `language: "javascript"`, поэтому в одной сессии выбрать один. Моды не меняются: используется [общий JS API](<ModApi.JavaScript/JsBootstrap.cs>). Оба варианта рассчитаны на доверенные моды, не на изоляцию чужого кода.

В тестах `UseV8` выбирает V8 вместо Jint. Из корня:

```sh
dotnet test ModApi.Tests -c Release -p:UseV8=true
dotnet run --project ModApi.Karpik.Tests -c Release -p:UseV8=true
dotnet ModApi.Karpik.Tests/bin/Release/net10.0/ModApi.Karpik.Tests.dll --v8-memory
DOTNET_TieredCompilation=0 dotnet ModApi.Karpik.Tests/bin/Release/net10.0/ModApi.Karpik.Tests.dll --bench
```

Для сравнения собрать заново без `UseV8` и повторить `--bench`. Замер памяти суммирует показатели отдельных V8-изолятов после загрузки тестового мода, без выполнения систем. RSS относится ко всему процессу и не равен размеру куч V8.

## Проба границы VM ↔ C#

[Исходник](<probes/RuntimeProbe.cs>) — отдельное приложение .NET 10 для Linux x64; зависимости не добавляются в решение. Запуск из корня:

```sh
DOTNET_TieredCompilation=0 dotnet run -c Release --file probes/RuntimeProbe.cs -p:RestoreSources=https://api.nuget.org/v3/index.json
```

Один вызов системы, на элемент — одно чтение и одна запись `double` через две C#-функции. 10 прогревов, медиана 21 прохода, проверка всего массива. SDK 10.0.116, Release, без tiered compilation. Базовый C# обращается к массиву напрямую.

| Привязка | 1 000, мс | 10 000, мс | Байт CLR на 10 000 |
|---|---:|---:|---:|
| C# | 0,0005 | 0,0051 | 0 |
| LuaCSharp 0.5.8, LuaFunction | 0,2083 | 2,2409 | 0 |
| [MoonSharp](https://www.moonsharp.org/) 2.0.0, DynValue | 0,6349 | 7,3969 | 8 640 712 |
| [NLua](https://github.com/NLua/NLua) 1.7.9, RegisterFunction | 4,2731 | 44,4827 | 8 960 848 |
| Jint 4.18.2, SetValue с делегатами | 1,6897 | 17,9904 | 1 680 992 |
| [ClearScript V8](https://github.com/ClearFoundry/ClearScript) 7.5.1.1, AddHostObject | 18,2940 | 183,4882 | 64 924 888 |

Это сравнение конкретных привязок, а не чистой скорости языков. Только управляемые выделения текущего потока, без нативной памяти. Нет запросов DragonECS, прокси, генератора, создания VM или reload. Результат чувствителен к JIT: в отдельном запуске с настройками по умолчанию 10 000 элементов заняли 3,34 мс у LuaCSharp и 13,60 мс у Jint. Не экстраполировать на другие платформы.

## Что проверить до интеграции

1. Сравнить Jint с типизированным чтением `JsValue` вместо обычных делегатов, затем провести оба бэкенда через один реальный запрос Health. Если бюджет превышен, сравнить обработку блоками, не менять API авторов модов на основании этого теста.
2. Одна VM на экземпляр. Проверить последовательный вход с разных рабочих потоков и одновременную работу независимых VM; при привязке к потоку фиксировать исполнителя. В пробе Lua-вызовы завершались синхронно. В рабочем бэкенде исключить приостановку с живым ECS-контекстом.
3. Проверить точные i64/u64, освобождение VM и старых обработчиков после reload. Не включать произвольный CLR-импорт. Ограничения времени и памяти Jint не являются границей безопасности ([модель угроз](https://github.com/sebastienros/jint/blob/main/.github/THREAT_MODEL.md)); прототип только для доверенного кода.
