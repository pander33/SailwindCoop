using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private bool HasPlayerHomeReader(Guid playerId)
        {
            lock (_modApiLock)
                return _activeSessionApis.TryGetValue(playerId, out var mods) && Array.Exists(mods,
                    x => x.ModId == PlayerHomeDeed.Mod && x.SchemaVersion == PlayerHomeDeed.Schema && (x.Flags & PlayerHomeDeed.Flag) != 0);
        }

        public IReadOnlyList<ModCompatBaselineItem> BuildBaselineMessages(ModFeatures peerFeatures = ~ModFeatures.None, uint bubbleId = 0u)
            => BuildBaselineMessages(peerFeatures, Guid.Empty, bubbleId);

        internal IReadOnlyList<ModCompatBaselineItem> BuildBaselineMessages(ModFeatures peerFeatures, Guid playerId, uint bubbleId = 0u)
        {
            var list = new List<ModCompatBaselineItem>();
            AppendGlobalBaselineMessages(list, peerFeatures, playerId);
            AppendRegisteredModulesGlobalBaseline(list, peerFeatures);
            AppendBubbleScopedBaselineMessages(list, peerFeatures, bubbleId);
            AppendRegisteredModulesBubbleBaseline(list, peerFeatures, bubbleId);
            return list;
        }

        public IReadOnlyList<ModCompatBaselineItem> BuildBubbleScopedMessages(ModFeatures peerFeatures = ~ModFeatures.None, uint bubbleId = 0u)
        {
            var list = new List<ModCompatBaselineItem>();
            AppendBubbleScopedBaselineMessages(list, peerFeatures, bubbleId);
            AppendRegisteredModulesBubbleBaseline(list, peerFeatures, bubbleId);
            return list;
        }

        private void AppendGlobalBaselineMessages(List<ModCompatBaselineItem> list, ModFeatures peerFeatures, Guid playerId)
        {
            if ((peerFeatures & ModFeatures.BoatColors) != 0 && _boatColors.Count > 0)
            {
                foreach (var kv in _boatColors)
                {
                    AddBaseline(list, new BoatColorStateMsg
                    {
                        Key = kv.Key,
                        R = kv.Value[0],
                        G = kv.Value[1],
                        B = kv.Value[2],
                        A = kv.Value[3],
                    });
                }
            }

            if ((peerFeatures & ModFeatures.SailCustomization) != 0 && (_hasSailPaintBaseline || _sailPaint.Count > 0))
            {
                foreach (var kv in _sailPaint)
                {
                    AddBaseline(list, new SailPaintMsg
                    {
                        BaselineEnd = false,
                        Key = kv.Key,
                        Paint = kv.Value,
                    });
                }
                AddBaseline(list, new SailPaintMsg { BaselineEnd = true });
            }

            if ((peerFeatures & ModFeatures.SailorsKeepsakes) != 0)
            {
                foreach (var rack in _keepsakeRacks.Values)
                {
                    AddBaseline(list, new KeepsakeStateMsg
                    {
                        Kind = KeepsakeKind.RackAttach,
                        HolderInstanceId = rack.HolderId,
                        ItemInstanceId = rack.ItemId,
                        Slot = rack.Slot,
                        Flag = rack.Flag,
                    });
                }
                foreach (var kv in _keepsakeIncense)
                {
                    if (!kv.Value) continue;
                    AddBaseline(list, new KeepsakeStateMsg
                    {
                        Kind = KeepsakeKind.IncenseToggle,
                        HolderInstanceId = kv.Key,
                        Flag = true,
                    });
                }
                for (int i = 0; i < _keepsakeTreasures.Count; i++)
                {
                    var tr = _keepsakeTreasures[i];
                    AddBaseline(list, new KeepsakeStateMsg
                    {
                        Kind = KeepsakeKind.TreasureTaken,
                        ItemInstanceId = tr.Prefab,
                        X = tr.X,
                        Y = tr.Y,
                        Z = tr.Z,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.HooksHangMore) != 0)
                AppendHookBaseline(list);

            if ((peerFeatures & ModFeatures.SailDamage) != 0 && (_hasSailDamageBaseline || _sailDamage.Count > 0))
            {
                var entries = new SailDamageEntry[_sailDamage.Count];
                int idx = 0;
                foreach (var kv in _sailDamage)
                {
                    entries[idx++] = new SailDamageEntry
                    {
                        Key = kv.Key,
                        Values = (float[])kv.Value.Clone(),
                    };
                }
                AddBaseline(list, new SailDamageMsg { ReplaceAll = true, Entries = entries });
            }

            if ((peerFeatures & ModFeatures.PlayerHome) != 0 && _hasPlayerHomeBaseline && HasPlayerHomeReader(playerId))
            {
                var ids = new string[Math.Min(_playerHomes.Count, PlayerHomeStateMsg.MaxIds)];
                int idx = 0;
                foreach (string id in _playerHomes)
                {
                    if (idx >= ids.Length) break;
                    ids[idx++] = id;
                }
                AddBaseline(list, new PlayerHomeStateMsg { ReplaceAll = true, OwnedIds = ids });
            }

            if ((peerFeatures & ModFeatures.BetterPorts) != 0)
                AddBaseline(list, new BetterPortsDockMsg { Closed = _betterPortsClosed });

            if ((peerFeatures & ModFeatures.AlarmClock) != 0)
            {
                foreach (var clock in _alarmClocks.Values)
                {
                    AddBaseline(list, new AlarmClockStateMsg
                    {
                        Action = AlarmClockAction.Setting,
                        InstanceId = clock.InstanceId,
                        PrefabIndex = clock.PrefabIndex,
                        Minute = clock.Minute,
                        Enabled = clock.Enabled,
                        NextDue = clock.NextDue,
                        Cycle = clock.Cycle,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.Climate) != 0 && _climateState != null && _climateState.Day == _db.GameDay)
                AddBaseline(list, CloneClimate(_climateState));

            if ((peerFeatures & ModFeatures.EconomicEvents) != 0 && _economicEventsRevision > 0)
            {
                var evArr = new EconomicEventEntry[_economicEvents.Count];
                int idx = 0;
                foreach (var e in _economicEvents.Values) evArr[idx++] = e;
                AddBaseline(list, new EconomicEventsStateMsg
                {
                    Revision = _economicEventsRevision,
                    BaseRevision = 0u,
                    Full = true,
                    Entries = evArr,
                });
            }

            if ((peerFeatures & ModFeatures.EconomyOverhaul) != 0)
            {
                if (_config.OwnerBoundFinancedCargo && (peerFeatures & LoanFeatures) == LoanFeatures)
                    AddBaseline(list, LoanView(playerId));
                else if (_hasFinancedCargo)
                {
                    AddBaseline(list, new FinancedCargoMsg
                    {
                        Enabled = _financedEnabled,
                        InstanceIds = (int[])_financedInstanceIds.Clone(),
                    });
                }
                // An empty snapshot explicitly clears a previous treasury/office mirror.
                if (_officeData != null)
                    AddBaseline(list, new OfficeStateMsg { Data = (byte[])_officeData.Clone() });
            }

            if ((peerFeatures & ModFeatures.FurstMate) != 0 &&
                _petDogPurchaseWorldData != null && _petDogPurchaseWorldData.Length > 0)
            {
                AddBaseline(list, new PetStateMsg { Data = (byte[])_petDogPurchaseWorldData.Clone() });
            }

            if ((peerFeatures & EoTraderVisualMsg.Feature) == EoTraderVisualMsg.Feature &&
                CurrentEoTraders() is EoTraderVisualMsg traders)
                AddBaseline(list, traders);

            if ((peerFeatures & EoTraderFleetMsg.Feature) == EoTraderFleetMsg.Feature && CurrentEoFleetView() is EoTraderFleetMsg fleet)
                AddBaseline(list, fleet);

            ModFeatures marketFeatures = ModFeatures.SharedMarkets | ModFeatures.BetterTradeBook | ModFeatures.VirtualCrewTrade;
            if (_hasMarket && (_marketVanillaStock || (peerFeatures & marketFeatures) != 0))
                AddBaseline(list, BuildMarketSnapshotMsg(0u, (peerFeatures & ModFeatures.EoMarketContinuation124) != 0));

            if ((peerFeatures & ModFeatures.CustomPaintings) != 0 && _paintings.Count > 0)
            {
                if (PruneTombstonedPaintings())
                    SavePaintings();
                foreach (var p in _paintings.Values)
                    AddBaseline(list, ClonePaintingState(p));
            }

            AppendCompatItemDetailsBaseline(list, peerFeatures);
        }

        private static bool TryGetBubbleOrFallback<T>(Dictionary<uint, T> map, uint bubbleId, out T value)
        {
            if (bubbleId != 0u && map.TryGetValue(bubbleId, out value))
                return true;
            return map.TryGetValue(0u, out value);
        }

        private void AppendBubbleScopedBaselineMessages(List<ModCompatBaselineItem> list, ModFeatures peerFeatures, uint bubbleId)
        {
            if ((peerFeatures & ModFeatures.Clothesline) != 0 &&
                TryGetBubbleOrFallback(_clotheslineByBubble, bubbleId, out ClotheslineStateMsg clothesline) &&
                clothesline != null && clothesline.Lines != null && clothesline.Lines.Length > 0)
            {
                AddBaseline(list, CloneClothesline(clothesline));
            }

            if ((peerFeatures & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) != 0)
            {
                foreach (var mug in _soupMugs.Values)
                {
                    AddBaseline(list, new SoupMugStateMsg
                    {
                        InstanceId = mug.InstanceId,
                        FoodPerUnit = mug.FoodPerUnit,
                        VitPerUnit = mug.VitPerUnit,
                        ProtPerUnit = mug.ProtPerUnit,
                        Heat = mug.Heat,
                        Spoil = mug.Spoil,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.Leopard) != 0 && _leopardShips.Count > 0)
            {
                foreach (var kv in _leopardShips)
                {
                    if (HasLeopardShipState(kv.Value))
                    {
                        // A stamped ordered cutter cut precedes the ordinary snapshot. This keeps the
                        // canonical Snapshot format (ReadyMask belongs to the native ship) unchanged.
                        var ship = kv.Value;
                        if (ship.Cutter != null && ship.CutterOutputTick != 0)
                        {
                            var cut = CloneLeopard(ship.Cutter);
                            cut.ReadyMask = ship.CutterOutputTick;
                            AddBaseline(list, cut);
                        }
                        AddBaseline(list, BuildLeopardSnapshot(kv.Key, ship));
                    }
                }
            }

            if ((peerFeatures & ModFeatures.RandomEncounters) != 0)
            {
                AppendEncounterBaseline(list, bubbleId);
            }

            if ((peerFeatures & ModFeatures.SeaLife) != 0 && bubbleId != 0u && _seaLife.Count > 0)
            {
                foreach (var entry in _seaLife.Values)
                {
                    if (entry.OwnerNetId == 0u || entry.BubbleId != bubbleId)
                        continue;
                    AddBaseline(list, new SeaLifeMsg
                    {
                        Action = SeaLifeAction.Spawn,
                        Tick = entry.Tick,
                        Prefab = entry.Prefab,
                        Scale = entry.Scale,
                        Male = entry.Male,
                        Spawn = entry.Pose,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.TentandPlank) != 0 &&
                TryStableTarpBaseline(bubbleId, out string tarpPayload) &&
                !string.IsNullOrEmpty(tarpPayload))
            {
                AddBaseline(list, new TarpStateMsg { Payload = tarpPayload });
            }

            if ((peerFeatures & ModFeatures.BetterNpcBoats) != 0 && bubbleId != 0u &&
                _fishingBoatsByBubble.TryGetValue(bubbleId, out FishingBoatStateMsg fb) &&
                fb != null && fb.Boats.Length > 0)
            {
                AddBaseline(list, CloneFishingBoats(fb));
            }

            if ((peerFeatures & ModFeatures.FurstMate) != 0 &&
                TryStablePetBaseline(bubbleId, out byte[] petWorldData) &&
                petWorldData != null && petWorldData.Length > 0)
            {
                AddBaseline(list, new PetStateMsg { Data = (byte[])petWorldData.Clone() });
            }

            if ((peerFeatures & ModFeatures.SailwindRadio) != 0 &&
                TryGetBubbleOrFallback(_radioByBubble, bubbleId, out RadioStateMsg radioState) &&
                radioState != null)
            {
                AddBaseline(list, CloneRadioState(radioState));
            }
        }

        private void AppendCompatItemDetailsBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures)
        {
            if ((_compatItemDetails.Count == 0 && _hammockSave.Count == 0) || _db == null) return;
            bool allowOvenDoor = (peerFeatures & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) != 0;
            var ids = new HashSet<uint>(_compatItemDetails.Keys);
            ids.UnionWith(_hammockSave.Keys);
            foreach (uint itemId in ids)
            {
                if (!TryGetCompatItemDetails(itemId,out string hammock,out byte ovenDoor)) continue;
                if (!allowOvenDoor) ovenDoor=0;
                if (hammock == null && ovenDoor == 0) continue;

                if (!_db.Items.TryGetValue(itemId, out ItemRecord rec) || rec == null ||
                    rec.Placement == ItemPlacementKind.Tombstone)
                    continue;

                CoordFrame frame = CoordFrame.World;
                ushort boatIndex = 0;
                Vector3 pos = rec.LocalPos;
                Quaternion rot = rec.LocalRot;
                if (rec.Placement == ItemPlacementKind.VesselDeck && rec.VesselId != Guid.Empty &&
                    _db.Vessels.TryGetValue(rec.VesselId, out VesselRecord vr) && vr != null && vr.BoatIndex != 0)
                {
                    frame = CoordFrame.Boat;
                    boatIndex = vr.BoatIndex;
                    WorldPortCatalog.ConvertBodyLocalToHullLocal(vr.PrefabIndex, rec.LocalPos, rec.LocalRot, out pos, out rot);
                }
                else if (rec.Placement != ItemPlacementKind.WorldShore && rec.Placement != ItemPlacementKind.Fixture)
                {
                    continue;
                }

                int cargoPort = WorldServerHost.TryExtractCargoInventorySlot(rec.SceneKey, out int invSlot) && invSlot >= 100
                    ? invSlot - 100
                    : -1;
                AddBaseline(list, new ItemStateMsg
                {
                    InstanceId = unchecked((int)rec.ItemId),
                    PrefabIndex = rec.PrefabIndex,
                    Frame = frame,
                    BoatIndex = boatIndex,
                    Pos = pos,
                    Rot = rot,
                    CrateId = unchecked((int)rec.ParentItemId),
                    CargoPort = cargoPort,
                    InventorySlot = -1,
                    Amount = rec.Amount,
                    Health = rec.Health,
                    Sold = rec.IsSold,
                    Nailed = rec.Nailed,
                    Attached = rec.Nailed || rec.Placement == ItemPlacementKind.Fixture,
                    Revision = rec.ItemRevision,
                    Extras = rec.ExtraValues != null ? (float[])rec.ExtraValues.Clone() : Array.Empty<float>(),
                    Details = new ItemDetails
                    {
                        Hammock = hammock,
                        OvenDoor = ovenDoor,
                    },
                });
            }
        }

        /// <summary>
        /// Sends all relevant persisted mod sidecars to the specified session before SpawnGrant / CatchUpBarrier.
        /// </summary>
        public int SendBaselineSidecars(
            IWorldServerTransport transport,
            uint sessionId,
            ModFeatures peerFeatures = ~ModFeatures.None,
            uint bubbleId = 0u)
            => SendBaselineSidecars(transport, sessionId, peerFeatures, bubbleId, Guid.Empty);

        internal int SendBaselineSidecars(IWorldServerTransport transport, uint sessionId,
            ModFeatures peerFeatures, uint bubbleId, Guid playerId)
        {
            if (transport == null || sessionId == 0u) return 0;
            return SendItems(transport, sessionId, BuildBaselineMessages(peerFeatures, playerId, bubbleId));
        }

        /// <summary>
        /// Sends only bubble-scoped sidecars on bubble transitions without re-sending global state.
        /// </summary>
        private void AppendEncounterBaseline(List<ModCompatBaselineItem> list, uint bubbleId)
        {
            AddBaseline(list, new EncounterStateMsg { Kind = EncounterSyncKind.ClearAll });
            if (bubbleId == 0u) return;
            if (_encountersByBubble.TryGetValue(bubbleId, out EncounterBubbleState enc))
            {
                for (int i = 0; i < enc.Wreckage.Count; ++i)
                    AddBaseline(list, CloneEncounter(enc.Wreckage.SpawnAt(i)));
                if (enc.Fog != null) AddBaseline(list, CloneEncounter(enc.Fog));
                if (enc.Bonanza != null) AddBaseline(list, CloneEncounter(enc.Bonanza));
                if (enc.Storm != null) AddBaseline(list, CloneEncounter(enc.Storm));
            }
            // Only retained whale slot state, not the entrance audio edge, is replayed.
            for (int i = 0; i < _encounterSpawns.Count; i++)
            {
                var spawn = _encounterSpawns[i];
                if (spawn.BubbleId == bubbleId) AddBaseline(list, CloneEncounter(spawn.Msg));
            }
        }

        internal int SendEncounterBaseline(IWorldServerTransport transport, uint sessionId, uint bubbleId)
        {
            var list = new List<ModCompatBaselineItem>();
            AppendEncounterBaseline(list, bubbleId);
            return SendItems(transport, sessionId, list);
        }

        public int SendBubbleScopedSidecars(
            IWorldServerTransport transport,
            uint sessionId,
            ModFeatures peerFeatures = ~ModFeatures.None,
            uint bubbleId = 0u)
        {
            if (transport == null || sessionId == 0u) return 0;
            return SendItems(transport, sessionId, BuildBubbleScopedMessages(peerFeatures, bubbleId));
        }

        private void AppendHookBaseline(List<ModCompatBaselineItem> list)
        {
            AddBaseline(list, new HookAttachmentMsg { Kind = HookAttachmentKind.ClearAll });
            foreach (var hook in _hooks.Values)
                AddBaseline(list, hook.CopyBond(true));
        }

        internal void SendHookBaseline(IWorldServerTransport transport, uint sessionId)
        {
            var list = new List<ModCompatBaselineItem>(_hooks.Count + 1);
            AppendHookBaseline(list);
            SendItems(transport, sessionId, list);
        }

        private static int SendItems(IWorldServerTransport transport, uint sessionId, IReadOnlyList<ModCompatBaselineItem> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                ModCompatBaselineItem item = items[i];
                if (item?.Message == null) continue;
                transport.SendToPeer(sessionId, item.Channel, item.Delivery, item.Message);
            }
            return items.Count;
        }


        private static void AddBaseline(List<ModCompatBaselineItem> list, INetMessage msg)
        {
            list.Add(new ModCompatBaselineItem
            {
                Channel = PeerExt.ChannelFor(msg.Type),
                Delivery = DeliveryMethod.ReliableOrdered,
                Message = msg,
            });
        }


    }
}
