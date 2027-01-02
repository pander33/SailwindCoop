using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ShipyardSync
    {
        private sealed class Hull
        {
            internal ushort Id;
            internal Transform Boat;
            internal SaveableBoatCustomization Custom;
            internal RefitStateMsg Committed, Deferred;
            // Keep the first authored rig distinguishable from a truly repeated order,
            // even while the server's next manifest has not arrived for a local holder.
            internal bool HasPublishedRefit;
            // The one locally paid proposal, not a journal. ItemStateGate's generic 5 s timeout
            // may let read-only world state through but cannot make a second debit safe.
            internal RefitRequestMsg PendingPaid;
            internal Guid PendingPaidVessel;
            internal RefitStateMsg PendingPaidReply;
            internal DelegatedRefitCut Delegated;
            internal sealed class DelegatedRefitCut
            {
                internal Guid Vessel;
                internal RefitRequestMsg Request;
                internal RefitStateMsg Before, Proposed, Reply;
                internal bool ProjectionAttempted;
            }
            internal ItemStateGate.StagedRevision DeferredRevision;
            internal Shipyard Editor;
            internal bool Editing;
            internal int ReadyFrame;
            // An optional Mast.Awake runs once. A failed trial restores the old registry; retain
            // only the exact component we actually saw register, so a later valid trial can rebind it.
            internal readonly HashSet<Mast> PreviouslyStagedMasts = new HashSet<Mast>();
            internal float[] CommittedRopeLengths;
            internal bool PendingCommittedRopeRecapture;
            internal Rigidbody SettlingClosedPreviewBody;
            internal readonly ItemStateGate Gate = new ItemStateGate();
            internal readonly List<KeyValuePair<Rigidbody, bool>> Frozen = new List<KeyValuePair<Rigidbody, bool>>();
        }
        private sealed class Packet
        {
            internal MsgType Type;
            internal INetMessage Message;
            internal NetPeer Peer;
            internal uint EnvelopeSenderNetId;
            internal DedicatedClientSession.DeferredAnchorRequestScope AnchorRequestScope;
        }
        private readonly Dictionary<ushort, Hull> _hulls = new Dictionary<ushort, Hull>();
        private readonly BoatGenerationQueue<Packet> _waiting = new BoatGenerationQueue<Packet>();
        // Reliable commands must remain distinct. Only delayed state results share a retry budget.
        private readonly List<Packet> _refitWaiting = new List<Packet>();
        private sealed class PendingRefitState
        {
            internal RefitStateMsg State;
            internal NetPeer Peer;
            internal float NextTry, Expires, Delay = 0.25f;
        }
        private const int MaxWaitingStates = 256;
        private const float BindTimeoutSec = 30f;
        private readonly List<PendingRefitState> _pendingRefitStates = new List<PendingRefitState>();
        private readonly BoatGenerationQueue<Action> _embedded = new BoatGenerationQueue<Action>();
        private readonly OperationLedger<RefitStateMsg> _refits = new OperationLedger<RefitStateMsg>();
        private uint _nextRefit;
        private static readonly System.Reflection.FieldInfo SavedColors = typeof(SaveBoatCustomizationData).GetField("customColors");
        private static readonly Type BoatColorsType = typeof(SaveableBoatCustomization).Assembly.GetType("BoatCustomColors");
        private static readonly System.Reflection.MethodInfo LoadBoatColors = BoatColorsType != null
            ? AccessTools.Method(BoatColorsType, "LoadColors", new[] { typeof(int[]) }) : null;
        internal bool ReadingActual, Confirming;
        private SaveableBoatCustomization _orderUpdateTarget;
        private int _orderUpdateDepth;
        public Action<ushort> RebuildHull;
        public Action<MsgType, INetMessage, NetPeer> Dispatch;
        private bool Connected => SessionGateway.IsConnected();
        private bool RefitWorldReady => Connected && GameState.playing && !GameState.currentlyLoading;
        internal static bool Suspended(ushort id) => Instance != null && Instance._hulls.TryGetValue(id, out var hull) &&
            (hull.Editing || hull.Delegated != null || Time.frameCount < hull.ReadyFrame);

        internal static bool CanAdmitBoatNow(GameObject ship, out ushort id, out string reason)
        {
            id = BoatLocator.NoBoat;
            reason = "Wait for the world to finish syncing.";
            var coop = CoopBehaviour.Instance;
            if (ship == null || Instance == null || !Instance.RefitWorldReady || coop == null ||
                !coop.IsDedicatedPlaying || coop.Dedicated == null || !coop.Dedicated.IsConnected || !CoordSpace.Ready ||
                GameState.justStarted || GameState.loadingBoatLocalItems || GameState.loadingScenes > 0 ||
                GameState.recovering || GameState.changingStartRegion || GameState.currentShipyard != null)
                return false;

            reason = "Wait for the boat to finish syncing.";
            id = ResolveHull(ship.transform);
            if (id != BoatLocator.NoBoat && BoatLocator.FindByIndex(id, out bool unowned) != null && unowned)
            {
                reason = "Purchase this boat before refitting it.";
                return false;
            }
            if (coop.Dedicated.Bubbles == null ||
                !SessionGateway.IsDedicatedBubbleBoat(id) || !SessionGateway.IsDedicatedKnownVessel(id) ||
                (SessionGateway.DrivesRemoteBoat(id) && (coop.Boats == null || !coop.Boats.HasAppliedRemotePose(id))) ||
                Suspended(id) || coop.Dedicated.Bubbles.IsPendingColdWakeup(id) ||
                coop.Dedicated.Handovers == null || coop.Dedicated.Handovers.IsHandoverAwaitingSnapshot(id))
                return false;

            reason = "Wait for the boat's items to finish loading.";
            return coop.Items != null && coop.Items.BaselineReady && !BoatSync.WaitingForCargo(ship.transform);
        }

        private Hull Bind(ushort id)
        {
            var boat = BoatLocator.FindByIndex(id);
            SaveableBoatCustomization custom = null;
            if (boat != null)
            {
                custom = boat.GetComponent<SaveableBoatCustomization>();
                if (custom == null) custom = boat.GetComponentInParent<SaveableBoatCustomization>();
                if (custom == null) custom = boat.GetComponentInChildren<SaveableBoatCustomization>(true);
            }
            if (custom == null) return null;
            if (_hulls.TryGetValue(id, out var hull))
            {
                if (hull.Boat == boat) return hull;
                // A receipt for an old physical body must not attach to its replacement.
                if (hull.PendingPaid != null || hull.Delegated != null)
                {
                    if (!TryKnownVessel(id,out var current) || current.VesselId == Guid.Empty) return null;
                    Guid witness=hull.PendingPaid!=null ? hull.PendingPaidVessel : hull.Delegated.Vessel;
                    if (current.VesselId==witness && hull.Boat!=null) return null;
                    if (current.VesselId==witness &&
                        hull.PendingPaidReply==null && hull.Delegated?.Reply==null) return null;
                }
            }
            hull = new Hull { Id = id, Boat = boat, Custom = custom };
            hull.Committed = Capture(hull);
            _hulls[id] = hull;
            return hull;
        }
        private SaveBoatCustomizationData Actual(Hull hull)
        {
            bool old = ReadingActual; ReadingActual = true;
            try { return hull.Custom.GetData(); }
            finally { ReadingActual = old; }
        }
        private RefitStateMsg Capture(Hull hull) => CaptureSelection(hull, false);

        private RefitStateMsg CaptureSelection(Hull hull, bool includePreview)
        {
            string before = ShipyardExpansionRig.ReadStored(hull.Custom);
            try { return CaptureSelectionCore(hull, includePreview); }
            catch { ShipyardExpansionRig.Restore(hull.Custom, before); throw; }
        }

        private RefitStateMsg CaptureSelectionCore(Hull hull, bool includePreview)
        {
            var data = Actual(hull);
            // GetData includes editor previews. A paid command that faults midway must not install
            // every remaining uninstalled preview on the host as though the command had succeeded.
            var installed = new List<bool>();
            foreach (var mast in hull.Custom.GetComponent<BoatRefs>().masts)
                if (mast != null && mast.gameObject.activeSelf)
                    foreach (var sail in mast.sails) installed.Add(sail != null && sail.GetComponent<Sail>() != null && sail.GetComponent<Sail>().IsInstalled());
            if (installed.Count != data.sails.Count) throw new InvalidOperationException("sail capture changed during refit");
            var damage = hull.Custom.GetComponent<BoatDamage>();
            var result = new RefitStateMsg { BoatIndex = hull.Id, Generation = BoatGenerationBook.Session.Get(hull.Id),
                Parts = data.partActiveOptions?.ToArray() ?? Array.Empty<int>(),
                CustomColors = SavedColors?.GetValue(data) as int[] ?? Array.Empty<int>(),
                Sails = data.sails.Where((s, i) => includePreview || installed[i]).Select(s => new NetSailConfiguration { Prefab = s.prefabIndex, Mast = s.mastIndex,
                    Height = s.installHeight, MinAngle = s.minAngle, MaxAngle = s.maxAngle, Health = s.health,
                    Color = s.sailColor, ScaleY = s.scaleY, ScaleZ = s.scaleZ }).ToArray(),
                HullDamage = damage != null ? damage.hullDamage : 0, WaterLevel = damage != null ? damage.waterLevel : 0,
                ModRig = ShipyardExpansionRig.CaptureSelected(hull.Custom, includePreview) };
            ValidateMetadata(result);
            return result;
        }

        private static void ValidateMetadata(RefitBody configuration)
        {
            if (string.IsNullOrEmpty(configuration.ModRig)) return;
            if (configuration.Sails == null || configuration.Sails.Any(s => s == null) ||
                ShipyardRigRows.Project(configuration.ModRig, configuration.Sails.Select(s => s.Mast).ToArray(),
                    configuration.Sails.Select(s => s.Prefab).ToArray(), configuration.Sails.Select(s => true).ToArray()) == null)
                throw new InvalidOperationException("Shipyard Expansion metadata does not match the saved sails");
        }

        internal static bool CanStartPaidOrder(RefitRequestMsg pending, bool hasDeferred, bool gatePending) =>
            pending == null && !hasDeferred && !gatePending;

        internal static bool IsPaidReply(RefitRequestMsg pending, uint sender, uint id, uint local) =>
            pending != null && id != 0 && pending.RequestId == id && sender != 0 && sender == local;

        internal bool CanRecordOrder(Shipyard editor, GameObject boat, out string reason, out bool nativeReplacementPending)
        {
            nativeReplacementPending = true;
            reason = "This shipyard order cannot be synced. You have not been charged.";
            if (!Connected) return true;
            // Every legacy native order shares the one pending payment; only SE needs the
            // optional mast and mod-sidecar proof below. Solo never enters this gate.
            if (boat == null || !_hulls.TryGetValue(ResolveHull(boat.transform), out var hull) ||
                !hull.Editing || !ReferenceEquals(hull.Editor, editor) ||
                hull.Committed == null || BoatGenerationBook.Session.Compare(hull.Id,hull.Committed.Generation) != GenerationOrder.Current) return false;
            if (hull.Delegated!=null || !TryKnownVessel(hull.Id,out var own) || own.VesselId==Guid.Empty ||
                !CanStartPaidOrder(hull.PendingPaid,hull.Deferred!=null,hull.Gate.Pending))
            {
                reason = hull.Deferred == null ? "Wait for the previous shipyard order to finish. You have not been charged." :
                    "Reopen the shipyard to use the latest boat setup. You have not been charged.";
                return false;
            }
            bool modded=BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(ShipyardExpansionRig.Guid);
            bool maybeEmpty=editor.GetCurrentOrderTotal()==0 && !editor.IncludeRepair() && !editor.IncludeHullCleaning();
            if (!modded && !maybeEmpty) return true;
            string before = ShipyardExpansionRig.ReadStored(hull.Custom);
            try
            {
                var proposed = CaptureSelection(hull, true);
                bool nativePendingGeometry = NativeOrderHasPendingGeometry(hull,editor,proposed,out nativeReplacementPending);
                if (IsUnchangedZeroCostRefit(hull.Committed,proposed,HasCommittedRig(hull),
                    editor.GetCurrentOrderTotal(),editor.IncludeRepair(),editor.IncludeHullCleaning(),false,nativePendingGeometry))
                {
                    reason = "There are no shipyard changes to confirm.";
                    return false;
                }
                if (!modded) return true;
                var dedicated = CoopBehaviour.Instance?.Dedicated;
                if (dedicated?.Bootstrap?.BlocksLegacyShipyardRefit(hull.Id, proposed.Generation,
                    dedicated.Bubbles?.KnownVesselStates, proposed) == true)
                {
                    reason = "This fleet has an older Shipyard Expansion layout. Upgrade a copy of the Solo save and import a new World Pack before refitting this ship. You have not been charged.";
                    return false;
                }
                if (proposed.Sails.Length > VesselManifestDto.MaxSails || proposed.Parts.Length > VesselManifestDto.MaxParts ||
                    proposed.CustomColors.Length > VesselManifestDto.MaxColors ||
                    (proposed.CustomColors.Length != 0 && proposed.CustomColors.Length < RefitBody.HullColorSlots) ||
                    (!string.IsNullOrEmpty(hull.Committed?.ModRig) && string.IsNullOrEmpty(proposed.ModRig))) return false;
                ValidateConfiguration(hull, proposed);
                return true;
            }
            catch (Exception e)
            {
                nativeReplacementPending=true;
                Report("preview proof boat=" + hull.Id, e);
                return !modded; // a vanilla zero-price proof that cannot be read is not a new order gate
            }
            finally { ShipyardExpansionRig.Restore(hull.Custom, before); }
        }

        private static bool HasCommittedRig(Hull hull) => hull.HasPublishedRefit ||
            TryKnownVessel(hull.Id,out var known) && known.HasCustomRig;

        // Zero native price alone is not proof: ConfirmOrder copies the pending part selector
        // and calculated collision angles *after* payment, and can install a new identical sail.
        private static bool NativeOrderHasPendingGeometry(Hull hull,Shipyard editor,RefitBody observed,
            out bool replacementPending)
        {
            replacementPending=true; // unknown registry: don't suppress a possibly installed replacement
            var pending=editor.partsInstaller?.GetCurrentOrder()?.orderedOptions;
            bool geometryPending=pending==null || !pending.SequenceEqual(observed.Parts);
            var refs=hull.Custom.GetComponent<BoatRefs>();
            if (refs==null || refs.masts==null) return true;
            replacementPending=false;
            foreach(var mast in refs.masts)
            {
                if(mast==null) continue;
                if(mast.sails==null) { replacementPending=true; return true; }
                foreach(var obj in mast.sails)
                {
                    var sail=obj==null ? null : obj.GetComponent<Sail>();
                    var connections=obj==null ? null : obj.GetComponent<SailConnections>();
                    var checker=connections==null ? null : connections.colChecker;
                    if(sail==null || !sail.IsInstalled()) replacementPending=true;
                    if(sail==null || checker==null || !sail.minAngle.Equals(checker.colAngleMin) ||
                        !sail.maxAngle.Equals(checker.colAngleMax)) geometryPending=true;
                }
            }
            return geometryPending || replacementPending;
        }

        internal static bool IsUnchangedZeroCostRefit(RefitBody saved,RefitBody observed,bool canonical,
            int cost,bool repair,bool clean,bool cleanedSurfaces,bool nativePendingGeometry)
        {
            if(!canonical || cost!=0 || repair || clean || cleanedSurfaces || nativePendingGeometry ||
                saved==null || observed==null || !SameLayout(saved,observed) ||
                !saved.CustomColors.SequenceEqual(observed.CustomColors) ||
                !string.Equals(saved.ModRig??"",observed.ModRig??"",StringComparison.Ordinal)) return false;
            for(int i=0;i<saved.Sails.Length;i++)
                if(!saved.Sails[i].Health.Equals(observed.Sails[i].Health)) return false;
            return true;
        }

        internal static SaveBoatCustomizationData Data(RefitBody message)
        {
            var data = new SaveBoatCustomizationData(); data.partActiveOptions.AddRange(message.Parts);
            if (message.CustomColors.Length != 0)
                SavedColors?.SetValue(data, (int[])message.CustomColors.Clone());
            foreach (var s in message.Sails) data.sails.Add(new SaveSailData { prefabIndex = s.Prefab, mastIndex = s.Mast,
                installHeight = s.Height, minAngle = s.MinAngle, maxAngle = s.MaxAngle, health = s.Health,
                sailColor = s.Color, scaleY = s.ScaleY, scaleZ = s.ScaleZ });
            return data;
        }
        internal bool BeginOrderUpdate(SaveableBoatCustomization target, out SaveableBoatCustomization previous)
        {
            previous = _orderUpdateTarget;
            if (ReferenceEquals(target, null)) return false;
            _orderUpdateTarget = target;
            _orderUpdateDepth++;
            return true;
        }
        internal void EndOrderUpdate(SaveableBoatCustomization previous)
        {
            if (_orderUpdateDepth > 0) _orderUpdateDepth--;
            _orderUpdateTarget = _orderUpdateDepth > 0 ? previous : null;
        }
        internal bool IsUpdatingOrderFor(SaveableBoatCustomization target) =>
            _orderUpdateDepth > 0 && !ReferenceEquals(target, null) && ReferenceEquals(target, _orderUpdateTarget);
        internal bool SavedPreview(SaveableBoatCustomization target, out SaveBoatCustomizationData data)
        {
            data = null; if (!RefitWorldReady || ReadingActual || Confirming || target == null || IsUpdatingOrderFor(target)) return false;
            ushort id = ResolveHull(target.transform);
            if (!_hulls.TryGetValue(id, out var hull) || !hull.Editing || hull.Committed == null) return false;
            data = Data(hull.Committed); return true;
        }
        /// <summary>After <c>GetData</c> ran on a boat being edited (whether <see cref="SavedPreview"/>
        /// returned the committed snapshot or <c>Shipyard.UpdateOrder</c> read live preview colors),
        /// SE's own <c>GetData</c> postfix has written the preview's sail data into its saved entry;
        /// put the committed entry back.</summary>
        internal void AfterData(SaveableBoatCustomization target)
        {
            if (!RefitWorldReady || ReadingActual || Confirming || target == null) return;
            ushort id = ResolveHull(target.transform);
            if (!_hulls.TryGetValue(id, out var hull) || !hull.Editing || hull.Committed == null) return;
            ShipyardExpansionRig.Restore(hull.Custom, hull.Committed.ModRig);
        }
        private Hull _pierHull;
        private Rigidbody _heldBody;
        internal Shipyard PierEditor => _pierHull?.Editor;

        internal bool CanConfirmPreview(Shipyard editor, GameObject boat)
        {
            var coop = CoopBehaviour.Instance;
            if (_pierHull == null || !ReferenceEquals(editor, PierEditor) || boat == null ||
                !RefitWorldReady || !SessionGateway.IsDedicatedPlaying || coop == null ||
                coop.Dedicated == null || !coop.Dedicated.IsConnected || coop.Dedicated.Bubbles == null)
                return false;
            ushort id = _pierHull.Id;
            return _pierHull.Boat == BoatLocator.FindByIndex(id) && _pierHull.Boat != null &&
                _pierHull.Boat.IsChildOf(boat.transform) && SessionGateway.IsDedicatedBubbleBoat(id) &&
                (!SessionGateway.DrivesRemoteBoat(id) || (coop.Boats != null && coop.Boats.HasAppliedRemotePose(id))) &&
                !coop.Dedicated.Bubbles.IsPendingColdWakeup(id) &&
                (coop.Dedicated.Handovers == null || !coop.Dedicated.Handovers.IsHandoverAwaitingSnapshot(id));
        }

        internal bool BeginPreview(Shipyard editor, GameObject boat, ushort id, bool atPier = false)
        {
            if (!RefitWorldReady || boat == null || InteractionContext.Suppressed) return false;
            var hull = Bind(id);
            // Reopening while the server is deciding a paid order must not take another
            // local preview as the committed reference for a later rejection.
            if (hull == null || hull.Editing || !CanStartPaidOrder(hull.PendingPaid,hull.Deferred != null,false)) return false;
            var body = atPier ? boat.GetComponent<Rigidbody>() : null;
            if (atPier && (_pierHull != null || body == null || hull.Boat == null || !hull.Boat.IsChildOf(boat.transform)))
                return false;
            var committed = Capture(hull);
            hull.Committed = committed;
            hull.CommittedRopeLengths = CaptureRopeLengths(hull.Boat);
            hull.PendingCommittedRopeRecapture = false;
            hull.Editor = editor;
            hull.Editing = true;
            _cargoEditorFrame = -1;
            try { RebuildHull?.Invoke(hull.Id); }
            catch
            {
                hull.Editing = false;
                _cargoEditorFrame = -1;
                hull.Editor = null;
                hull.CommittedRopeLengths = null;
                hull.PendingCommittedRopeRecapture = false;
                throw;
            }
            if (atPier)
            {
                if (!body.isKinematic)
                {
                    body.isKinematic = true;
                    _heldBody = body;
                }
                _pierHull = hull;
            }
            return true;
        }

        private static float[] CaptureRopeLengths(Transform boat)
        {
            if (boat == null) return Array.Empty<float>();
            RopeController[] ropes = BoatLocator.RigComponents<RopeController>(boat);
            if (ropes == null || ropes.Length == 0) return Array.Empty<float>();
            var lengths = new float[ropes.Length];
            for (int i = 0; i < ropes.Length; i++)
                lengths[i] = ropes[i] != null ? ropes[i].currentLength : 0f;
            return lengths;
        }

        internal static bool TryGetActivePreviewBoat(out ushort boatIndex)
        {
            boatIndex = 0;
            var sync = Instance;
            if (sync == null) return false;
            if (sync._pierHull != null && sync._pierHull.Editing)
            {
                boatIndex = sync._pierHull.Id;
                return boatIndex != 0;
            }
            foreach (var hull in sync._hulls.Values)
            {
                if (hull != null && hull.Editing)
                {
                    boatIndex = hull.Id;
                    return boatIndex != 0;
                }
            }
            return false;
        }

        internal static bool IsLocalPierPreview(ushort id)
        {
            var sync = Instance;
            var pier = sync?._pierHull;
            return id != 0 && pier != null && pier.Id == id && pier.Editing &&
                pier.Editor != null && pier.Editor.GetCurrentBoat() != null;
        }

        internal static bool TryGetLocalPierPreviewRopeLengths(ushort id, out float[] ropeLengths)
        {
            ropeLengths = null;
            if (!IsLocalPierPreview(id)) return false;
            var pier = Instance._pierHull;
            if (pier.PendingCommittedRopeRecapture || pier.CommittedRopeLengths == null) return false;
            ropeLengths = pier.CommittedRopeLengths;
            return true;
        }

        internal static bool HoldsPierBody(Rigidbody body)
        {
            var sync = Instance;
            return sync != null && !ReferenceEquals(body, null) && ReferenceEquals(sync._heldBody, body);
        }

        internal static void ReassertPierBodyHold(ushort id, Rigidbody body)
        {
            var sync = Instance;
            if (sync == null || body == null || !IsLocalPierPreview(id)) return;
            body.isKinematic = true;
            sync._heldBody = body;
        }

        private void ReleasePier()
        {
            var body = _heldBody;
            _heldBody = null;
            _pierHull = null;
            _cargoEditorFrame = -1;
            if (body != null)
            {
                VesselBodyHoldTable.Instance.ClearTemporaryPierHoldKinematic(body);
                if (CoopBehaviour.Instance?.Boats?.DrivesBody(body) != true &&
                    !VesselBodyHoldTable.Instance.IsHeld(body) && !MooringSync.HoldsDockBody(body))
                {
                    body.isKinematic = false;
                    BoatSync.ResetSafetyMonitor(body.transform);
                    MooringSpringRebinder.RebindForBody(body);
                }
            }
        }

        // Cancel only the unpaid preview before BoatSync takes ownership of the rigidbody.
        // The last paid configuration is already in hull.Committed.
        internal static bool CloseForHandover(ushort id)
        {
            var sync = Instance;
            if (sync == null) return true;
            bool pierPreview = sync._pierHull != null && sync._pierHull.Id == id;
            Hull editHull = pierPreview ? sync._pierHull : null;
            if (editHull == null && sync._hulls.TryGetValue(id, out Hull hull) &&
                hull != null && hull.Editing && hull.Editor != null)
            {
                editHull = hull;
            }
            if (editHull == null) return true;
            PatchGuard.Run(() => {
                var editor = editHull.Editor;
                if (editor != null && editor.GetCurrentBoat() != null) editor.DischargeShip();
                else sync.CloseHullPreview(editHull);
                CoopBehaviour.Notice("Shipyard closed for boat control transfer.");
            }, error => Report("handover", error));
            return !editHull.Editing;
        }
        internal static ushort ResolveHull(Transform target)
        {
            for (var t = target; t != null; t = t.parent)
            { ushort id = BoatLocator.IndexOf(t); if (id != BoatLocator.NoBoat) return id; }
            ushort result = BoatLocator.NoBoat;
            if (target != null) foreach (var boat in BoatLocator.FindBoats()) if (boat != null && boat.IsChildOf(target))
            { if (result != BoatLocator.NoBoat) return BoatLocator.NoBoat; result = BoatLocator.IndexOf(boat); }
            return result;
        }
        internal Action BeforeCancel(Shipyard editor)
        {
            var boat = editor != null ? editor.GetCurrentBoat() : null; if (boat == null) return null;
            if (!_hulls.TryGetValue(ResolveHull(boat.transform), out var hull)) return null;
            if (hull.Committed == null) return null;
            // Native cancel first restores the last *paid* hull and its own per-boat sidecar.
            // A queued server replacement is installed only through the usual proven transaction
            // after native cancel returns successfully. A thrown cancel consumes no staged state.
            if (BoatGenerationBook.Session.Compare(hull.Id, hull.Committed.Generation) != GenerationOrder.Past)
                PrepareCancelData(hull, editor, hull.Committed);
            return () =>
            {
                // A normal native return need not mean LoadData restored every optional sail.
                // Repair only the last committed projection, never promote the discarded preview.
                if (!string.IsNullOrEmpty(hull.Committed.ModRig) &&
                    BoatGenerationBook.Session.Compare(hull.Id,hull.Committed.Generation) == GenerationOrder.Current)
                {
                    bool exact = false;
                    try { exact=AppliedLayoutMatches(hull.Committed,Capture(hull)); }
                    catch (Exception e) { Report("cancel readback boat=" + hull.Id,e); }
                    if (!exact) RestoreCommitted(hull);
                }
                if (TryTakeDeferred(hull, out var state, out var staged))
                    Install(hull,state,staged);
            };
        }

        private static void PrepareCancelData(Hull hull, Shipyard editor, RefitStateMsg target)
        {
            ItemComponents.Set(editor, "originalData", Data(target));
            ShipyardExpansionRig.Restore(hull.Custom, target.ModRig);
        }

        private void RestoreCommitted(Hull hull)
        {
            if (hull?.Committed == null) return;
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var oldMasts = ActiveOwnMasts(hull);
                StageTargetParts(hull,hull.Committed);
                SailCustomizationCompat.OnRemoteHullRebuild(hull.Id);
                RebuildHull?.Invoke(hull.Id);
                ApplyConfiguration(hull,hull.Committed,oldMasts);
                ShipyardExpansionRig.Restore(hull.Custom,hull.Committed.ModRig);
                ScheduleRebuild(hull);
            }
        }

        internal void FailedNativeCancel(Shipyard editor)
        {
            var boat = editor != null ? editor.GetCurrentBoat() : null;
            if (boat != null && _hulls.TryGetValue(ResolveHull(boat.transform),out var hull) && hull.Editing)
                RestoreCommitted(hull);
        }

        internal void AfterCancel(Shipyard editor)
        {
            var boat = editor != null ? editor.GetCurrentBoat() : null; if (boat == null) return;
            if (_hulls.TryGetValue(ResolveHull(boat.transform), out var hull))
            {
                if (hull.Editing && hull.CommittedRopeLengths == null)
                    hull.PendingCommittedRopeRecapture = true;
                ScheduleRebuild(hull);
            }
        }
        private void CloseHullPreview(Hull hull)
        {
            if (hull == null) return;
            CoopBehaviour.Instance?.Dedicated?.Handovers?.ClearContinuingPierPreview(hull.Id);
            if (_paidYardEditor == hull.Editor) _paidYardEditor = null;
            if (_shipyardOrderEditor == hull.Editor && _shipyardOrder?.Step == ShipyardOrderStep.Quote) ClearShipyardOrder();
            if (_pierHull == hull) ReleasePier();
            hull.Editing = false;
            _cargoEditorFrame = -1;
            hull.Editor = null;
            hull.CommittedRopeLengths = null;
            hull.PendingCommittedRopeRecapture = false;
            ScheduleRebuild(hull, closedPreview: true);
        }
        internal void EndPreview(Shipyard editor)
        {
            if (editor == null) return;
            foreach (var hull in _hulls.Values) if (hull.Editor == editor)
                CloseHullPreview(hull);
        }
        internal void CommitLocal(Shipyard editor, bool repair, bool clean, bool fault, List<int> cleanedSurfaces,
            int quotedCost, bool nativeReplacementPending)
        {
            if (!RefitWorldReady || InteractionContext.Suppressed || editor == null || editor.GetCurrentBoat() == null) return;
            var hull = Bind(ResolveHull(editor.GetCurrentBoat().transform)); if (hull == null) return;
            if (fault)
            {
                RestoreCommitted(hull);
                CoopBehaviour.Notice("The shipyard order could not be completed.");
                return;
            }
            RefitStateMsg result;
            try { result = Capture(hull); }
            catch { RestoreCommitted(hull); throw; }
            result.Repair = repair; result.Clean = clean;
            if (IsUnchangedZeroCostRefit(hull.Committed,result,HasCommittedRig(hull),quotedCost,
                repair,clean,cleanedSurfaces.Count!=0,nativeReplacementPending)) return;
            if (SessionGateway.IsBubbleLeader())
            {
                var previousCommitted = hull.Committed;
                result.Generation = BoatGenerationBook.Session.Next(hull.Id); hull.Committed = result;
                hull.HasPublishedRefit = true;
                DynamicBoatCloneManager.AdvanceAppliedGeneration(hull.Id, result.Generation);
                UpdateCommittedRopeLengthsAfterCommit(hull, previousCommitted, result, fault);
                ScheduleRebuild(hull); SessionGateway.Send(result, DeliveryMethod.ReliableOrdered);
            }
            else
            {
                var request = new RefitRequestMsg(); Copy(result, request);
                request.CleanedSurfaces = cleanedSurfaces.ToArray();
                if (++_nextRefit == 0) ++_nextRefit;
                hull.Gate.Begin(_nextRefit); request.RequestId = _nextRefit;
                if (!TryKnownVessel(hull.Id,out var witness) || witness.VesselId==Guid.Empty)
                    throw new InvalidOperationException("paid refit vessel identity disappeared");
                if (UsesRefitReceipts())
                {
                    hull.PendingPaid = request;
                    hull.PendingPaidVessel = witness.VesselId;
                }
                SessionGateway.Send(request, DeliveryMethod.ReliableOrdered);
            }
            Plugin.Logger.LogInfo("[Shipyard] committed boat=" + hull.Id + " request=" + _nextRefit + " repair=" + repair + " clean=" + clean);
        }

        private static void UpdateCommittedRopeLengthsAfterCommit(Hull hull, RefitStateMsg previousCommitted,
            RefitStateMsg nextCommitted, bool fault)
        {
            if (hull == null) return;
            if (!fault && previousCommitted != null && SameLayout(previousCommitted, nextCommitted))
                return;
            // Mast.DetachSailFromMast uses deferred Unity Destroy(); never capture RopeControllers
            // synchronously while soon-to-be-destroyed sails are still attached.
            hull.CommittedRopeLengths = null;
            hull.PendingCommittedRopeRecapture = !fault && hull.Editing;
        }

        private bool MatchesCommittedLayout(Hull hull)
        {
            if (hull == null || hull.Custom == null || hull.Committed == null) return false;
            string before = hull.Editing ? hull.Committed.ModRig : ShipyardExpansionRig.ReadStored(hull.Custom);
            try { return MatchesCommittedLayoutCore(hull); }
            finally { ShipyardExpansionRig.Restore(hull.Custom,before); }
        }

        private bool MatchesCommittedLayoutCore(Hull hull)
        {
            var refs = hull.Custom.GetComponent<BoatRefs>();
            if (refs == null || refs.masts == null) return false;
            var data = Actual(hull);
            if (data == null) return false;
            int activeSailCount = 0;
            foreach (var mast in refs.masts)
            {
                if (mast == null || !mast.gameObject.activeSelf || mast.sails == null) continue;
                foreach (var sailObj in mast.sails)
                {
                    var sail = sailObj != null ? sailObj.GetComponent<Sail>() : null;
                    if (sail == null || !sail.IsInstalled()) return false;
                    activeSailCount++;
                }
            }
            if (activeSailCount != data.sails.Count || activeSailCount != hull.Committed.Sails.Length)
                return false;
            var parts = data.partActiveOptions?.ToArray() ?? Array.Empty<int>();
            if (!parts.SequenceEqual(hull.Committed.Parts)) return false;
            var liveSails = data.sails.Select(s => new NetSailConfiguration
            {
                Prefab = s.prefabIndex, Mast = s.mastIndex,
                Height = s.installHeight, MinAngle = s.minAngle, MaxAngle = s.maxAngle, Health = s.health,
                Color = s.sailColor, ScaleY = s.scaleY, ScaleZ = s.scaleZ
            }).ToArray();
            var live = new RefitStateMsg
            {
                Parts = parts,
                Sails = liveSails,
                ModRig = ShipyardExpansionRig.Capture(hull.Custom),
            };
            return SameLayout(hull.Committed, live);
        }

        private void TryRecaptureCommittedRopes(Hull hull)
        {
            try
            {
                if (hull.Boat != null && MatchesCommittedLayout(hull))
                    hull.CommittedRopeLengths = CaptureRopeLengths(hull.Boat);
            }
            catch (Exception error)
            {
                Report("recapture committed ropes boat=" + hull.Id, error);
            }
        }
        private static void Copy(RefitBody source, RefitBody target)
        {
            target.BoatIndex = source.BoatIndex; target.Generation = source.Generation; target.Parts = source.Parts;
            target.Sails = source.Sails; target.CustomColors = source.CustomColors;
            target.RequestId = source.RequestId; target.Requester = source.Requester;
            target.Repair = source.Repair; target.Clean = source.Clean; target.HullDamage = source.HullDamage;
            target.WaterLevel = source.WaterLevel; target.CleanedSurfaces = source.CleanedSurfaces;
            target.Outcome = source.Outcome; target.Baseline = source.Baseline;
            target.ModRig = source.ModRig;
        }

        private void ScheduleRebuild(Hull hull, bool closedPreview = false)
        {
            // Only a preview close can authorize the paid scalar cut during
            // settle. Any subsequent structural work revokes this body witness.
            hull.SettlingClosedPreviewBody = closedPreview ? BoatSync.FindBody(hull.Boat) : null;
            hull.ReadyFrame = Time.frameCount + 2; RebuildHull?.Invoke(hull.Id);
            Thaw(hull);
            foreach (var body in hull.Custom.GetComponentsInChildren<Rigidbody>(true))
            {
                if (body.transform == hull.Boat || body.transform == hull.Custom.transform || body.GetComponentInParent<ShipItem>() != null) continue;
                hull.Frozen.Add(new KeyValuePair<Rigidbody, bool>(body, body.isKinematic)); body.isKinematic = true;
            }
        }
        private static void Thaw(Hull hull)
        { foreach (var pair in hull.Frozen) if (pair.Key != null) pair.Key.isKinematic = pair.Value; hull.Frozen.Clear(); }
        private static void CheckShape(Hull hull, RefitBody message)
        {
            var refs = hull.Custom.GetComponent<BoatRefs>();
            var parts = hull.Custom.GetComponent<BoatCustomParts>();
            if (refs == null || refs.masts == null) throw new InvalidOperationException("missing boat references");
            if (message.Parts == null || message.Sails == null || message.Parts.Length > (parts?.availableParts?.Count ?? 0))
                throw new InvalidOperationException("missing boat parts");
            for (int i = 0; i < message.Parts.Length; i++)
            {
                var part = parts.availableParts[i];
                if (part == null) continue; // native unused position
                int option = message.Parts[i];
                if (option < -1 || (option >= 0 && (part.partOptions == null || option >= part.partOptions.Count || part.partOptions[option] == null)))
                    throw new IndexOutOfRangeException("missing boat part=" + i + " option=" + option);
            }
            foreach (var sail in message.Sails)
            {
                var prefabs=PrefabsDirectory.instance?.sails;
                if (sail == null || sail.Mast < 0 || sail.Mast >= refs.masts.Length || prefabs==null ||
                    sail.Prefab < 0 || sail.Prefab >= prefabs.Length || prefabs[sail.Prefab] == null)
                    throw new InvalidOperationException("missing sail prefab or mast position");
            }
            ValidateMetadata(message);
            if (message.CustomColors.Length != 0 && BoatColorsType != null && LoadBoatColors == null &&
                hull.Custom.GetComponent(BoatColorsType) != null)
                throw new MissingMethodException("BoatCustomColors.LoadColors");
        }

        private static Action StageTargetParts(Hull hull, RefitBody message)
        {
            CheckShape(hull, message);
            var custom = hull.Custom;
            var refs = custom.GetComponent<BoatRefs>();
            var parts = custom.GetComponent<BoatCustomParts>();
            var body = custom.GetComponent<Rigidbody>();
            var damage = custom.GetComponent<BoatDamage>();
            var registry = refs.masts;
            var masts = (Mast[])registry.Clone();
            var options = new Dictionary<BoatPart,int>();
            var enables = new Dictionary<GameObject,bool>();
            var installs = new Dictionary<BoatPartOption,bool>();
            float rain = damage == null ? 0f : damage.rainIntakeReduction;
            void Remember(GameObject obj) { if (obj != null && !enables.ContainsKey(obj)) enables.Add(obj,obj.activeSelf); }
            bool changed = false;
            if (parts != null) for (int i = 0; i < parts.availableParts.Count; i++)
            {
                var p = parts.availableParts[i]; if (p == null) continue;
                options[p] = p.activeOption;
                if (i < message.Parts.Length && p.activeOption != message.Parts[i]) changed = true;
                foreach (var option in p.partOptions)
                {
                    if (option == null) continue;
                    installs[option] = option.canInstall;
                    Remember(option.gameObject); Remember(option.walkColObject);
                    if (option.childOptions != null) foreach (var child in option.childOptions) Remember(child);
                }
            }
            // A newly enabled Mast.Awake may register once, enable its trigger and show/hide
            // existing winch renderers and colliders. Preserve only this hull's affected objects.
            var startDefaults = new Dictionary<Mast,KeyValuePair<GameObject,GameObject[]>>();
            var renderers = new Dictionary<Renderer,bool>();
            var colliders = new Dictionary<Collider,KeyValuePair<bool,bool>>();
            void SaveCollider(Collider c) { if (c!=null) colliders[c]=new KeyValuePair<bool,bool>(c.enabled,c.isTrigger); }
            void SaveWinches(GPButtonRopeWinch[] winches)
            {
                if (winches==null) return;
                foreach(var winch in winches) if(winch!=null && winch.transform.IsChildOf(custom.transform))
                {
                    SaveCollider(winch.GetComponent<Collider>());
                    foreach(var renderer in winch.GetComponentsInChildren<Renderer>(true)) renderers[renderer]=renderer.enabled;
                }
            }
            foreach (var m in custom.GetComponentsInChildren<Mast>(true))
            {
                if (m==null || body==null || !ReferenceEquals(m.shipRigidbody,body)) continue;
                startDefaults[m]=new KeyValuePair<GameObject,GameObject[]>(m.startSailPrefab,m.startSailPrefabs);
                if (!changed) continue;
                SaveCollider(m.GetComponent<Collider>()); SaveWinches(m.reefWinch); SaveWinches(m.midAngleWinch);
                SaveWinches(m.leftAngleWinch); SaveWinches(m.rightAngleWinch);
            }
            void Restore()
            {
                if (changed)
                {
                    foreach (var e in options) e.Key.activeOption=e.Value;
                    foreach (var e in enables) if (e.Key!=null && e.Key.activeSelf!=e.Value) e.Key.SetActive(e.Value);
                    foreach (var e in installs) e.Key.canInstall=e.Value;
                    if (damage!=null) damage.rainIntakeReduction=rain;
                    foreach(var r in renderers) if(r.Key!=null && r.Key.enabled!=r.Value) r.Key.enabled=r.Value;
                    foreach(var c in colliders) if(c.Key!=null)
                    {
                        if(c.Key.enabled!=c.Value.Key) c.Key.enabled=c.Value.Key;
                        if(c.Key.isTrigger!=c.Value.Value) c.Key.isTrigger=c.Value.Value;
                    }
                }
                foreach(var m in startDefaults) if(m.Key!=null)
                { m.Key.startSailPrefab=m.Value.Key; m.Key.startSailPrefabs=m.Value.Value; }
                // Restore the exact table, not a fictional inactive mast left by the trial.
                // Keep proof only of registrations actually performed by native Awake on this body.
                for (int i=0;refs.masts!=null && i<refs.masts.Length;i++)
                {
                    var newly=refs.masts[i];
                    if (newly!=null && (i>=masts.Length || !ReferenceEquals(newly,masts[i])) && ReferenceEquals(newly.shipRigidbody,body) &&
                        newly.orderIndex==i && newly.transform.IsChildOf(custom.transform)) hull.PreviouslyStagedMasts.Add(newly);
                }
                Array.Copy(masts,registry,masts.Length); refs.masts=registry;
            }
            try
            {
                if (changed)
                {
                    for (int i=0;i<message.Parts.Length;i++) if(parts.availableParts[i]!=null) parts.availableParts[i].activeOption=message.Parts[i];
                    parts.RefreshParts();
                }
                var own=new Dictionary<int,Mast>(); var ambiguous=new HashSet<int>();
                foreach (var mast in custom.GetComponentsInChildren<Mast>(true))
                {
                    if (mast==null || !mast.gameObject.activeInHierarchy || body==null || !ReferenceEquals(body,mast.shipRigidbody)) continue;
                    if (own.ContainsKey(mast.orderIndex)) ambiguous.Add(mast.orderIndex); else own.Add(mast.orderIndex,mast);
                }
                foreach (var sail in message.Sails)
                {
                    int i=sail.Mast;
                    if (ambiguous.Contains(i) || !own.TryGetValue(i,out var exact))
                        throw new InvalidOperationException("missing or ambiguous active mast " + i);
                    if (!ReferenceEquals(exact, refs.masts[i]) && hull.PreviouslyStagedMasts.Contains(exact) &&
                        (refs.masts[i]==null || !refs.masts[i].gameObject.activeInHierarchy)) refs.masts[i]=exact;
                    if (!ReferenceEquals(exact, refs.masts[i]))
                        throw new InvalidOperationException("active mast is not registered at " + i);
                }
                return Restore;
            }
            catch { Restore(); throw; }
        }

        private static void ValidateConfiguration(Hull hull, RefitBody message)
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
                StageTargetParts(hull,message)();
        }

        private void ReplaceConfiguration(Hull hull, RefitBody message, RefitStateMsg previous)
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var oldMasts = ActiveOwnMasts(hull);
                var restore = StageTargetParts(hull, message);
                try { SailCustomizationCompat.OnRemoteHullRebuild(hull.Id); RebuildHull?.Invoke(hull.Id); }
                catch { restore(); throw; }
                try { ApplyConfiguration(hull, message,oldMasts); }
                catch (Exception fault)
                {
                    var partial = ActiveOwnMasts(hull);
                    try { restore(); StageTargetParts(hull,previous); ApplyConfiguration(hull,previous,partial); }
                    catch (Exception rollback) { throw new AggregateException(fault,rollback); }
                    throw;
                }
            }
        }

        private static Mast[] ActiveOwnMasts(Hull hull)
        {
            var body=hull.Custom.GetComponent<Rigidbody>();
            return body==null ? Array.Empty<Mast>() : hull.Custom.GetComponentsInChildren<Mast>(true)
                .Where(m=>m!=null && m.gameObject.activeInHierarchy && ReferenceEquals(m.shipRigidbody,body)).ToArray();
        }

        private void ApplyConfiguration(Hull hull, RefitBody message, Mast[] oldMasts)
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var refs = hull.Custom.GetComponent<BoatRefs>();
                var body = hull.Custom.GetComponent<Rigidbody>();
                // A selector may replace the old mast in refs.masts. Detach from BOTH generations
                // of own components, never a referenced neighbouring boat or its item attachment.
                foreach (var mast in oldMasts.Concat(ActiveOwnMasts(hull)).Distinct())
                {
                    if (mast == null || body == null || !ReferenceEquals(mast.shipRigidbody,body)) continue;
                    if (mast.gameObject.activeInHierarchy)
                    {
                        // A just-awakened optional mast must not append stock sails on its first Start.
                        mast.startSailPrefab = null; mast.startSailPrefabs = Array.Empty<GameObject>();
                    }
                    if (mast.sails != null) foreach (var old in mast.sails.ToArray())
                        if (old != null) { old.SetActive(false); mast.DetachSailFromMast(old); }
                }
                foreach (var sail in message.Sails)
                {
                    if (sail.Mast < 0 || sail.Mast >= refs.masts.Length || refs.masts[sail.Mast] == null ||
                        sail.Prefab < 0 || sail.Prefab >= PrefabsDirectory.instance.sails.Length || PrefabsDirectory.instance.sails[sail.Prefab] == null)
                        throw new IndexOutOfRangeException("missing sail prefab/mast=" + sail.Prefab + "/" + sail.Mast);
                    refs.masts[sail.Mast].LoadSail(Data(new RefitStateMsg { Sails = new[] { sail } }).sails[0]);
                }
                // Mast.LoadSail bypasses SaveableBoatCustomization.LoadData, where SE applies its data.
                // On the host this also brings SE's saved entry up to date with a client's refit.
                ShipyardExpansionRig.Apply(hull.Custom, message.ModRig);
                ApplyColors(hull, message.CustomColors);
                foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
                    if (pointer.GetHeldItem() != null && pointer.GetHeldItem().transform.IsChildOf(hull.Custom.transform) && !pointer.GetHeldItem().gameObject.activeInHierarchy) pointer.DropItem();
            }
        }
        private static void ApplyColors(Hull hull, int[] customColors)
        {
            if (customColors.Length == 0 || BoatColorsType == null) return;
            var colors = hull.Custom.GetComponent(BoatColorsType);
            if (colors == null) return;
            if (LoadBoatColors == null) throw new MissingMethodException("BoatCustomColors.LoadColors");
            // Vanilla stores the array and mutates it during future previews.
            LoadBoatColors.Invoke(colors, new object[] { (int[])customColors.Clone() });
        }
        private static bool ApplyRepair(Hull hull, RefitBody message)
        {
            if (!message.Repair) return false;
            var damage = hull.Custom.GetComponent<BoatDamage>();
            if (damage == null) return false;
            damage.hullDamage = message.HullDamage;
            damage.waterLevel = message.WaterLevel;
            return true;
        }
        private static void ApplyCleaning(Hull hull, RefitRequestMsg message)
        {
            if (!message.Clean || message.CleanedSurfaces.Length == 0) return;
            var owner = hull.Custom.GetComponent<SaveableObject>();
            if (owner == null) return;
            var extra = DirtSync.ExtraSurfaces(owner);
            foreach (int index in message.CleanedSurfaces)
            {
                var target = index == -1 ? owner.GetCleanable() : index >= 0 && index < extra.Length ? extra[index] : null;
                if (target != null) DirtSync.Instance?.ApplyRefitClean(owner.sceneIndex, index);
            }
        }
        public void OnRefitRequest(RefitRequestMsg message, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId(); if (actor == 0) return;
            Hull hull;
            try { hull = Bind(message.BoatIndex); }
            catch (Exception error)
            {
                Report("host refit bind boat=" + message.BoatIndex, error);
                SessionGateway.Send(new RefitStateMsg { BoatIndex = message.BoatIndex, Requester = actor, RequestId = message.RequestId,
                    Outcome = RefitOutcome.PartialFault }, DeliveryMethod.ReliableOrdered); return;
            }
            if (hull == null) { SessionGateway.Send(new RefitStateMsg { BoatIndex = message.BoatIndex, Requester = actor,
                RequestId = message.RequestId, Outcome = RefitOutcome.MissingObject }, DeliveryMethod.ReliableOrdered); return; }
            if (message.Baseline)
            {
                var reply = new RefitStateMsg(); Copy(hull.Committed, reply);
                reply.Baseline = true; reply.RequestId = message.RequestId; reply.Requester = actor;
                reply.Repair = reply.Clean = false;
                SessionGateway.Send(reply, DeliveryMethod.ReliableOrdered); return;
            }
            // A suspended editor can outlive the server's reservation. Recheck
            // the actual hull and current scope before applying queued orders.
            if (CoopBehaviour.Instance?.Dedicated?.BlocksNativeFittingRefit(hull.Id, message.Generation, localPayment: false) == true)
            {
                SessionGateway.Send(new RefitStateMsg { BoatIndex = hull.Id, Requester = actor,
                    RequestId = message.RequestId, Outcome = RefitOutcome.PartialFault }, DeliveryMethod.ReliableOrdered);
                return;
            }
            if (Suspended(hull.Id))
            {
                if (hull.Delegated!=null && hull.Delegated.Request.RequestId==message.RequestId && hull.Delegated.Proposed.Requester==actor)
                    return;
                _refitWaiting.Add(new Packet { Type = message.Type, Message = message, Peer = peer, EnvelopeSenderNetId = actor }); return;
            }
            var result = new RefitStateMsg { BoatIndex = hull.Id, Requester = actor, RequestId = message.RequestId };
            if (!_refits.TryBegin(actor, message.RequestId, result, out var previous)) { SessionGateway.Send(previous, DeliveryMethod.ReliableOrdered); return; }
            result.Outcome = RefitOutcome.PartialFault;
            bool layoutChanged = false;
            try
            {
                if (message.Outcome != RefitOutcome.Applied ||
                    BoatGenerationBook.Session.Compare(hull.Id,message.Generation) != GenerationOrder.Current)
                    throw new InvalidOperationException("stale or incomplete shipyard request");
                if (!TryKnownVessel(hull.Id,out var witness) || witness.VesselId==Guid.Empty)
                    throw new InvalidOperationException("delegated hull identity disappeared");
                var current = Capture(hull);
                if (SameLayout(current, message))
                {
                    try { ApplyInPlace(hull, current, message); }
                    catch { RestoreCommitted(hull); throw; }
                }
                else ReplaceConfiguration(hull, message, current);
                layoutChanged = true;
                var actual = Capture(hull);
                if (!AppliedLayoutMatches(message,actual))
                    throw new InvalidOperationException("refit did not produce the requested rig");
                actual.Repair = message.Repair && hull.Custom.GetComponent<BoatDamage>()!=null;
                if (actual.Repair) { actual.HullDamage=message.HullDamage; actual.WaterLevel=message.WaterLevel; }
                actual.Clean = message.Clean;
                actual.Generation = current.Generation==uint.MaxValue ? 1u : current.Generation+1u; actual.Requester = actor;
                actual.RequestId = message.RequestId; actual.Outcome = RefitOutcome.Applied;
                if (UsesRefitReceipts()) StageDelegatedRefit(hull,witness.VesselId,message,current,actual);
                else CommitLegacyDelegatedRefitWithoutReceipt(hull,message,actual);
                // The ledger's result stays PartialFault until the selected path succeeds.
                // In particular, a legacy repair/cleaning exception cannot certify a refit.
                Copy(actual, result);
                SessionGateway.Send(result, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error)
            {
                Report("host refit boat=" + hull.Id,error);
                if (result.Outcome == RefitOutcome.Applied) return; // result is committed and replayable; transport failed
                if (layoutChanged) PatchGuard.Run(() => RestoreCommitted(hull), e => Report("rollback refit boat=" + hull.Id,e));
                SessionGateway.Send(result, DeliveryMethod.ReliableOrdered);
            }
            finally { ScheduleRebuild(hull); }
        }
        private static bool UsesRefitReceipts() => CoopBehaviour.Instance?.Dedicated?.SupportsLegacyRefitReceipts == true;

        // An older server emits no holder receipt. Keep its previous immediate
        // commit behaviour rather than waiting forever on an unnegotiated capability.
        private void CommitLegacyDelegatedRefitWithoutReceipt(Hull hull,RefitRequestMsg request,RefitStateMsg proposed)
        {
            ApplyRepair(hull,proposed);
            ApplyCleaning(hull,request);
            proposed.Generation=BoatGenerationBook.Session.Next(hull.Id);
            hull.Committed=proposed;
            DynamicBoatCloneManager.AdvanceAppliedGeneration(hull.Id,proposed.Generation);
        }

        private static bool TryKnownVessel(ushort boat,out VesselManifestDto state)
        {
            var bubbles=CoopBehaviour.Instance?.Dedicated?.Bubbles;
            state=null; return bubbles!=null && bubbles.TryGetKnownVesselState(boat,out state) && state!=null;
        }

        private static void StageDelegatedRefit(Hull hull,Guid vessel,RefitRequestMsg request,RefitStateMsg before,RefitStateMsg proposed)
        {
            hull.Delegated=new Hull.DelegatedRefitCut { Vessel=vessel,Request=request,Before=before,Proposed=proposed };
        }

        internal static bool MayReceiveRefitResult(bool server,bool member,bool direct,bool exact) =>
            server && (member || direct && exact);

        // 0 wait for authoritative scope, 1 exact original body is live, 2 obsolete original
        // witness: settle without mutating. A blank manifest is not proof of another vessel.
        internal static int RefitScope(Guid original,Guid known,bool sameBody,bool active,bool superseded)
        {
            if (original==Guid.Empty || known==Guid.Empty) return 0;
            if (original!=known || !sameBody || superseded) return 2;
            return active ? 1 : 0;
        }

        private static int ResultScope(Hull hull,Guid vessel,uint generation)
        {
            if (!TryKnownVessel(hull.Id,out var current)) return 0;
            var body=BoatLocator.FindByIndex(hull.Id);
            // While the original scope is away, the body may not be discoverable even though
            // it is the same native hull waiting for a manifest. Never settle against null.
            if (current.VesselId==vessel && body==null) return 0;
            return RefitScope(vessel,current.VesselId,hull.Boat!=null && body==hull.Boat,
                SessionGateway.IsDedicatedBubbleBoat(hull.Id) && RefitWorldReadyForReceipt(),
                BoatGenerationBook.Session.Compare(hull.Id,generation)==GenerationOrder.Past);
        }

        private static bool RefitWorldReadyForReceipt() => SessionGateway.IsGameplayConnected() &&
            GameState.playing && !GameState.currentlyLoading;

        private static bool DelegatedReplyMatches(Hull hull,RefitStateMsg message) =>
            hull.Delegated!=null && !message.Baseline && message.Requester!=0 && message.RequestId!=0 &&
            hull.Delegated.Proposed.Requester==message.Requester && hull.Delegated.Proposed.RequestId==message.RequestId;

        private bool ExactPaidReply(Hull hull,RefitStateMsg message) =>
            !message.Baseline && IsPaidReply(hull.PendingPaid,message.Requester,message.RequestId,SessionGateway.LocalNetId());

        private bool CanReceiveRefitResult(RefitStateMsg message, NetPeer peer)
        {
            bool server=SessionGateway.IsFromServer(peer);
            if (!server) return false;
            bool direct=SessionGateway.IsServerPushInDedicated(peer);
            bool exact=_hulls.TryGetValue(message.BoatIndex,out var hull) &&
                (ExactPaidReply(hull,message) || DelegatedReplyMatches(hull,message));
            // Non-stamped legacy raw fanout is also direct. Keep ordinary member state
            // for its current scope, but don't project an unmatched receipt outside it.
            bool member=SessionGateway.IsBubbleMember() && (!direct || SessionGateway.IsDedicatedBubbleBoat(message.BoatIndex));
            return MayReceiveRefitResult(server,member,direct,exact);
        }

        internal static bool MatchesDelegatedCancellation(RefitRequestMsg request,uint actor,RefitStateMsg message) =>
            request!=null && !message.Baseline && !MayAdoptRefit(message.Outcome,message.Generation) &&
            actor!=0 && actor==message.Requester && request.RequestId!=0 && request.RequestId==message.RequestId &&
            request.BoatIndex==message.BoatIndex && !request.Baseline;

        private bool CancelQueuedRefit(RefitStateMsg message)
        {
            return _refitWaiting.RemoveAll(packet=>packet.Message is RefitRequestMsg req &&
                MatchesDelegatedCancellation(req,packet.EnvelopeSenderNetId,message))>0;
        }

        // Direct completion is sent by the server, not a peer inside an envelope. It may
        // legally arrive while the paying guest or old holder has no bubble assignment.
        private bool AcceptDirectRefitResult(RefitStateMsg message,NetPeer peer)
        {
            if (!SessionGateway.IsFromServer(peer) || !SessionGateway.IsServerPushInDedicated(peer) || message.Baseline)
                return false;
            bool queued=CancelQueuedRefit(message);
            if (!_hulls.TryGetValue(message.BoatIndex,out var hull)) return queued;
            if (ExactPaidReply(hull,message))
            {
                hull.PendingPaidReply=message;
                TrySettlePaidRefit(hull);
                return true;
            }
            if (DelegatedReplyMatches(hull,message))
            {
                hull.Delegated.Reply=message;
                TrySettleDelegatedRefit(hull);
                return true;
            }
            return queued;
        }

        private void TrySettlePaidRefit(Hull hull)
        {
            var pending=hull.PendingPaid; var reply=hull.PendingPaidReply;
            if (pending==null || reply==null) return;
            uint generation=MayAdoptRefit(reply.Outcome,reply.Generation) ? reply.Generation : pending.Generation;
            int scope=ResultScope(hull,hull.PendingPaidVessel,generation);
            if (scope==0) return;
            if (scope==2)
            {
                hull.Gate.Cancel(reply.Requester,reply.RequestId,SessionGateway.LocalNetId());
                hull.PendingPaid=null; hull.PendingPaidReply=null; return;
            }
            try { TryApplyRefitState(reply); }
            finally { if(hull.PendingPaid==null) hull.PendingPaidReply=null; }
        }

        private void TrySettleDelegatedRefit(Hull hull)
        {
            var cut=hull.Delegated; var reply=cut?.Reply;
            if (reply==null) return;
            bool applied=MayAdoptRefit(reply.Outcome,reply.Generation) && reply.Generation==cut.Proposed.Generation;
            int scope=ResultScope(hull,cut.Vessel,applied ? reply.Generation : cut.Before.Generation);
            if (scope==0) return;
            if (scope==2) { hull.Delegated=null; return; }
            if (cut.ProjectionAttempted) return;
            cut.ProjectionAttempted=true;
            // The body and original vessel still match. No native fee was taken by the holder.
            // Commit the paid generation only when the server says its WAL cut was accepted.
            try
            {
                if (applied)
                {
                    var live = Capture(hull);
                    if (!AppliedLayoutMatches(reply, live)) ReplaceConfiguration(hull, reply, live);
                    if (BoatGenerationBook.Session.Compare(hull.Id, reply.Generation) == GenerationOrder.Future)
                    {
                        ApplyRepair(hull, reply);
                        ApplyCleaning(hull, cut.Request);
                    }
                    BoatGenerationBook.Session.Set(hull.Id, reply.Generation);
                    hull.Committed = reply;
                    DynamicBoatCloneManager.AdvanceAppliedGeneration(hull.Id, reply.Generation);
                }
                else
                {
                    hull.Committed = cut.Before;
                    RestoreCommitted(hull);
                }
                hull.Delegated=null;
                ScheduleRebuild(hull);
            }
            catch(Exception e)
            {
                // Refuse to certify an incomplete projection. A later manifest/retirement
                // can supersede this cut; do not loop through destructive rebuilds.
                CoopBehaviour.Notice("Shipyard configuration could not be restored. Rejoin before editing this ship.");
                Report("delegated settlement boat="+hull.Id,e);
            }
        }

        public void OnRefitState(RefitStateMsg message, NetPeer peer)
        {
            if (AcceptDirectRefitResult(message,peer)) return;
            if (!CanReceiveRefitResult(message,peer)) return;
            if (RefitWorldReady && TryApplyRefitState(message)) return;
            foreach (var pending in _pendingRefitStates)
            {
                var old = pending.State;
                if (old.BoatIndex != message.BoatIndex || old.Requester != message.Requester ||
                    old.RequestId != message.RequestId || pending.Peer != peer) continue;
                if (unchecked((int)(message.Generation - old.Generation)) > 0) pending.State = message;
                return;
            }
            if (_pendingRefitStates.Count >= MaxWaitingStates)
            {
                Report("refit queue", new InvalidOperationException("too many pending hulls"));
                return;
            }
            _pendingRefitStates.Add(new PendingRefitState { State = message, Peer = peer });
        }

        internal static bool MayAdoptRefit(RefitOutcome outcome, uint generation) => outcome == RefitOutcome.Applied && generation != 0;

        private bool TryApplyRefitState(RefitStateMsg message)
        {
            uint myNetId = SessionGateway.LocalNetId();
            if (!MayAdoptRefit(message.Outcome,message.Generation))
            {
                if (_hulls.TryGetValue(message.BoatIndex, out var previous) && message.Requester == myNetId &&
                    message.RequestId != 0 && (previous.Gate.PendingRequest == message.RequestId ||
                    IsPaidReply(previous.PendingPaid,message.Requester,message.RequestId,myNetId)))
                {
                    previous.PendingPaid = null;
                    previous.Gate.Cancel(message.Requester, message.RequestId, myNetId);
                    RestoreCommitted(previous);
                }
                Plugin.Logger.LogWarning("[Shipyard] host result boat=" + message.BoatIndex + " request=" + message.RequestId + " outcome=" + message.Outcome);
                return true;
            }
            if (BoatGenerationBook.Session.Compare(message.BoatIndex, message.Generation) == GenerationOrder.Past)
            {
                if (_hulls.TryGetValue(message.BoatIndex,out var newer) &&
                    IsPaidReply(newer.PendingPaid,message.Requester,message.RequestId,myNetId))
                {
                    newer.PendingPaid=null; newer.Gate.Cancel(message.Requester,message.RequestId,myNetId);
                }
                return true;
            }
            var hull = Bind(message.BoatIndex);
            if (hull == null) return false;
            DiscardSupersededRefit(hull);
            var staged = hull.Gate.StageRevision(message.Generation, message.Requester, message.RequestId, myNetId,
                hull.Deferred != null ? hull.DeferredRevision : (ItemStateGate.StagedRevision?)null);
            if (!staged.HasValue) return true;
            var paid = hull.PendingPaid;
            bool ourAck = !message.Baseline && IsPaidReply(paid,message.Requester,message.RequestId,myNetId);
            if (ourAck || (paid!=null && unchecked((int)(message.Generation-paid.Generation))>0))
                hull.PendingPaid = null;
            // The local native order already installed this exact confirmed rig. Acknowledge its
            // generation now, without replacing an unpaid edit that started while the reply travelled.
            if (hull.Editing && ourAck && LivePaidReplyMatches(hull,paid,message))
            {
                hull.Deferred = null;
                Adopt(hull,message,staged.Value);
                if (hull.Editor!=null) PrepareCancelData(hull,hull.Editor,message);
                return true;
            }
            hull.DeferredRevision = staged.Value;
            hull.Deferred = message;
            if (!hull.Editing) InstallDeferred(hull);
            return true;
        }

        private void DrainRefitStates()
        {
            float now = Time.unscaledTime;
            for (int i = 0; i < _pendingRefitStates.Count;)
            {
                var pending = _pendingRefitStates[i];
                if (now < pending.NextTry) { i++; continue; }
                var state = pending.State;
                if (pending.Expires == 0f) pending.Expires = now + BindTimeoutSec;
                if (now >= pending.Expires)
                {
                    _pendingRefitStates.RemoveAt(i);
                    Report("waiting for refit boat=" + state.BoatIndex, new TimeoutException("hull not available"));
                    continue;
                }
                if (!CanReceiveRefitResult(state,pending.Peer))
                {
                    _pendingRefitStates.RemoveAt(i);
                    continue;
                }
                bool done = true;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    PatchGuard.Run(() => done = TryApplyRefitState(state), e => Report("queued refit boat=" + state.BoatIndex, e));
                if (done) _pendingRefitStates.RemoveAt(i);
                else
                {
                    pending.NextTry = now + pending.Delay;
                    pending.Delay = Mathf.Min(2f, pending.Delay * 2f);
                    i++;
                }
            }
        }

        private static void DiscardSupersededRefit(Hull hull)
        {
            if (hull.Deferred != null && hull.DeferredRevision.IsSuperseded(BoatGenerationBook.Session, hull.Id))
                hull.Deferred = null;
        }

        private static bool TryTakeDeferred(Hull hull, out RefitStateMsg message, out ItemStateGate.StagedRevision staged)
        {
            // A manifest, lifecycle update or local refit can advance the book after receipt.
            DiscardSupersededRefit(hull);
            message = hull.Deferred;
            staged = hull.DeferredRevision;
            if (message == null || !staged.Ready(hull.Gate)) return false;
            hull.Deferred = null;
            return true;
        }

        private void InstallDeferred(Hull hull)
        {
            // Never keep a failed installation armed for Tick; an authoritative resend
            // remains eligible until successfully installed or overtaken.
            if (TryTakeDeferred(hull, out var message, out var staged))
                PatchGuard.Run(() => Install(hull, message, staged), e => Report("client refit boat=" + hull.Id, e));
        }
        private void Adopt(Hull hull, RefitStateMsg message, ItemStateGate.StagedRevision staged)
        {
            if (staged.IsSuperseded(BoatGenerationBook.Session, hull.Id)) return;
            var previousCommitted = hull.Committed;
            BoatGenerationBook.Session.Set(hull.Id, message.Generation);
            hull.Committed = message;
            if (!message.Baseline) hull.HasPublishedRefit = true;
            UpdateCommittedRopeLengthsAfterCommit(hull, previousCommitted, message, fault: false);
            hull.Gate.Commit(staged.State);
        }
        private void Install(Hull hull, RefitStateMsg message, ItemStateGate.StagedRevision staged)
        {
            var current = Capture(hull);
            if (SameLayout(current, message))
            {
                bool changedGeneration = BoatGenerationBook.Session.Get(hull.Id) != message.Generation;
                try { ApplyInPlace(hull, current, message); }
                catch { RestoreCommitted(hull); throw; }
                ApplyRepair(hull, message); Adopt(hull, message, staged);
                if (changedGeneration) ScheduleRebuild(hull);
                return;
            }
            try { ReplaceConfiguration(hull, message, current); ApplyRepair(hull, message); Adopt(hull, message, staged); }
            finally { ScheduleRebuild(hull); }
        }
        private static void ApplyInPlace(Hull hull, RefitBody current, RefitBody message)
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                if (!string.IsNullOrEmpty(message.ModRig) && message.ModRig != current.ModRig)
                {
                    SailCustomizationCompat.OnRemoteHullRebuild(hull.Id);
                    ShipyardExpansionRig.Apply(hull.Custom, message.ModRig);
                }
                if (!current.CustomColors.SequenceEqual(message.CustomColors)) ApplyColors(hull, message.CustomColors);
            }
        }
        internal static bool PaidAndLiveAgree(RefitBody paid, RefitBody acknowledged, RefitBody live) =>
            AppliedLayoutMatches(paid,acknowledged) && AppliedLayoutMatches(acknowledged,live);

        private bool LivePaidReplyMatches(Hull hull, RefitBody paid, RefitBody acknowledged)
        {
            string before = ShipyardExpansionRig.ReadStored(hull.Custom);
            try { return PaidAndLiveAgree(paid,acknowledged,Capture(hull)); }
            catch (Exception e) { Report("pending shipyard readback boat=" + hull.Id,e); return false; }
            finally { ShipyardExpansionRig.Restore(hull.Custom,before); }
        }

        // Compare the installed representation, not an input command. Old native saves with
        // scaleY == 0 tell LoadSail to leave its prefab scale; GetData emits the realised scale.
        private static bool AppliedLayoutMatches(RefitBody wanted,RefitBody actual)
        {
            if (!wanted.Parts.SequenceEqual(actual.Parts) || wanted.Sails.Length!=actual.Sails.Length ||
                (wanted.CustomColors.Length!=0 && !wanted.CustomColors.SequenceEqual(actual.CustomColors)) ||
                (!string.IsNullOrEmpty(wanted.ModRig) && !ShipyardRigRows.Matches(wanted.ModRig,actual.ModRig))) return false;
            bool Near(float a,float b) => Math.Abs(a-b)<=0.0001f;
            for(int i=0;i<wanted.Sails.Length;i++)
            {
                var x=wanted.Sails[i]; var y=actual.Sails[i];
                if(x.Prefab!=y.Prefab || x.Mast!=y.Mast || x.Color!=y.Color || !Near(x.Height,y.Height) ||
                    !Near(x.MinAngle,y.MinAngle) || !Near(x.MaxAngle,y.MaxAngle) ||
                    (x.ScaleY!=0f && (!Near(x.ScaleY,y.ScaleY) || !Near(x.ScaleZ,y.ScaleZ)))) return false;
            }
            return true;
        }

        private static bool SameLayout(RefitBody a, RefitBody b)
        {
            if (!a.Parts.SequenceEqual(b.Parts) || a.Sails.Length != b.Sails.Length ||
                ShipyardExpansionRig.FlipsDiffer(a.ModRig, b.ModRig)) return false;
            for (int i = 0; i < a.Sails.Length; i++)
            {
                var x = a.Sails[i]; var y = b.Sails[i];
                if (x.Prefab != y.Prefab || x.Mast != y.Mast || x.Color != y.Color || !x.Height.Equals(y.Height) ||
                    !x.MinAngle.Equals(y.MinAngle) || !x.MaxAngle.Equals(y.MaxAngle) || !x.ScaleY.Equals(y.ScaleY) || !x.ScaleZ.Equals(y.ScaleZ)) return false;
            }
            return true;
        }
        internal bool DeferEmbedded(IBoatLayoutMessage message, Action apply)
        {
            if (message.LayoutGeneration == 0) message.LayoutGeneration = BoatGenerationBook.Session.Get(message.LayoutBoat);
            var order = BoatGenerationBook.Session.Compare(message.LayoutBoat, message.LayoutGeneration);
            if (order == GenerationOrder.Past) return true;
            if (order == GenerationOrder.Future || Suspended(message.LayoutBoat))
            { _embedded.Add(message.LayoutBoat, message.LayoutGeneration, apply); return true; }
            return false;
        }
        public bool Defer(MsgType type, INetMessage message, NetPeer peer)
        {
            if (!(message is IBoatLayoutMessage indexed)) return false;
            var order = BoatGenerationBook.Session.Compare(indexed.LayoutBoat, indexed.LayoutGeneration);
            if (order == GenerationOrder.Past) return true;
            if (order == GenerationOrder.Future || Suspended(indexed.LayoutBoat))
            {
                // Unreliable packets are loss-tolerant by contract: keep only the newest of each type.
                // A carried mooring part travels one per packet, so its address is part of the key.
                uint coalesce = SessionGateway.IsReceivingUnreliable() ? (uint)type : 0u;
                if (coalesce != 0 && message is MooringCarryBody carry)
                    coalesce |= ((uint)carry.Index << 8) | ((uint)carry.Part << 24);
                if (message is ControlStateMsg cs && Protocol.IsPooledScratch(cs))
                    message = cs.Clone();
                var packet = new Packet { Type = type, Message = message, Peer = peer,
                    EnvelopeSenderNetId = SessionGateway.IsDedicatedActive ? SessionGateway.SenderNetId() : 0u };
                if (message is AnchorRequestMsg anchor &&
                    CoopBehaviour.Instance?.Dedicated?.TryCaptureDeferredAnchorRequest(packet.EnvelopeSenderNetId,
                        anchor.BoatIndex, out packet.AnchorRequestScope) != true) return true;
                _waiting.Add(indexed.LayoutBoat, indexed.LayoutGeneration, packet, coalesce);
                return true;
            }
            return false;
        }
        // Membership departure is terminal for that hand, even if the actor returns
        // to the same bubble before an uncommitted preview closes.
        internal void ForgetDeferredAnchorRequests(uint actor) =>
            _waiting.RemoveWhere(packet => packet.Message is AnchorRequestMsg && packet.EnvelopeSenderNetId == actor);

        private bool IsCurrentDeferredAnchorRequest(Packet packet) =>
            !(packet.Message is AnchorRequestMsg request) ||
            CoopBehaviour.Instance?.Dedicated?.IsCurrentDeferredAnchorRequest(packet.EnvelopeSenderNetId,
                request, packet.AnchorRequestScope) == true;

        private Func<ushort, bool> _isSuspended;
        private readonly List<Action> _readyEmbedded = new List<Action>();
        private readonly List<Packet> _readyWaiting = new List<Packet>();

        public void Tick(float dt)
        {
            TickOwnership(dt);
            if (!RefitWorldReady) return;
            DrainShipyardProjection();
            foreach(var hull in _hulls.Values)
            {
                PatchGuard.Run(()=>TrySettlePaidRefit(hull),e=>Report("paid refit settlement",e));
                PatchGuard.Run(()=>TrySettleDelegatedRefit(hull),e=>Report("delegated refit settlement",e));
            }
            if (_pendingRefitStates.Count > 0) DrainRefitStates();
            if (_refitWaiting.Count > 0)
            {
                var refits = _refitWaiting.ToArray(); _refitWaiting.Clear();
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                foreach (var packet in refits)
                {
                    if (packet.Peer == null || packet.Peer.ConnectionState != ConnectionState.Connected) continue;
                    var current = packet;
                    PatchGuard.Run(() =>
                    {
                        // The original server connection may have stopped owning this scene.
                        var coop = CoopBehaviour.Instance;
                        if (coop?.IsDedicatedPlaying != true || !coop.IsCurrentDedicatedDispatch(current.Peer)) return;
                        coop.Dedicated.Bubbles.RunWithEnvelopeSender(current.EnvelopeSenderNetId,
                            () => OnRefitRequest((RefitRequestMsg)current.Message, current.Peer));
                    }, e => Report("queued refit " + current.Type, e));
                }
            }
            foreach (var hull in _hulls.Values)
            {
                if (!hull.Editing && hull.Deferred != null) InstallDeferred(hull);
                if (hull.Editing && hull.PendingCommittedRopeRecapture && Time.frameCount >= hull.ReadyFrame)
                {
                    hull.PendingCommittedRopeRecapture = false;
                    TryRecaptureCommittedRopes(hull);
                }
                if (!Suspended(hull.Id)) Thaw(hull);
            }
            if (_embedded.Count == 0 && _waiting.Count == 0) return;
            var isSuspended = _isSuspended ?? (_isSuspended = Suspended);
            // Same origin as inside PollEvents: a replayed packet is remote state, never local input.
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                if (_embedded.Count > 0)
                {
                    _embedded.TakeReady(BoatGenerationBook.Session, isSuspended, _readyEmbedded);
                    for (int i = 0; i < _readyEmbedded.Count; i++) _readyEmbedded[i]();
                    _readyEmbedded.Clear();
                }
                if (_waiting.Count > 0)
                {
                    _waiting.TakeReady(BoatGenerationBook.Session, isSuspended, _readyWaiting);
                    for (int i = 0; i < _readyWaiting.Count; i++)
                    {
                        var packet = _readyWaiting[i];
                        if (packet.Peer != null && packet.Peer.ConnectionState == ConnectionState.Connected &&
                            IsCurrentDeferredAnchorRequest(packet))
                        {
                            if (SessionGateway.IsDedicatedPlaying && packet.EnvelopeSenderNetId != 0)
                                CoopBehaviour.Instance.Dedicated.Bubbles.RunWithEnvelopeSender(packet.EnvelopeSenderNetId, () => Dispatch?.Invoke(packet.Type, packet.Message, packet.Peer));
                            else
                                Dispatch?.Invoke(packet.Type, packet.Message, packet.Peer);
                        }
                    }
                    _readyWaiting.Clear();
                }
            }
        }
        public void Clear()
        {
            ClearOwnership();
            ClearShipyardOrder();
            _paidYardEditor = null;
            _shipyardProjection.Clear();
            if (_pierHull != null)
            {
                if (GameState.playing && !GameState.currentlyLoading && PierEditor != null)
                    PatchGuard.Run(() => PierEditor.DischargeShip(), e => Report("close preview", e));
                ReleasePier();
            }
            foreach (var hull in _hulls.Values) if (hull.Editing && hull.Boat != null && GameState.playing && !GameState.currentlyLoading)
                PatchGuard.Run(() => { ShipyardExpansionRig.Restore(hull.Custom,hull.Committed.ModRig); hull.Custom.LoadData(Data(hull.Committed)); }, e => Report("preview cleanup", e));
            foreach (var hull in _hulls.Values) Thaw(hull);
            _cargoEditorFrame = -1;
            _hulls.Clear(); _waiting.Clear(); _refitWaiting.Clear(); _pendingRefitStates.Clear();
            _embedded.Clear(); _refits.Clear(); _nextRefit = 0;
            ReadingActual = Confirming = false; _orderUpdateTarget = null; _orderUpdateDepth = 0; BoatGenerationBook.Session.Clear();
        }
        private static int _faultWarnings;
        internal static void Report(string stage, Exception error)
        { try { if (Plugin.Logger != null && Plugin.Logger.ShouldReport(ref _faultWarnings)) Plugin.Logger.LogWarning("[Shipyard] " + stage + ": " + error); } catch { } }
        internal static void ReleaseControls(ushort id)
        {
            var boat = BoatLocator.FindByIndex(id); if (boat == null) return;
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
            {
                foreach (string name in new[] { "clickedButton", "stickyClickedButton" })
                {
                    var button = ItemComponents.Read<GoPointerButton>(pointer, name);
                    if (button == null || !BoatLocator.IsAboard(button.transform, boat)) continue;
                    PatchGuard.Run(() => {
                        button.OnUnactivate(); button.OnUnactivate(pointer); button.Unclick(); button.UnStickyClick();
                        ItemComponents.Set(pointer, name, null);
                    }, e => Report("refit release boat=" + id, e));
                }
            }
        }
        // Called for every sail in the scene on every physics step: resolve the hull only while one is held.
        internal static bool PauseSail(Sail sail) => AnySuspended() && sail != null && sail.shipRigidbody != null && Suspended(ResolveHull(sail.shipRigidbody.transform));
        internal static bool AnySuspended()
        {
            if (Instance == null || Instance._hulls.Count == 0) return false;
            int frame = Time.frameCount;
            foreach (var hull in Instance._hulls.Values) if (hull.Editing || hull.Delegated!=null || frame < hull.ReadyFrame) return true;
            return false;
        }
    }
}
