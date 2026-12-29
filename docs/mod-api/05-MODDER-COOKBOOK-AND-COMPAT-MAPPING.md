# 05. Modder Cookbook & `Sync/Compat` Evolution

[Architecture Overview](README.md) · [Client SDK](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md) · [Server Plugins & Thunderstore](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md)

This document presents five end-to-end C# integration patterns built on `SailwindCoop.ModApi` (from persistent boat paint to a `.NET 10` anti-grief server plugin) and defines how future `Sync/Compat` adapters avoid adding bespoke `MsgType` entries.

---

## 1. Five Reference Integration Recipes

For a running C# 5 example of item, vessel and global scopes, see [OpenWorldSample](../../Tools/ModApiSamples/OpenWorldSample/README.md). Its timer uses `BindStateAfterWriteClock` so that an earlier-arriving state packet does not start a timer against an older clock. `Apply` receives elapsed *game* hours even after a rejoin. Another person's local wall clock is not a shared timer. State snapshots can be applied repeatedly. Never spawn the product or debit the wallet from an `Apply` callback. The same sample buys a place and exchanges one item for two; see [paid actions](../MOD_API_GUIDE.md#paid-actions-and-lost-answers).

### Recipe 1. Vessel Paint / Upgrade with `2400 m` Prewarm (`BoatColors` / `SailCustomization` pattern)
**Goal:** An owner repaints a hull in port; the tint persists in the world save and renders for oncoming crews at the `2400 m` horizon (`BubblePrewarm`) before bubbles merge.

```csharp
using System;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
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

            // In Solo, IsInSession is false; ModStateStore writes happen only in multiplayer.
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

    private static byte[] EncodeColor(Color c) { /* 12 bytes: 3x finite float */ return Array.Empty<byte>(); }
    private static Color DecodeColor(byte[] b) => Color.white;
    private static void ApplyVisualColor(Transform body, Color c) { }
}
```
> **Result:** `0` custom `MsgType` IDs, automatic persistence in `Sidecars["modapi:v1"]`, and oncoming ship paint already applied at `2400 m`.

---

### Recipe 2. Crafting / Cooking with `Parked` Catch-up & Mod-State CAS (`Vittles` / `BetterStoves` pattern)
**Goal:** Wort ferments inside a barrel (`Item` scope) while all players sail away (`Parked`); returning catches up the timer via `ElapsedGameHours`, and contenders update the same mod-owned dose counter without overwriting each other.

```csharp
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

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

        // Deterministic catch-up when a vessel wakes from Parked:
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

        // Compare-and-swap on the mod-owned state only:
        // PutCas selects ModWritePolicy.TransactionalCasOnly (any peer can contend on expectedRevision),
        // whereas PutItem enforces BubbleLeaderOnly (non-leaders would get Rejected instead of Conflict).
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
                RefreshBarrelUiFromCache(itemId); // Another player poured 0.5 s earlier
        });
    }

    private void AdvanceAllBarrelsOnBoat(ushort boatIndex, double hours) { }
    private static void DecodeState(byte[] raw, out int liters, out float progress) { liters = 0; progress = 0f; }
    private static byte[] EncodeState(int liters, float progress) => new byte[8];
    private static void SpawnLocalVisualSplash(Component barrel) { }
    private static void RefreshBarrelUiFromCache(uint itemId) { }
}
```
> **Result:** One conditional update of this mod-state value wins per expected revision. An applied receipt can trigger a cosmetic effect; it is not authorization to mint a drink, charge money, or change native inventory. CAS checks the revision, not the meaning of the client-supplied bytes, the player's custody of the barrel, or output creation. A real purchase or item-producing action needs a server-validated intent that commits all domain effects together; this example does not expose such an API.

---

### Recipe 3. 20 Hz Pet / Grappling Hook with `NetTransform` & Bubble Link Lease (`FurstMate` / `ThrowingHooks` pattern)
**Goal:** Smoothly sync an entity moving across a rocking deck (immune to floating origin shifts) and prevent bubble splitting while tethered to another vessel.

