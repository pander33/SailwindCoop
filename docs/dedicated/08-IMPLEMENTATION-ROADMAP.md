# 08. Дорожная карта реализации, структура кода и план тестирования

[Карта проекта](README.md) · [Сессия и протокол](01-SESSION.md) · [Мир и пузыри](02-WORLD-AND-VESSELS.md) · [Трассировка](06-TRACEABILITY.md)

Документ переводит спецификации [01](01-SESSION.md)–[07](07-PROXIMITY-REPLICATION.md) в конкретный план разработки на кодовой базе `SailwindCoop` с сохранением сборки обеих редакций (`Full` и `Thunderstore`) и работоспособности всех существующих проверок на каждом этапе.

## Целевая структура проектов и каталогов

```text
SailwindCoop/
  SailwindCoop.Protocol/             # netstandard2.0 + net46 + net8.0 (только LiteNetLib, 0 Unity)
    Primitives/NetMath.cs            # NetVec3, NetQuat, CRC32, бинарные ридеры
    Messages/*                       # перенесённые из Net/Messages/* + MsgType 200..255
    Protocol.cs                      # общий кодек с ThreadStatic-пулами
    MessageDirection.cs              # ToWorldServer / ToBubbleLeader / ToBubbleMembers
    NetClock.cs, ModManifest.cs      # синхронизация времени и ModCapabilityManifest
  SailwindCoop.WorldServer/          # netstandard2.0 + net8.0 (ядро без Unity)
    Core/WorldServerHost.cs          # главный цикл сервера (общий для Embedded и Dedicated)
    Core/ServerConfig.cs
    Auth/IdentityStore.cs            # проверка подписей PlayerId, Steam-билеты и бан-лист
    Storage/WorldDatabase.cs         # таблицы Vessel, Item, Player, Crew, Port, Contract, Sidecars
    Storage/WalJournal.cs            # формат 0x53574F50 + CRC32 + Flush(true) + tail recovery
    Storage/CheckpointWriter.cs      # фоновый снимок generations/<id>/ + AtomicManifestSwitch
    Economy/MarketEngine.cs          # лавки, рынки, MarketQuery, курсы и EconomyOverhaul
    Economy/MissionEngine.cs         # детерминированные доски порта, ContractId и сдача
    Economy/ShipyardEngine.cs        # покупка судов и Refit с Generation + 1
    Social/DiceEngine.cs             # чистый C#-движок костей и ставок
    Bubbles/SpatialGrid.cs           # хеш-сетка 2000 м в real-space
    Bubbles/BubbleClusterer.cs       # Union-Find с гистерезисом 900/1350 м и HardDependencies
    Bubbles/LeaderElection.cs        # скоринг лидера со StickyBonus +50
    Bubbles/HandoverCoordinator.cs   # машина состояний Freeze -> Snapshot -> Commit и 1500 ms Failover
    Routing/RelayRouter.cs           # RelayStampedEnvelope, фильтр голоса 70/135 м, квоты FileTransfer
  SailwindCoop.Server/               # net8.0 (консольный бинарник Win/Linux/Docker, 0 GPU)
    Program.cs                       # CLI-аргументы, world.lock, консольные команды, graceful Drain
  Net/                               # клиентская обёртка в SailwindCoop.csproj (SteamLink, SteamJoinLink, CoopNet)
  Sync/Bubbles/                      # новая папка клиентского плагина
    CoopSessionContext.cs            # IsWorldAuthority, SimulatesBoat, SimulatesItem
    BubbleClientController.cs        # приём BubbleAssign, управление режимами Leader/Member
    VesselHandoverClient.cs          # снятие/применение VesselHandoverSnapshot + Physics.SyncTransforms
    CrestPhaseSlewer.cs              # формула сдвига origin + плавная подтяжка 0.35 рад/с
    FarBoatRenderer.cs               # отрисовка HorizonGhost по FarBoatState
  Sync/Save/
    ClientBootstrapSynthesizer.cs    # кэш template.save + наложение JoinBootstrapDto -> SaveContainer
    WorldPackExporter.cs             # 1-клик экспорт SP/slot6.save <-> world/
  Tools/WorldServerSmoke/            # новый проект автотестов без Unity (WAL, кластеризация, handover)
```

