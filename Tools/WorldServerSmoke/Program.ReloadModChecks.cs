using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestReloadRetiresCheckingMods(string root)
    {
        var cfg = new ServerConfig { WorldId = "", Port = 0, ShareMods = false, ServerModVersion = "0.21.0",
            RequiredModGuids = new List<string> { HudGuid } };
        string dir = Path.Combine(root, "reload-mod-checks");
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, wire, cfg);
        string path = cfg.ResolveSavePath(dir);

        uint playing = AuthenticateModClient(host, wire, 201, IdentityCrypto.GenerateIdentity(), "Playing", null,
            out bool rejected, RadioCaps(HudGuid));
        Assert(!rejected && playing != 0, "a player is already in the world");
        host.SessionsByIdInternal[202] = new WorldClientSession { SessionId = 202, Stage = PeerJoinStage.LoadingBootstrap };

        WorldClientSession Check(uint sid)
        {
            var id = IdentityCrypto.GenerateIdentity();
            host.OnPeerConnected(sid, "localhost");
            var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = cfg.WorldId,
                IdentityPubKey = id.PublicKey, PlayerName = "Checking" + sid };
            SendModWireMsg(host, sid, hello);
            var ack = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single();
            hello.RequestedMode = 1 | HelloExtMsg.ModeFlagModCheck;
            hello.Capabilities = RadioCaps(HudGuid);
            hello.AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
                Protocol.Version, cfg.WorldId, id.PublicKey, ack.ChallengeOrAck));
            SendModWireMsg(host, sid, hello);
            var session = host.SessionsByIdInternal[sid];
            Assert(session.Stage == PeerJoinStage.CheckingMods && session.PendingAuthHello != null &&
                wire.Sent.Any(p => p.SessionId == sid && p.Msg is ModManifestMsg), "signed guest waits for a mod decision");
            return session;
        }
        bool Joined(uint sid) => wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.AssignedNetId != 0);
        void Proceed(uint sid) => SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });

        // An unreadable file applies nothing, so the offer on the guest's screen is still correct.
        var waiting = Check(203);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, "{ broken");
        string reply = host.ExecuteAdminCommand("reload-config");
        Assert(!reply.StartsWith("Reloaded", StringComparison.Ordinal) && wire.Disconnects.Count == 0 &&
            ReferenceEquals(host.SessionsByIdInternal[203], waiting) && waiting.Stage == PeerJoinStage.CheckingMods &&
            cfg.RequiredModGuids.Single() == HudGuid, "a failed configuration read keeps every connection: " + reply);
        Proceed(203);
        Assert(Joined(203), "the guest can still finish its original check");
        host.OnPeerDisconnected(203, "done");

        // Two waiting guests also prove that the loop does not enumerate the live session table.
        var stale = new[] { Check(204), Check(205) };
        File.Delete(path);
        var disk = ServerConfig.FromJson(cfg.ToJson());
        disk.RequiredModGuids = new List<string> { HudGuid, RadioGuid };
        disk.Save(path);
        reply = host.ExecuteAdminCommand("reload-config");
        Assert(reply.StartsWith("Reloaded", StringComparison.Ordinal) && cfg.RequiredModGuids.Contains(RadioGuid),
            "new requirements applied: " + reply);
        Assert(wire.Disconnects.Select(d => d.SessionId).OrderBy(i => i).SequenceEqual(new uint[] { 204, 205 }) &&
            wire.Disconnects.All(d => d.Reason == RejectReason.SessionLocked &&
                d.Detail == "Server mod requirements changed. Reconnect to check them."), "only waiting guests are told to reconnect");
        Assert(!host.SessionsByIdInternal.ContainsKey(204) && !host.SessionsByIdInternal.ContainsKey(205) &&
            stale.All(s => s.PendingAuthHello == null && s.PendingAuthPlayerId == Guid.Empty), "stale signed offers are retired");
        Assert(host.SessionsByIdInternal[201].Stage == PeerJoinStage.Playing && host.SessionsByIdInternal[201].NetId == playing &&
            host.SessionsByIdInternal[202].Stage == PeerJoinStage.LoadingBootstrap, "playing and loading peers remain");
        int sent = wire.Sent.Count;
        Proceed(204);
        Proceed(205);
        Assert(!Joined(204) && !Joined(205) && wire.Sent.Count == sent && wire.Disconnects.Count == 2,
            "a late Proceed has no session to admit");
    }

    private static void TestFilteredOfferTotalsAndIndexes(string root)
    {
        const long MiB = 1024L * 1024L;
        ModEntry MakeEntry(string guid, int fileCount, int fileSize, bool includeNonPositive = false)
        {
            var files = new ModListFile[fileCount + (includeNonPositive ? 2 : 0)];
            for (int i = 0; i < fileCount; i++)
                files[i] = new ModListFile { Path = "f" + i + ".bin", Size = fileSize };
            if (includeNonPositive)
            {
                files[fileCount] = new ModListFile { Path = "empty.bin", Size = 0 };
                files[fileCount + 1] = new ModListFile { Path = "neg.bin", Size = -100 };
            }
            return new ModEntry
            {
                Folder = guid,
                Complete = true,
                Plugins = new[] { new ModPlugin { Guid = guid, Name = guid, Version = "1.0.0" } },
                Files = files,
            };
        }

        var e0 = MakeEntry("com.test.mod0", 20, 512 * 1024, includeNonPositive: true); // 22 files, 10 MiB
        var e1 = MakeEntry("com.test.mod1", 25, 800 * 1024);                           // 25 files, 20000 KiB (~19.53 MiB)
        var e2 = MakeEntry("com.test.mod2", 20, 614 * 1024);                           // 20 files, 12280 KiB (~11.99 MiB)
        long b0 = 20L * 512L * 1024L;
        long b1 = 25L * 800L * 1024L;
        long b2 = 20L * 614L * 1024L;
        var baseSnap = new ServerModCatalogSnapshot
        {
            Entries = new[] { e0, e1, e2 },
            Items = new[]
            {
                new OfferedModItem { Entry = e0, BasePluginsRoot = root, SnapshotRoot = root },
                new OfferedModItem { Entry = e1, BasePluginsRoot = root, SnapshotRoot = root },
                new OfferedModItem { Entry = e2, BasePluginsRoot = root, SnapshotRoot = root },
            },
            TotalFiles = 22 + 25 + 20,
            TotalBytes = b0 + b1 + b2,
        };

        // 1. No offenders or unmatched offender returns the exact original snapshot.
        Assert(ReferenceEquals(WorldServerHost.PrefabOffer(baseSnap, new HashSet<string>(StringComparer.OrdinalIgnoreCase)), baseSnap),
            "empty offender set returns original snapshot");
        Assert(ReferenceEquals(WorldServerHost.PrefabOffer(baseSnap, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "com.test.other" }), baseSnap),
            "unmatched offender returns original snapshot");

        // 2. Removing the middle mod preserves order, realigns Items/Entries indices, and recomputes totals above floors.
        var mid = WorldServerHost.PrefabOffer(baseSnap, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "com.test.mod1" });
        Assert(!ReferenceEquals(mid, baseSnap), "filtered offer allocates new snapshot");
        Assert(mid.Entries.Length == 2 && ReferenceEquals(mid.Entries[0], e0) && ReferenceEquals(mid.Entries[1], e2),
            "middle removal preserves order of remaining Entries");
        Assert(mid.Items.Length == 2 && ReferenceEquals(mid.Items[0].Entry, e0) && ReferenceEquals(mid.Items[1].Entry, e2),
            "middle removal keeps Items aligned with manifest indices");
        Assert(mid.TotalFiles == 42 && mid.TotalBytes == b0 + b2 && mid.TotalBytes > 16L * MiB && mid.TotalFiles > 32,
            "filtered totals reflect only kept entries (including zero/negative file rules) and exceed quota floors");
        // Original cached snapshot stays completely untouched.
        Assert(baseSnap.Entries.Length == 3 && baseSnap.Items.Length == 3 &&
            baseSnap.TotalFiles == 67 && baseSnap.TotalBytes == b0 + b1 + b2,
            "original cached snapshot must not be mutated");

        // 3. Removing all mods yields empty Entries/Items and zero totals.
        var allRemoved = WorldServerHost.PrefabOffer(baseSnap, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "com.test.mod0", "com.test.mod1", "com.test.mod2" });
        Assert(allRemoved.Entries.Length == 0 && allRemoved.Items.Length == 0 &&
            allRemoved.TotalFiles == 0 && allRemoved.TotalBytes == 0L,
            "removing all mods produces empty offer with zero totals");

        // 4. Mismatched Items length does not copy misaligned Items and handles null entries safely.
        var mismatched = new ServerModCatalogSnapshot
        {
            Entries = new ModEntry[] { e0, null, e1, e2 },
            Items = new[] { new OfferedModItem { Entry = e0 } },
            TotalFiles = 999,
            TotalBytes = 999L * MiB,
        };
        var filteredMismatch = WorldServerHost.PrefabOffer(mismatched, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "com.test.mod1" });
        Assert(filteredMismatch.Entries.Length == 3 && filteredMismatch.Items.Length == 0 &&
            filteredMismatch.TotalFiles == 42 && filteredMismatch.TotalBytes == b0 + b2,
            "mismatched Items stays empty while totals are recomputed safely across null entries");

        // 5. ServerModSharing.OnFileRequest enforces the tighter filtered quota and retains minimum floors.
        string modRoot = Directory.CreateDirectory(Path.Combine(root, "filtered-quota-mods")).FullName;
        Directory.CreateDirectory(Path.Combine(modRoot, "com.test.mod2"));
        File.WriteAllBytes(Path.Combine(modRoot, "com.test.mod2", "f0.bin"), new byte[1024]);
        var cfg = new ServerConfig { WorldId = "filtered-quota", ShareMods = true, ClientModsDirectory = modRoot };
        var logs = new List<string>();
        using var sharing = new ServerModSharing(cfg, root, logs.Add);
        var wire = new ModApiSmokeTransport();

        // Bytes quota: filtered maxBytes = 2 * (b0 + b2) < 2 * (b0 + b1 + b2).
        var sBytes = new WorldClientSession
        {
            SessionId = 301,
            Stage = PeerJoinStage.CheckingMods,
            OfferedModCatalog = mid,
            ModSyncBytesSent = mid.TotalBytes * 2L, // already at filtered cap, well below unfiltered cap
        };
        sharing.OnFileRequest(sBytes, new ModFileRequestMsg { Mod = 1, File = 0, TransferId = 1 }, wire, 1000L);
        Assert(wire.Sent.Any(p => p.SessionId == 301 && p.Msg is ModFileEndMsg end && end.TransferId == 1 && !end.Ok) &&
            logs.Any(l => l.Contains("quota")),
            "filtered byte quota must reject requests exceeding 2x filtered bytes");

        // File count quota: filtered maxRequests = mid.TotalFiles * 2 + 8 = 92 (unfiltered would be 142).
        wire.Sent.Clear();
        logs.Clear();
        var sFiles = new WorldClientSession
        {
            SessionId = 302,
            Stage = PeerJoinStage.CheckingMods,
            OfferedModCatalog = mid,
            ModSyncFileRequests = mid.TotalFiles * 2 + 8,
        };
        sharing.OnFileRequest(sFiles, new ModFileRequestMsg { Mod = 1, File = 0, TransferId = 2 }, wire, 1000L);
        Assert(wire.Sent.Any(p => p.SessionId == 302 && p.Msg is ModFileEndMsg end && end.TransferId == 2 && !end.Ok) &&
            logs.Any(l => l.Contains("quota")),
            "filtered file-count quota must reject requests exceeding 2x filtered files + 8");

        // Minimum floor preserved: a small filtered offer (1 file, 1 KiB) still allows up to 32 requests and 16 MiB.
        var tinyEntry = MakeEntry("com.test.mod2", 1, 1024);
        var tinyOffer = new ServerModCatalogSnapshot
        {
            Entries = new[] { tinyEntry },
            Items = new[] { new OfferedModItem { Entry = tinyEntry, BasePluginsRoot = modRoot, SnapshotRoot = modRoot } },
            TotalFiles = 1,
            TotalBytes = 1024L,
        };
        wire.Sent.Clear();
        logs.Clear();
        var sFloor = new WorldClientSession
        {
            SessionId = 303,
            Stage = PeerJoinStage.CheckingMods,
            OfferedModCatalog = tinyOffer,
            ModSyncFileRequests = 31, // below 32 floor even though 1*2+8 = 10
            ModSyncBytesSent = 15L * MiB, // below 16 MiB floor
        };
        sharing.OnFileRequest(sFloor, new ModFileRequestMsg { Mod = 0, File = 0, TransferId = 3 }, wire, 1000L);
        Assert(!wire.Sent.Any(p => p.SessionId == 303 && p.Msg is ModFileEndMsg end && !end.Ok),
            "minimum 32-file and 16 MiB quota floors remain intact for small filtered offers: " + string.Join("; ", logs));
    }
}
