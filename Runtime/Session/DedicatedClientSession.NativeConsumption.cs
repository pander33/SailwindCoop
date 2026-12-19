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
        private ulong _lastElixirRainbow;
        private ulong _mushroomOperation;
        private NativeMushroomSampleCadence _mushroomCadence;

        internal bool ConsumptionPending(ShipItem item) => HasQueuedSoup(item) ||
            item != null && item == _awaitConsumeItem && _awaitConsume.Id != Guid.Empty;

        internal bool TryBeginNativeConsumption(ShipItem item, NativeEatDrinkKind kind, uint id, uint revision, float[] soupFrames = null)
        {
            if (!SupportsNativeConsumption || !_joinCommitted || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading || GameState.recovering || _awaitConsume.Id != Guid.Empty)
                return false;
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
            if (!request.IsValid) return false;
            var msg = NativeConsumptionWire.Wrap(NativeConsumptionWire.Intent, request.Encode());
            if (!SendNativeConsumptionEnvelope(msg)) return false;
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

        private void StampNativeConsumption(PlayerCharacterStateMsg state)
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
        }

        private static float ReadMushroomRemaining() =>
            Math.Max(0f, Math.Min(PlayerTobacco.instance.queuedGreen, PlayerTobacco.instance.queuedBlack));

        private bool TryPlanMushroomSample() =>
            _mushroomOperation != 0 && _awaitConsume.Id == Guid.Empty && PlayerTobacco.instance != null &&
            _mushroomCadence.TryPlan(_mushroomOperation, ReadMushroomRemaining(), Time.realtimeSinceStartup);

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
                    SupportsCompleteNativeConsumption && accepted.Retired && PlayerTobacco.instance != null)
                {
                    byte change = NativeConsumptionWire.GetMushroomChange(env.Payload);
                    if (change == 2) PlayerTobacco.instance.queuedGreen = PlayerTobacco.instance.queuedBlack = 0f;
                    // A matching live receipt adds just the newly committed dose.
                    // Publish its observation only after native application succeeds.
                    PlayerTobacco.instance.EatStrange(NativeConsumptionRules.StrangeDose(accepted.Amount));
                    if (change != 0) _mushroomOperation = accepted.Operation;
                }
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Consumption] Native cosmetic projection failed: " + ex.Message); }
            try { ItemSync.Instance?.ProjectNativeConsumption(accepted); }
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
            FlushSoupFrames();
            if (_awaitConsume.Id != Guid.Empty && Time.realtimeSinceStartup >= _consumeTimeout)
                WarnUnknownConsumption();
            // The transport can deliver the original result. Do not send a new
            // request, perform a local action, or save a speculative outcome.
        }

        private void RestoreBootstrapMushroom()
        {
            if (!SupportsCompleteNativeConsumption || PlayerTobacco.instance == null ||
                Bootstrap.LastBootstrap == null) return;
            NativeMushroomDose dose = Bootstrap.LastBootstrap.MushroomDose;
            if (!dose.IsActive) return;
            // Bootstrap has already installed saved green/black/sleep. Restore the
            // queue absolutely, never by adding the whole previous mushroom again.
            PlayerTobacco.instance.queuedGreen = PlayerTobacco.instance.queuedBlack = dose.Remaining;
            _mushroomOperation = dose.Operation;
        }

        private void ResetNativeConsumption()
        {
            _offeredNativeConsumption = SupportsNativeConsumption = false;
            ResetSoupFrames();
            _lastElixirRainbow = 0;
            if (_mushroomOperation != 0 && PlayerTobacco.instance != null)
                PlayerTobacco.instance.queuedGreen = PlayerTobacco.instance.queuedBlack = 0f;
            _mushroomOperation = 0;
            _mushroomCadence = default;
            _consumeOperation = 0; _consumeSequence = _consumeRequestSequence = 0;
            _awaitConsume = default; _awaitConsumeItem = null; _consumeWarned = false;
        }
    }
}
