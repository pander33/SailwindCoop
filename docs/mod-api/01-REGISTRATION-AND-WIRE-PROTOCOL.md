# 01. Регистрация модов и сетевой протокол (`MsgType 223..228`)

[Обзор архитектуры](README.md) · [Авторитет и хранилище](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md) · [Клиентский SDK](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md)

Документ определяет жизненный цикл регистрации стороннего мода в `SailwindCoop.ModApi`, его проверку при рукопожатии `HelloExt` (`200`) / `HelloExtAck` (`201`) и `ModManifest` (`107`), компактную 6-байтную адресацию и точный бинарный формат шести новых типов пакетов `MsgType 223..228`.

---

## 1. Регистрация мода (`ModRegistrationSpec`)

Сторонний BepInEx-мод регистрируется в `Awake()` или `Start()` своего плагина через `CoopModApi.RegisterMod(spec)` (или через однофайловый мост `CoopModBridge`).

```csharp
namespace SailwindCoop.ModApi
{
    public enum ModRequirementPolicy : byte
    {
        /// <summary>Пиры без этого мода могут входить в сессию; пакеты и дельты
        /// маршрутизируются только клиентам, объявившим совпадающий (ModGuid, SchemaVersion).</summary>
        ClientOptional = 0,

        /// <summary>Мод обязан быть установлен у всех участников текущей сессии с той же
        /// SchemaVersion и ConfigFingerprint; при отсутствии выводится читаемый отказ.</summary>
        SessionSymmetric = 1,

        /// <summary>Критичный для мира мод (карта, корпуса, кастомные SaveablePrefab).
        /// Навсегда закрепляется в манифесте мира на сервере и требуется даже после перезапуска.</summary>
        WorldCritical = 2,
    }

    public sealed class ModRegistrationSpec
    {
        public string ModGuid { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string ModVersion { get; set; } = "";
        public ushort SchemaVersion { get; set; } = 1;
        public ModRequirementPolicy Requirement { get; set; } = ModRequirementPolicy.SessionSymmetric;
        public uint ConfigFingerprint { get; set; }
        public uint PrefabFingerprint { get; set; }
        public uint Flags { get; set; } // Резерв: AllowLateRegister, PersistentState, UsesMediaStream и т.д.
    }
}
```

### Правила валидации регистрации
1. **`ModGuid`:** строго ASCII `[a-zA-Z0-9._-]`, длина `3..96` символов. Префикс `com.sailwind.coop` зарезервирован за ядром `SailwindCoop` и его внутренними адаптерами (`Sync/Compat`). Повторная регистрация того же `ModGuid` разрешена только при совпадении `SchemaVersion` (идемпотентное переподключение) или отвергается исключением `InvalidOperationException`.
2. **`DisplayName` и `ModVersion`:** длина до `64` и `32` символов соответственно; перед выходом на провод прогоняются через `ModIdHasher.SanitizeToken` (удаление управляющих и Unicode-разделителей).
3. **`SchemaVersion >= 1`:** `0` недопустим. Повышается автором мода только при несовместимом изменении бинарного формата собственных пакетов или блобов `ModStateStore`.
4. **`ConfigFingerprint`:** опциональный `Crc32` от симуляционных настроек `ConfigEntry` мода. При расхождении у `SessionSymmetric`/`WorldCritical` клиент получает понятную причину отказа с именем мода.
5. **Поздняя регистрация:** если сессия уже активна (`ModApiRuntime.IsInSession`), разрешена регистрация только модов с `ClientOptional`; `SessionSymmetric` и `WorldCritical` обязаны зарегистрироваться до завершения загрузки главного меню / входа в сессию.
6. **Лимит на сессию:** не более `64` сторонних регистраций на один клиент (включая задел под `HelloExtMsg.MaxCapabilities = 128`).

---

## 2. Компактная адресация: `(uint ModId, ushort MessageId)`

Отправлять строковый `ModGuid` в каждом 20 Гц-пакете расточительно (`~30–60` байт лишнего заголовка на каждый тик). Поэтому при регистрации вычисляется детерминированный 32-битный идентификатор:

