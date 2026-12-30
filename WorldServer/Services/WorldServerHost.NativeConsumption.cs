using System;
using System.IO;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private NativeConsumptionWal _nativeConsumptionWal;

        private bool CanSendConsumeTransaction(WorldClientSession session) =>
            Database.RequiresNativeConsumption && session != null && session.SupportsNativeConsumption &&
            session.Stage == PeerJoinStage.Playing && session.PlayerId != Guid.Empty &&
            (!RequiresScopedAuthorityV1 || session.ScopedGrantSent) &&
            _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint bound) && bound == session.SessionId;

        private bool AcceptConsumeCharacterSample(WorldClientSession session, PlayerCharacterStateMsg state)
        {
            if (!Database.RequiresNativeConsumption) return state.ConsumeEpoch == 0;
            if (!CanSendConsumeTransaction(session) || state.ConsumeEpoch != Database.WorldEpoch ||
                state.ConsumeSession != session.SessionId || state.ConsumeOperation != session.ConsumeOperation ||
                state.ConsumeSequence == 0 || !IsNewRescueSample(state.ConsumeSequence, session.ConsumeSequence))
                return false;
            session.ConsumeSequence = state.ConsumeSequence;
            return true;
        }

        // ReliableOrdered delivery can bunch up after packet loss. A tagged exact
        // final zero must not get lost behind a preceding normal throttle window.
        // On success the queue is removed, so there is no second bypass for this dose.
        internal bool IsMushroomQueueCompletion(Guid player, PlayerCharacterStateMsg state)
        {
            if (!Database.RequiresMushroomDelivery || state.MushroomOperation == 0 || state.MushroomRemaining != 0) return false;
            var prior = Database.ReadMushroomDose(player);
            return prior.Accepts(state.MushroomOperation, 0f);
        }

        // Only the first authenticated observation or an exact reduction of the queue
        // persists these private meters. Duplicate and ordinary samples do not fsync.
        internal bool AcceptMushroomProgress(Guid player, PlayerCharacterStateMsg state, long utcMs)
        {
            if (!Database.RequiresMushroomDelivery) return state.MushroomOperation == 0;
            var prior = Database.ReadMushroomDose(player);
            if (!prior.IsActive) return state.MushroomRemaining == 0f;
            if (prior.Accepts(state.MushroomOperation, state.MushroomRemaining))
            {
                if (prior.HasBeenObserved && state.MushroomRemaining == prior.Remaining) return true;
                try
                {
                    if (!Database.Players.TryGetValue(player, out var owner)) return false;
                    // Match the ordinary character save bounds before journaling;
                    // a vanilla meter can briefly overshoot (e.g. negative sleep).
                    float green = ClampFiniteNeed(state.TobaccoGreen, 0f, 200f, owner.TobaccoGreen);
                    float black = ClampFiniteNeed(state.TobaccoBlack, 0f, 200f, owner.TobaccoBlack);
                    float sleep = ClampFiniteNeed(state.Sleep, 0f, 200f, owner.Sleep);
                    var store = _nativeConsumptionWal ?? (_nativeConsumptionWal = new NativeConsumptionWal(WalTx, fence: Checkpoints.FenceOptionalFeature));
                    if (!store.TryCommitProgress(player, state.MushroomOperation, state.MushroomRemaining,
                        green, black, sleep, utcMs, out ulong operation)) return false;
                    Economy.ObservePrivateMushroomProgress(operation, player);
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    EmitLog("[Consumption] Mushroom progress is uncertain; recover storage before further use: " + ex.Message);
                    return false;
                }
            }
            // A fresh bootstrap does not expose an expired queue. Accept its ordinary
            // needs without ever treating an untagged sample as mushroom completion.
            return prior.HasBeenObserved && utcMs >= prior.RecoverUntilUtcMs &&
                state.MushroomOperation == 0 && state.MushroomRemaining == 0;
        }

        private bool GalleyRecipeMatches(NativeConsumptionWire.Request request, int sourcePrefab)
        {
            return ModApi != null && ModApi.TryGetItem(request.Item, GalleyScopedItem.ModId, GalleyScopedItem.Key, out var value, out uint revision) &&
                revision != 0 && revision == request.Galley.StateRevision && GalleyScopedItem.VerifiedServing(value, sourcePrefab, request.Health, request.Galley);
        }

        private static bool TryComputeSoupBudget(WorldClientSession session, float[] frames, long monotonicMs,
            out double budgetAfter)
        {
            double elapsed = session.LastSoupSampleMs == 0 ? 1 :
                Math.Max(0, monotonicMs - session.LastSoupSampleMs) / 1000d;
            double available = Math.Min(1d, session.SoupBudgetSeconds + elapsed);
            double duration = 0; foreach (float dt in frames) duration += dt;
            budgetAfter = Math.Max(0, available - duration);
            return duration <= available + 1e-6;
        }

        private void AcceptFirstNativeCoconutPickup(WorldClientSession session, byte[] payload)
        {
            if (IsPaused || IsDraining ||
                !NativeConsumptionWire.TryCoconutPickup(payload, out uint bubbleId, out uint epoch, out uint item,
                    out uint revision, out var pos, out var rot) ||
                !Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble) || bubble.BubbleEpoch != epoch ||
                bubble.LeaderNetId != session.NetId || !IsPlayingHandScope(session, bubble) ||
                !bubble.MemberNetIds.Contains(session.NetId) || session.PendingTeleportVesselId != Guid.Empty ||
                session.PendingTeleportGuardUntilMs > CurrentLogicMs() ||
                !IsReasonablePos(pos) || !IsFinite(rot) || !IsReasonablePos(session.Routing.RealPos) ||
                (session.Routing.RealPos - pos).sqrMagnitude > 6f * 6f ||
                Database.Items.ContainsKey(item) || IsDeckAuthorityPending(itemId: item) ||
                BlocksNativeLampPlacement(item) || IsManagedConsumablePrefab(session, NativeConsumptionWire.CoconutPrefab))
                return;

            // Only introduce an absent identity, through the ordinary leader spawn
            // validation. An existing item, even a tombstone, can never change
            // owner or be revived by this path. Eat still checks canonical custody.
            var spawn = new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = (int)item, PrefabIndex = NativeConsumptionWire.CoconutPrefab,
                Revision = revision, Tick = CurrentLogicMs(), Sold = true, Amount = 0f,
                Health = NativeConsumptionWire.FreshCoconutHealth, Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue, HolderNetId = session.NetId, Pos = pos, Rot = rot,
            };
            if (HandleBubbleLeaderSpawnObject(bubble, session, spawn, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, spawn);
        }

        private void ObserveNativeFoodOperation(ActiveBubble bubble, WorldClientSession leader, ItemOperationResultMsg result)
        {
            if (!CanSendConsumeTransaction(leader) || !IsPlayingHandScope(leader, bubble) ||
                result.Status != ItemOperationBody.Applied || result.OperationId == 0 || result.Actor == 0 ||
                result.WorldEffects != 0 || result.Created.Length != 0 || result.Consumed.Length != 0 ||
                !_sessionsByNetId.TryGetValue(result.Actor, out var actor) || !IsPlayingHandScope(actor, bubble))
                return;

            // Salting publishes a reliable result before anyone can eat the revised item.
            // Retain only native recipe inputs with unchanged custody and ordinary scalars;
            // this is not a second path for changing placement or creating food.
            foreach (var state in result.Changed)
            {
                if (state.InstanceId <= 0 || state.Requester != result.Actor || state.RequestId != result.OperationId ||
                    state.Revision == uint.MaxValue || state.Details == null || !state.Details.HasFood ||
                    state.Details.RecipeKind != 0 || state.CrateId != 0 || state.CargoPort >= 0 ||
                    state.InventorySlot >= 0 || state.Attached || state.Nailed || !state.Sold ||
                    !Database.Items.TryGetValue((uint)state.InstanceId, out var item) || item == null ||
                    item.PrefabIndex != state.PrefabIndex || item.ItemRevision >= state.Revision ||
                    item.MissionIndex != -1 || !item.IsSold || item.Nailed || item.ParentItemId != 0 ||
                    item.NativeSocket != NativeSocketKind.None || item.NativeWall.HasValue ||
                    HasNonWorldSceneMetadata(item.SceneKey) || item.Amount != state.Amount || item.Health != state.Health ||
                    !NativeConsumptionRules.TryFood(item.PrefabIndex, out _) ||
                    item.PrefabIndex == 48 && !Database.RequiresCompleteNativeConsumption ||
                    IsManagedConsumablePrefab(leader, item.PrefabIndex) || !IsItemInBubbleScope(item, bubble) ||
                    IsDeckAuthorityPending(itemId: item.ItemId))
                    continue;

                bool directLoose = item.Placement == ItemPlacementKind.WorldShore || item.Placement == ItemPlacementKind.VesselDeck;
                if (directLoose
                    ? item.HolderPlayerId != Guid.Empty || state.HolderNetId != 0
                    : item.Placement != ItemPlacementKind.PlayerHand || item.HolderPlayerId != actor.PlayerId ||
                      state.HolderNetId != actor.NetId)
                    continue;
                if (item.VesselId == Guid.Empty)
                {
                    if (state.Frame != CoordFrame.World || (state.BoatIndex != 0 && state.BoatIndex != ushort.MaxValue))
                        continue;
                }
                else if (state.Frame != CoordFrame.Boat ||
                    !Database.TryGetVesselByBoatIndex(state.BoatIndex, out var vessel) || vessel.VesselId != item.VesselId ||
                    !bubble.SimulatedBoatIndices.Contains(state.BoatIndex) || !CanPublishScopedVessel(leader, state.BoatIndex))
                    continue;

                var details = state.Details;
                if (!IsFinite(details.Dried) || !IsFinite(details.Smoked) ||
                    !IsFinite(details.Salted) || !IsFinite(details.Spoiled) ||
                    item.ExtraValues == null || item.ExtraValues.Length < 5 ||
                    (item.ExtraValues[2] == details.Salted && item.ExtraValues[3] == details.Spoiled))
                    continue;
                SaveItemDetails(item, details);
                item.ItemRevision = state.Revision;
            }
        }
        private void LogConsumeRefusal(WorldClientSession session, NativeEatDrinkKind kind, uint itemId, int prefab, string reason, long logicMs)
        {
            if (session == null) return;
            long stamp = Math.Max(1L, logicMs);
            bool same = session.LastConsumeRefusalItem == itemId &&
                string.Equals(session.LastConsumeRefusalReason, reason, StringComparison.Ordinal);
            long minGapMs = same ? 2500L : 500L;
            if (session.LastConsumeRefusalLogMs > 0 && stamp - session.LastConsumeRefusalLogMs < minGapMs)
                return;
            session.LastConsumeRefusalLogMs = stamp;
            session.LastConsumeRefusalItem = itemId;
            session.LastConsumeRefusalReason = reason;
            EmitLog($"[Consumption] Refused {kind} for \"{SanitizeForLog(session.PlayerName)}\" item=#{itemId} (prefab={prefab}): {reason}");
        }

        private bool TryHandleNativeConsumptionEnvelope(WorldClientSession session, byte channel, DeliveryMethod method,
            ArraySegment<byte> wire)
        {
            if (!NativeConsumptionWire.IsEnvelope(wire)) return false;
            if (channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered ||
                !NativeConsumptionWire.IsBoundedClientEnvelope(wire) || !CanSendConsumeTransaction(session))
                return true;

            var reader = new NetDataReader(wire.Array, wire.Offset, wire.Offset + wire.Count);
            if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) is BubbleControlEnvelopeMsg env) ||
                reader.AvailableBytes != 0) return true;
            if (env.SubType == NativeConsumptionWire.FirstCoconutPickup)
            {
                AcceptFirstNativeCoconutPickup(session, env.Payload);
                return true;
            }
            if (env.SubType == NativeConsumptionWire.Sample)
            {
                if (NativeConsumptionWire.TrySample(env.Payload, out var state))
                    ApplyPlayerCharacterState(session, state, CurrentLogicMs(),
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ignoreThrottle: false);
                return true;
            }
            if (env.SubType != NativeConsumptionWire.Intent || !NativeConsumptionWire.TryRequest(env.Payload, out var request) ||
                request.Epoch != Database.WorldEpoch || request.Session != session.SessionId) return true;

            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            void Reply(BubbleControlEnvelopeMsg reply)
            {
                if (CanSendConsumeTransaction(session))
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, reply);
            }
            if (Receipts.TryGet(session.PlayerId, request.Id, utc, out var existing))
            {
                // A receipt may be evicted; the session's applied-operation
                // high-water mark still prevents reusing its pre-action intent.
                if (existing.OperationId == session.ConsumeOperation && NativeConsumptionWal.TryRecall(existing, request, out var cached))
                    Reply(NativeConsumptionWire.Wrap(NativeConsumptionWire.Result, cached));
                return true;
            }

            if (!IsNewRescueSample(request.Sequence, session.ConsumeRequestSequence)) return true;
            // Refusals do not need a WAL row, but an abandoned request must
            // never turn into a live action on a later duplicate.
            session.ConsumeRequestSequence = request.Sequence;
            uint bubbleId = session.Routing.BubbleId;
            bool soup = request.IsSoup;
            long logicMs = CurrentLogicMs();
            double soupBudgetAfter = 0d;
            if (request.ObservedOperation < session.ConsumeOperation)
                return true; // An old reliable retry cannot change a confirmed outcome after cache eviction.
            ActiveBubble bubble = null;
            ItemRecord source = null;
            string preRefusal = null;
            if (request.ObservedOperation != session.ConsumeOperation) preRefusal = $"op-mismatch(obs={request.ObservedOperation},srv={session.ConsumeOperation})";
            else if (IsPaused || IsDraining) preRefusal = IsPaused ? "paused" : "draining";
            else if ((byte)request.Kind > (byte)NativeEatDrinkKind.Drink && !CompleteNativeConsumptionEnabled) preRefusal = "complete-disabled";
            else if (request.Kind == NativeEatDrinkKind.Soup && (session.ModFeatures & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) != 0) preRefusal = "modded-soup";
            else if (request.Kind == NativeEatDrinkKind.GalleySoup && ((session.ModFeatures & ModFeatures.GalleyPotV1) == 0 ||
                ((session.ModFeatures & ModFeatures.VittlesSoup) != 0) != (request.Galley.Mode != 0))) preRefusal = "galley-capability";
            else if (!Clusterer.CurrentBubbles.TryGetValue(bubbleId, out bubble) || !IsPlayingHandScope(session, bubble) || !bubble.MemberNetIds.Contains(session.NetId))
                preRefusal = "bubble-scope";
            else if (session.PendingTeleportVesselId != Guid.Empty || session.PendingTeleportGuardUntilMs > logicMs) preRefusal = "teleport-guard";
            else if (!Database.Items.TryGetValue(request.Item, out source) || source == null) preRefusal = "missing-item";
            else if (source.UnpaidPurchase) preRefusal = "unpaid-purchase";
            else if (!IsItemInBubbleScope(source, bubble)) preRefusal = $"item-out-of-scope(place={source.Placement})";
            else if (IsDeckAuthorityPending(itemId: request.Item)) preRefusal = "deck-authority-pending";
            else if (BlocksNativeLampPlacement(request.Item)) preRefusal = "lamp-placement-blocked";
            else if (IsManagedCarrierItem((int)request.Item)) preRefusal = "managed-carrier";
            else if (IsManagedConsumablePrefab(session, source.PrefabIndex)) preRefusal = $"managed-consumable(prefab={source.PrefabIndex})";
            else if (Economy.IsBoundFreightItem(source)) preRefusal = "bound-freight";
            else if (request.Kind == NativeEatDrinkKind.GalleySoup && request.Galley.Mode != 0 && !GalleyRecipeMatches(request, source.PrefabIndex)) preRefusal = "galley-recipe-revision";
            else if (soup && !TryComputeSoupBudget(session, request.SoupFrames, logicMs, out soupBudgetAfter)) preRefusal = "soup-budget";

            if (preRefusal != null)
            {
                LogConsumeRefusal(session, request.Kind, request.Item, source != null ? source.PrefabIndex : -1, preRefusal, logicMs);
                Reply(NativeConsumptionWire.EncodeResult(request, NativeConsumptionWire.Outcome.Refused));
                return true;
            }

            ulong operation;
            ItemRecord after;
            byte[] payload;
            try
            {
                var store = _nativeConsumptionWal ?? (_nativeConsumptionWal = new NativeConsumptionWal(WalTx, fence: Checkpoints.FenceOptionalFeature));
                if (!store.TryCommit(session.PlayerId, request, source, utc, out operation, out after, out _, out payload, out string commitRefusal))
                {
                    LogConsumeRefusal(session, request.Kind, request.Item, source.PrefabIndex, commitRefusal ?? "commit-refused", logicMs);
                    // Private retry hint only to lower a speculative revision on the same,
                    // already committed hand. Never pull a stale client upward past server state.
                    var hint = source.ItemRevision > 0 && source.ItemRevision < request.Revision &&
                        source.ItemRevision < uint.MaxValue &&
                        source.Placement == ItemPlacementKind.PlayerHand && source.HolderPlayerId == session.PlayerId &&
                        !source.Nailed && source.ParentItemId == 0 && source.MissionIndex == -1 && source.IsSold &&
                        source.NativeSocket == NativeSocketKind.None && !source.NativeWall.HasValue &&
                        source.Health == request.Health && source.Amount == request.Amount
                        ? new NativeConsumptionWire.ItemProjection(request.Epoch, 0, source.ItemId, source.ItemRevision,
                            source.PrefabIndex, source.Amount, source.Health, false)
                        : default;
                    Reply(NativeConsumptionWire.EncodeResult(request, NativeConsumptionWire.Outcome.Refused, hint));
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                EmitLog("[Consumption] Durable outcome unknown; the world must recover before any retry: " + ex.Message);
                Reply(NativeConsumptionWire.EncodeResult(request, NativeConsumptionWire.Outcome.Uncertain));
                return true;
            }

            if (soup)
            {
                // Refused or stale intents do not spend a legit player's
                // allowance. Charge only the successfully committed batch.
                session.LastSoupSampleMs = Math.Max(1L, logicMs);
                session.SoupBudgetSeconds = soupBudgetAfter;
            }
            session.ConsumeOperation = operation;
            // A server-committed drink/soup supersedes the older pour on this endpoint.
            ObserveOrderedNativeWaterChange(after);
            Reply(NativeConsumptionWire.Wrap(NativeConsumptionWire.Result, payload));

            if (after.Placement == ItemPlacementKind.Tombstone)
                ForgetPublicHandSample(session.PlayerId, after.ItemId);
            else if (session.PublicHands != null)
            {
                // Last observed pose stays valid; advance only the canonical
                // scalar revision used to seed reconnecting observers.
                foreach (var sample in session.PublicHands)
                    if (sample.State.InstanceId == (int)after.ItemId && sample.State.Revision == source.ItemRevision)
                    {
                        sample.State.Revision = after.ItemRevision;
                        sample.State.Health = after.Health;
                        sample.State.Amount = after.Amount;
                        if (request.IsSoup)
                        {
                            if (sample.State.Details == null) sample.State.Details = new ItemDetails();
                            NativeSoupSlice.CopyRecipe(sample.State.Details, after.Amount, after.Health, after.ExtraValues);
                        }
                    }
            }

            var projection = NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch, operation, after));
            var liveProjection = request.Kind == NativeEatDrinkKind.Elixir && after.PrefabIndex == 98 &&
                payload[payload.Length - 1] == 7
                ? NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch, operation, after), liveRainbow: true)
                : projection;
            foreach (uint viewerId in bubble.MemberNetIds)
                if (viewerId != session.NetId && _sessionsByNetId.TryGetValue(viewerId, out var viewer) &&
                    viewer.SupportsNativeConsumption && IsPlayingHandScope(viewer, bubble))
                    SendItemMessageToPeer(viewer, liveProjection, null);

            // A bootstrap may contain the older bottle or a public copy of the
            // now-consumed item. Only include scoped joining viewers; there is
            // nothing to spawn and the payload contains no private needs.
            void CatchUp(WorldClientSession viewer)
            {
                if (viewer != session && viewer.SupportsNativeConsumption &&
                    (viewer.Stage == PeerJoinStage.LoadingBootstrap || viewer.Stage == PeerJoinStage.WaitingCatchUpAck))
                    SendItemMessageToPeer(viewer, projection, null);
            }
            if (RequiresScopedAuthorityV1)
            {
                foreach (var viewer in _sessionsById.Values)
                    if (viewer != session && viewer.ScopedJoinItems?.Contains(after.ItemId) == true)
                        SendItemMessageToPeer(viewer, projection, null);
                Economy.ObserveProjectedJoinWrite(operation, session.PlayerId);
            }
            else if (after.VesselId != Guid.Empty && Database.Vessels.TryGetValue(after.VesselId, out var vessel))
                Replication.SendToVesselBubbleOrQueue(vessel, CatchUp, _ => { }, includeJoiningPeers: true);
            else
                Replication.SendWithinHorizontalRadius(session.Routing.RealPos,
                    ScopedReplicationService.DefaultShoreItemRadiusMeters, CatchUp, includeJoiningPeers: true);
            return true;
        }
    }

    public sealed partial class EconomyEngine
    {
        internal void ObservePrivateMushroomProgress(ulong operation, Guid owner)
        {
            lock (_txLock)
            {
                // A verified, fsynced progress record contains only its owner's meters.
                // Do not infer this witness merely from an opcode or an older operation.
                if (operation != 0 && _db.LastOperationId == operation && _wal?.LastOperationId == operation)
                    _scopedPrivateJoin?.Record(operation, _db.DomainRevision, owner);
            }
        }
    }
}
