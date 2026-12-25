using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // An opt-in measurement, not a timing-sensitive pass/fail test. Exercise the
    // real cargo handler, WAL, scoped scene fence and grant on an in-memory wire.
    // The test drives logical server time; Unity, WAN and actual disk load times
    // are not sampled. The three fresh attempts / 1 s pause mirror AutoReconnect.
    private static int RunJoinUnderLoad()
    {
        var root = Directory.CreateTempSubdirectory("jl-");
        try
        {
            var elapsed = Stopwatch.StartNew();
            Console.WriteLine("load_s trade_s first retry1 retry2 retry3 failed buys sales refreshes");
            foreach (int load in new[] { 20, 40, 90 })
                foreach (int period in new[] { 2, 10, 30 })
                    MeasureJoinCell(root.FullName, load, period);
            Console.WriteLine($"9 cells, 180 joins; elapsed {elapsed.Elapsed.TotalSeconds:F1}s.");
            Console.WriteLine("Returning guest; uninterrupted periodic cargo checkout; simulated scene time after the fence. Not a field failure rate.");
            Console.WriteLine("No Unity projection, real network loss, Steam, scene IO, or client reconnect UI. Unrelated rejects are test errors, not trade failures.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { root.Delete(true); } // unique, disposable test world only
    }

    // BootstrapReady, JoinFence and JoinApplied recheck the same scoped cut.
    // Unknown operations, journal gaps (>512 witnesses), invalid run/session/
    // subscription/world epoch, invalid route/fence, native lamp baseline/cut
    // and mailbox overflow can require a new snapshot. A mismatched ACK alone
    // is ignored; authentication rejection and timeout are NOT this retry.
    // Bounded scoped item/market/boat deltas can travel on reliable lanes.
    // The WAL proof also needs a contiguous witness for EACH durable change:
    // other actor's deferred unfunded profile or private mushroom meters;
    // fully projected consumption/water (except the actor); independently read
    // deck charts; durable no-effect mod refusals. A packet alone is not proof.
    // Consider projecting EXACT completed cargo checkouts: granted/removed
    // items, stock and every affected wallet/crew view at the same revision,
    // before recording a viewer-safe witness. Do not waive generic WAL changes.
    private static void MeasureJoinCell(string root, int load, int period)
    {
        string world = Directory.CreateDirectory(Path.Combine(root, $"{load}-{period}")).FullName;
        string file = Path.Combine(world, CargoTradeCatalog.FileName);
        WriteTradeBackupFixture(file);
        var port = CargoTradeCatalog.Read(file).Ports[0];
        var cfg = new ServerConfig { WorldId = "join-load", Port = 0, ShareMods = false, RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = false, AuthoritativeCargoTrade = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        long now = 50;
        host.Tick(now);
        var trader = IdentityCrypto.GenerateIdentity();
        var guest = IdentityCrypto.GenerateIdentity();
        foreach (var id in new[] { trader, guest })
        {
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Returning skipper", "");
            player.HasCompletedInitialSpawn = true;
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = port.Anchor;
        }
        host.Economy.ResolveActiveWallet(host.Database.Players[trader.PlayerId], out _)[0] = 100000000;
        int refreshes = 0;

        bool Join(uint sid, ClientIdentity identity, Action loadScene)
        {
            bool live = false;
            wire.Sent.Clear();
            AuthenticateModClient(host, wire, sid, identity, "Returning skipper", null, out var denied,
                extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1", coreFeatures: ScopedTestFeatures,
                finishScopedBootstrap: () =>
            {
                BubbleControlEnvelopeMsg Msg(ScopedAuthorityOp op) => wire.Sent.Where(x => x.SessionId == sid)
                    .Select(x => x.Msg).OfType<BubbleControlEnvelopeMsg>().SingleOrDefault(x => x.SubType == (ushort)op);
                Assert(ScopedAuthorityWire.TryKey(Msg(ScopedAuthorityOp.JoinBegin), out var key), "missing initial snapshot");
                ScopedSceneReady(host, key);
                Assert(ScopedAuthorityWire.TryFence(Msg(ScopedAuthorityOp.JoinFence), out var fence) &&
                    fence.Key.Equals(key), "missing scoped scene fence");
                loadScene?.Invoke();
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
                var refreshEnv = Msg(ScopedAuthorityOp.JoinRefresh);
                var grantEnv = Msg(ScopedAuthorityOp.LiveGranted);
                bool reset = ScopedAuthorityWire.TryKey(Msg(ScopedAuthorityOp.Resnapshot), out var replacement) && replacement.Equals(key);
                live = grantEnv != null;
                if (refreshEnv != null)
                {
                    Assert(ScopedAuthorityWire.TryFence(refreshEnv, out var refreshFence) &&
                        refreshFence.Key.Equals(key) && refreshFence.Bubble == fence.Bubble && refreshFence.Epoch == fence.Epoch &&
                        ScopedAuthorityWire.TryFence(grantEnv, out var grantedFence) && grantedFence.Equals(refreshFence) &&
                        wire.Sent.Count(x => x.SessionId == sid && x.Msg is JoinBootstrapEndMsg e && e.Ok) == 2 &&
                        wire.Sent.Count(x => x.SessionId == sid && x.Msg is CatchUpBarrierMsg) == 6,
                        "invalid refresh sequence under load");
                    refreshes++;
                }
                else if (live)
                {
                    Assert(ScopedAuthorityWire.TryFence(grantEnv, out var grantedFence) && grantedFence.Equals(fence),
                        "quiet grant fence mismatch");
                }
                Assert(live && !reset && host.Sessions.ById[sid].Stage == PeerJoinStage.Playing,
                    "join under load must admit without resnapshot");
            });
            Assert(!denied, "unexpected handshake rejection: " + string.Join("; ", wire.Disconnects.Select(x => x.Detail)));
            return live;
        }

        Assert(Join(1, trader, null), "the trader must already be playing");
        var actor = host.Sessions.ById[1];
        SendModWireMsg(host, 1, new PlayerStateMsg { NetId = actor.NetId, Frame = CoordFrame.World,
            Pos = port.Anchor, Rot = Quaternion.identity });
        int buys = 0, sales = 0;
        uint stock = 0;
        void Trade()
        {
            bool buy = stock == 0;
            var order = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0 };
            if (buy) order.Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } };
            else order.Sales = new[] { new CargoSellLine { ItemId = stock, Revision = host.Database.Items[stock].ItemRevision } };
            int start = wire.Sent.Count;
            ulong prior = host.Database.LastOperationId;
            SendModWireMsg(host, 1, order);
            var quote = wire.Sent.Skip(start).Where(x => x.SessionId == 1).Select(x => x.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(quote.Code == CargoTxCode.Ok && quote.RequestId == order.RequestId && host.Database.LastOperationId == prior,
                "quote refused or changed state: " + quote.Detail);
            SendModWireMsg(host, 1, new CargoTradeCommitMsg { RequestId = order.RequestId, QuoteId = quote.QuoteId,
                WorldEpoch = host.Database.WorldEpoch });
            var receipt = wire.Sent.Skip(start).Where(x => x.SessionId == 1).Select(x => x.Msg).OfType<CargoTradeReceiptMsg>().Single();
            Assert(receipt.Code == CargoTxCode.Ok && receipt.RequestId == order.RequestId && host.Database.LastOperationId == prior + 1,
                "scheduled trade did not commit: " + receipt.Detail);
            if (buy) { stock = receipt.GrantedIds.Single(); buys++; }
            else { Assert(receipt.SoldIds.Single() == stock, "wrong sale"); stock = 0; sales++; }
        }

        // Negative control at the SAME load duration: a long scene by itself
        // must not be recorded as trade contention or a live grant after timeout.
        Assert(Join(250, guest, () => { now += load * 1000L; host.Tick(now); }), "quiet load must join");
        host.OnPeerDisconnected(250, "quiet control complete");
        var counts = new int[5];
        uint sid = 2;
        for (int sample = 0; sample < 20; sample++)
        {
            // Evenly sample the periodic trader's phase, not twenty identical
            // joins. No new phase on retry; the trader continues through backoff.
            long next = now + (2 * sample + 1) * period * 1000L / 40;
            void Advance(int seconds)
            {
                long through = now + seconds * 1000L;
                while (next <= through)
                {
                    now = next;
                    host.Tick(now);
                    Trade();
                    next += period * 1000L;
                }
                now = through;
                host.Tick(now);
            }
            int attempt = 0;
            for (; attempt <= 3; attempt++)
            {
                bool joined = Join(sid, guest, () => Advance(load));
                host.OnPeerDisconnected(sid++, "measurement finished attempt");
                if (joined) break;
                if (attempt < 3) Advance(1);
            }
            counts[attempt]++;
        }
        Assert(counts.Sum() == 20 && counts[0] == 20 && buys > 0 && sales > 0, "all 20 joins must succeed on the first attempt with both types of trade");
        Console.WriteLine($"{load,6} {period,7} {string.Join(" ", counts)} {buys} {sales} {refreshes}");
    }
}
