# 02. Авторитет, пузыри и серверное хранилище `ModStateStore`

[Обзор архитектуры](README.md) · [Протокол `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Клиентский SDK](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md)

Документ задаёт единую модель полномочий для четырёх режимов запуска (`Offline`, `Legacy P2P`, `Embedded PeerHost`, `Dedicated Server`), интеграцию в машину состояний пузырей (`Join`, `BubblePrewarm`, `VesselHandover`, `Leader Failover`, `Parked` catch-up) и спецификацию серверного хранилища `ModStateStore` с журналом `WAL`.

---

## 1. Единая матрица авторитета (`IModAuthorityView`)

Мод не должен различать P2P-хоста и выделенный сервер в игровой логике. Фасад `IModAuthorityView` опирается на существующий [CoopSessionContext.cs](../../Sync/Bubbles/CoopSessionContext.cs) и выдаёт одинаковые семантические ответы во всех топологиях:

| Свойство / метод | Offline (Solo) | Legacy P2P Host | Legacy P2P Client | Embedded / Dedicated `BubbleLeader` | Embedded / Dedicated `BubbleMember` |
|---|---|---|---|---|---|
| `IsInSession` | `false` | `true` | `true` | `true` | `true` |
| `Topology` | `Offline` | `LegacyP2P` | `LegacyP2P` | `EmbeddedBubble` / `Dedicated` | `EmbeddedBubble` / `Dedicated` |
| `IsWorldAuthority` | `true` | `true` | `false` | `Embedded`: `true`, `Dedicated`: `false` | `false` |
| `IsBubbleLeader` | `true` | `true` | `false` | `true` | `false` |
| `SimulatesBoat(boatIdx)` | `true` | `true` | `false` | симулируемые лодки лидера | `false` |
| `CanControlItem(itemId)` | `true` | `true` | удерживаемые/клиентские предметы | предметы симулируемых судов и свои в руках | свои удерживаемые предметы |
| `LocalNetId` | `0` | `1` | `>= 2` | `>= 2` | `>= 2` |
| `LocalPlayerId` | Локальный GUID | Локальный GUID | Локальный GUID | Локальный GUID | Локальный GUID |
| `BubbleId` / `BubbleEpoch` | `0` / `0` | `0` / `0` | `0` / `0` | Текущие `BubbleId` / `Epoch` | Текущие `BubbleId` / `Epoch` |

> **Правило для мододела:** если код проверяет `if (Mod.Authority.SimulatesBoat(boatIdx))` вместо ручной проверки роли хоста, мод автоматически работает и в одиночной игре, и у хоста в LAN/Steam, и у динамического лидера пузыря на выделенном сервере на противоположном конце океана.

---

## 2. Жизненный цикл пузыря: Join, Prewarm, Handover, Failover и `Parked`

### 2.1. Первичный вход и порядок после `BubbleAssign`
По правилу из [WorldServerHost.cs](../../WorldServer/Core/WorldServerHost.cs#L2185-L2207) любые срезы состояния обязаны отправляться **после `BubbleAssign` (`212`)**, чтобы сброс состояния пузыря на клиенте не затирал только что полученные данные:

```text
Клиент                            WorldServer
  |--- HelloExt (ClientModApis) ----->|  Проверка Schema, ModId, WorldCritical
  |<-- HelloExtAck (EffectiveMods) ---|
  |<-- JoinBootstrap (template/DB) ---|
  |--- ClientBootstrapReady --------->|
  |<-- BubbleAssign (BubbleId,Epoch)--|  Клиент инициализирует CoopSessionContext
  |<-- ModStateBaseline(WorldJoin) ---|  Global + Player + все Vessel/Item/Scene текущего пузыря
  |    [клиент применяет StateCache]  |
  |<-- CatchUpBarrier (210) ----------|
  |<-- SpawnGrant (209) --------------|  Позиция/судно + ожидание загрузки сцены и барьеров на клиенте
  |--- CatchUpAck (211) ------------->|
  |    => ModApi: OnSessionStarted()  |
  |    => ModApi: OnVesselSimulationAcquired(WorldJoin) для судов пузыря у BubbleLeader
```

### 2.2. Сближение и предзагрузка на `2400 м` (`BubblePrewarm`)
Когда два судна из разных пузырей сближаются в кольцо `2400 м` (выход `2800 м`), `WorldServerHost.EmitPrewarmNotifications` шлёт `BubblePrewarm` (`214`). Вместе с ним для предзагружаемого судна отправляется `ModStateBaseline(Reason = BubblePrewarm)`:
- Включает `Vessel` и `Item` ключи судна (окраска корпуса/парусов, кастомные мачты, подвешенные предметы, мебель) с флагом видимости `Public` и `BubbleOnly`.
- Когда лодка появляется в мире на `2400 м` ещё в кинематическом режиме, у модов уже есть все её визуальные ключи **до** физического слияния пузырей на `900 м`.

### 2.3. Передача владения (`VesselHandover`, `215..217`) и `Leader Failover`

```text
Старый BubbleLeader               WorldServer                 Новый BubbleLeader
  |                                    |                                 |
  |<- VesselHandoverFreeze (215) ------|                                 |
  |-- Flush ModStateWrite (Vessel/Item)|                                 |
  |-- OnVesselSimulationReleased()     |                                 |
  |-- VesselHandoverSnapshot (216) --->|                                 |
  |                                    |-- Commit нового эпохального ----|
  |                                    |   лидера и ModStateBaseline ---->| (Reason = VesselHandover)
  |                                    |-- VesselHandoverCommit (217) --->|
  |                                    |                                 |-- OnVesselSimulationAcquired(Handover)
```

Если старый `BubbleLeader` аварийно закрыл игру (`Alt+F4`), `HandoverCoordinator` через `1500 мс` проводит `Leader Failover`:
- Новый лидер получает последние зафиксированные на сервере ревизии `ModStateStore` с причиной `Failover`, а `OnVesselSimulationAcquired` вызывается с `AcquireReason.Failover`.
- Чтобы потери состояния не превышали 1–1.5 с, клиентский `ModApiRuntime` отправляет грязные `ModStateWrite` синхронно с окном `BubbleCheckpoint` (по умолчанию раз в `BubbleCheckpointIntervalMs`).

### 2.4. Пробуждение судна из `Parked` и догоняющий пересчёт (`ElapsedGameHours`)
Выделенный сервер не крутит Unity-скрипты сторонних модов в пустых архипелагах: когда от лодки ушли все игроки, её `VesselSimState` становится `Parked`, а момент парковки фиксируется в `VesselRecord.ParkedAtUtcMs` / `LastCheckpointTick` (и в мировом времени `WorldDatabase.GameDay` + `TimeOfDay`).

При пробуждении судна для нового лидера `WorldServer` вычисляет:
- `double ElapsedRealSeconds = max(0, (nowUtcMs - vessel.ParkedAtUtcMs) / 1000.0)`
- `double ElapsedGameHours = max(0, (nowGameTotalHours - parkedGameTotalHours))`

Эти поля приходят в `ModStateBaselineMsg` (`Reason = WorldJoin` / `BubblePrewarm` / `VesselHandover`) и передаются в `VesselSimAcquiredContext`:
- Мод (готовка, брожение, сушка белья, батарея, износ, жалованье экипажа) при получении симуляции просто продвигает свои таймеры в `ModStateStore` на `ElapsedGameHours` / `ElapsedRealSeconds` **одним детерминированным расчётом** — без симуляции Unity на сервере.

---

## 3. Архитектура `ModStateStore` на сервере

### 3.1. Пять областей адресации (`ModStateScope`)

| Область (`ModStateScope`) | Ключ в памяти и БД | Привязка жизненного цикла и GC | Типичное применение |
|---|---|---|---|
| `Global = 0` | `(uint ModId, ushort KeyId)` | Живёт с миром; не удаляется пока есть данные | Глобальные мировые сиды (`TerraIncognita`, климат, события) |
| `Vessel = 1` | `(Guid VesselId, uint ModId, ushort KeyId)` | Удаляется при удалении `VesselRecord` | Окраска корпуса/парусов, апгрейды верфи, сушилка, катер |
| `Item = 2` | `(uint ItemId, uint ModId, ushort KeyId)` | Автоматически удаляется после удаления/очистки `ItemRecord` (`Tombstone`) | Содержимое банок/котла, износ инструмента, холст картины |
| `Player = 3` | `(Guid PlayerId, uint ModId, ushort KeyId)` | Привязан к `PlayerRecord.PlayerId` | Прогресс компаньонов мода, личные квесты, статистика игрока |
| `Scene = 4` | `(string SceneKey, uint ModId, ushort KeyId)` | `SceneKey` <= 64 ASCII-символов (порт, маяк, тайник) | Ворота сухого дока (`BetterPorts`), купленные дома, клады |

> **Защита по `VesselId` вместо `ushort BoatIndex`:** на клиенте SDK принимает удобный `ushort boatIndex`, но перед отправкой и при сохранении на сервере ключ переводится в устойчивый `Guid VesselId`, а смена конфигурации палубы/верфи сохраняет историю лодки без смешивания индексов при покупке новых судов.

### 3.2. Политики видимости и прав записи

```csharp
public enum ModVisibility : byte
{
    Public = 0,      // Отдаётся всем участникам при входе и при BubblePrewarm
    OwnerOnly = 1,   // Только для Scope == Player: видит сам PlayerId (и ServerPlugin)
    BubbleOnly = 2,  // Передаётся только клиентам текущего пузыря / при Prewarm
}

public enum ModWritePolicy : byte
{
    /// <summary>По умолчанию для Vessel/Item: пишет только активный BubbleLeader
    /// (с проверкой BubbleEpoch и SimulatesBoat).</summary>
    BubbleLeaderOnly = 0,

    /// <summary>Для Player-ключей пишет только сам владелец (EntityGuid == playerId);
    /// для Vessel — экипаж OwnerCrewId или BubbleLeader; для Item — держатель или экипаж/BubbleLeader.</summary>
    EntityOwnerOnly = 1,

    /// <summary>Для Global/Scene/общих досок: пишет любой аутентифицированный клиент
    /// с совпадающим ModId и SchemaVersion.</summary>
    AnyAuthenticatedPeer = 2,

    /// <summary>Изменение допускается только через ModStateWrite(CheckExpectedRevision) + WAL
    /// (для атомарных списаний, забора лута, крафта).</summary>
    TransactionalCasOnly = 3,

    /// <summary>Только серверный ISailwindServerPlugin или консоль администратора.</summary>
    ServerPluginOnly = 4,
}
```

Для уже существующего ключа клиент не может «поднять себе права» повторной записью: сервер проверяет `existing.WritePolicy` и отклоняет неразрешённую запись с квитанцией `OperationReceiptStatus.Rejected` (а на уровне маршрутизации неавторизованных пакетов и lease инкрементируется `ModApiRouter.DroppedByAuthorityCount`).

---

## 4. Стойкое хранение (`Sidecars["modapi:v1"]`), WAL и 24/7 GC

### 4.1. Бинарный контейнер `SMA1` в `WorldDatabase.Sidecars`
В [WorldDatabase.cs](../../WorldServer/Storage/WorldDatabase.cs#L41) все дополнительные данные мира хранятся в `Dictionary<string, byte[]> Sidecars`, где при загрузке установлен строгий предел `16 МБ` на один ключ (`ReadCheckedBytes(br, 16 * 1024 * 1024)`).

`ModApiStore` сериализует всё своё состояние в единственный ключ `Sidecars["modapi:v1"]`:
```text
[uint32 Magic = 0x534D4131]       // "SMA1"
[uint16 FormatVersion = 1]
[int32  HighWaterCount]           // Таблица монотонных ревизий модов:
  [uint32 ModId][uint32 HighWaterRevision] * HighWaterCount
[int32  ParkedHoursCount]         // Накопленные игровые часы в Parked для каждого судна:
  [Guid(16B) VesselId][double GameHours] * ParkedHoursCount
[int32  EntryCount]               // 0 .. 65536 (только записи с Persistent == true)
  Для каждой записи:
    [uint32 ModId]
    [uint16 SchemaVersion]
    [byte   Scope]
    [byte   Visibility]
    [byte   WritePolicy]
    [uint16 KeyId]
    [Guid   EntityGuid]
    [uint32 EntityUInt]
    [string EntitySceneKey]       // BinaryWriter length-prefixed UTF-8, <= 64 chars
    [uint32 Revision]
    [int64  UpdatedUtcMs]
    [int32  ValueLen]             // 0 .. 8192
    [byte[] Value]
[uint32 Crc32OfBody]              // Crc32 от содержимого начиная с FormatVersion
```
Преимущества:
- Снимок `modapi:v1` автоматически попадает в `CheckpointWriter` (`SidecarsSha256`), в бэкапы поколений и в перенос миров между `EmbeddedWorldServer` и выделенным сервером без изменения формата `.manifest`.
- Жёсткая общая квота `16 МБ` гарантированно укладывается в `WorldDatabase.LoadWorldState`.
- Встроенный заголовок сохраняет `SchemaVersion` на случай миграции формата данных мода.

### 4.2. Идемпотентные WAL-транзакции (`WalOpKind.ModStateTransaction = 18`)
В [WorldModels.cs](../../WorldServer/Storage/WorldModels.cs#L385-L405) значения `WalOpKind` заканчиваются на `PlayerCreate = 17`. Для модов добавляется:
```csharp
WalOpKind.ModStateTransaction = 18
```

Когда клиент отправляет `ModStateWriteMsg` с `WriteMode = 1` (`DurableWalTransaction`) и непустым `ClientRequestGuid`:
1. `WorldServerHost` сначала проверяет `ReceiptCache.TryGet(session.PlayerId, msg.ClientRequestGuid, nowUtcMs, out existing)` — при сетевом повторе клиенту немедленно возвращается сохранённый `OperationReceiptMsg` без повторного применения.
2. Запускаются опциональные серверные хуки `ISailwindServerPlugin.OnBeforeModStateWrite` (может отклонить гриферство/аномалию).
3. Проверяются права (`ModWritePolicy`), квоты и (если выставлен `CheckExpectedRevision`) совпадение `ExpectedRevision == current.Revision` по **всем** операциям пакета. При любом конфликте ни один ключ в пакете не меняется, а в `OperationReceiptMsg` возвращается `OperationReceiptStatus.Conflict` + текущие ревизии.
4. При успехе формируется `WalRecord` с `OpKind = 18`, `Facts` (детерминированный список операций `ModId`, `Scope`, `Key`, `NewRevision`, `OldValue`/`NewValue`) и `Receipt` (`OperationReceiptStatus.Applied`, новые ревизии ключей), пишется в `WalJournal.Append(...)` с `FileOptions.WriteThrough + Flush(true)`, затем обновляется `ModStateStore` и рассылается `ModStateDelta` подписанным/видящим пирам.
5. При старте после аварии `WalJournal.OpenAndScan` доигрывает все записи `OpKind == 18`, чьи `OperationId > manifest.LastOperationId`, идемпотентно восстанавливая и состояние модов, и `ReceiptCache`.

### 4.3. Политика 24/7 очистки мусора (`ModStateStore.PruneOrphanedState`)
Вызывается на каждом фоновом цикле чекпоинта в `WorldServerHost.WriteAndPruneCheckpoint()` и при старте после WAL-доигровки:
1. **Предметы (`Scope == Item`):** если `ItemId` отсутствует в `Database.Items` или имеет `Placement == ItemPlacementKind.Tombstone`, соответствующие ключи удаляются сразу.
2. **Суда (`Scope == Vessel`):** если `VesselId` отсутствует в `Database.Vessels`, соответствующие ключи и записи `_parkedGameHoursByVessel` удаляются автоматически.
3. **Временно отсутствующие моды:** **никогда не удаляются автоматически** при рестарте без мода (админ мог временно обновить/отключить мод). Данные сохраняются в рамках квоты `2 МБ` на мод и удаляются только явной командой администратора сервера `modapi prune <ModGuid|ModId|0xHex>`.
