using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private bool IsAcceptedBubblePeerMessage(INetMessage msg)
        {
            switch (msg)
            {
                case PlayerStateMsg ps: return Bubbles.HasMember(ps.NetId);
                case BeltStateMsg bs: return Bubbles.HasMember(bs.NetId);
                case PlayerSoundMsg snd: return Bubbles.HasMember(snd.ActorNetId);
                case ChartCursorMsg cc: return Bubbles.HasMember(cc.ActorNetId);
                case CrewNoteMsg cn: return Bubbles.HasMember(cn.Actor);
                case VoiceDataMsg vd: return Bubbles.HasMember(vd.SpeakerNetId);
                default: return true;
            }
        }

        private ModCapabilityEntry[] GetLocalCapabilities()
        {
            if (_cachedCapabilities == null)
                _cachedCapabilities = CollectCapabilitiesWithRuntimeFlags();
            return _cachedCapabilities;
        }

        private static ModCapabilityEntry[] CollectCapabilitiesWithRuntimeFlags()
        {
            return DedicatedModCapabilities.CollectLocalCapabilities(null, ResolveLiveRuntimeFeatureFlags);
        }

        private static ulong ResolveLiveRuntimeFeatureFlags(string guid, ulong baseFlags)
        {
            // Installed is not the same as a successfully patched live adapter.
            if (((ulong)DedicatedModCapabilities.FeatureFlagsForGuid(guid) & (ulong)BubbleAssignMsg.ProducerMask) != 0)
            {
                try
                {
                    if (string.Equals(guid, SeaLifeCompat.Guid, StringComparison.OrdinalIgnoreCase))
                        return SeaLifeCompat.Enabled ? (ulong)ModFeatures.SeaLife : 0UL;
                    if (string.Equals(guid, BetterNpcBoatsCompat.Guid, StringComparison.OrdinalIgnoreCase))
                        return BetterNpcBoatsCompat.SyncEnabled ? (ulong)ModFeatures.BetterNpcBoats : 0UL;
                    if (string.Equals(guid, RandomEncountersCompat.Guid, StringComparison.OrdinalIgnoreCase))
                        return RandomEncountersCompat.SyncEnabled ? (ulong)ModFeatures.RandomEncounters : 0UL;
                }
                catch { return 0UL; }
            }
            try
            {
                if (string.Equals(guid, EconomyOverhaulCompat.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    if (!EconomyOverhaulCompat.Present) return 0UL;
                    if (EconomyOverhaulCompat.OfficeWagesReady)
                        baseFlags |= (ulong)ModFeatures.EconomyOfficeActions124;
                    if (EconomyOverhaulCompat.OfficeWagesTransactionReady)
                        baseFlags |= (ulong)OfficeWagesReceipt.Feature;
                    if (EconomyOverhaulCompat.NativeCargoQuotesReady)
                        baseFlags |= (ulong)ModFeatures.EconomyNativeQuotes124;
                    if (EconomyOverhaulCompat.NativeMarketContinuationReady)
                        baseFlags |= (ulong)ModFeatures.EoMarketContinuation124;
                    if (EconomyOverhaulCompat.TraderVisualsReady)
                        baseFlags |= (ulong)ModFeatures.EoTraderVisual124;
                    if (EconomyOverhaulCompat.TraderFleetReady && EconomyOverhaulCompat.NativeMarketContinuationReady &&
                        NativeSailwindBuild.ObservedExactProfile?.Supports(SailwindBuildCapability.EconomyTraderFleet) == true)
                        baseFlags |= (ulong)ModFeatures.EoTraderFleet124;
                    if (EconomyOverhaulCompat.CargoConditionReady)
                        baseFlags |= (ulong)ModFeatures.EconomyCargoCondition124;
                    if (EconomyOverhaulCompat.TradeSalesOn)
                        baseFlags |= (ulong)ModFeatures.EconomyTradeSales;
                    if (EconomyOverhaulCompat.FinanceReady)
                    {
                        baseFlags |= (ulong)ModFeatures.DedicatedFinancedCargo124;
                        if (EconomyOverhaulCompat.AtomicCreditReady)
                            baseFlags |= (ulong)ModFeatures.AtomicCargoCredit124;
                        if (EconomyOverhaulCompat.NativeCargoQuotesReady)
                            baseFlags |= (ulong)(ModFeatures.EconomyNativeCredit124 | ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1);
                    }
                    if (EconomyOverhaulCompat.MarketsOn)
                        baseFlags |= (ulong)ModFeatures.SharedMarkets;
                    return baseFlags;
                }
                if (string.Equals(guid, BetterStovesCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return BetterStovesCompat.SyncEnabled ? (ulong)(BetterStovesCompat.Feature |
                        (GalleyPotCompat.Qualified ? ModFeatures.GalleyPotV1 : ModFeatures.None)) : 0UL;
                if (string.Equals(guid, WorldContentCompat.BetterPortsGuid, StringComparison.OrdinalIgnoreCase))
                    return BetterPortsDockSync.Ready ? (ulong)ModFeatures.BetterPorts : 0UL;
                if (string.Equals(guid, RadioCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return RadioCompat.Ready ? (ulong)ModFeatures.SailwindRadio : 0UL;
                if (string.Equals(guid, CustomPaintingsCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return CustomPaintingsCompat.Ready ? (ulong)ModFeatures.CustomPaintings : 0UL;
                if (string.Equals(guid, "com.nandbrew.shipyardexpansion", StringComparison.OrdinalIgnoreCase))
                    return ShipyardExpansionRig.Present ? (ulong)ModFeatures.ShipyardExpansion : 0UL;
                if (string.Equals(guid, HooksHangMoreCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return HooksHangMoreCompat.SyncEnabled ? (ulong)ModFeatures.HooksHangMore : 0UL;
                if (string.Equals(guid, SailDamageCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return SailDamageCompat.SyncEnabled ? (ulong)ModFeatures.SailDamage : 0UL;
                if (string.Equals(guid, FurstMateCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return FurstMateCompat.SyncEnabled ? (ulong)ModFeatures.FurstMate : 0UL;
                if (string.Equals(guid, PostalExpansionCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return PostalExpansionCompat.SyncEnabled ? (ulong)ModFeatures.PostalExpansion : 0UL;
                if (string.Equals(guid, BoatColorsCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return BoatColorsCompat.SyncEnabled ? (ulong)ModFeatures.BoatColors : 0UL;
                if (string.Equals(guid, TentandPlankCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return TentandPlankCompat.SyncEnabled ? (ulong)ModFeatures.TentandPlank : 0UL;
                if (string.Equals(guid, SailorsKeepsakesCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return (ulong)((SailorsKeepsakesCompat.SyncEnabled ? ModFeatures.SailorsKeepsakes : ModFeatures.None) |
                        (SailorsKeepsakesCompat.FireflyVisualReady ? ModFeatures.KeepsakesFireflyVisual : ModFeatures.None));
                if (string.Equals(guid, PlayerHomeCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return PlayerHomeCompat.SyncEnabled ? (ulong)ModFeatures.PlayerHome : 0UL;
                if (string.Equals(guid, LeopardCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return LeopardCompat.SyncEnabled ? (ulong)ModFeatures.Leopard : 0UL;
                if (string.Equals(guid, BetterFishingCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return BetterFishingCompat.Ready ? (ulong)ModFeatures.BetterFishing : 0UL;
                if (string.Equals(guid, BetterStormCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return BetterStormCompat.Ready ? (ulong)ModFeatures.BetterStorm : 0UL;
                if (string.Equals(guid, AlarmClockCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return AlarmClockCompat.Ready ? (ulong)ModFeatures.AlarmClock : 0UL;
                if (string.Equals(guid, ClimateCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return ClimateCompat.Ready ? (ulong)ClimateStateMsg.LeaseFeature : 0UL;
                if (string.Equals(guid, ThrowingHooksCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return ThrowingHooksCompat.Ready ? (ulong)ModFeatures.ThrowingHooks : 0UL;
                if (string.Equals(guid, SailCustomizationCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return SailCustomizationCompat.Ready ? (ulong)ModFeatures.SailCustomization : 0UL;
                if (string.Equals(guid, ClotheslineCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return ClotheslineCompat.Ready ? (ulong)ModFeatures.Clothesline : 0UL;
                if (string.Equals(guid, MissionReworkCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return MissionReworkCompat.Ready ? (ulong)ModFeatures.MissionRework : 0UL;
                if (string.Equals(guid, BetterTradeBookCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return BetterTradeBookCompat.Ready ? (ulong)ModFeatures.BetterTradeBook : 0UL;
                if (string.Equals(guid, EconomicEventsCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return EconomicEventsCompat.Ready ? (ulong)ModFeatures.EconomicEvents : 0UL;
                if (string.Equals(guid, VirtualCrewCompat.PluginGuid, StringComparison.OrdinalIgnoreCase))
                    return VirtualCrewCompat.IsInstalled ? (ulong)ModFeatures.VirtualCrewTrade : 0UL;
                if (string.Equals(guid, WorldContentCompat.GaffPackGuid, StringComparison.OrdinalIgnoreCase))
                    return (WorldContentCompat.Features & ModFeatures.CrystalIslesGaff) != 0 ? (ulong)ModFeatures.CrystalIslesGaff : 0UL;
                if (string.Equals(guid, BetterStovesCompat.VittlesGuid, StringComparison.OrdinalIgnoreCase))
                    return VittlesCompat.Ready ? (ulong)ModFeatures.VittlesSoup : 0UL;
                if (string.Equals(guid, KemyFurnitureCompat.Guid, StringComparison.OrdinalIgnoreCase))
                    return (ulong)KemyFurnitureProtocol.LocalFeature;
            }
            catch { return 0UL; }
            return baseFlags;
        }

        public string ResolveOnlinePlayerName(uint netId)
        {
            if (netId == 0u) return null;
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null) return null;
            if (roster.OnlinePlayers != null)
            {
                for (int i = 0; i < roster.OnlinePlayers.Length; i++)
                {
                    if (roster.OnlinePlayers[i] != null &&
                        roster.OnlinePlayers[i].NetId == netId &&
                        !string.IsNullOrEmpty(roster.OnlinePlayers[i].Name))
                    {
                        return roster.OnlinePlayers[i].Name;
                    }
                }
            }
            if (roster.Members != null)
            {
                for (int i = 0; i < roster.Members.Length; i++)
                {
                    if (roster.Members[i] != null &&
                        roster.Members[i].OnlineNetId == netId &&
                        !string.IsNullOrEmpty(roster.Members[i].Name))
                    {
                        return roster.Members[i].Name;
                    }
                }
            }
            return null;
        }

        private static void NotifyCrewRosterTransitions(CrewRosterStateMsg prev, CrewRosterStateMsg next)
        {
            if (next == null) return;
            if (next.PendingInvites != null)
            {
                for (int i = 0; i < next.PendingInvites.Length; i++)
                {
                    CrewInviteDto inv = next.PendingInvites[i];
                    if (inv == null) continue;
                    bool alreadyKnown = false;
                    if (prev?.PendingInvites != null)
                    {
                        for (int j = 0; j < prev.PendingInvites.Length; j++)
                        {
                            if (prev.PendingInvites[j] != null && prev.PendingInvites[j].InviteId == inv.InviteId)
                            {
                                alreadyKnown = true;
                                break;
                            }
                        }
                    }
                    if (!alreadyKnown)
                    {
                        string fromName = string.IsNullOrEmpty(inv.FromPlayerName) ? "Captain" : inv.FromPlayerName;
                        string crewTitle = string.IsNullOrEmpty(inv.CrewName) ? "Crew" : inv.CrewName;
                        CoopBehaviour coop = CoopBehaviour.Instance;
                        if (coop != null)
                            coop.ShowToast("Crew invite from " + fromName + " for \"" + crewTitle + "\". Open Esc -> Co-op -> Crew.", 7f);
                    }
                }
            }

            if (prev == null) return;

            CoopBehaviour toastCoop = CoopBehaviour.Instance;
            if (toastCoop == null) return;

            if (prev.CrewId != next.CrewId)
            {
                if (next.IsSoloCrew)
                    toastCoop.ShowToast("Returned to solo crew.", 5f);
                else
                    toastCoop.ShowToast("Joined crew \"" + (string.IsNullOrEmpty(next.CrewName) ? "Crew" : next.CrewName) + "\"." +
                        (prev.IsSoloCrew && prev.SoloMissions > 0 ? " Solo missions cancelled." : ""), 5f);
            }
            else if (next.LocalPlayerId != Guid.Empty &&
                     prev.LeaderPlayerId != next.LeaderPlayerId &&
                     next.LeaderPlayerId == next.LocalPlayerId &&
                     !next.IsSoloCrew)
            {
                toastCoop.ShowToast("You are now the leader of \"" + (string.IsNullOrEmpty(next.CrewName) ? "Crew" : next.CrewName) + "\".", 5f);
            }
            else if (prev.UseSharedTreasury != next.UseSharedTreasury && !next.IsSoloCrew)
            {
                toastCoop.ShowToast(next.UseSharedTreasury
                    ? "Crew treasury mode set to Shared."
                    : "Crew treasury mode set to Personal.", 5f);
            }
        }

        private long _automaticEmbeddedSpawnTicket;

        // The sole typed host option is an explicit capability from the chosen,
        // authenticated server. Never infer Embedded from a LAN address, Steam
        // friend, host name or the normal list of vessel/region choices.
        private static bool TryGetEmbeddedHostSpawnOption(SpawnOptionsMsg packet, out SpawnOptionDto selected, out bool malformed)
        {
            selected = null;
            malformed = false;
            var options = packet?.Options;
            if (options == null) return false;
            bool advertised = false;
            foreach (var option in options)
                if (option?.Kind == SpawnOptionDto.KindEmbeddedHost) advertised = true;
            if (!advertised) return false;
            var candidate = options.Length == 1 ? options[0] : null;
            if (candidate == null || candidate.Kind != SpawnOptionDto.KindEmbeddedHost ||
                candidate.OptionId != 1 || packet.DefaultRegion > 2 || candidate.Region != packet.DefaultRegion ||
                candidate.VesselId != Guid.Empty || candidate.BoatIndex != 0)
            {
                malformed = true;
                return false;
            }
            selected = candidate;
            return true;
        }

        // Reuse the normal T21 typed payload and local-journal lifecycle; do
        // not deserialize the old save on the server, or transmit the file.
        private bool TrySelectEmbeddedHostSpawn(SpawnOptionDto option, out string failure)
        {
            failure = "";
            if (!_joinAttempt.Pending || JoinTicket <= 0 ||
                _automaticEmbeddedSpawnTicket == JoinTicket || State != DedicatedClientState.WaitingSpawnSelection ||
                !TryGetEmbeddedHostSpawnOption(PendingSpawnOptions, out var selected, out _) ||
                !ReferenceEquals(option, selected))
            {
                failure = "The host's automatic spawn selection is no longer current.";
                return false;
            }
            // One automatic choice per exact join, even if a stale packet or
            // callback is received. On a new join the server decides whether
            // the prior WAL commit completed, exactly as with ordinary T21.
            _automaticEmbeddedSpawnTicket = JoinTicket;
            try
            {
                if (PendingSpawnOptions.AllowOldCharacters)
                {
                    var profile = PendingLegacyProfile;
                    if (profile == null || profile.Status == LegacyGuestProfileStatus.Unreadable)
                    {
                        failure = LegacyGuestCharacter.FormatUnreadableMessage(profile?.Error);
                        return false;
                    }
                    if (profile.Status == LegacyGuestProfileStatus.Readable)
                    {
                        if (profile.UnknownBeltItems?.Length > 0)
                        {
                            failure = "Your earlier character was not imported. The world did not advertise every belt item: " +
                                LegacyGuestCharacter.FormatUnknownItems(profile) +
                                ". " + (string.IsNullOrEmpty(option.Subtitle) ? "Match the installed items and world catalog, then reconnect." : option.Subtitle);
                            return false;
                        }
                        if (!ChooseBringLegacyCharacter())
                        {
                            failure = "Your earlier co-op character could not be prepared for this hosted game.";
                            return false;
                        }
                    }
                    else if (profile.Status != LegacyGuestProfileStatus.Missing)
                    {
                        failure = "The earlier co-op character has an invalid read result.";
                        return false;
                    }
                }
                if (!SelectSpawnOption(option))
                {
                    failure = "The hosted game could not start the guest character.";
                    return false;
                }
            }
            catch (Exception)
            {
                failure = "Your earlier co-op character could not be prepared for this hosted game.";
                return false;
            }
            return true;
        }

        internal bool ChooseBringLegacyCharacter()
        {
            if (!NeedsLegacyProfileDecision ||
                PendingLegacyProfile == null ||
                PendingLegacyProfile.Status != LegacyGuestProfileStatus.Readable ||
                PendingLegacyProfile.Payload == null)
                return false;
            PendingLegacyDecision = LegacyProfileDecision.BringIt;
            Bootstrap.BindLegacyGuestPersonalSource(
                PendingLegacyProfile.PersonalSource, WorldId, WorldEpoch, PlayerId, ReadNativeQuestLength());
            return true;
        }

        internal bool ChooseStartNewCharacter()
        {
            if (!NeedsLegacyProfileDecision)
                return false;
            PendingLegacyDecision = LegacyProfileDecision.StartNew;
            Bootstrap.ClearLegacyGuestPersonalSource(WorldId, WorldEpoch, PlayerId);
            return true;
        }

        private static int ReadNativeQuestLength()
        {
            try { return Quests.instance?.currentQuests?.Length ?? 0; }
            catch { return 0; }
        }

        internal bool SelectSpawnOption(SpawnOptionDto opt)
        {
            if (opt == null || State != DedicatedClientState.WaitingSpawnSelection || NeedsLegacyProfileDecision)
                return false;

            LegacyCharacterImportDto legacyPayload = null;
            if (PendingLegacyDecision == LegacyProfileDecision.BringIt &&
                PendingLegacyProfile != null &&
                PendingLegacyProfile.Status == LegacyGuestProfileStatus.Readable &&
                PendingLegacyProfile.Payload != null)
            {
                legacyPayload = PendingLegacyProfile.Payload.Clone();
                Bootstrap.BindLegacyGuestPersonalSource(
                    PendingLegacyProfile.PersonalSource, WorldId, WorldEpoch, PlayerId, ReadNativeQuestLength());
            }
            else
            {
                Bootstrap.ClearLegacyGuestPersonalSource(WorldId, WorldEpoch, PlayerId);
            }

            PendingSpawnOptions = null;
            PendingLegacyProfile = null;
            PendingLegacyDecision = LegacyProfileDecision.NotApplicable;
            State = DedicatedClientState.LoadingBootstrap;
            Telemetry.MarkSpawnChoiceSelected(JoinTicket);
            Send(new SpawnSelectMsg
            {
                OptionId = EmbeddedLegacyBeltWire.SelectionId(opt, legacyPayload != null),
                Kind = opt.Kind,
                Region = opt.Region,
                VesselId = opt.VesselId,
                LegacyCharacter = legacyPayload,
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        internal void SendCrewAction(CrewActionRequestMsg msg)
        {
            if (msg == null || State != DedicatedClientState.Playing)
                return;
            Send(msg, DeliveryMethod.ReliableOrdered);
        }

        internal bool IsLeaderInSameCrew()
        {
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null || roster.CrewMode == 1)
                return true;
            if (_authority.IsBubbleLeader)
                return true;
            uint leaderNetId = _authority.LeaderNetId;
            if (leaderNetId == 0u || roster.Members == null)
                return false;
            for (int i = 0; i < roster.Members.Length; i++)
            {
                CrewMemberDto m = roster.Members[i];
                if (m != null && m.Online && m.OnlineNetId == leaderNetId)
                    return true;
            }
            return false;
        }

        internal bool TryGetBoatOwner(ushort boatIndex, out BoatCrewOwnerDto owner)
        {
            owner = null;
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null || roster.BoatOwners == null || boatIndex == 0 || boatIndex == BoatLocator.NoBoat)
                return false;
            BoatLocator.TryGetVesselRoot(boatIndex, out ushort rootIndex, out _);
            for (int i = 0; i < roster.BoatOwners.Length; i++)
            {
                BoatCrewOwnerDto candidate = roster.BoatOwners[i];
                if (candidate == null) continue;
                if (candidate.BoatIndex == boatIndex)
                {
                    owner = candidate;
                    return true;
                }
                if (rootIndex != BoatLocator.NoBoat && candidate.BoatIndex == rootIndex) owner = candidate;
            }
            return owner != null;
        }

        internal bool CanInteractWithBoat(ushort boatIndex)
        {
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null || roster.CrewMode == 1)
                return true;
            if (!TryGetBoatOwner(boatIndex, out BoatCrewOwnerDto owner))
            {
                if (!roster.LockVesselsToCrew ||
                    !BoatLocator.TryGetVesselRoot(boatIndex, out ushort rootIndex, out bool purchased) || !purchased)
                    return true;
                if (State == DedicatedClientState.Playing && Time.unscaledTime >= _nextVesselRosterRequestAt)
                {
                    _nextVesselRosterRequestAt = Time.unscaledTime + 1.5f;
                    SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.RequestVesselRoster, TargetBoatIndex = rootIndex });
                }
                return false;
            }
            if (owner.PrivateControls) return owner.IsPersonalOwner;
            if (!roster.LockVesselsToCrew || owner.OwnerCrewId == Guid.Empty)
                return true;
            return owner.OwnerCrewId == roster.CrewId;
        }

        internal bool CanRefitBoat(ushort boatIndex, out bool lockedToPersonalOwner, out bool waitingForOwnership)
        {
            lockedToPersonalOwner = false;
            waitingForOwnership = false;
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null)
            {
                waitingForOwnership = true;
                return false;
            }
            if (roster.CrewMode == 1)
                return true;

            if (TryGetBoatOwner(boatIndex, out BoatCrewOwnerDto owner))
            {
                if (owner.OwnerCrewId == Guid.Empty)
                    return true;
                if (owner.OwnerCrewId != roster.CrewId)
                    return false;
                if (owner.PrivateControls && !owner.IsPersonalOwner)
                {
                    lockedToPersonalOwner = true;
                    return false;
                }
                return true;
            }

            if (Bubbles != null && Bubbles.TryGetKnownVesselState(boatIndex, out VesselManifestDto known))
            {
                if (known.OwnerCrewId == Guid.Empty)
                    return true;
                if (known.OwnerCrewId != roster.CrewId)
                    return false;
            }

            if (!BoatLocator.TryGetVesselRoot(boatIndex, out ushort rootIndex, out bool purchased) || !purchased)
                return true;
            if (State == DedicatedClientState.Playing && Time.unscaledTime >= _nextVesselRosterRequestAt)
            {
                _nextVesselRosterRequestAt = Time.unscaledTime + 1.5f;
                SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.RequestVesselRoster, TargetBoatIndex = rootIndex });
            }
            waitingForOwnership = true;
            return false;
        }
    }
}
