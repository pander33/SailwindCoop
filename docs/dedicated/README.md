# Выделенный мир и единый мультиплеер SailwindCoop — технический проект

Ветка `main`, актуальный протокол **137** (`SailwindCoop 0.13.0`). Целевая сборка игры — `Sailwind 1.0-beta` (SHA-256 `Assembly-CSharp.dll`: `63914394...`, `Crest.dll`: `BD7A53EC...`; поддержка одной линейки `Major.Minor` через `ModVersions.SameGameFamily`). Пакет документов задаёт полную инженерную спецификацию двухуровневой архитектуры **«Единое ядро `WorldServer` (`Host multi-ship world` на базе `EmbeddedHostController` + автономный `.NET 10` демон `SailwindCoop.Server`) и симуляция физики в клиентских пузырях (`Bubble Authority`)»**. Этапы **`P1`–`P6`** и публичный **`SailwindCoop.ModApi`** ([docs/mod-api/](../mod-api/README.md)) реализованы на `main`; фактический статус и живая приёмка в Unity отслеживаются в [СОСТОЯНИЕ.md](../../СОСТОЯНИЕ.md).

## Карта проектных документов

| Документ | Область спецификации |
|---|---|
| [01. Сессия, демон и протокол](01-SESSION.md) | Единый клиентский мод (`PeerHost` / `Host multi-ship world` / `Dedicated`), совместная компиляция `Net/` через [UnityMathShim.cs](../../Net/Primitives/UnityMathShim.cs) без `UnityEngine`, расширение `MsgType` `200..255` (резерв `173..199`, `235..237`, `243..253`), хелперы `MessageDirection` и `SessionGateway`, аутентификация BIP-340 Schnorr (`coop_identity.key` + `LocalInstanceSlot`), мост `SteamJoinLink`, синтез `SaveContainer` (`SW_NEUTRAL_TEMPLATE_V1`) и `JoinBootstrapData` (`"JBOT"`) без `JoinPause` |
| [02. Мир, пузыри и суда](02-WORLD-AND-VESSELS.md) | Доказанные байткодом ограничения `Crest`/`FloatingOrigin`/`BoatHorizon` (`1000 м`)/`BoatMass`/`BoatDamage`, патчи `BoatActivityPatches` (`Authority.SimulatesBoat`, `Boats.Drives`), `BoatDamageSync`, состояния судна (`Simulated`, `Slaved`, `HorizonGhost`, `Parked`), калиброванные радиусы (`6500/7500`, `2400/2800`, `900`, `1350 м`), `WorldServerHost.EmitPrewarmNotifications` и инвариантная подтяжка фаз `CrestWaterSync`/`CrestPhaseSlewer`, 5-шаговый протокол `VesselHandover` и `Leader Failover` за `1500 мс` |
| [03. Игроки, предметы и общение](03-PLAYERS-AND-ITEMS.md) | Замена проверок `Role.Host` на `IAuthorityContext` / `CoopSessionContext` / `SessionGateway`, смена палуб внутри слитого пузыря, `SpawnGrant` без «лодки хоста #1», единый серверный аллокатор `ItemId`, `CanonicalPlacement`, откат `PlayerHand` при обрыве, личный неблокирующий сон (`×4`), ретрансляция голоса с локальным `WorldAudioOcclusion` и серверный [ServerDiceEngine.cs](../../WorldServer/Social/ServerDiceEngine.cs) |
| [04. Экономика, верфь и сохранения](04-ECONOMY-AND-SAVE.md) | Серверная БД без `SaveLoadManager`, контракты лавок, рынков (`MarketQuery` + `BoatListings`), поручений (`ContractId`), ссуд и верфи (`ActiveYardVisitId` / `Generation`), точный бинарный формат WAL (`0x53574F50`, 18 `WalOpKind`), ротация чекпоинтов/WAL (`CheckpointKeepGenerations = 10`), структура корня сервера и `world/`, `VanillaSaveImporter` и `WorldPackExporter` |
| [05. Совместимость с модами](05-COMPATIBILITY.md) | 64-битный `ulong ModFeatures` (`Capabilities`) + `ClientModApis` (`SMC3`) и [публичный Mod Network API](../mod-api/README.md), 3 слоя исполнения модов, правила `Full` vs `Thunderstore`, полный разбор всех **54** файлов `Sync/Compat/*.cs` |
| [06. Покрытие протокола и факты движка](06-TRACEABILITY.md) | Полная трассировка всех **177** объявленных `MsgType` (`1..172`, `173..199` в резерве, `200..255`), таблица декомпиляции `Assembly-CSharp.dll` и `Crest.dll`, актуальные результаты `ProtocolSmoke` / `RuntimeSmoke` (`302+`) / `WorldServerSmoke` (`54/54`) / `CompatSmoke` (`53/53`) |
| [07. Независимые экипажи и кластеризация](07-PROXIMITY-REPLICATION.md) | Пространственный хеш-индекс + Union-Find кластеризация с частотой 4 Гц, жёсткие рёбра зависимостей (включая `ModBubbleLinkLease`), количественная формула выбора лидера (`+50` гистерезис), расчёт полосы `O(N)`, разрешение 12 пограничных случаев и матрица приёмки |
| [08. Дорожная карта реализации](08-IMPLEMENTATION-ROADMAP.md) | Фактическая структура проектов и каталогов (`Net/`, `WorldServer/`, `Server/` на `net10.0`, `Server/Plugins/ServerPluginLoader.cs`, `Server/Dockerfile`, `ModApi/`, `Tools/ModApiSdk/`), ключевые C#-интерфейсы, статус этапов `P1`–`P6` и `ModApi`, автотесты `WorldServerSmoke` (`54/54`) и многоклиентские сценарии `DevConsole` |

