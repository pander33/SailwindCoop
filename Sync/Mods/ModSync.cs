using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LiteNetLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>What the co-op menu shows about mods. Built once per GUI layout pass.</summary>
    public struct ModSyncView
    {
        public string Text;
        public string ScrollText;
        public bool HasDedicatedLocalMods;
        /// <summary>The join is waiting for the player's answer: show the decision buttons.</summary>
        public bool Deciding;
        public bool CanJoinAnyway;
#if !THUNDERSTORE
        public bool CanDownload;
        public string DownloadLabel;
#endif
    }

    /// <summary>
    /// Mod sharing between host and guests. The step sits between the handshake and the world
    /// transfer: the host sends the list of its shared mods and starts streaming the save only after
    /// the client answers. A client with the same mods answers by itself; one that lacks some is asked
    /// in the co-op menu and may download them, which ends the session — the loader reads plugins
    /// once at start-up, so the new mods need a game restart.
    ///
    /// <para>Downloaded DLLs run with the player's full rights, so nothing is installed without an
    /// explicit click, and updates replace differing mods in place only when their folder or file holds
    /// no unrelated or excluded plugins. Only adapters that change both sides' shared simulation
    /// require the matching packages. Other differences can be accepted by the guest.</para>
    ///
    /// <para>The file transfer lives in <c>ModSync.Download.cs</c> and is not part of the Thunderstore
    /// edition: every call into it here sits under <c>#if !THUNDERSTORE</c>, and that edition only
    /// compares the lists and tells the player what is missing.</para>
    /// </summary>
    public sealed partial class ModSync
    {
#if !THUNDERSTORE
        private enum Phase { Idle, Deciding, Downloading, Failed, RestartRequired }
#else
        private enum Phase { Idle, Deciding }
#endif

        private static readonly string[] BuiltInExcludes =
        {
            Plugin.Guid,
            "com.sailwind.coop.devconsole",
            HelmVRCompat.Guid,
            "com.skeptic043.sailwind.dropsafety",
            "com.skeptic043.sailwind.easysweeper",
            "skeptic043.sailwind.receiptalert",
            VoyageRecorderCompat.Guid,
            NewBeginningsCompat.Guid,
        };

        // Only explicitly constructed Classic sessions own this adapter.
        private readonly CoopNet _classicNet;

        /// <summary>Host: the client answered — start its world transfer.</summary>
        public Action<NetPeer, uint> HostProceed;
        /// <summary>Client: leave the session (the argument is the log reason).</summary>
        public Action<string> ClientLeave;
        /// <summary>Client: a decision is waiting in the co-op menu.</summary>
        public Action NeedsAttention;

        // Host.
        private ModEntry[] _hostMods = new ModEntry[0];
        private ModSetting[] _hostSettings = new ModSetting[0];
        private ModSetting[] _remoteSettings = new ModSetting[0];
        private readonly HashSet<uint> _awaiting = new HashSet<uint>();
        private string _hostSimulationProblem;
        private bool _requiresClassicEconomy, _validatedClassicEconomy;
        /// <summary>Dedicated: SHA-256 combined pin of the server's active catalog overrides (empty if none).</summary>
        public string RemoteCatalogOverridesPin { get; private set; } = "";

        // Client.
        private Phase _phase;
#if !THUNDERSTORE
        private bool _downloadAllowed;
        private string _installedNames = "";
#endif
        private bool _dedicatedClientActive;
        private string _dedicatedHostLabel = "";
        private Func<bool> _dedicatedIsConnected;
        private Action<ModSyncResultMsg> _dedicatedSendResult;
#if !THUNDERSTORE
        private Action<ModFileRequestMsg> _dedicatedSendFileRequest;
#endif
        private List<ModDiff> _diffs = new List<ModDiff>();
        private List<ModSettingDiff> _settingDiffs = new List<ModSettingDiff>();
        private List<string> _localOnly = new List<string>();
        private readonly DedicatedLocalModNotice _dedicatedLocalMods = new DedicatedLocalModNotice();

        internal bool HasDedicatedLocalModToast => _dedicatedLocalMods.HasPendingToast;
        internal string TakeDedicatedLocalModToast(bool ready, string menu) => _dedicatedLocalMods.TakeToast(ready, menu);
        private string _message = "";
        private string _clientSimulationProblem;
        private bool _simulationChecked;

        /// <summary>Client: true when the mod check finished with identical non-excluded mod assemblies on host and guest.</summary>
        internal bool VerifiedIdenticalMods =>
            ModCatalog.AreModListsIdentical(_simulationChecked, _clientSimulationProblem, _diffs, _localOnly);

#if !THUNDERSTORE
        /// <summary>Client: mods were installed in this run of the game. Joining is pointless until the
        /// game is restarted — the loader has not read them, so the host would offer them again.</summary>
        public bool RestartRequired => _phase == Phase.RestartRequired;
        public bool IsDownloading => _phase == Phase.Downloading;
        /// <summary>The mods installed in this run, for the restart notice.</summary>
        public string InstalledNames => _installedNames;
        /// <summary>A finished install keeps its "restart the game" text across sessions.</summary>
        private bool KeepsPhase => _phase == Phase.RestartRequired;
        private bool AwaitingAnswer => _phase == Phase.Deciding || _phase == Phase.Downloading || _phase == Phase.Failed;
        private bool CanAnswer => _phase == Phase.Deciding || _phase == Phase.Failed;
#else
        private bool KeepsPhase => false;
        private bool AwaitingAnswer => _phase == Phase.Deciding;
        private bool CanAnswer => _phase == Phase.Deciding;
#endif
        private string ActiveHostLabel => _dedicatedClientActive
            ? _dedicatedHostLabel
            : (_classicNet?.HostLabel ?? "");

        internal ModSync() { }
        public ModSync(CoopNet net) { _classicNet = net; }

        private static string PluginsRoot => BepInEx.Paths.PluginPath;

        // Session lifecycle

        /// <summary>Host: hash the shared mods once, when the session starts.</summary>
        public void BeginHost()
        {
            Reset();
            _phase = Phase.Idle; _message = "";
            try
            {
                var mods = ModCatalog.Build(PluginsRoot, LoadedPlugins(), Excluded(),
                    text => Plugin.Logger.LogWarning("[Mods] role=Host " + text));
                _hostMods = mods.ToArray();
#if !THUNDERSTORE
                Plugin.Logger.LogInfo("[Mods] role=Host manifest built: " + _hostMods.Length + " mods, sharing " +
                                      (HostOffersDownloads ? "on" : "off"));
#else
                Plugin.Logger.LogInfo("[Mods] role=Host manifest built: " + _hostMods.Length + " mods");
#endif
            }
            catch (Exception e)
            {
                _hostMods = new ModEntry[0];
                Plugin.Logger.LogError("[Mods] role=Host could not list mods, clients will not be told about them: " + e);
            }
            var settings = new List<ModSetting>();
            _hostSimulationProblem = AddRequiredSimulationBuilds(settings);
            _requiresClassicEconomy = TryGetClassicEconomy(out var economy);
            settings.AddRange(ReadSettings("Host", _requiresClassicEconomy));
            if (_requiresClassicEconomy && _hostSimulationProblem == null)
                _hostSimulationProblem = PrepareClassicEconomyHost(economy, settings);
            _hostSettings = settings.ToArray();
            if (_hostSettings.Length > 0)
                Plugin.Logger.LogInfo("[Mods] role=Host simulation settings: " + DescribeValues(_hostSettings));
        }

        public void BeginClient()
        {
            Reset();
            if (!KeepsPhase) { _phase = Phase.Idle; _message = ""; }
        }

        /// <summary>Session teardown. A finished install keeps its "restart the game" text.</summary>
        public void Reset()
        {
#if !THUNDERSTORE
            DropUploads();
            DropDownload();
            InvalidateDownloadPlanCache();
#endif
            ClearDedicatedContext();
            _dedicatedLocalMods.Clear();
            _awaiting.Clear();
            _hostMods = new ModEntry[0];
            _hostSettings = new ModSetting[0];
            _remoteSettings = new ModSetting[0];
            _hostSimulationProblem = _clientSimulationProblem = null;
            RemoteCatalogOverridesPin = "";
            _requiresClassicEconomy = _validatedClassicEconomy = false;
            _simulationChecked = false;
            _diffs = new List<ModDiff>();
            _settingDiffs = new List<ModSettingDiff>(); _economyOnlyHere = false;
            if (_classicNet != null) _classicNet.HostModFeatures = ModFeatures.None;
            _localOnly = new List<string>();
            if (!KeepsPhase) { _phase = Phase.Idle; _message = ""; }
        }

        public void ClearRemoteActor(uint netId)
        {
            _awaiting.Remove(netId);
#if !THUNDERSTORE
            DropUpload(netId);
#endif
        }

        // Host

        /// <summary>Host: a client finished the handshake. Sends the manifest; the world transfer
        /// starts when the client answers.</summary>
        public void OnClientReady(PeerSession session)
        {
            if (_classicNet == null) return;
            if (_hostSimulationProblem != null)
            {
                _classicNet.DisconnectPlayer(session.PlayerNetId, _hostSimulationProblem, kicked: false);
                return;
            }
            try
            {
                var features = LocalFeatures | ModFeatures.ClassicExactMoneyOffers;
                if (session.SteamId != 0)
                {
                    if (ItemSync.AdvertiseClassicCarrier(_classicNet)) features |= ClassicCarrierMessage.Feature;
                    if (ItemSync.AdvertiseClassicPersonalRecovery(_classicNet)) features |= ClassicCarrierMessage.PersonalRecovery;
                    if (ItemSync.AdvertiseClassicPersonalCheckout(_classicNet)) features |= ClassicCarrierMessage.PersonalCheckout;
                }
                if (ItemSync.AdvertiseLanCartRecovery(_classicNet))
                {
                    features |= ModFeatures.ClassicLanCarrierRecovery;
                    if (ItemSync.AdvertiseLanCartCheckout(_classicNet)) features |= ModFeatures.ClassicLanCarrierCheckout;
                }
                if (session.SteamId != 0 && ShipyardSync.AdvertiseClassicRental(_classicNet))
                    features |= ClassicRentalMessage.Feature;
                if (_requiresClassicEconomy)
                {
                    features |= ModFeatures.ClassicEconomyOverhaul124;
                    if (EconomyOverhaulCompat.ClassicBatchReady) features |= ModFeatures.ClassicEconomyBatch;
                    if (EconomyOverhaulCompat.ClassicPersonalRepReady) features |= ModFeatures.ClassicEconomyPersonalFees;
                }
#if !THUNDERSTORE
                session.Peer.Send(new ModManifestMsg { FilesOffered = HostOffersDownloads, Mods = _hostMods, Settings = _hostSettings, Features = features, HostModApis = ModApiRuntime.BuildHandshakeRecords() },
                                  DeliveryMethod.ReliableOrdered);
#else
                session.Peer.Send(new ModManifestMsg { Mods = _hostMods, Settings = _hostSettings, Features = features, HostModApis = ModApiRuntime.BuildHandshakeRecords() }, DeliveryMethod.ReliableOrdered);
#endif
                _awaiting.Add(session.PlayerNetId);
                _classicNet.SetMemberState(session.PlayerNetId, MemberJoinState.CheckingMods);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("[Mods] role=Host manifest not sent to NetId=" + session.PlayerNetId +
                                       ": " + e);
                _awaiting.Remove(session.PlayerNetId);
                if (_requiresClassicEconomy || (LocalFeatures & RequiredSimulationFeatures) != 0 ||
                    HasRequiredModApi(ModApiRuntime.BuildHandshakeRecords()))
                {
                    _classicNet.DisconnectPlayer(session.PlayerNetId, "The host could not send its required mod list.", kicked: false);
                    return;
                }
                HostProceed?.Invoke(session.Peer, session.PlayerNetId);
            }
        }

        public void OnResult(ModSyncResultMsg msg, NetPeer peer)
        {
            if (_classicNet?.Role != Role.Host) return;
            uint netId = _classicNet.PlayerNetIdForPeer(peer);
            // One answer per join: a repeated Proceed must not start a second world transfer.
            if (netId == 0 || !_awaiting.Remove(netId)) return;
            ClearRemoteActor(netId);
            if (msg.Decision != ModSyncDecision.Proceed)
            {
                Plugin.Logger.LogInfo("[Mods] role=Host NetId=" + netId + " left at the mod check");
                return;
            }
            if (((msg.Features ^ LocalFeatures) & RequiredSimulationFeatures) != 0)
            {
                _classicNet.DisconnectPlayer(netId, "Required simulation mods must match on the host and guest.", kicked: false);
                return;
            }
            if (_requiresClassicEconomy)
            {
                if (!ModCatalog.CanAcceptClassicEconomyGuest(msg.Features) ||
                    ((LocalFeatures ^ msg.Features) & ModFeatures.EconomyCargoCondition124) != 0)
                {
                    _classicNet.DisconnectPlayer(netId, "Economy Overhaul 1.2.4 needs matching settings and updated Sailwind Co-op on both machines.", kicked: false);
                    return;
                }
                string settingsProblem = ModCatalog.ClassicEconomySettingsProblem(_hostSettings, ReadSettings("Host", classicEconomy: true));
                if (settingsProblem != null)
                {
                    _classicNet.DisconnectPlayer(netId, "The host changed or could not read Economy Overhaul settings. Restart the co-op session.", kicked: false);
                    return;
                }
            }
            string modApiProblem = ValidateP2PModApis(msg.ClientModApis, ModApiRuntime.BuildHandshakeRecords(), remoteIsHost: false);
            if (modApiProblem != null)
            {
                _classicNet.DisconnectPlayer(netId, modApiProblem, kicked: false);
                return;
            }
            Guid guestPlayerId = Guid.TryParse(_classicNet.GetPlayerGuid(netId), out Guid parsedGuestGuid) ? parsedGuestGuid : Guid.Empty;
            ModApiRuntime.OnP2PPeerValidated(netId, guestPlayerId, msg.ClientModApis);
            _classicNet.SetPeerFeatures(peer, msg.Features);
            if (msg.Missing > 0 || msg.Different > 0)
            {
                Plugin.Logger.LogWarning("[Mods] role=Host NetId=" + netId + " joins without " + msg.Missing +
                                         " of the host's mods, " + msg.Different + " differ");
                CoopBehaviour.Notice(_classicNet.GetPlayerName(netId) + " joined with a different mod set (" + msg.Missing +
                                     " missing, " + msg.Different + " different). Some things may not match.");
            }
            HostProceed?.Invoke(peer, netId);
        }

        // Per-frame

        public void Tick()
        {
#if !THUNDERSTORE
            TickTransfers();
            if (TickPendingCheck()) CheckStall();
#else
            TickPendingCheck();
#endif
        }

        // A live decision needs its own route, not a lingering Classic peer.
        private bool TickPendingCheck()
        {
            if (!AwaitingAnswer) return false;
            bool linkAlive = _dedicatedClientActive
                ? (_dedicatedIsConnected != null && _dedicatedIsConnected())
                : (_classicNet?.Role == Role.Client && _classicNet.State == LinkState.Connected);
            if (linkAlive) return true;
#if !THUNDERSTORE
            DropDownload();
#endif
            ClearDedicatedContext();
            _phase = Phase.Idle;
            _message = "The connection ended before the mod check finished.";
            return false;
        }

        // Client

        private void ClearDedicatedContext()
        {
            _dedicatedClientActive = false;
            _dedicatedHostLabel = "";
            _dedicatedIsConnected = null;
            _dedicatedSendResult = null;
#if !THUNDERSTORE
            _dedicatedSendFileRequest = null;
#endif
        }

        /// <summary>Client: the host's mod list arrived. Answers at once when nothing differs.</summary>
        public void OnManifest(ModManifestMsg msg)
        {
            if (_classicNet?.Role != Role.Client) return;
            ClearDedicatedContext();
            _simulationChecked = false;
            _clientSimulationProblem = null;
            _remoteSettings = msg.Settings;
            _classicNet.HostModFeatures = msg.Features;
            _validatedClassicEconomy = false;
            bool localClassicEconomy = TryGetClassicEconomy(out var economy);
            bool hostListsClassicEconomy = ModCatalog.ManifestHasClassicEconomy(msg.Mods);
            bool checkClassicEconomy = localClassicEconomy || hostListsClassicEconomy ||
                (msg.Features & ModFeatures.ClassicEconomyOverhaul124) != 0;
            if (!PostalExpansionCompat.MatchesHost(msg.Mods))
                _classicNet.HostModFeatures &= ~ModFeatures.PostalExpansion;
            try
            {
                var mods = new List<ModEntry>(msg.Mods);
#if !THUNDERSTORE
                DropDownload();
                _downloadAllowed = msg.FilesOffered;
                foreach (ModEntry entry in mods)
                {
                    string problem = ModPathRules.Validate(entry);
                    if (problem == null) continue;
                    Plugin.Logger.LogWarning("[Mods] role=Client host mod '" + entry.DisplayName +
                                             "' has an invalid " + problem + "; it cannot be downloaded");
                    entry.Complete = false;
                }
#endif
                List<LoadedPlugin> local = LoadedPlugins();
                _diffs = ModCatalog.Compare(mods, PluginsRoot, local);
#if !THUNDERSTORE
                InvalidateDownloadPlanCache();
#endif
                var localSettings = ReadSettings("Client", checkClassicEconomy && localClassicEconomy);
                _clientSimulationProblem = CheckRequiredSimulation(msg, _diffs, localSettings);
                if (_clientSimulationProblem == null && checkClassicEconomy)
                {
                    _clientSimulationProblem = CheckClassicEconomyGuest(msg, hostListsClassicEconomy, economy, localSettings);
                    _validatedClassicEconomy = _clientSimulationProblem == null;
                }
                if (_clientSimulationProblem == null)
                    _clientSimulationProblem = ValidateP2PModApis(msg.HostModApis, ModApiRuntime.BuildHandshakeRecords(), remoteIsHost: true);
                if (_clientSimulationProblem == null)
                    ModApiRuntime.OnP2PPeerValidated(NetRegistry.HostPlayerNetId, Guid.Empty, msg.HostModApis);
                _localOnly = ModCatalog.LocalOnly(mods, local, Excluded());
                _settingDiffs = ModCatalog.CompareSettings(msg.Settings, localSettings);
                _simulationChecked = true;
                _economyOnlyHere = HasPlugin(local, EconomyOverhaulCompat.Guid) &&
                    (msg.Features & ModFeatures.EconomyOverhaul) == 0;
                if (_economyOnlyHere)
                    Plugin.Logger.LogWarning("[Mods] role=Client Economy Overhaul is installed here but not on the host: " +
                                             "it will treat the host's world as a first installation");

                Count(out int missing, out int different);
                Plugin.Logger.LogInfo("[Mods] role=Client host lists " + mods.Count + " mods: " + missing + " missing, " +
                                      different + " different, " + _localOnly.Count + " only here, " +
                                      _settingDiffs.Count + " simulation settings differ");
                foreach (ModSettingDiff diff in _settingDiffs)
                    Plugin.Logger.LogWarning("[Mods] role=Client setting differs from the host: " + ModCatalog.DescribeSetting(diff));
                if (missing == 0 && different == 0 && _clientSimulationProblem == null)
                {
                    // Different settings do not stop the join; they are only shown.
                    _phase = Phase.Idle;
                    var text = new StringBuilder();
                    if (_localOnly.Count > 0)
                        text.Append("You have mods the host does not have: ").Append(string.Join(", ", _localOnly.ToArray())).Append('.');
                    AppendSettings(text);
                    _message = text.ToString();
                    SendResult(ModSyncDecision.Proceed);
                    return;
                }
                _phase = Phase.Deciding;
                _message = "";
                NeedsAttention?.Invoke();
            }
            catch (Exception e)
            {
                _simulationChecked = false;
                Plugin.Logger.LogError("[Mods] role=Client mod check failed: " + e);
                if (checkClassicEconomy || (msg.Features & RequiredSimulationFeatures) != 0 || HasRequiredSimulation() ||
                    HasRequiredModApi(msg.HostModApis) || HasRequiredModApi(ModApiRuntime.BuildHandshakeRecords()))
                {
                    _clientSimulationProblem = "Could not verify the required simulation plugins. Rejoin after checking your installed plugins.";
                    _phase = Phase.Deciding;
                    NeedsAttention?.Invoke();
                    return;
                }
                _phase = Phase.Idle;
                _diffs = new List<ModDiff>();
                _localOnly = new List<string>();
                _settingDiffs = new List<ModSettingDiff>(); _economyOnlyHere = false;
                SendResult(ModSyncDecision.Proceed);
            }
        }

        /// <summary>
        /// Dedicated and embedded clients compare metadata before the final admission check.
        /// Required mismatches reported by the server never offer the optional join action.
        /// </summary>
#if EMBEDDED_OWNER_UNITY_QA
        private bool _cleanDedicatedQaManifest;
        internal bool TakeCleanDedicatedQaCompare()
        {
            bool compared = _cleanDedicatedQaManifest;
            _cleanDedicatedQaManifest = false;
            return compared;
        }
#endif

        public void OnDedicatedManifest(
            ModManifestMsg msg,
            string fallbackHostLabel,
            Func<bool> isConnected,
            Action<ModSyncResultMsg> sendResult
#if !THUNDERSTORE
            , Action<ModFileRequestMsg> sendFileRequest
#endif
        )
        {
#if EMBEDDED_OWNER_UNITY_QA
            _cleanDedicatedQaManifest = false;
#endif
            if (msg == null) return;
            _dedicatedLocalMods.Clear();
            _dedicatedClientActive = true;
            _dedicatedIsConnected = isConnected;
            _dedicatedSendResult = sendResult;
#if !THUNDERSTORE
            _dedicatedSendFileRequest = sendFileRequest;
#endif

            string serverName = ModCatalog.SettingValue(
                msg.Settings,
                DedicatedManifestMeta.MetaGuid,
                DedicatedManifestMeta.Section,
                DedicatedManifestMeta.ServerNameKey);
            _dedicatedHostLabel = !string.IsNullOrWhiteSpace(serverName)
                ? serverName.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackHostLabel) ? fallbackHostLabel.Trim() : "dedicated server");

            var problemBuilder = new StringBuilder();
            for (int i = 0; i < DedicatedManifestMeta.MaxProblemParts; i++)
            {
                string part = ModCatalog.SettingValue(
                    msg.Settings,
                    DedicatedManifestMeta.MetaGuid,
                    DedicatedManifestMeta.Section,
                    DedicatedManifestMeta.BlockingProblemKeyPrefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(part))
                    problemBuilder.Append(part);
            }
            string serverProblem = problemBuilder.ToString().Trim();

            _simulationChecked = false;
            _clientSimulationProblem = serverProblem.Length > 0 ? serverProblem : null;
            _remoteSettings = msg.Settings ?? new ModSetting[0];
            _economyOnlyHere = false;

            try
            {
                var rawMods = msg.Mods ?? new ModEntry[0];
                var excludedSet = new HashSet<string>(Excluded(), StringComparer.OrdinalIgnoreCase);
                var mods = new List<ModEntry>(rawMods.Length);
                var rawIndices = new List<int>(rawMods.Length);
                for (int i = 0; i < rawMods.Length; i++)
                {
                    ModEntry entry = rawMods[i];
                    if (entry == null) continue;
                    if (IsOptionalExcludedEntry(entry, excludedSet, serverProblem))
                        continue;
                    mods.Add(entry);
                    rawIndices.Add(i);
                }
#if !THUNDERSTORE
                DropDownload();
                _downloadAllowed = msg.FilesOffered;
                foreach (ModEntry entry in mods)
                {
                    string problem = ModPathRules.Validate(entry);
                    if (problem == null) continue;
                    Plugin.Logger.LogWarning("[Mods] role=DedicatedClient server mod '" + entry.DisplayName +
                                             "' has an invalid " + problem + "; it cannot be downloaded");
                    entry.Complete = false;
                }
#endif

                List<LoadedPlugin> local = LoadedPlugins();
                _diffs = ModCatalog.Compare(mods, PluginsRoot, local);
                for (int i = 0; i < _diffs.Count; i++)
                    _diffs[i].Index = rawIndices[_diffs[i].Index];
#if !THUNDERSTORE
                InvalidateDownloadPlanCache();
#endif
                _localOnly = ModCatalog.LocalOnly(mods, local, excludedSet);
                _settingDiffs = ModCatalog.CompareSettings(_remoteSettings, ReadSettings("Client"));
                RemoteCatalogOverridesPin = ModCatalog.SettingValue(
                    _remoteSettings,
                    DedicatedManifestMeta.MetaGuid,
                    DedicatedManifestMeta.Section,
                    DedicatedManifestMeta.CatalogOverridesPinKey) ?? "";
                if (RemoteCatalogOverridesPin.Length > 0)
                    Plugin.Logger.LogInfo("[Mods] role=DedicatedClient server catalog overrides pin: " +
                        RemoteCatalogOverridesPin.Substring(0, Math.Min(12, RemoteCatalogOverridesPin.Length)));
                bool enforceSettings = string.Equals(
                    ModCatalog.SettingValue(
                        _remoteSettings,
                        DedicatedManifestMeta.MetaGuid,
                        DedicatedManifestMeta.Section,
                        DedicatedManifestMeta.EnforceSettingsKey),
                    "true",
                    StringComparison.OrdinalIgnoreCase);
                if (enforceSettings && _settingDiffs.Count > 0 && string.IsNullOrEmpty(_clientSimulationProblem))
                {
                    var cfgErr = new StringBuilder("Simulation mod settings differ from server: ");
                    for (int i = 0; i < _settingDiffs.Count; i++)
                    {
                        if (i > 0) cfgErr.Append("; ");
                        cfgErr.Append(ModCatalog.DescribeSetting(_settingDiffs[i]));
                    }
                    cfgErr.Append(". Match the server config and reconnect.");
                    _clientSimulationProblem = cfgErr.ToString();
                }
                _simulationChecked = true;

                Count(out int missing, out int different);
                Plugin.Logger.LogInfo("[Mods] role=DedicatedClient server lists " + mods.Count + " mods: " +
                                      missing + " missing, " + different + " different, " + _localOnly.Count + " only here");

                if (missing == 0 && different == 0 && _clientSimulationProblem == null)
                {
                    _phase = Phase.Idle;
                    var text = new StringBuilder();
                    AppendSettings(text);
                    _message = text.ToString();
#if EMBEDDED_OWNER_UNITY_QA
                    bool cleanQaManifest = mods.Count > 0 && _localOnly.Count == 0 && _settingDiffs.Count == 0;
                    bool localCallbackCompleted = SendResult(ModSyncDecision.Proceed);
#else
                    SendResult(ModSyncDecision.Proceed);
#endif
                    _dedicatedLocalMods.Record(_localOnly);
                    ClearDedicatedContext();
#if EMBEDDED_OWNER_UNITY_QA
                    _cleanDedicatedQaManifest = cleanQaManifest && localCallbackCompleted;
#endif
                    return;
                }

                _phase = Phase.Deciding;
                _message = "";
                NeedsAttention?.Invoke();
            }
            catch (Exception e)
            {
                _simulationChecked = false;
                Plugin.Logger.LogError("[Mods] role=DedicatedClient mod check failed: " + e);
                if (_clientSimulationProblem != null)
                {
                    _phase = Phase.Deciding;
                    NeedsAttention?.Invoke();
                    return;
                }
                _phase = Phase.Idle;
                _diffs = new List<ModDiff>();
                _localOnly = new List<string>();
                _settingDiffs = new List<ModSettingDiff>();
                SendResult(ModSyncDecision.Proceed);
                ClearDedicatedContext();
            }
        }

        internal string WorldSettingsProblem(bool scrambled, bool shuffled)
        {
            if (_clientSimulationProblem != null) return _clientSimulationProblem;
            if (!_simulationChecked && (HasRequiredSimulation() || TryGetClassicEconomy(out _)))
                return "could not verify the required simulation mods on the host";
            if (scrambled)
            {
                string host = ModCatalog.SettingValue(_remoteSettings, ModCatalog.ScrambledSeasGuid, ModCatalog.RegionsSection, ModCatalog.RegionsKey);
                if (string.IsNullOrEmpty(host)) return "the host could not verify its Scrambled Seas region definitions. Update Sailwind Co-op on the host or check regions.json.";
                if (!string.Equals(host, ScrambledSeasCompat.ReadRegionFingerprint(), StringComparison.OrdinalIgnoreCase))
                    return "Scrambled Seas region definitions differ. Use the host's regions.json and rejoin.";
            }
            if (shuffled)
            {
                string host = ModCatalog.SettingValue(_remoteSettings, ModCatalog.ShipShuffleGuid, ShipShuffleCompat.Section, ShipShuffleCompat.Key);
                if (!bool.TryParse(host, out bool enabled)) return "the host could not verify its Ship Shuffle layout setting. Update Sailwind Co-op on the host.";
                if (ShipShuffleCompat.Enabled != enabled)
                    return "this world's Ship Shuffle layout requires General / Enabled = " + enabled.ToString().ToLowerInvariant() + " on the guest. Match the setting and rejoin.";
            }
            return null;
        }

        /// <summary>Menu: join with the mods this machine already has.</summary>
        public void JoinAnyway()
        {
            if (!CanAnswer || _clientSimulationProblem != null) return;
#if !THUNDERSTORE
            DropDownload();
#endif
            Count(out int missing, out int different);
            bool dedicated = _dedicatedClientActive;
            if (!SendResult(ModSyncDecision.Proceed)) return;
            _phase = Phase.Idle;
            var text = new StringBuilder("Joined with a different mod set (" + missing + " missing, " + different +
                                         " different). Some things may not match the host.");
            AppendSettings(text);
            _message = text.ToString();
            if (dedicated) _dedicatedLocalMods.Record(_localOnly);
            ClearDedicatedContext();
        }

        /// <summary>Menu: do not join.</summary>
        public void Cancel()
        {
            if (!CanAnswer) return;
#if !THUNDERSTORE
            DropDownload();
#endif
            _phase = Phase.Idle;
            _message = "";
            SendResult(ModSyncDecision.Abort);
            ClearDedicatedContext();
            ClientLeave?.Invoke("mods-cancelled");
        }

        private bool SendResult(ModSyncDecision decision)
        {
            if (!_dedicatedClientActive && _classicNet == null) return false;
            Count(out int missing, out int different);
            try
            {
                // Dedicated sends this pre-admission reply before HelloExtAck publishes effective features.
                var features = _dedicatedClientActive
                    ? DedicatedAdmissionFeatures(LocalFeatures)
                    : LocalFeatures & (_classicNet.HostModFeatures | ~ModFeatures.PostalExpansion);
                if (!_dedicatedClientActive)
                {
                    features |= _classicNet.HostModFeatures & ModFeatures.ClassicExactMoneyOffers;
                    if (_classicNet.OverSteam)
                    {
                        features |= _classicNet.HostModFeatures & ClassicCarrierMessage.PersonalRecovery;
                        if (PaidCartNativeHooks.ClassicReady)
                            features |= _classicNet.HostModFeatures & ClassicCarrierMessage.SteamCheckout;
                        if (EconomyOverhaulCompat.ClassicRentalReady)
                            features |= _classicNet.HostModFeatures & ClassicRentalMessage.Feature;
                    }
                    else if (Plugin.LanCartPair != null)
                    {
                        features |= _classicNet.HostModFeatures & ModFeatures.ClassicLanCarrierRecovery;
                        if (PaidCartNativeHooks.ClassicReady && EconomyOverhaulCompat.ClassicCarrierGuardReady)
                            features |= _classicNet.HostModFeatures & ModFeatures.ClassicLanCarrierCheckout;
                    }
                }
                if (!_dedicatedClientActive && _validatedClassicEconomy && decision == ModSyncDecision.Proceed)
                {
                    _clientSimulationProblem = ModCatalog.ClassicEconomySettingsProblem(
                        _remoteSettings, ReadSettings("Client", classicEconomy: true));
                    if (_clientSimulationProblem != null)
                    {
                        _phase = Phase.Deciding;
                        NeedsAttention?.Invoke();
                        return false;
                    }
                    features |= ModFeatures.ClassicEconomyOverhaul124;
                    if (EconomyOverhaulCompat.ClassicBatchReady)
                        features |= _classicNet.HostModFeatures & ModFeatures.ClassicEconomyBatch;
                    if (EconomyOverhaulCompat.ClassicPersonalRepReady)
                        features |= _classicNet.HostModFeatures & ModFeatures.ClassicEconomyPersonalFees;
                }
                var resultMsg = new ModSyncResultMsg
                {
                    Decision = decision,
                    Missing = (byte)Math.Min(missing, 255),
                    Different = (byte)Math.Min(different, 255),
                    Features = features,
                    ClientModApis = ModApiRuntime.BuildHandshakeRecords(),
                };
                if (_dedicatedClientActive)
                {
                    _dedicatedSendResult?.Invoke(resultMsg);
                    return true;
                }
                _classicNet.Broadcast(resultMsg, DeliveryMethod.ReliableOrdered);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Mods] role=Client answer not sent: " + e.Message);
                return false;
            }
        }

        private static ModFeatures DedicatedAdmissionFeatures(ModFeatures localFeatures) =>
            localFeatures & ~ModFeatures.PostalExpansion;

        private void Count(out int missing, out int different)
        {
            missing = 0; different = 0;
            foreach (ModDiff diff in _diffs)
            {
                if (diff.Kind == ModDiffKind.Missing) missing++;
                else if (diff.Kind == ModDiffKind.Different) different++;
            }
        }

        // Menu

        public ModSyncView BuildView()
        {
#if !THUNDERSTORE
            var view = new ModSyncView { Text = _message ?? "", DownloadLabel = "Download" };
#else
            var view = new ModSyncView { Text = _message ?? "" };
#endif
            if (!_dedicatedClientActive && _classicNet?.Role == Role.Host)
            {
#if !THUNDERSTORE
                view.Text = _hostMods.Length == 0 ? "No mods to tell joining players about."
                    : (HostOffersDownloads ? "Joining players can download: "
                       : "Joining players are told about (downloads off): ") + Names(_hostMods);
#else
                view.Text = _hostMods.Length == 0 ? "No mods to tell joining players about."
                    : "Joining players are told which of these they lack: " + Names(_hostMods);
#endif
                return view;
            }
#if !THUNDERSTORE
            if (_phase == Phase.Downloading && DownloadProgress(out string progress))
            {
                view.Text = progress;
                return view;
            }
            if (_phase == Phase.RestartRequired)
            {
                // The restart notice at the top of the menu carries the instructions.
                view.Text = "Installed, waiting for a game restart: " + _installedNames;
                return view;
            }
#endif
            if (!CanAnswer)
            {
                string details = _dedicatedLocalMods.Details;
                if (details.Length > 0)
                {
                    view.HasDedicatedLocalMods = true;
                    view.Text = string.IsNullOrWhiteSpace(view.Text) ? details : details + "\n\n" + view.Text.Trim();
                }
                return view;
            }

            var text = new StringBuilder();
#if !THUNDERSTORE
            if (_phase == Phase.Failed) text.Append(_message).Append('\n');
#endif
            text.Append("Mod compatibility with ").Append(ActiveHostLabel).Append(':');
            if (_clientSimulationProblem != null) text.Append('\n').Append(_clientSimulationProblem);
#if !THUNDERSTORE
            EnsureDownloadPlanCache();
#endif
            for (int i = 0; i < _diffs.Count; i++)
            {
                ModDiff diff = _diffs[i];
                if (diff.Kind == ModDiffKind.Same) continue;
                ModEntry entry = diff.Entry;
                text.Append('\n');
                if (diff.Kind == ModDiffKind.Missing)
                {
                    text.Append("  + ").Append(entry.DisplayName).Append(' ')
                        .Append(entry.Plugins.Length > 0 ? entry.Plugins[0].Version : "");
#if !THUNDERSTORE
                    if (GetCachedDiffAction(i, out bool canInstall, out string installProblem))
                    {
                        if (canInstall)
                            text.Append(" (").Append(Megabytes(entry.TotalBytes)).Append(" MB, ").Append(entry.Files.Length)
                                .Append(" files, sha256 ").Append(MainHash(entry)).Append(')');
                        else if (!string.IsNullOrEmpty(installProblem))
                            text.Append(" (install it yourself: ").Append(installProblem).Append(')');
                        else
                            text.Append(" (install it yourself)");
                    }
                    else
#endif
                    text.Append(" (install it yourself)");
                }
                else
                {
                    text.Append("  ~ ").Append(entry.DisplayName).Append(": ").Append(diff.Detail);
#if !THUNDERSTORE
                    if (GetCachedDiffAction(i, out bool canUpdate, out string updateProblem))
                    {
                        if (canUpdate)
                            text.Append(" (update: ").Append(Megabytes(entry.TotalBytes)).Append(" MB, ").Append(entry.Files.Length)
                                .Append(" files, sha256 ").Append(MainHash(entry)).Append(')');
                        else if (!string.IsNullOrEmpty(updateProblem))
                            text.Append(" (update it yourself: ").Append(updateProblem).Append(')');
                        else
                            text.Append(" (update it yourself)");
                    }
                    else
#endif
                    text.Append(" (update it yourself)");
                }
            }
            if (_localOnly.Count > 0)
                text.Append("\nOnly you have: ").Append(string.Join(", ", _localOnly.ToArray()));
            AppendSettings(text);

            view.Deciding = true;
            view.CanJoinAnyway = _clientSimulationProblem == null;
#if THUNDERSTORE
            text.Append("\nInstall any missing mods, restart the game and join again.");
            if (view.CanJoinAnyway) text.Append(" \"Join anyway\" joins with the mods you have now.");
#else
            view.CanDownload = CanDownload(out int missingMods, out int updateMods, out long bytes);
            int mods = missingMods + updateMods;
            if (mods > 0)
            {
                string verb = missingMods > 0 && updateMods > 0 ? "Sync "
                    : updateMods > 0 ? "Update "
                    : "Download ";
                view.DownloadLabel = verb + mods + " (" + Megabytes(bytes) + " MB)";
                text.Append(view.CanDownload
                    ? "\nMods run code on your PC with your rights. Download only from a host you trust.\nAfter the download you must RESTART THE GAME and join again."
                    : !_downloadAllowed ? "\nThe host does not offer downloads (ShareMods is off on the host)."
                    : "\nDownloads are disabled in your config (AllowModDownload).");
            }
#endif
            view.Text = text.ToString();
            view.ScrollText = BuildScrollPromptText(
                view.CanJoinAnyway
#if !THUNDERSTORE
                , view.CanDownload, mods
#endif
            );
            return view;
        }

        private string BuildScrollPromptText(
            bool canJoinAnyway
#if !THUNDERSTORE
            , bool canDownload, int installableMods
#endif
            )
        {
            const int maxWidth = 47;
            var lines = new List<string>(4);
#if !THUNDERSTORE
            if (_phase == Phase.Failed && !string.IsNullOrEmpty(_message))
            {
                lines.Add(ClipScrollLine(_message, maxWidth));
            }
            else
#endif
            {
                var diffNames = new List<string>();
                int missingCount = 0;
                int diffCount = 0;
                for (int i = 0; i < _diffs.Count; i++)
                {
                    ModDiff d = _diffs[i];
                    if (d.Kind == ModDiffKind.Same) continue;
                    if (d.Kind == ModDiffKind.Missing) missingCount++;
                    else diffCount++;
                    string nm = (d.Entry?.DisplayName ?? "").Trim();
                    if (nm.Length > 0) diffNames.Add(nm);
                }

                string line1;
                if (diffNames.Count > 0)
                {
                    string prefix = missingCount > 0 && diffCount == 0
                        ? "Missing: "
                        : (missingCount == 0 ? "Differs: " : "Mods: ");
                    line1 = FormatCompactList(prefix, diffNames, maxWidth);
                }
                else
                {
                    line1 = ClipScrollLine("Mod check on " + ActiveHostLabel, maxWidth);
                }
                lines.Add(line1);
            }

            if (_clientSimulationProblem != null)
            {
                string problem = FormatRequiredProblemForScroll(_clientSimulationProblem);
                AppendWrappedScrollLines(lines, problem, maxWidth, maxLines: 2);
            }
            else
            {
                lines.Add(ClipScrollLine(_dedicatedClientActive && _localOnly.Count > 0
                    ? "Only on your client: " + _localOnly.Count + " (F8: list)"
                    : "Optional on " + ActiveHostLabel + " (F8: list)", maxWidth));
            }

            bool twoFooterLines = lines.Count <= 2;
#if THUNDERSTORE
            if (twoFooterLines)
            {
                lines.Add("Install missing mods, restart, and rejoin.");
                lines.Add(canJoinAnyway
                    ? "\"Join anyway\" uses your current mods."
                    : "Press F8 for full mod details.");
            }
            else
            {
                lines.Add("Install missing mods manually (F8: details).");
            }
#else
            if (canDownload)
            {
                if (twoFooterLines)
                {
                    lines.Add("Mods run code on your PC; trust host only.");
                    lines.Add("Restart Sailwind after install (F8: details).");
                }
                else
                {
                    lines.Add("Trust host only; restart after (F8: details).");
                }
            }
            else if (installableMods > 0 && !_downloadAllowed)
            {
                if (twoFooterLines)
                {
                    lines.Add("Host does not offer mod downloads.");
                    lines.Add("Install manually or press F8 for full list.");
                }
                else
                {
                    lines.Add("Host offers no downloads (F8: full list).");
                }
            }
            else if (installableMods > 0)
            {
                if (twoFooterLines)
                {
                    lines.Add("Downloads off in config (AllowModDownload).");
                    lines.Add("Enable in config or press F8 for full list.");
                }
                else
                {
                    lines.Add("Enable AllowModDownload or press F8.");
                }
            }
            else
            {
                if (twoFooterLines)
                {
                    lines.Add("Install or update differing mods manually.");
                    lines.Add("Press F8 for full versions and SHA-256 list.");
                }
                else
                {
                    lines.Add("Install manually; press F8 for full list.");
                }
            }
#endif
            return string.Join("\n", lines.ToArray());
        }

        private static string FormatRequiredProblemForScroll(string problem)
        {
            string flat = (problem ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (flat.StartsWith("Missing required mod: ", StringComparison.OrdinalIgnoreCase))
                return "Missing: " + flat.Substring("Missing required mod: ".Length).Trim();
            if (flat.StartsWith("Missing required mods: ", StringComparison.OrdinalIgnoreCase))
                return "Missing: " + flat.Substring("Missing required mods: ".Length).Trim();
            if (flat.StartsWith("Required:", StringComparison.OrdinalIgnoreCase) ||
                flat.StartsWith("Missing", StringComparison.OrdinalIgnoreCase))
                return flat;
            return "Required: " + flat;
        }

        private static void AppendWrappedScrollLines(List<string> into, string text, int maxWidth, int maxLines)
        {
            if (string.IsNullOrEmpty(text) || maxLines <= 0) return;
            string remaining = text.Trim();
            for (int lineIdx = 0; lineIdx < maxLines && remaining.Length > 0; lineIdx++)
            {
                if (remaining.Length <= maxWidth)
                {
                    into.Add(remaining);
                    return;
                }
                if (lineIdx == maxLines - 1)
                {
                    into.Add(ClipScrollLine(remaining, maxWidth));
                    return;
                }
                int split = remaining.LastIndexOf(' ', maxWidth);
                int dotSplit = remaining.LastIndexOf('.', maxWidth - 1);
                if (split <= 0 || (split < maxWidth / 2 && dotSplit > split))
                    split = dotSplit > 0 ? dotSplit + 1 : (split > 0 ? split : maxWidth);
                into.Add(remaining.Substring(0, split).TrimEnd());
                remaining = remaining.Substring(split).TrimStart();
            }
        }

        private static string FormatCompactList(string prefix, List<string> items, int maxWidth)
        {
            if (items == null || items.Count == 0)
                return ClipScrollLine(prefix, maxWidth);

            var sb = new StringBuilder(prefix);
            int included = 0;
            for (int i = 0; i < items.Count; i++)
            {
                string item = items[i];
                int remaining = items.Count - (i + 1);
                string suffix = remaining > 0 ? (" (+" + remaining + " more)") : "";
                string sep = included > 0 ? ", " : "";
                if (included > 0 && sb.Length + sep.Length + item.Length + suffix.Length > maxWidth)
                {
                    int left = items.Count - included;
                    sb.Append(" (+").Append(left).Append(" more)");
                    return ClipScrollLine(sb.ToString(), maxWidth);
                }
                sb.Append(sep).Append(item);
                included++;
            }
            return ClipScrollLine(sb.ToString(), maxWidth);
        }

        private static string ClipScrollLine(string s, int maxWidth)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string flat = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= maxWidth ? flat : (flat.Substring(0, maxWidth - 3) + "...");
        }

        private static bool IsOptionalExcludedEntry(ModEntry entry, HashSet<string> excludedSet, string serverProblem)
        {
            if (entry.Plugins == null || entry.Plugins.Length == 0)
                return false;
            for (int i = 0; i < entry.Plugins.Length; i++)
            {
                string guid = entry.Plugins[i]?.Guid;
                if (string.IsNullOrWhiteSpace(guid))
                    continue;
                if (!excludedSet.Contains(guid.Trim()))
                    return false;
                if (!string.IsNullOrEmpty(serverProblem) &&
                    serverProblem.IndexOf(guid.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool IsEmbeddedHostRequiredSimulationGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return false;
            string g = guid.Trim();
            if (string.Equals(g, ModCatalog.ScrambledSeasGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ShipShuffleGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ShatteredSeasGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ShatteredSeasSmallGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.BetterPortsGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.GaffPackGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ClimateGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.VittlesGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ClotheslineGuid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return (ModCapabilityMap.FeatureFlagsForGuid(g) & RequiredSimulationFeatures) != ModFeatures.None;
        }

#if !THUNDERSTORE
        private static string MainHash(ModEntry entry)
        {
            foreach (ModListFile file in entry.Files)
                if (ModCatalog.IsDll(file.Path)) return ModCatalog.ShortHash(file.Hash);
            return entry.Files.Length > 0 ? ModCatalog.ShortHash(entry.Files[0].Hash) : "";
        }
#endif

        private bool _economyOnlyHere;
        private const string RequiredSimulationSection = "Shared simulation";
        private const string RequiredBuildKey = "Plugin build";
        private const ModFeatures RequiredSimulationFeatures = ModFeatures.BetterFishing | ModFeatures.BetterStorm |
            ModFeatures.Climate | ModFeatures.ThrowingHooks | ModFeatures.MissionRework | ModFeatures.EconomicEvents |
            ModFeatures.BetterTradeBook | ModFeatures.CrystalIslesGaff | ModFeatures.BetterPorts | ModFeatures.VittlesSoup |
            ModFeatures.Clothesline;

        private sealed class RequiredSimulation
        {
            internal readonly string Name;
            internal readonly string Guid;
            internal readonly ModFeatures Feature;

            internal RequiredSimulation(string name, string guid, ModFeatures feature)
            {
                Name = name;
                Guid = guid;
                Feature = feature;
            }
        }

        private static readonly RequiredSimulation[] SimulationRequirements =
        {
            new RequiredSimulation("Better Fishing", BetterFishingCompat.Guid, ModFeatures.BetterFishing),
            new RequiredSimulation("Better Storm", BetterStormCompat.Guid, ModFeatures.BetterStorm),
            new RequiredSimulation("Climate", ModCatalog.ClimateGuid, ModFeatures.Climate),
            new RequiredSimulation("Throwing Hooks", ThrowingHooksCompat.Guid, ModFeatures.ThrowingHooks),
            new RequiredSimulation("Mission Rework", MissionReworkCompat.Guid, ModFeatures.MissionRework),
            new RequiredSimulation("Economic Events", EconomicEventsCompat.Guid, ModFeatures.EconomicEvents),
            new RequiredSimulation("Better Trade Book", BetterTradeBookCompat.Guid, ModFeatures.BetterTradeBook),
            new RequiredSimulation("Crystal Isles Sail Pack", WorldContentCompat.GaffPackGuid, ModFeatures.CrystalIslesGaff),
            new RequiredSimulation("Better Ports", WorldContentCompat.BetterPortsGuid, ModFeatures.BetterPorts),
            new RequiredSimulation("Vittles", BetterStovesCompat.VittlesGuid, ModFeatures.VittlesSoup),
            new RequiredSimulation("Dizzy.Clothesline", ClotheslineCompat.Guid, ModFeatures.Clothesline),
        };

        private static bool TryRequiredSimulation(RequiredSimulation mod, out BepInEx.PluginInfo info)
            => BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(mod.Guid, out info) && info?.Instance != null && info.Instance.enabled;

        private static bool HasRequiredSimulation()
        {
            foreach (var mod in SimulationRequirements)
                if (TryRequiredSimulation(mod, out _)) return true;
            return false;
        }

        private static string BuildSignature(BepInEx.PluginInfo info)
        {
            string plugin = info.Metadata.Version + " " + BitConverter.ToString(ModCatalog.HashFile(info.Location)).Replace("-", "");
            string assets = WorldContentCompat.BuildSignature(info);
            if (assets == null) return plugin;
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(plugin + "/" + assets))).Replace("-", "");
        }

        private static string AddRequiredSimulationBuilds(List<ModSetting> settings)
        {
            foreach (var mod in SimulationRequirements)
            {
                if (!TryRequiredSimulation(mod, out var info)) continue;
                if ((LocalFeatures & mod.Feature) == 0)
                    return "The host's " + mod.Name + " co-op adapter did not start. Check the installed version and game log.";
                try
                {
                    settings.Add(new ModSetting { Guid = mod.Guid, Section = RequiredSimulationSection, Key = RequiredBuildKey,
                        Value = BuildSignature(info) });
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[Mods] Could not verify the host's " + mod.Name + " plugin: " + e);
                    return "The host could not read its " + mod.Name + " plugin to check compatibility.";
                }
            }
            return null;
        }

        private static bool TryGetClassicEconomy(out BepInEx.PluginInfo info)
        {
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(ModCatalog.ClassicEconomyGuid, out info) &&
                info?.Instance != null && info.Instance.enabled &&
                ModCatalog.IsClassicEconomyVersion(info.Metadata.Version?.ToString()))
                return true;
            info = null;
            return false;
        }

        private string PrepareClassicEconomyHost(BepInEx.PluginInfo info, List<ModSetting> settings)
        {
            if (!EconomyOverhaulCompat.ClassicP2PReady)
                return "The host's Economy Overhaul 1.2.4 co-op adapter did not start. Check the game log.";
            if (!ModCatalog.ManifestHasClassicEconomy(_hostMods))
                return "Could not list Economy Overhaul 1.2.4 in the host's mod manifest. Check that the package is not excluded.";
            string problem = ModCatalog.ClassicEconomySettingsProblem(settings, settings);
            if (problem != null) return problem;
            if (settings.Count >= ModLimits.MaxSettings)
                return "Too many shared settings to verify Economy Overhaul 1.2.4 on this host.";
            try
            {
                settings.Add(new ModSetting { Guid = ModCatalog.ClassicEconomyGuid, Section = ModCatalog.ClassicEconomySection,
                    Key = ModCatalog.ClassicEconomyBuildKey, Value = BuildSignature(info) });
                return null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Mods] Could not verify the host's Economy Overhaul 1.2.4 build: " + e.Message);
                return "Could not verify the host's Economy Overhaul 1.2.4 DLL.";
            }
        }

        private string CheckClassicEconomyGuest(ModManifestMsg msg, bool hostListsClassicEconomy, BepInEx.PluginInfo economy,
            List<ModSetting> localSettings)
        {
            bool supportsGate = (msg.Features & ModFeatures.ClassicEconomyOverhaul124) != 0;
            string localBuild = economy != null && supportsGate && EconomyOverhaulCompat.ClassicP2PReady ? BuildSignature(economy) : null;
            string problem = ModCatalog.ClassicEconomyProblem(msg.Features, hostListsClassicEconomy, economy != null,
                EconomyOverhaulCompat.ClassicP2PReady, localBuild, msg.Settings, localSettings);
            return problem ?? ModCatalog.ClassicEconomyPackageProblem(_diffs);
        }

        private static bool HasRequiredModApi(ModRegistrationRecord[] records)
        {
            if (records == null) return false;
            for (int i = 0; i < records.Length; i++)
            {
                ModRegistrationRecord r = records[i];
                if (r != null && (r.Requirement == ModRequirementPolicy.WorldCritical || r.Requirement == ModRequirementPolicy.SessionSymmetric))
                    return true;
            }
            return false;
        }

        private static string ModApiLabel(ModRegistrationRecord r)
        {
            if (r == null) return "<unknown>";
            string name = string.IsNullOrWhiteSpace(r.DisplayName) ? r.ModGuid : r.DisplayName.Trim();
            return string.IsNullOrWhiteSpace(name) ? ("#" + r.ModId) : name;
        }

        private static string ValidateP2PModApis(
            ModRegistrationRecord[] remoteRecords,
            ModRegistrationRecord[] localRecords,
            bool remoteIsHost)
        {
            if (ModApiRuntime.RequiresWorldContent)
                return "World content boxes require a Dedicated server with a matching catalog. Disable these mods to play Classic.";
            ModRegistrationRecord[] remote = remoteRecords ?? Array.Empty<ModRegistrationRecord>();
            ModRegistrationRecord[] local = localRecords ?? Array.Empty<ModRegistrationRecord>();

            var remoteMap = new Dictionary<uint, ModRegistrationRecord>(remote.Length);
            for (int i = 0; i < remote.Length; i++)
            {
                ModRegistrationRecord r = remote[i];
                if (r == null || r.ModId == 0u ||
                    r.ModId == ModIdHasher.SystemPeerDirectoryModId ||
                    r.SchemaVersion == 0 ||
                    !ModIdHasher.IsValidModGuid(r.ModGuid))
                    return "Invalid co-op plugin registration received from " + (remoteIsHost ? "host" : "guest") + ".";

                string normGuid = ModIdHasher.NormalizeGuid(r.ModGuid);
                if (ModIdHasher.ComputeModId(normGuid) != r.ModId)
                    return "Invalid co-op plugin identifier for " + ModApiLabel(r) + ".";

                if (remoteMap.TryGetValue(r.ModId, out ModRegistrationRecord existing))
                    return "Co-op plugin ID collision detected: '" + existing.ModGuid + "' and '" + normGuid + "'.";

                remoteMap[r.ModId] = r;
            }

            var localMap = new Dictionary<uint, ModRegistrationRecord>(local.Length);
            for (int i = 0; i < local.Length; i++)
            {
                ModRegistrationRecord l = local[i];
                if (l == null || l.ModId == 0u) continue;
                localMap[l.ModId] = l;

                if (remoteMap.TryGetValue(l.ModId, out ModRegistrationRecord rCollision) &&
                    !string.Equals(ModIdHasher.NormalizeGuid(l.ModGuid), ModIdHasher.NormalizeGuid(rCollision.ModGuid), StringComparison.OrdinalIgnoreCase))
                {
                    return "Co-op plugin ID collision detected: '" + l.ModGuid + "' and '" + rCollision.ModGuid + "'.";
                }
            }

            for (int i = 0; i < remote.Length; i++)
            {
                ModRegistrationRecord r = remote[i];
                bool rRequired = r.Requirement == ModRequirementPolicy.WorldCritical ||
                                 r.Requirement == ModRequirementPolicy.SessionSymmetric;

                if (!localMap.TryGetValue(r.ModId, out ModRegistrationRecord l))
                {
                    if (rRequired)
                    {
                        return (remoteIsHost
                            ? "Required co-op plugin is missing locally: "
                            : "Guest is missing required co-op plugin: ") +
                            ModApiLabel(r) + " v" + r.ModVersion + " (schema " + r.SchemaVersion + ").";
                    }
                    continue;
                }

                if (!ModApiRuntime.ClassicFixtureRowsMatch(l, r))
                    return "Classic fixture capability or release version differs for " + ModApiLabel(r) + ".";

                bool lRequired = l.Requirement == ModRequirementPolicy.WorldCritical ||
                                 l.Requirement == ModRequirementPolicy.SessionSymmetric;
                if (rRequired || lRequired)
                {
                    if (l.Requirement != r.Requirement ||
                        l.SchemaVersion != r.SchemaVersion ||
                        l.ConfigFingerprint != r.ConfigFingerprint ||
                        l.PrefabFingerprint != r.PrefabFingerprint)
                    {
                        return "Co-op plugin policy, schema, config, or prefab mismatch for " + ModApiLabel(r) +
                               " (remote " + r.Requirement + "/s" + r.SchemaVersion + "/c" + r.ConfigFingerprint + "/p" + r.PrefabFingerprint +
                               ", local " + l.Requirement + "/s" + l.SchemaVersion + "/c" + l.ConfigFingerprint + "/p" + l.PrefabFingerprint + ").";
                    }
                }
            }

            for (int i = 0; i < local.Length; i++)
            {
                ModRegistrationRecord l = local[i];
                if (l == null || l.ModId == 0u) continue;
                bool lRequired = l.Requirement == ModRequirementPolicy.WorldCritical ||
                                 l.Requirement == ModRequirementPolicy.SessionSymmetric;
                if (lRequired && !remoteMap.ContainsKey(l.ModId))
                {
                    return (remoteIsHost
                        ? "Host does not have required co-op plugin: "
                        : "Guest does not have required co-op plugin: ") +
                        ModApiLabel(l) + " v" + l.ModVersion + " (schema " + l.SchemaVersion + ").";
                }
            }

            return null;
        }

        private static string CheckRequiredSimulation(ModManifestMsg message, List<ModDiff> diffs, List<ModSetting> localSettings)
        {
            foreach (var mod in SimulationRequirements)
            {
                string hostBuild = ModCatalog.SettingValue(message.Settings, mod.Guid, RequiredSimulationSection, RequiredBuildKey);
                bool hostReady = (message.Features & mod.Feature) != 0;
                bool localPresent = TryRequiredSimulation(mod, out var local);
                if (!hostReady && string.IsNullOrEmpty(hostBuild))
                {
                    if (localPresent) return mod.Name + " changes this world's simulation. Install it on the host too or remove it here, then restart.";
                    continue;
                }
                if (!localPresent) return "This world requires the host's " + mod.Name + " package. Install it and restart.";
                if ((LocalFeatures & mod.Feature) == 0) return "The local " + mod.Name + " co-op adapter did not start. Check the installed version and game log.";
                foreach (var diff in diffs)
                {
                    if (diff.Kind != ModDiffKind.Same && Array.Exists(diff.Entry.Plugins,
                        plugin => string.Equals(plugin.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase)))
                        return string.IsNullOrEmpty(diff.Detail)
                            ? "The host and guest need matching " + mod.Name + " packages. Install the host's package and restart."
                            : "The host and guest need matching " + mod.Name + " packages (" + diff.Detail + "). Install the host's package and restart.";
                }
                string localBuild;
                try { localBuild = BuildSignature(local); }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
                {
                    Plugin.Logger.LogWarning("[Mods] Could not verify local " + mod.Name + ": " + e.Message);
                    return "Could not verify local " + mod.Name + " (" + e.Message + "). Check the installed package and restart.";
                }
                if (!hostReady || !string.Equals(hostBuild, localBuild, StringComparison.Ordinal))
                    return "The host and guest need matching " + mod.Name + " plugin builds. Install the host's package and restart.";
                if (mod.Feature == ModFeatures.Climate)
                {
                    string problem = ModCatalog.ClimateSettingsProblem(message.Settings, localSettings);
                    if (problem != null) return problem;
                }
            }
            return null;
        }

        private static ModFeatures LocalFeatures =>
            WorldContentCompat.Features |
            (ClotheslineCompat.Ready ? ModFeatures.Clothesline : ModFeatures.None) |
            (MissionReworkCompat.Ready ? ModFeatures.MissionRework : ModFeatures.None) |
            (EconomyOverhaulCompat.TraderVisualsReady ? ModFeatures.EoTraderVisual124 : ModFeatures.None) |
            (EconomyOverhaulCompat.TraderFleetReady ? ModFeatures.EoTraderFleet124 : ModFeatures.None) |
            (EconomyOverhaulCompat.CargoConditionReady ? ModFeatures.EconomyCargoCondition124 : ModFeatures.None) |
            (EconomyOverhaulCompat.OfficeWagesReady ? ModFeatures.EconomyOfficeActions124 : ModFeatures.None) |
            (EconomyOverhaulCompat.Present ? ModFeatures.EconomyOverhaul : ModFeatures.None) |
            (EconomyOverhaulCompat.TradeSalesOn ? ModFeatures.EconomyTradeSales : ModFeatures.None) |
            (EconomyOverhaulCompat.MarketsOn ? ModFeatures.SharedMarkets : ModFeatures.None) |
            (ShipyardExpansionRig.Present ? ModFeatures.ShipyardExpansion : ModFeatures.None) |
            (HooksHangMoreCompat.SyncEnabled ? ModFeatures.HooksHangMore : ModFeatures.None) |
            (SailDamageCompat.SyncEnabled ? ModFeatures.SailDamage : ModFeatures.None) |
            (FurstMateCompat.SyncEnabled ? ModFeatures.FurstMate : ModFeatures.None) |
            (PostalExpansionCompat.SyncEnabled ? ModFeatures.PostalExpansion : ModFeatures.None) |
            BetterStovesCompat.Feature |
            (BoatColorsCompat.SyncEnabled ? ModFeatures.BoatColors : ModFeatures.None) |
            (TentandPlankCompat.SyncEnabled ? ModFeatures.TentandPlank : ModFeatures.None) |
            (SailorsKeepsakesCompat.SyncEnabled ? ModFeatures.SailorsKeepsakes : ModFeatures.None) |
            (PlayerHomeCompat.SyncEnabled ? ModFeatures.PlayerHome : ModFeatures.None) |
            (BetterNpcBoatsCompat.SyncEnabled ? ModFeatures.BetterNpcBoats : ModFeatures.None) |
            (RandomEncountersCompat.SyncEnabled ? ModFeatures.RandomEncounters : ModFeatures.None) |
            (LeopardCompat.SyncEnabled ? ModFeatures.Leopard : ModFeatures.None) |
            (BetterFishingCompat.Ready ? ModFeatures.BetterFishing : ModFeatures.None) |
            (BetterStormCompat.Ready ? ModFeatures.BetterStorm : ModFeatures.None) |
            (AlarmClockCompat.Ready ? ModFeatures.AlarmClock : ModFeatures.None) |
            (ClimateCompat.Ready ? ModFeatures.Climate : ModFeatures.None) |
            (ThrowingHooksCompat.Ready ? ModFeatures.ThrowingHooks : ModFeatures.None) |
            (SailCustomizationCompat.Ready ? ModFeatures.SailCustomization : ModFeatures.None) |
            (RadioCompat.Ready ? ModFeatures.SailwindRadio : ModFeatures.None) |
            (CustomPaintingsCompat.Ready ? ModFeatures.CustomPaintings : ModFeatures.None) |
            (SeaLifeCompat.Enabled ? ModFeatures.SeaLife : ModFeatures.None) |
            (EconomicEventsCompat.Ready ? ModFeatures.EconomicEvents : ModFeatures.None) |
            (BetterTradeBookCompat.Ready ? ModFeatures.BetterTradeBook : ModFeatures.None) |
            ModFeatures.VirtualCrewTrade;

        private static bool HasPlugin(List<LoadedPlugin> plugins, string guid)
        {
            foreach (LoadedPlugin plugin in plugins)
                if (string.Equals(plugin.Guid, guid, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private void AppendSettings(StringBuilder text)
        {
            if (_economyOnlyHere)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append("Economy Overhaul is installed here but not on the host: it will treat the host's world as a " +
                            "first installation (market stock cleared, a preparation before play). Disable it to play this world as the host has it.");
            }
            if (_settingDiffs.Count == 0) return;
            if (text.Length > 0) text.Append('\n');
            text.Append("Settings that change the shared world differ from the host's (change them in BepInEx/config):");
            foreach (ModSettingDiff diff in _settingDiffs)
                text.Append("\n  ~ ").Append(ModCatalog.DescribeSetting(diff));
        }

        private static string DescribeValues(ModSetting[] settings)
        {
            var parts = new string[settings.Length];
            for (int i = 0; i < settings.Length; i++)
                parts[i] = settings[i].Guid + " [" + settings[i].Section + "] " + settings[i].Key + "=" + settings[i].Value;
            return string.Join("; ", parts);
        }

        /// <summary>This machine's values of <see cref="ModCatalog.SimulationSettings"/> for the plugins
        /// that are loaded. Read through each plugin's own config by section and key; no reference to
        /// the mods themselves. An entry that cannot be read is left out and logged.</summary>
        internal static List<ModSetting> ReadSettings(string role, bool classicEconomy = false)
        {
            var list = new List<ModSetting>();
            if (role == "Host")
            {
                if (ScrambledSeasCompat.WorldRegionFingerprint is string regions)
                    list.Add(new ModSetting { Guid = ModCatalog.ScrambledSeasGuid, Section = ModCatalog.RegionsSection, Key = ModCatalog.RegionsKey, Value = regions });
                if ((BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(ModCatalog.ShipShuffleGuid) ||
                     GameState.modData?.ContainsKey(ShipShuffleCompat.SaveKey) == true) && ShipShuffleCompat.HostEnabled is bool enabled)
                    list.Add(new ModSetting { Guid = ModCatalog.ShipShuffleGuid, Section = ShipShuffleCompat.Section, Key = ShipShuffleCompat.Key, Value = enabled.ToString() });
            }
            ReadSettingRules(ModCatalog.SimulationSettings, role, list);
            if (classicEconomy)
                ReadSettingRules(ModCatalog.ClassicEconomySettings, role, list, skipKnown: true);
            return list;
        }

        private static void ReadSettingRules(ModSettingRule[] rules, string role, List<ModSetting> list, bool skipKnown = false)
        {
            foreach (ModSettingRule rule in rules)
            {
                if (role == "Host" && rule.Guid == ModCatalog.ShipShuffleGuid) continue;
                if (skipKnown && ModCatalog.SettingValue(list, rule.Guid, rule.Section, rule.Key) != null) continue;
                try
                {
                    if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(rule.Guid, out BepInEx.PluginInfo info)) continue;
                    var config = info?.Instance != null ? info.Instance.Config : null;
                    var key = new BepInEx.Configuration.ConfigDefinition(rule.Section, rule.Key);
                    if (config == null || !config.ContainsKey(key))
                    {
                        Plugin.Logger.LogWarning("[Mods] role=" + role + " " + rule.Mod + " is loaded but its setting [" +
                                                 rule.Section + "] " + rule.Key + " was not found; it is not compared");
                        continue;
                    }
                    list.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key,
                                              Value = config[key].GetSerializedValue() ?? "" });
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[Mods] role=" + role + " could not read " + rule.Mod + " [" + rule.Section +
                                             "] " + rule.Key + ": " + e.Message);
                }
            }
        }

        private static string Names(ModEntry[] mods)
        {
            var names = new string[mods.Length];
            for (int i = 0; i < mods.Length; i++) names[i] = mods[i].DisplayName;
            return string.Join(", ", names);
        }

