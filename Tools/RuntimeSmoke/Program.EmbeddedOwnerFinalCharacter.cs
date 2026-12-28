using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class Program
{
    // Managed process only. No listener or game scene: the follower has no vessels to publish.
    private static void VerifyEmbeddedOwnerFinalCharacter() => WithRuntimeAssembly(assembly =>
    {
        const BindingFlags obj = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, true);
        object New(Type type, params object[] args) => Activator.CreateInstance(type, obj, null, args, null);
        FieldInfo Field(object o, string name) => o.GetType().GetField(name, obj);
        void Set(object o, string name, object value) => o.GetType().GetProperty(name, obj).SetValue(o, value);
        var authority = New(assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true));
        var client = New(Runtime("DedicatedClientSession"), authority, null, null, null);
        var capture = client.GetType().GetMethod("TryCaptureEmbeddedOwnerCheckpoint", obj);
        var ambient = Runtime("CoopBehaviour").GetProperty("Instance");
        var root = FormatterServices.GetUninitializedObject(ambient.PropertyType);
        var native = Type.GetType("GameState, Assembly-CSharp", true);
        var playing = native.GetField("playing");
        var loading = native.GetField("currentlyLoading");
        var recovering = native.GetField("recovering");
        object oldOwner = ambient.GetValue(null), oldPlaying = playing.GetValue(null),
            oldLoading = loading.GetValue(null), oldRecovering = recovering.GetValue(null);
        ulong Value(object sample, string field) => Convert.ToUInt64(Field(sample, field).GetValue(sample));
        object Capture(bool expected, string why)
        {
            var args = new object[] { null, null, null, null };
            bool accepted = (bool)capture.Invoke(client, args);
            Assert(accepted == expected && args[0] == null && (args[1] != null) == expected && args[2] == null && args[3] == null, why);
            return args[1];
        }
        try
        {
            playing.SetValue(null, true); loading.SetValue(null, false); recovering.SetValue(null, false);
            Set(root, "Dedicated", client);
            ambient.GetSetMethod(true).Invoke(null, new[] { root });
            Field(authority, "_hasBubbleAssignment").SetValue(authority, true);
            Field(authority, "_activeBubbleId").SetValue(authority, 1u);
            Field(authority, "_activeBubbleEpoch").SetValue(authority, 2u);
            Set(client, "State", Enum.Parse(Runtime("DedicatedClientState"), "Playing"));
            Set(client, "WorldId", "owner-test"); Set(client, "WorldEpoch", 33ul);
            Set(client, "SessionId", 42ul); Set(client, "PlayerId", Guid.NewGuid());
            var attempt = Field(client, "_joinAttempt").GetValue(client);
            Set(attempt, "Ticket", 7L);
            Field(client, "_joinCommitted").SetValue(client, true);
            Field(client, "_scopedLiveReceived").SetValue(client, true);
            var scope = Field(client, "_scopedJoin");
            scope.SetValue(client, New(scope.FieldType, Guid.NewGuid(), 42u, 3u, 33ul, 5L, 0ul, 1u));
            Set(client, "SupportsScopedAuthorityV1", true);
            var peerField = Field(client, "_serverPeer");
            var peer = FormatterServices.GetUninitializedObject(peerField.FieldType);
            var conn = peer.GetType().GetProperty("ConnectionState").PropertyType;
            peer.GetType().GetFields(obj).Single(f => f.FieldType == conn).SetValue(peer, Enum.Parse(conn, "Connected"));
            peerField.SetValue(client, peer);

            Set(client, "SupportsHandTransfers", true);
            Field(client, "_handJournalRead").SetValue(client, true);
            Field(client, "_handJournalBlocked").SetValue(client, true); // no filesystem in this test
            Field(client, "_pendingHandTicket").SetValue(client, Guid.NewGuid());
            var off = Capture(true, "a historical read-only ticket does not block the admitted follower");
            Assert(Value(off, "RecoverySequence") == 0 && Value(off, "ConsumeSequence") == 0,
                "unnegotiated domains are never stamped");
            Set(client, "SupportsNativeConsumption", true);
            Set(client, "SupportsNativeRescueV2", true);
            Field(client, "_appliedNativeRescueOperation").SetValue(client, 9ul);
            Field(client, "_consumeOperation").SetValue(client, 27ul);
            var cadenceField = Field(client, "_mushroomCadence");
            var cadence = cadenceField.GetValue(client);
            cadence.GetType().GetMethod("Sent", obj).Invoke(cadence, new object[] { 24ul, 0f, 4f });
            cadenceField.SetValue(client, cadence);

            Field(client, "_nativeRecoveryHeld").SetValue(client, true);
            Capture(false, "a recovery in progress cannot be sealed");
            Field(client, "_nativeRecoveryHeld").SetValue(client, false);
            Field(client, "_pendingMushroomOperation").SetValue(client, 90ul);
            Capture(false, "an unapplied confirmed dose cannot be sealed");
            Field(client, "_pendingMushroomOperation").SetValue(client, 0ul);
            var awaitField = Field(client, "_awaitConsume");
            var waiting = Activator.CreateInstance(awaitField.FieldType);
            Field(waiting, "Id").SetValue(waiting, Guid.NewGuid());
            awaitField.SetValue(client, waiting);
            Capture(false, "a consumption request waiting for its authoritative result cannot be sealed");
            awaitField.SetValue(client, Activator.CreateInstance(awaitField.FieldType));
            Set(client, "SessionId", 43ul);
            Capture(false, "a replaced session may not reuse the original join scope");
            Set(client, "SessionId", 42ul);

            var onsen = Field(client, "_pendingNativeOnsen");
            Set(client, "RequiresNativeOnsen", true);
            onsen.SetValue(client, New(onsen.FieldType, Guid.NewGuid(), 33ul, (byte)1));
            Capture(false, "an outstanding onsen purchase also blocks saving the exact epoch");
            onsen.SetValue(client, Activator.CreateInstance(onsen.FieldType));

            var queued = client.GetType().GetMethod("ObserveEmbeddedMutationQueued", obj);
            void QueueHand(Guid ticket)
            {
                var field = Field(client, "_embeddedHandMutation");
                object[] args = { field.GetValue(client), ticket };
                queued.Invoke(client, args);
                field.SetValue(client, args[0]);
            }
            var wire = assembly.GetType("SailwindCoop.Net.HandTransferWire", true);
            var wireControl = wire.GetNestedType("Control", BindingFlags.NonPublic);
            var receiveHand = client.GetType().GetMethod("TryReadHandTransferMessage", obj);
            var ordered = Enum.Parse(receiveHand.GetParameters()[3].ParameterType, "ReliableOrdered");
            var market = assembly.GetType("SailwindCoop.Net.PeerExt", true).GetField("MarketChannel").GetRawConstantValue();
            void HandReply(Guid receipt, string outcome, object from)
            {
                var kind = Enum.Parse(wire.GetNestedType("Kind", BindingFlags.NonPublic), "Result");
                var status = Enum.Parse(wire.GetNestedType("Outcome", BindingFlags.NonPublic), outcome);
                var control = New(wireControl, kind, 33ul, receipt, Guid.Empty, 0u, (byte)0, 0, status,
                    outcome == "Committed" ? 111ul : 0ul);
                var envelope = wireControl.GetMethod("Encode", obj).Invoke(control, null);
                Assert((bool)receiveHand.Invoke(client, new[] { envelope, from, market, ordered, null }) ==
                    ReferenceEquals(from, peer), "the receipt is recognized only on the current server lane");
            }
            var payment = Guid.NewGuid();
            QueueHand(payment); // same observation as a successful enqueue, without starting a socket
            Capture(false, "a queued payment without a receipt cannot be sealed");
            HandReply(payment, "Pending", peer);
            HandReply(Guid.NewGuid(), "Committed", peer);
            HandReply(payment, "Committed", FormatterServices.GetUninitializedObject(peerField.FieldType));
            Capture(false, "a pending result, mismatched ticket, or old peer does not settle this payment");
            HandReply(payment, "Committed", peer);

            var sample = Capture(true, "a matching terminal receipt lets the owner capture even if its local journal could not be retired");
            Assert(Value(sample, "RecoveryEpoch") == 33 && Value(sample, "RecoverySession") == 42 &&
                Value(sample, "RecoveryOperation") == 9 && Value(sample, "RecoverySequence") == 1 &&
                Value(sample, "ConsumeEpoch") == 33 && Value(sample, "ConsumeSession") == 42 &&
                Value(sample, "ConsumeOperation") == 27 && Value(sample, "ConsumeSequence") == 1 &&
                Value(sample, "MushroomOperation") == 24 && (float)Field(sample, "MushroomRemaining").GetValue(sample) == 0f,
                "the exact world, session and two operations are stamped once with the witnessed terminal mushroom zero");

            QueueHand(Guid.NewGuid());
            peerField.SetValue(client, null);
            Capture(false, "a disconnected route cannot seal the checkpoint");
            // Simulate a replacement connection while deliberately retaining the old marker.
            var replacement = FormatterServices.GetUninitializedObject(peerField.FieldType);
            peer.GetType().GetFields(obj).Single(f => f.FieldType == conn).SetValue(replacement, Enum.Parse(conn, "Connected"));
            peerField.SetValue(client, replacement);
            Set(attempt, "Ticket", 8L);
            Set(client, "SessionId", 43ul);
            scope.SetValue(client, New(scope.FieldType, Guid.NewGuid(), 43u, 3u, 33ul, 5L, 0ul, 1u));
            Capture(true, "the old route's unknown result does not block a replacement session");
        }
        finally
        {
            ambient.GetSetMethod(true).Invoke(null, new[] { oldOwner });
            playing.SetValue(null, oldPlaying); loading.SetValue(null, oldLoading); recovering.SetValue(null, oldRecovering);
        }
    });
}
