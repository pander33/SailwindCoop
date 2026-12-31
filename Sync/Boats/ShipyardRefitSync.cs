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
            internal ItemStateGate.StagedRevision DeferredRevision;
            internal Shipyard Editor;
            internal bool Editing;
            internal int ReadyFrame;
            internal float[] CommittedRopeLengths;
            internal bool PendingCommittedRopeRecapture;
            internal Rigidbody SettlingClosedPreviewBody;
            internal readonly ItemStateGate Gate = new ItemStateGate();
            internal readonly List<KeyValuePair<Rigidbody, bool>> Frozen = new List<KeyValuePair<Rigidbody, bool>>();
        }
        private sealed class Packet { internal MsgType Type; internal INetMessage Message; internal NetPeer Peer; internal uint EnvelopeSenderNetId; }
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
        public Action<ushort> RebuildHull;
        public Action<MsgType, INetMessage, NetPeer> Dispatch;
        private bool Connected => SessionGateway.IsConnected();
        private bool RefitWorldReady => Connected && GameState.playing && !GameState.currentlyLoading;
        internal static bool Suspended(ushort id) => Instance != null && Instance._hulls.TryGetValue(id, out var hull) &&
            (hull.Editing || Time.frameCount < hull.ReadyFrame);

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
            if (_hulls.TryGetValue(id, out var hull) && hull.Boat == boat) return hull;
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
        private RefitStateMsg Capture(Hull hull)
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
            return new RefitStateMsg { BoatIndex = hull.Id, Generation = BoatGenerationBook.Session.Get(hull.Id),
                Parts = data.partActiveOptions?.ToArray() ?? Array.Empty<int>(),
                CustomColors = SavedColors?.GetValue(data) as int[] ?? Array.Empty<int>(),
                Sails = data.sails.Where((s, i) => installed[i]).Select(s => new NetSailConfiguration { Prefab = s.prefabIndex, Mast = s.mastIndex,
                    Height = s.installHeight, MinAngle = s.minAngle, MaxAngle = s.maxAngle, Health = s.health,
                    Color = s.sailColor, ScaleY = s.scaleY, ScaleZ = s.scaleZ }).ToArray(),
                HullDamage = damage != null ? damage.hullDamage : 0, WaterLevel = damage != null ? damage.waterLevel : 0,
                ModRig = ShipyardExpansionRig.Capture(hull.Custom) };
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
        internal bool SavedPreview(SaveableBoatCustomization target, out SaveBoatCustomizationData data)
        {
            data = null; if (!RefitWorldReady || ReadingActual || Confirming || target == null) return false;
            ushort id = ResolveHull(target.transform);
            if (!_hulls.TryGetValue(id, out var hull) || !hull.Editing || hull.Committed == null) return false;
            data = Data(hull.Committed); return true;
        }
        /// <summary>After <c>GetData</c> returned the committed configuration of a boat being edited
        /// (<see cref="SavedPreview"/>), SE's own <c>GetData</c> postfix has written the preview's sail
        /// data into its saved entry; put the committed entry back.</summary>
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
            if (hull == null || hull.Editing) return false;
            var body = atPier ? boat.GetComponent<Rigidbody>() : null;
            if (atPier && (_pierHull != null || body == null || hull.Boat == null || !hull.Boat.IsChildOf(boat.transform)))
                return false;
            var committed = Capture(hull);
            hull.Committed = committed;
            hull.CommittedRopeLengths = CaptureRopeLengths(hull.Boat);
            hull.PendingCommittedRopeRecapture = false;
            hull.Editor = editor;
            hull.Editing = true;
            try { RebuildHull?.Invoke(hull.Id); }
            catch
            {
                hull.Editing = false;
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
            if (TryTakeDeferred(hull, out var state, out var staged))
            {
                try
                {
                    ValidateConfiguration(hull, state);
                    ItemComponents.Set(editor, "originalData", Data(state));
                    SailCustomizationCompat.OnRemoteHullRebuild(hull.Id);
                    // Vanilla applies originalData in CancelOrder. A thrown cancel must
                    // not acknowledge this generation; Harmony only runs the postfix on success.
                    return () =>
                    {
                        if (staged.IsSuperseded(BoatGenerationBook.Session, hull.Id)) return;
                        ApplyRepair(hull, state);
                        Adopt(hull, state, staged);
                    };
                }
                catch (Exception fault) { Report("cancel refit boat=" + hull.Id, fault); }
            }
            if (BoatGenerationBook.Session.Compare(hull.Id, hull.Committed.Generation) != GenerationOrder.Past)
                ItemComponents.Set(editor, "originalData", Data(hull.Committed));
            return null;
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
        internal void CommitLocal(Shipyard editor, bool repair, bool clean, bool fault, List<int> cleanedSurfaces)
        {
            if (!RefitWorldReady || InteractionContext.Suppressed || editor == null || editor.GetCurrentBoat() == null) return;
            var hull = Bind(ResolveHull(editor.GetCurrentBoat().transform)); if (hull == null) return;
            var result = Capture(hull); result.Repair = repair; result.Clean = clean;
            if (fault) result.Outcome = RefitOutcome.PartialFault;
            if (SessionGateway.IsBubbleLeader())
            {
                var previousCommitted = hull.Committed;
                result.Generation = BoatGenerationBook.Session.Next(hull.Id); hull.Committed = result;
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
        private static void ValidateConfiguration(Hull hull, RefitBody message)
        {
            var refs = hull.Custom.GetComponent<BoatRefs>();
            var parts = hull.Custom.GetComponent<BoatCustomParts>();
            if (refs == null || refs.masts == null) throw new InvalidOperationException("missing boat references");
            if (message.Parts.Length > (parts != null ? parts.availableParts.Count : 0))
                throw new InvalidOperationException("missing boat parts");
            for (int i = 0; i < message.Parts.Length; i++)
            {
                var part = parts.availableParts[i];
                if (part == null) continue; // vanilla leaves unused slots empty
                int option = message.Parts[i];
                if (option < 0 || option >= part.partOptions.Count || part.partOptions[option] == null)
                    throw new IndexOutOfRangeException("missing boat part=" + i + " option=" + option);
            }
            foreach (var sail in message.Sails)
            {
                if (sail.Mast < 0 || sail.Mast >= refs.masts.Length || refs.masts[sail.Mast] == null ||
                    sail.Prefab < 0 || sail.Prefab >= PrefabsDirectory.instance.sails.Length || PrefabsDirectory.instance.sails[sail.Prefab] == null)
                    throw new IndexOutOfRangeException("missing sail prefab/mast=" + sail.Prefab + "/" + sail.Mast);
            }
            if (message.CustomColors.Length != 0 && BoatColorsType != null && LoadBoatColors == null &&
                hull.Custom.GetComponent(BoatColorsType) != null)
                throw new MissingMethodException("BoatCustomColors.LoadColors");
        }

        private void ReplaceConfiguration(Hull hull, RefitBody message, RefitStateMsg previous)
        {
            ValidateConfiguration(hull, message);
            SailCustomizationCompat.OnRemoteHullRebuild(hull.Id);
            RebuildHull?.Invoke(hull.Id);
            try { ApplyConfiguration(hull, message); }
            catch (Exception fault)
            {
                // A native call can still fail after detachment. Try the original layout
                // exactly once; a rollback error must not enqueue another destructive retry.
                try { ValidateConfiguration(hull, previous); ApplyConfiguration(hull, previous); }
                catch (Exception rollback) { throw new AggregateException(fault, rollback); }
                throw;
            }
        }

        private void ApplyConfiguration(Hull hull, RefitBody message)
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var refs = hull.Custom.GetComponent<BoatRefs>();
                var parts = hull.Custom.GetComponent<BoatCustomParts>();
                // Detach old objects synchronously: Unity Destroy completes only at end of frame.
                foreach (var mast in refs.masts) if (mast != null && mast.sails != null)
                    foreach (var old in mast.sails.ToArray()) if (old != null) { old.SetActive(false); mast.DetachSailFromMast(old); }
                if (parts != null) for (int i = 0; i < message.Parts.Length && i < parts.availableParts.Count; i++)
                {
                    var part = parts.availableParts[i]; if (part == null) continue;
                    part.activeOption = message.Parts[i];
                }
                if (parts != null) parts.RefreshParts();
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
            if (message.Baseline) { SessionGateway.Send(hull.Committed, DeliveryMethod.ReliableOrdered); return; }
            // A suspended editor can outlive the server's reservation. Recheck
            // the actual hull and current scope before applying queued orders.
            if (CoopBehaviour.Instance?.Dedicated?.BlocksNativeFittingRefit(hull.Id, message.Generation, localPayment: false) == true)
            {
                SessionGateway.Send(new RefitStateMsg { BoatIndex = hull.Id, Requester = actor,
                    RequestId = message.RequestId, Outcome = RefitOutcome.PartialFault }, DeliveryMethod.ReliableOrdered);
                return;
            }
            if (Suspended(hull.Id)) { _refitWaiting.Add(new Packet { Type = message.Type, Message = message, Peer = peer, EnvelopeSenderNetId = actor }); return; }
            var result = new RefitStateMsg { BoatIndex = hull.Id, Requester = actor, RequestId = message.RequestId };
            if (!_refits.TryBegin(actor, message.RequestId, result, out var previous)) { SessionGateway.Send(previous, DeliveryMethod.ReliableOrdered); return; }
            result.Outcome = RefitOutcome.PartialFault;
            try
            {
                var current = Capture(hull);
                if (SameLayout(current, message)) ApplyInPlace(hull, current, message);
                else ReplaceConfiguration(hull, message, current);
                result.Repair = ApplyRepair(hull, message);
                ApplyCleaning(hull, message);
                result.Outcome = RefitOutcome.Applied;
            }
            catch (Exception error) { Report("host refit boat=" + hull.Id, error); }
            finally
            {
                try
                {
                    var actual = Capture(hull); actual.Repair = result.Repair; actual.Clean = message.Clean;
                    actual.Generation = BoatGenerationBook.Session.Next(hull.Id); actual.Requester = actor;
                    actual.RequestId = message.RequestId; actual.Outcome = result.Outcome; Copy(actual, result);
                    hull.Committed = result; SessionGateway.Send(result, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception error) { Report("refit result capture boat=" + hull.Id, error); result.Generation = 0; SessionGateway.Send(result, DeliveryMethod.ReliableOrdered); }
                finally { ScheduleRebuild(hull); }
            }
        }
        public void OnRefitState(RefitStateMsg message, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(peer)) return;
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

        private bool TryApplyRefitState(RefitStateMsg message)
        {
            uint myNetId = SessionGateway.LocalNetId();
            if (message.Outcome == RefitOutcome.MissingObject || message.Generation == 0)
            {
                if (_hulls.TryGetValue(message.BoatIndex, out var previous)) previous.Gate.Cancel(message.Requester, message.RequestId, myNetId);
                Plugin.Logger.LogWarning("[Shipyard] host result boat=" + message.BoatIndex + " request=" + message.RequestId + " outcome=" + message.Outcome);
                return true;
            }
            if (BoatGenerationBook.Session.Compare(message.BoatIndex, message.Generation) == GenerationOrder.Past)
                return true;
            var hull = Bind(message.BoatIndex);
            if (hull == null) return false;
            DiscardSupersededRefit(hull);
            var staged = hull.Gate.StageRevision(message.Generation, message.Requester, message.RequestId, myNetId,
                hull.Deferred != null ? hull.DeferredRevision : (ItemStateGate.StagedRevision?)null);
            if (!staged.HasValue) return true;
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
                if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(pending.Peer))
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
            UpdateCommittedRopeLengthsAfterCommit(hull, previousCommitted, message, fault: false);
            hull.Gate.Commit(staged.State);
        }
        private void Install(Hull hull, RefitStateMsg message, ItemStateGate.StagedRevision staged)
        {
            var current = Capture(hull);
            if (SameLayout(current, message))
            {
                bool changedGeneration = BoatGenerationBook.Session.Get(hull.Id) != message.Generation;
                ApplyInPlace(hull, current, message);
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
                _waiting.Add(indexed.LayoutBoat, indexed.LayoutGeneration, new Packet { Type = type, Message = message, Peer = peer, EnvelopeSenderNetId = SessionGateway.IsDedicatedActive ? SessionGateway.SenderNetId() : 0u }, coalesce);
                return true;
            }
            return false;
        }
        private Func<ushort, bool> _isSuspended;
        private readonly List<Action> _readyEmbedded = new List<Action>();
        private readonly List<Packet> _readyWaiting = new List<Packet>();

        public void Tick(float dt)
        {
            TickOwnership(dt);
            if (!RefitWorldReady) return;
            DrainShipyardProjection();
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
                        if (packet.Peer != null && packet.Peer.ConnectionState == ConnectionState.Connected)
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
                PatchGuard.Run(() => { hull.Custom.LoadData(Data(hull.Committed)); }, e => Report("preview cleanup", e));
            foreach (var hull in _hulls.Values) Thaw(hull);
            _hulls.Clear(); _waiting.Clear(); _refitWaiting.Clear(); _pendingRefitStates.Clear();
            _embedded.Clear(); _refits.Clear(); _nextRefit = 0;
            ReadingActual = Confirming = false; BoatGenerationBook.Session.Clear();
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
            foreach (var hull in Instance._hulls.Values) if (hull.Editing || frame < hull.ReadyFrame) return true;
            return false;
        }
    }
}
