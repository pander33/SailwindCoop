# Сетевой API для сторонних модов (`SailwindCoop.ModApi`) — технический проект

Ветка `feat/mod-network-api` (база: `feat/dedicated-server`, `Protocol 134`, `SailwindCoop.Server` на `.NET 10`, плагин BepInEx на `net46`). Документы этого раздела задают полную инженерную спецификацию **публичного, версионируемого сетевого SDK** для сторонних мододелов и унификации будущих адаптеров совместимости.

> **Статус реализации:** этапы `M1`–`M5` реализованы на ветке `feat/mod-network-api`: типы `SailwindCoop.ModApi`, пакеты `MsgType 223..228`, `WalOpKind.ModStateTransaction = 18` и загрузчик `ISailwindServerPlugin` собраны и покрыты автотестами (см. [docs/MOD_API_GUIDE.md](../MOD_API_GUIDE.md)).

## Карта документов спецификации

| Документ | Область спецификации |
|---|---|
| [01. Регистрация модов и сетевой протокол](01-REGISTRATION-AND-WIRE-PROTOCOL.md) | `ModRegistrationSpec`, политики `ClientOptional` / `SessionSymmetric` / `WorldCritical`, интеграция в `HelloExt` (`200`), 6-байтная адресация `(uint ModId, ushort MessageId)`, точные бинарные форматы пакетов `MsgType 223..228` |
| [02. Авторитет, пузыри и серверное хранилище `ModStateStore`](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md) | Матрица ролей (`Offline` / `P2P` / `EmbeddedBubble` / `Dedicated`), переходы `Join` / `BubblePrewarm` / `VesselHandover` / `Leader Failover` / `Parked` catch-up, 5 областей хранения, контейнер `SMA1` (`Sidecars["modapi:v1"]`), WAL-операция `WalOpKind.ModStateTransaction = 18` и 24/7 GC |
| [03. Клиентский SDK, сущности, координаты и мост без DLL](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md) | Публичный контракт `namespace SailwindCoop.ModApi`, обёртки над `CoordSpace` и `NetTransform`, работа с двойным трансформом `ShipItem`, регистрация кастомных префабов, динамические `ModBubbleLinkLease`, порядок тиков `CoopBehaviour`, защитник `RunGuarded` и однофайловый `CoopModBridge.cs` |
| [04. Плагины .NET-сервера, квоты, изоляция сбоев и Thunderstore](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md) | Опциональный SDK `ISailwindServerPlugin` для `.NET 10`-демона (`Server/`), хуки сессии/экономики/анти-грифа, токен-бакеты и лимиты памяти `ModStateStore`, circuit breaker `ModFaultTracker` и доказательство совместимости с правилами `Thunderstore` / `Tools/scan-strings.ps1` |
| [05. Рецепты для мододелов и эволюция `Sync/Compat`](05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md) | 5 сквозных C#-примеров (окраска судов, крафт с `Parked` catch-up и WAL, AI/крюк с `NetTransform` и `BubbleLink`, обмен медиа через `Channel 3`, серверный анти-гриф плагин) и стратегия заморозки пролиферации `MsgType` для будущих адаптеров совместимости |
| [06. Дорожная карта реализации и матрица проверок](06-IMPLEMENTATION-ROADMAP.md) | Целевая структура каталогов, 5 инкрементальных этапов `M1`–`M5`, сценарии `ProtocolSmoke`, `WorldServerSmoke`, `RuntimeSmoke`, `scan-strings.ps1` и живая многоклиентская приёмка в Unity |

Смежная базовая документация: [docs/dedicated/README.md](../dedicated/README.md), [docs/dedicated/05-COMPATIBILITY.md](../dedicated/05-COMPATIBILITY.md), [docs/RUNTIME_REFERENCE.md](../RUNTIME_REFERENCE.md).

---

## Главный принцип: «Напиши один раз для Solo, P2P и Dedicated Bubbles»