#if !THUNDERSTORE
        private static string Megabytes(long bytes) =>
            (bytes / (1024f * 1024f)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
#endif

        // Loader

        internal static List<LoadedPlugin> LoadedPlugins()
        {
            var list = new List<LoadedPlugin>();
            foreach (var pair in BepInEx.Bootstrap.Chainloader.PluginInfos)
            {
                BepInEx.PluginInfo info = pair.Value;
                if (info == null || info.Metadata == null || string.IsNullOrEmpty(info.Location)) continue;
                list.Add(new LoadedPlugin
                {
                    Guid = info.Metadata.GUID ?? "",
                    Name = info.Metadata.Name ?? "",
                    Version = info.Metadata.Version != null ? info.Metadata.Version.ToString() : "",
                    Location = info.Location,
                });
            }
            return list;
        }

        /// <summary>GUIDs that are never listed, compared or offered: this mod itself and the
        /// personal ones named in the config (a UI translator is nobody else's business).</summary>
        internal static List<string> Excluded()
        {
            var list = new List<string>(BuiltInExcludes);
            string configured = Plugin.Cfg.ModSyncExclude.Value ?? "";
            foreach (string part in configured.Split(',', ';', ' ', '\t'))
                if (part.Length > 0) list.Add(part);
            return list;
        }
    }
}
