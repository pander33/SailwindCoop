# 01. Сессия, единый демон `WorldServer`, маршрутизация и протокол

[Карта проекта](README.md) · [Мир и пузыри](02-WORLD-AND-VESSELS.md) · [Экономика и сохранение](04-ECONOMY-AND-SAVE.md) · [Дорожная карта](08-IMPLEMENTATION-ROADMAP.md)

## Разделение ролей и два способа запуска ядра `WorldServer`

В текущем кооперативе `Role.Host` (см. [CoopNet.cs](../../Net/CoopNet.cs)) совмещает три несовместимые в масштабе всей карты роли: владельца вечного сохранения/экономики, сетевой концентратор и физический симулятор всех лодок. Новая архитектура разносит их по явным контрактам, при этом **клиентский мод остаётся единым**:

| Контекст | Что делает | Где исполняется |
|---|---|---|
| **`WorldServer`** (`NetId = 1`, без аватара) | Вечный владелец мира, реестра `VesselId`/`ItemId`/`PlayerId`, WAL-журнала, рынков, миссий, верфи, костей, мировых часов, карты штормов и кластеризатора пузырей. Никогда не создаёт игрока в мире и не участвует в голосе | В **Режиме A (`PeerHost`)** — встроен как `EmbeddedWorldServer` в процессе хоста поверх `SteamLink`/UDP; в **Режиме B (`Dedicated`)** — отдельный консольный процесс `SailwindCoop.Server` (`.NET 8`, Windows/Linux/Docker, 0 GPU) |
| **`BubbleLeader`** | Клиент `Sailwind.exe`, назначенный сервером владельцем физики активного пузыря `(BubbleId, BubbleEpoch)`. Считает `PhysX`, GPU `Crest`, парусную тягу, якоря, швартовы и свободные предметы в радиусе своего пузыря, рассылает `BoatState`/`ControlState` и периодические `BubbleCheckpoint` | На машине ведущего игрока внутри каждого пузыря (в `PeerHost` при игре в одном пузыре это сам хост, при уплывании гостя на второй лодке в другой архипелаг — гость становится `BubbleLeader` второго пузыря!) |
| **`BubbleMember`** | Остальные клиенты в том же `BubbleId` | Держат корпуса пузыря кинематическими (`BoatSync` + `NetTransform`), шлют команды управления в пузырь и синхронизируют фазы воды `CrestWaterSync` с лидером пузыря |

Благодаря встроенному `EmbeddedWorldServer`, пользователи обычного Steam-кооператива продолжают нажимать одну кнопку **Host**, а их друзья — **Join Game** в Steam, но при этом получают снятие лимита 1 км, независимое плавание в разных архипелагах и сохранность мира. Выделенный сервер запускает **ровно ту же библиотеку `SailwindCoop.WorldServer`** без единой ссылки на `UnityEngine`.

## Отвязка сетевого слоя `Net/` от Unity

Проверка `RuntimeSmoke` уже гарантирует, что `Net/` не ссылается на `Assembly-CSharp` и `UnityEngine.Time`, однако классы сообщений сейчас используют `UnityEngine.Vector3` и `UnityEngine.Quaternion`. Чтобы `SailwindCoop.Protocol` и `SailwindCoop.WorldServer` собирались под чистый `.NET 8` (без Unity DLL):

1. Ввести чистые структуры `NetVec3` (`float X, Y, Z`) и `NetQuat` (`float X, Y, Z, W`) с методами `Dot`, `SqrMagnitude`, `Normalized` и операторами явного/неявного преобразования в плагине (`#if UNITY_PLUGIN`).
2. Заменить `System.Diagnostics` / `NetClock` без привязки к Unity (уже опирается на `Stopwatch`).
3. Сохранить побайтовую идентичность сериализации `NetDataWriter` / `NetDataReader` с Protocol 132 (три float на вектор, четыре float на кватернион), чтобы existing-тесты `ProtocolSmoke` проходили без изменений.

## Расширение протокола: резерв для `main` и блок `200..255`

