# 02. Мир, физика пузырей, Crest и передача судов

[Карта проекта](README.md) · [Сессия и протокол](01-SESSION.md) · [Игроки и предметы](03-PLAYERS-AND-ITEMS.md) · [Кластеризация и граничные случаи](07-PROXIMITY-REPLICATION.md)

## Доказанные байткодом ограничения ванильного движка

Декомпиляция установленной сборки `Sailwind 1.0-beta` (`Assembly-CSharp.dll` и `Crest.dll`) объясняет, почему физику нельзя централизовать в одном процессе `Sailwind.exe` для нескольких архипелагов одновременно и какие именно пороги обязана соблюдать пузырьковая модель:

| Компонент движка | Точный факт из байткода | Последствие для архитектуры |
|---|---|---|
| `Crest.SimSettingsAnimatedWaves`, `Crest.QueryDisplacements` | По умолчанию `_collisionSource = ComputeShaderQueries` (`_maxQueryCount = 4096`). `QueryDisplacements` семплирует GPU-текстуру `_LD_TexArray_AnimatedWaves` и `QueryFlow` вокруг единственного `OceanRenderer.Instance.Viewpoint`. Запасной `GerstnerWavesCPU` берёт один `FindObjectOfType<ShapeGerstnerBatched>()` и не учитывает GPU-карту глубин `LodDataMgrSeaFloorDepth` (`_attenuationInShallows = 0.95f`) | Без GPU Crest в бухтах не гасятся волны; на одном `Viewpoint` нельзя считать воду в двух архипелагах за 150 км. Значит, у каждого активного пузыря должен быть свой клиентский `BubbleLeader` с родным GPU Crest |
| `OceanUpdaterCrest.DCTInertiaUpdate` | Масштабирует амплитуду инерционных волн глобальным `GameState.distanceToLand` и `GameState.eyesFullyClosed`, читает глобальный `Wind.currentWind` | В открытом море и в бухте нужны независимые экземпляры `OceanUpdaterCrest`; сближение пузырей должно заранее свести эти параметры |
| `Wind.SetNewWindTarget` / `GetCurrentTradeWind`, `BoatWind` | Статический вектор `Wind.currentWind` считается от координат одного `Refs.observerMirror`, одного `Weather.instance.currentRegion` и одного `WeatherStorms.currentStormDistance` | Локальный ветер должен считаться на `BubbleLeader` в зоне своего пузыря, а глобальные блуждающие штормы координирует `.NET`-сервер |
| `FloatingOriginManager` | Масштаб глобуса `1° = 9000 м` (`GetGlobeCoords`), весь мир `float32` сдвигается вокруг одного `shifterObject`. `ShapeGerstnerBatched.SetOrigin(-shiftVector)` компенсирует сдвиг, добавляя `Vector3.Dot(newOrigin, k_i)` к `_phases[i]` | Физические тела должны всегда находиться в пределах `~1–2 км` от `(0,0,0)` своего `BubbleLeader`, иначе `HingeJoint`/`ConfigurableJoint`/`ItemRigidbody` деградируют от `float32` |
| `IslandHorizon` | `islandLoadDistance = 1800f`, `fullyEmergedDistance = 1000f`. Начиная с `1000 м` (`InverseLerp(1000f, 2250f, distance)`), остров плавно опускается по Y до `maxDrop = -20 м` / `sunkHeight = -500 м` относительно `player.position` | Чтобы все корабли в одном общем пузыре стояли на одной физической высоте пирса/дна без смещения берега, радиус слияния пузыря **обязан быть ≤ 1000 м** (выбрано `R_merge = 900 м`) |
| `BoatHorizon.DistanceCheck` и `UpdateKinematic` | Жёстко зашито: `closeToPlayer = (distanceToPlayer <= 1000f || GameState.currentBoat == transform)`. Если `closeToPlayer == false`, `BoatHorizon.UpdateKinematic` принудительно включает `rigidbody.isKinematic = true`, а `BoatLocalItems.Update` вызывает `CacheItemsOnOutOfRange()` и уничтожает живые палубные предметы! | Вторая лодка на расстоянии `900..1350 м` от `BubbleLeader` (при буксировке или гистерезисе разделения) уйдёт в кинематику и уничтожит палубные ящики, если не поставить Harmony-патч на `BoatHorizon.DistanceCheck`! |
| `BoatLocalItems.SpawnCachedItems` и `SafeToEnableBoatPhysics` | Спавн кэшированных палубных вещей требует `rigidbody.isKinematic == true`, а `SafeToEnableBoatPhysics()` возвращает `true` только спустя `10` кадров `FixedUpdate` после `itemsLoaded = true` | При слиянии пузырей будущий `BubbleLeader` обязан получить манифест и заспавнить кэш входящей лодки в фазе `BubblePrewarm` **в кинематическом состоянии минимум за 10+ FixedUpdate до передачи динамики** |
| `BoatMass.Update` и `BoatDamage.DailyDamage` | `BoatMass.Update` проверяет `if (GameState.lastBoat != base.transform) return;`, а `UpdateMass()` прибавляет `160f` только в позиции `Refs.observerMirror` для `GameState.currentBoat`. `BoatDamage.DailyDamage` аналогично срабатывает только для `GameState.lastBoat` | На `BubbleLeader`, ведущем 2+ лодки одного пузыря, нужны Harmony-патчи на `BoatMass` (суммирование всех членов экипажа на борту по позам `BoatAuthority`) и `BoatDamage` (износ и заливание всех судов пузыря) |

