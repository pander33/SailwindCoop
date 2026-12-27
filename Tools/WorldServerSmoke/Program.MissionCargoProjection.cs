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