В [Messages.cs](../../Net/Messages/Messages.cs) объявлено 129 типов `MsgType` со значениями `1..166` (старший — `VittlesPourRequest = 166`; `93/94` зарезервированы историей в документации, `109..111` исключены в `#if !THUNDERSTORE`). Чтобы разработка фич на `main` могла идти параллельно без конфликтов нумерации:

- **`167..199` (33 ID):** строго зарезервированы под дальнейшее развитие обычной ветки `main`.
- **`200..255`:** выделены под единый протокол `WorldServer` + `Bubble Authority` (с поднятием `Protocol.Version` при включении в сборку):

| `MsgType` | Имя сообщения | Канал и доставка | Направление и ключевые поля (C# контракт) |
|---|---|---|---|
| `200` | `HelloExt` | `0`, ReliableOrdered | `Client -> WorldServer`: `int ProtocolVersion`, `byte RequestedMode`, `string WorldId`, `string PlayerName`, `string Avatar`, `byte[32] IdentityPubKey`, `byte[] AuthSignature`, `byte[] SteamTicketOpt`, `string CachedTemplateSha256`, `ModCapabilityEntry[] Capabilities`, `string GameBuild` |
| `201` | `HelloExtAck` | `0`, ReliableOrdered | `WorldServer -> Client`: `byte Mode` (`0=PeerHost`, `1=Dedicated`), `string WorldId`, `ulong SessionId`, `uint AssignedNetId`, `Guid PlayerId`, `long ServerTick`, `byte[32] ChallengeOrAck`, `string TemplateSha256`, `int TemplateRawBytes`, `uint ServerFlags` (`AllowSteamFriendJoin` и др.) |
| `202` | `TemplateRequest` | `3`, ReliableOrdered | `Client -> WorldServer`: `string TemplateSha256`, `int ResumeChunkIndex` |
| `203` | `TemplateChunk` | `3`, ReliableOrdered | `WorldServer -> Client`: `int ChunkIndex`, `byte[] Data` (ограничение полосы на клиента, чтобы скачка шаблона не повышала RTT живых пузырей) |
| `204` | `TemplateEnd` | `3`, ReliableOrdered | `WorldServer -> Client`: `bool Ok`, `string TemplateSha256`, `string Error` |
| `205..207` | `JoinBootstrapBegin / Chunk / End` | `2`, ReliableOrdered | `WorldServer -> Client`: сжатый gzip `JoinBootstrapDto` (~20–60 КБ): `WorldGlobalDto` (время, день, погода, `modData`), `PlayerProfileDto` (валюты, репутация, потребности, пояс `0..4`, 5 слотов миссий), `VesselsBootstrapDto[]` (все суда мира + `Refit`), `SpawnBubbleItemsDto[]`, `long BaselineTick` |
| `208` | `ClientBootstrapReady` | `0`, ReliableOrdered | `Client -> WorldServer`: `ulong SessionId`, `long AppliedBaselineTick`, `bool SceneLoadOk`, `string Error` |
| `209` | `SpawnGrant` | `0`, ReliableOrdered | `WorldServer -> Client`: `uint BubbleId`, `uint BubbleEpoch`, `uint LeaderNetId`, `byte SupportKind` (`0=Shore`, `1=Vessel`), `Guid VesselId`, `ushort BoatIndex`, `uint Generation`, `NetVec3 PosePos`, `NetQuat PoseRot`, `uint[] CatchUpBarrierSeq` |
| `210` | `CatchUpBarrier` | `0/1/2`, ReliableOrdered | `WorldServer -> Client`: `uint SubscriptionId`, `byte ChannelIndex`, `uint Seq` (барьер окончания догрузки дельт за время загрузки Unity) |
| `211` | `CatchUpAck` | `0`, ReliableOrdered | `Client -> WorldServer`: `uint SubscriptionId`, `uint LastSeq` — только после этого разблокируется ввод игрока |
| `212` | `BubbleAssign` | `0`, ReliableOrdered | `WorldServer -> Bubble`: `uint BubbleId`, `uint BubbleEpoch`, `uint LeaderNetId`, `byte Reason` (`Spawn/Merge/Split/Failover/Park`), `uint[] MemberNetIds`, `ushort[] SimulatedBoatIndices`, `ushort[] SlavedBoatIndices` |
| `213` | `FarBoatState` | `2`, Unreliable | `Leader -> WorldServer -> FarRing` (1–2 Гц): `ushort BoatIndex`, `uint Generation`, `long Tick`, `NetVec3 RealPos`, `NetQuat Rot`, `NetVec3 RealVel`, `byte[] SailUnrollCompact` |
| `214` | `BubblePrewarm` | `0`, ReliableOrdered | `WorldServer -> PrewarmTargets`: `uint TargetLeaderNetId`, `int LeaderOriginStepsX`, `int LeaderOriginStepsZ`, `VesselManifestDto[] IncomingVessels`, `WaveCycleDto Cycle`, `float[] PhasesWindAndInertia` |
| `215` | `VesselHandoverFreeze` | `0`, ReliableOrdered | `WorldServer -> OldOwner`: `uint HandoverId`, `uint NewBubbleId`, `uint NewEpoch`, `uint NewLeaderNetId`, `ushort[] BoatIndices` |
| `216` | `VesselHandoverSnapshot` | `0`, ReliableOrdered | `OldOwner -> WorldServer -> NewLeader`: `uint HandoverId`, `uint NewEpoch`, `ushort BoatIndex`, `uint Generation`, `long Tick`, `NetVec3 RealPos`, `NetQuat Rot`, `NetVec3 LinearVel`, `NetVec3 AngularVel`, `float[] RopeLengths`, `float RudderInput`, `bool WheelLocked`, `AnchorSnapshotDto Anchor`, `MooringLinkDto[] Moorings`, `BoatDamageDto Damage`, `DeckItemPoseDto[] LiveItems` |
| `217` | `VesselHandoverCommit` | `0`, ReliableOrdered | `NewLeader -> WorldServer -> Bubble`: `uint HandoverId`, `uint NewEpoch`, `ushort BoatIndex`, `long EngagedAtTick` |
| `218` | `BubbleCheckpoint` | `2`, ReliableOrdered | `BubbleLeader -> WorldServer` (каждые `1,5 с` и при швартовке/якоре/остановке): `uint BubbleId`, `uint BubbleEpoch`, `long Tick`, `VesselCheckpointDto[]`, `SettledItemPoseDto[]` |
| `219` | `MarketQuery` | `1`, ReliableOrdered | `Client -> WorldServer`: `uint RequestId`, `int PortId`, `uint LastKnownPortRevision` |
| `220` | `MarketSnapshot` | `1`, ReliableOrdered | `WorldServer -> Client`: `uint RequestId`, `int PortId`, `uint PortRevision`, `MarketGoodsDto[]`, `CurrencyRatesDto`, `ActiveEventsDto[]` |
| `221` | `OperationReceipt` | `1`, ReliableOrdered | `WorldServer -> Client`: `ulong OperationId`, `Guid ClientRequestGuid`, `byte Status`, `uint DomainRevision`, `byte[] ResultPayload` |
| `222` | `RelayStampedEnvelope` | `0..2`, как вложено | `WorldServer -> BubbleLeader/Members`: `[uint BubbleId][uint BubbleEpoch][uint TrueSenderNetId][byte InnerMsgType][byte[] InnerPayload]`. Исключает подмену `SenderNetId` ведомым и передаёт лидеру пузыря источник запроса |
| `254` | `BubbleControlEnvelope` | `0/2`, ReliableOrdered | Расширяемый суб-протокол пузыря: `[ushort SubType][byte[] Payload]` (новые подтипы без расхода 1-байтного `MsgType`) |
| `255` | `WorldAdminEnvelope` | `0`, ReliableOrdered | Операторские команды и ответы: `[ushort SubType][byte[] Payload]` (`status`, `save`, `drain`, `kick`, `ban`, `import-owner`, `pause`) |

## Рефактор маршрутизации в `MessageDirection`

В [MessageDirection.cs](../../Net/MessageDirection.cs) метод `Accept(MsgType type, bool receiverIsHost, bool senderHandshaked)` сейчас отвергает любой пакет `MsgFlow.ToHost`, если получатель работает в роли `Role.Client`. В пузырьковой архитектуре это сломает управление чужим судном, потому что `BubbleLeader` — это клиент, которому `WorldServer` пересылает `SteerRequest`, `ControlRequest`, `MooringRequest`, `AnchorRequest`, `DamageRequest`, `PushRequest`, `OarStroke`, `LightRequest`, `WheelLockRequest`, `MooringCarryRequest`, `DirtRequest`, `ItemOperationRequest` и т. д. от ведомых того же пузыря.

Поэтому `MsgFlow` разделяется на четыре чётких потока:
1. **`ToWorldServer`** — рукопожатие, загрузка шаблона, профиль, экономика, миссии, оплата верфи, кости, `BubbleCheckpoint`, `VesselHandoverSnapshot`, `MarketQuery`, `ResyncRequest`. Принимается **только** на `WorldServer` (`Embedded` или `Dedicated`).
2. **`ToBubbleLeader`** — физические запросы палубы и удержания предметов (`ControlRequest`, `SteerRequest`, `MooringRequest`, `AnchorRequest`, `DamageRequest`, `PushRequest`, `OarStroke`, `PumpStroke`, `WheelLockRequest`, `MooringCarryRequest`, `LightRequest`, `OrbRequest`, `InstrumentRequest`, `ItemRequest`).
   - От клиента к `WorldServer`: сервер проверяет `senderHandshaked`, находит активный пузырь отправителя `(BubbleId, BubbleEpoch)`, заворачивает пакет в `RelayStampedEnvelope` с подлинным `TrueSenderNetId` (игнорируя любой ID внутри клиентского тела, если он там есть) и пересылает **только текущему `BubbleLeader`** (или исполняет локально в `PeerHost`, если лидер — сам хост).
   - От `WorldServer` к клиенту: принимается **только** в `RelayStampedEnvelope` при условии, что `Packet.BubbleEpoch == LocalActiveBubbleEpoch` и этот клиент — текущий `BubbleLeader`.
3. **`ToBubbleMembers`** — `BoatState`, `ControlState`, `AnchorState`, `MooringState`, `BoatDamageState`, `NpcBoatState`, `EnvState` (локальная погода пузыря), `ItemState`, `LightState`, `WavePhases`. Идут от `BubbleLeader` к `WorldServer` и ретранслируются без тяжелого разбора всем `BubbleMembers` с тем же `BubbleId`.
4. **`WorldBroadcastOrTargeted`** — `SessionRoster`, `StormState`, `FarBoatState`, `OperationReceipt`, `WalletState`, `MissionJournal`, `VoiceData` (реле с фильтром дистанции внутри пузыря).

## Вход без паролей, аутентификация профиля и 1-клик мост Steam

### Профиль без ручных логинов (`coop_identity.key`)
Чтобы обычным игрокам не приходилось регистрировать аккаунты или вводить пароли:
1. При первом запуске клиент создаёт стойкую пару ключей в `BepInEx/config/SailwindCoop/coop_identity.key` (открытый `IdentityPubKey` 32 байта + секретный ключ подписи; `start-copies.ps1` для локальных тестов разных копий на одном ПК автоматически задаёт разные каталоги профилей или ключ экземпляра).
2. На этапе `HelloExt` клиент передаёт `IdentityPubKey` и подпись `SessionChallenge`; `WorldServer` однозначно вычисляет постоянный `PlayerId = Hash128(IdentityPubKey)` (а если подключён через Steam — опционально привязывает `SteamID64` после проверки сессионного билета).
3. Если один и тот же `PlayerId` пытается войти повторно с другого сокета (обрыв связи / быстрый реконнект), сервер закрывает старое полуоткрытое соединение, запускает освобождение рук/контролов старой сессии, ждёт подтверждения очистки и только затем пускает новое соединение.
4. Для приватных серверов поддерживается простой белый/чёрный список по `PlayerId` / `SteamID64` или общий код доступа сервера (без передачи ключа по незашифрованным логам и ростеру).

### Мост `SteamJoinLink` для входа в 1 кнопку даже на выделенный сервер
Расширяем [SteamJoinLink.cs](../../Net/Transport/SteamJoinLink.cs):
- Формат 1 (как сейчас для `PeerHost`): `+sailwind_coop_join <17-значный SteamID64>` → подключение к хосту через `SteamLink.OpenClient(hostId)`.
- Формат 2 (для `Dedicated` с `AllowSteamFriendJoin = true`): `+sailwind_coop_join srv:<host-or-ip>:<port>` → клиент, уже играющий на таком выделенном сервере, ставит это значение в ключ Rich Presence `connect` (если IP приватный/LAN без публичного домена — опционально передаётся `PublicEndpoint` из конфигурации сервера). Друзья в списке Steam видят кнопку **«Присоединиться к игре»** и по одному клику запускают/подключают Sailwind напрямую к выделенному серверу.

## Конвейер входа клиента без глобального `JoinPause`

В обычном кооперативе [SaveTransferSync.cs](../../Sync/Save/SaveTransferSync.cs) перекачивает всё живое сохранение хоста целиком (`SaveContainer`), пока `JoinPause` держит физику всех игроков на нуле (`Time.timeScale = 0`). В новой схеме живой мир **не останавливается никогда**:

```text
1. HelloExt / HelloExtAck
     └─ Сверка Protocol, WorldId, ModCapabilityManifest, подписи PlayerId и CachedTemplateSha256.
2. TemplateCacheCheck (FileTransfer Ch.3, только при промахе кэша)
     └─ Клиент проверяет BepInEx/cache/SailwindCoop/templates/<sha256>.save.
        При отсутствии скачивает шаблон с сервера с ограничением скорости (до 16 чанков/тик).
3. JoinBootstrap (BulkState Ch.2, ~20-60 КБ gzip)
     └─ Сервер снимает срез на BaselineTick: WorldGlobalDto, PlayerProfileDto, VesselsBootstrapDto,
        SpawnBubbleItemsDto (только предметы зоны появления и личного пояса!).
4. Local SaveContainer Synthesis & LoadGame
     └─ Клиент в памяти десериализует шаблон template.save, накладывает JoinBootstrapDto
        (полностью очищая лишние свободные предметы шаблона и подставляя реальные лодки/вещи/профиль),
        пишет во временный staged-путь и запускает штатный StartMenu.LoadGame(slot6).
        (В это время мир на сервере и остальные пузыри продолжают плыть!)
5. ClientWorldLoaded -> ClientBootstrapReady -> CatchUp & SpawnGrant
     └─ За 3-8 секунд локальной загрузки сцены сервер складывает надёжные изменения этого
        SubscriptionId в ограниченную очередь. Получив ClientBootstrapReady, сервер досылает
        дельта-хвост, маркеры CatchUpBarrier по каналам и SpawnGrant.
6. Engage & Playing
     └─ Клиент применяет дельты, выставляет позу лодки (EngageSlave + Physics.SyncTransforms() либо
        перенимает динамику как единственный BubbleLeader), шлёт CatchUpAck и снимает экран загрузки.
```

Если очередь дельт на шаге 5 переполняется из-за сверхмедленного диска клиента (> 30 с загрузки), сервер обрывает попытку **только этого входа**, освобождая память, без малейшего влияния на других игроков.

## Приёмка модуля сессии

| Сценарий | Ожидаемое поведение |
|---|---|
| `SailwindCoop.Server` без Unity/GPU | Собирается под `.NET 8`, запускается под Windows/Linux, берет `world.lock`, переживает 0 подключений сутками |
| `PeerHost` через Steam (1 клик) | Запускает `EmbeddedWorldServer` в процессе; друг жмёт «Join Game» в Steam и уплывает на второй лодке в другой архипелаг без лимита 1 км |
| Вход на движущийся мир (`Dedicated`) | Клиент №3 заходит по кэшированному `template.save`, пока два экипажа плывут в разных морях; у них `0 мс` паузы и нет всплеска RTT |
| Подмена `SenderNetId` или устаревший `BubbleEpoch` | Пакеты прежней эпохи отбрасываются на сервере и клиентах; `RelayStampedEnvelope` исключает спуфинг чужих команд |
| Быстрый реконнект того же `PlayerId` | Старая сессия закрывается, удерживаемые предметы/контролы освобождаются, клиент возвращается в свой профиль и свою опору |