У Sailwind нет встроенного мультиплеера, а в архитектуре SailwindCoop сосуществуют четыре топологии выполнения:
1. **Offline (одиночная игра):** `IsInSession == false`, локальный клиент одновременно является владельцем мира, всех судов и предметов.
2. **Legacy P2P / Embedded PeerHost:** 1-клик кооператив через LAN или Steam с `EmbeddedWorldServer` внутри игры хоста.
3. **Dedicated Server (`.NET 10`) — режим `BubbleLeader`:** выделенный сервер хранит БД мира, но не запускает Unity/PhysX; физику конкретного пузыря `(BubbleId, BubbleEpoch)` симулирует назначенный лидер пузыря.
4. **Dedicated Server (`.NET 10`) — режим `BubbleMember`:** клиент находится рядом с чужой симуляцией и получает кинематические/реплицируемые состояния от лидера пузыря через `WorldServer`.

```text
+-----------------------------------------------------------------------------+
|   Сторонний BepInEx-мод (C# / Harmony)                                      |
|   Вариант A: SoftDependency на SailwindCoop.dll (прямой SailwindCoop.ModApi)|
|   Вариант B: Встроенный 1-файловый CoopModBridge.cs (0 внешних DLL)         |
+--------------------------------------+--------------------------------------+
                                       |
                                       v
+-----------------------------------------------------------------------------+
|   SailwindCoop.ModApi (единый фасад внутри клиентского плагина)             |
|   - Authority: SimulatesWorld / IsBubbleLeader / SimulatesBoat / Item       |
|   - Net: SendReliable / SendUnreliable / BroadcastToBubble / Proximity      |
|   - State: Global / Vessel / Item / Player / Scene + CAS / WAL Transaction  |
|   - Entities & Coords: CoordSpace, NetTransform, ShipItem-прокси, Prefabs   |
|   - Bubbles: ModBubbleLinkLease (жёсткие рёбра против разрыва пузыря)       |
|   - Streams: Media-поток (Channel 3) с проверкой заголовков (без EXE/DLL)   |
+-------------+------------------------+------------------------+-------------+
              | Solo (IsInSession=false)                        | Сеть (223..228)
              v                                                 v
  Локальные вызовы без ветвлений                  +----------------------------+
  (IsBubbleLeader == true,                       |   WorldServer (.NET)       |
   SimulatesBoat == true)                        |   (Embedded или Dedicated) |
                                                 |  - ModStateStore + WAL(18) |
                                                 |  - RelayRouter + квоты     |
                                                 |  - Sidecar "modapi:v1"     |
                                                 +-------------+--------------+
                                                               | Только Dedicated Server
                                                               | (.NET 10 CLI, EnableServerPlugins=true)
                                                               v
                                                 +----------------------------+
                                                 | ISailwindServerPlugin[]    |
                                                 | Анти-гриф, модерация,      |
                                                 | аудит, серверная логика    |
                                                 +----------------------------+
```

---

## Почему `ModStateStore` решает проблему headless-сервера без Unity

Автономный сервер `SailwindCoop.Server` работает на `.NET 10` без `UnityEngine.dll`, `Assembly-CSharp.dll` и `BepInEx` ([Server/SailwindCoop.Server.csproj](../../Server/SailwindCoop.Server.csproj)). Загружать обычные клиентские BepInEx-моды в процесс демона **невозможно и не нужно**.

Вместо этого 95% сторонних модов вообще не требуют серверного DLL-кода, потому что ядро `WorldServer` предоставляет универсальное типизированное key-value хранилище `ModStateStore`:
- Мод хранит состояние, привязанное к каноническим сущностям мира (`Global`, `Vessel`, `Item`, `Player`, `Scene`), в непрозрачных версионированных блобах (до `8 КБ` на ключ) с метаданными прав записи и политикой видимости.
- `WorldServer` автоматически:
  - рассылает релевантные срезы состояния (`ModStateBaseline`, `227`) при входе в мир (до снятия `CatchUpBarrier`), при предзагрузке на горизонте (`BubblePrewarm` на `2400 м`) и при передаче владения судном (`VesselHandover`);
  - отслеживает игровое и реальное время, пока лодка или регион находятся в `Parked`, и при пробуждении пузыря передаёт `ElapsedGameHours` / `ElapsedRealSeconds` новому лидеру для мгновенного догоняющего пересчёта (варка, сушка, порча, экипаж);
  - гарантирует атомарность конкурентных операций (сравнение `ExpectedRevision` + запись факта в бинарный журнал `WalJournal` через `WalOpKind.ModStateTransaction = 18` и кеш идемпотентности `OperationReceipt`);
  - очищает мусор 24/7 при удалении предметов (`Tombstone`) или судов.

