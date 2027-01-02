using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal readonly struct AcceptedRequestActorItemKey : IEquatable<AcceptedRequestActorItemKey>
    {
        internal readonly uint Actor;
        internal readonly int InstanceId;

        internal AcceptedRequestActorItemKey(uint actor, int instanceId)
        {
            Actor = actor;
            InstanceId = instanceId;
        }

        public bool Equals(AcceptedRequestActorItemKey other) =>
            Actor == other.Actor && InstanceId == other.InstanceId;

        public override bool Equals(object obj) => obj is AcceptedRequestActorItemKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked { return ((int)Actor * 397) ^ InstanceId; }
        }
    }

    internal readonly struct AcceptedRequestRouteKey : IEquatable<AcceptedRequestRouteKey>
    {
        internal readonly ulong World;
        internal readonly uint Bubble;
        internal readonly uint Epoch;
        internal readonly uint Leader;

        internal AcceptedRequestRouteKey(ulong world, uint bubble, uint epoch, uint leader)
        {
            World = world;
            Bubble = bubble;
            Epoch = epoch;
            Leader = leader;
        }

        internal bool IsValid => World != 0 && Bubble != 0 && Epoch != 0 && Leader != 0;

        public bool Equals(AcceptedRequestRouteKey other) =>
            World == other.World && Bubble == other.Bubble && Epoch == other.Epoch && Leader == other.Leader;

        public override bool Equals(object obj) => obj is AcceptedRequestRouteKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = World.GetHashCode();
                h = (h * 397) ^ (int)Bubble;
                h = (h * 397) ^ (int)Epoch;
                h = (h * 397) ^ (int)Leader;
                return h;
            }
        }
    }

    internal enum AcceptedRequestPrepAction : byte
    {
        ExecuteNow = 0,
        DeferBeforeApply = 1,
        RefuseConfirmedState = 2,
        DropWithoutReply = 3,
    }

    internal readonly struct AcceptedRequestPrepInput
    {
        internal readonly bool RequiresReply;
        internal readonly bool HasValidLeaderRoute;
        internal readonly bool HasExistingDeferredOrder;
        internal readonly bool PreservePendingRelease;
        internal readonly bool BlocksPendingPublication;
        internal readonly bool NeedsBoatDropScope;
        internal readonly bool HasValidBoatDropScope;
        internal readonly bool BoatDropObstacleTransient;
        internal readonly bool CanBuildConfirmedState;

        internal AcceptedRequestPrepInput(
            bool requiresReply,
            bool hasValidLeaderRoute,
            bool hasExistingDeferredOrder,
            bool preservePendingRelease,
            bool blocksPendingPublication,
            bool needsBoatDropScope,
            bool hasValidBoatDropScope,
            bool boatDropObstacleTransient,
            bool canBuildConfirmedState)
        {
            RequiresReply = requiresReply;
            HasValidLeaderRoute = hasValidLeaderRoute;
            HasExistingDeferredOrder = hasExistingDeferredOrder;
            PreservePendingRelease = preservePendingRelease;
            BlocksPendingPublication = blocksPendingPublication;
            NeedsBoatDropScope = needsBoatDropScope;
            HasValidBoatDropScope = hasValidBoatDropScope;
            BoatDropObstacleTransient = boatDropObstacleTransient;
            CanBuildConfirmedState = canBuildConfirmedState;
        }
    }

    internal readonly struct AcceptedRequestAckSnapshot
    {
        internal readonly uint PreviousRequester;
        internal readonly uint PreviousRequest;
        internal readonly bool PreviousWasActive;
        internal readonly uint NextRequester;
        internal readonly uint NextRequest;
        internal readonly bool HasNextCorrelation;

        internal AcceptedRequestAckSnapshot(
            uint previousRequester,
            uint previousRequest,
            bool previousWasActive,
            uint nextRequester,
            uint nextRequest,
            bool hasNextCorrelation)
        {
            PreviousRequester = previousRequester;
            PreviousRequest = previousRequest;
            PreviousWasActive = previousWasActive;
            NextRequester = nextRequester;
            NextRequest = nextRequest;
            HasNextCorrelation = hasNextCorrelation;
        }
    }

    internal static class AcceptedRequestAckPolicy
    {
        internal const int MaxTotalDeferred = 128;
        internal const int MaxPerActorItemDeferred = 8;
        internal const float DeferredLifetimeSeconds = 4.0f;

        internal static bool RequiresReply(ItemAction action) =>
            action != ItemAction.Pose &&
            action != ItemAction.AltHeld &&
            action != ItemAction.Cargo &&
            action != ItemAction.Crate &&
            action != ItemAction.Consume;

        internal static AcceptedRequestPrepAction DecidePreparation(in AcceptedRequestPrepInput input)
        {
            if (!input.RequiresReply)
                return AcceptedRequestPrepAction.ExecuteNow;
            if (!input.HasValidLeaderRoute)
                return AcceptedRequestPrepAction.DropWithoutReply;
            if (input.HasExistingDeferredOrder)
                return AcceptedRequestPrepAction.DeferBeforeApply;
            if (input.PreservePendingRelease && input.BlocksPendingPublication)
                return AcceptedRequestPrepAction.DeferBeforeApply;
            if (input.NeedsBoatDropScope && !input.HasValidBoatDropScope)
            {
                if (input.BoatDropObstacleTransient)
                    return AcceptedRequestPrepAction.DeferBeforeApply;
                return input.CanBuildConfirmedState
                    ? AcceptedRequestPrepAction.RefuseConfirmedState
                    : AcceptedRequestPrepAction.DropWithoutReply;
            }
            return AcceptedRequestPrepAction.ExecuteNow;
        }

        internal static bool ShouldAdvanceCorrelation(
            uint currentRequester,
            uint currentRequest,
            uint nextRequester,
            uint nextRequest)
        {
            if (nextRequester == 0 || nextRequest == 0) return false;
            return currentRequester != nextRequester ||
                   unchecked((int)(nextRequest - currentRequest)) >= 0;
        }

        internal static void StageCorrelation(
            ref uint currentRequester,
            ref uint currentRequest,
            bool currentWasActive,
            uint actor,
            uint requestId,
            bool allowCorrelation,
            out AcceptedRequestAckSnapshot snapshot)
        {
            bool hasNext = allowCorrelation && actor != 0 && requestId != 0;
            snapshot = new AcceptedRequestAckSnapshot(
                currentRequester,
                currentRequest,
                currentWasActive,
                actor,
                requestId,
                hasNext);
            if (hasNext && ShouldAdvanceCorrelation(currentRequester, currentRequest, actor, requestId))
            {
                currentRequester = actor;
                currentRequest = requestId;
            }
        }

        internal static void RestoreCorrelation(
            ref uint currentRequester,
            ref uint currentRequest,
            ref bool currentWasActive,
            in AcceptedRequestAckSnapshot snapshot)
        {
            currentRequester = snapshot.PreviousRequester;
            currentRequest = snapshot.PreviousRequest;
            currentWasActive = snapshot.PreviousWasActive;
        }

        internal static void ApplyReplyCorrelation(ItemStateMsg state, in AcceptedRequestAckSnapshot snapshot)
        {
            if (state == null || !snapshot.HasNextCorrelation) return;
            state.Requester = snapshot.NextRequester;
            state.RequestId = snapshot.NextRequest;
        }

        internal static ItemDetails CloneDetails(ItemDetails src)
        {
            if (src == null) return new ItemDetails();
            return new ItemDetails
            {
                HasFood = src.HasFood,
                Dried = src.Dried,
                Smoked = src.Smoked,
                Salted = src.Salted,
                Spoiled = src.Spoiled,
                InWater = src.InWater,
                HasCookable = src.HasCookable,
                CookHeat = src.CookHeat,
                CookStoveId = src.CookStoveId,
                CookSlot = src.CookSlot,
                RecipeKind = src.RecipeKind,
                Water = src.Water,
                Energy = src.Energy,
                UncookedEnergy = src.UncookedEnergy,
                Vitamins = src.Vitamins,
                Protein = src.Protein,
                SoupSpoiled = src.SoupSpoiled,
                SoupSalted = src.SoupSalted,
                TeaAmount = src.TeaAmount,
                CookedTeaAmount = src.CookedTeaAmount,
                TeaType = src.TeaType,
                HasStove = src.HasStove,
                StoveHeat = src.StoveHeat,
                HasFuel = src.HasFuel,
                FuelLit = src.FuelLit,
                FuelInserted = src.FuelInserted,
                FuelStoveId = src.FuelStoveId,
                HasPipe = src.HasPipe,
                PipeHeat = src.PipeHeat,
                HasClock = src.HasClock,
                ClockOpen = src.ClockOpen,
                HasQuadrant = src.HasQuadrant,
                QuadrantInspect = src.QuadrantInspect,
                HasScroll = src.HasScroll,
                ScrollOpen = src.ScrollOpen,
                ScrollPage = src.ScrollPage,
                HasTotem = src.HasTotem,
                TotemSpent = src.TotemSpent,
                HasSpyglass = src.HasSpyglass,
                SpyglassLowered = src.SpyglassLowered,
                SpyglassZoom = src.SpyglassZoom,
                HasMug = src.HasMug,
                MugHeat = src.MugHeat,
                Hammock = src.Hammock,
                Vittles = src.Vittles != null && src.Vittles.Length > 0 ? (byte[])src.Vittles.Clone() : null,
                OvenDoor = src.OvenDoor,
            };
        }

        internal static ItemRequestMsg CloneRequest(ItemRequestMsg src)
        {
            if (src == null) return null;
            return new ItemRequestMsg
            {
                IsInteraction = src.IsInteraction,
                Action = src.Action,
                Index = src.Index,
                InstanceId = src.InstanceId,
                PrefabIndex = src.PrefabIndex,
                Tick = src.Tick,
                Frame = src.Frame,
                BoatIndex = src.BoatIndex,
                Pos = src.Pos,
                Rot = src.Rot,
                Vel = src.Vel,
                Amount = src.Amount,
                Health = src.Health,
                Sold = src.Sold,
                Nailed = src.Nailed,
                CrateId = src.CrateId,
                CargoPort = src.CargoPort,
                CargoIndex = src.CargoIndex,
                InventorySlot = src.InventorySlot,
                Attached = src.Attached,
                RequestId = src.RequestId,
                KnownRevision = src.KnownRevision,
                LightOn = src.LightOn,
                Details = CloneDetails(src.Details),
                Extras = src.Extras != null && src.Extras.Length > 0 ? (float[])src.Extras.Clone() : Array.Empty<float>(),
                WalletTrade = src.WalletTrade,
            };
        }

        internal static ItemStateMsg CloneStateForRefusal(ItemStateMsg src)
        {
            if (src == null) return null;
            return new ItemStateMsg
            {
                Index = src.Index,
                InstanceId = src.InstanceId,
                PrefabIndex = src.PrefabIndex,
                Tick = src.Tick,
                PoseTick = src.PoseTick,
                Frame = src.Frame,
                BoatIndex = src.BoatIndex,
                Pos = src.Pos,
                Rot = src.Rot,
                Vel = src.Vel,
                HolderNetId = src.HolderNetId,
                Amount = src.Amount,
                Health = src.Health,
                Sold = src.Sold,
                Nailed = src.Nailed,
                CrateId = src.CrateId,
                CargoPort = src.CargoPort,
                InventorySlot = src.InventorySlot,
                Attached = src.Attached,
                Revision = src.Revision,
                Requester = src.Requester,
                RequestId = src.RequestId,
                LightOn = src.LightOn,
                Details = CloneDetails(src.Details),
                Extras = src.Extras != null && src.Extras.Length > 0 ? (float[])src.Extras.Clone() : Array.Empty<float>(),
            };
        }
    }

    internal enum DeferredAcceptedRequestKind : byte
    {
        BeforeApply = 0,
        AppliedReply = 1,
    }

    internal enum DeferredAcceptedEnqueueResult : byte
    {
        Enqueued = 0,
        Duplicate = 1,
        Overflow = 2,
    }

    // Local, transient proof of the placement to which the delayed response belongs.
    // A changed revision, actor correlation or support observation supersedes it.
    internal readonly struct DeferredReplyStamp : IEquatable<DeferredReplyStamp>
    {
        internal readonly uint Revision, Requester, Request, Holder;
        internal readonly ulong Placement;
        internal readonly object Support;
        internal readonly int Crate, Cargo, Slot;
        internal readonly bool Attached, Nailed;
        internal DeferredReplyStamp(uint revision, uint requester, uint request, uint holder, ulong placement,
            object support, int crate, int cargo, int slot, bool attached, bool nailed)
        {
            Revision = revision; Requester = requester; Request = request; Holder = holder; Placement = placement;
            Support = support; Crate = crate; Cargo = cargo; Slot = slot; Attached = attached; Nailed = nailed;
        }
        public bool Equals(DeferredReplyStamp other) => Revision == other.Revision && Requester == other.Requester &&
            Request == other.Request && Holder == other.Holder && Placement == other.Placement && ReferenceEquals(Support, other.Support) &&
            Crate == other.Crate && Cargo == other.Cargo && Slot == other.Slot && Attached == other.Attached && Nailed == other.Nailed;
    }
    internal sealed class DeferredAcceptedRequest<TEntry, TItem, TPeer>
        where TEntry : class
        where TItem : class
        where TPeer : class
    {
        internal readonly DeferredAcceptedRequestKind Kind;
        internal readonly uint Actor;
        internal readonly int InstanceId;
        internal readonly int PrefabIndex;
        internal readonly uint RequestId;
        internal readonly ItemAction Action;
        internal readonly bool ReplayOrdered;
        internal readonly AcceptedRequestRouteKey Route;
        internal readonly TEntry Entry;
        internal readonly TItem Item;
        internal readonly TPeer Peer;
        internal readonly ItemRequestMsg Message;
        internal readonly long PoseTick;
        internal readonly CoordFrame DropFrame;
        internal readonly ushort DropBoatIndex;
        internal readonly Vector3 DropVel;
        internal readonly bool AttachedDrop;
        internal readonly bool MemberReleased;
        internal readonly float Deadline;
        internal readonly DeferredReplyStamp ReplyStamp;

        internal DeferredAcceptedRequest(
            DeferredAcceptedRequestKind kind,
            uint actor,
            int instanceId,
            int prefabIndex,
            uint requestId,
            ItemAction action,
            bool replayOrdered,
            AcceptedRequestRouteKey route,
            TEntry entry,
            TItem item,
            TPeer peer,
            ItemRequestMsg message,
            long poseTick,
            CoordFrame dropFrame,
            ushort dropBoatIndex,
            Vector3 dropVel,
            bool attachedDrop,
            bool memberReleased,
            float deadline, DeferredReplyStamp replyStamp = default)
        {
            Kind = kind;
            Actor = actor;
            InstanceId = instanceId;
            PrefabIndex = prefabIndex;
            RequestId = requestId;
            Action = action;
            ReplayOrdered = replayOrdered;
            Route = route;
            Entry = entry;
            Item = item;
            Peer = peer;
            Message = message;
            PoseTick = poseTick;
            DropFrame = dropFrame;
            DropBoatIndex = dropBoatIndex;
            DropVel = dropVel;
            AttachedDrop = attachedDrop;
            MemberReleased = memberReleased;
            Deadline = deadline;
            ReplyStamp = replyStamp;
        }
    }

    internal sealed class DeferredAcceptedRequestQueue<TEntry, TItem, TPeer>
        where TEntry : class
        where TItem : class
        where TPeer : class
    {
        private readonly List<DeferredAcceptedRequest<TEntry, TItem, TPeer>> _items =
            new List<DeferredAcceptedRequest<TEntry, TItem, TPeer>>();
        private readonly int _maxTotal;
        private readonly int _maxPerActorItem;

        internal DeferredAcceptedRequestQueue(
            int maxTotal = AcceptedRequestAckPolicy.MaxTotalDeferred,
            int maxPerActorItem = AcceptedRequestAckPolicy.MaxPerActorItemDeferred)
        {
            _maxTotal = maxTotal;
            _maxPerActorItem = maxPerActorItem;
        }

        internal int Count => _items.Count;

        internal void Clear() => _items.Clear();

        internal bool HasPendingFor(uint actor, int instanceId)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                if (item.Actor == actor && item.InstanceId == instanceId) return true;
            }
            return false;
        }

        internal bool HasPendingForItem(int instanceId)
        {
            for (int i = 0; i < _items.Count; i++)
                if (_items[i].InstanceId == instanceId) return true;
            return false;
        }

        internal DeferredAcceptedEnqueueResult TryEnqueueBeforeApply(
            uint actor,
            int instanceId,
            int prefabIndex,
            ItemRequestMsg request,
            bool replayOrdered,
            AcceptedRequestRouteKey route,
            TEntry entry,
            TItem item,
            TPeer peer,
            float now)
        {
            if (request == null || actor == 0 || instanceId <= 0 || !route.IsValid)
                return DeferredAcceptedEnqueueResult.Overflow;

            int sameActorItemCount = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                var existing = _items[i];
                if (existing.Actor != actor || existing.InstanceId != instanceId) continue;
                sameActorItemCount++;
                if (request.RequestId != 0 && existing.RequestId == request.RequestId)
                    return DeferredAcceptedEnqueueResult.Duplicate;
                if (request.RequestId == 0 && existing.RequestId == 0 &&
                    existing.Kind == DeferredAcceptedRequestKind.BeforeApply &&
                    existing.Action == request.Action)
                    return DeferredAcceptedEnqueueResult.Duplicate;
            }
            if (_items.Count >= _maxTotal || sameActorItemCount >= _maxPerActorItem)
                return DeferredAcceptedEnqueueResult.Overflow;

            var cloned = AcceptedRequestAckPolicy.CloneRequest(request);
            _items.Add(new DeferredAcceptedRequest<TEntry, TItem, TPeer>(
                DeferredAcceptedRequestKind.BeforeApply,
                actor,
                instanceId,
                prefabIndex,
                cloned.RequestId,
                cloned.Action,
                replayOrdered,
                route,
                entry,
                item,
                peer,
                cloned,
                cloned.Tick,
                cloned.Frame,
                cloned.BoatIndex,
                cloned.Vel,
                cloned.Attached,
                memberReleased: false,
                deadline: now + AcceptedRequestAckPolicy.DeferredLifetimeSeconds));
            return DeferredAcceptedEnqueueResult.Enqueued;
        }

        internal DeferredAcceptedEnqueueResult TryEnqueueAppliedReply(
            uint actor,
            int instanceId,
            int prefabIndex,
            uint requestId,
            ItemAction action,
            AcceptedRequestRouteKey route,
            TEntry entry,
            TItem item,
            long poseTick,
            CoordFrame dropFrame,
            ushort dropBoatIndex,
            Vector3 dropVel,
            bool attachedDrop,
            bool memberReleased,
            float now,
            bool atHead, DeferredReplyStamp replyStamp)
        {
            if (actor == 0 || instanceId <= 0 || requestId == 0 || !route.IsValid)
                return DeferredAcceptedEnqueueResult.Overflow;

            int sameActorItemCount = 0;
            int firstSameIndex = -1;
            for (int i = 0; i < _items.Count; i++)
            {
                var existing = _items[i];
                if (existing.Actor != actor || existing.InstanceId != instanceId) continue;
                if (firstSameIndex < 0) firstSameIndex = i;
                sameActorItemCount++;
                if (existing.RequestId == requestId)
                    return DeferredAcceptedEnqueueResult.Duplicate;
            }
            if (_items.Count >= _maxTotal || sameActorItemCount >= _maxPerActorItem)
                return DeferredAcceptedEnqueueResult.Overflow;

            var deferred = new DeferredAcceptedRequest<TEntry, TItem, TPeer>(
                DeferredAcceptedRequestKind.AppliedReply,
                actor,
                instanceId,
                prefabIndex,
                requestId,
                action,
                replayOrdered: true,
                route,
                entry,
                item,
                peer: null,
                message: null,
                poseTick: poseTick,
                dropFrame: dropFrame,
                dropBoatIndex: dropBoatIndex,
                dropVel: dropVel,
                attachedDrop: attachedDrop,
                memberReleased: memberReleased,
                deadline: now + AcceptedRequestAckPolicy.DeferredLifetimeSeconds, replyStamp: replyStamp);

            if (atHead && firstSameIndex >= 0)
                _items.Insert(firstSameIndex, deferred);
            else
                _items.Add(deferred);
            return DeferredAcceptedEnqueueResult.Enqueued;
        }

        internal void RemoveForItem(int instanceId)
        {
            for (int i = _items.Count - 1; i >= 0; i--)
                if (_items[i].InstanceId == instanceId) _items.RemoveAt(i);
        }

        internal void RemoveForActor(uint actor)
        {
            for (int i = _items.Count - 1; i >= 0; i--)
                if (_items[i].Actor == actor) _items.RemoveAt(i);
        }

        internal void RemoveMismatchedRoutes(AcceptedRequestRouteKey currentRoute)
        {
            if (!currentRoute.IsValid)
            {
                _items.Clear();
                return;
            }
            for (int i = _items.Count - 1; i >= 0; i--)
                if (!_items[i].Route.Equals(currentRoute)) _items.RemoveAt(i);
        }

        internal bool TryDequeueHeadForDrain(
            HashSet<AcceptedRequestActorItemKey> blockedKeys,
            out DeferredAcceptedRequest<TEntry, TItem, TPeer> head)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                var candidate = _items[i];
                var key = new AcceptedRequestActorItemKey(candidate.Actor, candidate.InstanceId);
                if (blockedKeys.Contains(key)) continue;
                _items.RemoveAt(i);
                head = candidate;
                return true;
            }
            head = null;
            return false;
        }

        internal void RequeueAtHead(DeferredAcceptedRequest<TEntry, TItem, TPeer> head)
        {
            if (head == null) return;
            for (int i = 0; i < _items.Count; i++)
            {
                var existing = _items[i];
                if (existing.Actor == head.Actor && existing.InstanceId == head.InstanceId)
                {
                    _items.Insert(i, head);
                    return;
                }
            }
            _items.Add(head);
        }
    }
}
