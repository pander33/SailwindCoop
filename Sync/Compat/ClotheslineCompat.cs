using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ClotheslineCompat
    {
        internal const string Guid = "com.dizzy.sailwind.clothesline";
        private static Type _lineType, _hungType, _lineListType;
        private static FieldInfo _all, _hookA, _hookB, _items, _item, _along, _side;
        private static FieldInfo _sendKind, _sendA, _sendB, _sendItem, _sendAlong, _sendSide;
        private static MethodInfo _findLine, _tie, _untie, _hang, _unhang, _spread, _replaceAll;
        private static byte[] _lastState;
        private static bool _lastWasEmpty;
        private static float _nextCapture;
        private static ClotheslineStateMsg _remoteTargetState;
        private static CoopLog.Repeat _faults;

        internal static bool Ready { get; private set; }
        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Active => Ready && SessionGateway.CanReceiveModState(Net);
        private static bool Host => SessionGateway.IsHostOrBubbleLeader(Net);
        private static bool Guest => SessionGateway.CanReceiveClientModState(Net) && !Host &&
            SessionGateway.HasRemoteModFeature(Net, ModFeatures.Clothesline);

        internal static void Install(Harmony harmony)
        {
            Ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var mod) || mod?.Instance == null) return;
            var assembly = mod.Instance.GetType().Assembly;
            var lines = assembly.GetType("Dizzy.Clothesline.Lines", throwOnError: true);
            var store = assembly.GetType("Dizzy.Clothesline.LineStore", throwOnError: true);
            var link = assembly.GetType("Dizzy.Clothesline.CoopLink", throwOnError: true);
            var message = assembly.GetType("Dizzy.Clothesline.CoopLink+Message", throwOnError: true);
            _lineType = assembly.GetType("Dizzy.Clothesline.LineRecord", throwOnError: true);
            _hungType = assembly.GetType("Dizzy.Clothesline.HungRecord", throwOnError: true);
            _lineListType = typeof(List<>).MakeGenericType(_lineType);
            _all = Field(store, "All");
            _hookA = Field(_lineType, "HookA"); _hookB = Field(_lineType, "HookB"); _items = Field(_lineType, "Items");
            _item = Field(_hungType, "ItemId"); _along = Field(_hungType, "S"); _side = Field(_hungType, "Side");
            _sendKind = Field(message, "Kind"); _sendA = Field(message, "HookA"); _sendB = Field(message, "HookB");
            _sendItem = Field(message, "Item"); _sendAlong = Field(message, "S"); _sendSide = Field(message, "Side");
            _findLine = Method(store, "Find", typeof(int), typeof(int));
            _tie = Method(lines, "RemoteTie", typeof(int), typeof(int));
            _untie = Method(lines, "RemoteUntie", typeof(int), typeof(int));
            _spread = Method(lines, "RemoteSpread", typeof(int), typeof(int));
            _hang = Method(lines, "RemoteHang", typeof(int), typeof(int), typeof(int), typeof(float), typeof(int));
            _unhang = Method(lines, "RemoteUnhang", typeof(int));
            _replaceAll = Method(lines, "ReplaceAll", _lineListType);
            var send = Method(link, "Send", message);
            var tieByPlayer = Method(lines, "FinishLine", typeof(ShipItem), typeof(ShipItem));
            var hangByPlayer = Method(lines, "HangByPlayer",
                assembly.GetType("Dizzy.Clothesline.ClotheslineLine", throwOnError: true),
                typeof(PickupableItem), typeof(Vector3));
            var applying = AccessTools.PropertyGetter(link, "Applying") ??
                throw new MissingMethodException(link.FullName, "get_Applying");

            harmony.Patch(tieByPlayer, prefix: Callback(nameof(BeforeTieByPlayer)));
            harmony.Patch(hangByPlayer, prefix: Callback(nameof(BeforeHangByPlayer)));
            harmony.Patch(send, postfix: Callback(nameof(AfterNativeSend)));
            harmony.Patch(applying, postfix: Callback(nameof(AfterApplying)));
            Ready = true;
        }

        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(ClotheslineCompat), name);

        private static FieldInfo Field(Type type, string name) => AccessTools.Field(type, name) ??
            throw new MissingFieldException(type.FullName, name);

        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, args, null) ??
            throw new MissingMethodException(type.FullName, name);

        internal static void Reset()
        {
            _lastState = null;
            _lastWasEmpty = false;
            _nextCapture = 0f;
            _remoteTargetState = null;
            _faults = default;
        }

        internal static void OnAuthorityChanged()
        {
            _lastState = null;
            _lastWasEmpty = false;
            _nextCapture = 0f;
            _remoteTargetState = null;
        }

        // Guest streaming can unload the hooks temporarily. The host decides whether a record was deleted.
        private static void AfterApplying(ref bool __result)
        {
            if (Ready && Guest) __result = true;
        }

        private static bool BeforeTieByPlayer(ShipItem __0, ShipItem __1)
        {
            if (!Ready || !Guest) return true;
            return PatchGuard.Prefix(() => RequireShared(__0) && RequireShared(__1), Warn);
        }

        private static bool BeforeHangByPlayer(PickupableItem __1)
        {
            if (!Ready || !Guest) return true;
            return PatchGuard.Prefix(() => RequireShared(__1 as ShipItem), Warn);
        }

        private static bool RequireShared(ShipItem item)
        {
            if (ItemSync.Instance?.IsRemoteSimulationItem(item) == true) return true;
            CoopBehaviour.Notice("Wait until the clothesline items are shared with the host.");
            return false;
        }

        private static void AfterNativeSend(object __0)
        {
            if (!Active || InteractionContext.Suppressed) return;
            try
            {
                if (Host) { _nextCapture = 0f; return; }
                if (!SessionGateway.IsBubbleMember(Net) || !SessionGateway.HasRemoteModFeature(Net, ModFeatures.Clothesline)) return;
                var request = new ClotheslineRequestMsg
                {
                    Action = (ClotheslineAction)Convert.ToByte(_sendKind.GetValue(__0)),
                    HookA = (int)_sendA.GetValue(__0), HookB = (int)_sendB.GetValue(__0),
                    Item = (int)_sendItem.GetValue(__0), Along = (float)_sendAlong.GetValue(__0),
                    Side = (int)_sendSide.GetValue(__0),
                };
                if (request.Action == ClotheslineAction.Hang)
                    ItemSync.Instance?.PrepareGuestClotheslineHang(request.Item);
                SessionGateway.SendMod(Net, request, ModFeatures.Clothesline, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error) { Warn(error); }
        }

        internal static void OnRequest(ClotheslineRequestMsg request, NetPeer peer)
        {
            if (!Active || !Host || !SessionGateway.HasPeerModFeature(Net, peer, ModFeatures.Clothesline)) return;
            uint actor = SessionGateway.SenderNetId(Net, peer);
            if (actor == 0) return;
            try
            {
                var items = ItemSync.Instance;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    object[] hooks = { request.HookA, request.HookB };
                    switch (request.Action)
                    {
                        case ClotheslineAction.Tie:
                            if (items?.IsTombstoned(request.HookA) != true && items?.IsTombstoned(request.HookB) != true)
                                _tie.Invoke(null, hooks);
                            break;
                        case ClotheslineAction.Untie: _untie.Invoke(null, hooks); break;
                        case ClotheslineAction.Spread: _spread.Invoke(null, hooks); break;
                        case ClotheslineAction.Unhang: _unhang.Invoke(null, new object[] { request.Item }); break;
                        case ClotheslineAction.Hang:
                            if (_findLine.Invoke(null, hooks) != null && items?.IsTombstoned(request.Item) != true)
                            {
                                _hang.Invoke(null, new object[] { request.HookA, request.HookB, request.Item,
                                    request.Along, request.Side });
                                items?.CompleteHostClotheslineHang(request.Item);
                            }
                            else
                            {
                                items?.RejectHostClotheslineHang(request.Item, actor);
                                SessionGateway.ReplyMod(Net, peer, Capture(), DeliveryMethod.ReliableOrdered);
                            }
                            break;
                    }
                }
                _nextCapture = 0f;
            }
            catch (Exception error) { Warn(error); }
        }

        internal static void Tick()
        {
            if (!Active) return;
            if (Guest && _remoteTargetState != null)
                SlewRemoteAlong(Time.unscaledDeltaTime);
            if (!Host || Time.unscaledTime < _nextCapture) return;
            _nextCapture = Time.unscaledTime + 0.25f;
            try
            {
                var native = (IList)_all.GetValue(null);
                if (native == null || (native.Count == 0 && _lastWasEmpty)) return;
                var state = Capture(native);
                var writer = Protocol.WriteShared(state);
                int len = writer.Length;
                if (BytesEqual(_lastState, writer.Data, len))
                {
                    _lastWasEmpty = native.Count == 0;
                    return;
                }
                _lastState = writer.CopyData();
                _lastWasEmpty = native.Count == 0;
                SessionGateway.SendMod(Net, state, ModFeatures.Clothesline, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error) { Warn(error); }
        }

        private static bool BytesEqual(byte[] a, byte[] b, int length)
        {
            if (a == null || b == null || a.Length != length || b.Length < length) return false;
            for (int i = 0; i < length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        internal static void ResyncTo(NetPeer peer)
        {
            if (!Active || !SessionGateway.IsP2PHost(Net) || !SessionGateway.HasPeerModFeature(Net, peer, ModFeatures.Clothesline)) return;
            try { peer.Send(Capture(), DeliveryMethod.ReliableOrdered); }
            catch (Exception error) { Warn(error); }
        }

        private static ClotheslineStateMsg Capture()
            => Capture((IList)_all.GetValue(null));

        private static ClotheslineStateMsg Capture(IList native)
        {
            if (native == null || native.Count == 0)
                return new ClotheslineStateMsg { Lines = Array.Empty<ClotheslineStateMsg.Line>() };
            var result = new ClotheslineStateMsg { Lines = new ClotheslineStateMsg.Line[native.Count] };
            for (int i = 0; i < native.Count; i++)
            {
                object source = native[i];
                var items = (IList)_items.GetValue(source);
                var line = new ClotheslineStateMsg.Line
                {
                    HookA = (int)_hookA.GetValue(source), HookB = (int)_hookB.GetValue(source),
                    Items = new ClotheslineStateMsg.Hung[items.Count],
                };
                for (int j = 0; j < items.Count; j++)
                {
                    object item = items[j];
                    line.Items[j] = new ClotheslineStateMsg.Hung
                    {
                        Item = (int)_item.GetValue(item), Along = (float)_along.GetValue(item),
                        Side = (int)_side.GetValue(item),
                    };
                }
                result.Lines[i] = line;
            }
            return result;
        }

        internal static void OnState(ClotheslineStateMsg state)
        {
            bool serverPush = SessionGateway.IsDedicatedCatchingUp || SessionGateway.IsServerPushInDedicated(Net);
            if (!Ready || (!Guest && !serverPush) || !SessionGateway.HasRemoteModFeature(Net, ModFeatures.Clothesline)) return;
            if (state == null) return;
            try
            {
                var current = _all.GetValue(null) as IList;
                if (TopologyMatches(current, state.Lines))
                {
                    _remoteTargetState = state;
                    return;
                }

                _remoteTargetState = null;
                var native = (IList)Activator.CreateInstance(_lineListType);
                foreach (var data in state.Lines)
                {
                    object line = Activator.CreateInstance(_lineType, nonPublic: true);
                    _hookA.SetValue(line, data.HookA);
                    _hookB.SetValue(line, data.HookB);
                    var items = (IList)_items.GetValue(line);
                    foreach (var dataItem in data.Items)
                    {
                        object item = Activator.CreateInstance(_hungType, nonPublic: true);
                        _item.SetValue(item, dataItem.Item);
                        _along.SetValue(item, dataItem.Along);
                        _side.SetValue(item, dataItem.Side);
                        items.Add(item);
                    }
                    native.Add(line);
                }
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    _replaceAll.Invoke(null, new object[] { native });
            }
            catch (Exception error) { Warn(error); }
        }

        private static bool TopologyMatches(IList current, ClotheslineStateMsg.Line[] lines)
        {
            if (current == null || lines == null || current.Count != lines.Length) return false;
            for (int i = 0; i < lines.Length; i++)
            {
                object lineObj = current[i];
                var dto = lines[i];
                if (lineObj == null || dto == null) return false;
                if ((int)_hookA.GetValue(lineObj) != dto.HookA || (int)_hookB.GetValue(lineObj) != dto.HookB)
                    return false;
                if (!(_items.GetValue(lineObj) is IList curItems) || dto.Items == null || curItems.Count != dto.Items.Length)
                    return false;
                for (int j = 0; j < dto.Items.Length; j++)
                {
                    object curItem = curItems[j];
                    if (curItem == null) return false;
                    if ((int)_item.GetValue(curItem) != dto.Items[j].Item || (int)_side.GetValue(curItem) != dto.Items[j].Side)
                        return false;
                }
            }
            return true;
        }

        private static void SlewRemoteAlong(float dt)
        {
            if (dt <= 0f || _remoteTargetState == null) return;
            try
            {
                var current = _all.GetValue(null) as IList;
                if (!TopologyMatches(current, _remoteTargetState.Lines))
                {
                    _remoteTargetState = null;
                    return;
                }
                float t = Mathf.Clamp01(dt * 12f);
                bool anyRemaining = false;
                for (int i = 0; i < _remoteTargetState.Lines.Length; i++)
                {
                    var curItems = (IList)_items.GetValue(current[i]);
                    var dtoItems = _remoteTargetState.Lines[i].Items;
                    for (int j = 0; j < dtoItems.Length; j++)
                    {
                        object item = curItems[j];
                        float cur = (float)_along.GetValue(item);
                        float target = dtoItems[j].Along;
                        float diff = Mathf.Abs(target - cur);
                        if (diff <= 0.0005f)
                        {
                            if (diff > 0f) _along.SetValue(item, target);
                            continue;
                        }
                        anyRemaining = true;
                        float next = diff > 0.35f ? target : Mathf.Lerp(cur, target, t);
                        _along.SetValue(item, next);
                    }
                }
                if (!anyRemaining)
                    _remoteTargetState = null;
            }
            catch (Exception error)
            {
                _remoteTargetState = null;
                Warn(error);
            }
        }

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[Dizzy.Clothesline] Sync failed", error.InnerException ?? error, ref _faults);
    }

    public sealed partial class ItemSync
    {
        internal void PrepareGuestClotheslineHang(int id)
        {
            var item = FindByInstanceId(id);
            if (item != null && _hostIds.Contains(id))
            {
                _suppressNextDrop.Add(item);
                _localHeld.Remove(item);
            }
        }

        internal void CompleteHostClotheslineHang(int id)
        {
            ResolveHostItem(id);
            if (!_byInstanceId.TryGetValue(id, out var entry) || entry.Item == null) return;
            ClearClientHeldPose(entry);
            SetHolder(entry, 0);
            entry.InventorySlot = -1;
            _localHeld.Remove(entry.Item);
            entry.Item.held = null;
            CancelPendingDynamic(entry.Item);
            SetPuppet(entry, false);
            RestoreInteractableLayer(entry.Item);
            SetRootCollider(entry.Item, true);
            var state = BuildState(entry, _net.Clock.ServerTick);
            SessionGateway.Send(_net, state, DeliveryMethod.ReliableOrdered);
        }

        internal void RejectHostClotheslineHang(int id, uint actor)
        {
            ResolveHostItem(id);
            if (!_byInstanceId.TryGetValue(id, out var entry) || entry.Item == null || entry.HolderNetId != actor) return;
            var sample = entry.HeldSample;
            var frame = sample?.Frame ?? (entry.Item.currentActualBoat != null ? CoordFrame.Boat : CoordFrame.World);
            ClearClientHeldPose(entry);
            SetHolder(entry, 0);
            entry.InventorySlot = -1;
            _localHeld.Remove(entry.Item);
            entry.Item.held = null;
            CancelPendingDynamic(entry.Item);
            if (sample != null)
                ApplyWirePose(entry.Item, sample.Frame, sample.BoatIndex, sample.Pos, sample.Rot, Vector3.zero,
                    FoldableState.Capture(entry.Item), entry.Item.health, entry.Item.sold, entry.Item.nailed, held: false);
            ClearStaleHangFlags(entry.Item);
            EnterFreeDynamic(entry.Item, frame, Vector3.zero, "host clothesline missing #" + entry.Index);
            var state = BuildState(entry, _net.Clock.ServerTick);
            state.HolderNetId = 0;
            state.Attached = false;
            SessionGateway.Send(_net, state, DeliveryMethod.ReliableOrdered);
        }
    }
}