Оставшиеся ~5% сценариев (публичные RP/эконом-серверы, анти-гриф, интеграция с Discord/веб-панелью, серверная валидация кастомных правил) закрываются опциональными чистыми `.NET 10`-плагинами `ISailwindServerPlugin`, подключаемыми только в `SailwindCoop.Server`.

---

## Границы слоёв и модулей

| Слой / каталог | Таргет и зависимости | Доступ к Unity | Наличие в `Thunderstore` | Ответственность |
|---|---|---|---|---|
| `Net/Messages/ModApiMessages.cs` | `net46` + `net10.0`, только `LiteNetLib` | Нет | Да (1:1 с `Full`) | Формат `MsgType 223..228`, `ModStateKey`, `ModRegistrationRecord`, жёсткие лимиты чтения |
| `WorldServer/Mods/ModApiStore.cs`, `ModApiRouter.cs`, `ServerPluginContracts.cs` | `net46` + `net10.0`, чистый `.NET` | Нет (`UnityMathShim`) | Да | Хранилище `ModStateStore`, контейнер `SMA1`, квоты `ModApiRouter`, интерфейсы серверных хуков |
| `Server/Plugins/ServerPluginLoader.cs` | Только `net10.0` (`SailwindCoop.Server`) | Нет | Нет (исключён из `SailwindCoop.csproj`) | Загрузка `ISailwindServerPlugin` из `server_plugins/` при `EnableServerPlugins = true` |
| `ModApi/` (в `SailwindCoop.csproj`) | `net46` (Unity Mono) | Да (`CoordSpace`, `NetTransform`, `ItemSync`, `BoatSync`) | Да (1:1 с `Full`) | Реализация `CoopModApi`, `ModApiRuntime`, `ModFaultTracker`, привязка к `CoopBehaviour` |
| `Tools/ModApiSdk/CoopModBridge.cs` | Один `.cs`-файл (копируется в сторонний мод) | Только `UnityEngine` + BCL | N/A (для авторов модов) | Мягкая интеграция без ссылки на `SailwindCoop.dll` с нулевой стоимостью рефлексии на тик |

---

## Сквозные инварианты архитектуры

1. **Сохранность `F1` и резервов протокола.** Диапазон `173..199` остаётся свободным для параллельной ветки `main`; слот `250` остаётся неназначенным (проверяется в `ProtocolSmoke`). Весь API мододелов мультиплексируется всего через **6 значений `MsgType` (`223..228`)**.
2. **Сохранность битов `ModFeatures`.** Биты `ModFeatures` (`ulong`, сейчас заняты `0..32`) остаются только за встроенными адаптерами в `Sync/Compat/`. Сторонние моды адресуются по 32-битному CRC-хешу от `ModGuid` и никогда не требуют правки ядра `SailwindCoop`.
3. **Защита `BubbleAuthority` и подмены отправителя.** Входящие пакеты от клиента всегда проходя через `WorldServer` (или `EmbeddedHost`), который перезаписывает `SenderNetId` по данным аутентифицированной сессии и проверяет `BubbleEpoch`, исключая спуфинг и рассинхрон при `VesselHandover`.
4. **Строгая совместимость с `Thunderstore`.** Ни один тип, метод, enum, строка или протокольный пакет `SailwindCoop.ModApi` не несёт механизма передачи кода или скачивания модов, не нарушает `Tools/scan-strings.ps1`, а поток `ModStreamChunk` (`228`) на бинарном уровне отвергает исполняемые заголовки (`MZ`, `ELF`) и ZIP-архивы (`PK\x03\x04`).
5. **Изоляция сбоев.** Ошибка в обработчике стороннего мода перехватывается `ModFaultTracker`: логирование троттлится, а зациклившийся обработчик отключается для текущей сессии без падения `CoopBehaviour.Update`, соседних подсистем и других модов.
