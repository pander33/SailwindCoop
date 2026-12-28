using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ShipyardSync
    {
        private static readonly MethodInfo ResetNativeOrder = AccessTools.DeclaredMethod(typeof(Shipyard), "ResetOrder", Type.EmptyTypes);
        private static readonly FieldInfo RepairChecked = AccessTools.DeclaredField(typeof(Shipyard), "currentOrderIncludesRepair");
        private static readonly FieldInfo NativeSailError = AccessTools.DeclaredField(typeof(Shipyard), "installError");
        private static readonly FieldInfo NativeSailObstructed = AccessTools.DeclaredField(typeof(Shipyard), "installedSailObstructedError");

        internal static bool AtomicShipyardHooksReady => ResetNativeOrder != null && RepairChecked != null &&
            NativeSailError != null && NativeSailObstructed != null && ShipyardRefitPatches.AtomicConfirmHookReady;

        private ShipyardOrderWire.Order _shipyardOrder;
        private ShipyardOrderWire.Reply _shipyardQuote;
        private Shipyard _shipyardOrderEditor, _paidYardEditor;
        private float _shipyardOrderAt;
        private readonly struct PendingShipyardProjection
        {
            internal readonly ShipyardOrderWire.Reply Reply;
            internal readonly LocalScopedVesselLease? Authority;
            internal PendingShipyardProjection(ShipyardOrderWire.Reply reply, LocalScopedVesselLease? authority)
            { Reply = reply; Authority = authority; }
        }

        private readonly List<PendingShipyardProjection> _shipyardProjection = new List<PendingShipyardProjection>();

        internal static bool HasPendingPaidShipyardProjection(ushort boat)
        {
            var sync = Instance;
            if (sync == null || sync._shipyardProjection.Count == 0) return false;
            for (int i = 0; i < sync._shipyardProjection.Count; i++)
                if (sync._shipyardProjection[i].Reply.Boat == boat && sync._shipyardProjection[i].Authority.HasValue)
                    return true;
            return false;
        }

        internal void RequestAtomicShipyard(Shipyard editor, DedicatedClientSession dedicated)
        {
            void Notice(string why) => DedicatedBoatAccess.ShowRefitNotice(true, why);
            if (!AtomicShipyardHooksReady || dedicated == null || _pierHull == null || editor == null)
            { Notice("Safe shipyard checkout is unavailable."); return; }
            if (dedicated.HoldsNativeRescueWallet)
            { Notice("Finish recovery before using the shipyard."); return; }
            if (_paidYardEditor == editor)
            { Notice("This order is already paid. Exit the shipyard and re-enter for another order."); return; }

            if (_shipyardOrder?.Step == ShipyardOrderStep.Confirm || _shipyardOrder?.Step == ShipyardOrderStep.Status)
            {
                if (Time.unscaledTime - _shipyardOrderAt > 4f)
                {
                    _shipyardOrder.Step = ShipyardOrderStep.Status;
                    _shipyardOrderAt = Time.unscaledTime;
                    dedicated.SendMarketEnvelope(ShipyardOrderWire.Pack(_shipyardOrder));
                }
                Notice("Waiting for the server's receipt. No new order was sent.");
                return;
            }

            var before = _pierHull.Committed;
            var preview = Capture(_pierHull);
            var unfiltered = Actual(_pierHull);
            var partOrder = editor.partsInstaller?.GetCurrentOrder();
            // The preview may keep committed part indexes while native colliders already show ordered parts.
            // Compare the staged order independently, and reject even an uninstalled preview sail.
            if (before == null || preview.Generation != before.Generation || editor.IncludeHullCleaning() ||
                partOrder == null || partOrder.orderedOptions == null || !partOrder.orderedOptions.SequenceEqual(before.Parts) ||
                unfiltered.sails.Count != preview.Sails.Length || !SameLayout(before, preview) ||
                !string.IsNullOrEmpty(preview.ModRig) || !ShipyardOrderWire.ValidColors(preview.CustomColors) ||
                (bool)NativeSailError.GetValue(editor) || (bool)NativeSailObstructed.GetValue(editor) ||
                editor.partsInstaller.GetOrderError())
            { Notice("This server can confirm hull paint and repair only. Cancel other changes or reopen the shipyard."); return; }
            if (_shipyardOrder != null && _shipyardOrderEditor == editor &&
                _shipyardOrder.Boat == preview.BoatIndex && _shipyardOrder.Generation == preview.Generation &&
                _shipyardOrder.Repair == editor.IncludeRepair() &&
                ShipyardOrderWire.SameColors(_shipyardOrder.Colors, preview.CustomColors) &&
                Time.unscaledTime - _shipyardOrderAt < 12f)
            {
                if (_shipyardQuote == null) { Notice("Waiting for a server price."); return; }
                _shipyardOrder.Step = ShipyardOrderStep.Confirm;
                _shipyardOrder.Ticket = _shipyardQuote.Ticket;
            }
            else
            {
                _shipyardQuote = null;
                _shipyardOrderEditor = editor;
                _shipyardOrder = new ShipyardOrderWire.Order
                {
                    Step = ShipyardOrderStep.Quote, Epoch = dedicated.WorldEpoch, Id = Guid.NewGuid(),
                    Boat = preview.BoatIndex, Generation = preview.Generation, Repair = editor.IncludeRepair(),
                    Colors = (int[])preview.CustomColors.Clone(),
                };
            }
            _shipyardOrderAt = Time.unscaledTime;
            WalletSync.Instance?.FlushDedicatedDelta();
            if (!dedicated.SendMarketEnvelope(ShipyardOrderWire.Pack(_shipyardOrder)))
            {
                ClearShipyardOrder();
                Notice("The shipyard order could not be sent.");
            }
        }

        internal void OnAtomicShipyardReply(ShipyardOrderWire.Reply reply)
        {
            if (reply.Result == ShipyardOrderResult.Projection)
            {
                StageShipyardProjection(reply);
                return;
            }
            if (_shipyardOrder == null || _shipyardOrder.Id != reply.Id || _shipyardOrder.Epoch != reply.Epoch ||
                _shipyardOrder.Boat != reply.Boat) return;

            if (reply.Result == ShipyardOrderResult.Quote)
            {
                if (_shipyardOrder.Step != ShipyardOrderStep.Quote || _shipyardOrder.Generation != reply.Generation ||
                    _shipyardOrder.Repair != reply.Repair || !ShipyardOrderWire.SameColors(_shipyardOrder.Colors, reply.Colors))
                    return;
                _shipyardQuote = reply;
                DedicatedBoatAccess.ShowRefitNotice(true, "Server price: " + reply.Cost + " " +
                    PlayerGold.GetCurrencyName(reply.Currency) + ". Press Confirm again to pay.");
                return;
            }
            if (reply.Result == ShipyardOrderResult.Committed && reply.Generation == _shipyardOrder.Generation + 1u &&
                reply.Ticket == _shipyardOrder.Ticket)
            {
                if (_pierHull?.Id == reply.Boat && _pierHull.Editor == _shipyardOrderEditor) _paidYardEditor = _shipyardOrderEditor;
                StageShipyardProjection(reply);
                DedicatedBoatAccess.ShowRefitNotice(true, "Shipyard order paid: " + reply.Cost + " " +
                    PlayerGold.GetCurrencyName(reply.Currency) + ".");
            }
            else if (reply.Result == ShipyardOrderResult.Refused)
                DedicatedBoatAccess.ShowRefitNotice(true, reply.Notice);
            ClearShipyardOrder();
        }

        internal void OnAtomicShipyardAuthorityProjection(ShipyardOrderWire.Reply reply, LocalScopedVesselLease authority)
        {
            // Ordered with an upcoming Freeze for the current simulator. Apply now,
            // not after preserving a pre-repair body in a later Unity Update.
            bool done = false;
            PatchGuard.Run(() =>
            {
                if (TryInstallPaidCutDuringClosedPreview(reply, authority))
                {
                    // Generations and the paid repair are installed before Final; paint
                    // presentation and any editor work still obey the normal readiness gates.
                    StageShipyardProjection(reply);
                    done = true;
                }
                else done = ApplyAtomicShipyard(reply, authority: true);
            }, e => Report("scoped shipyard projection", e));
            if (!done) StageShipyardProjection(reply, authority);
        }

        // Export only the exact pending paid successor to the outgoing Final
        // capture while the original scoped grant is still active.
        internal static bool TryGetOutgoingPaidShipyardCut(ushort boat, out ShipyardOrderWire.Reply paid,
            out LocalScopedVesselLease source)
        {
            paid = null;
            source = default;
            var sync = Instance;
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            if (sync == null || dedicated == null) return false;

            uint generation = BoatGenerationBook.Session.Get(boat);
            foreach (var pending in sync._shipyardProjection)
            {
                var reply = pending.Reply;
                if (reply.Boat != boat || reply.Generation <= 1 || reply.Generation - 1u != generation ||
                    !pending.Authority.HasValue) continue;
                var witness = pending.Authority.Value;
                if (witness.Generation != generation ||
                    !dedicated.TryMatchPaidShipyardLease(reply, witness, out bool installed) || installed) continue;
                paid = reply;
                source = witness;
                return true;
            }
            return false;
        }

        // Called after the normal editor close and before freezing/capturing
        // the vessel. Cancel can have queued the paid cut while still editing.
        internal static bool PreparePaidShipyardCutForFinal(ushort boat, Transform exactBodyRoot)
        {
            var sync = Instance;
            if (sync == null) return true;
            bool ready = false;
            PatchGuard.Run(() => ready = sync.TryPreparePaidShipyardCutForFinal(boat, exactBodyRoot),
                e => Report("scoped shipyard Final", e));
            return ready;
        }

        private bool TryPreparePaidShipyardCutForFinal(ushort boat, Transform exactBodyRoot)
        {
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            for (int i = 0; i < _shipyardProjection.Count; i++)
            {
                var pending = _shipyardProjection[i];
                var reply = pending.Reply;
                if (reply.Boat != boat || !pending.Authority.HasValue) continue;
                var generation = BoatGenerationBook.Session.Compare(boat, reply.Generation);
                if (generation == GenerationOrder.Past) continue;
                var witness = pending.Authority.Value;
                bool installed = generation == GenerationOrder.Current &&
                    dedicated != null && dedicated.TryMatchPaidShipyardLease(reply, witness, out bool exact) && exact;
                if (!installed && !TryInstallPaidCutDuringClosedPreview(reply, witness, exactBodyRoot))
                    return false; // No old-generation Final. Existing scoped retry retains the source.
                _shipyardProjection[i] = new PendingShipyardProjection(reply, null); // presentation only
            }
            return true;
        }

        private bool TryInstallPaidCutDuringClosedPreview(ShipyardOrderWire.Reply reply, LocalScopedVesselLease witness,
            Transform exactBodyRoot = null)
        {
            if (!_hulls.TryGetValue(reply.Boat, out var hull) || hull.Boat == null || hull.Custom == null ||
                hull.Editing || hull.Editor != null || hull.SettlingClosedPreviewBody == null ||
                (exactBodyRoot != null ? hull.Boat != exactBodyRoot : hull.ReadyFrame <= Time.frameCount))
                return false;

            var coop = CoopBehaviour.Instance;
            var dedicated = coop?.Dedicated;
            bool frozen = dedicated?.Handovers?.IsHandoverAwaitingSnapshot(reply.Boat) == true ||
                dedicated?.HasScopedVesselHold(reply.Boat) == true;
            bool sameBody = hull.Boat == coop?.Boats?.GetBoatByIndex(reply.Boat) &&
                hull.Boat == BoatLocator.FindByIndex(reply.Boat) &&
                hull.SettlingClosedPreviewBody == BoatSync.FindBody(hull.Boat);
            var mode = ShipyardOrderWire.ClosedPreviewCutMode(BoatGenerationBook.Session.Compare(reply.Boat, reply.Generation),
                frozen, closedPreviewSettling: true, sameBody: sameBody);
            if (mode == ShipyardProjectionMode.Ignore || mode == ShipyardProjectionMode.Wait)
                return false;

            bool repair = reply.Repair && mode == ShipyardProjectionMode.AppearanceAndRepair;
            BoatDamage damage = null;
            if (repair)
            {
                // CaptureBoatSubsystems reads this same body component for Final.
                damage = hull.Custom.GetComponent<BoatDamage>();
                var snapshotDamage = hull.Boat.GetComponentInParent<BoatDamage>() ??
                    hull.Boat.GetComponentInChildren<BoatDamage>(true);
                if (damage == null || damage != snapshotDamage)
                    return false;
            }

            // This changes no rig, pose, rope, body availability or handover guard.
            // Only the already-active, exact successor lease can cross the cut.
            if (dedicated == null || !dedicated.TryMatchPaidShipyardLease(reply, witness, out bool alreadyAdvanced) ||
                alreadyAdvanced || !dedicated.TryAdvancePaidShipyardLease(reply)) return false;
            if (repair) SetPaidRepairScalars(damage);
            BoatGenerationBook.Session.Set(reply.Boat, reply.Generation);
            if (repair) BoatDamageSync.Instance?.ResetRemoteWaterLevel(reply.Boat);
            dedicated.Bubbles?.RememberShipyardOrder(reply, repair);
            return true;
        }

        private static void SetPaidRepairScalars(BoatDamage damage)
        {
            damage.hullDamage = 0f;
            damage.waterLevel = 0f;
        }

        private void StageShipyardProjection(ShipyardOrderWire.Reply reply, LocalScopedVesselLease? authority = null)
        {
            // Ordered server generations; retain the exact sequence across a short loading/bind delay.
            if (_shipyardProjection.Count >= 256)
            {
                // A visual backlog must not discard the active holder's paid cut.
                int disposable = authority.HasValue ? _shipyardProjection.FindIndex(p => !p.Authority.HasValue) : -1;
                if (disposable < 0) return;
                _shipyardProjection.RemoveAt(disposable);
            }
            _shipyardProjection.Add(new PendingShipyardProjection(reply, authority));
        }

        private void DrainShipyardProjection()
        {
            if (_shipyardProjection.Count == 0) return;
            var blocked = new HashSet<ushort>();
            for (int i = 0; i < _shipyardProjection.Count;)
            {
                var pending = _shipyardProjection[i];
                var reply = pending.Reply;
                if (blocked.Contains(reply.Boat)) { ++i; continue; }
                bool done = false;
                PatchGuard.Run(() =>
                {
                    bool authority = pending.Authority.HasValue && CoopBehaviour.Instance?.Dedicated?.TryMatchPaidShipyardLease(
                        reply, pending.Authority.Value, out _) == true;
                    done = ApplyAtomicShipyard(reply, authority);
                }, e =>
                {
                    Report("atomic shipyard projection", e);
                    // Preserve a still-addressable source cut, even if the body
                    // view faults while settling. It can still fence Final.
                    done = !pending.Authority.HasValue;
                });
                if (done) _shipyardProjection.RemoveAt(i);
                else { blocked.Add(reply.Boat); ++i; }
            }
        }

        private bool ApplyAtomicShipyard(ShipyardOrderWire.Reply reply, bool authority)
        {
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            bool frozen = dedicated?.Handovers?.IsHandoverAwaitingSnapshot(reply.Boat) == true ||
                dedicated?.HasScopedVesselHold(reply.Boat) == true;
            var mode = ShipyardOrderWire.ProjectionMode(BoatGenerationBook.Session.Compare(reply.Boat, reply.Generation), frozen);
            if (mode == ShipyardProjectionMode.Ignore) return true;
            if (mode == ShipyardProjectionMode.Wait) return false;
            var hull = Bind(reply.Boat);
            if (hull == null || hull.ReadyFrame > Time.frameCount) return false;
            bool applyRepair = reply.Repair && mode == ShipyardProjectionMode.AppearanceAndRepair;
            if (mode == ShipyardProjectionMode.AppearanceOnly && hull.Committed?.Generation == reply.Generation &&
                ShipyardOrderWire.SameColors(hull.Committed.CustomColors, reply.Colors))
            {
                if (authority) dedicated?.TryAdvancePaidShipyardLease(reply);
                dedicated?.Bubbles?.RememberShipyardOrder(reply, repair: false);
                return true;
            }
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var editor = hull.Editor;
                if (hull.Editing)
                {
                    // A preview can change after Confirm (or belong to another crew member).
                    // Never promote its local parts or sails to the paid baseline.
                    if (editor == null) return false;
                    var live = Capture(hull);
                    var actual = Actual(hull);
                    var options = editor.partsInstaller?.GetCurrentOrder()?.orderedOptions;
                    if (!SameLayout(hull.Committed, live) || actual.sails.Count != live.Sails.Length ||
                        options == null || !options.SequenceEqual(hull.Committed.Parts)) editor.CancelOrder();
                    _shipyardQuote = null;
                }

                ApplyColors(hull, reply.Colors);
                if (applyRepair)
                {
                    var damage = hull.Custom.GetComponent<BoatDamage>();
                    if (damage != null)
                    {
                        SetPaidRepairScalars(damage);
                        // A follower's interpolation must not reintroduce pre-repair bilge water.
                        BoatDamageSync.Instance?.ResetRemoteWaterLevel(reply.Boat);
                    }
                }
                // The paid visual/physical delta is installed. Advance only the
                // same current holder lease; follower projections never acquire it.
                if (authority) dedicated?.TryAdvancePaidShipyardLease(reply);
                BoatGenerationBook.Session.Set(reply.Boat, reply.Generation);
                hull.Committed = Capture(hull);
                dedicated?.Bubbles?.RememberShipyardOrder(reply, applyRepair);
                if (editor != null)
                {
                    // Reset native originalData to the exact authoritative colors. Our GetData
                    // postfix sees the same committed snapshot, so no unpaid state is captured.
                    ResetNativeOrder.Invoke(editor, null);
                    editor.UpdateOrder();
                }
                // Paint and damage don't change the physical rig. Invalidate nothing here;
                // a cancelled structural preview, if any, already schedules its own rebuild.
            }
            return true;
        }

        private void ClearShipyardOrder()
        {
            _shipyardOrder = null; _shipyardQuote = null; _shipyardOrderEditor = null; _shipyardOrderAt = 0f;
        }
    }
}
