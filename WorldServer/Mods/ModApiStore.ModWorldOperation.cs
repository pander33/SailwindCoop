using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ModStateStore
    {
        internal sealed class WorldStateStage
        {
            // No callbacks are invoked while staging or applying WAL facts.
            internal ModStateWriteHookContext[] Hooks;
            internal byte[] Facts;
            internal Action<long, List<ModStateDeltaEntry>> Apply;
        }

        // The caller has already checked the authenticated mod identity and holds the WAL writer lock.
        internal bool StageWorldOperation(Guid actor, uint net, ActiveBubble bubble, uint mod, ushort schema,
            ModWorldOperationWire.Request q, uint[] created, out WorldStateStage result, out OperationReceiptMsg failure)
        {
            result = null; failure = null;
            var writes = new ModStateWriteOp[q.States.Length];
            var special = new HashSet<ModStateWriteOp>();
            for (int i = 0; i < writes.Length; ++i)
            {
                var state = q.States[i]; var source = state.Write;
                if (!state.CreatedIndex.HasValue) { writes[i] = source; continue; }
                var item = created[state.CreatedIndex.Value];
                var op = writes[i] = new ModStateWriteOp { Scope = ModStateScope.Item, EntityUInt = item,
                    KeyId = source.KeyId, Visibility = source.Visibility, WritePolicy = source.WritePolicy,
                    Value = source.Value, OpFlags = source.OpFlags };
                special.Add(op);
            }
            var msg = new ModStateWriteMsg { ClientRequestGuid = q.Id, ModId = mod,
                WriteMode = ModStateWriteMode.DurableWalTransaction, Ops = writes, BubbleEpoch = q.BubbleEpoch };
            if (!TryStageClientOpsLocked(actor, net, bubble, bubble != null && bubble.LeaderNetId == net,
                bubble?.BubbleEpoch ?? 0, msg, schema, true, special, out var prepared, out failure)) return false;
            var hooks = new ModStateWriteHookContext[prepared.Count];
            for (int i = 0; i < hooks.Length; ++i)
            {
                var p = prepared[i]; hooks[i] = new ModStateWriteHookContext { PlayerId = actor, ActorNetId = net, ModId = mod,
                    IsDurableWal = true, Scope = p.Key.Scope, KeyId = p.Key.KeyId, EntityGuid = p.Key.EntityGuid,
                    EntityUInt = p.Key.EntityUInt, EntitySceneKey = p.Key.EntitySceneKey, IsDelete = p.Delete, ValueBytes = p.Value.Length };
            }
            result = new WorldStateStage { Facts = EncodeWalFacts(mod, prepared), Hooks = hooks,
                Apply = (now, deltas) => ApplyPreparedOpsLocked(prepared, now, false, deltas) };
            return true;
        }

        // Decode the canonical entries completely before applying any of the world facts. No plugin code runs on replay.
        internal Action<long, List<ModStateDeltaEntry>> ReplayWorldOperationState(uint mod, ModWorldOperationWire.State[] requests, uint[] created, byte[] bytes)
        {
            int count=requests.Length;
            var list = new List<PreparedOp>(count);
            using (var stream = new MemoryStream(bytes, false))
            using (var r = new BinaryReader(stream))
            {
                if (r.ReadByte() != 1 || r.ReadUInt32() != mod || r.ReadUInt16() != count) throw new InvalidDataException("Invalid world mod-state facts.");
                for (int i = 0; i < count; ++i)
                {
                    var p = new PreparedOp { Key = new ModStateKey { ModId = mod, Scope = (ModStateScope)r.ReadByte(),
                        KeyId = r.ReadUInt16(), EntityGuid = new Guid(r.ReadBytes(16)), EntityUInt = r.ReadUInt32(), EntitySceneKey = r.ReadString() },
                        SchemaVersion = r.ReadUInt16(), Visibility = (ModVisibility)r.ReadByte(), WritePolicy = (ModWritePolicy)r.ReadByte(),
                        Persistent = r.ReadBoolean(), Delete = r.ReadBoolean(), NewRevision = r.ReadUInt32() };
                    int length = r.ReadInt32();
                    if ((byte)p.Key.Scope > (byte)ModStateScope.Scene || (byte)p.Visibility > (byte)ModVisibility.BubbleOnly ||
                        (byte)p.WritePolicy > (byte)ModWritePolicy.ScopeAuthorityOnly || !p.Persistent || p.NewRevision == 0 ||
                        length < 0 || length > ModStateWriteOp.MaxValueBytes || length > stream.Length - stream.Position ||
                        p.Delete && length != 0) throw new InvalidDataException("Invalid durable mod-state entry.");
                    p.Value = r.ReadBytes(length);
                    var link=requests[i]; var source=link.Write;
                    uint entity=link.CreatedIndex.HasValue?created[link.CreatedIndex.Value]:source.EntityUInt;
                    var expectedKey=CanonicalizeKey(mod,source.Scope,source.KeyId,source.EntityGuid,entity,source.EntitySceneKey,out var keyError);
                    if(!string.IsNullOrEmpty(keyError) || !p.Key.Equals(expectedKey) || p.SchemaVersion==0 ||
                        p.Delete!=((source.OpFlags&ModStateOpFlags.Delete)!=0) || !p.Value.SequenceEqual(source.Value) ||
                        link.CreatedIndex.HasValue && (p.Visibility!=ModVisibility.Public || p.WritePolicy!=ModWritePolicy.ScopeAuthorityOnly))
                        throw new InvalidDataException("Mod operation state does not match the recorded intent.");
                    list.Add(p);
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("Trailing world mod-state facts.");
            }
            return (now, deltas) => ApplyPreparedOpsLocked(list, now, false, deltas);
        }
    }
}
