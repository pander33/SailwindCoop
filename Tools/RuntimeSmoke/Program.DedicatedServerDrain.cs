using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyDedicatedServerDrainDeparture()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var client = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
        var coop = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
        MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);
        var peerDown = client.Methods.Single(m => m.Name.EndsWith(".OnPeerDisconnected", StringComparison.Ordinal));
        var packet = client.Methods.Single(m => m.Name.EndsWith(".OnNetworkReceive", StringComparison.Ordinal));
        var end = Find(client, "EndLink");
        Assert(Calls(peerDown, "TryReadDisconnectPayload") && CallIndex(peerDown, "CaptureWorldServerDrainDeparture") < CallIndex(peerDown, "EndLink") &&
            CallIndex(packet, "get_EndOfData") < CallIndex(packet, "CaptureWorldServerDrainDeparture") &&
            CallIndex(packet, "CaptureWorldServerDrainDeparture") < CallIndex(packet, "EndLink") &&
            CallIndex(end, "StopCore") < CallIndex(end, "Invoke"),
            "both exact drain controls capture the approved world before cleanup and only dispatch it after teardown");
        var capture = Find(coop, "CaptureDrainedDedicatedGuest");
        var proceed = coop.NestedTypes.SelectMany(t => t.Methods).Concat(coop.Methods).Single(m =>
            m.HasBody && m.Name.StartsWith("<CaptureDrainedDedicatedGuest>b__", StringComparison.Ordinal) &&
            Calls(m, "LeaveTerminatedBorrowedWorld"));
        int leave = CallIndex(proceed, "LeaveTerminatedBorrowedWorld");
        var borrow = coop.NestedTypes.SelectMany(t => t.Methods).Concat(coop.Methods).Single(m =>
            m.HasBody && m.Name.StartsWith("<CaptureDrainedDedicatedGuest>g__OwnsBorrowedScene|", StringComparison.Ordinal));
        var teardown = Find(coop, "TeardownSession");
        Assert(Calls(borrow, "get_RetainsHostedWorld") && Calls(proceed, borrow.Name) &&
            teardown.Parameters.Last().Name == "preserveLocalHost" &&
            teardown.Body.Instructions.Count(i => i.Operand is ParameterDefinition p && p.Name == "preserveLocalHost") >= 2 &&
            proceed.Body.Instructions[leave - 1].OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_1,
            "remote borrowed teardown neither acquires nor cancels a running or prepared local host");
        Assert(Calls(capture, "ReadActiveOwnerLease") && Calls(capture, "OwnsDedicatedSession") &&
            new[] { "OwnsDedicatedSession", "IsActiveOwnerLease", "GetActiveScene", "get_ClientProfileRevision" }
                .All(name => CallIndex(proceed, name) >= 0 && CallIndex(proceed, name) < leave) &&
            proceed.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_sessionGen") &&
            proceed.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentSlot") &&
            capture.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_dedicatedSavedTargetSlot") &&
            proceed.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_dedicatedSavedTargetSlot") &&
            !Calls(Find(coop, "LeaveTerminatedBorrowedWorld"), "StartMenuWorldSave"),
            "a stale scene/profile/route cannot consume the drain; the real departure never writes the native save");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags obj = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string s) => assembly.GetType("SailwindCoop.Runtime." + s, true);
            object New(Type type, params object[] args) => Activator.CreateInstance(type, obj, null, args, null);
            object link = New(Runtime("DedicatedClientSession"),
                New(assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true)), null, null, null);
            var lt = link.GetType();
            void Set(string name, object value) => lt.GetProperty(name, obj).SetValue(link, value);
            void Flag(string name, bool value) => lt.GetField(name, obj).SetValue(link, value);
            object note = New(assembly.GetType("SailwindCoop.Net.DisconnectMsg", true));
            var reason = note.GetType().GetField("Reason");
            var connection = lt.GetField("_serverPeer", obj);
            object peer = FormatterServices.GetUninitializedObject(connection.FieldType);
            object other = FormatterServices.GetUninitializedObject(connection.FieldType);
            var recognize = lt.GetMethod("IsCurrentPublishedServerDrain", obj);
            bool Permit(object via, string text)
            {
                reason.SetValue(note, text);
                return (bool)recognize.Invoke(link, new[] { via, note });
            }
            const string stop = "Server draining";
            var state = Runtime("DedicatedClientState");
            Set("State", Enum.Parse(state, "Playing"));
            Set("WorldId", "world-a"); Set("WorldEpoch", 33ul); Set("SessionId", 42ul);
            Set("AssignedNetId", 7u); Set("PlayerId", Guid.NewGuid());
            Set("SupportsScopedAuthorityV1", true);
            object attempt = lt.GetField("_joinAttempt", obj).GetValue(link);
            attempt.GetType().GetProperty("Ticket", obj).SetValue(attempt, 8L);
            var scope = lt.GetField("_scopedJoin", obj);
            scope.SetValue(link, New(scope.FieldType, Guid.NewGuid(), 42u, 3u, 33ul, 5L, 0ul, 1u));
            connection.SetValue(link, peer);
            Flag("_joinCommitted", true);
            Assert(!Permit(peer, stop), "Playing before the scoped live cut is not published");
            Flag("_scopedLiveReceived", true);
            Assert(Permit(peer, stop) && !Permit(other, stop) && !Permit(null, stop) &&
                !Permit(peer, "") && !Permit(peer, "server draining") &&
                !Permit(peer, "Server draining soon") && !Permit(peer, "RemoteConnectionClose"),
                "only the exact terminal marker from the published current peer, not ordinary errors or other peers");
            Set("SessionId", 43ul);
            Assert(!Permit(peer, stop), "an earlier scoped session cannot close a replacement session");
            Set("SessionId", 42ul);
            Set("WorldEpoch", 34ul);
            Assert(!Permit(peer, stop), "a different world epoch cannot consume the earlier publication");
            Set("WorldEpoch", 33ul);
            Set("IsLocalEmbeddedOwner", true);
            Assert(!Permit(peer, stop), "Embedded owner exit retains its independent save-first approval");
            Set("IsLocalEmbeddedOwner", false);
            Set("SkipDiskStageForLocalHost", true);
            Assert(!Permit(peer, stop), "an own-scene route is never treated as a borrowed guest");
        });
    }
}
