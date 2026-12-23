using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2WalletComposition()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var wallet = module.GetType("SailwindCoop.Sync.WalletSync");
        var awake = module.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        var actualCtor = awake.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Single(m => m.DeclaringType.FullName == wallet.FullName && m.Name == ".ctor");
        MethodDefinition Find(string name) => wallet.Methods.Single(m => m.Name == name);
        static bool Calls(MethodDefinition m, string owner, string name) =>
            m.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Any(call => call.DeclaringType.Name == owner && call.Name == name);
        Assert(actualCtor.Parameters.Count == 0 &&
            Calls(Find("SendOffer"), "DedicatedClientSession", "SendHandOffer") &&
            Calls(Find("OnWalletState"), "WalletSync", "ApplyDedicatedSnapshot") &&
            Calls(Find("CanConfirmHandTransfer"), "MoneyOfferTerms", "AllowsTake"),
            "standalone wallet construction must not replace the real canonical and exact hand-off routes");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = asm.GetType(wallet.FullName, true);
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var dedType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var msgType = asm.GetType("SailwindCoop.Net.WalletStateMsg", true);
            var gold = Type.GetType("PlayerGold, Assembly-CSharp", true).GetField("currency");
            var playing = Type.GetType("GameState, Assembly-CSharp", true).GetField("playing");
            var current = coopType.GetProperty("Instance");
            var singleton = type.GetProperty("Instance");
            var oldCurrent = current.GetValue(null);
            var oldWallet = singleton.GetValue(null);
            var oldGold = gold.GetValue(null);
            var oldPlaying = playing.GetValue(null);
            object coop = FormatterServices.GetUninitializedObject(coopType);
            var context = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
            object ded = Activator.CreateInstance(dedType, context, null, null, null);
            coopType.GetProperty("Dedicated").SetValue(coop, ded);
            var state = dedType.GetProperty("State");
            var caps = dedType.GetProperty("SupportsExactMoneyOffers", Hidden);
            var exact = type.GetMethod("UsesExactOffer", Hidden);
            var balances = new[] { 70, 5, 6, 8 };
            void Phase(string value) => state.SetValue(ded, Enum.Parse(state.PropertyType, value));
            try
            {
                current.SetValue(null, coop);
                playing.SetValue(null, true);
                gold.SetValue(null, balances);
                var sync = Activator.CreateInstance(type, nonPublic: true);
                string Give() => (string)type.GetMethod("Give").Invoke(sync, new object[] { 41u, 0, 10 });
                caps.SetValue(ded, true);
                Phase("Playing");
                Assert(!(bool)exact.Invoke(sync, null), "provisional Playing may not use exact offers");
                dedType.GetField("_joinCommitted", Hidden).SetValue(ded, true);
                Assert((bool)exact.Invoke(sync, null), "negotiated actual WorldServer offers are exact");

                object authoritative = Activator.CreateInstance(msgType);
                msgType.GetField("Currency").SetValue(authoritative, new[] { 50, 7, 9, 10 });
                type.GetMethod("OnWalletState").Invoke(sync, new[] { authoritative });
                Assert(balances.SequenceEqual(new[] { 50, 7, 9, 10 }) &&
                    ((int[])type.GetField("_dedicatedBaseline", Hidden).GetValue(sync)).SequenceEqual(balances),
                    "the live wallet ingress projects the server's canonical personal balance and resets its baseline");

                // The server moves the money. A local credit would go back to it as a wallet change and count twice.
                var transferType = asm.GetType("SailwindCoop.Net.MoneyTransferMsg", true);
                var pending = (System.Collections.ICollection)type.GetField("_dedicatedPending", Hidden).GetValue(sync);
                var log = new System.Collections.Generic.List<string>();
                string Told(byte currency, bool returned)
                {
                    type.GetProperty("WalletText").SetValue(sync, "-");
                    object transfer = Activator.CreateInstance(transferType);
                    transferType.GetField("FromNetId").SetValue(transfer, 41u);
                    transferType.GetField("Currency").SetValue(transfer, currency);
                    transferType.GetField("Amount").SetValue(transfer, 10);
                    transferType.GetField("Returned").SetValue(transfer, returned);
                    WithPluginLog(asm, log, () => type.GetMethod("OnMoneyTransfer").Invoke(sync, new[] { transfer }));
                    type.GetMethod("FlushDedicatedDelta", Hidden).Invoke(sync, null);
                    Assert(balances.SequenceEqual(new[] { 50, 7, 9, 10 }) && pending.Count == 0,
                        "a transfer notice must not change the wallet: currency " + currency + ", returned " + returned);
                    return (string)type.GetProperty("WalletText").GetValue(sync);
                }
                Assert(Told(0, false).StartsWith("received 10") && Told(0, true).StartsWith("got back 10"), "the player learns about both: " + string.Join("; ", log));
                Assert(Told(9, false) == "-", "an unknown currency is ignored");
                playing.SetValue(null, false);
                Assert(Told(0, false) == "-", "no notice before the wallet exists");
                playing.SetValue(null, true);

                var fee = type.GetMethod("MoveFeeToOwn", Hidden);
                Assert((int)fee.Invoke(sync, new object[] { 0, 5, 1f }) == 5 && balances[0] == 50, "a personal wallet has already paid the fee");
                var crew = type.GetField("_dedicatedShared", Hidden);
                bool CanGive() => (bool)type.GetMethod("CanHandTransferTo", Hidden).Invoke(sync, new object[] { 41u });
                Assert(!(bool)type.GetProperty("Shared").GetValue(sync) && CanGive(), "personal wallets allow giving");
                crew.SetValue(sync, true);
                Assert((bool)type.GetProperty("Shared").GetValue(sync) && !CanGive(), "a crew with one wallet has nothing to hand over");
                crew.SetValue(sync, false);

                Phase("WaitingCatchUp");
                Assert(!(bool)exact.Invoke(sync, null) && Give() == "No active session" && balances[0] == 50,
                    "catch-up neither offers nor debits money");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", Hidden).SetValue(coop, true);
                Assert(!(bool)exact.Invoke(sync, null) && Give() == "No active session" && balances[0] == 50,
                    "a retained world copy cannot fall back to a local debit");
                coopType.GetField("_loadedDedicatedWorldCopy", Hidden).SetValue(coop, false);
                Phase("Idle");
                Assert(!(bool)exact.Invoke(sync, null) && Give() == "No active session" && balances[0] == 50,
                    "Solo has nobody to give money to");
            }
            finally
            {
                current.SetValue(null, oldCurrent);
                singleton.SetValue(null, oldWallet);
                gold.SetValue(null, oldGold);
                playing.SetValue(null, oldPlaying);
            }
        });
    }
}