using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Patch the vendor callbacks themselves. HarmonyX runs postfixes (and other prefixes)
    // even when a co-op prefix skipped the game method. A skipped vendor bool prefix
    // must return true to leave the game's existing run/skip decision alone.
    internal static class NandFixesCompat
    {
        internal const string Guid = ModCatalog.NandFixesGuid;
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static ConfigEntry<bool> _ao, _mooring, _spin;
        private static FieldInfo _effect, _oldBoat, _crate, _shipItem, _recoveryReferences;

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) || plugin?.Instance == null) return;
            var hooks = InstallHooks(harmony, plugin.Instance.GetType());
            PatchHealth.Report("NANDFixes", hooks);
            string message = "[NANDFixes] " + plugin.Metadata.Version + ": " + hooks.Detail;
            if (hooks.Ready != hooks.Total) Plugin.Logger.LogWarning(message);
            else Plugin.Logger.LogInfo(message);
        }

        private static PatchHookCatalog InstallHooks(Harmony harmony, Type main)
        {
            var hooks = new PatchHookCatalog();
            Type Patch(string name) => main.Assembly.GetType("NANDFixes.Patches." + name);
            void Guard(Type type, string name, string prefix, params Type[] args)
            {
                hooks.Install(type, name, args, method =>
                {
                    Type result = prefix == nameof(BeforeThrow) ? typeof(IEnumerator) :
                        prefix == nameof(AllowSoloPrefix) || prefix == nameof(BeforeCapsule) ||
                        prefix == nameof(BeforeSaltText) || prefix == nameof(BeforeCrateStep) ||
                        prefix == nameof(BeforeThrowStep) ? typeof(bool) : typeof(void);
                    if (method.ReturnType != result) throw new InvalidOperationException("Unexpected result type");
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(NandFixesCompat), prefix),
                        finalizer: prefix == nameof(BeforeOrderLine)
                            ? new HarmonyMethod(typeof(NandFixesCompat), nameof(AfterOrderLine)) : null);
                });
            }

            // Leave Awake alone. Its empty tracker must exist if an Embedded owner resumes solo.
            Type items = Patch("ShipItemEmbarkPatches+EmbarkPatches");
            Guard(items, "OnTriggerEnter", nameof(AllowSoloPrefix), typeof(Collider), typeof(ShipItem), typeof(Collider));
            Guard(items, "OnTriggerExit", nameof(AllowSolo), typeof(ShipItem), typeof(Collider), typeof(Collider).MakeByRefType());
            Guard(items, "ExtraFixedUpdate", nameof(AllowSolo), typeof(ShipItem), typeof(Transform), typeof(Collider), typeof(int));
            Guard(items, "EnterBoat", nameof(AllowSoloPrefix), typeof(ShipItem), typeof(Collider), typeof(Collider), typeof(Transform));
            Guard(items, "ExitBoat", nameof(AllowSolo), typeof(ShipItem), typeof(Collider));
            Guard(items, "CarrierPatch", nameof(AllowSolo), typeof(ShipItem));
            Guard(Patch("ShipItemEmbarkPatches+HangableFix"), "PickupPatch", nameof(AllowSolo), typeof(ShipItemHangable));
            Type iterator = items?.GetMethod("DisembarkContainedItems", Static, null,
                new[] { typeof(CrateInventory), typeof(ShipItem), typeof(Transform) }, null)?
                .GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
            _oldBoat = iterator?.GetField("oldBoat", AccessTools.all);
            _crate = iterator?.GetField("crateInventory", AccessTools.all);
            _shipItem = iterator?.GetField("shipItem", AccessTools.all);
            Guard(iterator, "MoveNext", nameof(BeforeCrateStep));

            Type player = Patch("PlayerEmbarkPatch");
            Guard(player, "TriggerEnterPatch", nameof(AllowSoloPrefix));
            Guard(player, "ObserverTriggerEnterPatch", nameof(AllowSoloPrefix), typeof(Collider), typeof(Collider), typeof(PlayerEmbarkerNew));
            Guard(player, "OnTriggerExit", nameof(AllowSolo), typeof(PlayerEmbarkerNew), typeof(bool), typeof(EmbarkBoat), typeof(Collider));
            _spin = main.GetField("spinFix", Static)?.GetValue(null) as ConfigEntry<bool>;
            Guard(Patch("SpinFix"), "Postfix", nameof(BeforeSpin), typeof(BoatPerformanceSwitcher), typeof(Rigidbody));
            Guard(Patch("BoatHeightPatch"), "Prefix", nameof(AllowSolo), typeof(Rigidbody), typeof(BoatPhysicsSwitcher), typeof(bool).MakeByRefType());
            Guard(Patch("BoatHeightPatch"), "Postfix", nameof(AllowSolo), typeof(Rigidbody), typeof(bool));
            Guard(Patch("AnchorFixes+AnchorPatch"), "Postfix", nameof(BeforeAnchorLoad), typeof(SaveableObject), typeof(bool), typeof(bool).MakeByRefType());
            Guard(Patch("AnchorFixes+AnchorPatch2"), "Postfix", nameof(BeforeAnchorAwake), typeof(Anchor));
            Guard(Patch("AnchorFixes+AnchorPatch3"), "Patch1", nameof(BeforeAnchorLength),
                typeof(Anchor), typeof(GoPointer), typeof(RopeControllerAnchor), typeof(ConfigurableJoint));
            Guard(Patch("BuyItemUIPatch"), "Postfix", nameof(BeforeAutoClose), typeof(BuyItemUI));
            Guard(typeof(BuyItemUI), nameof(BuyItemUI.ClickBuyOrSell), nameof(BeforeShelfClick));
            Guard(Patch("BoatColPatch"), "Prefix", nameof(BeforeCapsule), typeof(CapsuleCollider));
            Guard(Patch("SaltTextFix"), "UpdateLookText", nameof(BeforeSaltText), typeof(ShipItemSalt), typeof(Good));
            Type recovery = Patch("RecoveryPortFix");
            _recoveryReferences = recovery?.GetField("referenceList", Static);
            Guard(recovery, "Postfix", nameof(BeforeRecovery), typeof(RecoveryPort));
            Guard(Patch("ShipyardTextWrap+OrderTextPatch"), "Prefix", nameof(BeforeOrderLine),
                typeof(ShipyardUIOrderText), typeof(string).MakeByRefType());
            // Abandon requests can be forwarded, refused or replayed against a different journal.
            Guard(Patch("MissionPenaltyUIPatch"), "Prefix", nameof(AllowSolo), typeof(int), typeof(string).MakeByRefType());
            Guard(Patch("MissionPenaltyUIPatch"), "Postfix", nameof(AllowSolo), typeof(string));

            if (Patch("MooringPatches") is Type mooring)
            {
                Guard(mooring, "DropPatch", nameof(AllowSolo), typeof(PickupableBoatMooringRope),
                    typeof(float), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(bool));
                _mooring = main.GetField("mooringPatch", Static)?.GetValue(null) as ConfigEntry<bool>;
            }
            // Removed in 1.5.0. Sailwind 1.0.7 already rotates velocity when changing frames.
            if (Patch("ShipItemVelPatch+ItemRigidbodyEmbarkPatches") is Type velocity)
            {
                Guard(velocity, "EnterPatch", nameof(AllowSolo), typeof(ShipItem), typeof(Rigidbody));
                Guard(velocity, "ExitBoatPatch1", nameof(AllowSolo), typeof(ShipItem), typeof(Transform).MakeByRefType());
                Guard(velocity, "ExitBoatPatch1", nameof(AllowSolo), typeof(Rigidbody), typeof(Transform));
                Type pointer = Patch("ShipItemVelPatch+GoPointerPatches");
                var args = new[] { typeof(IEnumerator), typeof(Rigidbody), typeof(float), typeof(GoPointer), typeof(float) };
                Guard(pointer, "ThrowItemAfterDelayPatch", nameof(BeforeThrow), args);
                Type delayed = pointer?.GetMethod("ThrowItemAfterDelayPatch", Static, null, args, null)?
                    .GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
                Guard(delayed, "MoveNext", nameof(BeforeThrowStep));
            }

            _ao = main.GetField("aoPatch", Static)?.GetValue(null) as ConfigEntry<bool>;
            _effect = main.GetField("aoEffect", Static);
            if (_effect != null && typeof(Component).IsAssignableFrom(_effect.FieldType))
            {
                Guard(main, "Update", nameof(BeforeFog));
                Guard(main, "ToggleAOPatch", nameof(BeforeFogToggle));
            }
            return hooks;
        }

        // Includes bootstrap, replay, reconnect and the loaded world after transport loss.
        // Authority may change between any two physics steps. The co-op policy owns even
        // local embark decisions (including sleeping cargo and origin shifts).
        private static bool SharedWorld => InteractionContext.Suppressed ||
            CoopBehaviour.Instance?.HasMultiplayerSimulationContext == true;

        private static bool AllowSolo()
        {
            try { return !SharedWorld; }
            catch { return false; }
        }

        private static bool AllowSoloPrefix(ref bool __result)
        {
            try { if (!SharedWorld) return true; }
            catch { }
            __result = true;
            return false;
        }

        private static bool BeforeThrow(IEnumerator __0, ref IEnumerator __result)
        {
            try { if (!SharedWorld) return true; }
            catch { }
            __result = __0;
            return false;
        }

        // A 1.4.4 solo throw may already be waiting for FixedUpdate when hosting
        // starts. Retire that old impulse without cancelling new native throws.
        private static bool BeforeThrowStep(ref bool __result)
        {
            __result = false;
            return AllowSolo();
        }

        // ExitBoat can have started the delayed iterator just before hosting. Recheck
        // on resume, when any of the original Unity objects may have been destroyed.
        private static bool BeforeCrateStep(object __instance, ref bool __result)
        {
            __result = false;
            try { return !SharedWorld && ValidCrate(__instance); }
            catch { return false; }
        }

        private static bool ValidCrate(object iterator)
        {
            var boat = _oldBoat?.GetValue(iterator) as Transform;
            var crate = _crate?.GetValue(iterator) as CrateInventory;
            var ship = _shipItem?.GetValue(iterator) as ShipItem;
            if (ship == null || crate == null || crate.containedItems == null || boat == null ||
                boat.parent == null || boat.parent.GetComponent<BoatMass>() == null) return false;
            foreach (var item in crate.containedItems)
                if (item == null || item.GetItemRigidbody() == null) return false;
            return true;
        }

        private static bool BeforeAnchorLoad(SaveableObject __0)
        {
            try
            {
                return !SharedWorld && __0 != null && __0.anchor != null &&
                    ItemComponents.Read<SaveableObject>(__0.anchor, "boatSaveable") != null;
            }
            catch { return false; }
        }

        private static bool BeforeAnchorAwake()
        {
            try { return !SharedWorld && GameObject.Find("_shifting world") != null; }
            catch { return false; }
        }

        private static bool BeforeAnchorLength(Anchor __0, GoPointer __1, RopeControllerAnchor __2, ConfigurableJoint __3)
        {
            try
            {
                if (__0 == null || __1 == null || __2 == null || __3 == null || __3.connectedBody == null) return false;
                if (!SharedWorld) return true;
                var sync = AnchorSync.Instance;
                return !InteractionContext.Suppressed && SessionGateway.IsGameplayConnected() &&
                    GameState.playing && !GameState.currentlyLoading && !GameState.justStarted && CoordSpace.Ready &&
                    !CoordSpace.ShiftingThisFrame && !SleepPhysics.FreezeCargoActive &&
                    sync != null && !sync.SuppressPhysics(__0) && sync.IsRopeLocallyHeld(__2) &&
                    sync.TryGetAttachmentBoat(__0, out ushort boat) && SessionGateway.SimulatesBoat(boat);
            }
            catch { return false; }
        }

        internal static bool MaxTensionFix => _mooring?.Value == true;

        private sealed class SoloFreeze
        {
            private readonly RigidbodyConstraints _previous;
            internal SoloFreeze(RigidbodyConstraints previous) => _previous = previous;
            internal RigidbodyConstraints Restore(RigidbodyConstraints current) =>
                current == (_previous | RigidbodyConstraints.FreezeRotation) ? _previous : current;
        }
        private static readonly ConditionalWeakTable<Rigidbody, SoloFreeze> Frozen = new ConditionalWeakTable<Rigidbody, SoloFreeze>();

        // An Embedded owner can keep the live solo scene. Undo only a freeze this
        // callback introduced, and only if nobody else has changed the constraints.
        private static bool BeforeSpin(BoatPerformanceSwitcher __0, Rigidbody __1)
        {
            try
            {
                if (__0 == null || __1 == null) return false;
                if (!SharedWorld && _spin?.Value == true && GameState.currentShipyard != null &&
                    GameState.currentShipyard.GetCurrentBoat() != __0.gameObject)
                {
                    if (Frozen.TryGetValue(__1, out _) || __1.freezeRotation) return false;
                    Frozen.Add(__1, new SoloFreeze(__1.constraints));
                    return true;
                }
                // Vendor's else branch clears *all* rotation constraints on every
                // Update, including axes frozen by another owner. It also never
                // thaws a boat if Spin Fix was switched off inside the shipyard.
                if (Frozen.TryGetValue(__1, out var saved))
                {
                    Frozen.Remove(__1);
                    var current = __1.constraints;
                    var restored = saved.Restore(current);
                    if (restored != current) __1.constraints = restored;
                }
                return false;
            }
            catch { return false; }
        }

        // Both releases append dock transforms to a static list on each scene load.
        // Drop only destroyed entries, retaining live ports in additive scenes.
        private static void PruneRecoveryDocks()
        {
            if (_recoveryReferences?.GetValue(null) is List<Transform> docks)
                docks.RemoveAll(dock => dock == null);
        }

        private static bool BeforeRecovery(RecoveryPort __0)
        {
            try
            {
                PruneRecoveryDocks();
                if (__0 == null || __0.parentPort == null || __0.boatPos == null) return false;
                var root = __0.parentPort.transform.parent;
                // FindClosestMooring logs closest.name even on an empty dock list.
                return root != null && root.GetComponentInChildren<GPButtonDockMooring>() != null;
            }
            catch { return false; }
        }

        [ThreadStatic] private static bool _wrappingOrder;

        private static bool BeforeOrderLine(ref string __1, out bool __state)
        {
            // The vendor calls AddLine on the first half. Let that line render
            // without re-entering the splitter, even with repeated delimiters.
            __state = false;
            if (_wrappingOrder || string.IsNullOrEmpty(__1)) return false;
            int arrow = __1.IndexOf("->", StringComparison.Ordinal);
            if (arrow >= 0 ? arrow == 0 || arrow + 2 == __1.Length : __1.LastIndexOf('(') <= 0) return false;
            _wrappingOrder = __state = true;
            return true;
        }

        private static void AfterOrderLine(bool __state)
        {
            if (__state) _wrappingOrder = false;
        }

        // A click can be dispatched after DeactivateUI has cleared both fields
        // or after the selected object was destroyed, before the next UI Update.
        private static bool BeforeShelfClick(BuyItemUI __instance, Shopkeeper ___activeShopkeeper)
        {
            try { return __instance != null && __instance.activeItem != null && ___activeShopkeeper != null; }
            catch { return false; }
        }

        private static bool BeforeAutoClose(BuyItemUI __0)
        {
            try
            {
                return __0 != null && __0.menu != null &&
                    CoopBehaviour.Instance?.Dedicated?.AwaitingShelfSelection(__0.activeItem) != true;
            }
            catch { return false; }
        }

        private static bool BeforeCapsule(CapsuleCollider __0, ref bool __result)
        {
            try
            {
                if (__0 == null) { __result = false; return false; }
                if (Refs.charController != null) return true;
            }
            catch { }
            __result = true;
            return false;
        }

        private static bool BeforeSaltText(Good __1, ref bool __result)
        {
            try
            {
                int index = __1 != null ? __1.GetMissionIndex() : -1;
                var missions = PlayerMissions.missions;
                if (index == -1 || (index >= 0 && missions != null && index < missions.Length &&
                    missions[index]?.destinationPort != null)) return true;
            }
            catch { }
            // The journal can arrive after the barrel. Vanilla text needs no mission.
            __result = true;
            return false;
        }

        private static bool SafeFogDensity(float density) =>
            density > 0f && !float.IsInfinity(density) && !float.IsInfinity(0.5f / density);

        private static bool BeforeFog()
        {
            try
            {
                if (_ao == null) return false;
                if (!_ao.Value) return true;
                if (!SafeFogDensity(RenderSettings.fogDensity)) return false;
                if ((_effect.GetValue(null) as Component) != null) return true;
                var camera = Camera.main;
                return camera != null && camera.GetComponent(_effect.FieldType) != null;
            }
            catch { return false; }
        }

        private static bool BeforeFogToggle()
        {
            // Unlike Update, enabling the option always reads Camera.main, even with a cached effect.
            try
            {
                if (_ao == null) return false;
                if (!_ao.Value) return true;
                var camera = Camera.main;
                return camera != null && camera.GetComponent(_effect.FieldType) != null;
            }
            catch { return false; }
        }
    }
}