```csharp
uint modId = Crc32.Compute(Encoding.UTF8.GetBytes(modGuid.Trim().ToLowerInvariant()));
```

- `ModId == 0` запрещён (если `Crc32` случайно дал `0`, выставляется фиксированный запасной бит `1u`).
- Строковый `ModGuid` передаётся **только один раз при рукопожатии**. В каждом игровом пакете идёт всего **6 байт адресации**: `uint ModId` + `ushort MessageId` (`0..65535` внутри пространства одного мода).
- **Проверка коллизий при рукопожатии:** сервер (или P2P-хост) проверяет таблицу активных `ModId -> ModGuid`. Если в одном списке оказались два разных `ModGuid` с одинаковым `ModId`, вход отклоняется с `RejectReason.ModVersionMismatch` и точным диагностическим именем конфликтующего мода.

---

## 3. Интеграция в рукопожатие и пиннинг мира

Чтобы не тратить биты 64-битного `ModFeatures` (заняты битами `0..32` под встроенные `Sync/Compat`), рукопожатие переносит отдельный список `ModRegistrationRecord`:

### Формат `ModRegistrationRecord`
- `string ModGuid` (max `96` chars)
- `string DisplayName` (max `64` chars)
- `string ModVersion` (max `32` chars)
- `uint ModId`
- `ushort SchemaVersion`
- `byte Requirement` (`ModRequirementPolicy`)
- `uint ConfigFingerprint`
- `uint PrefabFingerprint`
- `uint Flags`

### Расширение сообщений и инварианты совместимости
1. **`HelloExtMsg` (`200`) / `HelloExtAckMsg` (`201`)** (с увеличением `Protocol.Version` при реализации с `133` до `134`):
   - Клиент в `HelloExtMsg` (mode 1) отправляет `ModRegistrationRecord[] ClientModApis` (до `64` записей).
   - Сервер в `ServerModCompatCoordinator` (и новом `ModApiRegistry`) проверяет:
     - отсутствие коллизий `ModId`;
     - наличие всех `RequiredModGuids` из `server.config.json`;
     - совпадение всех `WorldCritical` и ранее закреплённых записей из `WorldDatabase.Sidecars["compat:pinned_caps"]` (формат `SMC3` `0x534D4333u`, с обратным чтением существующего `SMC2` `0x534D4332u`);
     - если присоединяется первый клиент и мод пометил себя `WorldCritical` или включён `PinFirstClientMods`, сервер закрепляет `(ModGuid, SchemaVersion, Requirement, ConfigFingerprint, PrefabFingerprint)` в мире;
     - если у присоединяющегося клиента стоит `SessionSymmetric` или `WorldCritical` мод, которого нет у закреплённого состава (или расходится `SchemaVersion` / `ConfigFingerprint`), соединение отклоняется с `RejectReason.ModVersionMismatch` и перечислением конкретных `DisplayName (ModGuid vX, schema Y)` без каких-либо операций скачивания кода.
   - Сервер возвращает в `HelloExtAckMsg` массив `EffectiveModApis` — список активных на сервере `(uint ModId, ushort SchemaVersion, byte Requirement, uint NegotiatedFlags)` так, чтобы каждый клиент сразу знал, какие `ClientOptional`-моды реально поддержаны в сессии, и не слал вхолостую пакеты в отключённые каналы.
2. **Legacy P2P (`ModManifestMsg` `107` / `ModSyncResultMsg` `108`):**
   - Поля `HostModApis` и `ClientModApis` (`ModRegistrationRecord[]`) включаются в `ModManifestMsg` и `ModSyncResultMsg`, сохраняя единое поведение при запуске обычной сессии без выделенного сервера.
   - Уведомление об активных `ClientOptional`-модах обновляется динамически при подключении/отключении игроков (через системный служебный `ModStateDelta`/`ModStateBaseline` для `ModStateStore.SystemPeerDirectoryModId`), чтобы мод не тратил трафик, когда в сессии временно нет второго клиента с тем же опциональным модом.

---

## 4. Назначение слотов `MsgType 223..228` и каналы LiteNetLib

