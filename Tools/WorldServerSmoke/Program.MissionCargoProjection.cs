using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestExactMissionCargoProjection()
    {
        const uint own = 8404, foreign = 8405, replacement = 8406;
        Guid crew = Guid.NewGuid(), generation = Guid.NewGuid();
        var wire = new CrewMissionStateMsg
        {
            CrewId = crew, Revision = 14,
            FreightIds = new[] { Guid.Empty, generation, Guid.Empty, Guid.Empty, Guid.Empty },
            FreightCargoItemIds = new uint[5][], ReputationGeneration = 11, AbsoluteReputation = new[] { 10, 11, 12, 13 },
        };
        wire.FreightCargoItemIds[1] = new[] { own };
        byte[] Payload()
        {
            var writer = new NetDataWriter();
            wire.Serialize(writer);
            return writer.CopyData();
        }

        var bytes = Payload();
        var copy = new CrewMissionStateMsg();
        copy.Deserialize(new NetDataReader(bytes));
        Assert(copy.CrewId == crew && copy.FreightIds[1] == generation &&
            copy.FreightCargoItemIds[1].Single() == own && copy.ReputationGeneration == 11 &&
            copy.AbsoluteReputation[3] == 13, "exact membership fits a real journal/reputation round trip");
        try
        {
            copy.Deserialize(new NetDataReader(bytes.Take(bytes.Length - 1).ToArray()));
            throw new Exception("accepted a truncated freight projection");
        }
        catch (InvalidDataException) { }
        wire.FreightCargoItemIds[1] = new[] { own, own };
        try
        {
            Payload();
            throw new Exception("accepted duplicate membership");
        }
        catch (InvalidDataException) { }

        wire.FreightCargoItemIds = null;
        copy.Deserialize(new NetDataReader(Payload()));
        Assert(copy.FreightCargoItemIds == null && copy.FreightIds[1] == generation &&
            copy.ReputationGeneration == 11, "old journal body retains its original layout");
        var projection = new MissionCargoProjection();
        var first = wire.FreightIds;
        var items = new uint[5][];
        items[1] = new[] { own };
        projection.Update(new Guid[5], first, items);
        int Slot(uint id, bool known, int saved, bool local, bool sameCrew = false, int advertised = 1)
            => projection.ResolveSlot((int)id, advertised, known, saved, local, sameCrew, first);
        Assert(Slot(own, true, 1, true) == 1, "own reconciled item appears for its journal");
        Assert(Slot(own, false, 1, false, true) == -1 && Slot(own, true, -1, true, true) == -1,
            "neither unknown nor explicitly ordinary cargo uses a prefab or wire slot");
        Assert(Slot(foreign, true, 1, false) == -1 && Slot(foreign, true, 1, true) == -1,
            "foreign or same-product wrong instance id cannot become attached");
        projection.Update(first, first, null);
        Assert(Slot(own, true, 1, true) == 1, "a duplicate journal without the optional tail does not erase confirmed metadata");

        var previous = first;
        first = (Guid[])previous.Clone();
        first[1] = Guid.NewGuid();
        projection.Update(previous, first, null);
        Assert(Slot(own, true, 1, true) == -1, "a replacement generation never inherits cached membership");
        items = new uint[5][];
        items[1] = new[] { replacement };
        projection.Update(first, first, items);
        Assert(Slot(own, true, 1, true) == -1 && Slot(replacement, true, 1, true) == 1,
            "only the new generation's crate can use the recycled slot");
        projection.Clear();
        Assert(Slot(own, true, 1, true) == 1 && Slot(own, false, 1, false, false) == -1 &&
            Slot(own, true, -1, true, true) == -1, "older server keeps its explicit ownership path without guesses");
    }

    private static void TestSaltMissionCargoPresentation()
    {
        const int own = 8404, foreign = 8405, replacement = 8406, salt = 233;
        Guid generation = Guid.NewGuid();
        var versions = new[] { Guid.Empty, generation, Guid.Empty, Guid.Empty, Guid.Empty };
        var projection = new MissionCargoProjection();
        var accepted = new MissionEntry { MissionIndex = 1, GoodPrefabIndex = salt, GoodCount = 3,
            OriginPort = 0, DestinationPort = 4, DueDay = 8 };
        var journal = new[] { accepted };

        bool Visible(int id, bool known = true, int saved = 1, bool local = true, int slot = 1,
            int prefab = salt, bool canonical = true, bool publicCargo = false) => projection.CanPresentMission(id, prefab, slot, known, saved,
                local, publicCargo, canonical, versions, journal, out _);

        Assert(!Visible(own), "bound canonical cargo must wait for its exact membership");
        var items = new uint[5][];
        items[1] = new[] { (uint)own };
        projection.Update(new Guid[5], versions, items);
        Assert(Visible(own) && projection.CanPresentMission(own, salt, 1, true, 1, true, false, true, versions, journal,
            out var row) && row.DestinationPort == 4 && row.DueDay == 8,
            "a known own instance gets only its current journal route and date");
        Assert(!Visible(own, known: false) && !Visible(own, local: false) && !Visible(own, saved: -1) &&
            !Visible(own, slot: 0) && !Visible(own, prefab: 29) && !Visible(foreign),
            "unknown, other crew, bought, wrong native slot, product or instance never inherits the label");

        projection.Update(versions, versions, null);
        Assert(Visible(own), "a missing optional tail cannot erase valid same-generation membership");
        accepted.DeliveredGoods = 1;
        accepted.DueDay = 9;
        journal[0] = accepted;
        Assert(Visible(own) && projection.CanPresentMission(own, salt, 1, true, 1, true, false, true, versions, journal,
            out var changed) && changed.DueDay == 9, "a partial delivery or date update uses the new journal");
        items = new uint[5][];
        items[1] = Array.Empty<uint>();
        projection.Update(versions, versions, items);
        Assert(!Visible(own), "an item removed from the live freight list immediately loses its label");
        items[1] = new[] { (uint)own };
        projection.Update(versions, versions, items);

        accepted.DeliveredGoods = accepted.GoodCount;
        journal[0] = accepted;
        Assert(!Visible(own), "closed contract stays unlabeled even with an old ownership row");
        journal = Array.Empty<MissionEntry>();
        Assert(!Visible(own), "abandon or removed journal slot stays unlabeled");
        accepted.DeliveredGoods = 0;
        journal = new[] { accepted };
        var old = versions;
        versions = (Guid[])versions.Clone();
        versions[1] = Guid.NewGuid();
        projection.Update(old, versions, null);
        Assert(!Visible(own) && !Visible(replacement), "slot reuse waits for a new generation's proof");
        items = new uint[5][];
        items[1] = new[] { (uint)replacement };
        projection.Update(versions, versions, items);
        Assert(!Visible(own) && Visible(replacement), "same salt type and slot does not admit retired cargo");

        projection.Clear();
        Assert(!Visible(replacement) && Visible(replacement, canonical: false),
            "rejoin drops cached exact membership while old servers keep explicit local ownership");
        versions = new Guid[5];
        Assert(Visible(own) && !Visible(own, known: false),
            "explicit positively attributed unbound legacy cargo still uses its actual current journal");
        // T10 carryover can retain a mission index while discarding its owner.
        // Another crew may occupy the same numeric slot with the same prefab.
        Assert(!Visible(own, publicCargo: true) && !Visible(own, publicCargo: true, canonical: false),
            "ownerless Public cargo has no claim on either crew's unbound journal");
        accepted.DestinationPort = 21;
        journal[0] = accepted;
        Assert(!Visible(own, publicCargo: true) && Visible(own),
            "two crews with the same unbound slot cannot borrow a route from public cargo");
        versions[1] = Guid.NewGuid();
        Assert(!Visible(own, publicCargo: true), "canonical generation alone is insufficient without exact item proof");
        items = new uint[5][];
        items[1] = new[] { (uint)replacement };
        projection.Update(new Guid[5], versions, items);
        Assert(!Visible(own, publicCargo: true) && Visible(replacement, publicCargo: true) &&
            !Visible(replacement, publicCargo: true, canonical: false),
            "Public cargo needs the actual current canonical ID, not a local unbound slot or legacy hint");
    }

    private static void TestClosedLegacyMissionCargo(string root)
    {
        foreach (byte postalKind in new byte[] { 0, 5 }) CheckClosedLegacyMissionCargo(root, postalKind);
    }

    private static void CheckClosedLegacyMissionCargo(string root, byte postalKind)
    {
        var config = new ServerConfig { WorldId = "mission-legacy-fence-" + postalKind, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        string dir = Path.Combine(root, config.WorldId);
        Guid actor = Guid.NewGuid(), other = Guid.NewGuid(), crew;
        const uint oldId = 88001, otherId = 88002, unproven = 88003, fresh = 88004, anotherGood = 88005;
        const int prefab = 55;
        var position = WorldServerHost.GoldRockHandInCenter;
        var mission = new MissionEntry { MissionIndex = 2, OriginPort = 9, DestinationPort = 0,
            GoodPrefabIndex = prefab, GoodCount = 1, TotalPrice = 37, DueDay = 7, PostalKind = postalKind };
        ItemRecord Crate(uint id, Guid owner, int product = prefab) => new ItemRecord
        {
            ItemId = id, Placement = ItemPlacementKind.WorldShore, PrefabIndex = product,
            MissionIndex = mission.MissionIndex, LocalPos = position, LocalRot = Quaternion.identity, Amount = 1f,
            AccessMode = owner == Guid.Empty ? ItemAccessMode.Public : ItemAccessMode.Personal, OwnerPlayerId = owner,
        };
        var host = new WorldServerHost(dir, new ModApiSmokeTransport(), config);
        try
        {
            var player = host.Database.GetOrCreatePlayer(actor, "Owner", "");
            host.Database.GetOrCreatePlayer(other, "Other", "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = position;
            crew = player.CrewId;
            host.Database.Items[oldId] = Crate(oldId, actor);
            host.Database.Items[otherId] = Crate(otherId, other);
            host.Database.Items[unproven] = Crate(unproven, Guid.Empty);
            host.Database.Items[anotherGood] = Crate(anotherGood, actor, prefab + 1);
            host.Economy.SyncCrewMissions(actor, crew, new[] { mission }, host.ClockMs);
            Assert(host.Economy.CanDeliverCargo(player, host.Database.Items[oldId], prefab, 0), "initial legacy cargo remains usable");
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            host.Economy.SyncCrewMissions(actor, crew, Array.Empty<MissionEntry>(), host.ClockMs);
            host.Economy.SyncCrewMissions(actor, crew, new[] { mission }, host.ClockMs);
            Assert(host.Database.Items[oldId].Placement == ItemPlacementKind.WorldShore &&
                host.Database.Items[oldId].LocalPos == position &&
                host.Database.Items[oldId].MissionIndex == mission.MissionIndex,
                "cancel fences old attribution, with no silent move or change of the saved item");
        }
        finally { host.SimulateCrashDispose(); }

        using var restored = new WorldServerHost(dir, new ModApiSmokeTransport(), config);
        var db = restored.Database;
        var ownerRow = db.Players[actor];
        db.Items[fresh] = Crate(fresh, actor);
        Assert(db.Crews[crew].SavedMissions.Single().Equals(mission) &&
            !restored.Economy.CanDeliverCargo(ownerRow, db.Items[oldId], prefab, 0) &&
            restored.Economy.CanDeliverCargo(ownerRow, db.Items[fresh], prefab, 0) &&
            !ItemAccessPolicyEngine.CanSellCargo(db, ItemOwnershipPolicy.Open, ownerRow, db.Items[oldId]),
            "crash replays explicit closure without paying out or releasing the old crate on slot reuse");
        Assert(!LegacyMissionCargoFence.Contains(db, otherId) && !LegacyMissionCargoFence.Contains(db, unproven) &&
            !LegacyMissionCargoFence.Contains(db, anotherGood), "no inferred closures for another crew, product or unidentified owner");
        var join = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(actor, db.ServerTick));
        Assert(join.Items.Single(i => i.ItemId == oldId).MissionIndex == LegacyMissionCargoFence.DetachedProjection &&
            join.Items.Single(i => i.ItemId == fresh).MissionIndex == mission.MissionIndex,
            "join projects detached and current cargo without changing worn or positioned objects");
        var export = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(actor, db.ServerTick, fullWorldExport: true));
        var exportedOld = export.Items.Single(i => i.ItemId == oldId);
        Assert(exportedOld.MissionIndex == LegacyMissionCargoFence.DetachedProjection &&
            exportedOld.LocalPos == position && exportedOld.Placement == ItemPlacementKind.WorldShore &&
            exportedOld.OwnerPlayerId == actor && export.Items.Single(i => i.ItemId == fresh).MissionIndex == mission.MissionIndex &&
            db.Items[oldId].MissionIndex == mission.MissionIndex && db.Items[oldId].LocalPos == position,
            "full vanilla export detaches only the closed identity without moving or editing the underlying cargo");
    }
}
