using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyNativeShelfCheckoutClient(string smokeRoot)
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var client = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var wire = assembly.GetType("SailwindCoop.Net.NativeShelfCheckoutWire", true);
            int attempts = (int)client.GetField("ShelfStatusAttempts", Hidden).GetRawConstantValue();
            int period = (int)client.GetField("ShelfStatusSeconds", Hidden).GetRawConstantValue();
            int lease = (int)wire.GetField("PreparedQuoteLeaseSeconds", Hidden).GetRawConstantValue();
            Assert((attempts - 1) * period > lease && attempts <= 8,
                "even an immediate reconnect status leaves a bounded read-only check after the server quote lease");

            var journal = assembly.GetType("SailwindCoop.Sync.NativeShelfPurchaseJournal", true);
            var pendingType = journal.GetNestedType("Pending", BindingFlags.NonPublic);
            var pendingCtor = pendingType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            var write = journal.GetMethod("WriteNew", Hidden);
            var read = journal.GetMethod("Read", Hidden);
            var acquire = journal.GetMethod("Lock", Hidden);
            var archive = journal.GetMethod("ArchiveUnknown", Hidden);
            var id = pendingType.GetField("Id", BindingFlags.Instance | BindingFlags.NonPublic);
            string ticket = Path.Combine(smokeRoot, "native-shelf-ticket.bin");
            Guid original = Guid.NewGuid(), newRequest = Guid.NewGuid();
            object NewTicket(Guid guid) => pendingCtor.Invoke(new object[] { guid, (ushort)355, 4u, 80, 0, 120 });
            using ((IDisposable)acquire.Invoke(null, new object[] { ticket }))
            {
                write.Invoke(null, new[] { ticket, NewTicket(original) });
                bool leaseRefused = false;
                try { ((IDisposable)acquire.Invoke(null, new object[] { ticket })).Dispose(); }
                catch (TargetInvocationException e) when (e.InnerException is IOException) { leaseRefused = true; }
                Assert(leaseRefused, "overlapping local sessions must not both hold the checkout-file lease");
                bool refused = false;
                try { write.Invoke(null, new[] { ticket, NewTicket(newRequest) }); }
                catch (TargetInvocationException e) when (e.InnerException is IOException) { refused = true; }
                Assert(refused, "an unresolved checkout must not be overwritten by a second local process");
            }
            object restored = read.Invoke(null, new object[] { ticket });
            Assert((Guid)id.GetValue(restored) == original,
                "after reopening a status ticket it keeps the original purchase GUID");
            var projectionType = assembly.GetType("SailwindCoop.Net.NativeShelfCheckoutWire+Projection", true);
            var project = projectionType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            var matches = pendingType.GetMethod("Matches", BindingFlags.Instance | BindingFlags.NonPublic);
            bool Match(ushort site, uint item, int prefab, int currency, int debit, uint revision) =>
                (bool)matches.Invoke(restored, new[] { project.Invoke(new object[] { site, item, prefab, currency,
                    debit, 80, revision, 200000L }) });
            Assert(Match(355, 918, 80, 0, 120, 5) && !Match(355, 0, 80, 0, 120, 5) &&
                !Match(356, 918, 80, 0, 120, 5) && !Match(355, 918, 81, 0, 120, 5) &&
                !Match(355, 918, 80, 1, 120, 5) && !Match(355, 918, 80, 0, 121, 5) &&
                !Match(355, 918, 80, 0, 120, 4) && !Match(355, 918, 80, 0, 120, 6),
                "read-only receipt matching must be exact for slot, terms, item, and next shelf revision");
            using ((IDisposable)acquire.Invoke(null, new object[] { ticket }))
            {
                bool exactRequired = false;
                try { archive.Invoke(null, new[] { ticket, NewTicket(newRequest) }); }
                catch (TargetInvocationException e) when (e.InnerException is IOException) { exactRequired = true; }
                Assert(exactRequired && (Guid)id.GetValue(read.Invoke(null, new object[] { ticket })) == original,
                    "an outdated result cannot archive another player's active ticket");
                string archived = (string)archive.Invoke(null, new[] { ticket, restored });
                Assert((Guid)id.GetValue(read.Invoke(null, new object[] { archived })) == original &&
                    (Guid)id.GetValue(read.Invoke(null, new object[] { ticket })) == Guid.Empty,
                    "unknown historic outcome preserves evidence without locking the next intentional purchase");
                write.Invoke(null, new[] { ticket, NewTicket(newRequest) });
                Assert((Guid)id.GetValue(read.Invoke(null, new object[] { ticket })) == newRequest,
                    "fresh checkout is independent of the preserved old attempt");
            }

            File.WriteAllBytes(ticket, new byte[38]);
            bool corrupt = false;
            try { read.Invoke(null, new object[] { ticket }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { corrupt = true; }
            Assert(corrupt, "unreadable checkout must not be treated as an empty ticket");
        });

        using (var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var module = assembly.MainModule;
            MethodDefinition Find(string name, string method) => module.Types.Single(t => t.Name == name)
                .Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string type, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);
            var preBuy = Find("ShopPatches", "PreBuy");
            var intercepted = preBuy.Body.Instructions.Single(i => i.Operand is MethodReference r &&
                r.Name == "RequestNativeShelfCheckout");
            Assert(intercepted.Next?.OpCode == OpCodes.Ldc_I4_0 &&
                (intercepted.Next?.Next?.OpCode == OpCodes.Ret ||
                 intercepted.Next?.Next?.Operand is VariableDefinition returnValue &&
                 intercepted.Next?.Next?.Next?.Operand is Instruction epilogue &&
                 ReferenceEquals(epilogue.Operand, returnValue) && epilogue.Next?.OpCode == OpCodes.Ret),
                "negotiated ordinary shelf checkout must suppress the original local debit/spawn");
            var quote = Find("DedicatedClientSession", "RequestNativeShelfCheckout");
            var readTerms = Find("DedicatedClientSession", "TryReadNativeShelfTerms");
            var clickStillCurrent = Find("DedicatedClientSession", "IsCurrentNativeShelfClick");
            Assert(Calls(quote, "InteractionContext", "get_Suppressed") &&
                !Calls(readTerms, "InteractionContext", "get_Suppressed") &&
                Calls(clickStillCurrent, "DedicatedClientSession", "TryReadNativeShelfTerms"),
                "remote replay cannot initiate a purchase; authenticated RemoteApply quote can still read the exact local selection");
            var commit = Find("DedicatedClientSession", "CommitNativeShelfQuote");
            var receive = Find("DedicatedClientSession", "ReceiveNativeShelfCheckout");
            var tick = Find("DedicatedClientSession", "TickNativeShelfCheckout");
            Assert(Calls(quote, "Shopkeeper", "TryToSellItem") == false &&
                !Calls(commit, "Shopkeeper", "TryToSellItem") && !Calls(receive, "Shopkeeper", "SellItem") &&
                !Calls(receive, "ShipItem", "Sell") && !Calls(receive, "GameObject", "Instantiate") &&
                !receive.Body.Instructions.Any(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f &&
                    f.DeclaringType.Name == "PlayerGold"),
                "only accepted authoritative item and wallet streams may produce purchase side effects");
            Assert(Calls(receive, "NativeShelfCheckoutWire", "IsArchivedStatus") &&
                Calls(Find("DedicatedClientSession", "RetireNativeShelfPending"), "NativeShelfPurchaseJournal", "ArchiveUnknown") &&
                !Calls(receive, "DedicatedClientSession", "RequestNativeShelfCheckout"),
                "exact historical status may archive a ticket, never starts a replacement purchase");
            Assert(!receive.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "DomainRevision"),
                "the receipt's global world revision is not the typed shelf revision");
            var stock = Find("DedicatedClientSession", "ProjectNativeShelfStock");
            Assert(stock.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "ServerUnixMs") &&
                !Calls(stock, "DateTimeOffset", "get_UtcNow"),
                "stock time must be measured from the authoritative server sample, not the client's wall clock");
            Assert(!Calls(commit, "Guid", "NewGuid") && Calls(commit, "NativeShelfPurchaseJournal", "WriteNew") &&
                Calls(commit, "DedicatedClientSession", "SendMarketEnvelope"),
                "commit uses the exact quoted GUID and saves a status ticket before send");
            Assert(!Calls(tick, "DedicatedClientSession", "CommitNativeShelfQuote") &&
                tick.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I4_S &&
                    i.Operand is sbyte b && b == -2 || i.OpCode == OpCodes.Ldc_I4 && i.Operand is int n && n == -2),
                "periodic reconciliation can query with the status-only sentinel, not resubmit a purchase");
            Assert(Calls(Find("ShopSync", "BeforeShelfUpdate"), "DedicatedClientSession", "NativeShelfIsCooling"),
                "a verified public stock revision holds only its matching physical shelf");
        }
    }
}
