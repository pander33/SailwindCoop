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
        test("M4 EmbeddedHostController wires canonical Lock, Pause, Checkpoint, reconnect swap, and Locked status observation", TestCompiledOwnerControlsWiring);
        test("M4 EmbeddedHostActionGateway keeps PublicHost gated off, routes through canonical controller, and wires LanGuests", TestWave7HostActionsAndLanConfig);
        test("Embedded guests are offered mod files only when the owner shares them; Friends only needs a friend check", TestGuestSharingAndFriendPolicy);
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
               Calls(ehc.Methods.Single(m => m.Name == "TryWriteCanonicalCheckpoint"), "TryWriteCheckpoint") &&
               Calls(ehc.Methods.Single(m => m.Name == "TryWriteCanonicalCheckpoint"), "RequireRecovery"),
            "EmbeddedHostController must wire canonical Lock, Pause, and Checkpoint controls with WalRecovery handling");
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
               Calls(statusType.Methods.Single(m => m.Name == "Read"), "get_IsSessionLocked"),
            "EmbeddedHostStatus must project WorldServerHost.IsSessionLocked into Locked");
        Assert(Calls(ehc.Methods.Single(m => m.Name == "ReadStatusOfShell"), "get_Phase") &&
               Calls(ehc.Methods.Single(m => m.Name == "ReadLocalOwnerStatus"), "get_Phase"),
            "EmbeddedHostController status projections must reflect OwnerReconnect Recovering/StopRequested phases");
    }

    private static void TestGuestSharingAndFriendPolicy()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        Program.WithRuntimeAssembly(asm =>
        {
            var host = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            var audience = host.GetNestedType("StandardOwnerAudience", all);
            bool Shares(string who, bool setting) => (bool)host.GetMethod("SharesModFiles", all)
                .Invoke(null, new[] { Enum.Parse(audience, who), setting });
            Assert(!Shares("OwnerOnly", true), "a world without guests never offers files");
            foreach (string who in new[] { "LocalGuests", "LanGuests", "SteamRelayOnly" })
                Assert(Shares(who, true) && !Shares(who, false), who + " must follow the owner's ShareMods setting");

            var resolve = host.GetMethod("ResolveRelayGuestPolicy", all);
            bool Allows(bool relayOnly) => (bool)((Delegate)resolve.Invoke(null, new object[] { relayOnly, null }))
                .DynamicInvoke(new object[] { null });
            Assert(!Allows(true) && Allows(false), "Friends only without a friend check must refuse every relay guest");
            Assert(!(bool)asm.GetType("SailwindCoop.Net.SteamLink").GetMethod("IsCurrentFriend", all)
                .Invoke(null, new object[] { 76561198000000001UL }), "no Steam session means no confirmed friend");
        });

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var prep = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController")
            .NestedTypes.Single(t => t.Name == "StandardOwnerPreparation");
        var bodies = prep.Methods.Concat(prep.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => (i.Operand as MemberReference)?.Name).ToList();
        Assert(bodies.Contains("IsCurrentFriend"), "the relay-only start must pass the Steam friend check");
        Assert(bodies.Contains("SharesModFiles") && bodies.Contains("ShareMods"),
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

        // PublicHostMenuEnabled must remain hard-gated to false until §9.2 live Unity acceptance
        var publicGate = gateway.Methods.Single(m => m.Name == "get_PublicHostMenuEnabled");
        var opcodes = publicGate.Body.Instructions.Where(i => i.OpCode != Mono.Cecil.Cil.OpCodes.Nop).ToArray();
        Assert(opcodes.Length == 2 &&
               opcodes[0].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_0 &&
               opcodes[1].OpCode == Mono.Cecil.Cil.OpCodes.Ret,
            "PublicHostMenuEnabled must stay hard-coded false until live Unity acceptance (§9.2)");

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
            Assert(Check("LanGuests", 0, false) && Check("LanGuests", 7777, true) && Check("LanGuests", 65535, false),
                "LanGuests with port 0..65535 must be valid");
            Assert(!Check("LanGuests", -1, false) && !Check("LanGuests", 65536, true),
                "LanGuests with out-of-range port must be rejected");
        });
    }
}
