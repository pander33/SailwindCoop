using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ModStateStore
    {
        // Common admission for the two private mod-operation adapters. This consumes
        // current registry facts only; it cannot bind a route or admit a player.
        private bool TryGetAtomicModRoute(WalTransactionService tx, IAtomicDomainReducer domain, SessionRegistry sessions,
            WorldClientSession peer, uint mod, string owner, ushort schema, out Guid route)
        {
            route = Guid.Empty;
            if (tx == null || !ReferenceEquals(_walTx, tx) || tx.AtomicIntents?.IsRegistered(domain) != true ||
                sessions == null || peer == null || peer.Stage != PeerJoinStage.Playing || !peer.ScopedGrantSent || peer.NetId < 2 ||
                !sessions.TryGetBySessionId(peer.SessionId, out var current) || !ReferenceEquals(current, peer) ||
                !sessions.TryGetByNetId(peer.NetId, out current) || !ReferenceEquals(current, peer) ||
                !sessions.TryGetByPlayerId(peer.PlayerId, out current) || !ReferenceEquals(current, peer) ||
                peer.ScopedJoin.Session != peer.SessionId || peer.ScopedJoin.Subscription != peer.SubscriptionId ||
                peer.ScopedJoin.WorldEpoch != tx.Database.WorldEpoch) return false;
            int registrations = 0, effective = 0;
            foreach (var registration in peer.ModApis ?? Array.Empty<ModRegistrationRecord>())
            {
                if (registration == null || registration.ModId != mod) continue;
                if (!string.Equals(registration.ModGuid, owner, StringComparison.OrdinalIgnoreCase) || registration.SchemaVersion != schema) return false;
                registrations++;
            }
            foreach (var negotiated in peer.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>())
            {
                if (negotiated == null || negotiated.ModId != mod) continue;
                if (negotiated.SchemaVersion != schema || (negotiated.NegotiatedFlags & 1u) == 0) return false;
                effective++;
            }
            if (registrations != 1 || effective != 1) return false;
            route = peer.CurrentAtomicIntentRoute();
            return route != Guid.Empty;
        }

        private static ModStateKey CounterKey(uint mod, Guid actor, ushort key) => new ModStateKey
            { ModId = mod, Scope = ModStateScope.Player, KeyId = key, EntityGuid = actor, EntitySceneKey = "" };

        // For the registered reducer only, with the shared WAL writer lock held. Cannot create,
        // enlarge, delete or change visibility/ownership/policy on any row.
        private bool TryReadModCounter(uint mod, ushort schema, Guid actor, ushort key, out uint value, out uint revision, out uint highWater)
        {
            value = revision = highWater = 0;
            if (!System.Threading.Monitor.IsEntered(SyncRoot) || actor == Guid.Empty || schema == 0 ||
                !_entries.TryGetValue(CounterKey(mod, actor, key), out var e) || e.Deleted || !e.Persistent ||
                e.Visibility != ModVisibility.OwnerOnly || e.WritePolicy != ModWritePolicy.ServerPluginOnly ||
                e.SchemaVersion != schema || e.Revision == 0 || e.Value == null || e.Value.Length != 4 ||
                !_highWaterRevisionByMod.TryGetValue(mod, out highWater) || highWater < e.Revision) return false;
            value = AtomicModCounterContract.ReadUInt(e.Value, 0); revision = e.Revision; return true;
        }

        private PreparedOp StageExistingModCounter(uint mod, ushort schema, Guid actor, ushort key,
            uint prior, uint priorRevision, uint after, uint afterRevision)
        {
            if (!TryReadModCounter(mod, schema, actor, key, out uint found, out uint revision, out uint highWater) ||
                found != prior || revision != priorRevision || afterRevision <= highWater) throw AtomicIntentCodec.Bad();
            return new PreparedOp
            {
                Key = CounterKey(mod, actor, key), SchemaVersion = schema,
                Visibility = ModVisibility.OwnerOnly, WritePolicy = ModWritePolicy.ServerPluginOnly,
                Persistent = true, Value = new[] { unchecked((byte)after), unchecked((byte)(after >> 8)),
                    unchecked((byte)(after >> 16)), unchecked((byte)(after >> 24)) },
                NewRevision = afterRevision,
            };
        }

        private void ApplyModCounter(uint mod, ushort schema, Guid actor, ushort key, byte[] result, int offset, long utc)
        {
            if (!TryReadModCounter(mod, schema, actor, key, out _, out _, out var hw) ||
                result == null || result.Length != 16 || offset != 0 && offset != 8 ||
                AtomicModCounterContract.ReadUInt(result, offset + 4) <= hw) throw AtomicIntentCodec.Bad();
            byte[] value = new byte[4];
            Buffer.BlockCopy(result, offset, value, 0, 4);
            ApplyExactRevisionLocked(CounterKey(mod, actor, key), schema, ModVisibility.OwnerOnly,
                ModWritePolicy.ServerPluginOnly, true, false, true, value, utc, AtomicModCounterContract.ReadUInt(result, offset + 4));
        }
    }
}
