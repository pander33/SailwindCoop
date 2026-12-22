using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    // Only the generated fixture and ordinary storage code are used. The
    // Unity-only path resolver is deliberately not called by these tests.
    private static object M5PreviewSource(M5SoloFixture f, string primary = null, int slot = M5SoloFixture.Slot, string pinnedPublicKey = null)
    {
        Type t = f.Plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport+Source", true);
        object pin = f.Core("EmbeddedLocalOwnerPin").GetMethod("ReadExactPrimary", M5SoloStatic).Invoke(null, new object[] { f.Key });
        string publicKey = (string)pin.GetType().GetProperty("PublicKey", M5SoloInstance).GetValue(pin, null);
        return Activator.CreateInstance(t, M5SoloInstance, null, new object[] { slot, M5SoloFixture.ProfileSlot,
            Path.GetDirectoryName(f.Primary), primary ?? f.Primary, f.ConfigPath, f.Key, f.Owner, pinnedPublicKey ?? publicKey,
            Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds") }, null);
    }

    private static object M5PreviewInspect(object s, Func<bool> current = null) =>
        s.GetType().GetMethod("Inspect", M5SoloInstance).Invoke(s, new object[] { current ?? (Func<bool>)(() => true) });
    private static object M5PreviewAdvance(object s, object p, Func<bool> current = null) =>
        s.GetType().GetMethod("Advance", M5SoloInstance).Invoke(s, new object[] { p, current ?? (Func<bool>)(() => true) });
    private static string M5PreviewNext(object p) => M5SoloField(p, "Next").ToString();

    // Feed the real menu controller an already generated read-only preview.
    // Two clicks on the same displayed page must not advance twice or fan out.
    private static object M5PreviewClick(M5SoloFixture f, object page)
    {
        var flow = f.Plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true);
        object ui = Activator.CreateInstance(flow, M5SoloInstance, null, new object[] {
            null, (Func<bool>)(() => true), M5SoloFixture.Slot }, null);
        var displayed = flow.GetProperty("Current", M5SoloInstance);
        displayed.SetValue(ui, page, null);
        var confirm = flow.GetMethod("Confirm", M5SoloInstance);
        confirm.Invoke(ui, new[] { page }); confirm.Invoke(ui, new[] { page });
        var busy = flow.GetProperty("Busy", M5SoloInstance);
        var poll = flow.GetMethod("Poll", M5SoloInstance);
        Assert(System.Threading.SpinWait.SpinUntil(() => {
            poll.Invoke(ui, null); return !(bool)busy.GetValue(ui, null);
        }, TimeSpan.FromSeconds(15)), "The bounded detached import worker must finish.");
        object result = displayed.GetValue(ui, null);
        confirm.Invoke(ui, new[] { page });
        Assert(!(bool)busy.GetValue(ui, null) && ReferenceEquals(result, displayed.GetValue(ui, null)),
            "A stale action may not confirm the next step.");
        flow.GetMethod("Close", M5SoloInstance).Invoke(ui, null);
        confirm.Invoke(ui, new[] { result });
        Assert(!(bool)busy.GetValue(ui, null), "A closed page cannot dispatch another action.");
        return result;
    }

    private static void M5HostPreviewSoloCopy(M5SoloFixture f)
    {
        var s = M5PreviewSource(f);
        string staging = Path.Combine(f.ConfigPath, "solo-import-staging");
        string owned = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
        var p = M5PreviewInspect(s);
        Assert(M5PreviewNext(p) == "Stage" && !Directory.Exists(staging) && !Directory.Exists(owned),
            "Opening a first preview must not even create the import directories.");
        Guid id = (Guid)M5SoloField(M5SoloField(p, "Import"), "WorldId");
        var staged = M5PreviewClick(f, p);
        Assert(M5PreviewNext(staged) == "Deliver" && Directory.GetDirectories(staging).Length == 1 &&
            !Directory.EnumerateFileSystemEntries(owned).Any(), "Stage creates only the private copy.");
        s = M5PreviewSource(f);
        var recovered = M5PreviewInspect(s);
        Assert(M5PreviewNext(recovered) == "Deliver", "A fresh confirmation can reopen the exact staged copy.");
        object delivered;
        using (var blockOriginal = new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
            delivered = M5PreviewAdvance(s, recovered);
        Assert(M5PreviewNext(delivered) == "Activate" && Directory.Exists(Path.Combine(owned, id.ToString("N"))),
            "Delivery does not reopen the native slot or grant active ownership.");
        M5SoloRejectHosting(f, owned, id);
        s = M5PreviewSource(f);
        var ready = M5PreviewInspect(s);
        Assert(M5PreviewNext(ready) == "Activate", "A fresh preview can resume a delivered, still fenced copy.");
        object done;
        using (var blockOriginal = new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
            done = M5PreviewClick(f, ready);
        Assert(M5PreviewNext(done) == "Done", "Only the last explicit confirmation activates the copied world.");
        var list = (Array)f.Core("EmbeddedOwnedWorld").GetMethod("ListSummaries", M5SoloStatic)
            .Invoke(null, new object[] { owned, f.Key });
        Assert(list.Length == 1 && (Guid)list.GetValue(0).GetType().GetProperty("WorldGuid", M5SoloInstance)
            .GetValue(list.GetValue(0), null) == id, "The newly activated copy is discoverable in ordinary Owned Continue.");
        var s2 = M5PreviewSource(f);
        Assert(M5PreviewNext(M5PreviewAdvance(s2, M5PreviewInspect(s2))) == "Done" &&
            Directory.GetDirectories(owned).Length == 1, "A lost final reply can be verified without making another world.");
        f.AssertOriginals();
    }

    private static void M5HostPreviewFirstProfile(M5SoloFixture f)
    {
        var type = f.Plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport+FirstProfile", true);
        var slots = f.Plugin.GetType("SailwindCoop.Runtime.LocalInstanceSlot", true);
        var profile = f.Plugin.GetType("SailwindCoop.Runtime.EmbeddedOwnerProfile", true);
        var current = slots.GetField("_processLease", M5SoloStatic); object previous = current.GetValue(null);
        string native = Path.GetDirectoryName(f.Primary), staging = Path.Combine(f.ConfigPath, "solo-import-staging");
        string worlds = Path.Combine(Path.GetDirectoryName(f.Key), "embedded-worlds");
        string locks = Path.Combine(f.Root, "profile-locks");
        string replacement = Path.Combine(f.Root, "initial-fixture-key");
        byte[] before = File.ReadAllBytes(f.Primary);
        IDisposable held = null;
        File.Move(f.Key, replacement);
        File.Move(f.Key + ".bak", replacement + ".bak");
        try
        {
            current.SetValue(null, null);
            object[] request = { locks, M5SoloFixture.ProfileSlot, null, "" };
            Assert((bool)slots.GetMethod("TryAcquireSpecificInDirectory", M5SoloStatic).Invoke(null, request), "Select one disposable test profile.");
            held = (IDisposable)request[2]; current.SetValue(null, held);
            void Inspect(string chosen = null) => type.GetMethod("RequireFresh", M5SoloStatic).Invoke(null,
                new object[] { M5SoloFixture.Slot, held, f.ConfigPath, native, chosen ?? f.Primary });
            Inspect(); Inspect();
            Assert(!File.Exists(f.Key) && !Directory.Exists(worlds) && !Directory.Exists(staging), "Inspect is entirely read-only.");
            M5SoloRefuses(() => Inspect(f.Primary + ".bak"), "ordinary local Solo slot");
            File.WriteAllText(f.Key + ".bak", "interrupted previous profile");
            try { M5SoloRefuses(() => Inspect(), "backup"); } finally { File.Delete(f.Key + ".bak"); }
            string oldCharacter = Path.Combine(native, "coop_profile.2.dat");
            File.WriteAllText(oldCharacter, "existing private character");
            try { M5SoloRefuses(() => Inspect(), "not empty"); } finally { File.Delete(oldCharacter); }
            current.SetValue(null, null);
            try { M5SoloRefuses(() => Inspect(), "unavailable"); } finally { current.SetValue(null, held); }
            Assert(!File.Exists(f.Key), "Nonempty or no longer held slots never get a key from preview.");
            Inspect();
            // Construct just the main-thread capture; no game object or personal path
            // is required to exercise the real worker, file custody and dismissal.
            var captured = Activator.CreateInstance(type, M5SoloInstance, null, new object[] {
                M5SoloFixture.Slot, held, null, f.ConfigPath, native, f.Primary, null, null }, null);
            var read = type.GetMethod("PreviewOnWorker", M5SoloInstance);
            var verify = type.GetMethod("PrepareCommitOnWorker", M5SoloInstance);
            var visible = read.Invoke(captured, new object[] { (Func<bool>)(() => true) });
            var approval = M5SoloField(visible, "NewProfile");
            object Recheck() => verify.Invoke(approval, new object[] { (Func<bool>)(() => true) });
            using (var append = new FileStream(f.Primary, FileMode.Append, FileAccess.Write, FileShare.None)) append.WriteByte(11);
            try { M5SoloRefuses(() => Recheck(), "changed"); } finally { File.WriteAllBytes(f.Primary, before); }
            string previousPrimary = Path.Combine(f.Root, "previous-fixture-primary");
            File.Move(f.Primary, previousPrimary); File.WriteAllBytes(f.Primary, before);
            try { M5SoloRefuses(() => Recheck(), "changed"); }
            finally { File.Delete(f.Primary); File.Move(previousPrimary, f.Primary); }
            var pending = Recheck();
            bool locked = false;
            try { using var write = new FileStream(f.Primary, FileMode.Open, FileAccess.Write, FileShare.None); }
            catch (IOException) { locked = true; }
            Assert(locked && !File.Exists(f.Key), "Reverification keeps the actual native object read-only without creating a key.");
            var flow = f.Plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true);
            var controller = Activator.CreateInstance(flow, M5SoloInstance, null, new object[] {held, (Func<bool>)(() => true), M5SoloFixture.Slot}, null);
            var completed = typeof(System.Threading.Tasks.Task).GetMethod("FromResult").MakeGenericMethod(pending.GetType()).Invoke(null, new[] { pending });
            flow.GetField("_pending", M5SoloInstance).SetValue(controller, completed);
            flow.GetMethod("Close", M5SoloInstance).Invoke(controller, null);
            using (var released = new FileStream(f.Primary, FileMode.Open, FileAccess.Write, FileShare.None)) { }
            Assert(!File.Exists(f.Key), "Closing the menu drops even a completed native-file handoff without invoking its owner initializer.");
            object[] init = { f.ConfigPath, native, true, null, true, held };
            object[] different = { locks, 4, null, "" };
            Assert((bool)slots.GetMethod("TryAcquireSpecificInDirectory", M5SoloStatic).Invoke(null, different), "A second disposable lease is available.");
            using ((IDisposable)different[2])
            {
                current.SetValue(null, different[2]);
                try
                {
                    Assert(!(bool)profile.GetMethod("TryInitializeForExplicitNew", M5SoloStatic).Invoke(null, init) && init[3] == null &&
                        !File.Exists(f.Key) && !File.Exists(Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.4.key")),
                        "The strict initializer cannot allocate in the newly selected slot using another slot's approval.");
                }
                finally { current.SetValue(null, held); }
            }
            f.MakeIdentity(f.Key); byte[] competing = File.ReadAllBytes(f.Key);
            Assert(!(bool)profile.GetMethod("TryInitializeForExplicitNew", M5SoloStatic).Invoke(null, init) && init[3] == null &&
                File.ReadAllBytes(f.Key).SequenceEqual(competing), "First import never accepts or overwrites a key that appeared after approval.");
            File.Delete(f.Key);
            using ((IDisposable)M5SoloField(Recheck(), "Commit"))
                Assert((bool)profile.GetMethod("TryInitializeForExplicitNew", M5SoloStatic).Invoke(null, init) && init[3] != null && File.Exists(f.Key),
                    "The existing ordinary initializer can create exactly one key for the pinned native file and selected original lease.");
            M5SoloRefuses(() => Inspect(), "not empty");
            Assert(!(bool)profile.GetMethod("TryInitializeForExplicitNew", M5SoloStatic).Invoke(null, init), "Exact create-only intent cannot adopt its own previous result as a new key.");
            init[4] = false; init[5] = null;
            Assert((bool)profile.GetMethod("TryInitializeForExplicitNew", M5SoloStatic).Invoke(null, init), "The ordinary M4 New flow can still reopen the same existing owner.");
            Assert(before.SequenceEqual(File.ReadAllBytes(f.Primary)) && !Directory.Exists(worlds) && !Directory.Exists(staging),
                "Setup alone starts no transfer; a fresh Solo preview must select the newly existing identity.");
        }
        finally
        {
            current.SetValue(null, previous); held?.Dispose();
            if (File.Exists(f.Key)) File.Delete(f.Key);
            File.Move(replacement, f.Key);
            File.Move(replacement + ".bak", f.Key + ".bak");
        }
        f.AssertOriginals();
    }

    private static void M5HostPreviewSoloReject(M5SoloFixture f)
    {
        var s = M5PreviewSource(f);
        string staging = Path.Combine(f.ConfigPath, "solo-import-staging");
        string owned = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
        M5SoloRefuses(() => M5PreviewSource(f, f.Primary + ".bak"), "does not match");
        M5SoloRefuses(() => M5PreviewSource(f, Path.Combine(Path.GetDirectoryName(f.Primary),
            "unused", "..", Path.GetFileName(f.Primary))), "does not match");
        M5SoloRefuses(() => M5PreviewSource(f, slot: 6), "ordinary Solo");
        M5SoloRefuses(() => M5PreviewInspect(M5PreviewSource(f, pinnedPublicKey: new string('a', 64))), "identity changed");
        M5SoloRefuses(() => M5PreviewInspect(s, () => false), "changed");
        var p = M5PreviewInspect(s);
        M5SoloRefuses(() => M5PreviewAdvance(s, p, () => false), "changed");
        M5SoloRefuses(() => M5PreviewAdvance(M5PreviewSource(f), p), "exact Solo import");
        byte[] before = File.ReadAllBytes(f.Primary);
        using (var change = new FileStream(f.Primary, FileMode.Append, FileAccess.Write, FileShare.None)) change.WriteByte(72);
        try { M5SoloRefuses(() => M5PreviewAdvance(s, p), "changed after preview"); }
        finally { File.WriteAllBytes(f.Primary, before); }
        Assert(!Directory.Exists(staging) && !Directory.Exists(owned), "No action with stale or foreign approval creates even an empty directory.");
        f.AssertOriginals();
    }
}