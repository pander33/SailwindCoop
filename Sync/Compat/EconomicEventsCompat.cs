using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class EconomicEventsCompat
    {
        internal const string Guid = "com.raddude.economicevents";
        internal static bool Ready { get; private set; }
        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static PropertyInfo _scheduler, _portsWithEvents, _allPorts, _eventsById;
        private static PropertyInfo _port, _event, _start, _end, _eventsUi, _loggedEvents;
        private static Dictionary<int, EconomicEventEntry> _host = new Dictionary<int, EconomicEventEntry>();
        private static readonly Dictionary<int, EconomicEventEntry> Received = new Dictionary<int, EconomicEventEntry>();
        private static readonly Dictionary<int, EconomicEventEntry> Original = new Dictionary<int, EconomicEventEntry>();
        private static object _originalScheduler, _originalUi;
        private static IList _originalList, _originalLog;
        private static uint _hostRevision, _receivedRevision, _appliedRevision;
        private static bool _dirty = true, _requested;

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            Assembly assembly = info.Instance.GetType().Assembly;
            Type scheduler = assembly.GetType("EconomicEvents.EventScheduler", true);
            Type port = assembly.GetType("EconomicEvents.EventPort", true);
            Type region = assembly.GetType("EconomicEvents.EventRegion", true);
            Type economicEvent = assembly.GetType("EconomicEvents.Event", true);
            Type ui = assembly.GetType("EconomicEvents.UI.EventsUI") ?? assembly.GetType("EconomicEvents.EventsUI", true);
            _scheduler = AccessTools.Property(scheduler, "Instance");
            _portsWithEvents = AccessTools.Property(scheduler, "PortsWithEvents");
            _allPorts = AccessTools.Property(region, "AllPorts");
            _eventsById = AccessTools.Property(economicEvent, "EventsById");
            _port = AccessTools.Property(port, "Index");
            _event = AccessTools.Property(port, "AssignedEvent");
            _start = AccessTools.Property(port, "DayEventStarts");
            _end = AccessTools.Property(port, "DayEventEnds");
            _eventsUi = AccessTools.Property(ui, "Instance");
            _loggedEvents = AccessTools.Property(ui, "LoggedEventPorts");
            var update = AccessTools.DeclaredMethod(scheduler, "UpdateEvents", Type.EmptyTypes);
            var save = AccessTools.DeclaredMethod(scheduler, "SaveEventsScheduler", Type.EmptyTypes);
            var load = AccessTools.DeclaredMethod(scheduler, "LoadEventsScheduler", Type.EmptyTypes);
            var loadUi = AccessTools.DeclaredMethod(ui, "LoadEventsUI", Type.EmptyTypes);
            if (_scheduler == null || _portsWithEvents?.GetSetMethod(true) == null || _allPorts == null ||
                _eventsById == null || _port == null || _event == null || _start == null || _end == null ||
                _eventsUi == null || _loggedEvents?.GetSetMethod(true) == null ||
                update == null || save == null || load == null || loadUi == null)
                throw new MissingMemberException("Economic Events scheduler bindings");
            harmony.Patch(update, prefix: Hook(nameof(BeforeUpdate)), postfix: Hook(nameof(AfterUpdate)));
            harmony.Patch(save, prefix: Hook(nameof(BeforeSave)));
            harmony.Patch(load, prefix: Hook(nameof(BeforeLoad)), postfix: Hook(nameof(AfterUpdate)));
            harmony.Patch(loadUi, prefix: Hook(nameof(BeforeLoad)));
            Ready = true;
            Plugin.Logger.LogInfo("[Economic Events] host scheduler sync enabled");
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(EconomicEventsCompat), name);
        private static bool IsFollower => SessionGateway.IsP2PClientOrDedicated(Net) && !SessionGateway.IsEconomyAuthority(Net);
        private static bool BeforeUpdate() => !Ready || !IsFollower || _appliedRevision == 0;
        private static bool BeforeSave() => !Ready || !IsFollower || _appliedRevision == 0;
        private static void BeforeLoad()
        {
            if (Ready && IsFollower)
                PatchGuard.Run(RestoreOriginal, Report);
        }
        private static void AfterUpdate() => _dirty = true;
        private static void Report(Exception error) => Plugin.Logger.LogWarning("[EconomicEvents] " + error.Message);

        internal static void Tick()
        {
            if (!Ready || !SessionGateway.IsConnected(Net) || !GameState.playing || GameState.currentlyLoading) return;
            PatchGuard.Run(() =>
            {
                if (SessionGateway.IsEconomyAuthority(Net))
                {
                    if (_appliedRevision != _receivedRevision)
                    {
                        ApplyReceived();
                        if (_appliedRevision != _receivedRevision) return;
                    }
                    if (_dirty) CaptureAndSend();
                }
                else if (SessionGateway.IsP2PClientOrDedicated(Net) && _appliedRevision != _receivedRevision)
                {
                    ApplyReceived();
                }
            }, Report);
        }

        private static EconomicEventEntry Read(object port) => new EconomicEventEntry
        {
            Port = (int)_port.GetValue(port), Event = (int)_event.GetValue(port),
            StartDay = (int)_start.GetValue(port), EndDay = (int)_end.GetValue(port),
        };

        private static void Apply(object port, EconomicEventEntry entry)
        {
            _event.SetValue(port, entry.Event);
            _start.SetValue(port, entry.StartDay);
            _end.SetValue(port, entry.EndDay);
        }

        private static void CaptureAndSend()
        {
            if (!(_scheduler.GetValue(null) is object scheduler) ||
                !(_portsWithEvents.GetValue(scheduler) is IList ports)) return;
            var current = new Dictionary<int, EconomicEventEntry>();
            foreach (object port in ports)
            {
                var entry = Read(port);
                if (entry.Event >= 0) current[entry.Port] = entry;
            }
            var changed = new List<EconomicEventEntry>();
            foreach (var entry in current.Values)
                if (!_host.TryGetValue(entry.Port, out var previous) || !entry.Equals(previous))
                    changed.Add(entry);
            foreach (var port in _host.Keys)
                if (!current.ContainsKey(port)) changed.Add(Removed(port));
            _dirty = false;
            if (_hostRevision != 0 && changed.Count == 0) return;
            uint previousRevision = _hostRevision++;
            _host = current;
            SessionGateway.SendMod(Net, new EconomicEventsStateMsg
            {
                Revision = _hostRevision, BaseRevision = previousRevision, Full = previousRevision == 0,
                Entries = changed.OrderBy(entry => entry.Port).ToArray(),
            }, ModFeatures.EconomicEvents, DeliveryMethod.ReliableOrdered);
        }

        internal static void ResyncTo(NetPeer peer)
        {
            if (!Ready || !SessionGateway.IsP2PHost(Net) || !SessionGateway.HasPeerModFeature(Net, peer, ModFeatures.EconomicEvents)) return;
            PatchGuard.Run(() =>
            {
                if (_dirty) CaptureAndSend();
                if (_hostRevision == 0) return;
                peer.Send(new EconomicEventsStateMsg
                {
                    Revision = _hostRevision, Full = true,
                    Entries = _host.Values.OrderBy(entry => entry.Port).ToArray(),
                }, DeliveryMethod.ReliableOrdered);
            }, Report);
        }

        internal static void OnAuthorityChanged(bool isAuthority = false)
        {
            _requested = false;
            if (isAuthority)
            {
                _hostRevision = _receivedRevision;
                _host = new Dictionary<int, EconomicEventEntry>(Received);
                if (_appliedRevision != _receivedRevision)
                    PatchGuard.Run(ApplyReceived, Report);
                _dirty = true;
            }
            else
            {
                _dirty = false;
            }
        }

        internal static void OnRemote(EconomicEventsStateMsg message, NetPeer peer)
        {
            if (!Ready || (!SessionGateway.IsDedicatedCatchingUp && SessionGateway.IsEconomyAuthority(Net)) ||
                !SessionGateway.CanReceiveClientModState(Net) || !SessionGateway.IsFromServerOrHost(Net, peer) ||
                message.Revision < _receivedRevision || !SessionGateway.HasRemoteModFeature(Net, ModFeatures.EconomicEvents)) return;
            if (message.Full)
            {
                Received.Clear();
                _requested = false;
                if (_appliedRevision == message.Revision)
                    _appliedRevision = 0;
            }
            else if (message.Revision == _receivedRevision) return;
            else if (_receivedRevision == 0 || message.BaseRevision != _receivedRevision)
            {
                if (!_requested)
                {
                    _requested = true;
                    SessionGateway.Send(Net, new ResyncRequestMsg { Domain = ResyncDomain.World }, DeliveryMethod.ReliableOrdered);
                }
                return;
            }
            foreach (var entry in message.Entries)
                if (entry.Event < 0) Received.Remove(entry.Port);
                else Received[entry.Port] = entry;
            _receivedRevision = message.Revision;
        }

        private static void ApplyReceived()
        {
            var scheduler = _scheduler.GetValue(null);
            if (scheduler == null || !(_portsWithEvents.GetValue(scheduler) is IList list) ||
                !(_eventsById.GetValue(null) is IDictionary definitions) || !(_allPorts.GetValue(null) is IEnumerable all)) return;
            var canonical = new Dictionary<int, object>();
            foreach (var port in all) canonical[(int)_port.GetValue(port)] = port;
            foreach (var entry in Received.Values)
                if (!canonical.ContainsKey(entry.Port) || !definitions.Contains(entry.Event)) return;
            if (!ReferenceEquals(_originalScheduler, scheduler))
            {
                RestoreOriginal();
                _originalScheduler = scheduler;
                _originalList = list;
                foreach (var pair in canonical) Original[pair.Key] = Read(pair.Value);
            }
            var ui = _eventsUi.GetValue(null);
            var currentLog = ui == null ? null : _loggedEvents.GetValue(ui) as IList;
            if (!ReferenceEquals(ui, _originalUi))
            {
                RestoreLog();
                _originalUi = ui;
                _originalLog = currentLog;
            }
            // The mod replaces this list whenever the player hears news. Its entries can be
            // the same objects as the port catalogue, so compare before changing their fields.
            IList nextLog = null;
            if (currentLog != null)
            {
                nextLog = (IList)Activator.CreateInstance(currentLog.GetType());
                foreach (var item in currentLog)
                {
                    var logged = Read(item);
                    if (Received.TryGetValue(logged.Port, out var active) && active.Equals(logged))
                        nextLog.Add(canonical[logged.Port]);
                }
            }
            var replacement = (IList)Activator.CreateInstance(list.GetType());
            foreach (var pair in canonical)
            {
                bool active = Received.TryGetValue(pair.Key, out var entry);
                Apply(pair.Value, active ? entry : Removed(pair.Key));
                if (active) replacement.Add(pair.Value);
            }
            _portsWithEvents.SetValue(scheduler, replacement);
            if (nextLog != null) _loggedEvents.SetValue(ui, nextLog);
            _appliedRevision = _receivedRevision;
        }

        private static EconomicEventEntry Removed(int port) =>
            new EconomicEventEntry { Port = port, Event = -1, StartDay = -1, EndDay = -1 };

        private static void RestoreOriginal()
        {
            if (_originalScheduler is UnityEngine.Object live && live != null)
            {
                if (_allPorts.GetValue(null) is IEnumerable ports)
                    foreach (var port in ports)
                        if (Original.TryGetValue((int)_port.GetValue(port), out var entry)) Apply(port, entry);
                _portsWithEvents.SetValue(_originalScheduler, _originalList);
            }
            RestoreLog();
            _originalScheduler = null;
            _originalList = null;
            Original.Clear();
            _appliedRevision = 0;
        }

        private static void RestoreLog()
        {
            if (_originalUi is UnityEngine.Object live && live != null && _originalLog != null)
                _loggedEvents.SetValue(_originalUi, _originalLog);
            _originalUi = null;
            _originalLog = null;
        }

        internal static void Reset()
        {
            PatchGuard.Run(RestoreOriginal, Report);
            _host.Clear();
            Received.Clear();
            _hostRevision = _receivedRevision = _appliedRevision = 0;
            _dirty = true;
            _requested = false;
        }
    }
}
