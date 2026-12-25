using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void VerifyCoopGuideContentAndStore()
    {
        // Shared identity and sidecar key policy.
        Assert(CoopGuideScrollPolicy.IsGuide(91, 100f), "prefab 91 amount 100 is Co-op Guide");
        Assert(!CoopGuideScrollPolicy.IsGuide(91, 0f) && !CoopGuideScrollPolicy.IsGuide(91, 4f),
            "vanilla scrolls 0..4 are never misidentified as Co-op Guide");
        Assert(!CoopGuideScrollPolicy.IsGuide(24640, 100f) && !CoopGuideScrollPolicy.IsGuide(91, float.NaN),
            "wrong prefab or NaN is rejected");
        Guid pid = Guid.NewGuid();
        string sidecarKey = CoopGuideScrollPolicy.SidecarKey(pid);
        Assert(CoopGuideScrollPolicy.IsReservedSidecar(sidecarKey) && !CoopGuideScrollPolicy.IsReservedSidecar("other.key"),
            "sidecar key matches reserved prefix");

        // Bound keys render accurately across all 5 pages.
        var bound = CoopGuideContent.BuildPages(new CoopGuideContent.GuideKeys("V", "G", "H"));
        Assert(bound.Length == 5, "Co-op Guide has 5 pages");
        Assert(bound[0].Lines.Any(l => l.Contains("Voice talk: V")) &&
               bound[0].Lines.Any(l => l.Contains("Gestures: G")) &&
               bound[0].Lines.Any(l => l.Contains("Offer / take money: H")),
            "Page 1 reflects bound keys");
        Assert(bound[4].Lines.Any(l => l.Contains(CoopGuideContent.SiteUrl)) &&
               bound[4].Lines.Any(l => l.Contains(CoopGuideContent.GuideUrl)),
            "Page 5 prints site and full guide URLs");

        // Unbound keys show "not set" with Escape -> Co-op -> Settings.
        var unbound = CoopGuideContent.BuildPages(new CoopGuideContent.GuideKeys("None", "", null));
        Assert(unbound[0].Lines.Any(l => l.Contains("not set (Escape -> Co-op -> Settings)")),
            "Unbound keys direct player to Escape -> Co-op -> Settings");

        // All 5 pages (both bound and worst-case unbound) fit within both Help menu (48 cols, 12 lines)
        // and the 3D scroll vertical budget (38 cols, <= 16 lines above the footer rule).
        foreach (var set in new[] { bound, unbound })
        {
            foreach (var page in set)
            {
                int menuLines = CoopGuideContent.WrapLines(page.FormatForMenu().Split('\n'), 48).Split('\n').Length;
                int scrollLines = CoopGuideContent.WrapLines(page.Lines, 38).Split('\n').Length;
                Assert(menuLines <= 12, $"Help menu page {page.Number} exceeds 12 lines ({menuLines})");
                Assert(scrollLines <= 16, $"3D scroll page {page.Number} exceeds 16 wrapped lines ({scrollLines})");
            }
        }

        // Never mention F8 or mod download/upload in any page, notice, or URL.
        string[] allTexts = bound.Concat(unbound)
            .SelectMany(p => new[] { p.Heading, p.Footer, p.FormatForMenu() }.Concat(p.Lines))
            .Concat(new[]
            {
                CoopGuideContent.Title,
                CoopGuideContent.SiteUrl,
                CoopGuideContent.GuideUrl,
                CoopGuideContent.BeltNoticeText,
                CoopGuideContent.FullBeltNoticeText
            })
            .ToArray();
        foreach (string text in allTexts)
        {
            Assert(text.IndexOf("F8", StringComparison.OrdinalIgnoreCase) < 0,
                "Co-op Guide must never mention F8: " + text);
            Assert(text.IndexOf("download", StringComparison.OrdinalIgnoreCase) < 0 &&
                   text.IndexOf("upload", StringComparison.OrdinalIgnoreCase) < 0,
                "Co-op Guide must never contain Thunderstore-forbidden download/upload terms: " + text);
        }

        // Keep guide hints compact even when notifications grow with text.
        Assert(CoopGuideContent.BeltNoticeText.Split('\n').Length <= 2 &&
               CoopGuideContent.FullBeltNoticeText.Split('\n').Length <= 2,
            "Co-op Guide toasts stay within 2 short lines");

        // Per-character opened persistence helper.
        string key1 = CoopGuideCharacterStore.MakeKey("world-alpha", pid);
        string key2 = CoopGuideCharacterStore.MakeKey("world-beta", pid);
        Assert(!string.IsNullOrEmpty(key1) && key1 != key2, "distinct worlds get distinct character keys");
        string stored = "";
        Assert(!CoopGuideCharacterStore.HasOpened(stored, key1), "fresh character not marked opened");
        stored = CoopGuideCharacterStore.MarkOpened(stored, key1);
        Assert(CoopGuideCharacterStore.HasOpened(stored, key1) && !CoopGuideCharacterStore.HasOpened(stored, key2),
            "marking opened is scoped to one character");
        // Marking same key twice does not duplicate.
        stored = CoopGuideCharacterStore.MarkOpened(stored, key1);
        Assert(stored.Split(',').Length == 1, "marking same character twice does not duplicate");
        // Cap at MaxEntries.
        for (int i = 0; i < CoopGuideCharacterStore.MaxEntries + 10; i++)
            stored = CoopGuideCharacterStore.MarkOpened(stored, CoopGuideCharacterStore.MakeKey("w" + i, Guid.NewGuid()));
        Assert(stored.Split(',').Length == CoopGuideCharacterStore.MaxEntries, "character store caps at MaxEntries");

        // Verify compiled plugin wires Solo-export guide stripping, shop/EO guards, remote scroll load replay, and O(1) held check.
        using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            Mono.Cecil.MethodDefinition Find(string type, string method) => plugin.MainModule.Types
                .Single(t => t.Name == type).Methods.Single(m => m.Name == method);
            bool Calls(Mono.Cecil.MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference call && call.Name == name);

            // Notification boxes must measure every wrapped label individually rather than
            // lay up to three notices into a fixed-height 120 px area.
            var notice = Find("CoopNotifications", "Draw");
            Assert(Calls(notice, "CalcHeight") && Calls(notice, "NoticeWidth") &&
                   Calls(notice, "NoticeHeight") && Calls(notice, "NextNoticeY") &&
                   !Calls(notice, "BeginArea"),
                "Notification boxes grow with measured wrapped text and do not clip in a fixed-height area");
            Assert(Calls(Find("ClientBootstrapSynthesizer", "FilterBootstrapWithoutDynamicClones"), "IsGuide"),
                "Solo export bootstrap filter strips Co-op Guide items");
            Assert(plugin.MainModule.Types.Single(t => t.Name == "ClientBootstrapSynthesizer")
                .Methods.Any(m => m.Name == "StripDynamicClonesFromSaveContainer" &&
                    m.Parameters.Count == 5 &&
                    plugin.MainModule.Types.Single(t => t.Name == "ClientBootstrapSynthesizer").NestedTypes
                        .SelectMany(nt => nt.Methods).Concat(new[] { m }).Any(x => x.HasBody && Calls(x, "IsGuide"))),
                "Solo export save container stripper removes Co-op Guide prefabs");
            Assert(Calls(Find("EconomyOverhaulCompat", "AllowShopTrade"), "IsGuide"),
                "Economy Overhaul shop guard blocks selling Co-op Guide");
            Assert(Calls(Find("CoopGuideScrollPatches", "PreScrollLoad"), "CompleteScrollLoad") &&
                   Calls(Find("CoopGuideScrollPatches", "PreScrollLoad"), "UpdateLookText"),
                "PreScrollLoad replays pending remote scroll state and refreshes lookText");
            Assert(Calls(Find("CoopGuideScrollPatches", "MakeMatteParchment"), "EnableKeyword"),
                "MakeMatteParchment enables Standard shader off-keywords for matte parchment");
            Assert(Calls(Find("CoopGuideScrollPatches", "PreAltActivate"), "NotifyItemStateChanged"),
                "RMB roll/unroll syncs scroll open state to other players");
            Assert(Calls(Find("CoopGuideScrollPatches", "TickHeldGuideInput"), "OpenURL"),
                "Middle-click on held open guide opens full guide URL");
            var renderMethod = Find("CoopGuideScrollRenderer", "RenderAllPages");
            Assert(Calls(renderMethod, "ConvertMaskToTransparentInk"),
                "CoopGuideScrollRenderer converts ink mask to transparent alpha overlay");
            int clearTargetIdx = -1, releaseRtIdx = -1;
            for (int i = 0; i < renderMethod.Body.Instructions.Count; i++)
            {
                if (renderMethod.Body.Instructions[i].Operand is Mono.Cecil.MethodReference mr)
                {
                    if (mr.Name == "set_targetTexture") clearTargetIdx = i;
                    else if (mr.Name == "ReleaseTemporary") releaseRtIdx = i;
                }
            }
            Assert(clearTargetIdx >= 0 && releaseRtIdx > clearTargetIdx,
                "CoopGuideScrollRenderer detaches cam.targetTexture before RenderTexture.ReleaseTemporary");
            var hasPendingGetter = Find("ItemSync", "get_HasPendingBeltRepair");
            Assert(!hasPendingGetter.Body.Instructions.Any(i =>
                    i.Operand is Mono.Cecil.FieldReference fr && fr.Name == "_pendingBeltProjections"),
                "HasPendingBeltRepair tracks active coroutines instead of timed-out _pendingBeltProjections");
            Assert(!Calls(Find("CoopGuideNotice", "IsHoldingGuide"), "FindObjectsOfType"),
                "CoopGuideNotice held check is O(1) without per-frame FindObjectsOfType");
        }
    }
}