## Состояния судна и калиброванные пространственные кольца

Каждое судно (`VesselId`, `BoatIndex`) в БД `.NET`-сервера и в локальных сценах клиентов находится в одном из четырёх состояний:

```text
  [0..900 м]               [900..2400 м]             [2400..6500 м]            [> 6500 м / 0 игроков]
  Общий пузырь             Подготовка (Prewarm)      Дальний горизонт          Изоляция / Парковка
+--------------+         +--------------------+    +--------------------+    +------------------------+
|  Simulated   | <-----> |  Свой BubbleLeader |    |   HorizonGhost     |    |         Parked         |
|  (на Leader) | Handover| + кинемат. заготовка|    | (FarBoatState 1-2Гц|    | (заморожено на БД      |
|  Slaved (на  |         | + сведение Crest   |    |  без палубного кэша|    |  сервера с финал.      |
|  Member)     |         |   волн и фаз       |    |  и без голоса)     |    |  BubbleCheckpoint)     |
+--------------+         +--------------------+    +--------------------+    +------------------------+
```

Точные пороговые радиусы между центрами ближайших активных объектов двух пузырей (всегда с гистерезисом выхода больше входа):

| Зона / событие | Порог входа | Порог выхода (гистерезис) | Назначение и содержимое |
|---|---|---|---|
| **Горизонт (`Horizon`)** | `R_horizon_enter = 6500 м` | `R_horizon_exit = 7500 м` | Сервер включает передачу `FarBoatState` (`1–2 Гц`): корпус, курс, паруса в подзорную трубу. Предметы, аватары и голос не шлются |
| **Прогрев (`Prewarm`)** | `R_prewarm_enter = 2400 м` | `R_prewarm_exit = 2800 м` | Сервер рассылает `BubblePrewarm`: будущий `BubbleLeader` готовит входящий корпус в `isKinematic = true` и материализует `BoatLocalItems`; ведомая сторона запускает плавную подтяжку времени, веса и `_phases` волн `CrestWaterSync` |
| **Слияние (`Merge`)** | `R_merge = clamp(900 + v_closing * 4.0, 900, 1100)` м | `R_split = 1350 м` и удержание `>= 10 с` при `0` блокировок | На `<= 900 м` оба корабля уже внутри `1000 м` горизонта островов, но ещё за ~60+ секунд до контакта на крейсерской скорости 12 узлов. Происходит `VesselHandover` в единый `BubbleId` |
| **Голос (`Voice`)** | `70 м` обычная / `135 м` крик (`Shout`) | Реле внутри `BubbleId` | `VoiceData` ретранслируется только внутри общего пузыря и только слушателям в радиусе голоса |

### Harmony-патчи активности судов и урона ([BoatActivityPatches.cs](../../Sync/Boats/BoatActivityPatches.cs), [BoatDamageSync.cs](../../Sync/Boats/BoatDamageSync.cs))

1. **`BoatActivityPatches` (три перехвата):**
   - **`BoatHorizonPerformanceSwitcher.SetHidden` (`PreSetHidden`):** удерживает судно активным (`newState = true`), если `Authority.HasBubbleAssignment` и `Authority.SimulatesBoat(boatIndex)` (или для legacy-хоста рядом есть игрок).
   - **`BoatHorizon.DistanceCheck` (`PostDistanceCheck`):** если `Boats.Drives(__instance.transform)` или `Authority.SimulatesBoat(boatIndex)`, выставляет `__instance.closeToPlayer = true`, блокируя переход в кинематику и `BoatLocalItems.CacheItemsOnOutOfRange()` во всём диапазоне пузыря до `1350+ м`.
   - **`BoatMass.Update` (`PostBoatMassUpdate`):** с частотой до 10 Гц (`0.1 с`) принудительно вызывает `UpdateMass` для любого симулируемого `BubbleLeader` судна (`Authority.SimulatesBoat(boatIndex)`), которое не совпадает с локальным `GameState.lastBoat`.
