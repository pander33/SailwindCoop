using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    // Exercise the runtime's actual request observer with ordinary IEnumerator instances.
    // Unity's save iterator, scene reload and title rendering still need in-game acceptance.
    private static void RunHostThisGameNativeTransitionTests()
    {
        Test("HostThisGame T08: stopped, silent and throwing native continuations report one outcome", () =>
            WithRuntimeAssembly(assembly =>
            {
                var type = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true)
                    .GetNestedType("SoloHostDeparture", BindingFlags.NonPublic);
                object Call(object obj, string name, params object[] args) => type.GetMethod(name, AnyMember).Invoke(obj, args);
                var errors = new List<string>();
                int accepted = 0, arrived = 0;
                object New(Func<bool> saved, Action title, Func<bool> beforeUnload = null) => Activator.CreateInstance(type, AnyMember, null,
                    new object[] { saved, beforeUnload ?? (() => true), title, (Action<string>)errors.Add }, null);
                IEnumerator Observe(object d, IEnumerator step) => (IEnumerator)Call(d, "Observe", step, true);
                void Drain(IEnumerator step)
                {
                    try { while (step.MoveNext()) if (step.Current is IEnumerator nested) Drain(nested); }
                    finally { (step as IDisposable)?.Dispose(); }
                }
                IEnumerator Frames() { yield return null; }
                IEnumerator Silent() { yield break; }
                IEnumerator Throwing() { yield return null; throw new InvalidOperationException("injected title failure"); }
                bool resumed = false;
                IEnumerator Parent(IEnumerator child) { yield return child; resumed = true; }
                foreach (string ending in new[] { "explicit save refusal", "silent completion", "interrupted", "nested title failure" })
                {
                    errors.Clear(); resumed = false;
                    object d = New(() => { accepted++; return true; }, () => arrived++);
                    if (ending == "explicit save refusal") Call(d, "Fail", "native save denied");
                    else if (ending == "silent completion") Drain(Observe(d, Silent()));
                    else if (ending == "interrupted")
                    {
                        var frame = Observe(d, Frames());
                        Assert(frame.MoveNext(), "test did not reach the pending native operation");
                        ((IDisposable)frame).Dispose();
                    }
                    else Drain(Observe(d, Parent(Throwing())));
                    Assert(errors.Count == 1 && errors[0].Length != 0 && !resumed, "unresolved or resumed: " + ending);
                    if (ending == "nested title failure")
                        Assert(errors[0].Contains("injected title failure"), "nested failure reason lost: " + errors[0]);
                    Call(d, "Arrive"); Call(d, "Fail", "stale");
                    Assert(!(bool)Call(d, "AcceptSave") && errors.Count == 1 && accepted == 0 && arrived == 0,
                        "stale save/title callback started or notified twice: " + ending);
                }
                errors.Clear();
                object denied = New(() => { accepted++; return false; }, () => arrived++);
                Assert(!(bool)Call(denied, "AcceptSave"), "changed source accepted");
                Drain(Observe(denied, Frames())); Call(denied, "Arrive");
                Assert(accepted == 1 && arrived == 0 && errors.Count == 0, "source refusal duplicated an outcome or left the game");

                int guards = 0;
                bool selected = true;
                object changed = New(() => { accepted++; return true; }, () => arrived++, () => { guards++; return selected; });
                Assert((bool)Call(changed, "AcceptSave"), "original game was not saved");
                selected = false; // A slot/profile/scene change while the native save fence still held.
                Assert(!(bool)Call(changed, "CanUnload") && !(bool)Call(changed, "CanUnload"), "closed a different game");
                Call(changed, "Arrive");
                Assert(guards == 1 && accepted == 2 && arrived == 0 && errors.Count == 1,
                    "the last identity check repeated a save, unloaded, or emitted no reason");
                errors.Clear();
                object good = New(() => { accepted++; return true; }, () => arrived++);
                IEnumerator Complete()
                {
                    Assert((bool)Call(good, "AcceptSave"), "save refused");
                    yield return Frames();
                    Assert((bool)Call(good, "CanUnload"), "fresh ownership check refused original game");
                    Call(good, "Arrive");
                }
                Drain(Observe(good, Complete())); Call(good, "Arrive"); Call(good, "Fail", "late");
                Assert(accepted == 3 && arrived == 1 && errors.Count == 0, "save and fresh title did not complete just once");
            }));

        Test("HostThisGame T08: the target belongs to the exact retained session, not a stale close or new start", () =>
            WithRuntimeAssembly(assembly =>
            {
                var type = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
                var controller = Activator.CreateInstance(type, nonPublic: true);
                var property = type.GetProperty("SlotTarget", AnyMember);
                var permission = Activator.CreateInstance(property.PropertyType, nonPublic: true);
                void Set() => property.SetValue(controller, permission);
                bool Holds() => ReferenceEquals(property.GetValue(controller), permission);
                void Clear() => type.GetMethod("ClearSlotTargetBeforeOrdinaryStart", AnyMember).Invoke(controller, null);

                Set(); Clear(); Assert(property.GetValue(controller) == null, "an idle ordinary start inherited a slot");
                var candidates = type.GetField("_startCandidates", AnyMember).GetValue(controller);
                var ticket = candidates.GetType().GetField("_ticket", AnyMember);
                var live = Activator.CreateInstance(ticket.FieldType, AnyMember, null, new object[] { "fixture", null }, null);
                ticket.SetValue(candidates, live);
                Set(); Clear();
                Assert(Holds(), "a still-running/retained world lost its target to an ordinary start");
                var owner = type.GetField("_ownerPreparation", AnyMember);
                var preparation = type.GetNestedType("StandardOwnerPreparation", BindingFlags.NonPublic);
                object exact = FormatterServices.GetUninitializedObject(preparation);
                object stale = FormatterServices.GetUninitializedObject(preparation);
                owner.SetValue(controller, exact);
                var detach = type.GetMethod("DetachOwnerAttempt", AnyMember);
                detach.Invoke(controller, new[] { stale });
                Assert(Holds() && ReferenceEquals(owner.GetValue(controller), exact), "stale cleanup retired the live target");
                detach.Invoke(controller, new[] { exact });
                Assert(property.GetValue(controller) == null && owner.GetValue(controller) == null,
                    "the exact session ended but kept its native write permission");
            }));

        Test("HostThisGame T08: native save, ordinary gateways and read-only confirmation are wired to the guarded paths", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var main = dll.MainModule;
            TypeDefinition Type(string name) => main.Types.Single(x => x.Name == name);
            MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(x => x.Name == name);
            int Index(MethodDefinition m, string name) => !m.HasBody ? -1 : m.Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference c && c.Name == name);
            bool Calls(MethodDefinition m, string name) => Index(m, name) >= 0;
            MethodDefinition StateMachine(TypeDefinition t, string method) => Find(t.NestedTypes.Single(n =>
                n.Name.StartsWith("<" + method + ">d__", StringComparison.Ordinal)), "MoveNext");

            var coop = Type("CoopBehaviour");
            var save = Find(coop, "SaveOwnWorldBeforeJoin");
            var confirm = StateMachine(coop, "CompleteOwnSave");
            var leave = StateMachine(coop, "LeaveWorld");
            var departureIl = leave.Body.Instructions.ToList();
            int staleSceneRefusal = departureIl.FindIndex(i =>
                i.Operand as string == "The single-player game is no longer open. Hosting stopped.");
            var refusalCall = staleSceneRefusal < 0 ? null : departureIl.Skip(staleSceneRefusal + 1)
                .Select(i => i.Operand as MethodReference).FirstOrDefault(c => c != null);
            Assert(staleSceneRefusal >= 0 && staleSceneRefusal < Index(leave, "HostSaveBusy") &&
                refusalCall?.Name == "Fail" && refusalCall.DeclaringType.Name == "SoloHostDeparture",
                "a superseded T08 request must fail locally before touching the replacement scene or reconnect state");
            Assert(Calls(Find(coop, "SaveOwnWorldForHosting"), "SaveOwnWorldBeforeJoin") && Calls(save, "Observe") && Calls(save, "Fail") &&
                Calls(confirm, "AcceptSave") && Calls(confirm, "Fail") && Calls(confirm, "LeaveWorld") &&
                Index(leave, "CanUnload") > Index(leave, "HostSaveBusy") && Index(leave, "PrepareToLeaveWorld") > Index(leave, "CanUnload") &&
                Calls(leave, "AnotherActionAtFreshTitle") && Calls(leave, "WaitForFreshNativeTitle") && Calls(leave, "Arrive") &&
                main.GetTypes().Where(t => t.FullName.StartsWith(coop.FullName, StringComparison.Ordinal)).SelectMany(t => t.Methods)
                    .Any(m => m.Name.Contains("DepartureFailed") && Calls(m, "Fail")),
                "native refusal, save completion or checked title bypasses the request observer");
            var actions = Type("EmbeddedHostActionGateway");
            var menu = Type("CoopMenuUI");
            Assert(new[] { "TryStartNew", "TryStartContinue" }.All(name => Calls(Find(actions, name), "ClearSlotTargetBeforeOrdinaryStart")) &&
                Calls(Find(menu, "OpenSoloImport"), "ClearSlotTargetBeforeOrdinaryStart"),
                "an ordinary New, Continue or From Solo entry leaves stale slot permission in place");

            var host = Type("EmbeddedHostController");
            var count = Find(host, "TryCountHostedSlotLeftBehind");
            var snapshot = Find(Type("EmbeddedStartCandidates"), "TryCaptureOwnerPreview");
            Assert(Calls(count, "get_SlotTarget") && Calls(count, "MatchesOwnerRoute") && Calls(count, "TryCaptureOwnerPreview") &&
                Calls(count, "TryCountHostedSlotSnapshot") && Calls(snapshot, "OwnsCandidate") &&
                Calls(snapshot, "CaptureVanillaExportSnapshot") && !Calls(snapshot, "TryCaptureOwnerExport") &&
                !Calls(snapshot, "TrySaveOwner") && !Calls(snapshot, "TryPrepare"),
                "opening the stop page must read only the current authenticated world's detached snapshot");
            var callers = main.GetTypes().SelectMany(t => t.Methods).Where(m => Calls(m, "CaptureHostedSlotNotice"))
                .Select(m => m.DeclaringType.Name + "." + m.Name).OrderBy(n => n).ToArray();
            Assert(Calls(Find(menu, "CaptureHostedSlotNotice"), "TryCountHostedSlotLeftBehind") &&
                callers.SequenceEqual(new[] { "CoopMenuUI.HostCommand", "GameMenuUI.OpenMainMenuExitPrompt" }),
                "counting must occur on opening a confirmation, never in repaint or Update: " + string.Join(", ", callers));
        });
    }
}
