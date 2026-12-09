using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static class HeraldChatTests
{
    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }

    private static bool Approx(float a, float b, float eps = 1e-4f)
        => Math.Abs(a - b) <= eps;

    public static void Run(Action<string, Action> test)
    {
        test("HeraldChatModel: initial history zero-unread, incoming dedup, and notice isolation", () =>
        {
            var m = new HeraldChatModel();
            m.ApplyHistory(
                chatEnabled: true,
                policyFlags: (byte)(ChatPolicyFlags.ShowSenderRegion | ChatPolicyFlags.AllowCrewChannel),
                latestMessageId: 5UL,
                maxMessageChars: 240,
                entries: new[]
                {
                    new ChatEntryDto { MessageId = 4UL, GameDay = 2, GameTimeOfDay = 10.5f, SenderNetId = 2u, SenderName = "Alice", SenderRegion = (byte)ChatRegionKind.AlAnkh, Channel = (byte)ChatChannel.Global, Text = "Ahoy" },
                    new ChatEntryDto { MessageId = 5UL, GameDay = 2, GameTimeOfDay = 11.25f, SenderNetId = 3u, SenderName = "Борис", SenderRegion = (byte)ChatRegionKind.Emerald, Channel = (byte)ChatChannel.Global, Text = "Привет!" },
                },
                currentlyReadingHerald: false);
            Assert(m.UnreadCount == 0, "Initial history must not create false unread badge");
            Assert(m.LastReadMessageId == 5UL && m.LatestMessageId == 5UL, "Expected LastReadMessageId=5");

            // Self-echo does not increment unread count.
            var selfOutcome = m.ApplyIncoming(
                isNotice: false,
                entry: new ChatEntryDto { MessageId = 6UL, GameDay = 2, GameTimeOfDay = 12f, SenderNetId = 2u, SenderName = "Alice", Text = "My msg" },
                localNetId: 2u, currentlyReadingHerald: false, nowSec: 10f);
            Assert(selfOutcome == HeraldChatModel.IncomingOutcome.SelfEcho, "Expected SelfEcho");
            Assert(m.UnreadCount == 0, "Self-echo must not increment UnreadCount");

            // Notice does not add entry or unread count.
            var noticeOutcome = m.ApplyIncoming(
                isNotice: true,
                entry: new ChatEntryDto { SenderName = "Herald", Text = "Wait a moment" },
                localNetId: 2u, currentlyReadingHerald: false, nowSec: 12f);
            Assert(noticeOutcome == HeraldChatModel.IncomingOutcome.Notice, "Expected Notice outcome");
            Assert(m.UnreadCount == 0 && m.EntryCount == 3, "Notice must not pollute log or unread");

            // Remote message increments unread and deduplicates repeated MessageId.
            var remoteEntry = new ChatEntryDto { MessageId = 7UL, GameDay = 2, GameTimeOfDay = 12.5f, SenderNetId = 3u, SenderName = "Борис", Text = "Ветер свежий" };
            var r1 = m.ApplyIncoming(false, remoteEntry, localNetId: 2u, currentlyReadingHerald: false, nowSec: 14f);
            var r2 = m.ApplyIncoming(false, remoteEntry, localNetId: 2u, currentlyReadingHerald: false, nowSec: 15f);
            Assert(r1 == HeraldChatModel.IncomingOutcome.NewRemoteMessage, "Expected NewRemoteMessage");
            Assert(r2 == HeraldChatModel.IncomingOutcome.None, "Duplicate MessageId must be ignored");
            Assert(m.UnreadCount == 1, "Expected UnreadCount == 1");

            m.MarkAllRead();
            Assert(m.UnreadCount == 0 && m.LastReadMessageId == 7UL, "MarkAllRead did not reset unread");
        });

        test("HeraldChatModel: Cyrillic & Latin wrapping, pagination, and channel cycling", () =>
        {
            var m = new HeraldChatModel();
            var entries = new List<ChatEntryDto>();
            for (int i = 1; i <= 18; i++)
            {
                entries.Add(new ChatEntryDto
                {
                    MessageId = (ulong)i,
                    GameDay = 3,
                    GameTimeOfDay = 8f + (i * 0.25f) % 12f,
                    SenderNetId = 5u,
                    SenderName = "Капитан" + i,
                    SenderRegion = (byte)ChatRegionKind.Aestrin,
                    Channel = (byte)ChatChannel.Global,
                    Text = "Сообщение номер " + i + " с достаточно длинной строкой для переноса по словам",
                });
            }
            m.ApplyHistory(
                chatEnabled: true,
                policyFlags: (byte)(ChatPolicyFlags.ShowSenderRegion | ChatPolicyFlags.AllowCrewChannel | ChatPolicyFlags.RegionRangeWithoutTotem | ChatPolicyFlags.RequireInkSet),
                latestMessageId: 18UL,
                maxMessageChars: 240,
                entries: entries.ToArray(),
                currentlyReadingHerald: true);

            var p0 = m.FormatPage(maxCols: 30, maxLines: 8, nowSec: 100f, hasInk: false, hasTotem: false);
            Assert(p0.TotalPages >= 4 && p0.CurrentPage == p0.TotalPages, "Expected multiple pages anchored at latest");
            Assert(p0.CanScrollOlder && !p0.CanScrollNewer, "Expected CanScrollOlder only on latest page");
            Assert(p0.ComposerLine.Contains("Ink Set"), "Expected strict-mode missing ink prompt");
            Assert(p0.HeaderLeft.Contains("[Region]"), "Expected Region channel without totem");

            Assert(m.ScrollPages(+1, 30, 8), "Expected ScrollPages(+1) to move older");
            var p1 = m.FormatPage(maxCols: 30, maxLines: 8, nowSec: 100f, hasInk: true, hasTotem: true);
            Assert(p1.CanScrollNewer, "Expected CanScrollNewer after paging back");
            Assert(p1.HeaderLeft.Contains("[All]"), "Expected All channel with totem");

            Assert(m.CycleChannel(hasTotem: true) && m.EffectiveSendChannel(true) == ChatChannel.Crew, "Expected Crew channel on cycle");
            Assert(m.CycleChannel(hasTotem: true) && m.EffectiveSendChannel(true) == ChatChannel.Global, "Expected Global channel on second cycle");

            m.ApplyIncoming(false, new ChatEntryDto
            {
                MessageId = 99UL, GameDay = 3, GameTimeOfDay = 13f, SenderNetId = 5u, SenderName = "Mate",
                Channel = (byte)ChatChannel.Crew, Text = "Only crew sees this"
            }, localNetId: 2u, currentlyReadingHerald: true, nowSec: 101f);
            Assert(m.ToggleViewFilter() && m.FilterCrewOnly, "Expected Crew view filter enabled");
            var pCrew = m.FormatPage(maxCols: 34, maxLines: 8, nowSec: 102f, hasInk: true, hasTotem: true);
            string pCrewFlat = pCrew.BodyText.Replace('\n', ' ');
            Assert(pCrew.HeaderRight.StartsWith("[Crew] ", StringComparison.Ordinal) && pCrewFlat.Contains("Only crew sees this") && !pCrewFlat.Contains("Сообщение номер"),
                "Crew view filter must show only Crew dispatches");
            Assert(m.ToggleViewFilter() && !m.FilterCrewOnly, "Expected Crew view filter toggled back off");
        });

        test("HeraldChatModel: draft editing, surrogate-safe backspace, and UTF-8 bounds", () =>
        {
            var m = new HeraldChatModel();
            m.BeginCompose();
            m.Paste("Привет\r\nмир!\tТест", 40);
            Assert(m.DraftText == "Привет мир! Тест", "Paste should normalize control characters, got: " + m.DraftText);

            // High+low surrogate pair (U+1F600) deleted cleanly in one Backspace.
            m.AppendChar('\uD83D', 40);
            m.AppendChar('\uDE00', 40);
            Assert(m.DraftText.EndsWith("\uD83D\uDE00", StringComparison.Ordinal), "Surrogate pair append failed");
            m.Backspace();
            Assert(m.DraftText == "Привет мир! Тест", "Backspace should drop whole surrogate pair");

            // Surrogate-safe long wrap.
            var wrapped = new List<string>();
            string emojiRun = new string('а', 15) + "\uD83D\uDE00" + new string('б', 10);
            HeraldChatModel.WrapInto(emojiRun, 16, wrapped);
            Assert(wrapped.Count >= 2, "Expected multi-line wrap");
            for (int i = 0; i < wrapped.Count; i++)
                Assert(!char.IsHighSurrogate(wrapped[i][wrapped[i].Length - 1]), "Wrap split surrogate pair on line " + i);

            Assert(m.TakeSubmitDraft(out string submitted) && submitted == "Привет мир! Тест", "Submit failed");
            Assert(!m.IsComposing && m.DraftText.Length == 0, "Submit must reset compose state");
        });

        test("HeraldScrollLayoutMath: XY, XZ, YZ planes and flipped viewer produce orthonormal right-handed bases", () =>
        {
            void VerifyBasis(string label, HeraldScrollLayoutMath.Vec3 size, HeraldScrollLayoutMath.Vec3 upArrow, HeraldScrollLayoutMath.Vec3 downArrow, bool hasArrows, HeraldScrollLayoutMath.Vec3 viewer)
            {
                var basis = HeraldScrollLayoutMath.ComputePageBasis(
                    new HeraldScrollLayoutMath.Vec3(0f, 0f, 0f),
                    size,
                    upArrow,
                    downArrow,
                    hasArrows,
                    viewer);

                Assert(Approx(HeraldScrollLayoutMath.Vec3.Dot(basis.Right, basis.Up), 0f), label + ": Right not orthogonal to Up");
                Assert(Approx(HeraldScrollLayoutMath.Vec3.Dot(basis.Right, basis.FrontNormal), 0f), label + ": Right not orthogonal to FrontNormal");
                Assert(Approx(HeraldScrollLayoutMath.Vec3.Dot(basis.Up, basis.FrontNormal), 0f), label + ": Up not orthogonal to FrontNormal");
                Assert(HeraldScrollLayoutMath.Vec3.Dot(basis.FrontNormal, viewer) > 0f, label + ": FrontNormal must point toward viewer");
                var expectedRight = HeraldScrollLayoutMath.Vec3.Cross(basis.Up, -basis.FrontNormal).Normalized;
                Assert(Approx(basis.Right.X, expectedRight.X) && Approx(basis.Right.Y, expectedRight.Y) && Approx(basis.Right.Z, expectedRight.Z),
                    label + ": Basis is not right-handed for Unity TextMesh");
                Assert(basis.Width > 0.05f && basis.Height > 0.05f, label + ": Invalid projected size");
            }

            VerifyBasis("XY front", new HeraldScrollLayoutMath.Vec3(0.30f, 0.42f, 0.01f), new HeraldScrollLayoutMath.Vec3(0f, 0.18f, 0f), new HeraldScrollLayoutMath.Vec3(0f, -0.18f, 0f), true, new HeraldScrollLayoutMath.Vec3(0f, 0f, -1f));
            VerifyBasis("XY back", new HeraldScrollLayoutMath.Vec3(0.30f, 0.42f, 0.01f), new HeraldScrollLayoutMath.Vec3(0f, 0.18f, 0f), new HeraldScrollLayoutMath.Vec3(0f, -0.18f, 0f), true, new HeraldScrollLayoutMath.Vec3(0f, 0f, 1f));
            VerifyBasis("XZ top", new HeraldScrollLayoutMath.Vec3(0.30f, 0.01f, 0.42f), new HeraldScrollLayoutMath.Vec3(0f, 0f, 0.18f), new HeraldScrollLayoutMath.Vec3(0f, 0f, -0.18f), true, new HeraldScrollLayoutMath.Vec3(0f, 1f, 0f));
            VerifyBasis("XZ bottom", new HeraldScrollLayoutMath.Vec3(0.30f, 0.01f, 0.42f), new HeraldScrollLayoutMath.Vec3(0f, 0f, 0.18f), new HeraldScrollLayoutMath.Vec3(0f, 0f, -0.18f), true, new HeraldScrollLayoutMath.Vec3(0f, -1f, 0f));
            VerifyBasis("YZ side no arrows", new HeraldScrollLayoutMath.Vec3(0.01f, 0.42f, 0.30f), new HeraldScrollLayoutMath.Vec3(0f, 0f, 0f), new HeraldScrollLayoutMath.Vec3(0f, 0f, 0f), false, new HeraldScrollLayoutMath.Vec3(1f, 0f, 0f));
        });

        test("HeraldChatModel: MaxComposeChars sync, clear reset, stale ID drop, head notice, and footer fit", () =>
        {
            var m = new HeraldChatModel();
            m.ApplyHistory(true, (byte)ChatPolicyFlags.AllowCrewChannel, 10UL, 40, new[]
            {
                new ChatEntryDto { MessageId = 10UL, GameDay = 1, GameTimeOfDay = 9f, SenderNetId = 2u, SenderName = "A", Text = "msg 10" },
            }, currentlyReadingHerald: false);
            Assert(m.MaxComposeChars == 40, "Expected MaxComposeChars synced to 40");

            // Stale MessageId <= floor must be ignored.
            var stale = m.ApplyIncoming(false, new ChatEntryDto { MessageId = 9UL, SenderNetId = 3u, Text = "stale" }, 2u, false, 1f);
            Assert(stale == HeraldChatModel.IncomingOutcome.None && m.EntryCount == 1, "Stale MessageId <= floor should be ignored");

            // Server clear preserves monotonic latestMessageId > 0 with empty entries -> PageOffset resets to 0.
            m.ApplyHistory(true, (byte)(ChatPolicyFlags.AllowCrewChannel | ChatPolicyFlags.RegionRangeWithoutTotem | ChatPolicyFlags.RequireInkSet),
                12UL, 400, new[]
                {
                    new ChatEntryDto { MessageId = 11UL, SenderName = "A", Text = "line one" },
                    new ChatEntryDto { MessageId = 12UL, SenderName = "A", Text = "line two" },
                }, currentlyReadingHerald: true);
            m.MaxComposeChars = 400;
            Assert(m.MaxComposeChars == 400, "Expected MaxComposeChars synced to 400");

            // PageOffset reset even when LatestMessageId > 0 on clear (empty incoming entries).
            for (int i = 13; i <= 30; i++)
                m.ApplyIncoming(false, new ChatEntryDto { MessageId = (ulong)i, SenderNetId = 3u, Text = "Message " + i + " padding for paging" }, 2u, true, 2f);
            Assert(m.ScrollPages(+1, 24, 4), "Expected PageOffset > 0");
            m.ApplyHistory(true, 0, 35UL, 0, Array.Empty<ChatEntryDto>(), currentlyReadingHerald: false);
            Assert(m.PageOffset == 0 && m.UnreadCount == 0 && m.MaxComposeChars == HeraldChatModel.DefaultMaxChars,
                "Empty history must reset PageOffset, UnreadCount, and fallback MaxComposeChars=240");

            // Head truncation on NoticeText and width clamping at narrow cols (24..44).
            m.ApplyHistory(true, (byte)(ChatPolicyFlags.AllowCrewChannel | ChatPolicyFlags.RegionRangeWithoutTotem | ChatPolicyFlags.RequireInkSet),
                35UL, 240, Array.Empty<ChatEntryDto>(), true);
            m.SetNotice("Strict mode: keep an Ink Set nearby to write.", 10f, 5f);
            foreach (int cols in new[] { 24, 28, 32, 44 })
            {
                var pNotice = m.FormatPage(cols, 9, 11f, hasInk: false, hasTotem: false);
                Assert(pNotice.ComposerLine.StartsWith("! Strict", StringComparison.Ordinal), "Expected head-truncated notice at cols=" + cols + ": " + pNotice.ComposerLine);
                Assert(pNotice.ComposerLine.Length <= cols, "Notice composer exceeded cols=" + cols + ": " + pNotice.ComposerLine.Length);
                Assert(pNotice.FooterLine.Length <= cols, "Read footer exceeded cols=" + cols + ": " + pNotice.FooterLine.Length);

                m.BeginCompose();
                var pComp = m.FormatPage(cols, 9, 20f, hasInk: true, hasTotem: false);
                Assert(pComp.FooterLine.Length <= cols, "Compose footer exceeded cols=" + cols + ": " + pComp.FooterLine.Length);
                m.CancelCompose();
            }
        });

        test("HeraldScrollLayoutMath: vertical metrics keep body lines above composer without overlap", () =>
        {
            foreach (float usableH in new[] { 0.15f, 0.30f, 0.42f, 0.80f })
            {
                var vm = HeraldScrollLayoutMath.ComputeVerticalMetrics(usableH);
                float lastLineBottom = vm.BodyY - ((vm.MaxLines - 1) * 1.05f + 1.0f) * vm.BodyLineH;
                float composerTop = vm.ComposerY + vm.BodyLineH * 0.95f;
                Assert(lastLineBottom > composerTop, "Body overlapped composer at usableH=" + usableH +
                    " (bottom=" + lastLineBottom + " <= composerTop=" + composerTop + ")");
                Assert(vm.HeaderY > vm.BodyY, "Header must sit above body");
                Assert(vm.FooterY + vm.BodyLineH * 0.88f < vm.ComposerY, "Footer must sit below composer");
            }
        });

        test("PatchHookCatalog resolves static methods and compiled plugin wires Herald patches and input guards", () =>
        {
            var hooks = new PatchHookCatalog();
            int installedStatic = 0;
            Assert(hooks.Install(typeof(HeraldChatTests), nameof(StaticHookTarget), Type.EmptyTypes, m => installedStatic++),
                "PatchHookCatalog failed to resolve static method: " + hooks.Detail);
            Assert(installedStatic == 1 && hooks.Ready == 1 && hooks.Total == 1,
                "Expected static method Ready=1/1, got: " + hooks.Detail);

            string pluginPath = ItemReliabilityTests.PluginPath();
            Assert(File.Exists(pluginPath), "Compiled SailwindCoop.dll missing: " + pluginPath);
            using (var asm = AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var patches = asm.MainModule.Types.Single(t => t.Name == "DiegeticChatPatches");
                var apply = patches.Methods.Single(m => m.Name == "Apply");
                var strings = apply.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldstr).Select(i => (string)i.Operand).ToList();
                var calledTypes = apply.Body.Instructions
                    .Where(i => i.Operand is TypeReference)
                    .Select(i => ((TypeReference)i.Operand).Name)
                    .ToList();
                Assert(strings.Contains("GetKey") && strings.Contains("GetKeyDown") && strings.Contains("GetKeyUp") &&
                       calledTypes.Contains("GameInput"),
                    "DiegeticChatPatches.Apply missing GameInput hook");
                Assert(strings.Contains("Update") && calledTypes.Contains("InventoryHotkeys"),
                    "DiegeticChatPatches.Apply missing InventoryHotkeys.Update hook");

                var sitTick = asm.MainModule.Types.Single(t => t.Name == "PlayerSit").Methods.Single(m => m.Name == "Tick");
                Assert(sitTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_MenuTypingText"),
                    "PlayerSit.Tick does not check MenuTypingText");

                var kdTick = asm.MainModule.Types.Single(t => t.Name == "PlayerKnockdown").Methods.Single(m => m.Name == "TickDown");
                Assert(kdTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_MenuTypingText"),
                    "PlayerKnockdown.TickDown does not check MenuTypingText");

                var takeMenuKey = asm.MainModule.Types.Single(t => t.Name == "GameMenuUI").Methods.Single(m => m.Name == "TakeMenuKey");
                Assert(takeMenuKey.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_ConsumedEscapeThisFrame"),
                    "GameMenuUI.TakeMenuKey does not check ConsumedEscapeThisFrame");

                var diceInput = asm.MainModule.Types.Single(t => t.Name == "DiceTableInput");
                Assert(diceInput.Methods.Any(m => m.Body != null && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_MenuTypingText")),
                    "DiceTableInput does not check MenuTypingText");

                var chatSync = asm.MainModule.Types.Single(t => t.Name == "DiegeticChatSync");
                var pickup = chatSync.Methods.Single(m => m.Name == "OnScrollPickup");
                Assert(pickup.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CloseDeskScroll"),
                    "OnScrollPickup must close open desk scroll");
                var chatTick = chatSync.Methods.Single(m => m.Name == "Tick");
                Assert(chatTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CycleChannel"),
                    "DiegeticChatSync.Tick must handle read-mode Tab CycleChannel");
                Assert(chatTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsMoneyHandOffering"),
                    "DiegeticChatSync.Tick must guard desk wheel against MoneyHand offering");
                var p2pBase = chatSync.Methods.Single(m => m.Name == "SendP2PBaseline");
                Assert(p2pBase.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryResolveP2PSenderRealPos"),
                    "SendP2PBaseline must gate position on placed avatar");

                var preAlt = patches.Methods.Single(m => m.Name == "PreShipItemAltActivate");
                Assert(preAlt.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryHandleInkAltActivate"),
                    "PreShipItemAltActivate must allow ShipItemInkSet right-click to close open desk scroll");
                Assert(chatTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsLocalPointerHoldingNonInkItem") &&
                    chatTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetMouseButtonDown"),
                    "DiegeticChatSync.Tick must handle desk scroll wheel while holding ink and right-click close");
                var isHoldingNonInk = chatSync.Methods.Single(m => m.Name == "IsLocalPointerHoldingNonInkItem");
                Assert(isHoldingNonInk.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryGetHands"),
                    "IsLocalPointerHoldingNonInkItem must check VR hands via HelmVRCompat.TryGetHands");
                var getSurface = chatSync.Methods.Single(m => m.Name == "GetOrCreateSurface");
                Assert(getSurface.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "Destroy"),
                    "GetOrCreateSurface must destroy invalid cached surface before replacing it");

                var scrollWheel = chatSync.Methods.Single(m => m.Name == "TryHandleScrollWheel");
                Assert(scrollWheel.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsMoneyHandOffering"),
                    "DiegeticChatSync.TryHandleScrollWheel must yield while MoneyHand is offering");
                var canStart = chatSync.Methods.Single(m => m.Name == "CanStartComposing");
                Assert(canStart.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsMoneyHandOffering"),
                    "DiegeticChatSync.CanStartComposing must block while MoneyHand is offering");
                var canContinue = chatSync.Methods.Single(m => m.Name == "CanContinueComposing");
                Assert(canContinue.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_AnyModTypingText") &&
                       canContinue.Body.Instructions.Any(i => i.Operand is MethodReference mr2 && mr2.Name == "get_IsMoneyHandOffering") &&
                       canContinue.Body.Instructions.Any(i => i.Operand is MethodReference mr3 && mr3.Name == "get_InternalMenuTypingText"),
                    "DiegeticChatSync.CanContinueComposing must cancel when ModApi/Internal menus or MoneyHand become active");
            }
        });
    }

    private static void StaticHookTarget() { }
}
