using System;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyEmbeddedUnityOwnerJoinCut()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var host = plugin.MainModule.GetType("SailwindCoop.WorldServer.WorldServerHost");
            var gate = plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedUnityOwnerJoinCut");
            var descriptor = plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedUnityOfferDescriptor");
            Assert(descriptor != null && plugin.MainModule.Types.Where(t => t != descriptor)
                .SelectMany(t => t.Methods).Where(m => m.HasBody).Where(m => m.Body.Instructions.Any(
                    i => i.Operand is MethodReference call && call.DeclaringType.FullName == descriptor.FullName))
                .Select(m => m.Name).OrderBy(n => n).SequenceEqual(new[] {
                    "CaptureApprovedStockOffer", "CapturePrivateUnityQaIncomingOffer", "HasCurrentStockOffer",
                    "HasPrivateUnityQaMatchingCanonicalOffers", "ObserveSendReturned", "ObserveStockOfferSendReturned",
                    "TryArmUnityQaOrdinaryOffer" }),
                "offer description is used only by the private ordinary send/compare diagnosis, not admission or startup");
            Assert(gate != null && !host.Methods.Any(m => m.HasBody && m.Body.Instructions.Any(
                i => i.Operand is MethodReference call && call.DeclaringType.FullName == gate.FullName)),
                "compiled policy must remain unregistered and cannot affect ordinary admission");
            int CallIndex(MethodDefinition method, string callName) => method.Body.Instructions.ToList().FindIndex(
                i => i.Operand is MethodReference call && call.Name == callName);
            var ordinaryClient = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            System.Collections.Generic.IEnumerable<TypeDefinition> SelfAndNested(TypeDefinition type) =>
                new[] { type }.Concat(type.NestedTypes.SelectMany(SelfAndNested));
            var receiveCallback = SelfAndNested(ordinaryClient).SelectMany(t => t.Methods).Single(m => m.HasBody &&
                CallIndex(m, "CapturePrivateUnityQaIncomingOffer") >= 0);
            Assert(CallIndex(receiveCallback, "CapturePrivateUnityQaIncomingOffer") <
                CallIndex(receiveCallback, "OnDedicatedManifest") &&
                CallIndex(receiveCallback, "ObservePrivateQaCleanManifest") >
                CallIndex(receiveCallback, "TakeCleanDedicatedQaCompare"),
                "client capture precedes ordinary compare and only its actual clean result retains the shape");
            var offerHandler = host.Methods.Single(m => m.Name == "HandleHelloExt");
            var complete = host.Methods.Single(m => m.Name == "CompleteAuthenticatedJoin");
            var observer = host.Properties.Single(p => p.Name == "UnityQaOwnerEvidence");
            int offerCapture = CallIndex(offerHandler, "ObserveActualOffer");
            int capsCapture = CallIndex(complete, "ObserveActualOrdinaryCapabilities");
            Assert(observer.SetMethod == null && offerCapture >= 0 &&
                offerHandler.Body.Instructions.Take(offerCapture).Any(i =>
                    i.Operand is MethodReference call && call.Name == "SendToPeer") &&
                capsCapture > CallIndex(complete, "TryCompleteJoinCapabilities") &&
                capsCapture > CallIndex(complete, "EvaluateClientModApis") &&
                capsCapture < CallIndex(complete, "EnsureAuthenticatedPlayerCreated"),
                "inactive observations sit after actual send and common committed checks, before profile creation");
            Assert(!complete.Body.Instructions.Take(capsCapture).Reverse().TakeWhile(i =>
                    !(i.Operand is MethodReference call && call.Name == "get_UnityQaOwnerEvidence")).Any(i =>
                    i.Operand is MethodReference call && call.Name == "ToHex"),
                "optional capture consumes the already-verified ordinary ACL public-key string");
            var transport = plugin.MainModule.GetType("SailwindCoop.WorldServer.LiteNetLibWorldTransport");
            var connect = transport.Methods.Single(m => m.Name.EndsWith(".OnPeerConnected", StringComparison.Ordinal));
            var receive = transport.Methods.Single(m => m.Name.EndsWith(".OnNetworkReceive", StringComparison.Ordinal));
            var quarantineField = transport.Fields.Single(f => f.Name == "_unityOwnerQuarantineSelected");
            bool ReadsQuarantine(MethodDefinition method) => method.Body.Instructions.Any(i =>
                i.Operand is FieldReference field && field.FullName == quarantineField.FullName);
            Assert(ReadsQuarantine(connect) && ReadsQuarantine(receive) &&
                CallIndex(connect, "ObserveConnected") >= 0 &&
                connect.Body.Instructions.Skip(CallIndex(connect, "ObserveConnected") + 1).First().OpCode == Mono.Cecil.Cil.OpCodes.Ret &&
                CallIndex(receive, "TryGetValue") > receive.Body.Instructions.ToList().FindIndex(i =>
                    i.Operand is FieldReference field && field.FullName == quarantineField.FullName),
                "exact private accepted peer stays in quarantine, outside normal maps, receive dispatch and app session");
            Assert(transport.Methods.Where(m => m.Name == "Start" || m.Name == "StartPaidFixtureLoopback").All(ReadsQuarantine),
                "private quarantine transport cannot downgrade to another bind mode");
            bool Enclosed(MethodDefinition method, int index, Mono.Cecil.Cil.Instruction start,
                Mono.Cecil.Cil.Instruction end)
                => index >= method.Body.Instructions.IndexOf(start) &&
                    (end == null || index < method.Body.Instructions.IndexOf(end));
            var bindTransport = transport.Methods.Single(m => m.Name == "TryBindUnityOwnerQuarantine");
            int sticky = bindTransport.Body.Instructions.ToList().FindIndex(i =>
                i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && i.Operand is FieldReference field &&
                field.FullName == quarantineField.FullName);
            int issue = CallIndex(bindTransport, "TryIssue");
            int bindClose = CallIndex(bindTransport, "Close");
            Assert(sticky >= 0 && issue > sticky && bindTransport.Body.ExceptionHandlers.Any(h =>
                h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally &&
                Enclosed(bindTransport, issue, h.TryStart, h.TryEnd) &&
                Enclosed(bindTransport, bindClose, h.HandlerStart, h.HandlerEnd)),
                "failed or throwing issuance stays sticky and closes the exact partial quarantine");
            var dispose = transport.Methods.Single(m => m.Name == "Dispose");
            int closing = CallIndex(dispose, "Close"), stopping = CallIndex(dispose, "Stop");
            int cleanup = CallIndex(dispose, "Clear");
            Assert(closing >= 0 && stopping > closing && cleanup > stopping &&
                dispose.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally &&
                    Enclosed(dispose, closing, h.TryStart, h.TryEnd) && Enclosed(dispose, stopping, h.HandlerStart, h.HandlerEnd)) &&
                dispose.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally &&
                    Enclosed(dispose, stopping, h.TryStart, h.TryEnd) && Enclosed(dispose, cleanup, h.HandlerStart, h.HandlerEnd)),
                "throwing exact-peer retirement cannot skip stopping the listener or clearing maps");
            var quarantineType = plugin.MainModule.GetType("SailwindCoop.WorldServer.EmbeddedUnityOwnerQuarantine");
            var samePeer = quarantineType.Methods.Single(m => m.Name == "IsSameQuarantinedPeer");
            Assert(CallIndex(samePeer, "IsObservablePendingRoute") >= 0 && CallIndex(samePeer, "CanReceiveFromAcceptedPeer") < 0,
                "diagnostic peer checks cannot mutate the pending-route clock");

            var controller = plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            var bind = controller.Methods.Single(m => m.Name == "TryBindPrivateUnityQaQuarantine");
            Assert(CallIndex(bind, "TryPreflightPrivateUnityQaManifest") >= 0 &&
                CallIndex(bind, "TryBindUnityQaQuarantine") > CallIndex(bind, "TryPinPrivateUnityOwner") &&
                !plugin.MainModule.Types.SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m =>
                    CallIndex(m, "TryBindPrivateUnityQaQuarantine") >= 0),
                "controller quarantine preflight and re-pin are required and no actual game code calls the staged entry");
        }
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Find(string name)
            {
                if (name == "Ticket")
                    return assembly.GetType("SailwindCoop.WorldServer.EmbeddedStartCandidates", true)
                        .GetNestedType("Ticket", BindingFlags.NonPublic);
                return assembly.GetType("SailwindCoop.Runtime." + name) ??
                    assembly.GetType("SailwindCoop.WorldServer." + name) ??
                    assembly.GetType("SailwindCoop.Net." + name, true);
            }
            object New(string name, params object[] args)
            {
                var ctor = Find(name).GetConstructors(all).Single(c =>
                    !c.IsStatic && c.GetParameters().Length == args.Length && c.GetParameters().Select((parameter, i) =>
                        args[i] == null || parameter.ParameterType.IsInstanceOfType(args[i])).All(ok => ok));
                return ctor.Invoke(args);
            }
            object Get(object obj, string field) => obj.GetType().GetField(field, all).GetValue(obj);
            void Set(object obj, string field, object value) => obj.GetType().GetField(field, all).SetValue(obj, value);
            object Call(object obj, string method, params object[] args) => obj.GetType().GetMethod(method, all).Invoke(obj, args);
            Array One(string type, object item)
            {
                var array = Array.CreateInstance(Find(type), 1);
                array.SetValue(item, 0);
                return array;
            }

            var player = Guid.NewGuid();
            string key = new string('a', 64), run = Guid.NewGuid().ToString("N");
            var pin = New("EmbeddedUnityQaOwnerPin", run, 2, player, key);
            var samePin = New("EmbeddedUnityQaOwnerPin", run, 2, player, key);
            var otherSlot = New("EmbeddedUnityQaOwnerPin", run, 1, player, key);
            var selection = Find("PlayableWorldSelection").GetField("New", all).GetValue(null);
            var candidate = New("Ticket", "qa-candidate", selection);
            var replacement = New("Ticket", "qa-candidate", selection);
            var quarantine = New("EmbeddedUnityOwnerQuarantine", candidate, pin);
            object[] issue = { null };
            Assert((bool)Call(quarantine, "TryIssue", issue) && issue[0] is string issued && issued.Length > 0,
                "quarantine issues exactly one in-process handoff (no socket)");
            object[] replayIssue = { null };
            Assert(!(bool)Call(quarantine, "TryIssue", replayIssue) && replayIssue[0] == null,
                "second issuance refused");
            Call(quarantine, "Close");
            Assert(!(bool)Call(quarantine, "TryIssue", replayIssue) && replayIssue[0] == null,
                "closing a generation never enables replacement correlation or a fallback bind");

            long tick = 2;
            bool clockFault = false;
            Func<long> clock = () => clockFault ? throw new InvalidOperationException("test-only inspection fault") : tick;
            var life = New("EmbeddedOwnerAttemptLifetime", player, key, clock, 10L);
            object[] start = { null };
            Assert((bool)Call(life, "TryBegin", start), "make fresh pure attempt");
            object route = start[0];
            const uint sessionId = 19;
            Assert((bool)Call(life, "TryClaimTransport", route, sessionId), "assign purely managed transport route");
            var hello = New("HelloExtMsg");
            Set(hello, "RequestedMode", Find("HelloExtMsg").GetField("ModeFlagModCheck", all).GetRawConstantValue());
            var pluginEntry = New("ModPlugin");
            Set(pluginEntry, "Guid", "com.sailwind.coop.qa.embedded-manifest-witness");
            Set(pluginEntry, "Version", "1.0.0");
            var file = New("ModListFile");
            Set(file, "Path", "SailwindCoop.EmbeddedOwnerManifestQa.dll");
            Set(file, "Size", 1);
            Set(file, "Hash", new byte[32]);
            var entry = New("ModEntry");
            Set(entry, "Folder", "EmbeddedOwnerManifestQa");
            Set(entry, "Complete", true);
            Set(entry, "Plugins", One("ModPlugin", pluginEntry));
            Set(entry, "Files", One("ModListFile", file));
            var offer = New("ServerModCatalogSnapshot");
            Set(offer, "Entries", One("ModEntry", entry));

            var descriptor = Find("EmbeddedUnityOfferDescriptor");
            var serverCapture = descriptor.GetMethod("CaptureApprovedOfferDescription", all);
            var compareCapture = descriptor.GetMethod("CaptureComparableDescription", all);
            string zeroWitness = new string('0', 64);
            var outManifest = New("ModManifestMsg");
            Set(outManifest, "Mods", Get(offer, "Entries"));
            var worldName = New("ModSetting");
            Set(worldName, "Guid", "meta");
            Set(worldName, "Section", "world");
            Set(worldName, "Key", "label");
            Set(worldName, "Value", "Private");
            Set(outManifest, "Settings", One("ModSetting", worldName));
            var api = New("ModRegistrationRecord");
            Set(api, "ModGuid", "com.qa.example");
            Set(api, "DisplayName", "Private Witness");
            Set(api, "ModVersion", "1.0.0");
            Set(api, "ModId", 42u);
            Set(api, "SchemaVersion", (ushort)3);
            var requirement = Find("ModRequirementPolicy");
            Set(api, "Requirement", Enum.Parse(requirement, "WorldCritical"));
            Set(api, "ConfigFingerprint", 13u);
            Set(api, "PrefabFingerprint", 17u);
            Set(api, "Flags", 19u);
            Set(outManifest, "HostModApis", One("ModRegistrationRecord", api));

            var protocol = Find("Protocol");
            object RoundTripOrdinary(object message)
            {
                var writer = (NetDataWriter)protocol.GetMethod("Write", all).Invoke(null, new[] { message });
                var reader = new NetDataReader(writer.CopyData());
                var kind = Enum.ToObject(Find("MsgType"), reader.GetByte());
                return protocol.GetMethod("ReadBody", all).Invoke(null, new[] { kind, reader });
            }
            var normalDecoded = RoundTripOrdinary(outManifest);
            Assert(normalDecoded != null, "normal protocol reader accepts exact nonempty manifest with HostModApis");
            var decodedApi = ((Array)Get(normalDecoded, "HostModApis")).GetValue(0);
            Assert((uint)Get(decodedApi, "ModId") == 42u && (ushort)Get(decodedApi, "SchemaVersion") == 3 &&
                Equals(Get(decodedApi, "Requirement"), Enum.Parse(requirement, "WorldCritical")) &&
                (uint)Get(decodedApi, "ConfigFingerprint") == 13u && (uint)Get(decodedApi, "PrefabFingerprint") == 17u &&
                (uint)Get(decodedApi, "Flags") == 19u, "ordinary round trip preserves actual API record values");
            var sentShape = serverCapture.Invoke(null, new[] { offer, outManifest, zeroWitness });
            Assert(sentShape != null, "exact pinned one-DLL manifest produces a detached bounded description");
            Set(outManifest, "Mods", One("ModEntry", entry));
            var receivedShape = compareCapture.Invoke(null, new[] { normalDecoded, zeroWitness });
            Assert(receivedShape != null && (bool)Call(sentShape, "SameDescription", receivedShape) &&
                serverCapture.Invoke(null, new[] { offer, outManifest, zeroWitness }) == null,
                "same ordinary wire description can compare across a copy; server requires its original snapshot entries");
            var clientLink = new object();
            var incomingPeer = new object();
            const long clientTicket = 7L;
            var clientCapture = New("EmbeddedUnityClientOfferCapture", clientLink, incomingPeer, clientTicket, receivedShape);
            Assert((bool)Call(clientCapture, "Matches", clientLink, incomingPeer, clientTicket) &&
                !(bool)Call(clientCapture, "Matches", new object(), incomingPeer, clientTicket) &&
                !(bool)Call(clientCapture, "Matches", clientLink, new object(), clientTicket) &&
                !(bool)Call(clientCapture, "Matches", clientLink, incomingPeer, clientTicket + 1L) &&
                !(bool)Call(clientCapture, "Matches", clientLink, incomingPeer, 0L),
                "detached client compare refuses different link/peer/ticket and impossible zero ticket");

            // The wire codec normalizes null and empty setting values. We
            // describe canonical content, not the pre-serialization DTO shape.
            Set(worldName, "Value", null);
            var nullSetting = compareCapture.Invoke(null, new[] { outManifest, zeroWitness });
            Set(worldName, "Value", "");
            var emptySetting = compareCapture.Invoke(null, new[] { RoundTripOrdinary(outManifest), zeroWitness });
            Assert(nullSetting != null && emptySetting != null && (bool)Call(nullSetting, "SameDescription", emptySetting),
                "normal serialization defines setting equality without assuming raw DTO equality");
            Set(worldName, "Value", "Changed");
            var changedShape = compareCapture.Invoke(null, new[] { outManifest, zeroWitness });
            Assert(changedShape != null && !(bool)Call(sentShape, "SameDescription", changedShape) &&
                (bool)Call(sentShape, "SameDescription", receivedShape),
                "settings affect comparison and post-capture packet mutations do not alter either descriptor");
            Set(outManifest, "FilesOffered", true);
            Assert(compareCapture.Invoke(null, new[] { outManifest, zeroWitness }) == null,
                "download-enabled manifest is not a private approved-fixture description");
            Set(outManifest, "FilesOffered", false);
            Set(outManifest, "Settings", Array.CreateInstance(Find("ModSetting"), 17));
            Assert(compareCapture.Invoke(null, new[] { outManifest, zeroWitness }) == null,
                "oversized settings fail before serialization");
            Set(outManifest, "Settings", One("ModSetting", worldName));
            Assert(compareCapture.Invoke(null, new[] { New("ModManifestMsg"), zeroWitness }) == null &&
                compareCapture.Invoke(null, new[] { outManifest, new string('1', 64) }) == null,
                "empty and nonmatching witness descriptions cannot compare");
            Set(api, "Requirement", Enum.ToObject(requirement, byte.MaxValue));
            Assert(compareCapture.Invoke(null, new[] { outManifest, zeroWitness }) == null,
                "malformed API requirement is refused by the private description");
            // The compiled ModManifest DTO is the decoder registered by
            // Protocol.ReadBody. Invoke it directly for the negative case:
            // the enclosing Protocol logger has no Unity/BepInEx initialization.
            var badWriter = (NetDataWriter)protocol.GetMethod("Write", all).Invoke(null, new[] { outManifest });
            var badReader = new NetDataReader(badWriter.CopyData());
            Assert(Enum.ToObject(Find("MsgType"), badReader.GetByte()).ToString() == "ModManifest",
                "ordinary malformed packet still uses the real manifest kind");
            try
            {
                Call(New("ModManifestMsg"), "Deserialize", badReader);
                throw new Exception("ordinary manifest decoder accepted an invalid API requirement");
            }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure &&
                failure.Message == "Invalid ModRequirementPolicy")
            { }
            Set(api, "Requirement", Enum.Parse(requirement, "WorldCritical"));

            // Pure recorder: no host, peer/socket, auth, world, or active game.
            byte[] serializedOffer = ((NetDataWriter)protocol.GetMethod("Write", all).Invoke(null, new[] { normalDecoded })).CopyData();
            var token = new object();
            var peerToken = new object();
            var sessionToken = new object();
            var messageToken = new object();
            var otherToken = new object();
            bool fresh = true;
            var recorder = New("EmbeddedUnityOfferRecorder", (Func<bool>)(() => fresh));
            var offerType = Find("EmbeddedUnityOfferRecorder").GetNestedType("Offer", BindingFlags.NonPublic);
            var expected = offerType.GetConstructors(all).Single().Invoke(new object[] {
                token, peerToken, sessionToken, sessionId, player, "world", 22UL, sentShape });
            object Read(object ticket, object peerId, object ownerSession, uint id) =>
                Call(recorder, "Read", ticket, peerId, ownerSession, id, player, "world", 22UL);
            var arm = Call(recorder, "TryArm", expected, messageToken);
            Assert(arm != null && Call(recorder, "FindArm", otherToken, sessionId, messageToken) == null &&
                Call(recorder, "FindArm", peerToken, sessionId + 1, messageToken) == null &&
                Call(recorder, "FindArm", peerToken, sessionId, otherToken) == null &&
                Read(token, peerToken, sessionToken, sessionId) == null,
                "different peer/session/message and arm alone do not establish a returned send call");
            ((IDisposable)arm).Dispose();
            var currentArm = Call(recorder, "TryArm", expected, messageToken);
            Call(recorder, "ObserveSendReturned", arm, peerToken, serializedOffer, serializedOffer.Length);
            Call(recorder, "ObserveSendReturned", currentArm, otherToken, serializedOffer, serializedOffer.Length);
            Call(recorder, "ObserveSendReturned", currentArm, peerToken, serializedOffer, serializedOffer.Length - 1);
            var changedBytes = (byte[])serializedOffer.Clone();
            changedBytes[changedBytes.Length - 1] ^= 1;
            Call(recorder, "ObserveSendReturned", currentArm, peerToken, changedBytes, changedBytes.Length);
            Assert(Read(token, peerToken, sessionToken, sessionId) == null,
                "stale arm, wrong peer, truncated and equal-length altered bytes never record");
            Call(recorder, "ObserveSendReturned", currentArm, peerToken, serializedOffer, serializedOffer.Length);
            ((IDisposable)currentArm).Dispose();
            Assert(ReferenceEquals(Read(token, peerToken, sessionToken, sessionId), expected) &&
                Read(otherToken, peerToken, sessionToken, sessionId) == null &&
                Read(token, peerToken, otherToken, sessionId) == null &&
                Call(recorder, "TryArm", expected, otherToken) == null,
                "a returned send call records the exact tuple once; no replacement record");
            Call(recorder, "ObserveDisconnected", otherToken);
            Assert(Read(token, peerToken, sessionToken, sessionId) != null, "unrelated disconnect never clears evidence");
            fresh = false;
            Assert(Read(token, peerToken, sessionToken, sessionId) == null, "expiry irreversibly drops evidence");
            fresh = true;
            Assert(Call(recorder, "TryArm", expected, messageToken) == null, "expired generation cannot be reused");

            object disconnectedRecorder = New("EmbeddedUnityOfferRecorder", (Func<bool>)(() => fresh));
            var disconnectedArm = Call(disconnectedRecorder, "TryArm", expected, messageToken);
            Call(disconnectedRecorder, "ObserveSendReturned", disconnectedArm, peerToken, serializedOffer, serializedOffer.Length);
            ((IDisposable)disconnectedArm).Dispose();
            Call(disconnectedRecorder, "ObserveDisconnected", peerToken);
            Assert(Call(disconnectedRecorder, "Read", token, peerToken, sessionToken, sessionId,
                player, "world", 22UL) == null && Call(disconnectedRecorder, "TryArm", expected, messageToken) == null,
                "exact disconnect removes evidence and cannot reopen the observation generation");

            object reentrant = null;
            bool closeDuringFreshness = false;
            int freshnessCalls = 0;
            reentrant = New("EmbeddedUnityOfferRecorder", (Func<bool>)(() =>
            {
                freshnessCalls++;
                if (closeDuringFreshness) Call(reentrant, "Close");
                return true;
            }));
            var reentrantArm = Call(reentrant, "TryArm", expected, messageToken);
            Call(reentrant, "ObserveSendReturned", reentrantArm, peerToken, serializedOffer, serializedOffer.Length);
            ((IDisposable)reentrantArm).Dispose();
            closeDuringFreshness = true;
            Assert(Call(reentrant, "Read", token, peerToken, sessionToken, sessionId, player, "world", 22UL) == null,
                "a reentrant Close returning fresh cannot expose the former record");
            int callsAtClose = freshnessCalls;
            Call(reentrant, "Close");
            Assert(Call(reentrant, "TryArm", expected, messageToken) == null && freshnessCalls == callsAtClose &&
                Find("EmbeddedUnityOfferRecorder").GetField("_fresh", all).GetValue(reentrant) == null,
                "idempotent Close releases the predicate and never invokes it again");

            var peer = New("WorldClientSession");
            Set(peer, "SessionId", sessionId);
            Set(peer, "Stage", Enum.Parse(Find("PeerJoinStage"), "CheckingMods"));
            Set(peer, "PendingAuthHello", hello);
            Set(peer, "PendingAuthPlayerId", player);
            Set(peer, "PendingAuthPubKeyHex", key);
            Set(peer, "OfferedModCatalog", offer);
            var method = Find("EmbeddedUnityOwnerJoinCut").GetMethod("CaptureOrdinaryOffer", all);
            string approved = new string('0', 64);
            object Capture(object selected, object selectedRoute, string digest) =>
                method.Invoke(null, new[] { candidate, pin, selected, life, selectedRoute, peer, digest });
            Assert(Capture(otherSlot, route, approved) == null &&
                Capture(samePin, New("EmbeddedOwnerRoute"), approved) == null &&
                Capture(samePin, route, new string('1', 64)) == null,
                "wrong profile, independently created route and wrong catalog digest are denied");
            var independentPeer = New("WorldClientSession");
            Set(independentPeer, "SessionId", sessionId);
            object Evidence() => New("EmbeddedUnityOwnerJoinEvidence", candidate, pin, samePin, life, route, peer, approved);
            bool Seen(object evidence) => (bool)evidence.GetType().GetProperty(
                "HasHistoricalOrdinaryCapabilityEvidence", all).GetValue(evidence);
            var exactEvidence = Evidence();
            var wrongEvidence = Evidence();
            var faultEvidence = Evidence();
            Call(exactEvidence, "ObserveActualOffer", peer);
            Call(wrongEvidence, "ObserveActualOffer", independentPeer);
            clockFault = true;
            Call(faultEvidence, "ObserveActualOffer", peer);
            clockFault = false;
            Call(faultEvidence, "ObserveActualOffer", peer);
            Assert(!Seen(exactEvidence) && !Seen(wrongEvidence) && !Seen(faultEvidence),
                "offer alone cannot publish ordinary capability evidence");
            object cut = Capture(samePin, route, approved);
            Assert(cut != null, "exact read-only owner offer can be captured without network");
            Set(peer, "PendingAuthHello", null);
            Set(peer, "OfferedModCatalog", null);
            bool Same(object expected, object session, object acceptedOffer, object normalHello,
                object acceptedPin = null, string ordinaryKey = null)
                => (bool)Call(cut, "IsSameAcceptedOffer", expected, acceptedPin ?? samePin, route, session,
                    normalHello, player, ordinaryKey ?? key, acceptedOffer);
            var otherPeer = New("WorldClientSession");
            Set(otherPeer, "SessionId", sessionId);
            Assert(Same(candidate, peer, offer, hello) && !Same(replacement, peer, offer, hello) &&
                !Same(candidate, otherPeer, offer, hello) && !Same(candidate, peer, New("ServerModCatalogSnapshot"), hello) &&
                !Same(candidate, peer, offer, null) && !Same(candidate, peer, offer, hello, otherSlot) &&
                !Same(candidate, peer, offer, hello, samePin, new string('b', 64)),
                "only same current exact candidate, peer, approved offer, re-pinned slot and ordinary identity survive");
            Call(exactEvidence, "ObserveActualOrdinaryCapabilities", independentPeer, hello, player, key, offer);
            Call(wrongEvidence, "ObserveActualOrdinaryCapabilities", peer, hello, player, key, offer);
            Call(faultEvidence, "ObserveActualOrdinaryCapabilities", peer, hello, player, key, offer);
            Assert(!Seen(exactEvidence) && !Seen(wrongEvidence) && !Seen(faultEvidence),
                "unassociated or faulted evidence stays absent without changing the route");
            Call(exactEvidence, "ObserveActualOrdinaryCapabilities", peer, hello, player, key, offer);
            Assert(Seen(exactEvidence), "the mutually associated original offer and ordinary caps are recorded");
            tick = 11;
            Assert(Same(candidate, peer, offer, hello), "inspection within window");
            tick = 9;
            Assert((bool)Call(life, "MaintainsPendingRoute", route, sessionId),
                "optional future-time observation cannot update the ordinary lifecycle clock watermark");

            var oldHash = Get(file, "Hash");
            Set(file, "Hash", Enumerable.Repeat((byte)1, 32).ToArray());
            Assert(!Same(candidate, peer, offer, hello), "mutated offer rejected even with same object identity");
            Set(file, "Hash", oldHash);
            Assert((bool)Call(life, "ObserveDisconnect", route, sessionId) &&
                !Same(candidate, peer, offer, hello), "exact transport teardown invalidates the capture");
            Assert(!Equals(Get(peer, "Stage"), Enum.Parse(Find("PeerJoinStage"), "Playing")),
                "observation does not advance ordinary admission or Playing");
        });
    }
}
