# 03. Игроки, единый реестр предметов и общение

[Карта проекта](README.md) · [Мир и пузыри](02-WORLD-AND-VESSELS.md) · [Экономика и сохранение](04-ECONOMY-AND-SAVE.md) · [Дорожная карта](08-IMPLEMENTATION-ROADMAP.md)

## Замена проверок `Role.Host` на контекст полномочий (`CoopSessionContext`)

В существующем коде [ItemSync.cs](../../Sync/Items/ItemSync.cs#L17-L18), [BoatSync.cs](../../Sync/Boats/BoatSync.cs#L131) и остальных `*Sync` модулях физическая, экономическая и сетевая власть проверяется жёстким сравнением `_net.Role == Role.Host`. В новой архитектуре единый клиент может одновременно быть:
- `BubbleLeader` для лодок и предметов своего пузыря (`SimulatesBoat(boatIndex) == true`);
- `BubbleMember` для удалённого или сцепленного пузыря (когда другой клиент ведёт оба корпуса);
- подключён к `EmbeddedWorldServer` (`PeerHost`) либо к удалённому `SailwindCoop.Server` (`Dedicated`).

Поэтому введены интерфейс [IAuthorityContext.cs](../../Sync/Bubbles/IAuthorityContext.cs), его реализация [CoopSessionContext.cs](../../Sync/Bubbles/CoopSessionContext.cs) и единый шлюз [SessionGateway.cs](../../Sync/Bubbles/SessionGateway.cs):
- **`IsWorldAuthority`** — истинно на классическом `PeerHost` (когда `!IsDedicatedClient` и `legacyIsHost()`); на выделенном клиенте и у участников `DedicatedClientSession` — `false` (власть мира принадлежит `WorldServerHost`); при локальном хостинге мульти-корабельного мира на своём сохранении клиент дополнительно отслеживает флаг `CoopBehaviour.IsInOwnHostedBubbleWorld`;
- **`HasBubbleAssignment` / `IsBubbleLeader`** — отражают активное назначение `(ActiveBubbleId, ActiveBubbleEpoch)` на клиенте (либо fallback к `legacyIsHost()` в классическом P2P);
- **`SimulatesBoat(ushort boatIndex)`** — истинно на клиенте-владельце `BubbleLeader`, если `boatIndex` входит в `SimulatedBoatIndices` активного пузыря;
- **`SimulatesItem(uint itemId, ushort supportBoatIndex)`** — если задан `supportBoatIndex != ushort.MaxValue`, проверяет `SimulatesBoat(supportBoatIndex)`, иначе (берег/вода) — `IsBubbleLeader`;
- **`DrivesRemoteBoat(ushort boatIndex)`** — истинно для всех `Slaved` корпусов пузыря на `BubbleMember`.

## Присутствие, переход между палубами, потребности и личный сон

| Механика | Существующие модули | Поведение в модели `WorldServer` + `Bubble` |
|---|---|---|
| Поза, голова, руки и IK (`PlayerState`) | [PlayerSync.cs](../../Sync/Players/PlayerSync.cs), [PlayerPlaybackClock.cs](../../Sync/Players/PlayerPlaybackClock.cs), [PoseSupportOrder.cs](../../Sync/Players/PoseSupportOrder.cs) | Клиент локально двигает `playerObserver` и отправляет `PlayerState` серверу (`CoordFrame.Boat` с `BoatIndex` на палубе или `CoordFrame.World` в `real-space` на берегу). `.NET`-сервер обновляет `real-space` координату игрока в пространственном индексе и ретранслирует пакет только участникам того же `BubbleId`. Получатель сначала применяет корпус и `walkCollider`, затем позу, IK и вещь в руке |
| Переход на чужое судно, прыжок, трап, плавание | `PlayerEmbarkerNew`, `BoatLadder`, `PlayerKnockdown`, `SplashDetector` | На сближении до `900 м` обе лодки уже объединены в один `BubbleId` под одним `BubbleLeader`. Когда игрок `B2` прыгает на палубу `A`, меняется только `CoordFrame.Boat` на `BoatIndex(A)` (сброс буфера интерполяции `SupportHistory`, без разрыва подписки). Факт нахождения игрока на чужой лодке ставит **жёсткое ребро зависимости** — сервер запрещает `BubbleSplit`, пока игрок не вернётся на свою лодку или на берег |
| Появление и восстановление (`SpawnGrant` / `Recovery`) | [RecoveryPatches.cs](../../Sync/World/RecoveryPatches.cs), [BoatTeleport.cs](../../Sync/Boats/BoatTeleport.cs), [CoopProfile.cs](../../Sync/Save/CoopProfile.cs) | `WorldServer` хранит последнюю безопасную опору профиля `(SupportKind, VesselId, Generation, DeckPose)` или `(SceneKey, RealPose)`. При входе: 1) если опора — своё или экипажное судно, сервер спавнит игрока прямо на его текущих координатах (пробуждая судно из `Parked` или вводя игрока в его живой пузырь); 2) если судно затонуло или недоступно — в последнем посещённом порту профиля. Fallback «лодка хоста #1» полностью удалён |
| Потребности (`Food`, `Water`, `Sleep`, `Vitamins`, `Protein`, `Alcohol`, `Tobacco`) | `NeedsFrameRatePatches`, `PlayerNeeds` | Канонические значения хранятся в `PlayerProfile` на `.NET`-сервере. Клиент плавно тикает локальный расход и периодически синхронизирует дельты; употребление еды/воды подтверждается серверной операцией над `ItemId` (исключая двойное питание при обрыве). Пока игрок оффлайн, его потребности не расходуются (исключая смерть от голода в отключке) |
| Сон на койке, таверна, онсэн | [SleepSync.cs](../../Sync/World/SleepSync.cs) | **Личный неблокирующий сон (`×4`):** на Dedicated/Bubble игрок восстанавливает бодрость на темпе `PersonalWarp = 4f` без остановки и перемотки мировых часов на сервере (`WorldServerHost` ведёт часы непрерывно; `HelloExtAck.ServerFlags` пробрасывает `AllowSleepFastForward` из `ServerConfig.AllowAllOnlineSleepFastForward`, а общий сон с затмением сохранён в классическом P2P `IsP2PHost`). Тревога лодки (`GameplayNoticeKind.BoatAlarm`) будит спящих на этом корпусе |
| Посадка (`Sit`/`Lean`), эмоции, аватары | `PlayerSit`, `SitGeometry`, `AvatarCatalog`, `NpcAppearance`, `AvatarBodyEffects` | Строка выбранного скина хранится в профиле игрока на `.NET`-сервере; `AvatarChange` обновляет её и рассылает текущему пузырю. Привязка сидения к перилам/бочке/берегу и дым трубки/пар дыхания передаются только внутри активного `BubbleId` |

