using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    private static void M5HostPreviewResumeChangedNative(M5SoloFixture f)
    {
        object s = M5PreviewSource(f), initial = M5PreviewInspect(s);
        object approval = M5SoloField(initial, "Import");
        Guid world = (Guid)M5SoloField(approval, "WorldId");
        string nativeDigest = (string)M5SoloField(approval, "Digest");
        Type flow = f.Plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true);
        Type codeType = flow.GetNestedType("ResumeCode", BindingFlags.NonPublic);
        var ui = Activator.CreateInstance(flow, M5SoloInstance, null, new object[] { null,
            (Func<bool>)(() => true), M5SoloFixture.Slot }, null);
        var displayed = flow.GetProperty("Current", M5SoloInstance);
        object first = displayed.GetValue(ui, null);
        string text = null;
        int copies = 0, pastes = 0;
        Action<string> write = v => { ++copies; text = v; };
        Func<string> read = () => { ++pastes; return text; };
        var copy = flow.GetMethod("CopyRecovery", M5SoloInstance);
        var paste = flow.GetMethod("PasteRecovery", M5SoloInstance);
        copy.Invoke(ui, new object[] { initial, write }); // Stale render: do not touch the clipboard.
        paste.Invoke(ui, new object[] { first, read }); // The only explicit paste; null text must not open paths or switch pages.
        Assert(ReferenceEquals(first, displayed.GetValue(ui, null)) &&
            !((bool)flow.GetProperty("Busy", M5SoloInstance).GetValue(ui, null)), "Invalid paste does not queue file work.");
        displayed.SetValue(ui, initial, null);
        paste.Invoke(ui, new object[] { initial, read }); // Not a recovery choice on a Stage confirmation.
        copy.Invoke(ui, new object[] { initial, write });
        flow.GetMethod("Close", M5SoloInstance).Invoke(ui, null);
        copy.Invoke(ui, new object[] { initial, write });
        paste.Invoke(ui, new object[] { first, read });
        Assert(copies == 1 && pastes == 1 && text.StartsWith("SW-SOLO-1:" + world.ToString("N") + ":", StringComparison.Ordinal) &&
            text.IndexOf(nativeDigest, StringComparison.OrdinalIgnoreCase) < 0 && !text.Contains(f.Owner.ToString("N")) &&
            !text.Contains(f.Root), "Only the user's explicit current click exports a non-secret local lookup, not save fingerprint, key, actor or path.");

        object Parse(string input) => codeType.GetMethod("Parse", M5SoloStatic).Invoke(null, new object[] { input });
        object code = Parse(text);
        object Recover(object source, object token, Func<bool> observe = null) =>
            source.GetType().GetMethod("Recover", M5SoloInstance).Invoke(source, new object[] { token, observe ?? (Func<bool>)(() => true) });
        string staging = Path.Combine(f.ConfigPath, "solo-import-staging");
        string owned = Path.Combine(Path.GetDirectoryName(f.Key), "embedded-worlds");
        string stage = Path.Combine(staging, ".world-pack-stage-" + world.ToString("N"));
        string target = Path.Combine(owned, world.ToString("N"));
        M5SoloRefuses(() => Recover(s, code), "No private copy was staged");
        M5SoloRefuses(() => Parse(text + "\n"), "complete From Solo");
        M5SoloRefuses(() => Parse("file:///" + f.Primary), "complete From Solo");
        M5SoloRefuses(() => Recover(s, Parse(text.Substring(0, text.Length - 1) + (text.EndsWith("0") ? "1" : "0"))), "original Solo slot");
        Assert(!Directory.Exists(staging) && !Directory.Exists(owned), "No recovery attempt creates a stage or world.");

        Assert(M5PreviewNext(M5PreviewAdvance(s, initial)) == "Deliver", "Original explicit stage succeeded.");
        var original = File.ReadAllBytes(f.Primary);
        File.WriteAllBytes(f.Primary, new byte[] { 4, 8, 15, 16, 23, 42 });
        try
        {
            s = M5PreviewSource(f);
            Assert(M5PreviewNext(M5PreviewInspect(s)) == "Stage", "A new native save remains independent of the old private copy.");
            var exact = M5SoloSnapshot(stage);
            object again;
            using (var unreadableNative = new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
                again = Recover(s, code);
            Assert(M5PreviewNext(again) == "Deliver" && M5SoloSameFiles(stage, exact) && !Directory.EnumerateFileSystemEntries(owned).Any(),
                "Read-only recovery neither touches the changed native save nor delivers a world.");
            M5SoloRefuses(() => Recover(s, code, () => false), "changed");
            var wrongSlot = M5PreviewSource(f, Path.Combine(Path.GetDirectoryName(f.Primary), "slot2.save"), 2);
            M5SoloRefuses(() => Recover(wrongSlot, code), "original Solo slot");
            var mismatch = M5PreviewSource(f, pinnedPublicKey: new string('a', 64));
            M5SoloRefuses(() => Recover(mismatch, code), "identity changed");

            File.Delete(f.Primary); // Only this disposable synthetic fixture.
            var delivered = M5PreviewAdvance(s, again);
            Assert(M5PreviewNext(delivered) == "Activate" && !File.Exists(f.Primary), "Explicit delivery after native removal.");
            var fenced = M5SoloSnapshot(target);
            s = M5PreviewSource(f);
            var active = Recover(s, code);
            Assert(M5PreviewNext(active) == "Activate" && M5SoloSameFiles(target, fenced), "Recovery never activates a delivered world.");
            M5SoloRejectHosting(f, owned, world);
            string fence = Path.Combine(target, ".world-pack-staged");
            byte[] originalFence = File.ReadAllBytes(fence);
            File.WriteAllText(fence, "unrelated");
            try
            {
                bool refused = false;
                try { Recover(s, code); } catch (TargetInvocationException) { refused = true; }
                Assert(refused && File.ReadAllText(fence) == "unrelated", "Corrupt destination must not be offered for activation or repaired during preview.");
            }
            finally { File.WriteAllBytes(fence, originalFence); }
            Assert(M5PreviewNext(M5PreviewAdvance(s, active)) == "Done", "Only the separate explicit Activate action starts eligibility for Continue.");
            var after = M5SoloSnapshot(target);
            Assert(M5PreviewNext(Recover(M5PreviewSource(f), code)) == "Done" && M5SoloSameFiles(target, after) && !File.Exists(f.Primary),
                "A lost final reply opens ordinary Continue selection with no second activation, new world, or recreated native file.");
        }
        finally { File.WriteAllBytes(f.Primary, original); }
        f.AssertOriginals();
    }
}
