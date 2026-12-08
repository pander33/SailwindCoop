# 05. Рецепты для мододелов и эволюция `Sync/Compat`

[Обзор архитектуры](README.md) · [Клиентский SDK](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md) · [Плагины сервера](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md)

Документ показывает пять эталонных C#-сценариев на `SailwindCoop.ModApi` (от простой окраски судна до серверного анти-гриф плагина на `.NET 10`) и определяет стратегию прекращения роста числа одноразовых `MsgType` для будущих адаптеров совместимости.

---

## 1. Пять эталонных паттернов интеграции

### Рецепт 1. Окраска/апгрейд судна с предзагрузкой на `2400 м` (архетип `BoatColors` / `SailCustomization`)
**Задача:** владелец перекрашивает корпус в порту; цвет сохраняется в БД мира и виден другому экипажу ещё на горизонте (`BubblePrewarm`) до слияния пузырей.

```csharp
using System;
using System.IO;
using SailwindCoop.ModApi;
using UnityEngine;

public sealed class CustomPaintNetSync
{
    private const ushort KeyHullTint = 1;
    private readonly ICoopModHandle _mod;

    public CustomPaintNetSync()
    {
        _mod = CoopModApi.RegisterMod(new ModRegistrationSpec
        {
            ModGuid = "com.example.sailwind.hullpaint",
            DisplayName = "Custom Hull Paint",
            ModVersion = "1.2.0",
            SchemaVersion = 1,
            Requirement = ModRequirementPolicy.ClientOptional,
        });

        _mod.VesselPrewarmed += ctx => ApplySavedTint(ctx.BoatIndex);
        _mod.VesselSimulationAcquired += ctx => ApplySavedTint(ctx.BoatIndex);
        _mod.State.StateChanged += ev =>
        {
            if (ev.Scope == ModStateScope.Vessel && ev.KeyId == KeyHullTint)
                ApplySavedTint(ev.BoatIndex);
        };
    }

    public void PaintBoat(Transform boatTransform, Color color)
    {
        CoopModApi.RunGuarded(_mod, () =>
        {
            if (!_mod.Entities.TryGetBoatIndex(boatTransform, out ushort boatIndex)) return;
            ApplyVisualColor(boatTransform, color);

            // В Solo IsInSession == false; запись в ModStateStore уходит только в мультиплеере.
            if (!_mod.Authority.IsInSession) return;
            byte[] blob = EncodeColor(color);
            _mod.State.SetVesselState(boatIndex, KeyHullTint, blob, ModVisibility.Public);
        });
    }

    private void ApplySavedTint(ushort boatIndex)
    {
        if (!_mod.State.TryGetVessel(boatIndex, KeyHullTint, out byte[] blob, out _)) return;
        if (!_mod.Entities.TryGetBoatBody(boatIndex, out Transform body)) return;
        ApplyVisualColor(body, DecodeColor(blob));
    }

    private static byte[] EncodeColor(Color c) { /* 12 байт: 3x finite float */ return Array.Empty<byte>(); }
    private static Color DecodeColor(byte[] b) => Color.white;
    private static void ApplyVisualColor(Transform body, Color c) { }
}
```
> **Результат:** `0` кастомных `MsgType`, автоматическое сохранение в `Sidecars["modapi:v1"]`, мгновенная окраска встречного корабля уже на `2400 м`.

---

### Рецепт 2. Крафт / готовка с `Parked` catch-up и анти-дюп транзакцией WAL (архетип `Vittles` / `BetterStoves`)
**Задача:** в бочке бродит сусло (`ItemScope`), пока все уплыли с лодки (`Parked`); при возвращении время должно догнать брожение, а розлив в кружку должен списывать ресурс ровно 1 раз даже при одновременном клике двух игроков или обрыве сети.

