using System;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAuditDiceLifecycle()
    {
        var dice = new ServerDiceEngine(null, seed: 1);
        Guid owner = Guid.NewGuid(), guest = Guid.NewGuid();
        long now = 100;
        bool Act(Guid player, DiceAction action, uint table)
            => dice.HandleRequest(player, player == owner ? 2u : 3u, "Player", 1,
                new DiceRequestMsg { Action = action, TableId = table, BoatIndex = 1 }, ++now);

        Assert(dice.HandleRequest(owner, 2, "Owner", 1, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = 1 },
            now, out uint id) && id != 0, "Owner gets an allocated table");
        Assert(Act(owner, DiceAction.Join, id) && Act(guest, DiceAction.Join, id), "Both seats join an existing table");
        uint beforeDuplicate = dice.MaxRevision;
        Assert(!Act(owner, DiceAction.Place, id) && !Act(guest, DiceAction.Place, id) && dice.MaxRevision == beforeDuplicate &&
            dice.BuildStateForViewer(id, owner).Players.Length == 2, "Occupied table remains unchanged for both owner and guest");
        Assert(!Act(guest, DiceAction.Place, 0) && dice.MaxRevision == beforeDuplicate &&
            dice.GetBubbleTableIds(1).SequenceEqual(new[] { id }), "A competing placement cannot claim the same hull");
        Assert(!Act(guest, DiceAction.Join, id + 1) && dice.GetBubbleTableIds(1).Length == 1,
            "Join never creates a fresh unknown table");
        Assert(Act(owner, DiceAction.Start, id) && Act(guest, DiceAction.Leave, id), "Leaving a started game cancels it");
        Assert((DicePhase)dice.BuildStateForViewer(id, owner).Phase == DicePhase.Cancelled, "Cancel before disconnect");
        Assert(dice.HandlePlayerDisconnected(guest, ++now).Count == 1 && dice.HandlePlayerDisconnected(guest, ++now).Count == 0,
            "Cancelled game marks a disconnected seat exactly once");
        Assert(Act(owner, DiceAction.Rematch, id) && dice.BuildStateForViewer(id, owner).Players.Length == 1,
            "Rematch retains the owner only");
        Assert(Act(owner, DiceAction.Place, 0), "Owner can move an idle table");
        Assert(dice.GetBubbleTableIds(1).Length == 1 && dice.GetBubbleTableIds(1)[0] != id,
            "Moving a table replaces it with a distinct ID");
        uint revision = dice.MaxRevision;
        Assert(!Act(guest, DiceAction.Join, id) && dice.MaxRevision == revision, "Late join cannot revive a retired table");
        dice.HandlePlayerDisconnected(owner, ++now);
        Assert(dice.AdvanceTables(now, now + 500) == null, "Reconnect grace keeps the table");
        dice.ReassignOwnerBubble(owner, 4, 1);
        Assert(dice.AdvanceTables(now, now + 120000) == null, "Reconnected owner retains the table");
        dice.HandlePlayerDisconnected(owner, ++now);
        var expired = dice.AdvanceTables(now, now + 120000);
        Assert(expired != null && expired.Count == 1 && expired[0].Removed && dice.GetBubbleTableIds(1).Length == 0,
            "Idle table eventually releases its capacity");

        var moving = new ServerDiceEngine(null);
        Assert(moving.HandleRequest(owner, 2, "Owner", 1, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = 0 }, ++now),
            "Hull zero is a valid table location");
        Assert(moving.HandleRequest(guest, 3, "Guest", 2, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = 2 }, ++now, out uint second),
            "Another hull accepts a second table");
        uint beforeMove = moving.MaxRevision;
        Assert(!moving.HandleRequest(guest, 3, "Guest", 2, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = 0 }, ++now) &&
            moving.MaxRevision == beforeMove && moving.BuildStateForViewer(second, guest).BoatIndex == 2,
            "An occupied hull in another bubble cannot displace the guest's old table");

        var fullBubble = new ServerDiceEngine(null);
        for (int i = 0; i < DiceTablePlace.MaxTables; i++)
            Assert(fullBubble.HandleRequest(i == 0 ? owner : Guid.NewGuid(), (uint)i + 2, "Player", 1,
                new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = ushort.MaxValue }, ++now), "Place below the bubble limit");
        Assert(!fullBubble.HandleRequest(guest, 99, "Guest", 1, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = ushort.MaxValue }, ++now),
            "A new owner cannot exceed the bubble limit");
        Assert(fullBubble.HandleRequest(owner, 2, "Owner", 1, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = ushort.MaxValue }, ++now)
            && fullBubble.GetBubbleTableIds(1).Length == DiceTablePlace.MaxTables,
            "An existing owner can move their table at the limit");
    }

    private static void TestAuditModStorage()
    {
        var db = new WorldDatabase();
        var config = new ServerConfig();
        long now = 100;
        var compat = new ServerModCompatCoordinator(db, config, () => now);
        var capture = new CapturingTransport();
        var sender = new ModCompatSenderContext { IsPlaying = true, NetId = 2, SessionId = 10, BubbleId = 1, IsBubbleLeader = true };
        var viewer = new ModCompatSenderContext { IsPlaying = true, NetId = 3, SessionId = 11, BubbleId = 1 };
        var peers = new[] { sender, viewer };
        bool Apply(INetMessage msg) => compat.HandleModMessage(msg, sender, capture, peers);

        var treasure = new KeepsakeStateMsg { Kind = KeepsakeKind.TreasureTaken, ItemInstanceId = 34, X = 1, Y = 2, Z = 3 };
        Assert(Apply(treasure) && Apply(treasure), "Treasure events are idempotent");
        compat.BindDatabase(db, config);
        Assert(Apply(treasure) && capture.Sent.Count(p => p.Msg is KeepsakeStateMsg) == 1,
            "A duplicate treasure is not broadcast, including after reload");

        byte[] image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIW2P4//8/AwAI/AL+KDvA3AAAAABJRU5ErkJggg==");
        byte[] hash = SHA256.HashData(image);
        bool Paint(int id) => Apply(new PaintingStateMsg { InstanceId = id, HasPicture = true, ImageHash = hash, Format = PaintingImageFormat.Png });
        Assert(Paint(10) && Paint(11) && Paint(11), "Two paintings share an image");
        Assert(capture.Sent.Count(p => p.Msg is PaintingImageRequestMsg) == 1, "Request each pending image once");
        Assert(Apply(new PaintingStateMsg { InstanceId = 10, HasPicture = false }), "Remove picture while image is pending");
        Assert(Apply(new PaintingImageChunkMsg { ImageHash = hash, Format = PaintingImageFormat.Png, TotalBytes = image.Length, Data = image }),
            "Complete pending image");
        var promoted = capture.Sent.Select(p => p.Msg).OfType<PaintingStateMsg>().Where(p => p.HasPicture).ToList();
        Assert(promoted.Count == 1 && promoted[0].InstanceId == 11, "Only current pending paintings are promoted");
        hash = SHA256.HashData(new byte[] { 1, 2, 3 });
        Assert(Paint(12), "Request another image");
        compat.OnPeerDisconnected(sender.NetId, capture, new[] { viewer });
        Assert(compat.HandleModMessage(new PaintingStateMsg { InstanceId = 12, HasPicture = true, ImageHash = hash },
            viewer, capture, new[] { viewer }), "A new peer can announce the same image");
        Assert(capture.Sent.Count(p => p.Msg is PaintingImageRequestMsg && p.SessionId == viewer.SessionId) == 1,
            "Disconnect releases the pending image request");

        // Test a shared picture with an unavailable original source, using simulated monotonic time.
        compat = new ServerModCompatCoordinator(new WorldDatabase(), config, () => now);
        capture.Sent.Clear();
        hash = SHA256.HashData(image);
        void Sweep() => compat.OnActiveBubblesChanged(new[] { 1u }, null, capture, peers);
        int RequestsTo(uint sessionId) => capture.Sent.Count(p => p.Msg is PaintingImageRequestMsg && p.SessionId == sessionId);
        Assert(Paint(10), "First peer announces the image");
        Assert(RequestsTo(sender.SessionId) == 1, "Request is initially sent once");
        now += 15;
        Sweep();
        now += 15;
        Sweep();
        now += 15;
        Sweep();
        Assert(RequestsTo(sender.SessionId) == 3, "A stalled source has a fixed retry budget");
        Assert(compat.HandleModMessage(new PaintingStateMsg { InstanceId = 11, HasPicture = true, ImageHash = hash },
            viewer, capture, peers), "A second peer announces a painting with the same image");
        Sweep();
        Assert(RequestsTo(sender.SessionId) == 3 && RequestsTo(viewer.SessionId) == 1, "Try the later source after the first is exhausted");
        now += 1;
        Sweep();
        Assert(RequestsTo(viewer.SessionId) == 1, "Do not duplicate an in-flight request");
        Assert(compat.HandleModMessage(new PaintingImageChunkMsg { ImageHash = hash, Format = PaintingImageFormat.Png,
            TotalBytes = image.Length, Data = image }, viewer, capture, peers), "The alternate source completes the image");
        Assert(capture.Sent.Count(p => p.Msg is PaintingStateMsg state && state.HasPicture) == 2,
            "Both waiting paintings are promoted after failover");

        // A live alternative takes the next turn rather than waiting through all retries.
        compat = new ServerModCompatCoordinator(new WorldDatabase(), config, () => now);
        capture.Sent.Clear();
        Assert(Paint(10), "Seed another shared image session");
        Assert(compat.HandleModMessage(new PaintingStateMsg { InstanceId = 11, HasPicture = true, ImageHash = hash },
            viewer, capture, peers), "Declare alternate source while first attempt is in flight");
        Assert(RequestsTo(viewer.SessionId) == 0, "Allow only one source in flight per image");
        now += 15;
        Sweep();
        Assert(RequestsTo(sender.SessionId) == 1 && RequestsTo(viewer.SessionId) == 1, "Retry rotates to the untried source");

        // Sold/tombstoned paintings are rejected, pruned from baselines and saves, and pending transfers are canceled.
        var tombDb = new WorldDatabase();
        tombDb.Items[20] = new ItemRecord { ItemId = 20, PrefabIndex = 100, Placement = ItemPlacementKind.VesselDeck };
        tombDb.Items[21] = new ItemRecord { ItemId = 21, PrefabIndex = 100, Placement = ItemPlacementKind.Tombstone };
        var tombCompat = new ServerModCompatCoordinator(tombDb, config, () => now);
        capture.Sent.Clear();
        Assert(!tombCompat.HandleModMessage(new PaintingStateMsg { InstanceId = 21, HasPicture = true, ImageHash = hash, Format = PaintingImageFormat.Png },
            sender, capture, peers), "Reject painting state for tombstoned item");
        Assert(tombCompat.HandleModMessage(new PaintingStateMsg { InstanceId = 20, HasPicture = true, ImageHash = hash, Format = PaintingImageFormat.Png },
            sender, capture, peers), "Accept live painting state");
        Assert(tombCompat.HandleModMessage(new PaintingImageChunkMsg { ImageHash = hash, Format = PaintingImageFormat.Png, TotalBytes = image.Length, Data = image },
            sender, capture, peers), "Store image for live painting");
        tombDb.Items[20].Placement = ItemPlacementKind.Tombstone;
        var baselineAfterTombstone = tombCompat.BuildBaselineMessages(ModFeatures.CustomPaintings, 1u);
        Assert(!baselineAfterTombstone.Any(b => b.Message is PaintingStateMsg p && p.InstanceId == 20),
            "Tombstoned painting is pruned from join baseline");
        var reloadedTombCompat = new ServerModCompatCoordinator(tombDb, config, () => now);
        Assert(!reloadedTombCompat.HasItemData(20u), "Reloading DB with tombstoned painting drops painting metadata and image");

        // Admin prune cancels pending painting uploads so late chunks cannot resurrect pruned entries and counts the removal.
        var pruneDb = new WorldDatabase();
        pruneDb.Items[30] = new ItemRecord { ItemId = 30, PrefabIndex = 100, Placement = ItemPlacementKind.VesselDeck };
        var pruneCompat = new ServerModCompatCoordinator(pruneDb, config, () => now);
        capture.Sent.Clear();
        Assert(pruneCompat.HandleModMessage(new PaintingStateMsg { InstanceId = 30, HasPicture = true, ImageHash = hash, Format = PaintingImageFormat.Png },
            sender, capture, peers), "Queue pending painting before prune");
        Assert(pruneCompat.HasItemData(30u), "Pending painting upload counts as linked item data");
        int prunedPendingCount = pruneCompat.PruneDeletedEntities(0, new[] { 30u }, Guid.Empty, Guid.Empty);
        Assert(prunedPendingCount == 1, "PruneDeletedEntities counts removed pending painting upload");
        Assert(!pruneCompat.HasItemData(30u), "Pruned pending painting releases linked item data");
        Assert(!pruneCompat.HandleModMessage(new PaintingImageChunkMsg { ImageHash = hash, Format = PaintingImageFormat.Png, TotalBytes = image.Length, Data = image },
            sender, capture, peers), "Pruned pending painting rejects late image chunk");

        // Late image chunk whose only pending painting became tombstoned must not be stored or evict live images.
        var staleChunkDb = new WorldDatabase();
        staleChunkDb.Items[40] = new ItemRecord { ItemId = 40, PrefabIndex = 100, Placement = ItemPlacementKind.VesselDeck };
        var staleChunkCompat = new ServerModCompatCoordinator(staleChunkDb, config, () => now);
        Assert(staleChunkCompat.HandleModMessage(new PaintingStateMsg { InstanceId = 40, HasPicture = true, ImageHash = hash, Format = PaintingImageFormat.Png },
            sender, capture, peers), "Queue pending painting before tombstone");
        staleChunkDb.Items[40].Placement = ItemPlacementKind.Tombstone;
        Assert(!staleChunkCompat.HandleModMessage(new PaintingImageChunkMsg { ImageHash = hash, Format = PaintingImageFormat.Png, TotalBytes = image.Length, Data = image },
            sender, capture, peers), "Reject late image chunk when all pending entries are tombstoned");

        // Malformed/truncated compat:paintings sidecar recovers cleanly without corrupting budget or crashing load.
        var corruptDb = new WorldDatabase();
        corruptDb.Sidecars[ServerModCompatCoordinator.SidecarPaintings] = new byte[] { 0x31, 0x43, 0x4D, 0x53, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x20, 0x00, 0x00, 0x00 };
        var corruptCompat = new ServerModCompatCoordinator(corruptDb, config, () => now);
        Assert(corruptCompat.BuildBaselineMessages(ModFeatures.CustomPaintings, 1u).Count == 0,
            "Truncated compat:paintings sidecar loads cleanly with empty baseline");
    }
}
