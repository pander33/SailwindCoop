using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // The login logic itself runs against a real server in WorldServerSmoke ("Secure client", "Secure join").
    // This keeps the game client on it.
    private static void VerifySecureClientLogin()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var session = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
        MethodReference[] CallsOf(string method) => session.Methods.Single(m => m.Name == method).Body.Instructions
            .Select(i => i.Operand as MethodReference).Where(m => m != null).ToArray();

        var managers = session.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.Name == "NetManager")
            .Select(i => new { Method = m, Ctor = (MethodReference)i.Operand })).ToArray();
        Assert(managers.Length == 2 && managers.All(m => m.Ctor.Parameters.Count == 2 &&
            CallsOf(m.Method.Name).Any(c => c.Name == ".ctor" && c.DeclaringType.Name == "SecureClientLogin")),
            "every connection of the game client needs its own encryption layer");

        var connected = CallsOf("LiteNetLib.INetEventListener.OnPeerConnected");
        Assert(connected.Any(c => c.Name == "FirstHello") && !connected.Any(c => c.Name == ".ctor" && c.DeclaringType.Name == "HelloExtMsg"),
            "the open hello must come from the tested builder, without name, key or mods");

        var receive = CallsOf("LiteNetLib.INetEventListener.OnNetworkReceive").Select(c => c.Name).ToList();
        int gate = receive.IndexOf("ReceiveSecureLogin");
        Assert(gate > receive.IndexOf("ReadBody") && gate >= 0 && gate < receive.IndexOf("CaptureWorldServerDrainDeparture") &&
            gate < receive.IndexOf("HandleMessage"), "nothing may be handled before the key exchange");

        var hello = CallsOf("HandleHelloExtAck").Select(c => c.Name).ToList();
        int sign = hello.IndexOf("BuildHelloSignaturePayload");
        Assert(sign > 0 && hello[sign - 1] == "get_Transcript", "the player signature must cover the key exchange");
    }
}
