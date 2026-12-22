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
