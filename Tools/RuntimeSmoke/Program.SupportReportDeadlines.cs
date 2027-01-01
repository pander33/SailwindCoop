using System;
using System.Net;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using LiteNetLib;

internal static partial class Program
{
    // Full can fall back to a real text-only Begin late in collection. Run the
    // shipping tick and send through a local peer; only the frame clock is synthetic.
    private static void VerifySupportReplyLifetime() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var type = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var slotType = type.GetNestedType("SupportCollectSlot", BindingFlags.NonPublic);
        if (slotType == null)
        {
            Assert((string)asm.GetType("SailwindCoop.Plugin").GetField("Edition", all).GetRawConstantValue() == "Thunderstore",
                "only Thunderstore skips log collection");
            // The direct edition has no collection/transition: protect its unchanged
            // bounded begin and direct send rather than pretending to test a Full-only path.
            using var module = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var begin = module.MainModule.GetType(type.FullName).Methods.Single(m => m.Name == "BeginSupportReport").Body.Instructions;
            Assert(begin.Any(i => i.Operand is float seconds && seconds == 30f) &&
                begin.Any(i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "SendSupportReportPacket") &&
                !begin.Any(i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "CollectAsync"),
                "Thunderstore keeps its existing 30-second budget for the direct text-only request");
            return;
        }

        var listen = new EventBasedNetListener();
        var connect = new EventBasedNetListener();
        var server = new NetManager(listen) { ChannelsCount = 8, IPv6Enabled = false, AutoRecycle = true };
        var client = new NetManager(connect) { ChannelsCount = 8, IPv6Enabled = false, AutoRecycle = true };
        NetPeer peer = null;
        int begins = 0;
        Guid report = Guid.NewGuid();
        var wire = asm.GetType("SailwindCoop.Net.SupportReportWire", true);
        var envelopeType = asm.GetType("SailwindCoop.Net.WorldAdminEnvelopeMsg", true);
        byte fileLane = (byte)asm.GetType("SailwindCoop.Net.PeerExt", true).GetField("FileTransferChannel", all).GetRawConstantValue();
        listen.ConnectionRequestEvent += req => req.AcceptIfKey("smoke");
        listen.NetworkReceiveEvent += (_, reader, channel, method) =>
        {
            Assert(channel == fileLane && method == DeliveryMethod.ReliableOrdered,
                "fallback Begin uses the actual report lane");
            object envelope = Activator.CreateInstance(envelopeType);
            Assert(reader.GetByte() == Convert.ToByte(envelopeType.GetProperty("Type").GetValue(envelope)), "report envelope");
            envelopeType.GetMethod("Deserialize").Invoke(envelope, new object[] { reader });
            object[] frame = { envelope, null };
            Assert((bool)wire.GetMethod("TryRead", all).Invoke(null, frame) && reader.AvailableBytes == 0 &&
                frame[1].GetType().GetField("Type", all).GetValue(frame[1]).ToString() == "Begin" &&
                (Guid)frame[1].GetType().GetField("ReportId", all).GetValue(frame[1]) == report &&
                !(bool)frame[1].GetType().GetField("HasLogs", all).GetValue(frame[1]), "one text-only Begin for the exact report");
            begins++;
        };
        connect.PeerConnectedEvent += connected => peer = connected;
        void Pump(Func<bool> done) => Assert(SpinWait.SpinUntil(() => {
            client.PollEvents(); server.PollEvents(); return done();
        }, 3000), "loopback report reached the peer");
        try
        {
            Assert(server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) &&
                client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "bind private loopback endpoints");
            client.Connect(new IPEndPoint(IPAddress.Loopback, server.LocalPort), "smoke");
            Pump(() => peer != null && server.ConnectedPeersCount == 1);

            object session = FormatterServices.GetUninitializedObject(type);
            FieldInfo F(string name) => type.GetField(name, all);
            void Set(string name, object value) => F(name).SetValue(session, value);
            object Get(string name) => F(name).GetValue(session);
            void Tick(float now) => type.GetMethod("TickSupportReport", all).Invoke(session, new object[] { now });
            type.GetProperty("State", all).SetValue(session, Enum.Parse(type.GetProperty("State", all).PropertyType, "Playing"));
            type.GetProperty("SupportAvailable", all).SetValue(session, true);
            Set("_scopedLiveReceived", true);
            Set("_joinCommitted", true);
            Set("_serverPeer", peer);
            Set("_joinAttempt", FormatterServices.GetUninitializedObject(F("_joinAttempt").FieldType));
            Set("_supportPresentation", Activator.CreateInstance(F("_supportPresentation").FieldType, true));
            Set("_supportReportJoinTicket", type.GetProperty("JoinTicket", all).GetValue(session));
            Set("_supportReportPhase", Enum.Parse(F("_supportReportPhase").FieldType, "Collecting"));
            Set("_supportReportDeadline", 30f);
            Set("_supportReportId", report);
            Set("_supportReportDesc", "Help at the pier");
            object slot = Activator.CreateInstance(slotType, true);
            slotType.GetField("Done", all).SetValue(slot, true); // no usable archive
            Set("_supportCollectSlot", slot);

            Tick(29.5f);
            Pump(() => begins == 1);
            Tick(30.5f);
            Assert(Get("_supportReportPhase").ToString() == "WaitingAck" && (float)Get("_supportReportDeadline") == 74.5f,
                "text-only fallback has a fresh 45-second ACK budget, not the expired collection deadline");
            var pack = wire.GetMethod("PackAck", all);
            var accepted = Enum.Parse(pack.GetParameters()[1].ParameterType, "Accepted");
            void Ack(Guid id) => type.GetMethod("ReceiveSupportReport", all).Invoke(session,
                new[] { pack.Invoke(null, new object[] { id, accepted, "Received." }) });
            Ack(Guid.NewGuid());
            Assert(Get("_supportReportPhase").ToString() == "WaitingAck", "another report cannot resolve this wait");
            Tick(73f);
            Ack(report);
            Assert(Get("_supportReportPhase").ToString() == "Idle" && (string)Get("_supportReportStatus") == "Received.",
                "late matching receipt resolves the current report exactly once");
        }
        finally { client.Stop(); server.Stop(); }
    });
}