2. **`BoatDamageSync` и `BoatDamagePatches`:** владеют износом корпуса и визуалом трюмной воды для нескольких судов пузыря через `_fleet` (`BoatContexts<BoatDamageSync>`) и [SessionGateway.cs](../../Sync/Bubbles/SessionGateway.cs) (`SimulatesBoat` / `DrivesRemoteBoat`), подавляя на ведомых корпусах `DailyDamage`/`Impact`/`Overflow`/`WaterIntake` и плавно обновляя кинематический уровень воды через `SyncClientWaterVisuals`.

## Инвариантное по origin сведение волн `CrestWaterSync` и прогрев (`Prewarm`)

Фундаментальный факт из [ShapeGerstnerBatched.SetOrigin](../../Sync/World/CrestWaterSync.cs):
В `Crest` волна в мировой сдвинутой точке $\mathbf{x}_{\text{local}}$ вычисляется как $\sin(\mathbf{k}_i \cdot \mathbf{x}_{\text{local}} + \varphi_i + \omega_i t)$. Так как для одной и той же физической точки океана $\mathbf{x}_{\text{real}}$ локальные координаты на машинах $A$ и $B$ связаны с их текущими смещениями `FloatingOriginManager.instance.outCurrentOffset` ($\mathbf{o}_A, \mathbf{o}_B$):
$$\mathbf{x}_{\text{local}, A} = \mathbf{x}_{\text{real}} + \mathbf{o}_A, \qquad \mathbf{x}_{\text{local}, B} = \mathbf{x}_{\text{real}} + \mathbf{o}_B$$
то для точного совпадения высоты волны в каждой точке океана при разных смещениях начала координат (что абсолютно неизбежно на дистанции `900..2400 м`, когда одна машина пересекла границу шага `shiftDistance`, а вторая ещё нет!) целевая фаза каждого волнового компонента $i$ на клиенте $B$ обязана вычисляться так:
$$\mathbf{k}_i = \frac{2\pi}{\lambda_i} \Big(\cos(\theta_{\text{wind}} + \alpha_i),\; 0,\; \sin(\theta_{\text{wind}} + \alpha_i)\Big)$$
$$\varphi_{i,\text{target}}^{(B)} = \operatorname{Repeat}\Big(\varphi_i^{(A)} + \mathbf{k}_i \cdot (\mathbf{o}_A - \mathbf{o}_B),\; 2\pi\Big)$$

**Как `WorldServerHost.EmitPrewarmNotifications`, [CrestPhaseSlewer.cs](../../Sync/Bubbles/CrestPhaseSlewer.cs) и [CrestWaterSync.cs](../../Sync/World/CrestWaterSync.cs) обеспечивают бесшовный вход в `Prewarm` (`900..2400 м`):**
Пока $B$ ещё не передал владение лодкой и её `Rigidbody` динамический, мгновенная перезапись `_phases` сдвинет гребень волны на 2–3 метра за 1 кадр, подбросив лодку и груз в воздух. Поэтому:
1. На сервере `WorldServerHost.EmitPrewarmNotifications` отслеживает состояние каждого участника в `PeerPrewarmState` (`WaveHasCycle`, `WavePhaseCount`, `WaveTargetLeaderNetId`) и передаёт в `BubblePrewarm` целочисленные шаги origin лидера (`LeaderOriginStepsX/Z = -(int)Math.Round(leaderPos / 1000.0)`), цикл воды и массив фаз. Если у целевого судна нет активного лидера (состояние `Parked`, `srcBubbleId == 0`) или источник волн пропал, сервер явно изолирует прогрев припаркованной лодки (`TargetLeaderNetId = 0`, `CurrentTime = -1f`), а при появлении валидных фаз/цикла у лидера переизлучает `BubblePrewarm`.
2. Получив `BubblePrewarm` с `TargetLeaderNetId != 0`, будущий ведомый $B$ в `CrestPhaseSlewer` вычисляет $\varphi_{i,\text{target}}^{(B)}$ по формуле выше для всех наборов (`windWaves`, `inertiaWaves`) и кратчайшую угловую ошибку:
   $$\Delta \varphi_i = \operatorname{Repeat}\big(\varphi_{i,\text{target}}^{(B)} - \varphi_{i,\text{local}}^{(B)} + \pi,\; 2\pi\big) - \pi$$
