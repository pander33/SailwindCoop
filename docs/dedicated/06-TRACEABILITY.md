# 06. Покрытие протокола и исходные факты

[Карта проекта](README.md)

## Протокол 132

По `MsgType` в полном варианте объявлено 129 ID. В `Protocol.Create` найдено 128 ветвей создания сообщения, в `CoopNet` и `CoopBehaviour.Dispatch` — 125 типов с ветвлением при приёме, включая преддиспетчеризацию Pause и Voice. Это статическая сверка трёх файлов, не доказательство выполнения ветвей при игре. Для Thunderstore 109–111 исключаются условиями сборки и сохраняют числовой резерв. Покрытие ниже включает каждое значение enum ровно один раз. Группировка указывает основной проектный контракт; у модовых механик может быть дополнительная зависимость от базовой модели.

| Домен | MsgType | Что проверяет будущая приёмка |
|---|---|---|
| [Сессия, часы и жизненный цикл](01-SESSION.md) | `Hello`, `HelloAck`, `Reject`, `Disconnect`, `TimeSync`, `SessionRoster`, `GameplayNotice`, `PauseRequest`, `PauseState`, `ResyncRequest`, `ModManifest`, `ModSyncResult`, `ModFileRequest`, `ModFileChunk`, `ModFileEnd`, `SaveSnapshotBegin`, `SaveSnapshotChunk`, `SaveSnapshotEnd`, `ClientWorldLoaded` | Вход, курсор базы, таймаут попытки, административная пауза. `ResyncRequest` идёт в домен запрошенной сущности |
| [Суда, палуба и погода](02-WORLD-AND-VESSELS.md) | `BoatState`, `EnvState`, `ControlState`, `AnchorState`, `MooringState`, `BoatDamageState`, `ControlEvent`, `ControlRequest`, `SteerRequest`, `MooringRequest`, `DamageRequest`, `PushRequest`, `StormState`, `WavePhases`, `NpcBoatState`, `HatchSnapshot`, `WheelLockRequest`, `MooringCarryRequest`, `MooringCarryState`, `DirtRequest`, `DirtState`, `AnchorRequest`, `PumpStroke`, `OarStroke` | Вход физической зоны, база зависимостей, адрес компоновки и авторитетный шаг |
| [Игроки и предметы](03-PLAYERS-AND-ITEMS.md) | `SpawnObject`, `DespawnObject`, `PlayerState`, `LightState`, `LightRequest`, `ItemState`, `ItemRequest`, `ItemExtra`, `WindRequest`, `FishCatch`, `SleepState`, `AvatarChange`, `RodState`, `ItemOperationRequest`, `ItemOperationResult`, `ChartRequest`, `ChartState`, `OrbRequest`, `OrbState`, `InstrumentRequest`, `InstrumentState`, `SleepRequest`, `HouseDoor`, `SleepPresence`, `DiceRequest`, `DiceState`, `DiceResult`, `DiceBaseline`, `DiceJournal`, `ForageTaken`, `BeltState`, `CrewNote`, `PlayerSound`, `ChartCursor`, `VoiceData` | Поза и кадр, зона/предмет, приватная проекция, локальный звук, актёр и жизненный цикл реплики |
| [Экономика, договоры и верфь](04-ECONOMY-AND-SAVE.md) | `MissionJournal`, `MissionReward`, `MissionAccept`, `MissionAbandon`, `BoatPurchase`, `MissionDeliver`, `MissionDeliverResult`, `RefitRequest`, `RefitState`, `MoneyTransfer`, `MoneyOffer`, `WalletState`, `WalletDelta`, `ShopTaken`, `EconomyState`, `EconomyDelta`, `FinancedCargo`, `OfficeState`, `TradeSale`, `TradeSaleReceipt`, `TradePurchase` | Рынок, личный/судовой счёт, постоянная квитанция и барьер поколения судна |
| [Возможности модов](05-COMPATIBILITY.md) | `HookAttachment`, `SailDamage`, `PetState`, `PetRequest`, `PostalBoardRequest`, `PostalBoard`, `SoupMugState`, `BoatColorState`, `TarpState`, `KeepsakeState`, `PlayerHomeState`, `FishingBoatState`, `EncounterState`, `LeopardState`, `AlarmClockState`, `ClimateState`, `ThrowingHookPull`, `SailPaint`, `SeaLife`, `EconomicEventsState`, `BetterPortsDock`, `ClotheslineRequest`, `ClotheslineState`, `VittlesAction`, `OvenDoorRequest`, `VittlesPourRequest` | Активность мода, область действия, устойчивые ключи и собственная приёмка адаптера |
| [Декодируются, без входного обработчика в срезе](04-ECONOMY-AND-SAVE.md) | `ShopRequest`, `ShopResult`, `CargoResult` | Оставить фактическое wire-поведение и числовые ID. Покупки и груз переносить по действующему пути. Переупаковка зарезервированных типов требует отдельного решения |
| [Объявлен без декодера и обработчика в срезе](02-WORLD-AND-VESSELS.md) | `InteractRequest` | Оставить ID. Текущие палубные взаимодействия идут через конкретные сообщения |