## Единый реестр предметов (`ItemId`) между `WorldServer` и `BubbleLeader`

Вся предметная база мира централизована на `.NET`-сервере, но живая физика палубы и бросков распределена по пузырям:

1. **Единый аллокатор ID.** Только `.NET`-сервер выдаёт вечный `uint ItemId` (хранится в `world-state.bin` и проецируется `1:1` в `SavePrefabData.instanceId` при `JoinBootstrapDto`). Угадывание соответствия двух одинаковых ящиков по расстоянию в режиме постоянного мира запрещено.
2. **Структура записи `ItemRecord` на `.NET`-сервере:**
   - `uint ItemId`, `int PrefabIndex`, `uint LifecycleRevision`, `uint ItemRevision`;
   - `CanonicalPlacement`: `WorldShore(SceneKey, RealPose)` | `VesselDeck(VesselId, LocalPose, Nailed)` | `Container(CrateItemId, LocalPose)` | `Fixture(ParentItemId, SlotKey)` | `PlayerBelt(PlayerId, Slot 0..4)` | `PlayerHand(PlayerId, LastConfirmedSupport)` | `Tombstone(Reason)`;
   - `SemanticState` (поля `ItemRecord` в [WorldModels.cs](../../WorldServer/Storage/WorldModels.cs)): прочность (`Health`), количество (`Amount`), числовые слоты `ExtraValues[5]`, серверная отметка `LastTickUtcMs` и причина удаления `TombstoneReason`; состояния адаптеров и модовых предметов хранятся отдельно в `Sidecars["compat:*"]` ([ServerModCompatCoordinator.cs](../../WorldServer/Mods/ServerModCompatCoordinator.cs)) и `Sidecars["modapi:v1"]` ([ModApiStore.cs](../../WorldServer/Mods/ModApiStore.cs)).

```text
[Свободен на палубе/берегу/воде] ──> Физику (ItemRigidbody на walkCol / SimpleFloatingObject) ведёт BubbleLeader.
                                     Покойные позы и изменения фиксируются в BubbleCheckpoint.
[В руке PlayerId]                 ──> Сервер переводит в PlayerHand(PlayerId, LastConfirmedSupport).
                                     Держатель шлёт позу в пузырь. При обрыве связи сервер САМ возвращает
                                     предмет на LastConfirmedSupport с новой ItemRevision (нет потерь и дюпа!).
[На личном поясе Belt(0..4)]      ──> ItemId сохраняется на сервере в PlayerBelt(PlayerId, Slot);
                                     внутри пузыря BeltState отображает модель на поясе аватара.
[В ящике/трюме/контейнере]       ──> Атомарный перенос в Container(CrateItemId); масса корпуса обновляется
                                     на BubbleLeader, состав известен серверу.
[Истрачен/сдан/уничтожен]         ──> Tombstone с LifecycleRevision; любой опоздавший пакет игнорируется.
```

### Поведение конкретных предметных механик

