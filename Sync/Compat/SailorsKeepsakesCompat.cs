using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Sailor's Keepsakes / AdornosMod (com.vikingdmike.adornosmod) adds custom sword/helmet/lamp
    /// display racks (EspaderoItem, SoporteItem, SoporteLamparaItem), hidden treasures (AdornoItem.esTesoro),
    /// Mjolnir storm summoning, and incense burners (IncensoItem).
    /// </summary>
    public static class SailorsKeepsakesCompat
    {
        public const string Guid = "com.vikingdmike.adornosmod";
        private const string AssemblyName = "AdornosMod";

        private static bool StormHost => SessionGateway.IsHostOrBubbleLeader();
        private static bool Client => SessionGateway.IsBubbleMember();
        private static bool Active => SyncEnabled && SessionGateway.CanReceiveModState() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.SailorsKeepsakes);

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;
        // Optional 1.3.x vendor actions. They use the existing item amount scalar;
        // the older rack/incense adapter stays independent if these types are absent.
        private static Type _cubeType;
        private static FieldInfo _fJarItem, _fCubePointer;
        private static MethodInfo _mJarCatch, _mJarRelease, _mAdornoAlt;
        private static bool _jarScalarReady, _cubeScalarReady;
        internal static bool FireflyVisualReady => SyncEnabled && _jarScalarReady && KeepsakesFireflyVisual.BindingReady;

        private static Type _espaderoType, _soporteType, _soporteLamparaType, _adornoType, _incensoType, _mjolnirType, _pluginType;
        private static FieldInfo _fPuestas, _fDesdeEsp, _fTodos;
        private static readonly System.Collections.Generic.Stack<ShipItem[]> _espBufferPool =
            new System.Collections.Generic.Stack<ShipItem[]>();
        private static readonly object[] _espSujetarArgs = new object[2];
        private static readonly object BoxFalse = false;
        private static Func<ShipItem, bool> _getEsTesoro;
        private static FieldInfo _fPuesto, _fDesdeSop, _fSoportes;
        private static FieldInfo _fLampara, _fAsa, _fDesdeLam, _fEsPoste;
        private static MethodInfo _mEspSujetar, _mSopFijar, _mLamSujetar, _mAsa;
        private static MethodInfo _mEspLateUpdate, _mSopLateUpdate, _mLamLateUpdate, _mAplicarAlto;
        private static FieldInfo _fEsTesoro;
        private static MethodInfo _mEspClick, _mSopClick, _mLamClick, _mAdornoLateUpdate, _mIncensoAlternar, _mLlamarTormenta;
        private static MethodInfo _mTrueno, _mRayo;
        private static FieldInfo _fMjDistancia, _fMjEspera, _fMjProximoUso, _fAlCoger;
        private static PropertyInfo _pIncensoEncendido;
        private static bool _applying;
        private static readonly System.Collections.Generic.Dictionary<ShipItem, float> _netAttached =
            new System.Collections.Generic.Dictionary<ShipItem, float>();
        private const float HeightSendInterval = 0.1f;
        private static ShipItem _lastHeightPost;
        private static ShipItem _pendingHeightPost;
        private static float _lastSentHeight;
        private static float _nextHeightSendAt;

        /// <summary>Storm effects (lightning + thunder) play only for players this close to the summoner.</summary>
        private const float StormFxRange = 1500f;

        /// <summary>
        /// A rack keeps an item a remote player is holding for this long after it was attached, so the
        /// holder's drop (ItemState) can arrive after the attach message without the item being torn off.
        /// The mod's own local grace is 0.4 s; network ordering between channels needs more.
        /// </summary>
        private const float RemoteHeldGrace = 1.5f;
        private static readonly PendingItemStateQueue<KeepsakeStateMsg> _pendingStates =
            new PendingItemStateQueue<KeepsakeStateMsg>(256, 15f);
        private static float _nextPendingPoll;

        public static void Tick()
        {
            KeepsakesFireflyVisual.Tick(SyncEnabled && SessionGateway.IsGameplayConnected());
            if (!Active || _pendingStates.Count == 0) return;
            float now = Time.unscaledTime;
            if (now < _nextPendingPoll) return;
            _nextPendingPoll = now + 0.25f;
            _pendingStates.Drain(now, TryApplyPendingState);
        }

        private static bool TryApplyPendingState(KeepsakeStateMsg msg)
        {
            var items = ItemSync.Instance;
            if (items == null) return false;
            var holder = items.FindByInstanceId(msg.HolderInstanceId);
            if (holder == null) return false;
            if (msg.Kind == KeepsakeKind.RackAttach && items.FindByInstanceId(msg.ItemInstanceId) == null)
                return false;
            _applying = true;
            try
            {
                ApplyHolderState(msg, holder, items);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Tick apply: " + e.Message);
            }
            finally { _applying = false; }
            return true;
        }

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            _jarScalarReady = _cubeScalarReady = false;
            KeepsakesFireflyVisual.Bind(null);
            _cubeType = null; _fJarItem = _fCubePointer = null; _mJarCatch = _mJarRelease = _mAdornoAlt = null;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                if (asm == null) return;

                _espaderoType = asm.GetType("AdornosMod.EspaderoItem");
                _soporteType = asm.GetType("AdornosMod.SoporteItem");
                _soporteLamparaType = asm.GetType("AdornosMod.SoporteLamparaItem");
                _adornoType = asm.GetType("AdornosMod.AdornoItem");
                _incensoType = asm.GetType("AdornosMod.IncensoItem");
                _mjolnirType = asm.GetType("AdornosMod.MjolnirItem");
                _pluginType = asm.GetType("AdornosMod.Plugin");
                BindHeldScalarActions(asm, string.Equals(info.Metadata.Version?.ToString(), "1.3.1", StringComparison.Ordinal));

                if (_espaderoType != null)
                {
                    _mEspClick = AccessTools.Method(_espaderoType, "OnItemClick", new[] { typeof(PickupableItem) });
                    _mEspLateUpdate = AccessTools.Method(_espaderoType, "ExtraLateUpdate");
                    _mEspSujetar = AccessTools.Method(_espaderoType, "Sujetar", new[] { typeof(ShipItem), typeof(bool) });
                    _fPuestas = AccessTools.Field(_espaderoType, "puestas");
                    _fDesdeEsp = AccessTools.Field(_espaderoType, "desde");
                    _fTodos = AccessTools.Field(_espaderoType, "todos");
                }
                if (_soporteType != null)
                {
                    _mSopClick = AccessTools.Method(_soporteType, "OnItemClick", new[] { typeof(PickupableItem) });
                    _mSopLateUpdate = AccessTools.Method(_soporteType, "ExtraLateUpdate");
                    _mSopFijar = AccessTools.Method(_soporteType, "Fijar", new[] { typeof(ShipItem), typeof(bool) });
                    _fPuesto = AccessTools.Field(_soporteType, "puesto");
                    _fDesdeSop = AccessTools.Field(_soporteType, "desdeS");
                    _fSoportes = AccessTools.Field(_soporteType, "soportes");
                }
                if (_soporteLamparaType != null)
                {
                    _mLamClick = AccessTools.Method(_soporteLamparaType, "OnItemClick", new[] { typeof(PickupableItem) });
                    _mLamLateUpdate = AccessTools.Method(_soporteLamparaType, "ExtraLateUpdate");
                    _mLamSujetar = AccessTools.Method(_soporteLamparaType, "Sujetar", new[] { typeof(ShipItem), typeof(bool) });
                    _fLampara = AccessTools.Field(_soporteLamparaType, "lampara");
                    _fAsa = AccessTools.Field(_soporteLamparaType, "asa");
                    _fDesdeLam = AccessTools.Field(_soporteLamparaType, "desde");
                    _mAsa = AccessTools.Method(_soporteLamparaType, "Asa", new[] { typeof(ShipItem) });
                    _fEsPoste = AccessTools.Field(_soporteLamparaType, "esPoste");
                    if (_fEsPoste?.FieldType != typeof(bool)) _fEsPoste = null;
                    _mAplicarAlto = AccessTools.Method(_soporteLamparaType, "AplicarAlto", Type.EmptyTypes);
                }
                if (_adornoType != null)
                {
                    _fEsTesoro = AccessTools.Field(_adornoType, "esTesoro");
                    if (_fEsTesoro != null)
                    {
                        try
                        {
                            var p = System.Linq.Expressions.Expression.Parameter(typeof(ShipItem), "x");
                            var conv = System.Linq.Expressions.Expression.Convert(p, _adornoType);
                            var fld = System.Linq.Expressions.Expression.Field(conv, _fEsTesoro);
                            _getEsTesoro = System.Linq.Expressions.Expression.Lambda<Func<ShipItem, bool>>(fld, p).Compile();
                        }
                        catch { _getEsTesoro = null; }
                    }
                    _fAlCoger = AccessTools.Field(_adornoType, "alCoger");
                    _mAdornoLateUpdate = AccessTools.Method(_adornoType, "ExtraLateUpdate");
                }
                if (_incensoType != null)
                {
                    _mIncensoAlternar = AccessTools.Method(_incensoType, "Alternar");
                    _pIncensoEncendido = AccessTools.Property(_incensoType, "Encendido");
                }
                if (_mjolnirType != null)
                {
                    _mLlamarTormenta = AccessTools.Method(_mjolnirType, "LlamarTormenta");
                    _mTrueno = AccessTools.Method(_mjolnirType, "Trueno");
                    _mRayo = AccessTools.Method(_mjolnirType, "Rayo", new[] { typeof(WanderingStorm), typeof(Vector3) });
                    _fMjDistancia = AccessTools.Field(_mjolnirType, "distancia");
                    _fMjEspera = AccessTools.Field(_mjolnirType, "espera");
                    _fMjProximoUso = AccessTools.Field(_mjolnirType, "proximoUso");
                }

                _syncEnabled = _mEspClick != null || _mSopClick != null || _mLamClick != null || _mIncensoAlternar != null || _mLlamarTormenta != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo("[SailorsKeepsakesCompat] Sailor's Keepsakes detected; racks, treasures, incense & Mjolnir sync enabled.");
                else
                    Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Sailor's Keepsakes detected, but target members did not resolve.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!_syncEnabled) return;
            try
            {
                if (_mEspClick != null)
                    harmony.Patch(_mEspClick, postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostEspaderoClick)));
                if (_mEspLateUpdate != null)
                    harmony.Patch(_mEspLateUpdate,
                        prefix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PreEspaderoLateUpdate)),
                        finalizer: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostEspaderoLateUpdate)));
                if (_mSopClick != null)
                    harmony.Patch(_mSopClick, postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostSoporteClick)));
                if (_mSopLateUpdate != null)
                    harmony.Patch(_mSopLateUpdate,
                        prefix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PreSoporteLateUpdate)),
                        postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostSoporteLateUpdate)));
                if (_mLamClick != null)
                    harmony.Patch(_mLamClick, postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostLamparaClick)));
                if (_mLamLateUpdate != null)
                    harmony.Patch(_mLamLateUpdate,
                        prefix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PreLamparaLateUpdate)),
                        postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostLamparaLateUpdate)));
                if (_mAdornoLateUpdate != null && _fEsTesoro != null)
                    harmony.Patch(_mAdornoLateUpdate,
                        prefix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PreAdornoLateUpdate)),
                        postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostAdornoLateUpdate)));
                if (_mIncensoAlternar != null)
                    harmony.Patch(_mIncensoAlternar, postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostIncensoAlternar)));
                if (_mLlamarTormenta != null)
                    harmony.Patch(_mLlamarTormenta,
                        prefix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PreLlamarTormenta)),
                        postfix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(PostLlamarTormenta)));
                PatchHeldScalarActions(harmony);
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Patching threw: " + e.Message);
            }
        }

        private static MethodInfo ExactNoArgVoid(Type type, string name)
        {
            var method = type?.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            return method?.ReturnType == typeof(void) ? method : null;
        }

        private static void BindHeldScalarActions(Assembly asm, bool qualifiedFireflyVersion)
        {
            var jar = asm.GetType("AdornosMod.LuciernagasTarro");
            KeepsakesFireflyVisual.Bind(qualifiedFireflyVersion ? jar : null);
            if (jar != null && typeof(Component).IsAssignableFrom(jar))
            {
                _fJarItem = jar.GetField("item", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                _mJarCatch = ExactNoArgVoid(jar, "Atrapar");
                _mJarRelease = ExactNoArgVoid(jar, "Soltar");
                if (_fJarItem?.FieldType != typeof(ShipItem) || _mJarCatch == null || _mJarRelease == null)
                {
                    _fJarItem = null; _mJarCatch = _mJarRelease = null;
                    Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Firefly jar action contract unavailable.");
                }
            }
            _cubeType = asm.GetType("AdornosMod.CuboFlotante");
            if (_cubeType != null && typeof(Component).IsAssignableFrom(_cubeType))
            {
                _mAdornoAlt = ExactNoArgVoid(_adornoType, "OnAltActivate");
                // The native shop path already uses this exact field to witness the current ray.
                _fCubePointer = AccessTools.Field(typeof(ShipItem), "pointedAtBy");
                if (_fCubePointer?.FieldType != typeof(GoPointer)) _fCubePointer = null;
            }
        }

        private static void PatchHeldScalarActions(Harmony harmony)
        {
            var after = new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(AfterHeldScalarAction));
            if (_mJarCatch != null && _mJarRelease != null && _fJarItem != null)
            {
                try
                {
                    var before = new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(BeforeJarHeldAction));
                    harmony.Patch(_mJarCatch, prefix: before, postfix: after);
                    harmony.Patch(_mJarRelease, prefix: before, postfix: after);
                    _jarScalarReady = true;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Firefly jar action patches: " + e.Message); }
            }
            if (_mAdornoAlt != null && _cubeType != null)
            {
                try
                {
                    harmony.Patch(_mAdornoAlt, prefix: new HarmonyMethod(typeof(SailorsKeepsakesCompat), nameof(BeforeCubeHeldAction)), postfix: after);
                    _cubeScalarReady = true;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Cube colour action patch: " + e.Message); }
            }
        }

        private struct HeldScalarBefore
        {
            internal ShipItem Item;
            internal float Amount;
            internal bool Captured;
            internal GoPointer PointedBy;
        }

        internal static bool ShouldAllowHeldScalarAction(bool session, bool actualHand, bool suppressed)
            => !session || (actualHand && !suppressed);

        internal static bool ShouldAllowCubeScalarAction(bool sold, bool session, bool actualHand, bool pointedInput, bool suppressed)
            => !sold || ShouldAllowHeldScalarAction(session, actualHand || pointedInput, suppressed);

        internal static bool ShouldPublishHeldScalarAction(bool captured, bool actualHand, float before, float after)
            => captured && actualHand && !before.Equals(after) && !float.IsNaN(after) && !float.IsInfinity(after);

        private static GoPointer ExactPointedCubeInput(ShipItem item, ItemSync sync)
        {
            if (!InteractionContext.HasInput || InteractionContext.Suppressed || item == null || !item.sold ||
                item.held != null || item.GetCurrentInventorySlot() >= 0 || sync == null || sync.HeldByRemotePlayer(item)) return null;
            var pointer = _fCubePointer?.GetValue(item) as GoPointer;
            return pointer != null && pointer.GetHeldItem() == null && ReferenceEquals(pointer.GetPointedAtItem(), item)
                ? pointer : null;
        }

        private static bool BeforeHeldScalarAction(ShipItem item, out HeldScalarBefore state, bool allowPointedCube = false)
        {
            state = default;
            var sync = ItemSync.Instance;
            bool session = SyncEnabled && sync?.IsSessionActive == true;
            if (!session) return true;
            // A network puppet or synthetic host pointer can have PickupableItem.held set,
            // without being the local player's live hand. The vendor R key tests held alone.
            bool actual = item != null && ReferenceEquals(sync.LocalHeldItem, item) &&
                item.held != null && ReferenceEquals(item.held.GetHeldItem(), item);
            // Sold loose cubes can also be toggled by the actual local ray. Never
            // infer this from synthetic held pointers or from a remotely carried cube.
            var pointed = allowPointedCube && !actual ? ExactPointedCubeInput(item, sync) : null;
            bool permitted = allowPointedCube
                ? ShouldAllowCubeScalarAction(item != null && item.sold, session, actual, pointed != null, InteractionContext.Suppressed)
                : ShouldAllowHeldScalarAction(session, actual, InteractionContext.Suppressed);
            if (!permitted || item == null) return false;
            state = new HeldScalarBefore { Item = item, Amount = item.amount, Captured = true, PointedBy = pointed };
            return true;
        }

        internal static bool IsQualifiedJar(ShipItem item)
            => _jarScalarReady && _fJarItem != null && item != null && item.GetComponent(_fJarItem.DeclaringType) != null;

        private static bool BeforeJarHeldAction(Component __instance, out HeldScalarBefore __state)
        {
            __state = default;
            if (!_jarScalarReady || !SyncEnabled) return true;
            try
            {
                if (!BeforeHeldScalarAction(_fJarItem.GetValue(__instance) as ShipItem, out __state)) return false;
                if (!__state.Captured || ItemSync.Instance?.HasConfirmedKeepsakeHand(__state.Item) == true) return true;
                // Release creates a locally catchable swarm; do not produce it from a
                // shared jar whose optimistic pickup may still be refused by the leader.
                // A confirmed hand can continue catching/releasing while its scalar reports travel.
                __state = default;
                NotificationUi.instance?.ShowNotification("Wait for the pickup to be confirmed.");
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Firefly jar held action: " + e.Message);
                return ItemSync.Instance?.IsSessionActive != true;
            }
        }

        private static bool BeforeCubeHeldAction(ShipItem __instance, out HeldScalarBefore __state)
        {
            __state = default;
            // AdornoItem checks sold before the colour branch. Unsold items must
            // reach ShipItem.OnAltActivate and the native shop purchase unchanged.
            if (!_cubeScalarReady || !SyncEnabled || __instance == null || !__instance.sold) return true;
            try
            {
                // AdornoItem.OnAltActivate also delegates jar capture, which is already
                // handled by BeforeJarHeldAction. Other adornments retain native behavior.
                if (__instance.GetComponentInChildren(_cubeType, true) == null) return true;
                return BeforeHeldScalarAction(__instance, out __state, allowPointedCube: true);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Cube held action: " + e.Message); return true; }
        }

        private static void AfterHeldScalarAction(HeldScalarBefore __state)
        {
            if (!__state.Captured) return;
            try
            {
                var sync = ItemSync.Instance;
                var item = __state.Item;
                bool actual = SyncEnabled && sync?.IsSessionActive == true && item != null && !InteractionContext.Suppressed &&
                    (ReferenceEquals(sync.LocalHeldItem, item) && item.held != null && ReferenceEquals(item.held.GetHeldItem(), item) ||
                     __state.PointedBy != null && ReferenceEquals(ExactPointedCubeInput(item, sync), __state.PointedBy));
                if (item != null && ShouldPublishHeldScalarAction(__state.Captured, actual, __state.Amount, item.amount))
                    // The existing reliable State request records a pending revision gate.
                    // Old host echoes cannot erase input; the latest authoritative reply (even
                    // a refusal) still reconciles. Do not blanket-ignore canonical scalar state.
                    sync.NotifyItemStateChanged(item, "keepsake held amount");
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Held amount publication: " + e.Message); }
        }

        public static void Reset()
        {
            KeepsakesFireflyVisual.Clear();
            _applying = false;
            _pendingStates.Clear();
            _nextPendingPoll = 0f;
            _netAttached.Clear();
            _espBufferPool.Clear();
            _espSujetarArgs[0] = null;
            _espSujetarArgs[1] = null;
            _lastHeightPost = null;
            _pendingHeightPost = null;
            _lastSentHeight = float.NaN;
            _nextHeightSendAt = 0f;
        }

        public static bool IsLanternPost(ShipItem item)
        {
            if (!SyncEnabled || item == null || _soporteLamparaType == null || _fEsPoste == null) return false;
            try { return _soporteLamparaType.IsInstanceOfType(item) && (bool)_fEsPoste.GetValue(item); }
            catch { return false; }
        }

        /// <summary>Updates lantern post geometry when remote state changes its height scalar.</summary>
        public static void OnScalarStateApplied(ShipItem item)
        {
            if (!SyncEnabled || item == null || _soporteLamparaType == null || _fEsPoste == null || _mAplicarAlto == null) return;
            try
            {
                if (_soporteLamparaType.IsInstanceOfType(item) && (bool)_fEsPoste.GetValue(item))
                    _mAplicarAlto.Invoke(item, null);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] OnScalarStateApplied: " + e.Message); }
        }

        private static int IdOf(Component c)
        {
            var sp = c != null ? c.GetComponent<SaveablePrefab>() : null;
            return sp != null ? sp.instanceId : 0;
        }

        private static void PostEspaderoClick(ShipItem __instance, PickupableItem __0, bool __result)
        {
            try
            {
                if (_applying || !Active || !__result || __instance == null || !(__0 is ShipItem item)) return;
                var arr = _fPuestas?.GetValue(__instance) as ShipItem[];
                int slot = arr != null ? Array.IndexOf(arr, item) : -1;
                if (slot < 0) return;
                int hid = IdOf(__instance), iid = IdOf(item);
                if (hid == 0 || iid == 0) return;
                SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.RackAttach, HolderInstanceId = hid, ItemInstanceId = iid, Slot = (sbyte)slot },
                    ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostEspaderoClick: " + e.Message); }
        }

        private struct EspSnapshot
        {
            public ShipItem[] Buffer;
            public int Count;
        }

        private static ShipItem[] RentEspBuffer(int length)
        {
            while (_espBufferPool.Count > 0)
            {
                var buf = _espBufferPool.Pop();
                if (buf.Length >= length) return buf;
            }
            return new ShipItem[length];
        }

        private static void ReturnEspBuffer(ShipItem[] buf, int count)
        {
            if (buf == null) return;
            if (count > 0) Array.Clear(buf, 0, Math.Min(count, buf.Length));
            if (_espBufferPool.Count < 8) _espBufferPool.Push(buf);
        }

        private static void PreEspaderoLateUpdate(ShipItem __instance, out EspSnapshot __state)
        {
            __state = default;
            try
            {
                if (!Active || __instance == null || _fPuestas == null) return;
                var arr = _fPuestas.GetValue(__instance) as ShipItem[];
                if (arr == null) return;
                var items = ItemSync.Instance;
                bool any = false;
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i] == null) continue;
                    if (ShouldDetachRemoteHeld(items, arr[i]))
                    {
                        try
                        {
                            if (_mEspSujetar != null)
                            {
                                _espSujetarArgs[0] = arr[i];
                                _espSujetarArgs[1] = BoxFalse;
                                try { _mEspSujetar.Invoke(null, _espSujetarArgs); }
                                finally { _espSujetarArgs[0] = null; }
                            }
                        }
                        catch { }
                        arr[i] = null;
                        continue;
                    }
                    any = true;
                }
                if (any)
                {
                    var buf = RentEspBuffer(arr.Length);
                    Array.Copy(arr, buf, arr.Length);
                    __state = new EspSnapshot { Buffer = buf, Count = arr.Length };
                }
            }
            catch { __state = default; }
        }

        private static void PostEspaderoLateUpdate(ShipItem __instance, EspSnapshot __state, Exception __exception)
        {
            try
            {
                if (__exception != null || _applying || !Active || __instance == null || __state.Buffer == null || _fPuestas == null) return;
                var arr = _fPuestas.GetValue(__instance) as ShipItem[];
                if (arr == null) return;
                int hid = IdOf(__instance);
                if (hid == 0) return;
                int n = Math.Min(__state.Count, arr.Length);
                for (int i = 0; i < n; i++)
                {
                    var prev = __state.Buffer[i];
                    if (prev != null && arr[i] == null)
                        SendDetach(hid, IdOf(prev), (sbyte)i);
                }
            }
            catch { }
            finally
            {
                ReturnEspBuffer(__state.Buffer, __state.Count);
            }
        }

        private static void PostSoporteClick(ShipItem __instance, PickupableItem __0, bool __result)
        {
            try
            {
                if (_applying || !Active || !__result || __instance == null || !(__0 is ShipItem item)) return;
                int hid = IdOf(__instance), iid = IdOf(item);
                if (hid == 0 || iid == 0) return;
                SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.RackAttach, HolderInstanceId = hid, ItemInstanceId = iid, Slot = 0 },
                    ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostSoporteClick: " + e.Message); }
        }

        private static void PreSoporteLateUpdate(ShipItem __instance, out ShipItem __state)
        {
            __state = null;
            try
            {
                if (!Active || __instance == null || _fPuesto == null) return;
                var placed = _fPuesto.GetValue(__instance) as ShipItem;
                if (placed != null && ShouldDetachRemoteHeld(ItemSync.Instance, placed))
                {
                    try { _mSopFijar?.Invoke(null, new object[] { placed, false }); } catch { }
                    _fPuesto.SetValue(__instance, null);
                    return;
                }
                __state = placed;
            }
            catch { __state = null; }
        }

        private static void PostSoporteLateUpdate(ShipItem __instance, ShipItem __state)
        {
            try
            {
                if (_applying || !Active || __instance == null || __state == null || _fPuesto == null) return;
                if (_fPuesto.GetValue(__instance) == null)
                    SendDetach(IdOf(__instance), IdOf(__state), 0);
            }
            catch { }
        }

        private static void PostLamparaClick(ShipItem __instance, PickupableItem __0, bool __result)
        {
            try
            {
                if (_applying || !Active || !__result || __instance == null || !(__0 is ShipItem item)) return;
                int hid = IdOf(__instance), iid = IdOf(item);
                if (hid == 0 || iid == 0) return;
                SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.RackAttach, HolderInstanceId = hid, ItemInstanceId = iid, Slot = 0 },
                    ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostLamparaClick: " + e.Message); }
        }

        private struct LamparaUpdate
        {
            public ShipItem AttachedLamp;
            public float PreviousHeight;
            public bool TrackHeight;
            public bool RemoteHolder;
        }

        private static void PreLamparaLateUpdate(ShipItem __instance, out LamparaUpdate __state)
        {
            __state = default;
            try
            {
                if (!Active || __instance == null) return;
                var items = ItemSync.Instance;
                if (!_applying && __instance.held != null && __instance.sold && items != null &&
                    _fEsPoste != null && (bool)_fEsPoste.GetValue(__instance))
                {
                    __state.RemoteHolder = items.IsRemoteHeld(__instance);
                    __state.TrackHeight = __state.RemoteHolder || items.LocalHeldItem == __instance;
                    __state.PreviousHeight = __instance.amount;
                }

                if (_fLampara == null) return;
                var placed = _fLampara.GetValue(__instance) as ShipItem;
                if (placed != null && ShouldDetachRemoteHeld(items, placed))
                {
                    try { _mLamSujetar?.Invoke(null, new object[] { placed, false }); } catch { }
                    _fLampara.SetValue(__instance, null);
                    return;
                }
                __state.AttachedLamp = placed;
            }
            catch { }
        }

        private static void PostLamparaLateUpdate(ShipItem __instance, LamparaUpdate __state)
        {
            try
            {
                if (_applying || !Active || __instance == null) return;
                if (__state.TrackHeight)
                {
                    if (!__state.PreviousHeight.Equals(__instance.amount))
                    {
                        if (__state.RemoteHolder)
                        {
                            // The mod reads global keys whenever held is set, including on an item puppet.
                            __instance.amount = __state.PreviousHeight;
                            _mAplicarAlto?.Invoke(__instance, null);
                        }
                        else if (_lastHeightPost != __instance || Time.unscaledTime >= _nextHeightSendAt)
                        {
                            ItemSync.Instance?.NotifyItemStateChanged(__instance, "lantern post height");
                            _lastHeightPost = __instance;
                            _lastSentHeight = __instance.amount;
                            _nextHeightSendAt = Time.unscaledTime + HeightSendInterval;
                            _pendingHeightPost = null;
                        }
                        else
                        {
                            _pendingHeightPost = __instance;
                        }
                    }
                    else if (!__state.RemoteHolder && _pendingHeightPost == __instance &&
                             !__instance.amount.Equals(_lastSentHeight))
                    {
                        // Flush the final adjusted height as soon as the player stops pressing the key.
                        ItemSync.Instance?.NotifyItemStateChanged(__instance, "lantern post height");
                        _lastHeightPost = __instance;
                        _lastSentHeight = __instance.amount;
                        _nextHeightSendAt = Time.unscaledTime + HeightSendInterval;
                        _pendingHeightPost = null;
                    }
                }
                else if (_pendingHeightPost == __instance)
                {
                    // A drop already carries the final amount in ItemAction.Drop; avoid a redundant State.
                    _pendingHeightPost = null;
                }

                if (__state.AttachedLamp != null && _fLampara?.GetValue(__instance) == null)
                    SendDetach(IdOf(__instance), IdOf(__state.AttachedLamp), 0);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostLamparaLateUpdate: " + e.Message); }
        }

        private static void SendDetach(int holderId, int itemId, sbyte slot)
        {
            if (holderId == 0) return;
            SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.RackDetach, HolderInstanceId = holderId, ItemInstanceId = itemId, Slot = slot },
                ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
        }

        private static bool ReadEsTesoro(ShipItem item) => _getEsTesoro != null ? _getEsTesoro(item) : (bool)_fEsTesoro.GetValue(item);

        private static void PreAdornoLateUpdate(ShipItem __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (CoopBehaviour.Instance?.PlayingCoop != true || __instance == null || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return;
                __state = ReadEsTesoro(__instance);
            }
            catch { __state = false; }
        }

        private static void PostAdornoLateUpdate(ShipItem __instance, bool __state)
        {
            try
            {
                if (!__state || __instance == null || _applying) return;
                if (ReadEsTesoro(__instance)) return;
                // This player just picked the treasure up (the mod cleared esTesoro and registered it).
                if (Client) ItemSync.Instance?.NotifyClientAuthored(__instance);
                if (Active) SendTreasureTaken(__instance);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostAdornoLateUpdate: " + e.Message); }
        }

        /// <summary>
        /// Items attached by a network RackAttach while their holder's drop may still be in flight keep a grace
        /// window. The window ends early once the item is seen not remote-held (the drop arrived), so a later
        /// pickup by that player detaches immediately instead of fighting ItemSync for the rest of the window.
        /// </summary>
        private static bool ShouldDetachRemoteHeld(ItemSync items, ShipItem item)
        {
            if (items == null || item == null) return false;
            if (!items.IsRemoteHeld(item))
            {
                _netAttached.Remove(item);
                return false;
            }
            if (_netAttached.TryGetValue(item, out float at))
            {
                if (Time.time - at <= RemoteHeldGrace) return false;
                _netAttached.Remove(item);
            }
            return true;
        }

        private static void NoteNetAttach(ShipItem item)
        {
            if (item == null) return;
            if (_netAttached.Count > 64)
            {
                var stale = new System.Collections.Generic.List<ShipItem>();
                foreach (var kv in _netAttached)
                    if (kv.Key == null || Time.time - kv.Value > RemoteHeldGrace) stale.Add(kv.Key);
                foreach (var k in stale) _netAttached.Remove(k);
            }
            _netAttached[item] = Time.time;
        }

        private const float TreasureRadius = 8f;

        // Hidden treasures (Plugin.Poner) spawn on every peer at the same configured spot (instanceId 0, not
        // synced). Whoever picks one up first registers it as a shared item and announces TreasureTaken; the
        // others mark it found in their own config (AdornoItem.alCoger) and remove their local copy, so the
        // crew finds each treasure once.
        private static void SendTreasureTaken(ShipItem item)
        {
            var sp = item.GetComponent<SaveablePrefab>();
            if (sp == null || !CoordSpace.Ready) return;
            Vector3 real = CoordSpace.LocalToReal(item.transform.position);
            SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.TreasureTaken, ItemInstanceId = sp.prefabIndex, X = real.x, Y = real.y, Z = real.z },
                ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
        }

        private static void ApplyTreasureTaken(KeepsakeStateMsg msg)
        {
            if (_adornoType == null || _fEsTesoro == null || !CoordSpace.Ready) return;
            var spot = new Vector3(msg.X, msg.Y, msg.Z);
            foreach (var o in UnityEngine.Object.FindObjectsOfType(_adornoType))
            {
                var a = o as ShipItem;
                if (a == null || !(bool)_fEsTesoro.GetValue(a)) continue;
                var sp = a.GetComponent<SaveablePrefab>();
                if (sp == null || sp.prefabIndex != msg.ItemInstanceId) continue;
                if (Vector3.Distance(CoordSpace.LocalToReal(a.transform.position), spot) > TreasureRadius) continue;
                _fEsTesoro.SetValue(a, false);
                try { (_fAlCoger?.GetValue(null) as Delegate)?.DynamicInvoke(a); }
                catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Treasure found mark: " + (e.InnerException ?? e).Message); }
                UnityEngine.Object.Destroy(a.gameObject);
            }
        }

        private static void PostIncensoAlternar(ShipItem __instance)
        {
            try
            {
                if (_applying || !Active || __instance == null || _pIncensoEncendido == null) return;
                int hid = IdOf(__instance);
                if (hid == 0) return;
                bool lit = (bool)_pIncensoEncendido.GetValue(__instance, null);
                SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.IncenseToggle, HolderInstanceId = hid, Flag = lit },
                    ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostIncensoAlternar: " + e.Message); }
        }

        private static bool PreLlamarTormenta(ref bool __result)
        {
            try
            {
                if (_applying || !Active || !Client) return true;
                var cam = Camera.main;
                if (cam == null || !CoordSpace.Ready) return true;
                Vector3 real = CoordSpace.LocalToReal(cam.transform.position);
                SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.MjolnirStorm, X = real.x, Y = real.y, Z = real.z },
                    ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
                // No local cooldown yet: the host answers with the result and the cooldown starts only on success.
                __result = false;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PreLlamarTormenta: " + e.Message);
                return true;
            }
        }

        private static float ConfigFloat(FieldInfo field, float fallback)
        {
            try
            {
                if (field?.GetValue(null) is BepInEx.Configuration.ConfigEntry<float> entry) return entry.Value;
            }
            catch { }
            return fallback;
        }

        /// <summary>Host: MjolnirItem.LlamarTormenta placed around the summoner instead of the host camera.</summary>
        private static bool SummonStormAt(Vector3 realPos)
        {
            if (!CoordSpace.Ready) return false;
            if (float.IsNaN(realPos.x) || float.IsNaN(realPos.y) || float.IsNaN(realPos.z) ||
                float.IsInfinity(realPos.x) || float.IsInfinity(realPos.y) || float.IsInfinity(realPos.z)) return false;
            Vector3 at = CoordSpace.RealToLocal(realPos);
            WanderingStorm best = null;
            float bestDist = float.MaxValue;
            foreach (var s in UnityEngine.Object.FindObjectsOfType<WanderingStorm>())
            {
                if (s == null) continue;
                Vector3 d = s.transform.position - at;
                d.y = 0f;
                if (d.magnitude < bestDist) { bestDist = d.magnitude; best = s; }
            }
            if (best == null) return false;
            Vector3 wind = global::Wind.currentWind;
            wind.y = 0f;
            Vector3 dir = wind.sqrMagnitude > 0.01f ? wind.normalized : Vector3.forward;
            Vector3 pos = at - dir * (best.GetRadius() + Mathf.Max(0f, ConfigFloat(_fMjDistancia, 0f)));
            pos.y = best.transform.position.y;
            best.transform.position = pos;
            best.active = true;
            return true;
        }

        private static void OnMjolnirResult(bool success)
        {
            if (!success) return;
            try
            {
                if (_fMjProximoUso != null)
                    _fMjProximoUso.SetValue(null, Time.time + ConfigFloat(_fMjEspera, 0f) * 60f);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] OnMjolnirResult: " + e.Message); }
        }

        private static void TryShowRemoteFireflies(KeepsakeStateMsg msg, NetPeer fromPeer)
        {
            if (!FireflyVisualReady || !SessionGateway.IsGameplayConnected() || fromPeer == null ||
                !SessionGateway.IsServerPushInDedicated(fromPeer)) return;
            KeepsakesFireflyVisual.TryShow(msg);
        }

        public static void OnRemote(KeepsakeStateMsg msg, NetPeer fromPeer)
        {
            if (msg == null) return;
            if (msg.Kind == KeepsakeKind.FirefliesReleased)
            {
                TryShowRemoteFireflies(msg, fromPeer);
                return;
            }
            if (!Active) return;
            try
            {
                var items = ItemSync.Instance;
                _applying = true;
                try
                {
                    if (msg.Kind == KeepsakeKind.MjolnirStorm)
                    {
                        if (StormHost && !msg.Flag && msg.HolderInstanceId == 0)
                        {
                            bool ok = false;
                            var at = new Vector3(msg.X, msg.Y, msg.Z);
                            try { ok = SummonStormAt(at); }
                            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Mjolnir storm: " + e.Message); }
                            // The summoner gets the result (cooldown) and the effect; everyone else only the
                            // effect. The storm itself reaches everyone through WeatherStormSync.
                            SessionGateway.Send(new KeepsakeStateMsg { Kind = KeepsakeKind.MjolnirStorm, Flag = ok, HolderInstanceId = 1, X = msg.X, Y = msg.Y, Z = msg.Z },
                                DeliveryMethod.ReliableOrdered);
                            if (ok)
                            {
                                if (StormHost)
                                {
                                    SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.MjolnirStorm, Flag = true, X = msg.X, Y = msg.Y, Z = msg.Z },
                                        ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
                                }
                                PlayStormFx(at);
                            }
                        }
                        else
                        {
                            if (msg.HolderInstanceId == 1) OnMjolnirResult(msg.Flag);
                            if (msg.Flag) PlayStormFx(new Vector3(msg.X, msg.Y, msg.Z));
                        }
                        return;
                    }

                    if (msg.Kind == KeepsakeKind.TreasureTaken)
                    {
                        ApplyTreasureTaken(msg);
                    }
                    else
                    {
                        int pendingKey = msg.Kind == KeepsakeKind.IncenseToggle
                            ? msg.HolderInstanceId
                            : unchecked((msg.HolderInstanceId * 397) ^ ((int)msg.Slot << 20) ^ 0x5A5A);
                        var holder = items?.FindByInstanceId(msg.HolderInstanceId);
                        bool missingItem = msg.Kind == KeepsakeKind.RackAttach &&
                            (items == null || items.FindByInstanceId(msg.ItemInstanceId) == null);
                        if (holder == null || missingItem)
                        {
                            _pendingStates.Receive(pendingKey, msg, Time.unscaledTime, TryApplyPendingState);
                            _nextPendingPoll = 0f;
                        }
                        else
                        {
                            _pendingStates.Remove(pendingKey);
                            ApplyHolderState(msg, holder, items);
                        }
                    }
                }
                finally { _applying = false; }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] OnRemote: " + e.Message);
            }
        }

        private static void ApplyHolderState(KeepsakeStateMsg msg, ShipItem holder, ItemSync items)
        {
            if (msg.Kind == KeepsakeKind.IncenseToggle)
            {
                if (_incensoType != null && _incensoType.IsInstanceOfType(holder) && _pIncensoEncendido != null && _mIncensoAlternar != null)
                {
                    bool cur = (bool)_pIncensoEncendido.GetValue(holder, null);
                    if (cur != msg.Flag) _mIncensoAlternar.Invoke(holder, null);
                }
            }
            else if (msg.Kind == KeepsakeKind.RackAttach)
            {
                var item = items?.FindByInstanceId(msg.ItemInstanceId);
                if (item != null)
                {
                    NoteNetAttach(item);
                    ApplyAttach(holder, item, msg.Slot);
                }
            }
            else if (msg.Kind == KeepsakeKind.RackDetach)
            {
                ApplyDetach(holder, msg.ItemInstanceId, msg.Slot);
            }
        }

        private static void PlayStormFx(Vector3 realPos)
        {
            try
            {
                if (!CoordSpace.Ready) return;
                Vector3 at = CoordSpace.RealToLocal(realPos);
                var cam = Camera.main;
                if (cam == null || Vector3.Distance(cam.transform.position, at) > StormFxRange) return;
                WanderingStorm best = null;
                float bestDist = float.MaxValue;
                foreach (var s in UnityEngine.Object.FindObjectsOfType<WanderingStorm>())
                {
                    if (s == null) continue;
                    float d = Vector3.Distance(s.transform.position, at);
                    if (d < bestDist) { bestDist = d; best = s; }
                }
                // Rayo = lightning around the summoner + thunder (as in single player); thunder alone as fallback.
                if (best != null && _mRayo != null) _mRayo.Invoke(null, new object[] { best, at });
                else _mTrueno?.Invoke(null, new object[] { null });
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] Storm effect: " + (e.InnerException ?? e).Message); }
        }

        /// <summary>Host summoned with its own Mjolnir: show the effect to nearby crew.</summary>
        private static void PostLlamarTormenta(bool __result)
        {
            try
            {
                if (_applying || !__result || !StormHost || !Active || !CoordSpace.Ready) return;
                var cam = Camera.main;
                if (cam == null) return;
                Vector3 real = CoordSpace.LocalToReal(cam.transform.position);
                SessionGateway.SendMod(new KeepsakeStateMsg { Kind = KeepsakeKind.MjolnirStorm, Flag = true, X = real.x, Y = real.y, Z = real.z },
                    ModFeatures.SailorsKeepsakes, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailorsKeepsakesCompat] PostLlamarTormenta: " + e.Message); }
        }


        private static void ApplyAttach(ShipItem holder, ShipItem item, sbyte slot)
        {
            if (_espaderoType != null && _espaderoType.IsInstanceOfType(holder))
            {
                var arr = _fPuestas?.GetValue(holder) as ShipItem[];
                var times = _fDesdeEsp?.GetValue(holder) as float[];
                if (arr != null && slot >= 0 && slot < arr.Length)
                {
                    arr[slot] = item;
                    if (times != null && slot < times.Length) times[slot] = Time.time;
                }
            }
            else if (_soporteType != null && _soporteType.IsInstanceOfType(holder))
            {
                _fPuesto?.SetValue(holder, item);
                _fDesdeSop?.SetValue(holder, Time.time);
            }
            else if (_soporteLamparaType != null && _soporteLamparaType.IsInstanceOfType(holder))
            {
                _fLampara?.SetValue(holder, item);
                if (_fAsa != null && _mAsa != null)
                    _fAsa.SetValue(holder, _mAsa.Invoke(null, new object[] { item }));
                _fDesdeLam?.SetValue(holder, Time.time);
            }
        }

        private static void ApplyDetach(ShipItem holder, int itemId, sbyte slot)
        {
            if (_espaderoType != null && _espaderoType.IsInstanceOfType(holder))
            {
                var arr = _fPuestas?.GetValue(holder) as ShipItem[];
                if (arr != null && slot >= 0 && slot < arr.Length && arr[slot] != null && (itemId == 0 || IdOf(arr[slot]) == itemId))
                {
                    try { _mEspSujetar?.Invoke(null, new object[] { arr[slot], false }); } catch { }
                    arr[slot] = null;
                }
            }
            else if (_soporteType != null && _soporteType.IsInstanceOfType(holder))
            {
                var placed = _fPuesto?.GetValue(holder) as ShipItem;
                if (placed != null && (itemId == 0 || IdOf(placed) == itemId))
                {
                    try { _mSopFijar?.Invoke(null, new object[] { placed, false }); } catch { }
                    _fPuesto?.SetValue(holder, null);
                }
            }
            else if (_soporteLamparaType != null && _soporteLamparaType.IsInstanceOfType(holder))
            {
                var placed = _fLampara?.GetValue(holder) as ShipItem;
                if (placed != null && (itemId == 0 || IdOf(placed) == itemId))
                {
                    try { _mLamSujetar?.Invoke(null, new object[] { placed, false }); } catch { }
                    _fLampara?.SetValue(holder, null);
                }
            }
        }
    }
}
