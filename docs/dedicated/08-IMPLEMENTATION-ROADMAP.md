# 08. Дорожная карта реализации, структура кода и план тестирования

[Карта проекта](README.md) · [Сессия и протокол](01-SESSION.md) · [Мир и пузыри](02-WORLD-AND-VESSELS.md) · [Трассировка](06-TRACEABILITY.md)

Документ фиксирует структуру реализованного кода, контракты и этапы построения архитектуры [01](01-SESSION.md)–[07](07-PROXIMITY-REPLICATION.md) на кодовой базе `SailwindCoop` с сохранением сборки обеих редакций (`Full` и `Thunderstore`).

> **Статус на `main` (`Protocol 137`):** этапы **`P1`–`P6`**, публичный [SailwindCoop.ModApi](../mod-api/README.md) (`M1`–`M5`) и доработки плавности/быстрого реконнекта **реализованы в исходниках**. Без-Unity прогоны (`ProtocolSmoke`, `RuntimeSmoke`, `WorldServerSmoke`, `CompatSmoke`) проходят, а фактическая живая приёмка в Unity Mono ведётся в [СОСТОЯНИЕ.md](../../СОСТОЯНИЕ.md).

## Фактическая структура кода и каталогов

Вместо отдельной сборки `SailwindCoop.Protocol` общие исходники `Net/` и `WorldServer/` компилируются напрямую как в плагин `SailwindCoop.csproj` (`net46`), так и в автономный сервер `Server/SailwindCoop.Server.csproj` (`net10.0`, `HEADLESS_SERVER`):

```text
SailwindCoop/
  Net/                               # Shared compile: net46 (Unity) + net10.0 (HEADLESS_SERVER)
    Primitives/
      UnityMathShim.cs               # Шим Vector2/Vector3/Quaternion/Mathf для headless .NET 10
      Crc32.cs                       # CRC-32 для WAL, SMA1 и ModIdHasher
    Messages/*                       # Все MsgType 1..172 + 200..255 (включая 223..228 ModApi, 229..234/238..242 Dedicated/Gameplay)
    Protocol.cs                      # Кодек v137 с ThreadStatic-пулами и 4 каналами PeerExt
    MessageDirection.cs              # MsgFlow + IsBubbleLeaderRequest + IsBubbleBroadcastState + AcceptOnWorldServer
    ModManifest.cs, ModVersions.cs   # 64-битный ulong ModFeatures, ModCapabilityMap, SameGameFamily
    Transport/*                      # SteamLink, DatagramTunnel, SteamJoinLink, LanDiscovery, LagRelay, LinkHealthMonitor
  WorldServer/                       # Shared pure-.NET ядро (net46 для EmbeddedHost + net10.0 для Server)
    Core/
      WorldServerHost.cs             # Главный цикл, PollNetwork(), ExecuteAdminCommand, маршрутизация и приём/выдача БД
      ServerConfig.cs                # Конфигурация (15 базовых полей + лимиты/плагины/CheckpointKeepGenerations = 10)
      EmbeddedWorldServer.cs         # Адаптер внутрипроцессного запуска WorldServerHost
    Auth/IdentityStore.cs            # secp256k1 BIP-340 Schnorr, белый/чёрный списки, админы и Passcode
    Storage/
      WorldModels.cs                 # VesselRecord, ItemRecord, PlayerRecord, CrewRecord, PortMarketRecord, WalOpKind 1..18
      WorldDatabase.cs               # CreateStarterWorld, сериализация world-state/profiles/markets, Sidecars
      WalJournal.cs                  # Бинарный WAL 0x53574F50 + CRC32 + WriteThrough + PruneCoveredSegments
      CheckpointWriter.cs            # generations/<NNNNNN>/, world.lock (FileShare.Read), PruneOldGenerations
      VanillaSaveImporter.cs         # Чистый .NET MS-NRBF парсер ванильных slot*.save (0 BinaryFormatter)
      JoinBootstrapCodec.cs          # Кодек "JBOT" (0x4A424F54)
    Economy/EconomyEngine.cs         # Лавки, рынки (MarketQuery), миссии, верфь (ActiveYardVisitId / Generation), WAL
    Social/ServerDiceEngine.cs       # Чистый C#-движок костей (_maxRevision, AdvanceTables, Folding -> Removed)
    Bubbles/
      SpatialGrid.cs, BubbleClusterer.cs, LeaderElection.cs, HandoverCoordinator.cs
    Mods/
      ServerModCompatCoordinator.cs  # SMC3 pinning, 54 совместимости, SeaLife migration, sidecars["compat:*"]
      ModApiStore.cs                 # Sidecars["modapi:v1"] ("SMA1"), Parked hours, WAL OpKind 18, 24/7 GC
      ModApiRouter.cs                # Rate limits, ModStreamInspector, ModBubbleLinkLease (100/101)
      ServerPluginContracts.cs       # Интерфейсы ISailwindServerPlugin / ISailwindServerContext (без лоадера)
    Routing/RelayRouter.cs           # RelayStampedEnvelope, фильтр голоса 70/135 м, LiteNetLibWorldTransport
  Server/                            # Только net10.0 (исключён из SailwindCoop.csproj)
    SailwindCoop.Server.csproj       # TargetFramework net10.0, LangVersion 9.0, HEADLESS_SERVER
    Dockerfile                       # Multi-stage сборка mcr.microsoft.com/dotnet/sdk:10.0 -> runtime:10.0
    Program.cs                       # CLI (--world, --import-save, --inspect-save-json, --status-file), PollNetwork loop
    Plugins/ServerPluginLoader.cs    # Изолированный collectible AssemblyLoadContext для server_plugins/
  ModApi/                            # Публичный клиентский SDK (net46, паритет Full == Thunderstore)
    ModApiContracts.cs, ModApiRuntime.cs, ModApiEntityAdapter.cs, ModApiBubbleAdapter.cs, ModApiBridgeEntry.cs, ModFaultTracker.cs
  Runtime/Session/
    EmbeddedHostController.cs        # In-place Host multi-ship world поверх активного slot*.save
    DedicatedClientSession.cs        # Клиентская сессия Protocol 200+ (BIP-340 + JoinBootstrap + FastReconnect)
    LocalInstanceSlot.cs             # Изоляция ключей/профилей для нескольких копий на одном ПК
  Sync/Bubbles/                      # IAuthorityContext, CoopSessionContext, SessionGateway, BubbleClientController,
                                     # VesselHandoverClient, CrestPhaseMath, CrestPhaseSlewer, FarBoatRenderer
  Sync/Save/
    ClientBootstrapSynthesizer.cs    # SW_NEUTRAL_TEMPLATE_V1 + JoinBootstrapData -> SaveContainer
    WorldPackExporter.cs             # Экспорт SP/slot*.save <-> world/ и Sync world to save
  Tools/
    WorldServerSmoke/                # Headless-тесты на net10.0 (54/54)
    ModApiSdk/                       # CoopModBridge.cs (zero-DLL C# 5.0 мост) + README-MOD-API.md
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
    void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method,
                       MsgType msgType, ArraySegment<byte> payload);
    void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail);
}

public interface IAuthorityContext
{
    bool IsDedicatedClient { get; }
    bool IsWorldAuthority { get; }
    bool HasBubbleAssignment { get; }
    uint ActiveBubbleId { get; }
    uint ActiveBubbleEpoch { get; }
    bool IsBubbleLeader { get; }

    bool SimulatesBoat(ushort boatIndex);
    bool DrivesRemoteBoat(ushort boatIndex);
    bool SimulatesItem(uint itemId, ushort supportBoatIndex);
}
```

