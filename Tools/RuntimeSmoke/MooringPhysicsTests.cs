using System;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

internal static class MooringPhysicsTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("mooring spring: reconnect in manual mode, preserve every setting and wake only sleeping dynamics", SpringContract);
        test("mooring spring: rebind outgoing, incoming and on-hull bollards exactly once", BothDirections);
        test("mooring spring: nested wake and one broken joint do not skip or duplicate other lines", NestedWake);
        test("showroom: publish and reconnect hold distant unsold hulls before the next horizon tick", PublishedJoin);
        test("showroom: removing a vessel retires the previous grant and replica assignment", RetireAuthority);
        test("showroom: transfers preserve native state and guarded releases isolate other holds", Transfers);
        test("mooring: staging or sale during a dock wait does not adopt temporary kinematics", DockWaitTransfer);
        test("showroom: eligibility, storage, purchase, server registration and teardown", Lifecycle);
        test("showroom: purchase and teardown recheck distance and restore the native switcher", DistantRelease);
        test("hull horizon: a stray horizon on the body root never hides the world", StrayHorizon);
        test("embark hull: two colliders of one hull give its frame, colliders of two hulls give none", SecondEmbarkCollider);
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    private static void SpringContract()
    {
        foreach (bool auto in new[] { false, true })
        {
            var body = new Rigidbody { Sleeping = true, isKinematic = !auto };
            var joint = new SpringJoint(body, auto)
            {
                anchor = new Vector3(1, -2, 3), connectedAnchor = new Vector3(-4, 5, 6),
                minDistance = 0.3f, maxDistance = 5.32f, spring = 7200, damper = 14400,
                breakForce = float.PositiveInfinity, breakTorque = 123, tolerance = 0.07f
            };
            Require(!MooringSpringRebinder.RebindSpringJoint(joint, new Rigidbody()), "Wrong target was rebound");
            joint.activeInHierarchy = false;
            Require(!MooringSpringRebinder.RebindSpringJoint(joint, body), "Inactive dock was rebound");
            joint.activeInHierarchy = true;
            body.activeInHierarchy = false;
            Require(!MooringSpringRebinder.RebindSpringJoint(joint, body) && joint.Writes.Count == 0,
                "Inactive body was rebound or rejected checks mutated the joint");
            body.activeInHierarchy = true;
            Require(MooringSpringRebinder.RebindSpringJoint(joint, body) && joint.connectedBody == body &&
                    joint.Writes.SequenceEqual(new[] { "manual", "detach", "attach", auto ? "auto" : "manual" }) &&
                    joint.autoConfigureConnectedAnchor == auto &&
                    joint.anchor.Equals(new Vector3(1, -2, 3)) && joint.connectedAnchor.Equals(new Vector3(-4, 5, 6)) &&
                    joint.minDistance == 0.3f && joint.maxDistance == 5.32f && joint.spring == 7200 && joint.damper == 14400 &&
                    joint.breakForce == float.PositiveInfinity && joint.breakTorque == 123 && joint.tolerance == 0.07f,
                "Spring settings or write order changed");
            Require(body.Wakes == (body.isKinematic ? 0 : 1), "Incorrect wake for sleeping body");
            body.isKinematic = false;
            body.Sleeping = false;
            body.Wakes = 0;
            Require(MooringSpringRebinder.RebindSpringJoint(joint, body) && body.Wakes == 0, "Awake body was woken");
        }
    }

    private static void Ropes(Rigidbody body, params SpringJoint[] joints) =>
        body.transform.Components[typeof(BoatMooringRopes)] = new BoatMooringRopes { ropes = joints };

    private static void BothDirections()
    {
        var a = new Rigidbody();
        var b = new Rigidbody { Sleeping = true };
        var outgoing = new SpringJoint(a);
        var incoming = new SpringJoint(a);
        var bollard = new SpringJoint(b);
        bollard.transform.parent = a.transform;
        var unrelated = new SpringJoint(b);
        Ropes(a, outgoing, outgoing, null, new SpringJoint(null));
        b.transform.Components[typeof(BoatMooringRopes)] = new BoatMooringRopes {
            ropes = new SpringJoint[4], pending = new[] { incoming, bollard, unrelated, outgoing }
        };
        BoatLocator.Hulls.AddRange(new[] { a.transform, null, b.transform, b.transform, new Rigidbody().transform, b.transform });
        try
        {
            Require(MooringSpringRebinder.RebindForBody(a) == 3 && outgoing.Writes.Count == 4 &&
                    incoming.Writes.Count == 4 && bollard.Writes.Count == 4 && unrelated.Writes.Count == 0 &&
                    b.Wakes == 1, "Incoming and outgoing ropes must target the correct body exactly once");
            a.activeInHierarchy = false;
            Require(MooringSpringRebinder.RebindForBody(a) == 0, "Inactive hull scan");
        }
        finally { BoatLocator.Hulls.Clear(); }
    }

    private static void NestedWake()
    {
        var a = new Rigidbody();
        var b = new Rigidbody();
        var broken = new SpringJoint(a, true) { FailBeforeDetach = true };
        var unreadable = new SpringJoint(a) { FailOnRead = true };
        var first = new SpringJoint(a);
        var last = new SpringJoint(a);
        var other = new SpringJoint(b);
        Ropes(a, broken, first, unreadable, first, last);
        Ropes(b, other);
        first.OnAttach = () =>
        {
            first.OnAttach = null;
            MooringSpringRebinder.RebindForBody(b);
        };
        Require(MooringSpringRebinder.RebindForBody(a) == 2 && broken.autoConfigureConnectedAnchor &&
                first.Writes.Count == 4 && other.Writes.Count == 4 && last.Writes.Count == 4,
            "A nested scan cleared the outer deduplication set, or one failure skipped another rope");
        broken.FailBeforeDetach = false;
        unreadable.FailOnRead = false;
        Require(MooringSpringRebinder.RebindForBody(a) == 4, "The next activation retained old spring references");
    }

    private static void PublishedJoin()
    {
        var coop = new CoopBehaviour { IsDedicatedPlaying = false };
        var holds = VesselBodyHoldTable.Instance;
        var sold = new Rigidbody { activeInHierarchy = false };
        var owned = new Rigidbody();
        foreach (var rb in new[] { sold, owned })
        {
            rb.transform.Components.Add(typeof(SaveableObject),
                new SaveableObject { sceneIndex = rb == owned ? 20 : 40, extraSetting = rb == owned });
            rb.transform.Components.Add(typeof(PurchasableBoat), new PurchasableBoat());
            BoatLocator.Hulls.Add(rb.transform);
        }
        try
        {
            ShowroomBoatGuard.HoldAfterJoin(coop);
            Require(!sold.isKinematic, "Provisional projection took ownership");
            coop.IsDedicatedPlaying = true;
            ShowroomBoatGuard.HoldAfterJoin(coop);
            Require(holds.IsHeldBy(sold, BodyHoldOwner.Showroom) && sold.isKinematic && !owned.isKinematic,
                "Publication did not reconcile an inactive sold hull");
            holds.Clear();
            coop.Known = true;
            ShowroomBoatGuard.HoldAfterJoin(coop);
            Require(!sold.isKinematic && !holds.IsHeld(sold), "A reconnect retained the previous world's hold");
        }
        finally { holds.Clear(); BoatLocator.Hulls.Clear(); }
    }

    private static void RetireAuthority()
    {
        var auth = new CoopSessionContext();
        auth.ApplyBubbleAssign(1, 2, 3, 3, new ushort[] { 10, 20, 40 }, new ushort[] { 30 }, true);
        auth.ConfigureScopedLeases(true, null);
        auth.RecordActivatedScopedLease(new LocalScopedVesselLease(Guid.NewGuid(), 40, 1, 1, 2, 4));
        Require(auth.SimulatesBoat(40) && auth.DrivesRemoteBoat(30) && auth.IsScopedLeasePending(20), "Missing initial grants");
        auth.RemoveVessel(40);
        auth.RemoveVessel(30);
        auth.RemoveVessel(20);
        Require(!auth.SimulatesBoat(40) && !auth.DrivesRemoteBoat(30) && !auth.IsScopedLeasePending(20) &&
                !auth.CanApplyVesselHandover(40, 2) && auth.IsScopedLeasePending(10), "Sale retained or over-cleared authority");
        auth.ApplyBubbleAssign(1, 2, 3, 3, new ushort[] { 40 }, null, true);
        Require(auth.IsScopedLeasePending(40), "A replacement inherited its predecessor's grant");
    }

    private static void DockWaitTransfer()
    {
        var holds = new VesselBodyHoldTable();
        try
        {
            foreach (var owner in new[] { BodyHoldOwner.Showroom, BodyHoldOwner.Staging, BodyHoldOwner.HorizonIdle })
            {
                var waiting = MooringSync.WaitingBody = new Rigidbody { isKinematic = true };
                var distant = new Rigidbody { isKinematic = true };
                holds.AcquireOrTransfer(waiting, waiting.transform, 40, owner);
                holds.AcquireOrTransfer(distant, distant.transform, 20, owner);
                MooringSync.WaitingBody = null;
                holds.Clear();
                Require(!waiting.isKinematic && distant.isKinematic, "Dock hold leaked across " + owner);
            }
        }
        finally { MooringSync.WaitingBody = null; holds.Clear(); }
    }

    private static void Transfers()
    {
        var holds = new VesselBodyHoldTable();
        foreach (var owner in new[] { BodyHoldOwner.Staging, BodyHoldOwner.Slaved, BodyHoldOwner.HorizonIdle, BodyHoldOwner.HorizonRemote })
        {
            var body = new Rigidbody { velocity = new Vector3(1, 2, 3), angularVelocity = new Vector3(4, 5, 6) };
            var joint = new SpringJoint(body);
            Ropes(body, joint);
            Require(holds.AcquireOrTransfer(body, body.transform, 40, BodyHoldOwner.Showroom) && body.isKinematic &&
                    body.interpolation == RigidbodyInterpolation.None, "Failed showroom freeze");
            holds.ReleaseRemovedVessel(40);
            Require(holds.IsHeldBy(body, BodyHoldOwner.Showroom), "Removal stripped showroom");
            holds.AcquireOrTransfer(body, body.transform, 40, owner);
            Require(!holds.TryReleaseOwner(body, BodyHoldOwner.Showroom, out _) && holds.IsHeldBy(body, owner) &&
                    holds.TryGetOriginalKinematic(body, out bool original) && !original && body.isKinematic,
                "Transfer lost native state or released " + owner);
            if (owner == BodyHoldOwner.Staging)
                holds.ReleaseForPromotion(body);
            else
            {
                holds.ReleaseToNative(body);
                Require(!body.isKinematic && body.interpolation == RigidbodyInterpolation.Interpolate, "Native state not restored");
            }
            Require(!holds.IsHeld(body) && joint.Writes.Count == 4, "Release failed to rebind for " + owner);
        }
        var native = new Rigidbody { isKinematic = true };
        holds.AcquireOrTransfer(native, native.transform, 40, BodyHoldOwner.Showroom);
        Require(holds.TryReleaseOwner(native, BodyHoldOwner.Showroom, out bool wasKinematic) && wasKinematic &&
                native.isKinematic && !holds.TryGetOriginalKinematic(native, out _), "Lost pre-existing native hold");
    }

    // Veil Piercer 1.3.0 added a second BoatHorizon to the body root. The game turns off a horizon's
    // parent, and the parent of that one is the whole world.
    private static void StrayHorizon()
    {
        BoatHorizon On(Transform node)
        {
            var horizon = new BoatHorizon { transform = node };
            node.Components.Add(typeof(BoatHorizon), horizon);
            return horizon;
        }
        var world = new Transform();
        var body = new Rigidbody();
        body.transform.parent = world;
        world.Children.Add(body.transform);
        BoatHorizon stray = On(body.transform), own = On(body.transform.AddChild());
        Require(body.GetComponentsInChildren<BoatHorizon>(true)[0] == stray, "Fixture lost Unity's root-first order");
        Require(HullHorizon.Of(body) == own && HullHorizon.Of(body.transform) == own, "Root horizon replaced the hull's own");
        Require(HullHorizon.Drives(own) && !HullHorizon.Drives(stray) && !HullHorizon.Drives(null),
            "A horizon whose parent is not a hull body may reach the performance switcher");
        body.transform.Children.Clear();
        Require(HullHorizon.Of(body) == stray && HullHorizon.Of(new Rigidbody()) == null, "Fallback horizon lost");
    }

    // Veil Piercer and Sh'ba put a second, player-only embark collider beside the first one.
    private static void SecondEmbarkCollider()
    {
        void Collider(Transform hull)
        {
            Transform node = hull.AddChild();
            node.Components.Add(typeof(BoatEmbarkCollider), new BoatEmbarkCollider { transform = node });
        }
        var body = new Rigidbody();
        Require(EmbarkHull.Of(body) == null && EmbarkHull.Of(null) == null, "A ship without an embark collider got a frame");
        Transform own = body.transform.AddChild();
        Collider(own);
        Require(EmbarkHull.Of(body) == own, "Stock hull frame lost");
        Collider(own);
        Require(EmbarkHull.Of(body) == own, "A second collider on the same hull hid its frame");
        Collider(body.transform.AddChild());
        Require(EmbarkHull.Of(body) == null, "Two hulls gave one ambiguous frame");
    }

    private static void DistantRelease()
    {
        var type = typeof(VesselBodyHoldTable);
        var field = type.GetField("_physSwitcherType", System.Reflection.BindingFlags.NonPublic |
                                  System.Reflection.BindingFlags.Static);
        var previous = field.GetValue(null);
        var holds = VesselBodyHoldTable.Instance;
        try
        {
            field.SetValue(null, typeof(BoatPhysicsSwitcher));
            foreach (bool disconnect in new[] { false, true })
            {
                var body = new Rigidbody { isKinematic = true };
                var joint = new SpringJoint(body);
                Ropes(body, joint);
                var horizon = new BoatHorizon { Cooldown = 19 };
                var sw = new BoatPhysicsSwitcher { enabled = !disconnect, paused = true };
                body.transform.Components[typeof(BoatPhysicsSwitcher)] = sw;
                body.transform.Components[typeof(BoatHorizon)] = horizon;
                body.transform.Components[typeof(SaveableObject)] = new SaveableObject { sceneIndex = 40 };
                body.transform.Components[typeof(PurchasableBoat)] = new PurchasableBoat();
                Require(ShowroomBoatGuard.EnsureHeldIfShowroom(new CoopBehaviour(), body.transform, body) &&
                        !sw.enabled && sw.paused && holds.TryGetOriginalKinematic(body, out bool original) && original,
                    "Distant showroom did not preserve the original kinematic flag or pause the switcher");
                sw.enabled = true;
                body.interpolation = RigidbodyInterpolation.Interpolate;
                Require(ShowroomBoatGuard.EnsureHeldIfShowroom(new CoopBehaviour(), body.transform, body) &&
                        !sw.enabled && body.interpolation == RigidbodyInterpolation.None, "External switcher change stuck");
                if (disconnect) holds.Clear();
                else ShowroomBoatGuard.ReleaseShowroomIfHeld(body);
                Require(!holds.IsHeld(body) && body.isKinematic && horizon.Cooldown == 0 &&
                        sw.enabled == !disconnect && sw.paused == disconnect &&
                        body.interpolation == RigidbodyInterpolation.Interpolate && joint.Writes.Count == 4,
                    "Distant release left a stale distance timer, switcher or spring");
            }
        }
        finally { holds.Clear(); field.SetValue(null, previous); }
    }

    private static void Lifecycle()
    {
        var coop = new CoopBehaviour();
        var holds = VesselBodyHoldTable.Instance;
        var body = new Rigidbody();
        var root = body.transform;
        var save = new SaveableObject { sceneIndex = 40 };
        var boat = new PurchasableBoat();
        bool Ensure() => ShowroomBoatGuard.EnsureHeldIfShowroom(coop, root, body);
        try
        {
            Require(!Ensure(), "Missing saveable accepted");
            root.Components.Add(typeof(SaveableObject), save);
            Require(!Ensure(), "Missing purchasable accepted");
            root.Components.Add(typeof(PurchasableBoat), boat);
            var horizon = new BoatHorizon();
            root.Components.Add(typeof(BoatHorizon), horizon);
            root.Components.Add(typeof(NPCBoatController), new NPCBoatController());
            Require(!Ensure(), "Purchasable NPC accepted");
            root.Components.Remove(typeof(NPCBoatController));
            Require(!ShowroomBoatGuard.IsUnownedShowroomBody(coop, root, new Rigidbody(), out _), "Wrong body accepted");
            foreach (Action<bool> exclude in new Action<bool>[] {
                b => horizon.NPCBoat = b, b => coop.Assigned = b,
                b => coop.IsDedicatedPlaying = !b, b => boat.isHouse = b, b => save.extraSetting = b,
                b => save.sceneIndex = b ? 0 : 40, b => save.sceneIndex = b ? 10000 : 40,
                b => DynamicBoatCloneManager.Expected = b, b => DynamicBoatCloneManager.Hidden = b,
                b => coop.Known = b, b => coop.Near = b, b => coop.Far = b })
            {
                Require(Ensure() && body.isKinematic, "Unowned hull not held");
                exclude(true);
                Require(!Ensure() && !body.isKinematic && !holds.IsHeld(body), "Excluded hull retained showroom");
                exclude(false);
            }
            Require(Ensure(), "Unowned hull not reacquired");
            body.isKinematic = false;
            Require(Ensure() && body.isKinematic, "External physics change ignored");
            Require(holds.TryReleaseOwner(body, BodyHoldOwner.Showroom, out bool original) && !original &&
                    !body.isKinematic, "Storage captured temporary kinematic state");
            body.isKinematic = original;
            Require(Ensure(), "Returned showroom not held");
            save.extraSetting = true;
            ShowroomBoatGuard.ReleaseShowroomIfHeld(body);
            Require(!body.isKinematic && !holds.IsHeld(body), "Purchase left a showroom hold");
            save.extraSetting = false;
            holds.AcquireOrTransfer(body, root, 40, BodyHoldOwner.Slaved);
            Require(!Ensure() && holds.IsHeldBy(body, BodyHoldOwner.Slaved), "Guard stole a remote hold");
            holds.ReleaseToNative(body);
            var joint = new SpringJoint(body);
            Ropes(body, joint);
            Require(Ensure(), "Sold hull not held");
            holds.Clear();
            Require(!holds.IsHeld(body) && !body.isKinematic && joint.Writes.Count == 4, "Teardown left stale physics");
        }
        finally
        {
            DynamicBoatCloneManager.Expected = DynamicBoatCloneManager.Hidden = false;
            holds.Clear();
        }
    }
}
