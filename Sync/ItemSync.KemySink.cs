using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private const float KemySinkReachSquared = 7f * 7f;
        private const ModFeatures KemySinkFeature = ModFeatures.KemyFurnitureInteractions;
        private readonly KemySinkTransfer.FrameInputs _kemySinkInputs = new KemySinkTransfer.FrameInputs();

        internal void TryUseKemySink(ShipItemBottle sink, ShipItem held, KemySinkInput input)
        {
            if ((!IsHostSession && !IsClientSession) || sink == null || held == null || sink == held ||
                !LocalHand(held) || !_kemySinkInputs.Take(Time.frameCount, sink.GetInstanceID(), held.GetInstanceID())) return;
            if (CoopBehaviour.Instance?.WorldGameplayPaused == true)
            {
                KemySinkCompat.Notify("The world is paused. Try the sink after it resumes.");
                return;
            }
            if (!KemySinkCompat.Ready || (IsClientSession &&
                (((_net.HostModFeatures & KemyFurnitureProtocol.LocalFeature) & KemySinkFeature) == 0)))
            {
                KemySinkCompat.Notify(!KemySinkCompat.Ready
                    ? "This Kemy Furniture version does not support co-op sinks."
                    : "This host does not support co-op sinks.");
                return;
            }
            if (!_baselineReady || !_byItem.TryGetValue(sink, out var a) || !_byItem.TryGetValue(held, out var b) ||
                !IsCurrentItemEntry(a) || !IsCurrentItemEntry(b))
            {
                KemySinkCompat.Notify("Wait for the sink and held vessel to sync, then try again.");
                return;
            }

            uint aRevision, bRevision;
            if (IsHostSession)
            {
                var tick = _net.Clock.ServerTick;
                aRevision = BuildState(a, tick).Revision;
                bRevision = BuildState(b, tick).Revision;
            }
            else
            {
                if (!a.Gate.HasState || !b.Gate.HasState || a.Gate.Pending || b.Gate.Pending ||
                    b.HolderNetId != _net.MyNetId)
                {
                    KemySinkCompat.Notify("Wait for the sink and held vessel to sync, then try again.");
                    return;
                }
                aRevision = a.Gate.Version;
                bRevision = b.Gate.Version;
            }

            var intent = new KemySinkRequest((byte)input, a.InstanceId, a.PrefabIndex, aRevision,
                b.InstanceId, b.PrefabIndex, bRevision);
            if (!intent.WellFormed) return;
            if (++_nextRequest == 0) ++_nextRequest;
            var msg = new ItemOperationRequestMsg
            {
                OperationId = _nextRequest, WorldEffects = ItemOperationRequestMsg.KemySinkPair, Sink = intent,
            };
            if (IsHostSession)
            {
                msg.Actor = _net.MyNetId;
                ApplyKemySink(msg, null);
            }
            else
            {
                // Both hooks submit the same intent shape. The guest changes neither Unity item
                // until the ordinary absolute host operation result comes back.
                _net.SendMod(msg, KemySinkFeature, DeliveryMethod.ReliableOrdered);
            }
        }

        private void ApplyKemySink(ItemOperationRequestMsg msg, NetPeer peer)
        {
            if (!KemySinkCompat.Ready || !_baselineReady || !IsHostSession || _operationApplying ||
                msg.Actor == 0 || msg.OperationId == 0 || msg.WorldEffects != ItemOperationRequestMsg.KemySinkPair ||
                msg.Changes.Length != 0 || msg.Created.Length != 0 || msg.Consumed.Length != 0 ||
                msg.Damage.Length != 0 || msg.TotemAttraction != 0f || !msg.Sink.WellFormed ||
                (peer != null && (((_net.FeaturesOf(peer) & KemyFurnitureProtocol.LocalFeature) & KemySinkFeature) == 0 ||
                    Array.IndexOf(_net.ReadyClientIds(KemySinkFeature), msg.Actor) < 0))) return;

            if (_operationResults.TryGet(msg.Actor, msg.OperationId, out var retained))
            {
                if (peer != null && retained != null) peer.Send(retained, DeliveryMethod.ReliableOrdered);
                return;
            }
            // Do not let a packet from the same actor reuse a serial belonging to a normal operation
            // that is already admitted and waiting for streamed-in targets.
            ulong key = ((ulong)msg.Actor << 32) | msg.OperationId;
            if (_waitingOperations.ContainsKey(key)) return;
            if (!_operationResults.TryBegin(msg.Actor, msg.OperationId, null, out _)) return;
            // Do not queue an action issued during pause to run on resume; a replay of
            // an already completed action above can still return its original result.
            if (CoopBehaviour.Instance?.WorldGameplayPaused == true)
            {
                DeclineKemySink(msg, peer, "The world is paused. Try the sink after it resumes.");
                return;
            }

            var intent = msg.Sink;
            var sink = HostLookup(intent.SinkId, intent.SinkPrefab);
            var held = HostLookup(intent.HeldId, intent.HeldPrefab);
            var at = peer != null ? CoopBehaviour.Instance?.Players?.RemoteAvatarBody(msg.Actor)
                : held?.Item?.held?.transform;
            if (at == null || !IsCurrentItemEntry(sink) || !IsCurrentItemEntry(held) ||
                _tombstones.Contains(intent.SinkId) || _tombstones.Contains(intent.HeldId) ||
                !KemySinkCompat.IsSink(sink.Item, sink.PrefabIndex) ||
                KemySinkCompat.IsSink(held.Item, held.PrefabIndex) ||
                !KemySinkTransfer.EligibleRevisions(intent.SinkRevision, intent.HeldRevision, sink.Revision, held.Revision) ||
                !UsableKemyVessel(sink) || !UsableKemyVessel(held) || sink.HolderNetId != 0 ||
                sink.Item.held != null || (peer == null
                    ? msg.Actor != _net.MyNetId || !LocalHand(held.Item)
                    : held.HolderNetId != msg.Actor || HeldItemOf(msg.Actor) != held.Item) ||
                !((at.position - sink.Item.transform.position).sqrMagnitude <= KemySinkReachSquared))
            {
                DeclineKemySink(msg, peer, "The sink or held vessel changed. Move closer and try again.");
                return;
            }

            var sinkBottle = (ShipItemBottle)sink.Item;
            if (!ReadKemyBottle(sinkBottle, out var currentSink) ||
                !ReadKemyHeld(held.Item, out var currentHeld, out var vessel, out var kettleCook))
            {
                DeclineKemySink(msg, peer, "This vessel cannot use a co-op sink.");
                return;
            }
            if (!KemySinkTransfer.TryPlan(currentSink, currentHeld, vessel, (KemySinkInput)intent.Input, out var pair))
            {
                DeclineKemySink(msg, peer, "No liquid can be transferred between these vessels.");
                return;
            }

            // Stage both existing projections before touching either item. The only commit work is
            // host-owned scalar assignment; do not call Kemy, native FillWater or a local use hook.
            long tickNow = _net.Clock.ServerTick;
            var sinkState = BuildState(sink, tickNow);
            var heldState = BuildState(held, tickNow);
            sinkState.Amount = pair.Sink.Liquid;
            sinkState.Health = pair.Sink.Volume;
            if (vessel == KemySinkVessel.Bottle)
            {
                heldState.Amount = pair.Held.Liquid;
                heldState.Health = pair.Held.Volume;
            }
            else
            {
                heldState.Details.Water = pair.Held.Volume;
                if (kettleCook != null) heldState.Details.CookHeat = pair.Held.Heat;
            }

            StampKemySinkState(sink, sinkState, msg);
            StampKemySinkState(held, heldState, msg);
            var result = new ItemOperationResultMsg
            {
                Actor = msg.Actor, OperationId = msg.OperationId, WorldTick = tickNow,
                Changed = new[] { sinkState, heldState },
            };
            // Materialise the exact receipt before any Unity field changes.
            byte[] receipt = EncodeKemySinkResult(result);
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                if (vessel == KemySinkVessel.Bottle)
                {
                    held.Item.amount = pair.Held.Liquid;
                    held.Item.health = pair.Held.Volume;
                }
                else if (held.Item is ShipItemKettle kettle)
                {
                    KemySinkCompat.SetHeat(kettleCook, pair.Held.Heat);
                    kettle.currentWater = pair.Held.Volume;
                }
                else ((ShipItemSoup)held.Item).currentWater = pair.Held.Volume;
                sinkBottle.amount = pair.Sink.Liquid;
                sinkBottle.health = pair.Sink.Volume;
            }
            CommitKemySinkState(sink, sinkState);
            CommitKemySinkState(held, heldState);
            _operationResults.Replace(result.Actor, result.OperationId, receipt);
            // Uses the legacy result codec even for a negotiated request. Old clients may
            // observe their usual item states; they need not decode new messages or acknowledge.
            _net.Broadcast(result, DeliveryMethod.ReliableOrdered);
            RefreshKemySinkVisual(sink.Item);
            RefreshKemySinkVisual(held.Item);
        }

        private bool UsableKemyVessel(ItemEntry entry) => entry.Item.gameObject.activeInHierarchy &&
            !_hiddenVisuals.ContainsKey(entry.Item) && entry.InventorySlot < 0 &&
            CrateIdOf(entry.Item) == 0 && CargoPortOf(entry.Item) < 0;

        private static bool ReadKemyBottle(ShipItemBottle bottle, out KemySinkTransfer.Contents contents)
        {
            contents = default(KemySinkTransfer.Contents);
            float kind = bottle.amount;
            if (!(kind >= 0f && kind <= 13f) || kind != (int)kind) return false;
            contents = new KemySinkTransfer.Contents(bottle.health, bottle.GetCapacity(), (int)kind);
            return true;
        }

        private static bool ReadKemyHeld(ShipItem item, out KemySinkTransfer.Contents contents,
            out KemySinkVessel vessel, out CookableFood cook)
        {
            contents = default(KemySinkTransfer.Contents);
            vessel = KemySinkVessel.Bottle;
            cook = null;
            if (item is ShipItemBottle bottle) return ReadKemyBottle(bottle, out contents);
            if (item is ShipItemKettle kettle)
            {
                cook = kettle.GetComponent<CookableFood>();
                if (cook == null || cook.GetType() != typeof(CookableFoodKettle)) return false;
                vessel = KemySinkVessel.Kettle;
                contents = new KemySinkTransfer.Contents(kettle.currentWater, kettle.GetCapacity(),
                    KemySinkTransfer.Water, cook.GetCurrentHeat());
                return true;
            }
            if (item is ShipItemSoup soup && !BetterStovesCompat.IsInstalled && !VittlesCompat.Ready)
            {
                vessel = KemySinkVessel.Soup;
                contents = new KemySinkTransfer.Contents(soup.currentWater, soup.GetCapacity(), KemySinkTransfer.Water);
                return true;
            }
            return false;
        }

        private static void StampKemySinkState(ItemEntry entry, ItemStateMsg state, ItemOperationRequestMsg msg)
        {
            state.Revision = entry.Revision == uint.MaxValue ? 1u : entry.Revision + 1u;
            state.Requester = msg.Actor;
            state.RequestId = msg.OperationId;
        }

        private void CommitKemySinkState(ItemEntry entry, ItemStateMsg state)
        {
            entry.Revision = state.Revision;
            entry.AckRequester = state.Requester;
            entry.AckRequest = state.RequestId;
            entry.LastSemantic = state;
            // Host owns both liquid changes, including on the requester's still-held item.
            RecordContentEpoch(entry, state, _net.MyNetId);
        }

        private static byte[] EncodeKemySinkResult(ItemOperationResultMsg result) => Protocol.Write(result).CopyData();

        private void DeclineKemySink(ItemOperationRequestMsg request, NetPeer peer, string detail)
        {
            var result = new ItemOperationResultMsg
            {
                Actor = request.Actor, OperationId = request.OperationId, Status = ItemOperationBody.MissingTarget,
            };
            byte[] receipt = EncodeKemySinkResult(result);
            _operationResults.Replace(result.Actor, result.OperationId, receipt);
            if (peer == null) KemySinkCompat.Notify(detail);
            else
            {
                peer.Send(receipt, DeliveryMethod.ReliableOrdered);
                NotifyKemySinkPeer(request.Actor, detail);
            }
        }

        // Classic 0.14.1 may already have predicted the native click. Use its own
        // normal failure/result codec to restore the known pair; do not pretend
        // these volumes were committed. Never reveal an unrelated held item.
        private void RefuseLegacyKemySink(ItemOperationRequestMsg request, NetPeer peer, ulong key, ItemEntry sink)
        {
            if (_waitingOperations.TryGetValue(key, out var waiting)) waiting.DiscardStagedItems();
            _waitingOperations.Remove(key);
            if (!_operationResults.TryBegin(request.Actor, request.OperationId, null, out _)) return;

            ItemEntry held = null;
            var currentHand = HeldItemOf(request.Actor);
            if ((currentHand is ShipItemBottle || currentHand is ShipItemKettle || currentHand is ShipItemSoup) &&
                _byItem.TryGetValue(currentHand, out var candidate) && candidate != sink && IsCurrentItemEntry(candidate) &&
                Array.Exists(request.Changes, change => change.Values.InstanceId == candidate.InstanceId &&
                    change.Values.PrefabIndex == candidate.PrefabIndex))
                held = candidate;
            var avatar = CoopBehaviour.Instance?.Players?.RemoteAvatarBody(request.Actor);
            if (!IsCurrentItemEntry(sink) || !UsableKemyVessel(sink) || sink.HolderNetId != 0 ||
                sink.Item.held != null || avatar == null ||
                !((avatar.position - sink.Item.transform.position).sqrMagnitude <= KemySinkReachSquared))
            {
                DeclineKemySink(request, peer, "Update Co-op to use this sink. Other interactions are unchanged.");
                return;
            }

            long tick = _net.Clock.ServerTick;
            var sinkState = BuildState(sink, tick);
            StampKemySinkState(sink, sinkState, request);
            ItemStateMsg heldState = null;
            if (held != null)
            {
                heldState = BuildState(held, tick);
                StampKemySinkState(held, heldState, request);
            }
            var result = new ItemOperationResultMsg
            {
                Actor = request.Actor, OperationId = request.OperationId, WorldTick = tick,
                Status = ItemOperationBody.MissingTarget,
                Changed = heldState == null ? new[] { sinkState } : new[] { sinkState, heldState },
            };
            byte[] receipt = EncodeKemySinkResult(result);
            CommitKemySinkState(sink, sinkState);
            if (heldState != null) CommitKemySinkState(held, heldState);
            _operationResults.Replace(result.Actor, result.OperationId, receipt);
            peer?.Send(receipt, DeliveryMethod.ReliableOrdered);
            NotifyKemySinkPeer(result.Actor, "Update Co-op to use this sink. Other interactions are unchanged.");
        }

        private void NotifyKemySinkPeer(uint actor, string detail) =>
            _net.SendToPlayer(actor, new GameplayNoticeMsg
            {
                Kind = GameplayNoticeKind.ActionUnavailable, ActorNetId = actor, Detail = detail,
            }, DeliveryMethod.ReliableOrdered);

        private static void RefreshKemySinkVisual(ShipItem item)
        {
            try { item.UpdateLookText(); item.itemRigidbodyC?.UpdateMass(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[KemySink] Refresh: " + e.Message); }
        }
    }
}
