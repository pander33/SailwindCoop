using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void VerifyDedicatedWorldEpoch(string temp)
    {
        Assert(FastReconnectPolicy.DedicatedEpochMatches(13UL, 13UL) &&
            !FastReconnectPolicy.DedicatedEpochMatches(13UL, 14UL) &&
            !FastReconnectPolicy.DedicatedEpochMatches(0UL, 0UL),
            "identical IDs and template bytes must not allow stale world epochs");

        string connect = SteamJoinLink.FormatServer("127.0.0.1", 5599);
        bool Presence(string token, string link, bool expectedDedicated) =>
            SteamJoinLink.IsCompatiblePresence(token, link, 143, out bool hosting, out bool dedicated, out _) &&
            hosting && dedicated == expectedDedicated;
        Assert(!Presence("142", SteamJoinLink.Format(76561198000000000UL), false) &&
            !Presence("143", SteamJoinLink.Format(76561198000000000UL), false),
            "a friend who advertises no WorldServer cannot be joined on any version");
        Assert(Presence("143|srv:" + connect, "", true) && Presence("143", connect, true) &&
            !Presence("142|srv:" + connect, "", true) && !Presence("143|srv:unparseable", "", true),
            "Dedicated Steam discovery must use its own version and require a valid endpoint");

        WithRuntimeAssembly(asm =>
        {
            string world = Path.Combine(temp, "epoch-replacement");
            Directory.CreateDirectory(world);
            var writerType = asm.GetType("SailwindCoop.WorldServer.CheckpointWriter", true);
            var dbType = asm.GetType("SailwindCoop.WorldServer.WorldDatabase", true);
            var receiptType = asm.GetType("SailwindCoop.WorldServer.OperationReceiptRecord", true);
            var replacementType = asm.GetType("SailwindCoop.Runtime.EmbeddedWorldReplacement", true);
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
            var epoch = dbType.GetField("WorldEpoch");

            void Checkpoint(string path, ulong version)
            {
                object state = dbType.GetMethod("CreateDefault").Invoke(null, new object[] { "world-epoch-fixture" });
                epoch.SetValue(state, version);
                using (var writer = (IDisposable)Activator.CreateInstance(writerType, path))
                {
                    writerType.GetMethod("AcquireWorldLock").Invoke(writer, null);
                    writerType.GetMethod("EnsureTemplate").Invoke(writer, new object[] { null, false });
                    writerType.GetMethod("WriteCheckpoint").Invoke(writer, new[] { state, Array.CreateInstance(receiptType, 0) });
                }
            }

            ulong ReadEpoch()
            {
                var args = new object[] { world, null, null, null };
                Assert((bool)writerType.GetMethod("TryLoadLatestValidReadOnly").Invoke(null, args),
                    "fixture world checkpoint must remain readable");
                return (ulong)epoch.GetValue(args[1]);
            }

            // Exercise the same lock-time choice verification used by the loaded-slot UI.
            var controller = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            string Preview() => (string)controller.GetMethod("ReadSlotCheckpoint", stat).Invoke(null, new object[] { world });
            bool Accepted(string preview)
            {
                try { controller.GetMethod("VerifySlotChoice", stat).Invoke(null, new object[] { world, preview }); return true; }
                catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { return false; }
            }
            Assert(Preview() == null && Accepted(null), "first host should accept an empty directory");
            var guestId = Guid.NewGuid();
            var shipId = Guid.NewGuid();
            var vesselType = asm.GetType("SailwindCoop.WorldServer.VesselRecord", true);
            var cargoType = asm.GetType("SailwindCoop.WorldServer.ItemRecord", true);
            System.Collections.IDictionary Records(object state, string table)
                => (System.Collections.IDictionary)dbType.GetField(table).GetValue(state);
            object hosted = dbType.GetMethod("CreateDefault").Invoke(null, new object[] { "world-epoch-fixture" });
            epoch.SetValue(hosted, 9UL);
            object guest = dbType.GetMethod("GetOrCreatePlayer").Invoke(hosted, new object[] { guestId, "Guest", "", false });
            var wallet = guest.GetType().GetField("Currencies");
            ((int[])wallet.GetValue(guest))[0] = 123;
            object ship = Activator.CreateInstance(vesselType);
            vesselType.GetField("VesselId").SetValue(ship, shipId);
            vesselType.GetField("BoatIndex").SetValue(ship, (ushort)1000);
            vesselType.GetField("OwnerCrewId").SetValue(ship, guest.GetType().GetField("CrewId").GetValue(guest));
            Records(hosted, "Vessels").Add(shipId, ship);
            object cargo = Activator.CreateInstance(cargoType);
            cargoType.GetField("ItemId").SetValue(cargo, 900u);
            cargoType.GetField("VesselId").SetValue(cargo, shipId);
            var placement = cargoType.GetField("Placement");
            placement.SetValue(cargo, Enum.Parse(placement.FieldType, "VesselDeck"));
            Records(hosted, "Items").Add(900u, cargo);
            string choice = null;
            for (int cycle = 0; cycle < 2; cycle++)
            {
                using var writer = (IDisposable)Activator.CreateInstance(writerType, world);
                writerType.GetMethod("AcquireWorldLock").Invoke(writer, null);
                Assert(Accepted(choice), "unchanged slot choice rejected under lock");
                writerType.GetMethod("WriteCheckpoint").Invoke(writer, new[] { hosted, Array.CreateInstance(receiptType, 0) });
                Assert(!Accepted(choice), "stale slot preview allowed replacement");
                choice = Preview();
                Assert(choice != null && Accepted(choice), "valid resume rejected");
                var load = new object[] { world, null, null, null };
                Assert((bool)writerType.GetMethod("TryLoadLatestValidReadOnly").Invoke(null, load), "resume lost checkpoint");
                hosted = load[1];
                Assert((ulong)epoch.GetValue(hosted) == 9UL && Records(hosted, "Vessels").Contains(shipId) &&
                    (Guid)cargoType.GetField("VesselId").GetValue(Records(hosted, "Items")[900u]) == shipId &&
                    ((int[])wallet.GetValue(Records(hosted, "Players")[guestId]))[0] == 123,
                    "resume lost guest wallet, cloned ship or attached cargo");
            }
            const string markerName = ".embedded-replacement.pending";
            string marker = Path.Combine(world, markerName);
            File.WriteAllText(marker, "simulated-interrupted-switch");
            try
            {
                using (var afterCrash = (IDisposable)Activator.CreateInstance(writerType, world))
                {
                    bool blocked = false;
                    try { writerType.GetMethod("AcquireWorldLock").Invoke(afterCrash, null); }
                    catch (TargetInvocationException e) { blocked = e.InnerException is InvalidDataException; }
                    Assert(blocked && ReadEpoch() == 9UL, "restart must refuse an unfinished replacement without changing the prior world");
                }
            }
            finally { File.Delete(marker); }
            byte[] oldTemplate = File.ReadAllBytes(Path.Combine(world, "template.save"));
            using (var live = (IDisposable)Activator.CreateInstance(writerType, world))
            {
                writerType.GetMethod("AcquireWorldLock").Invoke(live, null);
                Assert((ulong)replacementType.GetMethod("NextEpoch", stat).Invoke(null, new object[] { world, live }) == 10UL,
                    "replacement epoch must be derived under the existing world lock");
                object swap = Activator.CreateInstance(replacementType, instance, null, new object[] { world }, null);
                string candidate = (string)replacementType.GetProperty("Candidate", instance).GetValue(swap);
                Checkpoint(candidate, 10);
                replacementType.GetMethod("Install", instance).Invoke(swap, new object[] { 10UL });
                Assert(ReadEpoch() == 10UL && File.ReadAllBytes(Path.Combine(world, "template.save")).SequenceEqual(oldTemplate),
                    "replacing a world with the same template must still advance the persisted epoch");
                Assert(File.Exists(marker), "world must remain marked pending until verification completes");
                replacementType.GetMethod("RollBack", instance).Invoke(swap, new object[] { live });
                Assert(ReadEpoch() == 9UL && !File.Exists(marker), "failed startup must restore the prior checkpoint and clear the marker");

                object success = Activator.CreateInstance(replacementType, instance, null, new object[] { world }, null);
                Checkpoint((string)replacementType.GetProperty("Candidate", instance).GetValue(success), 10);
                replacementType.GetMethod("Install", instance).Invoke(success, new object[] { 10UL });
                replacementType.GetMethod("Complete", instance).Invoke(success, new object[] { 10UL });
                Assert(ReadEpoch() == 10UL && !File.Exists(marker), "verified replacement must clear the marker and keep the new epoch");
            }

            var synth = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            var codec = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", true);
            var encode = codec.GetMethod("Encode");
            var decode = codec.GetMethod("Decode");
            var matches = synth.GetMethod("MatchesDedicatedBootstrap", stat);
            var bootstrapType = encode.GetParameters()[0].ParameterType;
            const string worldId = "world-epoch-fixture";

            object DecodeFixture(int schema, ulong epochValue)
            {
                object source = Activator.CreateInstance(bootstrapType);
                bootstrapType.GetField("SchemaVersion").SetValue(source, schema);
                bootstrapType.GetField("WorldId").SetValue(source, worldId);
                bootstrapType.GetField("WorldEpoch").SetValue(source, epochValue);
                return decode.Invoke(null, new[] { encode.Invoke(null, new[] { source }) });
            }

            bool Matches(object decoded, string id, ulong epochValue)
                => (bool)matches.Invoke(null, new[] { decoded, id, epochValue });
            object current = DecodeFixture(7, 9);
            Assert(Matches(current, worldId, 9), "valid JBOT7 and matching authenticated baseline must pass");
            Assert(!Matches(current, worldId, 10) && !Matches(current, "different-world", 9) &&
                !Matches(current, worldId, 0), "mismatched or unknown Dedicated world baselines must fail");
            Assert(!Matches(DecodeFixture(6, 1), worldId, 1),
                "legacy JBOT must fail strict Dedicated admission even when its inferred epoch matches");
        });

        // Desktop CLR cannot JIT the Unity save-slot ECalls in this method.
        // Verify the exact production gate and both sides of its branch from IL.
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var synth = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClientBootstrapSynthesizer");
            var body = synth.Methods.Single(m => m.Name == "OnJoinBootstrapEnd" && m.Parameters.Count == 4).Body.Instructions;
            bool Calls(Instruction i, string name) => i.Operand is MethodReference call && call.Name == name;
            var gate = body.Single(i => Calls(i, "MatchesDedicatedBootstrap"));
            var decode = body.Single(i => Calls(i, "DecodeForPeer"));
            Assert(decode.Previous.Operand is FieldReference budget && budget.Name == "_largeWorldBootstrap",
                "validate with the negotiated peer item limit");
            Assert(body.IndexOf(gate) > body.IndexOf(decode),
                "validate the decoded JBOT, not a local default");
            Instruction branch = gate.Next;
            Assert(branch.OpCode.Code == Code.Brtrue || branch.OpCode.Code == Code.Brtrue_S ||
                branch.OpCode.Code == Code.Brfalse || branch.OpCode.Code == Code.Brfalse_S,
                "epoch result must immediately select acceptance or rejection");
            bool rejectsOnBranch = branch.OpCode.Code == Code.Brfalse || branch.OpCode.Code == Code.Brfalse_S;
            var branchTarget = (Instruction)branch.Operand;

            HashSet<Instruction> Reach(Instruction start)
            {
                var visited = new HashSet<Instruction>();
                var pending = new Stack<Instruction>();
                pending.Push(start);
                while (pending.Count > 0)
                {
                    var next = pending.Pop();
                    if (next == null || !visited.Add(next)) continue;
                    FlowControl flow = next.OpCode.FlowControl;
                    if (flow == FlowControl.Return || flow == FlowControl.Throw) continue;
                    if (next.Operand is Instruction target) pending.Push(target);
                    if (next.Operand is Instruction[] targets)
                        foreach (var targetInstruction in targets) pending.Push(targetInstruction);
                    if (flow != FlowControl.Branch) pending.Push(next.Next);
                }
                return visited;
            }

            var reject = Reach(rejectsOnBranch ? branchTarget : branch.Next);
            var accept = Reach(rejectsOnBranch ? branch.Next : branchTarget);
            Assert(reject.Any(i => Calls(i, "SendBootstrapFailure")) && reject.Any(i => i.OpCode.Code == Code.Ret),
                "failed epoch check must send failure and return");
            foreach (string effect in new[] { "set_LastBootstrap", "SynthesizeSaveContainer",
                "GetSlotSavePath", "SeedBootstrapItemRevisions", "set_BootstrapReady" })
                Assert(accept.Any(i => Calls(i, effect)) && !reject.Any(i => Calls(i, effect)),
                    "rejected epoch must not reach " + effect);
            bool SendsSuccess(Instruction i) => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference field && field.Name == "SceneLoadOk";
            Assert(accept.Any(SendsSuccess) && !reject.Any(SendsSuccess),
                "rejected epoch must not reach the success acknowledgement");
        }
    }
}
