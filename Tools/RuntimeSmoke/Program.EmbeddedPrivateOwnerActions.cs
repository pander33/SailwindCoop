using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyEmbeddedPrivateOwnerActions()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var coop = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            MethodDefinition Find(string name) => coop.Methods.Single(m => m.Name == name);
            string[] Calls(string name) => Find(name).Body.Instructions.Select(i => i.Operand as MethodReference)
                .Where(m => m != null).Select(m => m.Name).ToArray();
            var draw = Find("DrawPrivateOwnerActions");
            Assert(Calls("OnGUI").Contains(draw.Name) &&
                draw.Body.Instructions.Any(i => i.Operand is string text && text == "Host New World") &&
                draw.Body.Instructions.Any(i => i.Operand is string text && text == "Continue Hosted World") &&
                Calls(draw.Name).Count(m => m == "Button") == 2 &&
                Calls(draw.Name).Contains("TryInvokePrivateOwnerHostAction") &&
                Calls(draw.Name).Contains("get_ShowsPrivateOwnerActions"),
                "both explicit buttons are wired into the already opt-in overlay");
            Assert(Calls("TryInvokePrivateOwnerHostAction").Contains("TryDispatch") &&
                Calls("SelectPrivateOwnerActionWorld").Contains("TrySelectPrivateOwnedWorld") &&
                Calls("StartPrivateOwnerFromActions").Contains("TryStartPrivateOwnerSession") &&
                Calls("ReadPrivateOwnerActionProof").Contains("TryRequestObserver") &&
                Calls("ReadPrivateOwnerActionProof").Contains("TryConfigure") &&
                Calls("ReadPrivateOwnerActionProof").Contains("TryPinPrivateUnityOwner") &&
                !Calls("ReadPrivateOwnerActionBlock").Contains("get_CanUseDebugTools") &&
                !Calls("SelectPrivateOwnerActionWorld").Contains("get_PrivateOwnerContinuation"),
                "the visible owner path uses the verified witness and owned selection, not administrator or a stored continuation");
            string[] pureOwners = { "ReadPrivateOwnerActionBlock", "ReadPrivateOwnerClientBlock", "IsPrivateOwnerAtIdleTitle",
                "CanSelectPrivateOwner", "TrySelectPrivateOwnedWorld" };
            string[] sideEffects = { "CanStartPrivateOwner", "SessionBlocked", "RestartPending", "Notice", "set_Visible" };
            Assert(!pureOwners.SelectMany(Calls).Intersect(sideEffects).Any() &&
                Calls("ReadPrivateOwnerActionBlock").Contains("ReadPrivateOwnerClientBlock") &&
                Calls("ReadPrivateOwnerClientBlock").Contains("get_ActiveResetRequiresRecovery") &&
                Calls("ReadPrivateOwnerClientBlock").Contains("get_RestartRequired") &&
                Calls("TrySelectPrivateOwnedWorld").Contains("CanSelectPrivateOwner") &&
                Calls("CanStartPrivateOwner").Contains("SessionBlocked") && Calls("CanStartPrivateOwner").Contains("RestartPending"),
                "view and stopped-world selection cannot emit an ordinary session refusal or open menus; the actual start keeps both gates");
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, true);
            Type Storage(string name) => assembly.GetType("SailwindCoop.WorldServer." + name, true);
            object New(Type type, params object[] args) => Activator.CreateInstance(type, all, null, args, null);
            var flow = Runtime("EmbeddedPrivateOwnerActions");
            var actionType = Runtime("EmbeddedPrivateOwnerAction");
            var proofType = Runtime("EmbeddedPrivateOwnerActionProof");
            var pinType = Runtime("EmbeddedUnityQaOwnerPin");
            Guid player = Guid.NewGuid(), world = Guid.NewGuid(), fresh = Guid.NewGuid();
            string run = Guid.NewGuid().ToString("N"), pub = new string('a', 64), witness = new string('b', 64);
            object Proof(int slot, string sha) => New(proofType, New(pinType, run, slot, player, pub), sha);
            var shown = Proof(2, witness);
            var noWitness = New(proofType, "An approved witness is required.");

            // Selection is substituted only for this dispatch test. The separate
            // private-owned-start suite exercises genuine stopped storage.
            object Choice(Guid id, bool isNew)
            {
                object manifest = null;
                if (!isNew)
                {
                    var type = Storage("GenerationManifest");
                    manifest = Activator.CreateInstance(type);
                    type.GetField("Generation", all).SetValue(manifest, 5L);
                }
                // The pure dispatch fixture supplies fixed UUIDs and no stopped
                // world. Real slot/key and checkpoint selection are tested separately.
                var localOwner = New(Storage("EmbeddedLocalOwnerPin"), "fixture.key", player, pub);
                var owned = New(Storage("EmbeddedOwnedWorld"), "fixture", id.ToString("N"), localOwner, 2UL, manifest);
                return Storage("PlayableWorldSelection").GetMethod("ForOwnedWorld", all).Invoke(null, new[] { owned });
            }

            Delegate Adapt(Type type, Func<object[], object> apply)
            {
                var method = type.GetMethod("Invoke");
                var inputs = method.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
                var boxed = Expression.NewArrayInit(typeof(object), inputs.Select(p => Expression.Convert(p, typeof(object))));
                var call = Expression.Invoke(Expression.Constant(apply), boxed);
                return Expression.Lambda(type, Expression.Convert(call, method.ReturnType), inputs).Compile();
            }

            var parse = flow.GetMethod("TryParseWorldId", all);
            bool WorldText(string text, out Guid id)
            {
                object[] args = { text, null };
                bool parsed = (bool)parse.Invoke(null, args);
                id = (Guid)args[1];
                return parsed;
            }
            Assert(WorldText(world.ToString("N"), out var n) && n == world &&
                WorldText(world.ToString("D"), out var d) && d == world &&
                !WorldText(null, out _) && !WorldText(Guid.Empty.ToString("D"), out _) &&
                !WorldText("worlds/" + world.ToString("N"), out _),
                "only an explicit nonempty world UUID, never a path, may reach Continue");
            var dispatch = flow.GetMethod("TryDispatch", all);
            var ps = dispatch.GetParameters();
            int refreshes = 0, selections = 0, starts = 0;
            object current = shown, choice = null;
            Guid? asked = Guid.Empty;
            bool startAccepted = true, changeDuringSelection = false;
            bool Run(string action, Guid requested, object displayed, out Guid attempt)
            {
                object[] args =
                {
                    Enum.Parse(actionType, action), requested, displayed,
                    Adapt(ps[3].ParameterType, _ => { refreshes++; return current; }),
                    Adapt(ps[4].ParameterType, p => { selections++; asked = (Guid?)p[0];
                        if (changeDuringSelection) current = noWitness; return choice; }),
                    Adapt(ps[5].ParameterType, p => { starts++; Assert(ReferenceEquals(p[0], choice), "exact selected choice");
                        return startAccepted; }),
                    null, null
                };
                bool accepted = (bool)dispatch.Invoke(null, args);
                attempt = (Guid)args[6];
                return accepted;
            }

            Assert(!Run("HostNew", Guid.Empty, noWitness, out Guid missing) && missing == Guid.Empty &&
                !Run("Continue", Guid.Empty, shown, out _) &&
                !Run("HostNew", world, shown, out _) && !Run("0", world, shown, out _) &&
                refreshes == 0 && selections == 0 && starts == 0,
                "disabled, mismatched and malformed actions perform no refresh, storage selection or start");
            current = noWitness;
            Assert(!Run("HostNew", Guid.Empty, shown, out _) && refreshes == 1 && selections == 0 && starts == 0,
                "removing the witness after drawing still refuses before selecting");
            current = Proof(3, witness);
            Assert(!Run("Continue", world, shown, out _) && refreshes == 2 && selections == 0 && starts == 0,
                "even identical key bytes in a different local slot do not authorize a click from the old view");
            current = Proof(2, new string('c', 64));
            Assert(!Run("Continue", world, shown, out _) && refreshes == 3 && selections == 0 && starts == 0,
                "a substituted witness must become a new view, not reuse the previous approval");

            current = shown;
            choice = Choice(fresh, true);
            Assert(Run("HostNew", Guid.Empty, shown, out Guid newId) && asked == null && newId == fresh &&
                selections == 1 && starts == 1, "New passes no existing UUID and requests one genuine start");
            choice = Choice(world, false);
            Assert(Run("Continue", world, shown, out Guid continuing) && asked == world && continuing == world &&
                selections == 2 && starts == 2, "Continue uses exactly the UUID passed by the click");
            choice = Choice(fresh, false);
            Assert(!Run("Continue", world, shown, out var mismatch) && mismatch == Guid.Empty && starts == 2,
                "a different verified descriptor cannot replace the selected UUID");
            choice = Choice(world, true);
            Assert(!Run("Continue", world, shown, out _) && starts == 2,
                "a New descriptor cannot substitute for an existing world");
            choice = Choice(world, false);
            startAccepted = false;
            Assert(!Run("Continue", world, shown, out Guid failed) && failed == world && starts == 3,
                "a refused start keeps the requested UUID, not a joined or Playing state");
            int beforeSelection = selections, beforeRefresh = refreshes, beforeStart = starts;
            changeDuringSelection = true;
            startAccepted = true;
            Assert(!Run("Continue", world, shown, out var withdrawn) && withdrawn == Guid.Empty &&
                selections == beforeSelection + 1 && refreshes == beforeRefresh + 2 && starts == beforeStart,
                "withdrawing the witness during stopped generation selection does not invoke host preparation");

            // Probe the real UI dispatcher in the unverified process, not merely
            // the isolated pure flow. It must return before loading any native proof.
            var coopType = Runtime("CoopBehaviour");
            var coop = FormatterServices.GetUninitializedObject(coopType);
            coopType.GetField("_overlayVisible", all).SetValue(coop, true);
            var iso = Runtime("IsolatedUnityQa");
            var root = iso.GetField("_verifiedOwnerRunRoot", all);
            object previous = root.GetValue(null);
            try
            {
                root.SetValue(null, null);
                object[] args = { Enum.Parse(actionType, "HostNew"), Guid.Empty, shown, null, null };
                Assert(!(bool)coopType.GetMethod("TryInvokePrivateOwnerHostAction", all).Invoke(coop, args) &&
                    (Guid)args[3] == Guid.Empty && ((string)args[4]).Contains("verified QA copy A"),
                    "the actual action entry cannot use a caller-provided view in copy B or an unverified process");
            }
            finally { root.SetValue(null, previous); }
        });
    }
}