В [Net/Messages/Messages.cs](../../Net/Messages/Messages.cs) слоты `173..199` зарезервированы под параллельную разработку `main`, а `250` обязан оставаться неизвестным (`Tools/ProtocolSmoke/Program.cs`). Все нужды сторонних модов закрываются ровно шестью типами в неназначенном диапазоне `223..228`:

| `MsgType` | Код | Направление (`MessageDirection`) | `AcceptOnWorldServer` | Канал и `DeliveryMethod` | Назначение |
|---|---:|---|---|---|---|
| `ModPacketReliable` | `223` | `MsgFlow.Both` | Всегда для handshaked; `ToBubbleMembers` / `ToBoatSimulators` требует `BubbleLeader` (для целевых лодок) | `InteractiveChannel (0)`, `ReliableOrdered` | Дискретные команды, события, RPC-запросы и ответы модов |
| `ModPacketUnreliable` | `224` | `MsgFlow.Both` | То же; никогда не апгрейдится в `ReliableOrdered` | `InteractiveChannel (0)`, `Unreliable` | Потоковые позы, анимации, 3D-эффекты и звуковые триггеры (`<= 900 B`) |
| `ModStateWrite` | `225` | `MsgFlow.ToHost` | Требует авторизованную сессию + проверку политики ключа `ModWritePolicy` | `InteractiveChannel (0)`, `ReliableOrdered` | Запись/удаление/CAS-транзакция состояния в `ModStateStore` (+ WAL `18`) |
| `ModStateDelta` | `226` | `MsgFlow.ToClient` | Только сервер / хост -> клиент | `BulkStateChannel (2)`, `ReliableOrdered` | Живое распространение изменений состояния с монотонной `Revision` |
| `ModStateBaseline` | `227` | `MsgFlow.ToClient` | Только сервер / хост -> клиент | `BulkStateChannel (2)` (`WorldJoin`) / `InteractiveChannel (0)` (live transitions), `ReliableOrdered` | Пакетная выгрузка срезов при входе, `BubblePrewarm`, `VesselHandover` и resync |
| `ModStreamChunk` | `228` | `MsgFlow.Both` | Handshaked; лимит потоков и рейт-лимит на `Channel 3` | `FileTransferChannel (3)`, `ReliableOrdered` | Безопасная передача неисполняемых медиа/конфиг-блобов до `1 МБ` |

> **Защита канала `0` (`InteractiveChannel`):** по аналогии с `VoiceData` (`160`) и `RadioAudio` (`169`) в `PeerExt.ChannelForSend` для `ModPacketUnreliable` (`224`) апгрейд в `ReliableOrdered` при превышении MTU **запрещён** — пакет с полезной нагрузкой `> 900 B` отвергается на стороне отправителя (и при чтении), чтобы частые снимки модов никогда не вызывали head-of-line blocking в канале `0`.

> **Согласованность `ModStateDelta` (`226`) и `ModStateBaseline` (`227`):** каждая запись в `ModStateStore` имеет монотонно растущий `uint Revision`. На клиенте принимающий кеш отбрасывает любую запись с `incoming.Revision <= existing.Revision`, а live-срезы (`BubblePrewarm`, `VesselHandover`, `Failover`, `ManualResync`) отправляются на `InteractiveChannel (0)` сразу за `BubbleAssign`/`BubblePrewarm`.

---

## 5. Точные бинарные форматы пакетов (`223..228`)

Все строки и массивы читаются через ограниченные хелперы `BubbleWire` (`MaxSmallStringChars`, `ReadCheckedCount`, `ReadBytesInt`) с проверкой `r.AvailableBytes == 0` в `Protocol.ReadBody`.

