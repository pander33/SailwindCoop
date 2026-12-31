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
        public OperationReceiptMsg PurchaseBoat(
            Guid buyerPlayerId,
            Guid requestGuid,
            int portId,
            int berthKey,
            long nowUtcMs,
            out ushort allocatedBoatIndex,
            out Guid vesselId)
        {
            allocatedBoatIndex = 0;
            vesselId = Guid.Empty;

            lock (_txLock)
            {
                if (TryGetCachedReceipt(buyerPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected && cached.ResultPayload.Length >= 18)
                    {
                        byte[] gb = new byte[16];
                        Buffer.BlockCopy(cached.ResultPayload, 0, gb, 0, 16);
                        vesselId = new Guid(gb);
                        allocatedBoatIndex = BitConverter.ToUInt16(cached.ResultPayload, 16);
                    }
                    return cached;
                }

                if (!_db.Players.TryGetValue(buyerPlayerId, out PlayerRecord buyer))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player.");

                if (!_db.Markets.TryGetValue(portId, out PortMarketRecord port))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown port.");

                BoatListingRecord listing = FindBoatListing(port, berthKey);
                if (listing == null)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Boat berth not found.");
                if (listing.Purchased)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Boat already purchased.");
                if (listing.CurrencyIndex < 0 || listing.CurrencyIndex >= 4)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid listing currency.");
                int[] buyerWallet = ResolveActiveWallet(buyer, out _);
                if (buyerWallet[listing.CurrencyIndex] < listing.Price)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                ushort boatIdx = _db.PeekNextBoatIndex();
                if (boatIdx == 0)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "No free boat index available.");
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = buyerPlayerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -listing.Price,
                        CurrencyIndex = listing.CurrencyIndex,
                        TargetBoatIndex = boatIdx,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }
                allocatedBoatIndex = boatIdx;
                vesselId = listing.VesselId != Guid.Empty ? listing.VesselId : Guid.NewGuid();
                Guid targetVesselId = vesselId;

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)3);
                    bw.Write(buyerPlayerId.ToByteArray());
                    bw.Write(portId);
                    bw.Write(berthKey);
                    bw.Write(targetVesselId.ToByteArray());
                    bw.Write(boatIdx);
                    bw.Write(listing.PrefabIndex);
                    bw.Write(listing.Price);
                    bw.Write(listing.CurrencyIndex);
                    bw.Write(listing.DockPos.x);
                    bw.Write(listing.DockPos.y);
                    bw.Write(listing.DockPos.z);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(targetVesselId.ToByteArray());
                    bw.Write(boatIdx);
                    bw.Write(buyerWallet[listing.CurrencyIndex] - listing.Price);
                });

                int listPrice = listing.Price;
                int listCurrency = listing.CurrencyIndex;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.BoatPurchase,
                    buyerPlayerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyBoatPurchase(buyerPlayerId, portId, berthKey, targetVesselId, boatIdx, listing.PrefabIndex, listPrice, listCurrency, listing.DockPos, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.BoatPurchase, buyerPlayerId, portId, -listPrice, listCurrency, 1, boatIdx, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg RefitVessel(
            Guid playerId,
            Guid requestGuid,
            Guid vesselId,
            Guid yardVisitId,
            int cost,
            int currencyIndex,
            int[] newParts,
            int[] newColors,
            long nowUtcMs,
            out uint newGeneration)
        {
            newGeneration = 0u;
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected && cached.ResultPayload.Length >= 4)
                        newGeneration = BitConverter.ToUInt32(cached.ResultPayload, 0);
                    return cached;
                }

                if (!_db.Players.TryGetValue(playerId, out PlayerRecord player) ||
                    !_db.Vessels.TryGetValue(vesselId, out VesselRecord vessel) ||
                    vessel == null ||
                    vessel.IsStored)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown or stored vessel.");

                if (RentalWal.IsLeased(_db, vesselId) || BlocksNativeSocketVessel(vesselId))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected,
                        "Return the rental or detach committed native fittings before refitting.");

                if (vessel.ActiveYardVisitId != Guid.Empty && vessel.ActiveYardVisitId != yardVisitId)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Vessel is currently being refitted.");

                int[] refitWallet = ResolveActiveWallet(player, out _);
                if (cost < 0 || currencyIndex < 0 || currencyIndex >= 4 || refitWallet[currencyIndex] < cost)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                int[] parts = newParts ?? Array.Empty<int>();
                int[] colors = newColors ?? Array.Empty<int>();
                newGeneration = vessel.Generation + 1u;
                uint gen = newGeneration;
                int refitPortId = ResolveNearestPortIdOrNone(vessel.RealPos, 650f);

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShipyardRefit,
                        PlayerId = playerId,
                        ActorNetId = player.CurrentNetId,
                        PortId = refitPortId,
                        TotalCostOrDelta = -cost,
                        CurrencyIndex = currencyIndex,
                        TargetBoatIndex = vessel.BoatIndex,
                    });
                    if (verdict.IsDenied)
                    {
                        newGeneration = 0u;
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                    }
                }

                if (BlocksNativeSocketVessel(vesselId))
                {
                    newGeneration = 0u;
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Native fittings changed during refit.");
                }
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)4);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(cost);
                    bw.Write(currencyIndex);
                    bw.Write(gen);
                    bw.Write(parts.Length);
                    for (int i = 0; i < parts.Length; i++) bw.Write(parts[i]);
                    bw.Write(colors.Length);
                    for (int i = 0; i < colors.Length; i++) bw.Write(colors[i]);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(gen);
                    bw.Write(vessel.BoatIndex);
                });

                ushort boatIdx = vessel.BoatIndex;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.ShipyardRefit,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyShipyardRefit(playerId, vesselId, cost, currencyIndex, gen, parts, colors, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.ShipyardRefit, playerId, refitPortId, -cost, currencyIndex, 0, boatIdx, nowUtcMs);
                return receipt;
            }
        }


        private void ApplyBoatPurchase(Guid buyerId, int portId, int berthKey, Guid vesselId, ushort boatIdx, int prefab, int price, int currency, Vector3 pos, ulong opId)
        {
            Guid crewId = Guid.Empty;
            Guid originalOwner = buyerId;
            if (_db.Players.TryGetValue(buyerId, out PlayerRecord buyer))
            {
                ResolveActiveWallet(buyer, out CrewRecord sharedCrew)[currency] -= price;
                crewId = buyer.CrewId;
                if (sharedCrew != null) originalOwner = HostCrewPurchaseOwner(crewId);
            }
            if (_db.Markets.TryGetValue(portId, out PortMarketRecord port))
            {
                BoatListingRecord listing = FindBoatListing(port, berthKey);
                if (listing != null) listing.Purchased = true;
                port.PortRevision++;
            }
            var vessel = new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIdx,
                Generation = 1,
                PrefabIndex = prefab,
                OwnerCrewId = crewId,
                OriginalOwnerPlayerId = originalOwner,
                RealPos = pos,
                SimState = VesselSimState.Parked,
            };
            _db.Vessels[vesselId] = vessel;
            _db.VesselByBoatIndex[boatIdx] = vesselId;
            if (boatIdx < WorldDatabase.FirstClonedBoatIndex && boatIdx >= _db.NextBoatIndex)
                _db.NextBoatIndex = (ushort)(boatIdx + 1);
            if (crewId != Guid.Empty && _db.Crews.TryGetValue(crewId, out CrewRecord crew) && !crew.OwnedVesselIds.Contains(vesselId))
                crew.OwnedVesselIds.Add(vesselId);
            AdvanceOp(opId);
        }

        private void ApplyShipyardRefit(Guid playerId, Guid vesselId, int cost, int currency, uint generation, int[] parts, int[] colors, ulong opId)
        {
            if (_db.Players.TryGetValue(playerId, out PlayerRecord p))
                ResolveActiveWallet(p, out _)[currency] -= cost;
            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord v))
            {
                v.Generation = generation;
                v.RopeLengths = Array.Empty<float>();
                v.PartLayout = (int[])parts.Clone();
                v.HullColors = (int[])colors.Clone();
                v.ActiveYardVisitId = Guid.Empty;
            }
            AdvanceOp(opId);
        }


        public bool RenameCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            string rawName,
            bool bypassAuth,
            long nowUtcMs,
            out VesselRecord renamedVessel,
            out string error)
        {
            renamedVessel = null;
            error = null;
            lock (_txLock)
            {
                VesselRecord vr = null;
                if (targetVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(targetVesselId, out vr);
                else if (targetBoatIndex > 0)
                    _db.TryGetVesselByBoatIndex(targetBoatIndex, out vr);
                if (vr == null)
                {
                    error = "Vessel not found.";
                    return false;
                }
                if (vr.IsStored)
                {
                    error = "Stored vessel cannot be renamed until restored.";
                    return false;
                }

                if (!bypassAuth)
                {
                    if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                        !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                    {
                        error = "Player or crew not found.";
                        return false;
                    }
                    if (!IsSingleCrewMode)
                    {
                        if (vr.OwnerCrewId != crew.CrewId || !vr.AllowsControls(actorPlayerId))
                        {
                            error = "Your crew does not own this vessel.";
                            return false;
                        }
                        bool isTeam = crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1;
                        if (isTeam && crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)
                        {
                            error = "Only the crew leader can rename a team vessel.";
                            return false;
                        }
                    }
                }

                string clean = SanitizeVesselName(rawName);
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.RenameVessel, nowUtcMs, bw =>
                {
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(clean);
                }, () => ApplyRenameVessel(vr.VesselId, clean));
                renamedVessel = vr;
                return true;
            }
        }

        public bool TransferCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            Guid targetCrewId,
            Guid targetPlayerId,
            long nowUtcMs,
            out VesselRecord transferredVessel,
            out string error)
            => TransferCrewVessel(
                actorPlayerId,
                targetVesselId,
                targetBoatIndex,
                targetCrewId,
                targetPlayerId,
                hasOnlineAboard: null,
                nowUtcMs,
                out transferredVessel,
                out error);

        public bool TransferCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            Guid targetCrewId,
            Guid targetPlayerId,
            Func<ushort, bool> hasOnlineAboard,
            long nowUtcMs,
            out VesselRecord transferredVessel,
            out string error)
        {
            transferredVessel = null;
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Cannot transfer vessels between crews in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord sourceCrew))
                {
                    error = "Player or crew not found.";
                    return false;
                }
                VesselRecord vr = null;
                if (targetVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(targetVesselId, out vr);
                else if (targetBoatIndex > 0)
                    _db.TryGetVesselByBoatIndex(targetBoatIndex, out vr);
                if (vr == null)
                {
                    error = "Vessel not found.";
                    return false;
                }
                if (RentalWal.IsLeased(_db, vr.VesselId))
                {
                    error = "A rented vessel must be returned to its home berth.";
                    return false;
                }
                if (vr.IsStored)
                {
                    error = "Stored vessel cannot be transferred until restored.";
                    return false;
                }
                if (vr.OwnerCrewId != sourceCrew.CrewId || !vr.AllowsControls(actorPlayerId))
                {
                    error = "Your crew does not own this vessel.";
                    return false;
                }
                bool isTeam = sourceCrew.IsExplicitTeam || sourceCrew.MemberPlayerIds.Count > 1;
                if (isTeam && sourceCrew.LeaderPlayerId != Guid.Empty && sourceCrew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can transfer a team vessel.";
                    return false;
                }
                if (vr.ActiveYardVisitId != Guid.Empty)
                {
                    error = "Complete or cancel active shipyard work before transferring.";
                    return false;
                }
                if (hasOnlineAboard != null && hasOnlineAboard(vr.BoatIndex))
                {
                    error = "Disembark all online players from the vessel first.";
                    return false;
                }
                foreach (var op in _db.Players.Values)
                {
                    if (op != null && op.IsOnline && op.SupportKind == SupportAnchorKind.Vessel && op.SupportVesselId == vr.VesselId)
                    {
                        error = "Disembark all online players from the vessel first.";
                        return false;
                    }
                }

                int liveSourceCount = 0;
                Guid fallbackVesselId = Guid.Empty;
                for (int i = 0; i < sourceCrew.OwnedVesselIds.Count; i++)
                {
                    Guid vid = sourceCrew.OwnedVesselIds[i];
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord lv) && lv != null && !lv.IsStored)
                    {
                        liveSourceCount++;
                        if (vid != vr.VesselId && fallbackVesselId == Guid.Empty)
                            fallbackVesselId = vid;
                    }
                }
                if (liveSourceCount < 2)
                {
                    error = "Cannot transfer your last vessel.";
                    return false;
                }

                CrewRecord destCrew = null;
                if (targetCrewId != Guid.Empty)
                    _db.Crews.TryGetValue(targetCrewId, out destCrew);
                else if (targetPlayerId != Guid.Empty && _db.Players.TryGetValue(targetPlayerId, out PlayerRecord targetPlayer))
                    _db.Crews.TryGetValue(targetPlayer.CrewId, out destCrew);

                if (destCrew == null)
                {
                    error = "Target crew not found.";
                    return false;
                }
                if (destCrew.CrewId == sourceCrew.CrewId)
                {
                    error = "Target crew already owns this vessel.";
                    return false;
                }

                Guid newOrigOwner = (!destCrew.UseSharedTreasury && destCrew.MemberPlayerIds.Count == 1)
                    ? destCrew.MemberPlayerIds[0]
                    : Guid.Empty;
                Guid sourceCrewId = sourceCrew.CrewId;

                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.TransferVesselToCrew, nowUtcMs, bw =>
                {
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(destCrew.CrewId.ToByteArray());
                    bw.Write(newOrigOwner.ToByteArray());
                    bw.Write(sourceCrewId.ToByteArray());
                    bw.Write(fallbackVesselId.ToByteArray());
                }, () => ApplyTransferVesselToCrew(vr.VesselId, destCrew.CrewId, newOrigOwner, sourceCrewId, fallbackVesselId));
                transferredVessel = vr;
                return true;
            }
        }

        public bool AssignVesselToCrew(ushort boatIndex, Guid targetCrewId, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (!_db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord vr))
                {
                    error = "Vessel #" + boatIndex + " not found.";
                    return false;
                }
                if (targetCrewId != Guid.Empty && !_db.Crews.ContainsKey(targetCrewId))
                {
                    error = "Target crew not found.";
                    return false;
                }

                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AssignVesselToCrew, nowUtcMs, bw =>
                {
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(targetCrewId.ToByteArray());
                }, () => ApplyAssignVesselToCrew(vr.VesselId, targetCrewId));
                return true;
            }
        }

        internal int RecoverVesselsFromMissingCrews(long nowUtcMs)
        {
            lock (_txLock)
            {
                int recovered = 0;
                foreach (var vessel in _db.Vessels.Values)
                {
                    if (vessel.OwnerCrewId == Guid.Empty || _db.Crews.ContainsKey(vessel.OwnerCrewId) ||
                        vessel.OriginalOwnerPlayerId == Guid.Empty ||
                        !_db.Players.TryGetValue(vessel.OriginalOwnerPlayerId, out var owner) ||
                        !_db.Crews.TryGetValue(owner.CrewId, out var crew) || !crew.MemberPlayerIds.Contains(owner.PlayerId))
                        continue;

                    // This is the same durable reassignment used by the panel.
                    CommitCrewMutation(owner.PlayerId, CrewMutationSubOp.AssignVesselToCrew, nowUtcMs, bw =>
                    {
                        bw.Write(vessel.VesselId.ToByteArray());
                        bw.Write(crew.CrewId.ToByteArray());
                    }, () => ApplyAssignVesselToCrew(vessel.VesselId, crew.CrewId));
                    recovered++;
                }
                return recovered;
            }
        }

        public VesselRecord ClaimOrRegisterPurchasedSceneVessel(ushort boatIndex, Guid buyerPlayerId, Vector3 pos, long nowUtcMs)
        {
            if (boatIndex == 0 || boatIndex >= WorldDatabase.FirstClonedBoatIndex || boatIndex == ushort.MaxValue) return null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(buyerPlayerId, out PlayerRecord buyer))
                    return null;
                Guid targetCrewId = buyer.CrewId;
                bool buyerInSharedTeam = IsSingleCrewMode ||
                    (_db.Crews.TryGetValue(targetCrewId, out CrewRecord buyerCrew) &&
                     buyerCrew.UseSharedTreasury &&
                     (buyerCrew.IsExplicitTeam || buyerCrew.IsGlobalSingleCrew || buyerCrew.MemberPlayerIds.Count > 1));
                Guid originalOwner = buyerInSharedTeam ? HostCrewPurchaseOwner(targetCrewId) : buyerPlayerId;

                if (_db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord existing))
                {
                    if (existing == null || existing.IsStored || existing.IsDynamicClone)
                        return null;
                    if (existing.OwnerCrewId != Guid.Empty && existing.OwnerCrewId != targetCrewId)
                        return null;
                    if (existing.OwnerCrewId == Guid.Empty)
                    {
                        CommitCrewMutation(buyerPlayerId, CrewMutationSubOp.RegisterSceneVessel, nowUtcMs, bw =>
                        {
                            bw.Write(existing.VesselId.ToByteArray());
                            bw.Write(boatIndex);
                            bw.Write(targetCrewId.ToByteArray());
                            bw.Write(originalOwner.ToByteArray());
                            bw.Write(existing.RealPos.x); bw.Write(existing.RealPos.y); bw.Write(existing.RealPos.z);
                        }, () => ApplyRegisterSceneVessel(existing.VesselId, boatIndex, targetCrewId, originalOwner, existing.RealPos));
                    }
                    return existing;
                }

                Guid newVesselId = Guid.NewGuid();
                CommitCrewMutation(buyerPlayerId, CrewMutationSubOp.RegisterSceneVessel, nowUtcMs, bw =>
                {
                    bw.Write(newVesselId.ToByteArray());
                    bw.Write(boatIndex);
                    bw.Write(targetCrewId.ToByteArray());
                    bw.Write(originalOwner.ToByteArray());
                    bw.Write(pos.x); bw.Write(pos.y); bw.Write(pos.z);
                }, () => ApplyRegisterSceneVessel(newVesselId, boatIndex, targetCrewId, originalOwner, pos));
                return _db.Vessels.TryGetValue(newVesselId, out VesselRecord created) ? created : null;
            }
        }

        public bool SetPlayerVesselSupport(Guid playerId, VesselRecord targetVessel, long nowUtcMs)
        {
            if (targetVessel == null) return false;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out _)) return false;
                CommitCrewMutation(playerId, CrewMutationSubOp.TeleportPlayerToVessel, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(targetVessel.VesselId.ToByteArray());
                    bw.Write(targetVessel.BoatIndex);
                }, () => ApplyTeleportPlayerToVessel(playerId, targetVessel.VesselId, targetVessel.BoatIndex));
                return true;
            }
        }


        // Legacy protocol 143 leaders create items locally after receiving the grant.
        public bool ClaimStarterSet(Guid playerId, Guid vesselId, long nowUtcMs)
        {
            if (vesselId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null || !vr.StarterSetPending)
                    return false;
                CommitCrewMutation(playerId, CrewMutationSubOp.ClaimStarterSet, nowUtcMs, bw =>
                {
                    bw.Write(vesselId.ToByteArray());
                }, () => vr.StarterSetPending = false);
                return true;
            }
        }

        // The entire set and the one-shot flag share a single WAL record. No client
        // publication, handover snapshot or subsequent checkpoint is needed to finish it.
        internal ItemRecord[] GrantStarterItems(Guid playerId, Guid vesselId, StarterItemTemplate[] templates, long nowUtcMs)
        {
            lock (_txLock)
            {
                if (!_db.Vessels.TryGetValue(vesselId, out var vessel) || vessel.IsStored || !vessel.StarterSetPending ||
                    templates == null || templates.Length == 0 || templates.Length > StarterItemTemplate.MaxCount)
                    return null;
                bool hostCrewStarter = HostCrewRecord.UsesCrewItemAccess(_db, vessel.OwnerCrewId);
                var ids = PeekNextItemIds(templates.Length);
                var items = new ItemRecord[templates.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    var t = templates[i];
                    if (ids[i] > int.MaxValue || t.PrefabIndex <= 0 ||
                        !WorldServerHost.IsFinite(t.BoatLocalPos) || !WorldServerHost.IsFinite(t.BoatLocalRot) ||
                        !WorldServerHost.IsFinite(t.Amount) || !WorldServerHost.IsFinite(t.Health)) return null;
                    items[i] = new ItemRecord
                    {
                        ItemId = ids[i], PrefabIndex = t.PrefabIndex,
                        OwnerPlayerId = hostCrewStarter ? Guid.Empty : vessel.OriginalOwnerPlayerId,
                        OwnerCrewId = hostCrewStarter ? vessel.OwnerCrewId : Guid.Empty,
                        AccessMode = hostCrewStarter ? ItemAccessMode.Crew :
                            vessel.OriginalOwnerPlayerId == Guid.Empty ? ItemAccessMode.Public : ItemAccessMode.Personal,
                        Placement = ItemPlacementKind.VesselDeck, VesselId = vesselId,
                        LocalPos = t.BoatLocalPos, LocalRot = t.BoatLocalRot,
                        LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = vesselId,
                        LastConfirmedPos = t.BoatLocalPos, LastConfirmedRot = t.BoatLocalRot,
                        Health = t.Health, Amount = t.Amount, LastTickUtcMs = nowUtcMs
                    };
                }
                CommitCrewMutation(playerId, CrewMutationSubOp.GrantStarterItems, nowUtcMs, writer =>
                {
                    writer.Write(vesselId.ToByteArray());
                    writer.Write((byte)items.Length);
                    foreach (var item in items) WorldDatabase.WriteItem(writer, item, 7);
                }, () => ApplyStarterItems(vessel, items));
                return items;
            }
        }

        private void ReplayStarterItems(BinaryReader reader)
        {
            var vesselId = new Guid(reader.ReadBytes(16));
            int count = reader.ReadByte();
            if (count == 0 || count > StarterItemTemplate.MaxCount ||
                !_db.Vessels.TryGetValue(vesselId, out var vessel) || !vessel.StarterSetPending)
                throw new InvalidDataException("Invalid starter set grant.");
            var items = new ItemRecord[count];
            var ids = new HashSet<uint>();
            for (int i = 0; i < count; i++)
            {
                var item = items[i] = WorldDatabase.ReadItem(reader, 7);
                if (item.ItemId == 0 || item.ItemId > int.MaxValue || !ids.Add(item.ItemId) ||
                    _db.Items.ContainsKey(item.ItemId) || item.VesselId != vesselId ||
                    item.Placement != ItemPlacementKind.VesselDeck || item.PrefabIndex <= 0)
                    throw new InvalidDataException("Invalid starter item.");
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Unexpected starter set trailer.");
            ApplyStarterItems(vessel, items);
        }

        private void ApplyStarterItems(VesselRecord vessel, ItemRecord[] items)
        {
            foreach (var item in items)
            {
                _db.Items.Add(item.ItemId, item);
                if (_db.NextItemId <= item.ItemId) _db.NextItemId = item.ItemId + 1;
            }
            vessel.StarterSetPending = false;
        }

        public bool ClaimStarterBoatLater(
            Guid playerId,
            int region,
            long nowUtcMs,
            out VesselRecord claimedVessel,
            out string error)
        {
            claimedVessel = null;
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Starter boats are shared in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                {
                    error = "Player record not found.";
                    return false;
                }
                if (!pr.HasCompletedInitialSpawn)
                {
                    error = "Complete initial spawn first.";
                    return false;
                }
                if (pr.StarterBoatGranted)
                {
                    error = "You have already claimed your free starter boat in this world.";
                    return false;
                }

                int clampedRegion = Math.Max(0, Math.Min(2, region));
                WorldDatabase.GetRegionStarterSpec(
                    clampedRegion,
                    out ushort primaryBoatIndex,
                    out Vector3 boatPos,
                    out Quaternion boatRot,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _);

                bool claimExistingUnowned = false;
                Guid claimVesselId = Guid.Empty;
                bool createVessel = false;
                Guid allocatedVesselId = Guid.NewGuid();
                ushort allocatedBoatIndex = 0;
                int prefabIdx = primaryBoatIndex;
                Vector3 vesselPos = boatPos;
                Quaternion vesselRot = boatRot;
                bool anchorSet = false;
                float anchorLength = 0f;
                bool needsInitialDockMooring = false;

                bool reserveCanonicalForHost = HostCrewRecord.Read(_db) is HostCrewRecord hostMark && hostMark.OwnerPlayerId != playerId;
                _db.TryGetVesselByBoatIndex(primaryBoatIndex, out VesselRecord existingPrimary);
                bool nearRegionPier = existingPrimary != null &&
                    !existingPrimary.IsStored &&
                    (existingPrimary.RealPos - boatPos).sqrMagnitude <= 250f * 250f;
                bool assignNewStarterPose = false;
                if (!reserveCanonicalForHost && existingPrimary == null)
                {
                    createVessel = true;
                    allocatedBoatIndex = primaryBoatIndex;
                    assignNewStarterPose = true;
                }
                else if (!reserveCanonicalForHost && existingPrimary != null && existingPrimary.OwnerCrewId == Guid.Empty && nearRegionPier)
                {
                    claimExistingUnowned = true;
                    claimVesselId = existingPrimary.VesselId;
                    needsInitialDockMooring = existingPrimary.Moorings.Count == 0 && !existingPrimary.AnchorSet;
                }
                else
                {
                    createVessel = true;
                    allocatedBoatIndex = _db.AllocateClonedBoatIndex();
                    if (allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex)
                    {
                        error = "No free vessel slots available.";
                        return false;
                    }
                    assignNewStarterPose = true;
                }

                if (assignNewStarterPose)
                {
                    VesselSpawnPlan starterPlan = VesselSpawnService.PlanStarterSpawn(_db, clampedRegion, prefabIdx,
                        Ports, VesselCatalog, reserveShowcase: allocatedBoatIndex != primaryBoatIndex);
                    if (!TryRunVesselSpawnPlanningHook(ref starterPlan, prefabIdx, isStarterSpawn: true, out string denyReason))
                    {
                        error = string.IsNullOrEmpty(denyReason) ? "Starter vessel spawn denied." : denyReason;
                        return false;
                    }
                    vesselPos = starterPlan.RealPos;
                    vesselRot = starterPlan.Rot;
                    anchorSet = starterPlan.AnchorSet;
                    anchorLength = starterPlan.AnchorLength;
                    needsInitialDockMooring = starterPlan.NeedsInitialDockMooring;
                }

                CommitCrewMutation(playerId, CrewMutationSubOp.ClaimStarterBoat, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(clampedRegion);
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
                }, () => ApplyClaimStarterBoat(
                    playerId, clampedRegion, claimExistingUnowned, claimVesselId,
                    createVessel, allocatedVesselId, allocatedBoatIndex, prefabIdx,
                    vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring));

                Guid resultVid = createVessel ? allocatedVesselId : claimVesselId;
                _db.Vessels.TryGetValue(resultVid, out claimedVessel);
                return claimedVessel != null;
            }
        }

        public bool StoreIdleStarterVessel(Guid vesselId, long nowUtcMs, out VesselRecord storedVessel)
        {
            storedVessel = null;
            if (vesselId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null || vr.IsStored)
                    return false;
                if (!vr.IsStarterVessel || vr.HasLeftStarterHarbour || vr.OwnerCrewId == Guid.Empty ||
                    vr.ActiveYardVisitId != Guid.Empty || BlocksNativeSocketVessel(vesselId))
                    return false;

                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.StoreIdleStarterVessel, nowUtcMs, bw =>
                {
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(nowUtcMs);
                }, () => ApplyStoreIdleStarterVessel(vesselId, nowUtcMs));

                storedVessel = vr;
                return true;
            }
        }

        private static bool IsStoredVesselRestorableBy(VesselRecord vessel, Guid playerId, Guid crewId) =>
            vessel != null && vessel.StorageKind == 1 &&
            ((crewId != Guid.Empty && vessel.OwnerCrewId == crewId) ||
             (vessel.OwnerCrewId == Guid.Empty && vessel.OriginalOwnerPlayerId == playerId));

        internal bool HasRestorableStoredVessel(Guid playerId)
        {
            if (playerId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out var player) || player == null) return false;
                foreach (var vessel in _db.Vessels.Values)
                    if (IsStoredVesselRestorableBy(vessel, playerId, player.CrewId))
                        return true;
                return false;
            }
        }

        public bool RestoreStoredVesselsForPlayer(Guid playerId, long nowUtcMs, out List<VesselRecord> restoredVessels)
        {
            restoredVessels = new List<VesselRecord>();
            if (playerId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                    return false;

                var toRestore = new List<VesselRecord>();
                foreach (var v in _db.Vessels.Values)
                {
                    if (IsStoredVesselRestorableBy(v, playerId, pr.CrewId))
                        toRestore.Add(v);
                }
                if (toRestore.Count == 0)
                    return false;

                toRestore.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                for (int i = 0; i < toRestore.Count; i++)
                {
                    VesselRecord vr = toRestore[i];
                    int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));

                    VesselSpawnPlan restorePlan = VesselSpawnService.PlanStarterSpawn(_db, region, vr.PrefabIndex,
                        Ports, VesselCatalog, reserveShowcase: vr.IsDynamicClone);
                    if (!TryRunVesselSpawnPlanningHook(ref restorePlan, vr.PrefabIndex, isStarterSpawn: true, out _))
                        continue;
                    Vector3 targetPos = restorePlan.RealPos;
                    Quaternion targetRot = restorePlan.Rot;
                    bool anchorSet = restorePlan.AnchorSet;
                    float anchorLen = restorePlan.AnchorLength;
                    bool needsMoor = restorePlan.NeedsInitialDockMooring;

                    Guid vid = vr.VesselId;
                    CommitCrewMutation(playerId, CrewMutationSubOp.RestoreStoredVessel, nowUtcMs, bw =>
                    {
                        bw.Write(vid.ToByteArray());
                        bw.Write(targetPos.x); bw.Write(targetPos.y); bw.Write(targetPos.z);
                        bw.Write(targetRot.x); bw.Write(targetRot.y); bw.Write(targetRot.z); bw.Write(targetRot.w);
                        bw.Write(anchorSet);
                        bw.Write(anchorLen);
                        bw.Write(needsMoor);
                    }, () => ApplyRestoreStoredVessel(vid, targetPos, targetRot, anchorSet, anchorLen, needsMoor));

                    restoredVessels.Add(vr);
                }
                return restoredVessels.Count > 0;
            }
        }

        public bool RecordOnsenUnlock(Guid actorPlayerId, string path, long nowUtcMs)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
                return false;
            lock (_txLock)
            {
                HashSet<string> current = ReadOnsenSetFromSidecar();
                if (current.Contains(path) || current.Count >= 64)
                    return false;
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.UnlockOnsen, nowUtcMs, bw =>
                {
                    bw.Write(path);
                }, () => ApplyUnlockOnsenInternal(path));
                return true;
            }
        }

        private HashSet<string> ReadOnsenSetFromSidecar()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (_db.Sidecars.TryGetValue("world_onsen", out byte[] bytes) && bytes != null && bytes.Length >= 4)
            {
                try
                {
                    using (var ms = new MemoryStream(bytes, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8))
                    {
                        int count = br.ReadInt32();
                        if (count >= 0 && count <= 64)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                string p = br.ReadString();
                                if (!string.IsNullOrWhiteSpace(p) && p.Length <= 1024)
                                    set.Add(p);
                            }
                        }
                    }
                }
                catch { }
            }
            return set;
        }

        private void ApplyUnlockOnsenInternal(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
                return;
            HashSet<string> set = ReadOnsenSetFromSidecar();
            if (set.Count >= 64 && !set.Contains(path))
                return;
            if (!set.Add(path))
                return;
            var sorted = new List<string>(set);
            sorted.Sort(StringComparer.Ordinal);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                    bw.Write(sorted[i] ?? "");
                bw.Flush();
                _db.Sidecars["world_onsen"] = ms.ToArray();
            }
        }

        // Policy callbacks may commit their own transactions under the reentrant lock.
        // Keep the original account, but allow a changed balance if it still covers the price.
        private bool CanCommitPurchase(Guid playerId, PlayerRecord buyer, Guid crewId, CrewRecord crew,
            int[] wallet, CrewRecord sharedCrew, int price, out string error)
        {
            if (!_db.Players.TryGetValue(playerId, out var current) || current != buyer ||
                buyer.CrewId != crewId || !_db.Crews.TryGetValue(crewId, out var currentCrew) ||
                currentCrew != crew || ResolveActiveWallet(current, out var shared) != wallet || shared != sharedCrew)
            {
                error = "Buyer or payment account changed during purchase.";
                return false;
            }
            if (wallet[3] < price)
            {
                error = "Not enough Gold Lions (" + price + " required).";
                return false;
            }
            error = "";
            return true;
        }

        private bool HouseIsOwned(ushort index) =>
            _db.OwnedHouses.TryGetValue(index, out Guid owner) && owner != Guid.Empty && _db.Crews.ContainsKey(owner);

        public bool PurchaseExclusiveHouse(Guid playerId, ushort houseSceneIdx, int goldPrice, long nowUtcMs, out string error)
        {
            error = "";
            if (!(VesselCatalog ?? VesselCatalogService.Default).IsHouseSceneIndex(houseSceneIdx) || goldPrice < 0)
            {
                error = "Invalid house.";
                return false;
            }
            ulong opId;
            int portId;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord buyer) || buyer == null)
                {
                    error = "Unknown player.";
                    return false;
                }
                Guid crewId = buyer.CrewId;
                if (!_db.Crews.TryGetValue(crewId, out var crew) || crew == null)
                {
                    error = "Crew not found.";
                    return false;
                }
                if (HouseIsOwned(houseSceneIdx))
                {
                    error = "This house is already owned by another crew.";
                    return false;
                }
                int[] wallet = ResolveActiveWallet(buyer, out CrewRecord sharedCrew);
                if (wallet == null || wallet[3] < goldPrice)
                {
                    error = "Not enough Gold Lions (" + goldPrice + " required).";
                    return false;
                }
                portId = ResolvePlayerShorePortIdOrNone(buyer, 1200f);
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = playerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -goldPrice,
                        CurrencyIndex = 3,
                        TargetBoatIndex = houseSceneIdx,
                    });
                    if (verdict.IsDenied)
                    {
                        error = string.IsNullOrWhiteSpace(verdict.Reason) ? "Operation denied by server plugin." : verdict.Reason;
                        return false;
                    }
                }
                if (!CanCommitPurchase(playerId, buyer, crewId, crew, wallet, sharedCrew, goldPrice, out error))
                    return false;
                if (HouseIsOwned(houseSceneIdx))
                {
                    error = "This house is already owned by another crew.";
                    return false;
                }
                bool usedSharedTreasury = sharedCrew != null;
                Guid walletCrewId = sharedCrew != null ? sharedCrew.CrewId : Guid.Empty;
                opId = CommitCrewMutation(playerId, CrewMutationSubOp.PurchaseHouse, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(crewId.ToByteArray());
                    bw.Write(houseSceneIdx);
                    bw.Write(goldPrice);
                    bw.Write(usedSharedTreasury);
                    bw.Write(walletCrewId.ToByteArray());
                }, () => ApplyPurchaseHouse(playerId, crewId, houseSceneIdx, goldPrice, usedSharedTreasury, walletCrewId));
            }
            NotifyCommittedCrewEconomyOp(opId, WalOpKind.BoatPurchase, playerId, portId, -goldPrice, 3, houseSceneIdx, nowUtcMs);
            return true;
        }

        public bool PurchaseCloneVessel(
            Guid playerId,
            int prefabSceneIdx,
            ushort cloneBoatIdx,
            int goldPrice,
            Vector3 berthPos,
            Quaternion spawnRot,
            long nowUtcMs,
            out VesselRecord spawned,
            out string error)
            => PurchaseCloneVessel(
                playerId,
                prefabSceneIdx,
                cloneBoatIdx,
                goldPrice,
                new VesselSpawnPlan(
                    berthPos,
                    spawnRot,
                    anchorSet: true,
                    anchorLength: VesselSpawnService.DefaultAnchorageAnchorLength,
                    needsInitialDockMooring: false,
                    usedPierBerth: false,
                    portIndex: -1),
                nowUtcMs,
                out spawned,
                out error);

        public bool PurchaseCloneVessel(
            Guid playerId,
            int prefabSceneIdx,
            ushort cloneBoatIdx,
            int goldPrice,
            VesselSpawnPlan spawnPlan,
            long nowUtcMs,
            out VesselRecord spawned,
            out string error)
        {
            spawned = null;
            error = "";
            if (prefabSceneIdx <= 0 || cloneBoatIdx < WorldDatabase.FirstClonedBoatIndex || goldPrice < 0)
            {
                error = "Invalid vessel purchase request.";
                return false;
            }
            ulong opId;
            int portId;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord buyer) || buyer == null)
                {
                    error = "Unknown player.";
                    return false;
                }
                if (!_db.Crews.TryGetValue(buyer.CrewId, out CrewRecord crew) || crew == null)
                {
                    error = "Crew not found.";
                    return false;
                }
                int[] wallet = ResolveActiveWallet(buyer, out CrewRecord sharedCrew);
                if (wallet == null || wallet[3] < goldPrice)
                {
                    error = "Not enough Gold Lions (" + goldPrice + " required).";
                    return false;
                }
                if (_db.VesselByBoatIndex.ContainsKey(cloneBoatIdx))
                {
                    error = "Boat index already allocated.";
                    return false;
                }
                Guid crewId = buyer.CrewId;
                portId = spawnPlan.PortIndex >= 0
                    ? spawnPlan.PortIndex
                    : ResolveNearestPortIdOrNone(spawnPlan.RealPos, 650f);
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = playerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -goldPrice,
                        CurrencyIndex = 3,
                        TargetBoatIndex = cloneBoatIdx,
                    });
                    if (verdict.IsDenied)
                    {
                        error = string.IsNullOrWhiteSpace(verdict.Reason) ? "Operation denied by server plugin." : verdict.Reason;
                        return false;
                    }
                }
                if (!CanCommitPurchase(playerId, buyer, crewId, crew, wallet, sharedCrew, goldPrice, out error))
                    return false;
                if (_db.VesselByBoatIndex.ContainsKey(cloneBoatIdx))
                {
                    error = "Boat index already allocated.";
                    return false;
                }
                Guid vid = Guid.NewGuid();
                bool usedSharedTreasury = sharedCrew != null;
                Guid walletCrewId = sharedCrew != null ? sharedCrew.CrewId : Guid.Empty;
                Guid origOwner = (IsSingleCrewMode || usedSharedTreasury) ? HostCrewPurchaseOwner(crew.CrewId) : playerId;
                opId = CommitCrewMutation(playerId, CrewMutationSubOp.PurchaseCloneVessel, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(vid.ToByteArray());
                    bw.Write(cloneBoatIdx);
                    bw.Write(prefabSceneIdx);
                    bw.Write(goldPrice);
                    bw.Write(spawnPlan.RealPos.x); bw.Write(spawnPlan.RealPos.y); bw.Write(spawnPlan.RealPos.z);
                    bw.Write(spawnPlan.Rot.x); bw.Write(spawnPlan.Rot.y); bw.Write(spawnPlan.Rot.z); bw.Write(spawnPlan.Rot.w);
                    bw.Write(usedSharedTreasury);
                    bw.Write(walletCrewId.ToByteArray());
                    bw.Write(origOwner.ToByteArray());
                    bw.Write(spawnPlan.AnchorSet);
                    bw.Write(spawnPlan.AnchorLength);
                    bw.Write(spawnPlan.NeedsInitialDockMooring);
                }, () => ApplyPurchaseCloneVessel(playerId, crew.CrewId, vid, cloneBoatIdx, prefabSceneIdx, goldPrice, spawnPlan, usedSharedTreasury, walletCrewId, origOwner));
                _db.Vessels.TryGetValue(vid, out spawned);
                if (spawned == null)
                    return false;
            }
            NotifyCommittedCrewEconomyOp(opId, WalOpKind.BoatPurchase, playerId, portId, -goldPrice, 3, cloneBoatIdx, nowUtcMs);
            return true;
        }

        public bool SellCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            Func<ushort, bool> hasOnlineAboard,
            Func<Guid, bool> hasMissionCargoAboard,
            long nowUtcMs,
            out VesselRecord soldSnapshot,
            out int refundGold,
            out string error)
        {
            soldSnapshot = null;
            refundGold = 0;
            error = "";
            ulong sellOpId;
            int portId;
            lock (_txLock)
            {
                if (!TryResolveVesselSale(actorPlayerId, targetVesselId, targetBoatIndex, hasOnlineAboard,
                    hasMissionCargoAboard, out var actor, out var crew, out var vr, out var fallbackVesselId,
                    out var nearestPort, out error)) return false;

                portId = nearestPort.PortIndex;
                int calcRefund = (VesselCatalog ?? VesselCatalogService.Default).GetSellRefundGold(vr.PrefabIndex, vr.PurchasePriceGold);
                int[] wallet = ResolveActiveWallet(actor, out CrewRecord sharedCrew);
                if (PluginHooks != null)
                {
                    Guid crewId = actor.CrewId;
                    Guid vesselId = vr.VesselId;
                    ushort boatIndex = vr.BoatIndex;
                    uint generation = vr.Generation;
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = actorPlayerId,
                        ActorNetId = actor.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = calcRefund,
                        CurrencyIndex = 3,
                        TargetBoatIndex = vr.BoatIndex,
                    });
                    if (verdict.IsDenied)
                    {
                        error = string.IsNullOrWhiteSpace(verdict.Reason) ? "Operation denied by server plugin." : verdict.Reason;
                        return false;
                    }
                    // A hook can sell this vessel or its fallback under the same lock.
                    // Resolve the original vessel again, even for an index-only request.
                    if (!TryResolveVesselSale(actorPlayerId, vesselId, boatIndex, hasOnlineAboard,
                        hasMissionCargoAboard, out var currentActor, out var currentCrew, out var currentVessel,
                        out fallbackVesselId, out nearestPort, out error)) return false;
                    if (currentActor != actor || actor.CrewId != crewId || currentCrew != crew ||
                        currentVessel != vr || vr.BoatIndex != boatIndex || vr.Generation != generation ||
                        nearestPort.PortIndex != portId ||
                        (VesselCatalog ?? VesselCatalogService.Default).GetSellRefundGold(vr.PrefabIndex, vr.PurchasePriceGold) != calcRefund ||
                        ResolveActiveWallet(actor, out var currentShared) != wallet || currentShared != sharedCrew)
                    {
                        error = "Vessel or refund account changed during sale.";
                        return false;
                    }
                }
                refundGold = calcRefund;
                soldSnapshot = vr.Clone();
                bool usedSharedTreasury = sharedCrew != null;
                Guid walletCrewId = sharedCrew != null ? sharedCrew.CrewId : Guid.Empty;
                Vector3 soldShorePos = new Vector3(nearestPort.X, 1.5f, nearestPort.Z);

                sellOpId = CommitCrewMutation(actorPlayerId, CrewMutationSubOp.SellVessel, nowUtcMs, bw =>
                {
                    bw.Write(actorPlayerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(calcRefund);
                    bw.Write(fallbackVesselId.ToByteArray());
                    bw.Write(usedSharedTreasury);
                    bw.Write(walletCrewId.ToByteArray());
                    bw.Write(soldShorePos.x); bw.Write(soldShorePos.y); bw.Write(soldShorePos.z);
                }, () => ApplySellVessel(actorPlayerId, crew.CrewId, vr.VesselId, calcRefund, fallbackVesselId, usedSharedTreasury, walletCrewId, soldShorePos));
            }
            NotifyCommittedCrewEconomyOp(sellOpId, WalOpKind.BoatPurchase, actorPlayerId, portId, refundGold, 3, soldSnapshot.BoatIndex, nowUtcMs);
            return true;
        }

        private bool TryResolveVesselSale(Guid actorPlayerId, Guid targetVesselId, ushort targetBoatIndex,
            Func<ushort, bool> hasOnlineAboard, Func<Guid, bool> hasMissionCargoAboard,
            out PlayerRecord actor, out CrewRecord crew, out VesselRecord vr, out Guid fallbackVesselId,
            out PortCatalogEntry nearestPort, out string error)
        {
            crew = null;
            vr = null;
            fallbackVesselId = Guid.Empty;
            nearestPort = default;
            error = "";
            if (!_db.Players.TryGetValue(actorPlayerId, out actor) || actor == null)
            {
                error = "Unknown player.";
                return false;
            }
            if (!_db.Crews.TryGetValue(actor.CrewId, out crew) || crew == null)
            {
                error = "Crew not found.";
                return false;
            }
            if (targetVesselId != Guid.Empty)
                _db.Vessels.TryGetValue(targetVesselId, out vr);
            else if (targetBoatIndex > 0)
                _db.TryGetVesselByBoatIndex(targetBoatIndex, out vr);
            if (vr == null)
            {
                error = "Vessel not found.";
                return false;
            }
            if (RentalWal.IsLeased(_db, vr.VesselId))
            {
                error = "A rented vessel must be returned to its home berth.";
                return false;
            }
            if (BlocksNativeSocketVessel(vr.VesselId))
            {
                error = "Detach committed native fittings before selling this vessel.";
                return false;
            }
            if (vr.IsStored)
            {
                error = "Stored vessel cannot be sold until restored.";
                return false;
            }
            if (!IsSingleCrewMode)
            {
                if (vr.OwnerCrewId != crew.CrewId || !vr.AllowsControls(actorPlayerId))
                {
                    error = "Your crew does not own this vessel.";
                    return false;
                }
                bool isTeam = crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1;
                if (isTeam && crew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can sell a vessel.";
                    return false;
                }
            }

            int liveCrewVesselCount = 0;
            for (int i = 0; i < crew.OwnedVesselIds.Count; i++)
            {
                Guid vid = crew.OwnedVesselIds[i];
                if (_db.Vessels.TryGetValue(vid, out VesselRecord lv) && lv != null && !lv.IsStored)
                {
                    liveCrewVesselCount++;
                    if (vid != vr.VesselId && fallbackVesselId == Guid.Empty)
                        fallbackVesselId = vid;
                }
            }
            if (liveCrewVesselCount < 2 || fallbackVesselId == Guid.Empty)
            {
                error = "Cannot sell your last vessel.";
                return false;
            }

            if (!WorldPortCatalog.FindNearestPort(vr.RealPos, out nearestPort, out float distMeters) ||
                distMeters > WorldPortCatalog.SellProximityMeters)
            {
                error = "Move vessel within " + (int)WorldPortCatalog.SellProximityMeters + "m of a port to sell it.";
                return false;
            }

            if (vr.LinearVel.sqrMagnitude >= 2.5f * 2.5f)
            {
                error = "Stop the vessel (< 2.5 m/s) before selling.";
                return false;
            }

            if (hasOnlineAboard != null && hasOnlineAboard(vr.BoatIndex))
            {
                error = "Disembark all online players from the vessel first.";
                return false;
            }

            foreach (var p in _db.Players.Values)
            {
                if (p != null && p.IsOnline && p.SupportKind == SupportAnchorKind.Vessel && p.SupportVesselId == vr.VesselId)
                {
                    error = "Disembark all online players from the vessel first.";
                    return false;
                }
            }

            if (vr.ActiveYardVisitId != Guid.Empty)
            {
                error = "Finish or cancel the active shipyard visit before selling this vessel.";
                return false;
            }

            if (hasMissionCargoAboard != null && hasMissionCargoAboard(vr.VesselId))
            {
                error = "Unload mission cargo from the vessel before selling.";
                return false;
            }
            return true;
        }

        public bool ApplyVesselRefit(Guid actorPlayerId, RefitStateMsg refit, long nowUtcMs)
        {
            if (refit == null || refit.BoatIndex == 0 || refit.Baseline || refit.Outcome != RefitOutcome.Applied)
                return false;
            if (!IsFiniteFloat(refit.HullDamage) || !IsFiniteFloat(refit.WaterLevel))
                return false;
            if (refit.Parts != null && refit.Parts.Length > VesselManifestDto.MaxParts)
                return false;
            if (refit.CustomColors != null && refit.CustomColors.Length > VesselManifestDto.MaxColors)
                return false;
            if (refit.Sails != null && refit.Sails.Length > VesselManifestDto.MaxSails)
                return false;
            if (refit.Sails != null)
            {
                for (int i = 0; i < refit.Sails.Length; i++)
                {
                    NetSailConfiguration sc = refit.Sails[i];
                    if (sc == null) continue;
                    if (!IsFiniteFloat(sc.Height) || !IsFiniteFloat(sc.MinAngle) || !IsFiniteFloat(sc.MaxAngle) ||
                        !IsFiniteFloat(sc.Health) || !IsFiniteFloat(sc.ScaleY) || !IsFiniteFloat(sc.ScaleZ))
                        return false;
                }
            }
            ulong refitOpId;
            int portId;
            lock (_txLock)
            {
                if (!_db.TryGetVesselByBoatIndex(refit.BoatIndex, out VesselRecord vr) || vr == null || vr.IsStored ||
                    RentalWal.IsLeased(_db, vr.VesselId) || BlocksNativeSocketVessel(vr.VesselId))
                    return false;
                portId = ResolveNearestPortIdOrNone(vr.RealPos, 650f);
                if (PluginHooks != null)
                {
                    uint actorNetId = actorPlayerId != Guid.Empty &&
                                      _db.Players.TryGetValue(actorPlayerId, out PlayerRecord actorPr) &&
                                      actorPr != null
                        ? actorPr.CurrentNetId
                        : 0u;
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShipyardRefit,
                        PlayerId = actorPlayerId,
                        ActorNetId = actorNetId,
                        PortId = portId,
                        TotalCostOrDelta = 0,
                        CurrencyIndex = 0,
                        TargetBoatIndex = refit.BoatIndex,
                    });
                    if (verdict.IsDenied)
                        return false;
                }
                if (BlocksNativeSocketVessel(vr.VesselId)) return false;
                int[] parts = (int[])(refit.Parts ?? Array.Empty<int>()).Clone();
                int[] colors = (int[])(refit.CustomColors ?? Array.Empty<int>()).Clone();
                NetSailConfiguration[] sails = VesselRecord.CloneSails(refit.Sails);
                string modRig = refit.ModRig ?? "";
                if (modRig.Length > RefitBody.MaxModRigChars) modRig = "";
                bool repair = refit.Repair;
                float hullDmg = refit.HullDamage;
                float waterLvl = refit.WaterLevel;

                refitOpId = CommitCrewMutation(actorPlayerId, CrewMutationSubOp.ApplyVesselRefit, nowUtcMs, bw =>
                {
                    bw.Write(refit.BoatIndex);
                    bw.Write(repair);
                    bw.Write(hullDmg);
                    bw.Write(waterLvl);
                    bw.Write(parts.Length);
                    for (int i = 0; i < parts.Length; i++) bw.Write(parts[i]);
                    bw.Write(colors.Length);
                    for (int i = 0; i < colors.Length; i++) bw.Write(colors[i]);
                    bw.Write(sails.Length);
                    for (int i = 0; i < sails.Length; i++)
                    {
                        NetSailConfiguration sc = sails[i] ?? new NetSailConfiguration();
                        bw.Write(sc.Prefab); bw.Write(sc.Mast); bw.Write(sc.Color);
                        bw.Write(sc.Height); bw.Write(sc.MinAngle); bw.Write(sc.MaxAngle);
                        bw.Write(sc.Health); bw.Write(sc.ScaleY); bw.Write(sc.ScaleZ);
                    }
                    bw.Write(modRig);
                }, () => ApplyVesselRefitInternal(refit.BoatIndex, repair, hullDmg, waterLvl, parts, colors, sails, modRig));
            }
            NotifyCommittedCrewEconomyOp(refitOpId, WalOpKind.ShipyardRefit, actorPlayerId, portId, 0L, 0, refit.BoatIndex, nowUtcMs);
            return true;
        }

        private static int ResolveNearestPortIdOrNone(Vector3 realPos, float maxDistanceMeters = 650f)
        {
            if (realPos == Vector3.zero)
                return -1;
            if (!WorldPortCatalog.FindNearestPort(realPos, out PortCatalogEntry port, out float distMeters))
                return -1;
            return distMeters <= maxDistanceMeters ? port.PortIndex : -1;
        }

        private int ResolvePlayerShorePortIdOrNone(PlayerRecord player, float maxDistanceMeters = 1200f)
        {
            if (player == null)
                return -1;
            if (player.SupportKind != SupportAnchorKind.Vessel && player.SupportPos != Vector3.zero)
            {
                int p = ResolveNearestPortIdOrNone(player.SupportPos, maxDistanceMeters);
                if (p >= 0) return p;
            }
            if (player.SupportVesselId != Guid.Empty &&
                _db.Vessels.TryGetValue(player.SupportVesselId, out VesselRecord vr) &&
                vr != null)
            {
                return ResolveNearestPortIdOrNone(vr.RealPos, maxDistanceMeters);
            }
            return -1;
        }

        private int[] ResolveRecordedWallet(Guid playerId, bool? useTreasury, Guid walletCrewId, out bool effectiveUsedTreasury)
        {
            effectiveUsedTreasury = false;
            if (useTreasury.HasValue)
            {
                effectiveUsedTreasury = useTreasury.Value;
                if (useTreasury.Value)
                {
                    return walletCrewId != Guid.Empty && _db.Crews.TryGetValue(walletCrewId, out CrewRecord wc) && wc != null
                        ? wc.Treasury
                        : null;
                }
                return playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord wp) && wp != null
                    ? wp.Currencies
                    : null;
            }
            if (playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord legacyP) && legacyP != null)
            {
                int[] w = ResolveActiveWallet(legacyP, out CrewRecord sharedCrew);
                effectiveUsedTreasury = sharedCrew != null;
                return w;
            }
            return null;
        }

        private void ApplyPurchaseHouse(
            Guid playerId,
            Guid crewId,
            ushort houseIdx,
            int goldPrice,
            bool? useTreasury = null,
            Guid walletCrewId = default(Guid))
        {
            int[] wallet = ResolveRecordedWallet(playerId, useTreasury, walletCrewId, out bool usedSharedTreasury);
            if (wallet != null && wallet[3] >= goldPrice)
                wallet[3] -= goldPrice;
            _db.OwnedHouses[houseIdx] = crewId;
            if (!usedSharedTreasury && playerId != Guid.Empty && (useTreasury.HasValue || !IsSingleCrewMode))
                _db.OwnedHouseOriginalBuyers[houseIdx] = playerId;
            else if (usedSharedTreasury && HostCrewPurchaseOwner(crewId) is Guid owner && owner != Guid.Empty)
                _db.OwnedHouseOriginalBuyers[houseIdx] = owner;
            else
                _db.OwnedHouseOriginalBuyers.Remove(houseIdx);
            _db.PersistHousesSidecar();
        }

        private void ApplyPurchaseCloneVessel(
            Guid playerId,
            Guid crewId,
            Guid vesselId,
            ushort boatIdx,
            int prefabIdx,
            int goldPrice,
            VesselSpawnPlan spawnPlan,
            bool? useTreasury = null,
            Guid walletCrewId = default(Guid),
            Guid? explicitOrigOwner = null)
        {
            int[] wallet = ResolveRecordedWallet(playerId, useTreasury, walletCrewId, out bool usedSharedTreasury);
            if (wallet != null && wallet[3] >= goldPrice)
                wallet[3] -= goldPrice;

            Guid origOwner = explicitOrigOwner.HasValue
                ? explicitOrigOwner.Value
                : ((_replayingWal ? usedSharedTreasury : IsSingleCrewMode) ? Guid.Empty : playerId);

            VesselRecord vessel = VesselSpawnService.CreateVesselRecord(
                vesselId,
                boatIdx,
                1u,
                prefabIdx,
                crewId,
                origOwner,
                goldPrice,
                spawnPlan,
                isStarterVessel: false,
                starterRegion: 0,
                starterSetPending: false);
            _db.Vessels[vesselId] = vessel;
            _db.VesselByBoatIndex[boatIdx] = vesselId;
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) && crew != null && !crew.OwnedVesselIds.Contains(vesselId))
                crew.OwnedVesselIds.Add(vesselId);
        }

        private void ApplySellVessel(
            Guid actorPlayerId,
            Guid crewId,
            Guid vesselId,
            int refundGold,
            Guid fallbackVesselId,
            bool? useTreasury = null,
            Guid walletCrewId = default(Guid),
            Vector3? soldShorePos = null)
        {
            if (_db.NativeLampSocketOwnership.HasVessel(vesselId))
                throw new System.IO.InvalidDataException("Vessel retirement conflicts with a typed native socket.");
            int[] wallet = ResolveRecordedWallet(actorPlayerId, useTreasury, walletCrewId, out _);
            if (wallet != null && refundGold > 0)
                wallet[3] = SaturatingAdd(wallet[3], refundGold);

            Vector3 vesselPos = _db.DefaultSpawnPos;
            ushort soldBoatIdx = 0;
            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) && vr != null)
            {
                soldBoatIdx = vr.BoatIndex;
                vesselPos = vr.RealPos;
                if (_db.VesselByBoatIndex.TryGetValue(vr.BoatIndex, out Guid mapped) && mapped == vesselId)
                    _db.VesselByBoatIndex.Remove(vr.BoatIndex);
                ServerModCompatCoordinator.ForgetPersistedSoldVesselSails(_db, soldBoatIdx);
                _db.Vessels.Remove(vesselId);
            }

            Vector3 shoreFallback = soldShorePos ?? (WorldPortCatalog.FindNearestPort(vesselPos, out PortCatalogEntry port, out _)
                ? new Vector3(port.X, 1.5f, port.Z)
                : _db.DefaultSpawnPos);

            foreach (var c in _db.Crews.Values)
                c?.OwnedVesselIds.Remove(vesselId);

            if (soldBoatIdx > 0)
            {
                foreach (VesselRecord surviving in _db.Vessels.Values)
                {
                    if (surviving?.Moorings == null || surviving.Moorings.Count == 0) continue;
                    for (int m = surviving.Moorings.Count - 1; m >= 0; m--)
                    {
                        MooringLinkDto link = surviving.Moorings[m];
                        if (link != null && link.IsVesselTarget && link.TargetBoatIndex == soldBoatIdx)
                            surviving.Moorings.RemoveAt(m);
                    }
                }
            }

            ushort fallbackIdx = 0;
            if (fallbackVesselId != Guid.Empty && _db.Vessels.TryGetValue(fallbackVesselId, out VesselRecord fb) && fb != null)
                fallbackIdx = fb.BoatIndex;

            foreach (var p in _db.Players.Values)
            {
                if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId)
                    continue;
                if (fallbackIdx != 0 && p.CrewId == crewId)
                {
                    p.SupportVesselId = fallbackVesselId;
                    p.SupportBoatIndex = fallbackIdx;
                    p.SupportPos = new Vector3(0f, 1.8f, 0f);
                    p.SupportRot = Quaternion.identity;
                }
                else
                {
                    p.SupportKind = SupportAnchorKind.Shore;
                    p.SupportVesselId = Guid.Empty;
                    p.SupportBoatIndex = 0;
                    p.SupportPos = shoreFallback;
                    p.SupportRot = Quaternion.identity;
                }
            }

            List<ItemRecord> toTombstone = null;
            foreach (var item in _db.Items.Values)
            {
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                if (_db.IsItemAttachedToVessel(item, vesselId))
                    (toTombstone ?? (toTombstone = new List<ItemRecord>())).Add(item);
            }
            if (toTombstone != null)
            {
                for (int i = 0; i < toTombstone.Count; i++)
                {
                    ItemRecord item = toTombstone[i];
                    item.Placement = ItemPlacementKind.Tombstone;
                    item.TombstoneReason = "VesselSold";
                    item.LifecycleRevision++;
                }
            }
        }

        private void ApplyVesselRefitInternal(
            ushort boatIndex,
            bool repair,
            float hullDamage,
            float waterLevel,
            int[] parts,
            int[] colors,
            NetSailConfiguration[] sails,
            string modRig)
        {
            if (!_db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord vr) || vr == null)
                return;
            vr.Generation++;
            // The rope array is indexed by the old rig, not by stable control IDs.
            // Live commits and WAL replay both pass here: wait for a checkpoint of the new rig.
            vr.RopeLengths = Array.Empty<float>();
            vr.HasCustomRig = true;
            vr.PartLayout = (int[])(parts ?? Array.Empty<int>()).Clone();
            vr.HullColors = (int[])(colors ?? Array.Empty<int>()).Clone();
            vr.Sails = VesselRecord.CloneSails(sails);
            vr.ModRig = modRig ?? "";
            if (repair)
            {
                vr.HullDamage = hullDamage;
                vr.WaterLevel = waterLevel;
            }
        }

        private void ReleaseOwnedHousesForCrew(Guid crewId)
        {
            if (crewId == Guid.Empty || _db.OwnedHouses.Count == 0)
                return;
            List<ushort> toRemove = null;
            foreach (var kv in _db.OwnedHouses)
            {
                if (kv.Value == crewId)
                    (toRemove ?? (toRemove = new List<ushort>())).Add(kv.Key);
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    _db.OwnedHouses.Remove(toRemove[i]);
                    _db.OwnedHouseOriginalBuyers.Remove(toRemove[i]);
                }
                _db.PersistHousesSidecar();
            }
        }

        private void MigrateOwnedHousesOnMembershipChange(
            Guid fromCrewId,
            Guid toCrewId,
            Guid actingPlayerId,
            bool transferAllFromCrew,
            bool assignBuyerWhenAllTransferred)
        {
            if (fromCrewId == Guid.Empty || toCrewId == Guid.Empty || fromCrewId == toCrewId || _db.OwnedHouses.Count == 0)
                return;
            List<ushort> toMove = null;
            foreach (var kv in _db.OwnedHouses)
            {
                if (kv.Value != fromCrewId) continue;
                bool move = transferAllFromCrew ||
                            (_db.OwnedHouseOriginalBuyers.TryGetValue(kv.Key, out Guid origBuyer) &&
                             origBuyer != Guid.Empty &&
                             origBuyer == actingPlayerId);
                if (move)
                    (toMove ?? (toMove = new List<ushort>())).Add(kv.Key);
            }
            if (toMove == null)
                return;
            for (int i = 0; i < toMove.Count; i++)
            {
                ushort hk = toMove[i];
                _db.OwnedHouses[hk] = toCrewId;
                if (assignBuyerWhenAllTransferred &&
                    actingPlayerId != Guid.Empty &&
                    !_db.OwnedHouseOriginalBuyers.ContainsKey(hk))
                {
                    _db.OwnedHouseOriginalBuyers[hk] = actingPlayerId;
                }
            }
            _db.PersistHousesSidecar();
        }


        private void ApplyRenameVessel(Guid vesselId, string cleanName)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            vr.CustomName = SanitizeVesselName(cleanName);
        }

        private void ApplyTransferVesselToCrew(
            Guid vesselId,
            Guid targetCrewId,
            Guid newOrigOwner,
            Guid oldCrewId = default(Guid),
            Guid fallbackVesselId = default(Guid))
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            Guid prevOwnerCrewId = vr.OwnerCrewId != Guid.Empty ? vr.OwnerCrewId : oldCrewId;
            if (vr.OwnerCrewId != Guid.Empty && _db.Crews.TryGetValue(vr.OwnerCrewId, out CrewRecord oldCrew))
                oldCrew.OwnedVesselIds.Remove(vesselId);
            vr.OwnerCrewId = targetCrewId;
            vr.OriginalOwnerPlayerId = newOrigOwner;
            vr.PrivateControls = false;
            if (targetCrewId != Guid.Empty && _db.Crews.TryGetValue(targetCrewId, out CrewRecord nextCrew))
            {
                if (!nextCrew.OwnedVesselIds.Contains(vesselId))
                    nextCrew.OwnedVesselIds.Add(vesselId);
            }
            if (prevOwnerCrewId != Guid.Empty && prevOwnerCrewId != targetCrewId)
            {
                VesselRecord fb = null;
                if (fallbackVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(fallbackVesselId, out fb);
                foreach (var p in _db.Players.Values)
                {
                    if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId)
                        continue;
                    if (p.CrewId != prevOwnerCrewId)
                        continue;
                    if (fb != null)
                    {
                        p.SupportVesselId = fb.VesselId;
                        p.SupportBoatIndex = fb.BoatIndex;
                        p.SupportPos = new Vector3(0f, 1.8f, 0f);
                        p.SupportRot = Quaternion.identity;
                    }
                    else
                    {
                        p.SupportKind = SupportAnchorKind.Shore;
                        p.SupportVesselId = Guid.Empty;
                        p.SupportBoatIndex = 0;
                        p.SupportPos = vr.RealPos;
                        p.SupportRot = Quaternion.identity;
                    }
                }
            }
        }

        private void ApplyAssignVesselToCrew(Guid vesselId, Guid targetCrewId)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr)) return;
            if (vr.OwnerCrewId != Guid.Empty && _db.Crews.TryGetValue(vr.OwnerCrewId, out CrewRecord oldCrew))
                oldCrew.OwnedVesselIds.Remove(vesselId);
            vr.OwnerCrewId = targetCrewId;
            if (targetCrewId == Guid.Empty)
            {
                vr.OriginalOwnerPlayerId = Guid.Empty;
            }
            else if (_db.Crews.TryGetValue(targetCrewId, out CrewRecord nextCrew))
            {
                if (vr.OriginalOwnerPlayerId != Guid.Empty && !nextCrew.MemberPlayerIds.Contains(vr.OriginalOwnerPlayerId))
                    vr.OriginalOwnerPlayerId = Guid.Empty;
                if (!nextCrew.OwnedVesselIds.Contains(vesselId))
                    nextCrew.OwnedVesselIds.Add(vesselId);
            }
            if (vr.OriginalOwnerPlayerId == Guid.Empty)
                vr.PrivateControls = false;
        }

        private void ApplyRegisterSceneVessel(Guid vesselId, ushort boatIndex, Guid ownerCrewId, Guid originalOwnerPlayerId, Vector3 pos)
        {
            if (_db.VesselByBoatIndex.TryGetValue(boatIndex, out Guid existingId) &&
                _db.Vessels.TryGetValue(existingId, out VesselRecord existing))
            {
                ApplyAssignVesselToCrew(existing.VesselId, ownerCrewId);
                if (existing.OriginalOwnerPlayerId == Guid.Empty && originalOwnerPlayerId != Guid.Empty)
                    existing.OriginalOwnerPlayerId = originalOwnerPlayerId;
                return;
            }

            var vr = new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = 1,
                PrefabIndex = boatIndex,
                OwnerCrewId = ownerCrewId,
                OriginalOwnerPlayerId = originalOwnerPlayerId,
                RealPos = pos,
                Rot = Quaternion.identity,
                SimState = VesselSimState.Parked,
            };
            _db.Vessels[vr.VesselId] = vr;
            _db.VesselByBoatIndex[vr.BoatIndex] = vr.VesselId;
            if (ownerCrewId != Guid.Empty && _db.Crews.TryGetValue(ownerCrewId, out CrewRecord crew) &&
                !crew.OwnedVesselIds.Contains(vr.VesselId))
            {
                crew.OwnedVesselIds.Add(vr.VesselId);
            }
        }


    }
}
