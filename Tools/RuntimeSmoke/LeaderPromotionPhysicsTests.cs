using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class LeaderPromotionPhysicsTests
{
    public static void Run() => Run((name, body) => body());

    public static void Run(Action<string, Action> test)
    {
        test("leader promotion policy: ShouldSkipPromotionPhysics blocks belt, held, box, and stove items", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.LeaderPromotionPhysicsPolicy");
                var check = policy?.GetMethod("ShouldSkipPromotionPhysics", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "LeaderPromotionPhysicsPolicy.ShouldSkipPromotionPhysics missing");

                bool Skip(bool inPersonal = false, bool hasInvSlot = false, bool localHeld = false,
                    bool hasHeldPtr = false, bool hasBox = false, bool inStove = false) =>
                    (bool)check.Invoke(null, new object[] { inPersonal, hasInvSlot, localHeld, hasHeldPtr, hasBox, inStove });

                Require(!Skip(), "loose free item must not be skipped on promotion");
                Require(Skip(inPersonal: true), "personal belt item must skip promotion physics");
                Require(Skip(hasInvSlot: true), "item with currentInventorySlot must skip promotion physics");
                Require(Skip(localHeld: true), "locally held item must skip promotion physics");
                Require(Skip(hasHeldPtr: true), "item with non-null held pointer must skip promotion physics");
                Require(Skip(hasBox: true), "item inside a box must skip promotion physics");
                Require(Skip(inStove: true), "item inside a stove must skip promotion physics");
            }));

        test("leader promotion policy: NeedsPuppetRelease skips non-puppets and catches every puppeted state", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.LeaderPromotionPhysicsPolicy");
                var check = policy?.GetMethod("NeedsPuppetRelease", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "LeaderPromotionPhysicsPolicy.NeedsPuppetRelease missing");

                bool Needs(bool irbEnabled, bool puppetApplied, bool awaitingStart, bool hasBody, bool detectCollisions) =>
                    (bool)check.Invoke(null, new object[] { irbEnabled, puppetApplied, awaitingStart, hasBody, detectCollisions });

                Require(!Needs(irbEnabled: true, puppetApplied: false, awaitingStart: false, hasBody: true, detectCollisions: true),
                    "never-puppeted item with enabled ItemRigidbody and live detectCollisions must be skipped");
                Require(!Needs(irbEnabled: true, puppetApplied: false, awaitingStart: false, hasBody: false, detectCollisions: false),
                    "never-puppeted item whose Rigidbody has not started yet must be skipped");
                Require(Needs(irbEnabled: false, puppetApplied: false, awaitingStart: false, hasBody: true, detectCollisions: true),
                    "disabled ItemRigidbody requires puppet release");
                Require(Needs(irbEnabled: true, puppetApplied: true, awaitingStart: false, hasBody: true, detectCollisions: true),
                    "entry with PuppetApplied=true (e.g. wall-attach driver) requires puppet release");
                Require(Needs(irbEnabled: true, puppetApplied: false, awaitingStart: true, hasBody: false, detectCollisions: false),
                    "item queued in _puppetAwaitingStart requires puppet release");
                Require(Needs(irbEnabled: true, puppetApplied: false, awaitingStart: false, hasBody: true, detectCollisions: false),
                    "body with detectCollisions=false requires puppet release");
            }));

        test("leader promotion policy: CanEnableCollidersOnRelease guards disableCol, stove, box, and inventory slots", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.LeaderPromotionPhysicsPolicy");
                var check = policy?.GetMethod("CanEnableCollidersOnRelease", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "LeaderPromotionPhysicsPolicy.CanEnableCollidersOnRelease missing");

                bool CanEnable(bool disableCol = false, bool inStove = false, bool hasBox = false,
                    bool hasInvSlot = false, bool inPersonal = false) =>
                    (bool)check.Invoke(null, new object[] { disableCol, inStove, hasBox, hasInvSlot, inPersonal });

                Require(CanEnable(), "ordinary formerly-puppeted item may re-enable colliders on release");
                Require(!CanEnable(disableCol: true), "disableCol item must never re-enable colliders");
                Require(!CanEnable(inStove: true), "inStove item must never re-enable colliders");
                Require(!CanEnable(hasBox: true), "item in currentBox must never re-enable colliders");
                Require(!CanEnable(hasInvSlot: true), "item in currentInventorySlot must never re-enable colliders");
                Require(!CanEnable(inPersonal: true), "item in personal inventory must never re-enable colliders");
            }));

        test("leader promotion policy: handover velocity threshold and every dynamic unlock guard", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.LeaderPromotionPhysicsPolicy");
                var hasVel = policy?.GetMethod("HasHandoverVelocity", BindingFlags.Static | BindingFlags.NonPublic);
                var canDynamic = policy?.GetMethod("CanMakeDynamicForHandoverVelocity", BindingFlags.Static | BindingFlags.NonPublic);
                Require(hasVel != null && canDynamic != null,
                    "LeaderPromotionPhysicsPolicy handover velocity methods missing");

                bool HasVel(float linSqr, float angSqr) =>
                    (bool)hasVel.Invoke(null, new object[] { linSqr, angSqr });

                Require(!HasVel(0f, 0f) && !HasVel(1e-4f, 0f) && !HasVel(0f, 1e-4f),
                    "resting/at-threshold handover poses must remain kinematic for vanilla FixedUpdate");
                Require(HasVel(1.01e-4f, 0f) && HasVel(0f, 1.01e-4f) && HasVel(2f, 0.5f),
                    "non-zero linear or angular handover velocity must trigger velocity-restore eligibility check");

                bool Eligible(
                    bool sold = true, bool nailed = false, bool held = false, bool attached = false,
                    bool inStove = false, bool hasCurrentBox = false, bool hasInventorySlot = false,
                    bool inPersonalInventory = false, bool holdsSleepingCargo = false,
                    bool playing = true, bool currentlyLoading = false, bool recovering = false,
                    bool sleeping = false, bool inBed = false, bool inShipyard = false,
                    float kinematicItemsTimer = 0f, bool outOfRange = false) =>
                    (bool)canDynamic.Invoke(null, new object[]
                    {
                        sold, nailed, held, attached,
                        inStove, hasCurrentBox, hasInventorySlot, inPersonalInventory,
                        holdsSleepingCargo,
                        playing, currentlyLoading, recovering,
                        sleeping, inBed, inShipyard,
                        kinematicItemsTimer, outOfRange
                    });

                Require(Eligible(), "loose sold playing item with clear guards must be eligible for velocity restore");
                Require(Eligible(kinematicItemsTimer: -0.5f), "negative kinematicItemsTimer must remain eligible");
                Require(!Eligible(sold: false), "unsold shop item must not become dynamic on handover");
                Require(!Eligible(nailed: true), "nailed item must not become dynamic on handover");
                Require(!Eligible(held: true), "held item must not become dynamic on handover");
                Require(!Eligible(attached: true), "attached item must not become dynamic on handover");
                Require(!Eligible(inStove: true), "stove item must not become dynamic on handover");
                Require(!Eligible(hasCurrentBox: true), "box item must not become dynamic on handover");
                Require(!Eligible(hasInventorySlot: true), "inventory-slot item must not become dynamic on handover");
                Require(!Eligible(inPersonalInventory: true), "personal belt item must not become dynamic on handover");
                Require(!Eligible(holdsSleepingCargo: true), "sleeping cargo must not become dynamic on handover");
                Require(!Eligible(playing: false), "non-playing state must block handover dynamic unlock");
                Require(!Eligible(currentlyLoading: true), "currentlyLoading must block handover dynamic unlock");
                Require(!Eligible(recovering: true), "recovering must block handover dynamic unlock");
                Require(!Eligible(sleeping: true), "sleeping must block handover dynamic unlock");
                Require(!Eligible(inBed: true), "inBed must block handover dynamic unlock");
                Require(!Eligible(inShipyard: true), "inShipyard must block handover dynamic unlock");
                Require(!Eligible(kinematicItemsTimer: 0.01f), "positive kinematicItemsTimer must block handover dynamic unlock");
                Require(!Eligible(outOfRange: true), "outOfRange must block handover dynamic unlock");
            }));

        test("leader promotion IL: OnBubbleAuthorityChanged skips protected items and delegates release safely", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var promote = sync.Methods.Single(m => m.Name == "OnBubbleAuthorityChanged");
            var ops = promote.Body.Instructions;

            Require(Calls(promote, "Release") &&
                    Calls(promote, "ShouldSkipPromotionPhysics") &&
                    Calls(promote, "ReleaseLocallyHeldPuppetToVanilla"),
                "OnBubbleAuthorityChanged must release HeldProbe, filter protected items, and safely restore locally held puppets");

            Require(!ops.Any(i => i.OpCode.Code == Code.Stfld &&
                    i.Operand is FieldReference f && f.Name == "PuppetApplied"),
                "OnBubbleAuthorityChanged must not clear PuppetApplied before ReleasePuppetToVanilla inspects it");

            Require(HasReleaseToVanillaSetPuppetCall(promote),
                "OnBubbleAuthorityChanged must release eligible items via 3-arg SetPuppet(item, false, releaseToVanilla: true)");
        });

        test("leader promotion IL: ReleasePuppetToVanilla never forces isKinematic=false and respects policy", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var release = sync.Methods.Single(m => m.Name == "ReleasePuppetToVanilla");
            var releaseHeld = sync.Methods.Single(m => m.Name == "ReleaseLocallyHeldPuppetToVanilla");
            var setPuppet3 = sync.Methods.Single(m =>
                m.Name == "SetPuppet" &&
                m.Parameters.Count == 3 &&
                m.Parameters[0].ParameterType.Name == "ShipItem" &&
                m.Parameters[1].ParameterType.Name == "Boolean" &&
                m.Parameters[2].ParameterType.Name == "Boolean");

            Require(Calls(setPuppet3, "ReleasePuppetToVanilla") &&
                    Calls(setPuppet3, "CanEnableCollidersOnRelease") &&
                    Calls(setPuppet3, "CanUnlockDynamicBody"),
                "3-arg SetPuppet must delegate releaseToVanilla to ReleasePuppetToVanilla, guard colliders, and guard dynamic unlock");

            Require(Calls(release, "NeedsPuppetRelease") &&
                    Calls(release, "CanEnableCollidersOnRelease") &&
                    Calls(release, "set_enabled") &&
                    Calls(release, "set_detectCollisions") &&
                    !Calls(release, "SetKinematic") &&
                    !Calls(release, "set_isKinematic"),
                "ReleasePuppetToVanilla must skip non-puppets, guard colliders, restore enabled/detectCollisions, and leave isKinematic untouched");

            Require(Calls(releaseHeld, "NeedsPuppetRelease") &&
                    Calls(releaseHeld, "CanEnableCollidersOnRelease") &&
                    Calls(releaseHeld, "ToggleCollider") &&
                    Calls(releaseHeld, "set_isTrigger") &&
                    Calls(releaseHeld, "set_enabled") &&
                    Calls(releaseHeld, "set_detectCollisions") &&
                    !Calls(releaseHeld, "SetKinematic") &&
                    !Calls(releaseHeld, "set_isKinematic"),
                "ReleaseLocallyHeldPuppetToVanilla must restore ItemRigidbody.enabled, trigger colliders (including subcolliders), and detectCollisions on puppeted held items without touching isKinematic");

            var moveProxy = sync.Methods.Single(m => m.Name == "MoveProxyToItem");
            var canUnlockDynamic = sync.Methods.Single(m => m.Name == "CanUnlockDynamicBody");
            Require(Calls(moveProxy, "CanUnlockDynamicBody") &&
                    Calls(moveProxy, "EnsureDynamicColTimer") &&
                    Calls(canUnlockDynamic, "ReadItemRigidbodyKinematicGuards") &&
                    Calls(canUnlockDynamic, "CanMakeDynamicForHandoverVelocity"),
                "MoveProxyToItem must enforce vanilla kinematic guards via CanUnlockDynamicBody before unlocking kinematic bodies");
        });

        test("leader promotion IL: handover, bootstrap finish, attach, and teardown use safe release and selective velocity unlock", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");

            var releaseHandover = sync.Methods.Single(m => m.Name == "ReleaseHandoverDeckItems");
            Require(Calls(releaseHandover, "ShouldSkipPromotionPhysics") &&
                    HasReleaseToVanillaSetPuppetCall(releaseHandover),
                "ReleaseHandoverDeckItems must skip protected items and call SetPuppet(item, false, releaseToVanilla: true)");

            var applyHandover = sync.Methods.Single(m => m.Name == "ApplyHandoverDeckItems");
            var canUnlock = sync.Methods.Single(m => m.Name == "CanUnlockHandoverVelocityBody");
            Require(Calls(applyHandover, "HasHandoverVelocity") &&
                    Calls(applyHandover, "CanUnlockHandoverVelocityBody") &&
                    Calls(applyHandover, "SetKinematic") &&
                    Calls(canUnlock, "ReadItemRigidbodyKinematicGuards") &&
                    Calls(canUnlock, "CanMakeDynamicForHandoverVelocity"),
                "ApplyHandoverDeckItems must selectively unlock kinematic bodies only when velocity is non-zero and LeaderPromotionPhysicsPolicy allows it");

            var finishBootstrap = sync.Methods.Single(m => m.Name == "FinishBootstrapMembershipVisual");
            Require(HasReleaseToVanillaSetPuppetCall(finishBootstrap),
                "FinishBootstrapMembershipVisual must release to vanilla when leader instead of forcing dynamic");

            var attachStatic = sync.Methods.Single(m => m.Name == "EnterAttachedStatic");
            Require(HasReleaseToVanillaSetPuppetCall(attachStatic),
                "EnterAttachedStatic must release to vanilla without transiently flipping kinematic off");

            var teardown = sync.Methods.Single(m => m.Name == "RestoreTeardownItem");
            Require(HasReleaseToVanillaSetPuppetCall(teardown) &&
                    Calls(teardown, "EnsureDynamicColTimer"),
                "RestoreTeardownItem must release to vanilla and wake formerly remote-held mesh items");

            var releaseActor = sync.Methods.Single(m => m.Name == "ReleaseRemoteActorItem");
            Require(HasReleaseToVanillaSetPuppetCall(releaseActor) &&
                    Calls(releaseActor, "EnsureDynamicColTimer"),
                "ReleaseRemoteActorItem must release to vanilla and lift dynamicColTimer so dropped mesh items fall");
        });

        test("leader promotion IL: PostItemRigidbodyFixedUpdate restores ContinuousDynamic CCD on formerly-puppeted MeshCollider bodies", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var patches = dll.MainModule.GetType("SailwindCoop.Sync.ItemPatches");
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");

            var postFixed = patches.Methods.Single(m => m.Name == "PostItemRigidbodyFixedUpdate");
            var restoreCcd = sync.Methods.Single(m => m.Name == "RestoreCargoCollisionMode");

            Require(Calls(postFixed, "RestoreCargoCollisionMode"),
                "PostItemRigidbodyFixedUpdate must call RestoreCargoCollisionMode after vanilla FixedUpdate");

            var ops = restoreCcd.Body.Instructions;
            bool setsContinuousDynamic = ops.Any(i =>
                (i.Operand as MethodReference)?.Name == "set_collisionDetectionMode" &&
                i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_I4_2);
            Require(Calls(restoreCcd, "get_isKinematic") &&
                    Calls(restoreCcd, "UsesSpeculativeMesh") &&
                    setsContinuousDynamic,
                "RestoreCargoCollisionMode must restore CollisionDetectionMode.ContinuousDynamic for dynamic MeshCollider bodies even without a SleepingCargoModes entry");
        });
    }

    private static bool Calls(MethodDefinition method, string calleeName) =>
        method.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == calleeName);

    private static bool HasReleaseToVanillaSetPuppetCall(MethodDefinition method) =>
        method.Body.Instructions.Any(i =>
            i.Operand is MethodReference mr &&
            mr.Name == "SetPuppet" &&
            mr.Parameters.Count == 3 &&
            mr.Parameters[0].ParameterType.Name == "ShipItem" &&
            mr.Parameters[1].ParameterType.Name == "Boolean" &&
            mr.Parameters[2].ParameterType.Name == "Boolean" &&
            i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_I4_1 &&
            i.Previous.Previous != null && i.Previous.Previous.OpCode.Code == Code.Ldc_I4_0);

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }
}
