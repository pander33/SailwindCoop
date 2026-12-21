using System;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // The catalog owns all product, position and price inputs. Persist the exact
    // resolved terms so replay never consults a newer catalog or wallet policy.
    internal sealed class NativeShelfOffer
    {
        internal readonly ushort Site;
        internal readonly int Port, Prefab, Currency, Debit;
        internal readonly Vector3 Anchor;
        internal readonly Quaternion Rotation;
        internal readonly string Scene;
        internal readonly float Health, Amount;
        internal readonly bool DayOnly;
        internal readonly int Reputation;
        internal readonly float Fx;

        internal NativeShelfOffer(ushort site, int port, int prefab, int currency, int debit,
            Vector3 anchor, Quaternion rotation, string scene, float health, float amount, bool dayOnly = false,
            int reputation = 0, float fx = 0f)
        {
            Site = site; Port = port; Prefab = prefab; Currency = currency; Debit = debit;
            Anchor = anchor; Rotation = rotation; Scene = scene; Health = health; Amount = amount; DayOnly = dayOnly;
            Reputation = reputation; Fx = fx;
        }

        internal bool IsValid => Site != 0 && Port >= 0 && Port <= ushort.MaxValue &&
            NativeShelfCheckoutWire.ValidTerms(Prefab, Currency, Debit) &&
            ValidPose(Anchor, Rotation) && !string.IsNullOrWhiteSpace(Scene) &&
            Encoding.UTF8.GetByteCount(Scene) <= 128 && Finite(Health) && Health >= 0f && Finite(Amount) && Amount >= 0f;

        // Sailwind 1.0.4 Sun.Update derives local solar time from the
        // player's globe X, not the shelf X; ShopItemSpawner accepts 07 and 18.
        // Match native Sun.Update's single positive wrap. Normalizing a
        // negative hour would open some western shops while vanilla is closed.
        internal bool IsOpenAt(float globalTime, float playerRealX)
        {
            if (!DayOnly) return true;
            if (!Finite(globalTime) || !Finite(playerRealX)) return false;
            float localTime = globalTime + (playerRealX / 9000f) / 15f;
            if (localTime > 24f) localTime -= 24f;
            return localTime >= 7f && localTime <= 18f;
        }

        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool ValidPose(Vector3 pos, Quaternion rot)
        {
            if (!Finite(pos.x) || !Finite(pos.y) || !Finite(pos.z) ||
                Math.Abs(pos.x) > 1_000_000f || Math.Abs(pos.y) > 10000f || Math.Abs(pos.z) > 1_000_000f)
                return false;
            float norm = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w;
            return norm > 0.99f && norm < 1.01f;
        }
    }

    internal sealed class NativeShelfCheckoutWal : IWalRecordHandler
    {
        internal const long CooldownMs = 120_000L;
        internal const uint MaximumRevision = uint.MaxValue - 2;
        private const string StockPrefix = "native-shelf:v1:";
        private const int MaximumFactsBytes = 768;
        private readonly WalTransactionService _tx;
        internal NativeShelfCheckoutWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.NativeShelfCheckoutV1;
        internal static bool IsEnabled(WorldDatabase db) =>
            (db.RequiredDurableFeatures & DurableWorldFeatures.NativeShelfCheckoutV1) != 0;

        internal readonly struct ShelfCut
        {
            internal readonly uint Revision;
            internal readonly long ReadyUtcMs;
            internal ShelfCut(uint revision, long readyUtcMs) { Revision = revision; ReadyUtcMs = readyUtcMs; }
        }

        private static string StockKey(ushort site) => StockPrefix + site.ToString(CultureInfo.InvariantCulture);
        internal static int NewStockSidecars(WorldDatabase db, ushort site) => db.Sidecars.ContainsKey(StockKey(site)) ? 0 : 1;
        internal static ShelfCut ReadStock(WorldDatabase db, ushort site)
        {
            if (!db.Sidecars.TryGetValue(StockKey(site), out var blob)) return default;
            if (blob?.Length != 13) throw Invalid();
            using var reader = new BinaryReader(new MemoryStream(blob, false));
            if (reader.ReadByte() != 1) throw Invalid();
            var stock = new ShelfCut(reader.ReadUInt32(), reader.ReadInt64());
            if (stock.Revision == 0 || stock.Revision > MaximumRevision || stock.ReadyUtcMs <= 0) throw Invalid();
            return stock;
        }

        private static byte[] Encode(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream(160);
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) write(writer);
            return stream.ToArray();
        }

        internal sealed class Facts
        {
            internal readonly ulong Epoch;
            internal readonly ushort Site;
            internal readonly Guid Treasury;
            internal readonly int Currency, Debit, Before;
            internal readonly ShelfCut StockBefore;
            internal readonly long ReadyUtcMs;
            internal readonly ItemRecord Item;

            internal Facts(ulong epoch, ushort site, Guid treasury, int currency, int debit, int before,
                ShelfCut stockBefore, long readyUtcMs, ItemRecord item)
            {
                Epoch = epoch; Site = site; Treasury = treasury; Currency = currency; Debit = debit; Before = before;
                StockBefore = stockBefore; ReadyUtcMs = readyUtcMs; Item = item;
            }

            internal NativeShelfCheckoutWire.Projection Projection =>
                new NativeShelfCheckoutWire.Projection(Site, Item.ItemId, Item.PrefabIndex, Currency, Debit,
                    Before - Debit, StockBefore.Revision + 1, ReadyUtcMs);

            internal byte[] EncodeFacts() => Encode(w =>
            {
                w.Write((byte)1); w.Write(Epoch); w.Write(Site); w.Write(Treasury.ToByteArray());
                w.Write(Currency); w.Write(Debit); w.Write(Before);
                w.Write(StockBefore.Revision); w.Write(StockBefore.ReadyUtcMs); w.Write(ReadyUtcMs);
                WorldDatabase.WriteItem(w, Item, 7);
            });

            internal static Facts Read(BinaryReader reader)
            {
                if (reader.ReadByte() != 1) throw Invalid();
                var facts = new Facts(reader.ReadUInt64(), reader.ReadUInt16(), new Guid(reader.ReadBytes(16)),
                    reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                    new ShelfCut(reader.ReadUInt32(), reader.ReadInt64()), reader.ReadInt64(),
                    WorldDatabase.ReadItem(reader, 7));
                if (reader.BaseStream.Position != reader.BaseStream.Length) throw Invalid();
                return facts;
            }

            internal byte[] EncodeStock() => Encode(w =>
            {
                w.Write((byte)1);
                w.Write(StockBefore.Revision + 1);
                w.Write(ReadyUtcMs);
            });
        }

        internal static Facts MakeFacts(ulong epoch, Guid actor, Guid treasury, uint itemId,
            NativeShelfOffer offer, int before, ShelfCut stock, long utcMs)
        {
            // Purchase creates a sold, loose shore item. The merchant scene identifies
            // the offer; it does not become an item parent or a confirmed scene anchor.
            var item = new ItemRecord
            {
                ItemId = itemId, PrefabIndex = offer.Prefab, IsSold = true,
                Placement = ItemPlacementKind.WorldShore, LocalPos = offer.Anchor, LocalRot = offer.Rotation,
                LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = offer.Anchor, LastConfirmedRot = offer.Rotation,
                Health = offer.Health, Amount = offer.Amount, LastTickUtcMs = utcMs,
            };
            ItemAccessPolicyEngine.SetAccess(item, treasury == Guid.Empty ? ItemAccessMode.Personal : ItemAccessMode.Crew,
                treasury == Guid.Empty ? actor : treasury);
            return new Facts(epoch, offer.Site, treasury, offer.Currency, offer.Debit, before, stock,
                checked(utcMs + CooldownMs), item);
        }

        internal static int[] Validate(WorldDatabase db, Guid playerId, long now, Facts facts)
        {
            if (!IsEnabled(db)) throw Invalid();
            return ValidateEffect(db, playerId, now, facts);
        }

        // Shared invariant gate for the existing pilot and the engine-owned typed reducer.
        // Each writer separately requires its own world-format admission.
        internal static int[] ValidateEffect(WorldDatabase db, Guid playerId, long now, Facts facts)
        {
            var item = facts.Item;
            if (db.WorldEpoch != facts.Epoch || facts.Site == 0 || now <= 0 ||
                now > long.MaxValue - CooldownMs || facts.ReadyUtcMs != now + CooldownMs ||
                facts.StockBefore.Revision >= MaximumRevision || facts.StockBefore.ReadyUtcMs > now ||
                (facts.StockBefore.Revision == 0 ? facts.StockBefore.ReadyUtcMs != 0 : facts.StockBefore.ReadyUtcMs <= 0) ||
                facts.Currency < 0 || facts.Currency > 3 || facts.Debit <= 0 || facts.Before < facts.Debit ||
                playerId == Guid.Empty || !db.Players.TryGetValue(playerId, out var payer) ||
                !ValidBoughtItem(item, payer, facts.Treasury) || item.ItemId < db.NextItemId || db.Items.ContainsKey(item.ItemId) ||
                (NewStockSidecars(db, facts.Site) != 0 && db.Sidecars.Count >= WorldDatabase.MaxInlineSidecarEntries))
                throw Invalid();
            var stock = ReadStock(db, facts.Site);
            if (stock.Revision != facts.StockBefore.Revision || stock.ReadyUtcMs != facts.StockBefore.ReadyUtcMs)
                throw Invalid();
            int[] wallet = payer.Currencies;
            if (facts.Treasury != Guid.Empty)
            {
                if (payer.CrewId != facts.Treasury || !db.Crews.TryGetValue(facts.Treasury, out var crew) ||
                    !crew.MemberPlayerIds.Contains(playerId))
                    throw Invalid();
                wallet = crew.Treasury;
            }
            if (wallet?.Length != 4 || wallet[facts.Currency] != facts.Before) throw Invalid();
            return wallet;
        }

        private static bool ValidBoughtItem(ItemRecord item, PlayerRecord payer, Guid treasury)
        {
            if (item == null || item.PrefabIndex < 0 || item.PrefabIndex >= 390 ||
                item.ItemId == 0 || item.ItemId > int.MaxValue ||
                item.Placement != ItemPlacementKind.WorldShore || item.LastConfirmedKind != SupportAnchorKind.Shore ||
                item.HolderPlayerId != Guid.Empty || item.VesselId != Guid.Empty || item.ParentItemId != 0 ||
                item.LastConfirmedVesselId != Guid.Empty || item.SlotKey != 0 || item.Nailed ||
                item.MissionIndex != -1 || !item.IsSold || item.LifecycleRevision != 1 || item.ItemRevision != 1 ||
                item.NativeSocket != NativeSocketKind.None || item.NativeWall.HasValue ||
                !string.IsNullOrEmpty(item.SceneKey) || !string.IsNullOrEmpty(item.LastConfirmedSceneKey) ||
                !item.LocalPos.Equals(item.LastConfirmedPos) || !item.LocalRot.Equals(item.LastConfirmedRot) ||
                !NativeShelfOffer.ValidPose(item.LocalPos, item.LocalRot) ||
                !NativeShelfOffer.Finite(item.Health) || item.Health < 0f || !NativeShelfOffer.Finite(item.Amount) || item.Amount < 0f ||
                item.ExtraValues?.Length != 5 || item.TombstoneReason != "" || item.DaysInStorage != 0)
                return false;
            foreach (float v in item.ExtraValues)
                if (v != 0f) return false;
            return treasury == Guid.Empty
                ? item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == payer.PlayerId && item.OwnerCrewId == Guid.Empty
                : item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == treasury && item.OwnerPlayerId == Guid.Empty;
        }

        internal static void Apply(WorldDatabase db, Facts facts, int[] wallet, byte[] stock)
        {
            db.Items.Add(facts.Item.ItemId, facts.Item);
            db.Sidecars[StockKey(facts.Site)] = stock;
            wallet[facts.Currency] = facts.Before - facts.Debit;
            if (facts.Item.ItemId >= db.NextItemId) db.NextItemId = facts.Item.ItemId + 1;
        }

        public void ApplyReplay(WalRecord record)
        {
            if (record.OpKind != (ushort)OpKind || record.ClientRequestGuid == Guid.Empty ||
                record.Facts == null || record.Facts.Length > MaximumFactsBytes)
                throw Invalid();
            using var reader = new BinaryReader(new MemoryStream(record.Facts, false), Encoding.UTF8);
            var facts = Facts.Read(reader);
            var db = _tx.Database;
            var wallet = Validate(db, record.PlayerId, record.UtcMs, facts);
            byte[] expected = NativeShelfCheckoutWire.EncodeProjection(facts.Projection);
            if (record.Receipt == null || record.Receipt.Length != expected.Length) throw Invalid();
            for (int i = 0; i < expected.Length; i++)
                if (record.Receipt[i] != expected[i]) throw Invalid();
            Apply(db, facts, wallet, facts.EncodeStock());
        }

        private static InvalidDataException Invalid() => new InvalidDataException("Invalid authoritative native shelf purchase or stock.");
    }
}
