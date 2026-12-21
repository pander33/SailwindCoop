using System;
using System.Collections;
using System.Reflection;
using System.Runtime.Serialization;

partial class Program
{
    internal static void VerifyDetachedWorldServerItemContext() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags InstanceInternal = BindingFlags.Instance | BindingFlags.NonPublic;
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var itemType = asm.GetType("SailwindCoop.Sync.ItemSync", true);
        var coop = FormatterServices.GetUninitializedObject(coopType);
        var itemSync = FormatterServices.GetUninitializedObject(itemType);
        var instance = coopType.GetProperty("Instance");
        var prior = instance.GetValue(null);
        var control = itemType.GetMethod("CanLocalControlItem", InstanceInternal);
        var legacyWorldPredicate = coopType.GetProperty("IsDedicatedWorldContext", InstanceInternal);
        var sceneContext = coopType.GetProperty("HasDedicatedSceneOrTransition", InstanceInternal);
        bool CanControl() => (bool)control.Invoke(itemSync, new object[] { 91u });
        void SetFlag(string flag, bool value) => coopType.GetField(flag, InstanceInternal).SetValue(coop, value);

        try
        {
            instance.SetValue(null, coop);
            Assert(CanControl(), "true local Solo must still control its items without a Classic transport");
            SetFlag("_loadedDedicatedWorldCopy", true);
            Assert(!(bool)legacyWorldPredicate.GetValue(coop) && (bool)sceneContext.GetValue(coop) &&
                !CanControl(), "a confirmed copy remains fenced even after its world ID is invalidated");
            SetFlag("_loadedDedicatedWorldCopy", false);
            SetFlag("_loadingDedicatedStagedWorld", true);
            Assert(!CanControl(), "a staging scene cannot author inventory before admission");
            SetFlag("_loadingDedicatedStagedWorld", false);
            SetFlag("_discardDedicatedWorldOnLoadEnd", true);
            Assert(!CanControl(), "an aborted load remains fenced through disposal");
            SetFlag("_discardDedicatedWorldOnLoadEnd", false);
            Assert(CanControl(), "the fence releases only once the true Solo scene is back");
        }
        finally { instance.SetValue(null, prior); }
    });

    internal static void VerifyItemRoutesWithoutTransport() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var itemType = asm.GetType("SailwindCoop.Sync.ItemSync", true);
        var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var authType = asm.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        var operationType = asm.GetType("SailwindCoop.Net.ItemOperationResultMsg", true);
        var receiptType = asm.GetType("SailwindCoop.Net.TradeSaleReceiptMsg", true);
        var envelopeType = asm.GetType("SailwindCoop.Net.WorldAdminEnvelopeMsg", true);
        var requiredTypes = new[] { asm.GetType("SailwindCoop.Net.NetClock", true),
            asm.GetType("SailwindCoop.Net.NetRegistry", true) };
        var constructor = itemType.GetConstructor(Hidden, null, requiredTypes, null);
        var world = FormatterServices.GetUninitializedObject(coopType);
        var authority = Activator.CreateInstance(authType);
        var session = Activator.CreateInstance(sessionType, authority, null, null, null);
        var coopInstance = coopType.GetProperty("Instance");
        var itemInstance = itemType.GetProperty("Instance");
        var previousWorld = coopInstance.GetValue(null);
        var previousItems = itemInstance.GetValue(null);
        var gameType = Type.GetType("GameState, Assembly-CSharp", throwOnError: true);
        var playing = gameType.GetField("playing", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        object previousPlaying = playing.GetValue(null);
        var eo = asm.GetType("SailwindCoop.Sync.EconomyOverhaulCompat", true);
        var eoAssembly = eo.GetField("_assembly", BindingFlags.Static | BindingFlags.NonPublic);
        var eoTrade = eo.GetField("_tradeSalesOn", BindingFlags.Static | BindingFlags.NonPublic);
        var oldEoAssembly = eoAssembly.GetValue(null);
        var oldEoTrade = eoTrade.GetValue(null);
        MethodInfo Method(string name) => itemType.GetMethod(name, Hidden | BindingFlags.Public);
        void SetProp(Type target, object subject, string name, object value) =>
            target.GetProperty(name).GetSetMethod(true).Invoke(subject, new[] { value });
        try
        {
            var sync = constructor.Invoke(new[] { Activator.CreateInstance(requiredTypes[0]),
                Activator.CreateInstance(requiredTypes[1]) });
            Assert(itemType.GetField("_legacyTransport", Hidden).GetValue(sync) == null,
                "the production constructor must create ItemSync without a Classic transport");
            coopInstance.SetValue(null, world);
            var classicEnvelope = Activator.CreateInstance(envelopeType);
            var tradeReceipt = Activator.CreateInstance(receiptType);
            receiptType.GetField("World").SetValue(tradeReceipt, Guid.NewGuid());
            void OldRoutes(object peer)
            {
                Method("OnClassicCarrier").Invoke(sync, new[] { classicEnvelope, peer });
                Method("OnClassicLanCart").Invoke(sync, new[] { classicEnvelope, peer });
                // A stale receipt from no current server peer is rejected before profile I/O.
                Method("OnTradeSaleReceipt").Invoke(sync, new[] { tradeReceipt, null });
                Assert(itemType.GetField("_lanPendingHost", Hidden).GetValue(sync) == null &&
                    (Guid)itemType.GetField("_tradeWorld", Hidden).GetValue(sync) == Guid.Empty,
                    "an unqualified old receipt must not activate cart recovery or adopt a trade world");
            }

            // Model only the already-resolved EO capability. The headless fixture
            // has no BepInEx Chainloader and cannot discover live plugins.
            eoAssembly.SetValue(null, asm);
            eoTrade.SetValue(null, true);
            // Do not open a real trade profile or Unity scene in this managed fixture.
            playing.SetValue(null, false);
            OldRoutes(null);
            SetProp(coopType, world, "Dedicated", session);
            SetProp(coopType, world, "Authority", authority);
            var stateType = sessionType.GetProperty("State").PropertyType;
            SetProp(sessionType, session, "State", Enum.Parse(stateType, "Playing"));
            SetProp(sessionType, session, "AssignedNetId", 77u);
            authType.GetMethod("ApplyBubbleAssign").Invoke(authority,
                new object[] { 1u, 2u, 42u, 77u, new ushort[0], new ushort[0], true });
            var serverPeerField = sessionType.GetField("_serverPeer", Hidden);
            var serverPeer = FormatterServices.GetUninitializedObject(serverPeerField.FieldType);
            serverPeerField.SetValue(session, serverPeer);
            OldRoutes(serverPeer);

            var pending = (IDictionary)itemType.GetField("_localOperations", Hidden).GetValue(sync);
            var localType = itemType.GetNestedType("LocalOperation", BindingFlags.NonPublic);
            pending.Add(9u, Activator.CreateInstance(localType, nonPublic: true));
            var completed = itemType.GetField("_completedOperationResults", Hidden).GetValue(sync);
            int Completed() => (int)completed.GetType().GetProperty("Count").GetValue(completed);
            object Result(uint actor)
            {
                var message = Activator.CreateInstance(operationType);
                operationType.GetField("OperationId").SetValue(message, 9u);
                operationType.GetField("Actor").SetValue(message, actor);
                return message;
            }
            var replay = Method("OnOperationResult");
            replay.Invoke(sync, new[] { Result(77), serverPeer });
            Assert(pending.Contains(9u) && Completed() == 0,
                "a provisional Playing client does not apply or consume a live receipt");
            sessionType.GetField("_joinCommitted", Hidden).SetValue(session, true);
            replay.Invoke(sync, new[] { Result(42), serverPeer });
            Assert(pending.Contains(9u) && Completed() == 1, "same operation id from another actor must not finish our request");
            var own = Result(77);
            replay.Invoke(sync, new[] { own, serverPeer });
            replay.Invoke(sync, new[] { own, serverPeer });
            Assert(!pending.Contains(9u) && Completed() == 2, "one exact receipt completes the local request once");

            var crates = (IDictionary)itemType.GetField("_pendingCrateRequests", Hidden).GetValue(sync);
            var crateType = itemType.GetNestedType("PendingCrateRequest", BindingFlags.NonPublic);
            foreach (uint actor in new[] { 42u, 81u })
            {
                var pendingCrate = Activator.CreateInstance(crateType, nonPublic: true);
                crateType.GetField("Actor", Hidden).SetValue(pendingCrate, actor);
                crates.Add((int)actor, pendingCrate);
            }
            Method("ClearRemoteActor").Invoke(sync, new object[] { 42u });
            Assert(!crates.Contains(42) && crates.Contains(81),
                "actor departure must clear only that actor's staged crate without Classic peer state");
        }
        finally
        {
            playing.SetValue(null, previousPlaying);
            eoAssembly.SetValue(null, oldEoAssembly);
            eoTrade.SetValue(null, oldEoTrade);
            itemInstance.SetValue(null, previousItems);
            coopInstance.SetValue(null, previousWorld);
        }
    });
}
