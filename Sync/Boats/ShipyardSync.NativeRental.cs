using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ShipyardSync
    {
        private sealed class RentalOrder
        {
            internal ClassicRentalMessage Quote;
            internal ClassicRentalTerms Prior, Next;
            internal ulong Steam;
            internal uint Actor;
            internal float Expires;
            internal int[] Wallet;
            internal bool Prepared;
        }

        private readonly Dictionary<uint, RentalOrder> _rentalOffers = new Dictionary<uint, RentalOrder>();
        private readonly Dictionary<uint, float> _rentalRate = new Dictionary<uint, float>();
        private RentalOrder _rentalPending;
        // A successful disk write is final. Retain the fence across peer resets
        // and never retry partially applied native scene effects in this load.
        private static RentalOrder _rentalWritten;
        private static ClassicRentalProjectionFence _rentalFence;
        private static int _rentalWrittenSlot;
        internal const string RentalRecoveryNotice = "Rental saved, but the live scene is not ready. Reload the world before continuing.";

        internal static void BeforeRentalWorldLoad()
        {
            _rentalFence?.BeginLoad();
        }

        internal static bool RentalRecoveryBlocked
        {
            get
            {
                if (_rentalWritten == null) return false;
                var data = GameState.modData;
                if (_rentalFence?.CanReopen(data, GameState.playing && !GameState.currentlyLoading, () =>
                {
                    var q = _rentalWritten.Quote;
                    // The saved EO state, owned flag and receipt must all match
                    // before resuming the same world after a partial projection.
                    if (!data.TryGetValue(DiceJournal.SaveKey, out var raw) || !Guid.TryParse(raw, out Guid world) ||
                        world == Guid.Empty) return SaveSlots.currentSlot != _rentalWrittenSlot;
                    if (world != q.World) return true; // newly loaded different world
                    var scene = RentalScene(q.Ship);
                    return scene != null && scene.extraSetting == _rentalWritten.Next.Valid &&
                        EconomyOverhaulCompat.TryNativeRental(out var loaded) && loaded.Equals(_rentalWritten.Next) &&
                        ClassicRentalJournal.Read(data, _rentalWritten.Steam, q) != null;
                }) == true) ClearRentalRecovery();
                return _rentalWritten != null;
            }
        }

        private static void ClearRentalRecovery()
        {
            _rentalWritten = null;
            _rentalFence = null;
        }
        private ClassicRentalMessage _rentalClient, _rentalMirror;
        private bool _rentalMirrorApplied;
        private float _nextRentalSave, _rentalClientRetry;
        private Guid _rentalWorld;

        internal static bool AdvertiseClassicRental(CoopNet net) =>
            net != null && net.OverSteam && !SessionGateway.IsDedicatedActive && SessionGateway.IsP2PHost(net) &&
            EconomyOverhaulCompat.ClassicRentalReady && SavePatches.CargoSaveReady && SavePatches.StagedLoadReady &&
            Plugin.Cfg.ClassicHostRentals.Value && Plugin.Cfg.SharedWallet.Value && !RentalRecoveryBlocked;

        private bool RentalAuthority => AdvertiseClassicRental(_net) && WalletSync.Instance?.Shared == true && WalletSync.Ready;
        private bool RentalFollower => _net != null && _net.OverSteam && !SessionGateway.IsDedicatedActive &&
            SessionGateway.IsP2PClientOrDedicated(_net) && (_net.HostModFeatures & ClassicRentalMessage.Feature) != 0;
        internal bool UsesClassicRental => AdvertiseClassicRental(_net) || RentalFollower;
        internal bool TracksClassicRental => SessionGateway.IsP2PHost(_net) &&
            EconomyOverhaulCompat.TryNativeRental(out var terms) && ClassicRentalJournal.Tracked(GameState.modData, terms);

        private bool CanCheckpointRental => RentalAuthority && GameState.playing && !GameState.currentlyLoading &&
            !GameState.inBed && !GameState.currentShipyard && SaveLoadManager.instance != null && SaveLoadManager.readyToSave &&
            CoopBehaviour.Instance?.Items?.HasClassicCarrierSavePending != true;

        private static Guid NativeRentalWorld()
        {
            if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
            return DiceJournal.Associate(GameState.modData);
        }

        private static SaveableObject RentalScene(int id)
        {
            var objects = SaveLoadManager.instance?.GetCurrentObjects();
            if (objects == null || id <= 0 || id >= objects.Length || id >= DynamicBoatCloneManager.FirstClonedSceneIndex)
                return null;
            var scene = objects[id];
            return scene != null && scene.sceneIndex == id ? scene : null;
        }

        internal void RequestClassicRental(PurchasableBoat boat, ClassicRentalAction action)
        {
            var scene = boat != null ? boat.GetComponent<SaveableObject>() : null;
            if (scene == null || RentalScene(scene.sceneIndex) != scene ||
                (!RentalAuthority && !(RentalFollower && WalletSync.Instance?.Shared == true && _rentalWorld != Guid.Empty)))
            {
                CoopBehaviour.Notice("A Steam co-op world with a shared wallet and a ready rental checkpoint is required.");
                return;
            }

            var request = new ClassicRentalMessage { World = RentalAuthority ? NativeRentalWorld() : _rentalWorld,
                Request = Guid.NewGuid(), Step = ClassicRentalStep.Quote, Action = action, Ship = scene.sceneIndex };
            if (RentalAuthority)
            {
                uint actor = _net.MyNetId;
                if (_rentalOffers.TryGetValue(actor, out var quote) && quote.Quote.Ship == request.Ship &&
                    quote.Quote.Action == action && Time.unscaledTime < quote.Expires)
                    HandleRentalRequest(actor, 0, quote.Quote.With(ClassicRentalStep.Confirm));
                else HandleRentalRequest(actor, 0, request);
                return;
            }
            if (_rentalClient?.Step == ClassicRentalStep.Confirm)
            {
                CoopBehaviour.Notice("Waiting for the host to save the previous rental.");
                return;
            }
            if (_rentalClient?.Step == ClassicRentalStep.Offer && _rentalClient.Ship == request.Ship &&
                _rentalClient.Action == action && Time.unscaledTime < _rentalClientRetry)
                request = _rentalClient.With(ClassicRentalStep.Confirm);
            _rentalClient = request;
            _rentalClientRetry = Time.unscaledTime + 2f;
            SessionGateway.Send(_net, request.Encode(), DeliveryMethod.ReliableOrdered);
        }

        private void HandleRentalRequest(uint actor, ulong steam, ClassicRentalMessage request)
        {
            if (request.World != NativeRentalWorld() || request.Action == ClassicRentalAction.Installment) return;
            if (RentalRecoveryBlocked)
            {
                var written = _rentalWritten;
                if (written != null && written.Steam == steam && written.Quote.ScopeMatches(request) &&
                    (request.Step == ClassicRentalStep.Status || written.Quote.QuoteMatches(request)))
                    SendRentalReply(actor, steam, written.Quote.With(ClassicRentalStep.SavedNeedsReload));
                return; // Do not return or replace an Applied receipt from stale scene state.
            }
            if (!GameState.playing || GameState.currentlyLoading || !EconomyOverhaulCompat.TryNativeRental(out _)) return;
            var receipt = ClassicRentalJournal.Read(GameState.modData, steam, request);
            if (receipt != null) { SendRentalReply(actor, steam, receipt); return; }
            if (_rentalPending?.Quote.ScopeMatches(request) == true && _rentalPending.Steam == steam &&
                request.Step == ClassicRentalStep.Status) return;
            if (!CanCheckpointRental || _rentalPending != null || request.Step == ClassicRentalStep.Status)
            { SendRentalReply(actor, steam, request.With(ClassicRentalStep.Refused)); return; }
            if (request.Step == ClassicRentalStep.Quote)
            {
                if (_rentalRate.TryGetValue(actor, out float at) && Time.unscaledTime < at) return;
                _rentalRate[actor] = Time.unscaledTime + .5f;
                if (!TryRentalOrder(actor, steam, request, out var order))
                { SendRentalReply(actor, steam, request.With(ClassicRentalStep.Refused)); return; }
                order.Quote.OfferToken = Guid.NewGuid();
                _rentalOffers[actor] = order;
                SendRentalReply(actor, steam, order.Quote);
                return;
            }
            if (request.Step != ClassicRentalStep.Confirm || !_rentalOffers.TryGetValue(actor, out var offered) ||
                offered.Steam != steam || !offered.Quote.QuoteMatches(request) || Time.unscaledTime >= offered.Expires ||
                !TryRentalOrder(actor, steam, request, out var confirmed) || !request.QuoteMatches(confirmed.Quote) ||
                !offered.Prior.Equals(confirmed.Prior) || !offered.Next.Equals(confirmed.Next))
            { SendRentalReply(actor, steam, request.With(ClassicRentalStep.Refused)); return; }
            _rentalOffers.Remove(actor);
            QueueRentalCheckpoint(confirmed);
        }

        private void QueueRentalCheckpoint(RentalOrder order)
        {
            _rentalPending = order;
            _rentalPending.Expires = Time.unscaledTime + 20f;
            _nextRentalSave = 0f;
        }

        private bool TryRentalOrder(uint actor, ulong steam, ClassicRentalMessage request, out RentalOrder order)
        {
            order = null;
            var so = RentalScene(request.Ship);
            var boat = so != null ? so.GetComponent<PurchasableBoat>() : null;
            if (boat == null || CoopBehaviour.Instance?.Players == null ||
                !CoopBehaviour.Instance.Players.TryGetPlacedPlayerRealPos(actor, out var actorPos) ||
                (CoordSpace.LocalToReal(boat.transform.position) - actorPos).sqrMagnitude > 35f * 35f ||
                (request.Action == ClassicRentalAction.Return && !EmptyRentalDeck(boat)) ||
                !EconomyOverhaulCompat.TryNativeRentalQuote(boat, request.Ship, request.Action, out var prior, out var next, out int debit) ||
                !ClassicRentalJournal.MaySettle(GameState.modData, prior, request.Action,
                    steam == 0 && actor == _net.MyNetId && SessionGateway.IsP2PHost(_net)) ||
                (prior.Valid != so.extraSetting)) return false;
            var bound = next.Valid ? next : prior;
            if (!FundsAfter(PlayerGold.currency, bound.Coin, debit, out _)) return false;
            var quote = request.With(ClassicRentalStep.Offer);
            quote.Day = GameState.day; quote.Coin = bound.Coin; quote.Debit = debit; quote.Terms = bound;
            order = new RentalOrder { Actor = actor, Steam = steam, Quote = quote, Prior = prior, Next = next,
                Wallet = PlayerGold.currency, Expires = Time.unscaledTime + 10f };
            return true;
        }

        private bool EmptyRentalDeck(PurchasableBoat boat)
        {
            Transform root = boat.transform;
            // Do not unown a hull that would detach another person's items or
            // strand their avatar. An unresolved avatar is not proof of an empty deck.
            if (GameState.currentBoat != null &&
                (GameState.currentBoat == root || GameState.currentBoat.IsChildOf(root) || root.IsChildOf(GameState.currentBoat)))
                return false;
            var players = CoopBehaviour.Instance?.Players;
            foreach (uint netId in _net.ReadyClientIds())
            {
                if (players == null || !players.IsRemoteAvatarPlaced(netId) ||
                    !players.TryGetModPlayerInfo(netId, out _, out ushort aboard, out _)) return false;
                var aboardRoot = aboard != BoatLocator.NoBoat ? BoatLocator.FindByIndex(aboard) : null;
                if (aboard != BoatLocator.NoBoat && (aboardRoot == null || aboardRoot == root || aboardRoot.IsChildOf(root) || root.IsChildOf(aboardRoot)))
                    return false;
            }
            if (root.GetComponentInChildren<ShipItem>(true) != null) return false;
            foreach (var item in ShipItemRegistry.Active())
                if (item != null && item.currentActualBoat != null &&
                    (item.currentActualBoat == root || item.currentActualBoat.IsChildOf(root) || root.IsChildOf(item.currentActualBoat))) return false;
            return true;
        }

        private static bool FundsAfter(int[] wallet, int coin, int debit, out int after)
        {
            after = 0;
            if (wallet == null || coin < 0 || coin >= Math.Min(4, wallet.Length)) return false;
            long total = (long)wallet[coin] - debit;
            if (total < 0 || total > int.MaxValue) return false;
            after = (int)total;
            return true;
        }

        private void SendRentalReply(uint actor, ulong steam, ClassicRentalMessage reply)
        {
            if (!SessionGateway.IsP2PHost(_net)) return;
            if (actor == _net.MyNetId && steam == 0) { PresentRentalReply(reply); return; }
            if (_net.AuthenticatedClassicSteamId(actor) == steam && steam != 0)
                _net.SendToPlayer(actor, reply.Encode(), DeliveryMethod.ReliableOrdered);
        }

        private void PresentRentalReply(ClassicRentalMessage reply)
        {
            switch (reply.Step)
            {
                case ClassicRentalStep.Offer:
                    string amount = Math.Abs((long)reply.Debit) + " " + PlayerGold.GetCurrencyName(reply.Coin);
                    CoopBehaviour.Notice((reply.Debit < 0 ? "Rental refund: " : "Rental payment: ") + amount +
                        ". Repeat the rental action to confirm.");
                    break;
                case ClassicRentalStep.Applied:
                    CoopBehaviour.Notice(reply.Action == ClassicRentalAction.Return ? "Rental returned and saved."
                        : reply.Action == ClassicRentalAction.Installment ? "Rental installment paid and saved." : "Rental started and saved.");
                    break;
                case ClassicRentalStep.SavedNeedsReload:
                    CoopBehaviour.Notice(RentalRecoveryNotice);
                    break;
                case ClassicRentalStep.Refused:
                    CoopBehaviour.Notice("The shared rental could not be verified. No fee was charged; check the berth, deck and shared wallet.");
                    break;
            }
        }

        internal void OnClassicRental(WorldAdminEnvelopeMsg msg, NetPeer peer)
        {
            if (SessionGateway.IsDedicatedActive) return;
            var value = ClassicRentalMessage.Decode(msg);
            if (value == null) return;
            if (RentalAuthority || (SessionGateway.IsP2PHost(_net) && RentalRecoveryBlocked))
            {
                if (!_net.CanPeerExchangeItems(peer) || (_net.FeaturesOf(peer) & ClassicRentalMessage.Feature) == 0 ||
                    (value.Step != ClassicRentalStep.Quote && value.Step != ClassicRentalStep.Confirm &&
                     value.Step != ClassicRentalStep.Status)) return;
                uint actor = _net.PlayerNetIdForPeer(peer);
                ulong steam = _net.AuthenticatedClassicSteamId(actor);
                if (steam != 0) HandleRentalRequest(actor, steam, value);
                return;
            }
            if (!RentalFollower || !SessionGateway.IsFromServerOrHost(_net, peer)) return;
            if (value.Step == ClassicRentalStep.Snapshot)
            {
                if (_rentalWorld != Guid.Empty && _rentalWorld != value.World) { _rentalClient = null; }
                _rentalWorld = value.World;
                _rentalMirror = value;
                _rentalMirrorApplied = false;
                return;
            }
            if (!value.ScopeMatches(_rentalClient)) return;
            if (value.Step == ClassicRentalStep.Offer && _rentalClient.Step == ClassicRentalStep.Quote)
            {
                _rentalClient = value;
                _rentalClientRetry = Time.unscaledTime + 8f;
            }
            else if (((value.Step == ClassicRentalStep.Applied || value.Step == ClassicRentalStep.SavedNeedsReload) &&
                _rentalClient.Step == ClassicRentalStep.Confirm && value.QuoteMatches(_rentalClient)) ||
                value.Step == ClassicRentalStep.Refused) _rentalClient = null;
            else return;
            PresentRentalReply(value);
        }

        private ClassicRentalMessage RentalBaseline()
        {
            EconomyOverhaulCompat.TryNativeRental(out var terms);
            return new ClassicRentalMessage { World = NativeRentalWorld(), Step = ClassicRentalStep.Snapshot,
                Terms = terms, Ship = terms.Ship, Day = GameState.day };
        }

        private void SendRentalBaseline(NetPeer peer)
        {
            if (AdvertiseClassicRental(_net) && peer != null && _net.CanPeerExchangeItems(peer) &&
                (_net.FeaturesOf(peer) & ClassicRentalMessage.Feature) != 0)
                peer.Send(RentalBaseline().Encode(), DeliveryMethod.ReliableOrdered);
        }

        private void TickClassicRental()
        {
            if (RentalFollower)
            {
                if (_rentalMirror != null && !_rentalMirrorApplied && GameState.playing && !GameState.currentlyLoading)
                    _rentalMirrorApplied = EconomyOverhaulCompat.ApplyClassicRentalSnapshot(_rentalMirror.Terms);
                if (_rentalClient != null && Time.unscaledTime >= _rentalClientRetry)
                {
                    if (_rentalClient.Step == ClassicRentalStep.Confirm)
                    {
                        _rentalClientRetry = Time.unscaledTime + 2f;
                        SessionGateway.Send(_net, _rentalClient.With(ClassicRentalStep.Status).Encode(), DeliveryMethod.ReliableOrdered);
                    }
                    else _rentalClient = null;
                }
                return;
            }
            if (RentalRecoveryBlocked) return;
            if (_rentalPending != null &&
                (!SessionGateway.IsP2PHost(_net) || _rentalPending.Quote.World != NativeRentalWorld() ||
                 Time.unscaledTime >= _rentalPending.Expires))
            {
                SendRentalReply(_rentalPending.Actor, _rentalPending.Steam, _rentalPending.Quote.With(ClassicRentalStep.Refused));
                _rentalPending = null;
            }
            if (!CanCheckpointRental || Time.unscaledTime < _nextRentalSave || SavePatches.WorldSaveBusy) return;
            _nextRentalSave = Time.unscaledTime + 3f;
            if (_rentalPending == null && EconomyOverhaulCompat.TryNativeRental(out var prior) &&
                ClassicRentalJournal.Tracked(GameState.modData, prior) && prior.TryInstallment(GameState.day, out var next, out int fee) &&
                FundsAfter(PlayerGold.currency, prior.Coin, fee, out _))
            {
                var quote = new ClassicRentalMessage { World = NativeRentalWorld(), Request = Guid.NewGuid(), OfferToken = Guid.NewGuid(),
                    Step = ClassicRentalStep.Offer, Action = ClassicRentalAction.Installment, Ship = prior.Ship,
                    Day = GameState.day, Coin = prior.Coin, Debit = fee, Terms = next };
                QueueRentalCheckpoint(new RentalOrder { Quote = quote, Prior = prior, Next = next,
                    Actor = _net.MyNetId, Steam = 0, Wallet = PlayerGold.currency });
            }
            if (_rentalPending != null) PatchGuard.Run(SavePatches.SaveCargoCheckpoint, e => Report("rental checkpoint", e));
        }

        internal void ValidateClassicRentalSave(SaveContainer saved)
        {
            if (RentalRecoveryBlocked) throw new InvalidOperationException(RentalRecoveryNotice);
            var pending = _rentalPending;
            if (pending == null) return;
            pending.Prepared = false;
            var q = pending.Quote;
            bool installment = q.Action == ClassicRentalAction.Installment;
            var scene = RentalScene(q.Ship);
            SaveObjectData row = null;
            if (saved?.savedObjects != null)
                foreach (var candidate in saved.savedObjects)
                    if (candidate != null && candidate.sceneIndex == q.Ship)
                    { if (row != null) { row = null; break; } row = candidate; }
            bool valid = saved != null && saved.modData != null && saved.day == q.Day && q.Day == GameState.day &&
                RentalAuthority && GameState.playing && !GameState.currentlyLoading && Time.unscaledTime < pending.Expires &&
                q.World == NativeRentalWorld() &&
                ReferenceEquals(pending.Wallet, PlayerGold.currency) && ReferenceEquals(saved.playerCurrency, pending.Wallet) &&
                scene != null && row != null && row.extraSetting == pending.Prior.Valid && scene.extraSetting == row.extraSetting &&
                FundsAfter(saved.playerCurrency, q.Coin, q.Debit, out _);
            if (valid && !installment)
                valid = (pending.Steam == 0 || _net.AuthenticatedClassicSteamId(pending.Actor) == pending.Steam) &&
                    TryRentalOrder(pending.Actor, pending.Steam, q, out var current) && q.QuoteMatches(current.Quote) &&
                    pending.Prior.Equals(current.Prior) && pending.Next.Equals(current.Next);
            if (valid && saved.modData.TryGetValue(EconomyOverhaulCompat.Guid, out string native) &&
                EconomyOverhaulCompat.TryRewriteRentalSave(native, pending.Prior, pending.Next, out string nextBlob) &&
                ClassicRentalJournal.TryStage(saved.modData, saved.playerCurrency, pending.Next, pending.Steam,
                    q, EconomyOverhaulCompat.Guid, nextBlob, out var data, out var coins))
            {
                row.extraSetting = pending.Next.Valid;
                saved.modData = data;
                saved.playerCurrency = coins;
                pending.Prepared = true;
                return;
            }
            _rentalPending = null;
            SendRentalReply(pending.Actor, pending.Steam, q.With(ClassicRentalStep.Refused));
        }

        internal void AfterClassicRentalWorldWrite(SaveContainer saved)
        {
            var pending = _rentalPending;
            if (pending?.Prepared != true) return;
            var q = pending.Quote;
            _rentalWritten = pending;
            _rentalFence = new ClassicRentalProjectionFence(GameState.modData);
            _rentalWrittenSlot = SaveSlots.currentSlot;
            _rentalPending = null;

            if (!_rentalFence.TryProject(() => TryCompleteRentalProjection(saved, pending)))
            {
                // Disk already holds the receipt and debited/refunded wallet.
                // Never re-run the transaction or answer "no fee" after this point.
                CoopBehaviour.Notice(RentalRecoveryNotice);
                SendRentalReply(pending.Actor, pending.Steam, q.With(ClassicRentalStep.SavedNeedsReload));
                return;
            }

            var scene = RentalScene(q.Ship);
            var receipt = q.With(ClassicRentalStep.Applied);
            ClassicRentalJournal.Record(GameState.modData, pending.Steam, receipt);
            ClearRentalRecovery();

            if (q.Action != ClassicRentalAction.Installment)
                _net.Broadcast(new BoatPurchaseMsg { SceneIndex = q.Ship, Owned = scene.extraSetting }, DeliveryMethod.ReliableOrdered);
            var baseline = RentalBaseline().Encode();
            foreach (uint id in _net.ReadyClientIds(ClassicRentalMessage.Feature))
                _net.SendToPlayer(id, baseline, DeliveryMethod.ReliableOrdered);
            SendRentalReply(pending.Actor, pending.Steam, receipt);
        }

        private bool TryCompleteRentalProjection(SaveContainer saved, RentalOrder pending)
        {
            try
            {
                var q = pending.Quote;
                var scene = RentalScene(q.Ship);
                if (scene == null || scene.extraSetting != pending.Prior.Valid ||
                    !ReferenceEquals(PlayerGold.currency, pending.Wallet) || GameState.modData == null) return false;
                PlayerGold.currency[q.Coin] = saved.playerCurrency[q.Coin];
                if (!EconomyOverhaulCompat.ApplyClassicRentalSnapshot(pending.Next)) return false;

                if (q.Action != ClassicRentalAction.Installment)
                {
                    var boat = scene.GetComponent<PurchasableBoat>();
                    if (boat == null) return false;
                    scene.extraSetting = pending.Next.Valid;
                    if (!TrySetPurchaseUiVisible(boat, !scene.extraSetting) ||
                        !EconomyOverhaulCompat.TryProjectSavedRentalScene(boat, q.Action)) return false;
                    BoatLocator.Invalidate();
                    if (!scene.extraSetting) CoopBehaviour.Instance?.Boats?.ReleaseBoat(scene.transform);
                    CoopBehaviour.Instance?.Boats?.RefreshOwnedBoats();
                }
                if (scene.extraSetting != pending.Next.Valid ||
                    !EconomyOverhaulCompat.TryNativeRental(out var live) || !live.Equals(pending.Next)) return false;

                _ownership[q.Ship] = scene.extraSetting;
                GameState.modData[EconomyOverhaulCompat.Guid] = saved.modData[EconomyOverhaulCompat.Guid];
                if (pending.Next.Valid) GameState.modData[ClassicRentalJournal.Lease] = ClassicRentalJournal.Stamp(pending.Next);
                else GameState.modData.Remove(ClassicRentalJournal.Lease);
                return true;
            }
            catch (Exception e) { Report("project written rental", e); return false; }
        }

        private void ClearClassicRental()
        {
            _rentalPending = null;
            _rentalClient = _rentalMirror = null;
            _rentalWorld = Guid.Empty;
            _rentalMirrorApplied = false;
            _rentalOffers.Clear();
            _rentalRate.Clear();
            _nextRentalSave = _rentalClientRetry = 0f;
        }
    }
}