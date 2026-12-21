using System;
using System.Linq.Expressions;
using System.Reflection;

internal static partial class Program
{
    private static void VerifyEmbeddedQaGuestObservationHandoff() => VerifyEmbeddedQaGuestObservationHandoff(adversarial: false);
    private static void VerifyEmbeddedQaGuestObservationReentry() => VerifyEmbeddedQaGuestObservationHandoff(adversarial: true);

    private static void VerifyEmbeddedQaGuestObservationHandoff(bool adversarial)
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Get(string path) => assembly.GetType("SailwindCoop." + path, true);
            object New(Type type, params object[] args) => Activator.CreateInstance(type, all, null, args, null);
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);
            Delegate Read(Type result, Func<object> read) =>
                Expression.Lambda(typeof(Func<>).MakeGenericType(result),
                    Expression.Convert(Expression.Invoke(Expression.Constant(read)), result)).Compile();

            var cut = Get("Runtime.EmbeddedQaGuestOwnerCut");
            var guest = Get("Runtime.EmbeddedUnityQaGuestSlotProof");
            var stage = Get("Runtime.EmbeddedUnityQaStagePin");
            var sourceType = Get("Runtime.EmbeddedQaGuestObservationSource");
            var bridgeType = Get("Runtime.EmbeddedQaGuestObservationHandoff");
            var mailboxType = Get("Runtime.EmbeddedQaGuestPlanMailbox");
            var pin = Get("Runtime.EmbeddedUnityQaOwnerPin");
            var status = Get("Runtime.EmbeddedHostStatus");
            var admission = Get("Net.ScopedJoinKey");
            var identities = Get("WorldServer.IdentityCrypto");

            string run = Guid.NewGuid().ToString("N"), world = Guid.NewGuid().ToString("N");
            Guid serverRun = Guid.NewGuid();
            var link = new object(); var candidate = new object(); var peer = new object(); var lease = new object();
            const int slot = 2, port = 24972;
            string PublicIdentity(out Guid id)
            {
                object synthetic = Invoke(identities, null, "GenerateIdentity");
                var generated = synthetic.GetType();
                var secret = (byte[])generated.GetField("PrivateKey", all).GetValue(synthetic);
                Array.Clear(secret, 0, secret.Length);
                id = (Guid)generated.GetField("PlayerId", all).GetValue(synthetic);
                return (string)Invoke(identities, null, "ToHex", generated.GetField("PublicKey", all).GetValue(synthetic));
            }
            object Pair(char marker)
            {
                object[] args = { run, new string(marker, 64), null };
                Assert((bool)Invoke(stage, null, "TryCreateExpected", args), "synthetic reviewed pair");
                return args[2];
            }
            var expected = Pair('a');
            string aKey = PublicIdentity(out Guid aId), bKey = PublicIdentity(out Guid bId);
            var owner = New(pin, run, 0, aId, aKey);
            var observedB = New(guest, expected, slot, bId, bKey);
            var wrongPairB = New(guest, Pair('b'), slot, bId, bKey);
            var view = New(status, Enum.Parse(status.GetNestedType("Core", all), "Retained"),
                Enum.Parse(status.GetNestedType("Owner", all), "PublishedRoute"), port, 1, 1, 7L, false, true);
            object Cut(ulong epoch = 5)
            {
                object scoped = New(admission, serverRun, 2u, 3u, epoch, 1L, 9UL, 4u);
                object[] args = { view, link, candidate, peer, lease, port, 31L, world, scoped, aId, 20u, owner, expected, null };
                Assert((bool)Invoke(cut, null, "TryCapture", args), "synthetic exact A status with scoped route");
                return args[13];
            }
            var displayed = Cut();
            var replacementA = Cut(6);
            object current = displayed, latestB = observedB;
            long time = 10L;
            int reads = 0;
            var target = Read(cut, () => current);
            object Source(object proof, Func<object> reader) => New(sourceType, proof, Read(guest, reader));
            using var b = (IDisposable)Source(observedB, () => { reads++; return latestB; });
            using var unrelated = (IDisposable)Source(wrongPairB, () => wrongPairB);
            var plan = New(mailboxType);
            var bridge = New(bridgeType, link, plan, new Func<long>(() => time), 5L);
            bool HasSelection() => (bool)mailboxType.GetProperty("HasSelection", all).GetValue(plan);
            bool Pending() => (bool)bridgeType.GetProperty("HasPending", all).GetValue(bridge);
            bool Stage(object targetCut, object source, out object ticket)
            {
                object[] args = { targetCut, slot, source, target, null };
                bool ok = (bool)Invoke(bridgeType, bridge, "TryStage", args);
                ticket = args[4];
                Assert(ok == (ticket != null), "refusals never publish observations");
                return ok;
            }
            bool Consume(object ticket, out object selection)
            {
                object[] args = { ticket, target, null };
                bool ok = (bool)Invoke(bridgeType, bridge, "TryConsume", args);
                selection = args[2];
                Assert(ok == (selection != null), "refusals never publish selections");
                return ok;
            }

            if (adversarial)
            {
                object NewBridge() => New(bridgeType, link, plan, new Func<long>(() => time), 5L);
                object SamePublicData() => New(guest, expected, slot, bId, bKey);

                var supervisor = Get("Runtime.EmbeddedQaSupervisorObservationSource");
                var role = Get("Runtime.EmbeddedQaObservationRole");
                var context = Get("Runtime.EmbeddedQaObservationContext");
                object Context(string exactRole, int exactSlot, string digest)
                {
                    object[] args = { Enum.Parse(role, exactRole), Guid.ParseExact(run, "N"), digest, exactSlot, null };
                    Assert((bool)Invoke(context, null, "TryCreate", args), "closed supervisor stage context");
                    return args[4];
                }
                IDisposable TryProject(object expectedContext)
                {
                    object[] args = { b, expectedContext, null };
                    bool ok = (bool)Invoke(supervisor, null, "TryOpenOnGuest", args);
                    Assert(ok == (args[2] != null), "no supervisor projection on refusal");
                    return (IDisposable)args[2];
                }
                var reviewed = Context("GuestB", slot, new string('a', 64));
                Assert(TryProject(Context("OwnerA", slot, new string('a', 64))) == null &&
                    TryProject(Context("GuestB", slot + 1, new string('a', 64))) == null &&
                    TryProject(Context("GuestB", slot, new string('b', 64))) == null,
                    "the existing B producer cannot be substituted for another role, slot or stage");
                using (var projected = TryProject(reviewed))
                {
                    Assert(projected != null, "exact supervisor view of the existing B producer");
                    bool ProjectionReads(bool expectedValue)
                    {
                        object[] args = { reviewed, null };
                        bool valid = (bool)Invoke(supervisor, projected, "TryRead", args);
                        var sample = args[1];
                        Assert((Guid)sample.GetType().GetField("Player", all).GetValue(sample) ==
                            (expectedValue ? bId : Guid.Empty) &&
                            (string)sample.GetType().GetField("PublicKey", all).GetValue(sample) ==
                            (expectedValue ? bKey : null), "only typed public metadata is handed out");
                        return valid;
                    }
                    Assert(ProjectionReads(true), "verified existing B source has public metadata now");
                    latestB = SamePublicData();
                    Assert(!ProjectionReads(false), "same bytes from a replacement are not a live B attestation");
                    latestB = observedB;
                    Assert(!ProjectionReads(false), "a lost producer retires this specific supervisor view permanently");
                }

                Assert(Stage(displayed, b, out var oldB), "prepare the original B observation");
                latestB = SamePublicData();
                Assert(!Consume(oldB, out _) && !Pending(),
                    "an equal payload from a switched B observation is not the held source");
                latestB = observedB;

                bool replaceOwnerDuringRead = false;
                using var ownerMoves = (IDisposable)Source(observedB, () =>
                {
                    if (replaceOwnerDuringRead) current = replacementA;
                    return observedB;
                });
                Assert(Stage(displayed, ownerMoves, out var displaced), "stage before A changes");
                replaceOwnerDuringRead = true;
                Assert(!Consume(displaced, out _) && !Pending() && !HasSelection(),
                    "A must still match after B answers, not merely before the callback");
                current = displayed;

                object reentrantTicket = null;
                using var reentrant = (IDisposable)Source(observedB, () =>
                {
                    if (reentrantTicket != null)
                    {
                        Assert(!Consume(reentrantTicket, out _) && !Stage(displayed, b, out _),
                            "nested stage and consume are fenced while using the selected observation");
                        ((IDisposable)reentrantTicket).Dispose();
                    }
                    return observedB;
                });
                Assert(Stage(displayed, reentrant, out reentrantTicket), "stage ahead of an in-flight cancellation");
                Assert(!Consume(reentrantTicket, out _) && !Pending() && !HasSelection(),
                    "disposal of the exact one-shot while B is returning suppresses planning");

                bool closeSource = false;
                IDisposable closes = null;
                closes = (IDisposable)Source(observedB, () =>
                {
                    if (closeSource) closes.Dispose();
                    return observedB;
                });
                using (closes)
                {
                    Assert(Stage(displayed, closes, out var vanished), "stage with a retained source");
                    closeSource = true;
                    Assert(!Consume(vanished, out _) && !Pending(),
                        "the exact B source becoming disposed during the read rejects even equal bytes");
                }

                Assert(Stage(displayed, b, out var rewind), "stage before a broken monotonic reading");
                time--;
                Assert(!Consume(rewind, out _) && !Pending() && !HasSelection(),
                    "a backward clock burns the observation rather than extending it");
                time += 2L;
                Assert(Stage(displayed, b, out var afterRewind) &&
                    (long)afterRewind.GetType().GetField("Generation", all).GetValue(afterRewind) >
                    (long)rewind.GetType().GetField("Generation", all).GetValue(rewind),
                    "a new legitimate observation owns a different generation");
                ((IDisposable)afterRewind).Dispose();
                Assert(!Pending(), "cancelling the exact pending generation releases its evidence");

                bridge = NewBridge();
                bool retireInRead = false;
                using var retiring = (IDisposable)Source(observedB, () =>
                {
                    if (retireInRead) Invoke(bridgeType, bridge, "RetireOwner", link);
                    return observedB;
                });
                Assert(Stage(displayed, retiring, out var terminal), "stage before active owner detach");
                retireInRead = true;
                Assert(!Consume(terminal, out _) && !Stage(displayed, b, out _) && !HasSelection(),
                    "retirement from inside the proof callback is sticky");
                return;
            }

            Assert(!Stage(displayed, unrelated, out _) && !Pending(),
                "matching a profile's identity cannot replace the independent pair SHA");
            Assert(Stage(displayed, b, out var first) && Pending() && !HasSelection() && !Stage(displayed, b, out _),
                "only one pending observation; staging does not change A's existing planner");
            Assert(Consume(first, out var selection) && HasSelection() && !Pending() && !Consume(first, out _) &&
                !Stage(displayed, b, out _), "one transaction into one private planning candidate, with no replay");
            Assert((bool)Invoke(mailboxType, plan, "TryForget", selection), "release that metadata selection");
            Assert(Stage(displayed, b, out var next), "fresh explicit handoff after removing the earlier proposal");
            ((IDisposable)first).Dispose();
            Assert(Pending() && !Consume(first, out _), "a stale disposal/consume cannot remove a successor");
            var sequence = next.GetType().GetField("Generation", all);
            Assert((long)sequence.GetValue(next) > (long)sequence.GetValue(first), "each handoff has a larger one-shot generation");
            latestB = null;
            Assert(!Consume(next, out _) && !Pending() && !HasSelection(), "loss of the exact B observation burns the one shot");
            latestB = observedB;
            Assert(!Consume(next, out _), "a later B observation cannot restore a spent handoff");

            Assert(Stage(displayed, b, out var expired), "fresh finite observation window");
            time += 5L;
            Assert(!Consume(expired, out _) && !Pending(), "expiry is exclusive even before the next owner pump");

            Assert(Stage(displayed, b, out var retargeted), "new observation pinned to displayed A route");
            current = replacementA;
            int readsBeforeReconcile = reads;
            Invoke(bridgeType, bridge, "Reconcile", replacementA);
            Assert(!Pending() && !Consume(retargeted, out _) && reads == readsBeforeReconcile &&
                !Stage(displayed, b, out _), "the owner pump fences the old route without contacting B");

            Assert(Stage(replacementA, b, out var retired), "the current A can explicitly observe a new proposal");
            Invoke(bridgeType, bridge, "RetireOwner", new object());
            Assert(Pending(), "another owner must not revoke the current observation");
            Invoke(bridgeType, bridge, "RetireOwner", link);
            Assert(!Pending() && !Consume(retired, out _) && !Stage(replacementA, b, out _),
                "retirement of the exact owner is terminal for this bridge");
        });
    }
}