> **Правило сборок `Full` / `Thunderstore`:** загрузка файлов модов (`109..111` и `ModSync.Download.cs`) остаётся под `#if !THUNDERSTORE`; скачивание `TemplateChunk` (`202..204`) **разрешено** в обеих редакциях (это данные карты сохранения мира, не DLL-плагины), но при его реализации в строках и именах методов нельзя использовать запрещённые проверкой `Tools/scan-strings.ps1` подстроки `Download`/`Upload` (использовать `FetchTemplate`/`TemplateStream`).

## Ключевые C#-контракты

```csharp
public interface IWorldServerTransport
{
    void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg);
    void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method,
                         uint bubbleId, uint bubbleEpoch, uint senderNetId,
                         MsgType innerType, ArraySegment<byte> innerPayload);
    void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail);
}

public interface IAuthorityContext
{
    bool IsDedicatedClient { get; }
    bool IsWorldAuthority { get; }
    uint ActiveBubbleId { get; }
    uint ActiveBubbleEpoch { get; }
    bool SimulatesBoat(ushort boatIndex);
    bool DrivesRemoteBoat(ushort boatIndex);
    bool SimulatesItem(uint itemId, ushort supportBoatIndex);
}
```

## Шесть инкрементальных этапов реализации (`P1`–`P6`)

| Этап | Содержание работ | Критерий перехода к следующему этапу |
|---|---|---|
| **P1. Разделение `Protocol`, `CoopSessionContext` и `MessageDirection`** | Вынести `NetVec3`/`NetQuat` и сериализацию сообщений в `SailwindCoop.Protocol`; зарезервировать `167..199` и добавить `MsgType 200..255`; заменить прямые проверки `Role.Host` в `Sync/*` на `IAuthorityContext` (в режиме совместимости 1:1 с текущим `PeerHost`). Поведение игры не меняется | Сборки `Full` и `Thunderstore`, `Tools/scan-strings.ps1`, `ProtocolSmoke` (все новые + 129 старых) и `RuntimeSmoke` зелёные; обычный LAN/Steam-кооператив работает без отличий |
| **P2. Ядро `SailwindCoop.WorldServer`, WAL и консольный `SailwindCoop.Server`** | Реализовать `WorldDatabase`, бинарный WAL (`0x53574F50`), `CheckpointWriter`, `IdentityStore` (`coop_identity.key`), `WorldPackExporter`, `ClientBootstrapSynthesizer` (`template.save` + `JoinBootstrapDto` + `CatchUpBarrier`), серверные `Market/Mission/Wallet/Shipyard/Dice` и консольную оболочку `net8.0`. Включить `EmbeddedWorldServer` под флагом `PeerHost` | `WorldServerSmoke` проходит краш-тесты WAL (обрыв хвоста, идемпотентный replay, квитанции). На 2 копиях `Sailwind.exe` + `SailwindCoop.Server` два клиента заходят без `JoinPause`, покупают в лавках, сдают миссии и перезагружают сервер с полным сохранением |
| **P3. Пространственная кластеризация пузырей и далёкие архипелаги** | Запустить `SpatialGrid` + `BubbleClusterer` (4 Гц), состояния `Simulated` / `Parked`, патч `BoatHorizon.DistanceCheck`, `BoatMass` и `BoatDamage` для нескольких судов на одном `BubbleLeader`, а также `BubbleCheckpoint` раз в `1,5 с` и фильтрацию реле по `BubbleId` | Два клиента плывут, швартуются и возят груз в разных архипелагах (`> 100 км`) одновременно: локальная физика `0 мс`, в `NetTrafficStats` ровно `0` взаимных пакетов поз/предметов/голоса |
| **P4. Кольцо горизонта, сведение фаз `Crest` и `VesselHandover`** | Реализовать `FarBoatState` (`6500/7500 м`), `BubblePrewarm` (`2400/2800 м` + кинематический спавн `BoatLocalItems`), `CrestPhaseSlewer` (формула `offset_A - offset_B` + `0.35 рад/с`), `VesselHandoverFreeze/Snapshot/Commit` (`900/1350 м`), жёсткие рёбра зависимостей и `Leader Failover` за `1500 мс` | Живой прогон встречи двух лодок на полном ходу: волны сходятся без скачка, корпуса сталкиваются, игрок переходит на чужую палубу и передаёт ящик, при расхождении > `1350 м` лодки разделяются, а при `Alt+F4` у лидера физику подхватывает второй клиент |
| **P5. Единый UI, 1-клик мост `SteamJoinLink` и `PeerHost` с пузырями** | Подключить `EmbeddedWorldServer` к кнопке **Host** (включая мульти-архипелаги в обычном Steam-коопе), добавить `+sailwind_coop_join srv:<host>:<port>` в `SteamJoinLink`, экран `Dedicated Servers` / закладки и панель экспорта мира в F8 | Друзья в 1 клик через Steam заходят как на хоста, так и на выделенный сервер; обычный `PeerHost` позволяет гостю уплыть на второй лодке в другой регион |
| **P6. Полная адаптация 48 модов и нагрузочная приёмка** | Ввести `ModCapabilityManifest` в `HelloExt`, подключить все 48 адаптеров `Sync/Compat` к серверным `sidecars/` и `BubbleLeader`, добавить админ-команды `WorldAdminEnvelope` (`255`) и провести прогон 4–10 клиентов в нескольких пузырях и при общей встрече в порту | Пройдена матрица из [05-COMPATIBILITY.md](05-COMPATIBILITY.md) и [07-PROXIMITY-REPLICATION.md](07-PROXIMITY-REPLICATION.md), собраны релизные архивы `Full`, `Thunderstore` и `SailwindCoop-Server.zip` |

