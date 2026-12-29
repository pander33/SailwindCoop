using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

// Real server projection + real client packet receiver; no game, disk staging or networking.
internal static partial class Program
{
    private sealed class BootstrapReplyProbe
    {
        internal readonly List<object> Messages = new List<object>();
        public void Capture<TMsg, TDelivery>(TMsg msg, TDelivery delivery) => Messages.Add(msg);
    }

    private static void TestLargeClientBootstrap(HostedSlotFixture f)
    {
        object db = f.NewCore("WorldDatabase"), player = f.NewCore("PlayerRecord");
        string world = Guid.NewGuid().ToString("N");
        f.Set(db, "WorldId", world); f.Set(db, "WorldEpoch", 37UL);
        f.Set(player, "PlayerId", f.Owner);
        ((IDictionary)f.Get(db, "Players")).Add(f.Owner, player);
        void Add(uint id)
        {
            object row = f.NewCore("ItemRecord");
            f.Set(row, "ItemId", id); f.Set(row, "PrefabIndex", 8);
            ((IDictionary)f.Get(db, "Items")).Add(id, row);
        }
        var build = db.GetType().GetMethods(AnyMember).Single(m => m.Name == "BuildJoinBootstrapCompressed" &&
            m.GetParameters().Length == 4);
        object[] Cut(long tick)
        {
            object[] a = { f.Owner, tick, 0, 0u };
            byte[] packed = (byte[])build.Invoke(db, a);
            return new object[] { packed, a[2], a[3], tick };
        }
        Add(1); var single = Cut(10);
        for (uint id = 2; id <= 65537; id++) Add(id);
        var large = Cut(20); Add(65538); var refresh = Cut(30);
        object boot = f.NewCore("ClientBootstrapSynthesizer", "SailwindCoop.Sync.");
        object Net(string name) => f.NewCore(name, "SailwindCoop.Net.");
        object Call(string name, params object[] a) => boot.GetType().GetMethods(AnyMember)
            .Single(m => m.Name == name && m.GetParameters().Length == a.Length).Invoke(boot, a);
        var probe = new BootstrapReplyProbe();
        var senderType = boot.GetType().GetMethod("OnHelloExtAck", AnyMember).GetParameters()[1].ParameterType;
        var send = Delegate.CreateDelegate(senderType, probe, typeof(BootstrapReplyProbe)
            .GetMethod("Capture").MakeGenericMethod(senderType.GetGenericArguments()));
        ulong session = 0;
        var template = System.Text.Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n");
        string sha = (string)f.Static("SailwindCoop.WorldServer.CheckpointWriter", "ComputeSha256Hex", new object[] { template });
        void Hello(bool modern)
        {
            var ack = Net("HelloExtAckMsg");
            f.Set(ack, "Mode", (byte)1); f.Set(ack, "WorldId", world); f.Set(ack, "WorldEpoch", 37UL);
            f.Set(ack, "SessionId", ++session); f.Set(ack, "PlayerId", f.Owner);
            f.Set(ack, "TemplateRawBytes", template.Length); f.Set(ack, "TemplateSha256", sha);
            f.Set(ack, "EffectiveModFeatures", modern ? (1UL << 58) : 0UL);
            Call("OnHelloExtAck", ack, send, "");
            // In-memory template only: do not persist a real BepInEx template cache.
            f.Set(boot, "_cachedTemplateBytes", template);
        }
        bool Receive(object[] cut, bool isRefresh, out object decoded)
        {
            byte[] packed = (byte[])cut[0]; const int chunkBytes = 8192;
            int chunks = (packed.Length + chunkBytes - 1) / chunkBytes;
            string lane = isRefresh ? "OnJoinRefresh" : "OnJoinBootstrap";
            var begin = Net("JoinBootstrapBeginMsg");
            f.Set(begin, "SessionId", session); f.Set(begin, "BaselineTick", cut[3]); f.Set(begin, "TotalBytes", packed.Length);
            f.Set(begin, "ChunkCount", chunks); f.Set(begin, "RawBytes", cut[1]); f.Set(begin, "PayloadCrc32", cut[2]);
            Call(lane + "Begin", begin);
            for (int i = 0; i < chunks; i++)
            {
                var chunk = Net("JoinBootstrapChunkMsg"); int offset = i * chunkBytes;
                var bytes = new byte[Math.Min(chunkBytes, packed.Length - offset)];
                Buffer.BlockCopy(packed, offset, bytes, 0, bytes.Length);
                f.Set(chunk, "SessionId", session); f.Set(chunk, "ChunkIndex", i); f.Set(chunk, "Data", bytes);
                Call(lane + "Chunk", chunk);
            }
            var end = Net("JoinBootstrapEndMsg");
            f.Set(end, "Ok", true); f.Set(end, "SessionId", session); f.Set(end, "BaselineTick", cut[3]);
            if (isRefresh)
            {
                object[] a = { end, null };
                bool accepted = (bool)Call(lane + "End", a);
                decoded = a[1]; return accepted;
            }
            bool ok = (bool)Call(lane + "End", end, 3, send, true);
            decoded = f.Get(boot, "LastBootstrap");
            object reply = probe.Messages.Last();
            Assert(reply.GetType().Name == "ClientBootstrapReadyMsg" && (bool)f.Get(reply, "SceneLoadOk") == ok,
                "cold receive sent the wrong ready/denied acknowledgement");
            return ok;
        }
        void All(object decoded, int count)
        {
            var rows = (IList)f.Get(decoded, "Items");
            Assert(rows.Count == count && (uint)f.Get(rows[count - 1], "ItemId") == (uint)count, "client truncated its cut");
        }

        Hello(true);
        Assert(Receive(large, false, out var initial), "current cold receive: " + f.Get(boot, "LastError"));
        All(initial, 65537);
        Assert(Receive(refresh, true, out var later), "current refresh receive: " + f.Get(boot, "LastError")); All(later, 65538);
        Call("AcceptRefreshBootstrap", later);
        Assert((long)f.Get(boot, "AppliedBaselineTick") == 30, "refresh baseline was not accepted");
        Call("Reset"); Hello(false);
        Assert(!Receive(large, false, out var denied) && denied == null && ((string)f.Get(boot, "LastError")).Contains("65537"),
            "legacy rejoin inherited the modern cold limit");
        Call("Reset"); Hello(false);
        Assert(Receive(single, false, out initial), "old small snapshot must still work"); All(initial, 1);
        Assert(!Receive(refresh, true, out denied) && denied == null && ((string)f.Get(boot, "LastError")).Contains("65538") &&
            (long)f.Get(boot, "AppliedBaselineTick") == 10, "legacy refresh exceeded its tier or changed the baseline");
    }
}
