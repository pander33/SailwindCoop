using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class Program
{
    // Call the real public scope query in Playing while the native item and holder
    // are still present. Protocol 158 tracks actual publication with the committed/scoped
    // join fields; StopCore can start before these are cleared.
    private static void VerifyModApiGalleyGrant() => WithRuntimeAssembly(asm =>
    {
        const uint actor = 3, item = 705;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var itemsType = asm.GetType("SailwindCoop.Sync.ItemSync", true);
        var gameRoot = coopType.GetProperty("Instance");
        var oldRoot = gameRoot.GetValue(null);

        // These wrappers only participate in Unity's null comparison; no native
        // game object, file, network endpoint or save slot is created.
        object ManagedWrapper(Type type)
        {
            object obj = FormatterServices.GetUninitializedObject(type);
            while (type != null && type.GetField("m_CachedPtr", fields) == null) type = type.BaseType;
            type.GetField("m_CachedPtr", fields).SetValue(obj, new IntPtr(1));
            return obj;
        }
        try
        {
            object owner = V5Register(asm, "com.pander33.sailwind.vittles.item");
            object scopes = owner.GetType().GetProperty("Scopes").GetValue(owner);
            object legacy = owner.GetType().GetProperty("Authority").GetValue(owner);
            object key = V5Key(asm, "Item", item);
            var query = scopes.GetType().GetMethod("IsAuthorityFor");
            bool Owns() => (bool)query.Invoke(scopes, new[] { key });
            Guid player = Guid.NewGuid();
            object[] all = { V5Key(asm, "Global"), V5Key(asm, "Scene", "harbor"), V5Key(asm, "Player", player),
                V5Key(asm, "Vessel", (ushort)3), key };
            void ExpectScopes(bool expected, string message)
            {
                var wrong = all.Where(k => (bool)query.Invoke(scopes, new[] { k }) != expected)
                    .Select(k => k.GetType().GetProperty("Scope").GetValue(k).ToString()).ToList();
                if ((bool)legacy.GetType().GetProperty("IsBubbleLeader").GetValue(legacy) != expected) wrong.Add("legacy leader");
                if ((bool)V5Call(legacy, "SimulatesBoat", (ushort)3) != expected) wrong.Add("legacy boat");
                if ((bool)V5Call(legacy, "CanControlItem", item) != expected) wrong.Add("legacy item");
                Assert(wrong.Count == 0, message + " (wrong: " + string.Join(", ", wrong) + ")");
            }
            Assert(Owns(), "a true Solo game does not require a WorldServer grant");
            ExpectScopes(true, "Solo owns all scope types");
            object coop = ManagedWrapper(coopType);
            object session = FormatterServices.GetUninitializedObject(sessionType);
            var state = sessionType.GetProperty("State");
            state.SetValue(session, Enum.Parse(state.PropertyType, "Playing"));
            sessionType.GetProperty("AssignedNetId").SetValue(session, actor);
            sessionType.GetProperty("PlayerId").SetValue(session, player);
            var authorityProperty = coopType.GetProperty("Authority");
            object authority = Activator.CreateInstance(authorityProperty.PropertyType);
            V5Call(authority, "ApplyBubbleAssign", 1u, 4u, actor, actor, new ushort[] { 3 }, new ushort[0], true);
            authorityProperty.SetValue(coop, authority);
            sessionType.GetField("_authority", fields).SetValue(session, authority);
            var ledger = sessionType.GetField("<ItemLedger>k__BackingField", fields);
            ledger.SetValue(session, Activator.CreateInstance(ledger.FieldType));
            var peer = sessionType.GetField("_serverPeer", fields);
            var connState = peer.FieldType.GetProperty("ConnectionState").PropertyType;
            object livePeer = FormatterServices.GetUninitializedObject(peer.FieldType);
            peer.FieldType.GetFields(fields).Single(f => f.FieldType == connState)
                .SetValue(livePeer, Enum.Parse(connState, "Connected"));
            peer.SetValue(session, livePeer);
            sessionType.GetField("_joinCommitted", fields).SetValue(session, true);
            sessionType.GetField("_scopedLiveReceived", fields).SetValue(session, true);
            sessionType.GetProperty("SupportsScopedAuthorityV1", fields).SetValue(session, true);
            var grant = sessionType.GetField("_joinCommitted", fields);

            object items = FormatterServices.GetUninitializedObject(itemsType);
            var entries = itemsType.GetField("_byInstanceId", fields);
            var registry = (IDictionary)Activator.CreateInstance(entries.FieldType);
            object entry = FormatterServices.GetUninitializedObject(entries.FieldType.GetGenericArguments()[1]);
            var holder = entry.GetType().GetProperty("HolderNetId", fields);
            holder.SetValue(entry, actor);
            var native = entry.GetType().GetField("Item", fields);
            native.SetValue(entry, ManagedWrapper(native.FieldType.Assembly.GetType("ShipItemSoup", true)));
            registry.Add((int)item, entry);
            entries.SetValue(items, registry);
            coopType.GetProperty("Items").SetValue(coop, items);
            coopType.GetProperty("Dedicated").SetValue(coop, session);
            gameRoot.SetValue(null, coop);
            var rowType = asm.GetType("SailwindCoop.Net.NegotiatedModApiEntry", true);
            var scopeFlag = asm.GetType("SailwindCoop.Net.ModScopeWire", true).GetField("ScopesNegotiated", V5Static).GetValue(null);
            object row = V5New(rowType, "ModId", owner.GetType().GetProperty("ModId").GetValue(owner),
                "SchemaVersion", (ushort)1, "NegotiatedFlags", scopeFlag);
            runtime.GetMethod("OnDedicatedHandshakeAck", V5Static).Invoke(null, new object[] { V5Array(rowType, row), actor, player });
            V5Call(scopes, "SetWorldExecutorReady", true);
            var scopeType = asm.GetType("SailwindCoop.Net.ModStateScope", true);
            V5Call(scopes, "OnAuthorityMessage", Enum.Parse(scopeType, "Global"), "", true);
            V5Call(scopes, "OnAuthorityMessage", Enum.Parse(scopeType, "Scene"), "harbor", true);
            ExpectScopes(false, "Negotiation and cached assignments do not publish gameplay during bootstrap");
            runtime.GetField("_sessionStartedEmitted", V5Static).SetValue(null, true);
            ExpectScopes(true, "An admitted player keeps all five independent applicable scopes");
            Assert(Owns(), "a published local holder must still own its item");
            grant.SetValue(session, false);
            Assert((bool)legacy.GetType().GetProperty("IsInSession").GetValue(legacy) &&
                legacy.GetType().GetProperty("Topology").GetValue(legacy).ToString() == "Dedicated" &&
                (uint)legacy.GetType().GetProperty("BubbleEpoch").GetValue(legacy) == 4u,
                "Revoking gameplay may not erase topology or its observable assignment early");
            Assert(!Owns(), "a retained native hand still had write authority after its world grant was revoked");
            ExpectScopes(false, "An uncommitted join cannot authorize gameplay even with Playing and cached assignments");
            grant.SetValue(session, true);
            sessionType.GetField("_stopping", fields).SetValue(session, true);
            ExpectScopes(false, "Entering StopCore revokes mod authority before the native terminal flush clears its join");
            sessionType.GetField("_stopping", fields).SetValue(session, false);
            sessionType.GetField("_disposed", fields).SetValue(session, true);
            ExpectScopes(false, "Disposed links cannot authorize a mod while the native projection survives");
            sessionType.GetField("_disposed", fields).SetValue(session, false);
            sessionType.GetField("_scopedLiveReceived", fields).SetValue(session, false);
            ExpectScopes(false, "A scoped session also needs WorldLive before authorizing a mod");
            sessionType.GetField("_scopedLiveReceived", fields).SetValue(session, true);
            sessionType.GetField("_projectingScopedJoin", fields).SetValue(session, true);
            ExpectScopes(false, "A provisional snapshot cannot authorize a mod");
            sessionType.GetField("_projectingScopedJoin", fields).SetValue(session, false);
            peer.SetValue(session, null);
            Assert(!Owns(), "a retained hand on a disconnected transport must not own an item");
            ExpectScopes(false, "A lost transport cannot authorize a mod");
            peer.SetValue(session, livePeer);
            coopType.GetField("_fastReconnectInFlight", fields).SetValue(coop, true);
            Assert(!Owns(), "a hand carried across a reconnect cannot authorize a write");
            ExpectScopes(false, "A pending reconnect cannot authorize a mod");
            coopType.GetField("_fastReconnectInFlight", fields).SetValue(coop, false);
            Assert(Owns(), "the connected published route is usable again");
            ExpectScopes(true, "All independent scopes remain available on a republished session");
            object replacement = FormatterServices.GetUninitializedObject(sessionType);
            state.SetValue(replacement, Enum.Parse(state.PropertyType, "Playing"));
            sessionType.GetProperty("AssignedNetId").SetValue(replacement, actor);
            sessionType.GetProperty("PlayerId").SetValue(replacement, player);
            sessionType.GetField("_authority", fields).SetValue(replacement, authority);
            peer.SetValue(replacement, livePeer);
            sessionType.GetField("_joinCommitted", fields).SetValue(replacement, false);
            sessionType.GetField("_scopedLiveReceived", fields).SetValue(replacement, true);
            coopType.GetProperty("Dedicated").SetValue(coop, replacement);
            Assert(!Owns(), "a replacement peer must not borrow the previous route's published grant");
            ExpectScopes(false, "A still-uncommitted replacement retaining the same player, item and vessel IDs needs its own publication");
            coopType.GetProperty("Dedicated").SetValue(coop, session);
            Assert(!(bool)query.Invoke(scopes, new[] { V5Key(asm, "Item", item + 1) }),
                "holding a pot must not give scope for a different item");
            holder.SetValue(entry, actor + 1);
            Assert(!Owns(), "a live guest must never gain scope for another holder's item");
            holder.SetValue(entry, 0u);
            Assert(!Owns(), "a released pot without a deck or confirmed shore lease has no owner here");
            holder.SetValue(entry, actor);
            registry.Remove((int)item);
            Assert(!Owns(), "after the native projection disappears its old hand gives no authority");
            registry.Add((int)item, entry);
            Assert(Owns(), "the live projected hand must still pass before the ledger retires it");
            ledger.FieldType.GetMethod("MarkTombstone").Invoke(ledger.GetValue(session), new object[] { item, 4u });
            Assert(!Owns(), "a tombstone in this session's ledger must override its stale native hand");
        }
        finally { gameRoot.SetValue(null, oldRoot); }
    });
}