### `223` — `ModPacketReliableMsg`
```text
[byte   RoutingTarget]       // ModRoutingTarget: ToWorldServer=0, ToBubbleLeader=1, ToBubbleMembers=2,
                             // ToAllSessionPeers=3, ToSpecificPlayer=4, ToBoatSimulators=5
[byte   Flags]               // Bit0=IncludeSelf, Bit1=RequireSchemaMatch (default 1)
[uint   ModId]               // Crc32(ModGuid.ToLowerInvariant())
[ushort MessageId]           // Внутренний ID сообщения внутри мода
[uint   PeerNetId]           // На входе к серверу: TargetNetId (для ToSpecificPlayer=4);
                             // на выходе к получателю: серверный ИСТИННЫЙ SenderNetId (защита от спуфинга)
[ushort ScopeRef]            // BoatIndex для ToBoatSimulators=5 (или BubbleId для контроля)
[uint   BubbleEpoch]         // Ожидаемый BubbleEpoch для BubbleLeader/BubbleMembers; 0 = не проверять
[ushort PayloadLen]          // 0 .. 16384 (MaxReliablePayloadBytes = 16384)
[byte[] Payload]             // Сырой payload мода
```

### `224` — `ModPacketUnreliableMsg`
```text
[byte   RoutingTarget]       // ToWorldServer=0, ToBubbleLeader=1, ToBubbleMembers=2,
                             // ToAllSessionPeers=3, ToSpecificPlayer=4, ToBoatSimulators=5, ToNearbyPeers=6
[byte   Flags]               // Bit0=HasProximityRange, Bit1=IncludeSelf, Bit2=RequireSchemaMatch
[uint   ModId]
[ushort MessageId]
[uint   PeerNetId]           // Сервер перезаписывает истинным SenderNetId при ретрансляции
[uint   ServerTick]          // Tick отправителя/сервера (для NetClock и отбрасывания устаревших кадров)
[ushort BoatOrRangeRef]      // BoatIndex при ToBoatSimulators=5; иначе 0
[ushort ProximityMeters]     // Если Flags.HasProximityRange установлен: 1 .. 4000 м (RelayRouter фильтрует по RealPos!)
[ushort PayloadLen]          // 0 .. 900 (MaxUnreliablePayloadBytes = 900)
[byte[] Payload]
```

### `225` — `ModStateWriteMsg`
Используется как для одиночных обновлений лидера пузыря, так и для атомарных CAS / WAL-транзакций (до `16` ключей в одной транзакции).

```text
[Guid   ClientRequestGuid]   // Идемпотентный ID клиента для ReceiptCache (Guid.Empty для fire-and-forget без квитанции)
[byte   WriteMode]           // 0 = UpsertImmediate (в память + Sidecar), 1 = DurableWalTransaction (WAL + OperationReceipt)
[uint   ModId]
[uint   BubbleEpoch]         // Проверяется при политике BubbleLeaderOnly
[ushort OpCount]             // 1 .. 16 (MaxOpsPerWrite = 16)
  Повторяется OpCount раз:
    [byte   Scope]           // ModStateScope: Global=0, Vessel=1, Item=2, Player=3, Scene=4
    [byte   OpFlags]         // Bit0=Delete, Bit1=CheckExpectedRevision, Bit2=Persistent (default 1)
    [byte   Visibility]      // ModVisibility: Public=0, OwnerOnly=1, BubbleOnly=2
    [byte   WritePolicy]     // ModWritePolicy: BubbleLeaderOnly=0, EntityOwnerOnly=1, AnyAuthenticatedPeer=2,
                             // TransactionalCasOnly=3, ServerPluginOnly=4
    [ushort KeyId]           // Локальный ID ключа внутри (ModId, Scope)
    [Guid   EntityGuid]      // VesselId (Vessel) или PlayerId (Player); иначе Guid.Empty
    [uint   EntityUInt]      // ItemId (Item) или BoatIndex hint; иначе 0
    [string EntitySceneKey]  // Только при Scope == Scene (<= 64 chars); иначе ""
    [uint   ExpectedRevision]// Сравнивается с текущей KeyRevision при OpFlags.CheckExpectedRevision
    [int    ValueLen]        // 0 .. 8192 (MaxStateValueBytes = 8192)
    [byte[] Value]
```

