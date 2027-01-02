using System;
using System.IO;
using System.Globalization;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const byte ConsumableWalTag = 15;
        private const byte WorldContentWalTag = 17;

        internal static Vector3 MerchantAnchor(int port) => ModConsumable.MerchantAnchor(port);

        // A shelf per port/colour. Position is only a display hint, never a stock key.
        private static string ShelfKey(int port, int prefab) =>
            "consumable_" + ModConsumable.ModId.ToString("x8", CultureInfo.InvariantCulture) + "_" +
            port.ToString(CultureInfo.InvariantCulture) + "_" + prefab.ToString(CultureInfo.InvariantCulture);

        internal bool CanReachConsumable(ItemRecord box, Vector3 actor, out Vector3 position)
        {
            position = default;
            if (box == null || box.ParentItemId != 0 || box.HolderPlayerId != Guid.Empty ||
                WorldServerHost.HasNonWorldSceneMetadata(box.SceneKey)) return false;
            if (box.Placement == ItemPlacementKind.WorldShore && box.VesselId == Guid.Empty)
                position = box.LocalPos;
            else if (box.Placement == ItemPlacementKind.VesselDeck &&
                     _db.Vessels.TryGetValue(box.VesselId, out var vessel) && !vessel.IsStored)
                position = vessel.RealPos + WorldPortCatalog.NormalizeOrIdentity(vessel.Rot) * box.LocalPos;
            else return false;
            // Small tolerance for a vessel moving between the last checkpoint and the click.
            return IsFiniteVec3(position) && (actor - position).sqrMagnitude <= 8f * 8f;
        }

        // All mutations, including a paid grant's stock lock and exact wallet destination,
        // are persisted in the same journal record. Replay never re-runs gameplay checks.
        internal ModConsumable.Reply TransactConsumable(Guid actorId, Vector3 position,
            ModConsumable.Request request, long now, out bool applied)
        {
            applied = false;
            if (!ModConsumable.TryValidate(request, out var portId, out var currency))
                return new ModConsumable.Reply { Id = request?.Id ?? Guid.Empty, Reason = "Invalid item request." };
            return TransactBoxedProduct(actorId, position, request, portId, currency, ModConsumable.Price,
                ModConsumable.RestockMs, ModConsumable.Capacity, request.PrefabIndex + ModConsumable.FirstUnit - ModConsumable.FirstBox,
                portId >= 0 ? ShelfKey(portId, request.PrefabIndex) : null, default, false, now, out applied);
        }

        internal ModConsumable.Reply TransactWorldContent(Guid actorId, Vector3 position, WorldContentCatalog catalog, uint modId,
            ModConsumable.Request request, long now, out bool applied)
        {
            applied = false;
            if (catalog == null || !ModConsumable.ValidWorldContentRequest(request) ||
                !catalog.TryResolve(modId, request, out var product, out var offer))
                return new ModConsumable.Reply { Id = request?.Id ?? Guid.Empty, Reason = "Invalid world content request." };
            return TransactBoxedProduct(actorId, position, request, offer?.Port ?? -1, offer?.Currency ?? -1, offer?.Price ?? 0,
                offer?.RestockMs ?? 0, product.Capacity, product.Unit, offer?.StockKey, offer?.Position ?? default, true, now, out applied);
        }

        private ModConsumable.Reply TransactBoxedProduct(Guid actorId, Vector3 position, ModConsumable.Request request,
            int portId, int currency, int price, int restockMs, int capacity, int unitPrefab, string stockKey, Vector3 approvedShelf,
            bool worldContent, long now, out bool applied)
        {
            applied = false;
            ModConsumable.Reply Deny(string reason) => new ModConsumable.Reply { Id = request.Id, Reason = reason };
            if (actorId == Guid.Empty || !IsFiniteVec3(position)) return Deny("Invalid item request.");
            lock (_txLock)
            {
                if (_receipts.TryGet(actorId, request.Id, now, out var cache))
                {
                    if (cache.OpKind != (ushort)WalOpKind.ModConsumable ||
                        !TryReadConsumableReceipt(cache.ResultPayload, request, worldContent, out var past))
                        return Deny("Request identity conflict.");
                    return past;
                }
                if (!_db.Players.TryGetValue(actorId, out var actor)) return Deny("Player not found.");
                var purchase = request.Op == 1;
                var consume = request.Op == 3;
                if (!consume)
                    foreach (var existing in _db.Items.Values)
                        if (existing.Placement == ItemPlacementKind.PlayerHand && existing.HolderPlayerId == actorId)
                            return Deny("Free your hand first.");

                ItemRecord changed = null;
                Guid walletCrew = Guid.Empty;
                int balanceAfter = 0;
                long restock = 0;
                Vector3 shelfPosition = default;
                if (purchase)
                {
                    shelfPosition = approvedShelf;
                    if ((!worldContent && (!WorldPortCatalog.TryGetPort(portId, out var port) ||
                        !ModConsumable.TryGetShelfPosition(request, out shelfPosition) ||
                        (new Vector3(port.X, 0, port.Z) - shelfPosition).sqrMagnitude > 450f * 450f ||
                        (MerchantAnchor(portId) - shelfPosition).sqrMagnitude > 3f * 3f)) ||
                        (shelfPosition - position).sqrMagnitude > 12f * 12f)
                        return Deny("Move closer to the merchant.");
                    if (_db.Sidecars.TryGetValue(stockKey, out var stock) &&
                        (stock == null || stock.Length != 20 || BitConverter.ToInt64(stock, 0) > now))
                        return Deny("This box is out of stock.");
                    int[] wallet = ResolveActiveWallet(actor, out var treasury);
                    if (wallet == null || wallet.Length <= currency || wallet[currency] < price)
                        return Deny("Not enough money.");
                    walletCrew = treasury == null ? Guid.Empty : actor.CrewId;
                    balanceAfter = wallet[currency] - price;
                    restock = checked(now + restockMs);
                }
                else
                {
                    if (!_db.Items.TryGetValue(request.SourceId, out var source) || source.PrefabIndex != request.PrefabIndex ||
                        !source.IsSold || source.MissionIndex >= 0 || source.Amount != request.ExpectedAmount)
                        return Deny("The item has changed.");
                    if (consume ? source.Placement != ItemPlacementKind.PlayerHand || source.HolderPlayerId != actorId :
                        !CanReachConsumable(source, position, out _))
                        return Deny(consume ? (worldContent ? "Hold the item first." : "Hold the signal first.") : "Move closer to a free box.");
                    // Physical access is independent of economic ownership. A teammate may take one.
                    changed = source.Clone();
                    changed.Amount--;
                    changed.ItemRevision++;
                    changed.LastTickUtcMs = now;
                    if (consume)
                    {
                        changed.Placement = ItemPlacementKind.Tombstone;
                        changed.HolderPlayerId = Guid.Empty;
                        changed.TombstoneReason = "ModConsumable";
                        changed.LifecycleRevision++;
                    }
                }

                ItemRecord grant = null;
                if (!consume)
                {
                    if (!_db.AllowsPrefab(purchase ? request.PrefabIndex : unitPrefab)) return Deny("Unknown consumable prefab.");
                    uint id = PeekNextItemId();
                    if (id > int.MaxValue) return Deny("No available item ID.");
                    grant = new ItemRecord
                    {
                        ItemId = id,
                        PrefabIndex = purchase ? request.PrefabIndex : unitPrefab,
                        Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actorId,
                        LastConfirmedKind = SupportAnchorKind.Shore, LocalPos = position, LastConfirmedPos = position,
                        Health = 1f, Amount = purchase ? capacity : 1, LastTickUtcMs = now,
                    };
                    if (purchase) AssignPurchase(grant, actorId, false);
                    else
                    {
                        grant.AccessMode = changed.AccessMode;
                        grant.OwnerPlayerId = changed.OwnerPlayerId;
                        grant.OwnerCrewId = changed.OwnerCrewId;
                        grant.LastConfirmedKind = changed.LastConfirmedKind;
                        grant.LastConfirmedVesselId = changed.LastConfirmedVesselId;
                        grant.LastConfirmedSceneKey = changed.LastConfirmedSceneKey;
                        grant.LastConfirmedPos = changed.LastConfirmedPos;
                        grant.LastConfirmedRot = changed.LastConfirmedRot;
                    }
                }
                if (PluginHooks != null)
                {
                    var veto = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        PlayerId = actorId, ActorNetId = actor.CurrentNetId,
                        OpKind = purchase ? WalOpKind.ShopBuy : WalOpKind.CompoundItemOp,
                        PortId = portId, TotalCostOrDelta = purchase ? -price : 0,
                        CurrencyIndex = currency, TargetItemId = purchase ? grant.ItemId : request.SourceId,
                    });
                    if (veto.IsDenied) return Deny(veto.Reason);

                    // A policy hook can re-enter and mutate wallet, stock, items, or NextItemId.
                    if (_receipts.TryGet(actorId, request.Id, now, out _) ||
                        !_db.Players.TryGetValue(actorId, out var liveActor) || !ReferenceEquals(liveActor, actor))
                        return Deny("Transaction state changed; retry.");
                    if (!consume)
                    {
                        foreach (var existing in _db.Items.Values)
                            if (existing.Placement == ItemPlacementKind.PlayerHand && existing.HolderPlayerId == actorId)
                                return Deny("Free your hand first.");
                    }
                    if (grant != null && (PeekNextItemId() != grant.ItemId || _db.Items.ContainsKey(grant.ItemId)))
                        return Deny("Transaction state changed; retry.");
                    if (purchase)
                    {
                        if (_db.Sidecars.TryGetValue(stockKey, out var liveStock) &&
                            (liveStock == null || liveStock.Length != 20 || BitConverter.ToInt64(liveStock, 0) > now))
                            return Deny("This box is out of stock.");
                        int[] liveWallet = ResolveActiveWallet(liveActor, out var liveTreasury);
                        Guid liveCrew = liveTreasury == null ? Guid.Empty : liveActor.CrewId;
                        if (liveWallet == null || liveWallet.Length <= currency ||
                            liveCrew != walletCrew || liveWallet[currency] - price != balanceAfter || liveWallet[currency] < price)
                            return Deny("Wallet changed; retry.");
                    }
                    else
                    {
                        if (!_db.Items.TryGetValue(request.SourceId, out var liveSource) || liveSource == null ||
                            liveSource.PrefabIndex != request.PrefabIndex || !liveSource.IsSold ||
                            liveSource.MissionIndex >= 0 || liveSource.Amount != request.ExpectedAmount ||
                            liveSource.ItemRevision + 1u != changed.ItemRevision ||
                            (consume ? liveSource.Placement != ItemPlacementKind.PlayerHand || liveSource.HolderPlayerId != actorId :
                                !CanReachConsumable(liveSource, position, out _)))
                            return Deny("The item has changed.");
                    }
                }
                var answer = new ModConsumable.Reply { Id = request.Id, Success = true,
                    GrantedId = grant?.ItemId ?? 0u, Remaining = purchase ? capacity : (int)changed.Amount };
                var facts = EncodeFacts(w =>
                {
                    w.Write(worldContent ? WorldContentWalTag : ConsumableWalTag);
                    w.Write(portId);
                    if (purchase)
                    {
                        w.Write(walletCrew.ToByteArray());
                        w.Write(currency);
                        w.Write(balanceAfter);
                        w.Write(restock);
                        w.Write(shelfPosition.x); w.Write(shelfPosition.y); w.Write(shelfPosition.z);
                        if (worldContent) w.Write(stockKey);
                    }
                    w.Write(changed != null);
                    if (changed != null) WorldDatabase.WriteItem(w, changed, 7);
                    w.Write(grant != null);
                    if (grant != null) WorldDatabase.WriteItem(w, grant, 7);
                });
                byte[] operation = ModConsumable.Encode(request);
                var result = EncodeFacts(w => { w.Write(operation.Length); w.Write(operation); w.Write(ModConsumable.Encode(answer)); });
                bool didApply = false;
                var receipt = CommitAndReceipt(WalOpKind.ModConsumable, actorId, request.Id, now, facts, result,
                    opId =>
                    {
                        didApply = true;
                        ApplyConsumable(actorId, opId, portId, walletCrew, currency, balanceAfter,
                            restock, shelfPosition, changed, grant, stockKey);
                    });
                applied = didApply;
                if (!didApply)
                    return TryReadConsumableReceipt(receipt.ResultPayload, request, worldContent, out var cached)
                        ? cached
                        : Deny("This consumable request was already finalized.");
                if (purchase)
                    NotifyCommittedEconomyOp(receipt, WalOpKind.ShopBuy, actorId, portId, -price, currency, 1, 0, now);
                return answer;
            }
        }

        private static bool TryReadConsumableReceipt(byte[] payload, ModConsumable.Request request, bool worldContent, out ModConsumable.Reply reply)
        {
            reply = null;
            byte[] fingerprint = ModConsumable.Encode(request);
            if (payload == null || payload.Length < 4 + fingerprint.Length || BitConverter.ToInt32(payload, 0) != fingerprint.Length)
                return false;
            for (int i = 0; i < fingerprint.Length; i++)
                if (payload[i + 4] != fingerprint[i]) return false;
            var raw = new byte[payload.Length - 4 - fingerprint.Length];
            Buffer.BlockCopy(payload, 4 + fingerprint.Length, raw, 0, raw.Length);
            return (worldContent ? ModConsumable.TryReadWorldContent(raw, out reply) : ModConsumable.TryRead(raw, out reply)) &&
                reply.Id == request.Id && reply.Success;
        }

        private void ApplyConsumable(Guid actor, ulong op, int port, Guid crew, int currency, int after,
            long restock, Vector3 shelf, ItemRecord changed, ItemRecord grant, string stockKey)
        {
            if (port >= 0)
            {
                int[] wallet = crew == Guid.Empty ? _db.Players[actor].Currencies : _db.Crews[crew].Treasury;
                wallet[currency] = after;
                _db.Sidecars[stockKey] = EncodeFacts(w =>
                {
                    w.Write(restock);
                    w.Write(shelf.x); w.Write(shelf.y); w.Write(shelf.z);
                });
            }
            if (changed != null) _db.Items[changed.ItemId] = changed;
            if (grant != null)
            {
                _db.Items[grant.ItemId] = grant;
                if (_db.NextItemId <= grant.ItemId) _db.NextItemId = grant.ItemId + 1;
            }
            AdvanceOp(op);
        }

        internal ShopTakenMsg[] PendingConsumableShelves(long now)
        {
            var result = new System.Collections.Generic.List<ShopTakenMsg>();
            foreach (int port in new[] { 0, 9, 15 })
            for (int prefab = ModConsumable.FirstBox; prefab < ModConsumable.FirstUnit; prefab++)
            {
                if (!_db.Sidecars.TryGetValue(ShelfKey(port, prefab), out var blob) || blob?.Length != 20) continue;
                long remaining = BitConverter.ToInt64(blob, 0) - now;
                if (remaining <= 0) continue;
                var pos = new Vector3(BitConverter.ToSingle(blob, 8), BitConverter.ToSingle(blob, 12), BitConverter.ToSingle(blob, 16));
                if (!IsFiniteVec3(pos)) continue;
                result.Add(new ShopTakenMsg { PrefabIndex = prefab, Pos = pos, RemainingMs = (int)Math.Min(remaining, ModConsumable.RestockMs) });
            }
            return result.ToArray();
        }

        internal ShopTakenMsg[] PendingWorldContentShelves(WorldContentCatalog catalog, long now)
        {
            var result = new System.Collections.Generic.List<ShopTakenMsg>();
            foreach (var offer in catalog.Offers)
            {
                if (!_db.Sidecars.TryGetValue(offer.StockKey, out var blob) || blob?.Length != 20) continue;
                long remaining = BitConverter.ToInt64(blob, 0) - now;
                if (remaining <= 0) continue;
                result.Add(new ShopTakenMsg { PrefabIndex = offer.Product.Box, Pos = offer.Position,
                    RemainingMs = (int)Math.Min(remaining, offer.RestockMs) });
            }
            return result.ToArray();
        }

        private static bool IsWorldContentStockKey(string key)
        {
            const string prefix = "world.content.v1.stock.";
            int sep = prefix.Length + 8;
            return key.Length > sep + 1 && key.StartsWith(prefix, StringComparison.Ordinal) && key[sep] == '.' &&
                uint.TryParse(key.Substring(prefix.Length, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint id) &&
                id != 0 && ModConsumable.IsWorldContentKey(key.Substring(sep + 1));
        }

        private void ReplayConsumable(BinaryReader reader, WalRecord entry, bool worldContent = false)
        {
            if (entry.OpKind != (ushort)WalOpKind.ModConsumable) throw new InvalidDataException("Invalid consumable WAL record");
            int port = reader.ReadInt32();
            Guid crew = Guid.Empty;
            int currency = -1, after = 0;
            long restock = 0;
            Vector3 position = default;
            string stockKey = null;
            if (port >= 0)
            {
                crew = new Guid(reader.ReadBytes(16));
                currency = reader.ReadInt32();
                after = reader.ReadInt32();
                restock = reader.ReadInt64();
                position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                if (worldContent)
                {
                    stockKey = reader.ReadString();
                    if (!IsWorldContentStockKey(stockKey)) throw new InvalidDataException("Invalid world content stock key.");
                }
            }
            var changed = reader.ReadBoolean() ? WorldDatabase.ReadItem(reader, 7) : null;
            var grant = reader.ReadBoolean() ? WorldDatabase.ReadItem(reader, 7) : null;
            if (reader.BaseStream.Position != reader.BaseStream.Length ||
                (port >= 0 && (grant == null || currency < 0 || currency > 3 || changed != null)) ||
                (port < 0 && changed == null))
                throw new InvalidDataException("Incomplete consumable WAL record");
            ApplyConsumable(entry.PlayerId, entry.OperationId, port, crew, currency, after, restock, position, changed, grant,
                worldContent || port < 0 ? stockKey : ShelfKey(port, grant.PrefabIndex));
            _receipts.Add(new OperationReceiptRecord { OperationId = entry.OperationId, PlayerId = entry.PlayerId,
                ClientRequestGuid = entry.ClientRequestGuid, UtcMs = entry.UtcMs, OpKind = entry.OpKind,
                DomainRevision = _db.DomainRevision, Status = (byte)OperationReceiptStatus.Applied, ResultPayload = entry.Receipt });
        }
    }
}
