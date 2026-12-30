using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using LiteNetLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;
using GuidType = System.Guid;

namespace SailwindCoop.Sync
{
    public static partial class PlayerHomeCompat
    {
        private static ICoopModHandle _deeds;
        private static FieldInfo _price, _tavern;
        private static readonly HashSet<string> Legacy = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, GuidType> Owners = new Dictionary<string, GuidType>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Tavern> Cleared = new Dictionary<string, Tavern>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Offer> Offers = new Dictionary<string, Offer>(StringComparer.Ordinal);
        private static string _adoptConfirm;
        private static float _confirmUntil, _nextProjection;
        private static bool _clearing;
        private sealed class Offer
        {
            public GuidType Token;
            public Action<ModWorldOperationBuilder> Build;
            public bool Uncertain, InFlight;
        }

        private static void RegisterDeeds()
        {
            if (_deeds != null) return;
            _deeds = CoopModApi.RegisterMod(new ModRegistrationSpec {
                ModGuid = PlayerHomeDeed.Adapter, DisplayName = "Player Home deeds", ModVersion = "1.0.0",
                SchemaVersion = PlayerHomeDeed.Schema, Requirement = ModRequirementPolicy.ClientOptional, Flags = PlayerHomeDeed.Flag });
            _deeds.State.StateChanged += change =>
            {
                if (change.Scope != ModStateScope.Scene || change.KeyId != PlayerHomeDeed.Key || change.Deleted ||
                    !PlayerHomeDeed.Read(change.Value, out string id, out var owner, out _, out _) ||
                    change.SceneKey != PlayerHomeDeed.Scene(id)) return;
                Owners[id] = owner; // Only the matching receipt, not another buyer's delta, settles our offer.
                _nextProjection = 0;
            };
        }

        // Each session owns its mirror, not its own save file. A new roster changes access without
        // moving the deed: in particular an offline owner is still present in their current crew roster.
        public static void Reset()
        {
            Legacy.Clear(); Owners.Clear(); Offers.Clear(); Cleared.Clear();
            _adoptConfirm = null; _clearing = false; _nextProjection = 0;
        }

        public static void OnRemote(PlayerHomeStateMsg msg, NetPeer fromPeer)
        {
            if (!ClientActive || msg?.ReplaceAll != true) return;
            Legacy.Clear();
            foreach (string id in msg.OwnedIds ?? Array.Empty<string>()) if (PlayerHomeDeed.ValidId(id)) Legacy.Add(id);
            _nextProjection = 0;
        }

        private static bool CanUse(GuidType owner)
        {
            var client = CoopBehaviour.Instance?.Dedicated;
            return client != null && PlayerHomeDeed.CanUse(owner, client.PlayerId, client.LatestCrewRoster);
        }

        private static void Explain(string s) => CoopBehaviour.Instance?.ShowToast(s, 5f);

