using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // One staged domain: a surveyed vanilla bound freight crate handed in at
    // Gold Rock, credited to its existing shared treasury. No ordinary sales,
    // postal/modded contracts, personal split, or second gameplay route.
    internal static class AtomicBoundMissionDelivery
    {
        internal const ushort Kind = 2;
        internal const int DestinationPort = AtomicBoundMissionPresentation.DestinationPort;
        internal const string DestinationName = AtomicBoundMissionPresentation.Destination;
        private const byte Version = 1;

        // Only the host creates this after resolving the current physical route.
        internal sealed class Witness
        {
            internal readonly Guid Crew, Freight;
            internal readonly uint Item, Lifecycle, ItemRevision;
            internal readonly int OriginPort, OriginRegion;
            internal readonly bool NoDeadline;

            internal Witness(Guid crew, Guid freight, uint item, uint lifecycle, uint itemRevision,
                int originPort, int originRegion, bool noDeadline)
            {
                Crew = crew; Freight = freight; Item = item; Lifecycle = lifecycle; ItemRevision = itemRevision;
                OriginPort = originPort; OriginRegion = originRegion; NoDeadline = noDeadline;
            }
        }

        internal static byte[] Request(Guid freight, uint item) => Encode(w =>
        {
            w.Write(freight.ToByteArray());
            w.Write(item);
        });

        internal static bool TryRequest(byte[] bytes, out Guid freight, out uint item)
        {
            freight = Guid.Empty;
            item = 0;
            if (bytes == null || bytes.Length != 21 || bytes[0] != Version) return false;
            using var r = new BinaryReader(new MemoryStream(bytes, false));
            r.ReadByte();
            freight = new Guid(r.ReadBytes(16));
            item = r.ReadUInt32();
            return freight != Guid.Empty && item > 0 && item <= int.MaxValue;
        }

        internal sealed class Terms
        {
            internal Guid Crew;
            internal uint Lifecycle, ItemRevision;
            internal MissionEntry Prior;
            internal int Day, OriginRegion, TreasuryBefore;
            internal bool NoDeadline;
            internal byte[] Encode()
            {
                Reward(out int nominal, out int net, out int reputation);
                return AtomicBoundMissionDelivery.Encode(w =>
                {
                    w.Write(Crew.ToByteArray());
                    w.Write(Lifecycle);
                    w.Write(ItemRevision);
                    WorldDatabase.WriteSavedMission(w, Prior);
                    w.Write(Day); w.Write(NoDeadline); w.Write(OriginRegion); w.Write(TreasuryBefore);
                    // The client may display these pinned values without redoing the economy.
                    w.Write((byte)0); w.Write(nominal); w.Write(net); w.Write(reputation);
                });
            }

            internal static Terms Read(byte[] bytes)
            {
                if (bytes == null || bytes.Length == 0 || bytes.Length > 256) throw Bad();
                try
                {
                    using var r = new BinaryReader(new MemoryStream(bytes, false));
                    if (r.ReadByte() != Version) throw Bad();
                    var t = new Terms
                    {
                        Crew = new Guid(r.ReadBytes(16)), Lifecycle = r.ReadUInt32(), ItemRevision = r.ReadUInt32(),
                        Prior = WorldDatabase.ReadSavedMission(r),
                        Day = r.ReadInt32(), NoDeadline = r.ReadBoolean(), OriginRegion = r.ReadInt32(),
                        TreasuryBefore = r.ReadInt32(),
                    };
                    if (t.Crew == Guid.Empty || t.Lifecycle == 0 || t.Lifecycle == uint.MaxValue || t.ItemRevision == 0 ||
                        !ValidMission(t.Prior) || t.Day < 1 ||
                        t.OriginRegion < -1 || t.OriginRegion > 3 || t.OriginRegion == 0 || t.TreasuryBefore < 0 ||
                        !AtomicIntentCodec.Same(t.Encode(), bytes))
                        throw Bad();
                    return t;
                }
                catch (Exception ex) when (ex is EndOfStreamException || ex is ArgumentException || ex is FormatException)
                {
                    throw Bad();
                }
            }

            internal void Reward(out int faceValue, out int amount, out int rep)
            {
                if (!EconomyEngine.TryPreparedFreightRewardInputs(Prior, out faceValue, out float baseRep)) throw Bad();
                EconomyEngine.CalculatePreparedFreightRewardV1(faceValue, baseRep, NoDeadline ? 0 : Late(Day, Prior.DueDay), out amount, out rep);
            }
        }

        internal static int Late(int day, int due) => (int)Math.Max(0L, Math.Min(10L, (long)day - due));

        internal static bool ValidMission(MissionEntry mission)
        {
            if (mission.DestinationPort != DestinationPort || mission.OriginPort <= 0 ||
                mission.MissionIndex >= CrewMissionStateMsg.MaxMissions || mission.DeliveredGoods < 0 ||
                mission.DeliveredGoods >= mission.GoodCount || mission.DueDay < 0) return false;
            mission.DeliveredGoods = 0;
            return EconomyEngine.ValidCanonicalOffer(mission);
        }

        internal static AtomicCommitPlan Plan(Guid freight, uint item, Terms terms)
        {
            terms.Reward(out int _, out int amount, out int rep);
            if (terms.TreasuryBefore > int.MaxValue - amount) return null;
            var result = Encode(w =>
            {
                w.Write(freight.ToByteArray()); w.Write(item); w.Write(terms.Prior.MissionIndex);
                w.Write(terms.Prior.DeliveredGoods + 1); w.Write(terms.Prior.GoodCount);
                w.Write((byte)0); w.Write(amount); w.Write(rep);
            });
            var facts = Encode(w =>
            {
                w.Write(item); w.Write(terms.Lifecycle + 1);
                w.Write(terms.TreasuryBefore + amount);
            });
            return new AtomicCommitPlan(facts, result);
        }

        private static byte[] Encode(Action<BinaryWriter> payload)
        {
            using var s = new MemoryStream();
            using (var w = new BinaryWriter(s))
            {
                w.Write(Version);
                payload(w);
                return s.ToArray();
            }
        }

        internal static InvalidDataException Bad() => new InvalidDataException("Invalid bound mission delivery facts.");
    }

    public sealed partial class EconomyEngine
    {

        internal byte[] QuoteAtomicBoundMission(AtomicIntentKey key, byte[] request, AtomicBoundMissionDelivery.Witness witness)
        {
            if (witness == null || !AtomicBoundMissionDelivery.TryRequest(request, out var freight, out var id) ||
                id != witness.Item || freight != witness.Freight || !key.Valid || key.WorldEpoch != _db.WorldEpoch ||
                !Guid.TryParse(_db.WorldId, out var world) || world != key.WorldId ||
                (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 ||
                key.Lineage != AtomicIntentWal.ReadLineage(_db) || _db.GameDay < 1 ||
                !_db.Players.TryGetValue(key.Actor, out var actor) || actor.CrewId != witness.Crew ||
                !_db.Items.TryGetValue(id, out var item) || item.Placement != ItemPlacementKind.WorldShore ||
                item.LifecycleRevision != witness.Lifecycle || item.LifecycleRevision == 0 || item.LifecycleRevision == uint.MaxValue ||
                item.ItemRevision != witness.ItemRevision || item.ItemRevision == 0 || item.HolderPlayerId != Guid.Empty ||
                item.ParentItemId != 0 || item.VesselId != Guid.Empty || item.Nailed || !string.IsNullOrEmpty(item.SceneKey))
                return null;

            var wallet = ResolveActiveWallet(actor, out var crew);
            if (crew == null || crew.CrewId != witness.Crew || wallet?.Length != 4 || wallet[0] < 0 ||
                !crew.MemberPlayerIds.Contains(key.Actor) || !TryBoundCargo(_db, actor, crew, item, freight, out var prior) ||
                prior.OriginPort != witness.OriginPort || witness.OriginRegion < 0 || witness.OriginRegion > 3)
                return null;

            var t = new AtomicBoundMissionDelivery.Terms
            {
                Crew = crew.CrewId, Lifecycle = item.LifecycleRevision, ItemRevision = item.ItemRevision, Prior = prior,
                Day = _db.GameDay, OriginRegion = witness.OriginRegion == 0 ? -1 : witness.OriginRegion,
                NoDeadline = witness.NoDeadline,
                TreasuryBefore = wallet[0]
            };
            return AtomicBoundMissionDelivery.Plan(freight, id, t) == null ? null : t.Encode();
        }

        internal AtomicCommitPlan PlanAtomicBoundMission(AtomicIntentKey key, byte[] request, byte[] issued,
            AtomicBoundMissionDelivery.Witness witness)
        {
            var current = QuoteAtomicBoundMission(key, request, witness);
            if (current == null || !AtomicIntentCodec.Same(current, issued) ||
                !AtomicBoundMissionDelivery.TryRequest(request, out var freight, out var item)) return null;
            return AtomicBoundMissionDelivery.Plan(freight, item, AtomicBoundMissionDelivery.Terms.Read(current));
        }

        private static bool TryBoundCargo(WorldDatabase db, PlayerRecord actor, CrewRecord crew, ItemRecord item,
            Guid exactFreight, out MissionEntry prior)
        {
            prior = default;
            if (item.MissionIndex < 0 || item.AccessMode == ItemAccessMode.Public) return false;
            int index = crew.SavedMissions.FindIndex(m => m.MissionIndex == item.MissionIndex);
            if (index < 0 || crew.SavedMissions.Count > CrewMissionStateMsg.MaxMissions ||
                crew.SavedMissions.FindLastIndex(m => m.MissionIndex == item.MissionIndex) != index) return false;
            prior = crew.SavedMissions[index];
            var bound = ReadFreight(db, crew.CrewId, item.MissionIndex);
            return AtomicBoundMissionDelivery.ValidMission(prior) && bound != null && bound.Id == exactFreight &&
                ItemAccessPolicyEngine.CanDeliverCargo(db, actor, item, prior.GoodPrefabIndex, AtomicBoundMissionDelivery.DestinationPort);
        }

        internal sealed class AtomicBoundMissionDeliveryReducer : IAtomicDomainReducer
        {
            public ushort Kind => AtomicBoundMissionDelivery.Kind;

            public void ValidateOpen(AtomicIntentKey key, byte[] request, byte[] terms)
            {
                if (!key.Valid || !AtomicBoundMissionDelivery.TryRequest(request, out var freight, out var item) ||
                    AtomicBoundMissionDelivery.Plan(freight, item, AtomicBoundMissionDelivery.Terms.Read(terms)) == null)
                    throw AtomicBoundMissionDelivery.Bad();
            }

            private static void Resolve(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request,
                byte[] terms, byte[] facts, byte[] result, out CrewRecord crew, out PlayerRecord actor,
                out PreparedDelivery delivery, out int treasuryAfter, out byte[] history)
            {
                if (!key.Valid || op == 0 || utc <= 0 || !AtomicBoundMissionDelivery.TryRequest(request, out var freight, out var id))
                    throw AtomicBoundMissionDelivery.Bad();
                var t = AtomicBoundMissionDelivery.Terms.Read(terms);
                var expected = AtomicBoundMissionDelivery.Plan(freight, id, t);
                // Replay may start with an older lifecycle than the one the live
                // witness observed, but must never overwrite a newer durable one.
                // Do not re-observe pose, item revision, route, market or clock.
                if (expected == null || !AtomicIntentCodec.Same(expected.Facts, facts) || !AtomicIntentCodec.Same(expected.Result, result) ||
                    !db.Crews.TryGetValue(t.Crew, out crew) || crew.Treasury?.Length != 4 || crew.Treasury[0] != t.TreasuryBefore ||
                    !db.Players.TryGetValue(key.Actor, out actor) || actor.CrewId != t.Crew || !crew.MemberPlayerIds.Contains(key.Actor) ||
                    !db.Items.TryGetValue(id, out var item) || item.LifecycleRevision > t.Lifecycle ||
                    !TryBoundCargo(db, actor, crew, item, freight, out var prior) ||
                    !prior.Equals(t.Prior)) throw AtomicBoundMissionDelivery.Bad();

                t.Reward(out int nominal, out int amount, out int rep);
                var journal = new List<MissionEntry>(crew.SavedMissions);
                int slot = journal.IndexOf(prior);
                var next = prior;
                next.DeliveredGoods++;
                if (next.DeliveredGoods == next.GoodCount) journal.RemoveAt(slot);
                else journal[slot] = next;
                delivery = new PreparedDelivery
                {
                    Crew = t.Crew, Item = id, Lifecycle = t.Lifecycle, Before = prior, Journal = journal.ToArray(),
                    Origin = t.OriginRegion, Destination = 0, Reputation = rep,
                    HistoryDay = t.Day, HistoryDestination = AtomicBoundMissionDelivery.DestinationName
                };
                treasuryAfter = checked(t.TreasuryBefore + amount);
                // Native float rounding can put the actual payment above a large
                // integer nominal; the current treasury path records zero withholding then.
                history = PreparedHistoryWithReceipt(actor.PreparedFreightHistory, op, delivery, 0, amount, Math.Max(nominal, amount));
            }

            public void Validate(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request,
                byte[] terms, byte[] facts, byte[] result)
            {
                Resolve(db, key, op, utc, request, terms, facts, result, out _, out _, out _, out _, out _);
            }

            public void Apply(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request,
                byte[] terms, byte[] facts, byte[] result)
            {
                Resolve(db, key, op, utc, request, terms, facts, result, out var crew, out var actor,
                    out var delivery, out var treasuryAfter, out var history);
                ApplyPreparedDelivery(db, delivery);
                crew.Treasury[0] = treasuryAfter;
                actor.PreparedFreightHistory = history;
            }
        }
    }
}