Исходники для сверки: [enum](../../Net/Messages/Messages.cs), [codec и его доставка](../../Net/Protocol.cs), [центральный допуск](../../Net/MessageDirection.cs), [диспетчер сеанса](../../Net/CoopNet.cs), [диспетчер механик](../../Runtime/CoopBehaviour.Dispatch.cs).

## Версия игры и проверенные места декомпиляции

Снимок `1.0-beta` используется только как материал анализа и не входит в Git. Можно воспроизвести его [инструментом game-snapshot.ps1](../../Tools/game-snapshot.ps1) в локальный `bin/GameSnapshots`, сравнив хеши DLL до анализа.

| Файл | Полный SHA-256 |
|---|---|
| `Assembly-CSharp.dll` | `639143941C9AE8404F8944C697CC6211CA078336E728E1A848065D1F446CA8CB` |
| `Crest.dll` | `BD7A53EC31D0893B5DA0A89CC514BBCF8BB6D68EF4651BE6A440D720CFA129BB` |

| Типы и методы | Наблюдение по DLL | Вывод для реализации |
|---|---|---|
| `IslandHorizon.LateUpdate/LoadIslandScene/ApplyNewHorizon`, `IslandSceneryScene.Update` | Один observer управляет `currentDistance`, загрузкой additive и горизонтальным LOD с вертикальным смещением. Декорации следуют родительскому острову | Разнести серверный интерес по всем экипажам и каноническую физическую геометрию, затем проверить клиента вблизи пирса |
| `BoatHorizon.DistanceCheck/UpdateKinematic`, `BoatLocalItems.Update/CacheItemsOnOutOfRange/SpawnCachedItems` | Активация считает дистанцию до одного observer. Кэш предметов читает `closeToPlayer`. Материализация ожидает кинематический корпус | Приготовить палубу и кэш до возобновления физики. Cache-out не означает уничтожение общего предмета |
| `BoatMass.Update/UpdateMass`, `BoatDamage`, `WaveSplashZone` | Код читает `lastBoat/currentBoat` и локальный рычаг наблюдателя. Есть отдельные ветки урона/воды для текущей лодки | Перенести условия по корпусу и весу экипажа, сравнить урон/массу обоих тел |
| `Crest.OceanRenderer.OnEnable/VerifyRequirements` и `Crest.BoatProbes.FixedUpdate/UpdateWaterQueries` | Инициализация проверяет compute shaders. `BoatProbes` использует и provider смещения, и flow. Источник волн выбирает `SimSettingsAnimatedWaves` | Состояние воды измерить на реальном экземпляре; отсутствие графики и работающие дальние пробы — разные проверки |
| `Wind.SetNewWindTarget/GetCurrentTradeWind`, `BoatWind.FixedUpdate`, `WanderingStorm.Update` | У ветра глобальное значение, которое зависит в том числе от области локального наблюдателя и шторма. Судно читает глобальный ветер в точке силы | Отдельный географический контекст ветра и воды, стабильное поле на границе областей |
| `PlayerMissions.AcceptMission`, `Shopkeeper.SellItem` и торговые методы, `Shipyard.AdmitShip/ConfirmOrder` | Общий массив миссий, глобальные деньги и текущая верфь/лодка. `SaveLoadManager.DoSaveGame` записывает один набор данных игрока | Развести контексты экономики и профиля. Перед асинхронной записью определить фактическую границу захвата слота |

Статический результат ограничен прочитанными версиями и собранной веткой. Дальние пределы воды, частота загрузки островов, стабильность PhysX и стоимость полного мира должны измеряться на игре.

## Проверки этой ветки

- `ProtocolSmoke` на срезе исходников: **128 типов, 223 заполненных round-trip, 37 444 обрезанных пакета отклонено**.
- Полная сборка мода Release в копию сборочных зависимостей `bin/IsolatedGameRefs`: **0 ошибок, 0 предупреждений**. Аргумент `-p:GameDir` указывает на этот каталог, где находятся только отдельные копии требуемых DLL и результат сборки.
- `RuntimeSmoke` с тем же `GameDir`: **249 прошло, 0 упало**. Этот прогон проверяет существующие исходники, включая актуальность изолированно собранного DLL, и не является загрузкой Unity.
- Сверено полное покрытие `Sync/Compat/*.cs` по каталогу адаптеров. Для функциональной приёмки самих адаптеров требуются отдельные игровые прогоны из [матрицы](05-COMPATIBILITY.md).
