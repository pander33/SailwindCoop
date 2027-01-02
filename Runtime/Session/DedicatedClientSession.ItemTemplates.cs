using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private readonly HashSet<int> _offeredSlots = new HashSet<int>(), _lateSlots = new HashSet<int>();
        private long _nextDirectoryCheck;
        private ClientPrefabGroup[] _offeredInventory;
        private HelloExtAckMsg _waitingForDirectory;
        private long _directoryDeadline;

        private void RememberPrefabInventory(ClientPrefabGroup[] groups)
        {
            _offeredSlots.Clear();
            _offeredInventory = groups;
            _lateSlots.Clear();
            _nextDirectoryCheck = 0;
            foreach (var group in groups)
                foreach (int id in group.PrefabIndices) _offeredSlots.Add(id);
        }

        internal bool CanPublishPrefab(int id) => VanillaItemCatalog.Items.ContainsKey(id) || _offeredSlots.Contains(id);

        private void CheckLatePrefabs()
        {
            if (!HasPublishedWorldSession || _clock == null || _clock.LocalTick < _nextDirectoryCheck) return;
            _nextDirectoryCheck = _clock.LocalTick + 3000;
            var slots = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (slots == null) return;
            for (int i = 1; i < slots.Length && i <= ushort.MaxValue; i++)
            {
                if (ReferenceEquals(slots[i], null) || CanPublishPrefab(i) || _lateSlots.Contains(i) ||
                    slots[i] == null || slots[i].GetComponent<ShipItem>() == null) continue;
                var saved = slots[i].GetComponent<SaveablePrefab>();
                if (saved == null || PrefabInventoryBuilder.IsCanonicalAlias(slots, i, saved.prefabIndex)) continue;
                foreach (var group in ClientPrefabScanner.Scan())
                    foreach (int id in group.PrefabIndices)
                        if (!CanPublishPrefab(id) && _lateSlots.Add(id))
                            Plugin.Logger?.LogWarning("[Prefabs] Blocked late item #" + id + " (" + group.OwnerGuid + "). Reconnect to check item mods.");
                break;
            }
        }

        private long _itemReportTicket = long.MinValue, _itemPartsTicket = long.MinValue;
        private List<byte[]> _itemParts;
        private int _nextItemPart;

        private void ResetItemTemplates()
        {
            _waitingForDirectory = null;
            _offeredInventory = null;
            _offeredSlots.Clear();
            _lateSlots.Clear();
            _itemReportTicket = _itemPartsTicket = long.MinValue;
            _itemParts = null;
        }

        /// <summary>
        /// Once per join: tells the server the start values of items it does not know from the unmodified game,
        /// so that an operator can give them. One part per frame.
        /// </summary>
        private void TickItemTemplates()
        {
            if (_waitingForDirectory != null)
            {
                var ack = _waitingForDirectory;
                if (!ClientPrefabScanner.Ready && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < _directoryDeadline) return;
                _waitingForDirectory = null;
                if (State != DedicatedClientState.Handshaking) return;
                if (!ClientPrefabScanner.Ready)
                    EndLink("item-inventory", "The item directory did not finish loading. Retry after loading.");
                else HandleHelloExtAck(ack);
                return;
            }
            try { CheckLatePrefabs(); }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Prefabs] " + ex.Message); }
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
