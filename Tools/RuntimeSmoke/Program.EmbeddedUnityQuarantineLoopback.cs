using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // Private QA transport only. No WorldServerHost, auth, manifest, native Unity,
    // application payload or child process participates in this check.
    private static void VerifyEmbeddedUnityQuarantineLoopback()
    {
        const string hint = "Set SAILWINDCOOP_SMOKE_PLUGIN to the private EmbeddedOwnerFixture=true SailwindCoop.dll (bin/UnityQa/EmbeddedOwner), not a release DLL.";
        var pluginPath = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_PLUGIN");
        Assert(!string.IsNullOrWhiteSpace(pluginPath) && File.Exists(pluginPath), hint);
        using (var plugin = AssemblyDefinition.ReadAssembly(pluginPath))
        {
            var transport = plugin.MainModule.GetType("SailwindCoop.WorldServer.LiteNetLibWorldTransport");
            var bind = transport?.Methods.SingleOrDefault(m => m.Name == "TryBindUnityOwnerQuarantine" && m.HasBody);
            Assert(bind != null &&
                plugin.MainModule.GetType("SailwindCoop.WorldServer.EmbeddedUnityOwnerQuarantine") != null, hint);
            var instructions = bind.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).ToList();
            var starts = instructions.Select((instruction, index) => new { instruction, index }).Where(pair =>
                pair.instruction.Operand is MethodReference call && call.Name == "Start" &&
                call.DeclaringType.FullName == "LiteNetLib.NetManager").Select(pair => pair.index).ToArray();
            Assert(starts.Length == 1 && starts[0] >= 4, "exactly one QA listener bind");
            int start = starts[0];
            bool AddressField(int index, string name) =>
                instructions[index].OpCode == OpCodes.Ldsfld && instructions[index].Operand is FieldReference field &&
                field.Name == name && field.DeclaringType.FullName == "System.Net.IPAddress" &&
                field.FieldType.FullName == "System.Net.IPAddress";
            var target = (MethodReference)instructions[start].Operand;
            Assert(instructions[start - 4].OpCode == OpCodes.Ldfld &&
                instructions[start - 4].Operand is FieldReference net && net.Name == "_net" &&
                net.DeclaringType.FullName == transport.FullName &&
                AddressField(start - 3, "Loopback") && AddressField(start - 2, "IPv6Loopback") &&
                instructions[start - 1].OpCode == OpCodes.Ldc_I4_0 &&
                target.Parameters.Select(p => p.ParameterType.FullName)
                    .SequenceEqual(new[] { "System.Net.IPAddress", "System.Net.IPAddress", "System.Int32" }),
                "compiled QA listener binds IPv4/IPv6 loopback addresses with OS-assigned port, never a wildcard");
        }
        WithRuntimeAssembly(VerifyEmbeddedUnityQuarantineConnected);
    }

    private static void VerifyEmbeddedUnityQuarantineConnected(System.Reflection.Assembly assembly)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type WorldType(string name) => assembly.GetType("SailwindCoop.WorldServer." + name, true);
        object New(Type type, params object[] args) =>
            Activator.CreateInstance(type, all, null, args, null);
        object Call(object target, string name, params object[] args) =>
            target.GetType().GetMethod(name, all).Invoke(target, args);
        object Field(object target, string name) => target.GetType().GetField(name, all).GetValue(target);

        using var candidates = (IDisposable)New(WorldType("EmbeddedStartCandidates"));
        using var transport = (IDisposable)New(WorldType("LiteNetLibWorldTransport"), 15, 45000, 0);
        string absent = Path.Combine(Path.GetTempPath(), "sw-quarantine-smoke-" + Guid.NewGuid().ToString("N"));
        var selection = WorldType("PlayableWorldSelection").GetField("New", all).GetValue(null);
        object[] prepare = { absent, selection, null };
        Assert((bool)Call(candidates, "TryPrepare", prepare) && !Directory.Exists(absent),
            "unopened disposable candidate does not create a world");
        object ticket = prepare[2];
        var otherTicket = New(ticket.GetType(), absent, selection);
        var pinType = assembly.GetType("SailwindCoop.Runtime.EmbeddedUnityQaOwnerPin", true);
        string run = Guid.NewGuid().ToString("N");
        Guid player = Guid.NewGuid();
        string fixturePublicId = new string('a', 64);
        object pin = New(pinType, run, 2, player, fixturePublicId);
        object equivalentPin = New(pinType, run, 2, player, fixturePublicId);
        object otherPin = New(pinType, run, 1, player, fixturePublicId);

        int applicationEvents = 0;
        var transportType = transport.GetType();
        transportType.GetEvent("PeerConnected").AddEventHandler(transport,
            new Action<uint, string>((_, __) => applicationEvents++));
        transportType.GetEvent("PeerDisconnected").AddEventHandler(transport,
            new Action<uint, string>((_, __) => applicationEvents++));
        transportType.GetEvent("PeerLatencyUpdated").AddEventHandler(transport,
            new Action<uint, int>((_, __) => applicationEvents++));
        bool MapsEmpty() => ((IDictionary)Field(transport, "_peersById")).Count == 0 &&
            ((IDictionary)Field(transport, "_peerIdsByLiteId")).Count == 0 &&
            ((IDictionary)Field(transport, "_pendingAcceptTicks")).Count == 0;

        object[] bind = { ticket, pin, null, 0 };
        Assert((bool)Call(transport, "TryBindUnityOwnerQuarantine", bind), "start staged QA quarantine");
        int port = (int)bind[3];
        var receiver = (NetManager)Field(transport, "_net");
        Assert(port > 0 && receiver.LocalPort == port && !receiver.IPv6Enabled &&
            !receiver.BroadcastReceiveEnabled && !receiver.UnconnectedMessagesEnabled,
            "private listener bound an ephemeral port with non-local discovery modes disabled");
        object quarantine = Field(transport, "_unityOwnerQuarantine");
        var events = new EventBasedNetListener();
        NetPeer clientPeer = null;
        events.PeerConnectedEvent += peer => clientPeer = peer;
        var client = new NetManager(events) { IPv6Enabled = false };
        try
        {
            Assert(client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "bind IPv4 fixture client");
            var target = new IPEndPoint(IPAddress.Loopback, port);
            Assert(client.Connect(target, (string)bind[2]) != null, "normal LiteNetLib connection starts");
            void PumpUntil(Func<bool> done, string reason)
            {
                var timer = Stopwatch.StartNew();
                while (!done() && timer.ElapsedMilliseconds < 3000)
                {
                    Call(transport, "PollEvents");
                    client.PollEvents();
                    Thread.Sleep(2);
                }
                Assert(done(), reason);
            }
            PumpUntil(() => clientPeer != null && Field(quarantine, "_peer") != null,
                "both real connected callbacks completed");
            var serverPeer = (NetPeer)Field(quarantine, "_peer");
            uint session = (uint)Field(quarantine, "_session");
            object route = Field(quarantine, "_route");
            Assert(serverPeer.Address.Equals(IPAddress.Loopback) && serverPeer.Port == client.LocalPort &&
                clientPeer.Address.Equals(IPAddress.Loopback) && clientPeer.Port == port &&
                receiver.ConnectedPeersCount == 1, "exact local peer endpoints");
            bool Same(object selectedTicket, object selectedPin, NetPeer selectedPeer, uint selectedSession, object selectedRoute) =>
                (bool)Call(quarantine, "IsSameQuarantinedPeer", selectedTicket, selectedPin, selectedPeer, selectedSession, selectedRoute);
            Assert(session != 0 && route != null && Same(ticket, equivalentPin, serverPeer, session, route) &&
                !Same(otherTicket, equivalentPin, serverPeer, session, route) &&
                !Same(ticket, otherPin, serverPeer, session, route) &&
                !Same(ticket, equivalentPin, clientPeer, session, route) &&
                !Same(ticket, equivalentPin, serverPeer, 0, route) &&
                !Same(ticket, equivalentPin, serverPeer, session, New(route.GetType())),
                "only exact live peer, route and session with matching owner pin are observable");
            Assert(MapsEmpty() && applicationEvents == 0, "transport connect never reaches application maps/events");

            clientPeer.Disconnect();
            PumpUntil(() => (bool)Field(quarantine, "_closed") && receiver.ConnectedPeersCount == 0,
                "peer disconnect retires the quarantined generation");
            Assert(Field(quarantine, "_peer") == null && (uint)Field(quarantine, "_session") == 0 &&
                Field(quarantine, "_route") == null && !Same(ticket, pin, serverPeer, session, route),
                "exact route and session no longer observable after disconnect");
        }
        finally
        {
            try { client.Stop(); }
            finally { transport.Dispose(); }
        }
        Assert(!client.IsRunning && !receiver.IsRunning && MapsEmpty() && applicationEvents == 0 &&
            !Directory.Exists(absent), "both sockets closed without publishing an application session or world");
    }
}