| Механика | Существующие файлы | Контракт в новой архитектуре |
|---|---|---|
| Подбор, бросок, перехват в воздухе, крепление к стене (`F`) | [ItemSync.cs](../../Sync/Items/ItemSync.cs), [ItemSync.Physics.cs](../../Sync/Items/ItemSync.Physics.cs), [ItemStateGate.cs](../../Sync/Items/ItemStateGate.cs), `ItemCatchSync` | Попытка взятия/размещения шлёт запрос с `KnownRevision`. Коллизия стены проверяется по `walkCollider` у игрока/лидера; свободный полёт и перехват в окно `0,28 с` разрешает `BubbleLeader`; итоговая опора фиксируется на сервере. При `VesselHandover` живые летящие или катящиеся предметы передаются в `VesselHandoverSnapshot.LiveItems` вместе с их скоростями |
| Готовка, печи, котлы, чайники, порча еды, топливо | `ItemAgeing`, `ItemComponents`, `ItemSemanticState` | Во время активности пузыря тикают у `BubbleLeader` (периодически сбрасываются на сервер через `ItemExtra` / `BubbleCheckpoint`). Пока судно в состоянии `Parked` (0 игроков рядом), время готовки и остывания сдвигается линейно по разнице мирового календаря при пробуждении пузыря — печь при отсутствии людей не сжигает корабль, но остывает честно |
| Составные операции (топор, нарезка, конопатка, масло, свечи, соль, переливание) | [ItemOperations.cs](../../Sync/Items/ItemOperations.cs), `OperationLedger` | Каждый шаг проходит через WAL `OperationId` на `.NET`-сервере: исходный расходник уменьшается/удаляется, а созданные дрова/куски/запечатанные ящики получают постоянные `ItemId` и квитанцию ровно один раз |
| Рыбалка, удочка, поплавок и улов | `ItemInstruments`, `InstrumentRequestEpoch`, `FishCatch`, `RodState` | Визуал лески/поплавка (`RodState`) транслируется внутри пузыря; успешная подсечка рыбы отправляет `FishCatch` с `OperationId` на `.NET`-сервер для выдачи нового `ItemId` без дубликатов при повторе пакета |
| Карты, приборы, тотем ветра, точки сбора и двери домов | `ChartSync`, `WindTotemSync`, `OrbCarrySync`, `ForageSync`, `HouseDoorSync` | Запросы взаимодействия (`ChartRequest`, `WindRequest`, `OrbRequest`, `InstrumentRequest`) маршрутизируются `WorldServerHost` активному `BubbleLeader` через `RelayStampedEnvelope` (`222`), а ответы состояния и 3D-курсор (`ChartCursor`) рассылаются внутри пузыря. `ForageTaken` (с проверкой конечного `Cooldown`) и `HouseDoor` валидируются по стадии `Playing` и ретранслируются внутри активного пузыря `WorldServerHost` |

## Голос, звуковая окклюзия и настольные кости

| Подсистема | Исполнение в единой архитектуре | Критерий приёмки |
|---|---|---|
| **Пространственный 3D-голос + структурная окклюзия** | Захват микрофона, `sailwind_rnnoise.dll`, `sailwind_opus.dll`, `VoiceSpeaker` и вычисление затухания/фильтра через переборки ([WorldAudioOcclusion.cs](../../Sync/World/WorldAudioOcclusion.cs), [AudioOcclusionMath.cs](../../Sync/World/AudioOcclusionMath.cs)) выполняются **исключительно на клиентах**. `.NET`-сервер не линкует нативные аудио-библиотеки, не декодирует Opus и не грузит коллайдеры: он валидирует заголовок `VoiceData`, подставляет подлинный `SpeakerNetId` и за `O(размер_пузыря)` пересылает кадр участникам того же пузыря в пределах `70 м` (или `135 м` при `Shout`) | Речь в трюме слышна с приглушением переборками, на другом архипелаге `0` байт голосового трафика, на сервере `0%` CPU на DSP |
| **Звуки действий (`PlayerActionSoundSync`)** | Пересылаются сервером только внутри пузыря; зацикленные звуки (лебёдка, удочка) останавливаются на клиентах автоматически при уходе источника из пузыря или обрыве связи; окклюзия применяется у слушателя | Нет «зависших» звуков при расхождении пузырей или `Alt+F4` одного игрока |
| **Кости и «Кости лжеца» ([DiceSync.cs](../../Sync/Dice/DiceSync.cs), [ServerDiceEngine.cs](../../WorldServer/Social/ServerDiceEngine.cs))** | Движок столов (`DiceGame`, `LiarDiceGame`) исполняется в чистом C# на `.NET`-сервере: `ServerDiceEngine` держит монотонный `_maxRevision`, адресует скрытые кости каждой чашки индивидуально, списывает/начисляет ставки и возвраты при обрыве связи через `EconomyEngine`, использует отложенное завершение анимации броска (`AdvanceTables` по `RollDurationMs`), переводит сброшенные столы `Folding -> Removed` с отслеживанием `_removedTableIds` и переназначает пузырь стола через `ReassignOwnerBubble` | Одновременные партии в двух разных тавернах/кораблях; скрытые кости нельзя подсмотреть сниффером трафика; корректное завершение/возврат при дисконнекте |