### `226` — `ModStateDeltaMsg`
```text
[uint   ModId]
[uint   SourceNetId]         // Кто инициировал обновление (0 = сервер)
[ushort EntryCount]          // 1 .. 32 (суммарный размер пакета <= 32768 B)
  Повторяется EntryCount раз:
    [byte   Scope]
    [byte   DeltaFlags]      // Bit0=Deleted, Bit1=FromServerPlugin, Bit2=Persistent
    [byte   Visibility]
    [byte   WritePolicy]
    [ushort KeyId]
    [Guid   EntityGuid]
    [uint   EntityUInt]
    [string EntitySceneKey]  // <= 64 chars
    [uint   Revision]        // Монотонный номер версии этого ключа (>= 1)
    [int    ValueLen]        // 0 .. 8192
    [byte[] Value]
```

### `227` — `ModStateBaselineMsg`
Рассылается чанками (до `32 768` байт на один `ModStateBaselineMsg` по каналу `BulkStateChannel`). На принимающей стороне собирается транзакционно до финального батча (`BatchIndex + 1 == BatchCount`) и применяется за один кадр.

```text
[byte   Reason]              // WorldJoin=0, BubblePrewarm=1, VesselHandover=2, Failover=3, ManualResync=4
[uint   BaselineId]          // Корреляционный ID конкретной выгрузки
[uint   BatchIndex]          // 0 .. BatchCount - 1
[uint   BatchCount]          // >= 1
[double ElapsedGameHours]    // Игровое время, прошедшее в Parked-состоянии для VesselHandover/Wake (0 при обычном WorldJoin)
[double ElapsedRealSeconds]  // Реальное время, прошедшее в Parked-состоянии для затронутых судов
[ushort EntryCount]          // 0 .. 256 записей в этом батче
  Повторяется EntryCount раз:
    (та же структура записи, что в ModStateDeltaMsg, но суммарный размер <= 32768 B)
```

### `228` — `ModStreamChunkMsg`
Поток для пользовательского медиаконтента (текстуры картин, обложки журналов, аудиоклипы, JSON-схемы). Никогда не используется для DLL/ZIP-файлов.

```text
[uint   ModId]
[uint   StreamId]            // Уникальный ID потока в рамках отправителя
[uint   PeerNetId]           // TargetNetId при отправке от клиента (0 = сервер/пузырь); TrueSenderNetId на получателе
[byte   Stage]               // Begin=1, Data=2, End=3, Abort=4, CreditAck=5
[byte   MediaKind]           // Png=1, Jpeg=2, Webp=3, OggVorbis=4, Utf8Json=5, RawNonExec=6
[uint   TotalBytes]          // 1 .. 1048576 (MaxStreamBytes = 1 MB); на CreditAck = число подтверждённых чанков
[ushort ChunkIndex]          // Индекс чанка (0 .. 127)
[byte[] HeaderSha256]        // 32 байта при Stage == Begin (проверяется на конце); 0 байт в Data/End/Abort
[int    DataLen]             // 0 .. 8192 (MaxStreamChunkBytes = 8192)
[byte[] Data]
```

#### Обязательная бинарная инспекция на `Stage == Begin` (`ChunkIndex == 0`):
Отправитель (до постановки в сеть), `RelayRouter` на сервере и получатель проверяют первые байты `Data`:
- Безусловно **отклоняются**:
  - `0x4D 0x5A` (`"MZ"` — Windows PE `.exe`/`.dll`);
  - `0x7F 0x45 0x4C 0x46` (`"\x7FELF"` — Linux ELF shared object / executable);
  - `0xCA 0xFE 0xBA 0xBE` / `0xFE 0xED 0xFA` (Mach-O);
  - `0x50 0x4B 0x03 0x04` (`"PK\x03\x04"` — ZIP / BepInEx mod archive);
  - `0x21 0x3C 0x61 0x72 0x63 0x68 0x3E` (`!<arch>`), `Rar!`, `7z\xBC\xAF\x27\x1C`, gzip/xz (внутри которых могут прятаться плагины).
- Если `MediaKind` заявлен как `Png`/`Jpeg`/`Webp`/`OggVorbis`/`Utf8Json`, проверяется также соответствие сигнатуре (`\x89PNG`, `\xFF\xD8\xFF`, `RIFF....WEBP`, `OggS`, первый непробельный символ `{`/`[` для JSON).
- При любом нарушении поток немедленно обрывается (`Abort`), квота не освобождается до таймаута, а инцидент пишется в аудит-лог сервера.