3. Плавно подтягивает локальную фазу (`CrestPhaseMath.DefaultMaxSlewRadPerSec = 0.35f` рад/с — занимает ~3–9 секунд, полностью незаметно для экипажа):
   $$\varphi_{i,\text{local}}^{(B)} \leftarrow \operatorname{Repeat}\Big(\varphi_{i,\text{local}}^{(B)} + \operatorname{Clamp}(\Delta \varphi_i,\; -0.35\,\Delta t,\; +0.35\,\Delta t),\; 2\pi\Big)$$
4. Параллельно `CrestWaterSync` подтягивает `CurrentTime` (`SlewPrewarmTime`, удерживая строго монотонный `keepMonotonicProvider` — океанские часы идут только вперёд, без отката назад при смене провайдера) и `windWaves._weight` со скоростью `<= 0.15/с` (`MaxWeightSlewPerSec`). К моменту достижения `R_merge = 900 м` расхождение поверхности океана между $A$ и $B$ стремится к минимуму, а переход в ведомый кинематический режим проходит без скачка палубы.

## Протокол передачи владения судном (`VesselHandover` и `Leader Failover`)

Переключение физического владельца судна проходит по строгой 5-шаговой машине состояний, защищённой монотонной эпохой пузыря `BubbleEpoch`:

```text
WorldServer                   OldOwner (B1)                       NewLeader (A1)
     |                              |                                    |
     |-- VesselHandoverFreeze ----->|                                    |
     |   (HandoverId, NewEpoch)     | 1. На границе FixedUpdate снимает  |
     |                              |    VesselHandoverSnapshot          |
     |                              | 2. Включает BoatSync.EngageSlave   |
     |<-- VesselHandoverSnapshot ---|    (isKinematic=true, SyncTransf.) |
     |                              |                                    |
     |-- BubbleAssign(NewEpoch) --->| (остальным участникам пузыря)      |
     |-- VesselHandoverSnapshot ---------------------------------------->|
     |                                                                   | 3. Ждёт itemsLoaded==true
     |                                                                   | 4. Ставит позу, скорости,
     |                                                                   |    тросы, руль, якоря;
     |                                                                   |    isKinematic=false + SyncTransf.
     |<-- VesselHandoverCommit ------------------------------------------|
     |-- VesselHandoverCommit ----->| (разрешает поток BoatState NewEpoch)|
```