This example tracks one companion for the plugin lifetime. Supply a function that resolves its current vessel slot on each peer. Use a separate buffer per companion when supporting many. Schema 2 adds the vessel GUID to the pose packet.

Use the direct-DLL API `CoopModApi.TryGetNetworkTimeMs(out long tickMs)` on the game thread to timestamp snapshots. It uses the same WorldServer timeline as `ModNetInterpolator.Sample()`, not wall-clock time. Skip the snapshot when it returns `false`: the current session is not ready or its clock has not synchronized yet. Rebuild older integrations that read `CoopBehaviour.Instance.Net.Clock`; normal WorldServer sessions no longer allocate that Classic transport. Mods targeting an older Co-op DLL must not call this new method unless that DLL provides it.

For mods built without a reference to the Co-op DLL, the source SDK offers the same optional query: `CoopModBridge.TryGetNetworkTimeMs(out tickMs)`. It returns `false` with `tickMs` set to zero if an older runtime does not expose the clock entry. See the [SDK timestamp example](../../Tools/ModApiSdk/README-SDK-PACKAGE.md#timestamping-multiplayer-snapshots).

```csharp
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

public sealed class TetherOrPetSync
{
    private const ushort MsgPoseUnreliable = 1;
    private readonly ICoopModHandle _mod;
    private readonly IModNetInterpolator _interp;
    private ModBubbleLinkLease _activeTetherLease;
    private float _sendTimer;

    private System.Guid _boundVessel;

    public TetherOrPetSync(Transform petVisualTransform, System.Func<ushort> resolveOwnerBoatIndex)
    {
        _mod = CoopModApi.RegisterMod(new ModRegistrationSpec
        {
            ModGuid = "com.example.sailwind.companion",
            DisplayName = "Deck Companion",
            ModVersion = "2.0.0",
            SchemaVersion = 2,
            Requirement = ModRequirementPolicy.ClientOptional,
        });

        // Buffered interpolation (~100 ms) transformed onto the target boat hull:
        _interp = _mod.Coords.CreateInterpolator(ModTransformSpace.BoatLocal, bufferSeconds: 0.10f);
        _mod.SessionEnded += _ => { ResetPose(); OnHookReleased(); };
        _mod.VesselSimulationAcquired += ctx => { if (ctx.VesselId == _boundVessel) ResetPose(); };

        _mod.Net.RegisterUnreliableHandler(MsgPoseUnreliable, (ctx, r) =>
        {
            ushort boatIdx = r.ReadUShort();
            var vessel = r.ReadGuid();
            if (boatIdx != resolveOwnerBoatIndex() || _mod.Authority.SimulatesBoat(boatIdx) ||
                !_mod.Entities.TryGetVesselId(boatIdx, out var current) || vessel != current) return;
            long sampleTickMs = r.ReadLong(); // Sender time from CoopModApi.TryGetNetworkTimeMs
            Vector3 localPos = r.ReadVector3();
            Quaternion localRot = r.ReadQuaternion();
            if (_boundVessel != vessel) ResetPose();
            _boundVessel = vessel;
            _interp.BindBoat(boatIdx);
            _interp.PushSnapshot(sampleTickMs, localPos, localRot);
        });

        _mod.NetworkTick += dt =>
        {
            if (!_mod.Authority.IsInSession) return;
            ushort hostBoatIdx = resolveOwnerBoatIndex();
            if (!_mod.Entities.TryGetVesselId(hostBoatIdx, out var vessel)) return;
            if (_mod.Authority.SimulatesBoat(hostBoatIdx))
            {
                _sendTimer += dt;
                if (_sendTimer >= 0.05f) // 20 Hz
                {
                    if (!CoopModApi.TryGetNetworkTimeMs(out long sampleTickMs)) return;
                    _sendTimer = 0f;
                    BoatLocalPose pose = _mod.Coords.ToBoatLocal(hostBoatIdx, petVisualTransform.position, petVisualTransform.rotation);
                    if (pose.BoatIndex != hostBoatIdx) return;
                    _mod.Net.BroadcastToBubbleMembers(MsgPoseUnreliable, w =>
                    {
                        w.WriteUShort(hostBoatIdx);
                        w.WriteGuid(vessel);
                        // Same session timeline as ModNetInterpolator.Sample(), not UTC.
                        w.WriteLong(sampleTickMs);
                        w.WriteVector3(pose.LocalPosition);
                        w.WriteQuaternion(pose.LocalRotation);
                    }, reliable: false);
                }
            }
            else if (_boundVessel == vessel && _interp.Sample(out Vector3 worldPos, out Quaternion worldRot))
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

    private void ResetPose()
    {
        _boundVessel = System.Guid.Empty;
        _interp.Reset();
    }
}
```

---

### Recipe 4. User Artwork / Media Stream on an Item (`CustomPaintings` pattern)
**Goal:** A player attaches a custom PNG texture up to `1 MiB`; peers fetch it safely over `Channel 3` keyed by SHA-256 without stalling helm or item sync.

```csharp
using SailwindCoop.ModApi;
using SailwindCoop.Net;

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

        // 1. Store SHA-256 digest on ItemId in ModStateStore (replicated on WorldJoin & BubblePrewarm).
        _mod.State.SetItemState(frameItemId, KeyImageHash, System.Text.Encoding.UTF8.GetBytes(sha256Hex), ModVisibility.Public);

        // 2. Send binary PNG stream on Channel 3 (verified against MZ/ELF/PK signatures + SHA-256).
        _mod.Streams.SendMediaStream(0u, ModMediaKind.Png, pngBytes);
    }

    private static string ComputeSha256Hex(byte[] bytes) => "";
    private static void CacheTextureBySha256(string hash, byte[] png) { }
    private static void ApplyWaitingFramesForHash(string hash) { }
}
```

---

### Recipe 5. Legacy Dedicated server plugin (`ISailwindServerPlugin`)

This example maintains the legacy v3 interface. For a new plugin, use the [Contracts v1 template](../../Tools/ServerPluginTemplate/README.md).

**Goal:** Rate-cap suspicious economy deltas and protect ships' cargo from non-crew griefing without modifying any client installation.

```csharp
using System;
using SailwindCoop.WorldServer;

public sealed class PublicHarborGuardPlugin : ISailwindServerPlugin
{
    public int TargetServerPluginApiVersion => 3;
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
        // Prevent non-crew players from taking or dumping cargo on someone else's ship:
        if (op.OpKind == WalOpKind.CompoundItemOp && op.VesselId != Guid.Empty && !_ctx.IsPlayerInVesselCrew(op.VesselId, op.PlayerId))
            return ModHookVerdict.Deny("This vessel's cargo belongs to its crew.");
        return ModHookVerdict.Allow();
    }
}
```

---

## 2. Freezing Bespoke `MsgType` Growth in `Sync/Compat`

Over time `Sync/Compat/` accumulated dozens of built-in adapter files consuming `ModFeatures` bits `0..32` and `MsgType 131..172`.

Going forward:
1. **Backwards compatibility preserved:** Existing built-in adapters (`MsgType 131..172`, see [docs/dedicated/05-COMPATIBILITY.md](../dedicated/05-COMPATIBILITY.md)) continue operating untouched.
2. **Zero New Bespoke `MsgType` policy:** New compatibility integrations for third-party mods should be authored against `SailwindCoop.ModApi` and `ModStateStore` (`Sidecars["modapi:v1"]`) — without allocating new global `MsgType` slots, burning remaining `ModFeatures` bits, or bloating `ServerModCompatCoordinator`.
