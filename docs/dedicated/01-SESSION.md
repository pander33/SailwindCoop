# 01. Сессия, единый демон `WorldServer`, маршрутизация и протокол

[Карта проекта](README.md) · [Мир и пузыри](02-WORLD-AND-VESSELS.md) · [Экономика и сохранение](04-ECONOMY-AND-SAVE.md) · [Дорожная карта](08-IMPLEMENTATION-ROADMAP.md)

## Разделение ролей и два способа запуска ядра `WorldServer`

В текущем кооперативе `Role.Host` (см. [CoopNet.cs](../../Net/CoopNet.cs)) совмещает три несовместимые в масштабе всей карты роли: владельца вечного сохранения/экономики, сетевой концентратор и физический симулятор всех лодок. Новая архитектура разносит их по явным контрактам, при этом **клиентский мод остаётся единым**:

| Контекст | Что делает | Где исполняется |
|---|---|---|
| **`WorldServer`** (`NetId = 1`, без аватара) | Вечный владелец мира, реестра `VesselId`/`ItemId`/`PlayerId`, WAL-журнала, рынков, миссий, верфи, костей, мировых часов, карты штормов и кластеризатора пузырей. Никогда не создаёт игрока в мире и не участвует в голосе | В **Режиме A (`Host multi-ship world` / `PeerHost`)** — встроен в процесс хоста поверх `EmbeddedHostController` + `SteamLink`/UDP на базе активного `slot0..5.save` (классический P2P `CoopNet` также сохранён); в **Режиме B (`Dedicated`)** — отдельный консольный процесс `SailwindCoop.Server` (`.NET 10`, `net10.0`, Windows/Linux/Docker, 0 GPU) |
| **`BubbleLeader`** | Клиент `Sailwind.exe`, назначенный сервером владельцем физики активного пузыря `(BubbleId, BubbleEpoch)`. Считает `PhysX`, GPU `Crest`, парусную тягу, якоря, швартовы и свободные предметы в радиусе своего пузыря, рассылает `BoatState`/`ControlState` и периодические `BubbleCheckpoint` | На машине ведущего игрока внутри каждого пузыря (при игре в одном пузыре это сам лидер, при уплывании другого экипажа на второй лодке в другой архипелаг — у того пузыря назначается свой `BubbleLeader`) |
| **`BubbleMember`** | Остальные клиенты в том же `BubbleId` | Держат корпуса пузыря кинематическими (`BoatSync` + `NetTransform`), шлют команды управления в пузырь и синхронизируют фазы воды `CrestWaterSync` с лидером пузыря |

Благодаря встроенному `EmbeddedHostController` и действию **«Sync world to save»**, пользователи обычного Steam-кооператива могут запускать мульти-корабельную сессию в 1 клик поверх своего сохранения (с автоматическим редиректом друзей через единый 3D-экран входа и маркер `SW_REDIRECT_DEDICATED`), не упираться в старый потолок 1 км и плавать в разных архипелагах. Выделенный сервер запускает **ровно ту же кодовую базу `WorldServer/`** на `.NET 10` без единой ссылки на `UnityEngine.dll`.

## Совместная компиляция сетевого слоя `Net/` без Unity

Проверка `RuntimeSmoke` гарантирует, что `Net/` не ссылается на `Assembly-CSharp` и `UnityEngine.Time`. Чтобы `Net/` и `WorldServer/` напрямую компилировались как в `SailwindCoop.csproj` (`net46`), так и в `Server/SailwindCoop.Server.csproj` (`net10.0`, константа `HEADLESS_SERVER`) без дублирования DTO-классов:

1. Файл [Net/Primitives/UnityMathShim.cs](../../Net/Primitives/UnityMathShim.cs) под `#if HEADLESS_SERVER` предоставляет совместимые структуры `UnityEngine.Vector2`, `UnityEngine.Vector3`, `UnityEngine.Quaternion` и `Mathf` с идентичными полями и методами, поэтому все сообщения продолжают использовать `Vector3` / `Quaternion` без отдельных обёрток `NetVec3`/`NetQuat`.
2. `NetClock` работает чисто на `Stopwatch` без привязки к `UnityEngine.Time`, а главный цикл `Server/Program.cs` (`RunInteractiveLoop`) вызывает `host.PollNetwork()` с шагом ожидания `waitMs = 1..2 мс` и монотонными логическими часами `_logicOffsetMs` в `WorldServerHost`.
3. Сериализация `NetDataWriter` / `NetDataReader` в [Protocol.cs](../../Net/Protocol.cs) сохраняет полную побайтовую идентичность на `Protocol 137` (`3` float на вектор, `4` float на кватернион), что проверяется в `ProtocolSmoke`.

