using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private long _itemReportTicket = long.MinValue, _itemPartsTicket = long.MinValue;
        private List<byte[]> _itemParts;
        private int _nextItemPart;

        private void ResetItemTemplates()
        {
            _itemReportTicket = _itemPartsTicket = long.MinValue;
            _itemParts = null;
        }

        /// <summary>
        /// Once per join: tells the server the start values of items it does not know from the unmodified game,
        /// so that an operator can give them. One part per frame.
        /// </summary>
        private void TickItemTemplates()
        {
            if (!HasPublishedWorldSession || _itemReportTicket == JoinTicket) return;
            try
            {
                if (_itemParts == null || _itemPartsTicket != JoinTicket)
                {
                    if (PrefabsDirectory.instance == null || PrefabsDirectory.instance.directory == null) return;
                    _itemParts = ItemTemplateWire.Encode(ReadUnknownItems());
                    _itemPartsTicket = JoinTicket;
                    _nextItemPart = 0;
                }
                if (!SendWorkbenchEnvelope(new WorldAdminEnvelopeMsg { SubType = ItemTemplateWire.Subtype, Payload = _itemParts[_nextItemPart] })) return;
                if (++_nextItemPart < _itemParts.Count) return;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[ItemReport] Item list was not sent: " + ex.Message);
            }
            _itemReportTicket = JoinTicket;
            _itemParts = null;
        }

        private static List<ItemTemplate> ReadUnknownItems()
        {
            var rows = ItemTemplateReader.ReadAll();
            rows.RemoveAll(row => VanillaItemCatalog.Items.TryGetValue(row.Prefab, out var known) && known.SameAs(row));
            if (rows.Count > ItemTemplateWire.MaxRows)
            {
                Plugin.Logger?.LogWarning("[ItemReport] " + rows.Count + " mod items; only the first " + ItemTemplateWire.MaxRows + " are reported");
                rows.RemoveRange(ItemTemplateWire.MaxRows, rows.Count - ItemTemplateWire.MaxRows);
            }
            return rows;
        }
    }
}
