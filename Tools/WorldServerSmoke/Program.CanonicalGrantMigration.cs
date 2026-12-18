using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCanonicalGrantDomain(string root)
    {
        var native = new MissionEntry { GoodPrefabIndex = 11, GoodCount = 1, TotalPrice = 80,
            Distance = 35f, InsuranceLevel = 0.5f };
        Assert(EconomyEngine.ValidCanonicalOffer(native) &&
            EconomyEngine.TryPreparedFreightRewardInputs(native, out int unit, out float rep) && unit == 80 && rep == 105f,
            "offer and settlement agree on a native contract");
        var bounds = native; bounds.Distance = -1;
        Assert(!EconomyEngine.ValidCanonicalOffer(bounds), "negative distance has no delivery representation");
        bounds = native; bounds.TotalPrice = -1;
        Assert(!EconomyEngine.ValidCanonicalOffer(bounds), "negative native unit price is not representable");
        bounds = native; bounds.InsuranceLevel = -1;
        Assert(!EconomyEngine.ValidCanonicalOffer(bounds), "negative insurance cannot issue new freight");
        bounds = native; bounds.Distance = int.MaxValue;
        Assert(!EconomyEngine.ValidCanonicalOffer(bounds), "native delivery reputation must fit");
        bounds = native; bounds.TotalPrice = int.MaxValue;
        Assert(!EconomyEngine.ValidCanonicalOffer(bounds), "unit price must survive the native float conversion");

        var warehouse = VanillaWarehouse102.Create().Ports[0];
        Assert(warehouse.ByPrefab.Count == 62 && warehouse.ByPrefab.Values.All(g =>
            VanillaWarehouse102.TryFreightScalars(g.Prefab, out float a, out float h) && a == g.Amount && h == g.Health) &&
            VanillaWarehouse102.TryFreightScalars(221, out float mailAmount, out float mailHealth) &&
            mailAmount == 0f && mailHealth == 0f && !VanillaWarehouse102.TryFreightScalars(215, out _, out _),
            "all 63 native Good prefabs, including the zero-value mail package, have surveyed defaults");

        var cfg = new ServerConfig { WorldId = "historical-canonical-mission", Port = 0, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var actor = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Legacy sailor", "");
        var historic = native;
        historic.InsuranceLevel = -1f; // Legal in legacy tag 19, now refused for NEW offers only.
        const uint item = 32145;
        var old = new WalRecord { OpKind = (ushort)WalOpKind.MissionAccept,
            OperationId = host.Database.LastOperationId + 1, PlayerId = actor.PlayerId,
            ClientRequestGuid = Guid.NewGuid(), UtcMs = 1000 };
        using (var stream = new MemoryStream())
        {
            using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            w.Write((byte)19); w.Write(actor.CrewId.ToByteArray()); w.Write(123u); w.Write(Guid.NewGuid().ToByteArray());
            WorldDatabase.WriteSavedMission(w, historic); w.Write(1); w.Write(item);
            WorldDatabase.WriteItem(w, new ItemRecord { ItemId = item, PrefabIndex = historic.GoodPrefabIndex,
                MissionIndex = 0, Placement = ItemPlacementKind.WorldShore, LocalRot = Quaternion.identity,
                AccessMode = ItemAccessMode.Personal, OwnerPlayerId = actor.PlayerId, Amount = 1f, Health = 100f }, 7);
            w.Flush(); old.Facts = stream.ToArray();
        }
        host.Economy.ApplyWalReplay(old);
        Assert(host.Database.Crews[actor.CrewId].SavedMissions.Single().InsuranceLevel == -1f &&
            host.Database.Items[item].Amount == 1f && host.Database.Items[item].Health == 100f &&
            actor.CanonicalAcceptRevision == 123u, "old tag-19 cargo replays exactly, without repair or new issuance rules");
    }

    private static void TestCanonicalCrewBoardRace(string root)
    {
        const HelloExtClientFeatures native = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo |
            HelloExtClientFeatures.CanonicalMissionAcceptV1;
        var cfg = new ServerConfig { WorldId = "canonical-crew-board", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "native board at home port");
        var dock = new Vector3(port.X, 2f, port.Z);
        PlayerRecord OpenBoard(uint sid, string name)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            player.SupportKind = SupportAnchorKind.Shore; player.SupportPos = dock;
            uint netId = AuthenticateModClient(host, tx, sid, id, name, null, out _, gameVersion: "1.0.4", coreFeatures: native);
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = dock, Rot = Quaternion.identity });
            return player;
        }
        var first = OpenBoard(171, "First sailor");
        var second = OpenBoard(172, "Second sailor");
        var unrelated = OpenBoard(173, "Other crew");
        host.Tick(host.ClockMs + 4000L);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(first.PlayerId, "Freighters", false, now, out string why), why);
        Assert(host.Economy.JoinCrew(second.PlayerId, first.CrewId, now, out why), why);
        uint boardRevision = host.Database.DomainRevision;
        OperationReceiptMsg Click(uint sid, PlayerRecord actor, byte destination, int count)
        {
            var req = new CanonicalMissionAcceptRequest { RequestId = Guid.NewGuid(), WorldEpoch = host.Database.WorldEpoch,
                CrewId = actor.CrewId, JournalRevision = boardRevision, DockPosition = dock, DockRotation = Quaternion.identity,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = destination, GoodPrefabIndex = 6,
                    GoodCount = count, TotalPrice = 10 * count, DueDay = 9, Distance = 40f, InsuranceLevel = 1f } };
            SendModWireMsg(host, sid, req.Pack());
            var envelope = tx.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Last(x => x.SubType == (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1);
            Assert(CanonicalMissionAcceptRequest.TryReadReceipt(envelope, out var receipt) &&
                receipt.ClientRequestGuid == req.RequestId, "the current board click received a typed reply");
            return receipt;
        }
        Assert(Click(171, first, 31, 3).Status == (byte)OperationReceiptStatus.Applied, "first click wins its normal crew route");
        ulong settled = host.Database.LastOperationId;
        int settledItems = host.Database.Items.Count;
        Assert(Click(172, second, 31, 2).Status == (byte)OperationReceiptStatus.Conflict &&
            host.Database.LastOperationId == settled && host.Database.Items.Count == settledItems &&
            host.Database.Crews[first.CrewId].SavedMissions.Count == 1, "two distinct requests from the same crew's open boards cannot duplicate a route");
        Assert(Click(173, unrelated, 31, 2).Status == (byte)OperationReceiptStatus.Applied &&
            host.Database.Items.Count == settledItems + 2, "another crew has its own independent route");
        Assert(Click(172, second, 1, 1).Status == (byte)OperationReceiptStatus.Applied &&
            host.Database.Items.Count == settledItems + 3, "same crew can still take the same cargo to another port");
    }

    private static void TestPrivateFreightProfileMigration(string root)
    {
        string dir = Path.Combine(root, "legacy-mission-private-profile");
        var cfg = new ServerConfig { WorldId = "legacy-mission-private-profile", Port = 0, UseRealStarterWorld = false };
        Guid actor = Guid.NewGuid(), other = Guid.NewGuid();
        var book = new PreparedMissionBook();
        book.Append(new PreparedMissionBook.Receipt { Operation = 1, Day = 2, Prefab = 11, Region = 0,
            Expected = 8, Actual = 7, Count = 1, Destination = "Old Ankh Town" });
        var history = book.Encode();
        // Historical PRO5 generation, four independent sidecars, written to disk.
        using (var host = new WorldServerHost(dir, new NullTransport(), cfg))
        {
            host.Database.GetOrCreatePlayer(actor, "Sailor", "");
            host.Database.GetOrCreatePlayer(other, "Crewmate", "");
            host.Database.Sidecars["mission-accept-fence:v1:" + actor.ToString("N")] = BitConverter.GetBytes(uint.MaxValue);
            host.Database.Sidecars["mission-accept-fence:v1:" + other.ToString("N")] = BitConverter.GetBytes(0u);
            host.Database.Sidecars["mission-history:v1:" + actor.ToString("N")] = history;
            host.Database.Sidecars["mission-accept-fence:v1:" + Guid.NewGuid().ToString("N")] = BitConverter.GetBytes(6u);
            Assert(BitConverter.ToUInt32(host.Database.SerializeProfiles(null), 0) == 0x50524F35u, "historical PRO5 source");
        }
        using (var host = new WorldServerHost(dir, new NullTransport(), cfg))
        {
            var a = host.Database.Players[actor]; var b = host.Database.Players[other];
            Assert(host.Database.Sidecars.Keys.All(k => !k.StartsWith("mission-")) && a.CanonicalAcceptRevision == uint.MaxValue &&
                b.CanonicalAcceptRevision == 0u && a.PreparedFreightHistory.SequenceEqual(history) && b.PreparedFreightHistory == null,
                "load both sidecar sources, retain exact floors including zero and private history; remove orphan floors");
            var joinBytes = JoinBootstrapCodec.Encode(new JoinBootstrapData { WorldId = cfg.WorldId, Player = a });
            var clean = a.Clone(); clean.CanonicalAcceptRevision = null; clean.PreparedFreightHistory = null;
            Assert(joinBytes.SequenceEqual(JoinBootstrapCodec.Encode(new JoinBootstrapData { WorldId = cfg.WorldId, Player = clean })),
                "private checkpoint extension does not alter the join wire or expose player receipts");
            host.Database.DomainRevision = 1;
            var fresh = new CanonicalMissionAcceptRequest { RequestId = Guid.NewGuid(), WorldEpoch = host.Database.WorldEpoch,
                CrewId = a.CrewId, JournalRevision = 0u, DockPosition = Vector3.zero, DockRotation = Quaternion.identity,
                Offer = new MissionEntry { GoodPrefabIndex = 6, GoodCount = 1 } };
            Assert(host.Economy.AcceptCanonicalMission(actor, fresh, 1000, out var granted).Status ==
                (byte)OperationReceiptStatus.Applied && granted.Length == 1, "post-wrap revision follows uint.MaxValue");
            var clone = host.Database.CloneSnapshot();
            Assert(clone.Players[actor].PreparedFreightHistory != a.PreparedFreightHistory &&
                clone.Players[actor].PreparedFreightHistory.SequenceEqual(a.PreparedFreightHistory), "checkpoint owns a stable copy");
            // More accepted sailors than the sidecar cap; normal new actor activity adds no sidecar keys.
            for (int i = 0; i < 4100; i++)
            {
                var player = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Sailor", "");
                player.CanonicalAcceptRevision = 12;
            }
            Assert(host.Database.Sidecars.Count < 32, "profile count is independent of checkpoint sidecar count");
        }
        using (var host = new WorldServerHost(dir, new NullTransport(), cfg))
        {
            Assert(host.Database.Players.Count >= 4102 && host.Database.Players[actor].CanonicalAcceptRevision == 2u &&
                host.Database.Players[other].CanonicalAcceptRevision == 0u &&
                host.Database.Players[actor].PreparedFreightHistory.SequenceEqual(history) &&
                BitConverter.ToUInt32(host.Database.SerializeProfiles(null), 0) == 0x50524F36u,
                "new checkpoint retains more than 4096 actor floors and named historic receipts");
            host.Economy.CommitAdminPlayerPurge(Guid.NewGuid().ToString("N"), "smoke", 2000, actor, null, null, null);
            Assert(!host.Database.Players.ContainsKey(actor) && host.Database.Players[other].CanonicalAcceptRevision == 0u &&
                PreparedMissionBook.Decode(host.Economy.PreparedHistoryFor(actor)).LastOperation == 0,
                "purge deletes the actor's private freight state only");
        }
    }
}