```csharp
public sealed class BrewBarrelNetSync
{
    private const ushort KeyBrewState = 10;
    private readonly ICoopModHandle _mod;

    public BrewBarrelNetSync()
    {
        _mod = CoopModApi.RegisterMod(new ModRegistrationSpec
        {
            ModGuid = "com.example.sailwind.brewery",
            DisplayName = "Ocean Brewery",
            ModVersion = "1.0.0",
            SchemaVersion = 1,
            Requirement = ModRequirementPolicy.SessionSymmetric,
        });

        // Догоняющий пересчёт при пробуждении судна из Parked:
        _mod.VesselSimulationAcquired += ctx =>
        {
            if (ctx.ElapsedGameHours <= 0.0) return;
            AdvanceAllBarrelsOnBoat(ctx.BoatIndex, ctx.ElapsedGameHours);
        };
    }

    public void TryPourMug(Component barrelItem)
    {
        if (!_mod.Entities.TryGetItemId(barrelItem, out uint itemId)) return;
        if (!_mod.State.TryGetItem(itemId, KeyBrewState, out byte[] raw, out uint rev)) return;

        DecodeState(raw, out int litersLeft, out float progress);
        if (litersLeft <= 0) return;

        // Атомарная CAS-транзакция через WAL (WalOpKind.ModStateTransaction = 18):
        // PutCas выставляет ModWritePolicy.TransactionalCasOnly (любой пир с проверкой expectedRevision),
        // тогда как PutItem жёстко ставит BubbleLeaderOnly (не-лидер получил бы Rejected вместо Conflict).
        byte[] nextBlob = EncodeState(litersLeft - 1, progress);
        _mod.State.SubmitTransaction(tx =>
        {
            tx.PutCas(ModStateScope.Item, KeyBrewState, nextBlob, rev, itemId: itemId, vis: ModVisibility.Public);
        },
        receipt =>
        {
            if (receipt.Status == OperationReceiptStatus.Applied)
                SpawnLocalVisualSplash(barrelItem);
            else if (receipt.Status == OperationReceiptStatus.Conflict)
                RefreshBarrelUiFromCache(itemId); // Кто-то успел налить на полсекунды раньше
        });
    }

    private void AdvanceAllBarrelsOnBoat(ushort boatIndex, double hours) { }
    private static void DecodeState(byte[] raw, out int liters, out float progress) { liters = 0; progress = 0f; }
    private static byte[] EncodeState(int liters, float progress) => new byte[8];
    private static void SpawnLocalVisualSplash(Component barrel) { }
    private static void RefreshBarrelUiFromCache(uint itemId) { }
}
```
> **Результат:** защита от дюпа через `expectedRevision` + идемпотентность квитанций `OperationReceipt`, плюс детерминированный `ElapsedGameHours` без симуляции Unity на `.NET 10`-сервере.

---

### Рецепт 3. 20 Гц питомец / абордажный крюк с `NetTransform` и арендой пузыря (архетип `FurstMate` / `ThrowingHooks`)
**Задача:** синхронизировать плавное движение объекта по палубе (без дрожания от floating origin) и запретить разрыв пузыря, пока крюк зацеплен за чужое судно.

```csharp
public sealed class TetherOrPetSync
{
    private const ushort MsgPoseUnreliable = 1;
    private readonly ICoopModHandle _mod;
    private readonly IModNetInterpolator _interp;
    private ModBubbleLinkLease _activeTetherLease;
    private float _sendTimer;

    public TetherOrPetSync(Transform petVisualTransform)
    {
        _mod = CoopModApi.RegisterMod(new ModRegistrationSpec
        {
            ModGuid = "com.example.sailwind.companion",
            DisplayName = "Deck Companion",
            ModVersion = "1.1.0",
            SchemaVersion = 1,
            Requirement = ModRequirementPolicy.ClientOptional,
        });

        // Автоматическая буферная интерполяция (~100 мс) + преобразование в мировой трансформ палубы:
        _interp = _mod.Coords.CreateInterpolator(ModTransformSpace.BoatLocal, bufferSeconds: 0.10f);

        _mod.Net.RegisterUnreliableHandler(MsgPoseUnreliable, (ctx, r) =>
        {
            ushort boatIdx = r.ReadUShort();
            long sampleTickMs = r.ReadLong();
            Vector3 localPos = r.ReadVector3();
            Quaternion localRot = r.ReadQuaternion();
            _interp.BindBoat(boatIdx);
            _interp.PushSnapshot(sampleTickMs, localPos, localRot);
        });

        _mod.NetworkTick += dt =>
        {
            if (!_mod.Authority.IsInSession) return;
            ushort hostBoatIdx = ResolveOwnerBoatIndex();
            if (_mod.Authority.SimulatesBoat(hostBoatIdx))
            {
                _sendTimer += dt;
                if (_sendTimer >= 0.05f) // 20 Гц
                {
                    _sendTimer = 0f;
                    BoatLocalPose pose = _mod.Coords.ToBoatLocal(hostBoatIdx, petVisualTransform.position, petVisualTransform.rotation);
                    _mod.Net.BroadcastToBoatSimulators(hostBoatIdx, MsgPoseUnreliable, w =>
                    {
                        w.WriteUShort(hostBoatIdx);
                        w.WriteLong(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        w.WriteVector3(pose.LocalPosition);
                        w.WriteQuaternion(pose.LocalRotation);
                    }, reliable: false);
                }
            }
            else if (_interp.Sample(out Vector3 worldPos, out Quaternion worldRot))
            {
                petVisualTransform.SetPositionAndRotation(worldPos, worldRot);
            }
        };
    }

    public void OnHookLatchedBetweenBoats(ushort boatA, ushort boatB)
    {
        _activeTetherLease?.Dispose();
        _activeTetherLease = _mod.Bubbles.AcquireVesselLink(boatA, boatB, "grappling-tether", ttlSeconds: 15f);
    }

    public void OnHookReleased()
    {
        _activeTetherLease?.Dispose();
        _activeTetherLease = null;
    }

    private ushort ResolveOwnerBoatIndex() => 0;
}
```

---

### Рецепт 4. Пользовательские картинки / медиа на предмете (архетип `CustomPaintings`)
**Задача:** игрок вставляет свою PNG-картинку до `1 МБ`; другие клиенты получают её по хешу SHA-256 через `Channel 3` без блокировки руля/лодки.