## Шесть инкрементальных этапов реализации (`P1`–`P6`)

| Этап | Содержание работ | Критерий перехода к следующему этапу |
|---|---|---|
| **P1. Совместный слой `Net/`, `CoopSessionContext` и `MessageDirection` *(реализовано на `main`)*** | Вынести общую математику в `Net/Primitives/UnityMathShim.cs` (`HEADLESS_SERVER`), зарезервировать `173..199` и добавить `MsgType 200..255` (`235..237` зарезервированы под `SailwindHeraldChat`); заменить прямые проверки `Role.Host` в `Sync/*` на `IAuthorityContext` и `SessionGateway` без поломки P2P | Сборки `Debug`, `Full`, `Thunderstore`, `Tools/scan-strings.ps1`, `ProtocolSmoke` (`176` типов) и `RuntimeSmoke` (`302` теста) зелёные |
| **P2. Ядро `WorldServer/`, WAL и консольный `SailwindCoop.Server` (`net10.0`) *(реализовано на `main`)*** | Реализовать `WorldDatabase`, бинарный WAL (`0x53574F50`, `WalOpKind` `1..18`), `CheckpointWriter` (с ротацией `CheckpointKeepGenerations = 10`), `IdentityStore` (BIP-340 Schnorr), `VanillaSaveImporter`, `WorldPackExporter`, `ClientBootstrapSynthesizer`, `EconomyEngine` / `ServerDiceEngine` и демон `.NET 10` (`Server/`) | `WorldServerSmoke` (`54/54`) проходит краш-тесты WAL, `world.lock` (`FileShare.Read`), экономическую конкуренцию и перезагрузку без потери квитанций |
| **P3. Пространственная кластеризация пузырей и далёкие архипелаги *(реализовано на `main`)*** | Запустить `SpatialGrid` + `BubbleClusterer` (4 Гц), состояния `Simulated` / `Parked`, патчи `BoatActivityPatches` (`SetHidden`, `DistanceCheck`, `BoatMass`) и `BoatDamageSync`, а также `BubbleCheckpoint` раз в `1,5 с` и фильтрацию реле по `BubbleId` | Два экипажа изолированы в разных архипелагах; `WorldServerSmoke` подтверждает `0` перекрёстных пакетов |
| **P4. Кольцо горизонта, сведение фаз `Crest` и `VesselHandover` *(реализовано на `main`)*** | Реализовать `FarBoatState` (`2 Гц`, `6500/7500 м`), `BubblePrewarm` (`PeerPrewarmState` + `CrestPhaseSlewer` с forward-only часами воды), `VesselHandoverFreeze/Snapshot/Commit` (`900/1350 м`), жёсткие рёбра (включая `ModBubbleLinkLease`) и `Leader Failover` за `1500 мс` | Живая проверка в Unity Mono (сведение волн, столкновение, перенос груза и `Alt+F4` лидера) отслеживается в `СОСТОЯНИЕ.md` |
| **P5. Единый 3D UI, `SteamJoinLink`, `SW_REDIRECT_DEDICATED` и `Host multi-ship world` *(реализовано на `main`)*** | Подключить `EmbeddedHostController` к активному `slot0..5.save` в 1 клик (`Sync world to save`), добавить `+sailwind_coop_join srv:<host>:<port>` в `SteamJoinLink`, единый 3D-экран входа в `GameMenuUI` / `CoopMenuUI` и авто-редирект P2P->Dedicated | Smoke-проверки UI/редиректа/закладок зелёные; живой тест входа друзей по Steam продолжается в `СОСТОЯНИЕ.md` |
| **P6. Все 54 адаптера модов, `SailwindCoop.ModApi` и приёмка *(реализовано на `main`)*** | Перейти на 64-битный `ulong ModFeatures` + `Capabilities`/`ClientModApis` (`SMC3`), подключить **54** файла `Sync/Compat`, реализовать `SailwindCoop.ModApi` (`223..228`) и `.NET 10` `ServerPluginLoader`, `WorldAdminEnvelope` (`255`) и `Server/Dockerfile` | Все без-Unity наборы (`ProtocolSmoke`, `RuntimeSmoke`, `WorldServerSmoke`, `CompatSmoke`) и релизная упаковка зелёные; многоклиентская приёмка в игре открыта |

