using System;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    /// <summary>Which shop transaction a <see cref="ShopRequestMsg"/> asks the host to perform.</summary>
    public enum ShopKind : byte
    {
        // Dedicated opt-in only. KeeperIndex is the surveyed slot ordinal, InstanceId the
        // increasing per-session request number. Never a spawn, price or wallet instruction.
        ReserveShelf = 2,
        ReleaseShelf = 3,
        ConfirmShelf = 4,
        Buy = 0,   // client buys an unsold shop item (host gold pays; item handed to the client)
        Sell = 1,  // client sells a held item (host gold credited; item destroyed)
    }

    /// <summary>Why a <see cref="ShopResultMsg"/> reports failure.</summary>
    public enum ShopFailReason : byte
    {
        None = 0,
        NotEnoughMoney = 1,
        ItemNotFound = 2,
        ShopNotFound = 3,
    }

    /// <summary>
    /// Client -> host: perform a shop transaction. The keeper is named by a stable
    /// <see cref="ShopLocator"/> index. For a Buy the unsold item is addressed by prefab +
    /// real-space position (unsold shop items aren't save-registered, but sit at fixed
    /// identical positions on both peers). For a Sell the held item carries its instanceId.
    /// </summary>
    public sealed class ShopRequestMsg : INetMessage
    {
        public ShopKind Kind;
        public ushort KeeperIndex;
        public int InstanceId;     // Sell: the held item's id (0 for Buy)
        public int PrefabIndex;    // Buy: which good to match in the keeper's stock
        public Vector3 RealPos;    // Buy: real-space position to disambiguate identical-prefab stock

        public uint ShelfBubble, ShelfEpoch, ShelfLeader;
        internal bool IsShelf => Kind == ShopKind.ReserveShelf || Kind == ShopKind.ReleaseShelf || Kind == ShopKind.ConfirmShelf;

        public MsgType Type => MsgType.ShopRequest;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(KeeperIndex);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.PutVector3(RealPos);
            if (IsShelf) { w.Put(ShelfBubble); w.Put(ShelfEpoch); w.Put(ShelfLeader); }
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (ShopKind)r.GetByte();
            KeeperIndex = r.GetUShort();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            RealPos = r.GetVector3();
            if (IsShelf) { ShelfBubble = r.GetUInt(); ShelfEpoch = r.GetUInt(); ShelfLeader = r.GetUInt(); }
        }
    }

    /// <summary>Host -> client: outcome of a shop transaction (for a client-side notification).</summary>
    public sealed class ShopResultMsg : INetMessage
    {
        public ShopKind Kind;
        public bool Ok;
        public ShopFailReason Reason;
        public int InstanceId;     // Buy ok: the host's stable id for the bought item, for the client to adopt

        public MsgType Type => MsgType.ShopResult;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(Ok);
            w.Put((byte)Reason);
            w.Put(InstanceId);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (ShopKind)r.GetByte();
            Ok = r.GetBool();
            Reason = (ShopFailReason)r.GetByte();
            InstanceId = r.GetInt();
        }
    }

    /// <summary>One active mission, mirroring the game's <c>SaveMissionData</c> (stable port/prefab
    /// indices). The slot is <see cref="MissionIndex"/> (0..4).</summary>
    public struct MissionEntry
    {
        public byte MissionIndex;
        public int OriginPort;
        public int DestinationPort;
        public int GoodPrefabIndex;
        public int GoodCount;
        public int TotalPrice;
        public float InsuranceLevel;
        public float Distance;
        public int DeliveredGoods;
        public int DueDay;
        /// <summary>Economy Overhaul's mission modifiers (its MissionModifier flags); 0 without that mod.</summary>
        public int ModModifiers;
        /// <summary>Bit 0: Economy Overhaul fields present. Bit 1: world tab. In journal snapshots only,
        /// bit 2: capacity already awarded; bits 3..5: native category + 1 (zero: derive for legacy senders).</summary>
        public byte ModFlags;
        /// <summary>Economy Overhaul 1.2.0: the offer's crate count when fewer were chosen with the
        /// board's arrows (its record's <c>offered</c>); 0 for a mission taken whole.</summary>
        public int ModOffered;
        public byte PostalKind, PostalTab;
        public string PostalLetterId;

        /// <summary>Urgent, golden or express mail: a parcel the game's own mission rules still describe.
        /// A letter (kinds 3 and 4) pays gold and has no vanilla form.</summary>
        internal bool IsMailParcel => PostalKind == 1 || PostalKind == 2 || PostalKind == 5;

        internal void WritePostal(NetDataWriter w)
        {
            w.Put(PostalKind); w.Put(PostalTab); w.Put(PostalLetterId ?? "");
        }

        internal void ReadPostal(NetDataReader r)
        {
            PostalKind = r.GetByte(); PostalTab = r.GetByte();
            string id = r.GetString(512);
            PostalLetterId = id.Length == 0 ? null : id;
        }
    }

    /// <summary>A list of missions, carried inside the Postal Expansion offer board. As a message of its own
    /// (the Classic journal) it is retired: nothing sends or handles it.</summary>
    public sealed class MissionJournalMsg : INetMessage
    {
        public MissionEntry[] Missions = System.Array.Empty<MissionEntry>();

        public MsgType Type => MsgType.MissionJournal;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Missions.Length);
            for (int i = 0; i < Missions.Length; i++)
            {
                var m = Missions[i];
                w.Put(m.MissionIndex);
                w.Put(m.OriginPort); w.Put(m.DestinationPort); w.Put(m.GoodPrefabIndex);
                w.Put(m.GoodCount); w.Put(m.TotalPrice); w.Put(m.InsuranceLevel);
                w.Put(m.Distance); w.Put(m.DeliveredGoods); w.Put(m.DueDay);
                w.Put(m.ModModifiers); w.Put(m.ModFlags); w.Put(m.ModOffered);
                m.WritePostal(w);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            int n = r.GetByte();
            if (n * 50 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated mission journal entries");
            Missions = new MissionEntry[n];
            for (int i = 0; i < n; i++)
            {
                Missions[i] = new MissionEntry
                {
                    MissionIndex = r.GetByte(),
                    OriginPort = r.GetInt(),
                    DestinationPort = r.GetInt(),
                    GoodPrefabIndex = r.GetInt(),
                    GoodCount = r.GetInt(),
                    TotalPrice = r.GetInt(),
                    InsuranceLevel = r.GetFloat(),
                    Distance = r.GetFloat(),
                    DeliveredGoods = r.GetInt(),
                    DueDay = r.GetInt(),
                    ModModifiers = r.GetInt(),
                    ModFlags = r.GetByte(),
                    ModOffered = r.GetInt(),
                };
                Missions[i].ReadPostal(r);
            }
        }
    }

    /// <summary>Host → client: a mission delivery just paid out on the host; credit the same amount to the
    /// client's own wallet (separate-money model — the reward is duplicated to both players).</summary>
    public sealed class MissionRewardMsg : INetMessage
    {
        public int Region;
        public int Amount;
        public int OriginRegion = -1;
        public int DestinationRegion = -1;
        public int RepAmount;
        public int GoodPrefabIndex;
        public string DestinationName = "";
        public int ExpectedReward;
        public bool PostalLetter;
        public int PostalOriginRep, PostalDestinationRep;
        public bool LocalDelivery;
        // Captured from the native Mission instance, not serialized.
        internal int NativeMissionSlot = -1;

        // A prepared settlement includes only the display region in the
        // submitter's projection. Crew notices and legacy rewards retain
        // separate origin/destination regions; neither this nor a zero amount
        // warrants an extra reward. No additional bytes on the wire.
        internal bool IsPreparedActorLog => Region >= 0 && Region < 4 && Amount >= 0 &&
            GoodPrefabIndex > 0 && ExpectedReward >= Amount && !LocalDelivery && !PostalLetter &&
            OriginRegion == -1 && DestinationRegion == -1;

        public MsgType Type => MsgType.MissionReward;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Region);
            w.Put(Amount);
            w.Put(OriginRegion);
            w.Put(DestinationRegion);
            w.Put(RepAmount);
            w.Put(GoodPrefabIndex);
            w.Put(DestinationName ?? "");
            w.Put(ExpectedReward);
            w.Put(PostalLetter);
            w.Put(PostalOriginRep);
            w.Put(PostalDestinationRep);
            w.Put(LocalDelivery);
        }

        public void Deserialize(NetDataReader r)
        {
            Region = r.GetInt();
            Amount = r.GetInt();
            OriginRegion = r.GetInt();
            DestinationRegion = r.GetInt();
            RepAmount = r.GetInt();
            GoodPrefabIndex = r.GetInt();
            DestinationName = r.GetString();
            ExpectedReward = r.GetInt();
            PostalLetter = r.GetBool();
            PostalOriginRep = r.GetInt();
            PostalDestinationRep = r.GetInt();
            LocalDelivery = r.GetBool();
        }
    }

    /// <summary>
    /// One player gives money from their own wallet to another. The giver has already taken the amount
    /// out of its wallet; the receiver adds it. A client sends it to the host, which credits itself or
    /// passes it on. <see cref="Returned"/> marks money coming back to the giver because the receiver
    /// was not there to take it.
    /// </summary>
    public sealed class MoneyTransferMsg : INetMessage
    {
        public uint FromNetId;
        public uint ToNetId;
        public byte Currency;
        public int Amount;
        public bool Returned;

        public MsgType Type => MsgType.MoneyTransfer;

        public void Serialize(NetDataWriter w)
        {
            w.Put(FromNetId);
            w.Put(ToNetId);
            w.Put(Currency);
            w.Put(Amount);
            w.Put(Returned);
        }

        public void Deserialize(NetDataReader r)
        {
            FromNetId = r.GetUInt();
            ToNetId = r.GetUInt();
            Currency = r.GetByte();
            Amount = r.GetInt();
            Returned = r.GetBool();
        }
    }

    /// <summary>
    /// Host → one client. With <see cref="Shared"/> the crew uses the host's wallet: Currency is its
    /// balance and <see cref="AckSeq"/> the last <see cref="WalletDeltaMsg"/> of this client that the
    /// balance already includes. Without it the client goes back to its own wallet.
    /// </summary>
    public sealed class WalletStateMsg : INetMessage
    {
        public const int MaxCurrencies = 16;

        public bool Shared;
        public uint AckSeq;
        public int[] Currency = new int[0];

        public MsgType Type => MsgType.WalletState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Shared);
            w.Put(AckSeq);
            WalletWire.Put(w, Currency);
        }

        public void Deserialize(NetDataReader r)
        {
            Shared = r.GetBool();
            AckSeq = r.GetUInt();
            Currency = WalletWire.Get(r);
        }
    }

    /// <summary>Local changes to a personal or shared wallet, optionally bound to one item trade.</summary>
    public sealed class WalletDeltaMsg : INetMessage
    {
        public uint Seq;
        public int[] Delta = new int[0];
        // A wallet-only adjustment must never claim a nearby item's lifecycle.
        public const int MaxTradeItems = 256;
        public Guid TradeId;
        public uint[] TradeItems = Array.Empty<uint>();
        public bool Sale;

        public MsgType Type => MsgType.WalletDelta;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Seq);
            WalletWire.Put(w, Delta);
            if (TradeItems == null || TradeItems.Length > MaxTradeItems ||
                (TradeItems.Length == 0) != (TradeId == Guid.Empty) || (Sale && TradeItems.Length == 0))
                throw new InvalidOperationException("Invalid trade identity.");
            w.Put((ushort)TradeItems.Length);
            if (TradeItems.Length == 0) return;
            BubbleWire.PutGuid(w, TradeId);
            w.Put(Sale);
            var ids = new System.Collections.Generic.HashSet<uint>();
            foreach (uint id in TradeItems)
            {
                if (id == 0 || id > int.MaxValue || !ids.Add(id))
                    throw new InvalidOperationException("Invalid trade item.");
                w.Put(id);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            Seq = r.GetUInt();
            Delta = WalletWire.Get(r);
            int count = r.GetUShort();
            if (count > MaxTradeItems || r.AvailableBytes != (count == 0 ? 0 : 17 + 4 * count))
                throw new FormatException("Invalid trade size.");
            TradeId = count == 0 ? Guid.Empty : BubbleWire.ReadGuid(r);
            TradeItems = new uint[count];
            Sale = false;
            if (count == 0) return;
            byte direction = r.GetByte();
            if (TradeId == Guid.Empty || direction > 1) throw new FormatException("Invalid trade identity.");
            Sale = direction == 1;
            var ids = new System.Collections.Generic.HashSet<uint>();
            for (int i = 0; i < count; ++i)
            {
                uint id = r.GetUInt();
                if (id == 0 || id > int.MaxValue || !ids.Add(id)) throw new FormatException("Invalid trade item.");
                TradeItems[i] = id;
            }
        }
    }

    internal static class WalletWire
    {
        public static void Put(NetDataWriter w, int[] values)
        {
            int count = values != null ? System.Math.Min(values.Length, WalletStateMsg.MaxCurrencies) : 0;
            w.Put((byte)count);
            for (int i = 0; i < count; i++) w.Put(values[i]);
        }

        public static int[] Get(NetDataReader r)
        {
            int count = r.GetByte();
            if (count > WalletStateMsg.MaxCurrencies) throw new System.FormatException("wallet currency count " + count);
            var values = new int[count];
            for (int i = 0; i < count; i++) values[i] = r.GetInt();
            return values;
        }
    }

    /// <summary>
    /// A shop item was bought from its shelf. Every machine has its own copy of the shop's stock, so
    /// the others take the item at the same shelf place off sale; the bought item itself reaches them
    /// as an ordinary shared item. <see cref="Pos"/> is the shelf place in real space.
    /// </summary>
    public sealed class ShopTakenMsg : INetMessage
    {
        public const int RespawnMs = 120000;
        public int PrefabIndex;
        public Vector3 Pos;
        public int RemainingMs = RespawnMs;

        public MsgType Type => MsgType.ShopTaken;

        public void Serialize(NetDataWriter w)
        {
            w.Put(PrefabIndex);
            w.PutVector3(Pos);
            w.Put(RemainingMs);
        }

        public void Deserialize(NetDataReader r)
        {
            PrefabIndex = r.GetInt();
            Pos = r.GetVector3();
            RemainingMs = r.GetInt();
        }
    }

    public enum MoneyOfferKind : byte
    {
        Offer = 0,      // the giver holds out Amount of Currency to ToNetId; repeated while it lasts
        Withdraw = 1,   // the giver lowered the hand
        Take = 2,       // ToNetId is the giver: FromNetId takes what that giver is offering
        OfferExact = 3,
        WithdrawExact = 4,
        TakeExact = 5,
        ReceivedExact = 6,     // the target's wallet loaded and cached these exact terms
        UnavailableExact = 7,  // authoritative relay only: recipient is not ready/in range
        UpgradeRequiredExact = 8, // authoritative relay only: recipient cannot display exact terms
    }

    internal enum MoneyOfferDeliveryState : byte
    {
        Legacy, Waiting, Received, Unavailable, UpgradeRequired, TimedOut,
    }

    internal readonly struct MoneyOfferTerms
    {
        internal const float LifetimeSeconds = 3f;

        internal readonly Guid Generation;
        internal readonly byte Currency;
        internal readonly int Amount;

        internal MoneyOfferTerms(Guid generation, byte currency, int amount)
        {
            Generation = generation;
            Currency = currency;
            Amount = amount;
        }

        internal bool IsDisplayable => Amount > 0 && (Generation == Guid.Empty || Currency < 4);
        internal bool Same(MoneyOfferTerms other) =>
            Generation == other.Generation && Currency == other.Currency && Amount == other.Amount;

        internal bool AllowsTake(MoneyOfferTerms answer, Guid lastPublished, float age) =>
            IsDisplayable && age >= 0f && age <= LifetimeSeconds && Generation == lastPublished &&
            (Same(answer) || (Generation == Guid.Empty && answer.Generation == Guid.Empty &&
                answer.Amount == 0 && answer.Currency == 0)); // peers without exact offer negotiation

        internal bool MatchesStatus(MoneyOfferMsg reply, uint target, Guid lastPublished, float age) =>
            Generation != Guid.Empty && reply.IsStatus && reply.FromNetId == target &&
            AllowsTake(reply.Terms, lastPublished, age);

        internal MoneyOfferDeliveryState DeliveryState(float timeSinceStart, MoneyOfferKind? status, float statusAge)
        {
            if (Generation == Guid.Empty) return MoneyOfferDeliveryState.Legacy;
            if (statusAge >= 0f && statusAge <= LifetimeSeconds)
            {
                if (status == MoneyOfferKind.ReceivedExact) return MoneyOfferDeliveryState.Received;
                if (status == MoneyOfferKind.UpgradeRequiredExact) return MoneyOfferDeliveryState.UpgradeRequired;
                if (status == MoneyOfferKind.UnavailableExact) return MoneyOfferDeliveryState.Unavailable;
            }
            return timeSinceStart <= LifetimeSeconds ? MoneyOfferDeliveryState.Waiting : MoneyOfferDeliveryState.TimedOut;
        }
    }

    /// <summary>
    /// Money handed over in person. An offer moves no money: the giver shows what it holds out, and
    /// when the other player takes it the giver sends an ordinary <see cref="MoneyTransferMsg"/>.
    /// </summary>
    public sealed class MoneyOfferMsg : INetMessage
    {
        public uint FromNetId;
        public uint ToNetId;
        public MoneyOfferKind Kind;
        public byte Currency;
        public int Amount;
        public Guid Generation; // only the negotiated exact families append this

        internal bool IsExact => Kind >= MoneyOfferKind.OfferExact && Kind <= MoneyOfferKind.UpgradeRequiredExact;
        internal bool IsStatus => Kind == MoneyOfferKind.ReceivedExact || IsRelayRefusal;
        internal bool IsRelayRefusal => Kind == MoneyOfferKind.UnavailableExact || Kind == MoneyOfferKind.UpgradeRequiredExact;
        internal MoneyOfferTerms Terms => new MoneyOfferTerms(Generation, Currency, Amount);
        public MsgType Type => MsgType.MoneyOffer;

        internal MoneyOfferMsg Refusal(MoneyOfferKind kind) => new MoneyOfferMsg
        {
            FromNetId = ToNetId, ToNetId = FromNetId, Kind = kind,
            Currency = Currency, Amount = Amount, Generation = Generation,
        };

        public void Serialize(NetDataWriter w)
        {
            w.Put(FromNetId);
            w.Put(ToNetId);
            w.Put((byte)Kind);
            w.Put(Currency);
            w.Put(Amount);
            if (IsExact)
            {
                if (Generation == Guid.Empty) throw new FormatException("Missing exact offer generation.");
                w.Put(Generation.ToByteArray());
            }
        }

        public void Deserialize(NetDataReader r)
        {
            FromNetId = r.GetUInt();
            ToNetId = r.GetUInt();
            Kind = (MoneyOfferKind)r.GetByte();
            Currency = r.GetByte();
            Amount = r.GetInt();
            Generation = IsExact ? BubbleWire.ReadGuid(r) : Guid.Empty;
            if (Kind > MoneyOfferKind.UpgradeRequiredExact || (IsExact && (Generation == Guid.Empty || r.AvailableBytes != 0)))
                throw new FormatException("Invalid money offer.");
        }
    }

    /// <summary>Client → host: accept this exact mission. The mission OFFER list is generated from
    /// per-player state (reputation/prices) and can differ between machines, so we send the full spec
    /// (a <see cref="MissionEntry"/>) and the host accepts it directly rather than an offer-list index.</summary>
    public sealed class MissionAcceptMsg : INetMessage
    {
        public MissionEntry Mission;

        public MsgType Type => MsgType.MissionAccept;

        public void Serialize(NetDataWriter w)
        {
            var m = Mission;
            w.Put(m.OriginPort); w.Put(m.DestinationPort); w.Put(m.GoodPrefabIndex);
            w.Put(m.GoodCount); w.Put(m.TotalPrice); w.Put(m.InsuranceLevel);
            w.Put(m.Distance); w.Put(m.DueDay);
            w.Put(m.ModModifiers); w.Put(m.ModFlags); w.Put(m.ModOffered);
            m.WritePostal(w);
        }

        public void Deserialize(NetDataReader r)
        {
            Mission = new MissionEntry
            {
                OriginPort = r.GetInt(),
                DestinationPort = r.GetInt(),
                GoodPrefabIndex = r.GetInt(),
                GoodCount = r.GetInt(),
                TotalPrice = r.GetInt(),
                InsuranceLevel = r.GetFloat(),
                Distance = r.GetFloat(),
                DueDay = r.GetInt(),
                ModModifiers = r.GetInt(),
                ModFlags = r.GetByte(),
                ModOffered = r.GetInt(),
            };
            Mission.ReadPostal(r);
        }
    }

    /// <summary>Client → host: abandon the mission in the given shared journal slot.</summary>
    public sealed class MissionAbandonMsg : INetMessage
    {
        public byte MissionIndex;

        public MsgType Type => MsgType.MissionAbandon;

        public void Serialize(NetDataWriter w) { w.Put(MissionIndex); }
        public void Deserialize(NetDataReader r) { MissionIndex = r.GetByte(); }
    }

    /// <summary>Client -> host: a mission good was carried to a port or delivered from a staging area.</summary>
    public sealed class MissionDeliverMsg : INetMessage
    {
        public int InstanceId;
        public int PrefabIndex;
        public int PortIndex;
        public bool PostalDropOff;
        public uint RequestId;
        public bool StagedCargo;
        public bool PrepareOnly;
        // Leader-only native trigger witness. RequestId identifies the original Drop,
        // never a hand-in token. The optional tail is negotiated on Dedicated only.
        public uint ReleaseActor, ReleaseRevision;

        public MsgType Type => MsgType.MissionDeliver;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId); w.Put(PrefabIndex); w.Put(PortIndex); w.Put(PostalDropOff); w.Put(RequestId); w.Put(StagedCargo);
            if (PrepareOnly || ReleaseActor != 0) w.Put(PrepareOnly);
            if (ReleaseActor != 0) { w.Put(ReleaseActor); w.Put(ReleaseRevision); }
        }
        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt(); PrefabIndex = r.GetInt(); PortIndex = r.GetInt(); PostalDropOff = r.GetBool();
            RequestId = r.GetUInt(); StagedCargo = r.GetBool(); PrepareOnly = r.AvailableBytes > 0 && r.GetBool();
            ReleaseActor = ReleaseRevision = 0;
            if (r.AvailableBytes > 0) { ReleaseActor = r.GetUInt(); ReleaseRevision = r.GetUInt(); }
        }
    }

    /// <summary>Host -> client: notification text for that delivery.</summary>
    public sealed class MissionDeliverResultMsg : INetMessage
    {
        public bool Delivered;
        public string Text = "";
        public uint RequestId;

        public MsgType Type => MsgType.MissionDeliverResult;

        public void Serialize(NetDataWriter w) { w.Put(Delivered); w.Put(Text ?? ""); w.Put(RequestId); }
        public void Deserialize(NetDataReader r) { Delivered = r.GetBool(); Text = r.GetString(); RequestId = r.GetUInt(); }
    }

    /// <summary>One port's market in an <see cref="EconomyStateMsg"/>: the stock of every good and the
    /// capacity bonus (NaN when the port has none).</summary>
    public struct MarketPort
    {
        public short Port;
        public float Bonus;
        public float[] Supply;
    }

    // Independent of the persisted market payload. Zero means no quote on that side.
    public class MarketQuotesMsg : INetMessage
    {
        public virtual MsgType Type => MsgType.MarketQuotes;
        public ulong MarketRevision;
        public short Port;
        public byte CurrencyIndex;
        public int[] Buy = new int[0], Sell = new int[0];

        public virtual void Serialize(NetDataWriter w)
        {
            if (Buy.Length != Sell.Length || Buy.Length > EconomyStateMsg.MaxGoods)
                throw new System.IO.InvalidDataException("Invalid market quote count");
            w.Put(MarketRevision);
            w.Put(Port);
            w.Put(CurrencyIndex);
            w.Put((ushort)Buy.Length);
            for (int i = 0; i < Buy.Length; i++) { w.Put(Buy[i]); w.Put(Sell[i]); }
        }

        public virtual void Deserialize(NetDataReader r)
        {
            MarketRevision = r.GetULong();
            Port = r.GetShort();
            CurrencyIndex = r.GetByte();
            int count = r.GetUShort();
            if (count > EconomyStateMsg.MaxGoods || count * 8 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Invalid market quote count");
            Buy = new int[count];
            Sell = new int[count];
            for (int i = 0; i < count; i++) { Buy[i] = r.GetInt(); Sell[i] = r.GetInt(); }
        }
    }

    // Keep 244 byte-compatible. Only the local currency carries the stock count.
    public sealed class TradeBookQuotesMsg : MarketQuotesMsg
    {
        public override MsgType Type => MsgType.TradeBookQuotes;
        public byte LocalCurrency;
        public bool AllowsConversion;
        public int[] Available = new int[0];

        public override void Serialize(NetDataWriter w)
        {
            base.Serialize(w);
            w.Put(LocalCurrency);
            w.Put(AllowsConversion);
            if (LocalCurrency != CurrencyIndex) return;
            if (Available.Length != Buy.Length) throw new System.IO.InvalidDataException("Invalid availability count");
            foreach (int value in Available) w.Put(value);
        }

        public override void Deserialize(NetDataReader r)
        {
            base.Deserialize(r);
            LocalCurrency = r.GetByte();
            AllowsConversion = r.GetBool();
            if (LocalCurrency >= 4 || CurrencyIndex >= 4) throw new System.IO.InvalidDataException("Invalid currency");
            if (LocalCurrency != CurrencyIndex) return;
            if (r.AvailableBytes < Buy.Length * 4) throw new System.IO.InvalidDataException("Missing availability");
            Available = new int[Buy.Length];
            for (int i = 0; i < Available.Length; i++) Available[i] = r.GetInt();
        }
    }

    /// <summary>One demand event of Economy Overhaul: a port short of a good another port makes.</summary>
    public struct MarketEvent
    {
        public int Id;
        public short Demand, Producer, Good;
        public int StartDay;
        public float Amount, Added;
    }

    /// <summary>
    /// Host → one client: the host's markets, which with Economy Overhaul are the crew's markets. Holds
    /// only what changed since the last state sent to that client, and everything now and then.
    /// <see cref="AckSeq"/> is the last <see cref="EconomyDeltaMsg"/> of this client already counted.
    /// </summary>
    public sealed class EconomyStateMsg : INetMessage
    {
        public const int MaxPorts = 512, MaxGoods = 1024, MaxEvents = 64, MaxDoubles = 64;

        public uint AckSeq;
        public ulong MarketRevision;
        public bool VanillaStock;
        public bool HasFx;
        public int FxDay;
        public double[] Rates = new double[0], Basis = new double[0], Smooth = new double[0], Closes = new double[0];
        public bool HasDemand;
        public MarketEvent[] Events = new MarketEvent[0];
        public MarketPort[] Ports = new MarketPort[0];
        /// <summary>Vanilla markets: the mission offices that changed, or all of them in a full state. Null = no news;
        /// empty = the server has no record yet.</summary>
        public MissionOffice[] Offices;
        public ClassicCargoEntry[] ClassicCargo;
        public bool ClassicCargoReset;
        public byte[] ClassicFeeLevels;
        internal EoMarketContinuation NativeContinuation;
        internal EoTraderFleetMsg NativeFleet;
        internal const byte PairedFleetMarker = 0xEF;
        public const int MaxClassicFeeAccounts = 32;

        public MsgType Type => MsgType.EconomyState;

        public void Serialize(NetDataWriter w)
        {
            WriteState(w);
            w.Put(MarketRevision);
            if (ClassicCargo != null)
            {
                if (ClassicCargo.Length > ClassicCargoEntry.PageSize)
                    throw new System.IO.InvalidDataException("oversize Classic cargo page");
                w.Put((byte)0xEC);
                w.Put(ClassicCargoReset);
                w.Put((byte)ClassicCargo.Length);
                foreach (var item in ClassicCargo) item.Write(w);
            }
            else if (NativeContinuation != null)
            {
                if (!NativeContinuation.IsValid(this))
                    throw new System.IO.InvalidDataException("invalid EO market continuation");
                if (NativeFleet != null)
                {
                    if (NativeFleet.Stage != EoTraderFleetMsg.Phase.Publish)
                        throw new System.IO.InvalidDataException("invalid EO fleet proposal");
                    var fleet = new NetDataWriter();
                    NativeFleet.Serialize(fleet);
                    w.Put(PairedFleetMarker);
                    w.Put(fleet.Length);
                    w.Put(fleet.Data, 0, fleet.Length);
                }
                else w.Put(EoMarketContinuation.Marker);
                NativeContinuation.Write(w);
            }
            else if (Offices != null)
            {
                if (!VanillaStock) throw new System.IO.InvalidDataException("mission offices belong to vanilla markets");
                w.Put(MissionOffice.Marker);
                MissionOffice.Write(w, Offices);
            }
            else if (ClassicFeeLevels != null)
            {
                if (ClassicFeeLevels.Length == 0 || ClassicFeeLevels.Length > MaxClassicFeeAccounts)
                    throw new System.IO.InvalidDataException("invalid Classic fee account count");
                w.Put((byte)0xED);
                w.Put((byte)ClassicFeeLevels.Length);
                w.Put(ClassicFeeLevels);
            }
        }

        // The persisted WorldServer market state uses the payload without its session revision.
        internal void WriteState(NetDataWriter w)
        {
            w.Put(AckSeq);
            w.Put(VanillaStock);
            w.Put(HasFx);
            if (HasFx)
            {
                w.Put(FxDay);
                EconomyWire.PutDoubles(w, Rates);
                EconomyWire.PutDoubles(w, Basis);
                EconomyWire.PutDoubles(w, Smooth);
                EconomyWire.PutDoubles(w, Closes);
            }
            w.Put(HasDemand);
            if (HasDemand)
            {
                int events = Events != null ? System.Math.Min(Events.Length, MaxEvents) : 0;
                w.Put((byte)events);
                for (int i = 0; i < events; i++)
                {
                    var e = Events[i];
                    w.Put(e.Id); w.Put(e.Demand); w.Put(e.Producer); w.Put(e.Good);
                    w.Put(e.StartDay); w.Put(e.Amount); w.Put(e.Added);
                }
            }
            int ports = Ports != null ? System.Math.Min(Ports.Length, MaxPorts) : 0;
            w.Put((ushort)ports);
            for (int i = 0; i < ports; i++)
            {
                var p = Ports[i];
                w.Put(p.Port);
                w.Put(p.Bonus);
                int goods = p.Supply != null ? System.Math.Min(p.Supply.Length, MaxGoods) : 0;
                w.Put((ushort)goods);
                for (int g = 0; g < goods; g++) w.Put(p.Supply[g]);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            ReadState(r);
            MarketRevision = r.GetULong();
            ClassicCargo = null;
            ClassicCargoReset = false;
            ClassicFeeLevels = null;
            NativeContinuation = null;
            NativeFleet = null;
            Offices = null;
            if (r.AvailableBytes == 0) return;
            byte marker = r.GetByte();
            if (marker == MissionOffice.Marker)
            {
                if (!VanillaStock) throw new System.IO.InvalidDataException("mission offices belong to vanilla markets");
                Offices = MissionOffice.Read(r);
                return;
            }
            if (marker == PairedFleetMarker)
            {
                int size = r.GetInt();
                if (size <= 29 || size > EoTraderFleetMsg.MaxPayload + 29 || size >= r.AvailableBytes)
                    throw new System.IO.InvalidDataException("invalid EO fleet proposal length");
                var body = new byte[size];
                r.GetBytes(body, size);
                NativeFleet = new EoTraderFleetMsg();
                NativeFleet.Deserialize(new NetDataReader(body));
                if (NativeFleet.Stage != EoTraderFleetMsg.Phase.Publish)
                    throw new System.IO.InvalidDataException("invalid EO fleet proposal stage");
            }
            if (marker == EoMarketContinuation.Marker || marker == PairedFleetMarker)
            {
                var continuation = EoMarketContinuation.Read(r);
                if (!continuation.IsValid(this))
                    throw new System.IO.InvalidDataException("invalid EO market continuation");
                NativeContinuation = continuation;
                return;
            }
            if (VanillaStock || Ports.Length != 0 || HasFx || HasDemand || MarketRevision != 0 || AckSeq != 0)
                throw new System.IO.InvalidDataException("invalid Classic economy extension");
            if (marker == 0xED)
            {
                int accounts = r.GetByte();
                if (accounts == 0 || accounts > MaxClassicFeeAccounts || r.AvailableBytes != accounts)
                    throw new System.IO.InvalidDataException("invalid Classic fee account count");
                var levels = new byte[accounts];
                r.GetBytes(levels, accounts);
                ClassicFeeLevels = levels;
                return;
            }
            if (marker != 0xEC) throw new System.IO.InvalidDataException("unknown Classic economy extension");
            ClassicCargoReset = r.GetBool();
            int count = r.GetByte();
            if (count > ClassicCargoEntry.PageSize || r.AvailableBytes != count * ClassicCargoEntry.WireBytes)
                throw new System.IO.InvalidDataException("invalid Classic cargo length");
            ClassicCargo = new ClassicCargoEntry[count];
            for (int i = 0; i < count; i++) ClassicCargo[i] = ClassicCargoEntry.Read(r);
        }

        internal void ReadState(NetDataReader r)
        {
            AckSeq = r.GetUInt();
            VanillaStock = r.GetBool();
            HasFx = r.GetBool();
            if (HasFx)
            {
                FxDay = r.GetInt();
                Rates = EconomyWire.GetDoubles(r);
                Basis = EconomyWire.GetDoubles(r);
                Smooth = EconomyWire.GetDoubles(r);
                Closes = EconomyWire.GetDoubles(r);
            }
            HasDemand = r.GetBool();
            if (HasDemand)
            {
                int events = r.GetByte();
                if (events > MaxEvents || events * 22 > r.AvailableBytes)
                    throw new System.IO.InvalidDataException("demand event count " + events);
                Events = new MarketEvent[events];
                for (int i = 0; i < events; i++)
                    Events[i] = new MarketEvent
                    {
                        Id = r.GetInt(), Demand = r.GetShort(), Producer = r.GetShort(), Good = r.GetShort(),
                        StartDay = r.GetInt(), Amount = r.GetFloat(), Added = r.GetFloat(),
                    };
            }
            int ports = r.GetUShort();
            if (ports > MaxPorts || ports * 8 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("market port count " + ports);
            Ports = new MarketPort[ports];
            for (int i = 0; i < ports; i++)
            {
                var p = new MarketPort { Port = r.GetShort(), Bonus = r.GetFloat() };
                int goods = r.GetUShort();
                if (goods > MaxGoods || goods * sizeof(float) > r.AvailableBytes)
                    throw new System.IO.InvalidDataException("market good count " + goods);
                p.Supply = new float[goods];
                for (int g = 0; g < goods; g++) p.Supply[g] = r.GetFloat();
                Ports[i] = p;
            }
        }
    }

    /// <summary>Retired Classic cargo rows. Still decoded so the packet layout is unchanged; every receiver refuses a state that carries them.</summary>
    public struct ClassicCargoEntry
    {
        public const int PageSize = 128;
        internal const int WireBytes = 36;
        public int Id, Prefab, Paid, PaidCurrency, PaidPort, OfficePort, FxCurrency;
        public double Pressure;

        internal void Write(NetDataWriter w)
        {
            w.Put(Id); w.Put(Prefab); w.Put(Paid); w.Put(PaidCurrency); w.Put(PaidPort); w.Put(OfficePort); w.Put(FxCurrency);
            w.Put(Pressure);
        }

        internal static ClassicCargoEntry Read(NetDataReader r)
        {
            var c = new ClassicCargoEntry
            {
                Id = r.GetInt(), Prefab = r.GetInt(), Paid = r.GetInt(), PaidCurrency = r.GetInt(),
                PaidPort = r.GetInt(), OfficePort = r.GetInt(), FxCurrency = r.GetInt(),
                Pressure = r.GetDouble(),
            };
            if (c.Id <= 0 || c.Prefab < 0 || !(c.Pressure >= 0 && c.Pressure <= double.MaxValue) ||
                c.PaidCurrency < -1 || c.PaidCurrency > 3 || c.FxCurrency < -1 || c.FxCurrency > 3)
                throw new System.IO.InvalidDataException("invalid Classic cargo record");
            return c;
        }
    }

    /// <summary>One good's stock change at one port, made by a client's own trade.</summary>
    public struct MarketChange
    {
        public short Port, Good;
        public float Delta;
    }

    /// <summary>
    /// Client → host: what one of the client's trades did to the markets (stock per good) and to
    /// Economy Overhaul's currencies: the pressure its goods and shop trades queued for the next
    /// midnight, and a booth exchange's move of the live rates. Empty arrays when unchanged.
    /// </summary>
    public sealed class EconomyDeltaMsg : INetMessage
    {
        public const int MaxChanges = 4096;

        public uint Seq;
        public MarketChange[] Changes = new MarketChange[0];
        public double[] Cargo = new double[0], Shops = new double[0], Rates = new double[0];
        /// <summary>Optional tail: goods that accepted contracts took from mission offices.</summary>
        public MissionOfficeTake[] Takes = new MissionOfficeTake[0];

        public MsgType Type => MsgType.EconomyDelta;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Seq);
            int count = Changes != null ? System.Math.Min(Changes.Length, MaxChanges) : 0;
            w.Put((ushort)count);
            for (int i = 0; i < count; i++)
            {
                w.Put(Changes[i].Port);
                w.Put(Changes[i].Good);
                w.Put(Changes[i].Delta);
            }
            EconomyWire.PutDoubles(w, Cargo);
            EconomyWire.PutDoubles(w, Shops);
            EconomyWire.PutDoubles(w, Rates);
            // A cargo trade carries this message inside its own body, without takes.
            int takes = Takes != null ? System.Math.Min(Takes.Length, MissionOfficeTake.MaxTakes) : 0;
            if (takes == 0) return;
            w.Put((byte)takes);
            for (int i = 0; i < takes; i++) { w.Put(Takes[i].Port); w.Put(Takes[i].Good); w.Put(Takes[i].Count); }
        }

        public void Deserialize(NetDataReader r)
        {
            ReadTrade(r);
            if (r.AvailableBytes == 0) return;
            int takes = r.GetByte();
            if (takes > MissionOfficeTake.MaxTakes || takes * 6 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("mission office take count " + takes);
            Takes = new MissionOfficeTake[takes];
            for (int i = 0; i < takes; i++)
                Takes[i] = new MissionOfficeTake { Port = r.GetShort(), Good = r.GetShort(), Count = r.GetShort() };
        }

        /// <summary>The part without the optional tail. More data of an outer message may follow.</summary>
        internal void ReadTrade(NetDataReader r)
        {
            Seq = r.GetUInt();
            int count = r.GetUShort();
            if (count > MaxChanges || count * 8 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("market change count " + count);
            Changes = new MarketChange[count];
            for (int i = 0; i < count; i++)
                Changes[i] = new MarketChange { Port = r.GetShort(), Good = r.GetShort(), Delta = r.GetFloat() };
            Cargo = EconomyWire.GetDoubles(r);
            Shops = EconomyWire.GetDoubles(r);
            Rates = EconomyWire.GetDoubles(r);
            Takes = new MissionOfficeTake[0];
        }
    }

    // EO loan terms, not wallet instructions. Only the authenticated origin sees
    // its own terms. Others receive the public list of locked cargo IDs.
    public struct CargoLoanTerms : System.IEquatable<CargoLoanTerms>
    {
        public int Id, Principal, Interest, Region, Port;
        public double Reservation;
        public bool Gold;

        public bool Valid => Id > 0 && Principal > 0 && Interest >= 0 &&
            Principal <= int.MaxValue - Interest && Region >= 0 && Port >= 0 &&
            Reservation > 0 && !double.IsInfinity(Reservation);

        public bool Equals(CargoLoanTerms t) => Id == t.Id && Principal == t.Principal &&
            Interest == t.Interest && Region == t.Region && Port == t.Port &&
            Reservation == t.Reservation && Gold == t.Gold;

        internal void Write(NetDataWriter w)
        {
            w.Put(Id); w.Put(Principal); w.Put(Interest); w.Put(Region);
            w.Put(Port); w.Put(Reservation); w.Put(Gold);
        }

        internal static CargoLoanTerms Read(NetDataReader r) => new CargoLoanTerms
        {
            Id = r.GetInt(), Principal = r.GetInt(), Interest = r.GetInt(), Region = r.GetInt(),
            Port = r.GetInt(), Reservation = r.GetDouble(), Gold = r.GetBool()
        };
    }

    public sealed class FinancedCargoMsg : INetMessage
    {
        public bool Enabled;
        public int[] InstanceIds = new int[0];
        public const int Limit = 1024;
        public ulong WorldEpoch, Revision; // 0 = original ID-only wire shape
        public CargoLoanTerms[] Owned = System.Array.Empty<CargoLoanTerms>();
        public CargoLoanTerms[] Closed = System.Array.Empty<CargoLoanTerms>();
        public MsgType Type => MsgType.FinancedCargo;
        public void Serialize(NetDataWriter w)
        {
            var ids = InstanceIds ?? System.Array.Empty<int>();
            w.Put(Enabled);
            if (Revision == 0)
            {
                w.Put(ids.Length);
                foreach (int id in ids) w.Put(id);
                return;
            }
            var owned = Owned ?? System.Array.Empty<CargoLoanTerms>();
            var closed = Closed ?? System.Array.Empty<CargoLoanTerms>();
            if (ids.Length > Limit || owned.Length > Limit || closed.Length > Limit || WorldEpoch == 0)
                throw new System.InvalidOperationException("FinancedCargoMsg exceeds wire limits or has zero WorldEpoch.");
            w.Put(ids.Length);
            foreach (int id in ids) w.Put(id);
            w.Put((byte)1); w.Put(WorldEpoch); w.Put(Revision);
            w.Put((ushort)owned.Length);
            foreach (var t in owned) t.Write(w);
            w.Put((ushort)closed.Length);
            foreach (var t in closed) t.Write(w);
        }

        private static CargoLoanTerms[] ReadTerms(NetDataReader r)
        {
            int n = r.GetUShort();
            if (n > Limit || n > r.AvailableBytes / 29) throw new System.FormatException("Invalid loan count");
            var rows = new CargoLoanTerms[n];
            for (int i = 0; i < n; i++)
            {
                rows[i] = CargoLoanTerms.Read(r);
                if (!rows[i].Valid) throw new System.FormatException("Invalid cargo loan");
            }
            return rows;
        }

        public void Deserialize(NetDataReader r)
        {
            Enabled = r.GetBool();
            int count = r.GetInt();
            if (count < 0 || count > r.AvailableBytes / sizeof(int)) throw new System.FormatException("financed cargo count " + count);
            InstanceIds = new int[count];
            for (int i = 0; i < count; i++) InstanceIds[i] = r.GetInt();
            if (r.AvailableBytes == 0)
            {
                WorldEpoch = 0;
                Revision = 0;
                Owned = System.Array.Empty<CargoLoanTerms>();
                Closed = System.Array.Empty<CargoLoanTerms>();
                return;
            }
            if (count > Limit || r.GetByte() != 1 || (WorldEpoch = r.GetULong()) == 0 || (Revision = r.GetULong()) == 0)
                throw new System.FormatException("Invalid cargo loan revision");
            Owned = ReadTerms(r); Closed = ReadTerms(r);
        }
    }

    /// <summary>Host -> client: Economy Overhaul 1.2.0's trade offices, as named fields of its
    /// <c>OfficeState</c> (built and read in <c>Sync/EconomyOverhaulCompat.Office.cs</c>). The transport
    /// only carries the bytes.</summary>
    public sealed class OfficeStateMsg : INetMessage
    {
        public const int MaxBytes = 64 * 1024;
        public byte[] Data = new byte[0];
        public MsgType Type => MsgType.OfficeState;
        public void Serialize(NetDataWriter w) { w.Put(Data.Length); w.Put(Data); }
        public void Deserialize(NetDataReader r)
        {
            int count = r.GetInt();
            if (count < 0 || count > MaxBytes || count > r.AvailableBytes) throw new System.FormatException("office state " + count + " bytes");
            Data = new byte[count];
            r.GetBytes(Data, count);
        }
    }

    internal static class EconomyWire
    {
        public static void PutDoubles(NetDataWriter w, double[] values)
        {
            int count = values != null ? System.Math.Min(values.Length, EconomyStateMsg.MaxDoubles) : 0;
            w.Put((byte)count);
            for (int i = 0; i < count; i++) w.Put(values[i]);
        }

        public static double[] GetDoubles(NetDataReader r)
        {
            int count = r.GetByte();
            if (count > EconomyStateMsg.MaxDoubles || count * sizeof(double) > r.AvailableBytes)
                throw new System.IO.InvalidDataException("double count " + count);
            var values = new double[count];
            for (int i = 0; i < count; i++) values[i] = r.GetDouble();
            return values;
        }
    }
}
