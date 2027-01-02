using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static class M4OwnerControlsTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    internal static void Run(Action<string, Action> test)
    {
        test("M4 EmbeddedOwnerReconnectPolicy enforces exact binding, rejects late post-deadline recovery, and expires monotonically", TestOwnerReconnectPolicy);
        test("M4 owner retries share a single deadline across failures, cancellation and another world", TestOwnerRetryDeadline);
        test("M4 lost owner uses the live listener, ordinary client, fresh seat and confirmed route", TestOwnerReconnectDriver);
        test("M4 EmbeddedHostController wires canonical Lock, Pause, Checkpoint, reconnect swap, and Locked status observation", TestCompiledOwnerControlsWiring);
        test("M4 EmbeddedHostActionGateway routes through canonical controller, and wires LanGuests", TestWave7HostActionsAndLanConfig);
        test("Embedded guests are offered mod files only when the owner shares them; Friends only needs a friend check", TestGuestSharingAndFriendPolicy);
        test("M4 Host menus share one guarded start and stop path in every edition", TestHostMenus);
        test("M4 Host setup reserves five fixed rows and a bounded caption across every Access mode", TestHostAccessLayout);
    }

    private static void TestOwnerRetryDeadline()
    {
        long clock = 0;
        var policy = new EmbeddedOwnerReconnectPolicy(() => clock, 1000);
        var binding = new EmbeddedOwnerReconnectBinding(new object(), "owned", 1, 7777, Guid.NewGuid());
        Assert(!policy.CanRetry && policy.BeginRecovery(binding, false, 2.5) && policy.CanRetry, "first attempt");
        policy.DelayRetry();
        clock = 999;
        Assert(!policy.CanRetry && !policy.PollExpired(), "no busy retry on synchronous refusal");
        clock = 1000;
        Assert(policy.CanRetry && policy.RemainingSeconds == 1.5, "one second between failed attempts");
        policy.DelayRetry();
        clock = 2000;
        Assert(policy.CanRetry && policy.RemainingSeconds == 0.5, "a retry cannot reset grace");
        policy.DelayRetry();
        clock = 2500;
        Assert(!policy.CanRetry && !policy.ConfirmRecovered(binding, out _) &&
            policy.PollExpired() && !policy.PollExpired() && !policy.CancelForStop(), "expiry wins once");
        policy.Reset();
        var other = new EmbeddedOwnerReconnectBinding(new object(), "other", 2, 7777, Guid.NewGuid());
        Assert(policy.BeginRecovery(other, true) && policy.CanRetry && !policy.ConfirmRecovered(binding, out _) &&
            policy.CancelForStop() && !policy.CanRetry && policy.TryReadStopTarget(out var stop) && stop.Matches(other),
            "new world cannot inherit a delay, a late grant or the previous stop target");
    }

    private static void TestOwnerReconnectDriver()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coop = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
        bool Calls(string method, string target) => coop.Methods.Single(m => m.Name == method)
            .Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);
        Assert(Calls("HandleDedicatedDisconnected", "get_RetryableTransportFailure") &&
            Calls("FinishOwnerReconnectAttempt", "get_RetryableTransportFailure") &&
            Calls("HandleDedicatedDisconnected", "TryRecoverLostOwner") &&
            Calls("PumpEmbeddedOwnerServer", "TryRecoverLostOwner") &&
            Calls("TryRecoverLostOwner", "TryBeginOwnerReconnectWindow") &&
            Calls("PumpEmbeddedOwnerServer", "PumpOwnerReconnect"), "both loss paths must reach recovery");
        Assert(new[] { "Poll", "PollExpired", "TryEndStoppedOwnerReconnect", "StageOwnerReconnect",
            "StartDedicatedClientSessionCore", "TryArmLocalGuestAdmission" }.All(name => Calls("PumpOwnerReconnect", name)) &&
            !Calls("PumpOwnerReconnect", "PollAndTick") && !Calls("PumpOwnerReconnect", "Connect") &&
            Calls("StartDedicatedClientSessionCore", "ArmInPlaceReconnect"), "one listener, one client poll, ordinary handshake");
        Assert(Calls("HandleDedicatedJoinFinished", "FinishOwnerReconnectAttempt") &&
            Calls("FinishOwnerReconnectAttempt", "TryConfirmOwnerReconnect") &&
            Calls("FinishOwnerReconnectAttempt", "CompleteDedicatedJoin") &&
            !Calls("FinishOwnerReconnectAttempt", "HandleFastReconnectFallbackRequired") &&
            Calls("TryEndStoppedOwnerReconnect", "TryFinishOwnerReconnectStop"), "a lost owner never falls back to a public address");
    }

    internal static void RunHostThisGame(Action<string, Action> test)
    {
        test("HostThisGame T07: both menus cycle through mixed access and retain LAN options", TestHostMenus);
        test("HostThisGame T07: all audience and Steam readiness combinations", () => Program.WithRuntimeAssembly(asm =>
        {
            var host = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            var audience = host.GetNestedType("StandardOwnerAudience", Hidden);
            var resolve = host.GetMethod("ResolveAudience", Hidden);
            Assert(resolve != null, "missing audience resolver");
            foreach (var wanted in Enum.GetValues(audience))
            foreach (bool ready in new[] { false, true })
            {
                bool fallback = wanted.ToString() == "DirectAndSteamFriends" && !ready;
                object[] args = { wanted, ready, null };
                object effective = resolve.Invoke(null, args);
                Assert(effective.ToString() == (fallback ? "LanGuests" : wanted.ToString()) &&
                    (fallback ? Equals(args[2], OfflineNote) : string.IsNullOrEmpty((string)args[2])),
                    wanted + ", Steam ready=" + ready);
            }
        }));
        test("HostThisGame T07: refused Steam listener keeps mixed LAN and owner admission, but no invites", () => TestMixedFallback(false));
        test("HostThisGame T07: unavailable native library keeps mixed LAN and owner admission, but no invites", () => TestMixedFallback(true));
        test("HostThisGame T07: an active or formerly live mixed Relay never falls back to local admission", () => Program.WithRuntimeAssembly(NativeSteamRelayTests.VerifyMixedEverLive));
    }

    private const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic |
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
    private const string OfflineNote = "Steam is not running. Only LAN players can join.";

    private static void TestMixedFallback(bool nativeThrows)
    {
        Program.WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            var audience = type.GetNestedType("StandardOwnerAudience", Hidden);
            object mixed = Enum.Parse(audience, "DirectAndSteamFriends"), steamOnly = Enum.Parse(audience, "SteamRelayOnly");
            var finish = type.GetMethod("TryStartStandardRelayListener", Hidden);
            Assert(finish != null, "missing listener failure handling");
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t07-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(temp);
            var open = asm.GetType("SailwindCoop.Net.RelaySockets", true).GetField("Open", Hidden);
            var previous = open.GetValue(null);
            object host = Activator.CreateInstance(type);
            object Call(string method, params object[] args) => type.GetMethod(method, Hidden).Invoke(host, args);
            try
            {
                var socketType = open.FieldType.GetGenericArguments()[0];
                System.Linq.Expressions.Expression expr = nativeThrows
                    ? (System.Linq.Expressions.Expression)System.Linq.Expressions.Expression.Throw(
                        System.Linq.Expressions.Expression.New(typeof(EntryPointNotFoundException)), socketType)
                    : System.Linq.Expressions.Expression.Default(socketType);
                open.SetValue(null, System.Linq.Expressions.Expression.Lambda(open.FieldType, expr).Compile());
                var world = EmbeddedRelayIntegrationTests.SeedOwnedWorld(asm, temp, 4);
                object[] prepared = { world.Directory, world.Select(), null };
                Assert((bool)Call("TryPrepareCanonicalCandidate", prepared) && (bool)Call("TryOpenCanonicalCandidate", prepared[2]), "prepare world");
                var ticket = prepared[2];
                object candidates = type.GetField("_startCandidates", Hidden).GetValue(host);
                object[] bind = { ticket, world.OwnerId, world.OwnerPublicKey, 0, false, "T07", 0, null };
                Assert((bool)candidates.GetType().GetMethod("TryBindOwnerLanWithGuests", Hidden).Invoke(candidates, bind), "bind real LAN socket");
                var admission = bind[7];
                var stage = type.GetMethod("TryStageSteamRelay", Hidden);
                var policy = stage.GetParameters().Last().ParameterType;
                var friend = System.Linq.Expressions.Expression.Lambda(policy, System.Linq.Expressions.Expression.Constant(false),
                    System.Linq.Expressions.Expression.Parameter(policy.GetGenericArguments()[0])).Compile();
                Assert((bool)stage.Invoke(host, new object[] { ticket, bind[6], admission, false, null, friend }), "stage mixed route");
                var classifier = (Delegate)admission.GetType().GetField("_guestClassifier", Hidden).GetValue(admission);
                object[] local = { System.Net.IPAddress.Loopback, 30022, null };
                Assert(!(bool)classifier.DynamicInvoke(local), "mixed staging must not admit unknown loopback");
                var openMethod = type.GetMethod("TryOpenPrivateRelayListener", Hidden);
                var listener = Delegate.CreateDelegate(finish.GetParameters().Last().ParameterType, host, openMethod);
                var refuse = System.Linq.Expressions.Expression.Lambda(listener.GetType(), System.Linq.Expressions.Expression.Constant(false),
                    System.Linq.Expressions.Expression.Parameter(ticket.GetType())).Compile();
                Assert(!(bool)finish.Invoke(host, new object[] { steamOnly, ticket, refuse }), "Steam-only must fail");
                Assert((bool)finish.Invoke(host, new object[] { mixed, ticket, listener }), "mixed must continue on LAN");
                Assert(!(bool)finish.Invoke(host, new object[] { mixed, ticket, listener }), "cannot reopen using a stale listener request");
                Assert(Equals(type.GetProperty("SteamRelayNote", Hidden).GetValue(host), OfflineNote), "show the fallback note");
                Assert((bool)classifier.DynamicInvoke(local) && !(bool)local[2].GetType().GetField("IsRelay", Hidden).GetValue(local[2]),
                    "an ordinary loopback guest must be admitted by the same classifier after a never-live native failure");
                var localLease = (Func<bool>)local[2].GetType().GetField("StillAllowed", Hidden).GetValue(local[2]);
                Assert(localLease(), "the fallback admits an exact local lease");
                object[] socket = { ticket, bind[6], null };
                Assert((bool)candidates.GetType().GetMethod("TryObserveBoundSocket", Hidden).Invoke(candidates, socket) &&
                    ((Func<bool>)socket[2])(), "same UDP port remains bound");

                var prep = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type.GetNestedType("StandardOwnerPreparation", Hidden));
                type.GetNestedType("OwnerPreparation", Hidden).GetField("Candidate", Hidden).SetValue(prep, ticket);
                var link = type.GetNestedType("StandardOwnerLink", Hidden).GetConstructors(Hidden).Single()
                    .Invoke(new object[] { prep, null, bind[6], 1L });
                Func<bool> current = () => true;
                Assert((bool)admission.GetType().GetMethod("TryArmOwner", Hidden).Invoke(admission, new object[] { ticket, link, 1L, 30011, current }),
                    "the same world still arms the owner");
                type.GetNestedType("OwnerLink", Hidden).GetField("Published", Hidden).SetValue(link, true);
                type.GetField("_activeOwnerLink", Hidden).SetValue(host, link);
                Assert((bool)Call("TryConfirmPublishedOwnerRelay", link, current), "owner publication does not depend on Steam");
                Assert(!(bool)type.GetProperty("SteamRelayActive", Hidden).GetValue(host) &&
                    !(bool)Call("TryGetActiveRelayPermit", link, null, null), "even a published owner cannot offer invites without Steam");
                Call("RetireSteamRelay", ticket);
                Assert(!localLease() && !(bool)classifier.DynamicInvoke(local), "retiring the exact attempt invalidates the fallback lease");
            }
            finally
            {
                open.SetValue(null, previous);
                ((IDisposable)host).Dispose();
                System.IO.Directory.Delete(temp, true);
            }
        });
    }

    private static void TestHostMenus()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
        var window = Runtime("CoopMenuUI");
        var native = Runtime("GameMenuUI");
        var options = Runtime("HostThisGameOptions");
        bool Calls(TypeDefinition type, string method, string target) =>
            type.Methods.Single(m => m.Name == method).Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.Name == target);
        System.Collections.Generic.IEnumerable<string> Strings(TypeDefinition type) =>
            type.Methods.Concat(type.NestedTypes.SelectMany(n => n.Methods))
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Where(i => i.Operand is string)
                .Select(i => (string)i.Operand);
        Assert(Calls(Runtime("CoopBehaviour"), "TryStartContinueStandardEmbeddedOwnerWithAudience", "MatchesListing"),
            "Continue must revalidate the displayed checkpoint");
        Assert(options != null && Runtime("HostPreviewSetup") == null,
            "Host this game options replace the removed Host a world setup");
        Assert(!Strings(window).Any(s => s == "Host a world" || s == "From Solo...") &&
            !Strings(native).Any(s => s == "Host a world" || s == "From Solo..."),
            "Host a world and From Solo must not appear in either menu");
        Assert(Calls(window, "DrawSession", "DrawHostThisGameConfirmation") && Calls(native, "Refresh", "HostThisGameConfirmation") &&
            Calls(window, "DrawSession", "StopOwnerRecovery") && Calls(native, "Refresh", "get_RecoveryScope") &&
            Calls(window, "StopOwnerRecovery", "TryCancelOwnerReconnectForStop") &&
            Calls(window, "DrawSessionBubbleHosting", "DrawHostControls") && Calls(native, "Hosting", "HostControls") &&
            Calls(window, "ConfirmHostThisGame", "TryOptions") && Calls(window, "ConfirmHostThisGame", "TryHostThisGame") &&
            new[] { "Matches", "TrySetSessionLocked", "TrySetWorldPaused", "TrySetPassOutRecoverToPort", "TrySetShopsOpenAtNight", "TryWriteCheckpoint", "TryRequestSaveAndEndSession" }
                .All(name => Calls(window, "HostCommand", name)), "both host surfaces must reach the same guarded actions");
        Program.WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var type = asm.GetType(options.FullName, true);
            object model = Activator.CreateInstance(type, true);
            type.GetField("Port", hidden).SetValue(model, 7777);
            object Read(string name) => type.GetProperty(name, hidden).GetValue(model);
            void Next() => type.GetMethod("NextAccess", hidden).Invoke(model, null);
            bool Valid() => (bool)type.GetMethod("TryOptions", hidden).Invoke(model, new object[] { null });
            Assert(Read("Access").Equals("LAN + Steam friends") && Valid() &&
                (bool)type.GetField("AdvertiseLan", hidden).GetValue(model), "Host this game defaults to LAN discovery and Steam friends");
            Assert((bool)type.GetField("GuestsStartInHostCrew", hidden).GetValue(model) &&
                Read("GuestStartLabel").Equals("Host's crew"), "guests default to starting together in the host's crew");
            type.GetMethod("ToggleGuestStartMode", hidden).Invoke(model, null);
            Assert(!(bool)type.GetField("GuestsStartInHostCrew", hidden).GetValue(model) &&
                Read("GuestStartLabel").Equals("Own boat & port"), "host can switch guests to own boat and chosen port");
            type.GetMethod("ToggleGuestStartMode", hidden).Invoke(model, null);
            Assert((bool)type.GetField("GuestsStartInHostCrew", hidden).GetValue(model), "toggle switches back to host crew");
            var limit = type.GetProperty("LimitText", hidden);
            foreach (string value in new[] { "", "0", "1", "251", "-3", "7.5", " 6" })
            {
                limit.SetValue(model, value);
                Assert(!Valid() && ((string)Read("ValidationError")).Contains("2-250"), "invalid host limit: " + value);
            }
            for (int i = 2; i <= 250; i++)
            {
                limit.SetValue(model, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                object[] bind = { null };
                Assert((bool)type.GetMethod("TryOptions", hidden).Invoke(model, bind) &&
                    (int)bind[0].GetType().GetField("PlayerLimit", hidden).GetValue(bind[0]) == i,
                    "the host can select exactly " + i + " players including the owner");
            }
            type.GetField("Passcode", hidden).SetValue(model, "crew");
            Next();
            Assert(Read("Access").Equals("Owner only") && !(bool)Read("UsesLan") && !(bool)Read("UsesSteam") &&
                !(bool)type.GetField("AdvertiseLan", hidden).GetValue(model), "the owner may still explicitly close guest access");
            Next();
            Assert(Read("Access").Equals("This PC") && Valid(), "local guests must not open LAN");
            Next();
            var port = type.GetProperty("PortText", hidden);
            Assert((bool)Read("UsesLan") && Valid(), "explicit LAN choice");
            foreach (string value in new[] { "", "-1", "65536", "1.5" })
            {
                port.SetValue(model, value);
                Assert(!Valid(), "invalid LAN port accepted: " + value);
            }
            port.SetValue(model, "0");
            Assert(Valid(), "explicit auto port");
            type.GetField("AdvertiseLan", hidden).SetValue(model, true);
            Next();
            Assert(!((bool)type.GetField("AdvertiseLan", hidden).GetValue(model)) && !(bool)Read("UsesLan"),
                "leaving LAN must clear advertisement consent");
            Assert(Read("Access").Equals("Steam friends") && (bool)Read("UsesSteam") && Valid(), "Steam is one more explicit choice, without a port");
            Next();
            Assert(Read("Access").Equals("LAN + Steam friends") && (bool)Read("UsesLan") && (bool)Read("UsesSteam") && Valid(),
                "mixed offers both carriers");
            Assert(Equals(type.GetField("Passcode", hidden).GetValue(model), "crew"), "access changes preserve the entered passcode");
            port.SetValue(model, "65536");
            Assert(!Valid(), "mixed uses the LAN port validation");
            port.SetValue(model, "7777");
            type.GetField("AdvertiseLan", hidden).SetValue(model, true);
            limit.SetValue(model, "7");
            object[] opt = { null };
            Assert((bool)type.GetMethod("TryOptions", hidden).Invoke(model, opt), "valid mixed options");
            var config = opt[0];
            Assert((int)config.GetType().GetField("ListenPort", hidden).GetValue(config) == 7777 &&
                (bool)config.GetType().GetField("AdvertiseLan", hidden).GetValue(config) &&
                (int)config.GetType().GetField("PlayerLimit", hidden).GetValue(config) == 7, "mixed respects all LAN options");
            Next();
            Assert(Read("Access").Equals("Owner only") && !(bool)Read("UsesSteam"), "and the list returns to no guests");
        });
    }

    private static void TestHostAccessLayout()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var native = plugin.MainModule.GetType("SailwindCoop.Runtime.GameMenuUI");
        var window = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopMenuUI");
        bool Calls(TypeDefinition type, string method, string target) =>
            type.Methods.Single(m => m.Name == method).Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.Name == target);
        bool UsesField(string method, string field) => native.Methods.Single(m => m.Name == method).Body.Instructions.Any(i =>
            i.Operand is FieldReference member && member.Name == field);
        object Constant(string name) => native.Fields.Single(f => f.Name == name).Constant;
        int slots = (int)Constant("Rows"), width = (int)Constant("BodyWidth"), lines = (int)Constant("HostSetupBodyLines");
        Assert(slots == 5 && lines == 3 && (float)Constant("HostSetupBodyY") > (float)Constant("BodyY") &&
            (float)Constant("HostSetupBodyScale") < (float)Constant("BodyScale"), "caption has reserved space above five rows");
        Assert(Calls(native, "HostThisGameConfirmation", "BuildHostThisGameRows") && Calls(native, "HostThisGameConfirmation", "ParchmentDetails") &&
            UsesField("HostThisGameConfirmation", "_hostSetupLayout") && UsesField("BeginPage", "_hostSetupLayout") &&
            UsesField("Show", "_hostSetupLayout") && UsesField("Show", "_bodyAnchor") && Calls(native, "Show", "set_anchor"),
            "use the compact top-anchored layout in Host this game setup, restoring other pages");
        Assert(Calls(window, "DrawHostThisGameConfirmation", "set_enabled") && Calls(window, "DrawHostThisGameConfirmation", "Height"),
            "F8 reserves height and disables LAN controls instead of removing them");
        Program.WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags inst = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            const System.Reflection.BindingFlags stat = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var menuType = asm.GetType(native.FullName, true);
            var optType = asm.GetType("SailwindCoop.Runtime.HostThisGameOptions", true);
            object options = Activator.CreateInstance(optType, true);
            optType.GetField("Port", inst).SetValue(options, 7777);
            var next = optType.GetMethod("NextAccess", inst);
            var toggleGuests = optType.GetMethod("ToggleGuestStartMode", inst);
            var rowsMethod = menuType.GetMethod("BuildHostThisGameRows", stat);
            var wrap = menuType.GetMethod("Wrap", stat);
            object Read(string name) => optType.GetProperty(name, inst).GetValue(options);
            string Text(bool valid) => (string)optType.GetMethod("ParchmentDetails", inst).Invoke(options, new object[] { valid });
            string Wrap(string body) => (string)wrap.Invoke(null, new object[] { body, width, lines });
            bool Valid() => (bool)optType.GetMethod("TryOptions", inst).Invoke(options, new object[] { null });
            int lanOpens = 0;
            Action noop = () => { };
            Action<Action> change = action => action();
            Assert(Read("Access").Equals("LAN + Steam friends") && Valid() &&
                (bool)optType.GetField("AdvertiseLan", inst).GetValue(options), "mixed guest access and LAN discovery are the approved default");
            string defaultBody = Text(true);
            Assert(Wrap(defaultBody) == defaultBody && defaultBody.Contains("LAN list on") && defaultBody.Contains("your crew"),
                "the default caption fits without truncation");
            next.Invoke(options, null); // Explicitly select Owner only before exercising the complete cycle.
            string[] modes = { "Owner only", "This PC", "LAN / VPN", "Steam friends", "LAN + Steam friends" };
            for (int i = 0; i < modes.Length; i++)
            {
                foreach (bool leavesEarlier in new[] { false, true })
                {
                    optType.GetField("LeavesEarlierGame", inst).SetValue(options, leavesEarlier);
                    foreach (string expectedGuestLabel in new[] { "Host's crew", "Own boat & port" })
                    {
                        Assert(Read("Access").Equals(modes[i]) && Valid() && Read("GuestStartLabel").Equals(expectedGuestLabel),
                            modes[i] + " / " + expectedGuestLabel);
                        var rows = (Array)rowsMethod.Invoke(null, new object[] { options, "None", change, noop, (Action)(() => lanOpens++), noop });
                        Assert(rows.Length == slots, "every mode occupies all five fixed coordinates");
                        object Value(int row, string field) => rows.GetValue(row).GetType().GetField(field, inst).GetValue(rows.GetValue(row));
                        Assert(new[] { "Guests: " + expectedGuestLabel, "Access: " + modes[i], "Passcode: None", "LAN settings...", "Cancel" }
                            .SequenceEqual(Enumerable.Range(0, slots).Select(n => (string)Value(n, "Label"))), "row order must not shift");
                        bool guests = (bool)Read("AllowsGuests");
                        bool lan = (bool)Read("UsesLan");
                        Assert((bool)Value(0, "Enabled") == guests && (Value(0, "Action") != null) == guests &&
                            (bool)Value(2, "Enabled") == guests && (Value(2, "Action") != null) == guests,
                            "guest and passcode rows are disabled only in Owner only mode");
                        Assert((bool)Value(3, "Enabled") == lan && (Value(3, "Action") != null) == lan,
                            "the same LAN row is disabled and cannot act without LAN");
                        if (!leavesEarlier && expectedGuestLabel == "Host's crew")
                            ((Action)Value(3, "Action"))?.Invoke();
                        string body = Text(true);
                        string wrapped = Wrap(body);
                        int expectedLines = guests ? 3 : 2;
                        Assert(wrapped == body && wrapped.Split('\n').Length == expectedLines &&
                            body.Contains("UDP 7777") == lan && body.Contains("Friends ") == guests,
                            "every Host this game caption fits above row zero without truncation: " + modes[i] + " / " + expectedGuestLabel);
                        toggleGuests.Invoke(options, null);
                    }
                }
                if ((bool)Read("UsesLan"))
                {
                    var port = optType.GetProperty("PortText", inst);
                    port.SetValue(options, "07777");
                    Assert(Valid() && Text(true).Contains("UDP 7777") && !Text(true).Contains("UDP 07777"),
                        "parsed UDP port drops leading zeros in caption");
                    port.SetValue(options, "65536");
                    Assert(!Valid() && Text(false) == "Enter a UDP port from 0 to 65535." && Wrap(Text(false)) == Text(false),
                        "invalid port remains visible and blocks starting");
                    port.SetValue(options, "7777");
                }
                next.Invoke(options, null);
            }
            Assert(lanOpens == 2 && Read("Access").Equals(modes[0]), "only the two LAN-enabled modes can open LAN settings");
        });
    }
    private static void TestOwnerReconnectPolicy()
    {
        long clock = 10_000L; // 1000 ticks/sec -> 1 tick = 1 ms
        var policy = new EmbeddedOwnerReconnectPolicy(() => clock, 1000L);
        var tokenA = new object();
        var tokenB = new object();
        Guid ownerId = Guid.NewGuid();
        Guid otherOwner = Guid.NewGuid();
        string worldId = Guid.NewGuid().ToString("N");

        var valid = new EmbeddedOwnerReconnectBinding(tokenA, worldId, 2UL, 7777, ownerId);

        // Invalid bindings are rejected
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(null, worldId, 2UL, 7777, ownerId), false),
            "Null candidate token must be rejected");
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(tokenA, "", 2UL, 7777, ownerId), false),
            "Empty worldId must be rejected");
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(tokenA, "   ", 2UL, 7777, ownerId), false),
            "Whitespace worldId must be rejected");
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(tokenA, " " + worldId, 2UL, 7777, ownerId), false),
            "Padded worldId must be rejected");
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(tokenA, worldId, 0UL, 7777, ownerId), false),
            "Zero epoch must be rejected");
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(tokenA, worldId, 2UL, 0, ownerId), false),
            "Port 0 must be rejected");
        Assert(!policy.BeginRecovery(new EmbeddedOwnerReconnectBinding(tokenA, worldId, 2UL, 7777, Guid.Empty), false),
            "Empty ownerId must be rejected");
        Assert(!policy.BeginRecovery(valid, false, double.NaN), "NaN grace must be rejected");
        Assert(policy.Phase == EmbeddedOwnerReconnectPhase.Idle, "Failed BeginRecovery must leave policy Idle");

        // 1. Running -> Recovering (wasLocked=false) -> mismatched targets rejected -> exact target restores unlocked
        Assert(policy.BeginRecovery(valid, wasLockedBeforeDisconnect: false, graceSeconds: 30.0), "BeginRecovery failed");
        Assert(policy.Phase == EmbeddedOwnerReconnectPhase.Recovering && !policy.WasLockedBeforeDisconnect,
            "Policy must enter Recovering with WasLockedBeforeDisconnect=false");
        Assert(!policy.BeginRecovery(valid, true, 30.0), "Double BeginRecovery while Recovering must be rejected");

        // Every mismatched field must fail MatchesRecoveryTarget and ConfirmRecovered
        Assert(!policy.MatchesRecoveryTarget(new EmbeddedOwnerReconnectBinding(tokenB, worldId, 2UL, 7777, ownerId)), "Different candidate token must fail");
        Assert(!policy.MatchesRecoveryTarget(new EmbeddedOwnerReconnectBinding(tokenA, Guid.NewGuid().ToString("N"), 2UL, 7777, ownerId)), "Different worldId must fail");
        Assert(!policy.MatchesRecoveryTarget(new EmbeddedOwnerReconnectBinding(tokenA, worldId, 3UL, 7777, ownerId)), "Different epoch must fail");
        Assert(!policy.MatchesRecoveryTarget(new EmbeddedOwnerReconnectBinding(tokenA, worldId, 2UL, 7778, ownerId)), "Different port must fail");
        Assert(!policy.MatchesRecoveryTarget(new EmbeddedOwnerReconnectBinding(tokenA, worldId, 2UL, 7777, otherOwner)), "Different ownerId must fail");
        Assert(!policy.ConfirmRecovered(new EmbeddedOwnerReconnectBinding(tokenB, worldId, 2UL, 7777, ownerId), out _), "Wrong token must not confirm recovery");

        clock += 10_000L; // +10s
        Assert(!policy.PollExpired() && Math.Abs(policy.RemainingSeconds - 20.0) < 0.1,
            "Expected ~20s remaining before expiry");
        Assert(policy.MatchesRecoveryTarget(valid, out bool peekLocked) && !peekLocked, "Exact binding must match");
        Assert(policy.ConfirmRecovered(valid, out bool restoreLocked) && !restoreLocked &&
               policy.Phase == EmbeddedOwnerReconnectPhase.Idle,
            "Exact recovery must restore prior unlocked state and return to Idle");

        // 2. Running -> Recovering (wasLocked=true) -> exact target restores locked=true
        Assert(policy.BeginRecovery(valid, wasLockedBeforeDisconnect: true, graceSeconds: 10.0), "Second BeginRecovery failed");
        Assert(policy.WasLockedBeforeDisconnect, "WasLockedBeforeDisconnect must reflect true");
        Assert(policy.ConfirmRecovered(valid, out restoreLocked) && restoreLocked &&
               policy.Phase == EmbeddedOwnerReconnectPhase.Idle,
            "Exact recovery must restore prior locked=true state");

        // 3. Running -> Recovering -> deadline passes BEFORE PollExpired() is called:
        //    MatchesRecoveryTarget and ConfirmRecovered must reject late recovery AND PollExpired() must still return true once!
        Assert(policy.BeginRecovery(valid, wasLockedBeforeDisconnect: false, graceSeconds: 5.0), "Third BeginRecovery failed");
        clock -= 5000L; // monotonic clock rewind guard
        Assert(!policy.PollExpired() && policy.Phase == EmbeddedOwnerReconnectPhase.Recovering,
            "Clock rewind must re-anchor safely instead of falsely expiring");
        clock += 4999L;
        Assert(!policy.PollExpired() && policy.MatchesRecoveryTarget(valid), "Must still accept 1 ms before deadline");
        clock += 1L; // exact deadline reached, PollExpired NOT called yet
        Assert(policy.RemainingSeconds == 0.0, "RemainingSeconds must be 0.0 at deadline");
        Assert(!policy.MatchesRecoveryTarget(valid), "Late MatchesRecoveryTarget after deadline must be rejected even before PollExpired");
        Assert(!policy.ConfirmRecovered(valid, out _), "Late ConfirmRecovered after deadline must be rejected even before PollExpired");
        Assert(policy.Phase == EmbeddedOwnerReconnectPhase.Recovering, "Late check must not prematurely consume PollExpired transition");
        Assert(policy.PollExpired() && policy.Phase == EmbeddedOwnerReconnectPhase.StopRequested,
            "PollExpired must still transition to StopRequested exactly once after late check");
        Assert(!policy.PollExpired(), "PollExpired must return true only once");
        Assert(!policy.ConfirmRecovered(valid, out _), "StopRequested policy cannot accept late owner recovery");

        // 4. Explicit CancelForStop -> StopRequested, Reset -> Idle
        policy.Reset();
        Assert(policy.Phase == EmbeddedOwnerReconnectPhase.Idle, "Reset must return to Idle");
        Assert(policy.BeginRecovery(valid, false, 15.0) && policy.CancelForStop() &&
               policy.Phase == EmbeddedOwnerReconnectPhase.StopRequested && !policy.CancelForStop(),
            "CancelForStop must transition Recovering -> StopRequested once");
    }

    private static void TestCompiledOwnerControlsWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        bool Calls(MethodDefinition m, string name) =>
            m != null && m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == name);

        var ehc = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
        var verified = ehc.Methods.Single(m => m.Name == "HasVerifiedPublishedCanonicalOwner");
        Assert(Calls(verified, "MatchesOwnerRoute") &&
               Calls(verified, "IsCurrent") &&
               Calls(verified, "MatchesApproval"),
            "Canonical Embedded owner controls must verify MatchesOwnerRoute, IsCurrent, and MatchesApproval");
        Assert(Calls(ehc.Methods.Single(m => m.Name == "TrySetCanonicalSessionLocked"), "TrySetSessionLocked") &&
               Calls(ehc.Methods.Single(m => m.Name == "TrySetCanonicalWorldPaused"), "TrySetWorldPaused") &&
               Calls(ehc.Methods.Single(m => m.Name == "TrySetCanonicalPassOutRecoverToPort"), "TrySetPassOutRecoverToPort") &&
               Calls(ehc.Methods.Single(m => m.Name == "TrySetCanonicalShopsOpenAtNight"), "TrySetShopsOpenAtNight") &&
               Calls(ehc.Methods.Single(m => m.Name == "TryWriteCanonicalCheckpoint"), "TryWriteCheckpoint") &&
               Calls(ehc.Methods.Single(m => m.Name == "TryWriteCanonicalCheckpoint"), "RequireRecovery"),
            "EmbeddedHostController must wire canonical Lock, Pause, world rules, and Checkpoint controls with WalRecovery handling");
        var beginRec = ehc.Methods.Single(m => m.Name == "TryBeginOwnerReconnectWindow");
        var confirmRec = ehc.Methods.Single(m => m.Name == "TryConfirmOwnerReconnect");
        Assert(Calls(beginRec, "BeginRecovery") &&
               Calls(beginRec, "TrySetSessionLocked") &&
               Calls(beginRec, "WithdrawSteamRelayOwner") &&
               Calls(beginRec, "TryReadOwnerWorldIdentity") &&
               Calls(confirmRec, "MatchesRecoveryTarget") &&
               Calls(confirmRec, "ConfirmRecovered") &&
               Calls(confirmRec, "TryPublishLocalGuestAdmission") &&
               Calls(confirmRec, "TryConfirmPublishedOwnerRelay") &&
               Calls(confirmRec, "TrySetSessionLocked") &&
               Calls(ehc.Methods.Single(m => m.Name == "DetachOwnerAttempt"), "Reset"),
            "EmbeddedHostController must wire full OwnerReconnect window lock/relay withdrawal, verified link swap, relay/guest re-publish, lock restore, and teardown reset");

        var statusType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostStatus");
        Assert(statusType.Properties.Any(p => p.Name == "Locked") &&
               statusType.Properties.Any(p => p.Name == "ShopsOpenAtNight") &&
               Calls(statusType.Methods.Single(m => m.Name == "Read"), "get_IsSessionLocked") &&
               Calls(statusType.Methods.Single(m => m.Name == "Read"), "get_ShopsOpenAtNight"),
            "EmbeddedHostStatus must project WorldServerHost.IsSessionLocked and ShopsOpenAtNight");
        Assert(Calls(ehc.Methods.Single(m => m.Name == "ReadStatusOfShell"), "get_Phase") &&
               Calls(ehc.Methods.Single(m => m.Name == "ReadLocalOwnerStatus"), "get_Phase"),
            "EmbeddedHostController status projections must reflect OwnerReconnect Recovering/StopRequested phases");
    }

    private static void TestGuestSharingAndFriendPolicy()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        bool thunderstore = (string)plugin.MainModule.GetType("SailwindCoop.Plugin").Fields.Single(f => f.Name == "Edition").Constant == "Thunderstore";
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        Program.WithRuntimeAssembly(asm =>
        {
            var host = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            var audience = host.GetNestedType("StandardOwnerAudience", all);
            bool Shares(string who, bool setting) => (bool)host.GetMethod("SharesModFiles", all)
                .Invoke(null, new[] { Enum.Parse(audience, who), setting });
            if (thunderstore)
                Assert(host.GetMethod("SharesModFiles", all) == null, "Thunderstore cannot offer files");
            else
            {
                Assert(!Shares("OwnerOnly", true), "a world without guests never offers files");
                foreach (string who in new[] { "LocalGuests", "LanGuests", "SteamRelayOnly" })
                    Assert(Shares(who, true) && !Shares(who, false), who + " must follow the owner's ShareMods setting");
            }

            var resolve = host.GetMethod("ResolveRelayGuestPolicy", all);
            bool Allows(bool relayOnly) => (bool)((Delegate)resolve.Invoke(null, new object[] { relayOnly, null }))
                .DynamicInvoke(new object[] { null });
            Assert(!Allows(true) && Allows(false), "Friends only without a friend check must refuse every relay guest");
            Assert(!(bool)asm.GetType("SailwindCoop.Net.SteamLink").GetMethod("IsCurrentFriend", all)
                .Invoke(null, new object[] { 76561198000000001UL }), "no Steam session means no confirmed friend");
        });

        var prep = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController")
            .NestedTypes.Single(t => t.Name == "StandardOwnerPreparation");
        var bodies = prep.Methods.Concat(prep.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => (i.Operand as MemberReference)?.Name).ToList();
        Assert(bodies.Contains("IsCurrentFriend"), "the relay-only start must pass the Steam friend check");
        Assert(thunderstore ? !bodies.Contains("SharesModFiles") && !bodies.Contains("ShareMods") :
            bodies.Contains("SharesModFiles") && bodies.Contains("ShareMods"),
            "the guest catalog must read the owner's ShareMods setting");
    }

    private static void TestWave7HostActionsAndLanConfig()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        bool Calls(MethodDefinition m, string name) =>
            m != null && m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == name);
        bool ReferencesType(TypeDefinition t, string typeName) =>
            t.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Any(i => (i.Operand is MemberReference mr && mr.DeclaringType?.Name == typeName) ||
                          (i.Operand is TypeReference tr && tr.Name == typeName));

        var gateway = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostActionGateway");
        Assert(!ReferencesType(gateway, "CoopNet"),
            "EmbeddedHostActionGateway must have zero references to legacy CoopNet");

        // ListOwnedWorlds must use TryReadForListing + EmbeddedOwnedWorld.ListSummaries and never mint keys
        var listWorlds = gateway.Methods.Single(m => m.Name == "TryListOwnedWorlds");
        Assert(Calls(listWorlds, "TryReadForListing") &&
               Calls(listWorlds, "ListSummaries") &&
               !Calls(listWorlds, "TryPrepareExplicitNewOwnerProfile"),
            "TryListOwnedWorlds must use fail-closed TryReadForListing + read-only ListSummaries and never mint keys");

        // Unified controls route through canonical EmbeddedHostController & MainMenuExitApproval with recovery/reconnect guards
        var saveEnd = gateway.Methods.Single(m => m.Name == "TryRequestSaveAndEndSession");
        Assert(Calls(gateway.Methods.Single(m => m.Name == "TrySetSessionLocked"), "TrySetCanonicalSessionLocked") &&
               Calls(gateway.Methods.Single(m => m.Name == "TrySetWorldPaused"), "TrySetCanonicalWorldPaused") &&
               Calls(gateway.Methods.Single(m => m.Name == "TrySetPassOutRecoverToPort"), "TrySetCanonicalPassOutRecoverToPort") &&
               Calls(gateway.Methods.Single(m => m.Name == "TrySetShopsOpenAtNight"), "TrySetCanonicalShopsOpenAtNight") &&
               Calls(gateway.Methods.Single(m => m.Name == "TryWriteCheckpoint"), "TryWriteCanonicalCheckpoint") &&
               Calls(gateway.Methods.Single(m => m.Name == "TryCancelOwnerReconnectForStop"), "CancelForStop") &&
               Calls(saveEnd, "get_HasCanonicalOwnerSession") &&
               Calls(saveEnd, "get_RecoveryRequired") &&
               Calls(saveEnd, "get_Phase") &&
               Calls(saveEnd, "TryEndStoppedOwnerReconnect") &&
               Calls(saveEnd, "CaptureMainMenuExitApproval") &&
               Calls(saveEnd, "TryReturnToMainMenu"),
            "EmbeddedHostActionGateway must route all host actions through canonical controller with recovery/reconnect guards");

        // StartNew validates options BEFORE minting any identity key on disk
        var coopType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
        var startNew = coopType.Methods.Single(m => m.Name == "TryStartNewStandardEmbeddedOwnerWithAudience");
        var startNewCalls = startNew.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();
        int idxValid = startNewCalls.IndexOf("IsValidStandardOwnerStartOptions");
        int idxMint = startNewCalls.IndexOf("TryPrepareExplicitNewOwnerProfile");
        Assert(idxValid >= 0 && idxMint > idxValid,
            "TryStartNewStandardEmbeddedOwnerWithAudience must validate audience/LAN options BEFORE minting an identity key");

        // StandardOwnerPreparation.TryBind wires canonical LAN bind
        var ehc = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
        var prep = ehc.NestedTypes.Single(t => t.Name == "StandardOwnerPreparation");
        Assert(Calls(prep.Methods.Single(m => m.Name == "TryBind"), "TryBindOwnerLanWithGuests"),
            "StandardOwnerPreparation.TryBind must wire canonical TryBindOwnerLanWithGuests");

        // Runtime behavioral verification of EmbeddedHostController.IsValidStandardOwnerStartOptions
        Program.WithRuntimeAssembly(asm =>
        {
            var ehcRt = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            var audEnum = ehcRt.GetNestedType("StandardOwnerAudience", System.Reflection.BindingFlags.NonPublic);
            var lanCfgType = ehcRt.GetNestedType("EmbeddedLanBindConfig", System.Reflection.BindingFlags.NonPublic);
            var validate = ehcRt.GetMethod("IsValidStandardOwnerStartOptions",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            object MakeLan(int p, bool adv) => Activator.CreateInstance(lanCfgType,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                new object[] { p, adv }, null);
            bool Check(string aud, int p, bool adv) =>
                (bool)validate.Invoke(null, new object[] { Enum.Parse(audEnum, aud), MakeLan(p, adv) });

            Assert(Check("OwnerOnly", 0, false), "OwnerOnly with empty LAN config must be valid");
            Assert(!Check("OwnerOnly", 7777, false) && !Check("LocalGuests", 0, true) && !Check("SteamRelayOnly", 7777, true),
                "Non-LAN audiences must reject non-empty EmbeddedLanBindConfig");
            Assert(Enum.IsDefined(audEnum, "DirectAndSteamFriends") &&
                Check("DirectAndSteamFriends", 0, false) && Check("DirectAndSteamFriends", 7777, true) &&
                !Check("DirectAndSteamFriends", -1, false) && !Check("DirectAndSteamFriends", 65536, false),
                "mixed transport keeps the same direct bind constraints");
            Assert(Check("LanGuests", 0, false) && Check("LanGuests", 7777, true) && Check("LanGuests", 65535, false),
                "LanGuests with port 0..65535 must be valid");
            Assert(!Check("LanGuests", -1, false) && !Check("LanGuests", 65536, true),
                "LanGuests with out-of-range port must be rejected");
        });
    }
}
