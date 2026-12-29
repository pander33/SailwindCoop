using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyDedicatedTradeProfile(string temp)
    {
        const string world = "Harbour";
        Guid epoch1 = TradeWorldIdentity.DeriveDedicated(world, 1);
        Guid epoch2 = TradeWorldIdentity.DeriveDedicated(world, 2);
        Assert(epoch1 == TradeWorldIdentity.Derive(world) && epoch1 != epoch2 &&
            TradeWorldIdentity.MatchesDedicated(world, 2, epoch2) &&
            !TradeWorldIdentity.MatchesDedicated(world, 2, epoch1) &&
            !TradeWorldIdentity.MatchesDedicated("Another harbour", 2, epoch2) &&
            !TradeWorldIdentity.MatchesDedicated(world, 0, epoch1),
            "Only the authenticated current world and epoch can send trade effects; epoch 1 retains its old wire value");

        Assert(!DedicatedItemPolicy.CanReverseRejectedCargoWallet(true, true) &&
            !DedicatedItemPolicy.CanReverseRejectedCargoWallet(true, false) &&
             DedicatedItemPolicy.CanReverseRejectedCargoWallet(false, true) &&
            !DedicatedItemPolicy.CanReverseRejectedCargoWallet(false, false),
            "Neither a hot nor cold Dedicated rejection may reverse a wallet not linked to its trade receipt");

        WithRuntimeAssembly(asm =>
        {
            string directory = Path.Combine(temp, "dedicated-trade-review");
            Directory.CreateDirectory(directory);
            string classic = Path.Combine(directory, "coop_profile.dat");
            File.WriteAllText(classic, "stand-in for untouched classic profile");
            byte[] baseline = File.ReadAllBytes(classic);

            const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
            Type storeType = asm.GetType("SailwindCoop.Sync.DedicatedTradeProfile", true);
            Type tradeType = asm.GetType("SailwindCoop.Net.TradePurchaseMsg", true);
            Type saleType = asm.GetType("SailwindCoop.Sync.TradeSaleJournal+Sale", true);
            Guid player = Guid.NewGuid();
            Guid otherPlayer = Guid.NewGuid();
            string PathFor(string slot, Guid actor) => (string)storeType.GetMethod("PathFor", staticMembers)
                .Invoke(null, new object[] { directory, slot, epoch1, actor });
            string path = PathFor("coop-trades", player);
            Assert(path != PathFor("coop-trades", otherPlayer) && path != PathFor("coop-trades-1", player) &&
                path != classic, "Dedicated journals must be isolated by slot and player, separate from Classic");

            object Open(Guid scope, Func<Dictionary<string, string>> legacy = null) =>
                storeType.GetMethod("Open", staticMembers).Invoke(null, new object[] { path, epoch1, scope, legacy });
            object Field(object o, string key) => o.GetType().GetField(key, members).GetValue(o);
            IList Cargo(object store, string key) => (IList)Field(Field(store, "Cargo"), key);
            IDictionary Sales(object store, string key) => (IDictionary)Field(Field(store, "Sales"), key);
            object NewTrade(Guid scope, Guid id)
            {
                object trade = Activator.CreateInstance(tradeType);
                tradeType.GetField("World").SetValue(trade, scope);
                tradeType.GetField("Trade").SetValue(trade, id);
                return trade;
            }
            object NewSale(Guid scope)
            {
                object sale = Activator.CreateInstance(saleType, nonPublic: true);
                saleType.GetField("World", members).SetValue(sale, scope);
                return sale;
            }
            void Save(object store) => storeType.GetMethod("Save", members).Invoke(store, null);
            bool Observe(object store, uint bubble, uint epoch, uint leader) =>
                (bool)storeType.GetMethod("ObserveAuthority", members).Invoke(store, new object[] { bubble, epoch, leader });
            bool HasCargo(IList rows, Guid id) => rows.Cast<object>().Any(row => (Guid)tradeType.GetField("Trade").GetValue(row) == id);

            Guid legacyMatch = Guid.NewGuid(), legacyOther = Guid.NewGuid(), pendingSale = Guid.NewGuid();
            Guid older = Guid.NewGuid(), next = Guid.NewGuid(), later = Guid.NewGuid();
            bool Dispatch(object store, Guid id, float now) =>
                (bool)storeType.GetMethod("TryBeginDispatch", members).Invoke(store, new object[] { id, now });
            bool Expire(object store, float now) =>
                (bool)storeType.GetMethod("ReviewExpiredDispatches", members).Invoke(store, new object[] { now });
            Dictionary<string, string> Legacy()
            {
                var old = new TradeSaleJournal();
                old.Pending[legacyMatch] = new TradeSaleJournal.Sale { World = epoch1, Instance = 203 };
                old.Pending[legacyOther] = new TradeSaleJournal.Sale { World = Guid.NewGuid(), Instance = 804 };
                var data = new Dictionary<string, string>();
                old.SaveProfile(data);
                return data;
            }

            object first = Open(epoch1, Legacy);
            Assert(Sales(first, "Pending").Count == 0 && Sales(first, "NeedsReconciliation").Contains(legacyMatch) &&
                !Sales(first, "NeedsReconciliation").Contains(legacyOther), "Legacy entries may be copied only for this world and never replayed");
            Cargo(first, "Pending").Add(NewTrade(epoch1, older));
            Sales(first, "Pending").Add(pendingSale, NewSale(epoch1));
            Save(first);

            Assert(!Observe(first, 0, 0, 0) && Observe(first, 2, 1, 5) && Observe(first, 2, 1, 5) &&
                HasCargo(Cargo(first, "Pending"), older) && Sales(first, "Pending").Contains(pendingSale),
                "The running session keeps its same-epoch operations in flight");
            object resumed = Open(epoch1);
            Assert(Cargo(resumed, "Pending").Count == 0 && Sales(resumed, "Pending").Count == 0 &&
                HasCargo(Cargo(resumed, "NeedsReconciliation"), older) && Sales(resumed, "NeedsReconciliation").Contains(pendingSale),
                "A cold or in-place restart cannot replay uncertain same-epoch effects");
            Cargo(resumed, "Pending").Add(NewTrade(epoch1, next));
            Save(resumed);
            Assert(HasCargo(Cargo(resumed, "Pending"), next) && HasCargo(Cargo(resumed, "NeedsReconciliation"), older),
                "A second transaction after cold start must not overwrite the previous review");

            object replaced = Open(epoch2);
            Assert(Cargo(replaced, "Pending").Count == 0 && Sales(replaced, "Pending").Count == 0 &&
                HasCargo(Cargo(replaced, "NeedsReconciliation"), older) &&
                HasCargo(Cargo(replaced, "NeedsReconciliation"), next) &&
                Sales(replaced, "NeedsReconciliation").Contains(pendingSale), "Replacement preserves pending data as review only");
            // FishCatch is interactive; a wallet sale can use the market lane before the leader
            // has seen the authored purchase. There is deliberately no retry after a real send.
            object walletStore = Open(epoch2);
            Assert(Observe(walletStore, 3, 1, 7), "verified wallet authority");
            Guid author = Guid.NewGuid(), saleId = Guid.NewGuid();
            object WalletSale(Guid auth)
            {
                object sale = NewSale(epoch2);
                saleType.GetField("Author", members).SetValue(sale, auth);
                saleType.GetField("Prefab", members).SetValue(sale, 82);
                saleType.GetField("WalletTrade", members).SetValue(sale, true);
                return sale;
            }
            bool BindWallet(Guid auth, int prefab, int instance, float now = 20f) => (bool)storeType
                .GetMethod("BindWalletSale", members).Invoke(walletStore, new object[] { auth, prefab, instance, now });
            object walletSale = WalletSale(author);
            Sales(walletStore, "Pending").Add(saleId, walletSale);
            Assert(!Dispatch(walletStore, saleId, 10f) && !Dispatch(walletStore, saleId, 11f),
                "wallet sale left the outbox before its authored purchase received its real item ID");
            var authored = new ItemAuthoring<object>();
            var localItem = new object();
            authored.Add(18, localItem, 82, author);
            Assert(authored.MarkSoldBeforeBind(localItem, 82, true, out var sold) && sold == author &&
                !authored.TakeSoldBeforeBind(5, 3, 18, 82, 402, out _, out _) &&
                !authored.TakeSoldBeforeBind(3, 3, 18, 83, 402, out _, out _) &&
                authored.TakeSoldBeforeBind(3, 3, 18, 82, 402, out bool durable, out var granted) &&
                durable && granted == author, "an unrelated grant must not release the sold local item");
            Assert(!BindWallet(Guid.NewGuid(), 82, 402) && !BindWallet(author, 83, 402) && !BindWallet(author, 82, 0)
                && BindWallet(author, 82, 402) && (int)Field(walletSale, "Instance") == 402,
                "only the corresponding purchase grant binds a pre-sold wallet item");
            Assert(Dispatch(walletStore, saleId, 20f) && !BindWallet(author, 82, 402)
                && !Dispatch(walletStore, saleId, 21f) && !Expire(walletStore, 41f),
                "exact grant releases one send and duplicate grants cannot re-arm it or reuse the waiting deadline");
            Guid absentGrant = Guid.NewGuid(), missingAuthor = Guid.NewGuid();
            Sales(walletStore, "Pending").Add(absentGrant, WalletSale(missingAuthor));
            Assert(!Dispatch(walletStore, absentGrant, 41f) && Expire(walletStore, 72f)
                && Sales(walletStore, "NeedsReconciliation").Contains(absentGrant)
                && !BindWallet(missingAuthor, 82, 403) && !Dispatch(walletStore, absentGrant, 73f),
                "missing or late grant ends in existing reconciliation, never an unknown money redelivery");

            // Gameplay packets are polled before TickTradeSales. A grant at or beyond the
            // deadline must not reopen an expired money operation just because Expire is next.
            foreach (float grantTime in new[] { 110f, 111f })
            {
                Guid expiredId = Guid.NewGuid(), expiredAuthor = Guid.NewGuid();
                Sales(walletStore, "Pending").Add(expiredId, WalletSale(expiredAuthor));
                Assert(!Dispatch(walletStore, expiredId, 80f) &&
                    !BindWallet(expiredAuthor, 82, 404, grantTime) && Expire(walletStore, grantTime) &&
                    Sales(walletStore, "NeedsReconciliation").Contains(expiredId) &&
                    !Dispatch(walletStore, expiredId, grantTime + 1f),
                    "a grant at/after the wait deadline revived a wallet sale before the next expiry tick");
            }

            Guid timelyId = Guid.NewGuid(), timelyAuthor = Guid.NewGuid();
            Sales(walletStore, "Pending").Add(timelyId, WalletSale(timelyAuthor));
            Assert(!Dispatch(walletStore, timelyId, 120f) && BindWallet(timelyAuthor, 82, 405, 149.9f) &&
                !Expire(walletStore, 150f) && Dispatch(walletStore, timelyId, 150f) && !Dispatch(walletStore, timelyId, 151f),
                "a timely grant remains valid even when the next send tick falls past the binding deadline");

            Guid rotated = Guid.NewGuid();
            Assert(Observe(replaced, 3, 1, 7), "First verified assignment can start trade");
            Cargo(replaced, "Pending").Add(NewTrade(epoch2, rotated));
            Assert(Observe(replaced, 3, 1, 7) && HasCargo(Cargo(replaced, "Pending"), rotated), "Same authority preserves the in-flight row");
            Assert(Dispatch(replaced, rotated, 1f) && !Dispatch(replaced, rotated, 2f),
                "A batch may dispatch only once even with the same locally observed leader");
            Assert(Observe(replaced, 3, 2, 8) && !HasCargo(Cargo(replaced, "Pending"), rotated) &&
                HasCargo(Cargo(replaced, "NeedsReconciliation"), rotated) && !Dispatch(replaced, rotated, 4f),
                "A new leader must not receive the old leader’s pending effects");
            Cargo(replaced, "Pending").Add(NewTrade(epoch2, later));
            Guid uncertainSale = Guid.NewGuid();
            Sales(replaced, "Pending").Add(uncertainSale, NewSale(epoch2));
            Assert(Dispatch(replaced, later, 10f) && !Dispatch(replaced, later, 11f) &&
                Dispatch(replaced, uncertainSale, 10f) && !Dispatch(replaced, uncertainSale, 11f) &&
                !Expire(replaced, 39f) && Expire(replaced, 40f) &&
                !Dispatch(replaced, later, 41f) && !Dispatch(replaced, uncertainSale, 41f) &&
                Sales(replaced, "NeedsReconciliation").Contains(uncertainSale) &&
                HasCargo(Cargo(replaced, "NeedsReconciliation"), later) && !HasCargo(Cargo(replaced, "Pending"), later),
                "A missing receipt moves one-shot batches and individual sales to review, never back to dispatch");
            Save(replaced);
            object restarted = Open(epoch2);
            Assert(Cargo(restarted, "Pending").Count == 0 && HasCargo(Cargo(restarted, "NeedsReconciliation"), later) &&
                HasCargo(Cargo(restarted, "NeedsReconciliation"), older) &&
                baseline.SequenceEqual(File.ReadAllBytes(classic)), "Restart keeps old reviews, the new replay queue and Classic unchanged");
        });

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var spawns = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync").Methods
                .Where(m => m.Name == "OnSpawnObject" && m.HasBody).SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as MethodReference).Where(m => m != null).Select(m => m.Name).ToList();
            Assert(spawns.IndexOf("TakeSoldBeforeBind") >= 0 && spawns.IndexOf("BindWalletSale") > spawns.IndexOf("TakeSoldBeforeBind"),
                "the verified local author grant must release the wallet sale at the actual spawn entry point");
            Assert(spawns[spawns.IndexOf("BindWalletSale") - 1] == "get_unscaledTime",
                "the spawn callback must evaluate the binding deadline with the same clock as the outbox tick");
            var route = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.WorldServer.WorldServerHost")
                .Methods.Single(m => m.Name == "OnPacketReceived");
            Assert(route.Body.Instructions.Count(i => i.Operand is MethodReference m && m.Name == "MatchesDedicated") == 2,
                "Both existing Dedicated trade messages must pass the verified world/epoch gate before entering the leader route");
        }
    }
}
