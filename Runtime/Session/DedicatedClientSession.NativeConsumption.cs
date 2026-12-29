using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsNativeConsumption { get; private set; }
        private bool _offeredNativeConsumption;
        private ulong _consumeOperation;
        private uint _consumeSequence, _consumeRequestSequence;
        private NativeConsumptionWire.Request _awaitConsume;
        private ShipItem _awaitConsumeItem;
        private float _consumeTimeout;
        private bool _consumeWarned;
        private float _nextRefusalLogAt;
        private uint _lastRefusalLogItem;
        private uint _lastRefusalLogRev;
        private ulong _lastElixirRainbow;
        private ulong _mushroomOperation, _pendingMushroomOperation;
        private float _pendingMushroomAmount;
        private bool _replaceMushroomQueue;
        private PlayerRecord _pendingMushroomBootstrapMeters;
        private NativeMushroomSampleCadence _mushroomCadence;

        internal bool ConsumptionPending(ShipItem item) => HasQueuedSoup(item) ||
            item != null && item == _awaitConsumeItem && _awaitConsume.Id != Guid.Empty;

        internal bool TryBeginNativeConsumption(ShipItem item, NativeEatDrinkKind kind, uint id, uint revision, float[] soupFrames = null)
            => TryBeginNativeConsumption(item, kind, id, revision, out _, soupFrames);

        internal bool TryBeginNativeConsumption(ShipItem item, NativeEatDrinkKind kind, uint id, uint revision, out string reason, float[] soupFrames = null)
        {
            reason = null;
            if (!SupportsNativeConsumption || !_joinCommitted || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading || GameState.recovering)
            { reason = "not-playing"; return false; }
            if (_awaitConsume.Id != Guid.Empty) { reason = "awaiting-prior"; return false; }
            if (kind == NativeEatDrinkKind.StrangeMushroom && _pendingMushroomOperation != 0)
            { reason = "pending-mushroom"; return false; }
            var basis = new ConsumeVitals(NativeConsumptionRules.NativeRange(PlayerNeeds.food),
                NativeConsumptionRules.NativeRange(PlayerNeeds.water), NativeConsumptionRules.NativeRange(PlayerNeeds.sleep),
                NativeConsumptionRules.NativeRange(PlayerNeeds.protein, .01f),
                NativeConsumptionRules.NativeRange(PlayerNeeds.vitamins, .01f),
                NativeConsumptionRules.NativeRange(PlayerNeeds.alcohol));
            if (++_consumeRequestSequence == 0) ++_consumeRequestSequence;
            var pot = item as ShipItemSoup;
            var request = new NativeConsumptionWire.Request(kind, Guid.NewGuid(), WorldEpoch, SessionId, _consumeOperation,
                _consumeRequestSequence, id, revision, pot != null ? pot.currentEnergy : item.amount,
                pot != null ? pot.currentWater : item.health, basis, soupFrames);
            if (!request.IsValid) { reason = "invalid-request"; return false; }
            var msg = NativeConsumptionWire.Wrap(NativeConsumptionWire.Intent, request.Encode());
            if (!SendNativeConsumptionEnvelope(msg)) { reason = "send-blocked"; return false; }
            _awaitConsume = request;
            _awaitConsumeItem = item;
            _consumeTimeout = Time.realtimeSinceStartup + 6f;
            _consumeWarned = false;
            return true;
        }

        internal bool SendNativeCoconutPickup(uint item, uint revision, Vector3 pos, Quaternion rot)
        {
            if (!SupportsNativeConsumption || !_joinCommitted || State != DedicatedClientState.Playing ||
                !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader) return false;
            return SendNativeConsumptionEnvelope(NativeConsumptionWire.EncodeCoconutPickup(
                _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, item, revision, pos, rot));
        }

        private bool SendNativeConsumptionEnvelope(BubbleControlEnvelopeMsg msg)
        {
            if (!IsConnected || !CanSendScopedMessage(msg)) return false;
            _serverPeer.Send(Protocol.WriteShared(msg), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, msg.Payload.Length + 7);
            return true;
        }

        private void StampNativeConsumption(PlayerCharacterStateMsg state, bool departing)
        {
            if (!SupportsNativeConsumption || state == null) return;
            state.ConsumeEpoch = WorldEpoch; state.ConsumeSession = SessionId;
            state.ConsumeOperation = _consumeOperation;
            if (++_consumeSequence == 0) ++_consumeSequence;
            state.ConsumeSequence = _consumeSequence;
            if (_mushroomOperation != 0 && PlayerTobacco.instance != null)
            {
                state.MushroomOperation = _mushroomOperation;
                state.MushroomRemaining = ReadMushroomRemaining();
            }
            else if (departing)
                _mushroomCadence.StampDepartureCompletion(state, _mushroomOperation);
        }

        private static float ReadMushroomRemaining() =>
            Math.Max(0f, Math.Min(PlayerTobacco.instance.queuedGreen, PlayerTobacco.instance.queuedBlack));

        private bool TryPlanMushroomSample() =>
            _mushroomOperation != 0 && _pendingMushroomOperation == 0 &&
            _awaitConsume.Id == Guid.Empty && PlayerTobacco.instance != null &&
            _mushroomCadence.TryPlan(_mushroomOperation, ReadMushroomRemaining(), Time.realtimeSinceStartup);

        private void ObserveMushroomSampleSent(PlayerCharacterStateMsg state)
        {
            _mushroomCadence.Sent(state.MushroomOperation, state.MushroomRemaining, Time.realtimeSinceStartup);
            // Reliable ordered send precedes later gameplay messages. Keep its
            // exact zero in the cadence witness for immediate disconnect, but
            // don't treat unrelated future native queue activity as this dose.
            if (state.MushroomOperation != 0 && state.MushroomOperation == _mushroomOperation &&
                state.MushroomRemaining == 0f)
                _mushroomOperation = 0;
        }

        private bool HandleNativeConsumptionPacket(INetMessage msg, NetPeer peer, byte channel, DeliveryMethod method)
        {
            if (!(msg is BubbleControlEnvelopeMsg env) || env.SubType < NativeConsumptionWire.Intent ||
                env.SubType > NativeConsumptionWire.PublicItem) return false;
            if (!SupportsNativeConsumption || !IsServerPeer(peer) ||
                channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered) return true;
            if (env.SubType == NativeConsumptionWire.PublicItem)
            {
                // Keep native item effects in the same cut as the spawn or
                // packed bootstrap row they update. Reading the packet before
                // the scene/baseline is applied can discard a surviving bottle.
                if (!_joinCommitted)
                {
                    if (!_joinAttempt.Pending) return true;
                    if (SupportsScopedAuthorityV1) return false; // Scoped ordered mailbox.
                    HandleGameplayOrCatchUpFallback(msg.Type, msg, peer); // Legacy ordered catch-up list.
                    return true;
                }
                ReplayNativeConsumptionItem(env);
                return true;
            }
            if (env.SubType != NativeConsumptionWire.Result || !_joinCommitted ||
                !NativeConsumptionWire.TryResult(env.Payload, out Guid id, out ulong session,
                    out var outcome, out var accepted, out var after) ||
                session != SessionId || id != _awaitConsume.Id) return true;

            if (outcome == NativeConsumptionWire.Outcome.Uncertain)
            {
                WarnUnknownConsumption();
                return true;
            }

            var request = _awaitConsume;
            if (outcome == NativeConsumptionWire.Outcome.Applied &&
                (accepted.Epoch != WorldEpoch || accepted.Operation <= _consumeOperation ||
                 accepted.Item != request.Item || accepted.Revision <= request.Revision)) return true;

            // Release the native pointer before projecting a confirmed despawn.
            var heldBeforeProjection = _awaitConsumeItem;
            _awaitConsume = default; _awaitConsumeItem = null;
            if (outcome == NativeConsumptionWire.Outcome.Refused)
            {
                if (request.Kind == NativeEatDrinkKind.Soup) ResetSoupFrames();
                if (accepted.Item != 0)
                    ItemSync.Instance?.ReconcileRefusedConsumption(heldBeforeProjection, request, accepted);
                float now = Time.realtimeSinceStartup;
                if (request.Item != _lastRefusalLogItem || request.Revision != _lastRefusalLogRev || now >= _nextRefusalLogAt)
                {
                    _lastRefusalLogItem = request.Item;
                    _lastRefusalLogRev = request.Revision;
                    _nextRefusalLogAt = now + 3f;
                    Plugin.Logger?.LogWarning(FormattableString.Invariant(
                        $"[Consumption] Server refused {request.Kind} item=#{request.Item} rev={request.Revision} hp={request.Health} amt={request.Amount}"));
                }
                NotifyConsumption("The item is not ready to use. Try again once it has synced.");
                return true;
            }

            _consumeOperation = accepted.Operation;
            try
            {
                // Detach the disco child using the vanilla method BEFORE retiring its bottle.
                // Observers never receive the drinker's private receipt or disco/mushroom effects.
                if (SupportsCompleteNativeConsumption && request.Kind == NativeEatDrinkKind.Elixir &&
                    accepted.Prefab == 98 && accepted.Retired)
                {
                    byte roll = env.Payload[env.Payload.Length - 1];
                    if (roll == 6 && heldBeforeProjection is ShipItemRandomElixir e && e != null)
                        NativeConsumptionPatches.PlayDisco.Invoke(e, null);
                    if (roll == 7 && Rainbow.instance != null) Rainbow.instance.ForceShowRainbow();
                }
                else if (request.Kind == NativeEatDrinkKind.StrangeMushroom && accepted.Prefab == 48 &&
                    SupportsCompleteNativeConsumption && accepted.Retired)
                {
                    byte change = NativeConsumptionWire.GetMushroomChange(env.Payload);
                    if (change != 0)
                    {
                        _pendingMushroomOperation = accepted.Operation;
                        _pendingMushroomAmount = NativeConsumptionRules.StrangeDose(accepted.Amount);
                        _replaceMushroomQueue = change == 2;
                        ApplyPendingMushroom();
                    }
                }
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Consumption] Native cosmetic projection failed: " + ex.Message); }
            try { ItemSync.Instance?.ProjectNativeConsumption(accepted); }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Consumption] Could not project the committed item locally: " + ex.Message); }
            finally
            {
                // Add only the canonical effect. A normal local survival tick
                // between the input and its acknowledgement must not be lost.
                var before = request.Basis;
                PlayerNeeds.food = NativeConsumptionRules.NativeRange(PlayerNeeds.food + (after.Food - before.Food));
                PlayerNeeds.water = NativeConsumptionRules.NativeRange(PlayerNeeds.water + (after.Water - before.Water));
                PlayerNeeds.sleep = NativeConsumptionRules.NativeRange(PlayerNeeds.sleep + (after.Sleep - before.Sleep));
                PlayerNeeds.protein = NativeConsumptionRules.NativeRange(PlayerNeeds.protein + (after.Protein - before.Protein), .01f);
                PlayerNeeds.vitamins = NativeConsumptionRules.NativeRange(PlayerNeeds.vitamins + (after.Vitamins - before.Vitamins), .01f);
                PlayerNeeds.alcohol = NativeConsumptionRules.NativeRange(PlayerNeeds.alcohol + (after.Alcohol - before.Alcohol));
            }

            bool soundReady = PlayerNeeds.instance != null && PlayerNeeds.instance.eatCooldown <= 0f;
            if (request.Kind != NativeEatDrinkKind.Elixir && PlayerNeeds.instance != null) PlayerNeeds.instance.eatCooldown = .5f;
            if (PlayerNeedsUI.instance != null) PlayerNeedsUI.instance.ShowFeedback();
            if ((request.Kind == NativeEatDrinkKind.Drink || request.Kind == NativeEatDrinkKind.Soup && soundReady) && Refs.playerMouthCol != null)
                Refs.playerMouthCol.PlayDrinkSound();
            return true;
        }

        private static bool IsNativeConsumptionItem(INetMessage msg) =>
            msg is BubbleControlEnvelopeMsg env && env.SubType == NativeConsumptionWire.PublicItem;

        private void ReplayNativeConsumptionItem(INetMessage msg)
        {
            if (SupportsNativeConsumption && msg is BubbleControlEnvelopeMsg env &&
                NativeConsumptionWire.TryItem(env.Payload, out var item) && item.Epoch == WorldEpoch)
            {
                ItemSync.Instance?.ProjectNativeConsumption(item);
                if (SupportsCompleteNativeConsumption && _joinCommitted && item.Operation > _lastElixirRainbow &&
                    NativeConsumptionWire.HasLiveRainbow(env.Payload))
                {
                    _lastElixirRainbow = item.Operation;
                    if (Rainbow.instance != null) Rainbow.instance.ForceShowRainbow();
                }
            }
        }

        internal static void NotifyConsumption(string message)
        {
            if (NotificationUi.instance != null) NotificationUi.instance.ShowNotification(message);
        }

        private void WarnUnknownConsumption()
        {
            if (_consumeWarned) return;
            _consumeWarned = true;
            NotifyConsumption("The item-use result is unknown. Rejoin to load the confirmed state.");
        }

        private void PollNativeConsumption()
        {
            ApplyPendingMushroom();
            FlushSoupFrames();
            if (_awaitConsume.Id != Guid.Empty && Time.realtimeSinceStartup >= _consumeTimeout)
                WarnUnknownConsumption();
            // The transport can deliver the original result. Do not send a new
            // request, perform a local action, or save a speculative outcome.
        }

        private void RestoreBootstrapMushroom()
        {
            var bootstrap = Bootstrap.LastBootstrap;
            if (!SupportsCompleteNativeConsumption || bootstrap == null || !bootstrap.MushroomDose.IsActive) return;
            NativeMushroomDose dose = bootstrap.MushroomDose;
            _pendingMushroomOperation = dose.Operation;
            _pendingMushroomAmount = dose.Remaining;
            _replaceMushroomQueue = true;
            // If the native object has not awakened, its saved meters also
            // could not have been installed by the ordinary bootstrap.
            _pendingMushroomBootstrapMeters = PlayerTobacco.instance == null ? bootstrap.Player : null;
            ApplyPendingMushroom();
        }

        private void ApplyPendingMushroom()
        {
            if (_pendingMushroomOperation == 0 || !IsConnected || !_joinCommitted ||
                State != DedicatedClientState.Playing || !GameState.playing || GameState.currentlyLoading) return;

            var tobacco = PlayerTobacco.instance;
            if (tobacco == null) return; // Hold the exact confirmed dose in this session until native Awake.
            if (_pendingMushroomBootstrapMeters != null)
            {
                var player = _pendingMushroomBootstrapMeters;
                tobacco.white = SanitizeNeed(player.Tobacco, tobacco.white, 0f, 100f);
                tobacco.green = SanitizeNeed(player.TobaccoGreen, tobacco.green, 0f, 100f);
                tobacco.black = SanitizeNeed(player.TobaccoBlack, tobacco.black, 0f, 100f);
                tobacco.brown = SanitizeNeed(player.TobaccoBrown, tobacco.brown, 0f, 100f);
            }

            // Vanilla EatStrange only adds these two fields. Publish them as an
            // absolute update so the pending grant cannot be added twice.
            float green = (_replaceMushroomQueue ? 0f : tobacco.queuedGreen) + _pendingMushroomAmount;
            float black = (_replaceMushroomQueue ? 0f : tobacco.queuedBlack) + _pendingMushroomAmount;
            tobacco.queuedGreen = green;
            tobacco.queuedBlack = black;
            _mushroomOperation = _pendingMushroomOperation;
            _pendingMushroomOperation = 0;
            _pendingMushroomBootstrapMeters = null;
        }

        private void ResetNativeConsumption()
        {
            _offeredNativeDomains = _offeredNativeConsumption = _offeredCompleteNativeConsumption = SupportsNativeConsumption = false;
            ResetSoupFrames();
            _lastElixirRainbow = 0;
            if (_mushroomOperation != 0 && PlayerTobacco.instance != null)
                PlayerTobacco.instance.queuedGreen = PlayerTobacco.instance.queuedBlack = 0f;
            _mushroomOperation = 0;
            _mushroomCadence = default;
            _pendingMushroomOperation = 0;
            _pendingMushroomAmount = 0f;
            _replaceMushroomQueue = false;
            _pendingMushroomBootstrapMeters = null;
            _consumeOperation = 0; _consumeSequence = _consumeRequestSequence = 0;
            _awaitConsume = default; _awaitConsumeItem = null; _consumeWarned = false;
            _nextRefusalLogAt = 0f; _lastRefusalLogItem = 0; _lastRefusalLogRev = 0;
            NativeConsumptionPatches.ResetDiagnostics();
        }
    }
}
