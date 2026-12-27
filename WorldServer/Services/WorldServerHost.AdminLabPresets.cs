using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        partial void RegisterAdminLabPresets(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminLabPresets.Action, QueryAdminLabPresets, AdminWorkbenchRole.Tester, labOnly: true);
        }

        private AdminWorkbenchReply QueryAdminLabPresets(WorldClientSession actor, AdminWorkbenchRequest request)
        {
            if (request.Payload != null && request.Payload.Length != 0)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "No preset query parameters expected.");
            lock (WalTx.SyncRoot)
            {
                // Only exact, currently admitted catalog identities. Selection has no effects;
                // catalog.spawn will re-check every qualification, pose, and occupied position.
                var catalog = CurrentAdminSpawnCatalog(actor);
                var rows = new List<AdminSpawnCatalogEntry>(2);
                foreach (string key in new[] { AdminLabPresets.Oakum, AdminLabPresets.Charts })
                {
                    var entry = AdminLabPresets.Find(catalog, key);
                    if (entry != null) rows.Add(entry);
                }
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok, "Qualified LAB item setups.",
                    AdminSpawnWire.EncodeListReply(rows.Count, rows.ToArray()));
            }
        }
    }
}
