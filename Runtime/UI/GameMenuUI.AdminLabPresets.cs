using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private Guid _labPresetQuery;
        private float _labPresetUntil;
        private string _labPresetMessage;
        private bool _labPresetLoaded;
        private AdminSpawnCatalogEntry[] _labPresetRows = Array.Empty<AdminSpawnCatalogEntry>();
        private int _labPresetPage;
        // Passed synchronously through OpenAdminLeaf, then consumed by BeginAdminSpawn.
        private AdminSpawnCatalogEntry _nextLabSpawnPreset;
        private bool _activeLabSpawnPreset;

        partial void RegisterAdminLabPresetPages(List<AdminPage> pages) =>
            pages.Add(new AdminPage("LAB test setups", AdminLabPresets.Action, BuildAdminLabPresets,
                ResetAdminLabPresets, QueryAdminLabPresets, BackAdminLabPresets));

        private void ResetAdminLabPresets()
        {
            _labPresetQuery = Guid.Empty;
            _labPresetLoaded = false;
            _labPresetRows = Array.Empty<AdminSpawnCatalogEntry>();
            _labPresetMessage = "";
            _labPresetPage = 0; _labPresetGuide = 0;
        }

        private void QueryAdminLabPresets()
        {
            var client = _coop.Dedicated?.AdminWorkbench;
            if (client?.Grant?.IsLab != true || !client.HasAction(AdminLabPresets.Action) || _labPresetQuery != Guid.Empty) return;
            _labPresetRows = Array.Empty<AdminSpawnCatalogEntry>();
            _labPresetLoaded = false;
            var req = new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), Phase = AdminWorkbenchPhase.Query,
                ActionId = AdminLabPresets.Action };
            if (client.Send(req))
            {
                _labPresetQuery = req.RequestId;
                _labPresetUntil = Time.unscaledTime + 12f;
                _labPresetMessage = "Checking available item setups...";
            }
            else _labPresetMessage = "Could not query item setups.";
        }

        private void PollAdminLabPresets()
        {
            if (_labPresetQuery == Guid.Empty) return;
            var client = _coop.Dedicated?.AdminWorkbench;
            if (client != null && client.TryTake(_labPresetQuery, out var reply))
            {
                _labPresetQuery = Guid.Empty;
                if (reply.ActionId == AdminLabPresets.Action && reply.Code == AdminWorkbenchCode.Ok &&
                    reply.RunId == client.Grant?.RunId && AdminSpawnWire.TryReadListReply(reply.Payload, out int total, out var rows) &&
                    total == rows.Length && total <= 2 && rows.All(r => AdminLabPresets.Find(rows, r.Key) != null))
                {
                    _labPresetRows = rows;
                    _labPresetLoaded = true;
                    _labPresetMessage = "Stand on clear shore for item setups.";
                }
                else _labPresetMessage = "Item setup qualification unavailable.";
            }
            else if (Time.unscaledTime >= _labPresetUntil)
            {
                _labPresetQuery = Guid.Empty;
                _labPresetMessage = "Qualification timed out. Refresh.";
            }
        }

        private void OpenLabPresetTool(string action)
        {
            if (!CheckAdminScope() || _coop.Dedicated.AdminWorkbench.Grant?.IsLab != true) return;
            var page = AdminPages.FirstOrDefault(p => p.RequiredActionId == action);
            if (page != null) OpenAdminLeaf(page);
        }

        private void OpenLabItemPreset(string key)
        {
            var row = AdminLabPresets.Find(_labPresetRows, key);
            if (!_labPresetLoaded || row == null || !_coop.Dedicated.AdminWorkbench.HasAction(AdminSpawnWire.Spawn)) return;
            _nextLabSpawnPreset = row;
            try { OpenLabPresetTool(AdminSpawnWire.List); }
            finally { _nextLabSpawnPreset = null; }
        }

        private string BuildAdminLabPresets(List<Entry> rows, out Entry primary)
        {
            primary = default;
            if (_coop.Dedicated.AdminWorkbench.Grant?.IsLab != true) return "Certified LAB only.";
            PollAdminLabPresets();
            var entries = new List<Entry>();
            foreach (string key in new[] { AdminLabPresets.Oakum, AdminLabPresets.Charts })
            {
                string selected = key;
                bool available = _labPresetLoaded && AdminLabPresets.Find(_labPresetRows, key) != null;
                string label = key == AdminLabPresets.Oakum ? "3 public oakum on shore" : "3 public chart #115 on shore";
                entries.Add(AdminEntry(label + (available ? "" : " (unavailable)"), AdminSpawnWire.Spawn,
                    () => OpenLabItemPreset(selected), available));
            }
            entries.Add(AdminEntry("Two boats / test crew...", "vessels.spawn", () => ShowLabPresetGuide(1)));
            string weatherPage = AdminLabPresets.WeatherGuidePage(_coop.Dedicated.AdminWorkbench.HasAction);
            if (weatherPage != null)
            {
                bool verified = weatherPage == AdminWeatherWire.Read;
                entries.Add(AdminEntry(verified ? "Verified weather test..." : "Legacy storm test (unverified)...",
                    verified ? AdminWeatherWire.VerifiedStorm : "env.storm", () => ShowLabPresetGuide(2)));
            }
            else entries.Add(new Entry("Weather test unavailable", null, false));
            entries.Add(AdminEntry("Second player / late join...", "players.list", () => ShowLabPresetGuide(3)));
            entries.Add(AdminEntry("Fresh LAB / reset instructions", AdminLabPresets.Action, () => ShowLabPresetGuide(4)));
            entries.Add(AdminEntry("Refresh item qualification", AdminLabPresets.Action, () => { QueryAdminLabPresets(); Refresh(); }, _labPresetQuery == Guid.Empty));
            if (_labPresetGuide != 0) return BuildLabPresetGuide(rows, out primary);
            PaginateEntries(entries, rows, ref _labPresetPage, delta => { _labPresetPage += delta; Refresh(); });
            return _labPresetMessage + "\nEvery setup uses the normal preview and confirmation.";
        }

        private int _labPresetGuide;
        private void ShowLabPresetGuide(int guide) { _labPresetGuide = guide; Refresh(); }
        private bool BackAdminLabPresets()
        {
            if (_labPresetGuide == 0) return false;
            _labPresetGuide = 0; Refresh(); return true;
        }
        private string BuildLabPresetGuide(List<Entry> rows, out Entry primary)
        {
            primary = default;
            rows.Add(new Entry("Back to test setups", () => { _labPresetGuide = 0; Refresh(); }));
            switch (_labPresetGuide)
            {
                case 1:
                    primary = AdminEntry("Open players & vessels", "vessels.spawn", () => OpenLabPresetTool("players.list"));
                    return "Two actual test clients with crews.\nSelect a player, surveyed port and native hull.\nConfirm one vessel per crew at clear berths.\nVerify each client can steer its own vessel.";
                case 2:
                {
                    string page = AdminLabPresets.WeatherGuidePage(_coop.Dedicated.AdminWorkbench.HasAction);
                    if (page == AdminWeatherWire.Read)
                    {
                        primary = AdminEntry("Open Weather", AdminWeatherWire.VerifiedStorm, () => OpenLabPresetTool(AdminWeatherWire.Read));
                        return "Connect a qualified vanilla simulation leader.\nRead weather, then request the verified LAB storm.\nCheck its original receipt and both client views.";
                    }
                    if (page == "env.status")
                    {
                        primary = AdminEntry("Open legacy world conditions", "env.storm", () => OpenLabPresetTool("env.status"));
                        return "Legacy server: no qualified storm acknowledgement.\nRequest only in this LAB. Inspect the visual effect.\nA server receipt does not prove client weather.";
                    }
                    return "No storm test action is available in this LAB.";
                }
                case 3:
                    primary = AdminEntry("Open players & vessels", "players.list", () => OpenLabPresetTool("players.list"));
                    return "Spawn a shore setup, then connect a test guest.\nExpect the committed items on both screens.\nFor separate bubbles, sail over 3 km apart.\nCheck separate simulation, then regroup.";
                case 4:
                    return "Stop this standalone LAB normally.\nRun the same --admin-lab launch command again.\nJoin the fresh disposable world on its test port.\nOld LABs cannot reopen. No LIVE/Solo changes.";
                default:
                    return "Setup unavailable.";
            }
        }
    }
}