### Содержимое `VesselHandoverSnapshot` и инварианты применения
- **Тело и движение:** `RealPos`, `Rot`, `LinearVel` (`rb.velocity`), `AngularVel` (`rb.angularVelocity`), точный `ServerTick`.
- **Органы управления:** массив всех `RopeController.currentLength` (шкоты, фалы, рифы, порядок привязки по `BoatIndex` и `Generation`), `GPButtonSteeringWheel.currentInput` и `locked`.
- **Якорь и швартовы:** флаг `Anchor.set`, `isHeld`, длина якорного конца `currentLength`, массив `MooringLinkDto` с полями `(MooringIndex, IsVesselTarget, TargetDockId, TargetBoatIndex, TargetCleatIndex, SpringLength, IsActive)`.
- **Повреждения и палуба:** `waterLevel`, `hullDamage`, `oakum`, а также локальные позы тех свободных `ShipItem`, которые двигались/бросались в последнюю секунду и ещё не перешли в `PuppetSettled`.
- **Сохранение кадра игрока при переходе в кинематику на `B1`:** перед выставлением `isKinematic = true` `B1` фиксирует локальную позицию игрока относительно палубы (`boat.InverseTransformPoint(player.position)`), применяет первую позу и сразу вызывает `Physics.SyncTransforms()`, чтобы коллайдер палубы не отстал на один кадр `FixedUpdate` и персонаж не провалился в трюм (тот же проверенный паттерн, что в [BoatSync.cs](../../Sync/Boats/BoatSync.cs#L608-L658)).
- **Переключение на `A1`:** `A1` включает `BoatPhysicsSwitcher.enabled = true`, сбрасывает `paused = false`, включает `rb.isKinematic = false`, `rb.interpolation = RigidbodyInterpolation.Interpolate`, выставляет `rb.velocity = LinearVel`, `rb.angularVelocity = AngularVel`, применяет длины канатов (без запуска `QuickRelease`) и вызывает `Physics.SyncTransforms()`.

### Аварийный перехват (`Leader Failover`) и спящие суда (`Parked`)
1. **Таймаут handover / обрыв связи (`1500 мс`):** если `OldOwner` (при слиянии) или действующий `BubbleLeader` (при обрыве игры `Alt+F4`) не отвечает дольше `1500 мс` / закрыл сокет, `.NET`-сервер увеличивает `BubbleEpoch`, выбирает нового лидера из оставшихся участников пузыря и сам формирует `VesselHandoverSnapshot` из последнего принятого `BubbleCheckpoint` (свежестью `<= 1,5 с`) плюс всех подтверждённых WAL-мутаций после него.
2. **Парковка судна (`Parked`):** когда последний игрок уплывает за `R_split` (на другой лодке) или отключается от сервера, перед закрытием пузыря `BubbleLeader` отправляет финальный `BubbleCheckpoint` (при аварийном выходе берётся последний сохраненный `BubbleCheckpoint`). Сервер переводит судно в `Parked`: все `real-space` координаты, швартовы, якорь и груз сохранены в БД; при входе любого игрока в радиус `2400 м` от `Parked` судна оно пробуждается в новом пузыре.

## Поведение подсистем судна внутри пузыря

| Подсистема | Поведение на `BubbleLeader` / `BubbleMember` | Сохранение на `WorldServer` |
|---|---|---|
| `ControlsSync` | `BubbleMember` шлёт `ControlRequest`/`SteerRequest`/`WheelLockRequest` (`ToBubbleLeader`); лидер применяет к `RopeController`/`Rudder` и шлёт `ControlState` участникам пузыря | Текущие длины всех канатов и состояние замка штурвала входят в `BubbleCheckpoint` |
| `AnchorSync` | Лидер держит физику `Anchor` и его `ConfigurableJoint`, решая `canPull` и `SetAnchor()`; ведомые держат копию кинематичной | Состояние `set` и длина якорного троса хранятся за `VesselId` в БД сервера |
| `MooringSync`, `MooringCarrySync` | Пружины к причалу (`TargetDockId`) или второму судну (`IsVesselTarget`, `TargetBoatIndex`, `TargetCleatIndex`) и переносимый конец верёвки считаются лидером пузыря. **Швартовый/буксирный трос между двумя судами ставит жёсткую блокировку разделения пузыря (`HardDependencyEdge`)**, удерживая оба корпуса у одного лидера | Связи `(MooringIndex, IsVesselTarget, TargetDockId, TargetBoatIndex, TargetCleatIndex, SpringLength, IsActive)` хранятся в `VesselRecord.Moorings` и перепривязываются при передаче |
| `BoatDamageSync`, `BilgePumpSync` | Лидер считает удары, заливание и откачку помпой/ведром для всех судов пузыря | `waterLevel`, `hullDamage`, `oakum` входят в `BubbleCheckpoint` и операции ремонта |
| `DirtSync` | Мазки и очистка поверхностей ([DirtSync.cs](../../Sync/Boats/DirtSync.cs)) ретранслируются живыми сообщениями `DirtRequest`/`DirtState` (`BulkStateChannel = 2`) только внутри активного пузыря; бинарные PNG-блобы грязи не хранятся в `world-state.bin` и `VesselRecord` | Живое состояние запрашивается у `BubbleLeader` при появлении судна в пузыре |
| `NpcBoatSync` | Лидер пузыря симулирует ближайших к пузырю NPC-торговцев (`NPCBoatController`) и шлёт `NpcBoatState` участникам пузыря; в `BubbleCheckpoint` маршруты AI не сохраняются (новый лидер после переключения перехватывает локальную симуляцию живых NPC-судов) | Синхронизация поз и входов ИИ в реальном времени внутри `BubbleId` |
| `ShipyardSync`, `ShipyardRefitSync` | Предпросмотр заказа локален у заказчика. Подтверждённый `Refit` исполняется транзакцией на `.NET`-сервере, поднимает `Generation` судна и рассылает `RefitState` текущему пузырю для пересборки одного корпуса | Компоновка корпуса, парусов, цвета и `Generation` хранятся в БД сервера |
| `BoatTeleport` | Телепорт F8 на свою лодку в другом архипелаге запрашивает сервер; сервер снимает игрока с прежнего пузыря и переводит в пузырь целевой лодки (пробуждая её из `Parked` при необходимости) | Обновляет опорный `VesselId` профиля и пересчитывает подписки |
