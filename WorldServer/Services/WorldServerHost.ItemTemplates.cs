using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        /// <summary>
        /// One part of a client's item list. The list counts only when every part has arrived in order;
        /// anything else drops it until the client starts again with part 0.
        /// </summary>
        internal void HandleItemTemplates(WorldClientSession session, WorldAdminEnvelopeMsg message)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing) return;
            lock (WalTx.SyncRoot)
            {
                bool valid = ItemTemplateWire.TryRead(message.Payload, out int part, out int parts, out var rows);
                var pending = valid && part == 0 ? new Dictionary<int, ItemTemplate>() : session.PendingItemTemplates;
                session.ItemTemplates = session.PendingItemTemplates = null;
                if (!valid || pending == null || part != 0 && (part != session.NextItemTemplatePart || parts != session.ItemTemplateParts)) return;
                foreach (var row in rows)
                {
                    if (pending.ContainsKey(row.Prefab)) return;
                    row.Name = AdminObservationWire.BoundName(row.Name);
                    row.Component = AdminObservationWire.BoundName(row.Component);
                    pending.Add(row.Prefab, row);
                }
                if (part == parts - 1) { session.ItemTemplates = pending; return; }
                session.PendingItemTemplates = pending;
                session.NextItemTemplatePart = part + 1;
                session.ItemTemplateParts = parts;
            }
        }
    }
}
