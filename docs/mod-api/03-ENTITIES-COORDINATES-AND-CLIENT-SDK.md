# 03. Клиентский SDK, сущности, координаты и мост без DLL

[Обзор архитектуры](README.md) · [Протокол `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Авторитет и хранилище](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md)

Документ описывает публичную поверхность `namespace SailwindCoop.ModApi`, безопасные обёртки над сложными механиками движка Sailwind (плавающее начало координат, двойной трансформ `ShipItem`, `playerObserver` vs `playerController`), динамическую связку пузырей, точный порядок кадров в `CoopBehaviour` и однофайловый мост `CoopModBridge.cs` без жёсткой зависимости от `SailwindCoop.dll`.

---

## 1. Публичная поверхность `namespace SailwindCoop.ModApi` (`ApiVersion = 1`)

### 1.1. Точка входа `CoopModApi`
```csharp
namespace SailwindCoop.ModApi
{
    public enum SessionTopology : byte
    {
        Offline = 0,
        LegacyP2P = 1,
        EmbeddedBubble = 2,
        Dedicated = 3,
    }

    public static class CoopModApi
    {
        public const int ApiVersion = 1;

        public static bool IsAvailable { get; }
        public static bool IsInSession { get; }
        public static SessionTopology Topology { get; }

        /// <summary>Регистрирует мод в сетевом контуре и возвращает постоянный дескриптор.</summary>
        public static ICoopModHandle RegisterMod(ModRegistrationSpec spec);

        /// <summary>Возвращает уже зарегистрированный дескриптор по ModGuid.</summary>
        public static bool TryGetModHandle(string modGuid, out ICoopModHandle handle);

        /// <summary>Безопасная обёртка для Harmony postfix/prefix: глотает исключения,
        /// кормит ModFaultTracker и не ломает взаимодействие игры.</summary>
        public static void RunGuarded(ICoopModHandle mod, System.Action body);
    }
}
```

### 1.2. Дескриптор мода `ICoopModHandle` и доменные сервисы
```csharp
namespace SailwindCoop.ModApi
{
    public interface ICoopModHandle
    {
        string ModGuid { get; }
        uint ModId { get; }
        ushort SchemaVersion { get; }

        IModAuthorityView Authority { get; }
        IModNetChannel Net { get; }
        IModStateClient State { get; }
        IModEntityService Entities { get; }
        IModCoordService Coords { get; }
        IModBubbleService Bubbles { get; }
        IModStreamService Streams { get; }

        /// <summary>Вызывается после получения JoinBootstrap + ModStateBaseline(WorldJoin)
        /// до или сразу после снятия CatchUpBarrier.</summary>
        event System.Action<ModSessionStartedContext> SessionStarted;
        event System.Action<ModSessionEndedContext> SessionEnded;

        /// <summary>Локальный клиент стал BubbleLeader или унаследовал судно при Join/Prewarm/Handover/Failover.</summary>
        event System.Action<VesselSimAcquiredContext> VesselSimulationAcquired;
        event System.Action<VesselSimReleasedContext> VesselSimulationReleased;

        /// <summary>Предварительная подготовка визуала чужой лодки на 2400 м до слияния пузырей.</summary>
        event System.Action<VesselPrewarmContext> VesselPrewarmed;

        /// <summary>Плавный/асинхронный цикл в слоте [active *Compat] кадра CoopBehaviour.Update.</summary>
        event System.Action<float> NetworkTick;
        event System.Action<float> NetworkLateTick;

        /// <summary>Подключён ли хотя бы один пир с совместимым (ModGuid, SchemaVersion) для ClientOptional.</summary>
        bool HasActiveRemotePeer { get; }
        bool IsPeerCompatible(uint peerNetId);
    }
}
```

### 1.3. Сериализация и каналы `IModNetChannel`
Чтобы мододелы не тащили зависимость от `LiteNetLib.Utils`, публичный SDK предоставляет собственные потокобезопасные/пуловые обёртки без лишних аллокаций:

```csharp
public sealed class ModPayloadWriter : System.IDisposable
{
    public void WriteByte(byte value);
    public void WriteBool(bool value);
    public void WriteUShort(ushort value);
    public void WriteInt(int value);
    public void WriteUInt(uint value);
    public void WriteLong(long value);
    public void WriteFiniteFloat(float value, float fallback = 0f); // Защита от NaN/Infinity (ModCompatMath)
    public void WriteVector3(UnityEngine.Vector3 value);
    public void WriteQuaternion(UnityEngine.Quaternion value);
    public void WriteGuid(System.Guid value);
    public void WriteBoundedString(string value, int maxChars = 256);
    public void WriteBytes(byte[] data, int offset, int count);
    public void WriteRawBytes(byte[] data, int offset = 0, int count = -1);
    public int Length { get; }
}

public sealed class ModPayloadReader
{
    public int RemainingBytes { get; }
    public byte ReadByte();
    public bool ReadBool();
    public ushort ReadUShort();
    public int ReadInt();
    public uint ReadUInt();
    public long ReadLong();
    public float ReadFiniteFloat(float min = float.NegativeInfinity, float max = float.PositiveInfinity, float fallback = 0f);
    public UnityEngine.Vector3 ReadVector3();
    public UnityEngine.Quaternion ReadQuaternion();
    public System.Guid ReadGuid();
    public string ReadBoundedString(int maxChars = 256);
    public byte[] ReadBytes(int maxBytes);
    public byte[] ReadRemainingBytes();
}

public interface IModNetChannel
{
    void RegisterReliableHandler(ushort messageId, System.Action<ModPacketContext, ModPayloadReader> handler);
    void RegisterUnreliableHandler(ushort messageId, System.Action<ModPacketContext, ModPayloadReader> handler);

    void SendToWorldServer(ushort messageId, System.Action<ModPayloadWriter> write);
    void SendToBubbleLeader(ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true);
    void BroadcastToBubbleMembers(ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false);
    void BroadcastToSessionPeers(ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false);
    void BroadcastToBoatSimulators(ushort boatIndex, ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true);
    void SendToPlayer(uint targetNetId, ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true);
    void BroadcastNearbyUnreliable(ushort messageId, float maxRangeMeters, System.Action<ModPayloadWriter> write);
}
```

### 1.4. Клиентский кеш состояния и WAL-транзакции (`IModStateClient`)
```csharp
public sealed class ModStateTransactionBuilder
{
    public ModStateTransactionBuilder PutGlobal(ushort keyId, byte[] value, ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutGlobal(ushort keyId, byte[] value, ModVisibility vis, ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutVessel(ushort boatIndex, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutItem(uint itemId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutPlayer(System.Guid playerId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutScene(string sceneKey, ushort keyId, byte[] value, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutScene(string sceneKey, ushort keyId, byte[] value, ModVisibility vis, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutCas(ModStateScope scope, ushort keyId, byte[] value, uint expectedRevision, ushort boatIndex = 0, uint itemId = 0, System.Guid playerId = default, string sceneKey = "", ModVisibility vis = ModVisibility.Public);
    public ModStateTransactionBuilder Delete(ModStateScope scope, ushort keyId, ushort boatIndex = 0, uint itemId = 0, System.Guid playerId = default, string sceneKey = "", uint? expectedRevision = null);
}

public interface IModStateClient
{
    bool TryGetGlobal(ushort keyId, out byte[] value, out uint revision);
    bool TryGetVessel(ushort boatIndex, ushort keyId, out byte[] value, out uint revision);
    bool TryGetItem(uint itemId, ushort keyId, out byte[] value, out uint revision);
    bool TryGetPlayer(System.Guid playerId, ushort keyId, out byte[] value, out uint revision);
    bool TryGetScene(string sceneKey, ushort keyId, out byte[] value, out uint revision);

    /// <summary>Обычная запись состояния (без создания OperationReceipt) — используется
    /// BubbleLeader для периодической синхронизации и чекпоинтов.</summary>
    void SetVesselState(ushort boatIndex, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public);
    void SetItemState(uint itemId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public);
    void SetPlayerState(System.Guid playerId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.OwnerOnly);

    /// <summary>Атомарная WAL-транзакция (WalOpKind = 18) с идемпотентным ClientRequestGuid
    /// и возвратом OperationReceiptStatus в callback.</summary>
    System.Guid SubmitTransaction(
        System.Action<ModStateTransactionBuilder> build,
        System.Action<ModTransactionResult> onReceipt = null);

    event System.Action<ModStateChangeEvent> StateChanged;
}
```

---

## 2. Решения ловушек движка Sailwind для мододелов

Обычные ошибки при написании мультиплеерных модов под Sailwind возникают из-за четырёх особенностей игры ([CLAUDE.md](../../CLAUDE.md), [DESIGN.md](../../DESIGN.md)). SDK закрывает их готовыми примитивами:

### 2.1. Плавающее начало координат (`IModCoordService`) и `NetTransform`
`FloatingOriginManager` сдвигает сцену вокруг локального игрока: одна и та же точка океана имеет разные `transform.position` у двух экипажей.
- **`ToReal(Vector3 localPos)` / `ToLocal(RealVector3 realPos)`:** обёртки над [CoordSpace.cs](../../Sync/Core/CoordSpace.cs) (`LocalToReal` / `RealToLocal`), которые также экспонируют `IsShiftingThisFrame`.
- **`ToBoatLocal(ushort boatIndex, Vector3 worldPos, Quaternion worldRot)` / `TryToBoatWorld(BoatLocalPose pose, out Vector3 worldPos, out Quaternion worldRot)`:** переводят позу в локальную систему **тела судна** (родительский `Rigidbody` корпуса для версии игры 0.39+/1.0, а не сдвигающийся внутренний hull). На палубе этот формат абсолютно нечувствителен к floating origin и плавно следует за качкой волн.
- **`CreateInterpolator(ModTransformSpace space, float bufferSeconds = 0.10f)`:** оборачивает [NetTransform.cs](../../Sync/Core/NetTransform.cs) и `NetClock` — сторонний мод с новым питомцем, лодкой или крюком получает готовую интерполяцию с 100 мс буфером и ограниченной экстраполяцией в 2 строки кода вместо ручного `Vector3.Lerp`.

### 2.2. Двойной трансформ `ShipItem` и регистрация префабов (`IModEntityService`)
Каждый `ShipItem` в Sailwind состоит из визуального `ShipItem.transform` (дочернего к `currentActualBoat`) и физического прокси `ItemRigidbody.transform` (дочернего к `currentWalkCol`). При смене позы только визуала физика и ванильные действия перезапишут её через кадр.

```csharp
public interface IModEntityService
{
    bool TryGetBoatIndex(UnityEngine.Transform boatOrChild, out ushort boatIndex);
    bool TryGetVesselId(ushort boatIndex, out System.Guid vesselId);
    bool TryGetBoatBody(ushort boatIndex, out UnityEngine.Transform boatBody);
    UnityEngine.Vector3 GetAuthoritativeBoatVelocity(ushort boatIndex);

    bool TryGetItemId(UnityEngine.Component shipItemOrSaveable, out uint itemId);
    bool TryGetItem(uint itemId, out UnityEngine.GameObject itemObject);
    ushort GetItemSupportBoat(uint itemId); // ushort.MaxValue если на берегу или в руке

    /// <summary>Безопасно перемещает ShipItem вместе с ItemRigidbody прокси через хелперы ItemSync
    /// (MoveProxyToItem / MoveItemToProxy) без рассинхрона WalkCol.</summary>
    bool TrySetItemPoseSafe(uint itemId, UnityEngine.Vector3 worldPos, UnityEngine.Quaternion worldRot, bool kinematic = false);

    bool TryGetPlayer(uint netId, out ModPlayerInfo info);
    UnityEngine.Transform GetLocalPlayerRenderBody(); // Всегда playerObserver, никогда playerController!

    /// <summary>Добавляет префабы в детерминированный каталог до снапшота SharedPrefabRegistry
    /// и автоматически обновляет ModRegistrationSpec.PrefabFingerprint.</summary>
    void RegisterCustomPrefabs(ICoopModHandle mod, System.Collections.Generic.IEnumerable<UnityEngine.GameObject> prefabs);
}
```
> **Контракт `playerObserver` и слоёв:** `GetLocalPlayerRenderBody()` всегда возвращает `PlayerEmbarkerNew.playerObserver`, а для удалённых игроков `TryGetPlayer` возвращает корневой трансформ и слой/маску камеры активного аватара, защищая моды от ~250-юнитового смещения `playerController` и от отбраковки первым слоем камеры (`cullingMask`).

### 2.3. Динамические жёсткие связи пузырей (`IModBubbleService`)
Для модов вроде абордажных крюков, буксировки судов или спускаемых шлюпок [BubbleClusterer.cs](../../WorldServer/Bubbles/BubbleClusterer.cs) поддерживает `HardDependencyEdge`. Мод не должен знать устройство кластеризатора — он просто арендует связь с TTL:

```csharp
public interface IModBubbleService
{
    /// <summary>Запрещает BubbleSplit между двумя судами (например, пока зацеплен абордажный крюк
    /// или идёт буксировка). Автоматически продлевается пока lease не Dispose() и сгорает через ttlSeconds
    /// при аварийном вылете клиента.</summary>
    ModBubbleLinkLease AcquireVesselLink(ushort boatIndexA, ushort boatIndexB, string reason, float ttlSeconds = 15f);
}
```
Клиентский `ModApiRuntime` отправляет запрос/продление аренды на сервер (`WorldServerHost._manualHardEdges`), очищает устаревшие рёбра по истечении TTL или при дисконнекте инициатора, не допуская вечной «склейки» пузырей.

---

## 3. Порядок тиков в `CoopBehaviour` и защита патчей

### 3.1. Точное место в цикле [CoopBehaviour.cs](../../Runtime/CoopBehaviour.cs)
1. **`Net.PollEvents()` / `EmbeddedHost.TickRealtime()` / `Dedicated.PollAndTick()`:** входящие `ModPacketReliable`, `ModPacketUnreliable`, `ModStateDelta`, `ModStateBaseline`, `ModStreamChunk` складываются в буфер кадра (или применяются в кеш `ModStateStore`), не дёргая пользовательские колбэки прямо посреди декодирования сети.
2. **В `BuildSteps()` прямо на слоте `[active *Compat]`** (после `Boats.Tick/ApplyRemote`, `Env.Tick`, `Players.ApplyRemotes`, `Items.Tick/ApplyRemote/ApplyRemoteInstruments`):
   - `SyncStep("ModApi.Tick", () => ModApiRuntime.Tick(_dt))`:
     - сначала доставляются накопившиеся входящие пакеты и `StateChanged` / `VesselPrewarmed` / `VesselSimulationAcquired`;
     - затем вызываются подписчики `NetworkTick(_dt)`.
   - К этому моменту все лодки, удалённые аватары игроков, предметы и их `ItemRigidbody` на палубе уже приведены в позу текущего кадра.
3. **В `LateUpdate()`** ([AvatarSnapshotSender.cs](../../Runtime/AvatarSnapshotSender.cs)):
   - `ModApiRuntime.LateTick(Time.deltaTime)` вызывается сразу после `AvatarSnapshotSender`, когда камера и `playerObserver` завершили зеркалирование позы игрока (важно для модов камеры, VR-рук и прикреплённых к голове объектов).

### 3.2. Контеймент ошибок `ModFaultTracker`
Все доставки пакетов, события жизненного цикла, `NetworkTick` и вызовы `CoopModApi.RunGuarded(mod, ...)` исполняются внутри `try/catch` (при первых 5 ошибках и далее раз в 25 ошибок лог пишется через `Plugin.Logger.LogWarning`). Если обработчик конкретного мода бросает `> 50` необработанных исключений за окно `5 секунд`:
- срабатывает circuit breaker: данный мод помечается `Faulted = true` для текущей сессии и перестаёт вызываться в `ModApiRuntime.Tick`;
- игрок видит однократное уведомление в оверлее/консоли с именем проблемного мода;
- сам `SailwindCoop`, остальные моды и ванильные взаимодействия не падают.

---

## 4. Однофайловый мост без зависимости `CoopModBridge.cs`

Многие авторы модов не хотят добавлять жёсткую ссылку `<Reference Include="SailwindCoop.dll" />`, чтобы их мод не требовал `SailwindCoop` для одиночной игры и не ломался при обновлении плагина.

В репозитории поставляется готовый шаблон **`Tools/ModApiSdk/CoopModBridge.cs`** (совместимый с `C# 5.0+` / `7.3+` / `net46`, копируется прямо в проект стороннего мода):
- Использует **только типы BCL и `UnityEngine`** (`uint`, `ushort`, `Guid`, `byte[]`, `Vector3`, `Quaternion`, `GameObject`, `Component`) — ни одного типа из `SailwindCoop.dll` в публичных сигнатурах моста.
- При первом обращении один раз ищет `Type.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry, SailwindCoop")` и связывает открытые делегаты (`Delegate.CreateDelegate`).
- В одиночной игре без `SailwindCoop` все вызовы `IsInSession` возвращают `false`, `SimulatesBoat` — `true`, `Send...` — безопасный no-op: автор мода не пишет дублирующие обвязки.
- На тике работает с **нулевой стоимостью рефлексии** (прямой вызов закешированных делегатов) и с версионным рукопожатием `BridgeApiVersion == 1`, гарантирующим обратную совместимость при будущих обновлениях `SailwindCoop`.