## План автоматизированного и игрового тестирования

1. **Новый headless-набор `Tools/WorldServerSmoke` (`.NET 8`, выполняется в CI за секунды без игры):**
   - *WAL & Crash Matrix:* запись 1000 операций, обрыв байтов в хвосте файла, сбой между `Flush` и `Receipt`, проверка `CRC32` и идемпотентности 100% квитанций.
   - *Cluster & Failover Fuzz:* симуляция 20 движущихся лодок на сетке 200×200 км — проверка гистерезиса `900/1350 м`, жёстких рёбер (буксир/пассажир на борту), цепного слияния, `+50` sticky-лидерства и `1500 мс` failover без потери `VesselId`/`ItemId`.
   - *Economy Races:* 50 параллельных потоков, пытающихся купить последний товар/лодку и сдать один `ContractId` — строго ровно 1 победитель и 0 отрицательных балансов.
2. **Живые многоклиентские сценарии (`Tools/start-copies.ps1 -Copies 3` + `DevConsole` порты `7778`/`7779`/`7780`):**
   - Поднятие локального `SailwindCoop.Server` на отдельном порту `7777` с изолированными профилями (разные `coop_identity.key` для 3 копий).
   - Сценарий 1 (*Дальний вояж*): копии 1 и 2 стартуют в Аль-Анкхе и Аэстрине, швартуются, покупают груз, счётчики `NetTrafficStats` фиксируют `0` пакетов друг друга.
   - Сценарий 2 (*Рандеву и поломка лидера*): две лодки сходятся в открытом море; `DevConsole` логирует ошибку высот `CrestWaterSync.ProbeHeight` на дистанциях `2400`, `1500`, `950`, `850 м`, момент `VesselHandoverCommit`, перенос ящика между палубами и выживание мира после `kill` процесса лидера.
   - Сценарий 3 (*1-клик Steam*): прогон `PeerHost` с `EmbeddedWorldServer` и парсинг `+sailwind_coop_join srv:...` в `SteamJoinLink`.
