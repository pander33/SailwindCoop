using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using SailwindCoop.Sync;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using BepInEx.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mono.Cecil;

internal static partial class Program
{
    private static int _passed, _failed;
    private static void Assert(bool condition, string reason) { if (!condition) throw new Exception(reason); }
    private static void Write(string path, string data, bool preserve = false)
        => AtomicSaveFile.Write(path, s => { byte[] b = Encoding.UTF8.GetBytes(data); s.Write(b, 0, b.Length); }, preserve);
    private static string Read(Stream s)
    {
        using (var reader = new StreamReader(s, Encoding.UTF8))
        {
            string value = reader.ReadToEnd();
            if (value.StartsWith("corrupt")) throw new InvalidDataException("corrupt");
            return value;
        }
    }
    private static void ExpectFailure(Action action)
    {
        bool failed = false;
        try { action(); } catch { failed = true; }
        Assert(failed, "expected failure");
    }
    // --shard=i/n runs every n-th test, so independent processes can share one full run.
    private static readonly int[] _shard = Environment.GetCommandLineArgs()
        .FirstOrDefault(a => a.StartsWith("--shard=", StringComparison.Ordinal))?.Substring(8).Split('/').Select(int.Parse).ToArray();
    private static int _testIndex;
    // These build on the files or the patch state of the check before them, so one process runs all of them in order.
    private static readonly HashSet<string> _ordered = new HashSet<string>
    {
        "new target", "replace and backup", "serialization failure preserves both files", "locked target",
        "corrupt primary and preserved recovery", "process exit before commit", "process exit after commit", "both corrupt", "missing primary backup recovery",
        "hook catalog rejects wrong overload and inherited empty fallback",
        "a faulted patch set stays in its domain and only a required one blocks sessions",
        "hook installation failure and pending relay stay visible",
        "incomplete patch catalogs appear in DegradedSets and ProblemDetails without polluting FaultedSets",
    };
    // Repeat one check while working on it: --only=<part of its name>.
    private static readonly string _only = Environment.GetCommandLineArgs()
        .FirstOrDefault(a => a.StartsWith("--only=", StringComparison.Ordinal))?.Substring(7);
    private static void Test(string name, Action action)
    {
        if (_shard != null && (_ordered.Contains(name) ? 0 : _testIndex++ % _shard[1]) != _shard[0] ||
            _only != null && name.IndexOf(_only, StringComparison.OrdinalIgnoreCase) < 0) return;
        try { action(); _passed++; Console.WriteLine("PASS " + name); }
        catch (Exception e) { _failed++; Console.Error.WriteLine("FAIL " + name + ": " + e); }
    }
    private static void VerifyPreparedCrewMissionTrigger()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string name, string method) => plugin.MainModule.Types
                .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

            var portEnter = Find("MissionPatches", "PrePortDudeTrigger");
            var witness = Find("MissionSync", "WitnessReleasedCargo");
            Assert(Calls(portEnter, "WitnessReleasedCargo") && Calls(witness, "get_SupportsReleasedMissionDelivery") &&
                Calls(witness, "TryReleasedCargoWitness") && Calls(witness, "Send") &&
                !Calls(witness, "DeliverGood") && !Calls(witness, "DestroyItem") &&
                !Calls(witness, "TrySharedIdentity") && Calls(Find("MissionSync", "RequestDeliver"), "TryGetLocallyHeldKey"),
                "only a negotiated leader witnesses loose freight; replica triggers retain the original local hand check");
            var leader = Find("MissionSync", "RequestLeaderDelivery");
            var result = Find("MissionSync", "OnMissionDeliverResult");
            Assert(Calls(portEnter, "RequestLeaderDelivery") && Calls(portEnter, "RequestDeliver"),
                "native PortDude retains the follower route and can intercept a leader hand-in");
            Assert(Calls(leader, "get_CrewPreparedDeliveryAvailable") && Calls(leader, "TryDedicatedLeaderHandInIdentity") &&
                Calls(leader, "TryArmDelivery") && Calls(leader, "Send") && Calls(leader, "ShowHandInSyncHint") &&
                Calls(leader, "IsExplicitPublicMissionCargo") &&
                !Calls(leader, "Deliver") && !Calls(leader, "DeliverGood") && !Calls(leader, "DestroyItem"),
                "leader emits an intent but does not mutate native cargo or payout even on retry");
            Assert(Calls(result, "IsServerPushInDedicated"), "leader result only uses a direct Dedicated server push");
            var crewState = Find("MissionSync", "OnCrewMissionState");
            var applyRep = Find("DedicatedClientSession", "ApplyPreparedMissionReputation");
            Assert(Calls(crewState, "ApplyPreparedMissionReputation") && Calls(crewState, "FlushCharacterState") &&
                Calls(applyRep, "GetSaveData") && Calls(applyRep, "LoadReputation"),
                "Playing applies the private four-region projection and then acknowledges through CharacterState");
        }
    }

    private static void VerifyBoundFreight()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            MethodDefinition Find(string type, string name) => plugin.MainModule.Types
                .Single(t => t.Name == type).Methods.Single(m => m.Name == name);
            var register = game.MainModule.GetType("Port").NestedTypes.Single(t => t.Name.Contains("DoSpawnGoods"))
                .Methods.Single(m => m.Name == "MoveNext");
            var abandon = game.MainModule.GetType("Mission").Methods.Single(m => m.Name == "AbandonMission");
            Assert(Calls(register, "RegisterGood") && Calls(abandon, "EndMission") && Calls(abandon, "DestroyItem") &&
                abandon.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "spawnedGoods"),
                "native abandon uses the original coroutine's spawned goods");
            var request = Find("MissionSync", "RequestFreightCancel");
            Assert(Calls(Find("MissionSync", "RequestAccept"), "BeginFreight") &&
                Calls(Find("MissionSync", "OnMissionRegisterGood"), "TrackFreight") &&
                Calls(Find("ItemSync", "BroadcastSpawn"), "FreightFor") &&
                Calls(Find("MissionSync", "RequestAbandon"), "RequestFreightCancel") &&
                Calls(request, "get_CanProjectFreightPenalty") && Calls(request, "Send") &&
                !Calls(request, "DestroyItem") && !Calls(request, "AbandonMission") &&
                Calls(Find("MissionSync", "OnCrewMissionState"), "ApplyFreightProjection"),
                "a synchronized abandon waits for authority instead of invoking destructive native code");
        }
    }

    private static void VerifyPreparedZeroPayoutLog()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var sync = plugin.MainModule.Types.Single(t => t.Name == "MissionSync");
            var reward = sync.Methods.Single(m => m.Name == "OnMissionReward").Body.Instructions.ToList();
            int firstLog = reward.FindIndex(i => i.Operand is MethodReference call && call.Name == "RecordDeliveryLogs");
            int guard = reward.FindIndex(i => i.Operand is MethodReference call && call.Name == "get_IsPreparedActorLog");
            int serverCheck = reward.FindIndex(i => i.Operand is MethodReference call && call.Name == "IsServerPushInDedicated");
            int gold = reward.FindIndex(i => i.Operand is FieldReference field && field.DeclaringType.Name == "PlayerGold");
            Assert(serverCheck >= 0 && serverCheck < guard && guard < firstLog && firstLog < gold &&
                reward.Skip(firstLog + 1).Take(gold - firstLog - 1).Any(i =>
                    (i.OpCode.Code == Mono.Cecil.Cil.Code.Leave || i.OpCode.Code == Mono.Cecil.Cil.Code.Leave_S) &&
                    i.Operand is Mono.Cecil.Cil.Instruction target && reward.IndexOf(target) > gold),
                "zero reward must log and return instead of entering the money or reputation path");
            var calls = sync.Methods.Single(m => m.Name == "RecordDeliveryLogs").Body.Instructions
                .Select(i => i.Operand as MethodReference).Where(m => m != null).Select(m => m.Name).ToArray();
            Assert(calls.SequenceEqual(new[] { "AddToLog", "LogMissionDelivery" }),
                "the prepared projection must update both logs and do no other work");
        }
    }

    private static void RunDedicatedParityTests(string dir)
    {
        Test("Native PortDude sends a negotiated leader hand-in without destroying the crate", VerifyPreparedCrewMissionTrigger);
        Test("Shared mission board reports do not depend on private discovery", VerifyMissionPriceReportScope);
        Test("Mission report hooks enclose native and Postal entry points", VerifyMissionPriceReportWiring);
        Test("Mission raw prices preserve native supply, spread and rounding", VerifyMissionRawPriceParity);
        Test("Mission origin canonical stock and board readiness recover without drift", VerifyMissionPriceOriginAndReadiness);
        Test("Remote Postal board waits for simulator market readiness", VerifyDeferredPostalBoardReadiness);
        Test("Dedicated mission board, cold item registry and guarded journal wiring", VerifyMissionClientReview);
        Test("Salt mission cargo displays route and deadline from the authenticated journal", VerifySaltMissionLookText);
        Test("Salt mission cargo text preserves native amounts and replaces stale route pairs", VerifySaltMissionTextFormatting);
        Test("Mission Rework hands staged cargo in through the server", VerifyMissionReworkHandIn);
        RunLegacyBoatCargoTests();
        Test("Both native controls use the authorized Dedicated caulk action", VerifyDedicatedCaulkNativeEntries);
        Test("Prepared freight day details survive midnight and a clock rewind without blocking history", VerifyPreparedMissionDays);
        Test("Negotiated freight captures asynchronous native goods and requests cancellation", VerifyBoundFreight);
        Test("Prepared zero payout writes both native logs without grants", VerifyPreparedZeroPayoutLog);
        RunDedicatedJoinAttemptTests();
        Test("Dedicated dispatch and refit replay accept only the current WorldServer peer", TestDedicatedWorldDispatchGuards);
        RunAtomicCheckoutTests(dir);
        Test("WorldServer ingress keeps the reviewed byte/direction/leader matrix without Classic dispatch", VerifyWorldServerDirections);
        DedicatedLinkProbeTests.Run(Test, Assert);
        Test("Dedicated mod check survives and ends on the actual session route without Classic transport", VerifyM2ModSessionRoute);
        RunNativeWallWitnessTests(ResolveGameRootDir(FindRepoRoot()));
        Test("Migrated consumers have no second route through the retired peer transport", VerifyPeerlessConsumers);
        Test("Postal Expansion board follows the crew journal and the current simulator", VerifyPostalBoardFollowsTheSimulator);
        Test("Waiting Vittles actions end with their player and simulator", VerifyWaitingVittlesActionsEndWithTheirCrew);
        Test("Anchor and mooring pose streams use the exact current session clock", TestAnchorageSessionClock);
        Test("Dedicated cold and in-place joins reconcile only unchanged own belt items", TestDedicatedColdBeltRepair);
        Test("Dedicated pause, origin settle and admin token", TestDedicatedPauseParity);
        Test("Dedicated client session and vessel handover guardrails", VerifyDedicatedClientParity);
        Test("Vanilla save round trip preserves private mod data, freight attribution and authoritative rates", () => VerifyVanillaWorldExportRoundTrip(dir));
        Test("Portable owner copy: only checked game builds may write a Solo copy", VerifyNativeCopyQualification);
        Test("Portable owner copy: loaded DTO roundtrip; unverified live scene authoring refused", () =>
            WithVanillaSaveTypes((plugin, save) => VerifyPortableOwnerCopy(plugin, save, dir)));
        Test("F8 admin reply history and native Dedicated menus", TestDedicatedAdminMenuParity);
        Test("Admin window native entry and isolated rendering", TestAdminWindowSurface);
        Test("Admin player card quick actions use negotiated target operations", TestAdminPlayerCardUI);
        Test("Admin roster preview native pagination", TestAdminRosterPreviewNativePaging);
        Test("Admin workbench client lifecycle and lost ACK", TestAdminWorkbenchClientLifecycle);
        Test("Admin free flight rejected Apply rollback", TestAdminFreeFlightRejectedApply);
        Test("Admin support client exact consent and reviewed receipt discard", TestAdminSupportPresentation);
        Test("Admin deck arrival preserves known source on refusal and never guesses after positive ACK",()=>{
            for(int facts=0;facts<16;facts++){
                bool F(int b)=>(facts&(1<<b))!=0;
                Assert(SailwindCoop.Runtime.AdminDeckReleaseGate.CanReturnSource(F(0),F(1),F(2),F(3))==(F(0)&&!F(3)&&(!F(1)||F(2))),
                    "native source rollback must be known uncommitted, mask="+facts);
            }
            Assert(!SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalComplete(true,false,true)&&
                !SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalComplete(true,true,false)&&
                SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalComplete(true,true,true)&&
                SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalComplete(false,false,true),
                "release needs exact negative result and verified return if physically moved");
            for(int facts=0;facts<128;facts++){
                bool F(int b)=>(facts&(1<<b))!=0;
                Assert(SailwindCoop.Runtime.AdminDeckReleaseGate.CanSettle(F(0),F(1),F(2),F(3),F(4),F(5),F(6))==
                    (F(0)&&F(1)&&F(2)&&F(3)&&F(4)&&(!F(5)||F(6))),"exact current link/world/play-state/body and no competing native lock; only committed path requires dry");
            }
            Assert(SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalResultDeadline(100f,101f,true)==108f&&
                SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalResultDeadline(100f,125f,true)==125f&&
                SailwindCoop.Runtime.AdminDeckReleaseGate.RefusalResultDeadline(100f,101f,false)==105f,
                "remote staged scope return preserves old bound and allows server six seconds plus transport slack");
            Assert(SailwindCoop.Runtime.AdminDeckReleaseGate.ExactSource(.015f,true)&&
                !SailwindCoop.Runtime.AdminDeckReleaseGate.ExactSource(.015f,false)&&
                !SailwindCoop.Runtime.AdminDeckReleaseGate.ExactSource(1f,true)&&
                !SailwindCoop.Runtime.AdminDeckReleaseGate.ExactSource(float.NaN,true),
                "return only to captured support, never an approximate neighbouring floor");
        });
        Test("Admin deck raw grounded shore source preserves exact loaded root and same static floor",()=>{
            const float actualLoadedCorrection=.4051938f;
            bool Qualify(bool grounded=true,bool floor=true,bool raw=true,bool corrected=true,float shift=actualLoadedCorrection,float drift=0f)=>
                SailwindCoop.Runtime.AdminDeckReleaseGate.RawShoreSource(grounded,floor,raw,corrected,shift*shift,drift*drift);
            Assert(Qualify()&&Qualify(shift:.162738f)&&Qualify(shift:.197785f),
                "real native Neverdin loaded and ordinarily walked grounded roots valid without moving to floor correction");
            Assert(!Qualify(grounded:false)&&!Qualify(floor:false)&&!Qualify(raw:false)&&!Qualify(corrected:false),
                "no native grounded witness, wrong floor, raw or corrected obstacle refused");
            Assert(!Qualify(shift:.451f)&&!Qualify(drift:.151f)&&!Qualify(shift:float.NaN)&&!Qualify(drift:float.PositiveInfinity),
                "outside original native floor proof or moved floor anchor refuses, not an arbitrary source");
        });
        Test("Admin deck releases every exact native component before adopting an epoch", ()=>{
            for(int fail=0;fail<4;fail++){
                int calls=0,broken=fail;
                var actions=Enumerable.Range(0,4).Select<int,Action>(i=>()=>{calls++;if(i==broken)throw new InvalidOperationException();}).ToArray();
                Assert(!SailwindCoop.Runtime.AdminDeckReleaseGate.TryAll(actions)&&calls==4,"a failed release never skips remaining native components");
            }
            Assert(SailwindCoop.Runtime.AdminDeckReleaseGate.TryAll(()=>{},()=>{}),"successful restoration");
        });
        Test("Admin deck geometry accepts only exact native physical hull envelope",()=>{
            for(int facts=0;facts<64;facts++){
                bool Fact(int bit)=>(facts&(1<<bit))!=0;
                Assert(SailwindCoop.Sync.AdminDeckGeometryPolicy.NativePhysicsEnvelope(Fact(0),Fact(1),Fact(2),Fact(3),Fact(4),Fact(5))==(facts==63),
                    "all six independently necessary structural identity/shape/layer facts, mask="+facts);
            }
        });
        Test("Admin deck geometry preserves genuinely dry low-freeboard deck and rejects submerged feet",()=>{
            Assert(SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(.393f,0f),"proved low native dhow floor is above actual sampled wave");
            Assert(SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(.522f,.3f),"dry physical deck with low freeboard");
            Assert(!SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(.4f,.4f)&&
                !SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(.4f,.45f)&&
                !SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(.4f,.36f),"equal, submerged and marginal floor refused");
            Assert(!SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(float.NaN,0f)&&
                !SailwindCoop.Sync.AdminDeckGeometryPolicy.DryBySample(.4f,float.PositiveInfinity),"invalid sample never proves dry deck");
        });
        Test("Admin deck no-sample target uses fresh exact upright dry native step evidence",()=>{
            byte wood=StepSignal.Pack(StepGround.Wood,false);
            bool Qualify(byte hands,bool frame=true,bool close=true,double age=100,bool upright=true)=>
                SailwindCoop.Sync.AdminDeckGeometryPolicy.TargetGrounded(hands,frame,close,age,upright);
            Assert(Qualify(wood),"fresh actual same-hull native dry footstep");
            Assert(!Qualify(0)&&!Qualify(StepSignal.Pack(StepGround.Wet,false))&&
                !Qualify(StepSignal.Pack(StepGround.Wood,true))&&!Qualify(StepSignal.PackKnockdown(false)),
                "unknown, airborne, wet, swimming and knocked-down target cannot prove missing waves");
            Assert(!Qualify(wood,frame:false)&&!Qualify(wood,close:false)&&!Qualify(wood,age:1501)&&
                !Qualify(wood,age:double.NaN)&&!Qualify(wood,age:-151)&&!Qualify(wood,upright:false),
                "foreign frame, interpolated stale root, invalid or stale clock, lying or sitting target refused");
        });
        Test("Admin deck geometry no-sample fallback requires exact same positive native support",()=>{
            bool Proof(bool wave,bool standing,bool floor,bool normals,float plane,float rise)=>
                SailwindCoop.Sync.AdminDeckGeometryPolicy.NativeSupportedDeck(wave,standing,floor,normals,plane,rise);
            Assert(Proof(false,true,true,true,.01f,.02f),"unavailable wave sample permits proof of same actually supported walk plane, not guessed water");
            Assert(!Proof(true,true,true,true,.01f,.02f),"never fall back over a current measured wave result");
            Assert(!Proof(false,false,true,true,.01f,.02f)&&!Proof(false,true,false,true,.01f,.02f)&&!Proof(false,true,true,false,.01f,.02f),
                "airborne target, mismatched collider, or different normal refused");
            Assert(!Proof(false,true,true,true,.2f,.02f)&&!Proof(false,true,true,true,.01f,-.2f)&&
                !Proof(false,true,true,true,float.NaN,.02f)&&!Proof(false,true,true,true,.01f,float.PositiveInfinity),
                "another plane, candidate below target's support or invalid geometry refused");
        });
        Test("Admin moved rider preserves actual native grounded support instead of fresh landing search",()=>{
            // Actual c810 QA guest D native controller root .3305786,
            // same walk hull floor -.448166, upward normal .998, grounded;
            // fresh candidate search false despite unchanged native support.
            const float gap=.3305786f-(-.448166f);
            bool Observe(bool grounded=true,bool exactWalk=true,bool floor=true,float rootGap=gap,float max=2f,float up=.998f)=>
                SailwindCoop.Sync.AdminDeckGeometryPolicy.ExistingRiderSupport(grounded,exactWalk,floor,rootGap,max,up);
            bool Same(bool collider=true,float pointSq=.00001f,float gapChange=.001f,float normals=.999f)=>
                SailwindCoop.Sync.AdminDeckGeometryPolicy.PreservedRiderSupport(collider,pointSq,gapChange,normals);
            Assert(Observe()&&Same(),"measured existing grounded Dhow rider gap is native support, not a new corrected landing");
            Assert(!Observe(grounded:false)&&!Observe(exactWalk:false)&&!Observe(floor:false)&&!Observe(rootGap:3f)&&
                !Observe(rootGap:-.4f)&&!Observe(up:.3f)&&!Observe(rootGap:float.NaN),"airborne, wrong hull/frame, obstruction, deep or invalid floor cannot prove arrival");
            Assert(!Same(collider:false)&&!Same(pointSq:.25f)&&!Same(gapChange:.4f)&&!Same(normals:.4f)&&
                !Same(pointSq:float.NaN),"changed actual support collider, local floor, root clearance or normal refused");
        });
        Test("Admin direct teleport dry landing search reaches later safe candidate", TestAdminDirectLandingSearch);
        Test("Profile availability and save-transfer reset do not require a Classic transport", VerifyM2ProfileSaveRoute);
        Test("Mod API exposes only a sampled published WorldServer clock", VerifyModNetworkTime);
        Test("Mod API permissions distinguish Solo and retained WorldServer without Classic", VerifyM2ModApiContext);
        Test("Native interactions, orb carry and Crest prewarm share the WorldServer session clock", VerifyM2WorldInteractionClocks);
        Test("Distant boat activity uses the current WorldServer pose route", VerifyM2BoatAuthorityRoute);
        Test("Shipyard handover checks every installed sail and optional mast", VerifyShipyardHandoverRows);
        Test("Shipyard handover gates cold wake, ready, resend and grant on the actual rig", VerifyShipyardHandoverFences);
        Test("Shipyard handover rejects past manifests and requires an exact scoped lease", VerifyShipyardManifestOrder);
        Test("Shipyard composition keeps refits and paid ownership on the WorldServer route", VerifyM2ShipyardComposition);
        Test("Economy Overhaul rentals run in solo and are refused in a server world", VerifyNativeRentalGuards);
        RunScrambledMapFiles();
        Test("Tarps and offline reference capture use their separate WorldServer and Solo routes", VerifyM2CompatibilityRoutes);
        Test("Normal client root and Dedicated join labels do not require Classic", VerifyM2RootWithoutClassic);
        Test("M2 auxiliary projections use session dependencies without a Classic transport", VerifyM2AuxiliarySessionInputs);
        Test("Dice tables apply only the current WorldServer's canonical projection", VerifyWorldServerDiceClient);
        Test("M2 native and F8 menus use only WorldServer snapshots and session diagnostics", VerifyM2MenuSessionInputs);
        Test("Co-op report and water dump use only the correct WorldServer link and current bubble", VerifyWorldServerReport);
        Test("Support reports: a slow collection does not consume the network reply budget", VerifySupportReplyLifetime);
        Test("Two same-role water exports at the same time never replace each other", VerifyWaterReportsDoNotReplaceEachOther);
        Test("Dedicated world epoch guards in-place reconnect and Steam lobby version", () => VerifyDedicatedWorldEpoch(dir));
        Test("Embedded owner start and flush guardrails", () => VerifyEmbeddedStartAndFlush(dir));
        Test("Dedicated UI review: admin reply matching and Steam friend routing", TestDedicatedUiReview);
        Test("Admin Environment submitted receipt fence", TestAdminEnvironmentReceiptFence);
        Test("M2 vessel and player sync consume the client session clock and registry", VerifyM2VesselPlayerDependencies);
        Test("Game client uses the encrypted login", VerifySecureClientLogin);
        Test("Known server keys", TestKnownServerKeys);
        Test("Server key prompt is wired in both menus", VerifyServerKeyPrompt);
        Test("Client lifecycle keeps exclusively Dedicated stages separate from Solo without a Classic object", TestWorldServerClientLifecycleWithoutClassic);
        RunLeaderContinuityClientTests();
        Test("WorldServer sleep acknowledgement and pause locks ignore provisional routes", TestWorldServerSleepAndPause);
        RunSleepPhysicsTests();
        RunDedicatedSteamInviteTests();
        Test("Native shelf checkout suppresses local debit and persists status-only recovery", () => VerifyNativeShelfCheckoutClient(dir));
        RunConsumableBridgeTests();
        Test("M2 player actions keep native visuals but reject staged network routes", VerifyM2PlayerActions);
        Test("M2 belt visuals use the admitted session without a Classic carrier", VerifyM2PlayerBeltRoute);
        Test("M2 NPC horizon and kinematics follow the published WorldServer without Classic", VerifyM2NpcHorizonRoute);
        Test("Ocean phases may be published only by the assigned current WorldServer link", VerifyM2WavePhasePublisher);
        Test("Forage preserves local authoring and accepts only the current WorldServer cooldown", VerifyM2ForageRoute);
        Test("Native forage export restores authoritative cooldowns without a local scene", () => VerifyForageNativeExport(dir));
        Test("M2 ordered frame and Solo gates use real steps without a Classic object", VerifyM2OrderedFrameWithoutClassic);
        Test("Name settings and money hand UI work without a Classic transport", VerifyM2MenuNamesWithoutClassic);
        Test("M8 ships no Classic transport, version or redirect", VerifyM8ClassicTransportRemoved);
        Test("M8 the bubble leader resends change-only boat state after moving a boat", VerifyMovedBoatResend);
        RunAuthoritativeCargoTests(dir);
        Test("Dedicated cargo journals isolate world epochs and Classic profile", () => VerifyDedicatedTradeProfile(dir));
        Test("Managed carrier client journals only the exact approved item and quote", () => VerifyManagedCarrierIntent(dir));
        Test("Managed carrier independently installs first-priority guards before enabling handshake", VerifyManagedCarrierGuardRegistration);
        Test("Native Embedded save keeps unresolved dice funds in hosted state", VerifyNativeEmbeddedDiceSaveGuard);
    }

    private static int Main(string[] args)
    {
        Test("Client saved item prefab attribution and inventory digest", VerifyPrefabInventory);
        Test("Prefab inventory TestUnknownPatchMaskAndEarlyStart", TestUnknownPatchMaskAndEarlyStart);
        Test("Canonical saved item prefab aliases preserve title and gameplay admission", VerifyCanonicalPrefabAliases);
        Test("Prefab TestReloadAndOfferEditionGuards", TestReloadAndOfferEditionGuards);
        if (args.Contains("--boat-slots-only"))
        {
            Test("Boat slot ownership and canonical network frames", ModApiSmokeTests.TestBoatSlotRouting);
            Test("Boat slot allocation, secondary frames and legacy clones", ModApiSmokeTests.TestDedicatedPureCorePolicies);
            Test("Boat slot preservation in native saves and bootstrap", VerifyStarterBootstrapAndNrbfSaveImport);
            Test("Boat slot prewarm and shipyard preview", VerifyPierPreview);
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--m5-solo-import-only")) return RunM5SoloImportOnly();
        if (args.Contains("--mod-api-v5-only"))
        {
            RunModApiV5Tests();
            Console.WriteLine("Mod API v5: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--dedicated-join-only"))
        {
            RunDedicatedJoinAttemptTests();
            Console.WriteLine("Dedicated join: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-private-second-client-only"))
        {
            Test("A published private owner is not a second-client permit", VerifyEmbeddedQaSecondClientBlockProjection);
            Test("The verified QA owner overlay reports but never widens the one-peer boundary", VerifyEmbeddedQaSecondClientStatusBoundary);
            Console.WriteLine("Private QA second-client prerequisite: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-qa-guest-membership-only"))
        {
            RunEmbeddedQaGuestMembershipTests();
            Console.WriteLine("Embedded QA guest membership: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-qa-guest-mapping-only"))
        {
            RunEmbeddedQaGuestMappingTests();
            Console.WriteLine("Embedded QA pending guest map: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-qa-guest-stock-join-only"))
        {
            RunEmbeddedQaGuestStockJoinTests();
            Console.WriteLine("Embedded QA stock guest join: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-qa-guest-plan-only"))
        {
            RunEmbeddedQaGuestPlanTests();
            Console.WriteLine("Embedded QA guest plan: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-qa-guest-proof-only"))
        {
            Test("Private B guest slot proof stays out of release and cannot join or read a key", VerifyEmbeddedGuestSlotProofBoundary);
            Test("Private B follows the held paired profile; ordinary builds have no proof source", VerifyEmbeddedGuestSlotProofFromHeldProfile);
            Test("Cold B public inspection is explicit, private and separate from cached handoff proof", VerifyEmbeddedQaGuestPublicProfileBoundary);
            Test("Cold B can inspect its exact existing primary without opening a session or creating a key", VerifyEmbeddedQaGuestPublicProfileFixture);
            Test("Private B preparation is click-only and cannot provide a signing key to stock Connect", VerifyEmbeddedQaGuestPreparedBoundary);
            Test("Exact prepared B identity is passive and retires when its scope, slot or attempt changes", VerifyEmbeddedQaGuestPreparedFixture);
            Console.WriteLine("Embedded QA guest slot proof: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-host-status-only"))
        {
            Test("Embedded status projects exact lifecycle and owner evidence", VerifyEmbeddedHostStatusProjection);
            Test("Private Embedded status is delivered by a read-only panel hook", VerifyPrivateEmbeddedStatusReadOnlyWiring);
            Test("The verified private owner, not a guest or admin role, selects the Embedded status", VerifyEmbeddedStatusQaAudience);
            Console.WriteLine("Embedded host status: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--m8-bookmark-route-only"))
        {
            Test("M8 ships no Classic transport, version or redirect", VerifyM8ClassicTransportRemoved);
            Test("M8 the bubble leader resends change-only boat state after moving a boat", VerifyMovedBoatResend);
            Test("M8 saved servers reach only the WorldServer UDP dial boundary", VerifyM8BookmarkUdpBoundary);
            Test("M8 saved-row clicks preserve the endpoint and refuse retired routes", VerifyM8BookmarkClicksWithoutTransport);
            Test("M8 distinguishes dead legacy metadata, a reachable fallback and the exact UDP key", VerifyM8BookmarkGuardNegativeControls);
            Console.WriteLine("M8 bookmark route: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-owner-final-character-only"))
        {
            Test("Embedded final character capture and native stamps", VerifyEmbeddedOwnerFinalCharacter);
            Console.WriteLine("Embedded final character: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--m6-relay-adapter-only"))
        {
            EmbeddedRelayAdapterTests.Run(Test);
            EmbeddedRelayLifetimeTests.Run(Test);
            EmbeddedRelayIntegrationTests.Run(Test, WithRuntimeAssembly);
            Console.WriteLine("M6 fake relay: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--worldserver-report-only"))
        {
            Test("Co-op report and water dump use only the correct WorldServer link and current bubble", VerifyWorldServerReport);
            Test("Two same-role water exports at the same time never replace each other", VerifyWaterReportsDoNotReplaceEachOther);
            Console.WriteLine("WorldServer reports: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--m9-client-telemetry-only"))
        {
            M9ClientTelemetryTests.Run(Test);
            Console.WriteLine("M9 client telemetry: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--m4-owner-controls-only"))
        {
            M4OwnerControlsTests.Run(Test);
            VirtualCrewProfileFileTests.Run(Test);
            Console.WriteLine("M4 owner controls: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-manifest-witness-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sw-manifest-witness-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Test("Inert QA artifact and ordinary mod catalog comparisons", () => VerifyEmbeddedManifestWitness(root));
            Console.WriteLine("Embedded manifest witness: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-owner-attempt-only"))
        {
            Test("Shared Embedded owner deadline, exact attempts and once-only retirement", VerifyEmbeddedOwnerAttempt);
            Test("Ordinary owner selection, real start wiring and exact slot lease", VerifyStandardEmbeddedOwnerStart);
            Test("Explicit Embedded New creates once in a proven empty active slot", VerifyExplicitNewEmbeddedOwnerProfile);
            Console.WriteLine("Shared Embedded owner attempt: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-unity-whole-attempt-only"))
        {
            Test("Private Unity whole-attempt expiry, exact ownership and single terminal teardown",
                VerifyEmbeddedUnityWholeAttempt);
            Console.WriteLine("Embedded Unity whole attempt: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-unity-quarantine-loopback-only"))
        {
            Test("Dormant Unity QA quarantine over private IPv4 loopback", VerifyEmbeddedUnityQuarantineLoopback);
            Console.WriteLine("Embedded Unity quarantine: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-unity-owner-cut-only"))
        {
            Test("Dormant Unity owner ordinary offer restriction", VerifyEmbeddedUnityOwnerJoinCut);
            Console.WriteLine("Embedded Unity owner offer: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-private-owner-world-list-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sw-private-world-list-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Test("Private world browser reaches only explicit read and UUID selection", VerifyEmbeddedPrivateOwnerWorldListControls);
                Test("Private world browser lists only bounded stopped owned checkpoints without writes",
                    () => VerifyEmbeddedPrivateOwnerWorldListStorage(root));
            }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("Private owner saved worlds: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-private-owner-actions-only"))
        {
            Test("Private owner buttons follow exact explicit dispatch and refusal", VerifyEmbeddedPrivateOwnerActions);
            Console.WriteLine("Private owner actions: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-private-owned-start-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sw-private-owned-start-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { Test("Private owned New/Continue selection through exact slot and existing start", () => VerifyEmbeddedPrivateOwnedStart(root)); }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("Private owned Embedded start: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--embedded-unity-owner-prep-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sw-owner-key-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { Test("Private Unity owner key refusal and exact candidate retirement", () => VerifyEmbeddedUnityOwnerPreparation(root)); }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("Embedded Unity owner preparation: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--shipyard-native-import-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-shipyard-import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { Test("Shipyard native limits and mixed native migration after checkpoint reopen", () =>
                WithVanillaSaveTypes((plugin, save) => VerifyPortableOwnerCopy(plugin, save, root, rigOnly: true))); }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("Shipyard native import: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--native-owner-dto-only"))
        {
            Test("Portable owner copy: exact build qualification in the selected edition", VerifyNativeCopyQualification);
            string root = Path.Combine(Path.GetTempPath(), "sailwind-owner-dto-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { Test("Native DTO roundtrip, guarded live owner copy and native reimport", () =>
                WithVanillaSaveTypes((plugin, save) => VerifyPortableOwnerCopy(plugin, save, root))); }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("Native owner DTO: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--native-consume-custody-only"))
        {
            Test("Native food ownership and knockdown fences at the exact Sailwind input entry points", VerifyNativeConsumeCustodyInput);
            Console.WriteLine("Runtime native consume custody: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--mission-rework-only"))
        {
            Test("Mission Rework hands staged cargo in through the server", VerifyMissionReworkHandIn);
            Console.WriteLine("Runtime Mission Rework: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--mission-price-reports-only"))
        {
            Test("Shared mission board reports do not depend on private discovery", VerifyMissionPriceReportScope);
            Test("Mission report hooks enclose native and Postal entry points", VerifyMissionPriceReportWiring);
            Test("Mission raw prices preserve native supply, spread and rounding", VerifyMissionRawPriceParity);
            Test("Mission origin canonical stock and board readiness recover without drift", VerifyMissionPriceOriginAndReadiness);
            Test("Remote Postal board waits for simulator market readiness", VerifyDeferredPostalBoardReadiness);
            RunPostalKemyReleaseTests();
            Console.WriteLine("Runtime mission reports: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--prepared-mission-history-only"))
        {
            Test("Dedicated mission board, cold item registry and guarded journal wiring", VerifyMissionClientReview);
            Test("Prepared freight day details survive midnight and a clock rewind without blocking history", VerifyPreparedMissionDays);
            Console.WriteLine("Runtime prepared mission history: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--sailwind-build-profile-only"))
        {
            Test("Native cart profiles are cached and abort failed payments", VerifyNativeSailwindBuildUsage);
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--native-settings-compat-only"))
        {
            string game = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_COMPAT_GAME");
            bool? instant = args.Contains("--legacy-settings") ? false :
                args.Contains("--hotfix-settings") ? true : (bool?)null;
            Test("native settings snapshot and world menu instant call sites", () =>
                VerifyNativeSettingsMenuMetadata(string.IsNullOrEmpty(game) ? GameAssemblyPath() : game, instant));
            Test("native settings swap and fail-safe pause controls", VerifyNativeSettingsPageToggle);
            Test("startup notice reports the real fault for compatible patch families", VerifyStartupTextForNativePatchFamily);
            Console.WriteLine("Runtime native settings: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--belt-water-tool-animation-only"))
        {
            SailwindCoop.RuntimeSmoke.BeltWaterToolAnimationTests.Run(Test, Assert);
            Console.WriteLine("Belt and water tools: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--avatar-animation-only"))
        {
            SailwindCoop.RuntimeSmoke.AvatarAnimationTests.Run(Test, Assert);
            Console.WriteLine("Avatar animations: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--native-title-menu-only"))
        {
            RunNativeTitleMenuTests();
            Console.WriteLine("Runtime native title menu: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--better-fishing-prefab-only"))
        {
            RunBetterFishingPrefabAliasTests();
            Console.WriteLine("Runtime Better Fishing aliases: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--instrument-authority-only"))
        {
            RunInstrumentAuthorityTests();
            Console.WriteLine("Runtime instrument authority: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--mission-reward-only"))
        {
            Test("a delivery reward goes to the server and comes back as a projection", VerifyMissionRewardRoute);
            Test("Money hand confirmation uses the repainted terms and matching generation", VerifyExactMoneyOfferUi);
            Console.WriteLine("Runtime mission rewards and hand offers: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--legacy-boat-cargo-only"))
        {
            RunLegacyBoatCargoTests();
            Console.WriteLine("Legacy boat cargo: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--dedicated-caulk-only"))
        {
            Test("Both native controls use the authorized Dedicated caulk action", VerifyDedicatedCaulkNativeEntries);
            Console.WriteLine("Dedicated caulk runtime: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--scrambled-map-files-only"))
        {
            RunScrambledMapFiles();
            Console.WriteLine("Scrambled map files: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Contains("--native-rental-only"))
        {
            Test("Economy Overhaul rentals run in solo and are refused in a server world", VerifyNativeRentalGuards);
            Console.WriteLine("Native rental guards: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Length >= 2)
        {
            if (args[0] == "before")
            {
                AtomicSaveFile.Write(args[1], s => { s.WriteByte(99); s.Flush(); Environment.Exit(23); });
                return 23;
            }
            if (args[0] == "after")
            {
                Write(args[1], "after");
                return 23;
            }
            if (args[0] == VanillaSlotWriterChild)
                return RunVanillaSlotWriterChild(args[1]);
            if (args[0] == NativeSlotOpenPublishChild)
                return RunNativeSlotOpenPublishChild(args[1]);
            if (args[0].StartsWith("coop-init-", StringComparison.Ordinal))
            {
                RunLocalInstanceInitChildStage(args[0], args[1]);
                return 23;
            }
        }
        string dir = Path.Combine(Path.GetTempPath(), "sailwind-runtime-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "profile.dat");
        try
        {
            if (args.Contains("--self-update-only"))
            {
                RunSelfUpdateTests(dir);
                RunManagedModTests(dir);
                Console.WriteLine("Runtime updater: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed > 0 ? 0 : 1;
            }
            if (args.Contains("--hosted-slot-only"))
            {
                RunHostedSlotWriteBackTests(dir);
                Console.WriteLine("Runtime hosted slot: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed > 0 ? 0 : 1;
            }
            if (args.Contains("--host-this-game-only"))
            {
                RunHostThisGameTests(dir);
                Test("HostThisGame TestHostThisGamePrefabRequirements", () => TestHostThisGamePrefabRequirements(dir));
                Console.WriteLine("Runtime HostThisGame: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed > 0 ? 0 : 1;
            }
            if (args.Contains("--m7-shelf-body-contract-only"))
            {
                Test("M7 dormant compass matches genuine 1.0.5 metadata but not a different shelf", VerifyM7NativeShelfMetadata);
                Test("M7 only observes the current native body; stale and absent scope stay closed", VerifyM7NativeShelfObservationFence);
                Test("Legacy scoped shelf quote and status recovery remain unchanged", () => VerifyNativeShelfCheckoutClient(dir));
                Console.WriteLine("M7 local shelf body contract: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--anchor-compat-only"))
            {
                RunAnchorCompatibilityTests(args);
                Console.WriteLine("Runtime anchor compatibility: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--atomic-intent-only"))
            {
                RunAtomicCheckoutTests(dir);
                Console.WriteLine("Atomic checkout: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--cargo-freeze-only"))
            {
                RunScopedCargoFreezeTests();
                Console.WriteLine("Runtime scoped cargo freeze: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--authoritative-cargo-only"))
            {
                RunAuthoritativeCargoTests(dir);
                Console.WriteLine("Runtime authoritative cargo: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--consumables-only"))
            {
                RunConsumableBridgeTests();
                Console.WriteLine("Runtime consumables: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--m2-forage-only"))
            {
                Test("Forage preserves local authoring and accepts only the current WorldServer cooldown", VerifyM2ForageRoute);
                Test("Native forage export restores authoritative cooldowns without a local scene", () => VerifyForageNativeExport(dir));
                Console.WriteLine("M2 forage: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--worldserver-sleep-only"))
            {
                Test("WorldServer sleep acknowledgement, personal alarm and genuine Solo sleep", TestWorldServerSleepAndPause);
                RunSleepPhysicsTests();
                Console.WriteLine("WorldServer sleep: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--m2-charts-only"))
            {
                Test("Chart and environment bind the real session route without a Classic carrier", VerifyM2ChartEnvironmentRoute);
                Test("Installed chart data is saved per map prefab and previews are separate", VerifyNativeChartSaveContract);
                Console.WriteLine("M2 charts: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--m2-boat-activity-only"))
            {
                Test("Distant boat activity uses the current WorldServer pose route", VerifyM2BoatAuthorityRoute);
                Console.WriteLine("M2 boat activity: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--worldserver-dice-only"))
            {
                Test("M2 auxiliary projections use session dependencies without a Classic transport", VerifyM2AuxiliarySessionInputs);
                Test("Dice tables apply only the current WorldServer's canonical projection", VerifyWorldServerDiceClient);
                DiceTests.Run(Test);
                Console.WriteLine("WorldServer dice client: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--m2-player-pose-only"))
            {
                Test("Player pose uses the shared clock, admitted WorldServer and current bubble", VerifyM2VesselPlayerDependencies);
                PlayerPlaybackTests.Run(Test, Assert);
                Console.WriteLine("M2 player pose: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed > 0 ? 0 : 1;
            }
            if (args.Contains("--m2-npc-boats-only"))
            {
                Test("NPC boats use the WorldServer baseline and the composed clock", VerifyWorldServerNpcClock);
                Test("Native NPC horizon and kinematics follow the published WorldServer", VerifyM2NpcHorizonRoute);
                Test("Ocean phases use only the assigned, current WorldServer link", VerifyM2WavePhasePublisher);
                Console.WriteLine("M2 NPC boats: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--furstmate-only"))
            {
                Test("FurstMate keeps the negotiated WorldServer route and leaves Solo's load untouched", VerifyM2CompatSessionClock);
                Test("FurstMate retains unresolved purchases across conflicting legacy world frames", VerifyFurstMatePurchaseWorldConflict);
                Console.WriteLine("FurstMate: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--fast-reconnect-only"))
            {
                FastReconnectTests.Run(Test, FindRepoRoot, ResolveGameRootDir, WithRuntimeAssembly);
                Console.WriteLine("Fast reconnect: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--vanilla-berth-only"))
            {
                RecoveryHandReleaseTests.Run(Test);
                VanillaBerthResetTests.Run(Test);
                RunJoinRefreshClientTests();
                Console.WriteLine("Vanilla berth reset: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed > 0 ? 0 : 1;
            }
            if (args.Contains("--m2-world-interactions-only"))
            {
                Test("World interactions retain current door routes and fail closed for detached decks", VerifyM2WorldInteractions);
                Console.WriteLine("M2 world interactions: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--dedicated-parity-only"))
            {
                RunDedicatedParityTests(dir);
                ItemReliabilityTests.Run(Test);
                Console.WriteLine("Runtime dedicated parity: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            Test("Native save open pins the selected version without holding the writer lease", () => VerifyNativeWorldReadEntry(dir));
            if (args.Contains("--native-world-open-only"))
            {
                Console.WriteLine("Runtime native world open: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }

            Test("Save slots rotate only a plausible previous save and retain the last backup", () => VerifySlotAudit(dir));
            Test("Prepared vanilla exports retire only the right cargo overlay, even for identical bytes", () => VerifyPreparedCargoOverlayRetirement(dir));
            Test("Native save writers coordinate between two processes without blocking other slots", () => VerifyVanillaSlotWriterProtocol(dir));
            Test("Crest fallback phase matches the direct solution", AuditCrestFallback);
            Test("World timing uses the explicit session clock", TestWorldTimingUsesSessionClock);
            Test("Crest prewarm projects both clock directions across origin changes", TestCrestClockProjection);
            Test("Crest expired projection reacquires ordinary phases along bounded arcs", TestCrestLegacyReacquisition);
            Test("Crest wave clock separation IL audit and unified follower replay across offsets and shifts", TestUnifiedCrestWaveReplay);
            Test("Near group playback clock shares one R across active boats and excludes stalled streams", TestNearGroupPlaybackClock);
            Test("Same-route Crest leadership refresh preserves publication sequence", TestCrestSameRoutePublication);
            Test(nameof(TestLateWaveBaseInWindow), TestLateWaveBaseInWindow);
            Test(nameof(TestAcceptedWaveInertiaFallback), TestAcceptedWaveInertiaFallback);
            Test(nameof(TestWaveClockPromotionWithoutOcean), TestWaveClockPromotionWithoutOcean);
            Test("Recreated ocean requires qualification before replay", TestCrestRecreatedRenderer);
            Test("Live merge checks differences in wave shape, not just clock", TestCrestLiveMergeSurface);
            Test(nameof(TestMergeToleranceAndSpectrumSeed), TestMergeToleranceAndSpectrumSeed);
            Test(nameof(TestFailedLegacyBaseRetry), TestFailedLegacyBaseRetry);
            Test("Interrupted Crest merge preserves displayed surface awaiting a third route", TestCrestInterruptedMerge);
            Test("Extended prewarm is negotiated only where consumed", TestCrestExtendedPrewarmNegotiation);
            if (args.Contains("--crest-clock-only"))
            {
                Console.WriteLine("Runtime Crest clocks: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            Test("Refit adoption commits only after native installation", AuditRefitAdoption);
            RunAnchorCompatibilityTests(Array.Empty<string>());
            BoatMaterialLifecycleTests.Run(Test);
            HooksHangMoreAliasTests.Run(Test);
            RunPendingModTransactionAuditTests();
            RunModDataCallbackAuditTests();
            if (args.Contains("--audit-only"))
            {
                // The normal suite runs this through VoiceChatTests.Run.
                Test("Voice buffer clear watermark across wrap", () => SailwindCoop.RuntimeSmoke.VoiceChatTests.TestAuditClearWatermark(Assert));
                Console.WriteLine("Runtime audit: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            RunDedicatedParityTests(dir);
            Test("Native cart profiles are cached and abort failed payments", VerifyNativeSailwindBuildUsage);
            Test("a delivery reward goes to the server and comes back as a projection", VerifyMissionRewardRoute);
            Test("Money hand confirmation uses the repainted terms and matching generation", VerifyExactMoneyOfferUi);
            Test("world pause keeps the clock held until the last reason clears", () => {
                var clock = new WorldPauseClock();
                float scale = 4f;
                bool autoSync = true;
                clock.SetReasons(WorldPauseReason.Manual, ref scale, ref autoSync);
                Assert(scale == 0f && !autoSync, "manual pause did not stop the simulation");
                Assert(!clock.SetReasons(WorldPauseReason.Manual, ref scale, ref autoSync) && clock.Revision == 1,
                    "duplicate pause changed the revision");
                clock.SetReasons(WorldPauseReason.Manual | WorldPauseReason.Loading | WorldPauseReason.Settling,
                    ref scale, ref autoSync);
                clock.SetReasons(WorldPauseReason.Loading | WorldPauseReason.Settling, ref scale, ref autoSync);
                Assert(scale == 0f && !autoSync, "resuming manually cleared a technical pause");
                clock.SetReasons(WorldPauseReason.Settling, ref scale, ref autoSync);
                Assert(scale == 0f && !autoSync, "completing a join cleared the teleport settle");
                clock.SetReasons(WorldPauseReason.None, ref scale, ref autoSync);
                Assert(scale == 4f && autoSync, "the original sleep rate or physics settings were lost");
            });
            Test("world pause restores the normal rate when shared sleep ends under it", () => {
                var clock = new WorldPauseClock();
                float scale = 4f;
                bool autoSync = false;
                clock.SetReasons(WorldPauseReason.Loading, ref scale, ref autoSync);
                clock.SetReasons(WorldPauseReason.Manual | WorldPauseReason.Loading, ref scale, ref autoSync);
                clock.SetResumeScale(1f);
                clock.SetReasons(WorldPauseReason.Manual, ref scale, ref autoSync);
                Assert(scale == 0f, "finishing a load undid the manual pause");
                clock.SetReasons(WorldPauseReason.None, ref scale, ref autoSync);
                Assert(scale == 1f && !autoSync, "sleep rate or existing transform mode was restored incorrectly");
            });
            Test("dedicated sleep accepts late beds and guards only initial player input", () => {
                Assert(!SharedSleepTiming.ShouldJoinWarp(true, false, false, false), "AFK spectator fell asleep");
                Assert(SharedSleepTiming.ShouldJoinWarp(true, true, false, false), "missed late bed during warp");
                Assert(!SharedSleepTiming.ShouldJoinWarp(true, true, true, false), "restarted sleep every frame");
                Assert(!SharedSleepTiming.ShouldJoinWarp(true, true, false, true), "interrupted recovery");
                Assert(!SharedSleepTiming.ShouldJoinWarp(false, true, false, false), "forced sleep without warp");
                Assert(SharedSleepTiming.BlockBedInput(true, true, false, 2.99f), "input escaped the fade");
                Assert(!SharedSleepTiming.BlockBedInput(true, true, false, 3f), "input blocked after fade");
                Assert(!SharedSleepTiming.BlockBedInput(true, true, true, 1f), "recovery input blocked");
                Assert(!SharedSleepTiming.BlockBedInput(false, true, false, 1f), "P2P personal input blocked");
            });
            Test("shared sleep caps physics catch-up without stretching the regular step", () => {
                const float step = 0.02222f;
                Assert(SharedSleepTiming.FrameBudget(step, 0.3333f) == step * 8f, "too many fixed steps per frame");
                Assert(SharedSleepTiming.FrameBudget(step, 0.1f) == 0.1f, "raised an existing stricter cap");
            });
            Test("sleep snapshots advertise the simulated rate during capped frames", () => {
                Assert(Math.Abs(SharedSleepTiming.EffectiveScale(4f, 0.3f, 0.1f) - 3f) < 0.0001f,
                    "guest used the requested rate instead of the measured rate");
                Assert(SharedSleepTiming.EffectiveScale(0f, 0.3f, 0.1f) == 0f, "pause did not advertise zero");
                Assert(SharedSleepTiming.EffectiveScale(4f, 0f, 0.1f) == 4f, "resume looked like a pause");
            });
            Test("a shared sleep can pass three minutes while host snapshots still arrive", () => {
                var timing = new SharedSleepTiming();
                timing.Reset();
                timing.ObserveHostClock(0f, 18f);
                for (int elapsed = 1; elapsed <= 190; elapsed++)
                {
                    timing.Advance(1f, false);
                    Assert(!timing.ObserveHostClock(1f, 18f + elapsed * 0.024f), "a moving host clock timed out");
                    Assert(!timing.LostHostClock(0.25f), "client left an advancing sleep");
                }
                Assert(timing.Hours > 4.5f, "the sleep could not complete its simulated hours");
                Assert(timing.LostHostClock(180f), "lost snapshots did not release the client");
            });
            Test("shared sleep measures world time through midnight and tolerates an owned pause", () => {
                var timing = new SharedSleepTiming();
                timing.Reset();
                timing.Advance(3f, false);
                timing.Advance(200f, true);
                Assert(timing.Age == 3f, "an owned pause ate into the blackout limit");
                Assert(!timing.ObserveHostClock(0f, 23.75f), "initial sample stalled");
                Assert(!timing.ObserveHostClock(1f, 0.25f) && timing.Hours == 0.5f, "midnight lost sleep progress");
                Assert(!timing.ObserveHostClock(14f, 0.25f), "recovered too early");
                Assert(!timing.ObserveHostClock(1f, 0.5f) && timing.Hours == 0.75f, "progress did not clear the stall");
            });
            Test("an unscaled host snapshot timeout can end a paused shared sleep", () => {
                var timing = new SharedSleepTiming();
                timing.Reset();
                timing.Advance(179f, true);
                Assert(!timing.LostHostClock(float.PositiveInfinity), "gave no time for the first snapshot");
                timing.Advance(1f, true);
                Assert(timing.Age == 0f, "advanced the sleep during a pause");
                Assert(!timing.LostHostClock(0.25f), "a live paused host timed out");
                Assert(timing.LostHostClock(180f), "an old pause prevented the client from waking");
                timing.Reset();
                Assert(!timing.LostHostClock(180f), "the timeout leaked into a new phase");
            });
            Test("wake input becomes available during a paused blackout", () => {
                var timing = new SharedSleepTiming();
                timing.Reset();
                timing.Advance(1f, false);
                timing.Advance(1f, true);
                Assert(!timing.WakeDelayElapsed, "wake input was enabled during the initial fade");
                timing.Advance(1f, true);
                Assert(timing.WakeDelayElapsed && timing.Age == 1f, "pause blocked wake input or advanced the world timer");
                timing.Reset();
                Assert(!timing.WakeDelayElapsed, "wake input carried over into a new phase");
            });
            Test("shared sleep detects a stalled host clock even with no scaled delta", () => {
                var timing = new SharedSleepTiming();
                timing.Reset();
                timing.ObserveHostClock(0f, 12f);
                Assert(!timing.ObserveHostClock(5f, 12f), "a five-second hitch ended sleep");
                Assert(timing.ObserveHostClock(10f, float.NaN) && timing.Hours == 0f, "a stopped clock kept sleep alive");
                timing.Reset();
                Assert(!timing.ObserveHostClock(1f, 12f) && timing.Hours == 0f, "stall leaked into the next sleep");
            });
            Test("early trade sale retains the original author and suppresses a second consume when the spawn arrives", () => {
                var items = new ItemAuthoring<object>();
                var item = new object();
                var author = Guid.NewGuid();
                items.Add(18, item, 82, author);
                Assert(items.MarkSoldBeforeBind(item, 82, true, out var saleAuthor) && saleAuthor == author, "sale lost author identity");
                Assert(!items.TakeSoldBeforeBind(5, 3, 18, 82, 402, out _), "other actor matched the sale");
                Assert(items.TakeSoldBeforeBind(3, 3, 18, 82, 402, out bool durable) && durable,
                    "spawn receipt would issue a second deletion");
            });
            Test("trade sale outbox and outcome use the same world and survive profile reload", () => {
                var world = Guid.NewGuid();
                var other = Guid.NewGuid();
                var author = Guid.NewGuid();
                var operation = Guid.NewGuid();
                var profile = new Dictionary<string, string>();
                var host = new Dictionary<string, string>();
                var journal = new TradeSaleJournal();
                journal.Pending.Add(operation, new TradeSaleJournal.Sale { World = world, Author = author, Prefab = 82, WalletTrade = true });
                journal.SaveProfile(profile);
                journal.LoadProfile(profile);
                var sale = journal.Pending[operation];
                Assert(!sale.WalletTrade, "dispatch-only wallet flag must not survive profile reload");
                Assert(sale.World == world && sale.Author == author && sale.Prefab == 82 && sale.Instance == 0,
                    "an early sale did not survive reconnect");
                TradeSaleJournal.RecordAuthor(host, world, author, 609);
                Assert(TradeSaleJournal.FindAuthor(host, sale.World, sale.Author) == 609, "host lost the exact authored cargo");
                Assert(TradeSaleJournal.FindAuthor(host, other, sale.Author) == 0, "author crossed worlds");
                TradeSaleJournal.RecordAuthor(host, world, author, -1);
                TradeSaleJournal.Complete(host, world, operation);
                var reloadedHost = new Dictionary<string, string>(host);
                Assert(TradeSaleJournal.IsComplete(reloadedHost, world, operation) &&
                    TradeSaleJournal.FindAuthor(reloadedHost, world, author) == -1, "lost reply would repeat the sale");
                Assert(!TradeSaleJournal.IsComplete(reloadedHost, other, operation), "receipt crossed worlds");
            });
            Test("dog purchase profile and host result survive reconnect and stay scoped to their world", () => {
                var world = Guid.NewGuid();
                var otherWorld = Guid.NewGuid();
                var purchase = Guid.NewGuid();
                var profile = new Dictionary<string, string>();
                var host = new Dictionary<string, string>();
                var journal = new DogPurchaseJournal();
                journal.Pending.Add(world, new DogPurchaseJournal.Charge { Purchase = purchase, Currency = new[] { -3, 40 } });
                journal.SaveProfile(profile);
                DogPurchaseJournal.RecordResult(host, world, purchase, true, "bought");
                DogPurchaseJournal.RecordResult(host, world, Guid.NewGuid(), false, "did not reach host");

                var reconnect = new DogPurchaseJournal();
                reconnect.LoadProfile(profile);
                var resumed = reconnect.Pending[world];
                Assert(resumed.Purchase == purchase && resumed.Currency.SequenceEqual(new[] { -3, 40 }), "charged currency was lost");
                Assert(!reconnect.Pending.ContainsKey(otherWorld), "an unrelated world would settle escrow");
                var reloadedHost = new Dictionary<string, string>(host);
                Assert(DogPurchaseJournal.GetResult(reloadedHost, world, resumed.Purchase) == "1bought", "accepted purchase was lost");
                Assert(DogPurchaseJournal.GetResult(reloadedHost, otherWorld, resumed.Purchase) == null, "receipt crossed worlds");
                reconnect.Pending.Remove(world);
                var settledProfile = new Dictionary<string, string>();
                reconnect.SaveProfile(settledProfile);
                journal.LoadProfile(settledProfile);
                Assert(journal.Pending.Count == 0, "settled purchase would be restored");
            });
            Test("sail repair preserves clipped changes and separates concurrent snapshots from acknowledgements", () => {
                var repair = new SailRepairQueue(new float[6]);
                float[] Damage(float amount) => new[] { amount, 0f, 0f, 0f, 0f, 0f };
                repair.UpdateAuthority(Damage(0.8f), false);
                repair.MarkDisplayed(repair.Preview());
                repair.Observe(Damage(0.6f));
                repair.UpdateAuthority(Damage(0.05f), false);
                var clipped = repair.Preview();
                Assert(clipped[0] == 0f, "preview should be clipped");
                repair.MarkDisplayed(clipped);
                repair.Observe(clipped);
                Assert(repair.TrySend(true, out var delta, out _) && Math.Abs(delta[0] + 0.2f) < 0.0001f, "clipping lost paid repair");
                repair.UpdateAuthority(Damage(0.5f), false);
                Assert(Math.Abs(repair.Preview()[0] - 0.3f) < 0.0001f, "snapshot erased in-flight repair");
                repair.MarkDisplayed(repair.Preview());
                repair.Observe(Damage(0.2f));
                Assert(!repair.TrySend(true, out _, out _), "repair overtook unacknowledged request");
                repair.UpdateAuthority(Damage(0.3f), true);
                Assert(Math.Abs(repair.Preview()[0] - 0.2f) < 0.0001f, "acknowledgement reapplied or discarded repair");
                Assert(repair.TrySend(true, out delta, out _) && Math.Abs(delta[0] + 0.1f) < 0.0001f, "next repair was lost");

                repair.Mend(Damage(0f));
                Assert(repair.Preview()[0] == 0f && !repair.TrySend(false, out _, out _), "mend overtook preceding repair");
                repair.UpdateAuthority(Damage(0.25f), true);
                Assert(repair.Preview()[0] == 0f && repair.TrySend(false, out _, out bool mend) && mend, "mend lost after the previous ack");
                repair.UpdateAuthority(Damage(0f), true);
                Assert(!repair.TrySend(false, out _, out _), "mend repeated after acknowledgement");
            });
            Test("sail repair timeout clears non-idempotent deltas, lets mend supersede, and retries mend", () => {
                var repair = new SailRepairQueue(new float[6]);
                float[] Damage(float amount) => new[] { amount, 0f, 0f, 0f, 0f, 0f };
                float timeout = SailRepairQueue.RetryTimeoutSeconds;

                // (a) A timed-out non-mend delta is cleared rather than re-sent.
                repair.UpdateAuthority(Damage(0.8f), false);
                repair.MarkDisplayed(repair.Preview());
                repair.Observe(Damage(0.6f));
                Assert(repair.TrySend(true, 10f, out var delta, out bool mend) && !mend && Math.Abs(delta[0] + 0.2f) < 0.0001f, "initial delta send");
                Assert(!repair.TrySend(false, 10f + timeout - 0.5f, out _, out _), "delta expired early");
                Assert(Math.Abs(repair.Preview()[0] - 0.6f) < 0.0001f, "in-flight delta preview lost before timeout");
                Assert(!repair.TrySend(false, 10f + timeout, out _, out _), "timed-out non-mend delta must not be re-sent");
                Assert(Math.Abs(repair.Preview()[0] - 0.8f) < 0.0001f, "timed-out non-mend delta was not cleared");
                repair.MarkDisplayed(repair.Preview());
                repair.Observe(Damage(0.7f));
                Assert(repair.TrySend(true, 11f + timeout, out delta, out mend) && !mend && Math.Abs(delta[0] + 0.1f) < 0.0001f, "queue stayed blocked after timeout");

                // (b) A queued Mend supersedes a timed-out in-flight delta.
                repair.Mend(Damage(0f));
                Assert(!repair.TrySend(false, 11f + 2f * timeout - 0.5f, out _, out _), "mend overtook non-timed-out delta");
                Assert(repair.TrySend(false, 11f + 2f * timeout, out _, out mend) && mend, "queued mend did not supersede timed-out delta");
                Assert(repair.Preview()[0] == 0f, "mend preview");

                // (c) A timed-out Mend retries (idempotent) without duplicating preview state.
                Assert(!repair.TrySend(false, 11f + 3f * timeout - 0.5f, out _, out _), "mend retried early");
                Assert(repair.TrySend(false, 11f + 3f * timeout, out _, out mend) && mend, "timed-out mend did not retry");
                Assert(repair.Preview()[0] == 0f, "mend retry altered preview");
                repair.UpdateAuthority(Damage(0f), true);
                Assert(!repair.TrySend(false, 11f + 5f * timeout, out _, out _), "acked mend still retried");
            });
            Test("LAN join input normalizes optional address and rejects malformed endpoints", () => {
                JoinTarget target;
                Assert(JoinPreferences.TryParseLan("  ", "7777", "  Sailor ", out target), "empty address should use localhost");
                Assert(target.Address == "127.0.0.1" && target.Port == 7777 && target.PlayerName == "Sailor", "LAN endpoint normalization");
                foreach (string port in new[] { "", "0", "65536", "7x" })
                    Assert(!JoinPreferences.TryParseLan("192.168.1.4", port, "Player", out target), "accepted port " + port);
                Assert(!JoinPreferences.TryParseLan("host name", "7777", "Player", out target), "accepted malformed address");
                Assert(JoinPreferences.TryParseLan("192.168.1.4:7788", "7777", "Player", out target) && target.Port == 7788, "embedded LAN port rejected");
                Assert(JoinPreferences.TryParseLan("[::1]:7788", "7777", "Player", out target) && target.Port == 7788 && target.Address == "::1", "bracketed IPv6 rejected");
                Assert(target.Label == "[::1]:7788", "IPv6 label " + target.Label);
                Assert(JoinPreferences.TryParseLan("::1", "7777", "Player", out target) && target.Address == "::1" && target.Port == 7777, "bare IPv6 rejected");
                Assert(JoinPreferences.TryParseLan(" 192.168.1.4 ", "65535", "Player", out target) &&
                    target.Address == "192.168.1.4", "trimmed address or upper boundary rejected");
                Assert(target.Label == "192.168.1.4:65535", "LAN label " + target.Label);
            });
            Test("LAN join input takes host names and refuses shorthand numbers", () => {
                JoinTarget target;
                Assert(JoinPreferences.TryParseLan("localhost", "7777", "Player", out target) && target.Address == "localhost", "localhost rejected");
                Assert(JoinPreferences.TryParseLan("my-host.example.org:7788", "7777", "Player", out target) &&
                    target.Address == "my-host.example.org" && target.Port == 7788, "host name with a port rejected");
                // IPAddress.TryParse reads these as 0.0.0.1 and 192.168.0.1.
                foreach (string typo in new[] { "1", "192.168.1", "192.168.1.", "1.2.3.4.5", "256.1.1.1", "-host", "host:", ":7777" })
                    Assert(!JoinPreferences.TryParseLan(typo, "7777", "Player", out target), "accepted " + typo);
            });
            Test("Steam join input accepts only nonzero 17-digit ids", () => {
                JoinTarget target;
                Assert(JoinPreferences.TryParseSteam(" 76561198000000000 ", "Name", out target) &&
                    target.Transport == JoinTransport.Steam && target.Address == "76561198000000000", "valid Steam id rejected");
                Assert(target.Label == "Steam 76561198000000000", "Steam label without a name: " + target.Label);
                Assert(new JoinTarget(JoinTransport.Steam, target.Address, 0, "Name", "Anna").Label == "Anna", "Steam label with a name");
                foreach (string id in new[] { "", "123", "00000000000000000", "7656119800000000x" })
                    Assert(!JoinPreferences.TryParseSteam(id, "Player", out target), "accepted Steam id " + id);
            });
            Test("universal join accepts UDP endpoints and server invites, never a Steam account as transport", () => {
                JoinTarget t;
                Assert(JoinPreferences.TryParseUniversal("", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "127.0.0.1" && t.Port == 7777 && t.IsDedicated, "blank defaults to local Dedicated");
                Assert(JoinPreferences.TryParseUniversal("this PC", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "127.0.0.1" && t.Port == 7777 && t.IsDedicated, "this PC Dedicated");
                Assert(JoinPreferences.TryParseUniversal("play.sailwind.example", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "play.sailwind.example" && t.Port == 7777 && t.IsDedicated, "DNS default port");
                Assert(JoinPreferences.TryParseUniversal("203.0.113.10:17777", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "203.0.113.10" && t.Port == 17777 && t.IsDedicated, "IP:port dedicated");
                foreach (string retired in new[] {
                    "76561198000000000", "steam:76561198000000000", "steam:76561198000000000:7780",
                    "srv:steam:76561198012345678:7778", "+sailwind_coop_join srv:steam:76561198012345678:7777",
                    "+sailwind_coop_join srv:[steam:76561198012345678]:7777", "srv:76561198012345678:7777"
                })
                    Assert(!JoinPreferences.TryParseUniversal(retired, "7777", "Skipper", out _),
                        "retired Steam relay routed as a server: " + retired);
                Assert(JoinPreferences.TryParseUniversal("srv:play.sailwind.example:7790", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "play.sailwind.example" && t.Port == 7790 && t.IsDedicated, "srv:host:port");
                Assert(JoinPreferences.TryParseUniversal("+sailwind_coop_join srv:203.0.113.5:7777", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "203.0.113.5" && t.Port == 7777 && t.IsDedicated, "invite link dedicated");
                Assert(!JoinPreferences.TryParseUniversal("+sailwind_coop_join 76561198000000000", "7777", "Skipper", out _),
                    "retired peer invite cannot be used as a server endpoint");
                Assert(JoinPreferences.TryParseUniversal("  \"203.0.113.10:17777\"\r\n  ", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.Address == "203.0.113.10" && t.Port == 17777, "quoted CRLF universal");
                Assert(JoinPreferences.TryParseUniversal("+sailwind_coop_join srv:[2001:db8::1]:7777", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.IsDedicated && t.Address == "2001:db8::1" && t.Port == 7777,
                    "Steam invite can carry a UDP IPv6 endpoint");
                Assert(!JoinPreferences.TryParseUniversal("srv:192.168.1:7777", "7777", "Skipper", out _),
                    "srv: malformed 3-octet IPv4 should be rejected");
                Assert(!JoinPreferences.TryParseUniversal("srv:", "7777", "Skipper", out _) &&
                    !JoinPreferences.TryParseUniversal("srv:   ", "7777", "Skipper", out _),
                    "bare srv: prefix should be rejected instead of falling back to 127.0.0.1");
                Assert(JoinPreferences.TryParseUniversal("\"+sailwind_coop_join\" \"srv:203.0.113.5:7777\"", "7777", "Skipper", out t) &&
                    t.Transport == JoinTransport.Lan && t.IsDedicated && t.Address == "203.0.113.5" && t.Port == 7777,
                    "separately quoted invite tokens srv failed");
                Assert(!JoinPreferences.TryParseUniversal("\"+sailwind_coop_join\" \"76561198012345678\"", "7777", "Skipper", out _),
                    "quoted peer invite must also be refused");
            });
            Test("a repeated join request is told from a join to another host", () => {
                var lan = new JoinTarget(JoinTransport.Lan, "Host.Example", 7777, "A");
                Assert(lan.SameHost(new JoinTarget(JoinTransport.Lan, "host.example", 7777, "B")), "same LAN host, other name and case");
                Assert(!lan.SameHost(new JoinTarget(JoinTransport.Lan, "host.example", 7778, "A")), "another port is another host");
                Assert(!lan.SameHost(new JoinTarget(JoinTransport.Steam, "host.example", 7777, "A")), "another transport");
                Assert(!lan.SameHost(null), "no session");
                var steam = new JoinTarget(JoinTransport.Steam, "76561198000000000", 0, "A", "Anna");
                Assert(steam.SameHost(new JoinTarget(JoinTransport.Steam, "76561198000000000", 0, "A")), "same Steam host without a name");
                Assert(!steam.SameHost(new JoinTarget(JoinTransport.Steam, "76561198000000001", 0, "A", "Anna")), "another Steam host with the same name");
            });
            Test("a LAN host shows one address: bound, else a real network, else routed, else the likeliest", () => {
                var none = new string[0];
                var others = new[] { "172.20.48.1", "169.254.7.7", "10.8.0.2", "192.168.112.1" };
                // The maintainer's PC, 2026-10-09: Wi-Fi with a gateway, a sing-box tunnel that owns the
                // default route, and two Hyper-V switches.
                Assert(JoinPreferences.HostAddress("0.0.0.0", new[] { "192.168.0.40" }, "172.18.0.1",
                    new[] { "172.18.0.1", "172.17.112.1", "192.168.112.1" }, 7777) == "192.168.0.40:7777", "a tunnel's end was preferred to the network");
                Assert(JoinPreferences.HostAddress("0.0.0.0", new[] { "10.0.0.5", "192.168.1.4" }, "10.0.0.5", others, 7777) == "192.168.1.4:7777", "two networks: the home range");
                Assert(JoinPreferences.HostAddress(" 10.8.0.2 ", new[] { "192.168.1.4" }, "192.168.1.4", others, 7777) == "10.8.0.2:7777", "a bound interface wins");
                string local = JoinPreferences.HostAddress("127.0.0.1", new[] { "192.168.1.4" }, "192.168.1.4", others, 7777);
                Assert(local == "127.0.0.1:7777 (this PC only)", "loopback bind: " + local);
                Assert(JoinPreferences.EndpointOf(local) == "127.0.0.1:7777", "clipboard text of a labelled row");
                // No adapter looks like a network (gateways unknown to the runtime): the route decides.
                Assert(JoinPreferences.HostAddress("0.0.0.0", none, "10.8.0.2", others, 7777) == "10.8.0.2:7777", "routed address");
                // Neither a network nor a route (a LAN without a gateway): the home range first.
                Assert(JoinPreferences.HostAddress("0.0.0.0", none, "", others, 7777) == "192.168.112.1:7777", "unrouted pick");
                Assert(JoinPreferences.HostAddress("0.0.0.0", null, null, new[] { "169.254.7.7", "172.20.48.1" }, 7777) == "172.20.48.1:7777", "self-assigned address comes last");
                Assert(JoinPreferences.HostAddress("0.0.0.0", none, "", new[] { "172.32.0.1", "8.8.4.4" }, 7777) == "172.32.0.1:7777", "first of equals");
                Assert(JoinPreferences.HostAddress("0.0.0.0", none, "", none, 7777) == "127.0.0.1:7777 (this PC only)", "no adapters");
                // An unreadable setting is no bind.
                Assert(JoinPreferences.HostAddress("garbage", new[] { "192.168.1.4" }, "", others, 7777) == "192.168.1.4:7777", "unparsable ListenIp");
                Assert(JoinPreferences.HostAddress("::", new[] { "192.168.1.4" }, "", others, 7777) == "192.168.1.4:7777", "IPv6 any");
            });
            ItemReliabilityTests.Run(Test);
            Test("knockdown flight requires coherent multi-step motion and rejects boat-riding or snapping resting items", () => {
                // Genuine 6 m/s throw across 2 frames (~0.24 m) arms on step 2.
                var state = default(KnockdownFlight.State);
                float dt = 0.02f;
                Assert(!KnockdownFlight.EvaluateStep(ref state, 0.12f, 0f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, dt, out _, out _, out _),
                    "first step alone must not arm knockdown");
                Assert(KnockdownFlight.EvaluateStep(ref state, 0.12f, 0f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, dt, out float vx, out _, out _) &&
                    Math.Abs(vx - 6f) < 0.01f, "second coherent fast step must arm knockdown");

                // High-FPS single-frame snap of a resting item (0.08 m in 16 ms = 5 m/s) or big teleport (0.5 m) must not arm.
                state = default(KnockdownFlight.State);
                Assert(!KnockdownFlight.EvaluateStep(ref state, 0.08f, 0f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, 0.016f, out _, out _, out _),
                    "single-frame jitter snap must not arm");
                state = default(KnockdownFlight.State);
                Assert(!KnockdownFlight.EvaluateStep(ref state, 0.50f, 0f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, 0.016f, out _, out _, out _),
                    "single-frame teleport snap must not arm");

                // Oscillating back-and-forth snap (e.g. ApplyRemote vs CrateInventory.LateUpdate) must never arm.
                state = default(KnockdownFlight.State);
                for (int i = 0; i < 6; i++)
                {
                    float dx = (i & 1) == 0 ? 0.25f : -0.25f;
                    Assert(!KnockdownFlight.EvaluateStep(ref state, dx, 0f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, dt, out _, out _, out _),
                        "oscillating snap must never arm");
                }

                // World-parented item riding a sailing boat at 8 m/s (zero displacement relative to player's boat) must never arm.
                state = default(KnockdownFlight.State);
                for (int i = 0; i < 5; i++)
                    Assert(!KnockdownFlight.EvaluateStep(ref state, 0.16f, 0f, 0f, true, 0f, 0f, 0f, 0f, 1f, 0f, dt, out _, out _, out _),
                        "world-parented item riding the player's boat must never arm");

                // Item thrown from shore at 10 m/s into a moving boat (fast in both world and boat frame) still arms.
                state = default(KnockdownFlight.State);
                Assert(!KnockdownFlight.EvaluateStep(ref state, 0.20f, 0f, 0f, true, 0.16f, 0f, 0f, 0f, 1f, 0f, dt, out _, out _, out _),
                    "cross-frame throw step 1");
                Assert(KnockdownFlight.EvaluateStep(ref state, 0.20f, 0f, 0f, true, 0.16f, 0f, 0f, 0f, 1f, 0f, dt, out vx, out _, out _) &&
                    Math.Abs(vx - 8f) < 0.01f, "cross-frame throw step 2 must arm with boat-relative impact speed");

                // Stale idle gap + origin shift (500 m over 15 s = 33.3 m/s) must be rejected.
                state = default(KnockdownFlight.State);
                Assert(!KnockdownFlight.EvaluateStep(ref state, 500f, 0f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, 15f, out _, out _, out _),
                    "stale idle step across origin shift must not arm");

                // Pure gravity drop (vertical only) must never arm.
                state = default(KnockdownFlight.State);
                Assert(!KnockdownFlight.EvaluateStep(ref state, 0f, -0.20f, 0f, false, 0f, 0f, 0f, 0f, 1f, 0f, dt, out _, out _, out _),
                    "vertical drop must not arm");
            });
            DiceTests.Run(Test);
            ModSharingTests.Run(Test);
            EmbeddedRelayAdapterTests.Run(Test);
            EmbeddedRelayLifetimeTests.Run(Test);
            EmbeddedRelayIntegrationTests.Run(Test, WithRuntimeAssembly);
            M9ClientTelemetryTests.Run(Test);
            Test("a simulated ship without physics is reported once per freeze", TestFrozenBodyWatch);
            M4OwnerControlsTests.Run(Test);
            VirtualCrewProfileFileTests.Run(Test);
            TunnelTests.Run(Test);
            LanSearchTests.Run(Test);
            Test("a later mod version in the crew is found, an unreadable one is ignored", () => {
                Assert(ModVersions.IsNewer("0.4.4", "0.4.3") && ModVersions.IsNewer("0.10.0", "0.9.9") && ModVersions.IsNewer("1.0.0", "0.99.99"), "newer");
                Assert(!ModVersions.IsNewer("0.4.3", "0.4.3") && !ModVersions.IsNewer("0.4.2", "0.4.3"), "same or older");
                Assert(!ModVersions.IsNewer("0.4.0", "0.4") && !ModVersions.IsNewer("0.4.3.0", "0.4.3") && ModVersions.IsNewer("0.4.1", "0.4"), "missing parts count as zero");
                Assert(!ModVersions.IsNewer("", "0.4.3") && !ModVersions.IsNewer("0.5.0-beta", "0.4.3") && !ModVersions.IsNewer("0.5.0", "dev") && !ModVersions.IsNewer(null, null), "unreadable");
                Assert(ModVersions.NewestAbove("0.4.3", new[] { "0.4.3", "0.4.5", "", "0.4.4", "0.4.5" }) == 1, "newest, first among equals");
                Assert(ModVersions.NewestAbove("0.4.3", new[] { "0.4.3", "0.4.2", "junk" }) == -1 && ModVersions.NewestAbove("0.4.3", null) == -1, "nothing newer");
                string older = ModVersions.ProtocolMismatch(92, 89, "0.4.4"), newer = ModVersions.ProtocolMismatch(89, 92, "");
                Assert(older.StartsWith("your mod is older than the host's 0.4.4 (protocol 89, host 92)") && older.EndsWith("Update the mod to join"), "joining player is behind");
                Assert(newer.StartsWith("the host's mod is older than yours (protocol 92, host 89)") && newer.EndsWith("The host has to update the mod"), "host is behind");
                Assert(ModVersions.Clean("  0.4.3 ") == "0.4.3" && ModVersions.Clean(new string('9', ModVersions.MaxLength + 1)) == "" && ModVersions.Clean(null) == "", "clean");
            });
            Test("game versions parse to one Major.Minor release line and malformed text is refused", () => {
                foreach (string same in new[] { "1.0", "1.0.1", "1.0-beta", "v1.0", "1.0b2", "1.0-rc.1", "1.0.beta", "1.0.1.4", "1.0+build.42", "1.0.202612081125" })
                    Assert(ModVersions.TryParseGameFamily(same, out int major, out int minor) && major == 1 && minor == 0, "1.0 release line: " + same);
                Assert(ModVersions.TryParseGameFamily("0.41.1", out int oldMajor, out int oldMinor) && oldMajor == 0 && oldMinor == 41, "0.x release line");
                Assert(ModVersions.Clean("  0.41.1\n") == "" && ModVersions.Clean("1.0\u202E") == "" &&
                    ModVersions.Clean("0.13\u20280") == "" && ModVersions.Clean("0.13\u20290") == "" &&
                    ModVersions.SanitizeWireToken("1.0-\nfake\r\t\x1b[31m\u202E", 64) == "1.0- fake [31m" &&
                    ModVersions.SanitizeWireToken("1.0\u2028fake\u2029x", 64) == "1.0 fake x" &&
                    ModVersions.SanitizeWireToken("a\uD83D\uDE00", 2) == "a", "wire token sanitization and Clean control rejection");
                foreach (string bad in new[]
                {
                    "", " ", "1", "v1", "1.", "1.0.", "1..0", "1.0..1", "1.0.-beta", ".1.0", "1.99999999999999",
                    "1.0/bad", "dev", "1.0-", "1.0_", "1.0+", "1.0.1-", "1.0--beta", "1.0-a--beta", "1.0b--2",
                    "1.0-a.-b", "1.0-a  b", "1.0-beta.", "1.0-beta/../../", "1.0.beta/../../",
                    "1.0-\nfake", "1.0\0fake", "1.0\u2028fake", "1.0\u2029fake", "1.0.1.2.3"
                })
                {
                    Assert(!ModVersions.TryParseGameFamily(bad, out _, out _), "accepted malformed family: " + bad);
                }
            });
            Test("a mission reward is divided equally and nothing is created or lost", () => {
                foreach (int total in new[] { 0, 1, 3, 4, 100, 101, 999, 12345 })
                    for (int players = 1; players <= 5; players++)
                    {
                        int each = SailwindCoop.Sync.WalletShare.Each(total, players);
                        int host = SailwindCoop.Sync.WalletShare.HostKeeps(total, players);
                        if (host + each * (players - 1) != total) throw new Exception("sum differs: " + total + "/" + players);
                        if (host < each || host - each >= players) throw new Exception("uneven: " + total + "/" + players);
                    }
                if (SailwindCoop.Sync.WalletShare.Each(100, 4) != 25 || SailwindCoop.Sync.WalletShare.HostKeeps(101, 4) != 26)
                    throw new Exception("known values");
            });
            Test("world snapshot gzip round-trips and rejects a wrong length or a broken archive", () => {
                var raw = new byte[300000];
                for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i % 97 < 60 ? 0 : i * 31);
                byte[] packed = SailwindCoop.Sync.SaveCompression.Pack(raw);
                if (packed == null || packed.Length >= raw.Length) throw new Exception("not compressed");
                byte[] back = SailwindCoop.Sync.SaveCompression.Unpack(packed, raw.Length);
                for (int i = 0; i < raw.Length; i++) if (back[i] != raw[i]) throw new Exception("byte " + i + " differs");

                var noise = new byte[4096];
                new Random(5).NextBytes(noise);
                if (SailwindCoop.Sync.SaveCompression.Pack(noise) != null) throw new Exception("incompressible data must be sent as is");
                if (SailwindCoop.Sync.SaveCompression.Pack(new byte[0]) != null) throw new Exception("empty input");

                // The last one is a header that announces far more than the received bytes can hold.
                foreach (int wrong in new[] { raw.Length - 1, raw.Length + 1, 0, 256 * 1024 * 1024 })
                {
                    bool thrown = false;
                    try { SailwindCoop.Sync.SaveCompression.Unpack(packed, wrong); } catch (Exception) { thrown = true; }
                    if (!thrown) throw new Exception("accepted announced length " + wrong);
                }
                var broken = (byte[])packed.Clone();
                for (int i = 20; i < 60; i++) broken[i] ^= 0x5A;
                bool rejected = false;
                try
                {
                    byte[] got = SailwindCoop.Sync.SaveCompression.Unpack(broken, raw.Length);
                    for (int i = 0; i < raw.Length && !rejected; i++) rejected = got[i] != raw[i];
                    if (!rejected) throw new Exception("a broken archive unpacked to the original");
                    rejected = false;   // unpacked to other bytes without an error
                }
                catch (System.IO.InvalidDataException) { rejected = true; }
                if (!rejected) throw new Exception("a broken archive was accepted");
            });
            Test("boat configuration barrier holds future packets and discards old indices", () => {
                var book = new BoatGenerationBook(); var queue = new BoatGenerationQueue<string>();
                queue.Add(1, 2, "boat1 new rope"); queue.Add(2, 1, "boat2 unchanged"); queue.Add(1, 1, "boat1 old rope");
                var ready = queue.TakeReady(book, id => id == 1);
                Assert(ready.SequenceEqual(new[] { "boat2 unchanged" }), "preview blocked another hull");
                Assert(book.Next(1) == 2 && book.Get(2) == 1, "generation changed another hull");
                ready = queue.TakeReady(book, id => false);
                Assert(ready.SequenceEqual(new[] { "boat1 new rope" }), "old index escaped or future packet lost");
                Assert(queue.TakeReady(book, id => false).Count == 0, "packet applied twice");
            });
            Test("boat preview cancellation resumes same-generation requests in order", () => {
                var book = new BoatGenerationBook(); var queue = new BoatGenerationQueue<int>();
                queue.Add(3, 1, 10); queue.Add(3, 1, 11);
                Assert(queue.TakeReady(book, id => true).Count == 0, "request applied to preview");
                Assert(queue.TakeReady(book, id => false).SequenceEqual(new[] { 10, 11 }), "cancel lost causal order");
                queue.Add(3, 2, 12); queue.Clear(); book.Clear();
                Assert(queue.TakeReady(book, id => false).Count == 0 && book.Get(3) == 1, "session retained layout work");
            });
            Test("suspended hull keeps one unreliable snapshot per kind and every reliable packet", () => {
                var book = new BoatGenerationBook(); var queue = new BoatGenerationQueue<string>();
                for (int i = 0; i < 500; i++) queue.Add(6, 1, "control" + i, coalesce: 33);
                queue.Add(6, 1, "event A");
                for (int i = 0; i < 500; i++) queue.Add(6, 1, "anchor" + i, coalesce: 34);
                queue.Add(6, 1, "event B");
                queue.Add(6, 1, "control last", coalesce: 33);
                queue.Add(7, 1, "other hull control", coalesce: 33);
                queue.Add(6, 2, "next configuration control", coalesce: 33);
                Assert(queue.Count == 6, "periodic snapshots accumulated: " + queue.Count);
                Assert(queue.TakeReady(book, id => id == 6).SequenceEqual(new[] { "other hull control" }), "coalescing crossed hulls");
                Assert(queue.TakeReady(book, id => false).SequenceEqual(new[] { "event A", "anchor499", "event B", "control last" }),
                    "reliable packet dropped or snapshot left ahead of a later event");
                Assert(queue.Count == 1, "future configuration snapshot was merged into the current one");
            });
            Test("boat generation wrap orders configurations independently per hull", () => {
                var book = new BoatGenerationBook(); book.Set(4, uint.MaxValue);
                Assert(book.Compare(4, 1) == GenerationOrder.Future, "wrap future");
                Assert(book.Next(4) == 1 && book.Compare(4, uint.MaxValue) == GenerationOrder.Past, "wrap old configuration");
                Assert(book.Compare(5, 1) == GenerationOrder.Current, "unrelated hull inherited revision");
            });
            Test("compound operation deduplicates effects and retains partial result", () => {
                var ledger = new OperationLedger<List<string>>(); List<string> previous;
                var result = new List<string>(); int effects = 0;
                Assert(ledger.TryBegin(10, 7, result, out previous), "first operation rejected");
                ExpectFailure(() => { effects++; result.Add("resource applied"); throw new InvalidOperationException("Unity fault before creation"); });
                Assert(!ledger.TryBegin(10, 7, new List<string>(), out previous), "partial operation could run again");
                Assert(effects == 1 && ReferenceEquals(previous, result) && previous.Count == 1, "actual partial result lost");
                Assert(ledger.TryBegin(11, 7, new List<string>(), out previous), "different client operation collided");
                ledger.Clear();
                Assert(ledger.TryBegin(10, 7, new List<string>(), out previous), "new session reused stale result");
            });
            Test("item revision orders all metadata independently of pose tick", () => {
                var gate = new ItemStateGate(); bool semantic, pose;
                Assert(gate.Receive(9, 500, 0, 0, 10, out semantic, out pose) && semantic && pose, "initial full state rejected");
                Assert(gate.Receive(10, 500, 0, 0, 10, out semantic, out pose) && semantic && pose, "same-tick result rejected");
                Assert(!gate.Receive(9, 900, 0, 0, 10, out semantic, out pose), "old metadata won with newer pose tick");
                Assert(gate.Receive(10, 501, 0, 0, 10, out semantic, out pose) && !semantic && pose, "same-revision pose stopped");
                Assert(!gate.Receive(10, 499, 0, 0, 10, out semantic, out pose), "older pose admitted");
                var wrap = new ItemStateGate();
                Assert(wrap.Receive(uint.MaxValue, 1, 0, 0, 10, out semantic, out pose), "wrap baseline");
                Assert(wrap.Receive(1, 1, 0, 0, 10, out semantic, out pose), "revision wrap rejected");
            });
            Test("unanswered request stops blocking host state after the timeout", () => {
                var clock = ItemStateGate.Clock; long now = 1000; int expired = 0;
                ItemStateGate.Clock = () => now; ItemStateGate.Expired = request => { if (request == 21) expired++; };
                try
                {
                    var gate = new ItemStateGate(); bool semantic, pose;
                    Assert(gate.Receive(1, 100, 0, 0, 10, out semantic, out pose), "baseline rejected");
                    gate.Begin(21);
                    now += ItemStateGate.PendingTimeoutMs - 1;
                    Assert(!gate.Receive(2, 200, 0, 0, 10, out semantic, out pose) && gate.Pending, "pending released before the timeout");
                    now += 1;
                    Assert(gate.Receive(2, 300, 0, 0, 10, out semantic, out pose) && semantic && !gate.Pending, "host state still blocked after the timeout");
                    Assert(expired == 1, "abandoned request not reported exactly once");
                    gate.Begin(22); now += 10;
                    Assert(gate.Receive(3, 400, 10, 22, 10, out semantic, out pose) && !gate.Pending, "acknowledgement inside the window rejected");
                    Assert(expired == 1, "acknowledged request reported as abandoned");
                }
                finally { ItemStateGate.Clock = clock; ItemStateGate.Expired = null; }
            });
            Test("state stream is silent while nothing changes and ends every run reliably", () => {
                var stream = new ChangeStream();
                Assert(stream.Next(false) == StreamSend.Reliable, "first value not delivered reliably");
                for (int i = 0; i < 100; i++) Assert(stream.Next(false) == StreamSend.None, "unchanged value sent");
                Assert(stream.Next(true) == StreamSend.Unreliable && stream.Next(true) == StreamSend.Unreliable, "changing value not streamed");
                Assert(stream.Next(false) == StreamSend.Reliable, "resting value after a run not delivered reliably");
                Assert(stream.Next(false) == StreamSend.None, "resting value repeated");
                stream.Sent(false);
                Assert(stream.Next(false) == StreamSend.Reliable, "out-of-band unreliable send left without a reliable follow-up");
                stream.Sent(true);
                Assert(stream.Next(false) == StreamSend.None, "out-of-band reliable send repeated");
                stream.Reset();
                Assert(stream.Next(false) == StreamSend.Reliable && stream.Next(false) == StreamSend.None, "resync did not send the current value exactly once");
            });
            Test("request ids and revisions survive a one-sided boat context rebuild", () => {
                // A rebuilt context draws from the same session counters, so the other side never sees a smaller number.
                var hostOrder = new ItemRequestOrder(); var clientGate = new ItemStateGate(); bool semantic, pose;
                uint before = SessionCounters.NextRequest();
                Assert(hostOrder.Accept(10, before, false), "first request rejected");
                uint afterRebuild = SessionCounters.NextRequest();
                Assert(hostOrder.Accept(10, afterRebuild, false), "request after a client-side rebuild rejected as stale");
                uint oldRevision = SessionCounters.NextRevision();
                Assert(clientGate.Receive(oldRevision, 100, 0, 0, 10, out semantic, out pose), "state before rebuild rejected");
                uint newRevision = SessionCounters.NextRevision();
                Assert(clientGate.Receive(newRevision, 200, 0, 0, 10, out semantic, out pose) && semantic, "state after a host-side rebuild rejected as stale");
            });
            Test("item latest own request requires matching authenticated acknowledgement", () => {
                var gate = new ItemStateGate(); bool semantic, pose;
                gate.Begin(12); gate.Begin(13);
                Assert(!gate.Receive(2, 500, 10, 12, 10, out semantic, out pose) && gate.Pending, "old ack released newer action");
                Assert(!gate.Receive(2, 500, 11, 13, 10, out semantic, out pose) && gate.Pending, "another player ack released action");
                Assert(!gate.Receive(3, 600, 0, 0, 10, out semantic, out pose), "periodic state rolled back prediction");
                Assert(gate.Receive(2, 500, 10, 13, 10, out semantic, out pose) && !gate.Pending, "final ack lost");
                gate.Begin(14);
                Assert(gate.Receive(2, 500, 10, 14, 10, out semantic, out pose) && !gate.Pending, "no-op result couldn't acknowledge at same revision/tick");
            });
            Test("item request order rejects pre-drop pose without adding owner checks", () => {
                var order = new ItemRequestOrder();
                Assert(order.Accept(10, 3, false), "pickup");
                Assert(order.Accept(10, 4, false), "drop");
                Assert(!order.Accept(10, 3, true), "pre-drop held pose admitted");
                Assert(!order.Accept(10, 4, false), "discrete request repeated");
                Assert(order.Accept(11, 1, false), "different actor restricted");
                Assert(order.Accept(10, 4, true), "current pose epoch rejected");
                var wrap = new ItemRequestOrder();
                Assert(wrap.Accept(10, uint.MaxValue, false) && wrap.Accept(10, 1, false), "request wrap rejected");
            });
            Test("held pose ordering survives a reliable action with the same request ID", () => {
                var order = new ItemRequestOrder();
                Assert(order.Accept(10, 3, false), "pickup rejected");
                Assert(order.AcceptPose(10, 4, 300), "new pose could not arrive before the reliable action");
                Assert(order.Accept(10, 4, false), "pose blocked its reliable action");
                Assert(!order.AcceptPose(10, 4, 250), "older pose crossed the action");
                Assert(order.AcceptPose(10, 4, 310), "newer pose rejected");
                Assert(order.AcceptPose(11, 4, 200), "another sender shared the watermark");
                Assert(order.AcceptPose(10, 5, 100), "new request could not recover from a clock adjustment");
                Assert(!order.AcceptPose(10, 4, 400), "old request reopened after newer pose");
            });
            Test("operation origin nests, suppresses relay and restores after faults", () => {
                Assert(InteractionContext.Source == InteractionSource.WorldSimulation, "dirty initial origin");
                using (InteractionContext.Begin(InteractionSource.LocalInput))
                {
                    Assert(InteractionContext.HasInput, "input missing");
                    ExpectFailure(() => { using (InteractionContext.Begin(InteractionSource.RemoteApply)) {
                        using (InteractionContext.Begin(InteractionSource.ActiveHold))
                            Assert(InteractionContext.Suppressed && !InteractionContext.HasInput, "remote apply became input");
                        throw new InvalidOperationException("apply fault");
                    }});
                    Assert(InteractionContext.HasInput, "fault leaked suppression");
                    var baseline = InteractionContext.Begin(InteractionSource.Baseline);
                    using (InteractionContext.Begin(InteractionSource.LocalInput))
                        Assert(InteractionContext.Suppressed, "baseline became input");
                    baseline.Dispose(); baseline.Dispose();
                    Assert(InteractionContext.HasInput, "duplicate cleanup damaged parent");
                }
                Assert(InteractionContext.Source == InteractionSource.WorldSimulation, "scope leaked");
            });
            Test("Harmony input finalizer restores origin and preserves vanilla fault", () => {
                var harmony = new Harmony("sailwind.runtime-smoke.input-scope");
                try {
                    var target = typeof(InputFixture).GetMethod(nameof(InputFixture.Input));
                    // Mirror ShipyardRefitPatches (Priority.First/Last) + DirtPatches (Normal postfix+finalizer) on one method.
                    harmony.Patch(target,
                        prefix: new HarmonyMethod(typeof(OuterInputFixturePatch).GetMethod(nameof(OuterInputFixturePatch.Begin), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(OuterInputFixturePatch).GetMethod(nameof(OuterInputFixturePatch.End), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.Last },
                        finalizer: new HarmonyMethod(typeof(OuterInputFixturePatch).GetMethod(nameof(OuterInputFixturePatch.End), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.Last });
                    harmony.Patch(target,
                        prefix: new HarmonyMethod(typeof(Program).GetMethod(nameof(BeginFixtureInput), BindingFlags.Static | BindingFlags.NonPublic)),
                        postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(EndFixtureInput), BindingFlags.Static | BindingFlags.NonPublic)),
                        finalizer: new HarmonyMethod(typeof(Program).GetMethod(nameof(EndFixtureInput), BindingFlags.Static | BindingFlags.NonPublic)));
                    new InputFixture().Input(false);
                    Assert(InteractionContext.Source == InteractionSource.WorldSimulation, "normal call leaked: " + InteractionContext.Source);
                    ExpectFailure(() => new InputFixture().Input(true));
                    Assert(InteractionContext.Source == InteractionSource.WorldSimulation, "original fault leaked: " + InteractionContext.Source);
                } finally { harmony.UnpatchSelf(); }
            });
            Test("hook catalog rejects wrong overload and inherited empty fallback", () => {
                var hooks = new PatchHookCatalog(); int installed = 0;
                Assert(hooks.Install(typeof(HookFixture), "Action", Type.EmptyTypes, m => installed++), "no-arg missing");
                Assert(hooks.Install(typeof(HookFixture), "Action", Type.EmptyTypes, m => installed++), "duplicate changed result");
                Assert(!hooks.Install(typeof(HookFixture), "Action", new[] { typeof(object) }, m => installed++), "empty base overload counted");
                PatchHealth.Report("smoke signatures", hooks);
                Assert(installed == 1 && hooks.Installed == 1 && hooks.Total == 2 && hooks.Ready == 1, "duplicate/denominator drift");
                Assert(PatchHealth.StateOf("smoke signatures") == PatchHealthState.Partial &&
                    hooks.Detail.Contains("HookFixture.Action(Object)"), "missing signature hidden");
            });
            Test("a faulted patch set stays in its domain and only a required one blocks sessions", () => {
                int ran = 0; string logged = null;
                Assert(!PatchHealth.Install("smoke set A", () => { throw new TypeLoadException("removed type"); },
                    text => { logged = text; throw new Exception("logger fault"); }), "fault reported as installed");
                Assert(PatchHealth.Install("smoke set B", () => ran++, null) && ran == 1, "set after a faulted one skipped");
                Assert(PatchHealth.StateOf("smoke set A") == PatchHealthState.Failed && logged.Contains("smoke set A") &&
                    PatchHealth.FaultedSets == "smoke set A", "fault hidden: " + PatchHealth.FaultedSets);
                Assert(PatchHealth.Blocker == null, "optional set blocked sessions");
                PatchHealth.Install("smoke base", () => { throw new MissingMethodException("GoPointer", "LateUpdate"); }, null, required: true);
                Assert(PatchHealth.Blocker != null && PatchHealth.Blocker.Contains("smoke base"), "required fault did not block");
            });
            Test("hook installation failure and pending relay stay visible", () => {
                var hooks = new PatchHookCatalog();
                Assert(!hooks.Install(typeof(HookFixture), "Action", Type.EmptyTypes,
                    m => { throw new InvalidOperationException("installation fault"); }), "failure counted ready");
                hooks.Inspect(typeof(SleepEntryFixture), "SleepEntryFixture", "OnAltActivate", Type.EmptyTypes, "T10: request pending");
                PatchHealth.Report("smoke coverage", hooks);
                Assert(hooks.Ready == 0 && hooks.Total == 2 && hooks.Detail.Contains("Failed HookFixture.Action()") &&
                    hooks.Detail.Contains("Pending SleepEntryFixture.OnAltActivate()"), "failure/pending conflated");
                Assert(PatchHealth.StateOf("smoke coverage") != PatchHealthState.Ok, "false green coverage");
            });
            Test("incomplete patch catalogs appear in DegradedSets and ProblemDetails without polluting FaultedSets", () => {
                PatchHealth.Report("smoke ok", 2, 2);
                string degraded = PatchHealth.DegradedSets;
                Assert(degraded != null && degraded.Contains("smoke signatures") && degraded.Contains("smoke set A") &&
                    degraded.Contains("smoke coverage") && !degraded.Contains("smoke ok"), "degraded sets mismatch: " + degraded);
                string problems = PatchHealth.ProblemDetails;
                Assert(problems != null && problems.Contains("smoke signatures=Partial(") &&
                    problems.Contains("smoke set A=Failed(") && problems.Contains("smoke coverage=Failed(") &&
                    !problems.Contains("smoke ok"), "problem details mismatch: " + problems);
                Assert(PatchHealth.Details.Contains("smoke ok=Ok(2/2)"), "details missing healthy set: " + PatchHealth.Details);
                Assert(PatchHealth.FaultedSets != null && PatchHealth.FaultedSets.Contains("smoke set A") &&
                    !PatchHealth.FaultedSets.Contains("smoke signatures") && !PatchHealth.FaultedSets.Contains("smoke coverage"),
                    "faulted sets polluted: " + PatchHealth.FaultedSets);
            });
            Test("no-arg sleep prefix blocks before pointer overload without blocking pickup", () => {
                var harmony = new Harmony("sailwind.runtime-smoke.sleep-entry");
                try
                {
                    var hooks = new PatchHookCatalog();
                    hooks.Install(typeof(SleepEntryFixture), "OnAltActivate", Type.EmptyTypes,
                        m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(Program).GetMethod(
                            nameof(BlockFixtureSleep), BindingFlags.Static | BindingFlags.NonPublic))));
                    Assert(hooks.Ready == 1, hooks.Detail);
                    var bed = new SleepEntryFixture();
                    _fixtureClient = true;
                    bed.Pickup(); bed.OnAltActivate(); bed.OnAltActivate(new object());
                    Assert(bed.SleepEntries == 0 && bed.Pickups == 1, "sleep ran before pointer guard / pickup blocked");
                    _fixtureClient = false; bed.OnAltActivate();
                    Assert(bed.SleepEntries == 1, "host/offline sleep blocked");
                }
                finally { _fixtureClient = false; harmony.UnpatchSelf(); }
            });
            Test("installed game matches all 97 types and 187 declared input signatures", VerifyGameInputCatalog);
            Test("installed game sleep and item actions use the catalogued overloads", VerifyGameActionEntries);
            Test("installed game recipe/component fields match typed adapters", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.FullName);
                    var required = new Dictionary<string, string[]> {
                        { "FoodState", new[] { "dried", "smoked", "salted", "spoiled", "inWater" } },
                        { "CookableFood", new[] { "currentHeat", "currentTrigger" } },
                        { "ShipItemSoup", new[] { "currentWater", "currentEnergy", "currentUncookedEnergy", "currentVitamins", "currentProtein", "currentSpoiled", "currentSalted" } },
                        { "ShipItemKettle", new[] { "currentWater", "currentTeaAmount", "currentCookedTeaAmount", "currentTeaType" } },
                        { "StoveFuel", new[] { "lit", "inserted", "fuelTrigger", "cookTrigger" } },
                        { "StoveFuelTrigger", new[] { "currentFuel", "cookTrigger" } },
                        { "ShipItemStove", new[] { "currentHeat", "slots" } },
                        { "ShipItemPipe", new[] { "currentHeat", "tobaccoGraphics" } }
                    };
                    foreach (var pair in required)
                        foreach (string field in pair.Value)
                            Assert(types[pair.Key].Fields.Any(f => f.Name == field), pair.Key + "." + field + " binding missing");
                    Assert(types["Rainbow"].Methods.Any(m => m.Name == "ForceShowRainbow" && m.Parameters.Count == 0), "elixir world effect moved");
                }
            });
            Test("released control waits for final acknowledgement independently of newer node pose", () => {
                var rope = new ItemStateGate(); var wheel = new ItemStateGate(); bool semantic, pose;
                Assert(rope.Receive(4, 100, 0, 0, 10, out semantic, out pose), "rope baseline");
                Assert(wheel.Receive(7, 100, 0, 0, 10, out semantic, out pose), "wheel baseline");
                rope.Begin(21); wheel.Begin(22); // input already released; no timeout may clear these.
                Assert(!rope.Receive(4, 900, 0, 0, 10, out semantic, out pose), "newer snapshot rolled back released rope");
                Assert(!wheel.Receive(7, 900, 0, 0, 10, out semantic, out pose), "newer snapshot unlocked wheel");
                Assert(rope.Receive(5, 110, 10, 21, 10, out semantic, out pose), "rope ack lost behind unrelated newer node tick");
                Assert(wheel.Receive(8, 110, 10, 22, 10, out semantic, out pose), "wheel lock ack lost behind newer node tick");
                Assert(!wheel.Receive(7, 950, 0, 0, 10, out semantic, out pose), "old wheel input undid acknowledged lock");
                wheel.Begin(23);
                Assert(wheel.Receive(8, 110, 10, 23, 10, out semantic, out pose) && !wheel.Pending, "no-op final ack stranded control");
            });
            Test("installed steering wheel lock/input hooks match actual declared methods", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var wheel = game.MainModule.Types.Single(t => t.Name == "GPButtonSteeringWheel");
                    Assert(wheel.Fields.Any(f => f.Name == "locked" && f.FieldType.FullName == "System.Boolean"), "absolute lock field changed");
                    foreach (string method in new[] { "Lock", "Unlock", "ExtraLateUpdate", "ApplyRudderRotation" })
                        Assert(wheel.Methods.Any(m => m.Name == method && m.Parameters.Count == 0 && !m.IsStatic), method + " hook signature changed");
                    Assert(wheel.Methods.Single(m => m.Name == "Lock").Body.Instructions.Any(i =>
                        i.Operand is MethodReference target && target.Name == "UnStickyClick"), "fixture no longer exercises release-before-lock path");
                }
            });
            Test("anchor drop waits for its own latest reply", () => {
                var gate = new AnchorStateGate();
                Assert(gate.Receive(10, 0, 0, 7), "initial snapshot");
                gate.Begin(1); gate.Begin(2);
                Assert(!gate.Receive(13, 0, 0, 7) && gate.HasPending, "snapshot undid local drop");
                Assert(!gate.Receive(11, 7, 1, 7), "old pickup reply unlocked drop");
                Assert(!gate.Receive(12, 8, 2, 7), "another player unlocked drop");
                Assert(gate.Receive(12, 7, 2, 7) && !gate.HasPending, "drop reply rejected after ignored snapshot");
                Assert(gate.Receive(13, 0, 0, 7), "next snapshot rejected");
            });
            Test("native mooring resumes only in current scope and preserves follower authority", VerifyNativeMooringThrowFence);
            Test("installed verified deferred mooring is guarded at the actual native call", VerifyNativeMooringThrowWiring);
            Test("cursor mooring guards a real held endpoint without borrowing the entire mouse input", VerifyCursorMooring);
            Test("native mooring hook failures block co-op only when a raw spring write cannot be intercepted", VerifyNativeMooringGuardInstall);
            Test("native 1.0.3 mooring restores a canceled hold without replacing a newer holder or spring", VerifyNativeMooringRecovery);
            Test("mooring dock wait cannot acknowledge or erase latest local intent", () => {
                var pending = new PendingMooringState<string>(); string applied = null;
                pending.BeginRequest(7);
                Assert(!pending.Receive(10, 7, 10, null, waitingTarget: true), "unloaded target completed request");
                Assert(!pending.Receive(0, 0, 10, "Unmoor"), "actual unmoored snapshot erased waiting Moor");
                pending.TryApply(false, value => { applied = value; return true; });
                Assert(applied == null, "waiting request applied a fabricated outcome");
                pending.BeginRequest(8);
                Assert(!pending.Receive(10, 7, 10, "Moor"), "loaded old dock completed newer request");
                Assert(pending.Receive(10, 8, 10, "Moor"), "loaded matching dock did not complete request");
                pending.TryApply(false, value => { applied = value; return true; });
                Assert(applied == "Moor", "final mooring missing");
            });
            Test("installed mooring carry uses pickup objects and final pointer drop hooks", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    foreach (string name in new[] { "PickupableBoatMooringRope", "MooringRopeLengthAdjuster" })
                        Assert(types[name].BaseType.Name == "PickupableItem", name + " must not route through ShipItem");
                    Assert(types["PickupableBoatMooringRope"].Fields.Any(f => f.Name == "lengthAdjuster" && f.FieldType.Name == "MooringRopeLengthAdjuster"), "adjuster binding changed");
                    foreach (string field in new[] { "pickedUpFromMooring", "returnSequencePlaying", "renderer", "coiledRopeVisual", "defaultMaterial" })
                        Assert(types["MooringRopeLengthAdjuster"].Fields.Any(f => f.Name == field), "carry visual binding missing: " + field);
                    var pickup = types["GoPointer"].Methods.Single(m => m.Name == "PickUpItem");
                    int assigned = -1, notified = -1;
                    for (int i = 0; i < pickup.Body.Instructions.Count; i++)
                    {
                        var operand = pickup.Body.Instructions[i].Operand;
                        if (operand is FieldReference field && field.Name == "held" && pickup.Body.Instructions[i].OpCode.Code == Mono.Cecil.Cil.Code.Stfld) assigned = i;
                        if (operand is MethodReference method && method.Name == "OnPickup") notified = i;
                    }
                    Assert(assigned >= 0 && notified > assigned, "pickup must capture assigned local hand");
                    Assert(types["GoPointer"].Methods.Single(m => m.Name == "DropItem").Body.Instructions.Any(i =>
                        i.Operand is FieldReference field && field.Name == "held" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld), "drop does not clear hand before final hook");
                }
            });
            Test("installed moored rope finds its dock through the spring", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    // MooringSync.DockFor and MooringPatches read the private spring by reflection.
                    Assert(types["PickupableBoatMooringRope"].Fields.Any(f => f.Name == "mooredToSpring" && f.FieldType.Name == "SpringJoint"),
                        "rope spring binding changed");
                    var dock = types["GPButtonDockMooring"];
                    Assert(dock.Fields.Any(f => f.Name == "spring" && f.FieldType.Name == "SpringJoint"), "dock spring binding changed");
                    // DockFor relies on the spring sitting on the dock button's own GameObject.
                    var awake = dock.Methods.Single(m => m.Name == "Awake");
                    Assert(awake.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "GetComponent" &&
                            m is GenericInstanceMethod g && g.GenericArguments[0].Name == "SpringJoint") &&
                        awake.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "spring" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld),
                        "dock no longer takes its spring from its own GameObject");
                    // ...and on MoorTo reusing that spring: mooredToSpring = mooring.spring.
                    var moor = types["PickupableBoatMooringRope"].Methods.Single(m => m.Name == "MoorTo");
                    var code = moor.Body.Instructions;
                    Assert(Enumerable.Range(0, code.Count - 1).Any(i =>
                            code[i].OpCode.Code == Mono.Cecil.Cil.Code.Ldfld && code[i].Operand is FieldReference from &&
                            from.Name == "spring" && from.DeclaringType.Name == "GPButtonDockMooring" &&
                            code[i + 1].OpCode.Code == Mono.Cecil.Cil.Code.Stfld && code[i + 1].Operand is FieldReference to &&
                            to.Name == "mooredToSpring"),
                        "MoorTo no longer stores the dock's own spring in mooredToSpring");
                }
            });
            Test("totem effect revision survives an older storm snapshot at the same tick", () => {
                var weather = new ItemStateGate(); bool semantic, pose;
                Assert(weather.Receive(2, 100, 0, 0, 0, out semantic, out pose), "weather baseline");
                Assert(weather.Receive(3, 100, 0, 0, 0, out semantic, out pose), "same-tick cast effect rejected");
                Assert(!weather.Receive(2, 101, 0, 0, 0, out semantic, out pose), "old periodic attraction undid cast");
                Assert(weather.Receive(4, 102, 0, 0, 0, out semantic, out pose), "authoritative attraction decay stopped");
            });
            Test("document chunks replace only after complete identified revision", () => {
                var chunks = new ChunkAccumulator<string>();
                Assert(chunks.Add("map1/rev3", 2, 3, new[] { "C" }) == null, "partial document became visible");
                Assert(chunks.Add("map1/rev3", 2, 3, new[] { "C" }) == null, "duplicate counted twice");
                Assert(chunks.Add("map1/rev3", 0, 3, new[] { "A" }) == null, "missing middle accepted");
                var complete = chunks.Add("map1/rev3", 1, 3, new[] { "B" });
                Assert(string.Join("", complete) == "ABC", "out-of-order document assembled incorrectly");
                Assert(chunks.Add("map1/rev4", 0, 2, new[] { "old" }) == null, "incomplete old document accepted");
                Assert(chunks.Add("map1/rev5", 1, 2, new[] { "new2" }) == null, "mixed revisions completed");
                Assert(string.Join("", chunks.Add("map1/rev5", 0, 2, new[] { "new1" })) == "new1new2", "older chunk leaked into newer revision");
                ExpectFailure(() => chunks.Add("invalid", 2, 2, new string[0]));
                chunks.Add("count", 0, 2, new string[0]);
                ExpectFailure(() => chunks.Add("count", 1, 3, new string[0]));
            });
            Test("technical document failure clears only matching pending request and retains revision", () => {
                var gate = new ItemStateGate(); bool semantic, pose;
                gate.Receive(5, 5, 0, 0, 10, out semantic, out pose); gate.Begin(21);
                gate.Cancel(11, 21, 10); Assert(gate.Pending, "other player's missing result cleared prediction");
                gate.Cancel(10, 20, 10); Assert(gate.Pending, "old failure cleared newer edit");
                gate.Cancel(10, 21, 10); Assert(!gate.Pending && gate.Version == 5, "technical failure reset known document revision");
                Assert(!gate.Receive(4, 6, 0, 0, 10, out semantic, out pose), "failure made old document acceptable");
            });
            Test("Installed chart data is saved per map prefab and previews are separate", VerifyNativeChartSaveContract);
            Test("dirt chunks keep a pending stroke protected until the entire result arrives", () => {
                var chunks = new ChunkAccumulator<byte>(); var gate = new ItemStateGate(); bool semantic, pose;
                gate.Receive(3, 3, 0, 0, 10, out semantic, out pose); gate.Begin(8);
                Assert(!gate.Receive(4, 4, 0, 0, 10, out semantic, out pose), "quiet daily dirt rolled back own stroke");
                Assert(chunks.Add("scene7/rev5/actor10/request8", 1, 2, new byte[] { 3, 4 }) == null && gate.Pending, "partial texture acknowledged stroke");
                var png = chunks.Add("scene7/rev5/actor10/request8", 0, 2, new byte[] { 1, 2 });
                Assert(png.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "texture bytes mixed/reordered");
                Assert(gate.Receive(5, 5, 10, 8, 10, out semantic, out pose) && !gate.Pending, "complete host result did not release stroke");
                Assert(!gate.Receive(4, 4, 10, 7, 10, out semantic, out pose), "late previous stroke replaced final texture");
            });
            Test("wind orb drop rejects its preceding pose and wind epoch", () => {
                var order = new ItemRequestOrder(); var gate = new ItemStateGate(); bool semantic, pose;
                Assert(order.Accept(10, 1, false) && order.Accept(10, 1, true), "pickup/current wind rejected");
                Assert(order.Accept(10, 2, false), "drop rejected");
                Assert(!order.Accept(10, 1, true), "pre-drop wind could be reapplied");
                Assert(order.Accept(11, 1, false), "another player's interaction restricted");
                gate.Begin(2); Assert(!gate.Receive(4, 900, 10, 1, 10, out semantic, out pose), "late pickup rolled back drop");
                Assert(gate.Receive(5, 900, 10, 2, 10, out semantic, out pose), "drop final reply rejected");
            });
            Test("installed orb and touch-wheel hooks match non-item identity and direct input path", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    Assert(types["WindTotemOrb"].BaseType.Name == "PickupableItem", "orb cannot route as ShipItem");
                    foreach (string name in new[] { "totem", "orbParticles", "audio", "minPitch", "maxPitch", "particlesMinSize", "particlesMaxSize", "maxCarryDistance" })
                        Assert(types["WindTotemOrb"].Fields.Any(f => f.Name == name), "orb binding changed: " + name);
                    Assert(types["WindTotemOrb"].Methods.Single(m => m.Name == "Update").Body.Instructions.Any(i => i.Operand is MethodReference method && method.Name == "ForceNewWind"), "orb world effect moved");
                    var touch = types["GPButtonSteeringWheel"].Methods.Single(m => m.Name == "ApplyRudderRotationFromWheel");
                    Assert(touch.Parameters.Single().ParameterType.Name == "Single", "touch-wheel input hook changed");
                    Assert(!touch.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "currentInput" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld), "touch-wheel adapter should be re-audited: game now updates currentInput itself");
                }
            });
            Test("installed shipyard pays before installation and saves native configuration", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    var calls = types["Shipyard"].Methods.Single(m => m.Name == "ConfirmOrder").Body.Instructions;
                    int payment = calls.ToList().FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stind_I4);
                    int install = calls.ToList().FindIndex(i => i.Operand is MethodReference method && method.Name == "InstallSails");
                    int parts = calls.ToList().FindIndex(i => i.Operand is MethodReference method && method.Name == "ApplyCurrentOrder");
                    int hullRepair = calls.ToList().FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                        i.Operand is FieldReference field && field.Name == "hullDamage");
                    int waterRepair = calls.ToList().FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                        i.Operand is FieldReference field && field.Name == "waterLevel");
                    int reset = calls.ToList().FindIndex(i => i.Operand is MethodReference method && method.Name == "ResetOrder");
                    Assert(payment >= 0 && payment < install && install < parts, "paid-success marker is before payment or actual install sequence changed");
                    Assert(parts < hullRepair && hullRepair < reset && parts < waterRepair && waterRepair < reset,
                        "the shipyard completion hook must run after hull and water repair");
                    foreach (string name in new[] { "AdmitShip", "CancelOrder", "DischargeShip", "ConfirmOrder" })
                        Assert(types["Shipyard"].Methods.Any(m => m.Name == name && m.HasBody), "shipyard hook missing: " + name);
                    var move = types["Shipyard"].Methods.Single(m => m.Name == "MoveShip");
                    Assert(move.ReturnType.FullName == "System.Collections.IEnumerator" &&
                        move.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "Transform", "Transform", "Boolean", "Boolean" }),
                        "shipyard movement hook signature changed");
                    foreach (string phase in new[] { "AdmitShip", "DischargeShip" })
                    {
                        var body = types["Shipyard"].Methods.Single(m => m.Name == phase).Body.Instructions;
                        Assert(body.Any(i => i.Operand is MethodReference m && m.Name == "MoveShip") &&
                            !body.Any(i => i.Operand is MethodReference m && (m.Name == "set_position" || m.Name == "set_rotation" || m.Name == "SetPositionAndRotation")),
                            phase + " must route hull movement through MoveShip");
                    }
                    Assert(types["Shipyard"].Methods.Single(m => m.Name == "AdmitShip").Body.Instructions.Any(i =>
                        i.Operand is MethodReference m && m.DeclaringType.Name == "BoatMooringRopes" && m.Name == "UnmoorAllRopes" && m.Parameters.Count == 0),
                        "shipyard unmooring hook target changed");
                    Assert(types["Shipyard"].Fields.Any(f => f.Name == "originalData" && f.FieldType.Name == "SaveBoatCustomizationData"), "cancel data binding changed");
                    Assert(types["SaveableBoatCustomization"].Methods.Single(m => m.Name == "LoadData").Body.Instructions.Any(i => i.Operand is MethodReference method && method.Name == "LoadSail"), "native refit loader changed");
                    Assert(types["Mast"].Methods.Any(m => m.Name == "LoadSail" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.Name == "SaveSailData"), "sail loader signature changed");
                    Assert(types["Sail"].Methods.Any(m => m.Name == "IsInstalled" && m.Parameters.Count == 0), "partial-result filter cannot distinguish installed sails");
                    foreach (string name in new[] { "prefabIndex", "mastIndex", "installHeight", "sailColor", "scaleY", "scaleZ" })
                        Assert(types["SaveSailData"].Fields.Any(f => f.Name == name), "saved sail field missing: " + name);
                }
            });
            Test("installed dirt hooks bind actual UV and the texture saved on its scene object", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    foreach (string name in new[] { "dirtMaterial", "saveable" }) Assert(types["CleanableObject"].Fields.Any(f => f.Name == name), "dirt binding changed: " + name);
                    foreach (string name in new[] { "canvasTexture", "brushMaterial", "colorMaterial" }) Assert(types["MasterPainter"].Fields.Any(f => f.Name == name), "painter binding changed: " + name);
                    var paint = types["MasterPainter"].Methods.Single(m => m.Name == "PaintObject");
                    Assert(string.Join(",", paint.Parameters.Select(p => p.ParameterType.Name)) == "CleanableObject,Vector2,Texture", "UV hook signature changed");
                    Assert(types["Cleaner"].Methods.Single(m => m.Name == "LateUpdate").Body.Instructions.Any(i => i.Operand is MethodReference method && method.Name == "PaintObject"), "stroke no longer comes from actual cleaner UV");
                    Assert(types["CleanableObject"].Methods.Single(m => m.Name == "ApplyNewDirtTexture").Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "extraTexture" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld), "applied dirt is not saved by SaveableObject");
                    Assert(types["Shipyard"].Methods.Single(m => m.Name == "ConfirmOrder").Body.Instructions.Any(i => i.Operand is MethodReference method && method.Name == "CleanFully"), "confirmed cleaning domain entry changed");
                }
            });
            Test("Sailwind 0.41.1 exposes hull paint, extra dirt, automatic mooring and floating spawns", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    Assert(types["SaveBoatCustomizationData"].Fields.Any(f => f.Name == "customColors" && f.FieldType.FullName == "System.Int32[]"), "saved paint field changed");
                    Assert(types["BoatCustomColors"].Methods.Any(m => m.Name == "LoadColors" &&
                        m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Int32[]"), "paint loader changed");
                    Assert(types["SaveableObject"].Fields.Any(f => f.Name == "extraCleanables" && f.FieldType.Name == "CleanableObject[]"), "extra dirt binding changed");
                    var rope = types["PickupableBoatMooringRope"];
                    Assert(rope.Methods.Single(m => m.Name == "OnDrop").Body.Instructions.Any(i =>
                        i.Operand is MethodReference method && method.Name == "ThrowRopeSequence"), "native auto-moor path changed");
                    Assert(rope.Methods.Any(m => m.Name == "ThrowRopeSequenceLocal" && m.Parameters.Count == 1 &&
                        m.Parameters[0].ParameterType.Name == "Vector3"), "local rope return signature changed");
                    Assert(rope.Methods.Single(m => m.Name == "OnPickup").Body.Instructions.Any(i =>
                        i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference field &&
                        field.Name == "justUnmoored" && field.FieldType.Name == "Boolean") &&
                        rope.Methods.Single(m => m.Name == "OnDrop").Body.Instructions.Any(i =>
                            i.OpCode.Code == Mono.Cecil.Cil.Code.Ldfld && i.Operand is FieldReference field && field.Name == "justUnmoored"),
                        "freshly untied rope flag changed");
                    var spawner = types["RandomFloatingItemSpawner"];
                    Assert(spawner.Methods.Any(m => m.Name == "Update" &&
                        m.Parameters.Count == 0 && m.HasBody), "random spawner hook changed");
                    var spawn = spawner.Methods.Single(m => m.Name == "Spawn").Body.Instructions;
                    Assert(spawn.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                        i.Operand is FieldReference field && field.Name == "farLod" && field.DeclaringType.Name == "ShipItem"),
                        "floating spawns no longer identify themselves via farLod");
                    Assert(spawn
                        .Any(i => i.Operand is MethodReference method && method.Name == "RegisterToSave"),
                        "re-audit floating registration: the spawner no longer registers these items itself");
                }
            });
            Test("installed hatchet completes through ChopItem and registers firewood before consuming its target", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var axe = game.MainModule.Types.Single(t => t.Name == "ShipItemAxe");
                    var chop = axe.Methods.Single(m => m.Name == "ChopItem");
                    Assert(chop.Parameters.Count == 1 && chop.Parameters[0].ParameterType.Name == "ShipItem",
                        "hatchet result hook signature changed");
                    Assert(axe.Methods.Single(m => m.Name == "OnAltHeld").Body.Instructions.Any(i =>
                        i.Operand is MethodReference method && method.Name == "ChopItem"), "held hatchet no longer calls ChopItem");
                    var calls = chop.Body.Instructions.Select(i => i.Operand as MethodReference)
                        .Where(m => m != null).Select(m => m.Name).ToList();
                    int register = calls.IndexOf("RegisterToSave");
                    Assert(register >= 0 && calls.IndexOf("DestroyItem") > register, "hatchet create/consume sequence changed");
                }
            });
            Test("transform timeline replaces a same-tick final result including its first sample", () => {
                var samples = new SnapshotBuffer<Tuple<long, string>>(s => s.Item1, 3);
                samples.Push(Tuple.Create(100L, "before")); samples.Push(Tuple.Create(100L, "final"));
                Assert(samples.Count == 1 && samples[0].Item2 == "final", "first same-tick result lost");
                samples.Push(Tuple.Create(300L, "C")); samples.Push(Tuple.Create(200L, "B"));
                Assert(samples[1].Item2 == "B" && samples[2].Item2 == "C", "late bracket order lost");
                samples.Push(Tuple.Create(200L, "new B")); Assert(samples.Count == 3 && samples[1].Item2 == "new B", "duplicate bracket not replaced");
                samples.Push(Tuple.Create(50L, "stale")); Assert(samples.Count == 3 && samples[0].Item1 == 100, "stale sample resurrected");
                samples.Push(Tuple.Create(400L, "D")); Assert(samples.Count == 3 && samples[0].Item1 == 200, "buffer capacity not enforced");
                samples.Clear(); Assert(samples.Count == 0, "disconnect retained samples");
            });
            PlayerPlaybackTests.Run(Test, Assert);
            SupportHistoryTests.Run(Test, Assert);
            ModCompatTests.Run(Test, Assert);
            Test("NANDFixes guards leave solo intact and fence skipped originals, delayed work and world transitions", VerifyNandFixes);
            HandoffProductionTests.Run(Test, Assert, GameAssemblyPath());
            VesselLifecycleAndOceanTests.Run(Test, Assert);
            Test("pump visual smooths packet bursts and plays exactly the received rotation", () => {
                var motion = new PumpVisualMotion();
                double oldRemaining = 0, oldChange = 0, newChange = 0, total = 0;
                float lastStep = 0, lastOldStep = 0;
                const float dt = 0.01f;
                for (int i = 0; i < 400; i++)
                {
                    if (i < 300 && i % 10 == 0) { motion.Add(30f); oldRemaining += 30; }
                    float step = motion.Advance(dt);
                    float oldStep = (float)(oldRemaining * (1 - Math.Exp(-dt / 0.05)));
                    oldRemaining -= oldStep;
                    total += step;
                    if (i >= 30 && i < 300)
                    {
                        oldChange += Math.Abs(oldStep - lastOldStep);
                        newChange += Math.Abs(step - lastStep);
                    }
                    Assert(step >= 0, "pump reversed while playing positive rotation");
                    lastStep = step;
                    lastOldStep = oldStep;
                }
                Assert(newChange < oldChange / 2, "burst speed changes were not reduced");
                Assert(Math.Abs(total - 900) < 0.01 && motion.Advance(dt) == 0f,
                    "pump changed total rotation or kept rotating after playback ended");
            });
            Test("child pose cannot cross its parent's drop epoch or older semantic revision", () => {
                var parent = new ItemStateGate(); var child = new ItemStateGate(); var order = new ItemRequestOrder(); bool semantic, pose;
                parent.Receive(3, 100, 0, 0, 10, out semantic, out pose); parent.Begin(9);
                order.Accept(10, 8, false); order.Accept(10, 9, false);
                Assert(!order.Accept(10, 8, true) && order.Accept(10, 9, true), "pre-drop bobber passed parent request ordering");
                Assert(parent.Pending, "child delivery acknowledged the root drop");
                parent.Receive(4, 100, 10, 9, 10, out semantic, out pose);
                Assert(unchecked((int)(3u - parent.Version)) < 0, "older child root revision became current");
                Assert(child.Receive(5, 100, 0, 0, 10, out semantic, out pose), "child final baseline rejected");
                Assert(!child.Receive(4, 110, 0, 0, 10, out semantic, out pose), "later tick admitted older child state");
                Assert(child.Receive(6, 100, 0, 0, 10, out semantic, out pose), "same-tick final child rejected");
                var childSamples = new ItemRequestOrder();
                Assert(childSamples.AcceptPose(10, 9, 200) && !childSamples.AcceptPose(10, 9, 190),
                    "a reordered instrument sample would rewind the host relay");
                Assert(childSamples.AcceptPose(10, 9, 200) && childSamples.AcceptPose(11, 9, 170),
                    "instrument finals or other actors must keep independent ordering");
            });
            Test("installed rowing and push controls expose exactly one native force application", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    foreach (string type in new[] { "GPButtonBoatPushCol", "DockPushCol", "GPButtonSailPusher", "ShipItemOar" })
                    {
                        string name = type == "ShipItemOar" ? "OnAltHeld" : "ExtraFixedUpdate";
                        var method = types[type].Methods.Single(m => m.Name == name && m.Parameters.Count == 0);
                        var calls = method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                            .Where(m => m.DeclaringType.FullName == "UnityEngine.Rigidbody" && m.Name == "AddForceAtPosition").ToArray();
                        Assert(calls.Length == 1, "actual force call changed: " + type);
                        string signature = string.Join(",", calls[0].Parameters.Select(p => p.ParameterType.Name));
                        Assert(signature == "Vector3,Vector3" || signature == "Vector3,Vector3,ForceMode", "unsupported force call: " + type);
                    }
                    Assert(types["ShipItemOar"].Fields.Any(f => f.Name == "isRowing" && f.FieldType.Name == "Boolean"), "actual rowing flag changed");
                }
            });
            Test("installed rod and chip-log have separately bound bobbers and passive visual methods", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    foreach (string type in new[] { "ShipItemFishingRod", "ShipItemChipLog" })
                    {
                        foreach (string name in new[] { "bobberJoint", "bobberBody", "currentTargetLength", "activated", "holding", "throwing", "targetReelVolume", "reelAudio" })
                            Assert(types[type].Fields.Any(f => f.Name == name), "child binding changed: " + type + "." + name);
                        foreach (string method in new[] { "Update", "ExtraLateUpdate", "UpdateRope", "OnAltActivate" }) Assert(types[type].Methods.Any(m => m.Name == method && m.Parameters.Count == 0), "child hook changed: " + type + "." + method);
                        Assert(types[type].Methods.Single(m => m.Name == "OnLoad").Body.Instructions.Any(i => i.Operand is MethodReference method && method.Name == "set_parent"), "bobber isn't an independent shifting-world object anymore");
                    }
                    foreach (string name in new[] { "rod", "rodRotator", "currentFish", "fishEnergy", "currentTargetTension", "tensionAudio" }) Assert(types["FishingRodFish"].Fields.Any(f => f.Name == name), "fish visual binding changed: " + name);
                    Assert(types["ShipItemFishingRod"].Methods.Any(m => m.Name == "UpdateBend"), "passive bend renderer absent");
                    Assert(types["ShipItemChipLog"].Fields.Any(f => f.Name == "thrown"), "chip-log deployed state absent");
                }
            });
            Test("scroll snapshots update held manuals and repair native visuals without taking the overlay slot", () => {
                using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var components = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemComponents");
                var route = components.Methods.Single(m => m.Name == "ApplyInstruments").Body.Instructions.ToList();
                int scroll = route.FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Isinst &&
                    i.Operand is TypeReference type && type.Name == "ShipItemScroll");
                int apply = route.FindIndex(i => i.Operand is MethodReference method && method.Name == "ApplyNativeScroll");
                Assert(scroll >= 0 && apply > scroll && !route.Skip(scroll).Take(apply - scroll)
                    .Any(i => i.Operand is FieldReference field && field.Name == "held"),
                    "the network snapshot must also reach the scroll in the local hand");
                var native = components.Methods.Single(m => m.Name == "ApplyNativeScroll").Body.Instructions;
                var calls = native.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToArray();
                Assert(calls.Contains("get_sharedMaterial") && calls.Contains("get_sharedMesh") &&
                    calls.Contains("get_enabled") && calls.Contains("set_mainTexture"),
                    "native visual reconciliation must compare actual renderer values");
                Assert(!calls.Contains("SetPropertyBlock") && !calls.Contains("GetPropertyBlock"),
                    "Co-op must not replace the independently owned Herald overlay");
                var arrows = components.Methods.Single(m => m.Name == "SetArrow").Body.Instructions;
                Assert(arrows.Any(i => i.Operand is MethodReference method && method.Name == "get_activeSelf"),
                    "arrows must test actual visibility before setting it");
            });
            Test("installed instrument targets and totem completion match typed adapters", () => {
                using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
                {
                    var types = game.MainModule.Types.ToDictionary(t => t.Name);
                    var required = new Dictionary<string, string[]> {
                        { "ShipItemClock", new[] { "lid", "lidOpen", "lidAnimPlaying" } },
                        { "ShipItemQuadrant", new[] { "rotatingParent", "inspecting", "initialRot", "inspectRot" } },
                        { "ShipItemScroll", new[] { "currentPage", "pages", "page", "filter", "openMesh", "closedMesh", "arrowUp", "arrowDown" } },
                        { "ShipItemTotem", new[] { "rune", "totem", "casting", "castingTime" } }
                    };
                    foreach (var pair in required) foreach (string field in pair.Value)
                        Assert(types[pair.Key].Fields.Any(f => f.Name == field), pair.Key + "." + field + " binding missing");
                    Assert(types["ShipItemClock"].Methods.Any(m => m.Name == "RotateLid" && m.Parameters.Count == 1), "absolute clock animator absent");
                    Assert(types["ShipItemQuadrant"].Methods.Any(m => m.Name == "SmoothlyRotate" && m.Parameters.Count == 1), "absolute quadrant animator absent");
                    var finish = types["ShipItemTotem"].Methods.Single(m => m.Name == "FinishCast" && m.Parameters.Count == 0);
                    Assert(finish.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "totemAttraction" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stsfld), "cast world result moved");
                }
            });
            Test("anchor state ordering survives equal ticks and revision wrap", () => {
                var gate = new AnchorStateGate();
                Assert(gate.Receive(uint.MaxValue, 0, 0, 7), "first state");
                Assert(gate.Receive(0, 0, 0, 7), "revision wrap");
                Assert(!gate.Receive(uint.MaxValue, 0, 0, 7) && !gate.Receive(0, 0, 0, 7), "old or duplicate state accepted");
                Assert(gate.Receive(1, 0, 0, 7), "later state");
            });
            Test("anchor pending hand is independent per boat", () => {
                var a = new AnchorStateGate(); var b = new AnchorStateGate();
                a.Begin(1);
                Assert(b.Receive(5, 0, 0, 7) && !b.HasPending && a.HasPending, "one boat blocked the other");
                Assert(a.Receive(5, 7, 1, 7), "pickup reply");
                a.Begin(2);
                Assert(!a.Receive(6, 7, 1, 7) && a.HasPending, "pickup echo undid new drop");
                Assert(a.Receive(7, 7, 2, 7), "drop reply");
            });
            Test("new target", () => { Write(path, "old"); Assert(File.ReadAllText(path) == "old", "contents"); });
            Test("replace and backup", () => { Write(path, "new"); Assert(File.ReadAllText(path + ".bak") == "old", "backup"); });
            Test("serialization failure preserves both files", () => {
                ExpectFailure(() => AtomicSaveFile.Write(path, s => { s.WriteByte(1); throw new IOException("injected"); }));
                Assert(File.ReadAllText(path) == "new" && File.ReadAllText(path + ".bak") == "old", "old files changed");
                Assert(Directory.GetFiles(dir, "*.tmp").Length == 0, "temp leak");
            });
            Test("a rejected staged join preserves the primary and backup, while acceptance promotes the staged save", () => {
                string slot = Path.Combine(dir, "join-slot.save");
                string staged = slot + ".join";
                Write(slot, "backup");
                Write(slot, "guest");
                Write(staged, "host");
                File.Delete(staged); // The layout check rejected the loaded copy.
                Assert(File.ReadAllText(slot) == "guest" && File.ReadAllText(slot + ".bak") == "backup",
                    "rejected host world changed the guest's files");
                Write(staged, "verified host");
                AtomicSaveFile.Commit(staged, slot, preserveBackup: false);
                Assert(File.ReadAllText(slot) == "verified host" && File.ReadAllText(slot + ".bak") == "guest" &&
                    !File.Exists(staged), "accepted world did not promote the staged file");
            });
            Test("world write failure leaves the primary and all five backups ready for retry", () => {
                string world = Path.Combine(dir, "slot-test.save");
                Func<int, string> backup = index => Path.Combine(dir, "slot-test_backup" + index + ".save");
                File.WriteAllText(world, "previous world");
                for (int i = 1; i <= 5; i++) File.WriteAllText(backup(i), "backup " + i);
                ExpectFailure(() => AtomicSaveFile.WriteWorld(world, backup, stream => {
                    stream.WriteByte(1);
                    throw new IOException("injected after writing");
                }));
                Assert(File.ReadAllText(world) == "previous world", "partial data replaced the world");
                for (int i = 1; i <= 5; i++) Assert(File.ReadAllText(backup(i)) == "backup " + i, "backups rotated on failure");
                Assert(Directory.GetFiles(dir, "*.tmp").Length == 0, "failed world write left an open temporary file");
                AtomicSaveFile.WriteWorld(world, backup, stream => stream.WriteByte(42));
                Assert(File.ReadAllBytes(world).SequenceEqual(new byte[] { 42 }) &&
                    File.ReadAllText(backup(1)) == "previous world" && File.ReadAllText(backup(5)) == "backup 4",
                    "retry did not commit and rotate the saved world");
            });
            Test("locked target", () => {
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    ExpectFailure(() => Write(path, "broken"));
                Assert(File.ReadAllText(path) == "new" && File.ReadAllText(path + ".bak") == "old", "old files changed");
            });
            Test("backup destination failure", () => {
                string blocked = Path.Combine(dir, "blocked.dat");
                File.WriteAllText(blocked, "good"); Directory.CreateDirectory(blocked + ".bak");
                ExpectFailure(() => Write(blocked, "bad"));
                Assert(File.ReadAllText(blocked) == "good", "target changed on failed replace");
            });
            Test("corrupt primary and preserved recovery", () => {
                File.WriteAllText(path, "corrupt primary");
                bool recovered; Assert(AtomicSaveFile.Read(path, Read, out recovered) == "old" && recovered, "recovery");
                Write(path, "recovered", true); Assert(File.ReadAllText(path + ".bak") == "old", "backup overwritten");
            });
            Test("both corrupt", () => {
                File.WriteAllText(path, "corrupt primary"); File.WriteAllText(path + ".bak", "corrupt backup");
                ExpectFailure(() => { bool recovered; AtomicSaveFile.Read(path, Read, out recovered); });
                Assert(File.ReadAllText(path) == "corrupt primary" && File.ReadAllText(path + ".bak") == "corrupt backup", "evidence changed");
            });
            Test("missing primary backup recovery", () => {
                File.Delete(path); File.WriteAllText(path + ".bak", "backup");
                bool recovered; Assert(AtomicSaveFile.Read(path, Read, out recovered) == "backup" && recovered, "recovery");
            });
            Test("process exit before commit", () => {
                File.WriteAllText(path, "stable"); Child("before", path);
                Assert(File.ReadAllText(path) == "stable", "old target lost");
                Assert(Directory.GetFiles(dir, "*.tmp").Length == 1, "interrupted temp not left");
                Write(path, "next"); Assert(File.ReadAllText(path + ".bak") == "stable", "orphan temp interfered");
            });
            Test("process exit after commit", () => {
                Child("after", path); Assert(File.ReadAllText(path) == "after" && File.ReadAllText(path + ".bak") == "next", "commit incomplete");
            });
            Test("patch exceptions and throwing diagnostics", () => {
                int reports = 0;
                PatchGuard.Run(() => { throw new Exception("sync fault"); }, e => { reports++; throw new Exception("logger fault"); });
                Assert(PatchGuard.Prefix(() => { throw new Exception("sync fault"); }, e => { reports++; throw new Exception("logger fault"); }), "prefix must continue vanilla");
                Assert(reports == 2 && !PatchGuard.Prefix(() => false, e => {}), "normal prefix result changed");
            });
            Test("hatch target waits for the previous animation", () => {
                bool open = true, inMotion = true; int accepted = 0;
                var target = new DeferredToggle { Target = false };
                Action activate = () => { if (!inMotion) { open = !open; inMotion = true; accepted++; } };
                Assert(!target.TryApply(() => open, activate) && open, "busy hatch lost its pending close");
                inMotion = false;
                Assert(target.TryApply(() => open, activate) && !open && accepted == 1, "close did not converge");
                Assert(target.TryApply(() => open, activate) && accepted == 1, "duplicate state toggled hatch");
            });
            Test("hatch target waits for an unfitted door and settles when nothing has to move", () => {
                bool open = false; int toggles = 0;
                Action activate = () => { open = !open; toggles++; };
                var target = new DeferredToggle { Target = true };
                Assert(!target.TryApply(() => open, activate, canActivate: false) && toggles == 0, "an unfitted door was animated");
                Assert(target.TryApply(() => open, activate) && open && toggles == 1, "the fitted door lost its state");
                Assert(target.TryApply(() => open, activate, canActivate: false) && toggles == 1, "a matching unfitted door waits forever");
            });
            Test("shared button order ignores which optional door was fitted first", () => {
                Func<string, bool> hatch = n => n.Contains("Door") || n.Contains("Hatch");
                // GPButtonTrapdoor.Awake moves a door to the end of the hull when it is first fitted.
                var fresh = new List<string> { "pump", "Door_Low", "bed", "Door_High", "wheel", "Hatch" };
                var refitted = new List<string> { "pump", "bed", "wheel", "Hatch", "Door_High", "Door_Low" };
                var a = SharedButtonOrder.Of(fresh, hatch, n => n);
                Assert(a.SequenceEqual(SharedButtonOrder.Of(refitted, hatch, n => n)), "two players number the same controls differently");
                Assert(a.Take(3).SequenceEqual(new[] { "pump", "bed", "wheel" }), "fixed controls lost hierarchy order");
            });
            Test("latest hatch target replaces a pending toggle", () => {
                bool open = false, inMotion = true; int accepted = 0;
                var target = new DeferredToggle { Target = true };
                Action activate = () => { if (!inMotion) { open = !open; accepted++; } };
                Assert(!target.TryApply(() => open, activate), "busy animation accepted a toggle");
                target.Target = false;
                Assert(target.TryApply(() => open, activate) && accepted == 0, "stale target won");
                target.Target = true; inMotion = false;
                Assert(target.TryApply(() => open, activate) && open && accepted == 1, "late join state did not converge");
            });
            Test("hatch baseline is quiet and duplicate baselines do not toggle", () => {
                bool open = false; int toggles = 0;
                var target = new DeferredToggle();
                target.Receive(true, interaction: false);
                Assert(!target.HasInteraction, "initial state invented an interaction");
                Assert(target.TryApply(() => open, () => { open = !open; toggles++; }), "baseline did not converge");
                target.Receive(true, interaction: false);
                Assert(target.TryApply(() => open, () => { open = !open; toggles++; }) && toggles == 1,
                    "duplicate baseline toggled the hatch");
            });
            Test("hatch baseline cannot erase a queued interaction during animation", () => {
                bool open = false, inMotion = true;
                var target = new DeferredToggle();
                target.Receive(true, interaction: true);
                target.Receive(false, interaction: false);
                target.Receive(true, interaction: false);
                Assert(target.HasInteraction, "baseline erased a queued real interaction");
                Action activate = () => { if (!inMotion) open = !open; };
                Assert(!target.TryApply(() => open, activate), "busy animation accepted the target");
                inMotion = false;
                Assert(target.TryApply(() => open, activate) && open, "latest queued target did not converge");
            });
            Test("hatch interaction supersedes an initial baseline", () => {
                bool open = false; int toggles = 0;
                var target = new DeferredToggle();
                target.Receive(true, interaction: false);
                target.Receive(false, interaction: true);
                Assert(target.HasInteraction && !target.Target, "stale baseline replaced the click");
                Assert(target.TryApply(() => open, () => { open = !open; toggles++; }) && toggles == 0,
                    "obsolete initial state was animated");
            });
            Test("mooring rejects pre-request snapshots and older replies", () => {
                var state = new PendingMooringState<string>(); string applied = "local";
                state.BeginRequest(41);
                Assert(!state.Receive(0, 0, 7, "old Unmoor"), "snapshot acknowledged a request");
                state.BeginRequest(42);
                Assert(!state.Receive(7, 41, 7, "old Moor"), "older reply undid a newer request");
                state.TryApply(false, value => { applied = value; return true; });
                Assert(applied == "local", "pending action was overwritten");
                Assert(state.Receive(7, 42, 7, "latest"), "latest reply was ignored");
                state.TryApply(false, value => { applied = value; return true; });
                Assert(applied == "latest", "latest reply did not converge");
            });
            Test("mooring acknowledgements belong to the authenticated requester", () => {
                var state = new PendingMooringState<string>(); string applied = null;
                state.BeginRequest(1);
                Assert(!state.Receive(8, 1, 7, "other guest"), "other guest released the pending action");
                Assert(state.Receive(7, 1, 7, "own reply"), "own reply ignored");
                state.TryApply(false, value => { applied = value; return true; });
                Assert(applied == "own reply", "wrong guest state applied");
            });
            Test("mooring held rope waits and then uses the latest host state", () => {
                var state = new PendingMooringState<string>(); string applied = null; int calls = 0;
                state.BeginRequest(9); state.Receive(7, 9, 7, "ack");
                state.TryApply(true, value => { calls++; applied = value; return true; });
                state.Receive(0, 0, 7, "new snapshot");
                state.TryApply(true, value => { calls++; return true; });
                Assert(calls == 0, "held rope was moved");
                state.TryApply(false, value => { calls++; applied = value; return true; });
                state.TryApply(false, value => { calls++; return true; });
                Assert(applied == "new snapshot" && calls == 1, "release lost state or repeated it");
            });
            Test("mooring local action discards a deferred state", () => {
                var state = new PendingMooringState<string>(); int calls = 0;
                state.Receive(0, 0, 7, "old snapshot"); state.BeginRequest(10);
                state.TryApply(false, value => { calls++; return true; });
                Assert(calls == 0, "pre-action held snapshot replayed after release");
                state.Receive(7, 10, 7, "ack");
                state.TryApply(false, value => { calls++; return true; });
                Assert(calls == 1, "ack did not release state");
            });
            Test("mooring missing dock acknowledgement does not strand a request", () => {
                var state = new PendingMooringState<string>(); string applied = null;
                state.BeginRequest(11);
                Assert(state.Receive(7, 11, 7, null), "unavailable-state ack ignored");
                state.TryApply(false, value => { throw new Exception("invented dock state"); });
                Assert(state.Receive(0, 0, 7, "dock loaded"), "pending request stranded");
                state.TryApply(false, value => { applied = value; return true; });
                Assert(applied == "dock loaded", "later state lost");
            });
            Test("mooring unresolved target retries independently of another rope", () => {
                var state = new PendingMooringState<string>();
                var other = new PendingMooringState<string>(); int retries = 0; string applied = null;
                state.Receive(0, 0, 7, "Moor"); other.BeginRequest(12);
                state.TryApply(false, value => { retries++; return false; });
                state.TryApply(false, value => { retries++; applied = value; return true; });
                state.TryApply(false, value => { retries++; return true; });
                Assert(retries == 2 && applied == "Moor", "dock target lost, repeated or blocked by another rope");
                Assert(!other.Receive(0, 0, 7, "snapshot"), "another rope lost its pending request");
            });
            Test("relocation mooring policy keeps surveyed server pier anchor stowed while retry is pending", () => {
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: true, hasRopes: false, connected: true,
                    identifiedServerBerth: true, mooredAtServerBerth: false, hasPendingServerRetry: false) ==
                    RelocationMooringOutcome.DropFallbackAnchor, "A pier arrival without a rope component needs an anchor");
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: true, hasRopes: true, connected: true,
                    identifiedServerBerth: true, mooredAtServerBerth: false, hasPendingServerRetry: true) ==
                    RelocationMooringOutcome.KeepAnchorStowed,
                    "pending surveyed pier mooring retry must keep anchor stowed and skip RecoveryPort Berth 0");
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: true, hasRopes: true, connected: true,
                    identifiedServerBerth: true, mooredAtServerBerth: true, hasPendingServerRetry: false) ==
                    RelocationMooringOutcome.KeepAnchorStowed,
                    "already moored surveyed pier keeps anchor stowed");
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: true, hasRopes: true, connected: true,
                    identifiedServerBerth: true, mooredAtServerBerth: false, hasPendingServerRetry: false) ==
                    RelocationMooringOutcome.DropFallbackAnchor,
                    "surveyed server berth without mooring or retry drops fallback anchor instead of wrong RecoveryPort Berth 0");
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: true, hasRopes: true, connected: false,
                    identifiedServerBerth: false, mooredAtServerBerth: false, hasPendingServerRetry: false) ==
                    RelocationMooringOutcome.TryRecoveryPortFallback,
                    "offline recovery may still use RecoveryPort bollards");
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: true, hasRopes: true, connected: true,
                    identifiedServerBerth: false, mooredAtServerBerth: false, hasPendingServerRetry: false) ==
                    RelocationMooringOutcome.TryRecoveryPortFallback,
                    "unsurveyed mod port may still fall back to in-range RecoveryPort bollards");
                Assert(VesselRelocationMooringPolicy.Resolve(usePier: false, hasRopes: true, connected: true,
                    identifiedServerBerth: true, mooredAtServerBerth: false, hasPendingServerRetry: false) ==
                    RelocationMooringOutcome.ApplyRequestedAnchor,
                    "anchorage relocation applies authoritative anchor state");
                Assert(VesselRelocationMooringPolicy.IsRecoveryPortBollardInRange(20f * 20f) &&
                    !VesselRelocationMooringPolicy.IsRecoveryPortBollardInRange(25f * 25f),
                    "RecoveryPort fallback bollard distance guard rejects distant Berth 0 bollards");

                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    MethodDefinition Find(string typeName, string methodName) => plugin.MainModule.Types
                        .Single(t => t.Name == typeName).Methods.Single(m => m.Name == methodName);
                    bool Calls(MethodDefinition m, string callee) =>
                        m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == callee);

                    var tickInWorld = Find("VesselHandoverClient", "TickInWorld");
                    var takeoverMoorings = Find("VesselHandoverClient", "ApplyTakeoverMoorings");
                    var captureCheckpoint = Find("BubbleClientController", "CaptureCheckpoint");
                    var finishMooring = Find("VesselRelocationRunner", "FinishMooring");
                    Assert(Calls(tickInWorld, "IsRelocatingBoat"),
                        "VesselHandoverClient.TickInWorld must defer promotion while a vessel relocation is active");
                    Assert(Calls(takeoverMoorings, "ClearNeedsInitialDockMooring"),
                        "VesselHandoverClient.ApplyTakeoverMoorings must clear stale NeedsInitialDockMooring once sailed away");
                    var farStates = Find("BubbleClientController", "SendFarBoatStatesNow");
                    foreach (var publisher in new[] { captureCheckpoint, farStates })
                        Assert(Calls(publisher, "IsRelocatingBoat") && Calls(publisher, "BlocksVesselPublication") &&
                            !Calls(publisher, "HasPendingInitialOrHandoverMooring"),
                            publisher.Name + " must wait for settling but allow indefinite handover retries");
                    var dockRetry = Find("BubbleClientController", "ProcessRelocatedPierMoorings");
                    Assert(Calls(Find("BubbleClientController", "Tick"), "ProcessRelocatedPierMoorings") &&
                        Calls(dockRetry, "CanSimulateBoatForRelocation") && Calls(dockRetry, "ApplyInitialStarterDockMooring"),
                        "A berth assigned before clone creation must retry once the matching lease and hull are ready");
                    var subsystems = Find("BubbleClientController", "ApplyBoatSubsystems");
                    Assert(subsystems.Body.Instructions.Count(i => i.Operand is ParameterDefinition p &&
                        p.Name == "preserveAnchor") >= 2 &&
                        subsystems.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Isinst &&
                        i.Operand is TypeReference type && type.Name == "RopeControllerAnchor"),
                        "A delayed cold wake must preserve both the fallback anchor and its paid-out rope");
                    var dispatch = Find("CoopBehaviour", "HandleVesselLifecycleState");
                    int FirstCall(string name) => dispatch.Body.Instructions.First(i =>
                        i.Operand is MethodReference r && r.Name == name).Offset;
                    Assert(FirstCall("ReleaseIncomingMoorings") < FirstCall("SnapSlavedVesselImmediate") &&
                        FirstCall("ReleaseIncomingMoorings") < FirstCall("StartVesselRelocation"),
                        "Incoming tow lines must be released before both observer and rider relocation");
                    Assert(Calls(finishMooring, "Resolve") && Calls(Find("BoatCloneMooringAnchorBinder", "CanAttach"), "IsRecoveryPortBollardInRange") &&
                        finishMooring.Body.Instructions.Count(i => i.Operand is MethodReference c && c.Name == "CanAttach") == 2,
                        "Both recovery bollards need distance and free-rope checks before native attachment");
                    Assert(Calls(finishMooring, "HasAttachedLine") && !Calls(finishMooring, "AnyRopeMoored") &&
                        Calls(Find("VesselRelocationRunner", "HasAttachedLine"), "get_connectedBody"),
                        "A set anchor alone cannot confirm a live mooring spring");
                    Assert(Calls(takeoverMoorings, "RecordInitialDockAttempt") &&
                        Calls(Find("BubbleClientController", "ProcessPendingColdWakeups"), "RecordInitialDockAttempt"),
                        "Both promotion paths must retain refused dock attempts");

                    var npcApply = Find("NpcBoatPatches", "Apply");
                    var patchUpdateKinematic = Find("NpcBoatPatches", "TryPatchUpdateKinematic");
                    var preUpdateKinematic = Find("NpcBoatPatches", "PreUpdateKinematic");
                    var postUpdateKinematic = Find("NpcBoatPatches", "PostUpdateKinematic");
                    Assert(Calls(npcApply, "TryPatchUpdateKinematic") &&
                        patchUpdateKinematic.Body.Instructions.Any(i => i.Operand as string == "PreUpdateKinematic") &&
                        patchUpdateKinematic.Body.Instructions.Any(i => i.Operand as string == "PostUpdateKinematic"),
                        "NpcBoatPatches.Apply must patch both PreUpdateKinematic and PostUpdateKinematic unconditionally");
                    Assert(preUpdateKinematic.Parameters.Any(p => p.Name == "__state" && p.IsOut) &&
                        postUpdateKinematic.Parameters.Any(p => p.Name == "__state") &&
                        Calls(postUpdateKinematic, "RebindForBody"),
                        "NpcBoatPatches UpdateKinematic hooks must pass per-call __state and rebind mooring springs on unfreeze");

                    var applyInitialDock = Find("MooringSync", "ApplyInitialStarterDockMooring");
                    Assert(Calls(applyInitialDock, "BeginDockWait") &&
                        Calls(Find("MooringSync", "ApplyHandoverMoorings"), "BeginDockWait"),
                        "New dock attempts must preserve a running kinematic timeout");
                    Assert(Calls(applyInitialDock, "FinishPostAttachPhysics"),
                        "MooringSync.ApplyInitialStarterDockMooring immediate-attach path must clear BoatHorizon cooldown or rebind springs");
                }
            });
            Test("repeating patch faults use log budget", () => {
                var sink = new ManualLogSource("RuntimeSmoke"); int lines = 0;
                sink.LogEvent += (sender, e) => lines++;
                var log = new CoopLog(sink, false); var repeat = new CoopLog.Repeat();
                for (int i = 0; i < 1000; i++) PatchGuard.Run(() => { throw new Exception("injected"); }, e => log.ReportError("patch", e.Message, ref repeat));
                Assert(repeat.Occurrences == 1000 && lines <= 12, "silent log flood: " + lines);
                lines = 0; log.Enabled = true;
                for (int i = 0; i < 1000; i++) log.ReportError("patch", "injected", ref repeat);
                Assert(lines == 6, "enabled throttle: " + lines);
            });
            Test("the report keeps the last log lines while logging is off, and writes none of them", () => {
                var sink = new ManualLogSource("RuntimeSmoke"); int lines = 0;
                sink.LogEvent += (sender, e) => lines++;
                var log = new CoopLog(sink, false);
                for (int i = 0; i < 1000; i++) log.LogInfo("line " + i);
                log.LogWarning(new string('w', 1000));
                string[] trail = log.TrailSnapshot();
                Assert(lines == 0, "written with logging off: " + lines);
                Assert(trail.Length == 400 && trail[0].EndsWith(" INFO line 601") && trail[398].EndsWith(" INFO line 999"), "the last lines, oldest first");
                Assert(trail[399].Contains(" WARN www") && trail[399].Length < 330, "a long line is cut");
                Assert(log.RecentSnapshot().Length == 1, "information does not push warnings out of the short list");
            });
            Test("a mod that did not start names the game version, or the reason on a supported one", () => {
                string old = SailwindCoop.Runtime.StartupText.Describe("0.39", "TypeLoadException: Could not load type\nstack");
                Assert(old.Contains("needs Sailwind 0.41.1 or 1.0.7") && old.Contains("this game is 0.39") &&
                    old.Contains("Update the game") && !old.Contains("TypeLoad"), old);
                string olderMinor = SailwindCoop.Runtime.StartupText.Describe("0.41", "fault");
                Assert(olderMinor.Contains("needs Sailwind 0.41.1 or 1.0.7") && olderMinor.Contains("Update the game"), olderMinor);
                string newer = SailwindCoop.Runtime.StartupText.Describe("1.1", "TypeLoadException: Could not load type\nstack");
                Assert(newer.Contains("built for Sailwind 1.0.7") && newer.Contains("this game is 1.1") &&
                    newer.Contains("Update Sailwind Co-op") && !newer.Contains("Update the game") && !newer.Contains("TypeLoad"), newer);
                string newerPatch = SailwindCoop.Runtime.StartupText.Describe("1.0.71", "fault");
                Assert(newerPatch.Contains("fault") && !newerPatch.Contains("Update"), newerPatch);
                string newerMajor = SailwindCoop.Runtime.StartupText.Describe("2.0", "fault");
                Assert(newerMajor.Contains("built for Sailwind 1.0.7") && newerMajor.Contains("Update Sailwind Co-op"), newerMajor);
                foreach (string supportedVer in new[] { "0.41.1", "0.41.1b", "0.41.1.0", "0.41.10", "1.0", "1.0b", "v1.0", "1.0.1", "1.0.1-beta", "1.0.6", "1.0.7" })
                {
                    string ok = SailwindCoop.Runtime.StartupText.Describe(supportedVer, "TypeLoadException: Could not load type\nstack");
                    Assert(ok.Contains("(" + supportedVer + ")") && ok.Contains("TypeLoadException: Could not load type") &&
                        !ok.Contains("stack") && !ok.Contains("Update"), supportedVer + " -> " + ok);
                }
                string unknown = SailwindCoop.Runtime.StartupText.Describe(null, null);
                Assert(unknown.Contains("needs Sailwind 0.41.1 or 1.0.7") && unknown.Contains("this game is unknown") &&
                    unknown.Contains("Check that your game and mod versions match"), unknown);
                string unparseable = SailwindCoop.Runtime.StartupText.Describe("dev", null);
                Assert(unparseable.Contains("needs Sailwind 0.41.1 or 1.0.7") && unparseable.Contains("this game is dev") &&
                    unparseable.Contains("Check that your game and mod versions match"), unparseable);
                string bareInt = SailwindCoop.Runtime.StartupText.Describe("1", "fault");
                Assert(bareInt.Contains("needs Sailwind 0.41.1 or 1.0.7") && bareInt.Contains("this game is 1") &&
                    bareInt.Contains("Check that your game and mod versions match"), bareInt);
                foreach (string badVer in new[] { "1.0.1.2.3", "1.0.1..2", "0.41.1..2", "1.0.", "1.0--beta", "1.0-a--beta", "1.0.1/bad", "1.0.1.99999999999" })
                {
                    string rejected = SailwindCoop.Runtime.StartupText.Describe(badVer, "fault");
                    Assert(rejected.Contains("needs Sailwind 0.41.1 or 1.0.7") &&
                        rejected.Contains("Check that your game and mod versions match") &&
                        !rejected.Contains("fault"), badVer + " -> " + rejected);
                }
                string dirtySupported = SailwindCoop.Runtime.StartupText.Describe("1.0\n\u202E\u2028beta", "fault");
                Assert(dirtySupported.Contains("(1.0 beta)") && !dirtySupported.Contains("\u202E") &&
                    !dirtySupported.Contains("\u2028") && dirtySupported.Contains("fault"), dirtySupported);
                string dirtyInvalid = SailwindCoop.Runtime.StartupText.Describe("1.0/bad\n\u202E\u2028evil", "fault");
                Assert(dirtyInvalid.Contains("this game is 1.0/bad evil") &&
                    dirtyInvalid.Contains("Check that your game and mod versions match") &&
                    !dirtyInvalid.Contains("\u202E") && !dirtyInvalid.Contains("\u2028"), dirtyInvalid);
                Assert(SailwindCoop.Runtime.StartupText.Describe("v0.39", "fault").Contains("Update the game"), "prefixed older");
                string patchAfterOneZero = SailwindCoop.Runtime.StartupText.DescribeFor("1.0", "1.0.1", "fault");
                Assert(patchAfterOneZero.Contains("built for Sailwind 1.0") && patchAfterOneZero.Contains("Update Sailwind Co-op") &&
                    !patchAfterOneZero.Contains("Update the game"), patchAfterOneZero);
                string zeroFortyOneTen = SailwindCoop.Runtime.StartupText.DescribeFor("0.41.1", "0.41.10", "fault");
                Assert(zeroFortyOneTen.Contains("built for Sailwind 0.41.1") && zeroFortyOneTen.Contains("Update Sailwind Co-op") &&
                    !zeroFortyOneTen.Contains("Update the game"), zeroFortyOneTen);
                string shortOneZero = SailwindCoop.Runtime.StartupText.DescribeFor("1.0.0", "1.0", "fault\nstack");
                Assert(shortOneZero.Contains("(1.0)") && shortOneZero.Contains("fault") && !shortOneZero.Contains("Update the game"), shortOneZero);
            });
            Test("the step signal fits beside the hand bits, and steps follow the distance walked", () => {
                for (int ground = 0; ground <= 5; ground++)
                    foreach (bool water in new[] { false, true })
                    {
                        byte bits = StepSignal.Pack((StepGround)ground, water);
                        Assert((bits & 0x07) == 0 && (bits & 0x80) == 0, "outside its bits: " + bits);
                        Assert(StepSignal.Ground((byte)(bits | 0x07)) == (StepGround)ground && StepSignal.Swims(bits) == water, "round trip " + ground);
                    }
                Assert(StepSignal.Ground(0x38) == StepGround.None, "an unknown ground is no ground");

                var walk = new StepCadence(); int steps = 0;
                for (int i = 0; i < 100; i++) if (walk.Advance(StepGround.Wood, 2f, 0.05f, 1.6f, 6f)) steps++;
                Assert(steps == 6, "10 m at 1.6 m a step: " + steps);
                for (int i = 0; i < 100; i++) Assert(!walk.Advance(StepGround.Wood, 0f, 0.05f, 1.6f, 6f), "standing still");
                Assert(!walk.Advance(StepGround.None, 3f, 0.05f, 1.6f, 6f), "in the air");
                Assert(walk.Advance(StepGround.Sand, 0f, 0.05f, 1.6f, 6f), "landing is a step");
                Assert(!walk.Advance(StepGround.Sand, 0f, 0.05f, 1.6f, 6f), "one step for one landing");
                Assert(!new StepCadence().Advance(StepGround.Wood, 0f, 0.05f, 1.6f, 6f), "an avatar that appears standing has not landed");
                var fast = new StepCadence(); steps = 0;
                for (int i = 0; i < 20; i++) if (fast.Advance(StepGround.Stone, 60f, 0.05f, 1.6f, 6f)) steps++;
                Assert(steps == 3, "speed is capped: " + steps);
            });

            Test("a winch crank follows the rope length, the hand, and refuses a jump", () => {
                // The game (GPButtonRopeWinch.DeltaToLength) turns a crank turn into a length:
                // currentLength -= deltaRotation / 360 / gearRatio. The mod must invert exactly that.
                float gear = 5f, length = 0.6f;
                foreach (float turn in new[] { -400f, -90f, -7.5f, -0.5f, 0f, 0.5f, 7.5f, 90f, 359f, 400f })
                {
                    float after = length - turn / 360f / gear;
                    Assert(Math.Abs(WinchCrank.Turn(after - length, gear) - turn) < 0.001f, "turn " + turn + " is not inverted");
                }
                Assert(WinchCrank.Turn(-0.01f, gear) > 0f, "pulling the rope in must turn the crank the way the game does");
                Assert(WinchCrank.Turn(0f, gear) == 0f, "a rope that did not move must not turn the crank");

                // A rope length that arrives as packets must become motion on every frame, not a step
                // per packet: a 20 Hz stream is 25° at 500 °/s, and a max-speed chase would close that
                // inside one frame and leave the handle standing still for the rest of the interval.
                Assert(WinchCrank.Chase(0f, 25f, 0.016f) < 12f, "a packet-sized step is closed in one frame");
                Assert(WinchCrank.Chase(0f, 25f, 0.016f) > 1f, "a packet-sized step does not start moving");
                Assert(WinchCrank.Chase(0f, -25f, 0.016f) > -12f && WinchCrank.Chase(0f, -25f, 0.016f) < -1f, "the approach is symmetric");
                Assert(WinchCrank.Chase(3f, 3f, 0.016f) == 3f && WinchCrank.Chase(7f, 7f, 0f) == 7f, "a still or paused crank stays put");
                Assert(WinchCrank.Chase(0f, WinchCrank.SnapDegrees / 2f, 0.016f) == WinchCrank.SnapDegrees / 2f, "the last fraction of a degree is not closed");
                {
                    // A second of a 20 Hz stream at 500 °/s: every frame moves, and no packet shows up
                    // as a step of its own.
                    var stream = new CrankState();
                    stream.Bind(0.5f, 0f);
                    stream.Advance(0.5f, false, 0f, 0.016f, gear, out _);      // the first length is a reference
                    float due = 0.05f, supplied = 0.5f, previous = 0f, biggest = 0f;
                    int still = 0;
                    for (int frame = 0; frame < 60; frame++)
                    {
                        due += 0.016f;
                        if (due >= 0.05f) { due = 0f; supplied -= 500f / 20f / 360f / gear; }
                        bool wrote = stream.Advance(supplied, false, 0f, 0.016f, gear, out float moved) == CrankStep.Moved;
                        if (wrote) { biggest = Math.Max(biggest, Math.Abs(moved - previous)); previous = moved; }
                        else if (frame > 2) still++;
                    }
                    Assert(still <= 1, "the handle stood still between packets: " + still + " frames");
                    Assert(biggest < 12f, "a packet still showed up as a step of " + biggest + " degrees");
                    Assert(stream.Angle > 100f, "the crank did not follow the stream at all: " + stream.Angle);
                }
                Assert(WinchCrank.Chase(0f, 1000f, 0.016f) < 400f && WinchCrank.Chase(0f, 1000f, 0.016f) > 200f, "a jump is approached, not jumped");
                Assert(WinchCrank.Chase(0f, 1000f, 0.5f) > 999f, "a long frame does not converge");

                // GetRotationDelta's own reading of localEulerAngles.z, and the jump a refit is not a turn.
                Assert(WinchCrank.Fold(0f) == 0f && WinchCrank.Fold(180f) == -180f, "fold at the half turn");
                Assert(Math.Abs(WinchCrank.Fold(359f) + 1f) < 0.001f && Math.Abs(WinchCrank.Fold(271f) + 89f) < 0.001f, "fold past the turn");
                Assert(WinchCrank.JumpLength > 0.1f && WinchCrank.JumpLength < 0.5f, "the jump threshold is a length, not a turn");

                // The angle is measured from the bound pose, never from localEulerAngles: a handle that
                // stands at 90 degrees must not snap by 90 on its first turn after a jump.
                var crank = new CrankState();
                crank.Bind(0.5f, WinchCrank.Fold(90f));
                Assert(crank.Advance(0.9f, false, 90f, 0.016f, gear, out _) == CrankStep.Idle, "a join is a turn");
                Assert(crank.Angle == 0f && crank.Target == 0f, "the join moved the handle: " + crank.Angle);
                Assert(crank.Advance(0.89f, false, 90f, 0.016f, gear, out float pose) == CrankStep.Moved, "a turn was not driven");
                Assert(Math.Abs(crank.Target - 18f) < 0.001f, "the turn is not measured from the bound pose: " + crank.Target);
                Assert(pose > 0f && pose < 18f, "the approach started at the wrong end: " + pose);
                crank.Seen = 90f + pose;

                // Frames without a new packet keep closing the gap (the 20 Hz stutter this replaces),
                // and once there it converges and writes nothing.
                int caughtUp = 0;
                while (crank.Advance(0.89f, false, 90f + crank.Angle, 0.016f, gear, out float moved) == CrankStep.Moved && caughtUp < 200)
                {
                    caughtUp++;
                    Assert(moved > 0f && moved < 18f, "the approach overshot: " + moved);
                }
                Assert(caughtUp > 1, "a packet-sized turn was closed in one frame");
                Assert(caughtUp < 100, "the approach never converged");
                Assert(Math.Abs(crank.Angle - 18f) < 0.06f, "the approach stopped short: " + crank.Angle);
                Assert(crank.Advance(0.89f, false, 90f + crank.Angle, 0.016f, gear, out _) == CrankStep.Idle, "an idle crank wrote a pose");

                // A jump (a load, a resync, a refit) is not a turn, and it keeps the
                // handle where it stands instead of snapping it to the new length.
                var rolled = new CrankState();
                rolled.Bind(1f, 0f);
                Assert(rolled.Advance(1f, false, 0f, 0.016f, gear, out _) == CrankStep.Idle, "the first length turned the crank");
                Assert(rolled.Advance(0f, false, 0f, 0.016f, gear, out _) == CrankStep.Idle, "a rolled-up sail turned the crank");
                Assert(rolled.Angle == 0f && rolled.Target == 0f, "the jump left a pending turn: " + rolled.Target);

                // The hand: turns are followed through the transform, whole turns kept, and letting go
                // carries on from there instead of from a derived angle.
                var hand = new CrankState();
                hand.Bind(0.5f, 0f);
                Assert(hand.Advance(0.5f, true, 0f, 0.016f, gear, out _) == CrankStep.Followed, "a held crank was driven");
                hand.Seen = 0f;
                Assert(hand.Advance(0.5f, true, 170f, 0.016f, gear, out _) == CrankStep.Followed, "a held crank was driven");
                hand.Seen = 170f;
                Assert(hand.Advance(0.5f, true, -170f, 0.016f, gear, out _) == CrankStep.Followed, "a held crank was driven");
                hand.Seen = WinchCrank.Fold(-170f);
                Assert(Math.Abs(hand.Angle - 190f) < 0.001f, "a whole turn across the fold was lost: " + hand.Angle);
                Assert(Math.Abs(hand.Target - hand.Angle) < 0.001f, "a held crank kept a target of its own");
                Assert(hand.Advance(0.49f, false, -170f, 0.016f, gear, out float release) == CrankStep.Moved, "letting go did not follow the length");
                Assert(release > 190f && release < 208f, "letting go did not continue from the hand: " + release);

                // A session of cranking folds whole turns out of the accumulator, and the rotation the
                // angle means stays: a float keeps sub-degree precision only below a few million degrees.
                var many = new CrankState();
                many.Bind(0.5f, 0f);
                float turned = 0f;
                for (int i = 0; i < 500; i++)
                {
                    turned = WinchCrank.Fold(turned + 100f);
                    many.Advance(0.5f, true, turned, 0.016f, gear, out _);
                    many.Seen = turned;
                }
                Assert(Math.Abs(many.Angle) <= 10000f + 200f, "the crank accumulator grew unbounded: " + many.Angle);
                Assert(Math.Abs(WinchCrank.Fold(many.Angle - 50000f)) < 0.01f, "folding whole turns lost the rotation: " + many.Angle);
            });
            SocialAndConnectTests.Run(Test, Assert, dir);
            SailwindCoop.RuntimeSmoke.AvatarAppearanceTests.Run(Test, Assert, dir);
            SailwindCoop.RuntimeSmoke.AvatarAnimationTests.Run(Test, Assert);
            SailwindCoop.RuntimeSmoke.BeltWaterToolAnimationTests.Run(Test, Assert);
            SailwindCoop.RuntimeSmoke.VoiceChatTests.Run(Test, Assert, dir);
            SailwindCoop.RuntimeSmoke.AmbientSoundGuardTests.Run(Test, Assert);
            Test("HMS Leopard cutter observer uses reliable lifecycle and current simulator", VerifyLeopardCutterClientWiring);
            Test("compiled plugin DLL is up to date with project sources", VerifyPluginFreshness);
            Test("installed game contains all hot-path reflected fields and methods", VerifyGameReflectionTargets);
            Test("native settings swap uses the verified legacy or instant signature without reopening the pause session", VerifyNativeSettingsPageToggle);
            RunNativeTitleMenuTests();
            RunBetterFishingPrefabAliasTests();
            RunInstrumentAuthorityTests();
            RunKemyDedicatedTests();
            RunPostalKemyReleaseTests();
            Test("startup notice reports the real fault for compatible patch families", VerifyStartupTextForNativePatchFamily);
            Test("WorldOwned parity covers StoveHeat and MugHeat across all 4 comparison/copy paths", () => {
                var host = new ItemDetails
                {
                    HasStove = true, StoveHeat = 1.75f,
                    HasMug = true, MugHeat = 0.85f,
                };
                var guest = new ItemDetails
                {
                    HasStove = true, StoveHeat = 0.1f,
                    HasMug = true, MugHeat = 0.05f,
                };
                Assert(!host.Equals(guest, ageing: true), "Equals(ageing: true) ignored StoveHeat/MugHeat");
                Assert(host.Equals(guest, ageing: false), "Equals(ageing: false) should ignore world-owned heats");
                Assert(ItemAgeing.Heat(guest.StoveHeat, host.StoveHeat), "ItemAgeing.Heat missed StoveHeat step");
                Assert(ItemAgeing.Heat(guest.MugHeat, host.MugHeat), "ItemAgeing.Heat missed MugHeat step");
                guest.TakeWorldOwned(host);
                Assert(guest.StoveHeat.Equals(host.StoveHeat), "TakeWorldOwned did not copy StoveHeat");
                Assert(guest.MugHeat.Equals(host.MugHeat), "TakeWorldOwned did not copy MugHeat");
                Assert(host.Equals(guest, ageing: true), "TakeWorldOwned left mismatch on world-owned fields");
            });
            Test("A second writer cannot replace an unresolved operation journal", () => {
                string dir = Path.Combine(Path.GetTempPath(), "sw-status-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string journal = Path.Combine(dir, "pending.bin");
                try
                {
                    AtomicSaveFile.WriteNew(journal, s => s.WriteByte(42));
                    ExpectFailure(() => AtomicSaveFile.WriteNew(journal, s => s.WriteByte(21)));
                    Assert(File.ReadAllBytes(journal).SequenceEqual(new byte[] { 42 }),
                        "exclusive publication preserves the first complete ticket");
                    Assert(Directory.GetFiles(dir).Length == 1, "failed publication removes only its own staging file");
                }
                finally
                {
                    File.Delete(journal);
                    Directory.Delete(dir);
                }
            });
            Test("AtomicSaveFile.WriteWorld preserves primary and backups on replace failure and handles stress", () => {
                string stressWorld = Path.Combine(dir, "stress-world.save");
                Func<int, string> stressBackup = index => Path.Combine(dir, "stress-world_backup" + index + ".save");
                File.WriteAllText(stressWorld, "world-0");
                for (int i = 1; i <= 5; i++) File.WriteAllText(stressBackup(i), "backup-" + i);
                // Lock backup(5) for read-only sharing (simulating AV/external lock during pre-replace rotation).
                using (var lockStream = new FileStream(stressBackup(5), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    ExpectFailure(() => AtomicSaveFile.WriteWorld(stressWorld, stressBackup, stream => {
                        byte[] data = Encoding.UTF8.GetBytes("locked-b5-attempt");
                        stream.Write(data, 0, data.Length);
                    }));
                }
                Assert(File.ReadAllText(stressWorld) == "world-0", "locked backup(5) failure altered primary world");
                for (int i = 1; i <= 5; i++)
                    Assert(File.ReadAllText(stressBackup(i)) == "backup-" + i, "locked backup(5) failure altered backup " + i);
                // Block backup(1) replacement with a directory to force backup step failure.
                string b1 = stressBackup(1);
                string savedB1 = File.ReadAllText(b1);
                File.Delete(b1);
                Directory.CreateDirectory(b1);
                ExpectFailure(() => AtomicSaveFile.WriteWorld(stressWorld, stressBackup, stream => {
                    byte[] data = Encoding.UTF8.GetBytes("corrupt-attempt");
                    stream.Write(data, 0, data.Length);
                }));
                Assert(File.ReadAllText(stressWorld) == "world-0", "failed WriteWorld altered primary world");
                for (int i = 2; i <= 5; i++)
                    Assert(File.ReadAllText(stressBackup(i)) == "backup-" + i, "failed WriteWorld altered backup " + i);
                Directory.Delete(b1, true);
                File.WriteAllText(b1, savedB1);
                for (int iter = 1; iter <= 10; iter++)
                {
                    int current = iter;
                    AtomicSaveFile.WriteWorld(stressWorld, stressBackup, stream => {
                        byte[] data = Encoding.UTF8.GetBytes("world-" + current);
                        stream.Write(data, 0, data.Length);
                    });
                }
                Assert(File.ReadAllText(stressWorld) == "world-10", "stress world final primary mismatch");
                Assert(File.ReadAllText(stressBackup(1)) == "world-9", "stress world backup 1 mismatch");
                Assert(File.ReadAllText(stressBackup(5)) == "world-5", "stress world backup 5 mismatch");
                Assert(Directory.GetFiles(dir, "*stress-world*.tmp").Length == 0, "stress WriteWorld leaked .tmp files");
                Assert(Directory.GetFiles(dir, "*stress-world*.prev").Length == 0, "stress WriteWorld leaked .prev files");
            });
            Test("AutoReconnect refuses RemoteConnectionClose across casings", () => {
                Assert(!AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "", "Disconnected: RemoteConnectionClose"),
                    "RemoteConnectionClose triggered reconnect");
                Assert(!AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "", "remoteconnectionclose"),
                    "lowercase RemoteConnectionClose triggered reconnect");
                Assert(AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "", "Disconnected: Timeout"),
                    "transient Timeout should allow reconnect");
            });
            Test("Chart and light sync use the composed session clock", VerifyM2ChartLightClock);
            Test("Chart and environment bind the real session route without a Classic carrier", VerifyM2ChartEnvironmentRoute);
            Test("Shop and wallet select WorldServer replay, snapshot and receipt first", VerifyM2ShopWalletRoutes);
            Test("Night shops replace every opening-hour read of the game", VerifyNightShopHours);
            Test("M2 wallet uses canonical balance and exact offers without a Classic carrier", VerifyM2WalletComposition);
            Test("Markets use the WorldServer economy without a mandatory Classic carrier", VerifyM2MarketRoute);
            Test("Mission offices are run by the market leader and shared with everybody", VerifySharedMissionOffices);
            Test("NPC and pet adapters use the composed clock and retain their wire routes", VerifyM2CompatSessionClock);
            Test("FurstMate retains unresolved purchases across conflicting legacy world frames", VerifyFurstMatePurchaseWorldConflict);
            Test("World interactions retain current door routes and fail closed for detached decks", VerifyM2WorldInteractions);
            Test("NetClock warmup snaps offset and RTT immediately to lowest RTT sample", () => {
                var clock = new NetClock();
                clock.OnReply(clientSendTick: 100, serverTick: 1000, now: 800); // rtt=700ms, offset=(1000+350)-800=550ms
                Assert(Math.Abs(clock.OffsetMs - 550.0) < 0.01, "first sample offset wrong: " + clock.OffsetMs);
                Assert(Math.Abs(clock.RttMs - 700.0) < 0.01, "first sample RttMs wrong: " + clock.RttMs);
                clock.OnReply(clientSendTick: 900, serverTick: 1460, now: 910); // rtt=10ms, offset=(1460+5)-910=555ms
                Assert(Math.Abs(clock.OffsetMs - 555.0) < 0.01, "warmup did not snap OffsetMs to lower RTT sample: " + clock.OffsetMs);
                Assert(Math.Abs(clock.RttMs - 10.0) < 0.01, "warmup did not snap RttMs to lower RTT sample: " + clock.RttMs);
                var zeroClock = new NetClock();
                zeroClock.OnReply(clientSendTick: 500, serverTick: 1500, now: 500); // rtt=0ms, offset=1000ms
                Assert(Math.Abs(zeroClock.OffsetMs - 1000.0) < 0.01 && Math.Abs(zeroClock.RttMs) < 0.01,
                    "zero-RTT sample mismatch: offset=" + zeroClock.OffsetMs + ", rtt=" + zeroClock.RttMs);
            });
            Test("Net layer stays isolated from Unity scene objects and Assembly-CSharp", VerifyNetLayerIsolation);
            Test("Hot-path pooling and cached reflection invariants stay wired", VerifyHotPathOptimizationInvariants);
            Test("Pooled receive types cannot be deferred without cloning", VerifyPooledDeferSafety);
            Test("production reliable channel routing and actor cargo cleanup invariants are wired", VerifyReliableAndActorInvariants);
            Test("OperationLedger enforces 1024 FIFO cap and evicts oldest entries", () => {
                var ledger = new OperationLedger<string>();
                for (int i = 1; i <= 1050; i++)
                {
                    Assert(ledger.TryBegin(1, (uint)i, "op-" + i, out _), "new key rejected at " + i);
                }
                for (int i = 1; i <= 26; i++)
                    Assert(!ledger.TryGet(1, (uint)i, out _), "oldest entry " + i + " was not evicted");
                for (int i = 27; i <= 1050; i++)
                    Assert(ledger.TryGet(1, (uint)i, out string val) && val == "op-" + i, "retained entry " + i + " lost");
            });
            Test("AudioOcclusionMath filters thin geometry, clusters walls, and muffles without muting", () => {
                Assert(!AudioOcclusionMath.IsLargeEnoughStructure(0.22f, 2.80f, 0.24f), "mast/post treated as wall");
                Assert(!AudioOcclusionMath.IsLargeEnoughStructure(0.10f, 0.12f, 4.00f), "railing bar treated as wall");
                Assert(!AudioOcclusionMath.IsLargeEnoughStructure(float.NaN, 2.0f, 2.0f), "NaN size accepted");
                Assert(AudioOcclusionMath.IsLargeEnoughStructure(0.08f, 2.20f, 3.50f), "cabin bulkhead rejected");
                Assert(AudioOcclusionMath.IsLargeEnoughStructure(0.95f, 0.06f, 1.15f), "deck hatch cover rejected");

                var buf = new float[] { 2.18f, 2.02f, 6.45f, 6.60f, -1f, float.NaN };
                Assert(AudioOcclusionMath.CountDistinctBarriers(buf, buf.Length) == 2, "bidirectional wall faces did not merge into 2 barriers");
                var singleWall = new float[] { 3.35f, 3.10f };
                Assert(AudioOcclusionMath.CountDistinctBarriers(singleWall, singleWall.Length) == 1, "two faces of one deck counted twice");

                var grazedIds = new int[] { 101, 101 };
                var grazedStarts = new float[] { 5.00f, 6.22f };
                var grazedEnds = new float[2];
                Assert(AudioOcclusionMath.CountDistinctBarriers(grazedIds, grazedStarts, grazedEnds, 2) == 1,
                    "grazing-angle entry/exit on one BoxCollider counted as 2 barriers");

                var nonConvexIds = new int[] { 0, 0 };
                var nonConvexStarts = new float[] { 2.00f, 8.00f };
                var nonConvexEnds = new float[2];
                Assert(AudioOcclusionMath.CountDistinctBarriers(nonConvexIds, nonConvexStarts, nonConvexEnds, 2) == 2,
                    "two distant walls on a non-convex room mesh collapsed into 1 barrier");

                var sortIds = new int[] { 302, 301 };
                var sortStarts = new float[] { 6.00f, 1.50f };
                var sortEnds = new float[2];
                Assert(AudioOcclusionMath.CountDistinctBarriers(sortIds, sortStarts, sortEnds, 2) == 2,
                    "unsorted two-box test failed");
                Assert(sortIds[0] == 301 && sortIds[1] == 302, "convexIds not permuted in lockstep during sort");

                var chainStarts = new float[] { 0.00f, 0.40f, 0.80f, 1.20f };
                Assert(AudioOcclusionMath.CountDistinctBarriers(chainStarts, chainStarts.Length) == 2,
                    "point hits chained across >0.60m without splitting");

                var boxChainIds = new int[] { 201, 201, 202, 202, 203, 203 };
                var boxChainStarts = new float[] { 0.00f, 0.05f, 0.60f, 0.65f, 1.20f, 1.25f };
                var boxChainEnds = new float[6];
                Assert(AudioOcclusionMath.CountDistinctBarriers(boxChainIds, boxChainStarts, boxChainEnds, 6) == 2,
                    "thin BoxCollider partitions chained unboundedly across >0.60m cumulative air gap");

                Assert(AudioOcclusionMath.IsDoorOrHatchName("trapdoor"), "trapdoor rejected");
                Assert(AudioOcclusionMath.IsDoorOrHatchName("CabinHatch"), "cabin hatch rejected");
                Assert(AudioOcclusionMath.IsDoorOrHatchName("gunport_lid"), "gunport lid rejected");
                Assert(AudioOcclusionMath.IsDoorOrHatchName("CabinDoor_L"), "cabin door rejected");
                Assert(AudioOcclusionMath.IsDoorOrHatchName("indoor_cabin_door"), "prefixed cabin door rejected");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("thatch_roof"), "thatch roof treated as hatch");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("ThatchRoof"), "ThatchRoof treated as hatch");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("outdoor_wall"), "outdoor wall treated as door");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("OUTDOOR_COL"), "uppercase outdoor treated as door");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("semiIndoor"), "semiIndoor treated as door");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("indoor_trigger"), "indoor trigger treated as door");
                Assert(!AudioOcclusionMath.IsDoorOrHatchName("door_frame_left"), "door frame treated as door");
                Assert(!AudioOcclusionMath.IsLargeEnoughStructure(0.05f, 0.06f, 2.0f, AudioOcclusionMath.MinDoorExtent),
                    "thin door trim accepted under MinDoorExtent");
                Assert(AudioOcclusionMath.IsLargeEnoughStructure(0.04f, 0.35f, 1.45f, AudioOcclusionMath.MinDoorExtent),
                    "split cabin door leaf rejected under MinDoorExtent");

                var lpf = new SailwindCoop.Voice.OnePoleLowPass(1500f, 48000);
                lpf.Prime(0.65f);
                float primedOut = lpf.ProcessSample(0.65f);
                Assert(Math.Abs(primedOut - 0.65f) < 0.001f, "OnePoleLowPass.Prime introduced a step discontinuity");

                Assert(AudioOcclusionMath.EvaluateCascadeTarget(false, true, true, true, 2) == 0f, "clear center ray occluded");
                Assert(AudioOcclusionMath.EvaluateCascadeTarget(true, false, false, true, 1) == 0f, "narrow pillar bypassed on both sides still occluded");
                Assert(Math.Abs(AudioOcclusionMath.EvaluateCascadeTarget(true, true, true, false, 1) - 0.20f) < 0.001f, "low bulwark target mismatch");
                Assert(Math.Abs(AudioOcclusionMath.EvaluateCascadeTarget(true, false, true, true, 1) - 0.45f) < 0.001f, "open hatch/door target mismatch");
                Assert(Math.Abs(AudioOcclusionMath.EvaluateCascadeTarget(true, true, true, true, 1) - 0.80f) < 0.001f, "single bulkhead target mismatch");
                Assert(Math.Abs(AudioOcclusionMath.EvaluateCascadeTarget(true, true, true, true, 2) - 1.00f) < 0.001f, "multi-barrier target mismatch");

                Assert(Math.Abs(AudioOcclusionMath.ComputeCutoffHz(0f) - 22000f) < 0.5f, "clear cutoff mismatch");
                Assert(AudioOcclusionMath.ComputeCutoffHz(0.45f) > 4000f && AudioOcclusionMath.ComputeCutoffHz(0.45f) < 5500f, "doorway cutoff out of band");
                Assert(AudioOcclusionMath.ComputeCutoffHz(0.80f) > 1200f && AudioOcclusionMath.ComputeCutoffHz(0.80f) < 1700f, "single-wall cutoff out of band");
                Assert(Math.Abs(AudioOcclusionMath.ComputeCutoffHz(1f) - 750f) < 0.5f, "max occlusion cutoff mismatch");

                Assert(Math.Abs(AudioOcclusionMath.ComputeVolumeGain(0f) - 1.0f) < 0.001f, "clear gain mismatch");
                Assert(Math.Abs(AudioOcclusionMath.ComputeVolumeGain(0.80f) - 0.58f) < 0.01f, "single-wall gain mismatch");
                Assert(Math.Abs(AudioOcclusionMath.ComputeVolumeGain(1.0f) - 0.45f) < 0.001f, "max occlusion gain mismatch");
                Assert(AudioOcclusionMath.ComputeVolumeGain(5.0f) >= AudioOcclusionMath.MinVolumeGain, "gain dropped below floor");

                Assert(Math.Abs(AudioOcclusionMath.AdjustForVoice(0.80f, true) - 0.68f) < 0.001f, "shout penetration mismatch");

                float s = 0f;
                for (int i = 0; i < 20; i++) s = AudioOcclusionMath.AdvanceSmoothed(s, 0.80f, 0.02f);
                Assert(Math.Abs(s - 0.80f) < 0.001f, "smoothing did not converge to target");
                for (int i = 0; i < 20; i++) s = AudioOcclusionMath.AdvanceSmoothed(s, 0f, 0.02f);
                Assert(s == 0f, "smoothing did not settle to exact zero for filter bypass");
            });
            Test("WorldAudioOcclusion uses non-alloc raycasts and keeps AudioLowPassFilter off VoiceSpeaker", VerifyAudioOcclusionWiring);
            Test("CoopSessionContext waits for assignments and revokes simulation on demotion and reset", () => {
                var ctx = new CoopSessionContext();
                void ExpectUnassigned() => Assert(!ctx.IsWorldAuthority && !ctx.IsBubbleLeader &&
                    !ctx.SimulatesBoat(10) && !ctx.DrivesRemoteBoat(10) && !ctx.SimulatesItem(1, 10) &&
                    !ctx.SimulatesItem(1, ushort.MaxValue), "idle context cannot authorize simulation or playback");
                ExpectUnassigned();

                ctx.ApplyBubbleAssign(bubbleId: 7, bubbleEpoch: 4, leaderNetId: 3, localNetId: 3,
                    simulatedBoats: new ushort[] { 12, 19 }, slavedBoats: null, isDedicatedClient: true);
                Assert(ctx.IsDedicatedClient && !ctx.IsWorldAuthority && ctx.IsBubbleLeader && ctx.ActiveBubbleId == 7 && ctx.ActiveBubbleEpoch == 4,
                    "dedicated leader mode");
                Assert(ctx.SimulatesBoat(12) && ctx.SimulatesBoat(19) && !ctx.SimulatesBoat(25), "simulated boats subset");
                Assert(!ctx.DrivesRemoteBoat(12) && ctx.SimulatesItem(500, 19) && ctx.SimulatesItem(501, ushort.MaxValue), "leader items");

                // Stale epoch must be ignored
                ctx.ApplyBubbleAssign(bubbleId: 7, bubbleEpoch: 3, leaderNetId: 9, localNetId: 3,
                    simulatedBoats: null, slavedBoats: new ushort[] { 12 }, isDedicatedClient: true);
                Assert(ctx.ActiveBubbleEpoch == 4 && ctx.SimulatesBoat(12), "stale BubbleAssign must be dropped");

                // Newer epoch transitions local node to BubbleMember
                ctx.ApplyBubbleAssign(bubbleId: 7, bubbleEpoch: 5, leaderNetId: 9, localNetId: 3,
                    simulatedBoats: null, slavedBoats: new ushort[] { 12, 19 }, isDedicatedClient: true);
                Assert(!ctx.IsBubbleLeader && !ctx.SimulatesBoat(12) && ctx.DrivesRemoteBoat(12) && !ctx.SimulatesItem(500, 19),
                    "demotion to member should slave boats");

                // Switching to a newly spawned bubble resets per-bubble epoch (e.g. Epoch 5 -> Bubble 8 Epoch 1 on Split)
                bool switchedBubble = ctx.ApplyBubbleAssign(bubbleId: 8, bubbleEpoch: 1, leaderNetId: 3, localNetId: 3,
                    simulatedBoats: new ushort[] { 20 }, slavedBoats: null, isDedicatedClient: true);
                Assert(switchedBubble && ctx.ActiveBubbleId == 8 && ctx.ActiveBubbleEpoch == 1 && ctx.IsBubbleLeader && ctx.SimulatesBoat(20),
                    "cross-bubble assign must accept fresh BubbleEpoch=1");

                // Stale same-bubble epoch rejected without mutating authority/leader
                bool staleAccepted = ctx.ApplyBubbleAssign(bubbleId: 8, bubbleEpoch: 0, leaderNetId: 99, localNetId: 3,
                    simulatedBoats: null, slavedBoats: new ushort[] { 20 }, isDedicatedClient: true);
                Assert(!staleAccepted && ctx.ActiveBubbleEpoch == 1 && ctx.IsBubbleLeader && ctx.SimulatesBoat(20),
                    "stale same-bubble ApplyBubbleAssign must return false and preserve state");

                ctx.Reset();
                Assert(!ctx.HasBubbleAssignment && !ctx.IsDedicatedClient && ctx.ActiveBubbleId == 0, "reset clears bubble assignment");
                ExpectUnassigned();
            });
            Test("A handover snapshot is valid only during uninterrupted local simulation of its boat", () => {
                var ctx = new CoopSessionContext();
                void Assign(uint epoch, bool localLeader, params ushort[] simulated) =>
                    ctx.ApplyBubbleAssign(7, epoch, localLeader ? 3u : 9u, 3, simulated, null, true);

                Assign(4, true, 12, 19);
                Assign(5, true, 12, 19);
                Assert(ctx.CanApplyVesselHandover(12, 4), "Membership-only epoch must preserve an in-flight handover");
                Assert(!ctx.CanApplyVesselHandover(12, 6), "Future snapshot must wait for its assignment");
                Assign(6, true, 19);
                Assign(7, true, 12, 19);
                Assert(!ctx.CanApplyVesselHandover(12, 4) && ctx.CanApplyVesselHandover(19, 4),
                    "Leaving and re-entering the boat assignment invalidates only its old snapshots");
                Assign(8, false);
                Assign(9, true, 12, 19);
                Assert(!ctx.CanApplyVesselHandover(19, 4) && ctx.CanApplyVesselHandover(19, 9),
                    "A new leadership term invalidates snapshots queued in the previous term");
            });
            Test("CrestPhaseMath preserves origin-invariant wave phase and limits slew rate to 0.35 rad/s", () => {
                float wavelength = 42.5f;
                float windDir = 35f;
                float angleDeg = -18f;
                float oAx = 2000f, oAz = -3000f;
                float oBx = -1000f, oBz = 4000f;
                float xReal = 12345.6f, zReal = -8765.4f;

                float phiA = 1.75f;
                float phiBTarget = CrestPhaseMath.ComputeOriginAdjustedTargetPhase(
                    phiA, wavelength, windDir, angleDeg, oAx - oBx, oAz - oBz);

                CrestPhaseMath.ComputeWaveVectorXZ(wavelength, windDir, angleDeg, out float kx, out float kz);
                float waveA = (float)Math.Cos(kx * (xReal + oAx) + kz * (zReal + oAz) + phiA);
                float waveB = (float)Math.Cos(kx * (xReal + oBx) + kz * (zReal + oBz) + phiBTarget);
                Assert(Math.Abs(waveA - waveB) < 1e-4f, "origin-shifted Gerstner cosine diverged: " + waveA + " vs " + waveB);

                float wrapErr = CrestPhaseMath.ShortestPhaseError(0.05f, CrestPhaseMath.TwoPi - 0.05f);
                Assert(Math.Abs(wrapErr - 0.10f) < 1e-4f, "expected +0.10 shortest wrap error, got " + wrapErr);

                float slew = CrestPhaseMath.SlewPhase(0.2f, 2.0f, 1.0f, CrestPhaseMath.DefaultMaxSlewRadPerSec);
                Assert(Math.Abs(slew - (0.2f + CrestPhaseMath.DefaultMaxSlewRadPerSec)) < 1e-4f,
                    "expected 1s step bounded to 0.35 rad/s, got " + slew);

                float[] localPhases = { 0.1f, 3.1f };
                float[] leaderPhases = { phiA, 2.4f };
                int touched = CrestPhaseMath.SlewPhaseArray(
                    localPhases, leaderPhases, 0, 2,
                    new[] { wavelength, 18f },
                    new[] { angleDeg, 22f },
                    windDir, oAx - oBx, oAz - oBz,
                    dt: 0.2f, maxSlewRadPerSec: CrestPhaseMath.DefaultMaxSlewRadPerSec,
                    out float maxErr);
                Assert(touched == 2 && maxErr > 0f, "expected SlewPhaseArray to advance both components");
            });
            Test("TradeWorldIdentity derives deterministic trade world GUID for WorldId strings and DiceJournal association", () => {
                Guid g1 = TradeWorldIdentity.Derive("dedicated-world-alpha");
                Guid g2 = TradeWorldIdentity.Derive("dedicated-world-alpha");
                Guid g3 = TradeWorldIdentity.Derive("dedicated-world-beta");
                Assert(g1 != Guid.Empty && g1 == g2 && g1 != g3, "TradeWorldIdentity determinism or distinctness failed");
                Assert(TradeWorldIdentity.Derive("") == Guid.Empty && TradeWorldIdentity.Derive("   ") == Guid.Empty,
                    "empty or whitespace WorldId must return Guid.Empty");

                string rawGuid = "1234567890abcdef1234567890abcdef";
                Assert(TradeWorldIdentity.Derive(rawGuid) == Guid.Parse(rawGuid),
                    "TradeWorldIdentity should preserve explicit non-empty Guid WorldId");

                var modData = new Dictionary<string, string> { { DiceJournal.SaveKey, g1.ToString("N") } };
                Assert(DiceJournal.Associate(modData) == g1, "DiceJournal.Associate did not preserve derived world GUID");
            });
            Test("Dedicated parity wiring emits FarBoatState, resets client resyncs, derives trade world GUID, and restores slot state on teardown", VerifyDedicatedParityWiring);
            Test("Blocks 1-4 architecture invariants (compat SessionGateway migration, EmbeddedHostController wiring, far-ghost teleport exclusion, Layout snapshots, SkipDiskStage)", VerifyBlocks1To4ArchitectureInvariants);
            Test("DedicatedModCapabilities filters built-ins/excludes, maps features, and keeps large inventories", VerifyDedicatedModCapabilities);
            Test("Dedicated required-mod inventory uses the manifest source and keeps live patch-only mods", VerifyCanonicalRequiredModInventory);
            Test("ModCapabilityMap clamps spoofed and unmapped feature flags", VerifyModCapabilityMapClamping);
            Test("HostBookmarks v2 serializes IsDedicated cleanly and preserves legacy v1 default", VerifyHostBookmarksDedicatedRoundTrip);
            Test("Co-op Guide content, keybind formatting, F8/Thunderstore guards, and character store", VerifyCoopGuideContentAndStore);
            Test("EmbeddedHostController.HasValidWorldCheckpoint requires template.save and manifest", VerifyHasValidWorldCheckpoint);
            Test("ClientBootstrapSynthesizer neutral template is LoadGame-safe and VanillaSaveImporter round-trips NRBF SaveContainer", VerifyStarterBootstrapAndNrbfSaveImport);
            Test("Dedicated refits keep both shipyard moves and automatic unmooring scoped to one preview", VerifyPierPreview);
            Test("SessionGateway guards ModFeatures.None and IsServerPushInDedicated safely", VerifySessionGatewayCompatGuards);
            Test("ItemStreamPolicy suppresses deck wave rocking, throttles/defers distant AOI, and offloads ocean wave bobbing to Crest", () => {
                bool wasActive, deferredFar;

                // 1. Resting free item seeds baseline without emitting packets
                var seed = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: false, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 10f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 4f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 0, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(seed == HostItemStreamAction.SeedRestingBaseline && !wasActive && !deferredFar, "resting item did not seed baseline");

                // 2. Round fruit rocking +/-1.2 cm and 14 deg at 8 cm/s on a moored boat stays silent
                var rock = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 10f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.012f * 0.012f, horizPosDeltaSq: 0.012f * 0.012f, rotDeltaDeg: 14f, velSq: 0.08f * 0.08f,
                    out wasActive, out deferredFar);
                Assert(rock == HostItemStreamAction.None && !wasActive && !deferredFar, "small wave rock woke sleeping deck item");

                // 3. Fast physical bump (>= 0.25 m/s) wakes on tick 1 even at 8 mm displacement, continues at 6 mm, and settles reliably
                var bump = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 10f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.008f * 0.008f, horizPosDeltaSq: 0.008f * 0.008f, rotDeltaDeg: 2f, velSq: 0.5f * 0.5f,
                    out wasActive, out deferredFar);
                Assert(bump == HostItemStreamAction.SendUnreliable && wasActive && !deferredFar, "fast physical bump did not wake immediately");

                var cont = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.066f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.006f * 0.006f, horizPosDeltaSq: 0.006f * 0.006f, rotDeltaDeg: 0.8f, velSq: 0.08f * 0.08f,
                    out wasActive, out deferredFar);
                Assert(cont == HostItemStreamAction.SendUnreliable && wasActive, "active rolling continuation stalled");

                var settle = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.066f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(settle == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar, "active roll did not end with reliable settle");

                // 4. Slow cumulative roll > 2.5 cm wakes even below impact speed
                var slowRoll = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 1f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.03f * 0.03f, horizPosDeltaSq: 0.03f * 0.03f, rotDeltaDeg: 5f, velSq: 0.09f * 0.09f,
                    out wasActive, out deferredFar);
                Assert(slowRoll == HostItemStreamAction.SendUnreliable && wasActive, "cumulative >2.5 cm roll failed to wake");

                // 5. AOI Mid (50 m, unoccupied boat): throttles unreliable to 3 Hz while keeping reliable settle armed
                var midSkip = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.10f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 50f * 50f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.04f * 0.04f, horizPosDeltaSq: 0.04f * 0.04f, rotDeltaDeg: 25f, velSq: 0.4f * 0.4f,
                    out wasActive, out deferredFar);
                Assert(midSkip == HostItemStreamAction.None && wasActive && !deferredFar, "mid AOI did not throttle or lost WasActive arm");

                var midSettle = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.16f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 50f * 50f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(midSettle == HostItemStreamAction.SendReliableSettle && !wasActive, "mid AOI throttled item lost final reliable settle");

                // 6. AOI Far (150 m, unoccupied boat): continuous wave rocking sends 0 packets; approaching <=90 m flushes reliable catch-up
                var farDefer = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.08f * 0.08f, horizPosDeltaSq: 0.08f * 0.08f, rotDeltaDeg: 30f, velSq: 0.4f * 0.4f,
                    out wasActive, out deferredFar);
                Assert(farDefer == HostItemStreamAction.DeferFar && !wasActive && deferredFar, "far AOI did not defer");

                var farWavePause = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0.3f, sinceLastUnreliableSec: 5.3f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.08f * 0.08f, horizPosDeltaSq: 0.08f * 0.08f, rotDeltaDeg: 30f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(farWavePause == HostItemStreamAction.None && deferredFar, "brief wave reversal at 150 m leaked a packet");

                var approachFlush = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0.4f, sinceLastUnreliableSec: 5.4f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 80f * 80f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.08f * 0.08f, horizPosDeltaSq: 0.08f * 0.08f, rotDeltaDeg: 30f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(approachFlush == HostItemStreamAction.SendReliableSettle && !deferredFar, "entering <=90 m did not flush deferred item");

                // 7. Placid ocean-floating barrel: large vertical Y wave bobbing (1.4 m / 25 deg) sends 0 packets, >35 cm horizontal drift checkpoints at <=0.4 Hz
                bool isFloat = ItemStreamPolicy.IsPlacidOceanFloat(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false, inDropGrace: false,
                    onWorldFrame: true, floaterInWater: true, hasHostSentPose: true, sentWorldFrame: true, sentHolder: 0,
                    velX: 0.04f, velY: 0.7f, velZ: -0.03f);
                Assert(isFloat, "placid ocean barrel not recognized");

                var splashSettle = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: true,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.1f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 15f * 15f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 1.4f * 1.4f, horizPosDeltaSq: 0.05f * 0.05f, rotDeltaDeg: 25f, velSq: 0.5f,
                    out wasActive, out deferredFar);
                Assert(splashSettle == HostItemStreamAction.SendReliableSettle && !wasActive, "splash transition into ocean float did not send reliable anchor");

                var waveBob = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: true,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 15f * 15f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 1.8f * 1.8f, horizPosDeltaSq: 0.10f * 0.10f, rotDeltaDeg: 28f, velSq: 0.6f,
                    out wasActive, out deferredFar);
                Assert(waveBob == HostItemStreamAction.None && !wasActive, "vertical ocean wave bobbing leaked network packets");

                var horizCheckpoint = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: true,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 3.0f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 15f * 15f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.5f * 0.5f, horizPosDeltaSq: 0.45f * 0.45f, rotDeltaDeg: 10f, velSq: 0.0004f,
                    out wasActive, out deferredFar);
                Assert(horizCheckpoint == HostItemStreamAction.SendOceanDriftCheckpoint && !wasActive && !deferredFar,
                    "horizontal ocean drift checkpoint failed or armed spurious settle");

                // Unseeded distant item that previously deferred motion does not silently drop deferredFarSync on wave pause
                var unseededPause = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: false, wasActive: false, deferredFarSync: true,
                    farQuietDurationSec: 0.4f, sinceLastUnreliableSec: 3.0f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 0, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(unseededPause == HostItemStreamAction.SeedRestingBaseline && deferredFar,
                    "unseeded wave pause wiped deferredFarSync before quiet flush");
                var unseededFlush = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: false, wasActive: false, deferredFarSync: true,
                    farQuietDurationSec: 1.6f, sinceLastUnreliableSec: 4.6f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 0, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(unseededFlush == HostItemStreamAction.SendReliableSettle && !deferredFar,
                    "unseeded deferred item did not flush after quiet settle");

                // Suppressed drop from stationary hand (sentHolder != 0 while !hostHeld && !isPhysicsMoving) must flush reliable settle
                var orphanHeld = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 1.0f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 1f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 1,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(orphanHeld == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "suppressed drop with stale sentHolder != 0 did not emit reliable settle");

                // 8. Client Crest candidate accepts buoyant open-water item and rejects pier/non-buoyant/held/boat items
                Assert(ItemStreamPolicy.IsClientCrestFloatCandidate(0, -1, true, 0, -1, false, false, false, true, -0.05f, false),
                    "open-water buoyant barrel rejected");
                Assert(!ItemStreamPolicy.IsClientCrestFloatCandidate(0, -1, true, 0, -1, false, false, false, true, 0.25f, true),
                    "crate resting on low pier accepted as floating");
                Assert(!ItemStreamPolicy.IsClientCrestFloatCandidate(0, -1, true, 0, -1, false, false, false, false, 0f, false),
                    "non-buoyant sinking item accepted as floating");
                Assert(!ItemStreamPolicy.IsClientCrestFloatCandidate(2, -1, true, 0, -1, false, false, false, true, 0f, false),
                    "player-held item accepted as floating");

                // 9. Freshly dropped item with WasActive armed stays armed through pre-FixedUpdate zero-velocity drop grace,
                //    then flushes reliable settle when landing in ocean even if horizontal drift < 35 cm
                var dropPreGravity = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: true, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 1.0f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(dropPreGravity == HostItemStreamAction.None && wasActive && !deferredFar,
                    "pre-gravity drop-grace tick prematurely disarmed WasActive");

                var dropFrame1Accel = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: true, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.066f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.002f * 0.002f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0.2f * 0.2f,
                    out wasActive, out deferredFar);
                Assert(dropFrame1Accel == HostItemStreamAction.None && wasActive && !deferredFar,
                    "first accelerating frame (<5 mm) during drop grace prematurely disarmed WasActive");

                var dropLandedInWater = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: true,
                    hasHostSentPose: true, wasActive: wasActive, deferredFarSync: deferredFar,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 1.0f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 1.5f * 1.5f, horizPosDeltaSq: 0.15f * 0.15f, rotDeltaDeg: 10f, velSq: 0.0004f,
                    out wasActive, out deferredFar);
                Assert(dropLandedInWater == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "dropped item landing vertically into water failed to emit reliable settle");

                // 10. Resting-pose drift reconciliation sweep
                // 10a. Drifted resting item (>= FreeWakePosEpsSq) reconciles reliably on sweep tick
                var restDriftPos = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.62f * 0.62f, horizPosDeltaSq: 0.62f * 0.62f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftPos == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "resting-pose drift sweep did not emit reliable settle on large displacement");

                // 10b. Small sub-threshold deck-rocking delta stays silent during sweep
                var restDriftSmall = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.01f * 0.01f, horizPosDeltaSq: 0.01f * 0.01f, rotDeltaDeg: 2f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftSmall == HostItemStreamAction.None && !wasActive && !deferredFar,
                    "resting-pose drift sweep spammed on sub-threshold micro-drift");

                // 10c. Coordinate frame change (Boat <-> World) at rest reconciles reliably on sweep
                var restDriftFrame = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 12f * 12f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftFrame == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "resting-pose drift sweep missed Boat <-> World frame transition at rest");

                // 10d. Far AOI drifted resting item defers instead of sending immediately
                var restDriftFar = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.62f * 0.62f, horizPosDeltaSq: 0.62f * 0.62f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftFar == HostItemStreamAction.DeferFar && !wasActive && deferredFar,
                    "resting-pose drift sweep did not defer far AOI item");

                // 10e. Placid ocean-floating item with vertical bobbing and small horiz drift stays silent even when checkRestingDrift is true
                var restDriftOcean = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: true,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 15f * 15f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 1.5f * 1.5f, horizPosDeltaSq: 0.10f * 0.10f, rotDeltaDeg: 25f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftOcean == HostItemStreamAction.None && !wasActive && !deferredFar,
                    "resting-pose drift sweep broke Crest ocean bobbing");

                // 10f. Non-sweep tick (checkRestingDrift = false) preserves silent fast-path
                var restDriftOff = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 9f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 1, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0.62f * 0.62f, horizPosDeltaSq: 0.62f * 0.62f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false);
                Assert(restDriftOff == HostItemStreamAction.None && !wasActive && !deferredFar,
                    "non-sweep tick (checkRestingDrift=false) did not preserve silent fast-path");

                // 10g. Far AOI drifted item that has already been quiet >= FarSettleQuietSec flushes reliably even on a sweep tick
                var restDriftFarQuietStillWaiting = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: true,
                    farQuietDurationSec: 0.8f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.62f * 0.62f, horizPosDeltaSq: 0.62f * 0.62f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftFarQuietStillWaiting == HostItemStreamAction.DeferFar && !wasActive && deferredFar,
                    "far deferred resting drift flushed before FarSettleQuietSec");

                var restDriftFarQuietFlush = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: true,
                    farQuietDurationSec: 1.6f, sinceLastUnreliableSec: 6.6f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.62f * 0.62f, horizPosDeltaSq: 0.62f * 0.62f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftFarQuietFlush == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "far deferred resting drift failed to flush after FarSettleQuietSec on a sweep tick");

                // 10h. Player approaching <=90 m flushes a far-deferred resting item even on a sweep tick
                var restDriftApproachFlush = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: true,
                    farQuietDurationSec: 0.2f, sinceLastUnreliableSec: 5.2f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 80f * 80f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.62f * 0.62f, horizPosDeltaSq: 0.62f * 0.62f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftApproachFlush == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "approaching <=90 m did not flush far-deferred resting item on a sweep tick");

                // 10i. Boat A -> Boat B change at rest with zero local delta reconciles reliably on sweep
                var restDriftBoatSwitch = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: false, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 4f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 1, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: true);
                Assert(restDriftBoatSwitch == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "resting-pose drift sweep missed Boat A -> Boat B transition at rest");

                // 10j. Resting drift sweep gate blocks non-playing, loading, recovering, sleeping, shipyard, and teleport-freeze states
                Assert(ItemStreamPolicy.CanRunRestingDriftSweep(true, false, false, false, false, 0f),
                    "normal gameplay must allow resting drift sweep");
                Assert(!ItemStreamPolicy.CanRunRestingDriftSweep(false, false, false, false, false, 0f),
                    "non-playing state must block resting drift sweep");
                Assert(!ItemStreamPolicy.CanRunRestingDriftSweep(true, true, false, false, false, 0f),
                    "loading state must block resting drift sweep");
                Assert(!ItemStreamPolicy.CanRunRestingDriftSweep(true, false, true, false, false, 0f),
                    "recovering state must block resting drift sweep");
                Assert(!ItemStreamPolicy.CanRunRestingDriftSweep(true, false, false, true, false, 0f),
                    "sleeping state must block resting drift sweep");
                Assert(!ItemStreamPolicy.CanRunRestingDriftSweep(true, false, false, false, true, 0f),
                    "shipyard preview must block resting drift sweep");
                Assert(!ItemStreamPolicy.CanRunRestingDriftSweep(true, false, false, false, false, 0.25f),
                    "kinematicItemsTimer freeze must block resting drift sweep");

                // 10k. Unseeded item armed by support wake right after leader promotion preserves WasActive through drop grace,
                //      and an unseeded active item that stops outside drop grace emits reliable settle instead of silently disarming
                var unseededWakeGrace = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: true, isOceanFloating: false,
                    hasHostSentPose: false, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 5f,
                    onOccupiedBoat: true, nearestPlayerDistSq: 4f,
                    frame: 1, boatIndex: 0, holder: 0, sentFrame: 0, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(unseededWakeGrace == HostItemStreamAction.SeedRestingBaseline && wasActive && !deferredFar,
                    "unseeded item armed during drop grace lost WasActive on seed tick");

                var unseededMidStopped = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: false, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.1f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 50f * 50f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 0, sentBoatIndex: 0, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar);
                Assert(unseededMidStopped == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "unseeded active item stopping outside drop grace silently dropped reliable settle");

                // 10l. F0: Active bounce apex / corner-tipping pause keeps WasActive armed for ActiveSettleQuietSec,
                //      flushes an abrupt landing pose immediately without waiting for debounce, and settles after >= 0.25s quiet
                var bounceApex = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.066f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.001f * 0.001f, horizPosDeltaSq: 0.001f * 0.001f, rotDeltaDeg: 0.4f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: 0.10f);
                Assert(bounceApex == HostItemStreamAction.None && wasActive && !deferredFar,
                    "F0: brief quiet pause (< ActiveSettleQuietSec) prematurely disarmed WasActive");

                var abruptImpact = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.066f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.18f * 0.18f, horizPosDeltaSq: 0.02f * 0.02f, rotDeltaDeg: 12f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: 0.066f);
                Assert(abruptImpact == HostItemStreamAction.SendUnreliable && wasActive && !deferredFar,
                    "F0: abrupt stop with unsent delta must flush immediately while keeping WasActive armed");

                var abruptImpactFar = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.066f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 150f * 150f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.18f * 0.18f, horizPosDeltaSq: 0.02f * 0.02f, rotDeltaDeg: 12f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: 0.066f);
                Assert(abruptImpactFar == HostItemStreamAction.DeferFar && !wasActive && deferredFar,
                    "F0: far abrupt stop must defer instead of sending unreliable");

                var finalQuietSettle = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.26f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0f, horizPosDeltaSq: 0f, rotDeltaDeg: 0f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: ItemStreamPolicy.ActiveSettleQuietSec);
                Assert(finalQuietSettle == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "F0: quiet active item did not emit SendReliableSettle once ActiveSettleQuietSec elapsed");

                // 10l2. F0 jitter cap: PhysX micro-jitter (isPhysicsMoving=true inside 5mm/1.5deg deadband) holds through
                //       slow-tipping window (< ActiveStallSettleSec) and terminates cleanly at >= ActiveStallSettleSec
                var jitterHold = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.35f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.001f * 0.001f, horizPosDeltaSq: 0.001f * 0.001f, rotDeltaDeg: 0.4f, velSq: 0.004f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: 0.35f);
                Assert(jitterHold == HostItemStreamAction.None && wasActive && !deferredFar,
                    "F0: slow tipping inside ActiveStallSettleSec must stay armed");

                var jitterTerminate = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: true, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.55f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 4f,
                    frame: 0, boatIndex: ushort.MaxValue, holder: 0, sentFrame: 0, sentBoatIndex: ushort.MaxValue, sentHolder: 0,
                    posDeltaSq: 0.001f * 0.001f, horizPosDeltaSq: 0.001f * 0.001f, rotDeltaDeg: 0.4f, velSq: 0.004f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: ItemStreamPolicy.ActiveStallSettleSec);
                Assert(jitterTerminate == HostItemStreamAction.SendReliableSettle && !wasActive && !deferredFar,
                    "F0: bounded PhysX micro-jitter inside deadband must terminate at ActiveStallSettleSec");

                // 10l3. F0 mid-AOI pendingDelta respects MidSendIntervalSec while keeping WasActive armed
                var midPendingThrottle = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false,
                    isPhysicsMoving: false, inDropGrace: false, isOceanFloating: false,
                    hasHostSentPose: true, wasActive: true, deferredFarSync: false,
                    farQuietDurationSec: 0f, sinceLastUnreliableSec: 0.08f,
                    onOccupiedBoat: false, nearestPlayerDistSq: 50f * 50f,
                    frame: 1, boatIndex: 2, holder: 0, sentFrame: 1, sentBoatIndex: 2, sentHolder: 0,
                    posDeltaSq: 0.05f * 0.05f, horizPosDeltaSq: 0.05f * 0.05f, rotDeltaDeg: 5f, velSq: 0f,
                    out wasActive, out deferredFar,
                    checkRestingDrift: false, activeQuietDurationSec: 0.08f);
                Assert(midPendingThrottle == HostItemStreamAction.None && wasActive && !deferredFar,
                    "F0: mid-AOI pendingDelta must respect MidSendIntervalSec before settleWait");

                // 10m. F2: Out-of-band floating item (deeply submerged or elevated on low pier) exits placid ocean float
                Assert(!ItemStreamPolicy.IsPlacidOceanFloat(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false, inDropGrace: false,
                    onWorldFrame: true, floaterInWater: true, hasHostSentPose: true, sentWorldFrame: true, sentHolder: 0,
                    velX: 0.02f, velY: -0.2f, velZ: 0.01f, outsidePlacidWaterBand: true),
                    "F2: out-of-band floating item must exit placid ocean float");
                Assert(ItemStreamPolicy.IsPlacidOceanFloat(
                    hostHeld: false, remoteHolderNetId: 0, inInventorySlot: false, inDropGrace: false,
                    onWorldFrame: true, floaterInWater: true, hasHostSentPose: true, sentWorldFrame: true, sentHolder: 0,
                    velX: 0.02f, velY: -0.2f, velZ: 0.01f, outsidePlacidWaterBand: false),
                    "F2: surface-riding buoyant item must remain placid");

                // 11. ClientItemLedger.IsLive protects live Dedicated ledger items and rejects tombstones/unknowns
                var pruneLedger = new ClientItemLedger();
                pruneLedger.TryAcceptSnapshot(101u, 1u, 0, 0u, isBaseline: true, explicitRestore: true);
                pruneLedger.TryAcceptSnapshot(102u, 2u, 0, 0u, isBaseline: true, explicitRestore: true);
                pruneLedger.MarkTombstone(102u, 3u);
                Assert(pruneLedger.IsLive(101u), "live ledger item must be protected from peer manifest prune");
                Assert(!pruneLedger.IsLive(102u), "tombstoned ledger item must not be protected from prune");
                Assert(!pruneLedger.IsLive(999u), "unknown item must not be protected from prune");
                Assert(!pruneLedger.IsLive(0u), "zero item id must not be live");
                pruneLedger.TryAcceptSnapshot(102u, 4u, 0, 0u, isBaseline: true, explicitRestore: true);
                Assert(pruneLedger.IsLive(102u), "explicitly restored ledger item must be protected from prune");
            });
            Test("ControlStreamPolicy filters gentle wave hinge oscillation while keeping inputs and occupancy crisp", () => {
                bool hingesMoving = false;
                bool defer;

                // 1. Initial tick always sends regardless of small delta
                bool first = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: false, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0f, maxStepDeg: 0f,
                    timeSinceLastHingeEvalSec: 0f, ref hingesMoving, out defer);
                Assert(first && hingesMoving && !defer, "initial control tick did not send");

                // Simulate settling back to dormant
                var stream = new ChangeStream();
                Assert(stream.Next(true) == StreamSend.Reliable, "initial change stream state");
                hingesMoving = true;
                bool settled = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0.10f, maxStepDeg: 0.05f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(!settled && !hingesMoving && !defer, "settled hinge did not disarm hingesMoving");

                // 2. Gentle wave micro-oscillation (<0.90 deg) on crewed boat stays silent
                bool waveRock = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0.65f, maxStepDeg: 0.12f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(!waveRock && !hingesMoving && !defer, "gentle <0.90 deg wave rock woke hinge stream");

                // 3. Large wind gust >0.90 deg wakes and continues fine 0.25 deg tracking while swinging
                bool wake = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 1.05f, maxStepDeg: 0.40f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(wake && hingesMoving && !defer, ">0.90 deg boom swing failed to wake stream");
                Assert(stream.Next(wake) == StreamSend.Unreliable, "awake swing should stream unreliable");

                bool cont = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0.30f, maxStepDeg: 0.30f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(cont && hingesMoving && !defer, "active swing dropped out above 0.25 deg");
                Assert(stream.Next(cont) == StreamSend.Unreliable, "continuation should stream unreliable");

                // Mid-swing step between SustainStepDeg (0.20) and ActiveRotEpsilonDeg (0.25) defers without flushing ChangeStream
                bool midSwing = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0.22f, maxStepDeg: 0.22f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(!midSwing && defer && hingesMoving, "mid-swing sub-epsilon step triggered premature settle instead of deferring");

                bool resumeSend = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0.44f, maxStepDeg: 0.22f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(resumeSend && !defer && hingesMoving, "cumulative swing above 0.25 deg did not resume unreliable stream");
                Assert(stream.Next(resumeSend) == StreamSend.Unreliable, "resumed swing should still stream unreliable");

                bool endSwing = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: true, anyPlayerNear: true, maxDeltaFromSentDeg: 0.10f, maxStepDeg: 0.05f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(!endSwing && !defer && !hingesMoving, "stopped hinge failed to settle");
                Assert(stream.Next(endSwing) == StreamSend.Reliable, "settled hinge did not emit final reliable settle");

                // 4. Nearby uncrewed boat defers hinge-only evals inside 0.25s without closing active ChangeStream
                bool nearbyDefer = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: false, anyPlayerNear: true, maxDeltaFromSentDeg: 2.0f, maxStepDeg: 0.50f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(!nearbyDefer && defer, "nearby uncrewed hinge-only check did not defer inside 0.25s");

                bool nearbyWake = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: false, anyPlayerNear: true, maxDeltaFromSentDeg: 1.40f, maxStepDeg: 0.50f,
                    timeSinceLastHingeEvalSec: 0.26f, ref hingesMoving, out defer);
                Assert(nearbyWake && !defer && hingesMoving, "nearby uncrewed >1.25 deg did not send at 0.25s boundary");
                Assert(stream.Next(nearbyWake) == StreamSend.Unreliable, "nearby uncrewed wake should stream unreliable");

                // Input/epoch change overrides nearby deferral immediately
                bool inputOverride = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: true, inControlTail: false,
                    isCrewed: false, anyPlayerNear: true, maxDeltaFromSentDeg: 0f, maxStepDeg: 0f,
                    timeSinceLastHingeEvalSec: 0.05f, ref hingesMoving, out defer);
                Assert(inputOverride && !defer && hingesMoving, "rope/wheel input change was deferred on uncrewed boat");
                Assert(stream.Next(inputOverride) == StreamSend.Unreliable, "input override should keep stream active as unreliable");

                // 5. Far uncrewed boat (>250 m) stops hinge wobble and closes ChangeStream reliably
                bool farStop = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: true, inputsOrEpochsChanged: false, inControlTail: false,
                    isCrewed: false, anyPlayerNear: false, maxDeltaFromSentDeg: 4.0f, maxStepDeg: 1.0f,
                    timeSinceLastHingeEvalSec: 0.50f, ref hingesMoving, out defer);
                Assert(!farStop && !defer && !hingesMoving, "far uncrewed hinge wobble did not stop");
                Assert(stream.Next(farStop) == StreamSend.Reliable, "far uncrewed stop did not emit final reliable settle");
            });
            Test("PlayerStreamPolicy throttles stationary poses after active tail and distant relays without inflating playback delay", () => {
                float activeUntil = 0f;
                // Initial send + active walk keep 20 Hz active tail armed
                Assert(PlayerStreamPolicy.ShouldSendLocal(false, false, 10.00f, -999f, ref activeUntil), "first pose did not send");
                Assert(PlayerStreamPolicy.ShouldSendLocal(true, true, 10.05f, 10.00f, ref activeUntil), "active move skipped");
                // Within 0.40 s active tail after stopping: still sends at 20 Hz so zero velocity settles cleanly
                Assert(PlayerStreamPolicy.ShouldSendLocal(true, false, 10.40f, 10.35f, ref activeUntil), "settle tail ended early");
                // Past active tail: suppresses intermediate 50 ms ticks, sends at 0.25 s (4 Hz) keepalive
                Assert(!PlayerStreamPolicy.ShouldSendLocal(true, false, 10.50f, 10.40f, ref activeUntil), "idle tick leaked at 100 ms");
                Assert(PlayerStreamPolicy.ShouldSendLocal(true, false, 10.65f, 10.40f, ref activeUntil), "idle keepalive missed at 250 ms");
                // Immediate wakeup on any active delta
                Assert(PlayerStreamPolicy.ShouldSendLocal(true, true, 10.70f, 10.65f, ref activeUntil), "movement wake was delayed");

                // Stationary keepalive detection + ObserveIdle keeps playback delay uninflated across 250 ms gaps
                Assert(PlayerStreamPolicy.IsStationaryKeepaliveScalar(
                    gapMs: 250, posDeltaSq: 0f, rotDeltaDeg: 0f, headRotDeltaDeg: 0.1f,
                    curVelSq: 0f, prevVelSq: 0f, hasLocalAnim: true, curMoveSpeed: 0f, curTurnRate: 0f),
                    "250 ms stationary keepalive was misclassified");
                Assert(!PlayerStreamPolicy.IsStationaryKeepaliveScalar(
                    gapMs: 250, posDeltaSq: 0.05f, rotDeltaDeg: 0f, headRotDeltaDeg: 0f,
                    curVelSq: 0f, prevVelSq: 0f, hasLocalAnim: true, curMoveSpeed: 0f, curTurnRate: 0f),
                    "moved sample was misclassified as stationary keepalive");

                var clock = new PlayerPlaybackClock(75);
                clock.Observe(1000, 1020, 100);
                clock.Observe(1050, 1070, 150);
                clock.ObserveIdle(1300, 1320, 400);
                clock.ObserveIdle(1550, 1570, 650);
                double delayedIdleTick = clock.AdvanceExact(1600, 700, 100f);
                // After idle keepalives, observed delay must remain ~95 ms rather than climbing to 275 ms.
                Assert(delayedIdleTick >= 1490 && delayedIdleTick <= 1510, "ObserveIdle inflated playback delay: renderTick=" + delayedIdleTick);

            });
            Test("Remote bilge sound, sinking clock and hull-relative oar tilt", VerifyBoatPresentation);
            Test("Idle winch phase converges independently of join angle and leaves held input alone", VerifyIdleWinches);
            Test("BilgeWaterVisualMath matches vanilla level, quadratic scale, sunk decay, and hinge anchor alignment", () => {
                Assert(!BilgeWaterVisualMath.IsRendererEnabled(0f), "0 water enabled renderer");
                Assert(!BilgeWaterVisualMath.IsRendererEnabled(0.02f), "0.02 water enabled renderer");
                Assert(!BilgeWaterVisualMath.IsRendererEnabled(-0.1f), "negative effective water enabled renderer");
                Assert(BilgeWaterVisualMath.IsRendererEnabled(0.0201f), "0.0201 water did not enable renderer");
                Assert(Math.Abs(BilgeWaterVisualMath.EffectiveLevel(0.4f, false, 0.9f) - 0.4f) < 1e-6f,
                    "non-sunk hull used sunkTime");

                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(2.5f, 1.2f, 0f) - 1.3f) < 1e-6f, "empty anchorY");
                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(2.5f, 1.2f, 0.5f) - 1.9f) < 1e-6f, "half-flooded anchorY");
                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(2.5f, 1.2f, 1f) - 2.5f) < 1e-6f, "full anchorY");
                BilgeWaterVisualMath.ComputeLocalScale(0.5f, 0.2f, 0.4f, out float sx, out float sy, out float sz);
                Assert(Math.Abs(sx - 0.8f) < 1e-6f && Math.Abs(sy - 0.85f) < 1e-6f && Math.Abs(sz - 1f) < 1e-6f,
                    "quadratic scale mismatch at 0.5: " + sx + "," + sy + "," + sz);

                float sunkLevel = BilgeWaterVisualMath.EffectiveLevel(1.0f, true, 0.35f);
                Assert(Math.Abs(sunkLevel - 0.65f) < 1e-6f && BilgeWaterVisualMath.IsRendererEnabled(sunkLevel),
                    "sunk decay effective level mismatch");
                float sunkHidden = BilgeWaterVisualMath.EffectiveLevel(1.0f, true, 0.98f);
                Assert(!BilgeWaterVisualMath.IsRendererEnabled(sunkHidden), "decayed sunk water stayed visible at 0.02");
                float sunkBelowZero = BilgeWaterVisualMath.EffectiveLevel(1.0f, true, 1.25f);
                BilgeWaterVisualMath.ComputeLocalScale(sunkBelowZero, 0.2f, 0.4f, out sx, out sy, out sz);
                Assert(Math.Abs(sx - 0.2f) < 1e-6f && Math.Abs(sy - 0.4f) < 1e-6f && Math.Abs(sz - 1f) < 1e-6f,
                    "negative sunk effective level did not clamp scale at minScale");

                BilgeWaterVisualMath.AlignedWorldPosition(
                    10f, 3.2f, -4f,
                    9.5f, 2.0f, -3.5f,
                    9.75f, 2.3f, -3.2f,
                    out float wx, out float wy, out float wz);
                Assert(Math.Abs(wx - 9.75f) < 1e-6f && Math.Abs(wy - 2.9f) < 1e-6f && Math.Abs(wz - (-4.3f)) < 1e-6f,
                    "non-zero anchor alignment mismatch: " + wx + "," + wy + "," + wz);

                Assert(BilgeWaterVisualMath.EffectiveLevel(float.NaN, false, 0f) == 0f, "NaN water EffectiveLevel");
                Assert(BilgeWaterVisualMath.EffectiveLevel(float.PositiveInfinity, false, 0f) == 0f, "+Inf water EffectiveLevel");
                Assert(BilgeWaterVisualMath.EffectiveLevel(float.NegativeInfinity, true, 0f) == 0f, "-Inf water EffectiveLevel");
                Assert(BilgeWaterVisualMath.EffectiveLevel(1f, true, float.NaN) == 1f, "NaN sunkTime EffectiveLevel");
                Assert(BilgeWaterVisualMath.EffectiveLevel(1f, true, float.PositiveInfinity) == 1f, "+Inf sunkTime EffectiveLevel");
                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(float.NaN, 1.2f, 0.5f) - (-0.6f)) < 1e-6f, "NaN anchor ConnectedAnchorY");
                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(2.5f, float.PositiveInfinity, 0.5f) - 2.5f) < 1e-6f, "+Inf range ConnectedAnchorY");
                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(2.5f, 1.2f, float.NaN) - 1.3f) < 1e-6f, "NaN level ConnectedAnchorY");
                Assert(Math.Abs(BilgeWaterVisualMath.ConnectedAnchorY(2.5f, 1.2f, float.PositiveInfinity) - 1.3f) < 1e-6f, "+Inf level ConnectedAnchorY");
                Assert(!BilgeWaterVisualMath.IsRendererEnabled(float.NaN), "NaN water must keep renderer disabled");
                BilgeWaterVisualMath.ComputeLocalScale(float.NaN, 0.25f, 0.35f, out sx, out sy, out sz);
                Assert(Math.Abs(sx - 0.25f) < 1e-6f && Math.Abs(sy - 0.35f) < 1e-6f && Math.Abs(sz - 1f) < 1e-6f,
                    "NaN water scale mismatch: " + sx + "," + sy + "," + sz);
                BilgeWaterVisualMath.ComputeLocalScale(1.75f, 0.25f, 0.35f, out sx, out sy, out sz);
                Assert(Math.Abs(sx - 1f) < 1e-6f && Math.Abs(sy - 1f) < 1e-6f && Math.Abs(sz - 1f) < 1e-6f,
                    "over-full water scale did not clamp at 1: " + sx + "," + sy + "," + sz);
            });
            Test("BoatDamageSync drives kinematic client bilge water visuals while ControlsSync keeps all HingeJoint nodes",
                VerifyBilgeWaterVisualSyncWiring);
            Test("Direct join requires the same live profile lease through cleanup and publication",
                () => VerifyDirectJoinLease(Path.Combine(dir, "join-lease")));
            Test("LocalInstanceSlot reads before startup do not claim a profile or override -coop-slot", () =>
                Child("coop-init-early-read", Path.Combine(dir, "slot-early-read")));
            Test("LocalInstanceSlot reclaims a crashed client without stealing a live slot", () =>
                VerifySlotAfterCrash(Path.Combine(dir, "slot-crash")));
            Test("LocalInstanceSlot allocates unique persistent slots across concurrent local copies", () => {
                string slotDir = Path.Combine(dir, "instance-slots");
                using (var lease0 = LocalInstanceSlot.AcquireInDirectory(slotDir))
                {
                    Assert(lease0.Slot == 0, "expected first lease to acquire slot 0, got " + lease0.Slot);
                    using (var lease1 = LocalInstanceSlot.AcquireInDirectory(slotDir))
                    {
                        Assert(lease1.Slot == 1, "expected concurrent lease to acquire slot 1, got " + lease1.Slot);
                    }
                }
                using (var reclaimed = LocalInstanceSlot.AcquireInDirectory(slotDir))
                {
                    Assert(reclaimed.Slot == 0, "expected disposed slot 0 to be reclaimed, got " + reclaimed.Slot);
                }
                Assert(LocalInstanceSlot.FormatSlotFileName("coop_identity.key", 0) == "coop_identity.key", "slot 0 file name changed");
                Assert(LocalInstanceSlot.FormatSlotFileName("coop_identity.key", 1) == "coop_identity.1.key", "slot 1 identity suffix mismatch");
                Assert(LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", 2) == "coop_profile.2.dat", "slot 2 profile suffix mismatch");
                Assert(LocalInstanceSlot.FormatSlotFileName("slot6.save", 0) == "slot6.save", "slot 0 dedicated world save name changed");
                Assert(LocalInstanceSlot.FormatSlotFileName("slot6.save", 1) == "slot6.1.save", "slot 1 dedicated world save suffix mismatch");
                Assert(LocalInstanceSlot.FormatSlotFileName("player-identity.txt", 1) == "player-identity.1.txt", "slot 1 player-identity suffix mismatch");
                string rooted = Path.Combine(dir, "saves", "slot6.save");
                Assert(LocalInstanceSlot.FormatSlotFileName(rooted, 0) == rooted, "slot 0 rooted path changed");
                Assert(LocalInstanceSlot.FormatSlotFileName(rooted, 1) == Path.Combine(dir, "saves", "slot6.1.save"), "slot 1 rooted path lost directory prefix");
            });
            Test("LocalInstanceSlot parses CLI args, switches/cycles slots atomically, and resets isolated slot files", () => {
                var parsed = LocalInstanceSlot.ParseCommandLineArgs(new[] { "Sailwind.exe", "-coop-slot", "2", "-coop-name", "Skipper Bob", "-coop-fresh" });
                Assert(parsed.RequestedSlot == 2 && parsed.PlayerNameOverride == "Skipper Bob" && parsed.FreshReset,
                    "Expected slot=2, name=Skipper Bob, fresh=true");

                var byClient = LocalInstanceSlot.ParseCommandLineArgs(new[] { "-coop-client", "3" });
                Assert(byClient.RequestedSlot == 2, "Expected -coop-client 3 to map to slot 2");

                var byProfile = LocalInstanceSlot.ParseCommandLineArgs(new[] { "-coop-profile", "1" });
                Assert(byProfile.RequestedSlot == 0, "Expected -coop-profile 1 to map to slot 0");

                var badArgs = LocalInstanceSlot.ParseCommandLineArgs(new[] { "-coop-slot", "-coop-fresh", "-coop-client", "99", "-coop-name" });
                Assert(badArgs.RequestedSlot == null && badArgs.PlayerNameOverride == null && badArgs.FreshReset,
                    "Expected invalid/missing values not to throw or eat -coop-fresh");

                string switchLockDir = Path.Combine(dir, "slot-switch-locks");
                string switchCfgDir = Path.Combine(dir, "slot-switch-cfg");
                string switchSaveDir = Path.Combine(dir, "slot-switch-saves");
                Directory.CreateDirectory(switchCfgDir);
                Directory.CreateDirectory(switchSaveDir);

                using (var leaseOther = LocalInstanceSlot.AcquireInDirectory(switchLockDir))
                {
                    Assert(leaseOther.Slot == 0, "expected first lease slot 0");
                    LocalInstanceSlot.Lease activeLease = null;
                    Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(switchLockDir, 1, out activeLease, out _), "expected slot 1 free");
                    try
                    {
                        // Busy slot 0 must fail cleanly without dropping slot 1.
                        Assert(!LocalInstanceSlot.TrySwitchSlotInDirectory(switchLockDir, 0, ref activeLease, out string busyErr) &&
                               activeLease != null && activeLease.Slot == 1 && !string.IsNullOrEmpty(busyErr),
                            "Switching to busy slot 0 must fail while keeping slot 1 lease");

                        // Hold slot 2 as well so cycling from 1 skips busy 2 and lands on 3.
                        Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(switchLockDir, 2, out var lease2, out _), "expected slot 2 free");
                        using (lease2)
                        {
                            Assert(LocalInstanceSlot.TryCycleSlotInDirectory(switchLockDir, +1, 4, ref activeLease, out int nextSlot, out _) &&
                                   nextSlot == 3 && activeLease.Slot == 3,
                                "Cycle +1 should skip locked slot 2 and acquire slot 3");

                            // Slot 1 should now be free again for another window, while cycling -1 returns to 3 -> skip 2 -> 1.
                            Assert(LocalInstanceSlot.TryCycleSlotInDirectory(switchLockDir, -1, 4, ref activeLease, out int prevSlot, out _) &&
                                   prevSlot == 1 && activeLease.Slot == 1,
                                "Cycle -1 should skip locked slot 2 and return to slot 1");
                        }

                        // When all slots < maxSlots are held, cycling fails while keeping activeLease.
                        Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(switchLockDir, 2, out var lock2, out _), "lock slot 2");
                        using (lock2)
                        {
                            Assert(!LocalInstanceSlot.TryCycleSlotInDirectory(switchLockDir, +1, 3, ref activeLease, out int keptSlot, out _) &&
                                   keptSlot == 1 && activeLease.Slot == 1,
                                "Cycle should fail cleanly and preserve slot 1 when all 3 slots are busy");
                        }
                    }
                    finally
                    {
                        activeLease?.Dispose();
                    }
                }

                // Fresh slot selection: skips slot 0, skips slots with saved chars, and skips locked slots.
                File.WriteAllText(Path.Combine(switchCfgDir, "coop_identity.key"), "s0");
                File.WriteAllText(Path.Combine(switchCfgDir, "coop_identity.1.key"), "s1");
                using (var lock0 = LocalInstanceSlot.AcquireInDirectory(switchLockDir))
                {
                    LocalInstanceSlot.Lease cur = null;
                    Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(switchLockDir, 1, out cur, out _), "acquire slot 1");
                    try
                    {
                        Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(switchLockDir, 2, out var lock2, out _), "lock slot 2");
                        using (lock2)
                        {
                            Assert(LocalInstanceSlot.TrySwitchToFreshSlotInDirectory(
                                switchLockDir, switchCfgDir, switchSaveDir, 5, ref cur,
                                out int freshSlot, out bool resetReused, out _) &&
                                freshSlot == 3 && !resetReused,
                                "Expected fresh slot 3 (skipping saved slot 1 and busy slot 2)");

                            // A full list must not turn New Client into an implicit destructive reset.
                            File.WriteAllText(Path.Combine(switchCfgDir, "player-identity.3.txt"), "classic3");
                            Assert(LocalInstanceSlot.SlotHasSavedCharacter(switchCfgDir, switchSaveDir, 3),
                                "an existing Classic online identity is not a new character");
                            File.Move(Path.Combine(switchCfgDir, "player-identity.3.txt"), Path.Combine(switchCfgDir, "player-identity.3.txt.bak"));
                            File.WriteAllText(Path.Combine(switchSaveDir, "coop_profile.4.dat"), "s4");
                            var originalLease = cur;
                            Assert(!LocalInstanceSlot.TrySwitchToFreshSlotInDirectory(
                                switchLockDir, switchCfgDir, switchSaveDir, 5, ref cur,
                                out int keptSlot, out bool wasReset, out string error) &&
                                keptSlot == 3 && !wasReset && !string.IsNullOrEmpty(error) &&
                                ReferenceEquals(cur, originalLease) && cur.HasLock &&
                                File.ReadAllText(Path.Combine(switchCfgDir, "coop_identity.1.key")) == "s1" &&
                                File.ReadAllText(Path.Combine(switchCfgDir, "player-identity.3.txt.bak")) == "classic3" &&
                                File.ReadAllText(Path.Combine(switchSaveDir, "coop_profile.4.dat")) == "s4",
                                "New Client must preserve the current lease and every existing character");
                        }
                    }
                    finally
                    {
                        cur?.Dispose();
                    }
                }

                // Per-slot names and isolated character file reset.
                LocalInstanceSlot.WriteSlotPlayerName(switchCfgDir, 0, "IgnoredSlot0");
                Assert(!File.Exists(Path.Combine(switchCfgDir, "player-name.txt")), "Slot 0 must not write player-name.txt");
                LocalInstanceSlot.WriteSlotPlayerName(switchCfgDir, 1, "  Cap\nTwo  ");
                Assert(LocalInstanceSlot.ReadSlotPlayerName(switchCfgDir, 1) == "CapTwo", "Expected sanitized per-slot player name");
                Assert(LocalInstanceSlot.ReadSlotPlayerName(switchCfgDir, 5) == "Sailor 6", "Expected default Sailor N name for empty slot");

                File.WriteAllText(Path.Combine(switchCfgDir, "coop_identity.key"), "keep0");
                File.WriteAllText(Path.Combine(switchCfgDir, "coop_identity.1.key"), "del");
                File.WriteAllText(Path.Combine(switchCfgDir, "coop_identity.1.key.bak"), "del");
                File.WriteAllText(Path.Combine(switchCfgDir, "coop_identity.1.key.deadbeef01.tmp"), "del");
                File.WriteAllText(Path.Combine(switchCfgDir, "player-identity.1.txt"), "del");
                File.WriteAllText(Path.Combine(switchCfgDir, "selected_avatar.1.txt"), "keep-avatar");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot0.save"), "keep-sp");
                File.WriteAllText(Path.Combine(switchSaveDir, "coop_profile.1.dat"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "coop_profile.1.dat.bak"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "coop_profile.1.dat.deadbeef02.tmp"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6.1.save"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6_backup1.1.save"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6_backup1.1.save.bak"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6.1.save.coopsave-ABC"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6.1.save.ded-xyz.join"), "del");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6.10.save"), "keep10");
                File.WriteAllText(Path.Combine(switchSaveDir, "slot6_backup1.save"), "keep-b0");

                Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(switchLockDir, 1, out var resetLease, out _),
                    "Expected the slot-1 reset lease");
                using (resetLease)
                {
                    Assert(SlotCharacterReset.TryArchive(resetLease, switchCfgDir, switchSaveDir,
                        out int archived, out bool needsRecovery, out string resetError) && archived >= 12 && !needsRecovery,
                        "Expected at least 12 slot-1 character files archived: " + resetError);
                }
                Assert(!File.Exists(Path.Combine(switchCfgDir, "coop_identity.1.key")) &&
                       !File.Exists(Path.Combine(switchCfgDir, "coop_identity.1.key.bak")) &&
                       !File.Exists(Path.Combine(switchCfgDir, "coop_identity.1.key.deadbeef01.tmp")) &&
                       !File.Exists(Path.Combine(switchCfgDir, "player-identity.1.txt")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "coop_profile.1.dat")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "coop_profile.1.dat.bak")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "coop_profile.1.dat.deadbeef02.tmp")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "slot6.1.save")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "slot6_backup1.1.save")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "slot6_backup1.1.save.bak")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "slot6.1.save.coopsave-ABC")) &&
                       !File.Exists(Path.Combine(switchSaveDir, "slot6.1.save.ded-xyz.join")),
                    "Slot 1 character/staging/backup/tmp files were not all removed");
                Assert(File.Exists(Path.Combine(switchCfgDir, "coop_identity.key")) &&
                       File.Exists(Path.Combine(switchCfgDir, "player-name.1.txt")) &&
                       File.Exists(Path.Combine(switchCfgDir, "selected_avatar.1.txt")) &&
                       File.Exists(Path.Combine(switchSaveDir, "slot0.save")) &&
                       File.Exists(Path.Combine(switchSaveDir, "slot6_backup1.save")) &&
                       File.Exists(Path.Combine(switchSaveDir, "slot6.10.save")),
                    "Reset moved unrelated slot/name/avatar/backup/vanilla files");
            });
            Test("LocalInstanceSlot.InitializeFromCommandLine protects fallback slots and unbacked locks on -coop-fresh", () => {
                string cliRoot = Path.Combine(dir, "cli-init");
                string lck = Path.Combine(cliRoot, "locks");
                string cfgd = Path.Combine(cliRoot, "cfg");
                string savd = Path.Combine(cliRoot, "sav");
                Directory.CreateDirectory(lck);
                Directory.CreateDirectory(cfgd);
                Directory.CreateDirectory(savd);

                // Case 1: slot 1 busy -> requesting -coop-slot 1 -coop-fresh -coop-name Override falls back to slot 0 WITHOUT wiping slot 0/1 or overwriting names.
                File.WriteAllText(Path.Combine(cfgd, "coop_identity.key"), "keep-slot0");
                File.WriteAllText(Path.Combine(cfgd, "coop_identity.1.key"), "keep-slot1");
                LocalInstanceSlot.WriteSlotPlayerName(cfgd, 1, "OriginalOne");
                Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(lck, 1, out var hold1, out _), "hold slot 1");
                using (hold1)
                {
                    Child("coop-init-fallback-busy", cliRoot);
                }
                Assert(File.Exists(Path.Combine(cfgd, "coop_identity.key")) &&
                       File.Exists(Path.Combine(cfgd, "coop_identity.1.key")) &&
                       LocalInstanceSlot.ReadSlotPlayerName(cfgd, 1) == "OriginalOne",
                    "Fallback after locked -coop-slot 1 must NOT wipe slot 0 or slot 1 or change names");

                // Case 2: slot 0 explicitly matched and free -> -coop-slot 0 -coop-fresh resets slot 0 while preserving slot 1.
                Child("coop-init-slot0-fresh", cliRoot);
                Assert(!File.Exists(Path.Combine(cfgd, "coop_identity.key")) &&
                       File.Exists(Path.Combine(cfgd, "coop_identity.1.key")),
                    "Matched -coop-slot 0 -coop-fresh must reset slot 0 while preserving slot 1");

                // Case 3: slot 0 busy -> -coop-slot 0 -coop-fresh falls back to slot 1 WITHOUT wiping slot 1 or slot 0.
                File.WriteAllText(Path.Combine(cfgd, "coop_identity.key"), "keep-slot0-again");
                Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(lck, 0, out var hold0, out _), "hold slot 0");
                using (hold0)
                {
                    Child("coop-init-slot0-busy", cliRoot);
                }
                Assert(File.Exists(Path.Combine(cfgd, "coop_identity.key")) &&
                       File.Exists(Path.Combine(cfgd, "coop_identity.1.key")) &&
                       LocalInstanceSlot.ReadSlotPlayerName(cfgd, 1) == "OriginalOne",
                    "Busy -coop-slot 0 fallback to slot 1 must NOT wipe slot 1 or overwrite slot 1 name");

                string pending = Path.Combine(lck, "slot-1.lock.reset.pending");
                File.WriteAllText(pending, ".coop-reset-fixture");
                Child("coop-init-incomplete-reset", cliRoot);
                Assert(File.Exists(pending) && File.ReadAllText(Path.Combine(cfgd, "coop_identity.1.key")) == "keep-slot1" &&
                    File.ReadAllText(Path.Combine(cfgd, "coop_identity.key")) == "keep-slot0-again",
                    "CLI must not load a partial reset or reset any fallback identity");
            });
            Test("ClientBootstrapSynthesizer.CleanupOrphanStagedJoinFiles isolates per-slot .join staging",
                VerifyMultiSlotBootstrapJoinIsolation);
            Test("Compiled SailwindCoop.dll wires cursor, body pose, 5-slot mission journal, and LocalInstanceSlot fixes",
                VerifyDedicatedBugfixWiring);
            Test("WinchCrank.JumpLengthForGear scales safely with gearRatio without blocking quick release", () => {
                Assert(Math.Abs(WinchCrank.JumpLengthForGear(1f) - 0.75f) < 1e-4f,
                    "gear=1f jump threshold mismatch: " + WinchCrank.JumpLengthForGear(1f));
                Assert(Math.Abs(WinchCrank.JumpLengthForGear(1.5f) - 0.75f) < 1e-4f,
                    "gear=1.5f jump threshold mismatch: " + WinchCrank.JumpLengthForGear(1.5f));
                Assert(Math.Abs(WinchCrank.JumpLengthForGear(5f) - 0.30f) < 1e-4f,
                    "gear=5f jump threshold mismatch: " + WinchCrank.JumpLengthForGear(5f));
                Assert(Math.Abs(WinchCrank.JumpLengthForGear(float.NaN) - WinchCrank.JumpLength) < 1e-4f,
                    "NaN gearRatio did not fall back safely");

                var lowGear = new CrankState();
                lowGear.Bind(0.8f, 0f);
                Assert(lowGear.Advance(0.8f, false, 0f, 0.016f, 1f, out _) == CrankStep.Idle, "first sample moved lowGear");
                Assert(lowGear.Advance(0.50f, false, 0f, 0.016f, 1f, out float lowPose) == CrankStep.Moved && lowPose > 0f,
                    "quick release 0.30 step on gear=1 winch was wrongly dropped");
                Assert(lowGear.Advance(-0.35f, false, lowPose, 0.016f, 1f, out _) == CrankStep.Idle,
                    "0.85 teleport step was not blocked");

                var highGear = new CrankState();
                highGear.Bind(0.8f, 0f);
                Assert(highGear.Advance(0.8f, false, 0f, 0.016f, 5f, out _) == CrankStep.Idle, "first sample moved highGear");
                Assert(highGear.Advance(0.60f, false, 0f, 0.016f, 5f, out float highPose) == CrankStep.Moved && highPose > 0f,
                    "0.20 step on gear=5 winch was dropped");
                Assert(highGear.Advance(0.20f, false, highPose, 0.016f, 5f, out _) == CrankStep.Idle,
                    "0.40 teleport step on gear=5 winch was not blocked");
            });
            Test("ChangeStream.MarkSentActive preserves resting snapshot delivery after out-of-band reply", () => {
                var cs = new ChangeStream();
                Assert(cs.Next(true) == StreamSend.Reliable, "initial send must be reliable");
                Assert(cs.Next(true) == StreamSend.Unreliable, "active periodic must be unreliable");
                cs.MarkSentActive();
                Assert(cs.Next(false) == StreamSend.Reliable, "quiet tick after MarkSentActive must flush final reliable rest");
                Assert(cs.Next(false) == StreamSend.None, "steady state must emit None");
            });
            Test("PlayerPlaybackClock does not inflate delay after stationary tail into idle keepalive", () => {
                var ppc = new PlayerPlaybackClock(75.0);
                ppc.Observe(1000L, 1020.0, 100.0, isStationaryTail: true);
                ppc.Observe(1050L, 1070.0, 150.0, isStationaryTail: true);
                // Motion resumes 280 ms later during the post-ActiveTail idle keepalive pause.
                ppc.Observe(1330L, 1350.0, 430.0, isStationaryTail: false);
                double rt = ppc.AdvanceExact(1350.0, 430.0, 100f);
                double delayMs = 1350.0 - rt;
                Assert(delayMs < 130.0, "post-tail resume spiked playback delay to " + delayMs + " ms");
            });
            Test("AvatarActionOverlays KindRodCast overrides held item and KindOarRow matches 1.0s cadence", () => {
                var ov = new AvatarActionOverlays();
                ov.Notify(AvatarActionOverlays.KindRodCast, 0, 0, 10.0f);
                Assert(ov.Evaluate(10.35f, 0f, 0f, lying: false, emoteActive: false, out var castPose), "KindRodCast did not evaluate active");
                Assert(castPose.OverridesHeldItem && castPose.RightHand, "KindRodCast must override held item for right hand cast swing");
                ov.Clear();
                ov.Notify(AvatarActionOverlays.KindOarRow, 0, 0, 20.0f);
                Assert(ov.Evaluate(20.85f, 0f, 0f, lying: false, emoteActive: false, out var oarPose) && oarPose.Active,
                    "KindOarRow expired before 1.0s stroke duration");
            });
            Test("Compiled SailwindCoop.dll wires smoothness, SessionGateway unreliable, rest-anchor, and Dedicated echo fixes",
                VerifySmoothnessAndVisualSyncWiring);
            FastReconnectTests.Run(Test, FindRepoRoot, ResolveGameRootDir, WithRuntimeAssembly);
            ModApiSmokeTests.Run(Test, dir, FindRepoRoot, ResolveGameRootDir);
            RunModApiV5Tests();
            RunHostThisGameTests(dir);
            Test("HostThisGame TestHostThisGamePrefabRequirements", () => TestHostThisGamePrefabRequirements(dir));
            RunEmbarkGuardTests();
            RunSelfUpdateTests(dir);
            RunManagedModTests(dir);
        }
        finally { Directory.Delete(dir, true); }
        Console.WriteLine("Runtime smoke: " + _passed + " passed, " + _failed + " failed (.NET Framework; Unity Mono still needs in-game verification)");
        return _failed == 0 ? 0 : 1;
    }
    private class HookBase { public virtual void Action(object pointer) { } }
    private sealed class InputFixture
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Input(bool fail)
        {
            Assert(InteractionContext.HasInput, "prefix didn't set source");
            if (fail) throw new InvalidOperationException("vanilla input fault");
        }
    }
    private static class OuterInputFixturePatch
    {
        internal static void Begin(out InteractionContext.Scope __state)
            => __state = InteractionContext.Begin(InteractionSource.LocalInput);
        internal static void End(ref InteractionContext.Scope __state) => __state.Dispose();
    }
    private static void BeginFixtureInput(out InteractionContext.Scope __state)
        => __state = InteractionContext.Begin(InteractionSource.LocalInput);
    private static void EndFixtureInput(ref InteractionContext.Scope __state) => __state.Dispose();
    private sealed class HookFixture : HookBase { public void Action() { } }
    private sealed class SleepEntryFixture
    {
        internal int SleepEntries, Pickups;
        [MethodImpl(MethodImplOptions.NoInlining)] public void OnAltActivate() { SleepEntries++; }
        [MethodImpl(MethodImplOptions.NoInlining)] public void OnAltActivate(object pointer) { }
        public void Pickup() { Pickups++; }
    }
    private static bool _fixtureClient;
    private static bool BlockFixtureSleep() => PatchGuard.Prefix(() => !_fixtureClient, e => { });

    private static string GameAssemblyPath()
    {
        var metadata = (AssemblyMetadataAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(
            typeof(AssemblyMetadataAttribute), false).First(a => ((AssemblyMetadataAttribute)a).Key == "GameDir");
        return Path.Combine(metadata.Value, "Sailwind_Data", "Managed", "Assembly-CSharp.dll");
    }

    private static bool Declares(TypeDefinition type, InteractionActionCatalog.Input input)
        => type != null && type.Methods.Any(m => m.Name == input.Method && !m.IsAbstract &&
            m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(input.Parameters));

    private static void VerifyGameInputCatalog()
    {
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var types = game.MainModule.Types.ToDictionary(t => t.FullName);
            var actual = new HashSet<string>();
            foreach (var type in types.Values)
            {
                var current = type;
                while (current != null)
                {
                    if (current.FullName == "GoPointerButton") { actual.Add(type.FullName); break; }
                    if (current.BaseType == null || !types.TryGetValue(current.BaseType.FullName, out current)) break;
                }
            }
            Assert(actual.SetEquals(InteractionActionCatalog.Types), "type inventory differs from installed game");
            Assert(actual.Count == 97 && InteractionActionCatalog.Inputs.Length == 187, "audited baseline changed");
            foreach (var input in InteractionActionCatalog.Inputs)
                Assert(Declares(types[input.TypeName], input), input.TypeName + "." + input.Method + " signature absent");
        }
    }

    private static void VerifyGameActionEntries()
    {
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var types = game.MainModule.Types.ToDictionary(t => t.FullName);
            Assert(ItemActionCatalog.Routes.Length == 32 &&
                ItemActionCatalog.Routes.Count(r => r.Input.Method == "OnAltHeld" && r.Input.Parameters.Length == 0) == 10 &&
                ItemActionCatalog.Routes.Count(r => r.Input.Method == "OnAltActivate" && r.Input.Parameters.Length == 0) == 20,
                "held/alt catalog incomplete");
            foreach (var route in ItemActionCatalog.Routes)
                Assert(Declares(types[route.Input.TypeName], route.Input), route.Input.TypeName + " action signature absent");
            // The other direction: an alternative action the game declares on an item and the
            // catalog does not know would be played by one machine only, without a word in the log.
            var routed = new HashSet<string>(ItemActionCatalog.Routes.Select(r =>
                r.Input.TypeName + "." + r.Input.Method + "(" + string.Join(",", r.Input.Parameters) + ")"));
            var unrouted = new List<string>(); int declared = 0;
            foreach (var type in types.Values)
            {
                var current = type; bool item = false;
                while (current != null)
                {
                    if (current.FullName == "ShipItem") { item = true; break; }
                    if (current.BaseType == null || !types.TryGetValue(current.BaseType.FullName, out current)) break;
                }
                if (!item) continue;
                foreach (var method in type.Methods)
                {
                    if ((method.Name != "OnAltActivate" && method.Name != "OnAltHeld") || method.IsAbstract) continue;
                    string key = type.FullName + "." + method.Name + "(" + string.Join(",", method.Parameters.Select(p => p.ParameterType.Name)) + ")";
                    declared++;
                    if (!routed.Contains(key)) unrouted.Add(key);
                }
            }
            Assert(unrouted.Count == 0, "item alternative actions without a route: " + string.Join(", ", unrouted));
            Assert(declared == ItemActionCatalog.Routes.Length, "game declares " + declared + " item alternative actions, catalog has " + ItemActionCatalog.Routes.Length);
            Assert(InteractionActionCatalog.HostOnlyInputs.Any(input => input.TypeName == "GPButtonAutosaveToggle" && input.Method == "OnActivate"),
                "host-only autosave guard missing");
            var autosave = InteractionActionCatalog.HostOnlyInputs.Single(input => input.TypeName == "GPButtonAutosaveToggle" && input.Method == "OnActivate");
            Assert(Declares(types[autosave.TypeName], autosave), "host-only autosave signature absent");
            var bed = types["ShipItemBed"].Methods.Single(m => m.Name == "OnAltActivate" && m.Parameters.Count == 0);
            Assert(bed.Body.Instructions.Any(i => i.Operand is MethodReference method && method.Name == "EnterBed"),
                "sleep entry moved; revisit guard");
            bool noArgFirst = types["GoPointer"].Methods.Where(m => m.HasBody).Any(m => {
                var calls = m.Body.Instructions.Select(i => i.Operand as MethodReference)
                    .Where(c => c != null && c.Name == "OnAltActivate").ToArray();
                return calls.Length >= 2 && calls[0].Parameters.Count == 0 && calls[1].Parameters.Count == 1;
            });
            Assert(noArgFirst, "pointer call order changed; revisit guard");
            var sleep = types["Sleep"];
            Assert(sleep.Methods.Any(m => m.Name == "Update" && m.Parameters.Count == 0 && m.HasBody), "native sleep Update route missing");
            Assert(sleep.Methods.Any(m => m.Name == "FallAsleep" && m.Parameters.Count == 0 && !m.IsStatic), "native FallAsleep signature changed");
            Assert(sleep.Methods.Any(m => m.Name == "LeaveBed" && m.Parameters.Count == 0 && !m.IsStatic), "native LeaveBed signature changed");
            Assert(sleep.Fields.Any(f => f.Name == "timeskipSleep" && f.IsStatic && f.FieldType.FullName == "System.Boolean"), "native timeskip flag changed");
            Assert(ItemActionCatalog.Routes.Any(r => r.Input.TypeName == "ShipItemElixir" && r.Domain == "Item results") &&
                ItemActionCatalog.Routes.Any(r => r.Input.TypeName == "ShipItemCrate" && r.Domain == "Local"),
                "personal effect must use result domain; crate UI stays local");
        }
    }

    private static void VerifyPluginFreshness()
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        Assert(File.Exists(pluginPath), "compiled SailwindCoop.dll not found: " + pluginPath);
        string repoDir = FindRepoRoot();
        Assert(repoDir != null, "could not locate SailwindCoop.csproj above RuntimeSmoke");
        DateTime pluginUtc = File.GetLastWriteTimeUtc(pluginPath);
        string newestFile = null;
        DateTime newestUtc = DateTime.MinValue;
        foreach (string folder in new[] { "Net", "Sync", "Runtime", "Avatar", "Voice", "WorldServer", "ServerContracts", "ModApi" })
        {
            string dir = Path.Combine(repoDir, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (string cs in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                // SailwindCoop.csproj excludes these nested SDK outputs. The
                // server smoke can regenerate them after a valid client build.
                if (folder == "ServerContracts" &&
                    (cs.StartsWith(Path.Combine(dir, "obj") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                     cs.StartsWith(Path.Combine(dir, "bin") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    continue;
                DateTime mtime = File.GetLastWriteTimeUtc(cs);
                if (mtime > newestUtc) { newestUtc = mtime; newestFile = cs; }
            }
        }
        foreach (string rootFile in new[] { "Plugin.cs", "SailwindCoop.csproj" })
        {
            string filePath = Path.Combine(repoDir, rootFile);
            if (!File.Exists(filePath)) continue;
            DateTime mtime = File.GetLastWriteTimeUtc(filePath);
            if (mtime > newestUtc) { newestUtc = mtime; newestFile = filePath; }
        }
        Assert(pluginUtc >= newestUtc, "SailwindCoop.dll is older than " + newestFile + " (" + pluginUtc.ToString("O") + " < " + newestUtc.ToString("O") + "); rebuild SailwindCoop first");
    }

    private static string FindRepoRoot()
    {
        var cur = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        for (int i = 0; i < 8 && cur != null; i++)
        {
            if (File.Exists(Path.Combine(cur.FullName, "SailwindCoop.csproj"))) return cur.FullName;
            cur = cur.Parent;
        }
        return null;
    }

    private static void VerifyNetLayerIsolation()
    {
        var forbiddenUnityTypes = new HashSet<string>
        {
            "UnityEngine.GameObject",
            "UnityEngine.Transform",
            "UnityEngine.Component",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.Rigidbody",
            "UnityEngine.Collider",
            "UnityEngine.Camera",
        };
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            foreach (var type in plugin.MainModule.Types)
            {
                if (type.Namespace != "SailwindCoop.Net") continue;
                foreach (var method in AllMethods(type))
                {
                    if (!method.HasBody) continue;
                    foreach (var instr in method.Body.Instructions)
                    {
                        if (instr.Operand is MemberReference mr && mr.DeclaringType != null)
                        {
                            string decl = mr.DeclaringType.FullName;
                            Assert(!forbiddenUnityTypes.Contains(decl),
                                type.Name + "." + method.Name + " leaks Unity scene type " + decl);
                            string scope = mr.DeclaringType.Scope != null ? mr.DeclaringType.Scope.Name : "";
                            Assert(scope != "Assembly-CSharp" && scope != "Assembly-CSharp.dll",
                                type.Name + "." + method.Name + " leaks Assembly-CSharp type " + decl);
                        }
                    }
                }
            }
        }
    }

    private static void VerifyHotPathOptimizationInvariants()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var protocol = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.Protocol");
            foreach (string scratch in new[]
            {
                "_controlStateScratch", "_voiceScratch", "_boatStateScratch",
                "_envStateScratch", "_timeSyncScratch", "_npcBoatStateScratch",
                "_playerStateScratch"
            })
                Assert(protocol.Fields.Any(f => f.Name == scratch), "Protocol missing pooled scratch field " + scratch);

            var playerSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.PlayerSync");
            foreach (string nestedName in new[] { "RemoteAvatar", "PoseSegment" })
            {
                var nested = playerSync.NestedTypes.Single(t => t.Name == nestedName);
                foreach (var field in nested.Fields)
                {
                    Assert(field.FieldType.FullName != "SailwindCoop.Net.PlayerStateMsg",
                        "PlayerSync." + nestedName + "." + field.Name + " must not retain pooled PlayerStateMsg");
                    if (field.FieldType is GenericInstanceType git)
                        Assert(!git.GenericArguments.Any(a => a.FullName == "SailwindCoop.Net.PlayerStateMsg"),
                            "PlayerSync." + nestedName + "." + field.Name + " generic argument retains pooled PlayerStateMsg");
                }
            }

            var readBody = protocol.Methods.Single(m => m.Name == "ReadBodyInternal");
            Assert(readBody.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "NpcBoatStateMsg" && mr.Name == "DeserializeInto"),
                "Protocol.ReadBodyInternal does not call NpcBoatStateMsg.DeserializeInto");

            var crest = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CrestWaterSync");
            foreach (string mName in new[] { "Capture", "ApplyRemote" })
            {
                var method = crest.Methods.Single(m => m.Name == mName);
                Assert(!method.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "System.Reflection.FieldInfo" &&
                        (mr.Name == "GetValue" || mr.Name == "SetValue")),
                    "CrestWaterSync." + mName + " calls FieldInfo.GetValue/SetValue directly instead of typed FieldRef helpers");
            }

            var npc = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.NpcBoatSync");
            var hostEntry = npc.NestedTypes.Single(t => t.Name == "HostEntry");
            Assert(hostEntry.Fields.Any(f => f.Name == "Rb"), "NpcBoatSync.HostEntry must cache Rigidbody");

            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var flushRestored = items.Methods.Single(m => m.Name == "FlushRestoredItems");
            var resolvePlacement = items.Methods.Single(m => m.Name == "ResolveRestoredItemPlacement");
            Assert(flushRestored.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveRestoredItemPlacement"),
                "A4: ItemSync.FlushRestoredItems must delegate placement calculation to ResolveRestoredItemPlacement");
            var fieldOrder = resolvePlacement.Body.Instructions
                .Where(i => i.Operand is FieldReference fr && (fr.Name == "Attached" || fr.Name == "CrateId" || fr.Name == "Frame"))
                .Select(i => ((FieldReference)i.Operand).Name)
                .ToList();
            Assert(fieldOrder.Count >= 3 && fieldOrder[0] == "Attached" && fieldOrder[1] == "CrateId" && fieldOrder[2] == "Frame",
                "A4: ItemSync.ResolveRestoredItemPlacement must check Attached, then CrateId, before CoordFrame.World");
            var itemEntry = items.NestedTypes.Single(t => t.Name == "ItemEntry");
            var holderProp = itemEntry.Properties.Single(p => p.Name == "HolderNetId");
            Assert(holderProp.SetMethod != null && holderProp.SetMethod.IsPrivate,
                "ItemSync.ItemEntry.HolderNetId setter must stay private so updates maintain _heldEntries via SetHolder");
            var refreshItems = items.Methods.Single(m => m.Name == "RefreshItems" && m.Parameters.Any(p => p.ParameterType.Name == "RefreshBuffers"));
            var bindClientSpawn = items.Methods.Single(m => m.Name == "BindClientSpawn");
            foreach (var regMethod in new[] { refreshItems, bindClientSpawn })
            {
                Assert(regMethod.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "InHeldEntries"),
                    "ItemSync." + regMethod.Name + " must guard _heldEntries insertion with ItemEntry.InHeldEntries");
            }
            var heldItemOf = items.Methods.Single(m => m.Name == "HeldItemOf");
            Assert(heldItemOf.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_heldEntries") &&
                   !heldItemOf.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_byItem"),
                "ItemSync.HeldItemOf must scan _heldEntries rather than all _byItem");
            var applyHeld = items.Methods.Single(m => m.Name == "ApplyClientHeldOnHost");
            Assert(applyHeld.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_heldEntries") &&
                   !applyHeld.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_items"),
                "ItemSync.ApplyClientHeldOnHost must only scan the held registry");
            var tickInstruments = items.Methods.Single(m => m.Name == "TickInstruments");
            Assert(tickInstruments.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_instrumentEntries") &&
                   !tickInstruments.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_items"),
                "ItemSync.TickInstruments must scan _instrumentEntries rather than all _items");
            var bodyEffects = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AvatarBodyEffects");
            var isNearLitStove = bodyEffects.Methods.Single(m => m.Name == "IsNearLitStove");
            Assert(isNearLitStove.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "ShipItemRegistry" && mr.Name == "AnyLitStoveNear"),
                "AvatarBodyEffects.IsNearLitStove must query ShipItemRegistry.AnyLitStoveNear");
            var sendHeld = items.Methods.Single(m => m.Name == "SendHeldFromBelt");
            Assert(sendHeld.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_heldFromBeltScratch"),
                "ItemSync.SendHeldFromBelt must reuse _heldFromBeltScratch");

            var itemTick = items.Methods.Single(m => m.Name == "Tick");
            Assert(itemTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "FlushDeferredManifests"),
                "ItemSync.Tick must flush deferred manifests once leader baseline settles");
            Assert(itemTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "PeekWirePose") &&
                   itemTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "RecordHostSentPose") &&
                   itemTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsRestingDriftCandidate") &&
                   itemTick.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                       mr.DeclaringType.Name == "ItemStreamPolicy" && mr.Name == "CanRunRestingDriftSweep") &&
                   itemTick.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                       mr.DeclaringType.Name == "ItemStreamPolicy" && mr.Name == "EvaluateHostTick") &&
                   itemTick.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                       i.Operand is FieldReference fr && fr.DeclaringType.Name == "ItemStateMsg" && fr.Name == "Vel"),
                "ItemSync.Tick must drive ItemStreamPolicy.EvaluateHostTick and zero ItemStateMsg.Vel on reliable settle");

            var isRestingDrift = items.Methods.Single(m => m.Name == "IsRestingDriftCandidate");
            var freeCandidate = items.Methods.Single(m => m.Name == "IsLoosePhysicsCandidate");
            Assert(isRestingDrift.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsLoosePhysicsCandidate") &&
                   !isRestingDrift.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetItemRigidbody") &&
                   freeCandidate.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "itemRigidbodyC") &&
                   !freeCandidate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetItemRigidbody") &&
                   freeCandidate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "HasResolvedSharedDeckPlacement") &&
                   freeCandidate.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "NativeContainerReplica") &&
                   freeCandidate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsAttached") &&
                   freeCandidate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsHung") &&
                   isRestingDrift.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ReadItemRigidbodyKinematicGuards") &&
                   isRestingDrift.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gim &&
                       gim.Name == "GetComponent" && gim.GenericArguments.Any(a => a.Name == "MeshCollider")),
                "ItemSync.IsRestingDriftCandidate must guard unresolved/hidden/mod-attached/outOfRange/new-spawn items, avoid lazy GetItemRigidbody, and cover sleeping MeshCollider bodies");

            var sampleFreeMethod = items.Methods.Single(m => m.Name == "SampleFreePhysics");
            Assert(sampleFreeMethod.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_angularVelocity") &&
                   sampleFreeMethod.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryReadFloaterWaterY"),
                "F0/F2: ItemSync.SampleFreePhysics must check Rigidbody.angularVelocity and read floater's warm Crest height via TryReadFloaterWaterY");
            Assert(itemTick.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "ActiveQuietSeconds"),
                "F0: ItemSync.Tick must track ActiveQuietSeconds debounce");
            var pushPose = items.Methods.Single(m => m.Name == "PushRemoteItemPose");
            Assert(pushPose.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ObserveIdle"),
                "F0: ItemSync.PushRemoteItemPose must call FreePlayback.ObserveIdle on zero-velocity settle samples");
            var applyRemoteMethod = items.Methods.Single(m => m.Name == "ApplyRemote");
            var applyOps = applyRemoteMethod.Body.Instructions.ToList();
            int ensureHullsIdx = applyOps.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "EnsureActiveBoatHullsUpdated");
            int settledGuardLdfldIdx = ensureHullsIdx > 0
                ? applyOps.FindLastIndex(ensureHullsIdx - 1, i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldfld &&
                    i.Operand is FieldReference fr && fr.Name == "PuppetSettledWorld")
                : -1;
            int solidCargoIdx = ensureHullsIdx > 0
                ? applyOps.FindLastIndex(ensureHullsIdx - 1, i => i.Operand is FieldReference fr && fr.Name == "_solidCargo")
                : -1;
            int hasHullsIdx = ensureHullsIdx >= 0
                ? applyOps.FindIndex(ensureHullsIdx + 1, i => i.Operand is MethodReference mr && mr.Name == "HasActiveUnsyncedBoatHulls")
                : -1;
            int blocksHullIdx = hasHullsIdx >= 0
                ? applyOps.FindIndex(hasHullsIdx + 1, i => i.Operand is MethodReference mr && mr.Name == "BlocksUnsyncedBoatHull")
                : -1;
            Assert(settledGuardLdfldIdx >= 0 && solidCargoIdx > settledGuardLdfldIdx &&
                   ensureHullsIdx > solidCargoIdx && hasHullsIdx > ensureHullsIdx && blocksHullIdx > hasHullsIdx,
                "F3: ItemSync.ApplyRemote must guard EnsureActiveBoatHullsUpdated/BlocksUnsyncedBoatHull behind PuppetSettledWorld ldfld and _solidCargo check");

            var onItemReq = items.Methods.Single(m => m.Name == "OnItemRequest");
            var applyAccepted = items.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest");
            Assert(onItemReq.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyAcceptedItemRequest") &&
                   applyAccepted.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsLeaderManifestReady") &&
                   applyAccepted.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "QueueDeferredManifest"),
                "ItemSync.OnItemRequest must defer manifests while leader baseline is not ready");

            var isManifestReady = items.Methods.Single(m => m.Name == "IsLeaderManifestReady");
            Assert(isManifestReady.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "SessionGateway" && mr.Name == "get_IsDedicatedPlaying"),
                "ItemSync.IsLeaderManifestReady must require SessionGateway.IsDedicatedPlaying when Dedicated is active");

            var flushDeferred = items.Methods.Single(m => m.Name == "FlushDeferredManifests");
            Assert(flushDeferred.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "RefreshItems"),
                "ItemSync.FlushDeferredManifests must refresh _items immediately before sending deferred manifests");

            var pruneUnshared = items.Methods.Single(m => m.Name == "PruneUnsharedItems");
            Assert(pruneUnshared.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "ItemDedicatedBridge" && mr.Name == "IsAuthoritativeLiveItem"),
                "ItemSync.PruneUnsharedItems must protect live Dedicated ItemLedger items from premature peer manifests");

            var dedicatedBridge = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemDedicatedBridge");
            var shouldProtect = dedicatedBridge.Methods.Single(m => m.Name == "ShouldProtectFromPrune");
            Assert(shouldProtect.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "ClientItemLedger" && mr.Name == "IsLive"),
                "ItemDedicatedBridge.ShouldProtectFromPrune must check ClientItemLedger.IsLive");

            var sendManifest = items.Methods.Single(m => m.Name == "SendManifest");
            Assert(!sendManifest.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "NetPeer" && mr.Name == "Send"),
                "ItemSync.SendManifest must route tombstones through SessionGateway.Send, never raw NetPeer.Send");

            var hasSupport = items.Methods.Single(m => m.Name == "HasSolidSupportBelow");
            Assert(hasSupport.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "RaycastNonAlloc"),
                "ItemSync.HasSolidSupportBelow must use Physics.RaycastNonAlloc (zero allocations)");

            var sampleFree = items.Methods.Single(m => m.Name == "SampleFreePhysics");
            Assert(!sampleFree.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "sold"),
                "ItemSync.SampleFreePhysics must not reject owned items (ShipItem.sold == true means player-owned)");
            Assert(sampleFree.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_buoyancyCoeff"),
                "ItemSync.SampleFreePhysics must check SimpleFloatingObject._buoyancyCoeff > 0 so sinking items are never treated as floating");

            var collectLoose = items.Methods.Single(m => m.Name == "CollectLoose");
            Assert(collectLoose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "ClientFloatingOnCrest"),
                "ItemSync.CollectLoose must exclude placid ClientFloatingOnCrest items on clients");
            Assert(collectLoose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "NativeContainerReplica"),
                "ItemSync.CollectLoose must exclude NativeContainerReplica items on clients");
            Assert(collectLoose.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsLooseProjectileItem"),
                "ItemSync.CollectLoose must filter through IsLooseProjectileItem");

            var isLooseProjectile = items.Methods.Single(m => m.Name == "IsLooseProjectileItem");
            Assert(isLooseProjectile.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "currentCrateId") &&
                   isLooseProjectile.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "attached") &&
                   isLooseProjectile.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "inStove") &&
                   isLooseProjectile.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "nailed") &&
                   isLooseProjectile.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "sold") &&
                   isLooseProjectile.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetCurrentInventorySlot"),
                "ItemSync.IsLooseProjectileItem must exclude crate, attached, stove, nailed, unsold, and slotted items");

            var knockdown = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.PlayerKnockdown");
            var knockdownTick = knockdown.Methods.Single(m => m.Name == "Tick");
            Assert(knockdownTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsLooseProjectileItem") &&
                   knockdownTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "FrameOf") &&
                   knockdownTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_LocalPlayerBody") &&
                   knockdownTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "EvaluateStep"),
                "PlayerKnockdown.Tick must filter loose items, normalize shifting world frames via LocalPlayerBody, and require KnockdownFlight.EvaluateStep");

            var itemCatch = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemCatchSync");
            var catchUpdate = itemCatch.Methods.Single(m => m.Name == "UpdateTracks");
            var catchEval = itemCatch.Methods.Single(m => m.Name == "EvaluateCatchWindow");
            Assert(catchUpdate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsLooseProjectileItem") &&
                   catchUpdate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "FrameOf") &&
                   catchEval.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "FrameOf"),
                "ItemCatchSync must normalize shifting world frames consistently in both UpdateTracks and EvaluateCatchWindow");

            var keepWorldOwned = items.Methods.Single(m => m.Name == "KeepWorldOwned");
            Assert(keepWorldOwned.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "ItemComponents" && mr.Name == "PreserveWorldOwned") &&
                   !keepWorldOwned.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "ItemComponents" && mr.Name == "Capture"),
                "ItemSync.KeepWorldOwned must use narrow ItemComponents.PreserveWorldOwned without full Capture allocation");

            var applyWorldOwned = items.Methods.Single(m => m.Name == "ApplyWorldOwned");
            Assert(applyWorldOwned.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "ItemComponents" && mr.Name == "ApplyWorldOwned") &&
                   !applyWorldOwned.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetComponent"),
                "ItemSync.ApplyWorldOwned must delegate to cached ItemComponents.ApplyWorldOwned without GetComponent");

            var itemComponents = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemComponents");
            foreach (string mName in new[] { "PreserveWorldOwned", "ApplyWorldOwned" })
            {
                var wm = itemComponents.Methods.Single(m => m.Name == mName);
                Assert(!wm.Body.Instructions.Any(i => i.Operand is FieldReference fr &&
                        (fr.Name == "amount" || fr.Name == "Amount")),
                    "ItemComponents." + mName + " must never treat player/hand-owned Amount as world-owned");
            }

            var sendExtra = items.Methods.Single(m => m.Name == "SendExtraState");
            Assert(sendExtra.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "BuildSemanticProbe"),
                "ItemSync.SendExtraState must probe semantic state without BuildPose on unchanged items");

            var anchor = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorSync");
            var anchorTick = anchor.Methods.Single(m => m.Name == "Tick");
            Assert(anchorTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CaptureStateInto"),
                "AnchorSync.Tick must probe via reusable CaptureStateInto");
            var anchorCapture = anchor.Methods.Single(m => m.Name == "CaptureStateInto");
            Assert(anchorCapture.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                    i.Operand is FieldReference fr && fr.Name == "Generation"),
                "AnchorSync.CaptureStateInto must reset Generation = 0 on reused AnchorStateMsg so shipyard refit increments take effect");

            var mooring = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MooringSync");
            var sendCarry = mooring.Methods.Single(m => m.Name == "SendCarryState");
            Assert(sendCarry.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_outboundState"),
                "MooringSync.SendCarryState must reuse _outboundState");
            Assert(sendCarry.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                    i.Operand is FieldReference fr && fr.Name == "Generation"),
                "MooringSync.SendCarryState must reset Generation = 0 on reused _outboundState so shipyard refit increments take effect");

            var controlTrack = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlTrack");
            var captureTrack = controlTrack.Methods.Single(m => m.Name == "Capture");
            Assert(captureTrack.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "Abs"),
                "ControlTrack.Capture must apply epsilon threshold via Math.Abs");
        }
    }

    private static void VerifyPooledDeferSafety()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var protocol = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.Protocol");
            var refit = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardSync");
            var defer = refit.Methods.Single(m => m.Name == "Defer");

            // Every pooled message type in Protocol must either NOT implement IBoatLayoutMessage
            // or be explicitly cloned before ShipyardRefitSync.Defer queues it.
            var pooledTypes = protocol.Fields
                .Where(f => f.Name.EndsWith("Scratch", StringComparison.Ordinal))
                .Select(f => f.FieldType.Resolve())
                .Where(t => t != null)
                .ToList();
            Assert(pooledTypes.Count >= 6, "expected at least 6 pooled message scratch fields");
            foreach (var msgType in pooledTypes)
            {
                bool isLayout = msgType.Interfaces.Any(i => i.InterfaceType.FullName == "SailwindCoop.Net.IBoatLayoutMessage");
                if (!isLayout) continue;
                bool clonedInDefer = defer.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == msgType.FullName && mr.Name == "Clone");
                Assert(clonedInDefer,
                    "Pooled message " + msgType.Name + " implements IBoatLayoutMessage but is not cloned in ShipyardRefitSync.Defer");
            }
        }
    }

    private static void VerifyReliableAndActorInvariants()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var peerExt = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.PeerExt");
            var sendWritten = peerExt.Methods.Single(m => m.Name == "SendWritten" && m.Parameters.Count == 4);
            Assert(sendWritten.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ChannelForSend"),
                "PeerExt.SendWritten does not delegate channel selection to ChannelForSend");

            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var flushRestored = items.Methods.Single(m => m.Name == "FlushRestoredItems");
            var resolvePlacement = items.Methods.Single(m => m.Name == "ResolveRestoredItemPlacement");
            Assert(flushRestored.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveRestoredItemPlacement"),
                "A4: ItemSync.FlushRestoredItems must delegate placement calculation to ResolveRestoredItemPlacement");
            var fieldOrder = resolvePlacement.Body.Instructions
                .Where(i => i.Operand is FieldReference fr && (fr.Name == "Attached" || fr.Name == "CrateId" || fr.Name == "Frame"))
                .Select(i => ((FieldReference)i.Operand).Name)
                .ToList();
            Assert(fieldOrder.Count >= 3 && fieldOrder[0] == "Attached" && fieldOrder[1] == "CrateId" && fieldOrder[2] == "Frame",
                "A4: ItemSync.ResolveRestoredItemPlacement must check Attached, then CrateId, before CoordFrame.World");
            var clearActor = items.Methods.Single(m => m.Name == "ClearRemoteActor");
            Assert(clearActor.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "DiscardCargoPreparationsForActor"),
                "ItemSync.ClearRemoteActor does not clear staged cargo preparations");
        }
    }

    private static IEnumerable<MethodDefinition> AllMethods(TypeDefinition type)
        => type.Methods.Concat(type.NestedTypes.SelectMany(AllMethods));

    private static string FormatMethodSignature(MethodDefinition method)
        => method.Name + "(" + string.Join(",", method.Parameters.Select(p => p.ParameterType.Name)) + ")";

    private static void VerifyAssemblyMembers(string assemblyPath, string label,
        Dictionary<string, string[]> fields, Dictionary<string, string[]> methods)
    {
        using (var assembly = AssemblyDefinition.ReadAssembly(assemblyPath))
        {
            var types = assembly.MainModule.Types.ToDictionary(t => t.FullName);
            if (fields != null)
            {
                foreach (var pair in fields)
                {
                    Assert(types.TryGetValue(pair.Key, out var type), "missing game type " + pair.Key + " in " + label);
                    foreach (string field in pair.Value)
                        Assert(type.Fields.Any(f => f.Name == field), pair.Key + "." + field + " field absent in " + label);
                }
            }
            if (methods != null)
            {
                foreach (var pair in methods)
                {
                    Assert(types.TryGetValue(pair.Key, out var type), "missing game type " + pair.Key + " in " + label);
                    foreach (string m in pair.Value)
                        Assert(type.Methods.Any(method => FormatMethodSignature(method) == m), pair.Key + "." + m + " method absent in " + label);
                }
            }
        }
    }

    private static void VerifyGameReflectionTargets()
    {
        string gamePath = GameAssemblyPath();
        string managedDir = Path.GetDirectoryName(gamePath);

        var gameFields = new Dictionary<string, string[]>
        {
            { "PlayerCrouching", new[] { "crouching", "initialHeight", "currentHeadHeight" } },
            { "FootstepsAudio", new[] { "currentClips", "stepLength", "maxSpeed", "audio" } },
            { "ShipItemFishingRod", new[] { "bobberJoint", "bobberBody", "currentTargetLength", "targetReelVolume", "activated", "holding", "throwing", "reelAudio", "currentRodBend", "staticBobber", "fish", "initialBobberPos", "minLength", "maxLength" } },
            { "ShipItemChipLog", new[] { "bobberJoint", "bobberBody", "currentTargetLength", "targetReelVolume", "activated", "holding", "throwing", "reelAudio", "thrown", "initialBobberPos", "minLength", "maxLength" } },
            { "FishingRodFish", new[] { "rod", "rodRotator", "tensionAudio", "fishEnergy", "currentTargetTension", "fishTimer", "pullForce", "snapTimer", "lastLineLength" } },
            { "GPButtonSteeringWheel", new[] { "locked", "rotHandle" } },
            { "GoPointer", new[] { "stickyClickedButton", "clickedButton", "bigItemLocalPos", "bigItemLocalRot", "decolLocalPos", "pointedAtButton", "hit", "heldItem", "currentThrowPower" } },
            { "GoPointerButton", new[] { "stickyClickedBy" } },
            { "Mug", new[] { "currentHeat" } },
            { "MouthCol", new[] { "eatAudio", "drinkAudio" } },
            { "ShipItemAxe", new[] { "swingingBack" } },
            { "ShipItemOar", new[] { "isRowing", "rowProgress" } },
            { "ShipItemHammer", new[] { "swingingBack" } },
            { "MissionListUI", new[] { "UIActive", "currentPortDude" } },
            { "EconomyUI", new[] { "uiActive" } },
            { "MapTableCamera", new[] { "trackMouse", "protActive" } },
            { "MapChart", new[] { "drawingLine", "currentLine", "originalParent", "originalLocalPos", "originalLocalRot" } },
            { "BoatHorizon", new[] { "updateCooldown" } },
            { "PlayerEmbarkerNew", new[] { "currentBoat", "currentSmallCol", "frameDelay", "embarked" } },
            { "Anchor", new[] { "set", "groundedCols" } },
            { "ShipItemPipe", new[] { "smokeParticles", "inhaleAudio", "sparkAudio", "currentHeat", "tobaccoGraphics" } },
            { "ShipItemQuadrant", new[] { "inspecting" } },
            { "ShipItemSpyglass", new[] { "currentZoom" } },
            { "BilgePump", new[] { "audio" } },
            { "BoatDamage", new[] { "boat", "baseBuoyancy", "boatCol" } },
            { "BoatDamageWater", new[] { "damage", "heightRange", "minScale", "minScaleY", "joint", "renderer", "body", "anchor", "sunkTime" } },
            { "BoatPhysicsSwitcher", new[] { "paused" } },
            { "TouchRotateHandle", new[] { "debugGrabbed", "grabbable" } },
            { "RudderNew", new[] { "currentAngle" } },
            { "Rudder", new[] { "currentAngle" } },
            { "GPButtonRopeWinch", new[] { "lastAngle" } },
            { "OceanUpdaterCrest", new[] { "currentMult", "wavesUp", "wavesDown", "targetInertiaAngle", "windWaves", "inertiaWaves", "timer" } },
            { "Cleaner", new[] { "item", "audio" } },
            { "SaveableObject", new[] { "extraCleanables" } },
            { "WorldItemSpawner", new[] { "item", "itemSpawnerIndex" } },
            { "GPButtonTrapdoor", new[] { "inMotion" } },
            { "GPButtonHouseDoor", new[] { "closedRot", "openRot", "open", "inMotion" } },
            { "CookableFoodKettle", new[] { "kettle", "boilAudio" } },
            { "ShipItemStove", new[] { "fuelTrigger", "currentHeat", "slots" } },
            { "IslandMarketWarehouseArea", new[] { "goodsInArea" } },
            { "ShipItem", new[] { "frameCounter", "currentBoatCollider", "currentlyStayedEmbarkCol", "farLod", "shopPos", "shopArea" } },
            { "BoatMass", new[] { "itemsOnBoat" } },
            { "BoatLocalItems", new[] { "cachedItems" } },
            { "ItemRigidbody", new[] { "onBoat" } },
            { "PickupableItemCollisionChecker", new[] { "collidedCols" } },
            { "UISoundPlayer", new[] { "audioSources", "uiSounds", "liquidPour", "gold", "parchmentSounds", "parchmentOpen", "parchmentClose", "writingSounds" } },
            { "RefsDirectory", new[] { "LODtemplateFar" } },
            { "ShipItemLight", new[] { "on", "light", "paperRenderer", "paperOffMat" } },
            { "PortDude", new[] { "port" } },
            { "PickupableBoatMooringRope", new[] { "justUnmoored", "lengthAdjuster", "mooredToSpring" } },
            { "SaveLoadManager", new[] { "npcBoats", "busy", "gameVersion" } },
            { "PipeExhaleEffect", new[] { "audio" } },
            { "BoatSplash", new[] { "audio" } },
            { "WinchAudioPlayer", new[] { "audios" } },
            { "SwimEffects", new[] { "swimAudioVolume" } },
            { "Recovery", new[] { "boatRecovered", "ports" } },
            { "SaveBoatCustomizationData", new[] { "customColors" } },
            { "PurchasableBoat", new[] { "purchaseUI" } },
            { "Sleep", new[] { "currentSleepDuration", "sleepCooldown", "timeskipSleep" } },
            { "WeatherStorms", new[] { "storms" } },
            { "Sun", new[] { "OnNewDay" } },
            { "IslandHorizon", new[] { "initialHeight" } },
            { "StartMenu", new[] { "animsPlaying", "startUI", "settingsUI", "recoveryUI", "confirmQuitUI" } },
            { "GPButtonControlToggle", new[] { "type", "linkedToggle", "controlsMenuToEnable", "offMaterial", "onMaterial" } },
            { "GPButtonKeybinding", new[] { "inputName", "input2", "controllerButton" } },
            { "GPButtonResetKeybindings", new[] { "keybindButtons" } },
            { "NPCAnimations", new[] { "breatheParts", "head", "baseRots", "headInitialRot" } },
            { "PsychoticLab.CharacterCustomizer", new[] { "mat", "male", "female", "allGender" } },
        };
        var gameMethods = new Dictionary<string, string[]>
        {
            { "ShipItemFishingRod", new[] { "UpdateBend()", "UpdateRope()", "UpdateHook()" } },
            { "ShipItemChipLog", new[] { "UpdateRope()" } },
            { "GPButtonSteeringWheel", new[] { "ApplyRudderRotation()" } },
            { "PlayerEmbarkerNew", new[] { "TeleportToWalkCol()", "PlayerEmbark()", "PlayerDisembark()", "ObserverTriggerEnter(Collider)", "OnTriggerEnter(Collider)" } },
            { "BoatHorizonPerformanceSwitcher", new[] { "SetHidden(BoatHorizon,Boolean)" } },
            { "OceanUpdaterCrest", new[] { "Update()" } },
            { "Sun", new[] { "SunPaused()" } },
            { "ShipItemFoldable", new[] { "Fold()", "Unfold()" } },
            { "WorldItemSpawner", new[] { "Update()" } },
            { "SaveLoadManager", new[] { "LoadGame(Int32)", "DoSaveGame(Boolean)" } },
            { "FoodState", new[] { "UpdateLookText()" } },
            { "ShipItemSpyglass", new[] { "UpdateMovingParts()", "UpdateCapsuleCol()" } },
            { "IslandMarketWarehouseArea", new[] { "IsGoodValid(Good)" } },
            { "ShipItem", new[] { "ExitBoat()", "DestroyItem()", "Sell()" } },
            { "ShipItemLight", new[] { "SetLight(Boolean)" } },
            { "PickupableBoatMooringRope", new[] { "ThrowRopeSequenceLocal(Vector3)" } },
            { "FloatingOriginManager", new[] { "Shift(Int32,Int32)" } },
            { "Recovery", new[] { "RecoverPlayer(RecoveryReason)", "DoRecoverPlayer(RecoveryReason)", "RecoverBoat(RecoveryPort)", "GetCargoLossChance()" } },
            { "DayLog", new[] { "LogRecovery(Int32)" } },
            { "PurchasableBoat", new[] { "PurchaseBoat()" } },
            { "StartMenu", new[] { "MoveMenuToPlayer()", "EnableStartMenu()", "DisableStartMenu()", "GameToSettings()", "SettingsToGame()", "DisableRecoveryMenu()", "EnableQuitConfirmMenu()", "ButtonClick(StartMenuButtonType)", "LoadGame(Int32)", "LateUpdate()" } },
            { "IslandMarket", new[] { "PurchaseGood(Int32)", "SellGood(Int32)" } },
            { "PortDude", new[] { "OnTriggerEnter(Collider)" } },
        };
        VerifyAssemblyMembers(gamePath, "Assembly-CSharp", gameFields, gameMethods);
        VerifyHarmonyTargetAudit(gamePath);
        VerifyNativeSettingsMenuMetadata(gamePath);

        var crestFields = new Dictionary<string, string[]>
        {
            { "Crest.OceanRenderer", new[] { "_timeProvider" } },
            { "Crest.ShapeGerstnerBatched", new[] { "_phases", "_weight", "_windDirectionAngle" } },
            { "Crest.TimeProviderCustom", new[] { "_time", "_deltaTime" } },
            { "Crest.SimpleFloatingObject", new[] { "_buoyancyCoeff", "_raiseObject" } },
        };
        VerifyAssemblyMembers(Path.Combine(managedDir, "Crest.dll"), "Crest.dll", crestFields, null);

        var oculusFields = new Dictionary<string, string[]>
        {
            { "OVRPlayerController", new[] { "MoveThrottle" } },
        };
        var oculusMethods = new Dictionary<string, string[]>
        {
            { "GameInput", new[] { "GetKeyDown(InputName)", "GetKey(InputName)", "GetKeyUp(InputName)", "GetPrimaryVertical()", "GetKeyCode(InputName,Boolean,Boolean)" } },
        };
        VerifyAssemblyMembers(Path.Combine(managedDir, "Oculus.VR.dll"), "Oculus.VR.dll", oculusFields, oculusMethods);
        var audioMethods = new Dictionary<string, string[]>
        {
            { "UnityEngine.AudioLowPassFilter", new[] { "set_cutoffFrequency(Single)", "set_lowpassResonanceQ(Single)" } },
        };
        VerifyAssemblyMembers(Path.Combine(managedDir, "UnityEngine.AudioModule.dll"), "UnityEngine.AudioModule.dll", null, audioMethods);
    }

    private static void VerifyAudioOcclusionWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var occ = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.WorldAudioOcclusion");
            var occCalls = occ.Methods.Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as MethodReference)
                .Where(m => m != null)
                .ToArray();
            Assert(occCalls.Any(m => m.Name == "RaycastNonAlloc"), "WorldAudioOcclusion must use Physics.RaycastNonAlloc");
            Assert(!occCalls.Any(m => m.Name == "RaycastAll" || m.Name == "SphereCastAll"), "WorldAudioOcclusion must not allocate RaycastAll arrays");
            Assert(!occCalls.Any(m => m.Name == "set_queriesHitBackfaces"), "WorldAudioOcclusion must not mutate global Physics.queriesHitBackfaces");
            Assert(!occCalls.Any(m => m.Name == "GetComponentsInChildren" && m.Parameters.Count == 1),
                "WorldAudioOcclusion must use List-backed GetComponentsInChildren overload to avoid array allocations");
            Assert(occ.Methods.Any(m => m.Name == "IsOffsetBypassBlocked"), "WorldAudioOcclusion must guard offset probes against wall/ceiling tunneling");
            Assert(occ.Methods.Any(m => m.Name == "EnsureAllBoatsSeeded"), "WorldAudioOcclusion must pre-seed boat roots before caching Roles");
            Assert(occCalls.Any(m => m.Name == "get_sharedMesh"), "WorldAudioOcclusion must filter thin MeshColliders via sharedMesh bounds");

            var playerSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.PlayerSync");
            var polish = playerSync.Methods.Single(m => m.Name == "ApplyAvatarPolish");
            Assert(polish.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "GetPeerOcclusionRange"),
                "ApplyAvatarPolish must query VoiceSync.GetPeerOcclusionRange rather than gating on visual hasVoice");

            var voice = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Voice.VoiceSpeaker");
            var voiceCalls = voice.Methods.Concat(voice.NestedTypes.SelectMany(nt => nt.Methods))
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as MethodReference)
                .Where(m => m != null)
                .ToArray();
            Assert(!voiceCalls.Any(m => m.DeclaringType.FullName == "UnityEngine.AudioLowPassFilter" ||
                (m is GenericInstanceMethod gim && gim.GenericArguments.Any(a => a.FullName == "UnityEngine.AudioLowPassFilter"))),
                "VoiceSpeaker must filter inside OnAudioFilterRead rather than attaching AudioLowPassFilter");

            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            var teardown = coop.Methods.Single(m => m.Name == "TeardownSession");
            Assert(teardown.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.DeclaringType.FullName == "SailwindCoop.Sync.WorldAudioOcclusion" && m.Name == "Clear"),
                "TeardownSession must clear WorldAudioOcclusion caches");
        }
    }

    // Inspect the body actually reached by the live three-argument cold-join entry, not
    // an unrelated method that happens to contain save conversion or export code.
    internal static MethodDefinition ColdJoinSynthesisBody(AssemblyDefinition plugin)
    {
        var type = plugin.MainModule.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer");
        var entry = type.Methods.Single(m => m.Name == "SynthesizeSaveContainer" && m.Parameters.Count == 3);
        var core = type.Methods.Single(m => m.Name == "SynthesizeSaveContainerCore" && m.Parameters.Count == 5);
        Assert(entry.Body.Instructions.Any(i => i.Operand is MethodReference r && r.FullName == core.FullName &&
               i.Previous?.OpCode == Mono.Cecil.Cil.OpCodes.Ldnull &&
               i.Previous.Previous?.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1), "cold join must call the shared save synthesizer in cold mode");
        return core;
    }

    private static void VerifyDedicatedParityWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var synthSave = ColdJoinSynthesisBody(plugin);
            Assert(synthSave.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "DeriveWorldGuid") &&
                   synthSave.Body.Instructions.Any(i => Equals(i.Operand, DiceJournal.SaveKey)),
                "SynthesizeSaveContainer must derive deterministic world GUID into modData[DiceJournal.SaveKey]");
            Assert(!synthSave.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_8) &&
                   synthSave.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "Copy"),
                "SynthesizeSaveContainer must clamp/copy playerReputation and playerCurrency instead of allocating 8-slot arrays");

            var bubbles = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BubbleClientController");
            var bubbleTick = bubbles.Methods.Single(m => m.Name == "Tick");
            var tickCalls = bubbleTick.Body.Instructions
                .Where(i => i.Operand is MethodReference)
                .Select(i => ((MethodReference)i.Operand).Name)
                .ToList();
            int farIdx = tickCalls.IndexOf("SendFarBoatStatesNow");
            int cpIdx = tickCalls.IndexOf("SendCheckpointNow");
            Assert(farIdx >= 0 && cpIdx > farIdx,
                "BubbleClientController.Tick must emit SendFarBoatStatesNow before SendCheckpointNow early return");
            var bubbleAssign = bubbles.Methods.Single(m => m.Name == "OnBubbleAssign");
            Assert(bubbleAssign.ReturnType.FullName == "System.Boolean",
                "BubbleClientController.OnBubbleAssign must return bool to guard stale epochs");
            Assert(bubbleAssign.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "OnLeaderNetIdChanged"),
                "BubbleClientController.OnBubbleAssign must notify OnLeaderNetIdChanged");
            Assert(bubbles.Methods.Any(m => m.Name == "HasMember"),
                "BubbleClientController must expose HasMember");
            var dedSession = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            var acceptedPeerMsg = dedSession.Methods.Single(m => m.Name == "IsAcceptedBubblePeerMessage");
            Assert(acceptedPeerMsg.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "HasMember"),
                "DedicatedClientSession.IsAcceptedBubblePeerMessage must filter parted bubble peers via HasMember");

            var farBoats = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.FarBoatRenderer");
            var farTick = farBoats.Methods.Single(m => m.Name == "Tick");
            Assert(farTick.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "ApplyCompactSails"),
                "FarBoatRenderer.Tick must apply SailUnrollCompact sail silhouette state");

            var boatsSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatSync");
            Assert(boatsSync.Methods.Any(m => m.Name == "SnapDetachedAnchorIfStretched"),
                "BoatSync must define SnapDetachedAnchorIfStretched");
            var promoLeader = boatsSync.Methods.Single(m => m.Name == "PromoteToDynamicLeader");
            Assert(promoLeader.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "SnapDetachedAnchorIfStretched"),
                "BoatSync.PromoteToDynamicLeader must snap stretched detached anchors before dynamic handover");

            var mooring = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MooringSync");
            Assert(mooring.Methods.Any(m => m.Name == "ResetClientResync"),
                "MooringSync must expose ResetClientResync");
            var tickCarry = mooring.Methods.Single(m => m.Name == "TickCarry");
            Assert(tickCarry.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "Holder") &&
                   tickCarry.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "RestoreCarry"),
                "MooringCarrySync.TickCarry must release unheld slaved rope carries when promoted to simulates");

            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var flushRestored = items.Methods.Single(m => m.Name == "FlushRestoredItems");
            var resolvePlacement = items.Methods.Single(m => m.Name == "ResolveRestoredItemPlacement");
            Assert(flushRestored.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveRestoredItemPlacement"),
                "A4: ItemSync.FlushRestoredItems must delegate placement calculation to ResolveRestoredItemPlacement");
            var fieldOrder = resolvePlacement.Body.Instructions
                .Where(i => i.Operand is FieldReference fr && (fr.Name == "Attached" || fr.Name == "CrateId" || fr.Name == "Frame"))
                .Select(i => ((FieldReference)i.Operand).Name)
                .ToList();
            Assert(fieldOrder.Count >= 3 && fieldOrder[0] == "Attached" && fieldOrder[1] == "CrateId" && fieldOrder[2] == "Frame",
                "A4: ItemSync.ResolveRestoredItemPlacement must check Attached, then CrateId, before CoordFrame.World");
            foreach (string mName in new[] { "FlushTradeSales", "TickTradeSales", "QueueCargoTrade" })
            {
                var method = items.Methods.Single(m => m.Name == mName);
                Assert(method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "EnsureDedicatedTradeWorld"),
                    "ItemSync." + mName + " must call EnsureDedicatedTradeWorld");
            }

            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            var dispatch = coop.Methods.Single(m => m.Name == "OnGameMessage");
            Assert(dispatch.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "SendTradeSaleBaseline"),
                "CoopBehaviour.OnGameMessage ResyncDomain.World must call Items.SendTradeSaleBaseline");
            var teardown = coop.Methods.Single(m => m.Name == "TeardownSession");
            Assert(teardown.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "RestoreDedicatedSlotState"),
                "CoopBehaviour.TeardownSession must call RestoreDedicatedSlotState");
        }
    }

    private static void VerifyBlocks1To4ArchitectureInvariants()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            // 1. All Sync.Compat & migrated Sync.Economy classes must have zero direct CoopNet::get_Role calls
            string[] migratedTypes =
            {
                "SailwindCoop.Sync.FinancedCargoSync",
                "SailwindCoop.Sync.OfficeStateSync",
                "SailwindCoop.Sync.MarketSync",
                "SailwindCoop.Sync.BetterPortsDockSync",
            };
            foreach (var typeDef in plugin.MainModule.Types)
            {
                if (typeDef.Namespace != "SailwindCoop.Sync") continue;
                bool isCompat = typeDef.Name.EndsWith("Compat", StringComparison.Ordinal) ||
                                Array.IndexOf(migratedTypes, typeDef.FullName) >= 0;
                if (!isCompat) continue;

                foreach (var m in AllMethods(typeDef))
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.Operand is MethodReference mr &&
                            mr.DeclaringType.FullName == "SailwindCoop.Net.CoopNet" &&
                            mr.Name == "get_Role")
                        {
                            throw new Exception($"Migrated compat/economy type {typeDef.FullName}.{m.Name} still calls CoopNet.Role directly.");
                        }
                    }
                }
            }

            // 2. CoopBehaviour EmbeddedHost contract + Update/Teardown/OnMemberDeparted wiring
            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            foreach (string requiredMethod in new[]
            {
                "get_EmbeddedHost", "get_IsBubbleHosting", "get_BubbleHostPort",
                "get_BubbleHostSummary", "get_LastDedicatedAdminReply",
                "StartEmbeddedBubbleHostSession", "StopEmbeddedBubbleHostSession",
                "SyncEmbeddedBubbleWorldToSave", "SendDedicatedAdminCommand",
            })
            {
                Assert(coop.Methods.Any(m => m.Name == requiredMethod),
                    "CoopBehaviour missing required contract member: " + requiredMethod);
            }

            var update = coop.Methods.Single(m => m.Name == "Update");
            Assert(update.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "SailwindCoop.Runtime.EmbeddedHostController" && mr.Name == "TickRealtime"),
                "CoopBehaviour.Update must call EmbeddedHostController.TickRealtime");

            bool clearsThrowingHooks = coop.Methods
                .Concat(coop.NestedTypes.SelectMany(nt => nt.Methods))
                .Where(m => m.HasBody)
                .Any(m => m.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.ThrowingHooksCompat" &&
                    mr.Name == "ClearRemoteActor"));
            Assert(clearsThrowingHooks, "CoopBehaviour (Dedicated OnMemberDeparted) must call ThrowingHooksCompat.ClearRemoteActor");

            // 3. BoatTeleport excludes far-ghost proxies
            var tp = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatTeleport");
            var ghostCheck = tp.Methods.Single(m => m.Name == "IsFarGhostProxy");
            Assert(ghostCheck.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "SailwindCoop.Sync.FarBoatRenderer" && mr.Name == "DrivesBody"),
                "BoatTeleport.IsFarGhostProxy must check FarBoatRenderer.DrivesBody");

            // 4. WorldPackExporter & ClientBootstrapSynthesizer SkipDiskStage
            var wpe = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.WorldPackExporter");
            Assert(wpe.Methods.Any(m => m.Name == "ExportDatabaseToSave"),
                "WorldPackExporter must expose ExportDatabaseToSave");

            var synth = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClientBootstrapSynthesizer");
            Assert(synth.Methods.Any(m => m.Name == "get_SkipDiskStage") &&
                   synth.Methods.Any(m => m.Name == "get_LastSynthesizedSaveBytes"),
                "ClientBootstrapSynthesizer must expose SkipDiskStage and LastSynthesizedSaveBytes");

            // 5. CoopMenuUI maintains snapshot fields and UI controls
            var menu = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopMenuUI");
            foreach (string fieldName in new[] { "_viewIsBubbleHosting", "_viewIsDedicated", "_viewHasLastAdminReply" })
                Assert(menu.Fields.Any(f => f.Name == fieldName), "CoopMenuUI missing snapshot field: " + fieldName);
            var snapshot = menu.Methods.Single(m => m.Name == "Snapshot");
            Assert(snapshot.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_viewIsBubbleHosting"),
                "CoopMenuUI.Snapshot must update _viewIsBubbleHosting");

            var setPlayerName = menu.Methods.Single(m => m.Name == "SetPlayerName");
            Assert(setPlayerName.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsDedicatedActive") &&
                   setPlayerName.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsBubbleHosting"),
                "CoopMenuUI.SetPlayerName must block edits during Dedicated and Bubble Host sessions");

            var settingsUi = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameCoopSettingsUI");
            var profileOwner = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            bool CallsNamed(MethodDefinition method, TypeDefinition owner, string name) =>
                method.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == owner.FullName && mr.Name == name);
            var manage = profileOwner.Methods.Single(x => x.Name == "get_CanManageClientProfile");
            Assert(CallsNamed(manage, profileOwner, "get_IsDedicatedActive") &&
                   CallsNamed(manage, profileOwner, "get_IsBubbleHosting"),
                "the shared profile guard must block name edits during Dedicated and Bubble Host sessions");
            var draft = settingsUi.Methods.Single(x => x.Name == "CanCommitNameDraft");
            Assert(CallsNamed(draft, profileOwner, "get_CanManageClientProfile") &&
                   CallsNamed(draft, profileOwner, "get_ClientProfileRevision"),
                "even an already-open draft must recheck the session and profile before committing");
            foreach (string mName in new[] { "OnPlayerNamePressed", "CommitNameDraft", "RefreshGeneral" })
            {
                var m = settingsUi.Methods.Single(x => x.Name == mName);
                Assert(CallsNamed(m, profileOwner, "get_CanManageClientProfile") ||
                       CallsNamed(m, settingsUi, "CanCommitNameDraft"),
                    "GameCoopSettingsUI." + mName + " must enforce the same guard, directly or through the exact draft");
            }

            var inputScope = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.InputScopePatches");
            var presentWheel = inputScope.Methods.Single(m => m.Name == "PresentWheel");
            Assert(presentWheel.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsRemotelySimulatedWheel"),
                "InputScopePatches.PresentWheel must delegate to ControlsSync.IsRemotelySimulatedWheel for Bubble/P2P parity");
        }
    }

    private static string ResolveGameRootDir(string repoDir)
    {
        string isoRoot = Path.Combine(repoDir, "bin", "IsolatedGameRefs");
        if (Directory.Exists(Path.Combine(isoRoot, "Sailwind_Data", "Managed")))
            return isoRoot;
        var metadata = (AssemblyMetadataAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(
            typeof(AssemblyMetadataAttribute), false).FirstOrDefault(a => ((AssemblyMetadataAttribute)a).Key == "GameDir");
        return metadata != null && !string.IsNullOrEmpty(metadata.Value) ? metadata.Value : isoRoot;
    }

    private static void VerifyDedicatedModCapabilities()
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string repoDir = FindRepoRoot();
        string isoRoot = ResolveGameRootDir(repoDir);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");

        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string dir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(dir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };

        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type capsType = asm.GetType("SailwindCoop.Sync.DedicatedModCapabilities", throwOnError: true);
            MethodInfo fromGuids = capsType.GetMethod("FromGuids", BindingFlags.Public | BindingFlags.Static);
            MethodInfo aggregate = capsType.GetMethod("AggregateFeatures", BindingFlags.Public | BindingFlags.Static);
            Assert(fromGuids != null && aggregate != null, "DedicatedModCapabilities methods missing");

            var input = new List<string>
            {
                "com.sailwind.coop",
                "com.sailwind.coop.devconsole",
                "com.sailwind.helmvr",
                "com.skeptic043.sailwind.helmvr",
                "com.skeptic043.sailwind.voyagerecorder",
                "com.skeptic043.sailwind.newbeginnings",
                "com.nandbrew.boatcolors",
                "fluffyjesus.sailwind.sailemblems",
                "local.sailwind.radio",
                "com.skeptic043.sailwind.custompaintings",
                "com.nandbrew.boatcolors", // duplicate
                "custom.excluded.mod",
            };
            for (int i = 0; i < 140; i++) input.Add("zzz.example.mod." + i.ToString("D3"));

            object[] entries = (object[])fromGuids.Invoke(null, new object[] { input, new[] { "custom.excluded.mod" }, null });
            Assert(entries.Length > 140, "Expected the full inventory beyond 128 capabilities, got " + entries.Length);

            Type entryType = entries[0].GetType();
            FieldInfo guidField = entryType.GetField("Guid");
            string[] guids = entries.Select(e => (string)guidField.GetValue(e)).ToArray();
            Assert(guids.Count(g => g.StartsWith("zzz.example.mod.", StringComparison.Ordinal)) == 140,
                "A later mod disappeared from the client inventory");
            Assert(!guids.Contains("com.sailwind.coop") && !guids.Contains("com.sailwind.coop.devconsole") &&
                   !guids.Contains("com.skeptic043.sailwind.voyagerecorder") &&
                   !guids.Contains("com.skeptic043.sailwind.newbeginnings") &&
                   !guids.Contains("com.sailwind.helmvr") && !guids.Contains("custom.excluded.mod"),
                "Built-in or excluded GUID escaped filtering");
            Assert(guids.Contains("com.skeptic043.sailwind.helmvr"),
                "Canonical HelmVR stays visible for explicit requirements and older pinned servers");
            Assert(guids.Contains("com.nandbrew.boatcolors") && guids.Contains("fluffyjesus.sailwind.sailemblems") &&
                   guids.Contains("local.sailwind.radio") && guids.Contains("com.skeptic043.sailwind.custompaintings"),
                "Expected mapped mod GUIDs missing");

            ulong mask = (ulong)aggregate.Invoke(null, new object[] { entries });
            Assert(mask != 0UL && (mask & (1UL << 32)) != 0UL && (mask & (1UL << 22)) != 0UL,
                "Expected 64-bit aggregated ModFeatures bitmask with Radio + CustomPaintings, got 0x" + mask.ToString("X"));
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static void VerifyModCapabilityMapClamping()
    {
        Assert(ModCapabilityMap.ClampClientFlags("com.unknown.spoof", 0xFFFFFFFFFFFFFFFFUL) == ModFeatures.None,
            "Unmapped GUID must clamp to ModFeatures.None");
        Assert(ModCapabilityMap.ClampClientFlags("com.nandbrew.boatcolors", 0UL) == ModFeatures.None,
            "Disabled entry claiming 0UL must remain ModFeatures.None");
        ModFeatures clamped = ModCapabilityMap.ClampClientFlags("com.nandbrew.boatcolors", 0xFFFFFFFFFFFFFFFFUL);
        Assert(clamped == ModFeatures.BoatColors,
            "BoatColors must clamp away unrelated bits, got " + clamped);
        ModFeatures radio = ModCapabilityMap.ClampClientFlags("local.sailwind.radio", 0xFFFFFFFFFFFFFFFFUL);
        Assert(radio == ModFeatures.SailwindRadio,
            "Sailwind Radio must preserve 1UL<<22, got " + radio);
        ModFeatures paintings = ModCapabilityMap.ClampClientFlags("com.skeptic043.sailwind.custompaintings", 0xFFFFFFFFFFFFFFFFUL);
        Assert(paintings == ModFeatures.CustomPaintings,
            "CustomPaintings must preserve 64-bit high flag 1UL<<32, got " + paintings);
        ModFeatures stovesVittles = ModCapabilityMap.ClampClientFlags("com.dixiecapt.sailwind.betterstoves", (ulong)ModFeatures.VittlesSoup);
        Assert(stovesVittles == ModFeatures.VittlesSoup,
            "BetterStoves+Vittles must retain VittlesSoup feature, got " + stovesVittles);
        ModFeatures leo = ModCapabilityMap.ClampClientFlags("com.winter.leopard", (ulong)ModFeatures.Leopard);
        Assert(leo == ModFeatures.Leopard, "Leopard GUID must retain Leopard flag");

        Assert(AutoReconnectController.ShouldAutoReconnect(
                enabled: true, wasInSession: true, userInitiated: false, rejected: false,
                disconnectReason: "", lastError: "Disconnected from dedicated server (Timeout)."),
            "Unexpected dedicated server disconnect must allow AutoReconnect");
        Assert(!AutoReconnectController.ShouldAutoReconnect(
                enabled: true, wasInSession: true, userInitiated: false, rejected: true,
                disconnectReason: "Rejected", lastError: "Rejected"),
            "Explicit dedicated reject must block AutoReconnect");
    }

    private static void VerifyHostBookmarksDedicatedRoundTrip()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "sailwind-bookmarks-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(tempFile,
                "v1|0|L|192.168.1.50|7777|100|OldP2PHost\n" +
                "v2|1|S|76561198000000001|7788|200|DedicatedSteam|D\n");
            var loaded = new HostBookmarks();
            loaded.Load(tempFile);
            var snap = loaded.Snapshot();
            Assert(snap.Length == 2, "Expected 2 bookmark entries, got " + snap.Length);

            var legacy = snap.Single(e => e.Address == "192.168.1.50");
            Assert(!legacy.IsDedicated && legacy.Port == 7777, "v1 line must load with IsDedicated=false");

            var ded = snap.Single(e => e.Address == "76561198000000001");
            Assert(ded.IsDedicated && ded.Transport == JoinTransport.Steam && ded.Port == 7788 && ded.Pinned,
                "v2 dedicated Steam bookmark mismatch");

            loaded.RecordSuccess(new JoinTarget(JoinTransport.Lan, "10.0.0.5", 7799, "Tester", "MyDedicated", isDedicated: true), "MyDedicated", 300L);
            loaded.Save(tempFile);

            var reloaded = new HostBookmarks();
            reloaded.Load(tempFile);
            var snap2 = reloaded.Snapshot();
            var dedLan = snap2.Single(e => e.Address == "10.0.0.5");
            Assert(dedLan.IsDedicated && dedLan.Port == 7799 && dedLan.HostName == "MyDedicated",
                "Reloaded v2 dedicated LAN bookmark mismatch");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static void VerifyHasValidWorldCheckpoint()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "sailwind-cpcheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string repoDir = FindRepoRoot();
        string isoRoot = ResolveGameRootDir(repoDir);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string dir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(dir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type hostCtrl = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", throwOnError: true);
            MethodInfo check = hostCtrl.GetMethod("HasValidWorldCheckpoint", BindingFlags.NonPublic | BindingFlags.Static);
            Assert(check != null, "HasValidWorldCheckpoint method missing");

            Assert(!(bool)check.Invoke(null, new object[] { tempDir }), "Empty dir must not be a valid checkpoint");
            File.WriteAllBytes(Path.Combine(tempDir, "template.save"), new byte[] { 1, 2, 3 });
            Assert(!(bool)check.Invoke(null, new object[] { tempDir }), "template.save alone without manifest must return false");

            File.WriteAllText(Path.Combine(tempDir, "current.manifest"), "{}");
            Assert((bool)check.Invoke(null, new object[] { tempDir }), "template.save + current.manifest must return true");

            File.Delete(Path.Combine(tempDir, "current.manifest"));
            File.WriteAllText(Path.Combine(tempDir, "previous.manifest"), "{}");
            Assert((bool)check.Invoke(null, new object[] { tempDir }), "template.save + previous.manifest must return true");
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyStarterBootstrapAndNrbfSaveImport()
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string repoDir = FindRepoRoot();
        string isoRoot = ResolveGameRootDir(repoDir);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string dir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(dir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type dbType = asm.GetType("SailwindCoop.WorldServer.WorldDatabase", throwOnError: true);
            MethodInfo createStarter = dbType.GetMethod("CreateStarterWorld", BindingFlags.Public | BindingFlags.Static);
            MethodInfo getOrCreatePlayer = dbType.GetMethod("GetOrCreatePlayer", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo buildBootstrapRaw = dbType.GetMethod("BuildJoinBootstrapRaw", BindingFlags.Public | BindingFlags.Instance);
            Type codecType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", throwOnError: true);
            MethodInfo decodeBootstrap = codecType.GetMethod("Decode", BindingFlags.Public | BindingFlags.Static);
            Assert(createStarter != null && getOrCreatePlayer != null && buildBootstrapRaw != null && decodeBootstrap != null, "WorldDatabase starter methods missing");

            object starterDb = createStarter.Invoke(null, new object[] { "smoke-starter", 0 });
            Guid pid = Guid.NewGuid();
            getOrCreatePlayer.Invoke(starterDb, new object[] { pid, "StarterSkipper", "", false });
            byte[] rawBootstrap = (byte[])buildBootstrapRaw.Invoke(starterDb, new object[] { pid, 1L, false });
            object bootstrapDto = decodeBootstrap.Invoke(null, new object[] { rawBootstrap });

            Type synthType = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", throwOnError: true);
            MethodInfo synthBytesMethod = synthType.GetMethod("SynthesizeSaveBytes", BindingFlags.Public | BindingFlags.Static);
            MethodInfo synthContainerMethod = synthType.GetMethod("SynthesizeSaveContainer", BindingFlags.Public | BindingFlags.Static);
            Assert(synthBytesMethod != null && synthContainerMethod != null, "ClientBootstrapSynthesizer methods missing");

            byte[] neutralMarker = Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n");
            object container = synthContainerMethod.Invoke(null, new object[] { neutralMarker, bootstrapDto });
            Assert(container != null, "SynthesizeSaveContainer returned null");

            Type scType = container.GetType();
            Assert(scType.GetField("portDemands").GetValue(container) != null, "portDemands must not be null for SaveLoadManager.LoadGame");
            var savedMissions = (Array)scType.GetField("savedMissions").GetValue(container);
            Assert(savedMissions != null && savedMissions.Length == 5, "savedMissions must be length 5 to match MissionListUI.missionButtons");
            var loggedMissions = (Array)scType.GetField("loggedMissions").GetValue(container);
            Assert(loggedMissions != null && loggedMissions.Length == 10, "loggedMissions must be length 10");
            for (int li = 0; li < loggedMissions.Length; li++)
                Assert(loggedMissions.GetValue(li) != null, "loggedMissions[" + li + "] must be initialized non-null");
            var tradeReceipts = (Array)scType.GetField("tradeReceipts").GetValue(container);
            Assert(tradeReceipts != null && tradeReceipts.Length >= 12, "tradeReceipts must have >= 12 entries");
            Assert((float)scType.GetField("foodDebt").GetValue(container) >= 100f && (float)scType.GetField("sleepDebt").GetValue(container) >= 100f,
                "Expected positive foodDebt/sleepDebt >= 100");
            Assert((float)scType.GetField("wavesInertia").GetValue(container) > 0f && (float)scType.GetField("wavesMagnitude").GetValue(container) > 0f,
                "Expected positive wave inertia/magnitude defaults");
            Assert(scType.GetField("currencyDayLogs").GetValue(container) == null, "unpopulated currencyDayLogs must be null so DayLog.LoadData(null) is never called");
            Assert((int)scType.GetField("gameVersion").GetValue(container) >= 1, "gameVersion must be >= 1");

            var savedObjects = (System.Collections.IList)scType.GetField("savedObjects").GetValue(container);
            bool foundPlayer = false;
            bool foundPurchasedStarterBoat = false;
            foreach (object obj in savedObjects)
            {
                Type oType = obj.GetType();
                int idx = (int)oType.GetField("sceneIndex").GetValue(obj);
                bool extra = (bool)oType.GetField("extraSetting").GetValue(obj);
                if (idx == 0) foundPlayer = true;
                if (idx == 10 && extra) foundPurchasedStarterBoat = true;
            }
            Assert(foundPlayer && foundPurchasedStarterBoat,
                "Expected sceneIndex=0 player spawn and extraSetting=true purchased Al'Ankh starter Dhow (sceneIndex=10)");

            // Round-trip the synthesized BinaryFormatter stream through pure-.NET VanillaSaveImporter!
            byte[] nrbfBytes = (byte[])synthBytesMethod.Invoke(null, new object[] { neutralMarker, bootstrapDto });
            Type importerType = asm.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", throwOnError: true);
            MethodInfo tryImport = importerType.GetMethod("TryImportToDatabase", BindingFlags.Public | BindingFlags.Static);
            object[] importArgs = new object[] { nrbfBytes, "imported-from-nrbf", null, null, null };
            bool ok = (bool)tryImport.Invoke(null, importArgs);
            Assert(ok && importArgs[2] != null, "VanillaSaveImporter failed to import synthesized NRBF SaveContainer: " + importArgs[4]);
            var vesselsDict = (System.Collections.IDictionary)dbType.GetField("Vessels").GetValue(importArgs[2]);
            Assert(vesselsDict.Count == 1, "Expected 1 imported owned vessel from NRBF SaveContainer, got " + vesselsDict.Count);

            // Cycle 1 Regression: rich SaveContainer -> VanillaSaveImporter / WorldPackExporter / ClientBootstrapSynthesizer fidelity
            Assembly unityCore = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
                ?? Assembly.Load("UnityEngine.CoreModule");
            Type vec3Type = unityCore.GetType("UnityEngine.Vector3", throwOnError: true);
            Type quatType = unityCore.GetType("UnityEngine.Quaternion", throwOnError: true);
            object rotY90 = Activator.CreateInstance(quatType, 0f, 0.70710677f, 0f, 0.70710677f);

            object richSc = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(scType);
            scType.GetField("gameVersion").SetValue(richSc, 41);
            scType.GetField("time").SetValue(richSc, -1f);
            scType.GetField("day").SetValue(richSc, 1);
            scType.GetField("currentCurrency").SetValue(richSc, 1); // Emerald -> StartRegion=1
            scType.GetField("playerCurrency").SetValue(richSc, new[] { 10, 777, 20, 30 });
            scType.GetField("playerReputation").SetValue(richSc, new[] { 5, 15, 25, 35, 0, 0, 0, 0 });
            scType.GetField("food").SetValue(richSc, 85f);
            scType.GetField("water").SetValue(richSc, 80f);
            scType.GetField("sleep").SetValue(richSc, 75f);
            scType.GetField("vitamins").SetValue(richSc, 0f);
            scType.GetField("protein").SetValue(richSc, 0f);
            scType.GetField("foodDebt").SetValue(richSc, 0f);
            scType.GetField("sleepDebt").SetValue(richSc, 0f);
            scType.GetField("modData").SetValue(richSc, new Dictionary<string, string>
            {
                { "SEboatSails.10", "custom-stay-rig" },
            });
            // Force ObjectNullMultiple NRBF compression record with 200 trailing nulls near stream
            scType.GetField("savedMissions").SetValue(richSc, Array.CreateInstance(scType.Assembly.GetType("SaveMissionData", throwOnError: true), 200));

            Assembly acs = scType.Assembly;
            Type sodType = acs.GetType("SaveObjectData", throwOnError: true);
            Type spdType = acs.GetType("SavePrefabData", throwOnError: true);
            Type custType = acs.GetType("SaveBoatCustomizationData", throwOnError: true);
            Type sailDataType = acs.GetType("SaveSailData", throwOnError: true);

            object scObjList = scType.GetField("savedObjects").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
            object scPrefList = scType.GetField("savedPrefabs").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
            scType.GetField("savedObjects").SetValue(richSc, scObjList);
            scType.GetField("savedPrefabs").SetValue(richSc, scPrefList);

            object identityQuat = quatType.GetProperty("identity").GetValue(null);
            object playerSo = Activator.CreateInstance(sodType,
                Activator.CreateInstance(vec3Type, 42990f, 3f, -20f),
                identityQuat,
                identityQuat,
                0,
                false,
                0f, 0f, 0f,
                null, null, null);

            object custData = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(custType);
            custType.GetField("partActiveOptions").SetValue(custData, new List<int> { 1, 2, 3 });
            custType.GetField("customColors").SetValue(custData, new[] { 11, 22, 33 });
            object sailList = custType.GetField("sails").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
            object sailEntry = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(sailDataType);
            sailDataType.GetField("prefabIndex").SetValue(sailEntry, 7);
            sailDataType.GetField("mastIndex").SetValue(sailEntry, 1);
            sailDataType.GetField("installHeight").SetValue(sailEntry, 2.5f);
            sailDataType.GetField("minAngle").SetValue(sailEntry, -45f);
            sailDataType.GetField("maxAngle").SetValue(sailEntry, 45f);
            sailDataType.GetField("health").SetValue(sailEntry, 92f);
            sailDataType.GetField("sailColor").SetValue(sailEntry, 3);
            sailDataType.GetField("scaleY").SetValue(sailEntry, 1.1f);
            sailDataType.GetField("scaleZ").SetValue(sailEntry, 1.2f);
            ((System.Collections.IList)sailList).Add(sailEntry);
            custType.GetField("sails").SetValue(custData, sailList);

            object ownedBoat = Activator.CreateInstance(sodType,
                Activator.CreateInstance(vec3Type, 43000f, 1f, -10f),
                rotY90,
                identityQuat,
                10,
                true,
                0f, 0f, 0f,
                null, null, custData);

            object emptyCust = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(custType);
            custType.GetField("partActiveOptions").SetValue(emptyCust, new List<int>());
            custType.GetField("customColors").SetValue(emptyCust, Array.Empty<int>());
            object unownedBoat = Activator.CreateInstance(sodType,
                Activator.CreateInstance(vec3Type, 43100f, 1f, -10f),
                identityQuat,
                identityQuat,
                20,
                false,
                0f, 0f, 0f,
                null, null, emptyCust);

            ((System.Collections.IList)scObjList).Add(playerSo);
            ((System.Collections.IList)scObjList).Add(ownedBoat);
            ((System.Collections.IList)scObjList).Add(unownedBoat);
            // Owned house near origin/boat (sceneIndex=201) must never be misclassified as a lowered anchor
            object ownedHouse = Activator.CreateInstance(sodType,
                Activator.CreateInstance(vec3Type, 43010f, 2f, -10f),
                identityQuat,
                identityQuat,
                201,
                true,
                0f, 0f, 0f,
                null, null, null);
            ((System.Collections.IList)scObjList).Add(ownedHouse);

            object MakePrefab(int instanceId, int prefabIdx, int parentObj, int crateId, int invSlot, float ev0, float ev4, float x = 1f, float y = 2f, float z = 3f)
            {
                object sp = Activator.CreateInstance(spdType,
                    Activator.CreateInstance(vec3Type, x, y, z),
                    identityQuat,
                    prefabIdx,
                    false,
                    false,
                    1f,
                    1f,
                    invSlot,
                    crateId,
                    -1,
                    parentObj,
                    0,
                    instanceId);
                spdType.GetField("extraValue0").SetValue(sp, ev0);
                spdType.GetField("extraValue4").SetValue(sp, ev4);
                return sp;
            }
            ((System.Collections.IList)scPrefList).Add(MakePrefab(500, 30, 10, 0, -1, 0f, 0f));                          // Crate on owned boat
            ((System.Collections.IList)scPrefList).Add(MakePrefab(501, 31, 0, 500, -1, 11f, 44f));                       // Item inside crate (itemParentObject=0!) + extraValue0..4
            ((System.Collections.IList)scPrefList).Add(MakePrefab(502, 32, 0, 0, 2, 0f, 0f));                            // Personal belt item (skipped in NRBF world import, kept on ownerRecord)
            ((System.Collections.IList)scPrefList).Add(MakePrefab(503, 33, 0, 0, 105, 0f, 0f, 10f, 1f, 10f));              // CargoCarrier slot >= 100 far from Emerald (43 km away!)
            ((System.Collections.IList)scPrefList).Add(MakePrefab(504, 34, 900, 0, -1, 0f, 0f, 0.5f, 1f, -0.5f));          // House-local prop near (0,0,0), 43 km from Emerald spawn!

            byte[] richBytes;
            using (var ms = new MemoryStream())
            {
                new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(ms, richSc);
                richBytes = ms.ToArray();
            }

            object[] richImportArgs = new object[] { richBytes, "rich-nrbf", null, null, null };
            Assert((bool)tryImport.Invoke(null, richImportArgs) && richImportArgs[2] != null,
                "VanillaSaveImporter failed rich SaveContainer import: " + richImportArgs[4]);
            object richDb = richImportArgs[2];
            Assert(Math.Abs((float)dbType.GetField("TimeOfDay").GetValue(richDb) - 10f) < 0.01f, "NRBF TimeOfDay fallback failed");
            Assert((int)dbType.GetField("StartRegion").GetValue(richDb) == 1, "NRBF StartRegion inference from currentCurrency failed");
            var richVessels = (System.Collections.IDictionary)dbType.GetField("Vessels").GetValue(richDb);
            object importedBoat = null;
            foreach (object kv in richVessels.Values) { importedBoat = kv; break; }
            Assert(importedBoat != null, "Expected imported boat");
            int[] nrbfPartLayout = (int[])importedBoat.GetType().GetField("PartLayout").GetValue(importedBoat);
            int[] nrbfHullColors = (int[])importedBoat.GetType().GetField("HullColors").GetValue(importedBoat);
            Assert(nrbfPartLayout != null && nrbfPartLayout.Length == 3 && nrbfPartLayout[1] == 2 &&
                   nrbfHullColors != null && nrbfHullColors.Length == 3 && nrbfHullColors[2] == 33,
                "Expected NRBF VanillaSaveImporter to preserve boat PartLayout and HullColors");
            Assert((bool)importedBoat.GetType().GetField("HasCustomRig").GetValue(importedBoat) &&
                   ((Array)importedBoat.GetType().GetField("Sails").GetValue(importedBoat)).Length == 1 &&
                   (string)importedBoat.GetType().GetField("ModRig").GetValue(importedBoat) == "custom-stay-rig",
                "Expected NRBF VanillaSaveImporter to preserve custom Sails and SEboatSails modData");
            Assert(!(bool)importedBoat.GetType().GetField("AnchorSet").GetValue(importedBoat),
                "Owned house sceneIndex=201 must not trigger anchor flags on imported boat");
            var nrbfHouses = (System.Collections.IDictionary)dbType.GetField("OwnedHouses").GetValue(richDb);
            Assert(nrbfHouses.Contains((ushort)201), "Owned house 201 must be imported from NRBF save");
            var richItems = (System.Collections.IDictionary)dbType.GetField("Items").GetValue(richDb);
            Assert(richItems.Contains(502u) && richItems.Contains(500u) && richItems.Contains(501u) && richItems.Contains(503u) && richItems.Contains(504u),
                "Expected NRBF import to stage belt 502 while preserving crate 501, CargoCarrier 503, and house item 504");
            object stagedBelt = richItems[502u];
            var privateImportSidecars = (System.Collections.IDictionary)dbType.GetField("Sidecars").GetValue(richDb);
            byte[] privateOwnerData = privateImportSidecars["vanilla_owner"] as byte[];
            Assert(stagedBelt.GetType().GetField("Placement").GetValue(stagedBelt).ToString() == "PlayerBelt" &&
                   (Guid)stagedBelt.GetType().GetField("HolderPlayerId").GetValue(stagedBelt) == Guid.Empty && privateOwnerData?.Length > 0,
                "Pending imported belt must be unclaimed and backed by the private owner sidecar");
            Guid ordinaryGuestId = Guid.NewGuid();
            dbType.GetMethod("GetOrCreatePlayer").Invoke(richDb, new object[] { ordinaryGuestId, "Guest", "", false });
            byte[] guestRaw = (byte[])buildBootstrapRaw.Invoke(richDb, new object[] { ordinaryGuestId, 1L, false });
            object guestBootstrap = decodeBootstrap.Invoke(null, new object[] { guestRaw });
            var guestItems = (System.Collections.IList)guestBootstrap.GetType().GetField("Items").GetValue(guestBootstrap);
            object guestProfile = guestBootstrap.GetType().GetField("Player").GetValue(guestBootstrap);
            Assert(!guestItems.Cast<object>().Any(item => (uint)item.GetType().GetField("ItemId").GetValue(item) == 502u) &&
                   ((uint[])guestProfile.GetType().GetField("BeltItemIds").GetValue(guestProfile)).All(id => id == 0u) &&
                   ReferenceEquals(privateOwnerData, privateImportSidecars["vanilla_owner"]),
                "An ordinary guest must not claim or receive the pending belt item");
            object crateChild = richItems[501u];
            Type itemRecType = crateChild.GetType();
            Assert((uint)itemRecType.GetField("ParentItemId").GetValue(crateChild) == 500u, "Crate ParentItemId=500 lost");
            float[] evs = (float[])itemRecType.GetField("ExtraValues").GetValue(crateChild);
            Assert(evs != null && evs.Length >= 5 && Math.Abs(evs[0] - 11f) < 0.01f && Math.Abs(evs[4] - 44f) < 0.01f,
                "Item ExtraValues[0..4] lost");

            // Export with ownerPlayerId + check owner record & synthesized client container
            Type exporterType = asm.GetType("SailwindCoop.Sync.WorldPackExporter", throwOnError: true);
            MethodInfo exportWorld = exporterType.GetMethod("ExportSaveToWorldDirectory", BindingFlags.Public | BindingFlags.Static);
            string richWorldDir = Path.Combine(Path.GetTempPath(), "sailwind-rich-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                Guid ownerPid = Guid.NewGuid();
                exportWorld.Invoke(null, new object[] { richBytes, richWorldDir, "RichWorld", ownerPid });

                Type cpType = asm.GetType("SailwindCoop.WorldServer.CheckpointWriter", throwOnError: true);
                using (var cp = (IDisposable)Activator.CreateInstance(cpType, new object[] { richWorldDir }))
                {
                    object[] loadArgs = new object[] { null, null, null };
                    Assert((bool)cpType.GetMethod("TryLoadLatestValid").Invoke(cp, loadArgs), "CheckpointWriter failed loading rich export");
                    object exportedDb = loadArgs[0];
                    var expPlayers = (System.Collections.IDictionary)dbType.GetField("Players").GetValue(exportedDb);
                    Assert(expPlayers.Contains(ownerPid), "Owner player must be seeded by WorldPackExporter");
                    object expOwner = expPlayers[ownerPid];
                    int[] expCurr = (int[])expOwner.GetType().GetField("Currencies").GetValue(expOwner);
                    uint[] expBelt = (uint[])expOwner.GetType().GetField("BeltItemIds").GetValue(expOwner);
                    Assert(expCurr[1] == 777 && expBelt[2] == 502u, "Owner currency or belt item not preserved in export");
                    Assert(Math.Abs((float)expOwner.GetType().GetField("FoodDebt").GetValue(expOwner) - 100f) < 0.01f &&
                           Math.Abs((float)expOwner.GetType().GetField("SleepDebt").GetValue(expOwner) - 100f) < 0.01f,
                        "WorldPackExporter must normalize 0f FoodDebt/SleepDebt to 100f");
                    var expVessels = (System.Collections.IDictionary)dbType.GetField("Vessels").GetValue(exportedDb);
                    object expBoat = null;
                    foreach (object kv in expVessels.Values) { expBoat = kv; break; }
                    Assert(expBoat != null &&
                           (bool)expBoat.GetType().GetField("HasCustomRig").GetValue(expBoat) &&
                           ((Array)expBoat.GetType().GetField("Sails").GetValue(expBoat)).Length == 1 &&
                           (string)expBoat.GetType().GetField("ModRig").GetValue(expBoat) == "custom-stay-rig",
                        "WorldPackExporter must preserve custom Sails and SEboatSails modData");

                    byte[] expRaw = (byte[])buildBootstrapRaw.Invoke(exportedDb, new object[] { ownerPid, 1L, false });
                    object expDto = decodeBootstrap.Invoke(null, new object[] { expRaw });
                    // Place owner on rotated dhow #10 (90 deg Y at (43000,1,-10)) at hull-local offset (2, 1, 0)
                    // => bodyLocal = (0,1.55,0) + rotY270*(2,1,0) = (0, 2.55, 2)
                    // => world = (43000,1,-10) + rotY90*(0, 2.55, 2) = (43002, 3.55, -10).
                    var dtoVessels = (System.Collections.IList)expDto.GetType().GetField("Vessels").GetValue(expDto);
                    object dtoBoat = dtoVessels[0];
                    object dtoPlayer = expDto.GetType().GetField("Player").GetValue(expDto);
                    Type supKindEnum = dtoPlayer.GetType().GetField("SupportKind").FieldType;
                    dtoPlayer.GetType().GetField("SupportKind").SetValue(dtoPlayer, Enum.ToObject(supKindEnum, 1)); // SupportAnchorKind.Vessel
                    dtoPlayer.GetType().GetField("SupportVesselId").SetValue(dtoPlayer, dtoBoat.GetType().GetField("VesselId").GetValue(dtoBoat));
                    dtoPlayer.GetType().GetField("SupportPos").SetValue(dtoPlayer, Activator.CreateInstance(vec3Type, 2f, 1f, 0f));

                    object synthRich = synthContainerMethod.Invoke(null, new object[] { richBytes, expDto });
                    var synthObjs = (System.Collections.IList)scType.GetField("savedObjects").GetValue(synthRich);
                    bool rotatedPlayerOk = false;
                    bool unownedClearedOk = false;
                    foreach (object obj in synthObjs)
                    {
                        int idx = (int)sodType.GetField("sceneIndex").GetValue(obj);
                        bool extra = (bool)sodType.GetField("extraSetting").GetValue(obj);
                        if (idx == 0)
                        {
                            object p = sodType.GetField("position").GetValue(obj);
                            Type sVec3Type = p.GetType();
                            float px = (float)sVec3Type.GetField("x").GetValue(p);
                            float py = (float)sVec3Type.GetField("y").GetValue(p);
                            float pz = (float)sVec3Type.GetField("z").GetValue(p);
                            rotatedPlayerOk = Math.Abs(px - 43002f) < 0.05f && Math.Abs(py - 3.55f) < 0.05f && Math.Abs(pz - (-10f)) < 0.05f;
                        }
                        if (idx == 20 && !extra)
                            unownedClearedOk = true;
                    }
                    Assert(rotatedPlayerOk, "Hull-local player SupportPos was not converted via dhow #10 hull-in-body and VesselRecord.Rot");
                    Assert(unownedClearedOk, "Unowned template boat (sceneIndex=20) should have extraSetting=false");
                    Assert(((Array)scType.GetField("savedMissions").GetValue(synthRich)).Length == 5,
                        "EnsureLoadSafeFields must normalize legacy >5 savedMissions array down to 5");

                    // Iteration 1 Regression: cached hull-in-body offset + rotation applied via ResolveVesselSpawnPose
                    Type boatSyncType = asm.GetType("SailwindCoop.Sync.BoatSync", throwOnError: true);
                    FieldInfo hullCacheField = boatSyncType.GetField("_hullInBodyByBoat", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert(hullCacheField != null, "BoatSync._hullInBodyByBoat missing");
                    var hullDict = (System.Collections.IDictionary)hullCacheField.GetValue(null);
                    hullDict.Clear();
                    try
                    {
                        Type hullPoseType = boatSyncType.GetNestedType("HullInBodyPose", BindingFlags.NonPublic);
                        object hullEntry = Activator.CreateInstance(hullPoseType);
                        hullPoseType.GetField("Offset").SetValue(hullEntry, Activator.CreateInstance(vec3Type, 10f, 0f, 0f));
                        hullPoseType.GetField("Rotation").SetValue(hullEntry, rotY90);
                        ushort dtoBoatIdx = (ushort)dtoBoat.GetType().GetField("BoatIndex").GetValue(dtoBoat);
                        hullDict[dtoBoatIdx] = hullEntry;

                        object synthHull = synthContainerMethod.Invoke(null, new object[] { richBytes, expDto });
                        var hullObjs = (System.Collections.IList)scType.GetField("savedObjects").GetValue(synthHull);
                        bool hullOffsetApplied = false;
                        foreach (object obj in hullObjs)
                        {
                            if ((int)sodType.GetField("sceneIndex").GetValue(obj) == 0)
                            {
                                object p = sodType.GetField("position").GetValue(obj);
                                Type sVec3 = p.GetType();
                                float px = (float)sVec3.GetField("x").GetValue(p);
                                float py = (float)sVec3.GetField("y").GetValue(p);
                                float pz = (float)sVec3.GetField("z").GetValue(p);
                                // dtoBoat is rotated +90Y at (43000, 1, -10).
                                // hullOffset=(10,0,0), hullRot=+90Y, hullLocal=(2,1,0)
                                // => bodyLocal = (10,0,0) + rotY90*(2,1,0) = (10, 1, -2)
                                // => world = (43000,1,-10) + rotY90*(10, 1, -2) = (42998, 2, -20)
                                hullOffsetApplied = Math.Abs(px - 42998f) < 0.05f && Math.Abs(py - 2f) < 0.05f && Math.Abs(pz - (-20f)) < 0.05f;
                                break;
                            }
                        }
                        Assert(hullOffsetApplied, "ClientBootstrapSynthesizer must convert hull-local spawn via cached HullInBodyPose");
                    }
                    finally
                    {
                        hullDict.Clear();
                    }

                    var synthPrefs = (System.Collections.IList)scType.GetField("savedPrefabs").GetValue(synthRich);
                    bool foundCrate = false, foundCarrier = false, foundHouse = false;
                    foreach (object sp in synthPrefs)
                    {
                        int iid = (int)spdType.GetField("instanceId").GetValue(sp);
                        int cid = (int)spdType.GetField("crateId").GetValue(sp);
                        int islot = (int)spdType.GetField("inventorySlot").GetValue(sp);
                        int ipar = (int)spdType.GetField("itemParentObject").GetValue(sp);
                        float ev0 = (float)spdType.GetField("extraValue0").GetValue(sp);
                        float ev4 = (float)spdType.GetField("extraValue4").GetValue(sp);
                        if (iid == 501 && cid == 500 && ipar == 10 && Math.Abs(ev0 - 11f) < 0.01f && Math.Abs(ev4 - 44f) < 0.01f) foundCrate = true;
                        if (iid == 503 && islot == 105) foundCarrier = true;
                        if (iid == 504 && ipar == 900) foundHouse = true;
                    }
                    Assert(foundCrate && foundCarrier && foundHouse, "Expected crateId/extraValue/CargoCarrier/house parent round-trip in SynthesizeSaveContainer");

                    // This is the actual cold network save synthesis entry point, with the
                    // native CargoCarrier registry absent in the host process.
                    MethodInfo staging = synthType.GetMethod("SynthesizeSaveContainer", BindingFlags.NonPublic | BindingFlags.Static);
                    var omitted = (System.Collections.IList)Activator.CreateInstance(staging.GetParameters()[2].ParameterType);
                    // The native template has an unversioned rig. The current server record,
                    // not the old template, must stamp the actual cold join image.
                    dtoBoat.GetType().GetField("ModRig").SetValue(dtoBoat, "custom-stay-rig|0.12.2");
                    object cold = staging.Invoke(null, new object[] { richBytes, expDto, omitted });
                    var coldModData = (Dictionary<string, string>)scType.GetField("modData").GetValue(cold);
                    Assert(coldModData.TryGetValue("com.nandbrew.shipyardexpansion", out string coldRigVersion) &&
                           coldRigVersion == "0.12.2", "cold join image did not stamp the server boat's Shipyard Expansion version");
                    string coldWorld = (string)expDto.GetType().GetField("WorldId").GetValue(expDto);
                    Assert(coldModData.TryGetValue(DiceJournal.SaveKey, out string coldGuid) &&
                           coldGuid == TradeWorldIdentity.Derive(coldWorld).ToString("N"), "cold join image lost the deterministic dice world identity");
                    var coldPrefs = (System.Collections.IList)scType.GetField("savedPrefabs").GetValue(cold);
                    int PrefabId(object prefabRow) => (int)spdType.GetField("instanceId").GetValue(prefabRow);
                    var coldIds = coldPrefs.Cast<object>().Select(PrefabId).ToArray();
                    // The pickup happened 43 km from the player's actual vessel.
                    // Even a successfully inserted native belt is culled on that first
                    // cached distance if its transient save row is not staged nearby.
                    object coldBelt = coldPrefs.Cast<object>().Single(p => PrefabId(p) == 502);
                    object exportedBelt = synthPrefs.Cast<object>().Single(p => PrefabId(p) == 502);
                    float BeltAxis(object belt, string axis)
                    {
                        object p = spdType.GetField("position").GetValue(belt);
                        return (float)p.GetType().GetField(axis).GetValue(p);
                    }
                    Assert(Math.Abs(BeltAxis(coldBelt, "x") - 43002f) < 0.05f &&
                           Math.Abs(BeltAxis(coldBelt, "y") - 3.55f) < 0.05f &&
                           Math.Abs(BeltAxis(coldBelt, "z") + 10f) < 0.05f &&
                           (int)spdType.GetField("inventorySlot").GetValue(coldBelt) == 2 &&
                           (int)spdType.GetField("itemParentObject").GetValue(coldBelt) == 0 &&
                           (int)spdType.GetField("crateId").GetValue(coldBelt) == 0 &&
                           Math.Abs(BeltAxis(exportedBelt, "x") - 1f) < 0.05f,
                        "only the join image stages the owner's belt at the resolved player spawn");
                    var omittedIds = omitted.Cast<object>().Select(row => (uint)row.GetType().GetField("ItemId").GetValue(row)).ToArray();
                    Assert(!coldIds.Contains(501) && !coldIds.Contains(503) && coldIds.Contains(500) && coldIds.Contains(504),
                        "cold join cannot drop loose child/cart copies into the native loader");
                    Assert(omittedIds.Contains(501u) && omittedIds.Contains(503u) &&
                        omitted.Cast<object>().Any(row => (uint)row.GetType().GetField("ItemId").GetValue(row) == 503 &&
                            (string)row.GetType().GetField("SceneKey").GetValue(row) == "inv:105"),
                        "the exact server identities and carrier index are retained for late application");

                    // Iteration 1 Regression: SynthesizeSaveBytesForExport preserves owner loggedMissions/modData while stripping >= 10000 clones
                    Type loggedMissionType = acs.GetType("LoggedMission", throwOnError: true);
                    object preserveSc = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(scType);
                    Array loggedArr = Array.CreateInstance(loggedMissionType, 10);
                    object lm0 = Activator.CreateInstance(loggedMissionType);
                    loggedMissionType.GetField("destinationName").SetValue(lm0, "KeepLoggedRun");
                    loggedArr.SetValue(lm0, 0);
                    scType.GetField("loggedMissions").SetValue(preserveSc, loggedArr);
                    scType.GetField("modData").SetValue(preserveSc, new Dictionary<string, string>
                    {
                        { "CustomVanillaKey", "keep-me" },
                        { "SEboatSails.10000", "strip-me" },
                    });
                    object preserveObjs = scType.GetField("savedObjects").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
                    ((System.Collections.IList)preserveObjs).Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 1f, 0f, 1f), identityQuat, identityQuat, 10000, true, 0f, 0f, 0f, null, null, null));
                    scType.GetField("savedObjects").SetValue(preserveSc, preserveObjs);
                    object preservePrefs = scType.GetField("savedPrefabs").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
                    ((System.Collections.IList)preservePrefs).Add(MakePrefab(901, 30, 10000, 0, -1, 0f, 0f));
                    ((System.Collections.IList)preservePrefs).Add(MakePrefab(902, 31, 0, 901, -1, 0f, 0f));
                    scType.GetField("savedPrefabs").SetValue(preserveSc, preservePrefs);
                    byte[] preserveBytes;
                    using (var pms = new MemoryStream())
                    {
                        new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(pms, preserveSc);
                        preserveBytes = pms.ToArray();
                    }
                    MethodInfo exportSynth = synthType.GetMethod("SynthesizeSaveBytesForExport", BindingFlags.Public | BindingFlags.Static);
                    byte[] exportedOutBytes = (byte[])exportSynth.Invoke(null, new object[] { richBytes, expDto, preserveBytes });
                    object exportedOutSc;
                    using (var ems = new MemoryStream(exportedOutBytes, false))
                        exportedOutSc = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(ems);
                    Array outLogged = (Array)scType.GetField("loggedMissions").GetValue(exportedOutSc);
                    var outModData = (IDictionary<string, string>)scType.GetField("modData").GetValue(exportedOutSc);
                    var outObjs = (System.Collections.IList)scType.GetField("savedObjects").GetValue(exportedOutSc);
                    var outPrefs = (System.Collections.IList)scType.GetField("savedPrefabs").GetValue(exportedOutSc);
                    Assert(outLogged != null && outLogged.GetValue(0) != null &&
                           (string)loggedMissionType.GetField("destinationName").GetValue(outLogged.GetValue(0)) == "KeepLoggedRun",
                        "SynthesizeSaveBytesForExport must preserve owner loggedMissions");
                    Assert(outModData != null && outModData.TryGetValue("CustomVanillaKey", out string keptMod) && keptMod == "keep-me" &&
                           !outModData.ContainsKey("SEboatSails.10000"),
                        "SynthesizeSaveBytesForExport must preserve custom modData and strip cloned boat SEboatSails");
                    foreach (object obj in outObjs)
                        Assert((int)sodType.GetField("sceneIndex").GetValue(obj) < 10000, "Exported SaveContainer must strip >= 10000 objects");
                    foreach (object sp in outPrefs)
                    {
                        int spId = (int)spdType.GetField("instanceId").GetValue(sp);
                        Assert(spId != 901 && spId != 902 && (int)spdType.GetField("itemParentObject").GetValue(sp) < 10000,
                            "Exported SaveContainer must strip cloned boat crates and their nested children");
                    }

                    // Level-A Live-Scene Base Merge regression: live overlay overrides stale disk fallback,
                    // merges vanilla hull dirt while ignoring >=10000 clone dirt, and strips LiveHostSessionModKey
                    Assembly coopAsm = synthType.Assembly;
                    Type overlayType = coopAsm.GetType("SailwindCoop.Sync.LiveSceneExportOverlay", throwOnError: true);
                    Type dirtEntryType = coopAsm.GetType("SailwindCoop.Sync.HullDirtEntry", throwOnError: true);
                    Type mergerType = coopAsm.GetType("SailwindCoop.Sync.LiveSceneSaveMerger", throwOnError: true);
                    object liveOverlay = Activator.CreateInstance(overlayType);
                    Array liveLoggedArr = Array.CreateInstance(loggedMissionType, 10);
                    object lmLive = Activator.CreateInstance(loggedMissionType);
                    loggedMissionType.GetField("destinationName").SetValue(lmLive, "LiveOverlayRun");
                    liveLoggedArr.SetValue(lmLive, 0);
                    overlayType.GetField("LoggedMissions").SetValue(liveOverlay, liveLoggedArr);
                    overlayType.GetField("ModData").SetValue(liveOverlay, new Dictionary<string, string>
                    {
                        ["CustomVanillaKey"] = "live-wins",
                        ["LiveOnlyKey"] = "fresh",
                        ["SEboatSails.10000"] = "strip-clone-rig",
                        ["com.nandbrew.shipyardexpansion"] = "9.9.9",
                        ["SailwindCoop.LiveHostSession"] = "strip-session-token",
                    });
                    var dirtDict = (System.Collections.IDictionary)Activator.CreateInstance(
                        typeof(Dictionary<,>).MakeGenericType(typeof(int), dirtEntryType));
                    object dirtVanilla = Activator.CreateInstance(dirtEntryType);
                    dirtEntryType.GetField("Texture").SetValue(dirtVanilla, new byte[] { 1, 2, 3, 4 });
                    dirtDict[10] = dirtVanilla;
                    object dirtClone = Activator.CreateInstance(dirtEntryType);
                    dirtEntryType.GetField("Texture").SetValue(dirtClone, new byte[] { 9, 9 });
                    dirtDict[10000] = dirtClone;
                    overlayType.GetField("DirtBySceneIndex").SetValue(liveOverlay, dirtDict);
                    MethodInfo exportWithLive = synthType.GetMethod("SynthesizeSaveBytesForExportWithLiveOverlay", BindingFlags.Public | BindingFlags.Static);
                    byte[] mergedBytes = (byte[])exportWithLive.Invoke(null, new object[] { richBytes, expDto, preserveBytes, liveOverlay });
                    object mergedSc;
                    using (var mms = new MemoryStream(mergedBytes, false))
                        mergedSc = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(mms);
                    Array mergedLogged = (Array)scType.GetField("loggedMissions").GetValue(mergedSc);
                    var mergedMod = (IDictionary<string, string>)scType.GetField("modData").GetValue(mergedSc);
                    var mergedObjs = (System.Collections.IList)scType.GetField("savedObjects").GetValue(mergedSc);
                    Assert(mergedLogged != null && mergedLogged.GetValue(0) != null &&
                           (string)loggedMissionType.GetField("destinationName").GetValue(mergedLogged.GetValue(0)) == "LiveOverlayRun",
                        "LiveSceneExportOverlay must override stale disk loggedMissions");
                    Assert(mergedMod != null &&
                           mergedMod.TryGetValue("CustomVanillaKey", out string liveModVal) && liveModVal == "live-wins" &&
                           mergedMod.TryGetValue("LiveOnlyKey", out string freshVal) && freshVal == "fresh" &&
                           !mergedMod.ContainsKey("SEboatSails.10000") &&
                           !mergedMod.Values.Contains("9.9.9") && // the boats come from the server, not from this scene
                           !mergedMod.ContainsKey("SailwindCoop.LiveHostSession"),
                        "LiveSceneExportOverlay must merge live modData and strip clone rigs & LiveHostSessionModKey");
                    bool foundVanillaDirt = false;
                    foreach (object obj in mergedObjs)
                    {
                        int sIdx = (int)sodType.GetField("sceneIndex").GetValue(obj);
                        Assert(sIdx < 10000, "Merged SaveContainer must still strip >= 10000 clones");
                        if (sIdx == 10)
                        {
                            byte[] tex = (byte[])sodType.GetField("texture").GetValue(obj);
                            if (tex != null && tex.Length == 4 && tex[3] == 4) foundVanillaDirt = true;
                        }
                    }
                    Assert(foundVanillaDirt, "LiveSceneExportOverlay must merge vanilla hull dirt onto sceneIndex 10");

                    // CountNonVanillaVessels check
                    object countDb = Activator.CreateInstance(coopAsm.GetType("SailwindCoop.WorldServer.WorldDatabase", throwOnError: true));
                    var countVessels = (System.Collections.IDictionary)countDb.GetType().GetField("Vessels").GetValue(countDb);
                    Type vrType = coopAsm.GetType("SailwindCoop.WorldServer.VesselRecord", throwOnError: true);
                    object vrVan = Activator.CreateInstance(vrType); vrType.GetField("BoatIndex").SetValue(vrVan, (ushort)10);
                    object vrCln = Activator.CreateInstance(vrType); vrType.GetField("BoatIndex").SetValue(vrCln, (ushort)10000);
                    object vrSto = Activator.CreateInstance(vrType); vrType.GetField("BoatIndex").SetValue(vrSto, (ushort)40); vrType.GetProperty("IsStored").SetValue(vrSto, true, null);
                    countVessels[Guid.NewGuid()] = vrVan;
                    countVessels[Guid.NewGuid()] = vrCln;
                    countVessels[Guid.NewGuid()] = vrSto;
                    object[] countArgs = new object[] { countDb, 0, 0 };
                    mergerType.GetMethod("CountNonVanillaVessels", BindingFlags.Public | BindingFlags.Static).Invoke(null, countArgs);
                    Assert((int)countArgs[1] == 1 && (int)countArgs[2] == 1,
                        "CountNonVanillaVessels expected (1 cloned, 1 stored), got (" + countArgs[1] + ", " + countArgs[2] + ")");

                    // Iteration 2 Regression: StripDynamicClonesFromSaveContainer removes excluded remote belt items and remaps stranded player onto owned vanilla boat or nearest port
                    MethodInfo stripExtended = synthType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .First(m => m.Name == "StripDynamicClonesFromSaveContainer" && m.GetParameters().Length == 5);
                    object liveStripSc = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(scType);
                    var liveObjs = (System.Collections.IList)scType.GetField("savedObjects").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
                    liveObjs.Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 43002f, 2f, -10f), identityQuat, identityQuat, 0, false, 0f, 0f, 0f, null, null, null));
                    liveObjs.Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 43000f, 1f, -10f), identityQuat, identityQuat, 10000, true, 0f, 0f, 0f, null, null, null));
                    liveObjs.Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 43080f, 1f, -10f), identityQuat, identityQuat, 9999, true, 0f, 0f, 0f, null, null, null));
                    scType.GetField("savedObjects").SetValue(liveStripSc, liveObjs);
                    var livePrefs = (System.Collections.IList)scType.GetField("savedPrefabs").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
                    livePrefs.Add(MakePrefab(701, 30, -1, 0, -1, 0f, 0f)); // Remote hidden belt item
                    livePrefs.Add(MakePrefab(702, 31, 0, 701, -1, 0f, 0f)); // Nested inside remote belt crate
                    livePrefs.Add(MakePrefab(703, 32, 10000, 0, -1, 0f, 0f)); // Cloned boat item
                    livePrefs.Add(MakePrefab(704, 33, 9999, 0, -1, 0f, 0f)); // Surviving high-index native boat item
                    scType.GetField("savedPrefabs").SetValue(liveStripSc, livePrefs);
                    scType.GetField("modData").SetValue(liveStripSc, new Dictionary<string, string> { { "SEboatSails.10000", "drop" }, { "SEboatSails.9999", "keep" }, { "KeepKey", "1" } });

                    stripExtended.Invoke(null, new object[] { liveStripSc, new HashSet<int> { 701 }, false, null, null });
                    Assert(liveObjs.Count == 2 && (int)sodType.GetField("sceneIndex").GetValue(liveObjs[1]) == 9999,
                        "StripDynamicClonesFromSaveContainer must strip >= 10000 object while keeping owned native boat 9999");
                    Assert(livePrefs.Count == 1 && (int)spdType.GetField("instanceId").GetValue(livePrefs[0]) == 704,
                        "StripDynamicClonesFromSaveContainer must strip excluded remote belt item + child and clone items while preserving 704");
                    var liveRig = (Dictionary<string, string>)scType.GetField("modData").GetValue(liveStripSc);
                    Assert(liveRig["SEboatSails.9999"] == "keep" && !liveRig.ContainsKey("SEboatSails.10000"),
                        "Only the clone's sail plan should be stripped");
                    object movedPlayerPos = sodType.GetField("position").GetValue(liveObjs[0]);
                    float movedX = (float)movedPlayerPos.GetType().GetField("x").GetValue(movedPlayerPos);
                    Assert(Math.Abs(movedX - 43080f) < 1f, "Expected player stranded on clone 10000 to relocate onto kept owned boat 9999 deck, got x=" + movedX);

                    // Zero owned vanilla boats left -> ignores unowned boat at clone pos and relocates player to nearest port shore
                    object shoreFallbackSc = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(scType);
                    var shoreObjs = (System.Collections.IList)scType.GetField("savedObjects").FieldType.GetConstructor(Type.EmptyTypes).Invoke(null);
                    shoreObjs.Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 18127f, 2f, -39590f), identityQuat, identityQuat, 0, false, 0f, 0f, 0f, null, null, null));
                    shoreObjs.Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 18127f, 1f, -39590f), identityQuat, identityQuat, 10000, true, 0f, 0f, 0f, null, null, null));
                    shoreObjs.Add(Activator.CreateInstance(sodType, Activator.CreateInstance(vec3Type, 18140f, 1f, -39590f), identityQuat, identityQuat, 20, false, 0f, 0f, 0f, null, null, null)); // Unowned shipyard boat!
                    scType.GetField("savedObjects").SetValue(shoreFallbackSc, shoreObjs);
                    stripExtended.Invoke(null, new object[] { shoreFallbackSc, null, true, null, null });
                    object shorePlayerPos = sodType.GetField("position").GetValue(shoreObjs[0]);
                    Type shoreVec3Type = shorePlayerPos.GetType();
                    float shoreX = (float)shoreVec3Type.GetField("x").GetValue(shorePlayerPos);
                    float shoreY = (float)shoreVec3Type.GetField("y").GetValue(shorePlayerPos);
                    float shoreZ = (float)shoreVec3Type.GetField("z").GetValue(shorePlayerPos);
                    object unityShorePos = Activator.CreateInstance(vec3Type, shoreX, shoreY, shoreZ);
                    Type catalogType = asm.GetType("SailwindCoop.WorldServer.WorldPortCatalog", throwOnError: true);
                    object[] nearArgs = new object[] { unityShorePos, null, 0f };
                    Assert((bool)catalogType.GetMethod("FindNearestPort", BindingFlags.Public | BindingFlags.Static).Invoke(null, nearArgs) &&
                           (float)nearArgs[2] < 5f,
                        "Expected forced clone remap with zero owned vanilla boats to relocate player to nearest port shore, got (" + shoreX + "," + shoreZ + ")");
                }
            }
            finally
            {
                try { if (Directory.Exists(richWorldDir)) Directory.Delete(richWorldDir, true); } catch { }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    // The plugin has no logger outside the game, so a method that logs would fail there.
    private static void WithPluginLog(Assembly asm, List<string> lines, Action check)
    {
        var logger = asm.GetType("SailwindCoop.Plugin", true).GetProperty("Logger", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        object previous = logger.GetValue(null);
        var sink = new BepInEx.Logging.ManualLogSource("smoke");
        sink.LogEvent += (sender, entry) => lines.Add(entry.Data?.ToString());
        logger.SetValue(null, Activator.CreateInstance(logger.PropertyType, sink, true));
        try { check(); }
        finally { logger.SetValue(null, previous); }
    }

    private static void VerifyDirectJoinLease(string root) => WithRuntimeAssembly(assembly =>
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var slots = assembly.GetType("SailwindCoop.Runtime.LocalInstanceSlot", true);
        var session = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var synth = assembly.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
        var avatars = assembly.GetType("SailwindCoop.Avatar.AvatarCatalog", true);
        const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        string selection = Path.Combine(root, "selected_avatar.txt");
        void CheckSelection(string method) => avatars.GetMethod(method, privateStatic).Invoke(null, null);
        var client = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(session);
        var bootstrap = Activator.CreateInstance(synth);
        session.GetField("<Bootstrap>k__BackingField", hidden).SetValue(client, bootstrap);
        var active = slots.GetField("_processLease", BindingFlags.Static | BindingFlags.NonPublic);
        string locks = Path.Combine(root, "locks"), target = Path.Combine(root, "slot6.save");
        string staged = target + ".ded-test.join", orphan = target + ".ded-other.join";
        string key = Path.Combine(root, "coop_identity.key");
        Directory.CreateDirectory(root);
        foreach (string file in new[] { target, staged, orphan, key }) File.WriteAllText(file, file);
        void Stage()
        {
            synth.GetProperty("StagedLoadPath", hidden).SetValue(bootstrap, staged);
            synth.GetProperty("StagedSlotTargetPath", hidden).SetValue(bootstrap, target);
        }
        bool Commit() => (bool)synth.GetMethod("CommitStagedLoadFile", hidden).Invoke(bootstrap, null);
        void Initialize(string path) => slots.GetMethod("InitializeFromCommandLine").Invoke(null,
            new object[] { Array.Empty<string>(), path, root, root, null });
        void Denied()
        {
            bool refused = false;
            try { session.GetMethod("EnsureIdentityLoaded", hidden).Invoke(client, null); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException invalid &&
                invalid.Message.Contains("profile unavailable")) { refused = true; }
            Assert(refused, "join must stop before resolving any identity path");
        }
        var held = new List<IDisposable>();
        try
        {
            Initialize(key); // an ordinary file cannot be a lock directory
            Denied();
            for (int i = 0; i < 64; ++i)
                held.Add((IDisposable)slots.GetMethod("AcquireInDirectory").Invoke(null, new object[] { locks }));
            Initialize(locks);
            Denied();
            avatars.GetField("_modDir", privateStatic).SetValue(null, root);
            File.WriteAllText(selection, "legacy-foreign-avatar");
            CheckSelection("LoadSelection");
            CheckSelection("SaveSelection");
            Assert(File.ReadAllText(selection) == "legacy-foreign-avatar", "unleased client changed slot zero avatar");
            held[0].Dispose();
            object[] cycle = { locks, 1, 16, active.GetValue(null), 0, null };
            Assert((bool)slots.GetMethod("TryCycleSlotInDirectory").Invoke(null, cycle) && (int)cycle[4] == 0,
                "cycling must recover the only free slot, even when it matches the display fallback");
            active.SetValue(null, cycle[3]);
            CheckSelection("LoadSelection");
            Assert(File.ReadAllText(selection) == "npc:auto", "owner can migrate legacy avatar");
            var original = (IDisposable)active.GetValue(null);
            synth.GetMethod("BindProfile", hidden).Invoke(bootstrap, new object[] { original });
            Stage();
            original.Dispose();
            Initialize(locks); // same slot number, different OS lock
            File.WriteAllText(selection, "new-owner-avatar");
            CheckSelection("SaveSelection");
            Assert(File.ReadAllText(selection) == "new-owner-avatar", "delayed save crossed avatar leases");
            Assert(!Commit(), "a later lease cannot publish an earlier join");
            Stage();
            synth.GetMethod("ClearStagedLoadFile", hidden).Invoke(bootstrap, null);
            foreach (string file in new[] { target, staged, orphan, key })
                Assert(File.ReadAllText(file) == file, "stale join touched " + file);
            synth.GetMethod("BindProfile", hidden).Invoke(bootstrap, new[] { active.GetValue(null) });
            Stage();
            Assert(Commit() && File.ReadAllText(target) == staged, "new join can publish under its own lease");
        }
        finally
        {
            (active.GetValue(null) as IDisposable)?.Dispose();
            foreach (var lease in held) lease.Dispose();
        }
    });

    internal static void WithRuntimeAssembly(Action<Assembly> check)
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string repoDir = FindRepoRoot();
        string isoRoot = ResolveGameRootDir(repoDir);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string dir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(dir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            check(Assembly.Load(File.ReadAllBytes(pluginPath)));
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static void VerifyPierPreview() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        object Stub(Type type) => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        var sync = asm.GetType("SailwindCoop.Sync.ShipyardSync", true);
        var cargo = asm.GetType("SailwindCoop.Sync.BoatSync", true).GetMethod("NeedsCargoHold", stat);
        bool Hold(bool cached, bool settled, bool kinematic) =>
            (bool)cargo.Invoke(null, new object[] { cached, settled, kinematic });
        Assert(Hold(true, true, false) && Hold(true, false, true), "cached cargo must always block entry");
        Assert(Hold(false, false, true) && !Hold(false, true, true), "wait for cargo to settle before editing a kinematic hull");
        Assert(!Hold(false, false, false), "a dynamic hull cannot advance the vanilla settling counter");
        var patches = asm.GetType("SailwindCoop.Sync.ShipyardRefitPatches", true);
        var move = patches.GetMethod("PreMove", stat);
        var unmoor = patches.GetMethod("PreUnmoor", stat);
        var admitting = patches.GetField("_admittingRopes", stat);
        var pier = sync.GetField("_pierHull", fields);
        var editor = pier.FieldType.GetField("Editor", fields);
        var instance = Stub(sync);
        sync.GetProperty("Instance").GetSetMethod(true).Invoke(null, new[] { instance });
        var hull = Stub(pier.FieldType);
        var yard = Stub(editor.FieldType);
        var ropes = Stub(admitting.FieldType);
        object[] args = { yard, null };
        Assert((bool)move.Invoke(null, args), "unmanaged yards must retain vanilla movement");
        editor.SetValue(hull, yard);
        pier.SetValue(instance, hull);
        foreach (var phase in new[] { "entry", "release" })
        {
            args[1] = null;
            Assert(!(bool)move.Invoke(null, args) && args[1] is System.Collections.IEnumerator idle && !idle.MoveNext(),
                "preview must supply an empty coroutine on " + phase);
        }
        Assert((bool)move.Invoke(null, new[] { Stub(editor.FieldType), null }), "other yards must be unaffected");
        admitting.SetValue(null, ropes);
        Assert(!(bool)unmoor.Invoke(null, new[] { ropes }), "admission must keep the original moorings");
        Assert((bool)unmoor.Invoke(null, new[] { Stub(admitting.FieldType) }), "other boats can still unmoor");
        admitting.SetValue(null, null);
        Assert((bool)unmoor.Invoke(null, new[] { ropes }), "manual unmooring must still work after admission");
        pier.SetValue(instance, null);
        Assert((bool)move.Invoke(null, args), "movement guard must end with the preview");

        // Same-leader scoped epoch turnover preserves pier preview; cross-leader, cross-bubble,
        // follower, and paid-cut freezes must still close the preview.
        {
            var yardCtxType = asm.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            var handoverType = asm.GetType("SailwindCoop.Sync.VesselHandoverClient", true);
            var freezeType = asm.GetType("SailwindCoop.Net.VesselHandoverFreezeMsg", true);
            object yardCtx = Activator.CreateInstance(yardCtxType);
            yardCtxType.GetMethod("ApplyBubbleAssign").Invoke(yardCtx, new object[] { 4u, 2u, 7u, 7u, new ushort[] { 101 }, Array.Empty<ushort>(), true });
            object handover = Activator.CreateInstance(handoverType, new object[] { yardCtx, null, null });
            var shouldPreserve = handoverType.GetMethod("ShouldPreservePierPreviewOnFreeze", fields);
            object MakeFreeze(uint bubbleId, uint newLeader)
            {
                object f = Activator.CreateInstance(freezeType);
                freezeType.GetField("NewBubbleId").SetValue(f, bubbleId);
                freezeType.GetField("NewLeaderNetId").SetValue(f, newLeader);
                return f;
            }
            Assert((bool)shouldPreserve.Invoke(handover, new object[] { MakeFreeze(4u, 7u), false }),
                "same-leader same-bubble non-paid freeze must preserve pier preview");
            Assert(!(bool)shouldPreserve.Invoke(handover, new object[] { MakeFreeze(4u, 8u), false }),
                "cross-leader freeze must close pier preview");
            Assert(!(bool)shouldPreserve.Invoke(handover, new object[] { MakeFreeze(5u, 7u), false }),
                "cross-bubble freeze must close pier preview");
            Assert(!(bool)shouldPreserve.Invoke(handover, new object[] { MakeFreeze(4u, 7u), true }),
                "paid-cut freeze must close pier preview");
            yardCtxType.GetMethod("ApplyBubbleAssign").Invoke(yardCtx, new object[] { 4u, 3u, 8u, 7u, Array.Empty<ushort>(), new ushort[] { 101 }, true });
            Assert(!(bool)shouldPreserve.Invoke(handover, new object[] { MakeFreeze(4u, 7u), false }),
                "follower freeze must close pier preview");
        }

        // 1. RemotePoseReadiness state machine: requires 2 samples + Placed >= firstTick.
        var boatSyncType = asm.GetType("SailwindCoop.Sync.BoatSync", true);
        var remotePoseType = boatSyncType.GetNestedType("RemotePoseReadiness", BindingFlags.NonPublic);
        Assert(remotePoseType != null, "BoatSync.RemotePoseReadiness missing");
        object rp = Activator.CreateInstance(remotePoseType);
        var rpReceive = remotePoseType.GetMethod("Receive", BindingFlags.Instance | BindingFlags.NonPublic);
        var rpPlaced = remotePoseType.GetMethod("Placed", BindingFlags.Instance | BindingFlags.NonPublic);
        var rpReady = remotePoseType.GetProperty("Ready", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(!(bool)rpReady.GetValue(rp, null), "RemotePoseReadiness must start false");
        rpReceive.Invoke(rp, new object[] { 100L });
        rpPlaced.Invoke(rp, new object[] { 100.0 });
        Assert(!(bool)rpReady.GetValue(rp, null), "1 sample must not mark RemotePoseReadiness ready");
        rpReceive.Invoke(rp, new object[] { 110L });
        rpPlaced.Invoke(rp, new object[] { 99.5 });
        Assert(!(bool)rpReady.GetValue(rp, null), "renderTick before firstTick must not mark RemotePoseReadiness ready");
        rpPlaced.Invoke(rp, new object[] { 100.0 });
        Assert((bool)rpReady.GetValue(rp, null), "2 samples + Placed(>= firstTick) must mark RemotePoseReadiness ready");

        // 2. RegisterBootstrapVessels must leave DeckItems null (not empty array) and preserve prewarm DeckItems.
        var ctxType = asm.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        var bubbleType = asm.GetType("SailwindCoop.Sync.BubbleClientController", true);
        var bubbleInst = Activator.CreateInstance(bubbleType, Activator.CreateInstance(ctxType), null);
        var jbType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", true);
        var vrType = asm.GetType("SailwindCoop.WorldServer.VesselRecord", true);
        var dtoType = asm.GetType("SailwindCoop.Net.VesselManifestDto", true);
        var itemDtoType = asm.GetType("SailwindCoop.Net.ItemManifestDto", true);
        Guid vid1 = Guid.NewGuid();
        Guid vid2 = Guid.NewGuid();
        var vr1 = Activator.CreateInstance(vrType);
        vrType.GetField("VesselId").SetValue(vr1, vid1);
        vrType.GetField("BoatIndex").SetValue(vr1, (ushort)20);
        var vr2 = Activator.CreateInstance(vrType);
        vrType.GetField("VesselId").SetValue(vr2, vid2);
        vrType.GetField("BoatIndex").SetValue(vr2, (ushort)10030);
        // Pre-seed vessel 10030 via RegisterPrewarmVessels with an authoritative DeckItems entry.
        var prewarmArr = Array.CreateInstance(dtoType, 1);
        var prewarmDto = Activator.CreateInstance(dtoType);
        dtoType.GetField("VesselId").SetValue(prewarmDto, vid2);
        dtoType.GetField("BoatIndex").SetValue(prewarmDto, (ushort)10030);
        var prewarmItems = Array.CreateInstance(itemDtoType, 1);
        var itemEntry = Activator.CreateInstance(itemDtoType);
        itemDtoType.GetField("ItemId").SetValue(itemEntry, 777u);
        prewarmItems.SetValue(itemEntry, 0);
        dtoType.GetField("DeckItems").SetValue(prewarmDto, prewarmItems);
        prewarmArr.SetValue(prewarmDto, 0);
        bubbleType.GetMethod("RegisterPrewarmVessels").Invoke(bubbleInst, new object[] { prewarmArr });
        // Now call RegisterBootstrapVessels for both vessels.
        var jb = Activator.CreateInstance(jbType);
        var vesselsList = jbType.GetField("Vessels").GetValue(jb);
        var addMethod = vesselsList.GetType().GetMethod("Add");
        addMethod.Invoke(vesselsList, new[] { vr1 });
        addMethod.Invoke(vesselsList, new[] { vr2 });
        bubbleType.GetMethod("RegisterBootstrapVessels").Invoke(bubbleInst, new object[] { jb });
        var tryGet = bubbleType.GetMethod("TryGetKnownVesselState", BindingFlags.Instance | BindingFlags.NonPublic);
        object[] out1 = { (ushort)20, null };
        Assert((bool)tryGet.Invoke(bubbleInst, out1) && dtoType.GetField("DeckItems").GetValue(out1[1]) == null,
            "RegisterBootstrapVessels must leave DeckItems null when no prewarm manifest arrived");
        object[] out2 = { (ushort)10030, null };
        Assert((bool)tryGet.Invoke(bubbleInst, out2), "vessel 10030 must remain known after RegisterBootstrapVessels");
        var preservedItems = (Array)dtoType.GetField("DeckItems").GetValue(out2[1]);
        Assert(preservedItems != null && preservedItems.Length == 1,
            "RegisterBootstrapVessels must preserve prewarm DeckItems for the same VesselId");
        var markGrant = bubbleType.GetMethod("MarkStarterSetGranted", BindingFlags.Instance | BindingFlags.NonPublic);
        bool Grant(Guid vessel) => (bool)markGrant.Invoke(bubbleInst, new object[] { (ushort)10030, vessel });
        Assert(Grant(vid2) && !Grant(vid2), "duplicate starter acknowledgement accepted");
        Guid replacement = Guid.NewGuid();
        vrType.GetField("VesselId").SetValue(vr2, replacement);
        vrType.GetField("StarterSetPending").SetValue(vr2, true);
        bubbleType.GetMethod("RegisterBootstrapVessels").Invoke(bubbleInst, new object[] { jb });
        Assert((bool)tryGet.Invoke(bubbleInst, out2) && !Grant(vid2) &&
            (bool)dtoType.GetField("StarterSetPending").GetValue(out2[1]) && Grant(replacement) &&
            !(bool)dtoType.GetField("StarterSetPending").GetValue(out2[1]),
            "a stale grant consumed the replacement boat's supplies");
    });

    private static void VerifySessionGatewayCompatGuards() => WithRuntimeAssembly(asm =>
    {
        Type gw = asm.GetType("SailwindCoop.Sync.SessionGateway", throwOnError: true);
        MethodInfo hasRemote = gw.GetMethod("HasRemoteModFeature", BindingFlags.Public | BindingFlags.Static);
        MethodInfo hasPeer = gw.GetMethod("HasPeerModFeature", BindingFlags.Public | BindingFlags.Static);
        MethodInfo isPush = gw.GetMethod("IsServerPushInDedicated", BindingFlags.Public | BindingFlags.Static);
        Assert(hasRemote != null && hasPeer != null && isPush != null, "SessionGateway methods missing");

        Type modFeatEnum = hasRemote.GetParameters()[0].ParameterType;
        object modNone = Enum.ToObject(modFeatEnum, 0UL);
        Assert(!(bool)hasRemote.Invoke(null, new[] { modNone }), "Empty remote capability accepted");
        Assert(!(bool)hasPeer.Invoke(null, new[] { modNone }), "Empty peer capability accepted");
        Assert(!(bool)isPush.Invoke(null, new object[] { null }), "Offline event treated as a server push");
        foreach (string id in new[] { "LocalNetId", "SenderNetId" })
            Assert((uint)gw.GetMethod(id).Invoke(null, null) == 0u, id + " must not resolve to the server ID offline");
    });

    private static void VerifyBilgeWaterVisualSyncWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var damageSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatDamageSync");
            Assert(damageSync.Fields.Any(f => f.Name == "_waters" && f.FieldType.FullName == "BoatDamageWater[]"),
                "BoatDamageSync must cache BoatDamageWater[] in _waters");

            var tick = damageSync.Methods.Single(m => m.Name == "Tick");
            Assert(tick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SyncClientWaterVisuals"),
                "BoatDamageSync.Tick must invoke SyncClientWaterVisuals");

            var onDamageState = damageSync.Methods.Single(m => m.Name == "OnDamageState");
            Assert(onDamageState.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SyncClientWaterVisuals"),
                "BoatDamageSync.OnDamageState must invoke SyncClientWaterVisuals");

            var syncWater = damageSync.Methods.Single(m => m.Name == "SyncClientWaterVisuals");
            Assert(!syncWater.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                (m.Name == "set_rotation" || m.Name == "set_localRotation" || m.Name == "LookRotation" ||
                 m.Name == "SetPositionAndRotation" || m.Name == "MoveRotation")),
                "visual update overwrote the authored XY/XZ water and bailing collider rotation");
            VerifyWaterHookTargets(plugin);
            var waterCalls = syncWater.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .Where(m => m != null)
                .ToArray();

            foreach (string mathMethod in new[] { "EffectiveLevel", "ConnectedAnchorY", "ComputeLocalScale", "IsRendererEnabled", "AlignedWorldPosition" })
                Assert(waterCalls.Any(m => m.DeclaringType.FullName == "SailwindCoop.Sync.BilgeWaterVisualMath" && m.Name == mathMethod),
                    "SyncClientWaterVisuals must use BilgeWaterVisualMath." + mathMethod);
            Assert(waterCalls.Any(m => m.DeclaringType.FullName == "SailwindCoop.Sync.BoatSync" && m.Name == "Drives"),
                "SyncClientWaterVisuals must gate on BoatSync.Drives");
            Assert(waterCalls.Any(m => m.DeclaringType.FullName == "UnityEngine.Rigidbody" && m.Name == "get_isKinematic"),
                "SyncClientWaterVisuals must gate on Rigidbody.isKinematic");
            Assert(!waterCalls.Any(m => m.DeclaringType.FullName == "System.Reflection.FieldInfo" &&
                    (m.Name == "GetValue" || m.Name == "SetValue")),
                "SyncClientWaterVisuals must use FieldRef helpers instead of FieldInfo.GetValue/SetValue");
            Assert(!waterCalls.Any(m => m.Name == "GetComponent" || m.Name == "GetComponentsInChildren"),
                "SyncClientWaterVisuals must use cached _waters instead of per-frame GetComponent scans");
            Assert(!syncWater.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Box),
                "SyncClientWaterVisuals must remain boxing-free on per-frame updates");
            Assert(!damageSync.Methods.Concat(damageSync.NestedTypes.SelectMany(nt => nt.Methods))
                    .Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions)
                    .Any(i => i.Operand is MethodReference mr && mr.Name == "GetComponentInParent"),
                "BoatDamageSync must walk parent transforms manually so deactivated distant boats resolve BoatDamage");

            var damagePatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatDamagePatches");
            var postClientUpdate = damagePatches.Methods.Single(m => m.Name == "PostClientUpdate");
            Assert(postClientUpdate.Body.Instructions.Any(i => i.Operand is FieldReference fr &&
                    fr.DeclaringType.FullName == "BoatDamage" && fr.Name == "sunk"),
                "BoatDamagePatches.PostClientUpdate must restore host-authoritative BoatDamage.sunk");

            var controlsSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlsSync");
            var refreshNodes = controlsSync.Methods.Single(m => m.Name == "RefreshNodes");
            var refreshCalls = refreshNodes.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .Where(m => m != null)
                .ToArray();
            Assert(refreshCalls.Any(m => m.Name == "GetComponentsInChildren" &&
                    m is GenericInstanceMethod gim && gim.GenericArguments.Any(a => a.FullName == "UnityEngine.HingeJoint")),
                "ControlsSync.RefreshNodes must still capture all HingeJoint nodes");
            bool mentionsWater = refreshNodes.Body.Instructions.Any(i =>
                (i.Operand is TypeReference tr && tr.FullName == "BoatDamageWater") ||
                (i.Operand is MemberReference mr && (mr.DeclaringType?.FullName == "BoatDamageWater" ||
                    (mr is GenericInstanceMethod gim && gim.GenericArguments.Any(a => a.FullName == "BoatDamageWater")))));
            Assert(!mentionsWater, "ControlsSync.RefreshNodes must leave BoatDamageWater HingeJoints in _nodes");
        }
    }

    private static bool TryGetIntConstant(Mono.Cecil.Cil.Instruction ins, out int value)
    {
        switch (ins.OpCode.Code)
        {
            case Mono.Cecil.Cil.Code.Ldc_I4_M1: value = -1; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_0: value = 0; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_1: value = 1; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_2: value = 2; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_3: value = 3; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_4: value = 4; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_5: value = 5; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_6: value = 6; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_7: value = 7; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_8: value = 8; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_S: value = (sbyte)ins.Operand; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4: value = (int)ins.Operand; return true;
            default: value = 0; return false;
        }
    }

    private static void VerifyDedicatedBugfixWiring()
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string repoDir = FindRepoRoot();
        string isoRoot = ResolveGameRootDir(repoDir);
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(pluginPath));
        resolver.AddSearchDirectory(Path.Combine(isoRoot, "Sailwind_Data", "Managed"));
        resolver.AddSearchDirectory(Path.Combine(isoRoot, "BepInEx", "core"));

        using (var plugin = AssemblyDefinition.ReadAssembly(pluginPath, new ReaderParameters { AssemblyResolver = resolver }))
        {
            var synth = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClientBootstrapSynthesizer");
            Assert(synth.Methods.Any(m => m.Name == "TryConvertHullLocalToBodyLocal"),
                "ClientBootstrapSynthesizer must define TryConvertHullLocalToBodyLocal");
            Assert(synth.Methods.Any(m => m.Name == "CommitStagedLoadFile"),
                "ClientBootstrapSynthesizer must define CommitStagedLoadFile for deferred slot commit");
            var coopSession = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            Assert(coopSession.NestedTypes.SelectMany(nt => nt.Methods).Concat(coopSession.Methods)
                .Any(m => m.Body != null && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CommitStagedLoadFile")),
                "CoopBehaviour must commit dedicated staged slot only after world load succeeds");
            var applyBootstrap = synth.Methods.Single(m => m.Name == "ApplyBootstrapObjectsAndPlayer");
            Assert(applyBootstrap.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveVesselSpawnPose"),
                "ClientBootstrapSynthesizer.ApplyBootstrapObjectsAndPlayer must wire ResolveVesselSpawnPose");
            foreach (string mName in new[] { "ResetPersonalState", "EnsureLoadSafeFields" })
            {
                var method = synth.Methods.Single(m => m.Name == mName);
                var instrs = method.Body.Instructions;
                bool allocatedFive = false;
                for (int i = 1; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == Mono.Cecil.Cil.OpCodes.Newarr &&
                        instrs[i].Operand is TypeReference tr && tr.Name == "SaveMissionData")
                    {
                        var prev = instrs[i - 1];
                        Assert(prev.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_5,
                            mName + " must allocate SaveMissionData[5], found " + prev.OpCode);
                        allocatedFive = true;
                    }
                }
                Assert(allocatedFive, mName + " did not allocate SaveMissionData[5]");
            }

            var missionSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MissionSync");
            var applyJournal = missionSync.Methods.Single(m => m.Name == "ApplyJournal");
            Assert(applyJournal.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "RefreshOpenPersonalJournal"),
                "MissionSync.ApplyJournal must invoke RefreshOpenPersonalJournal");

            var missionPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MissionPatches");
            foreach (string hook in new[]
            {
                "PreEnablePortMissionUI", "PostDisablePortMissionUI", "PostSetMenuActive",
                "PostSwitchMode", "PreExtraMenuActivate", "PostLoadGameNormalizeMissions",
                "SyncPersonalMissionButtons", "NormalizePlayerMissionArray"
            })
                Assert(missionPatches.Methods.Any(m => m.Name == hook), "MissionPatches missing " + hook);
            var refreshJournal = missionPatches.Methods.Single(m => m.Name == "RefreshOpenPersonalJournal");
            Assert(!refreshJournal.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "DisplayMissions"),
                "RefreshOpenPersonalJournal must update buttons quietly in-place without calling DisplayMissions");

            var gameMenuUi = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameMenuUI");
            var gameMenuTick = gameMenuUi.Methods.Single(m => m.Name == "Tick");
            var openPause = gameMenuUi.Methods.Single(m => m.Name == "OpenPausePage").Body.Instructions.ToList();
            int resetPage = openPause.FindIndex(i => i.Operand is MethodReference call && call.Name == "ClosePage");
            int pauseOwner = openPause.FindIndex(i => i.Operand is MethodReference call && call.Name == "HasOpenWorldMenu");
            int bindOwner = openPause.FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference field &&
                field.Name == "_worldOpenedViaMenuPause");
            Assert(resetPage >= 0 && pauseOwner > resetPage && bindOwner > pauseOwner &&
                openPause.FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference field &&
                    field.Name == "_pauseOpen") > bindOwner,
                "reopening Escape after closing Crew must restore the native pause owner after clearing the previous page");
            Assert(gameMenuTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsMenuAnimating"),
                "GameMenuUI.Tick must check IsMenuAnimating before self-healing title cursor");
            Assert(gameMenuTick.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "changingStartRegion"),
                "GameMenuUI.Tick must respect GameState.changingStartRegion");
            var gameMenuBuildPage = gameMenuUi.Methods.Single(m => m.Name == "BuildPage");
            Assert(gameMenuBuildPage.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "FormatVersionLabel"),
                "GameMenuUI.BuildPage must attach the corner multiplayer version label via FormatVersionLabel");
            var pluginType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Plugin");
            string pluginVer = pluginType.Fields.Single(f => f.Name == "Version").Constant as string;
            var gameMenuFormatVer = gameMenuUi.Methods.Single(m => m.Name == "FormatVersionLabel");
            Assert(!string.IsNullOrEmpty(pluginVer) &&
                   gameMenuFormatVer.Body.Instructions.Any(i => i.Operand is string s && s == "v" + pluginVer),
                "GameMenuUI.FormatVersionLabel must format 'v' + Plugin.Version");

            var savePatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SavePatches");
            var openWorldRead = savePatches.Methods.Single(m => m.Name == "OpenWorldReadFile");
            Assert(openWorldRead.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetDedicatedStagedLoadPath"),
                "SavePatches.OpenWorldReadFile must check GetDedicatedStagedLoadPath for per-instance dedicated staging");
            var preSaveGame = savePatches.Methods.Single(m => m.Name == "PreSaveGame");
            Assert(Calls(preSaveGame, "GuestConnected") && Calls(preSaveGame, "FlushCharacterState") && !Calls(preSaveGame, "SaveFromGame"),
                "native guest autosave must use the WorldServer only, not a local character profile");
            var openCurrentWorld = savePatches.Methods.Single(m => m.Name == "OpenCurrentWorldRead");
            Assert(openCurrentWorld.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveSlotSavePath"),
                "SavePatches.OpenCurrentWorldRead must isolate slot6 via ResolveSlotSavePath");
            var writeWorld = savePatches.Methods.Single(m => m.Name == "WriteWorld");
            Assert(writeWorld.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveSlotSavePath") &&
                   AllMethods(savePatches).Any(m => m.HasBody &&
                       m.Name.IndexOf("WriteWorld", StringComparison.Ordinal) >= 0 &&
                       m.Body.Instructions.Any(i => i.Operand is MethodReference mr2 && mr2.Name == "ResolveSlotBackupPath")),
                "SavePatches.WriteWorld must isolate slot6 primary and backups via ResolveSlotSavePath/ResolveSlotBackupPath");

            var bootstrapSynth = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClientBootstrapSynthesizer");
            var clearStaged = bootstrapSynth.Methods.Single(m => m.Name == "ClearStagedLoadFile");
            Assert(clearStaged.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CleanupOrphanStagedJoinFiles"),
                "ClientBootstrapSynthesizer.ClearStagedLoadFile must scope cleanup via CleanupOrphanStagedJoinFiles");

            var gameMenuHosting = gameMenuUi.Methods.Single(m => m.Name == "Hosting");
            Assert(AllMethods(gameMenuUi).Any(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SaveEmbeddedBubbleWorldCheckpoint")) ||
                   gameMenuHosting.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SaveEmbeddedBubbleWorldCheckpoint"),
                "GameMenuUI must route standalone bubble hosts to SaveEmbeddedBubbleWorldCheckpoint");

            var coopProfile = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CoopProfile");
            Assert(coopProfile.Methods.Any(m => m.Name == "ResetInMemoryState"),
                "CoopProfile must expose ResetInMemoryState");

            var embCtrl = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
            bool CallsByName(string method, string callee) => embCtrl.Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == callee);
            Assert(CallsByName("LoadOrCreateOwnerIdentity", "ResolveKeyPath") && CallsByName("LoadServerIdentity", "ResolveKeyPath") &&
                CallsByName("ResolveKeyPath", "FormatSlotFileName"),
                "EmbeddedHostController must isolate the player and server keys via LocalInstanceSlot.FormatSlotFileName");

            var coopId = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CoopIdentity");
            var idLoad = coopId.Methods.Single(m => m.Name == "Load");
            Assert(idLoad.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "FormatSlotFileName"),
                "CoopIdentity.Load must isolate player-identity.txt via LocalInstanceSlot.FormatSlotFileName");

            var coopMenu = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopMenuUI");
            var worldLeft = coopMenu.Methods.Single(m => m.Name == "WorldLeft");
            bool setPrevInCursorMenu = false;
            var wlInstrs = worldLeft.Body.Instructions;
            for (int i = 1; i < wlInstrs.Count; i++)
            {
                if (wlInstrs[i].OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                    wlInstrs[i].Operand is FieldReference fr && fr.Name == "_previousInCursorMenu")
                {
                    Assert(wlInstrs[i - 1].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1,
                        "CoopMenuUI.WorldLeft must restore _previousInCursorMenu = true");
                    setPrevInCursorMenu = true;
                }
            }
            Assert(setPrevInCursorMenu, "CoopMenuUI.WorldLeft must write _previousInCursorMenu");

            var boatSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatSync");
            var resolveBody = boatSync.Methods.Single(m => m.Name == "ResolveSaveableBody");
            Assert(!resolveBody.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetComponentInParent"),
                "BoatSync.ResolveSaveableBody must walk parents manually so deactivated boat bodies resolve");

            var freezeForHandover = boatSync.Methods.Single(m => m.Name == "FreezeForHandover");
            Assert(freezeForHandover.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryGetSimulatedBodyPose"),
                "BoatSync.FreezeForHandover must call TryGetSimulatedBodyPose");

            var bubble = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BubbleClientController");
            foreach (string cap in new[] { "CaptureFarBoatState", "CaptureVesselCheckpoint" })
            {
                var m = bubble.Methods.Single(x => x.Name == cap);
                Assert(m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryGetSimulatedBodyPose"),
                    "BubbleClientController." + cap + " must call TryGetSimulatedBodyPose");
                Assert(!m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryGetSimulatedPose"),
                    "BubbleClientController." + cap + " must not call TryGetSimulatedPose");
            }
            Assert(bubble.Methods.Any(x => x.Name == "SendNoticeToOtherMembers"),
                "BubbleClientController must expose SendNoticeToOtherMembers");
        }
    }

    private static void VerifySmoothnessAndVisualSyncWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var controls = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlsSync");
            var driveCranks = controls.Methods.Single(m => m.Name == "DriveCranks");
            Assert(driveCranks.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.SessionGateway" && mr.Name == "IsGameplayConnected"),
                "ControlsSync.DriveCranks must gate on SessionGateway.IsGameplayConnected");
            Assert(!driveCranks.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Net.CoopNet" && mr.Name == "get_State"),
                "ControlsSync.DriveCranks must not check CoopNet.State directly");

            var controlsTick = controls.Methods.Single(m => m.Name == "Tick");
            Assert(controlsTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsHandoverAwaitingSnapshot"),
                "ControlsSync.Tick must guard dynamic un-kinematic during BoatSync.IsHandoverAwaitingSnapshot");

            foreach (var t in plugin.MainModule.Types.Where(x => x.Namespace == "SailwindCoop.Sync" &&
                         x.FullName != "SailwindCoop.Sync.SessionGateway"))
            {
                foreach (var m in AllMethods(t))
                {
                    if (!m.HasBody) continue;
                    Assert(!m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                            mr.DeclaringType.FullName == "SailwindCoop.Net.CoopNet" && mr.Name == "get_ReceivingUnreliable"),
                        $"Sync method {t.Name}.{m.Name} must use SessionGateway.CanSendUnreliable/IsReceivingUnreliable instead of CoopNet.ReceivingUnreliable");
                }
            }

            foreach (string typeName in new[] { "SailwindCoop.Sync.ItemSync", "SailwindCoop.Sync.ControlsSync", "SailwindCoop.Sync.AnchorSync" })
            {
                var td = plugin.MainModule.Types.Single(t => t.FullName == typeName);
                Assert(AllMethods(td).Any(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "SailwindCoop.Sync.SessionGateway" && mr.Name == "CanSendUnreliable")),
                    typeName + " must route unreliable sends via SessionGateway.CanSendUnreliable");
            }

            var shipyardSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardSync");
            var applyRepair = shipyardSync.Methods.Single(m => m.Name == "ApplyAtomicShipyard");
            Assert(applyRepair.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.BoatDamageSync" && mr.Name == "ResetRemoteWaterLevel"),
                "Atomic shipyard repair resets the same per-hull smoothing state as native bilge projections");
            var paidPreviewCut = shipyardSync.Methods.Single(m => m.Name == "TryInstallPaidCutDuringClosedPreview");
            var cutCalls = paidPreviewCut.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
            Assert(cutCalls.Any(m => m.Name == "TryAdvancePaidShipyardLease") &&
                cutCalls.Any(m => m.Name == "Set" && m.DeclaringType.Name == "BoatGenerationBook") &&
                cutCalls.Any(m => m.Name == "SetPaidRepairScalars") &&
                !cutCalls.Any(m => m.Name == "Bind" || m.Name == "ApplyColors" || m.Name == "Capture" || m.Name == "ScheduleRebuild"),
                "closed-preview paid cut installs only authenticated generation and repair before Final, not layout or appearance");
            Assert(AllMethods(shipyardSync).Any(m => m.HasBody &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryInstallPaidCutDuringClosedPreview") &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "StageShipyardProjection")),
                "interactive paid ingress separates immediate cut from deferred visual projection");
            var handoverClient = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.VesselHandoverClient");
            var freezeCalls = handoverClient.Methods.Single(m => m.Name == "OnFreeze").Body.Instructions.ToList();
            int retainCut = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "CaptureOutgoingPaidShipyardFinal");
            int closePreviewAt = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "CloseForHandover");
            int paidCut = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "PreparePaidShipyardCutForFinal");
            int bodyFreeze = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "FreezeForHandover");
            int capture = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "CaptureBoatSubsystems");
            int snapshotOverlay = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "TryProjectOutgoingPaidFinal");
            int sendFinal = freezeCalls.FindIndex(i => i.Operand is MethodReference m && m.Name == "Invoke");
            Assert(retainCut >= 0 && retainCut < closePreviewAt && closePreviewAt < paidCut && paidCut < bodyFreeze &&
                bodyFreeze < capture && capture < snapshotOverlay && snapshotOverlay < sendFinal,
                "Cancel/rebuild captures the real outgoing witness before close, then applies the paid cut before Final");
            var outgoingWitness = handoverClient.Methods.Where(m => m.Name == "CaptureOutgoingPaidShipyardFinal" ||
                m.Name == "MatchesOutgoingPaidShipyardFinal").SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand).OfType<MethodReference>().ToArray();
            Assert(outgoingWitness.Any(m => m.Name == "TryGetOutgoingPaidShipyardCut") &&
                outgoingWitness.Any(m => m.Name == "FindBody") && outgoingWitness.Any(m => m.Name == "TryMatchPaidShipyardLease") &&
                !outgoingWitness.Any(m => m.Name == "TryAdvancePaidShipyardLease" || m.Name == "RecordActivatedScopedLease"),
                "an outgoing retry binds original body and lease proof but cannot advance or reacquire simulation");
            var activateCalls = handoverClient.Methods.Single(m => m.Name == "TryActivateScopedLease").Body.Instructions
                .Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToList();
            int activate = activateCalls.IndexOf("RecordActivatedScopedLease");
            int promoted = activateCalls.IndexOf("TryPromoteScopedHandover");
            Assert(promoted >= 0 && promoted < activate &&
                activate < activateCalls.IndexOf("RetireOutgoingPaidShipyardFinal"),
                "only a physically promoted and activated new scoped grant can retire the exact outgoing witness");
            var prepareCutCalls = shipyardSync.Methods.Single(m => m.Name == "TryPreparePaidShipyardCutForFinal")
                .Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
            Assert(prepareCutCalls.Any(m => m.Name == "TryInstallPaidCutDuringClosedPreview") &&
                prepareCutCalls.Any(m => m.Name == "TryMatchPaidShipyardLease") &&
                !prepareCutCalls.Any(m => m.Name == "ApplyAtomicShipyard"),
                "before-Final projection uses only the exact queued holder scalar cut, never the ordinary visual/layout drain");
            var dedicatedClient = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            Assert(dedicatedClient.Methods.Single(m => m.Name == "HandleHelloExtAck").Body.Instructions
                .Count(i => i.Operand is MethodReference m && m.Name == "MatchesLeaseCapability") == 2,
                "both signed handshake phases reject old scoped-paid shipyard without continuity");
            var shipyardDefer = shipyardSync.Methods.Single(m => m.Name == "Defer");
            Assert(shipyardDefer.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.SessionGateway" && mr.Name == "IsReceivingUnreliable"),
                "ShipyardSync.Defer must check SessionGateway.IsReceivingUnreliable for inbound unreliable coalescing");

            var shipyardPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardRefitPatches");
            Assert(AllMethods(shipyardPatches).Any(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.ShipyardSync" && mr.Name == "CanAdmitBoatNow")),
                "ShipyardRefitPatches.PreAdmit must guard AdmitShip via ShipyardSync.CanAdmitBoatNow");

            var admission = shipyardSync.Methods.Single(m => m.Name == "CanAdmitBoatNow");
            foreach (string guard in new[] { "get_IsDedicatedPlaying", "IsDedicatedBubbleBoat", "IsDedicatedKnownVessel",
                "HasAppliedRemotePose", "get_BaselineReady", "IsPendingColdWakeup", "IsHandoverAwaitingSnapshot", "WaitingForCargo" })
                Assert(admission.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == guard),
                    "Dedicated shipyard admission must check " + guard);
            var boatSyncTypeDef = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatSync");
            var promotion = boatSyncTypeDef.Methods.Single(m => m.Name == "PromoteToDynamicLeader");
            Assert(promotion.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "WaitingForCargo") &&
                !promotion.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsRemoteDedicatedWorld"),
                "PromoteToDynamicLeader must preserve the cargo hold across both remote Dedicated and Embedded hosts");
            var cloneMgrTypeDef = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.DynamicBoatCloneManager");
            var applyVanillaManifest = cloneMgrTypeDef.Methods.Single(m => m.Name == "ApplyManifestToVanillaVesselIfLoaded");
            Assert(applyVanillaManifest.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == shipyardSync.FullName && mr.Name == "Suspended"),
                "ApplyManifestToVanillaVesselIfLoaded must skip boats suspended in Shipyard");
            var waitingCargo = boatSyncTypeDef.Methods.Single(m => m.Name == "WaitingForCargo");
            Assert(waitingCargo.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SetItemsLoaded"),
                "BoatSync.WaitingForCargo must heal BoatLocalItems.SetItemsLoaded(true) when cache is null while unsettled");
            var itemSyncTypeDef = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var clearEmptyCache = itemSyncTypeDef.Methods.Single(m => m.Name == "ClearEmptyBoatItemsCache");
            Assert(clearEmptyCache.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SetItemsLoaded"),
                "ItemSync.ClearEmptyBoatItemsCache must call BoatLocalItems.SetItemsLoaded(true) after clearing cachedItems");
            foreach (var m in itemSyncTypeDef.Methods.Where(m => m.HasBody && m.Name != "ClearEmptyBoatItemsCache"))
            {
                bool directNullSet = m.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "FieldInfo" && mr.Name == "SetValue" &&
                    m.Body.Instructions.Any(j => j.Operand is FieldReference fr && fr.Name == "_fBoatCachedItems"));
                Assert(!directNullSet, "ItemSync." + m.Name + " must clear cachedItems via ClearEmptyBoatItemsCache");
            }
            var coopTypeDef = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            Assert(AllMethods(coopTypeDef).Any(m => m.HasBody && m.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.FullName == boatSyncTypeDef.FullName && mr.Name == "ResetRemotePoseReadiness")),
                "CoopBehaviour must reset BoatSync remote pose readiness on bubble leader change");

            var bubbleCtrl = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BubbleClientController");
            Assert(bubbleCtrl.Methods.Single(m => m.Name == "OnBubbleAssign").Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.FullName == boatSyncTypeDef.FullName && mr.Name == "ResetRemotePoseReadiness"),
                "BubbleClientController.OnBubbleAssign must reset BoatSync remote pose readiness for newly slaved boats");
            var coldWake = bubbleCtrl.Methods.Single(m => m.Name == "ProcessPendingColdWakeups");
            int removeDeadlineCalls = coldWake.Body.Instructions.Count(i =>
                i.Operand is MethodReference mr && mr.Name == "Remove" &&
                mr.DeclaringType.FullName.Contains("Dictionary"));
            Assert(removeDeadlineCalls == 1,
                "ProcessPendingColdWakeups must only remove resolved cold wake-ups (not drop un-awakened boats on timeout), found " + removeDeadlineCalls);
            VerifyShipyardCheckpointCapture(bubbleCtrl, shipyardSync);
            foreach (string mName in new[] { "ProcessPendingColdWakeups", "SendFarBoatStatesNow" })
            {
                Assert(bubbleCtrl.Methods.Where(m => m.Name == mName && m.HasBody).Any(m =>
                        m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                            mr.DeclaringType.FullName == "SailwindCoop.Sync.ShipyardSync" && mr.Name == "Suspended")),
                    "BubbleClientController." + mName + " must skip boats suspended in Shipyard");
            }

            Assert(bubbleCtrl.Methods.Where(m => m.Name == "SendCheckpointNow" && m.HasBody).Any(m =>
                    m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == bubbleCtrl.FullName && mr.Name == "CaptureCurrentCheckpoint")),
                "SendCheckpointNow must send the filtered CaptureCurrentCheckpoint result");

            var handoverCtrl = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.VesselHandoverClient");
            foreach (string mName in new[] { "OnFreeze", "TickInWorld" })
            {
                var hm = handoverCtrl.Methods.Single(m => m.Name == mName && m.HasBody);
                var calls = hm.Body.Instructions.Select(i => i.Operand as MethodReference).Where(m => m != null).ToList();
                int close = calls.FindIndex(m => m.DeclaringType.FullName == shipyardSync.FullName && m.Name == "CloseForHandover");
                int transfer = calls.FindIndex(m => m.Name == (mName == "OnFreeze" ? "FreezeForHandover" : "ApplyTakeover"));
                Assert(close >= 0 && transfer > close, "VesselHandoverClient." + mName + " must close the preview before transferring physics");
            }

            var spb = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SupportPoseBuffer");
            var spbPush = spb.Methods.Single(m => m.Name == "Push");
            int netPushCount = spbPush.Body.Instructions.Count(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.Name == "NetTransform" && mr.Name == "Push");
            Assert(netPushCount >= 3,
                "SupportPoseBuffer.Push must emit rest-anchor NetTransform.Push (count=" + netPushCount + ")");

            var pps = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.PlayerPoseSample");
            var keepalive = pps.Methods.Single(m => m.Name == "IsStationaryKeepalive");
            var stationaryPose = pps.Methods.Single(m => m.Name == "IsStationaryPose");
            Assert(keepalive.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsStationaryPose") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "DeltaSq") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "HandR") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "HandL") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "LieHead") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "LieDir") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "UnsoldHeldPrefab") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "UnsoldHeldPos") &&
                stationaryPose.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "UnsoldHeldRot"),
                "PlayerPoseSample.IsStationaryKeepalive must inspect HandR/HandL/LieHead/LieDir/UnsoldHeld* via IsStationaryPose/DeltaSq");

            var bilge = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BilgePumpSync");
            var bilgeRx = bilge.Methods.Single(m => m.Name == "Receive");
            Assert(bilgeRx.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "LocalNetId"),
                "BilgePumpSync.Receive must guard against Dedicated self-echo via SessionGateway.LocalNetId");

            var inter = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.InteractionSync");
            var interRx = inter.Methods.Single(m => m.Name == "OnControlEvent");
            Assert(interRx.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "LocalNetId"),
                "InteractionSync.OnControlEvent must guard against Dedicated self-echo via SessionGateway.LocalNetId");

            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            var dispatch = coop.Methods.Single(m => m.Name == "OnGameMessage");
            Assert(dispatch.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.OriginCatchUp" && mr.Name == "OnNotice"),
                "CoopBehaviour.OnGameMessage must dispatch GameplayNoticeMsg to OriginCatchUp.OnNotice in Dedicated mode");

            var bodyEffects = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AvatarBodyEffects");
            var restoreEye = bodyEffects.Methods.Single(m => m.Name == "RestoreEyePoseInternal");
            var applyShift = bodyEffects.Methods.Single(m => m.Name == "ApplyOverlayHeldItemShift");
            Assert(restoreEye.Body.Instructions.Any(i =>
                    (i.Operand is FieldReference fr && fr.Name.IndexOf("NetId", StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (i.Operand is MethodReference mr && mr.Name == "get_LocalHeldItem")),
                "AvatarBodyEffects.RestoreEyePoseInternal must handle NetId/_eyeNetId for local vs remote held items");
            Assert(applyShift.Body.Instructions.Any(i =>
                    (i.Operand is FieldReference fr && fr.Name.IndexOf("NetId", StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (i.Operand is MethodReference mr && mr.Name == "SaveEyePose" &&
                     mr.Parameters.Any(p => p.ParameterType.FullName == "System.UInt32"))),
                "AvatarBodyEffects.ApplyOverlayHeldItemShift must pass or track netId for eye-pose restore");

            var crewMusic = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CrewMusic");
            var crewReceive = crewMusic.Methods.Single(m => m.Name == "Receive");
            var crewInstrs = crewReceive.Body.Instructions.ToList();
            int isFromServerIdx = crewInstrs.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "IsFromServer");
            int localNetIdIdx = crewInstrs.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "LocalNetId");
            int onRemoteNoteIdx = crewInstrs.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "OnRemoteNote");
            var actorReadIndices = new List<int>();
            for (int i = 0; i < crewInstrs.Count; i++)
            {
                if (crewInstrs[i].OpCode == Mono.Cecil.Cil.OpCodes.Ldfld &&
                    crewInstrs[i].Operand is FieldReference fr && fr.DeclaringType.Name == "CrewNoteMsg" && fr.Name == "Actor")
                    actorReadIndices.Add(i);
            }
            bool hasActorZeroGuardAfterRead = actorReadIndices.Count >= 2 && localNetIdIdx > actorReadIndices[actorReadIndices.Count - 1] &&
                crewInstrs.Skip(actorReadIndices[actorReadIndices.Count - 1] + 1).Take(localNetIdIdx - actorReadIndices[actorReadIndices.Count - 1] - 1).Any(i =>
                    i.OpCode == Mono.Cecil.Cil.OpCodes.Brfalse || i.OpCode == Mono.Cecil.Cil.OpCodes.Brfalse_S ||
                    i.OpCode == Mono.Cecil.Cil.OpCodes.Brtrue || i.OpCode == Mono.Cecil.Cil.OpCodes.Brtrue_S);
            Assert(isFromServerIdx >= 0 && localNetIdIdx > isFromServerIdx && onRemoteNoteIdx > localNetIdIdx &&
                   (actorReadIndices.Count >= 3 || hasActorZeroGuardAfterRead),
                "CrewMusic.Receive must guard packet.Actor == 0 before OnRemoteNote on Dedicated/Client paths");

            var vcrew = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.VirtualCrewCompat");
            var vcrewAuth = vcrew.Methods.Single(m => m.Name == "OnAuthorityChanged");
            var vcrewTick = vcrew.Methods.Single(m => m.Name == "Tick");
            var vcrewReset = vcrew.Methods.Single(m => m.Name == "Reset");
            Assert(AllMethods(vcrew).Any(m => m.HasBody && m.Name.IndexOf("OnAuthorityChanged", StringComparison.Ordinal) >= 0 &&
                       m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SaveFromGame")) &&
                   vcrewAuth.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "Reset") &&
                   AllMethods(vcrew).Any(m => m.HasBody && m.Name.IndexOf("OnAuthorityChanged", StringComparison.Ordinal) >= 0 &&
                       m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SaveDedicatedProfile")) &&
                   AllMethods(vcrew).Any(m => m.HasBody && m.Name.IndexOf("Tick", StringComparison.Ordinal) >= 0 &&
                       m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "LoadDedicatedProfile")) &&
                   AllMethods(vcrew).Any(m => m.HasBody && m.Name.IndexOf("Reset", StringComparison.Ordinal) >= 0 &&
                       m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SaveDedicatedProfile")),
                "VirtualCrewCompat must persist Dedicated/Embedded crew profiles without wiping on OnAuthorityChanged and flush on Reset");
            Assert(AllMethods(coop).Any(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.VirtualCrewCompat" && mr.Name == "OnAuthorityChanged")),
                "CoopBehaviour must invoke VirtualCrewCompat.OnAuthorityChanged on authority transitions");

            var paintings = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CustomPaintingsCompat");
            var afterPick = paintings.Methods.Single(m => m.Name == "AfterHostRandomPick");
            var paintingsTick = paintings.Methods.Single(m => m.Name == "Tick");
            var seedPaintings = paintings.Methods.Single(m => m.Name == "SeedEmbeddedHostPaintings");
            var canReceivePaintings = paintings.Methods.Single(m => m.Name == "get_CanReceive");
            var preGuestRandom = paintings.Methods.Single(m => m.Name == "PreGuestRandom");
            var reqImg = paintings.Methods.Single(m => m.Name == "RequestImage");
            var reqInstrs = reqImg.Body.Instructions.ToList();
            int gwConnectedIdx = reqInstrs.FindIndex(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "SailwindCoop.Sync.SessionGateway" && mr.Name == "IsGameplayConnected");
            int sendModIdx = reqInstrs.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "SendMod");
            Assert(afterPick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsBubbleLeader") &&
                   paintingsTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "SeedEmbeddedHostPaintings") &&
                   canReceivePaintings.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CanReceiveModState") &&
                   seedPaintings.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_HasPublishedWorldSession") &&
                   seedPaintings.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsInOwnHostedBubbleWorld") &&
                   seedPaintings.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ClearUnbaselinedLocalPaintings") &&
                   preGuestRandom.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsDedicatedActive") &&
                   preGuestRandom.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "IsBubbleLeader") &&
                   gwConnectedIdx >= 0 && sendModIdx > gwConnectedIdx,
                "CustomPaintingsCompat must accept baselines via CanReceiveModState, clear unbaselined local paintings on Dedicated/Embedded co-op slots, and gate RequestImage on IsGameplayConnected");

            var sailCust = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SailCustomizationCompat");
            var sailCustTick = sailCust.Methods.Single(m => m.Name == "Tick");
            Assert(sailCustTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_HasPublishedWorldSession") &&
                   sailCustTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsInOwnHostedBubbleWorld") &&
                   sailCustTick.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "ApplyPending"),
                "SailCustomizationCompat.Tick must gate on HasPublishedWorldSession and strip stale Solo paint via ApplyPending on empty Dedicated/Embedded baselines");

            var sailDmg = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SailDamageCompat");
            var sailDmgTick = sailDmg.Methods.Single(m => m.Name == "Tick");
            var sailDmgMend = sailDmg.Methods.Single(m => m.Name == "OnMend");
            var sailDmgRepairFor = sailDmg.Methods.Single(m => m.Name == "RepairFor");
            var sailDmgAccrual = sailDmg.Methods.Single(m => m.Name == "AccrualPrefix");
            Assert(sailDmgTick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_HasPublishedWorldSession") &&
                   sailDmgTick.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_deserialize") &&
                   sailDmgMend.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_HasPublishedWorldSession") &&
                   sailDmgRepairFor.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "UpdateAuthority") &&
                   sailDmgAccrual.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsDedicatedActive"),
                "SailDamageCompat must gate on HasPublishedWorldSession, clear DamageModel on empty Dedicated/Embedded baselines, seed RepairFor from _synced on demotion, and block accrual during WaitingLiveGrant");

            var nand = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.NandCommandCompat");
            var nandBefore = nand.Methods.Single(m => m.Name == "BeforeSharedCommand").Body.Instructions;
            Assert(nandBefore.Any(i => i.Operand is MethodReference mr && mr.Name == "get_IsBubbleHosting") &&
                   nandBefore.Any(i => i.Operand is FieldReference fr && fr.Name == "ViewerIsAdmin") &&
                   !nandBefore.Any(i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "SailwindCoop.Sync.SessionGateway" && mr.Name == "IsHostOrBubbleLeader"),
                "NandCommandCompat.BeforeSharedCommand must gate Dedicated shared commands on IsBubbleHosting or ViewerIsAdmin rather than BubbleLeader");

            var furst = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.FurstMateCompat");
            Assert(furst.Methods.Single(m => m.Name == "get_GuestWorld").Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.Name == "get_Guest"),
                "FurstMateCompat.GuestWorld must return true when demoted Embedded Bubble-Host evaluates Guest");

            var randEnc = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.RandomEncountersCompat");
            var randAuth = randEnc.Methods.Single(m => m.Name == "OnAuthorityChanged");
            var randRestore = randEnc.Methods.SingleOrDefault(m => m.Name == "RestoreClientOverrides");
            bool restoresWeather = (randRestore != null && randAuth.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "RestoreClientOverrides") &&
                    randRestore.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyClientFog") &&
                    randRestore.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyClientBonanza") &&
                    randRestore.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyClientStorm")) ||
                (randAuth.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyClientFog") &&
                 randAuth.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyClientBonanza") &&
                 randAuth.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ApplyClientStorm"));
            Assert(restoresWeather,
                "RandomEncountersCompat.OnAuthorityChanged must restore active client fog, bonanza, and storm overrides");
        }
    }

    private static void VerifyMultiSlotBootstrapJoinIsolation()
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string repoDir = FindRepoRoot();
        string isoRoot = ResolveGameRootDir(repoDir);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string candDir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(candDir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type t = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", throwOnError: true);
            MethodInfo clean = t.GetMethod("CleanupOrphanStagedJoinFiles", BindingFlags.NonPublic | BindingFlags.Static);
            Assert(clean != null, "CleanupOrphanStagedJoinFiles method missing");

            string stageDir = Path.Combine(Path.GetTempPath(), "sailwind-join-iso-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);
            try
            {
                string old0 = Path.Combine(stageDir, "slot6.save.ded-old.join");
                string keep0 = Path.Combine(stageDir, "slot6.save.ded-keep.join");
                string slot1 = Path.Combine(stageDir, "slot6.1.save.ded-active1.join");
                string slot2 = Path.Combine(stageDir, "slot6.2.save.ded-active2.join");
                File.WriteAllText(old0, "old0");
                File.WriteAllText(keep0, "keep0");
                File.WriteAllText(slot1, "slot1");
                File.WriteAllText(slot2, "slot2");

                clean.Invoke(null, new object[] { stageDir, "slot6.save", keep0 });
                Assert(!File.Exists(old0), "Expected slot 0 orphan .join file to be cleaned up");
                Assert(File.Exists(keep0), "Expected active staged .join file to be kept");
                Assert(File.Exists(slot1) && File.Exists(slot2),
                    "Cleaning slot 0 orphans must NOT delete other clients' slot6.<slot>.save.ded-*.join files");
            }
            finally
            {
                try { Directory.Delete(stageDir, true); } catch { }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static void VerifySlotAfterCrash(string root)
    {
        Directory.CreateDirectory(root);
        string locks = Path.Combine(root, "locks");
        string ready = Path.Combine(root, "ready");
        var start = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,
            "coop-init-hold \"" + root + "\"") { UseShellExecute = false, CreateNoWindow = true };
        using (var child = Process.Start(start))
        {
            try
            {
                var elapsed = Stopwatch.StartNew();
                while (!File.Exists(ready) && !child.HasExited && elapsed.ElapsedMilliseconds < 10000)
                    System.Threading.Thread.Sleep(20);
                Assert(File.Exists(ready) && !child.HasExited, "child did not acquire the slot");
                bool acquired = LocalInstanceSlot.TryAcquireSpecificInDirectory(locks, 2, out var other, out _);
                other?.Dispose();
                Assert(!acquired, "a live client lost its slot");
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Assert(child.WaitForExit(5000), "slot holder did not exit");
            }
        }
        Child("coop-init-reopen", root);
    }

    private static void RunLocalInstanceInitChildStage(string stage, string cliRoot)
    {
        string lck = Path.Combine(cliRoot, "locks");
        string cfgd = Path.Combine(cliRoot, "cfg");
        string savd = Path.Combine(cliRoot, "sav");
        if (stage == "coop-init-early-read" || stage == "coop-init-hold" || stage == "coop-init-reopen")
        {
            if (stage == "coop-init-early-read")
            {
                _ = LocalInstanceSlot.CurrentSlot;
                if (LocalInstanceSlot.ReadActiveOwnerLease() != null) Environment.Exit(24);
            }
            int assigned = LocalInstanceSlot.InitializeFromCommandLine(
                new[] { "Sailwind.exe", "-coop-slot", "2" }, lck, cfgd, savd);
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (assigned != 2 || lease?.Slot != 2 || lease.LockPath != Path.Combine(lck, "slot-2.lock"))
                Environment.Exit(25);
            if (stage == "coop-init-hold")
            {
                File.WriteAllText(Path.Combine(cliRoot, "ready"), "ready");
                System.Threading.Thread.Sleep(15000);
            }
        }
        else if (stage == "coop-init-fallback-busy")
        {
            int assigned = LocalInstanceSlot.InitializeFromCommandLine(
                new[] { "Sailwind.exe", "-coop-slot", "1", "-coop-fresh", "-coop-name", "Override" },
                lck, cfgd, savd);
            Assert(assigned == 0, "Expected fallback to free slot 0 when slot 1 is locked, got " + assigned);
        }
        else if (stage == "coop-init-slot0-fresh")
        {
            int assigned = LocalInstanceSlot.InitializeFromCommandLine(
                new[] { "Sailwind.exe", "-coop-slot", "0", "-coop-fresh" },
                lck, cfgd, savd);
            Assert(assigned == 0, "Expected requested slot 0, got " + assigned);
        }
        else if (stage == "coop-init-incomplete-reset")
        {
            bool refused = false;
            try
            {
                LocalInstanceSlot.InitializeFromCommandLine(
                    new[] { "Sailwind.exe", "-coop-slot", "1", "-coop-fresh" }, lck, cfgd, savd);
            }
            catch (InvalidOperationException e) { refused = e.Message.Contains("unfinished"); }
            Assert(refused, "A requested slot with an unfinished reset must stop before identity initialization");
        }
        else if (stage == "coop-init-slot0-busy")
        {
            int assigned = LocalInstanceSlot.InitializeFromCommandLine(
                new[] { "Sailwind.exe", "-coop-slot", "0", "-coop-fresh", "-coop-name", "Override0" },
                lck, cfgd, savd);
            Assert(assigned == 1, "Expected fallback to slot 1 when slot 0 is locked, got " + assigned);
        }
    }

    private static void Child(string stage, string path, int expectedExit = 23)
    {
        var info = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,
            stage + " \"" + path + "\"") { UseShellExecute = false, CreateNoWindow = true };
        using (var process = Process.Start(info))
        {
            if (!process.WaitForExit(10000)) { process.Kill(); throw new Exception("child timeout"); }
            Assert(process.ExitCode == expectedExit, "child " + stage + " returned " + process.ExitCode + ", expected " + expectedExit);
        }
    }
}
