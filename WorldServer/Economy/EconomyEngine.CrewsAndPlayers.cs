using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        public PlayerRecord EnsurePlayerCreated(
            Guid playerId,
            string name,
            string avatar,
            long nowUtcMs,
            bool sharedTreasuryDefault = false,
            bool deferStarterGrant = false) =>
            EnsurePlayerCreatedCore(playerId, name, avatar, nowUtcMs, sharedTreasuryDefault, deferStarterGrant, false);

        internal PlayerRecord EnsureAuthenticatedPlayerCreated(Guid playerId, string name, string avatar,
            long nowUtcMs, bool sharedTreasuryDefault, bool deferStarterGrant) =>
            EnsurePlayerCreatedCore(playerId, name, avatar, nowUtcMs, sharedTreasuryDefault, deferStarterGrant, true);

        private PlayerRecord EnsurePlayerCreatedCore(Guid playerId, string name, string avatar, long nowUtcMs,
            bool sharedTreasuryDefault, bool deferStarterGrant, bool authenticated)
        {
            PlayerRecord created;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (_db.Players.TryGetValue(playerId, out PlayerRecord existing))
                {
                    if (!string.IsNullOrEmpty(name)) existing.Name = name;
                    if (!string.IsNullOrEmpty(avatar)) existing.Avatar = avatar;
                    return existing;
                }

                Guid deterministicCrewId = Guid.Empty;
                if (sharedTreasuryDefault)
                {
                    foreach (var existingCrew in _db.Crews.Values)
                    {
                        if (existingCrew.IsGlobalSingleCrew)
                        {
                            deterministicCrewId = existingCrew.CrewId;
                            break;
                        }
                    }
                }
                if (deterministicCrewId == Guid.Empty)
                    deterministicCrewId = Guid.NewGuid();

                // A fresh one-player crew owns nothing; no other receiver sees its
                // deferred profile before admission. Shared crew membership, any
                // starter currency, or a plugin observer is not this private edit.
                bool privateDeferredProfile = authenticated && playerId != Guid.Empty && deferStarterGrant &&
                    !IsSingleCrewMode && !sharedTreasuryDefault && !_db.Crews.ContainsKey(deterministicCrewId) &&
                    !_replayingWal && string.IsNullOrEmpty(AmbientPluginGuid) &&
                    PluginHooks?.HasPlayerCrewChangeObservers != true;

                ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)10);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(name ?? "");
                    bw.Write(avatar ?? "");
                    bw.Write(sharedTreasuryDefault);
                    bw.Write(deferStarterGrant);
                    bw.Write(deterministicCrewId.ToByteArray());
                });
                created = null;
                _wal.AppendAndApply(new WalRecord
                {
                    OperationId = nextOpId,
                    OpKind = (ushort)WalOpKind.PlayerCreate,
                    PlayerId = playerId,
                    ClientRequestGuid = Guid.Empty,
                    UtcMs = nowUtcMs,
                    Facts = facts,
                }, op =>
                {
                    created = _db.GetOrCreatePlayerWithOptions(playerId, name, avatar, sharedTreasuryDefault, deferStarterGrant, deterministicCrewId);
                    AdvanceOp(op);
                });
                if (privateDeferredProfile && created?.CrewId == deterministicCrewId && _db.LastOperationId == nextOpId)
                    _scopedPrivateJoin?.Record(nextOpId, _db.DomainRevision, playerId);
                if (created != null && created.CrewId != Guid.Empty)
                {
                    crewChange = BuildCrewChangedContext(playerId, created.Name ?? name, Guid.Empty, "", created.CrewId, "player_created");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return created;
        }


        public bool ReconcileWorldForSoloTeamsMode(long nowUtcMs)
        {
            lock (_txLock)
            {
                if (IsSingleCrewMode) return false;
                var globalCrewIds = new List<Guid>();
                foreach (var c in _db.Crews.Values)
                {
                    if (c != null && c.IsGlobalSingleCrew)
                        globalCrewIds.Add(c.CrewId);
                }
                if (globalCrewIds.Count == 0) return false;

                for (int i = 0; i < globalCrewIds.Count; i++)
                {
                    Guid gcid = globalCrewIds[i];
                    CommitCrewMutation(Guid.Empty, CrewMutationSubOp.DemoteGlobalSingleCrew, nowUtcMs, bw =>
                    {
                        bw.Write(gcid.ToByteArray());
                    }, () => ApplyDemoteGlobalSingleCrew(gcid));
                }
                return true;
            }
        }

        public bool ReconcilePlayerForSingleCrewMode(Guid playerId, long nowUtcMs)
        {
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (!IsSingleCrewMode || !_db.Players.TryGetValue(playerId, out PlayerRecord pr))
                    return false;
                CrewRecord global = _db.GetOrCreateGlobalSingleCrew();
                if (pr.CrewId == global.CrewId && global.UseSharedTreasury)
                    return false;
                Guid prevCrewId = pr.CrewId;
                string prevCrewName = _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj) ? (prevCrewObj?.Name ?? "") : "";
                CommitCrewMutation(playerId, CrewMutationSubOp.ReconcileSingleCrewPlayer, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(global.CrewId.ToByteArray());
                }, () => ApplyReconcileSingleCrewPlayer(playerId, global.CrewId));
                if (prevCrewId != pr.CrewId)
                {
                    crewChange = BuildCrewChangedContext(playerId, pr.Name, prevCrewId, prevCrewName, pr.CrewId, "reconcile_single_crew");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool CompleteInitialPlayerSpawn(
            Guid playerId,
            int kind,
            int region,
            Guid requestedVesselId,
            long nowUtcMs,
            out bool createdNewVessel,
            out VesselRecord affectedVessel,
            bool preserveExistingWorldSpawn = false,
            bool claimPrivateImport = false,
            LegacyCharacterImportDto legacyCharacter = null,
            ItemCatalogService itemCatalog = null,
            Func<int, bool> isExtraKnownPrefab = null,
            Guid directedEmbeddedOwner = default,
            Vector3? directedEmbeddedFlightFallback = null, AdminFlightGuestSupport? directedEmbeddedFlightSupport = null,
            bool autoJoinHostCrew = true)
        {
            createdNewVessel = false;
            affectedVessel = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr))
                    return false;
                if (pr.HasCompletedInitialSpawn)
                {
                    if (pr.SupportVesselId != Guid.Empty)
                        _db.Vessels.TryGetValue(pr.SupportVesselId, out affectedVessel);
                    return true;
                }
                if (legacyCharacter != null)
                {
                    if (LegacyCharacterImport.HasImported(_db, playerId))
                        return false;
                    if (!LegacyCharacterImport.Validate(legacyCharacter, out _))
                        return false;
                    if (!WorldContentStarterBeltLedger.HasRoom(_db))
                        return false;
                    claimPrivateImport = false;
                    preserveExistingWorldSpawn = false;
                }

                int clampedRegion = Math.Max(0, Math.Min(2, region));
                WorldDatabase.GetRegionStarterSpec(
                    clampedRegion,
                    out ushort primaryBoatIndex,
                    out Vector3 boatPos,
                    out Quaternion boatRot,
                    out Vector3 dockPos,
                    out Quaternion dockRot,
                    out int[] starterCurrency,
                    out string sceneKey,
                    out _,
                    out _,
                    out _);

                bool isSingle = IsSingleCrewMode;
                Guid allocatedVesselId = Guid.NewGuid();
                ushort allocatedBoatIndex = 0;
                int prefabIdx = primaryBoatIndex;
                Vector3 vesselPos = boatPos;
                Quaternion vesselRot = boatRot;
                bool createVessel = false;
                bool replaceUntouchedStarter = false;
                Guid removeUntouchedStarterId = Guid.Empty;
                bool anchorSet = false;
                float anchorLength = 0f;
                bool needsInitialDockMooring = false;
                bool claimExistingUnowned = false;
                Guid claimVesselId = Guid.Empty;
                bool spawnAboardVessel = false;
                Guid spawnVesselId = Guid.Empty;
                ushort spawnBoatIdx = 0;
                Vector3 spawnPos = dockPos;
                Quaternion spawnRot = dockRot;
                bool claimAllUnowned = false;
                bool markImportedClaimed = false;
                bool grantStarterBoat = false;
                var starterRep = new int[4];
                int[] chosenCurrency = (int[])starterCurrency.Clone();

                int anyOtherSpawned = 0;
                foreach (var other in _db.Players.Values)
                {
                    if (other.PlayerId != playerId && other.HasCompletedInitialSpawn)
                    {
                        anyOtherSpawned = 1;
                        break;
                    }
                }

                bool hasImportedValues = false;
                if (!_db.IsNewWorld && !_db.ImportedCurrencyClaimed)
                {
                    if (_db.ImportedPlayerCurrency != null)
                    {
                        for (int i = 0; i < 4; i++)
                            if (_db.ImportedPlayerCurrency[i] != 0) { hasImportedValues = true; break; }
                    }
                    if (!hasImportedValues && !VanillaOwnerImport.HasPending(_db) && _db.ImportedPlayerReputation != null)
                    {
                        for (int i = 0; i < 4; i++)
                            if (_db.ImportedPlayerReputation[i] != 0) { hasImportedValues = true; break; }
                    }
                }

                var host = HostCrewRecord.Read(_db);
                var privateSpawn = claimPrivateImport && directedEmbeddedOwner == Guid.Empty &&
                    (host == null || host.OwnerPlayerId == playerId)
                    ? VanillaOwnerImport.ReadFreshOrdinarySpawn(_db, playerId) : VanillaOwnerImport.FreshSpawnKind.None;
                if (privateSpawn != VanillaOwnerImport.FreshSpawnKind.None)
                {
                    if (kind != 0 || requestedVesselId != Guid.Empty) return false;
                    // The imported private balance is applied below, once, in the spawn WAL.
                    // Do not seed personal starter funds or overwrite an existing shared treasury.
                    chosenCurrency = new int[4];
                    if (isSingle)
                        foreach (var team in _db.Crews.Values)
                            if (team.IsGlobalSingleCrew)
                            {
                                chosenCurrency = (int[])team.Treasury.Clone();
                                break;
                            }
                    preserveExistingWorldSpawn = false;
                }
                if (directedEmbeddedOwner != Guid.Empty)
                {
                    // The auth path supplied a live exact owner publication, not a
                    // SpawnSelect coordinate. Resolve its current committed support under
                    // this transaction lock, then serialize that concrete anchor in the
                    // same ordinary/legacy spawn WAL record as the rest of the character.
                    if (isSingle || host == null || host.OwnerPlayerId != directedEmbeddedOwner ||
                        host.OwnerPlayerId == playerId || host.CrewId == Guid.Empty ||
                        !_db.Players.TryGetValue(directedEmbeddedOwner, out var hostPlayer) ||
                        !hostPlayer.HasCompletedInitialSpawn || hostPlayer.CrewId != host.CrewId ||
                        !_db.Crews.ContainsKey(host.CrewId))return false;
                    var anchor=directedEmbeddedFlightSupport??new AdminFlightGuestSupport(hostPlayer);
                    spawnPos=anchor.Pos;
                    // Start upright in the chosen native frame rather than copying the host's live facing.
                    spawnRot = Quaternion.identity;
                    bool valid=WorldServerHost.IsReasonablePos(spawnPos)&&spawnPos!=Vector3.zero;
                    if(valid&&anchor.Kind==SupportAnchorKind.Vessel&&spawnPos.sqrMagnitude<10000f&&
                        anchor.Vessel!=Guid.Empty&&_db.Vessels.TryGetValue(anchor.Vessel,out var support)&&
                        !support.IsStored&&support.BoatIndex==anchor.Boat&&support.OwnerCrewId==host.CrewId)
                    {
                        spawnAboardVessel=true;spawnVesselId=support.VesselId;spawnBoatIdx=support.BoatIndex;affectedVessel=support;
                    }
                    else if(!valid||anchor.Kind!=SupportAnchorKind.Shore||
                        anchor.Vessel!=Guid.Empty||anchor.Boat!=0)
                    {
                        // Only the verified current airborne owner admission path
                        // supplies a server-selected fallback. Ordinary joins are unchanged.
                        if(!directedEmbeddedFlightFallback.HasValue||
                            !WorldServerHost.IsReasonablePos(directedEmbeddedFlightFallback.Value)||
                            directedEmbeddedFlightFallback.Value==Vector3.zero)return false;
                        spawnPos=directedEmbeddedFlightFallback.Value;
                    }
                    if(directedEmbeddedFlightSupport.HasValue)
                    {
                        Vector3 resolved=spawnPos;
                        if(spawnAboardVessel)
                            WorldPortCatalog.ConvertHullLocalToWorldPose(affectedVessel.PrefabIndex,affectedVessel.RealPos,affectedVessel.Rot,
                                spawnPos,Quaternion.identity,out resolved,out _);
                        if(WorldPortCatalog.FindNearestPort(resolved,out var spawnPort,out _))
                        {
                            clampedRegion=Math.Max(0,Math.Min(2,spawnPort.Region));
                            WorldDatabase.GetRegionStarterSpec(clampedRegion,out _,out _,out _,out _,out _,out starterCurrency,
                                out sceneKey,out _,out _,out _);
                            chosenCurrency=(int[])starterCurrency.Clone();
                        }
                    }
                    claimPrivateImport = false;
                    grantStarterBoat = true;
                }
                else if (host != null && host.OwnerPlayerId != playerId && autoJoinHostCrew)
                {
                    // Do not complete a first guest spawn before the owner's imported crew exists.
                    // The owner's next join completes the pending import and enables retry.
                    if (host.CrewId == Guid.Empty || !_db.Crews.ContainsKey(host.CrewId)) return false;
                    if (kind == 1)
                    {
                        if (!_db.Vessels.TryGetValue(requestedVesselId, out var crewVessel) ||
                            crewVessel.IsStored || crewVessel.OwnerCrewId != host.CrewId)
                            return false;
                        spawnAboardVessel = true;
                        spawnVesselId = crewVessel.VesselId;
                        spawnBoatIdx = crewVessel.BoatIndex;
                        spawnPos = new Vector3(0f, 1.8f, 0f);
                        spawnRot = Quaternion.identity;
                        affectedVessel = crewVessel;
                    }
                    claimPrivateImport = false;
                }
                else if (host != null && host.OwnerPlayerId != playerId && !autoJoinHostCrew)
                {
                    // Do not complete a first guest spawn before the owner's imported crew exists.
                    if (host.CrewId == Guid.Empty || !_db.Crews.ContainsKey(host.CrewId)) return false;
                    // Guests spawning independently choose their own port and starter boat (or join a boat as guest).
                    // Never claim the owner's private solo import or auto-join the host's crew.
                    claimPrivateImport = false;
                    preserveExistingWorldSpawn = false;
                    if (kind == 1)
                    {
                        if (requestedVesselId == Guid.Empty ||
                            !_db.Vessels.TryGetValue(requestedVesselId, out VesselRecord guestJoinVessel) ||
                            guestJoinVessel == null || guestJoinVessel.IsStored)
                            return false;
                        spawnAboardVessel = true;
                        spawnVesselId = guestJoinVessel.VesselId;
                        spawnBoatIdx = guestJoinVessel.BoatIndex;
                        spawnPos = new Vector3(0f, 1.8f, 0f);
                        spawnRot = Quaternion.identity;
                        grantStarterBoat = false;
                        affectedVessel = guestJoinVessel;
                    }
                    else
                    {
                        // Always allocate a dynamic clone index for guests in a Host this game world so
                        // canonical vanilla scene indices (20, 50, 80, ...) remain free for the owner's solo save.
                        createVessel = true;
                        createdNewVessel = true;
                        allocatedBoatIndex = _db.AllocateClonedBoatIndex();
                        if (allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex)
                        {
                            createdNewVessel = false;
                            return false;
                        }
                        prefabIdx = primaryBoatIndex;
                        grantStarterBoat = true;

                        VesselSpawnPlan starterPlan = VesselSpawnService.PlanStarterSpawn(_db, clampedRegion, prefabIdx,
                            Ports, VesselCatalog, reserveShowcase: true);
                        if (!TryRunVesselSpawnPlanningHook(ref starterPlan, prefabIdx, isStarterSpawn: true, out _))
                        {
                            createdNewVessel = false;
                            return false;
                        }
                        vesselPos = starterPlan.RealPos;
                        vesselRot = starterPlan.Rot;
                        anchorSet = starterPlan.AnchorSet;
                        anchorLength = starterPlan.AnchorLength;
                        needsInitialDockMooring = starterPlan.NeedsInitialDockMooring;
                        if (starterPlan.UsedPierBerth && starterPlan.PierBerth.PlayerDockPos != Vector3.zero)
                        {
                            spawnAboardVessel = false;
                            spawnVesselId = Guid.Empty;
                            spawnBoatIdx = 0;
                            spawnPos = starterPlan.PierBerth.PlayerDockPos;
                            spawnRot = starterPlan.PierBerth.PlayerDockRot;
                        }
                        else
                        {
                            spawnAboardVessel = true;
                            spawnVesselId = allocatedVesselId;
                            spawnBoatIdx = allocatedBoatIndex;
                            spawnPos = new Vector3(0f, 1.8f, 0f);
                            spawnRot = Quaternion.identity;
                        }
                    }
                }
                else if (claimPrivateImport && VanillaOwnerImport.HasHostResume(_db))
                {
                    // A T08 save is a continuation, not a new character or regional starter.
                    // The pinned owner support is read from the server's private genesis, never from a network choice.
                    if (!VanillaOwnerImport.TryReadHostResume(_db, playerId, out PlayerRecord resume) || isSingle)
                        return false;
                    spawnAboardVessel = resume.SupportKind == SupportAnchorKind.Vessel;
                    spawnVesselId = resume.SupportVesselId;
                    spawnBoatIdx = resume.SupportBoatIndex;
                    spawnPos = resume.SupportPos;
                    spawnRot = resume.SupportRot;
                    sceneKey = resume.SupportSceneKey;
                    if (spawnAboardVessel) _db.Vessels.TryGetValue(spawnVesselId, out affectedVessel);
                    chosenCurrency = new int[4]; // Private wallet is restored by the same WAL operation, with no starter money.
                    grantStarterBoat = true; // An existing character has no new starter grant.
                }
                else if (privateSpawn == VanillaOwnerImport.FreshSpawnKind.RestoreProfileAndVessels)
                {
                    // Ordinary private imports still choose a regional pier. The
                    // original escrow hull(s) and belt are delivered by Apply,
                    // not by a second starter vessel or starter-set transaction.
                    grantStarterBoat = true;
                }
                else if (!_db.IsNewWorld && preserveExistingWorldSpawn && _db.Vessels.Count > 0)
                {
                    bool reclaimingOrphanedImport = !isSingle && HasOrphanedImportedAssetsLocked();
                    if (!_db.ImportedCurrencyClaimed && (anyOtherSpawned == 0 || reclaimingOrphanedImport))
                    {
                        if (hasImportedValues)
                        {
                            for (int i = 0; i < 4; i++)
                            {
                                chosenCurrency[i] = _db.ImportedPlayerCurrency != null ? _db.ImportedPlayerCurrency[i] : 0;
                                starterRep[i] = !VanillaOwnerImport.HasPending(_db) && _db.ImportedPlayerReputation != null
                                    ? _db.ImportedPlayerReputation[i] : 0;
                            }
                        }
                        markImportedClaimed = true;
                    }
                    if (_db.DefaultSpawnPos != Vector3.zero)
                    {
                        spawnPos = _db.DefaultSpawnPos;
                        spawnRot = _db.DefaultSpawnRot;
                    }
                    if (kind == 1 && requestedVesselId != Guid.Empty &&
                        _db.Vessels.TryGetValue(requestedVesselId, out VesselRecord joinImpVessel) &&
                        joinImpVessel != null && !joinImpVessel.IsStored)
                    {
                        spawnAboardVessel = true;
                        spawnVesselId = joinImpVessel.VesselId;
                        spawnBoatIdx = joinImpVessel.BoatIndex;
                        spawnPos = new Vector3(0f, 1.8f, 0f);
                        spawnRot = Quaternion.identity;
                        affectedVessel = joinImpVessel;
                    }
                    else if (!isSingle && (anyOtherSpawned == 0 || reclaimingOrphanedImport))
                    {
                        claimAllUnowned = true;
                        grantStarterBoat = true;
                        if (!_db.ImportedCurrencyClaimed)
                            markImportedClaimed = true;
                    }
                }
                else
                {
                    VesselRecord singleUntouchedStarter = null;
                    bool starterAlreadyClaimed = isSingle && _db.GetOrCreateGlobalSingleCrew().StarterGrantClaimed;
                    if (_db.IsNewWorld && anyOtherSpawned == 0 && _db.Vessels.Count == 1 && !starterAlreadyClaimed)
                    {
                        foreach (var v in _db.Vessels.Values)
                        {
                            if (!v.IsStored && (v.OwnerCrewId == Guid.Empty || (isSingle && v.BoatIndex != primaryBoatIndex)))
                                singleUntouchedStarter = v;
                        }
                    }

                    if (isSingle)
                    {
                        _db.GetOrCreateGlobalSingleCrew();
                        if (kind == 1 && requestedVesselId != Guid.Empty &&
                            _db.Vessels.TryGetValue(requestedVesselId, out VesselRecord joinVessel) &&
                            joinVessel != null && !joinVessel.IsStored)
                        {
                            spawnAboardVessel = true;
                            spawnVesselId = joinVessel.VesselId;
                            spawnBoatIdx = joinVessel.BoatIndex;
                            spawnPos = new Vector3(0f, 1.8f, 0f);
                            spawnRot = Quaternion.identity;
                            affectedVessel = joinVessel;
                        }
                        else if (singleUntouchedStarter != null && singleUntouchedStarter.BoatIndex != primaryBoatIndex)
                        {
                            replaceUntouchedStarter = true;
                            claimVesselId = singleUntouchedStarter.VesselId;
                            allocatedBoatIndex = primaryBoatIndex;
                            prefabIdx = primaryBoatIndex;
                            vesselPos = boatPos;
                            vesselRot = boatRot;
                            needsInitialDockMooring = true;
                            grantStarterBoat = true;
                            affectedVessel = singleUntouchedStarter;
                        }
                    }
                    else if (kind == 1 && requestedVesselId != Guid.Empty &&
                             _db.Vessels.TryGetValue(requestedVesselId, out VesselRecord guestJoinVessel) &&
                             guestJoinVessel != null && !guestJoinVessel.IsStored)
                    {
                        // SoloTeams: join an online player's active boat as a guest without creating a starter boat
                        // or consuming the player's one-time starter boat grant.
                        spawnAboardVessel = true;
                        spawnVesselId = guestJoinVessel.VesselId;
                        spawnBoatIdx = guestJoinVessel.BoatIndex;
                        spawnPos = new Vector3(0f, 1.8f, 0f);
                        spawnRot = Quaternion.identity;
                        grantStarterBoat = false;
                        affectedVessel = guestJoinVessel;
                    }
                    else
                    {
                        if (singleUntouchedStarter != null && singleUntouchedStarter.BoatIndex != primaryBoatIndex)
                            removeUntouchedStarterId = singleUntouchedStarter.VesselId;

                        _db.TryGetVesselByBoatIndex(primaryBoatIndex, out VesselRecord existingPrimary);
                        bool nearRegionPier = existingPrimary != null &&
                            !existingPrimary.IsStored &&
                            (existingPrimary.RealPos - boatPos).sqrMagnitude <= 250f * 250f;
                        bool assignNewStarterPose = false;
                        if (existingPrimary == null || existingPrimary.VesselId == removeUntouchedStarterId)
                        {
                            createVessel = true;
                            createdNewVessel = true;
                            allocatedBoatIndex = primaryBoatIndex;
                            prefabIdx = primaryBoatIndex;
                            grantStarterBoat = true;
                            assignNewStarterPose = true;
                        }
                        else if (existingPrimary.OwnerCrewId == Guid.Empty && nearRegionPier)
                        {
                            claimExistingUnowned = true;
                            claimVesselId = existingPrimary.VesselId;
                            needsInitialDockMooring = existingPrimary.Moorings.Count == 0 && !existingPrimary.AnchorSet;
                            grantStarterBoat = true;
                            affectedVessel = existingPrimary;
                        }
                        else
                        {
                            createVessel = true;
                            createdNewVessel = true;
                            allocatedBoatIndex = _db.AllocateClonedBoatIndex();
                            if (allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex)
                            {
                                createdNewVessel = false;
                                return false;
                            }
                            prefabIdx = primaryBoatIndex;
                            grantStarterBoat = true;
                            assignNewStarterPose = true;
                        }

                        if (assignNewStarterPose)
                        {
                            VesselSpawnPlan starterPlan = VesselSpawnService.PlanStarterSpawn(_db, clampedRegion, prefabIdx,
                                Ports, VesselCatalog, reserveShowcase: allocatedBoatIndex != primaryBoatIndex);
                            if (!TryRunVesselSpawnPlanningHook(ref starterPlan, prefabIdx, isStarterSpawn: true, out _))
                            {
                                createdNewVessel = false;
                                return false;
                            }
                            vesselPos = starterPlan.RealPos;
                            vesselRot = starterPlan.Rot;
                            anchorSet = starterPlan.AnchorSet;
                            anchorLength = starterPlan.AnchorLength;
                            needsInitialDockMooring = starterPlan.NeedsInitialDockMooring;
                            // A custom berth without a surveyed shore position spawns the player aboard.
                            if (starterPlan.UsedPierBerth && starterPlan.PierBerth.PlayerDockPos != Vector3.zero)
                            {
                                spawnAboardVessel = false;
                                spawnVesselId = Guid.Empty;
                                spawnBoatIdx = 0;
                                spawnPos = starterPlan.PierBerth.PlayerDockPos;
                                spawnRot = starterPlan.PierBerth.PlayerDockRot;
                            }
                            else
                            {
                                spawnAboardVessel = true;
                                spawnVesselId = allocatedVesselId;
                                spawnBoatIdx = allocatedBoatIndex;
                                spawnPos = new Vector3(0f, 1.8f, 0f);
                                spawnRot = Quaternion.identity;
                            }
                        }
                    }
                }

                Guid prevCrewId = pr.CrewId;
                string prevCrewName = _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj) ? (prevCrewObj?.Name ?? "") : "";
                if ((_db.Vessels.TryGetValue(claimVesselId, out var held) && held.AdminStored) ||
                    (_db.Vessels.TryGetValue(removeUntouchedStarterId, out var removed) && removed.AdminStored)) return false;
                bool joinHostCrew = autoJoinHostCrew;
                if (legacyCharacter != null)
                {
                    chosenCurrency = isSingle ? new int[4] : (int[])legacyCharacter.Currencies.Clone();
                    if (!LegacyCharacterImport.TryPrepareBeltItems(
                        _db,
                        playerId,
                        legacyCharacter,
                        spawnPos,
                        spawnRot,
                        spawnAboardVessel ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        spawnAboardVessel ? spawnVesselId : Guid.Empty,
                        sceneKey ?? "",
                        nowUtcMs,
                        itemCatalog ?? ItemCatalogService.Default,
                        isExtraKnownPrefab,
                        out List<ItemRecord> preparedBeltItems))
                    {
                        createdNewVessel = false;
                        return false;
                    }
                    byte[] markerBytes = LegacyCharacterImport.EncodeMarker(legacyCharacter.ProfileDigest, _db.WorldId);
                    CommitCrewMutation(playerId, CrewMutationSubOp.CompleteInitialSpawnWithLegacyCharacter, nowUtcMs, bw =>
                    {
                        bw.Write(playerId.ToByteArray());
                        bw.Write(isSingle);
                        bw.Write(clampedRegion);
                        bw.Write(sceneKey);
                        for (int i = 0; i < 4; i++) bw.Write(chosenCurrency[i]);
                        bw.Write(removeUntouchedStarterId.ToByteArray());
                        bw.Write(replaceUntouchedStarter);
                        bw.Write(claimExistingUnowned);
                        bw.Write(claimVesselId.ToByteArray());
                        bw.Write(createVessel);
                        bw.Write(allocatedVesselId.ToByteArray());
                        bw.Write(allocatedBoatIndex);
                        bw.Write(prefabIdx);
                        bw.Write(vesselPos.x); bw.Write(vesselPos.y); bw.Write(vesselPos.z);
                        bw.Write(vesselRot.x); bw.Write(vesselRot.y); bw.Write(vesselRot.z); bw.Write(vesselRot.w);
                        bw.Write(anchorSet);
                        bw.Write(anchorLength);
                        bw.Write(needsInitialDockMooring);
                        bw.Write(spawnAboardVessel);
                        bw.Write(spawnVesselId.ToByteArray());
                        bw.Write(spawnBoatIdx);
                        bw.Write(spawnPos.x); bw.Write(spawnPos.y); bw.Write(spawnPos.z);
                        bw.Write(spawnRot.x); bw.Write(spawnRot.y); bw.Write(spawnRot.z); bw.Write(spawnRot.w);
                        bw.Write(claimAllUnowned);
                        bw.Write(markImportedClaimed);
                        for (int i = 0; i < 4; i++) bw.Write(starterRep[i]);
                        bw.Write(grantStarterBoat);
                        bw.Write(false);
                        LegacyCharacterImport.WriteWalPayload(bw, legacyCharacter, _db.WorldId, preparedBeltItems);
                        if (!joinHostCrew) bw.Write((byte)0);
                    }, () =>
                    {
                        ApplyCompleteInitialSpawn(
                            playerId, isSingle, clampedRegion, sceneKey, chosenCurrency,
                            removeUntouchedStarterId, replaceUntouchedStarter, claimExistingUnowned, claimVesselId,
                            createVessel, allocatedVesselId, allocatedBoatIndex, prefabIdx,
                            vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring,
                            spawnAboardVessel, spawnVesselId, spawnBoatIdx, spawnPos, spawnRot,
                            claimAllUnowned, markImportedClaimed, starterRep, grantStarterBoat, false,
                            skipSingleTreasuryStarterGrant: true, joinHostCrew: joinHostCrew);
                        if (_db.Players.TryGetValue(playerId, out PlayerRecord spawnedPr))
                            LegacyCharacterImport.ApplyToPlayer(_db, spawnedPr, legacyCharacter, preparedBeltItems, markerBytes, isSingle);
                    });
                }
                else
                {
                    CommitCrewMutation(playerId, CrewMutationSubOp.CompleteInitialSpawn, nowUtcMs, bw =>
                    {
                        bw.Write(playerId.ToByteArray());
                        bw.Write(isSingle);
                        bw.Write(clampedRegion);
                        bw.Write(sceneKey);
                        for (int i = 0; i < 4; i++) bw.Write(chosenCurrency[i]);
                        bw.Write(removeUntouchedStarterId.ToByteArray());
                        bw.Write(replaceUntouchedStarter);
                        bw.Write(claimExistingUnowned);
                        bw.Write(claimVesselId.ToByteArray());
                        bw.Write(createVessel);
                        bw.Write(allocatedVesselId.ToByteArray());
                        bw.Write(allocatedBoatIndex);
                        bw.Write(prefabIdx);
                        bw.Write(vesselPos.x); bw.Write(vesselPos.y); bw.Write(vesselPos.z);
                        bw.Write(vesselRot.x); bw.Write(vesselRot.y); bw.Write(vesselRot.z); bw.Write(vesselRot.w);
                        bw.Write(anchorSet);
                        bw.Write(anchorLength);
                        bw.Write(needsInitialDockMooring);
                        bw.Write(spawnAboardVessel);
                        bw.Write(spawnVesselId.ToByteArray());
                        bw.Write(spawnBoatIdx);
                        bw.Write(spawnPos.x); bw.Write(spawnPos.y); bw.Write(spawnPos.z);
                        bw.Write(spawnRot.x); bw.Write(spawnRot.y); bw.Write(spawnRot.z); bw.Write(spawnRot.w);
                        bw.Write(claimAllUnowned);
                        bw.Write(markImportedClaimed);
                        for (int i = 0; i < 4; i++) bw.Write(starterRep[i]);
                        bw.Write(grantStarterBoat);
                        bw.Write(claimPrivateImport && !_db.IsNewWorld);
                        if (!joinHostCrew) bw.Write(false);
                    }, () => ApplyCompleteInitialSpawn(
                        playerId, isSingle, clampedRegion, sceneKey, chosenCurrency,
                        removeUntouchedStarterId, replaceUntouchedStarter, claimExistingUnowned, claimVesselId,
                        createVessel, allocatedVesselId, allocatedBoatIndex, prefabIdx,
                        vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring,
                        spawnAboardVessel, spawnVesselId, spawnBoatIdx, spawnPos, spawnRot,
                        claimAllUnowned, markImportedClaimed, starterRep, grantStarterBoat, claimPrivateImport && !_db.IsNewWorld,
                        joinHostCrew: joinHostCrew));
                }

                if (createVessel && _db.Vessels.TryGetValue(allocatedVesselId, out VesselRecord createdV))
                    affectedVessel = createdV;
                else if (replaceUntouchedStarter && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord replacedV))
                    affectedVessel = replacedV;
                if (prevCrewId != pr.CrewId)
                {
                    crewChange = BuildCrewChangedContext(playerId, pr.Name, prevCrewId, prevCrewName, pr.CrewId, "initial_spawn");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        private bool CanCompletePendingVanillaOwnerImportCore(Guid playerId) =>
            _db.Players.TryGetValue(playerId, out var owner) && owner.HasCompletedInitialSpawn &&
            _db.Crews.TryGetValue(owner.CrewId, out var crew) && VanillaOwnerImport.CanApply(_db, owner, crew);

        internal bool CanCompletePendingVanillaOwnerImport(Guid playerId)
        {
            lock (_txLock) return CanCompletePendingVanillaOwnerImportCore(playerId);
        }

        internal bool TryCompletePendingVanillaOwnerImport(Guid playerId, long nowUtcMs)
        {
            lock (_txLock)
            {
                if (!CanCompletePendingVanillaOwnerImportCore(playerId)) return false;
                CommitCrewMutation(playerId, CrewMutationSubOp.ClaimPendingVanillaOwnerImport, nowUtcMs,
                    bw => bw.Write(playerId.ToByteArray()), () => ApplyPendingVanillaOwnerImport(playerId));
                return true;
            }
        }

        private void ApplyPendingVanillaOwnerImport(Guid playerId)
        {
            if (_db.Players.TryGetValue(playerId, out var owner) && owner.HasCompletedInitialSpawn &&
                _db.Crews.TryGetValue(owner.CrewId, out var crew))
                VanillaOwnerImport.Apply(_db, owner, crew);
        }

        public bool CreateOrRenameCrew(Guid actorPlayerId, string rawName, bool enableSharedTreasury, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Teams cannot be edited in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                {
                    error = "Player crew not found.";
                    return false;
                }
                if (HostCrewRecord.IsPendingOwner(_db, actorPlayerId))
                {
                    error = "The original owner's import must finish before editing the host crew.";
                    return false;
                }
                if (HostCrewRecord.ForCrew(_db, crew.CrewId) is HostCrewRecord mark && mark.OwnerPlayerId != actorPlayerId)
                {
                    error = "Only the owner can edit the host crew.";
                    return false;
                }
                if (crew.IsExplicitTeam && crew.MemberPlayerIds.Count > 1 &&
                    crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can rename the team.";
                    return false;
                }

                string clean = (rawName ?? "").Trim();
                if (clean.Length == 0) clean = (actor.Name ?? "Sailor") + "'s Crew";
                if (clean.Length > 40) clean = clean.Substring(0, 40);

                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.CreateOrRename, nowUtcMs, bw =>
                {
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(actorPlayerId.ToByteArray());
                    bw.Write(clean);
                    bw.Write(enableSharedTreasury);
                }, () => ApplyCreateOrRenameCrew(crew.CrewId, actorPlayerId, clean, enableSharedTreasury));
                return true;
            }
        }

        public bool JoinCrew(Guid playerId, Guid targetCrewId, long nowUtcMs, out string error)
        {
            error = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "All players already belong to the server crew.";
                    return false;
                }
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord player) ||
                    !_db.Crews.TryGetValue(targetCrewId, out CrewRecord targetCrew))
                {
                    error = "Target crew no longer exists.";
                    return false;
                }
                if (player.CrewId == targetCrewId)
                    return true;

                if (HostCrewRecord.IsPendingOwner(_db, playerId) || HostCrewRecord.ForCrew(_db, player.CrewId)?.OwnerPlayerId == playerId)
                {
                    error = "The owner must remain in the host crew.";
                    return false;
                }
                Guid prevCrewId = player.CrewId;
                string prevCrewName = _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj) ? (prevCrewObj?.Name ?? "") : "";
                if (targetCrew.MemberPlayerIds.Count >= CrewRosterStateMsg.MaxMembers)
                {
                    error = "Team is full.";
                    return false;
                }
                CommitCrewMutation(playerId, CrewMutationSubOp.JoinAndCancel, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(targetCrewId.ToByteArray());
                }, () => ApplyJoinCrew(playerId, targetCrewId, true));
                if (prevCrewId != player.CrewId)
                {
                    crewChange = BuildCrewChangedContext(playerId, player.Name, prevCrewId, prevCrewName, player.CrewId, "join_crew");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool LeaveCrewToSolo(Guid actorPlayerId, Guid departingPlayerId, bool bypassLeaderCheck, long nowUtcMs, out string error)
        {
            error = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode && !bypassLeaderCheck)
                {
                    error = "Cannot leave the global crew in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(departingPlayerId, out PlayerRecord departing) ||
                    !_db.Crews.TryGetValue(departing.CrewId, out CrewRecord oldCrew))
                {
                    error = "Crew member not found.";
                    return false;
                }
                if (oldCrew.IsGlobalSingleCrew)
                {
                    error = "Cannot leave the global crew in single_crew mode.";
                    return false;
                }
                if (HostCrewRecord.IsPendingOwner(_db, departingPlayerId) || HostCrewRecord.ForCrew(_db, oldCrew.CrewId)?.OwnerPlayerId == departingPlayerId)
                {
                    error = "The owner must remain in the host crew.";
                    return false;
                }
                bool isKick = actorPlayerId != departingPlayerId;
                if (isKick && !bypassLeaderCheck)
                {
                    if (actorPlayerId == Guid.Empty ||
                        !_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                        actor.CrewId != oldCrew.CrewId ||
                        (oldCrew.LeaderPlayerId != Guid.Empty && oldCrew.LeaderPlayerId != actorPlayerId))
                    {
                        error = "Only the crew leader can kick members.";
                        return false;
                    }
                }
                if (!oldCrew.IsExplicitTeam && oldCrew.MemberPlayerIds.Count <= 1)
                {
                    error = "Player is already solo.";
                    return false;
                }

                Guid prevCrewId = departing.CrewId;
                string prevCrewName = oldCrew.Name ?? "";
                Guid newSoloCrewId = Guid.NewGuid();
                string soloName = (departing.Name ?? "Sailor") + "'s Crew";
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.LeaveAndDisband, nowUtcMs, bw =>
                {
                    bw.Write(departingPlayerId.ToByteArray());
                    bw.Write(newSoloCrewId.ToByteArray());
                    bw.Write(soloName);
                }, () => ApplyLeaveCrewToSolo(departingPlayerId, newSoloCrewId, soloName, true));
                if (prevCrewId != departing.CrewId)
                {
                    string reason = actorPlayerId == Guid.Empty ? "admin_leave" : (isKick ? "kick_crew" : "leave_crew");
                    crewChange = BuildCrewChangedContext(departingPlayerId, departing.Name, prevCrewId, prevCrewName, departing.CrewId, reason);
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool PromoteCrewLeader(Guid actorPlayerId, Guid targetPlayerId, bool bypassLeaderCheck, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(targetPlayerId, out PlayerRecord target) ||
                    !_db.Crews.TryGetValue(target.CrewId, out CrewRecord crew))
                {
                    error = "Target member not found.";
                    return false;
                }
                if (HostCrewRecord.ForCrew(_db, crew.CrewId) is HostCrewRecord mark && mark.OwnerPlayerId != targetPlayerId)
                {
                    error = "The owner is always the host crew leader.";
                    return false;
                }
                if (!bypassLeaderCheck &&
                    (actorPlayerId == Guid.Empty ||
                     !_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                     actor.CrewId != crew.CrewId ||
                     (crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)))
                {
                    error = "Only the crew leader can promote a member.";
                    return false;
                }

                CommitCrewMutation(targetPlayerId, CrewMutationSubOp.PromoteLeader, nowUtcMs, bw =>
                {
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(targetPlayerId.ToByteArray());
                }, () => ApplyPromoteLeader(crew.CrewId, targetPlayerId));
                return true;
            }
        }

        public bool SetCrewSharedTreasury(Guid actorPlayerId, Guid crewId, bool sharedTreasury, bool bypassLeaderCheck, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode && !sharedTreasury)
                {
                    error = "Single crew mode requires shared treasury.";
                    return false;
                }
                if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew))
                {
                    error = "Crew not found.";
                    return false;
                }
                if (HostCrewRecord.IsPendingOwner(_db, crew.LeaderPlayerId))
                {
                    error = "The original owner's import must finish before enabling shared money.";
                    return false;
                }
                if (HostCrewRecord.ForCrew(_db, crewId) is HostCrewRecord mark && mark.OwnerPlayerId != actorPlayerId)
                {
                    error = "Only the owner can toggle shared money.";
                    return false;
                }
                if (sharedTreasury && !crew.IsExplicitTeam && !crew.IsGlobalSingleCrew && crew.MemberPlayerIds.Count <= 1)
                {
                    error = "Solo non-team crews cannot enable shared treasury.";
                    return false;
                }
                if (!bypassLeaderCheck)
                {
                    if (actorPlayerId == Guid.Empty ||
                        !_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                        actor.CrewId != crewId ||
                        (crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId))
                    {
                        error = "Only the crew leader can toggle shared treasury.";
                        return false;
                    }
                }

                CommitCrewMutation(actorPlayerId != Guid.Empty ? actorPlayerId : crew.LeaderPlayerId, CrewMutationSubOp.SetSharedTreasury, nowUtcMs, bw =>
                {
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(sharedTreasury);
                }, () => ApplySetCrewSharedTreasury(crew.CrewId, sharedTreasury));
                return true;
            }
        }

        internal sealed class ReplayedEntityPrune
        {
            public Guid PlayerId;
            public List<ushort> BoatIndices;
            public List<Guid> VesselIds;
            public List<uint> ItemIds;
        }

        internal readonly List<ReplayedEntityPrune> ReplayedEntityPrunes = new List<ReplayedEntityPrune>();

        public bool CanResetPlayer(Guid playerId, Predicate<ushort> isBoatBusyExternal, out string error)
        {
            lock (_txLock)
                return TryPlanResetPlayerLocked(playerId, isBoatBusyExternal, out _, out _, out _, out error);
        }

        public bool ResetPlayer(Guid playerId, long nowUtcMs, out string summary, out string error)
            => ResetPlayer(playerId, null, nowUtcMs, out summary, out error);

        public bool ResetPlayer(Guid playerId, Predicate<ushort> isBoatBusyExternal, long nowUtcMs, out string summary, out string error)
        {
            summary = "";
            error = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (!TryPlanResetPlayerLocked(playerId, isBoatBusyExternal,
                    out PlayerRecord pr, out List<Guid> removeVessels, out bool needsCartV1, out error))
                    return false;

                Guid prevCrewId = pr.CrewId;
                string prevCrewName = (prevCrewId != Guid.Empty && _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj))
                    ? (prevCrewObj?.Name ?? "")
                    : "";
                string targetName = string.IsNullOrWhiteSpace(pr.Name) ? playerId.ToString("N") : SanitizePlayerName(pr.Name);
                int removedClones = 0;
                foreach (Guid id in removeVessels)
                    if (_db.Vessels[id].IsDynamicClone) removedClones++;
                CrewMutationSubOp resetSubOp = needsCartV1 ? CrewMutationSubOp.ResetPlayerCartV1 : CrewMutationSubOp.ResetPlayer;
                CommitCrewMutation(playerId, resetSubOp, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(removeVessels.Count);
                    for (int i = 0; i < removeVessels.Count; i++) bw.Write(removeVessels[i].ToByteArray());
                    bw.Write(0); // Legacy unclaim list, still read on replay.
                }, () => ApplyResetPlayer(playerId, removeVessels, null, checkNestedCartRoot: needsCartV1));

                if (prevCrewId != Guid.Empty)
                {
                    crewChange = new PlayerCrewChangedContext
                    {
                        PlayerId = playerId,
                        PlayerName = targetName,
                        PreviousCrewId = prevCrewId,
                        PreviousCrewName = prevCrewName,
                        NewCrewId = Guid.Empty,
                        NewCrewName = "",
                        Reason = "reset_player",
                    };
                }

                summary = "Reset character \"" + targetName + "\" (" + playerId.ToString("N") + ")" +
                          ", removedBoats=" + removeVessels.Count +
                          ", removedClonedBoats=" + removedClones + ", unclaimedBoats=0.";
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        private PlayerCrewChangedContext BuildCrewChangedContext(
            Guid playerId,
            string fallbackPlayerName,
            Guid prevCrewId,
            string prevCrewName,
            Guid newCrewId,
            string reason)
        {
            string pName = fallbackPlayerName ?? "";
            if (_db.Players.TryGetValue(playerId, out PlayerRecord pRec) && pRec != null && !string.IsNullOrWhiteSpace(pRec.Name))
                pName = pRec.Name;
            string oldName = prevCrewName ?? "";
            if (string.IsNullOrEmpty(oldName) && prevCrewId != Guid.Empty && _db.Crews.TryGetValue(prevCrewId, out CrewRecord oldC) && oldC != null)
                oldName = oldC.Name ?? "";
            string newName = "";
            if (newCrewId != Guid.Empty && _db.Crews.TryGetValue(newCrewId, out CrewRecord newC) && newC != null)
                newName = newC.Name ?? "";

            return new PlayerCrewChangedContext
            {
                PlayerId = playerId,
                PlayerName = pName,
                PreviousCrewId = prevCrewId,
                PreviousCrewName = oldName,
                NewCrewId = newCrewId,
                NewCrewName = newName,
                Reason = reason ?? "",
            };
        }

        public bool DepositReserveToTreasury(Guid playerId, int currencyRegion, int amount, long nowUtcMs, out int depositedAmount, out string error)
        {
            depositedAmount = 0;
            error = null;
            lock (_txLock)
            {
                if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0)
                {
                    error = "Invalid deposit amount.";
                    return false;
                }
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                    !_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew))
                {
                    error = "Player or crew not found.";
                    return false;
                }
                if (HostCrewRecord.ForCrew(_db, crew.CrewId) != null)
                {
                    error = HostCrewMoney.NoDeposit;
                    return false;
                }
                if (!((IsSingleCrewMode && crew.IsGlobalSingleCrew) || (crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1))))
                {
                    error = "Join or enable shared crew treasury before depositing.";
                    return false;
                }
                int available = pr.PersonalReserve != null && currencyRegion < pr.PersonalReserve.Length ? pr.PersonalReserve[currencyRegion] : 0;
                if (available <= 0)
                {
                    error = "No personal reserve in this currency.";
                    return false;
                }
                int dep = Math.Min(amount, available);
                if ((long)crew.Treasury[currencyRegion] + dep > int.MaxValue)
                    dep = Math.Max(0, int.MaxValue - crew.Treasury[currencyRegion]);
                if (dep <= 0)
                {
                    error = "Treasury cannot hold more currency.";
                    return false;
                }
                depositedAmount = dep;

                CommitCrewMutation(playerId, CrewMutationSubOp.DepositToTreasury, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(currencyRegion);
                    bw.Write(dep);
                }, () => ApplyDepositReserve(playerId, currencyRegion, dep));
                return true;
            }
        }

        public bool WithdrawFromTreasury(Guid actorPlayerId, int currencyRegion, int amount, long nowUtcMs, out int withdrawnAmount, out string error)
        {
            withdrawnAmount = 0;
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Cannot withdraw to personal reserve in single_crew mode.";
                    return false;
                }
                if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0)
                {
                    error = "Invalid withdraw amount.";
                    return false;
                }
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                {
                    error = "Player or crew not found.";
                    return false;
                }
                if (HostCrewRecord.ForCrew(_db, crew.CrewId) != null)
                {
                    error = HostCrewMoney.NoDeposit;
                    return false;
                }
                bool sharedActive = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1);
                if (!sharedActive)
                {
                    error = "Crew is not using a shared treasury.";
                    return false;
                }
                if (crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can withdraw from shared treasury.";
                    return false;
                }
                int treasuryAvail = crew.Treasury != null && currencyRegion < crew.Treasury.Length ? crew.Treasury[currencyRegion] : 0;
                if (treasuryAvail <= 0)
                {
                    error = "No funds available in crew treasury for this currency.";
                    return false;
                }
                if (actor.PersonalReserve == null || actor.PersonalReserve.Length < 4)
                    actor.PersonalReserve = new int[4];
                int amt = Math.Min(amount, treasuryAvail);
                if ((long)actor.PersonalReserve[currencyRegion] + amt > int.MaxValue)
                    amt = Math.Max(0, int.MaxValue - actor.PersonalReserve[currencyRegion]);
                if (amt <= 0)
                {
                    error = "Personal reserve cannot hold more currency.";
                    return false;
                }
                withdrawnAmount = amt;

                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.WithdrawFromTreasury, nowUtcMs, bw =>
                {
                    bw.Write(actorPlayerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(currencyRegion);
                    bw.Write(amt);
                }, () => ApplyWithdrawFromTreasury(actorPlayerId, crew.CrewId, currencyRegion, amt));
                return true;
            }
        }


        private void ReplayCrewMutation(BinaryReader br, Stream stream, ulong opId, Guid walActor, long utcMs)
        {
            var subOp = (CrewMutationSubOp)br.ReadByte();
            if (!Enum.IsDefined(typeof(CrewMutationSubOp), subOp))
                throw new InvalidDataException("A crew operation uses an unsupported facts format.");
            switch (subOp)
            {
                case CrewMutationSubOp.CompleteInitialSpawn:
                {
                    Guid playerId = new Guid(br.ReadBytes(16));
                    bool isSingle = br.ReadBoolean();
                    int region = br.ReadInt32();
                    string sceneKey = br.ReadString();
                    int[] starterCur = new[] { br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32() };
                    Guid removeStarter = new Guid(br.ReadBytes(16));
                    bool replaceStarter = br.ReadBoolean();
                    bool claimUnowned = br.ReadBoolean();
                    Guid claimId = new Guid(br.ReadBytes(16));
                    bool createV = br.ReadBoolean();
                    Guid newVid = new Guid(br.ReadBytes(16));
                    ushort newBIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    bool aboard = br.ReadBoolean();
                    Guid sVid = new Guid(br.ReadBytes(16));
                    ushort sBIdx = br.ReadUInt16();
                    var sPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var sRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool claimAll = false;
                    bool markImp = false;
                    int[] rep = null;
                    bool grantStarter = createV || replaceStarter || claimUnowned;
                    if (br.BaseStream.Position + 18 <= br.BaseStream.Length)
                    {
                        claimAll = br.ReadBoolean();
                        markImp = br.ReadBoolean();
                        rep = new[] { br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32() };
                        if (claimAll) grantStarter = true;
                        if (br.BaseStream.Position + 1 <= br.BaseStream.Length)
                            grantStarter = br.ReadBoolean();
                    }
                    bool claimPrivateImport = br.BaseStream.Position < br.BaseStream.Length && br.ReadBoolean();
                    bool joinHostCrew = br.BaseStream.Position >= br.BaseStream.Length || br.ReadBoolean();
                    ApplyCompleteInitialSpawn(
                        playerId, isSingle, region, sceneKey, starterCur,
                        removeStarter, replaceStarter, claimUnowned, claimId,
                        createV, newVid, newBIdx, prefabIdx, vPos, vRot, aSet, aLen, needsMoor,
                        aboard, sVid, sBIdx, sPos, sRot, claimAll, markImp, rep, grantStarter, claimPrivateImport,
                        joinHostCrew: joinHostCrew);
                    break;
                }
                case CrewMutationSubOp.EnsureHostCrew:
                    ApplyEnsureHostCrew(new Guid(br.ReadBytes(16)), new Guid(br.ReadBytes(16)));
                    break;
                case CrewMutationSubOp.ClaimPendingVanillaOwnerImport:
                    ApplyPendingVanillaOwnerImport(new Guid(br.ReadBytes(16)));
                    break;
                case CrewMutationSubOp.CreateOrRename:
                {
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid lid = new Guid(br.ReadBytes(16));
                    string name = br.ReadString();
                    bool shared = br.ReadBoolean();
                    ApplyCreateOrRenameCrew(cid, lid, name, shared);
                    break;
                }
                case CrewMutationSubOp.TeamPolicy:
                    ApplyPolicy(new Guid(br.ReadBytes(16)), (CrewJoinPolicy)br.ReadByte());
                    break;
                case CrewMutationSubOp.TeamApplication:
                    ApplyApplication(new Guid(br.ReadBytes(16)), new Guid(br.ReadBytes(16)), br.ReadBoolean());
                    break;
                case CrewMutationSubOp.VesselAccess:
                {
                    Guid vesselId = new Guid(br.ReadBytes(16));
                    bool restricted = br.ReadBoolean();
                    if (_db.Vessels.TryGetValue(vesselId, out var vessel)) vessel.PrivateControls = restricted;
                    break;
                }
                case CrewMutationSubOp.ItemAccess:
                    ApplyAccess(br.ReadUInt32(), (ItemAccessMode)br.ReadByte(), new Guid(br.ReadBytes(16)));
                    break;
                case CrewMutationSubOp.JoinAndCancel:
                    ApplyJoinCrew(new Guid(br.ReadBytes(16)), new Guid(br.ReadBytes(16)), true);
                    break;
                case CrewMutationSubOp.JoinCrew:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    ApplyJoinCrew(pid, cid);
                    break;
                }
                case CrewMutationSubOp.LeaveAndDisband:
                case CrewMutationSubOp.LeaveToSolo:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid ncid = new Guid(br.ReadBytes(16));
                    string sname = br.ReadString();
                    ApplyLeaveCrewToSolo(pid, ncid, sname, subOp == CrewMutationSubOp.LeaveAndDisband);
                    break;
                }
                case CrewMutationSubOp.PromoteLeader:
                {
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid lid = new Guid(br.ReadBytes(16));
                    ApplyPromoteLeader(cid, lid);
                    break;
                }
                case CrewMutationSubOp.SetSharedTreasury:
                {
                    Guid cid = new Guid(br.ReadBytes(16));
                    bool shared = br.ReadBoolean();
                    ApplySetCrewSharedTreasury(cid, shared);
                    break;
                }
                case CrewMutationSubOp.DepositToTreasury:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    int cur = br.ReadInt32();
                    int dep = br.ReadInt32();
                    ApplyDepositReserve(pid, cur, dep);
                    break;
                }
                case CrewMutationSubOp.AssignVesselToCrew:
                {
                    Guid vid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    ApplyAssignVesselToCrew(vid, cid);
                    break;
                }
                case CrewMutationSubOp.TeleportPlayerToVessel:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort bIdx = br.ReadUInt16();
                    ApplyTeleportPlayerToVessel(pid, vid, bIdx);
                    break;
                }
                case CrewMutationSubOp.ReconcileSingleCrewPlayer:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid gcid = new Guid(br.ReadBytes(16));
                    ApplyReconcileSingleCrewPlayer(pid, gcid);
                    break;
                }
                case CrewMutationSubOp.RegisterSceneVessel:
                {
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort bIdx = br.ReadUInt16();
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid ownerPid = new Guid(br.ReadBytes(16));
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    ApplyRegisterSceneVessel(vid, bIdx, cid, ownerPid, vPos);
                    break;
                }
                case CrewMutationSubOp.DemoteGlobalSingleCrew:
                {
                    if (stream.Length - stream.Position < 16)
                        throw new InvalidDataException("Truncated DemoteGlobalSingleCrew WAL record.");
                    Guid gcid = new Guid(br.ReadBytes(16));
                    ApplyDemoteGlobalSingleCrew(gcid);
                    break;
                }
                case CrewMutationSubOp.ResetPlayer:
                case CrewMutationSubOp.ResetPlayerCartV1:
                {
                    bool checkNestedCartRoot = subOp == CrewMutationSubOp.ResetPlayerCartV1;
                    if (checkNestedCartRoot && !_db.IsDurableCommandWorld)
                        throw new InvalidDataException("ResetPlayerCartV1 requires a WST8 durable command world.");
                    if (stream.Length - stream.Position < 16 + 8)
                        throw new InvalidDataException("Truncated ResetPlayer WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    int remCount = ReadCheckedWalCount(br, stream, WorldDatabase.MaxVesselRecords, 16, "ResetPlayer.removeVessels");
                    var remList = new List<Guid>(remCount);
                    for (int i = 0; i < remCount; i++) remList.Add(new Guid(br.ReadBytes(16)));
                    if (stream.Length - stream.Position < 4)
                        throw new InvalidDataException("Truncated ResetPlayer.unclaimVessels count.");
                    int unclCount = ReadCheckedWalCount(br, stream, WorldDatabase.MaxVesselRecords, 16, "ResetPlayer.unclaimVessels");
                    var unclList = new List<Guid>(unclCount);
                    for (int i = 0; i < unclCount; i++) unclList.Add(new Guid(br.ReadBytes(16)));
                    if (checkNestedCartRoot && stream.Position != stream.Length)
                        throw new InvalidDataException("Trailing bytes in ResetPlayerCartV1 WAL record.");
                    ApplyResetPlayer(pid, remList, unclList, checkNestedCartRoot);
                    break;
                }
                case CrewMutationSubOp.SyncPlayerReputation:
                {
                    if (stream.Length - stream.Position < 16 + 32)
                        throw new InvalidDataException("Truncated SyncPlayerReputation WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    var rep = new int[8];
                    for (int i = 0; i < 8; i++) rep[i] = br.ReadInt32();
                    ApplySyncPlayerReputation(pid, rep);
                    break;
                }
                case CrewMutationSubOp.ApplyCrewReputation:
                {
                    if (stream.Length - stream.Position < 16 + 1 + 4)
                        throw new InvalidDataException("Truncated ApplyCrewReputation WAL record.");
                    Guid cid = new Guid(br.ReadBytes(16));
                    byte reg = br.ReadByte();
                    int delta = br.ReadInt32();
                    ApplyCrewReputationInternal(cid, reg, delta);
                    break;
                }
                case CrewMutationSubOp.WorldContentStarterBelt:
                case CrewMutationSubOp.ReplaceHeraldScroll:
                    ReplayWorldContentStarterBelt(br, subOp == CrewMutationSubOp.ReplaceHeraldScroll);
                    break;
                case CrewMutationSubOp.GrantCoopGuideBelt:
                    ReplayGrantCoopGuideBelt(br);
                    break;
                case CrewMutationSubOp.CompleteInitialSpawnWithLegacyCharacter:
                {
                    Guid playerId = new Guid(br.ReadBytes(16));
                    bool isSingle = br.ReadBoolean();
                    int region = br.ReadInt32();
                    string sceneKey = br.ReadString();
                    int[] starterCur = new[] { br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32() };
                    Guid removeStarter = new Guid(br.ReadBytes(16));
                    bool replaceStarter = br.ReadBoolean();
                    bool claimUnowned = br.ReadBoolean();
                    Guid claimId = new Guid(br.ReadBytes(16));
                    bool createV = br.ReadBoolean();
                    Guid newVid = new Guid(br.ReadBytes(16));
                    ushort newBIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    bool aboard = br.ReadBoolean();
                    Guid sVid = new Guid(br.ReadBytes(16));
                    ushort sBIdx = br.ReadUInt16();
                    var sPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var sRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool claimAll = br.ReadBoolean();
                    bool markImp = br.ReadBoolean();
                    int[] rep = new[] { br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32() };
                    bool grantStarter = br.ReadBoolean();
                    bool claimPrivateImport = br.ReadBoolean();
                    LegacyCharacterImport.ReadWalPayload(br, out LegacyCharacterImportDto legacyDto, out string markerWorldId, out List<ItemRecord> beltItems);
                    bool joinHostCrew = true;
                    if (br.BaseStream.Position < br.BaseStream.Length)
                    {
                        byte flag = br.ReadByte();
                        if (flag != 0 || br.BaseStream.Position != br.BaseStream.Length)
                            throw new InvalidDataException("Trailing bytes in CompleteInitialSpawnWithLegacyCharacter WAL record.");
                        joinHostCrew = false;
                    }
                    if (playerId == Guid.Empty || !_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                        pr.HasCompletedInitialSpawn || LegacyCharacterImport.HasImported(_db, playerId) ||
                        !WorldContentStarterBeltLedger.HasRoom(_db))
                        throw new InvalidDataException("Invalid CompleteInitialSpawnWithLegacyCharacter WAL state.");
                    int seenSlots = 0;
                    var seenIds = new HashSet<uint>();
                    for (int i = 0; i < beltItems.Count; i++)
                    {
                        ItemRecord bi = beltItems[i];
                        if (bi == null || bi.ItemId == 0 || bi.ItemId > int.MaxValue || _db.Items.ContainsKey(bi.ItemId) ||
                            !seenIds.Add(bi.ItemId) || bi.SlotKey >= LegacyCharacterImportDto.MaxBeltItems ||
                            (seenSlots & (1 << bi.SlotKey)) != 0 ||
                            bi.PrefabIndex <= 0 || bi.DaysInStorage < 0 ||
                            float.IsNaN(bi.Health) || float.IsInfinity(bi.Health) ||
                            float.IsNaN(bi.Amount) || float.IsInfinity(bi.Amount) ||
                            bi.ExtraValues == null || bi.ExtraValues.Length != LegacyBeltItemDto.ExtraCount ||
                            bi.Placement != ItemPlacementKind.PlayerBelt || bi.HolderPlayerId != playerId ||
                            bi.OwnerPlayerId != playerId || bi.AccessMode != ItemAccessMode.Personal)
                            throw new InvalidDataException("Invalid legacy belt item in WAL.");
                        for (int e = 0; e < LegacyBeltItemDto.ExtraCount; e++)
                        {
                            if (float.IsNaN(bi.ExtraValues[e]) || float.IsInfinity(bi.ExtraValues[e]))
                                throw new InvalidDataException("Invalid legacy belt item extra value in WAL.");
                        }
                        seenSlots |= 1 << bi.SlotKey;
                    }
                    byte[] markerBytes = LegacyCharacterImport.EncodeMarker(legacyDto.ProfileDigest, markerWorldId);
                    ApplyCompleteInitialSpawn(
                        playerId, isSingle, region, sceneKey, starterCur,
                        removeStarter, replaceStarter, claimUnowned, claimId,
                        createV, newVid, newBIdx, prefabIdx, vPos, vRot, aSet, aLen, needsMoor,
                        aboard, sVid, sBIdx, sPos, sRot, claimAll, markImp, rep, grantStarter, claimPrivateImport,
                        skipSingleTreasuryStarterGrant: true, joinHostCrew: joinHostCrew);
                    LegacyCharacterImport.ApplyToPlayer(_db, pr, legacyDto, beltItems, markerBytes, isSingle);
                    break;
                }
                case CrewMutationSubOp.GrantStarterItems:
                    ReplayStarterItems(br);
                    break;
                case CrewMutationSubOp.ClaimStarterSet:
                {
                    if (stream.Length - stream.Position < 16)
                        throw new InvalidDataException("Truncated ClaimStarterSet WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord cvr) && cvr != null)
                        cvr.StarterSetPending = false;
                    break;
                }
                case CrewMutationSubOp.PurchaseHouse:
                {
                    if (stream.Length - stream.Position < 38)
                        throw new InvalidDataException("Truncated PurchaseHouse WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    ushort houseIdx = br.ReadUInt16();
                    int price = br.ReadInt32();
                    bool? useTreasury = null;
                    Guid walletCrewId = Guid.Empty;
                    if (stream.Length - stream.Position >= 17)
                    {
                        useTreasury = br.ReadBoolean();
                        walletCrewId = new Guid(br.ReadBytes(16));
                    }
                    ApplyPurchaseHouse(pid, cid, houseIdx, price, useTreasury, walletCrewId);
                    break;
                }
                case CrewMutationSubOp.PurchaseCloneVessel:
                {
                    if (stream.Length - stream.Position < 86)
                        throw new InvalidDataException("Truncated PurchaseCloneVessel WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort boatIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    int price = br.ReadInt32();
                    Vector3 pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    Quaternion rot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool? useTreasury = null;
                    Guid walletCrewId = Guid.Empty;
                    Guid? explicitOrigOwner = null;
                    bool anchorSet = true;
                    float anchorLength = VesselSpawnService.DefaultAnchorageAnchorLength;
                    bool needsInitialDockMooring = false;
                    if (stream.Length - stream.Position >= 33)
                    {
                        useTreasury = br.ReadBoolean();
                        walletCrewId = new Guid(br.ReadBytes(16));
                        explicitOrigOwner = new Guid(br.ReadBytes(16));
                    }
                    if (stream.Length - stream.Position >= 6)
                    {
                        anchorSet = br.ReadBoolean();
                        anchorLength = br.ReadSingle();
                        needsInitialDockMooring = br.ReadBoolean();
                    }
                    ApplyPurchaseCloneVessel(
                        pid, cid, vid, boatIdx, prefabIdx, price,
                        new VesselSpawnPlan(pos, rot, anchorSet, anchorLength, needsInitialDockMooring, needsInitialDockMooring, -1),
                        useTreasury, walletCrewId, explicitOrigOwner);
                    break;
                }
                case CrewMutationSubOp.SellVessel:
                {
                    if (stream.Length - stream.Position < 68)
                        throw new InvalidDataException("Truncated SellVessel WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid vid = new Guid(br.ReadBytes(16));
                    int refund = br.ReadInt32();
                    Guid fallbackVid = new Guid(br.ReadBytes(16));
                    bool? useTreasury = null;
                    Guid walletCrewId = Guid.Empty;
                    Vector3? soldShorePos = null;
                    if (stream.Length - stream.Position >= 29)
                    {
                        useTreasury = br.ReadBoolean();
                        walletCrewId = new Guid(br.ReadBytes(16));
                        soldShorePos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    }
                    ApplySellVessel(pid, cid, vid, refund, fallbackVid, useTreasury, walletCrewId, soldShorePos);
                    break;
                }
                case CrewMutationSubOp.ApplyVesselRefit:
                {
                    if (stream.Length - stream.Position < 24)
                        throw new InvalidDataException("Truncated ApplyVesselRefit WAL record.");
                    ushort boatIdx = br.ReadUInt16();
                    bool repair = br.ReadBoolean();
                    float hullDmg = br.ReadSingle();
                    float waterLvl = br.ReadSingle();
                    int pLen = ReadCheckedWalCount(br, stream, VesselManifestDto.MaxParts, 4, "ApplyVesselRefit.parts");
                    int[] parts = pLen == 0 ? Array.Empty<int>() : new int[pLen];
                    for (int i = 0; i < pLen; i++) parts[i] = br.ReadInt32();
                    int cLen = ReadCheckedWalCount(br, stream, VesselManifestDto.MaxColors, 4, "ApplyVesselRefit.colors");
                    int[] colors = cLen == 0 ? Array.Empty<int>() : new int[cLen];
                    for (int i = 0; i < cLen; i++) colors[i] = br.ReadInt32();
                    int sLen = ReadCheckedWalCount(br, stream, VesselManifestDto.MaxSails, 36, "ApplyVesselRefit.sails");
                    var sails = sLen == 0 ? Array.Empty<NetSailConfiguration>() : new NetSailConfiguration[sLen];
                    for (int i = 0; i < sLen; i++)
                    {
                        sails[i] = new NetSailConfiguration
                        {
                            Prefab = br.ReadInt32(),
                            Mast = br.ReadInt32(),
                            Color = br.ReadInt32(),
                            Height = br.ReadSingle(),
                            MinAngle = br.ReadSingle(),
                            MaxAngle = br.ReadSingle(),
                            Health = br.ReadSingle(),
                            ScaleY = br.ReadSingle(),
                            ScaleZ = br.ReadSingle(),
                        };
                    }
                    if (stream.Position >= stream.Length)
                        throw new InvalidDataException("Truncated ApplyVesselRefit.modRig.");
                    string modRig = br.ReadString();
                    ApplyVesselRefitInternal(boatIdx, repair, hullDmg, waterLvl, parts, colors, sails, modRig);
                    break;
                }
                case CrewMutationSubOp.RenameVessel:
                {
                    if (stream.Length - stream.Position < 17)
                        throw new InvalidDataException("Truncated RenameVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    string customName = br.ReadString();
                    ApplyRenameVessel(vid, customName);
                    break;
                }
                case CrewMutationSubOp.TransferVesselToCrew:
                {
                    if (stream.Length - stream.Position < 48)
                        throw new InvalidDataException("Truncated TransferVesselToCrew WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    Guid destCrewId = new Guid(br.ReadBytes(16));
                    Guid newOrigOwner = new Guid(br.ReadBytes(16));
                    Guid oldCrewId = Guid.Empty;
                    Guid fallbackVid = Guid.Empty;
                    if (stream.Length - stream.Position >= 32)
                    {
                        oldCrewId = new Guid(br.ReadBytes(16));
                        fallbackVid = new Guid(br.ReadBytes(16));
                    }
                    ApplyTransferVesselToCrew(vid, destCrewId, newOrigOwner, oldCrewId, fallbackVid);
                    break;
                }
                case CrewMutationSubOp.WithdrawFromTreasury:
                {
                    if (stream.Length - stream.Position < 40)
                        throw new InvalidDataException("Truncated WithdrawFromTreasury WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    int cur = br.ReadInt32();
                    int amt = br.ReadInt32();
                    ApplyWithdrawFromTreasury(pid, cid, cur, amt);
                    break;
                }
                case CrewMutationSubOp.UnlockOnsen:
                {
                    if (stream.Position >= stream.Length)
                        throw new InvalidDataException("Truncated UnlockOnsen WAL record.");
                    string onsenPath = br.ReadString();
                    ApplyUnlockOnsenInternal(onsenPath);
                    break;
                }
                case CrewMutationSubOp.ClaimStarterBoat:
                {
                    if (stream.Length - stream.Position < 16 + 4 + 1 + 16 + 1 + 16 + 2 + 4 + 12 + 16 + 1 + 4 + 1)
                        throw new InvalidDataException("Truncated ClaimStarterBoat WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    int reg = br.ReadInt32();
                    bool claimUnowned = br.ReadBoolean();
                    Guid claimVid = new Guid(br.ReadBytes(16));
                    bool createV = br.ReadBoolean();
                    Guid newVid = new Guid(br.ReadBytes(16));
                    ushort newBIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    ApplyClaimStarterBoat(pid, reg, claimUnowned, claimVid, createV, newVid, newBIdx, prefabIdx, vPos, vRot, aSet, aLen, needsMoor);
                    break;
                }
                case CrewMutationSubOp.AdminVesselV2:
                    ApplyAdminVesselV2(br);
                    break;
                case CrewMutationSubOp.AdminVessel:
                    ApplyAdminVessel(br);
                    break;
                case CrewMutationSubOp.StoreIdleStarterVessel:
                {
                    if (stream.Length - stream.Position < 16 + 8)
                        throw new InvalidDataException("Truncated StoreIdleStarterVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    long storedAt = br.ReadInt64();
                    ApplyStoreIdleStarterVessel(vid, storedAt);
                    break;
                }
                case CrewMutationSubOp.RestoreStoredVessel:
                {
                    if (stream.Length - stream.Position < 16 + 12 + 16 + 1 + 4 + 1)
                        throw new InvalidDataException("Truncated RestoreStoredVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    ApplyRestoreStoredVessel(vid, vPos, vRot, aSet, aLen, needsMoor);
                    break;
                }
                case CrewMutationSubOp.OfflineMissionDays:
                    ApplyOfflineMissionDays(br);
                    break;
                case CrewMutationSubOp.BoundMissionCargo:
                    ApplyFreightChange(br);
                    break;
                case CrewMutationSubOp.PreparedMissionDelivery:
                case CrewMutationSubOp.CreditMissionReward:
                {
                    var handIn = subOp == CrewMutationSubOp.PreparedMissionDelivery ? PreparedDelivery.Read(br) : null;
                    Guid actorId = new Guid(br.ReadBytes(16));
                    Guid treasuryId = new Guid(br.ReadBytes(16));
                    int currency = br.ReadInt32();
                    int actorAmount = br.ReadInt32();
                    int each = br.ReadInt32();
                    int count = br.ReadInt32();
                    if (currency < 0 || currency >= 4 || count < 0 || count > (stream.Length - stream.Position) / 16)
                        throw new InvalidDataException("Invalid CreditMissionReward WAL record.");
                    var recipients = new Guid[count];
                    for (int i = 0; i < count; i++) recipients[i] = new Guid(br.ReadBytes(16));
                    if (handIn != null)
                    {
                        ReadPreparedHistoryFacts(br, handIn);
                        ApplyPreparedDelivery(handIn);
                        AppendPreparedHistory(opId, handIn, actorId, currency, actorAmount, each, recipients);
                    }
                    ApplyMissionReward(actorId, treasuryId, currency, actorAmount, each, recipients);
                    break;
                }
                case CrewMutationSubOp.PluginAdjustTreasury:
                case CrewMutationSubOp.PluginCreateContract:
                case CrewMutationSubOp.PluginCompleteContract:
                case CrewMutationSubOp.PluginSpawnVessel:
                case CrewMutationSubOp.PluginItemMutation:
                    ApplyPluginMutationWal(subOp, br);
                    break;
                case CrewMutationSubOp.FormerLeaderDespawn:
                    ApplyFormerLeaderDespawn(WorldDatabase.ReadItem(br, 7));
                    break;
                case CrewMutationSubOp.ItemCommitted:
                    ApplyItem(WorldDatabase.ReadItem(br, 7));
                    break;
                case CrewMutationSubOp.ItemCommittedCartV1:
                {
                    var item = WorldDatabase.ReadItem(br, 7);
                    if (!_db.IsDurableCommandWorld || WorldServerHost.CargoCarrierIndex(item) < 0 ||
                        stream.Length - stream.Position != 16)
                        throw new InvalidDataException("Invalid committed cart placement or owner length.");
                    item.CargoCarrierOwnerPlayerId = new Guid(br.ReadBytes(16));
                    ApplyItem(item, cartOwnerRecorded: true);
                    break;
                }
                case CrewMutationSubOp.AdminItemMove:
                    ApplyAdminItemMove(br);
                    break;
                case CrewMutationSubOp.AdminItemDelete:
                    ApplyAdminItemDelete(br);
                    break;
                case CrewMutationSubOp.AdminVesselPurge:
                    ApplyAdminVesselPurge(br);
                    break;
                case CrewMutationSubOp.AdminHouse:
                    ApplyAdminHouse(br);
                    break;
                case CrewMutationSubOp.AdminVesselAccess:
                    ApplyAdminVesselAccess(br);
                    break;
                case CrewMutationSubOp.AdminItemTrash:
                    ApplyAdminItemTrash(br);
                    break;
                case CrewMutationSubOp.AdminItemRestore:
                    ApplyAdminItemRestore(br);
                    break;
                case CrewMutationSubOp.AdminItemTrashEmpty:
                    ApplyAdminItemTrashEmpty(br);
                    break;
                case CrewMutationSubOp.AdminRescueBundle:
                    ApplyAdminRescueBundle(br);
                    break;
                case CrewMutationSubOp.AdminMissionChange:
                    ApplyAdminMissionChange(br);
                    break;
                case CrewMutationSubOp.AdminPlayerEvacuateToVessel:
                    ApplyAdminPlayerEvacuateToVessel(br);
                    break;
                case CrewMutationSubOp.AdminPlayerEvacuate:
                    ApplyAdminPlayerEvacuate(br);
                    break;
                case CrewMutationSubOp.AdminWallet:
                    // Keep the released unmarked 64 reducer readable.
                    ApplyAdminWallet(br);
                    break;
                case CrewMutationSubOp.AdminWalletFenced:
                    if(!_db.IsDurableCommandWorld||(_db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0)
                        throw new InvalidDataException("Invalid fenced admin wallet world.");
                    ApplyAdminWallet(br);
                    _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|DurableWorldFeatures.AdminWalletV1);
                    break;
                case CrewMutationSubOp.AdminPlayerPurge:
                    ApplyAdminPlayerPurge(br);
                    break;
                case CrewMutationSubOp.AdminVesselTransfer:
                    ApplyAdminVesselTransfer(br);
                    break;
                case CrewMutationSubOp.AdminQuarantine:
                    ApplyAdminQuarantine(br, walActor);
                    break;
                case CrewMutationSubOp.AdminSpawnBatch:
                    ApplyAdminSpawnBatch(br,walActor,utcMs);
                    break;
                case CrewMutationSubOp.AdminNativeVesselSpawn:
                    ReplayAdminNativeVesselSpawn(br);
                    break;
                case CrewMutationSubOp.AdminPlayerVesselMove:
                    ReplayAdminPlayerVesselMove(br);
                    break;
                case CrewMutationSubOp.AdminReceipt:
                    ApplyAdminReceipt(br);
                    break;
            }
            AdvanceOp(opId);
        }


        /// <summary>Journals a bought or sold item as it is now, ahead of the next checkpoint.</summary>
        internal void CommitItem(ItemRecord item, long nowUtcMs)
        {
            lock (_txLock)
            {
                if (item == null || !_db.AllowsPrefab(item.PrefabIndex))
                    throw new InvalidDataException("Cannot journal an unknown world item prefab.");
                if (item.ItemId == 0) throw new InvalidDataException("Invalid journaled item.");
                if (WorldServerHost.CargoCarrierIndex(item) >= 0)
                {
                    // The first WST8 reader already rejected unknown CrewMutation sub-ops.
                    // Earlier layouts have no such guarantee. Never downgrade a cart to 57.
                    if (!_db.IsDurableCommandWorld || _wal?.CanWriteDurableCommands != true)
                        throw new InvalidOperationException("Committing a cart requires a verified writable WST8 world.");
                    CommitCrewMutation(Guid.Empty, CrewMutationSubOp.ItemCommittedCartV1, nowUtcMs, w =>
                    {
                        WorldDatabase.WriteItem(w, item, 7);
                        w.Write(item.CargoCarrierOwnerPlayerId.ToByteArray());
                    }, () => ApplyItem(item, cartOwnerRecorded: true));
                    return;
                }
                if (item.CargoCarrierOwnerPlayerId != Guid.Empty)
                {
                    item = item.Clone();
                    item.CargoCarrierOwnerPlayerId = Guid.Empty;
                }
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.ItemCommitted, nowUtcMs,
                    w => WorldDatabase.WriteItem(w, item, 7), () => ApplyItem(item));
            }
        }

        private void ApplyItem(ItemRecord item, bool cartOwnerRecorded = false)
        {
            if (item.ItemId == 0) throw new InvalidDataException("Invalid journaled item.");
            // Only historical cart facts may infer a personal owner. Recorded zero is authoritative.
            if (WorldServerHost.CargoCarrierIndex(item) < 0)
                item.CargoCarrierOwnerPlayerId = Guid.Empty;
            else if (_replayingWal && !cartOwnerRecorded && item.CargoCarrierOwnerPlayerId == Guid.Empty &&
                item.AccessMode == ItemAccessMode.Personal)
                item.CargoCarrierOwnerPlayerId = item.OwnerPlayerId;
            _db.Items[item.ItemId] = item;
            if (item.ItemId < 0x80000000u && item.ItemId >= _db.NextItemId) _db.NextItemId = item.ItemId + 1u;
            if (!_replayingWal) return;
            // The row alone does not say which belt slot points at it.
            foreach (var player in _db.Players.Values)
                for (int i = 0; i < player.BeltItemIds.Length; i++)
                    if (player.BeltItemIds[i] == item.ItemId) player.BeltItemIds[i] = 0u;
            if (item.Placement == ItemPlacementKind.PlayerBelt && _db.Players.TryGetValue(item.HolderPlayerId, out var holder) &&
                item.SlotKey < holder.BeltItemIds.Length)
                RestoreBeltSlot(item, holder);
        }

        internal void CommitFormerLeaderDespawn(ItemRecord item, long nowUtcMs)
        {
            lock (_txLock)
            {
                var next = item.Clone();
                next.Placement = ItemPlacementKind.Tombstone;
                next.TombstoneReason = "BubbleDespawn";
                next.LifecycleRevision++;
                next.LastTickUtcMs = nowUtcMs;
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.FormerLeaderDespawn, nowUtcMs,
                    w => WorldDatabase.WriteItem(w, next, 7), () => ApplyFormerLeaderDespawn(next));
            }
        }

        private void ApplyFormerLeaderDespawn(ItemRecord item)
        {
            if (item.ItemId == 0 || item.Placement != ItemPlacementKind.Tombstone || item.TombstoneReason != "BubbleDespawn")
                throw new InvalidDataException("Invalid former-leader tombstone.");
            // A late spawn might not have reached a checkpoint yet. Persist its
            // tombstone as well so an ID never becomes live again after replay.
            if (_db.Items.TryGetValue(item.ItemId, out var live) && live != null) _db.ReleaseContents(live);
            _db.Items[item.ItemId] = item;
            if (item.ItemId < 0x80000000u && item.ItemId >= _db.NextItemId) _db.NextItemId = item.ItemId + 1u;
        }

        private void ApplyDemoteGlobalSingleCrew(Guid globalCrewId)
        {
            if (!_db.Crews.TryGetValue(globalCrewId, out CrewRecord crew) || crew == null) return;
            crew.IsGlobalSingleCrew = false;
            if (crew.MemberPlayerIds.Count == 0)
            {
                for (int i = 0; i < crew.OwnedVesselIds.Count; i++)
                {
                    if (_db.Vessels.TryGetValue(crew.OwnedVesselIds[i], out VesselRecord vr) && vr != null)
                    {
                        vr.OwnerCrewId = Guid.Empty;
                        vr.OriginalOwnerPlayerId = Guid.Empty;
                        vr.ActiveYardVisitId = Guid.Empty;
                    }
                }
                foreach (VesselRecord dvr in _db.Vessels.Values)
                {
                    if (dvr != null && dvr.OwnerCrewId == globalCrewId)
                    {
                        dvr.OwnerCrewId = Guid.Empty;
                        dvr.OriginalOwnerPlayerId = Guid.Empty;
                        dvr.ActiveYardVisitId = Guid.Empty;
                    }
                }
                crew.OwnedVesselIds.Clear();
                if (_db.Contracts.Count > 0)
                {
                    var remContracts = new List<Guid>();
                    foreach (var kv in _db.Contracts)
                    {
                        if (kv.Value != null && kv.Value.CrewId == globalCrewId)
                            remContracts.Add(kv.Key);
                    }
                    for (int i = 0; i < remContracts.Count; i++)
                        _db.Contracts.Remove(remContracts[i]);
                }
                _db.Crews.Remove(globalCrewId);
                RemoveCrewFreightSidecars(globalCrewId, crew);
                if (_db.IsNewWorld || _db.ImportedCurrencyClaimed)
                    ReleaseOwnedHousesForCrew(globalCrewId);
                return;
            }
            if (crew.MemberPlayerIds.Count == 1)
            {
                Guid soleMemberId = crew.MemberPlayerIds[0];
                crew.IsExplicitTeam = false;
                crew.UseSharedTreasury = false;
                crew.LeaderPlayerId = soleMemberId;
                if (_db.Players.TryGetValue(soleMemberId, out PlayerRecord pr) && pr != null)
                {
                    if (pr.Currencies == null || pr.Currencies.Length < 4) pr.Currencies = new int[4];
                    for (int c = 0; c < 4; c++)
                    {
                        if (crew.Treasury != null && c < crew.Treasury.Length && crew.Treasury[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], crew.Treasury[c]);
                            crew.Treasury[c] = 0;
                        }
                        if (pr.PersonalReserve != null && c < pr.PersonalReserve.Length && pr.PersonalReserve[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], pr.PersonalReserve[c]);
                            pr.PersonalReserve[c] = 0;
                        }
                    }
                    crew.Name = (pr.Name ?? "Sailor") + "'s Crew";
                }
            }
            else
            {
                crew.IsExplicitTeam = true;
                crew.JoinPolicy = CrewJoinPolicy.Open;
            }
        }


        private void ApplyCompleteInitialSpawn(
            Guid playerId,
            bool isSingle,
            int region,
            string sceneKey,
            int[] starterCurrency,
            Guid removeUntouchedStarterId,
            bool replaceUntouchedStarter,
            bool claimExistingUnowned,
            Guid claimVesselId,
            bool createVessel,
            Guid allocatedVesselId,
            ushort allocatedBoatIndex,
            int prefabIdx,
            Vector3 vesselPos,
            Quaternion vesselRot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring,
            bool spawnAboardVessel,
            Guid spawnVesselId,
            ushort spawnBoatIdx,
            Vector3 spawnPos,
            Quaternion spawnRot,
            bool claimAllUnowned = false,
            bool markImportedClaimed = false,
            int[] starterReputation = null,
            bool grantStarterBoat = true,
            bool claimPrivateImport = false,
            bool skipSingleTreasuryStarterGrant = false,
            bool joinHostCrew = true)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;

            CrewRecord crew;
            if (isSingle)
            {
                crew = _db.GetOrCreateGlobalSingleCrew();
                crew.UseSharedTreasury = true;
                if (crew.LeaderPlayerId == Guid.Empty) crew.LeaderPlayerId = playerId;
                pr.CrewId = crew.CrewId;
                if (!crew.MemberPlayerIds.Contains(playerId)) crew.MemberPlayerIds.Add(playerId);
                if (!skipSingleTreasuryStarterGrant)
                {
                    if (!crew.StarterGrantClaimed || replaceUntouchedStarter || markImportedClaimed)
                    {
                        for (int i = 0; i < 4; i++) crew.Treasury[i] = starterCurrency[i];
                        crew.StarterGrantClaimed = true;
                    }
                    else
                    {
                        bool anyOtherSpawned = false;
                        foreach (var op in _db.Players.Values)
                        {
                            if (op.PlayerId != playerId && op.HasCompletedInitialSpawn)
                            {
                                anyOtherSpawned = true;
                                break;
                            }
                        }
                        bool treasuryEmpty = (crew.Treasury[0] | crew.Treasury[1] | crew.Treasury[2] | crew.Treasury[3]) == 0;
                        if (!anyOtherSpawned && crew.OwnedVesselIds.Count == 0 && treasuryEmpty)
                        {
                            for (int i = 0; i < 4; i++) crew.Treasury[i] = starterCurrency[i];
                            crew.StarterGrantClaimed = true;
                        }
                    }
                }
                pr.Currencies = new int[4];
                pr.CurrentCurrency = region;
            }
            else
            {
                if (!_db.Crews.TryGetValue(pr.CrewId, out crew) || crew == null)
                {
                    crew = new CrewRecord
                    {
                        CrewId = pr.CrewId != Guid.Empty ? pr.CrewId : Guid.NewGuid(),
                        Name = (pr.Name ?? "Sailor") + "'s Crew",
                        LeaderPlayerId = playerId,
                    };
                    crew.MemberPlayerIds.Add(playerId);
                    _db.Crews[crew.CrewId] = crew;
                    pr.CrewId = crew.CrewId;
                }
                pr.Currencies = (int[])starterCurrency.Clone();
                pr.PersonalReserve = new int[4];
                pr.CurrentCurrency = region;
            }

            if (starterReputation != null)
            {
                if (pr.Reputation == null || pr.Reputation.Length < 4)
                    pr.Reputation = new int[4];
                for (int i = 0; i < 4 && i < starterReputation.Length; i++)
                    pr.Reputation[i] = SaturatingAdd(pr.Reputation[i], starterReputation[i]);
            }
            if (markImportedClaimed)
            {
                _db.ImportedCurrencyClaimed = true;
                _db.PersistSpawnSidecar();
            }

            if (removeUntouchedStarterId != Guid.Empty &&
                _db.Vessels.TryGetValue(removeUntouchedStarterId, out VesselRecord removed))
            {
                _db.Vessels.Remove(removeUntouchedStarterId);
                if (_db.VesselByBoatIndex.TryGetValue(removed.BoatIndex, out Guid rid) && rid == removeUntouchedStarterId)
                    _db.VesselByBoatIndex.Remove(removed.BoatIndex);
                foreach (var c in _db.Crews.Values) c.OwnedVesselIds.Remove(removeUntouchedStarterId);
            }

            if (replaceUntouchedStarter && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord replaced))
            {
                if (_db.VesselByBoatIndex.TryGetValue(replaced.BoatIndex, out Guid rid) && rid == replaced.VesselId)
                    _db.VesselByBoatIndex.Remove(replaced.BoatIndex);
                replaced.BoatIndex = allocatedBoatIndex;
                replaced.PrefabIndex = prefabIdx;
                VesselSpawnService.ApplySpawnPlacement(
                    replaced,
                    new VesselSpawnPlan(vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring, needsInitialDockMooring, -1));
                replaced.StarterSetPending = true;
                replaced.IsStarterVessel = true;
                replaced.StarterRegion = (byte)Math.Max(0, Math.Min(2, region));
                replaced.HasLeftStarterHarbour = false;
                replaced.IsStored = false;
                replaced.StoredAtUtcMs = 0;
                if (replaced.PurchasePriceGold <= 0)
                    replaced.PurchasePriceGold = (VesselCatalog ?? VesselCatalogService.Default).GetShipGoldPrice(prefabIdx);
                replaced.OwnerCrewId = crew.CrewId;
                _db.VesselByBoatIndex[allocatedBoatIndex] = replaced.VesselId;
                if (!crew.OwnedVesselIds.Contains(replaced.VesselId))
                    crew.OwnedVesselIds.Add(replaced.VesselId);
            }
            else if (claimExistingUnowned && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord claimed))
            {
                claimed.OwnerCrewId = crew.CrewId;
                if (!isSingle && claimed.OriginalOwnerPlayerId == Guid.Empty)
                    claimed.OriginalOwnerPlayerId = playerId;
                claimed.NeedsInitialDockMooring = needsInitialDockMooring;
                claimed.IsStarterVessel = true;
                claimed.StarterRegion = (byte)Math.Max(0, Math.Min(2, region));
                claimed.HasLeftStarterHarbour = false;
                claimed.IsStored = false;
                claimed.StoredAtUtcMs = 0;
                if (!crew.OwnedVesselIds.Contains(claimed.VesselId))
                    crew.OwnedVesselIds.Add(claimed.VesselId);
            }
            else if (createVessel)
            {
                var plan = new VesselSpawnPlan(
                    vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring, needsInitialDockMooring, -1);
                VesselRecord vessel = VesselSpawnService.CreateVesselRecord(
                    allocatedVesselId,
                    allocatedBoatIndex,
                    Net.BoatSlots.IsClone(allocatedBoatIndex, prefabIdx) ? 1u : 2u,
                    prefabIdx,
                    crew.CrewId,
                    isSingle ? Guid.Empty : playerId,
                    (VesselCatalog ?? VesselCatalogService.Default).GetShipGoldPrice(prefabIdx),
                    plan,
                    isStarterVessel: true,
                    starterRegion: (byte)Math.Max(0, Math.Min(2, region)),
                    starterSetPending: true);
                _db.Vessels[vessel.VesselId] = vessel;
                _db.VesselByBoatIndex[vessel.BoatIndex] = vessel.VesselId;
                if (!crew.OwnedVesselIds.Contains(vessel.VesselId))
                    crew.OwnedVesselIds.Add(vessel.VesselId);
            }

            if (isSingle || claimAllUnowned)
            {
                foreach (var v in _db.Vessels.Values)
                {
                    if (!v.AdminStored && (v.OwnerCrewId == Guid.Empty || (claimAllUnowned && !_db.Crews.ContainsKey(v.OwnerCrewId))))
                    {
                        v.OwnerCrewId = crew.CrewId;
                        if (claimAllUnowned && !isSingle && v.OriginalOwnerPlayerId == Guid.Empty)
                            v.OriginalOwnerPlayerId = playerId;
                        if (!crew.OwnedVesselIds.Contains(v.VesselId))
                            crew.OwnedVesselIds.Add(v.VesselId);
                    }
                }
                if (_db.OwnedHouses.Count > 0)
                {
                    bool houseMoved = false;
                    var keys = new List<ushort>(_db.OwnedHouses.Keys);
                    for (int i = 0; i < keys.Count; i++)
                    {
                        ushort hk = keys[i];
                        Guid ownerCid = _db.OwnedHouses[hk];
                        if (ownerCid == Guid.Empty || !_db.Crews.ContainsKey(ownerCid))
                        {
                            _db.OwnedHouses[hk] = crew.CrewId;
                            if (!isSingle && !_db.OwnedHouseOriginalBuyers.ContainsKey(hk))
                                _db.OwnedHouseOriginalBuyers[hk] = playerId;
                            houseMoved = true;
                        }
                    }
                    if (houseMoved)
                        _db.PersistHousesSidecar();
                }
            }

            pr.SupportKind = spawnAboardVessel ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
            pr.SupportVesselId = spawnAboardVessel ? spawnVesselId : Guid.Empty;
            pr.SupportBoatIndex = spawnAboardVessel ? spawnBoatIdx : (ushort)0;
            pr.SupportSceneKey = sceneKey ?? "AlAnkh";
            pr.SupportPos = spawnPos;
            pr.SupportRot = spawnRot;
            pr.HasCompletedInitialSpawn = true;
            if (claimPrivateImport) VanillaOwnerImport.Apply(_db, pr, crew);
            if (grantStarterBoat)
                pr.StarterBoatGranted = true;
            if (joinHostCrew) JoinHostCrewOnFirstSpawn(pr);
        }

        private void ApplyClaimStarterBoat(
            Guid playerId,
            int region,
            bool claimExistingUnowned,
            Guid claimVesselId,
            bool createVessel,
            Guid allocatedVesselId,
            ushort allocatedBoatIndex,
            int prefabIdx,
            Vector3 vesselPos,
            Quaternion vesselRot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null) return;
            if (!_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew) || crew == null)
            {
                crew = new CrewRecord
                {
                    CrewId = pr.CrewId != Guid.Empty ? pr.CrewId : Guid.NewGuid(),
                    Name = (pr.Name ?? "Sailor") + "'s Crew",
                    LeaderPlayerId = playerId,
                };
                crew.MemberPlayerIds.Add(playerId);
                _db.Crews[crew.CrewId] = crew;
                pr.CrewId = crew.CrewId;
            }

            byte clampedRegion = (byte)Math.Max(0, Math.Min(2, region));
            if (claimExistingUnowned && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord claimed))
            {
                claimed.OwnerCrewId = crew.CrewId;
                if (claimed.OriginalOwnerPlayerId == Guid.Empty)
                    claimed.OriginalOwnerPlayerId = playerId;
                claimed.Generation = Math.Max(1u, claimed.Generation) + 1u;
                claimed.NeedsInitialDockMooring = needsInitialDockMooring;
                claimed.IsStarterVessel = true;
                claimed.StarterRegion = clampedRegion;
                claimed.HasLeftStarterHarbour = false;
                claimed.IsStored = false;
                claimed.StoredAtUtcMs = 0;
                if (!crew.OwnedVesselIds.Contains(claimed.VesselId))
                    crew.OwnedVesselIds.Add(claimed.VesselId);
            }
            else if (createVessel)
            {
                var plan = new VesselSpawnPlan(
                    vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring, needsInitialDockMooring, -1);
                VesselRecord vessel = VesselSpawnService.CreateVesselRecord(
                    allocatedVesselId,
                    allocatedBoatIndex,
                    Net.BoatSlots.IsClone(allocatedBoatIndex, prefabIdx) ? 1u : 2u,
                    prefabIdx,
                    crew.CrewId,
                    playerId,
                    (VesselCatalog ?? VesselCatalogService.Default).GetShipGoldPrice(prefabIdx),
                    plan,
                    isStarterVessel: true,
                    starterRegion: clampedRegion,
                    starterSetPending: true);
                _db.Vessels[vessel.VesselId] = vessel;
                _db.VesselByBoatIndex[vessel.BoatIndex] = vessel.VesselId;
                if (!crew.OwnedVesselIds.Contains(vessel.VesselId))
                    crew.OwnedVesselIds.Add(vessel.VesselId);
            }

            pr.StarterBoatGranted = true;
        }

        private void ApplyStoreIdleStarterVessel(Guid vesselId, long storedAtUtcMs)
        {
            if (_db.NativeLampSocketOwnership.HasVessel(vesselId))
                throw new System.IO.InvalidDataException("Storing this hull would strand a typed native socket.");
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            vr.IsStored = true;
            vr.StoreCabinDoors();
            vr.StoredAtUtcMs = storedAtUtcMs;
            vr.SimState = VesselSimState.Parked;
            vr.AssignedBubbleId = 0;
            vr.Moorings.Clear();
            vr.LinearVel = Vector3.zero;
            vr.AngularVel = Vector3.zero;
            foreach (var other in _db.Vessels.Values)
            {
                if (other == null || other.VesselId == vesselId || other.Moorings == null) continue;
                other.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && m.TargetBoatIndex == vr.BoatIndex);
            }
            int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));
            WorldDatabase.GetRegionStarterSpec(region, out _, out _, out _, out Vector3 dockPos, out Quaternion dockRot, out _, out string sceneKey, out _, out _, out _);
            foreach (var p in _db.Players.Values)
            {
                if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId)
                    continue;
                if (vr.OwnerCrewId != Guid.Empty && p.CrewId == vr.OwnerCrewId)
                    continue;
                p.SupportKind = SupportAnchorKind.Shore;
                p.SupportVesselId = Guid.Empty;
                p.SupportBoatIndex = 0;
                p.SupportSceneKey = sceneKey;
                p.SupportPos = dockPos;
                p.SupportRot = dockRot;
            }
        }

        private void ApplyRestoreStoredVessel(
            Guid vesselId,
            Vector3 realPos,
            Quaternion rot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            vr.IsStored = false;
            vr.StoredAtUtcMs = 0;
            vr.Generation = Math.Max(1u, vr.Generation) + 1u;
            VesselSpawnService.ApplySpawnPlacement(
                vr,
                new VesselSpawnPlan(realPos, rot, anchorSet, anchorLength, needsInitialDockMooring, needsInitialDockMooring, -1));
        }

        private void ApplyCreateOrRenameCrew(Guid crewId, Guid leaderPlayerId, string cleanName, bool sharedTreasury)
        {
            if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew)) return;
            bool wasUsingTreasury = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            PromoteToExplicitTeam(crew, leaderPlayerId);
            crew.Name = cleanName;
            if (crew.LeaderPlayerId == Guid.Empty) crew.LeaderPlayerId = leaderPlayerId;
            if (HostCrewRecord.ForCrew(_db, crewId) is HostCrewRecord mark)
            {
                HostCrewMoney.Toggle(_db, mark, crew, sharedTreasury);
                return;
            }
            crew.UseSharedTreasury = sharedTreasury;
            bool nowUsingTreasury = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            if (!wasUsingTreasury && nowUsingTreasury)
                FreezeCrewMembersToReserve(crew);
            else if (wasUsingTreasury && !nowUsingTreasury)
                RestoreCrewMembersFromReserve(crew);
        }

        private void PromoteToExplicitTeam(CrewRecord crew, Guid founder)
        {
            if (crew.IsExplicitTeam) return;
            crew.IsExplicitTeam = true;
            crew.JoinPolicy = CrewJoinPolicy.Open;
            if (founder == Guid.Empty) return;
            ClearApplications(founder);
            // The founder keeps the journal and its mission cargo becomes shared.
            foreach (var item in _db.Items.Values)
                if (item.MissionIndex >= 0 && item.OwnerPlayerId == founder &&
                    item.Placement != ItemPlacementKind.Tombstone)
                {
                    SetAccess(item, ItemAccessMode.Crew, crew.CrewId);
                    if (!_replayingWal) ReassignedCargo.Add(item);
                }
        }

        private void MoveVesselsOnCrewChange(CrewRecord source, CrewRecord target, Guid playerId)
        {
            // The per-vessel owner drives access. Repair the crew's fleet list from that record.
            source.OwnedVesselIds.RemoveAll(id => !_db.Vessels.TryGetValue(id, out var boat) ||
                                                   boat.OwnerCrewId != source.CrewId);
            bool moveWholeFleet = !source.IsExplicitTeam || source.MemberPlayerIds.Count == 0;
            foreach (var boat in _db.Vessels.Values)
            {
                if (boat.OwnerCrewId != source.CrewId) continue;
                if (!moveWholeFleet && boat.OriginalOwnerPlayerId != playerId)
                {
                    if (!source.OwnedVesselIds.Contains(boat.VesselId))
                        source.OwnedVesselIds.Add(boat.VesselId);
                    continue;
                }
                source.OwnedVesselIds.RemoveAll(id => id == boat.VesselId);
                boat.OwnerCrewId = target.CrewId;
                if (!target.OwnedVesselIds.Contains(boat.VesselId))
                    target.OwnedVesselIds.Add(boat.VesselId);
            }
        }

        private void ApplyJoinCrew(Guid playerId, Guid targetCrewId, bool cancel = false)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                !_db.Crews.TryGetValue(targetCrewId, out CrewRecord targetCrew))
                return;

            Guid oldCrewId = pr.CrewId;
            if (oldCrewId == targetCrewId) return;
            if (_db.Crews.TryGetValue(oldCrewId, out CrewRecord oldCrew))
            {
                bool oldUsingTreasury = oldCrew.UseSharedTreasury && (oldCrew.IsExplicitTeam || oldCrew.IsGlobalSingleCrew || oldCrew.MemberPlayerIds.Count > 1);
                if (oldUsingTreasury)
                {
                    if (HostCrewRecord.ForCrew(_db, oldCrewId) != null) HostCrewMoney.Restore(pr);
                    else RestorePlayerReserve(pr);
                }
                oldCrew.MemberPlayerIds.Remove(playerId);

                MoveVesselsOnCrewChange(oldCrew, targetCrew, playerId);

                bool disbandOldCrew = oldCrew.MemberPlayerIds.Count == 0 && !oldCrew.IsGlobalSingleCrew;
                MigrateOwnedHousesOnMembershipChange(
                    oldCrew.CrewId,
                    targetCrew.CrewId,
                    playerId,
                    transferAllFromCrew: disbandOldCrew,
                    assignBuyerWhenAllTransferred: false);

                if (disbandOldCrew)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        if (oldCrew.Treasury[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], oldCrew.Treasury[c]);
                            oldCrew.Treasury[c] = 0;
                        }
                    }
                    if (cancel) CloseCrewAssets(oldCrew, playerId);
                    else TransferCrewMissionsOnDisband(oldCrew, targetCrew, playerId);
                    _db.Crews.Remove(oldCrew.CrewId);
                }
                else if (oldCrew.LeaderPlayerId == playerId && oldCrew.MemberPlayerIds.Count > 0)
                {
                    oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                }
            }

            if (cancel) ClearApplications(playerId);
            if (targetCrew.LeaderPlayerId == Guid.Empty && targetCrew.MemberPlayerIds.Count > 0)
                targetCrew.LeaderPlayerId = targetCrew.MemberPlayerIds[0];
            if (!targetCrew.IsExplicitTeam)
            {
                bool alreadyUsingTreasury = targetCrew.IsGlobalSingleCrew || targetCrew.MemberPlayerIds.Count > 1;
                if (cancel)
                    PromoteToExplicitTeam(targetCrew, targetCrew.LeaderPlayerId);
                else
                    targetCrew.IsExplicitTeam = true;
                if (targetCrew.UseSharedTreasury && !alreadyUsingTreasury)
                    FreezeCrewMembersToReserve(targetCrew);
            }
            if (targetCrew.LeaderPlayerId == Guid.Empty)
                targetCrew.LeaderPlayerId = playerId;
            pr.CrewId = targetCrew.CrewId;
            if (!targetCrew.MemberPlayerIds.Contains(playerId))
                targetCrew.MemberPlayerIds.Add(playerId);

            if (targetCrew.UseSharedTreasury)
            {
                if (HostCrewRecord.ForCrew(_db, targetCrewId) != null) HostCrewMoney.PutAside(pr);
                else FreezePlayerToReserve(pr);
            }
        }

        private void ApplyLeaveCrewToSolo(Guid playerId, Guid newSoloCrewId, string soloCrewName, bool cancel)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;
            Guid oldCrewId = pr.CrewId;
            _db.Crews.TryGetValue(oldCrewId, out CrewRecord oldCrew);

            if (oldCrew != null && oldCrew.UseSharedTreasury)
            {
                if (HostCrewRecord.ForCrew(_db, oldCrewId) != null) HostCrewMoney.Restore(pr);
                else RestorePlayerReserve(pr);
            }

            var soloCrew = new CrewRecord
            {
                CrewId = newSoloCrewId,
                Name = soloCrewName,
                LeaderPlayerId = playerId,
                UseSharedTreasury = false,
                IsExplicitTeam = false,
            };
            soloCrew.MemberPlayerIds.Add(playerId);
            _db.Crews[soloCrew.CrewId] = soloCrew;
            pr.CrewId = soloCrew.CrewId;

            if (oldCrew != null)
            {
                oldCrew.MemberPlayerIds.Remove(playerId);
                bool lastMember = oldCrew.MemberPlayerIds.Count == 0;
                MoveVesselsOnCrewChange(oldCrew, soloCrew, playerId);
                MigrateOwnedHousesOnMembershipChange(
                    oldCrew.CrewId,
                    soloCrew.CrewId,
                    playerId,
                    transferAllFromCrew: lastMember,
                    assignBuyerWhenAllTransferred: lastMember);
                if (lastMember)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        if (oldCrew.Treasury[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], oldCrew.Treasury[c]);
                            oldCrew.Treasury[c] = 0;
                        }
                    }
                    if (!oldCrew.IsGlobalSingleCrew)
                    {
                        if (cancel) CloseCrewAssets(oldCrew, playerId);
                        else TransferCrewMissionsOnDisband(oldCrew, soloCrew, playerId);
                        _db.Crews.Remove(oldCrew.CrewId);
                    }
                    else
                    {
                        oldCrew.LeaderPlayerId = Guid.Empty;
                        oldCrew.StarterGrantClaimed = false;
                    }
                }
                else
                {
                    if (oldCrew.LeaderPlayerId == playerId)
                        oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                    if (oldCrew.MemberPlayerIds.Count == 1 && oldCrew.IsExplicitTeam)
                    {
                        // Keep explicit team status so remaining solo leader can continue inviting.
                    }
                }
            }
        }

        private void TransferCrewMissionsOnDisband(CrewRecord oldCrew, CrewRecord targetCrew, Guid playerId)
        {
            if (oldCrew == null || targetCrew == null) return;
            if (oldCrew.SavedMissions != null && oldCrew.SavedMissions.Count > 0)
            {
                for (int mi = 0; mi < oldCrew.SavedMissions.Count && targetCrew.SavedMissions.Count < 5; mi++)
                {
                    MissionEntry om = oldCrew.SavedMissions[mi];
                    bool usedSlot = false;
                    for (int gm = 0; gm < targetCrew.SavedMissions.Count; gm++)
                    {
                        if (targetCrew.SavedMissions[gm].MissionIndex == om.MissionIndex) { usedSlot = true; break; }
                    }
                    if (usedSlot)
                    {
                        byte freeSlot = 255;
                        for (byte s = 0; s < 5; s++)
                        {
                            bool busy = false;
                            for (int gm = 0; gm < targetCrew.SavedMissions.Count; gm++)
                            {
                                if (targetCrew.SavedMissions[gm].MissionIndex == s) { busy = true; break; }
                            }
                            if (!busy) { freeSlot = s; break; }
                        }
                        if (freeSlot == 255) continue;
                        om.MissionIndex = freeSlot;
                    }
                    MoveFreight(oldCrew, targetCrew, oldCrew.SavedMissions[mi], om.MissionIndex, playerId);
                    targetCrew.SavedMissions.Add(om);
                }
                RemoveCrewFreightSidecars(oldCrew.CrewId, oldCrew);
                oldCrew.SavedMissions.Clear();
            }
            if (oldCrew.ActiveContracts != null && oldCrew.ActiveContracts.Count > 0)
            {
                for (int ci = 0; ci < oldCrew.ActiveContracts.Count; ci++)
                {
                    Guid contractId = oldCrew.ActiveContracts[ci];
                    if (_db.Contracts.TryGetValue(contractId, out ContractRecord cr) && cr != null)
                        cr.CrewId = targetCrew.CrewId;
                    if (!targetCrew.ActiveContracts.Contains(contractId))
                        targetCrew.ActiveContracts.Add(contractId);
                }
                oldCrew.ActiveContracts.Clear();
            }
        }

        private void ApplyPromoteLeader(Guid crewId, Guid leaderPlayerId)
        {
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) &&
                crew.MemberPlayerIds.Contains(leaderPlayerId))
                crew.LeaderPlayerId = leaderPlayerId;
        }

        private void ApplySetCrewSharedTreasury(Guid crewId, bool sharedTreasury)
        {
            if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew)) return;
            if (HostCrewRecord.ForCrew(_db, crewId) is HostCrewRecord mark)
            {
                HostCrewMoney.Toggle(_db, mark, crew, sharedTreasury);
                return;
            }
            bool wasUsing = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            crew.UseSharedTreasury = sharedTreasury;
            bool nowUsing = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            if (!wasUsing && nowUsing) FreezeCrewMembersToReserve(crew);
            else if (wasUsing && !nowUsing) RestoreCrewMembersFromReserve(crew);
        }

        private void ApplyDepositReserve(Guid playerId, int currencyRegion, int amount)
        {
            if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0) return;
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                !_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew))
                return;
            int dep = Math.Min(amount, pr.PersonalReserve[currencyRegion]);
            if (dep <= 0) return;
            pr.PersonalReserve[currencyRegion] -= dep;
            crew.Treasury[currencyRegion] = SaturatingAdd(crew.Treasury[currencyRegion], dep);
        }

        private void ApplyWithdrawFromTreasury(Guid playerId, Guid crewId, int currencyRegion, int amount)
        {
            if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0) return;
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                !_db.Crews.TryGetValue(crewId, out CrewRecord crew))
                return;
            int w = crew.Treasury != null && currencyRegion < crew.Treasury.Length
                ? Math.Min(amount, crew.Treasury[currencyRegion])
                : 0;
            if (w <= 0) return;
            if (pr.PersonalReserve == null || pr.PersonalReserve.Length < 4)
                pr.PersonalReserve = new int[4];
            crew.Treasury[currencyRegion] -= w;
            pr.PersonalReserve[currencyRegion] = SaturatingAdd(pr.PersonalReserve[currencyRegion], w);
        }


        private void ApplyTeleportPlayerToVessel(Guid playerId, Guid vesselId, ushort boatIndex)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;
            pr.SupportKind = SupportAnchorKind.Vessel;
            pr.SupportVesselId = vesselId;
            pr.SupportBoatIndex = boatIndex;
            pr.SupportPos = new Vector3(0f, 1.8f, 0f);
            pr.SupportRot = Quaternion.identity;
        }

        private bool HeldByOtherForReset(ItemRecord item, Guid resetPlayerId, bool checkCartRoot)
        {
            if (item == null) return false;
            if ((item.Placement == ItemPlacementKind.PlayerHand ||
                 item.Placement == ItemPlacementKind.PlayerBelt) &&
                item.HolderPlayerId != Guid.Empty &&
                item.HolderPlayerId != resetPlayerId)
                return true;
            ItemRecord cartRoot = checkCartRoot
                ? CargoCarrierOwnership.ResolveCartRoot(_db, item)
                : (WorldServerHost.CargoCarrierIndex(item) >= 0 ? item : null);
            return cartRoot != null &&
                   cartRoot.CargoCarrierOwnerPlayerId != Guid.Empty &&
                   cartRoot.CargoCarrierOwnerPlayerId != resetPlayerId;
        }

        private bool NeedsResetPlayerCartV1(Guid playerId, Guid disbandedCrewId)
        {
            foreach (var kv in _db.Contracts)
            {
                ContractRecord cr = kv.Value;
                if (cr == null || cr.CargoItemIds == null) continue;
                bool removedContract = (disbandedCrewId != Guid.Empty && cr.CrewId == disbandedCrewId) ||
                                       (cr.OwnerPlayerId == playerId && !cr.IsCrewContract);
                if (!removedContract) continue;
                for (int k = 0; k < cr.CargoItemIds.Count; k++)
                {
                    if (_db.Items.TryGetValue(cr.CargoItemIds[k], out ItemRecord cargoItem) && cargoItem != null &&
                        HeldByOtherForReset(cargoItem, playerId, checkCartRoot: true) !=
                        HeldByOtherForReset(cargoItem, playerId, checkCartRoot: false))
                        return true;
                }
            }
            return false;
        }

        private void ApplyResetPlayer(Guid playerId, IList<Guid> removeVessels, IList<Guid> unclaimVessels, bool checkNestedCartRoot = false)
        {
            _db.ReleaseDisconnectedPlayerHands(playerId);
            // The new character is entitled to its one-time belt scrolls again.
            WorldContentStarterBeltLedger.ForgetIssued(_db, playerId);

            var removedItemIds = new HashSet<uint>();
            foreach (var kv in _db.Items)
            {
                ItemRecord item = kv.Value;
                if (item != null &&
                    ((item.HolderPlayerId == playerId && item.Placement == ItemPlacementKind.PlayerBelt) ||
                     (WorldServerHost.CargoCarrierIndex(item) >= 0 && item.CargoCarrierOwnerPlayerId == playerId)))
                    removedItemIds.Add(kv.Key);
            }

            var removedVesselSet = new HashSet<Guid>();
            var removedBoatIndices = new HashSet<ushort>();
            if (removeVessels != null && removeVessels.Count > 0)
            {
                for (int i = 0; i < removeVessels.Count; i++)
                {
                    Guid vid = removeVessels[i];
                    if (vid == Guid.Empty) continue;
                    removedVesselSet.Add(vid);
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord vr))
                    {
                        // Offline passengers must not rejoin on a deleted (or reused) boat index.
                        foreach (var passenger in _db.Players.Values)
                        {
                            if (passenger.PlayerId == playerId || !SupportsVessel(_db, passenger, vr, out _)) continue;
                            passenger.SupportKind = SupportAnchorKind.Shore;
                            passenger.SupportVesselId = Guid.Empty;
                            passenger.SupportBoatIndex = 0;
                            passenger.SupportPos = _db.DefaultSpawnPos;
                            passenger.SupportRot = Quaternion.identity;
                            if (WorldPortCatalog.FindNearestPort(vr.RealPos, out var port, out _))
                            {
                                passenger.SupportPos = new Vector3(port.X, 1.5f, port.Z);
                                passenger.SupportSceneKey = port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh";
                            }
                        }
                        removedBoatIndices.Add(vr.BoatIndex);
                        if (_db.VesselByBoatIndex.TryGetValue(vr.BoatIndex, out Guid mapped) && mapped == vid)
                            _db.VesselByBoatIndex.Remove(vr.BoatIndex);
                        _db.Vessels.Remove(vid);
                    }
                    foreach (var crew in _db.Crews.Values)
                        crew.OwnedVesselIds.Remove(vid);
                }

                if (removedBoatIndices.Count > 0)
                {
                    foreach (VesselRecord surviving in _db.Vessels.Values)
                    {
                        if (surviving?.Moorings == null || surviving.Moorings.Count == 0)
                            continue;
                        for (int m = surviving.Moorings.Count - 1; m >= 0; m--)
                        {
                            MooringLinkDto link = surviving.Moorings[m];
                            if (link != null && link.IsVesselTarget && removedBoatIndices.Contains(link.TargetBoatIndex))
                                surviving.Moorings.RemoveAt(m);
                        }
                    }
                }

                if (removedVesselSet.Count > 0)
                {
                    foreach (var kv in _db.Items)
                    {
                        ItemRecord item = kv.Value;
                        if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                        bool attachedToRemoved = false;
                        foreach (Guid rv in removedVesselSet)
                        {
                            if (_db.IsItemAttachedToVessel(item, rv))
                            {
                                attachedToRemoved = true;
                                break;
                            }
                        }
                        if (attachedToRemoved)
                            removedItemIds.Add(kv.Key);
                    }
                }
            }

            if (unclaimVessels != null && unclaimVessels.Count > 0)
            {
                for (int i = 0; i < unclaimVessels.Count; i++)
                {
                    Guid vid = unclaimVessels[i];
                    if (vid == Guid.Empty) continue;
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord vr))
                    {
                        vr.OwnerCrewId = Guid.Empty;
                        vr.OriginalOwnerPlayerId = Guid.Empty;
                        vr.ActiveYardVisitId = Guid.Empty;
                        vr.PrivateControls = false;
                        vr.IsStored = false;
                        vr.StoredAtUtcMs = 0;
                    }
                    foreach (var crew in _db.Crews.Values)
                        crew.OwnedVesselIds.Remove(vid);
                }
            }

            foreach (VesselRecord surviving in _db.Vessels.Values)
            {
                if (surviving != null && surviving.OriginalOwnerPlayerId == playerId)
                {
                    surviving.OriginalOwnerPlayerId = Guid.Empty;
                    surviving.PrivateControls = false;
                }
            }

            ClearApplications(playerId);

            if (_db.OwnedHouseOriginalBuyers.Count > 0)
            {
                List<ushort> buyerHouseKeys = null;
                foreach (var kv in _db.OwnedHouseOriginalBuyers)
                {
                    if (kv.Value == playerId)
                        (buyerHouseKeys ?? (buyerHouseKeys = new List<ushort>())).Add(kv.Key);
                }
                if (buyerHouseKeys != null)
                {
                    for (int i = 0; i < buyerHouseKeys.Count; i++)
                        _db.OwnedHouseOriginalBuyers.Remove(buyerHouseKeys[i]);
                    _db.PersistHousesSidecar();
                }
            }

            CrewRecord oldCrew = null;
            bool oldCrewRemoved = false;
            if (_db.Players.TryGetValue(playerId, out PlayerRecord target))
            {
                if (_db.Crews.TryGetValue(target.CrewId, out oldCrew) && oldCrew != null)
                {
                    oldCrew.MemberPlayerIds.Remove(playerId);
                    if (oldCrew.MemberPlayerIds.Count == 0)
                    {
                        if (!oldCrew.IsGlobalSingleCrew)
                        {
                            _db.Crews.Remove(oldCrew.CrewId);
                            RemoveCrewFreightSidecars(oldCrew.CrewId, oldCrew);
                            ReleaseOwnedHousesForCrew(oldCrew.CrewId);
                            oldCrewRemoved = true;
                        }
                        else
                        {
                            oldCrew.LeaderPlayerId = Guid.Empty;
                            bool treasuryEmpty = (oldCrew.Treasury[0] | oldCrew.Treasury[1] | oldCrew.Treasury[2] | oldCrew.Treasury[3]) == 0;
                            if (oldCrew.OwnedVesselIds.Count == 0 && treasuryEmpty)
                                oldCrew.StarterGrantClaimed = false;
                        }
                    }
                    else if (oldCrew.LeaderPlayerId == playerId)
                    {
                        oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                    }
                }
                _db.Players.Remove(playerId);
            }

            if (_db.Contracts.Count > 0)
            {
                var removeContracts = new List<Guid>();
                foreach (var kv in _db.Contracts)
                {
                    ContractRecord cr = kv.Value;
                    if (cr == null) continue;
                    if ((oldCrewRemoved && cr.CrewId == oldCrew.CrewId) ||
                        (cr.OwnerPlayerId == playerId && !cr.IsCrewContract))
                    {
                        removeContracts.Add(kv.Key);
                    }
                }
                for (int i = 0; i < removeContracts.Count; i++)
                {
                    Guid cid = removeContracts[i];
                    if (_db.Contracts.TryGetValue(cid, out ContractRecord removedCr) && removedCr?.CargoItemIds != null)
                    {
                        for (int k = 0; k < removedCr.CargoItemIds.Count; k++)
                        {
                            uint cargoIid = removedCr.CargoItemIds[k];
                            if (_db.Items.TryGetValue(cargoIid, out ItemRecord cargoItem) && cargoItem != null)
                            {
                                bool heldByOther = HeldByOtherForReset(cargoItem, playerId, checkNestedCartRoot);
                                if (!heldByOther)
                                    removedItemIds.Add(cargoIid);
                                else if (checkNestedCartRoot && cargoItem.MissionIndex >= 0)
                                {
                                    // Detach preserved cargo from the deleted contract so it cannot linger as live mission freight.
                                    cargoItem.MissionIndex = -1;
                                    cargoItem.LifecycleRevision++;
                                }
                            }
                        }
                    }
                    _db.Contracts.Remove(cid);
                    if (oldCrew != null && !oldCrewRemoved)
                        oldCrew.ActiveContracts.Remove(cid);
                }
            }

            if (removedItemIds.Count > 0)
            {
                bool addedChild;
                do
                {
                    addedChild = false;
                    foreach (var kv in _db.Items)
                    {
                        ItemRecord item = kv.Value;
                        if (item != null && item.ParentItemId != 0 &&
                            !removedItemIds.Contains(kv.Key) &&
                            removedItemIds.Contains(item.ParentItemId))
                        {
                            removedItemIds.Add(kv.Key);
                            addedChild = true;
                        }
                    }
                }
                while (addedChild);

                foreach (uint iid in removedItemIds)
                    _db.Items.Remove(iid);
            }

            PurgeCreditLedgerForReset(playerId, removedItemIds);

            foreach (ItemRecord survivingItem in _db.Items.Values)
            {
                if (survivingItem == null || survivingItem.Placement == ItemPlacementKind.Tombstone) continue;
                if (survivingItem.OwnerPlayerId == playerId)
                {
                    survivingItem.OwnerPlayerId = Guid.Empty;
                    if (survivingItem.AccessMode == ItemAccessMode.Personal)
                        survivingItem.AccessMode = ItemAccessMode.Public;
                    survivingItem.LifecycleRevision++;
                }
            }

            if (_replayingWal)
                RecordReplayedEntityPrune(playerId, removedBoatIndices, removedVesselSet, removedItemIds);
        }

        private void RecordReplayedEntityPrune(Guid playerId, IEnumerable<ushort> boats, IEnumerable<Guid> vessels, IEnumerable<uint> items)
        {
            ReplayedEntityPrunes.Add(new ReplayedEntityPrune
            {
                PlayerId = playerId,
                BoatIndices = boats != null ? new List<ushort>(boats) : null,
                VesselIds = vessels != null ? new List<Guid>(vessels) : null,
                ItemIds = items != null ? new List<uint>(items) : null,
            });
        }

        private bool TryPlanResetPlayerLocked(
            Guid playerId,
            Predicate<ushort> isBoatBusyExternal,
            out PlayerRecord pr,
            out List<Guid> removeVessels,
            out bool needsCartV1,
            out string error)
        {
            pr = null;
            removeVessels = new List<Guid>();
            needsCartV1 = false;
            error = null;
            if (playerId == Guid.Empty)
            {
                error = "Invalid player ID.";
                return false;
            }
            if (!_db.Players.TryGetValue(playerId, out pr) || pr == null)
            {
                error = "Player record not found.";
                return false;
            }
            if (AdminQuarantineVault.Active(_db))
            {
                error = AdminQuarantineVault.ResetPlayerBlock;
                return false;
            }
            if (HostCrewRecord.Read(_db)?.OwnerPlayerId == playerId)
            {
                error = "The original owner cannot be reset while this host world exists.";
                return false;
            }
            bool disbandsCrew = false;
            if (_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew) && crew != null && !crew.IsGlobalSingleCrew)
            {
                int otherMembers = 0;
                for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
                {
                    if (crew.MemberPlayerIds[i] != playerId)
                        otherMembers++;
                }
                disbandsCrew = otherMembers == 0;
            }
            if (RentalWal.HasActiveLease(_db, playerId, disbandsCrew && crew != null ? crew.CrewId : Guid.Empty))
            {
                error = "Return the rented vessel before resetting this profile.";
                return false;
            }
            // A surviving crew owns its fleet, even when the departing player bought it.
            // Use current ownership, not the crew's potentially stale vessel index.
            foreach (var vessel in _db.Vessels.Values)
            {
                if (vessel == null) continue;
                bool owned = vessel.OwnerCrewId == Guid.Empty
                    ? vessel.OriginalOwnerPlayerId == playerId
                    : disbandsCrew && vessel.OwnerCrewId == crew.CrewId;
                if (vessel.AdminStored && vessel.StorageKind != 3 && (owned || vessel.OriginalOwnerPlayerId == playerId))
                {
                    error = "Restore quarantined vessel #" + vessel.BoatIndex + " before resetting this profile.";
                    return false;
                }
                if (!owned) continue;
                if (RentalWal.IsLeased(_db, vessel.VesselId))
                {
                    error = "Return the rented vessel before resetting this profile.";
                    return false;
                }
                if (vessel.ActiveYardVisitId != Guid.Empty || isBoatBusyExternal?.Invoke(vessel.BoatIndex) == true)
                {
                    error = "Vessel #" + vessel.BoatIndex + " is in use. Finish the yard visit or game and clear passengers before reset.";
                    return false;
                }
                foreach (var other in _db.Players.Values)
                {
                    if (other.PlayerId == playerId) continue;
                    bool aboard = SupportsVessel(_db, other, vessel, out bool conflict);
                    if (conflict || (aboard && other.IsOnline))
                    {
                        error = "Another player is anchored to vessel #" + vessel.BoatIndex + ". Move them ashore before reset.";
                        return false;
                    }
                }
                removeVessels.Add(vessel.VesselId);
            }


            Guid disbandedCrewId = disbandsCrew && crew != null ? crew.CrewId : Guid.Empty;
            needsCartV1 = NeedsResetPlayerCartV1(playerId, disbandedCrewId);
            if (needsCartV1 && (!_db.IsDurableCommandWorld || _wal?.CanWriteDurableCommands != true))
            {
                error = "Cannot reset player while another player's port cart holds nested contract cargo in a legacy world.";
                return false;
            }
            if (HasResetNativeFixtureConflict(playerId, disbandedCrewId, removeVessels))
            {
                error = "Remove native wall or lamp fixtures before resetting this profile.";
                return false;
            }
            return true;
        }

        private void RemoveCrewFreightSidecars(Guid crewId, CrewRecord crew = null)
        {
            if (crewId == Guid.Empty) return;
            if (crew?.SavedMissions != null)
            {
                for (int i = 0; i < crew.SavedMissions.Count; i++)
                    _db.Sidecars.Remove(FreightKey(crewId, crew.SavedMissions[i].MissionIndex));
            }
            string prefix = "freight:v1:" + crewId.ToString("N") + ":";
            List<string> stale = null;
            foreach (string key in _db.Sidecars.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    (stale ?? (stale = new List<string>())).Add(key);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    _db.Sidecars.Remove(stale[i]);
            }
        }

        private bool HasResetNativeFixtureConflict(Guid playerId, Guid disbandedCrewId, IList<Guid> removeVessels)
        {
            var removedVesselSet = new HashSet<Guid>();
            var removedBoats = new HashSet<ushort>();
            if (removeVessels != null)
            {
                for (int i = 0; i < removeVessels.Count; i++)
                {
                    Guid vid = removeVessels[i];
                    if (vid == Guid.Empty) continue;
                    removedVesselSet.Add(vid);
                    if (BlocksNativeSocketVessel(vid)) return true;
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord vr) && vr != null && vr.BoatIndex != 0)
                        removedBoats.Add(vr.BoatIndex);
                }
            }

            if (removedBoats.Count > 0)
            {
                foreach (VesselRecord surviving in _db.Vessels.Values)
                {
                    if (surviving == null || surviving.Moorings == null || removedVesselSet.Contains(surviving.VesselId))
                        continue;
                    bool mooredToRemoved = false;
                    for (int m = 0; m < surviving.Moorings.Count; m++)
                    {
                        MooringLinkDto link = surviving.Moorings[m];
                        if (link != null && link.IsVesselTarget && removedBoats.Contains(link.TargetBoatIndex))
                        {
                            mooredToRemoved = true;
                            break;
                        }
                    }
                    if (mooredToRemoved && BlocksNativeSocketVessel(surviving.VesselId))
                        return true;
                }
            }

            var predictedRemovedItems = new HashSet<uint>();
            foreach (var kv in _db.Items)
            {
                ItemRecord item = kv.Value;
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                if ((item.HolderPlayerId == playerId && item.Placement == ItemPlacementKind.PlayerBelt) ||
                    (WorldServerHost.CargoCarrierIndex(item) >= 0 && item.CargoCarrierOwnerPlayerId == playerId))
                {
                    predictedRemovedItems.Add(kv.Key);
                    continue;
                }
                if (item.HolderPlayerId == playerId && item.Placement == ItemPlacementKind.PlayerHand &&
                    item.LastConfirmedKind == SupportAnchorKind.Vessel &&
                    removedVesselSet.Contains(item.LastConfirmedVesselId))
                {
                    predictedRemovedItems.Add(kv.Key);
                    continue;
                }
                foreach (Guid rv in removedVesselSet)
                {
                    if (_db.IsItemAttachedToVessel(item, rv))
                    {
                        predictedRemovedItems.Add(kv.Key);
                        break;
                    }
                }
            }

            foreach (var kv in _db.Contracts)
            {
                ContractRecord cr = kv.Value;
                if (cr == null || cr.CargoItemIds == null) continue;
                bool removedContract = (disbandedCrewId != Guid.Empty && cr.CrewId == disbandedCrewId) ||
                                       (cr.OwnerPlayerId == playerId && !cr.IsCrewContract);
                if (!removedContract) continue;
                for (int k = 0; k < cr.CargoItemIds.Count; k++)
                {
                    uint cargoIid = cr.CargoItemIds[k];
                    if (_db.Items.TryGetValue(cargoIid, out ItemRecord cargoItem) && cargoItem != null)
                    {
                        if (!HeldByOtherForReset(cargoItem, playerId, checkCartRoot: true))
                            predictedRemovedItems.Add(cargoIid);
                    }
                }
            }

            if (predictedRemovedItems.Count > 0)
            {
                bool addedChild;
                do
                {
                    addedChild = false;
                    foreach (var kv in _db.Items)
                    {
                        ItemRecord item = kv.Value;
                        if (item != null && item.ParentItemId != 0 &&
                            !predictedRemovedItems.Contains(kv.Key) &&
                            predictedRemovedItems.Contains(item.ParentItemId))
                        {
                            predictedRemovedItems.Add(kv.Key);
                            addedChild = true;
                        }
                    }
                }
                while (addedChild);

                foreach (uint iid in predictedRemovedItems)
                {
                    if (BlocksNativeSocketItem(iid)) return true;
                    if (_db.Items.TryGetValue(iid, out ItemRecord item) && item != null &&
                        (item.NativeWall.HasValue || item.NativeSocket != NativeSocketKind.None))
                        return true;
                }
            }

            return false;
        }

        private void FreezeCrewMembersToReserve(CrewRecord crew)
        {
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_db.Players.TryGetValue(crew.MemberPlayerIds[i], out PlayerRecord member))
                    FreezePlayerToReserve(member);
            }
        }

        private void RestoreCrewMembersFromReserve(CrewRecord crew)
        {
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_db.Players.TryGetValue(crew.MemberPlayerIds[i], out PlayerRecord member))
                    RestorePlayerReserve(member);
            }
        }

        private static void FreezePlayerToReserve(PlayerRecord pr)
        {
            if (pr.PersonalReserve == null || pr.PersonalReserve.Length < 4)
                pr.PersonalReserve = new int[4];
            if (pr.Currencies == null || pr.Currencies.Length < 4)
                pr.Currencies = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (pr.Currencies[i] > 0)
                {
                    pr.PersonalReserve[i] = SaturatingAdd(pr.PersonalReserve[i], pr.Currencies[i]);
                    pr.Currencies[i] = 0;
                }
            }
        }

        private static void RestorePlayerReserve(PlayerRecord pr)
        {
            if (pr.PersonalReserve == null || pr.PersonalReserve.Length < 4) return;
            if (pr.Currencies == null || pr.Currencies.Length < 4)
                pr.Currencies = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (pr.PersonalReserve[i] > 0)
                {
                    pr.Currencies[i] = SaturatingAdd(pr.Currencies[i], pr.PersonalReserve[i]);
                    pr.PersonalReserve[i] = 0;
                }
            }
        }


    }
}