```csharp
public sealed class ArtworkNetSync
{
    private const ushort KeyImageHash = 1;
    private readonly ICoopModHandle _mod;

    public ArtworkNetSync()
    {
        _mod = CoopModApi.RegisterMod(new ModRegistrationSpec
        {
            ModGuid = "com.example.sailwind.artwork",
            DisplayName = "Cabin Artwork",
            ModVersion = "1.0.0",
            SchemaVersion = 1,
            Requirement = ModRequirementPolicy.ClientOptional,
        });

        _mod.Streams.RegisterStreamHandler(ModMediaKind.Png, ctx =>
        {
            string sha256Hex = ComputeSha256Hex(ctx.Data);
            CacheTextureBySha256(sha256Hex, ctx.Data);
            ApplyWaitingFramesForHash(sha256Hex);
        });
    }

    public void AttachLocalImage(uint frameItemId, byte[] pngBytes, string sha256Hex)
    {
        CacheTextureBySha256(sha256Hex, pngBytes);
        if (!_mod.Authority.IsInSession) return;

        // 1. Закрепляем короткий SHA-256 на ItemId в ModStateStore (доплывёт и при BubblePrewarm).
        _mod.State.SetItemState(frameItemId, KeyImageHash, System.Text.Encoding.UTF8.GetBytes(sha256Hex), ModVisibility.Public);

        // 2. Отдаём медиапоток (Channel 3); ModStreamChunk автоматически проверит \x89PNG и отсутствие MZ/ELF/PK.
        _mod.Streams.SendMediaStream(0u, ModMediaKind.Png, pngBytes);
    }

    private static string ComputeSha256Hex(byte[] bytes) => "";
    private static void CacheTextureBySha256(string hash, byte[] png) { }
    private static void ApplyWaitingFramesForHash(string hash) { }
}
```

---

### Рецепт 5. Серверный анти-гриф / аудит плагин на `.NET 10` (`ISailwindServerPlugin`)
**Задача:** на публичном выделенном сервере ограничить темп транзакций новичков, защитить чужую лодку от выбрасывания груза и писать аудит без модификации клиентов.

```csharp
using System;
using SailwindCoop.WorldServer;

public sealed class PublicHarborGuardPlugin : ISailwindServerPlugin
{
    public int TargetServerPluginApiVersion => 1;
    public string PluginGuid => "com.example.server.harborguard";
    public string DisplayName => "Harbor Anti-Grief Guard";
    public string Version => "1.0.0";

    private ISailwindServerContext _ctx;

    public void Initialize(ISailwindServerContext context) => _ctx = context;
    public void Shutdown() { }
    public void OnServerTick(long serverTick, double dt) { }
    public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
    public void OnPeerJoined(PeerSessionSnapshot peer) => _ctx.LogInfo($"Joined {peer.PlayerName} ({peer.PlayerId})");
    public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }
    public bool OnConsoleOrAdminCommand(AdminCommandContext cmd) => false;
    public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();

    public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op)
    {
        if (op.TotalCostOrDelta < -1_000_000 || op.TotalCostOrDelta > 1_000_000)
            return ModHookVerdict.Deny("Suspicious economy delta blocked by server policy.");
        return ModHookVerdict.Allow();
    }

    public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op)
    {
        // Например, запретить игрокам вне экипажа судна изменять чужой груз на судне:
        if (op.OpKind == WalOpKind.CompoundItemOp && op.VesselId != Guid.Empty && !_ctx.IsPlayerInVesselCrew(op.VesselId, op.PlayerId))
            return ModHookVerdict.Deny("This vessel's cargo belongs to its crew.");
        return ModHookVerdict.Allow();
    }
}
```

---

## 2. Стратегия заморозки пролиферации `MsgType` для `Sync/Compat`

На момент `feat/dedicated-server` (`de7bd4b`) в каталоге `Sync/Compat/` находится **54** файла, в `ModMessages.cs` заняты биты `0..32` `ModFeatures`, а файл `ServerModCompatCoordinator.cs` вырос до ~3900 строк ручной сериализации по каждому адаптеру.

Чтобы остановить рост одноразового кода в ядре:
1. **Обратная совместимость не ломается:** уже существующие 33+ встроенных адаптера и `MsgType 131..172` (см. [docs/dedicated/05-COMPATIBILITY.md](../dedicated/05-COMPATIBILITY.md)) продолжают работать без переписывания.
2. **Политика «Zero New Bespoke MsgType»:** любые **новые** адаптеры совместимости (#55, #56, ...) для популярных сторонних модов пишутся авторами или мейнтейнером **поверх `SailwindCoop.ModApi`** и `ModStateStore` (`Sidecars["modapi:v1"]`):
   - не добавляются новые значения в `enum MsgType`;
   - не тратятся оставшиеся биты `ModFeatures`;
   - не раздувается монолитный `ServerModCompatCoordinator.cs`.
3. Поэтапно старые адаптеры с простыми `Sidecar`-картами (вроде окраски или одноразовых стоек) могут переноситься на `ModStateStore` только при крупных переработках, если это даёт выигрыш без риска регрессий.
