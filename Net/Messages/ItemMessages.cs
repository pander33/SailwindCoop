using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    /// <summary>Shared lantern/light state, indexed by stable scene hierarchy order.</summary>
    public sealed class LightStateMsg : INetMessage
    {
        public ushort Index;
        public bool On;
        public float Health;

        public MsgType Type => MsgType.LightState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Index);
            w.Put(On);
            w.Put(Health);
        }

        public void Deserialize(NetDataReader r)
        {
            Index = r.GetUShort();
            On = r.GetBool();
            Health = r.GetFloat();
        }
    }

    /// <summary>Client -> host light change request; same payload as <see cref="LightStateMsg"/>.</summary>
    public sealed class LightRequestMsg : INetMessage
    {
        public ushort Index;
        public bool On;
        public float Health;

        public MsgType Type => MsgType.LightRequest;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Index);
            w.Put(On);
            w.Put(Health);
        }

        public void Deserialize(NetDataReader r)
        {
            Index = r.GetUShort();
            On = r.GetBool();
            Health = r.GetFloat();
        }
    }

    public enum ItemAction : byte
    {
        Pose = 0,
        Pickup = 1,
        Drop = 2,
        AltHeld = 3,      // client holds alt with the item in hand (continuous, throttled) — host replays OnAltHeld
        AltActivate = 4,  // client alt-clicked the held item (discrete) — host replays OnAltActivate
        State = 5,        // client changed held item scalars locally (water in mug, etc.) — host adopts amount/health
        Consume = 6,      // client consumed the item (ate food) — host destroys its copy (no host PlayerNeeds)
        Nail = 7,         // client (un)nailed a TARGET item with a hammer — host sets target.nailed (InstanceId=target)
        Crate = 8,        // client moved a TARGET item in/out of a crate — host mirrors membership (InstanceId=item, CrateId=dest)
        Unseal = 9,       // client unsealed a crate (InstanceId=crate) — host authors the contained items
        Cargo = 10,       // client loaded/unloaded port cargo — host charges the wallet and moves the item
        Inventory = 11,   // client moved an item in/out of a personal belt slot
        RodHook = 12,     // крючок удочки появился/пропал (attach через OnItemClick / DetachHook при сходе рыбы) — хост ставит rod.health из Health и рассылает ItemState
        ScrollPresentation = 14, // optional negotiated server-only free-scroll visual request/reply
        LampHook = 13,    // client hung a ShipItemHangable on a ShipItemLampHook; CrateId/CargoIndex carry hook id/prefab

    }

    public sealed class ItemStateMsg : INetMessage
    {
        public ushort Index;
        public int InstanceId;
        public int PrefabIndex;
        public long Tick;
        public long PoseTick = long.MinValue; // original holder timestamp when the host relays a pose
        public long SampleTick => PoseTick == long.MinValue ? Tick : PoseTick;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public uint HolderNetId;
        public float Amount;
        public float Health;
        public bool Sold;
        public bool Nailed;
        public int CrateId;       // SaveablePrefab.currentCrateId — which crate contains this item (0 = none)
        public int CargoPort = -1; // CargoCarrier.portIndex this item is stored in (-1 = not in cargo)
        public int InventorySlot = -1; // personal belt slot 0..4 (-1 = not in a belt slot)
        public bool Attached;      // ItemRigidbody.attached — предмет "положен"/повешен (F-place), физика заморожена

        public uint Revision;
        public uint Requester;
        public uint RequestId;
        public bool LightOn;
        public ItemDetails Details = new ItemDetails();
        public float[] Extras = System.Array.Empty<float>();

        public MsgType Type => MsgType.ItemState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Revision);
            w.Put(Requester);
            Details.Serialize(w);
            w.Put(RequestId);
            w.Put(LightOn);
            w.Put((byte)Extras.Length);
            for (int i = 0; i < Extras.Length; i++) w.Put(Extras[i]);

            w.Put(Index);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put(Tick);
            w.Put(PoseTick);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(HolderNetId);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(Nailed);
            w.Put(CrateId);
            w.Put(CargoPort);
            w.Put(InventorySlot);
            w.Put(Attached);
        }

        public void Deserialize(NetDataReader r)
        {
            Revision = r.GetUInt();
            Requester = r.GetUInt();
            Details.Deserialize(r);
            RequestId = r.GetUInt();
            LightOn = r.GetBool();
            int extraCount = r.GetByte();
            if (extraCount > r.AvailableBytes / 4) throw new System.IO.InvalidDataException("truncated item extras");
            Extras = extraCount == 0 ? System.Array.Empty<float>() : new float[extraCount];
            for (int i = 0; i < extraCount; i++) Extras[i] = r.GetFloat();

            Index = r.GetUShort();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Tick = r.GetLong();
            PoseTick = r.GetLong();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            HolderNetId = r.GetUInt();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            Nailed = r.GetBool();
            CrateId = r.GetInt();
            CargoPort = r.GetInt();
            InventorySlot = r.GetInt();
            Attached = r.GetBool();
        }
    }

    public sealed class ItemRequestMsg : INetMessage
    {
        public bool IsInteraction;
        public ItemAction Action;
        public ushort Index;
        public int InstanceId;
        public int PrefabIndex;
        public long Tick;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public float Amount;
        public float Health;
        public bool Sold;
        public bool Nailed;
        public int CrateId;        // Crate action: the crate this item should belong to (0 = withdraw)
        public int CargoPort = -1; // Cargo action: target carrier portIndex
        public int CargoIndex = -1; // Cargo withdraw: index into the carrier's cargo list
        public int InventorySlot = -1; // Inventory action: personal belt slot 0..4 (-1 = withdraw)
        public bool IsPhysicalConsumption => Action == ItemAction.Consume && IsInteraction && RequestId != 0;
        public bool Attached;      // Drop: предмет "положен"/повешен через F-place (ItemRigidbody.attached), Vel игнорируется

        public uint RequestId;
        public uint KnownRevision;
        public bool LightOn;
        public ItemDetails Details = new ItemDetails();
        public float[] Extras = System.Array.Empty<float>();

        public bool WalletTrade;
        public MsgType Type => MsgType.ItemRequest;

        public void Serialize(NetDataWriter w)
        {
            Details.Serialize(w);
            w.Put(RequestId);
            w.Put(KnownRevision);
            w.Put(LightOn);
            w.Put((byte)Extras.Length);
            for (int i = 0; i < Extras.Length; i++) w.Put(Extras[i]);

            w.Put(IsInteraction);
            w.Put((byte)Action);
            w.Put(Index);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put(Tick);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(Nailed);
            w.Put(CrateId);
            w.Put(CargoPort);
            w.Put(CargoIndex);
            w.Put(InventorySlot);
            w.Put((byte)((Attached ? 1 : 0) | (WalletTrade ? 2 : 0)));
        }

        public void Deserialize(NetDataReader r)
        {
            Details.Deserialize(r);
            RequestId = r.GetUInt();
            KnownRevision = r.GetUInt();
            LightOn = r.GetBool();
            int extraCount = r.GetByte();
            if (extraCount > r.AvailableBytes / 4) throw new System.IO.InvalidDataException("truncated item extras");
            Extras = extraCount == 0 ? System.Array.Empty<float>() : new float[extraCount];
            for (int i = 0; i < extraCount; i++) Extras[i] = r.GetFloat();

            IsInteraction = r.GetBool();
            Action = (ItemAction)r.GetByte();
            Index = r.GetUShort();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Tick = r.GetLong();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            Nailed = r.GetBool();
            CrateId = r.GetInt();
            CargoPort = r.GetInt();
            CargoIndex = r.GetInt();
            InventorySlot = r.GetInt();
            byte flags = r.GetByte();
            Attached = (flags & 1) != 0;
            WalletTrade = (flags & 2) != 0;
        }
    }

    /// <summary>
    /// Host -> client: create a physical item that appeared in the host's world after load.
    /// Carries the same pose/scalar payload as <see cref="ItemStateMsg"/> plus a
    /// <see cref="NetObjKind"/> tag (only <c>Item</c> is used today; the field keeps the
    /// channel open for non-item spawns later).
    /// </summary>
    // Reserved for a WorldServer-originated, current loose shore row. Peer
    // manifests use the world NoBoat sentinel (65535); flag combination is not
    // an explicit baseline restoration and cannot revoke a tombstone.
    internal static class NearbyShoreHydrationSnapshot
    {
        internal static bool IsSnapshot(SpawnObjectMsg msg) => msg != null && msg.IsSnapshot && !msg.IsBaselineItem &&
            msg.Kind == (byte)NetObjKind.Item && msg.Frame == CoordFrame.World && msg.BoatIndex == 0 &&
            msg.InstanceId > 0 && msg.PrefabIndex > 0 && msg.Revision != 0 && msg.Sold && !msg.Nailed && !msg.Attached &&
            msg.HolderNetId == 0 && msg.CrateId == 0 && msg.CargoPort < 0 && msg.InventorySlot < 0 &&
            msg.AuthorRequester == 0 && msg.AuthorRequestId == 0 && msg.Requester == 0 && msg.RequestId == 0;
    }

    public sealed class SpawnObjectMsg : INetMessage
    {
        public uint AuthorRequester;
        public uint AuthorRequestId;
        public bool IsBaselineItem;
        public bool FarLod;
        public byte Kind;          // NetObjKind (Item)
        public int InstanceId;
        public int PrefabIndex;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public uint HolderNetId;
        public float Amount;
        public float Health;
        public bool Sold;
        public bool Nailed;
        public int CrateId;       // SaveablePrefab.currentCrateId (0 = not in a crate)
        public int CargoPort = -1; // CargoCarrier.portIndex (-1 = not in cargo)
        public int InventorySlot = -1; // personal belt slot 0..4 (-1 = not in a belt slot)

        public bool StarterItem;
        public bool Purchased;
        public bool IsSnapshot; // initial item manifest; not a new-object event
        public int MissionIndex = -1; // Good.missionIndex: the mission slot of a cargo good (-1 = not mission cargo)

        public uint Revision;
        public uint Requester;
        public uint RequestId;
        public bool LightOn;
        public ItemDetails Details = new ItemDetails();
        public float[] Extras = System.Array.Empty<float>();
        public long Tick;
        public bool Attached;

        // Client-only pending projection metadata. Never serialized.
        internal uint NativeConsumeRevision;

        // Negotiated leader -> server only. Removed before relay.
        public System.Guid FreightId;
        public bool WalletTrade;

        // Created by an administrator just now: nobody has hung it on a wall yet.
        public bool Given;
        public MsgType Type => MsgType.SpawnObject;

        public void Serialize(NetDataWriter w)
        {
            w.Put(AuthorRequester);
            w.Put(AuthorRequestId);
            w.Put(IsBaselineItem);
            w.Put(FarLod);
            w.Put(Revision);
            w.Put(Requester);
            Details.Serialize(w);
            w.Put(RequestId);
            w.Put(LightOn);
            w.Put((byte)Extras.Length);
            for (int i = 0; i < Extras.Length; i++) w.Put(Extras[i]);
            w.Put(Tick);
            w.Put(Attached);

            w.Put(Kind);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(HolderNetId);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(Nailed);
            w.Put(CrateId);
            w.Put(CargoPort);
            w.Put(InventorySlot);
            w.Put(IsSnapshot);
            w.Put(MissionIndex);
            w.Put(StarterItem);
            w.Put((byte)((Purchased ? 1 : 0) | (WalletTrade ? 2 : 0) | (Given ? 4 : 0)));
            if (FreightId != System.Guid.Empty) BubbleWire.PutGuid(w, FreightId);
        }

        public void Deserialize(NetDataReader r)
        {
            AuthorRequester = r.GetUInt();
            AuthorRequestId = r.GetUInt();
            IsBaselineItem = r.GetBool();
            FarLod = r.GetBool();
            Revision = r.GetUInt();
            Requester = r.GetUInt();
            Details.Deserialize(r);
            RequestId = r.GetUInt();
            LightOn = r.GetBool();
            int extraCount = r.GetByte();
            if (extraCount > r.AvailableBytes / 4) throw new System.IO.InvalidDataException("truncated item extras");
            Extras = extraCount == 0 ? System.Array.Empty<float>() : new float[extraCount];
            for (int i = 0; i < extraCount; i++) Extras[i] = r.GetFloat();
            Tick = r.GetLong();
            Attached = r.GetBool();

            Kind = r.GetByte();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            HolderNetId = r.GetUInt();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            Nailed = r.GetBool();
            CrateId = r.GetInt();
            CargoPort = r.GetInt();
            InventorySlot = r.GetInt();
            IsSnapshot = r.GetBool();
            MissionIndex = r.GetInt();
            StarterItem = r.GetBool();
            byte flags = r.GetByte();
            Purchased = (flags & 1) != 0;
            WalletTrade = (flags & 2) != 0;
            Given = (flags & 4) != 0;
            FreightId = System.Guid.Empty;
            if (r.AvailableBytes != 0 && (r.AvailableBytes != 16 || (FreightId = BubbleWire.ReadGuid(r)) == System.Guid.Empty))
                throw new System.IO.InvalidDataException("Invalid freight spawn.");
        }
    }

    /// <summary>Host -> client: an item was destroyed/consumed; remove the client's copy.</summary>
    public sealed class DespawnObjectMsg : INetMessage
    {
        public byte Kind;          // NetObjKind (Item)
        public int InstanceId;

        public bool WalletTrade;
        public MsgType Type => MsgType.DespawnObject;

        public void Serialize(NetDataWriter w) { w.Put(Kind); w.Put(InstanceId); w.Put(WalletTrade); }
        public void Deserialize(NetDataReader r) { Kind = r.GetByte(); InstanceId = r.GetInt(); WalletTrade = r.GetBool(); }
    }

    /// <summary>
    /// Host -> client: per-type item state beyond the generic pose/scalars — cooking heat,
    /// fuel lit, food doneness, liquid contents, etc. The field set per type is fixed by an
    /// agreed table on both peers (see <c>ItemSync.ExtraFields</c>), so <see cref="Values"/> is
    /// positional. Floats carry bools (0/1) and enums (cast to int) too; the client converts
    /// back per the real field type via reflection.
    /// </summary>
    public sealed class ItemExtraStateMsg : INetMessage
    {
        public int InstanceId;
        public int PrefabIndex;
        public float[] Values = System.Array.Empty<float>();

        public MsgType Type => MsgType.ItemExtra;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put((byte)Values.Length);
            for (int i = 0; i < Values.Length; i++) w.Put(Values[i]);
        }

        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            int n = r.GetByte();
            if (n * sizeof(float) > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated item extra values");
            Values = new float[n];
            for (int i = 0; i < n; i++) Values[i] = r.GetFloat();
        }
    }

    /// <summary>
    /// Host -> client: outcome of a cargo load/unload. On a successful withdraw the client locally
    /// takes its own copy of the item (by id) out of the carrier and into hand; on failure (no money /
    /// not found) it shows a notification. Insert success needs no result — membership replicates.
    /// </summary>
    public sealed class CargoResultMsg : INetMessage
    {
        public bool Ok;
        public bool IsWithdraw;
        public ShopFailReason Reason;
        public int InstanceId;     // withdraw ok: the item the client should take into hand

        public MsgType Type => MsgType.CargoResult;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Ok);
            w.Put(IsWithdraw);
            w.Put((byte)Reason);
            w.Put(InstanceId);
        }

        public void Deserialize(NetDataReader r)
        {
            Ok = r.GetBool();
            IsWithdraw = r.GetBool();
            Reason = (ShopFailReason)r.GetByte();
            InstanceId = r.GetInt();
        }
    }

    /// <summary>Client -> host: a fish (PrefabsDirectory prefab) was caught at this pose; author it.</summary>
    public sealed class FishCatchMsg : INetMessage
    {
        public uint RequestId;
        public string TradeAuthor = "";
        public int PrefabIndex;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public float Amount;
        public float Health;
        public bool Sold = true;
        public int MissionIndex = -1;
        public bool Held;
        public bool Purchased;

        public bool WalletTrade;
        internal EoCargoPurchase CargoPurchase; // EO 1.3.3 trade: the leader's twin keeps the buyer's price
        public MsgType Type => MsgType.FishCatch;

        public void Serialize(NetDataWriter w)
        {
            w.Put(RequestId);
            w.Put(TradeAuthor);
            w.Put(PrefabIndex);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(MissionIndex);
            // Old pending TradePurchase journal entries stored a single boolean here.
            w.Put((byte)((Held ? 1 : 0) | (Purchased ? 2 : 0) | (WalletTrade ? 4 : 0) | (CargoPurchase.Valid ? 8 : 0)));
            if (CargoPurchase.Valid) CargoPurchase.Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            RequestId = r.GetUInt();
            TradeAuthor = r.GetString(32);
            PrefabIndex = r.GetInt();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            MissionIndex = r.GetInt();
            byte flags = r.GetByte();
            Held = (flags & 1) != 0;
            Purchased = (flags & 2) != 0;
            WalletTrade = (flags & 4) != 0;
            CargoPurchase = (flags & 8) != 0 ? EoCargoPurchase.Read(r) : default;
        }
    }

    /// <summary>
    /// Держащий удочку игрок -> все остальные (клиент шлёт хосту, хост ретранслирует): косметика
    /// заброса — позиция боббера (real-space), длина лески (linearLimit) и изгиб удилища. Получатель
    /// кинематически ведёт боббер и подставляет currentTargetLength; леску/изгиб рисует ваниль
    /// (ExtraLateUpdate → UpdateRope). Unreliable, ~10 Гц; пропажа потока = таймаут и возврат физики.
    /// </summary>
    public sealed class RodStateMsg : INetMessage
    {
        public int InstanceId;
        public int PrefabIndex;
        public Vector3 RealPos;   // боббер в real-координатах (стабильных к floating origin)
        public float Limit;       // bobberJoint.linearLimit.limit — длина отпущенной лески
        public float Bend;        // currentRodBend — изгиб удилища (натяжение)

        public MsgType Type => MsgType.RodState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.PutVector3(RealPos);
            w.Put(Limit);
            w.Put(Bend);
        }

        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            RealPos = r.GetVector3();
            Limit = r.GetFloat();
            Bend = r.GetFloat();
        }
    }
}