Сводная архитектура верхнего уровня — [DEDICATED_MULTIPLAYER_DESIGN.md](../DEDICATED_MULTIPLAYER_DESIGN.md). Исходные точки интеграции в текущем моде: [CoopBehaviour.cs](../../Runtime/CoopBehaviour.cs), [CoopBehaviour.Session.cs](../../Runtime/CoopBehaviour.Session.cs), [CoopBehaviour.Dispatch.cs](../../Runtime/CoopBehaviour.Dispatch.cs), [CoopNet.cs](../../Net/CoopNet.cs), [MessageDirection.cs](../../Net/MessageDirection.cs), [RUNTIME_REFERENCE.md](../RUNTIME_REFERENCE.md).

## Единый продукт: один клиентский мод и переносимое ядро `WorldServer`

Не имеет смысла дробить проект на два несовместимых клиентских мода (отдельный LAN/Steam и отдельный Dedicated). Игроки устанавливают **один и тот же плагин `SailwindCoop`** (`Full` или `Thunderstore`), внутри которого работают два режима одной архитектуры:

```text
+-------------------------------------------------------------------------+
|                       Единый клиент (SailwindCoop.dll)                  |
|   Sync/* (Boats, Items, Players, Voice, Compat, Harmony) + UI + Net     |
+--------------------+------------------------------------+---------------+
                     | Режим A: PeerHost (1-клик Steam)   | Режим B: Dedicated
                     v                                    v
        +----------------------------+       +----------------------------+
        |   EmbeddedWorldServer      |       |   Удалённый UDP-сокет      |
        |   (в процессе игры хоста   |       |   (прямой IP или 1-клик    |
        |   поверх SteamLink/UDP)    |       |    через SteamJoinLink)    |
        +-------------+--------------+       +-------------+--------------+
                      \                                    /
                       \------- единый контракт ----------/
                                        |
                                        v
                     +------------------------------------+
                     |   SailwindCoop.WorldServer (.NET)  |
                     |  - БД мира, WAL (0x53574F50), часы |
                     |  - Экономика, миссии, верфь, кости |
                     |  - Кластеры пузырей и реле трафика |
                     +------------------------------------+
                                        ^
                                        |
                     +------------------+-----------------+
                     |  SailwindCoop.Server (.NET 10 CLI)|
                     |   (Win/Linux/Docker, ~50 МБ RAM,   |
                     |    0 GPU, отдельный ZIP на GitHub) |
                     +------------------------------------+
```