        private static bool PreTryBuy(object __0)
        {
            if (!ClientActive) return true;
            try
            {
                if (__0 == null || _deeds?.World == null || !ModApiRuntime.HasPlayerHomeDeeds())
                { Explain("This server has not enabled Player Home deeds. No money was taken."); return false; }
                if (!_deeds.World.IsAvailable)
                { Explain("Waiting for the world to finish loading. No money was taken."); return false; }
                string id = IdOf(__0);
                if (!PlayerHomeDeed.ValidId(id)) { Explain("This home has no usable deed ID."); return false; }
                if (Owners.TryGetValue(id, out var currentOwner))
                { Explain(CanUse(currentOwner) ? "Your crew already uses this home." : "This home already belongs to another player."); return false; }
                if (Offers.TryGetValue(id, out var existing))
                {
                    if (existing.Uncertain && !existing.InFlight)
                    {
                        existing.InFlight = true;
                        if (!_deeds.World.QueryStatus(existing.Token, r =>
                        {
                            Observe(id, existing, r);
                            if (Offers.TryGetValue(id, out var pending) && ReferenceEquals(pending, existing) &&
                                r.Status == OperationReceiptStatus.UnknownOrArchived && !r.IsKeyConflict)
                            {
                                existing.InFlight = true;
                                if (!_deeds.World.Retry(existing.Token, existing.Build, next => Observe(id, existing, next))) existing.InFlight = false;
                            }
                        })) existing.InFlight = false;
                    }
                    else Explain("Waiting for the server's deed receipt.");
                    return false;
                }
                bool adopt = Legacy.Contains(id);
                if (adopt && (_adoptConfirm != id || Time.unscaledTime > _confirmUntil))
                {
                    _adoptConfirm = id; _confirmUntil = Time.unscaledTime + 10f;
                    Explain("This old home has no recorded owner. Click again to claim it without paying.");
                    return false;
                }
                _adoptConfirm = null;
                var buyer = CoopBehaviour.Instance.Dedicated.PlayerId;
                int price = adopt ? 0 : (int)_price.GetValue(_fHomeDef.GetValue(__0));
                var value = PlayerHomeDeed.Encode(id, buyer, price, adopt);
                var scene = PlayerHomeDeed.Scene(id);
                var offer = new Offer { Token = GuidType.NewGuid(), InFlight = true, Build = b =>
                {
                    if (price > 0) b.Charge(3, price);
                    b.State(tx => tx.PutCas(ModStateScope.Scene, PlayerHomeDeed.Key, value, 0, sceneKey: scene));
                }};
                Offers.Add(id, offer);
                if (!_deeds.World.Submit(offer.Token, offer.Build, r => Observe(id, offer, r)))
                { Offers.Remove(id); Explain("Could not send this deed. No money was taken."); }
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[PlayerHomeCompat] deed: " + ex.Message); Explain("Could not process this house deed."); }
            return false; // The vendor method would debit PlayerGold and save before the server decides.
        }

        private static void Observe(string id, Offer offer, ModWorldOperationResult r)
        {
            if (!Offers.TryGetValue(id, out var current) || !ReferenceEquals(offer, current)) return;
            offer.InFlight = false;
            if (r.Status == OperationReceiptStatus.Applied || r.Status == OperationReceiptStatus.DuplicateCached)
            { Offers.Remove(id); Explain("Home deed confirmed."); return; }
            if (r.Status == OperationReceiptStatus.UnknownOrArchived || r.Status == OperationReceiptStatus.Pending)
            { offer.Uncertain = true; Explain("The deed is unconfirmed. Click to check the original receipt."); return; }
            Offers.Remove(id); Explain(r.Status == OperationReceiptStatus.Conflict ? "This home has already been claimed." : r.ErrorMessage);
        }

        private static bool PreDisableTavernBusiness() => !ClientActive || _clearing;

        // A custom placeable house calls Sleep.FallAsleep directly, bypassing Tavern.ClickSleepButton.
        // home.owned and the button are repainted periodically: never use that stale paint as access.
        private static bool PreHomeRest(object __0)
        {
            if (!ClientActive) return true;
            try
            {
                string id = __0 == null ? null : IdOf(__0);
                if (id != null && Owners.TryGetValue(id, out var owner) && CanUse(owner))
                {
                    if (!(bool)_fHomeOwned.GetValue(__0)) _fHomeOwned.SetValue(__0, true);
                    return true;
                }
                Explain("Only the owner's current crew may rest in this home.");
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerHomeCompat] Home rest: " + e.Message); }
            return false;
        }

        private static bool PreTavernRest(Tavern __instance)
        {
            if (!ClientActive || __instance == null) return true;
            try
            {
                var plugin = _fInstance.GetValue(null);
                if (plugin == null || !(_fHomes.GetValue(plugin) is IList homes)) return true;
                foreach (var home in homes)
                {
                    if (home == null || (_tavern.GetValue(home) as Tavern) != __instance) continue;
                    string id = IdOf(home);
                    if (id != null && Owners.TryGetValue(id, out var owner) && !CanUse(owner))
                    { Explain("Only the owner's current crew may rest in this home."); return false; }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerHomeCompat] Rest: " + e.Message); return false; }
            return true;
        }

        public static void Tick()
        {
            // Receiver-side projection needs no nearby modded peer. A lone Embedded host and two
            // isolated groups use exactly the same server state. Never rebuild a warehouse.
            if (!ClientActive || !SessionGateway.CanReceiveModState() || Time.unscaledTime < _nextProjection) return;
            _nextProjection = Time.unscaledTime + .5f;
            try
            {
                var plugin = _fInstance.GetValue(null);
                if (plugin == null || _fWorldReady != null && !(bool)_fWorldReady.GetValue(plugin)) return;
                if (!(_fHomes.GetValue(plugin) is IList homes)) return;
                foreach (var home in homes)
                {
                    if (home == null) continue;
                    var id = IdOf(home);
                    if (id == null) continue;
                    bool occupied = Owners.TryGetValue(id, out var buyer);
                    bool usable = occupied && CanUse(buyer);
                    if ((bool)_fHomeOwned.GetValue(home) != usable) _fHomeOwned.SetValue(home, usable);
                    var buy = _fHomeBuyButton?.GetValue(home) as Component;
                    if (buy != null && occupied && buy.gameObject.activeSelf) buy.gameObject.SetActive(false);
                    var rest = _fHomeRestButton?.GetValue(home) as GoPointerButton;
                    if (rest != null && rest.unclickable == usable) rest.unclickable = !usable;
                    if (!occupied || !(_tavern.GetValue(home) is Tavern tavern) || tavern == null ||
                        Cleared.TryGetValue(id, out var old) && old == tavern) continue;
                    _clearing = true;
                    try { _mDisableTavernBusiness.Invoke(plugin, new[] { home }); Cleared[id] = tavern; }
                    finally { _clearing = false; }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerHomeCompat] Projection: " + e.Message); }
        }
    }
}
