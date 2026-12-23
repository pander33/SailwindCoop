using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static byte[] ServerKeyOf(byte fill) => Enumerable.Repeat(fill, 32).ToArray();

    private static void TestKnownServerKeys()
    {
        string root = Path.Combine(Path.GetTempPath(), "sailwind-known-servers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "known_servers.txt");
            KnownServerStore Store() => new KnownServerStore(path); // every join reads the file again
            JoinTarget Lan(string host, int port) => new JoinTarget(JoinTransport.Lan, host, port, "p", isDedicated: true);
            string home = KnownServerStore.TargetFor(Lan("Play.Example.org", 7777));

            Assert(home == "udp:play.example.org:7777" && home == KnownServerStore.TargetFor(Lan("play.example.ORG", 7777)) &&
                home != KnownServerStore.TargetFor(Lan("play.example.org", 7778)), "host names ignore case, ports do not match each other");
            Assert(KnownServerStore.TargetFor(new JoinTarget(JoinTransport.Steam, "76561198000012345", 3, "p")) == "relay:76561198000012345:3",
                "a Steam Relay host is known by its account");

            Assert(Store().Check(home, ServerKeyOf(1)) == KnownServerResult.New && !File.Exists(path), "looking must not trust");
            Store().Trust(home, ServerKeyOf(1));
            Assert(Store().Check(home, ServerKeyOf(1)) == KnownServerResult.Match, "a remembered key");
            Assert(Store().Check(home, ServerKeyOf(2)) == KnownServerResult.Changed &&
                Store().Check(home, ServerKeyOf(1)) == KnownServerResult.Match, "another key must be noticed and must not replace the first");
            Store().Trust(home, ServerKeyOf(2));
            Assert(Store().Check(home, ServerKeyOf(2)) == KnownServerResult.Match &&
                Store().Check(home, ServerKeyOf(1)) == KnownServerResult.Changed, "a trusted new key replaces the old one");

            foreach (string local in new[] { "127.0.0.1", "localhost", "::1" })
                Assert(KnownServerStore.TargetFor(Lan(local, 7777)) == null, local + " is this computer");
            Assert(Store().Check(null, ServerKeyOf(9)) == KnownServerResult.NotTracked, "this computer is not tracked");
            Store().Trust(null, ServerKeyOf(9));

            string other = KnownServerStore.TargetFor(Lan("10.0.0.5", 7777));
            Store().Trust(other, ServerKeyOf(3));
            File.WriteAllText(path, "broken line\nudp:x:1\tzz\n" + File.ReadAllText(path) + "\t\n");
            Assert(Store().Check(home, ServerKeyOf(2)) == KnownServerResult.Match && Store().Check(other, ServerKeyOf(3)) == KnownServerResult.Match,
                "a damaged line must not hide the others");

            // An unreadable list must not be overwritten with a single entry.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                bool failed = false;
                try { Store().Trust(home, ServerKeyOf(4)); } catch (IOException) { failed = true; }
                Assert(failed, "a locked list was treated as empty");
            }
            Assert(Store().Check(other, ServerKeyOf(3)) == KnownServerResult.Match, "the locked list lost its entries");

            Assert(LocalInstanceSlot.FormatSlotFileName(KnownServerStore.FileName, 1) != LocalInstanceSlot.FormatSlotFileName(KnownServerStore.FileName, 2),
                "two game copies must not share the list");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void VerifyServerKeyPrompt()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        bool CallsIn(string type, string method, string callee) => plugin.MainModule.Types.Where(t => t.Name == type)
            .SelectMany(t => t.Methods.Concat(t.NestedTypes.SelectMany(n => n.Methods))) // lambdas live in nested types
            .Where(m => (m.Name == method || m.Name.StartsWith("<" + method + ">", StringComparison.Ordinal)) && m.HasBody)
            .Any(m => m.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == callee));

        Assert(CallsIn("CoopBehaviour", "CheckServerKey", "Check") && CallsIn("CoopBehaviour", "CompleteDedicatedJoin", "RememberServerKey"),
            "a key is checked before the login and remembered only after it");
        // A failed read or save of the list must change what happens next, not only reach the log.
        foreach (string method in new[] { "CheckServerKey", "TrustServerKeyAndRetry" })
        {
            var body = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == method).Body;
            var guarded = body.Instructions.Where(i => (i.Operand as MethodReference)?.Name == "Guarded").ToArray();
            Assert(guarded.Length == 1 && guarded[0].Next.OpCode.Code != Mono.Cecil.Cil.Code.Pop, method + " ignores a failed key list");
        }
        Assert(CallsIn("CoopBehaviour", "HandleDedicatedDisconnected", "get_SecureLoginFailed"),
            "a refused key or an open server must stop the automatic reconnect");
        Assert(CallsIn("CoopMenuUI", "DrawServerKeyPrompt", "TrustServerKeyAndRetry") && CallsIn("CoopMenuUI", "DrawServerKeyPrompt", "DismissJoinFailure") &&
            CallsIn("GameMenuUI", "Refresh", "get_NeedsServerKeyPrompt"), "both menus must offer the choice");
        foreach (string reset in new[] { "DismissJoinFailure", "ForgetJoinAttempt", "ApplyActiveClientSlotChanged", "CommitBoundMainMenuDeparture", "DisconnectSession" })
            Assert(CallsIn("CoopBehaviour", reset, "ClearJoinPrompts"), reset + " leaves a stale question");
    }
}
