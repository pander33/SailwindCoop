using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using LiteNetLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Synchronizes mission boards and letter deliveries for DogEggz's Postal Expansion (1.1.3 to 1.1.9).
    /// Guests request offers from the host. A mission snapshot carries the mail kind and letter ID
    /// so the guest can restore the metadata Postal Expansion stores outside the Mission object.
    /// Init checks the reflected plugin API before enabling postal sync.
    /// </summary>
    public static class PostalExpansionCompat
    {
        public const string Guid = "com.DogEggz.postalexpansion";

        public const byte KindNone = 0, KindUrgent = 1, KindGolden = 2, KindRegistered = 3, KindAnonymous = 4, KindExpress = 5;

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;
        private static string _version = "";

        private static Type _tabType, _kindType;
        private static MethodInfo _available, _currentTab, _draw, _updateHighlights;
        private static MethodInfo _isLetter, _isExpress, _isUrgent, _markUrgent, _isGolden, _markGolden;
        private static MethodInfo _expressPrefab, _letterPrefab, _goodJoining;
        private static MethodInfo _regTryGet, _anonTryGet, _letterTryGet, _letterDelivered, _isOpen;
        private static MethodInfo _getKind, _getDisplayName;
        private static Type _deliveryArea;
        private static MethodInfo _matchingLetter, _getDialogue, _showDialogue;
        private static FieldInfo _waitingLetter, _closedNotice, _dialogueArea;
        private static PropertyInfo _deliveryWindow;
        private static object _regSet, _anonSet;
        private static MethodInfo _regAttach, _anonAttach;
        private static PostalLetterLayout _letterLayout;
        private static readonly List<PostalRegionChoice> _regionChoices = new List<PostalRegionChoice>();
        private static readonly List<string> _missing = new List<string>();

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                {
                    Plugin.Logger.LogInfo("[PostalCompat] Postal Expansion not installed.");
                    return;
                }
                IsInstalled = true;
                _version = info.Metadata.Version.ToString();
                var asm = info.Instance != null ? info.Instance.GetType().Assembly
                    : AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "PostalExpansion");

                Bind(asm);
                AddRegionChoice(EconomyOverhaulCompat.BoardRegionChoice());
                _syncEnabled = _missing.Count == 0;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo($"[PostalCompat] Postal Expansion v{_version} detected; the host's mail boards and letters are shared.");
                else
                    Plugin.Logger.LogWarning($"[PostalCompat] Postal Expansion v{_version} detected, but {_missing.Count} member(s) did not resolve " +
                        $"({string.Join(", ", _missing.Take(6).ToArray())}). Postal sync disabled: guests see vanilla boards. " +
                        "Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[PostalCompat] Detection threw. Postal sync disabled. " + e);
            }
        }

        /// <summary>Resolve every member the adapter uses; what is absent goes to _missing.</summary>
        private static void Bind(Assembly asm)
        {
            _missing.Clear();
            _regionChoices.Clear();
            Type ui = T(asm, "PostalExpansion.PostalMissionUi"), mail = T(asm, "PostalExpansion.PostalMail");
            Type urgent = T(asm, "PostalExpansion.UrgentExpressMail"), golden = T(asm, "PostalExpansion.GoldenDeliveryMissions");
            Type reg = T(asm, "PostalExpansion.RegisteredLetterMissions"), anon = T(asm, "PostalExpansion.AnonymousLetterMissions");
            Type letterDef = T(asm, "PostalExpansion.LetterMissionDefinition");
            _deliveryArea = T(asm, "PostalExpansion.LetterDeliveryArea");
            Type dialogueArea = T(asm, "PostalExpansion.LetterDialoguePresenceArea");
            Type letters = T(asm, "PostalExpansion.LetterMissions"), hours = T(asm, "PostalExpansion.LetterDeliveryHours");
            Type window = T(asm, "PostalExpansion.LetterDeliveryWindow");
            _letterLayout = PostalLetterLayout.Resolve(name => asm?.GetType("PostalExpansion." + name), _missing);
            Type display = T(asm, "PostalExpansion.SpecialMailDisplay");
            _tabType = T(asm, "PostalExpansion.PostalMissionTab");
            _kindType = T(asm, "PostalExpansion.SpecialMailKind");

            if (_missing.Count == 0)
            {
                Type regDef = _letterLayout.RegisteredDefinition, anonDef = _letterLayout.AnonymousDefinition;
                _available = M(ui, "GetAvailableMissions", typeof(Port), _tabType);
                _currentTab = M(ui, "GetCurrentTab", typeof(MissionListUI));
                // Optional: 1.1.9 shields the page it draws from other mods' DisplayMissions patches.
                _draw = AccessTools.Method(ui, "Draw", new[] { typeof(MissionListUI), typeof(Mission[]) });
                _updateHighlights = AccessTools.Method(ui, "UpdateMissionHighlights", new[] { typeof(MissionListUI) });
                _isLetter = M(mail, "IsRegisteredLetter", typeof(SaveablePrefab));
                _isExpress = M(mail, "IsExpressMail", typeof(SaveablePrefab));
                _expressPrefab = M(T(asm, "PostalExpansion.PostalExpressMail"), "get_Prefab");
                _letterPrefab = M(T(asm, "PostalExpansion.Letter"), "get_Prefab");
                // Optional: since 1.1.4 all mail shares one item number, and joining a mission makes a parcel its kind.
                Type kinds = asm.GetType("PostalExpansion.PostalItemKinds");
                _goodJoining = kinds != null ? M(kinds, "GoodJoining", typeof(Mission), typeof(GameObject)) : null;
                _isUrgent = M(urgent, "IsUrgent", typeof(Mission));
                _markUrgent = M(urgent, "MarkRuntime", typeof(Mission));
                _isGolden = M(golden, "IsGolden", typeof(Mission));
                _markGolden = M(golden, "MarkRuntime", typeof(Mission));
                _regTryGet = M(reg, "TryGetDefinition", typeof(Mission), regDef.MakeByRefType());
                _anonTryGet = M(anon, "TryGetDefinition", typeof(Mission), anonDef.MakeByRefType());
                _letterTryGet = M(letters, "TryGetDefinition", typeof(Mission), letterDef.MakeByRefType());
                _letterDelivered = M(letters, "MissionDelivered", typeof(Mission));
                _isOpen = M(hours, "IsOpen", window);
                _matchingLetter = M(_deliveryArea, "TryGetMatchingMission", typeof(Good), typeof(Mission).MakeByRefType());
                _getDialogue = M(letterDef, "GetDeliveryDialogue", typeof(Mission));
                _showDialogue = M(dialogueArea, "ShowForDelivery", typeof(string));
                _deliveryWindow = AccessTools.Property(letterDef, "DeliveryWindow");
                _waitingLetter = AccessTools.Field(_deliveryArea, "waitingLetter");
                _closedNotice = AccessTools.Field(_deliveryArea, "closedNoticeShown");
                _dialogueArea = AccessTools.Field(_deliveryArea, "dialogueArea");
                if (_deliveryWindow == null || _waitingLetter == null || _closedNotice == null || _dialogueArea == null)
                    _missing.Add("LetterDeliveryArea state");
                _getKind = M(display, "GetKind", typeof(Mission));
                _getDisplayName = M(display, "GetDisplayName", _kindType);
                _regSet = AccessTools.Field(reg, "Missions")?.GetValue(null);
                _anonSet = AccessTools.Field(anon, "Missions")?.GetValue(null);
                _regAttach = _regSet != null ? AccessTools.Method(_regSet.GetType(), "Attach", new[] { typeof(Mission), regDef }) : null;
                _anonAttach = _anonSet != null ? AccessTools.Method(_anonSet.GetType(), "Attach", new[] { typeof(Mission), anonDef }) : null;
                if (_regAttach == null) _missing.Add("RegisteredLetterMissions.Missions.Attach");
                if (_anonAttach == null) _missing.Add("AnonymousLetterMissions.Missions.Attach");
                // Optional: older releases have no region filter.
                AddRegionChoice(PostalRegionChoice.Create(asm.GetType("PostalExpansion.PostalRegionFilter"), "region"));
            }
        }

        private static void AddRegionChoice(PostalRegionChoice choice)
        {
            if (choice != null) _regionChoices.Add(choice);
        }

        internal static bool GuestBoard => SyncEnabled && CoopBehaviour.Instance?.PlayingCoop == true &&
            SessionGateway.IsBubbleMember() && SessionGateway.HasRemoteModFeature(ModFeatures.PostalExpansion) &&
            MissionSync.Instance?.IsLeaderInSameCrew() == true;
        internal static bool PostalSessionActive => SyncEnabled && CoopBehaviour.Instance?.PlayingCoop == true &&
            (SessionGateway.IsBubbleMember() || SessionGateway.IsDedicatedPlaying) &&
            SessionGateway.HasRemoteModFeature(ModFeatures.PostalExpansion);
        private static PostalBoardRequestMsg _pendingBoard;
        private static int _pendingBoardFrame = -1;
        private static uint _pendingBoardLeaderNetId;
        private static object _pendingBoardSession;
        private static ulong _pendingBoardSessionId, _pendingBoardWorldEpoch;
        private static uint _pendingBoardBubble, _pendingBoardBubbleEpoch;
        private static float _pendingBoardSentAt;
        private static int _pendingBoardRetries;
        private static readonly DeferredMissionBoards<PostalBoardRequestMsg> DeferredBoards = new DeferredMissionBoards<PostalBoardRequestMsg>();
        private static object _deferredSession;
        private static ulong _deferredSessionId, _deferredWorldEpoch;
        private static uint _deferredBubble, _deferredBubbleEpoch, _deferredLeader;
        private static float _deferredCheckAt;
        private static bool? _lastCrewRosterGuestBoard;
        private const float PendingLetterTimeoutSeconds = 15f;
        private const float DropOffRetryCooldownSeconds = 5f;
        private sealed class PendingLetter
        {
            public Component Area;
            public Good Letter;
            public string Dialogue;
            public float SentAt;
        }
        private struct DropOffWait
        {
            public Good Letter;
            public bool HoldUntilAuthorityChange;
            public float RetryAt;
        }
        private static readonly Dictionary<uint, PendingLetter> PendingLetters = new Dictionary<uint, PendingLetter>();
        private static readonly Dictionary<Component, DropOffWait> _dropOffWait = new Dictionary<Component, DropOffWait>();

        internal static void ApplyPatches(Harmony harmony) => RegisterHooks(
            (target, hook) => harmony.Patch(target, postfix: hook),
            (target, hook) => harmony.Patch(target, prefix: hook),
            (target, prefix, finalizer) => harmony.Patch(target, prefix: prefix, finalizer: finalizer));

        private static void RegisterHooks(Action<MethodInfo, HarmonyMethod> addPostfix, Action<MethodInfo, HarmonyMethod> addPrefix,
            Action<MethodInfo, HarmonyMethod, HarmonyMethod> addScope)
        {
            if (!_syncEnabled) return;
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(MissionListUI), nameof(MissionListUI.EnablePortMissionUI),
                new[] { typeof(Mission[]), typeof(Transform), typeof(PortDude) },
                target => addPostfix(target, Callback(nameof(BoardChanged))));
            hooks.Install(typeof(MissionListUI), nameof(MissionListUI.ResetPage), Type.EmptyTypes,
                target => addPostfix(target, Callback(nameof(BoardChanged))));
            hooks.Install(typeof(MissionListUI), nameof(MissionListUI.ChangePage), new[] { typeof(int) },
                target => addPostfix(target, Callback(nameof(BoardChanged))));
            hooks.Install(typeof(MissionDetailsUI), nameof(MissionDetailsUI.ClickButton), Type.EmptyTypes,
                target => addPostfix(target, Callback(nameof(OfferClicked))));
            hooks.Install(typeof(Good), nameof(Good.Deliver), Type.EmptyTypes,
                target => addPrefix(target, Callback(nameof(BeforeLetterDelivery))));
            hooks.Install(_deliveryArea, "TryDeliver", Type.EmptyTypes,
                target => addPrefix(target, Callback(nameof(BeforeDropOff))));
            hooks.Install(_available?.DeclaringType, "GetAvailableMissions", new[] { typeof(Port), _tabType },
                target => addScope(target, Callback(nameof(BeginPostalPriceScope)), Callback(nameof(EndPostalPriceScope))));
            if (hooks.Installed != hooks.Total) _syncEnabled = false;
            PatchHealth.Report("Postal Expansion", hooks);
        }

        private static HarmonyMethod Callback(string method)
            => new HarmonyMethod(typeof(PostalExpansionCompat), method) { after = new[] { Guid } };

        // Postal's extra mail generators also read knownPrices outside the native generator.
        private static void BeginPostalPriceScope(Port __0, out IDisposable __state)
        {
            __state = null;
            try { __state = MarketSync.Instance?.BeginMissionPriceReports(__0); }
            catch (Exception e) { Report(e); }
        }

        private static Exception EndPostalPriceScope(IDisposable __state, Exception __exception)
        {
            try { __state?.Dispose(); }
            catch (Exception e) { Report(e); }
            return __exception;
        }

        // Taking an offer makes the mod redraw this machine's own list, which is not the simulator's.
        // The journal asks again when the offer is accepted; this also covers a refusal.
        private static void OfferClicked() => PatchGuard.Run(() => RefreshGuestBoard(force: true), Report);

        private static void BoardChanged(MissionListUI __instance) => RequestGuestBoard(__instance, force: false);

        private static void RequestGuestBoard(MissionListUI ui, bool force, bool retry = false)
        {
            if (!GuestBoard || !GameState.inPortMissionList) return;
            PatchGuard.Run(() =>
            {
                var board = Traverse.Create(ui);
                var port = board.Field("currentPortDude").GetValue<PortDude>()?.GetPort();
                if (port == null) return;
                int page = board.Field("currentPage").GetValue<int>();
                byte tab = CurrentTab(ui.worldMissions);
                int frame = SafeFrameCount();
                uint leaderNetId = CoopBehaviour.Instance?.Authority?.LeaderNetId ?? 0u;
                if (!force && _pendingBoard != null && frame >= 0 && _pendingBoardFrame == frame &&
                    _pendingBoardLeaderNetId == leaderNetId && PendingBoardRouteCurrent() &&
                    _pendingBoard.Port == port.portIndex && _pendingBoard.Page == page && _pendingBoard.Tab == tab)
                    return;
                _pendingBoard = new PostalBoardRequestMsg
                {
                    Request = SessionCounters.NextRevision(), Port = port.portIndex,
                    Page = page, Tab = tab,
                };
                _pendingBoardFrame = frame;
                _pendingBoardLeaderNetId = leaderNetId;
                var session = CoopBehaviour.Instance?.Dedicated;
                var authority = CoopBehaviour.Instance?.Authority;
                _pendingBoardSession = session;
                _pendingBoardSessionId = session?.SessionId ?? 0;
                _pendingBoardWorldEpoch = session?.WorldEpoch ?? 0;
                _pendingBoardBubble = authority?.ActiveBubbleId ?? 0;
                _pendingBoardBubbleEpoch = authority?.ActiveBubbleEpoch ?? 0;
                _pendingBoardSentAt = SafeRealtime();
                _pendingBoardRetries = retry ? _pendingBoardRetries + 1 : 0;
                _lastCrewRosterGuestBoard = true;
                SessionGateway.SendMod(_pendingBoard, ModFeatures.PostalExpansion, DeliveryMethod.ReliableOrdered);
            }, Report);
        }

        internal static void OnBoardRequest(PostalBoardRequestMsg request)
        {
            if (!SyncEnabled || !SessionGateway.IsHostOrBubbleLeader() ||
                !SessionGateway.HasPeerModFeature(ModFeatures.PostalExpansion)) return;
            if (QueueDeferredBoard(request)) return;
            SendBoard(request, SessionGateway.HasPeerModFeature(ModFeatures.EconomyOverhaul));
        }

        private static bool DeferredRouteCurrent()
        {
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var authority = coop?.Authority;
            return SyncEnabled && SessionGateway.IsGameplayConnected() && SessionGateway.IsHostOrBubbleLeader() &&
                session != null && authority != null && ReferenceEquals(session, _deferredSession) &&
                session.SessionId == _deferredSessionId && session.WorldEpoch == _deferredWorldEpoch &&
                authority.ActiveBubbleId == _deferredBubble && authority.ActiveBubbleEpoch == _deferredBubbleEpoch &&
                authority.LeaderNetId == _deferredLeader;
        }

        internal static void ClearDeferredBoards()
        {
            DeferredBoards.Clear();
            _deferredSession = null;
            _deferredCheckAt = 0f;
        }

        private static bool BoardReady(PostalBoardRequestMsg request) =>
            MarketSync.Instance?.ShouldDeferMissionBoard(PortAt(request.Port), request.Tab) != true;

        private static bool QueueDeferredBoard(PostalBoardRequestMsg request)
        {
            if (!DeferredBoards.IsEmpty && !DeferredRouteCurrent()) ClearDeferredBoards();
            if (DeferredBoards.IsEmpty && BoardReady(request)) return false;
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var authority = coop?.Authority;
            if (session == null || authority == null || !SessionGateway.IsGameplayConnected() || !SessionGateway.IsHostOrBubbleLeader()) return false;
            if (DeferredBoards.IsEmpty)
            {
                _deferredSession = session;
                _deferredSessionId = session.SessionId;
                _deferredWorldEpoch = session.WorldEpoch;
                _deferredBubble = authority.ActiveBubbleId;
                _deferredBubbleEpoch = authority.ActiveBubbleEpoch;
                _deferredLeader = authority.LeaderNetId;
            }
            float now = SafeRealtime();
            if (!DeferredBoards.TryEnqueue(request, now))
            {
                // Bounded queue; flush older requests before answering a newer one.
                DeferredBoards.Pump(now, true, BoardReady, SendDeferredBoard);
                DeferredBoards.TryEnqueue(request, now);
            }
            return true;
        }

        internal static void TickDeferredBoards()
        {
            if (DeferredBoards.IsEmpty && (_pendingBoard == null || !MarketSync.MissionPricesConfigured)) return;
            float now = SafeRealtime();
            RetryPendingBoard(now);
            if (DeferredBoards.IsEmpty || now < _deferredCheckAt) return;
            _deferredCheckAt = now + 1f;
            if (!DeferredRouteCurrent()) { ClearDeferredBoards(); return; }
            DeferredBoards.Pump(now, false, BoardReady, SendDeferredBoard);
        }

        private static bool PendingBoardRouteCurrent()
        {
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var authority = coop?.Authority;
            return SessionGateway.IsGameplayConnected() && session != null && authority != null &&
                ReferenceEquals(session, _pendingBoardSession) && session.SessionId == _pendingBoardSessionId &&
                session.WorldEpoch == _pendingBoardWorldEpoch && authority.ActiveBubbleId == _pendingBoardBubble &&
                authority.ActiveBubbleEpoch == _pendingBoardBubbleEpoch && authority.LeaderNetId == _pendingBoardLeaderNetId;
        }

        // A request interrupted by a delayed or replaced simulator may not be an empty
        // board. Retry its still-open view at most twice; a nonempty reply clears it.
        private static void RetryPendingBoard(float now)
        {
            var request = _pendingBoard;
            if (!MarketSync.MissionPricesConfigured || request == null || now < _pendingBoardSentAt + 10f) return;
            var ui = MissionListUI.instance;
            if (_pendingBoardRetries >= 2 || !GuestBoard || !GameState.inPortMissionList || ui == null ||
                !PendingBoardRouteCurrent())
            { _pendingBoard = null; return; }
            var board = Traverse.Create(ui);
            if (board.Field("currentPortDude").GetValue<PortDude>()?.GetPort()?.portIndex != request.Port ||
                CurrentTab(ui.worldMissions) != request.Tab || board.Field("currentPage").GetValue<int>() != request.Page)
            { _pendingBoard = null; return; }
            RequestGuestBoard(ui, force: true, retry: true);
        }

        private static void SendDeferredBoard(PostalBoardRequestMsg request, bool complete)
        {
            if (!DeferredRouteCurrent()) return;
            try
            {
                // Consume the server's pending route even after the bounded wait. Never
                // label a partially populated board as complete while destinations are still unavailable.
                if (!complete)
                    SendEmptyBoard(request);
                else SendBoard(request, includeEconomyOverhaul: false);
            }
            catch (Exception e) { Report(e); }
        }

        private static void SendEmptyBoard(PostalBoardRequestMsg request) =>
            SessionGateway.Send(new PostalBoardMsg { Address = request, Total = 0,
                Offers = new MissionJournalMsg { Missions = Array.Empty<MissionEntry>() } }, DeliveryMethod.ReliableOrdered);

        private static void SendBoard(PostalBoardRequestMsg request, bool includeEconomyOverhaul)
        {
            var port = PortAt(request.Port);
            if (!TryBuildBoard(port, request.Tab, request.Page, out var offered, out int total)) { SendEmptyBoard(request); return; }
            var entries = new List<MissionEntry>(offered.Length);
            for (int i = 0; i < offered.Length; i++)
            {
                if (offered[i] == null) continue;
                var d = offered[i].PrepareSaveData();
                var e = new MissionEntry
                {
                    MissionIndex = (byte)i, OriginPort = d.originPort, DestinationPort = d.destinationPort,
                    GoodPrefabIndex = d.goodPrefabIndex, GoodCount = d.goodCount, TotalPrice = d.totalPrice,
                    InsuranceLevel = d.insuranceLevel, Distance = d.distance, DueDay = d.dueDay, PostalTab = request.Tab,
                };
                Describe(offered[i], out e.PostalKind, out e.PostalLetterId);
                if (includeEconomyOverhaul &&
                    EconomyOverhaulCompat.ReadOffer(offered[i], out e.ModModifiers, out bool world, out e.ModOffered))
                    e.ModFlags = (byte)(1 | (world ? 2 : 0));
                entries.Add(e);
            }
            SessionGateway.Send(new PostalBoardMsg
            {
                Address = request, Total = total, Offers = new MissionJournalMsg { Missions = entries.ToArray() },
            }, DeliveryMethod.ReliableOrdered);
        }

        internal static void OnBoard(PostalBoardMsg message)
        {
            var ui = MissionListUI.instance;
            var request = message.Address;
            if (!GuestBoard || !GameState.inPortMissionList || ui == null || _pendingBoard?.Request != request.Request || !PendingBoardRouteCurrent()) return;
            var board = Traverse.Create(ui);
            if (board.Field("currentPortDude").GetValue<PortDude>()?.GetPort()?.portIndex != request.Port ||
                CurrentTab(ui.worldMissions) != request.Tab || board.Field("currentPage").GetValue<int>() != request.Page) return;
            // Zero can mean a genuinely empty board or a bounded leader wait expired.
            // Show it now, but give this still-open view at most two fresh requests.
            if (MarketSync.MissionPricesConfigured && message.Total == 0 && request.Page == 0 && _pendingBoardRetries < 2)
                _pendingBoardSentAt = SafeRealtime();
            else _pendingBoard = null;
            int pages = PageCount(message.Total);
            if (request.Page >= pages)
            {
                // The offer taken was the only one on the last page.
                board.Field("currentPage").SetValue(pages - 1);
                RefreshGuestBoard();
                return;
            }
            var missions = new Mission[PageSize];
            foreach (var e in message.Offers.Missions)
            {
                if (e.MissionIndex >= missions.Length) continue;
                try
                {
                    var mission = new Mission(new SaveMissionData(-1, e.OriginPort, e.DestinationPort,
                        e.GoodPrefabIndex, e.GoodCount, e.TotalPrice, e.InsuranceLevel, e.Distance, 0, e.DueDay));
                    Attach(mission, e.PostalKind, e.PostalLetterId);
                    if ((e.ModFlags & 1) != 0) EconomyOverhaulCompat.WriteOffer(mission, e.ModModifiers, (e.ModFlags & 2) != 0, e.ModOffered);
                    missions[e.MissionIndex] = mission;
                }
                catch (Exception error) { Report(error); }
            }
            ShowPage(ui, missions, request.Page, pages);
        }

        private const int PageSize = 5;

        private static int PageCount(int offers, int pageSize = PageSize)
        {
            int size = pageSize > 0 ? pageSize : PageSize;
            return Math.Max(1, (offers + size - 1) / size);
        }

        private static Mission[] PageOf(List<Mission> offers, int page, int pageSize = PageSize)
        {
            int size = pageSize > 0 ? pageSize : PageSize;
            var missions = new Mission[size];
            for (int i = 0; i < size; i++)
            {
                long at = (long)page * size + i;
                missions[i] = at >= 0 && at < offers.Count ? offers[(int)at] : null;
            }
            return missions;
        }

        private static void ShowPage(MissionListUI ui, Mission[] missions, int page, int pages)
        {
            var board = Traverse.Create(ui);
            board.Field("currentPage").SetValue(page);
            board.Field("currentPageCount").SetValue(pages);
            var label = board.Field("pageCountText").GetValue<TextMesh>();
            if (label != null) label.text = (page + 1) + " / " + pages;
            if (_draw != null) _draw.Invoke(null, new object[] { ui, missions });
            else ui.DisplayMissions(missions);
        }

        internal static void Reset()
        {
            if (!DeferredRouteCurrent()) ClearDeferredBoards();
            _pendingBoard = null;
            _pendingBoardFrame = -1;
            _pendingBoardLeaderNetId = 0u;
            _pendingBoardSession = null;
            _pendingBoardSessionId = _pendingBoardWorldEpoch = 0;
            _pendingBoardBubble = _pendingBoardBubbleEpoch = 0;
            _pendingBoardSentAt = 0f;
            _pendingBoardRetries = 0;
            _lastCrewRosterGuestBoard = null;
            PendingLetters.Clear();
            _dropOffWait.Clear();
        }

        internal static void OnAuthorityChanged() => RefreshBoardForCurrentRole(closeOfferDetails: true);

        /// <summary>Follower: the previous simulator will not answer. Ask the new one.</summary>
        internal static void OnLeaderReplaced() => RefreshBoardForCurrentRole(closeOfferDetails: true);

        internal static void OnCrewRosterChanged()
        {
            if (CoopBehaviour.Instance?.PlayingCoop != true)
            {
                Reset();
                return;
            }
            bool current = GuestBoard;
            if (_lastCrewRosterGuestBoard.HasValue && _lastCrewRosterGuestBoard.Value == current) return;
            RefreshBoardForCurrentRole(closeOfferDetails: true);
        }

        private static void RefreshBoardForCurrentRole(bool closeOfferDetails)
        {
            if (CoopBehaviour.Instance?.PlayingCoop != true)
            {
                Reset();
                return;
            }
            bool guest = GuestBoard;
            int frame = SafeFrameCount();
            uint leaderNetId = CoopBehaviour.Instance?.Authority?.LeaderNetId ?? 0u;
            bool keepSameFrameBoard = guest && _pendingBoard != null && frame >= 0 &&
                _pendingBoardFrame == frame && leaderNetId != 0u && _pendingBoardLeaderNetId == leaderNetId;
            if (!keepSameFrameBoard) Reset();
            else
            {
                PendingLetters.Clear();
                _dropOffWait.Clear();
            }
            _lastCrewRosterGuestBoard = guest;
            if (!SyncEnabled) return;
            if (closeOfferDetails && !keepSameFrameBoard) CloseOpenOfferDetails();
            if (guest) RefreshGuestBoard();
            else if (GameState.inPortMissionList && !ReferenceEquals(MissionListUI.instance, null) && MissionListUI.instance != null)
                RefreshOwnBoard(MissionListUI.instance);
        }

        private static void CloseOpenOfferDetails()
        {
            if (!SyncEnabled || !GameState.inPortMissionList) return;
            var details = MissionDetailsUI.instance;
            if (ReferenceEquals(details, null) || details == null) return;
            try
            {
                var panel = Traverse.Create(details).Field("UI").GetValue<GameObject>();
                if (panel == null || !panel.activeSelf) return;
                var shown = Traverse.Create(details).Field("currentMission").GetValue<Mission>();
                if (shown == null || shown.missionIndex < 0) panel.SetActive(false);
            }
            catch (Exception e) { Report(e); }
        }

        private static float SafeRealtime()
        {
            try { return Time.realtimeSinceStartup; }
            catch { return 0f; }
        }

        private static int SafeFrameCount()
        {
            try { return Time.frameCount; }
            catch { return -1; }
        }

        // A newer request replaces an unanswered one: its answer predates the change.
        internal static void RefreshGuestBoard() => RefreshGuestBoard(force: false);

        private static void RefreshGuestBoard(bool force)
        {
            if (MissionListUI.instance != null) RequestGuestBoard(MissionListUI.instance, force);
        }

        internal static bool IsLetterMission(Mission mission)
        {
            if (!SyncEnabled || mission == null) return false;
            try { return (bool)_letterTryGet.Invoke(null, new object[] { mission, null }); }
            catch (Exception error) { Report(error); return false; }
        }

        internal static Port PortAt(int index)
            => Port.ports != null && index >= 0 && index < Port.ports.Length ? Port.ports[index] : null;

        private static bool BeforeLetterDelivery(Good __instance)
        {
            var sync = MissionSync.Instance;
            if (!ModApi.ModSyncOwnership.AdapterMayRun(Guid) || sync?.IsConnectedClient != true || __instance == null ||
                !IsLetter(__instance.GetComponent<SaveablePrefab>())) return true;
            try
            {
                var mission = __instance.GetAssignedMission();
                if (PostalSessionActive && mission?.destinationPort != null)
                    sync.RequestDeliver(__instance.GetComponent<ShipItem>(), mission.destinationPort.portIndex, postalDropOff: true);
            }
            catch (Exception error) { Report(error); }
            return false;
        }

        private static bool BeforeDropOff(Component __instance)
        {
            if (MissionPatches.RefuseNativeCreditMission()) return false;
            var sync = MissionSync.Instance;
            if (sync?.IsConnectedClient != true || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return true;
            if (!PostalSessionActive) return false;

            try
            {
                var letter = _waitingLetter.GetValue(__instance) as Good;
                if (letter == null)
                {
                    _dropOffWait.Remove(__instance);
                    return true;
                }
                float now = SafeRealtime();
                if (_dropOffWait.TryGetValue(__instance, out var wait))
                {
                    if (ReferenceEquals(wait.Letter, letter) && (bool)_closedNotice.GetValue(__instance))
                    {
                        if (wait.HoldUntilAuthorityChange || now < wait.RetryAt) return false;
                    }
                    else _dropOffWait.Remove(__instance);
                }
                if (PendingLetters.Count > 0)
                {
                    List<uint> expired = null;
                    foreach (var kv in PendingLetters)
                        if (now - kv.Value.SentAt >= PendingLetterTimeoutSeconds)
                            (expired ?? (expired = new List<uint>())).Add(kv.Key);
                    if (expired != null)
                        for (int i = 0; i < expired.Count; i++) PendingLetters.Remove(expired[i]);
                }
                if (PendingLetters.Values.Any(attempt => attempt.Letter == letter)) return false;
                var match = new object[] { letter, null };
                if (!(bool)_matchingLetter.Invoke(__instance, match) || !(match[1] is Mission mission)) return true;

                var args = new object[] { mission, null };
                if (!(bool)_letterTryGet.Invoke(null, args)) return false;
                if (!IsOpen(args[1])) return true; // The local trigger handles its normal closed-hours message.
                string dialogue = _getDialogue.Invoke(args[1], new object[] { mission }) as string;
                uint id = SessionCounters.NextRevision();
                if (sync.RequestDeliver(letter.GetComponent<ShipItem>(), mission.destinationPort.portIndex, true, id))
                    PendingLetters.Add(id, new PendingLetter { Area = __instance, Letter = letter, Dialogue = dialogue, SentAt = now });
            }
            catch (Exception error) { Report(error); }
            return false;
        }

        internal static bool CompleteLetterDelivery(uint id, bool delivered)
        {
            if (!PendingLetters.TryGetValue(id, out var attempt)) return false;
            PendingLetters.Remove(id);
            if (attempt.Area == null) return true;
            bool stillWaiting = ReferenceEquals(_waitingLetter.GetValue(attempt.Area), attempt.Letter);
            if (!delivered)
            {
                if (!stillWaiting)
                {
                    _dropOffWait.Remove(attempt.Area);
                    return true;
                }
                // Back off retries while the same letter stays in the area; hold foreign-crew
                // refusals until leader/crew changes or the letter leaves the drop-off.
                _dropOffWait[attempt.Area] = new DropOffWait
                {
                    Letter = attempt.Letter,
                    HoldUntilAuthorityChange = !GuestBoard,
                    RetryAt = SafeRealtime() + DropOffRetryCooldownSeconds,
                };
                bool show = !(bool)_closedNotice.GetValue(attempt.Area);
                _closedNotice.SetValue(attempt.Area, true);
                return show;
            }

            _dropOffWait.Remove(attempt.Area);

            if (stillWaiting)
            {
                _waitingLetter.SetValue(attempt.Area, null);
                _closedNotice.SetValue(attempt.Area, false);
            }
            var presence = _dialogueArea.GetValue(attempt.Area) as Component;
            if (presence != null && !string.IsNullOrEmpty(attempt.Dialogue))
                _showDialogue.Invoke(presence, new object[] { attempt.Dialogue });
            return true;
        }

        private static bool IsOpen(object definition)
            => (bool)_isOpen.Invoke(null, new[] { _deliveryWindow.GetValue(definition, null) });

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[PostalCompat] " + error.Message);

        private static Type T(Assembly asm, string name)
        {
            var t = asm?.GetType(name);
            if (t == null) _missing.Add(name);
            return t;
        }

        private static MethodInfo M(Type t, string name, params Type[] args)
        {
            var m = t != null && args.All(a => a != null) ? AccessTools.Method(t, name, args) : null;
            if (m == null) _missing.Add((t?.Name ?? "?") + "." + name);
            return m;
        }

        // Mission metadata

        /// <summary>Read the mail kind and letter identifier for a mission snapshot.</summary>
        public static void Describe(Mission mission, out byte kind, out string letterId) =>
            TryDescribe(mission, out kind, out letterId);

        private static bool TryDescribe(Mission mission, out byte kind, out string letterId)
        {
            kind = KindNone;
            letterId = "";
            if (!SyncEnabled || mission == null) return false;
            try
            {
                var args = new object[] { mission, null };
                if ((bool)_anonTryGet.Invoke(null, args)) { kind = KindAnonymous; letterId = PostalLetterLayout.IdOf(args[1]); return true; }
                args = new object[] { mission, null };
                if ((bool)_regTryGet.Invoke(null, args)) { kind = KindRegistered; letterId = PostalLetterLayout.IdOf(args[1]); return true; }
                if ((bool)_isGolden.Invoke(null, new object[] { mission })) { kind = KindGolden; return true; }
                if ((bool)_isUrgent.Invoke(null, new object[] { mission })) kind = KindUrgent;
                else if (IsKind(mission.goodPrefab, _isExpress)) kind = KindExpress;
                else if (IsKind(mission.goodPrefab, _isLetter)) kind = KindRegistered;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PostalCompat] Could not read a mission's mail kind: " + e.Message);
                return false;
            }
        }

        /// <summary>Reattach Postal Expansion metadata to a received mission while preserving its synchronized values.</summary>
        public static void Attach(Mission mission, byte kind, string letterId)
        {
            if (!SyncEnabled || mission == null || kind == KindNone) return;
            try
            {
                switch (kind)
                {
                    case KindExpress: UsePrefab(mission, _expressPrefab, _isExpress); break;
                    case KindUrgent:
                        UsePrefab(mission, _expressPrefab, _isExpress);
                        _markUrgent.Invoke(null, new object[] { mission });
                        break;
                    case KindGolden:
                        UsePrefab(mission, _expressPrefab, _isExpress);
                        _markGolden.Invoke(null, new object[] { mission });
                        break;
                    case KindRegistered:
                    case KindAnonymous:
                    {
                        bool anon = kind == KindAnonymous;
                        var def = _letterLayout.Find(anon, letterId);
                        if (def == null)
                        {
                            Plugin.Logger.LogWarning($"[PostalCompat] No letter '{letterId}' here; the host may run another Postal Expansion version.");
                            return;
                        }
                        UsePrefab(mission, _letterPrefab, _isLetter);
                        // Attach restores the letter name, payout and route distance from its definition.
                        int price = mission.totalPrice, due = mission.dueDay;
                        float distance = mission.distance;
                        (anon ? _anonAttach : _regAttach).Invoke(anon ? _anonSet : _regSet, new[] { mission, def });
                        mission.totalPrice = price;
                        mission.dueDay = due;
                        mission.distance = distance;
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[PostalCompat] Could not mark a mission as mail kind {kind}: {e.Message}");
            }
        }

        private static bool IsKind(GameObject item, MethodInfo test)
        {
            var prefab = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return prefab != null && (bool)test.Invoke(null, new object[] { prefab });
        }

        // A mission built from an item number carries plain mail. The mod reads the kind from its own template.
        private static void UsePrefab(Mission mission, MethodInfo template, MethodInfo test)
        {
            if (IsKind(mission.goodPrefab, test) || mission.destinationPort == null) return;
            var prefab = template.Invoke(null, null) as GameObject;
            if (prefab == null) return;
            mission.goodPrefab = prefab;
            mission.missionName = prefab.GetComponent<ShipItem>().name + " to " + mission.destinationPort.GetPortName();
        }

        /// <summary>Mail with its own reward and deadline rules. Only a game that runs the mod can settle it.</summary>
        internal static bool IsSpecialMail(Mission mission)
        {
            if (!IsInstalled || mission == null) return false;
            if (!SyncEnabled || !TryDescribe(mission, out byte kind, out _))
            {
                var sp = mission.goodPrefab != null ? mission.goodPrefab.GetComponent<SaveablePrefab>() : null;
                return sp != null && IsUnclassifiedPostalMailPrefab(sp.prefabIndex);
            }
            return kind != KindNone;
        }

        internal static bool IsUnclassifiedPostalMailPrefab(int prefabIndex) =>
            prefabIndex == 221 || prefabIndex == 238 || prefabIndex == 239;

        /// <summary>Give a parcel created here the look and kind of its mission, as the mod does when the game itself
        /// registers the good. Without it a letter stays plain mail and its addressee does not accept it.</summary>
        internal static void DressParcel(Mission mission, ShipItem item)
        {
            if (!SyncEnabled || _goodJoining == null || mission == null || item == null) return;
            try
            {
                string name = item.name;
                _goodJoining.Invoke(null, new object[] { mission, item.gameObject });
                if (item.name == name) return;
                // The physics copy takes its collider once, soon after creation.
                var proxy = item.GetItemRigidbody();
                var body = proxy != null ? proxy.GetComponent<BoxCollider>() : null;
                var box = item.GetComponent<BoxCollider>();
                if (body != null && box != null) { body.center = box.center; body.size = box.size; }
                item.UpdateLookText();
            }
            catch (Exception error) { Report(error); }
        }

        /// <summary>Resolve the special-mail label for the host's delivery notification. Ordinary missions return null.</summary>
        public static string DisplayName(Mission mission)
        {
            if (!SyncEnabled || mission == null) return null;
            try
            {
                var kind = _getKind.Invoke(null, new object[] { mission });
                if (Convert.ToInt32(kind) == 0) return null;
                return _getDisplayName.Invoke(null, new[] { kind }) as string;
            }
            catch { return null; }
        }

        public static bool IsLetter(SaveablePrefab prefab)
        {
            if (!IsInstalled || _isLetter == null || prefab == null) return false;
            try { return (bool)_isLetter.Invoke(null, new object[] { prefab }); }
            catch { return false; }
        }

        // Mission board paging

        /// <summary>Read the guest's selected tab index (local 0, world 1, mail 2).</summary>
        public static byte CurrentTab(bool isWorld)
        {
            if (SyncEnabled && MissionListUI.instance != null)
            {
                try { return (byte)Convert.ToInt32(_currentTab.Invoke(null, new object[] { MissionListUI.instance })); }
                catch { }
            }
            return isWorld ? (byte)1 : (byte)0;
        }

        // What this player's own board lists, region filter included.
        private static List<Mission> OwnOffers(Port port, byte tab) =>
            _available.Invoke(null, new[] { port, Enum.ToObject(_tabType, (int)tab) }) as List<Mission> ?? new List<Mission>();

        private static List<Mission> Offers(Port port, byte tab) =>
            PostalRegionChoice.Lifted(_regionChoices, () => OwnOffers(port, tab));

        /// <summary>Build the requested page from the host port's offers for this tab.</summary>
        public static bool TryBuildBoard(Port port, byte tab, int page, out Mission[] missions, out int total)
        {
            missions = null;
            total = 0;
            if (!SyncEnabled || port == null) return false;
            try
            {
                var list = Offers(port, tab);
                total = list.Count;
                missions = PageOf(list, page);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PostalCompat] Could not build a board for a crewmate: " + e.Message);
                missions = null;
                return false;
            }
        }

        /// <summary>Match the accepted offer against the current host list after the board has been rebuilt.</summary>
        public static Mission FindOffer(Port port, byte tab, MissionEntry want)
        {
            try
            {
                Mission best = null;
                int bestScore = int.MaxValue;
                foreach (var m in Offers(port, tab))
                {
                    if (m == null || m.originPort == null || m.destinationPort == null || m.goodPrefab == null) continue;
                    if (m.originPort.portIndex != want.OriginPort || m.destinationPort.portIndex != want.DestinationPort) continue;
                    var sp = m.goodPrefab.GetComponent<SaveablePrefab>();
                    if (sp == null || sp.prefabIndex != want.GoodPrefabIndex) continue;
                    Describe(m, out byte kind, out string id);
                    if (kind != want.PostalKind || (id ?? "") != (want.PostalLetterId ?? "")) continue;
                    int score = Math.Abs(m.totalPrice - want.TotalPrice) + Math.Abs(m.dueDay - want.DueDay) * 1000
                                + Math.Abs(m.goodCount - want.GoodCount) * 100000;
                    if (score < bestScore) { bestScore = score; best = m; }
                }
                return best;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PostalCompat] Could not find a crewmate's offer: " + e.Message);
                return null;
            }
        }

        internal static bool TryBuildOwnBoardPage(Port port, bool isWorld, int requestedPage,
            int pageSize, out Mission[] missions, out int page, out int pages)
        {
            missions = null;
            page = 0;
            pages = 1;
            if (!SyncEnabled || port == null) return false;
            try
            {
                var offers = OwnOffers(port, CurrentTab(isWorld));
                pages = PageCount(offers.Count, pageSize);
                page = Math.Max(0, Math.Min(Math.Max(0, requestedPage), pages - 1));
                missions = PageOf(offers, page, pageSize);
                return true;
            }
            catch (Exception e)
            {
                Report(e);
                missions = null;
                return false;
            }
        }

        internal static void ApplyOwnBoardPage(MissionListUI ui, Mission[] missions, int page, int pages)
        {
            if (!SyncEnabled || ui == null || missions == null) return;
            try { ShowPage(ui, missions, page, pages); }
            catch (Exception e) { Report(e); }
        }

        internal static void UpdateBoardPageMeta(MissionListUI ui, int page, int pages)
        {
            if (!SyncEnabled || ui == null) return;
            try
            {
                var board = Traverse.Create(ui);
                board.Field("currentPage").SetValue(page);
                board.Field("currentPageCount").SetValue(pages);
                var label = board.Field("pageCountText").GetValue<TextMesh>();
                if (label != null) label.text = (page + 1) + " / " + pages;
                _updateHighlights?.Invoke(null, new object[] { ui });
            }
            catch (Exception e) { Report(e); }
        }

        private static void RefreshOwnBoard(MissionListUI ui)
        {
            if (!SyncEnabled || ui == null || !GameState.inPortMissionList) return;
            try
            {
                var board = Traverse.Create(ui);
                var port = board.Field("currentPortDude").GetValue<PortDude>()?.GetPort();
                if (port == null) return;
                int current = board.Field("currentPage").GetValue<int>();
                var buttons = board.Field("missionButtons").GetValue<GPButtonListedMission[]>();
                int pageSize = buttons != null && buttons.Length > 0 ? buttons.Length : PageSize;
                if (TryBuildOwnBoardPage(port, ui.worldMissions, current, pageSize, out var missions, out int page, out int pages))
                    ApplyOwnBoardPage(ui, missions, page, pages);
            }
            catch (Exception e) { Report(e); }
        }

        /// <summary>Refresh the visible host page after a guest takes an offer.</summary>
        public static bool RefreshHostBoard(MissionListUI ui)
        {
            if (!SyncEnabled || ui == null) return false;
            try
            {
                var board = Traverse.Create(ui);
                var port = board.Field("currentPortDude").GetValue<PortDude>()?.GetPort();
                if (port == null) return false;
                var offers = OwnOffers(port, CurrentTab(ui.worldMissions));
                int pages = PageCount(offers.Count);
                // The offer taken may have been the last one on the last page.
                int page = Math.Max(0, Math.Min(board.Field("currentPage").GetValue<int>(), pages - 1));
                ShowPage(ui, PageOf(offers, page), page, pages);
                if (MissionDetailsUI.instance != null)
                    Traverse.Create(MissionDetailsUI.instance).Field("UI").GetValue<GameObject>()?.SetActive(false);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PostalCompat] Could not redraw the board: " + e.Message);
                return false;
            }
        }

        // Letter delivery

        /// <summary>
        /// Host: check delivery hours and claim the letter as Postal Expansion does at a drop-off.
        /// </summary>
        public static bool HostMayDeliver(Mission mission, out string refusal)
        {
            refusal = "This letter cannot be delivered here.";
            if (!SyncEnabled || mission == null) return false;
            try
            {
                var args = new object[] { mission, null };
                if (!(bool)_letterTryGet.Invoke(null, args)) return false;
                if (!IsOpen(args[1]))
                {
                    refusal = "The drop-off is closed on the host. The letter is still waiting.";
                    return false;
                }
                _letterDelivered.Invoke(null, new object[] { mission });
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PostalCompat] Could not check a letter delivery: " + e.Message);
                return false;
            }
        }
    }
}