- **Выгода для обычной игры через Steam (`PeerHost`):** встроенный `EmbeddedWorldServer` снимает прежний потолок дистанции в 1 км ([DESIGN.md](../../DESIGN.md)) — друзья подключаются в 1 кнопку через Steam, но могут расплыться на разных лодках в разные архипелаги, торгуя в общем мире.
- **Выгода для выделенного сервера (`Dedicated`):** серверный демон `SailwindCoop.Server` (~5–10 МБ, `.NET 10`, [Server/Dockerfile](../../Server/Dockerfile)) работает круглосуточно на дешёвом VPS без видеокарты и без `UnityEngine`, поддерживает изолированную загрузку серверных плагинов (`Server/Plugins/ServerPluginLoader.cs`), а клиенты из `Thunderstore` не тянут серверные бинарники.
- **1-клик вход через Steam на выделенный сервер:** любой игрок в сети, подключённый к открытому выделенному серверу, может транслировать в Steam Rich Presence адрес подключения (`+sailwind_coop_join srv:<host>:<port>`), чтобы друзья заходили через «Присоединиться к игре» в Steam.

## Зависимости сборок и границы слоёв

| Каталог / проект | Таргет | Внешние ссылки | Назначение |
|---|---|---|---|
| `Net/` (shared compile в обоих `.csproj`) | `net46` + `net10.0` (`HEADLESS_SERVER`) | Только `LiteNetLib` (`UnityMathShim.cs` вместо `UnityEngine.dll`) | Математические шимы `UnityMathShim.cs`, `Crc32`, `MsgType` (`177` объявленных значений), все `*Msg` DTO (включая `200..255`), `Protocol` (`v137`), `MessageDirection`, `NetClock`, `ModManifest`, `ModVersions` |
| `WorldServer/` (shared compile в обоих `.csproj`) | `net46` + `net10.0` (`HEADLESS_SERVER`) | `LiteNetLib` | `WorldServerHost`, `ServerConfig`, `IdentityStore`, `WorldDatabase`, `WalJournal`, `CheckpointWriter`, `VanillaSaveImporter`, `EconomyEngine`, `ServerDiceEngine`, `SpatialGrid`, `BubbleClusterer`, `HandoverCoordinator`, `RelayRouter`, `ServerModCompatCoordinator`, `ModApiStore`, `ModApiRouter` |
| `Server/SailwindCoop.Server.csproj` | `net10.0` (`LangVersion 9.0`, `HEADLESS_SERVER`) | `LiteNetLib` + исходники `Net/` и `WorldServer/` | Автономный консольный бинарник Win/Linux/Docker (`Server/Program.cs`, `Server/Dockerfile`), [ServerPluginLoader.cs](../../Server/Plugins/ServerPluginLoader.cs), `world.lock`, админ-консоль, телеметрия `--status-file` |
| `SailwindCoop.csproj` (`Full` и `Thunderstore`) | `net46` (Unity Mono, `Server\` исключён) | `Assembly-CSharp`, `Crest`, `BepInEx`, `0Harmony`, `LiteNetLib` | Игровые патчи, `Sync/*` (включая `Sync/Bubbles/*` и **54** файла `Sync/Compat/*`), `ModApi/*`, `Voice/*`, `Avatar/*`, `ClientBootstrapSynthesizer`, `WorldPackExporter`, `EmbeddedHostController` |

## Сквозные архитектурные инварианты

| Проблема текущего кода | Целевое решение | Документы |
|---|---|---|
| `Role.Host` смешивает владельца мира, сетевой хаб и физику всех судов | Разделение на `WorldServer` (власть над миром, `NetId = 1` без аватара), `BubbleLeader` (физика конкретного `(BubbleId, BubbleEpoch)`) и `BubbleMember` | 01, 02, 07 |
| Единый `Viewpoint` Crest, один `distanceToLand` и деградация `float32` за 100+ км | Физика всегда считается у `BubbleLeader` в локальном радиусе ≤ `1350 м` около `(0,0,0)` с родным GPU Crest. Пустые зоны уходят в `Parked` | 02, 06, 07 |
| `BoatHorizon` выключает физику и кэширует палубу при `distanceToPlayer > 1000 м` | Слияние пузырей на `R_merge = 900 м` + упреждение, разделение на `1350 м`, патчи на `BoatHorizon.DistanceCheck`, `BoatMass`, `BoatDamage` | 02, 06 |
| Глобальный `JoinPause` замораживает всех при входе и прыжке origin | Вход через кэшированный `template.save` + `JoinBootstrapDto` (~20–60 КБ) + `CatchUpBarrier` без остановки других пузырей | 01, 04 |
| `MessageDirection` отбрасывает `ToHost` на любом клиенте | Разделение потоков на `ToWorldServer` и `ToBubbleLeader`; сервер ставит подлинный `SenderNetId` и маршрутизирует пакеты активному лидеру пузыря | 01, 06 |
| `SaveLoadManager.DoSaveGame` и глобальные `PlayerGold` / `PlayerMissions` | Чистые DTO `.NET`-сервера с WAL `0x53574F50`, атомарной заменой `current.manifest` и проекцией профиля в клиентский UI | 03, 04 |
| 32-битный лимит `uint ModFeatures` и рост частных `MsgType` для модов | Резерв `MsgType 173..199`, сообщения `200..255`, 64-битный `ulong ModFeatures` + `Capabilities` + `ClientModApis` (`SMC3`) и публичный [SailwindCoop.ModApi](../mod-api/README.md) | 01, 05, 08 |

## План приёмки

| Рубеж | Зависимости | Критерий приёмки |
|---|---|---|
| **A. Чистый `.NET`-сервер и вход без паузы** | 01, 04, 08 | `SailwindCoop.Server` стартует без Unity/GPU на Linux и Windows, принимает двух клиентов через кэш `template.save` + `JoinBootstrapDto` без `JoinPause`, сохраняет мир при `0` игроков |
| **B. Независимые архипелаги** | A, 02, 07 | Два экипажа в 150 км друг от друга одновременно рулят, швартуются в разных бухтах, перекладывают ящики и торгуют с откликом `0 мс` и `0` взаимных пакетов поз/голоса |
| **C. Сближение, слияние и расхождение** | B, 02, 03, 07 | Силуэты на `6500 м`, предзагрузка и плавное сведение фаз Crest на `900..2400 м`, слияние на `900 м` без рывка, таран/переход на палубу/передача груза и расхождение за `1350 м` |
| **D. Отказ ведущего и устойчивость WAL** | C, 03, 04 | `Alt+F4` у `BubbleLeader` при встрече переключает физику на второго клиента за `< 1,5 с` (`Leader Failover`); краш-тест сервера до/после `Flush` WAL не дублирует деньги и груз |
| **E. Режим 1-клик Steam, моды и 4–10 игроков** | D, 01, 05 | `EmbeddedHostController` сохраняет 1-кнопочный вход друзей из Steam (в том числе на выделенный сервер через `SteamJoinLink`), **54** адаптера `Sync/Compat`, `SailwindCoop.ModApi` и 4+ экипажа покрыты `WorldServerSmoke` (`54/54`) и ожидают финальной живой приёмки в Unity |
