using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2CompatSessionClock()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var npc = plugin.MainModule.Types.Single(t => t.Name == "BetterNpcBoatsCompat");
        var pets = plugin.MainModule.Types.Single(t => t.Name == "FurstMateCompat");
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition m, string owner, string name) => m.Body.Instructions.Any(i =>
            i.Operand is MethodReference call && call.DeclaringType.Name == owner && call.Name == name);
        void Require(TypeDefinition type, string method, string owner, string name)
            => Assert(Calls(Find(type, method), owner, name), type.Name + "." + method + " missing " + owner + "." + name);
        foreach (var adapter in new[] { npc, pets })
        {
            Require(adapter, "get_Clock", "CoopBehaviour", "get_SessionClock");
            Assert(!adapter.Methods.Concat(adapter.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions).Any(i =>
                    i.Operand is FieldReference f && f.DeclaringType.Name == "CoopNet" && f.Name == "Clock"),
                adapter.Name + " still reads the Classic carrier clock");
        }
        Require(npc, "TickHost", "NetClock", "get_ServerTick");
        Require(npc, "TickHost", "SessionGateway", "SendMod");
        Require(npc, "OnRemote", "BetterNpcBoatsCompat", "get_ClientActive");
        Require(npc, "OnRemote", "NetClock", "get_LocalTimeMs");
        Require(npc, "OnRemote", "NetClock", "get_OffsetMs");
        Require(npc, "ApplyRemote", "NetClock", "get_LocalTimeMs");
        Require(npc, "ApplyRemote", "NetClock", "get_OffsetMs");
        Require(pets.NestedTypes.Single(t => t.Name == "PetPlayback"), "Apply", "NetClock", "get_ServerTimeMs");
        Require(pets, "Send", "SessionGateway", "SendMod");
        Require(pets, "ReplyDogPurchase", "SessionGateway", "Send");
        Require(pets, "QueryDogPurchase", "DogPurchaseJournal", "QueryResult");
        Require(pets, "QueryDogPurchase", "SessionGateway", "get_IsDedicatedPlaying");
        Require(pets, "SettleDogPurchase", "FurstMatePurchaseOutcome", "IsWitnessed");
        Require(pets, "SettleDogPurchase", "SessionGateway", "get_IsDedicatedActive");
        Require(pets, "Tick", "FurstMateCompat", "PendingWorldMatchesCurrentScope");
        Require(pets, "OnAuthorityChanged", "FurstMateCompat", "PendingWorldMatchesCurrentScope");
        Require(pets, "OnWorld", "FurstMateCompat", "CapturePendingWorldScope");
        Require(pets, "DrivePet", "FurstMateAudioPolicy", "ShouldReplayDogLoop");
        Require(pets, "OnEvent", "FurstMateAudioPolicy", "ShouldReplaySolitudeHowl");
        foreach (var method in new[] { "DrivePet", "OnEvent" })
            Assert(Find(pets, method).Body.Instructions.Any(i => i.Operand is FieldReference f &&
                f.DeclaringType.Name == "GameState" && f.Name == "sleeping"),
                "replicated dog audio respects local sleep, not only the simulator's sleep");
        Assert(!Find(pets, "Tick").Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stsfld &&
            i.Operand is FieldReference f && f.Name == "_dogPurchaseWorld"),
            "provisional purchase world is not installed without the server's canonical frame");
        foreach (var method in new[] { "Send", "ReplyDogPurchase" })
        {
            Require(pets, method, "FurstMateCompat", "get_Clock");
            Require(pets, method, "FurstMateCompat", "CreateMessage");
        }
        Require(pets, "get_Host", "SessionGateway", "IsHostOrBubbleLeader");
        Require(pets, "get_GuestWorld", "FurstMateCompat", "get_SyncEnabled");
        Require(pets, "get_GuestWorld", "FurstMateCompat", "get_Host");
        Require(pets, "get_GuestWorld", "SessionGateway", "get_IsDedicatedCatchingUp");
        Require(pets, "get_GuestWorld", "SessionGateway", "HasRemoteModFeature");
        Require(pets, "GuestSkipPrefix", "FurstMateCompat", "get_GuestWorld");
        Assert(Find(pets, "GuestSkipPrefix").Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ceq),
            "without a negotiated guest world the vendor's original load runs");
        Assert(!pets.Methods.Any(m => m.Name == "get_IsClassicHost" || m.Name == "ResyncTo" || m.Name == "PrepareHostSave") &&
            !Find(pets, "get_GuestWorld").Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.DeclaringType.Name == "SaveTransferSync"),
            "pet bootstrap belongs to negotiated WorldServer catch-up, not a local save transfer");
        Require(coop, "ResetClientSession", "NetClock", "Reset");
        Require(coop, "TeardownSession", "FurstMateCompat", "Reset");
        Require(coop, "TeardownSession", "BetterNpcBoatsCompat", "Reset");

        Require(pets, "CreateMessage", "FurstMatePacket", "Write");
        Assert(Find(pets, "CreateMessage").Body.Instructions.Any(i => i.Operand is MethodReference ctor && ctor.Name == ".ctor" && ctor.DeclaringType.Name == "PetRequestMsg") &&
            Find(pets, "CreateMessage").Body.Instructions.Any(i => i.Operand is MethodReference ctor && ctor.Name == ".ctor" && ctor.DeclaringType.Name == "PetStateMsg"),
            "the existing wrapper must keep both pet request and state envelopes");

        WithRuntimeAssembly(asm =>
        {
            var audioPolicy = asm.GetType("SailwindCoop.Sync.FurstMateAudioPolicy", true);
            var dogLoop = audioPolicy.GetMethod("ShouldReplayDogLoop", BindingFlags.Static | BindingFlags.NonPublic);
            var howl = audioPolicy.GetMethod("ShouldReplaySolitudeHowl", BindingFlags.Static | BindingFlags.NonPublic);
            bool Loop(bool sleeping, bool petting, bool stormy, bool severe, string sound) =>
                (bool)dogLoop.Invoke(null, new object[] { sleeping, petting, stormy, severe, sound });
            Assert(!Loop(true, false, true, false, "pant") && !Loop(true, false, false, true, "pant"),
                "a sleeping follower does not replay the awake simulator's storm or severe-weather pant");
            Assert(Loop(false, false, true, true, "pant") && Loop(true, true, true, true, "pant") &&
                Loop(true, false, false, false, "pant") && Loop(true, false, true, true, "growl") &&
                !Loop(false, false, false, false, ""),
                "awake pant, petting pant, non-storm loops and pirate warnings retain their existing policy");
            Assert(!(bool)howl.Invoke(null, new object[] { true }) && (bool)howl.Invoke(null, new object[] { false }),
                "the old direct solitude-howl playback observes the same local sleep condition as the vendor");
            var classifier = asm.GetType("SailwindCoop.Net.FurstMatePurchaseOutcome", true)
                .GetMethod("IsWitnessed", BindingFlags.Static | BindingFlags.NonPublic);
            bool Witnessed(bool success, string result) => (bool)classifier.Invoke(null, new object[] { success, result });
            Assert(!Witnessed(false, "The dog purchase did not reach the host.") &&
                Witnessed(false, "The dog is no longer available for this boat.") && Witnessed(true, "bought"),
                "an old server's synthetic refusal is not an authoritative outcome, but real refusals and successes are");
            var resultJournal = asm.GetType("SailwindCoop.Sync.DogPurchaseJournal", true);
            var query = resultJournal.GetMethod("QueryResult", BindingFlags.Static | BindingFlags.NonPublic);
            var record = resultJournal.GetMethod("RecordResult", BindingFlags.Static | BindingFlags.NonPublic);
            Guid purchaseWorld = Guid.NewGuid(), purchase = Guid.NewGuid(), failedPurchase = Guid.NewGuid();
            var state = new System.Collections.Generic.Dictionary<string, string>();
            object Query(Guid id, bool closeMissing) => query.Invoke(null, new object[] { state, purchaseWorld, id, closeMissing });
            Assert(Query(purchase, false) == null && state.Count == 0,
                "a Dedicated simulator missing its journal must keep a purchase unknown without inventing a refusal");
            record.Invoke(null, new object[] { state, purchaseWorld, purchase, true, "bought" });
            record.Invoke(null, new object[] { state, purchaseWorld, failedPurchase, false, "declined" });
            Assert(Equals(Query(purchase, false), "1bought") && Equals(Query(failedPurchase, false), "0declined"),
                "known Dedicated success and actual refusal still recover");
            Assert(Equals(Query(Guid.NewGuid(), true), "0The dog purchase did not reach the host.") && state.Count == 3,
                "legacy non-Dedicated close-missing behavior is retained");

            var runtimePets = asm.GetType("SailwindCoop.Sync.FurstMatePacket", true);
            var clockType = asm.GetType("SailwindCoop.Net.NetClock", true);
            var make = runtimePets.GetMethod("Write", BindingFlags.Static | BindingFlags.NonPublic);
            var clock = Activator.CreateInstance(clockType);
            long Time(string property) => (long)clockType.GetProperty(property).GetValue(clock);
            long now = Time("LocalTick");
            clockType.GetMethod("OnReply", new[] { typeof(long), typeof(long), typeof(long) })
                .Invoke(clock, new object[] { now, now + 8000, now });
            ReadWire(expectShift: true);
            clockType.GetMethod("Reset").Invoke(clock, null);
            ReadWire(expectShift: false);

            void ReadWire(bool expectShift)
            {
                long before = Time("ServerTick");
                var data = (byte[])make.Invoke(null, new object[] { clock, (byte)10,
                    new Action<BinaryWriter>(w => w.Write(1234)) });
                long after = Time("ServerTick");
                using var reader = new BinaryReader(new MemoryStream(data));
                Assert(reader.ReadByte() == 10,
                    "pet request kind/wire prefix changed");
                long tick = reader.ReadInt64();
                double offset = (double)clockType.GetProperty("OffsetMs").GetValue(clock);
                Assert(tick >= before && tick <= after && (offset > 7000) == expectShift &&
                    reader.ReadInt32() == 1234 && reader.BaseStream.Position == reader.BaseStream.Length,
                    "pet packet must retain the canonical composed tick and body across reset");
            }
        });
    }
}
