using System;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunLargeWorldBootstrapTests(string root)
    {
        Test("Large-world bootstrap: 65536 and 65537 items round-trip without truncation", TestLargeWorldBootstrapCodec);
        Test("Large-world bootstrap: exact capability keeps old vanilla login readable", TestLargeWorldCapability);
        string previous = Environment.GetEnvironmentVariable("SAILWIND_LARGE_JOIN_BASELINE_DLL");
        if (!string.IsNullOrEmpty(previous))
            Test("Large-world bootstrap: actual previous assembly reads the unchanged challenge, login and 65536-item snapshot",
                () => TestPreviousWorldBootstrap(previous));
        Test("Large-world bootstrap: bounded raw bytes, count and incomplete rows", TestLargeWorldBounds);
        Test("Large-world bootstrap: negotiated cold join and refresh transfer all 65537+ items", () =>
            TestLargeWorldAdmission(root, "modern", true, 65537));
        Test("Large-world bootstrap: legacy peer joins at 65536, never receives overflowing refresh or authority", () =>
            TestLargeWorldAdmission(root, "legacy-refresh", false, 65536));
        Test("Large-world bootstrap: legacy peer gets a reason, no cold snapshot at 65537", () =>
            TestLargeWorldAdmission(root, "legacy-refusal", false, 65537));
        Test("Large-world bootstrap: current peer gets a reason, no cold snapshot at 262145", () =>
            TestLargeWorldAdmission(root, "modern-refusal", true, 262145));
    }

    private static void TestLargeWorldCapability()
    {
        var msg = new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 1,
            CoreFeatures = ScopedTestFeatures, AdminWorkbenchV1 = true, AdminQuarantineV1 = true };
        byte[] Bytes() => Protocol.Write(msg).CopyData();
        HelloExtMsg Read(byte[] bytes) => Protocol.ReadBody(MsgType.HelloExt, new NetDataReader(bytes, 1, bytes.Length)) as HelloExtMsg;
        var legacy = Bytes();
        Assert(!Read(legacy).LargeWorldBootstrap && Read(legacy).AdminQuarantineV1, "legacy login evidence changed");
        msg.LargeWorldBootstrap = true;
        var expanded = Bytes();
        var parsed = Read(expanded);
        Assert(expanded.Length == legacy.Length + 4 && parsed.LargeWorldBootstrap && parsed.AdminQuarantineV1, "LJB1 must coexist with other proofs");
        Assert(Read(expanded.Take(expanded.Length - 1).ToArray()) == null, "truncated trailing proof accepted");
        msg.AdminWorkbenchV1 = false;
        expanded = Bytes();
        for (int n = 1; n <= 3; n++) Assert(Read(expanded.Take(expanded.Length - n).ToArray()) == null, "partial LJB1 accepted");
        Assert(!Read(expanded.Take(expanded.Length - 4).ToArray()).LargeWorldBootstrap, "complete absence must keep legacy limit");
        msg.RequestedMode = 0;
        var probe = Bytes(); msg.LargeWorldBootstrap = false;
        Assert(probe.SequenceEqual(Bytes()) && !Read(probe).LargeWorldBootstrap, "mode-zero probe changed");
    }

    private static void TestPreviousWorldBootstrap(string previous)
    {
        var ctx = new OldServerContext(previous);
        try
        {
            var old = ctx.LoadFromAssemblyPath(previous);
            var codec = old.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", true);
            Assert((int)codec.GetField("MaxItems").GetRawConstantValue() == 65536, "baseline is not the previous 65536-item reader");
            object ReadOld(string name, byte[] bytes)
            {
                var oldType = old.GetType("SailwindCoop.Net." + name, true);
                var read = oldType.GetMethod("Deserialize");
                var readerType = read.GetParameters().Single().ParameterType;
                var reader = Activator.CreateInstance(readerType, new object[] { bytes, 1, bytes.Length });
                object obj = Activator.CreateInstance(oldType);
                read.Invoke(obj, new[] { reader });
                Assert((int)readerType.GetProperty("AvailableBytes").GetValue(reader) == 0, "old reader left a tail: " + name);
                return obj;
            }
            var announced = new HelloExtAckMsg { Mode = 0, WorldId = "limits", EffectiveModFeatures = HelloExtMsg.LargeWorldOffer };
            ReadOld("HelloExtAckMsg", Protocol.Write(announced).CopyData());
            var legacyAck = new HelloExtAckMsg { Mode = 0, WorldId = "limits" };
            var login = new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 1, CoreFeatures = ScopedTestFeatures,
                LargeWorldBootstrap = (legacyAck.EffectiveModFeatures & HelloExtMsg.LargeWorldOffer) != 0 };
            ReadOld("HelloExtMsg", Protocol.Write(login).CopyData());
            var data = new JoinBootstrapData();
            for (uint id = 1; id <= 65536; id++) data.Items.Add(new ItemRecord { ItemId = id, PrefabIndex = 8 });
            var decode = codec.GetMethod("Decode", new[] { typeof(byte[]) });
            var decoded = decode.Invoke(null, new object[] { JoinBootstrapCodec.EncodeForPeer(data, false) });
            Assert(((System.Collections.IList)decoded.GetType().GetField("Items").GetValue(decoded)).Count == 65536,
                "previous shipped assembly lost rows at its upper bound");
            data.Items.Add(new ItemRecord { ItemId = 65537, PrefabIndex = 8 });
            bool refused = false;
            try { decode.Invoke(null, new object[] { JoinBootstrapCodec.EncodeForPeer(data, true) }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { refused = true; }
            Assert(refused, "the baseline would not reproduce the original decoder limitation");
        }
        finally { ctx.Unload(); }
    }

    private static void TestLargeWorldBounds()
    {
        var empty = JoinBootstrapCodec.Encode(new JoinBootstrapData());
        int itemCountAt = empty.Length - sizeof(ulong) - 4 * sizeof(int);
        foreach (int count in new[] { -1, 1, 65537, 262144, 262145, int.MaxValue })
        {
            var raw = (byte[])empty.Clone();
            BitConverter.GetBytes(count).CopyTo(raw, itemCountAt);
            bool rejected = false;
            try { JoinBootstrapCodec.Decode(raw); } catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "impossible count was accepted or not checked before allocation: " + count);
        }
        int p = JoinBootstrapCodec.MaxPackedBytes, r = JoinBootstrapCodec.MaxRawBytes;
        Assert(JoinBootstrapCodec.FitsTransfer(p, r) && JoinBootstrapCodec.FitsTransfer(p, p) &&
            !JoinBootstrapCodec.FitsTransfer((long)p + 1, r) && !JoinBootstrapCodec.FitsTransfer(p, (long)r + 1) &&
            !JoinBootstrapCodec.FitsTransfer(0, 0) && !JoinBootstrapCodec.FitsTransfer(8, 7) &&
            !JoinBootstrapCodec.FitsTransfer(int.MaxValue, long.MaxValue), "raw/packed bounds differ between sender and receiver");
        var random = new byte[1024]; new Random(2).NextBytes(random);
        Assert(ReferenceEquals(JoinBootstrapCodec.PackForTransfer(random, random.Length), random), "raw at limit must remain sendable");
        bool oversize = false;
        try { JoinBootstrapCodec.PackForTransfer(random, 32); } catch (BootstrapLimitException) { oversize = true; }
        Assert(oversize, "refuse incompressible bytes larger than the packed limit");
        var zero = new byte[8192];
        var small = JoinBootstrapCodec.PackForTransfer(zero, 128);
        Assert(small.Length <= 128 && SaveCompression.Unpack(small, zero.Length).SequenceEqual(zero), "compressible raw above packed limit must work");
        Assert(JoinBootstrapCodec.PackForTransfer(zero, small.Length).SequenceEqual(small), "an exact gzip including its footer must fit");
        bool footerRefused = false;
        try { JoinBootstrapCodec.PackForTransfer(zero, small.Length - 1); } catch (BootstrapLimitException) { footerRefused = true; }
        Assert(footerRefused, "one byte below the actual gzip size must refuse the transfer");
        foreach (Exception failure in new Exception[] { new IOException("codec"), new NotSupportedException("codec") })
        {
            void MissingCodec(byte[] input, Stream output) => throw failure;
            Assert(ReferenceEquals(JoinBootstrapCodec.PackForTransfer(random, random.Length, MissingCodec), random),
                "a recoverable compressor failure must not block a fitting raw snapshot");
            bool localRefusal = false;
            try { JoinBootstrapCodec.PackForTransfer(random, 32, MissingCodec); } catch (BootstrapLimitException) { localRefusal = true; }
            Assert(localRefusal, "unavailable compressor with an oversized raw cut must refuse only this peer");
        }
        using var buffer = new BoundedBootstrapWriter(16);
        buffer.Write(new byte[15], 0, 15); buffer.WriteByte(0);
        bool refused = false;
        try { buffer.WriteByte(1); } catch (BootstrapLimitException) { refused = true; }
        Assert(refused && buffer.Length == 16, "writer must stop at its byte limit before growing the backing store");
    }

    private static void TestLargeWorldAdmission(string root, string suffix, bool modern, int itemCount)
    {
        string refused = null;
        var wire = new CapturingTransport { ObserveRefusal = (id, reason, msg) => refused = msg };
        var cfg = new ServerConfig { WorldId = "large-join-" + suffix, Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        const uint sid = 109;
        var id = IdentityCrypto.GenerateIdentity();
        var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Large fixture", "");
        player.HasCompletedInitialSpawn = true;
        player.SupportKind = SupportAnchorKind.Shore; player.SupportPos = Vector3.zero;
        host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(id.PlayerId)] = new byte[] { 1 };
        host.Database.Items.Clear();
        void Add(uint n) => host.Database.Items[n] = new ItemRecord { ItemId = n, PrefabIndex = 8 };
        for (uint n = 1; n <= itemCount; n++) Add(n);
        // An extra valid world row, outside the viewer's radius, never counts against the join budget.
        const uint far = 999999;
        Add(far); host.Database.Items[far].LocalPos = new Vector3(55000, 0, 0);
        ScopedHello(host, cfg, wire, sid, id, ScopedTestFeatures, requiresScope: true, largeWorld: modern);
        Assert(host.Sessions.ById[sid].SupportsLargeWorldBootstrap == modern, "the signed login did not negotiate the participant's tier");
        var ack = wire.Sent.Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 1);
        Assert(((ack.EffectiveModFeatures & HelloExtMsg.LargeWorldOffer) != 0) == modern, "wrong final confirmation");
        ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        int limit = JoinBootstrapCodec.ItemLimit(modern);
        void Refused(int before)
        {
            var after = wire.Sent.Skip(before).Select(p => p.Msg);
            Assert(refused != null && refused.Contains(limit.ToString()) && !host.Sessions.TryGetBySessionId(sid, out _) &&
                !after.Any(m => m is JoinBootstrapBeginMsg || m is JoinBootstrapChunkMsg || m is JoinBootstrapEndMsg || m is CatchUpBarrierMsg) &&
                !after.OfType<BubbleControlEnvelopeMsg>().Any(m => m.SubType == (ushort)ScopedAuthorityOp.JoinRefresh ||
                    m.SubType == (ushort)ScopedAuthorityOp.LiveGranted), "refusal leaked bulk bytes, a grant or an admitted session: " + refused);
        }
        if (itemCount > limit)
        {
            Refused(0);
            if (modern)
            {
                var projection = host.Database.CreateSoloExportProjection(player.PlayerId);
                Assert(projection.Items.Count == itemCount + 1 && projection.Items.Last().ItemId == far,
                    "an offline projection must keep every row even above the negotiated network limit");
                projection.Items[0].ExtraValues[0] = 123f;
                Assert(host.Database.Items[1].ExtraValues[0] != 123f, "local export shares mutable item data with storage");
            }
            return;
        }
        var raw = ExtractRefreshBootstrapRaw(wire, sid, 0);
        var boot = JoinBootstrapCodec.DecodeForPeer(raw, modern);
        Assert(boot.Items.Count == itemCount && boot.Items.Last().ItemId == itemCount && !boot.Items.Any(x => x.ItemId == far),
            "initial wire cut lost a row, included a distant row or was truncated");
        if (modern)
        {
            bool refusedOldDecode = false;
            try { JoinBootstrapCodec.DecodeForPeer(raw, false); } catch (InvalidDataException) { refusedOldDecode = true; }
            Assert(refusedOldDecode, "old reader fixture unexpectedly accepts modern projection");
        }
        var session = host.Sessions.ById[sid];
        var key = session.ScopedJoin;
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        Add((uint)itemCount + 1);
        Assert(host.Economy.PurchaseExclusiveHouse(player.PlayerId, 201, 0, 50, out _), "force a second committed cut");
        int beforeRefresh = wire.Sent.Count;
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        if (itemCount + 1 > limit) { Refused(beforeRefresh); return; }
        var refresh = JoinBootstrapCodec.DecodeForPeer(ExtractRefreshBootstrapRaw(wire, sid, 1), modern);
        Assert(refresh.Items.Count == itemCount + 1 && refresh.Items.Last().ItemId == itemCount + 1 &&
            session.Stage == PeerJoinStage.Playing && ScopedSent(wire, sid, ScopedAuthorityOp.LiveGranted).Length == 1,
            "refresh did not admit exactly once with the complete expanded projection");
    }

    private static void TestLargeWorldBootstrapCodec()
    {
        const int boundary = 65536;
        var owner = Guid.NewGuid();
        var db = new WorldDatabase { WorldId = owner.ToString("N") };
        db.GetOrCreatePlayer(owner, "Owner", "");
        for (uint id = 1; id <= boundary + 1; ++id)
        {
            db.Items.Add(id, new ItemRecord { ItemId = id, PrefabIndex = 8 });
            if (id < boundary) continue;
            var raw = db.BuildJoinBootstrapRaw(owner, 17);
            var decoded = JoinBootstrapCodec.Decode(raw);
            Assert(decoded.Items.Count == id && decoded.Items[0].ItemId == 1 && decoded.Items.Last().ItemId == id &&
                decoded.BaselineTick == 17, "all projected items must survive crossing the historical 65536-item boundary");
        }
    }
}