## Расширение протокола: резерв для P2P и блок `200..255`

В [Messages.cs](../../Net/Messages/Messages.cs) объявлено **`177` значений `MsgType`** (`1..172` = **135** сообщений классического P2P и встроенных адаптеров, включая `167..169` Sailwind Radio и `170..172` Custom Paintings; `176` веток в `Protocol.Create` — `InteractRequest = 50` зарезервирован без кодека, `109..111` исключены в `#if !THUNDERSTORE`):

- **`173..199` (27 ID):** строго зарезервированы под дальнейшее развитие классического P2P / встроенного функционала; `235..237` зарезервированы под `SailwindHeraldChat`, `243..253` не распределены, а слот `250` держится неназначенным для `ProtocolSmoke`.
- **`200..222, 229..234, 238..242, 254..255`:** выделены под единый протокол `WorldServer` + `Bubble Authority` (`Protocol 133..137`), а **`223..228`** — под публичный Mod Network API (`SailwindCoop.ModApi`, см. [01-REGISTRATION-AND-WIRE-PROTOCOL.md](../mod-api/01-REGISTRATION-AND-WIRE-PROTOCOL.md)):

| `MsgType` | Имя сообщения | Канал и доставка | Направление и ключевые поля (фактический C#-контракт) |
|---|---|---|---|
| `200` | `HelloExt` | `0`, ReliableOrdered | `Client -> WorldServer` (двухфазное: `RequestedMode=0` запрос вызова, `RequestedMode=1` подпись): `int ProtocolVersion`, `byte RequestedMode`, `string WorldId`, `string PlayerName`, `string Avatar`, `byte[] IdentityPubKey`, `byte[] AuthSignature`, `byte[] SteamTicketOpt` (используется для передачи `Passcode`), `string CachedTemplateSha256`, `ModCapabilityEntry[] Capabilities`, `string GameBuild`, `ModRegistrationRecord[] ClientModApis` |
| `201` | `HelloExtAck` | `0`, ReliableOrdered | `WorldServer -> Client`: `byte Mode` (`0=Challenge`, `1=AuthAck`), `string WorldId`, `ulong SessionId`, `uint AssignedNetId`, `Guid PlayerId`, `long ServerTick`, `byte[] ChallengeOrAck`, `string TemplateSha256`, `int TemplateRawBytes`, `uint ServerFlags` (`HelloExtServerFlags`: `AllowSteamFriendJoin=1`, `AllowSleepFastForward=2`, `ReadOnlyAccess=4`), `ulong EffectiveModFeatures`, `string PublicEndpoint`, `NegotiatedModApiEntry[] EffectiveModApis` |
| `202` | `TemplateRequest` | `3`, ReliableOrdered | `Client -> WorldServer`: `string TemplateSha256`, `int ResumeChunkIndex` (`-1` при попадании в локальный кэш — сразу запускает `JoinBootstrap`) |
| `203` | `TemplateChunk` | `3`, ReliableOrdered | `WorldServer -> Client`: `int ChunkIndex`, `byte[] Data` (пошаговая подача по `Config.TemplateChunksPerTickPerClient`, чтобы скачка не повышала RTT живых пузырей) |
| `204` | `TemplateEnd` | `3`, ReliableOrdered | `WorldServer -> Client`: `bool Ok`, `string TemplateSha256`, `string Error` |
| `205..207` | `JoinBootstrapBegin / Chunk / End` | `2`, ReliableOrdered | `WorldServer -> Client`: gzip-сжатый бинарный кодек `"JBOT"` (`0x4A424F54`, [JoinBootstrapCodec.cs](../../WorldServer/Storage/JoinBootstrapCodec.cs)): `WorldId`, `SchemaVersion`, `BaselineTick`, `GameDay`, `TimeOfDay`, `DomainRevision`, `PlayerRecord`, `VesselRecord[]`, релевантные игроку/спавну `ItemRecord[]` |
| `208` | `ClientBootstrapReady` | `0`, ReliableOrdered | `Client -> WorldServer`: `ulong SessionId`, `long AppliedBaselineTick`, `bool SceneLoadOk`, `string Error` |
| `209` | `SpawnGrant` | `0`, ReliableOrdered | `WorldServer -> Client`: `uint BubbleId`, `uint BubbleEpoch`, `uint LeaderNetId`, `byte SupportKind` (`0=Shore`, `1=Vessel`), `Guid VesselId`, `ushort BoatIndex`, `uint Generation`, `Vector3 PosePos`, `Quaternion PoseRot`, `uint[] CatchUpBarrierSeq` |
| `210` | `CatchUpBarrier` | `0/1/2`, ReliableOrdered | `WorldServer -> Client`: `uint SubscriptionId`, `byte ChannelIndex`, `uint Seq` (барьер окончания догрузки дельт и `ModStateBaseline` за время загрузки Unity) |
| `211` | `CatchUpAck` | `0`, ReliableOrdered | `Client -> WorldServer`: `uint SubscriptionId`, `uint LastSeq` — только после этого открывается ввод игрока и переводится `Stage = Playing` |
| `212` | `BubbleAssign` | `0`, ReliableOrdered | `WorldServer -> Bubble`: `uint BubbleId`, `uint BubbleEpoch`, `uint LeaderNetId`, `BubbleAssignReason Reason` (`Spawn=0`, `Merge=1`, `Split=2`, `Failover=3`, `Park=4`, `MemberChange=5`), `uint[] MemberNetIds`, `ushort[] SimulatedBoatIndices`, `ushort[] SlavedBoatIndices` |
| `213` | `FarBoatState` | `2`, Unreliable | `Leader -> WorldServer -> FarRing` (2 Гц, `FarBoatIntervalSec = 0.5f`): `ushort BoatIndex`, `uint Generation`, `long Tick`, `Vector3 RealPos`, `Quaternion Rot`, `Vector3 RealVel`, `byte[] SailUnrollCompact` |
| `214` | `BubblePrewarm` | `0`, ReliableOrdered | `WorldServer -> PrewarmTargets`: `uint TargetLeaderNetId`, `int LeaderOriginStepsX`, `int LeaderOriginStepsZ`, `VesselManifestDto[] IncomingVessels`, `WaveCycleDto Cycle`, `float[] PhasesWindAndInertia` |
| `215` | `VesselHandoverFreeze` | `0`, ReliableOrdered | `WorldServer -> OldOwner`: `uint HandoverId`, `uint NewBubbleId`, `uint NewEpoch`, `uint NewLeaderNetId`, `ushort[] BoatIndices` |
| `216` | `VesselHandoverSnapshot` | `0`, ReliableOrdered | `OldOwner -> WorldServer -> NewLeader`: `uint HandoverId`, `uint NewEpoch`, `ushort BoatIndex`, `uint Generation`, `long Tick`, `Vector3 RealPos`, `Quaternion Rot`, `Vector3 LinearVel`, `Vector3 AngularVel`, `float[] RopeLengths`, `float RudderInput`, `bool WheelLocked`, `AnchorSnapshotDto Anchor`, `MooringLinkDto[] Moorings`, `BoatDamageDto Damage`, `DeckItemPoseDto[] LiveItems` |
| `217` | `VesselHandoverCommit` | `0`, ReliableOrdered | `NewLeader -> WorldServer -> Bubble`: `uint HandoverId`, `uint NewEpoch`, `ushort BoatIndex`, `long EngagedAtTick` |
| `218` | `BubbleCheckpoint` | `2`, ReliableOrdered | `BubbleLeader -> WorldServer` (каждые `1,5 с` и при швартовке/якоре/остановке): `uint BubbleId`, `uint BubbleEpoch`, `long Tick`, `VesselCheckpointDto[]`, `SettledItemPoseDto[]` |
| `219` | `MarketQuery` | `1`, ReliableOrdered | `Client -> WorldServer`: `uint RequestId`, `int PortId`, `uint LastKnownPortRevision` |
| `220` | `MarketSnapshot` | `1`, ReliableOrdered | `WorldServer -> Client`: `uint RequestId`, `int PortId`, `uint PortRevision`, `MarketGoodsDto[]`, `CurrencyRatesDto`, `ActiveEventsDto[]` |
| `221` | `OperationReceipt` | `1`, ReliableOrdered | `WorldServer -> Client`: `ulong OperationId`, `Guid ClientRequestGuid`, `byte Status`, `uint DomainRevision`, `byte[] ResultPayload` |
| `222` | `RelayStampedEnvelope` | `0..2`, как вложено | `WorldServer -> BubbleLeader`: `[uint BubbleId][uint BubbleEpoch][uint TrueSenderNetId][byte InnerMsgType][byte[] InnerPayload]`. Исключает подмену `SenderNetId` ведомым и передаёт лидеру пузыря подлинный источник запроса |
| `223..228` | `ModPacketReliable`, `ModPacketUnreliable`, `ModStateWrite`, `ModStateDelta`, `ModStateBaseline`, `ModStreamChunk` | `0` / `2` / `3` | Публичный SDK `SailwindCoop.ModApi`: мультиплексированный 6-байтовый транспорт модов `(uint ModId, ushort MessageId)`, состояние `ModStateStore` / `WAL(18)`, и потоки медиа `Channel 3` (см. [../mod-api/01-REGISTRATION-AND-WIRE-PROTOCOL.md](../mod-api/01-REGISTRATION-AND-WIRE-PROTOCOL.md)) |
| `254` | `BubbleControlEnvelope` | `0/2`, как вложено / ReliableOrdered | `[ushort SubType][byte[] Payload]`: `0x5201` (`BubbleRelayExcludeSenderSubType` — ретрансляция `ControlEvent`/`PumpStroke`/`ItemRequest` от лидера без эха исходному ведомому), а также `100` (`ModBubbleControlSubType.VesselLinkLease`) и `101` (`VesselLinkRelease`) |
| `255` | `WorldAdminEnvelope` | `0`, ReliableOrdered | Операторские команды/ответы (`WorldAdminSubType`: `None=0`, `StatusQuery=1`, `StatusReply=2`, `SaveNow=3`, `Drain=4`, `Kick=5`, `Ban=6`, `ImportOwner=7`, `PauseToggle=8`, `EconomyAuthority=9`, `CommandResult=100`); консоль `WorldServerHost.ExecuteAdminCommand`: `help`, `players` (`list`), `status [--json]`, `panel-snapshot`, `save`, `pause [on\|off]`, `kick`, `ban`, `unban`, `bans`, `op`, `deop`, `ops`, `whitelist`, `modapi`, `plugins`, `drain`, `stop` |

## Маршрутизация `MessageDirection` и `SessionGateway`

В [MessageDirection.cs](../../Net/MessageDirection.cs) метод `Accept(MsgType type, bool receiverIsHost, bool senderHandshaked)` сохранён для классического P2P и клиентского гейта, а на стороне `WorldServerHost` добавлены хелперы и серверный гейт:
- **`AcceptOnWorldServer(type, senderHandshaked, senderIsBubbleLeader)`** — допускает запросы из `IsBubbleLeaderRequest` и пакеты состояния от активного `BubbleLeader` (`IsBubbleBroadcastState`), а также совместимые реле (`IsWorldServerModCompatRelay`) и `GameplayNotice` от лидера пузыря.
- **`IsBubbleLeaderRequest(type)`** — запросы ведомых на палубу/суда (`ControlRequest`, `SteerRequest`, `MooringRequest`, `DamageRequest`, `PushRequest`, `WheelLockRequest`, `MooringCarryRequest`, `DirtRequest`, `AnchorRequest`, `PumpStroke`, `OarStroke`, `LightRequest`, `OrbRequest`, `InstrumentRequest`, `ItemRequest`, `ItemOperationRequest`, `ChartRequest`, `WindRequest`, `FishCatch`, `ResyncRequest`, `TradeSale`, `TradePurchase`, `RefitRequest`, `MissionAccept/Abandon/Deliver`, запросы `Vittles`/`OvenDoor`/`Clothesline`/`Pet`/`PostalBoard`/`Radio`). Сервер проверяет членство в пузыре и оборачивает пакет в `RelayStampedEnvelope` (`222`) с подлинным `TrueSenderNetId` и текущим `BubbleEpoch`.
- **`IsBubbleBroadcastState(type)`** — потоки состояния от `BubbleLeader` (`BoatState`, `ControlState`, `AnchorState`, `MooringState`, `BoatDamageState`, `NpcBoatState`, `EnvState`, `HatchSnapshot`, `MooringCarryState`, `DirtState`, `WavePhases`, `ItemState`, `LightState`, `ItemExtra`, `ItemOperationResult`, `InstrumentState`, `OrbState`, `ChartState`, `StormState`, `TradeSaleReceipt`, `RefitState`, `Mission*`, `BubbleControlEnvelope` `0x5201` и др.), которые сервер ретранслирует только участникам того же `BubbleId` (предварительно кешируя `EnvState` / `WavePhases` для `BubblePrewarm`); персональные пакеты (`PlayerState`, `RodState`, `BeltState`, `CrewNote`, `PlayerSound`, `ChartCursor`) пересылаются в пределах пузыря от любого его участника со штампом `TrueSenderNetId`.
- **`SessionGateway` ([SessionGateway.cs](../../Sync/Bubbles/SessionGateway.cs)):** единый клиентский фасад (`SimulatesBoat`, `DrivesRemoteBoat`, `IsBubbleLeader`, `IsBubbleMember`, `RelayBubbleOrP2P`, `SenderNetId`) — на `BubbleLeader` принимает `RelayStampedEnvelope` только при совпадении `(BubbleId, BubbleEpoch)`.

## Вход без паролей, BIP-340 Schnorr (`coop_identity.key`) и 1-клик мост Steam

### Профиль без ручных логинов (`coop_identity.key` + `LocalInstanceSlot`)
Чтобы обычным игрокам не приходилось регистрировать аккаунты или вводить пароли:
1. При первом запуске клиент создаёт 32-байтный приватный ключ `secp256k1` в `BepInEx/config/SailwindCoop/coop_identity.key` ([IdentityStore.cs](../../WorldServer/Auth/IdentityStore.cs)). При запуске нескольких локальных копий (`Tools/start-copies.ps1`) [LocalInstanceSlot.cs](../../Runtime/Session/LocalInstanceSlot.cs) выделяет каждой копии свой файл профиля/ключа (`coop_identity_2.key`, ...).
2. Двухфазное рукопожатие `HelloExt`: сперва клиент шлёт `RequestedMode = 0` и получает в `HelloExtAck(Mode = 0)` одноразовый 32-байтный `ChallengeOrAck`; затем подписывает связку `(ProtocolVersion, WorldId, IdentityPubKey, Challenge)` алгоритмом **BIP-340 Schnorr** и отправляет `RequestedMode = 1` (вместе с кодом доступа `Passcode` в `SteamTicketOpt`, `Capabilities` и `ClientModApis`). Сервер проверяет подпись (`IdentityCrypto.Verify`) и детерминированно выводит постоянный `PlayerId = DerivePlayerId(IdentityPubKey)`.
3. Если один и тот же `PlayerId` входит повторно с нового сокета (обрыв связи / быстрый реконнект), сервер закрывает старую сессию (`RejectReason.AlreadyConnected`, `reconnect-evicted`), вызывает `ReleaseDisconnectedPlayerHands` для возврата предметов из рук на `LastConfirmedSupport`, обновляет кости/передачу судов и пускает новое соединение.
4. Для приватных серверов поддерживаются `WhitelistIds`, `BlacklistIds`, `AdminIds` (по `PlayerId` / hex `IdentityPubKey`) и общий `Passcode` (при требовании пароля 3D-меню `GameMenuUI` / F8 сразу открывает ввод без выхода в консоль).

### Мост `SteamJoinLink` для входа в 1 кнопку даже на выделенный сервер
Расширяем [SteamJoinLink.cs](../../Net/Transport/SteamJoinLink.cs):
- Формат 1 (как сейчас для `PeerHost`): `+sailwind_coop_join <17-значный SteamID64>` → подключение к хосту через `SteamLink.OpenClient(hostId)`.
- Формат 2 (для `Dedicated` с `AllowSteamFriendJoin = true`): `+sailwind_coop_join srv:<host-or-ip>:<port>` → клиент, уже играющий на таком выделенном сервере, ставит это значение в ключ Rich Presence `connect` (если IP приватный/LAN без публичного домена — опционально передаётся `PublicEndpoint` из конфигурации сервера). Друзья в списке Steam видят кнопку **«Присоединиться к игре»** и по одному клику запускают/подключают Sailwind напрямую к выделенному серверу.

## Конвейер входа клиента без глобального `JoinPause`

В обычном кооперативе [SaveTransferSync.cs](../../Sync/Save/SaveTransferSync.cs) перекачивает всё живое сохранение хоста целиком (`SaveContainer`), пока `JoinPause` держит физику всех игроков на нуле (`Time.timeScale = 0`). В новой схеме живой мир **не останавливается никогда**:

```text
1. HelloExt (Mode=0 -> Challenge) / HelloExt (Mode=1, BIP-340 + Passcode) -> HelloExtAck (Mode=1)
     └─ Сверка версии протокола, GameBuild (SameGameFamily), WorldId и Capabilities/ClientModApis (SMC3).
        CachedTemplateSha256 остаётся в формате HelloExt для совместимости; сервер не использует это поле.
2. TemplateCacheCheck (FileTransfer Ch.3)
     После финального HelloExtAck клиент один раз проверяет размер и SHA-256 локального шаблона.
     └─ При попадании в кэш клиент шлёт TemplateRequest(ResumeChunkIndex = -1); при промахе скачивает
        нейтральный шаблон (маркер SW_NEUTRAL_TEMPLATE_V1 или импортированный .save) с квотой чанков.
3. JoinBootstrap (BulkState Ch.2)
     └─ Сервер снимает срез "JBOT" на BaselineTick: WorldId, GameDay/TimeOfDay, PlayerRecord,
        VesselRecord[], и релевантные ItemRecord[] (пояс/руки/суда/окрестность спавна <= 3000 м).
4. Local SaveContainer Synthesis & LoadGame ([ClientBootstrapSynthesizer.cs](../../Sync/Save/ClientBootstrapSynthesizer.cs))
     └─ При SW_NEUTRAL_TEMPLATE_V1 базовый SaveContainer снимается со сцены (или загружается из байтов .save),
        очищаются чужие якоря/швартовы и накладываются суда/предметы/профиль. При Host multi-ship world с
        SkipDiskStageForLocalHost = true владелец остаётся в сцене без перезагрузки; гость запускает LoadGame.
5. ClientBootstrapReady -> BubbleAssign -> ModStateBaseline -> CatchUpBarrier & SpawnGrant
     └─ Сервер сначала шлёт BubbleAssign (чтобы клиент настроил CoopSessionContext), затем compat-sidecars
        и ModStateBaseline (WorldJoin), маркеры CatchUpBarrier (Ch.0/1/2) и SpawnGrant.
6. CatchUpAck & Playing
     └─ Клиент дожидается всех CatchUpBarrierSeq, снимает накопленные ModStateBaseline, встаёт на позу/судно,
        шлёт CatchUpAck и снимает экран загрузки (другие пузыри при этом не ставились на паузу).
```

Если очередь дельт на шаге 5 переполняется из-за сверхмедленного диска клиента (> 30 с загрузки), сервер обрывает попытку **только этого входа**, освобождая память, без малейшего влияния на других игроков.

## Приёмка модуля сессии

| Сценарий | Ожидаемое поведение |
|---|---|
| `SailwindCoop.Server` без Unity/GPU | Собирается под `.NET 10` (`net10.0`), запускается под Windows/Linux/Docker, держит `world.lock` с `FileShare.Read`, крутит `PollNetwork()` с задержкой `1–2 мс` и монотонными `_logicOffsetMs`, переживает 0 подключений сутками |
| `Host multi-ship world` через Steam (1 клик) | `EmbeddedHostController` разворачивает активный `slot0..5.save` на ходу без перезагрузки сцены, а единый 3D-экран входа прозрачно перенаправляет друзей через `SW_REDIRECT_DEDICATED` и `SteamJoinLink` |
| Вход на движущийся мир (`Dedicated`) | Клиент №3 заходит по кэшированному `template.save`, пока два экипажа плывут в разных морях; у них `0 мс` паузы и нет всплеска RTT |
| Подмена `SenderNetId` или устаревший `BubbleEpoch` | Пакеты прежней эпохи отбрасываются на сервере и клиентах; `RelayStampedEnvelope` исключает спуфинг чужих команд |
| Быстрый реконнект того же `PlayerId` | Старая сессия закрывается, удерживаемые предметы/контролы освобождаются, клиент возвращается в свой профиль и свою опору |
