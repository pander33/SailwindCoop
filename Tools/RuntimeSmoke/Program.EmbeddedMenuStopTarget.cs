using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class Program
{
    private delegate bool SmokeMenuStopWrite(out string error);

    private static void VerifySharedEmbeddedMenuStop(Assembly assembly)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var controllerType = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
        var targetType = assembly.GetType("SailwindCoop.WorldServer.EmbeddedMenuStopTarget", true);
        var hostType = assembly.GetType("SailwindCoop.WorldServer.WorldServerHost", true);
        var run = controllerType.GetMethod("TryRunMenuStop", members);
        var writeType = run.GetParameters()[2].ParameterType;
        var makeTarget = targetType.GetConstructors(members)[0];

        void Scenario(Action<StopSmokeTarget> verify)
        {
            using var controller = (IDisposable)Activator.CreateInstance(controllerType);
            var host = FormatterServices.GetUninitializedObject(hostType);
            bool owns = true;
            object target = makeTarget.Invoke(new object[] { host, (Func<bool>)(() => owns) });
            var property = hostType.GetProperty("PreparingStop", members);
            bool Preparing() => (bool)property.GetValue(host);
            hostType.GetProperty("IsSessionLocked", members).SetValue(host, true);

            var fixture = new StopSmokeTarget
            {
                Preparing = Preparing,
                Locked = () => (bool)hostType.GetProperty("IsSessionLocked", members).GetValue(host),
                Recovery = () => (bool)controllerType.GetProperty("RecoveryRequired", members).GetValue(controller),
                StartDraining = () => hostType.GetField("_draining", members).SetValue(host, true),
                ConfirmDrain = () =>
                {
                    hostType.GetField("_draining", members).SetValue(host, true);
                    var phase = hostType.GetField("_finalDrainPhase", members);
                    phase.SetValue(host, Enum.Parse(phase.FieldType, "Saved"));
                },
                Stop = () => controllerType.GetMethod("Stop", members).Invoke(controller, null),
                RevokeOwner = () => owns = false,
            };
            fixture.Run = (write, release) =>
            {
                var boundWrite = Delegate.CreateDelegate(writeType, write.Target, write.Method);
                bool Release()
                {
                    bool result = release?.Invoke() ?? true;
                    if (result) owns = false;
                    return result;
                }
                object[] args = { target, "managed fixture", boundWrite, (Func<bool>)Release, null };
                bool accepted = (bool)run.Invoke(controller, args);
                return Tuple.Create(accepted, (string)args[4]);
            };
            verify(fixture);
        }

        bool Ack(out string message) { message = ""; return true; }
        bool Refuse(out string message) { message = "pre-publication refusal"; return false; }
        Scenario(f =>
        {
            int releases = 0;
            bool Release() { releases++; return true; }
            bool Fail(out string error)
            {
                Assert(f.Preparing() && !f.Run(Ack, Release).Item1,
                    "the same controller cannot acquire a second preparing stop");
                return Refuse(out error);
            }
            var refused = f.Run(Fail, Release);
            Assert(!refused.Item1 && refused.Item2 == "pre-publication refusal" && !f.Preparing() &&
                f.Locked() && !f.Recovery() && releases == 0,
                "a reversible refusal cancels only its own preparation without disconnecting");
            Assert(!f.Run(Ack, Release).Item1 && releases == 0 && !f.Recovery() && !f.Preparing(),
                "a shell acknowledgement without a confirmed server drain cannot report success");
            bool Saved(out string error)
            {
                f.ConfirmDrain();
                return Ack(out error);
            }
            Assert(f.Run(Saved, Release).Item1 && releases == 1 && !f.Recovery(),
                "retry may complete and retire that exact world once");
            Assert(!f.Run(Ack, Release).Item1 && releases == 1,
                "a stale stop cannot change or release another world");
        });
        Scenario(f =>
        {
            int releases = 0;
            bool Terminal(out string error)
            {
                f.StartDraining();
                error = "post-publication failure";
                return false;
            }
            Assert(!f.Run(Terminal, () => { releases++; return true; }).Item1 && f.Recovery() && releases == 1,
                "terminal failure retires once and cannot report a successful exit");
            f.Stop();
            Assert(!f.Run(Ack, () => { releases++; return true; }).Item1 && releases == 1,
                "duplicate Stop cannot rerun terminal retirement");
        });
        Scenario(f =>
        {
            int releases = 0;
            bool Saved(out string error)
            {
                f.ConfirmDrain();
                return Ack(out error);
            }
            bool Release()
            {
                releases++;
                f.Stop();
                Assert(!f.Run(Saved, () => { releases++; return true; }).Item1,
                    "an exact release callback cannot start a second stop");
                return true;
            }
            Assert(!f.Run(Saved, Release).Item1 && releases == 1 && !f.Recovery(),
                "a forced stop during release suppresses Continue after the confirmed cut, without duplicate release");
        });
        Scenario(f =>
        {
            int releases = 0;
            bool Replaced(out string error)
            {
                f.ConfirmDrain();
                f.RevokeOwner();
                return Ack(out error);
            }
            Assert(!f.Run(Replaced, () => { releases++; return true; }).Item1 && releases == 0 && !f.Recovery(),
                "a replaced lease cannot authorize any cleanup or set recovery for the replacement host");
        });
        Scenario(f =>
        {
            int releases = 0;
            bool Saved(out string error)
            {
                f.ConfirmDrain();
                return Ack(out error);
            }
            bool FailingRelease() { releases++; throw new InvalidOperationException("release failed"); }
            Assert(!f.Run(Saved, FailingRelease).Item1 && releases == 1 && f.Recovery(),
                "a failed close after a confirmed drain is terminal and does not retry the release callback");
        });
        Scenario(f =>
        {
            f.StartDraining();
            Assert(!f.Run(Ack, () => throw new Exception("pre-existing operator drain was retired")).Item1 &&
                !f.Recovery() && !f.Preparing() && f.Locked(),
                "a drain requested before the menu action is not owned by that action");
        });
        VerifyOwnerCancellationDuringMenuStop(assembly);
    }

    private static void VerifyOwnerCancellationDuringMenuStop(Assembly assembly)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var controllerType = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
        var selectionType = assembly.GetType("SailwindCoop.WorldServer.PlayableWorldSelection", true);
        var selection = selectionType.GetField("New", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var prepare = controllerType.GetMethod("TryPrepareCanonicalCandidate", members);
        var cancel = controllerType.GetMethod("TryCancelCanonicalCandidate", members);
        var begin = controllerType.GetMethod("TryBeginMenuStopScope", members);
        var end = controllerType.GetMethod("EndMenuStopScope", members);
        var owns = controllerType.GetProperty("MenuStopStillOwned", members);
        var retains = controllerType.GetProperty("RetainsHostedWorld", members);
        using var controller = (IDisposable)Activator.CreateInstance(controllerType);
        string Scratch() => Path.Combine(Path.GetTempPath(), "sailwind-m3-stop-" + Guid.NewGuid().ToString("N"));
        object Prepare(string path)
        {
            object[] args = { path, selection, null };
            Assert((bool)prepare.Invoke(controller, args), "prepare the real stop candidate without opening a world");
            return args[2];
        }
        bool Cancel(object ticket) => (bool)cancel.Invoke(controller, new[] { ticket });
        bool Owns() => (bool)owns.GetValue(controller);
        bool Retains() => (bool)retains.GetValue(controller);

        string old = Scratch(), current = Scratch();
        object stale = Prepare(old);
        Assert(Cancel(stale), "release the exact unstarted predecessor");
        object live = Prepare(current);
        Assert((bool)begin.Invoke(controller, null) && Owns() && Retains(),
            "begin the actual stop scope while the current candidate is retained");
        try
        {
            Assert(!Cancel(stale) && Owns() && Retains(),
                "unrelated cancellation cannot disturb the current menu transaction");
            Assert(!Cancel(live) && !Owns() && Retains(),
                "exact reentrant cancellation revokes consent but leaves resources with the writer");
            Assert(!Cancel(live) && Retains(), "a duplicate request cannot release the candidate early");
        }
        finally { end.Invoke(controller, null); }
        Assert(!Retains() && !Cancel(live) && !Directory.Exists(old) && !Directory.Exists(current),
            "ending the scope retires the candidate exactly once without opening or saving a world");

        string replacement = Scratch();
        object next = Prepare(replacement);
        Assert(!Cancel(live) && Retains() && Cancel(next) && !Retains() && !Directory.Exists(replacement),
            "a stale cancellation after the next preparation cannot release that replacement");
    }

    private sealed class StopSmokeTarget
    {
        internal Func<bool> Preparing, Locked, Recovery;
        internal Action StartDraining, ConfirmDrain, Stop, RevokeOwner;
        internal Func<SmokeMenuStopWrite, Func<bool>, Tuple<bool, string>> Run;
    }
}