## План автоматизированного и игрового тестирования

1. **Headless-набор `Tools/WorldServerSmoke` (`.NET 10`, `54` теста, выполняется в CI за секунды без игры):**
   - *WAL & Crash Matrix:* запись 1000 операций, обрыв байтов в хвосте файла, сбой между `Flush` и `Receipt`, проверка `CRC32` и идемпотентности 100% квитанций.
   - *Cluster & Failover Fuzz:* симуляция 20 движущихся лодок на сетке 200×200 км — проверка гистерезиса `900/1350 м`, жёстких рёбер (буксир/пассажир на борту), цепного слияния, `+50` sticky-лидерства и `1500 мс` failover без потери `VesselId`/`ItemId`.
   - *Economy Races:* 50 параллельных потоков, пытающихся купить последний товар/лодку и сдать один `ContractId` — строго ровно 1 победитель и 0 отрицательных балансов.
2. **Живые многоклиентские сценарии (`Tools/start-copies.ps1 -Copies 3` + `DevConsole` порты `7778`/`7779`/`7780`):**
   - Поднятие локального `SailwindCoop.Server` на отдельном порту `7777` с изолированными профилями (разные `coop_identity.key` для 3 копий).
   - Сценарий 1 (*Дальний вояж*): копии 1 и 2 стартуют в Аль-Анкхе и Аэстрине, швартуются, покупают груз, счётчики `NetTrafficStats` фиксируют `0` пакетов друг друга.
   - Сценарий 2 (*Рандеву и поломка лидера*): две лодки сходятся в открытом море; `DevConsole` логирует ошибку высот `CrestWaterSync.ProbeHeight` на дистанциях `2400`, `1500`, `950`, `850 м`, момент `VesselHandoverCommit`, перенос ящика между палубами и выживание мира после `kill` процесса лидера.
   - Сценарий 3 (*1-клик Steam*): прогон `PeerHost` с `EmbeddedWorldServer` и парсинг `+sailwind_coop_join srv:...` в `SteamJoinLink`.
