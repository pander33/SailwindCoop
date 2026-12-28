using System;
using System.Collections.Generic;
using System.Linq;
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

        /// <summary>Every item some playing client reported, with the reason it cannot be given. The reason is empty when all of them have the same one.</summary>
        internal List<KeyValuePair<ItemTemplate, string>> SharedModItems()
        {
            var result = new List<KeyValuePair<ItemTemplate, string>>();
            var players = _sessionsByNetId.Values.Where(s => s.Stage == PeerJoinStage.Playing)
                .OrderBy(s => s.PlayerName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.NetId).ToArray();
            var waiting = players.FirstOrDefault(s => s.ItemTemplates == null);
            foreach (var group in players.Where(s => s.ItemTemplates != null).SelectMany(s => s.ItemTemplates.Values)
                .GroupBy(item => item.Prefab).OrderBy(g => g.Key))
            {
                var item = group.First();
                // Clients leave out what they have exactly as in the unmodified game.
                bool vanilla = VanillaItemCatalog.Items.ContainsKey(item.Prefab);
                var missing = vanilla ? null : players.FirstOrDefault(s => s.ItemTemplates?.ContainsKey(item.Prefab) == false);
                bool same = group.All(item.SameAs) && (!vanilla || group.Count() == players.Length);
                result.Add(new KeyValuePair<ItemTemplate, string>(item,
                    waiting != null ? "Waiting for " + waiting.PlayerName + "'s item list." :
                    missing != null ? missing.PlayerName + " does not have this item." :
                    !same ? "Players have different versions of this item." :
                    item.SavedId != item.Prefab ? "Saved identity differs from the directory slot." :
                    item.HasExtras ? "Start state is not known." : ""));
            }
            return result;
        }
    }
}
