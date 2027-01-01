using System;
using System.Collections;
using System.Collections.Generic;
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
    /// HMS Leopard (com.winter.leopard) adds the HMS Leopard ship (sceneIndex 207) and its cutter (212).
    /// Base hull physics, sails, winches, anchor, mooring and damage sync natively through SailwindCoop.
    /// This adapter synchronizes Leopard's custom controls and enables multi-instance dynamic clones (#10000+):
    /// - Ship's bell (LeopardBellInteract)
    /// - Gunport deck groups (Gunports lower/upper/quarter + overflows/water masks/interior triggers)
    /// - Cannons and carriages (push/pull, ready state, single &amp; broadside firing, per-clone walkCol)
    /// - Cutter launch, hoist, 10 Hz NetTransform pose streaming &amp; rowing (dedicated cutter per clone)
    /// - Per-clone sail force, shipyard discharge/sail angles, bowsprit ropes, mainmast pulleys &amp; interior audio
    /// </summary>
    public static class LeopardCompat
    {
        public const string Guid = "com.winter.leopard";
        private const string AssemblyName = "Leopard";
        private const ushort CanonicalBoatIndex = 207;
        private const string CanonicalHullName = "BOAT LEOPARD (207)(Clone)";
        private const string ClonedHullPrefix = "BOAT LEOPARD (207)(Clone)_CoopClone_";
        private const string ClonedCutterPrefix = "BOAT CUTTER (212)(Clone)_CoopClone_";

        private const float CutterSendInterval = 0.1f;
        private const float CutterKeepaliveSeconds = 1.0f;
        private const float CutterMinPosDeltaSq = 0.0004f;
        private const float CutterMinRotDeltaDeg = 0.5f;

        private static NetClock Clock => CoopBehaviour.Instance?.SessionClock;
        private static bool Host => SessionGateway.IsHostOrBubbleLeader();
        private static bool ClientActive => SyncEnabled && SessionGateway.CanReceiveModState() &&
            !Host && SessionGateway.HasRemoteModFeature(ModFeatures.Leopard);
        private static bool Active => SyncEnabled && SessionGateway.CanReceiveModState() &&
            (Host || SessionGateway.HasRemoteModFeature(ModFeatures.Leopard));

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        // Reflected types & members
        private static FieldInfo _fShip;
        private static FieldInfo _fBoat;
        private static FieldInfo _fCutterPrefab;
        private static FieldInfo _fEmbarkLeopard;
        private static FieldInfo _fCutterActive;

        private static FieldInfo _fRecursive;
        private static FieldInfo _fLowerGunports;
        private static FieldInfo _fUpperGunports;
        private static FieldInfo _fQuarterGunports;
        private static FieldInfo _fOverflows;
        private static MethodInfo _mToggleOverflows;
        private static MethodInfo _mToggleAudio;

        private static Type _bellType;
        private static Type _cannonType;
        private static Type _carriageType;
        private static Type _cutterCtrlType;
        private static Type _cutterRopeType;
        private static Type _oarType;
        private static Type _bowspritRopesType;
        private static Type _pulleyCtrlType;
        private static Type _carriageGunportType;
        private static FieldInfo _fCarriageGunportRef;

        private static MethodInfo _mBellActivate;
        private static MethodInfo _mCannonActivate;
        private static MethodInfo _mCannonUpdate;
        private static MethodInfo _mCannonFire;
        private static MethodInfo _mCannonFireAll;
        private static FieldInfo _fCannonReady;
        private static FieldInfo _fCannonFiring;
        private static FieldInfo _fCannonPort;

        private static MethodInfo _mCarriageActivate;
        private static MethodInfo _mCarriageMove;
        private static MethodInfo _mCarriageMoveAll;
        private static FieldInfo _fCarriageMoving;
        private static FieldInfo _fCarriagePort;
        private static FieldInfo _fCarriageDeck;
        private static FieldInfo _fCarriageCannon;

        private static MethodInfo _mCutterActivate;
        private static MethodInfo _mCutterRopeActivate;

        private static MethodInfo _mOarAwake;
        private static MethodInfo _mOarActivate;
        private static MethodInfo _mOarExtraLateUpdate;
        private static MethodInfo _mOarSetOars;
        private static FieldInfo _fOarRb;
        private static FieldInfo _fOarForce;
        private static FieldInfo _fOarTurn;
        private static FieldInfo _fOarLeft;
        private static FieldInfo _fOarRight;
        private static FieldInfo _fOarPaddles;
        private static FieldInfo _fOarOutline;
        private static FieldInfo _fOarTime;
        private static FieldInfo _fOarTimeInc;
        private static FieldInfo _fOarFwdAngle;
        private static FieldInfo _fOarUpAngle;
        private static FieldInfo _fBtnStickyBy;
        private static FieldInfo _fBtnIsClicked;
        private static FieldInfo _fBoatHorizonCooldown;

        private static MethodInfo _mBowspritSetup;
        private static MethodInfo _mPulleyAwake;
        private static MethodInfo _mPulleySetup;
        private static FieldInfo _fPulleySetup;
        private static FieldInfo _fPulleySail;
        private static FieldInfo _fPulleyLeftAtt;
        private static FieldInfo _fPulleyRightAtt;
        private static FieldInfo _fPulleyLastDist;

        private sealed class ShipContext
        {
            public ushort BoatIndex;
            public bool IsClone => BoatIndex != CanonicalBoatIndex;
            public GameObject Ship;
            public GameObject WalkCol;
            public Component[] Cannons = Array.Empty<Component>();
            public Component[] Carriages = Array.Empty<Component>();
            public List<Transform> LowerGunports;
            public List<Transform> UpperGunports;
            public List<Transform> QuarterGunports;
            public List<GameObject> Overflows;

            public GameObject Cutter;
            public GameObject CutterWalkCol;
            public bool CutterActive;
            public readonly LeopardCutterOrder CutterOrder = new LeopardCutterOrder();
            // A confirmed lifecycle may arrive before the cutter body itself can be constructed.
            public readonly LeopardCutterProjection CutterProjection = new LeopardCutterProjection();
            public bool WasSimulator;
            public uint SimulationTransfer;
            public ulong CutterLastWireTick;
            public float NextCutterProjectionAt;
            public readonly NetTransform CutterNet = new NetTransform();
            public readonly PlayerPlaybackClock CutterPlayback = new PlayerPlaybackClock();
            public long CutterLatestTick = long.MinValue;
            public Transform SlavedCutterBody;
            public Rigidbody SlavedCutterRb;
            public bool SlavedCutterPrevKinematic;
            public RigidbodyInterpolation SlavedCutterPrevInterp;
            public float CutterSendAccum;
            public Vector3 CutterLastSentPos;
            public Quaternion CutterLastSentRot = Quaternion.identity;
            public float CutterLastSentAt = float.NegativeInfinity;
            public bool CutterHasSentPose;

            public byte LastLocalOarMask;
            public byte RemoteOarMask;
            public bool RemoteOarsShown;
            public byte HostLocalOarMask;
            public readonly Dictionary<uint, byte> HostRemoteOars = new Dictionary<uint, byte>();
            public byte HostCombinedOarMask;

            public bool HostSnapshotSent;
        }

        // Per-vessel state keyed by canonical boat index (207 or clone sceneIndex >= 10000).
        private static readonly Dictionary<ushort, ShipContext> _ships = new Dictionary<ushort, ShipContext>();
        private static readonly Dictionary<Transform, ShipContext> _cutterOwnerByBody = new Dictionary<Transform, ShipContext>();
        private static readonly HashSet<Transform> _slavedCutterBodies = new HashSet<Transform>();
        private static readonly Dictionary<ushort, LeopardStateMsg> _pendingSnapshots = new Dictionary<ushort, LeopardStateMsg>();
        private static readonly Dictionary<ushort, LeopardStateMsg> _pendingCutterStates = new Dictionary<ushort, LeopardStateMsg>();
        private static readonly List<ushort> _removeScratch = new List<ushort>();
        private static readonly List<ShipContext> _tickScratch = new List<ShipContext>();

        private static bool _applying;
        private static int _lastFireAllFrame = -1;
        private static int _shiftKTargetFrame = -1;
        private static ShipContext _shiftKTarget;

        private static bool IsClonedLeopardName(string name) =>
            !string.IsNullOrEmpty(name) && name.StartsWith(ClonedHullPrefix, StringComparison.Ordinal);

        private static bool IsClonedCutterName(string name) =>
            !string.IsNullOrEmpty(name) && name.StartsWith(ClonedCutterPrefix, StringComparison.Ordinal);

        private static bool IsLeopardHullName(string name) =>
            string.Equals(name, CanonicalHullName, StringComparison.Ordinal) || IsClonedLeopardName(name);

        private static ushort NormalizeBoat(ushort boatIndex) => boatIndex == 0 ? CanonicalBoatIndex : boatIndex;
        private static ushort WireBoat(ushort boatIndex) => boatIndex == CanonicalBoatIndex ? (ushort)0 : boatIndex;

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                if (asm == null) return;

                var patchesType = asm.GetType("Leopard.Patches");
                var gunportsType = asm.GetType("Leopard.Controllers.Gunports");
                _bellType = asm.GetType("Leopard.Controllers.LeopardBellInteract");
                _cannonType = asm.GetType("Leopard.Controllers.CannonController");
                _carriageType = asm.GetType("Leopard.Controllers.CarriageController");
                _cutterCtrlType = asm.GetType("Leopard.Controllers.CutterController");
                _cutterRopeType = asm.GetType("Leopard.Controllers.CutterRopeController");
                _oarType = asm.GetType("Leopard.Controllers.OarController");
                _bowspritRopesType = asm.GetType("Leopard.Controllers.BowspritRopes");
                _pulleyCtrlType = asm.GetType("Leopard.Controllers.PulleyController");
                _carriageGunportType = AccessTools.TypeByName("LeopardBridge.CarriageGunport");
                _fCarriageGunportRef = _carriageGunportType != null ? AccessTools.Field(_carriageGunportType, "gunport") : null;

                if (patchesType == null || gunportsType == null || _cannonType == null ||
                    _carriageType == null || _cutterCtrlType == null || _cutterRopeType == null || _oarType == null)
                    return;

                _fShip = AccessTools.Field(patchesType, "ship");
                _fBoat = AccessTools.Field(patchesType, "boat");
                _fCutterPrefab = AccessTools.Field(patchesType, "cutter");
                _fEmbarkLeopard = AccessTools.Field(patchesType, "embarkLeopard");
                _fCutterActive = AccessTools.Field(patchesType, "cutterActive");

                _fRecursive = AccessTools.Field(gunportsType, "recursive");
                _fLowerGunports = AccessTools.Field(gunportsType, "lowerGunports");
                _fUpperGunports = AccessTools.Field(gunportsType, "upperGunports");
                _fQuarterGunports = AccessTools.Field(gunportsType, "quarterGunports");
                _fOverflows = AccessTools.Field(gunportsType, "overflows");
                _mToggleOverflows = AccessTools.Method(gunportsType, "ToggleOverflows", Type.EmptyTypes);
                _mToggleAudio = AccessTools.Method(gunportsType, "ToggleAudio", new[] { typeof(string) });

                _mBellActivate = _bellType != null ? AccessTools.Method(_bellType, "OnActivate", new[] { typeof(GoPointer) }) : null;

                _mCannonActivate = AccessTools.Method(_cannonType, "OnActivate", Type.EmptyTypes);
                _mCannonUpdate = AccessTools.Method(_cannonType, "Update", Type.EmptyTypes);
                _mCannonFire = AccessTools.Method(_cannonType, "Fire", Type.EmptyTypes);
                _mCannonFireAll = AccessTools.Method(_cannonType, "FireAll", Type.EmptyTypes);
                _fCannonReady = AccessTools.Field(_cannonType, "ready");
                _fCannonFiring = AccessTools.Field(_cannonType, "firing");
                _fCannonPort = AccessTools.Field(_cannonType, "port");

                _mCarriageActivate = AccessTools.Method(_carriageType, "OnActivate", Type.EmptyTypes);
                _mCarriageMove = AccessTools.Method(_carriageType, "Move", Type.EmptyTypes);
                _mCarriageMoveAll = AccessTools.Method(_carriageType, "MoveAll", Type.EmptyTypes);
                _fCarriageMoving = AccessTools.Field(_carriageType, "moving");
                _fCarriagePort = AccessTools.Field(_carriageType, "port");
                _fCarriageDeck = AccessTools.Field(_carriageType, "deck");
                _fCarriageCannon = AccessTools.Field(_carriageType, "cannon");

                _mCutterActivate = AccessTools.Method(_cutterCtrlType, "OnActivate", new[] { typeof(GoPointer) });
                _mCutterRopeActivate = AccessTools.Method(_cutterRopeType, "OnActivate", Type.EmptyTypes);

                _mOarAwake = AccessTools.Method(_oarType, "Awake", Type.EmptyTypes);
                _mOarActivate = AccessTools.Method(_oarType, "OnActivate", new[] { typeof(GoPointer) });
                _mOarExtraLateUpdate = AccessTools.Method(_oarType, "ExtraLateUpdate", Type.EmptyTypes);
                _mOarSetOars = AccessTools.Method(_oarType, "SetOars", new[] { typeof(bool) });
                _fOarRb = AccessTools.Field(_oarType, "rigidbody");
                _fOarForce = AccessTools.Field(_oarType, "forceAmount");
                _fOarTurn = AccessTools.Field(_oarType, "turnForce");
                _fOarLeft = AccessTools.Field(_oarType, "leftOar");
                _fOarRight = AccessTools.Field(_oarType, "rightOar");
                _fOarPaddles = AccessTools.Field(_oarType, "paddles");
                _fOarOutline = AccessTools.Field(_oarType, "outline");
                _fOarTime = AccessTools.Field(_oarType, "time");
                _fOarTimeInc = AccessTools.Field(_oarType, "timeIncrease");
                _fOarFwdAngle = AccessTools.Field(_oarType, "forwardAngle");
                _fOarUpAngle = AccessTools.Field(_oarType, "upAngle");
                _fBtnStickyBy = AccessTools.Field(typeof(GoPointerButton), "stickyClickedBy");
                _fBtnIsClicked = AccessTools.Field(typeof(GoPointerButton), "isClicked");
                _fBoatHorizonCooldown = AccessTools.Field(typeof(BoatHorizon), "updateCooldown");

                _mBowspritSetup = _bowspritRopesType != null ? AccessTools.Method(_bowspritRopesType, "Setup", Type.EmptyTypes) : null;
                _mPulleyAwake = _pulleyCtrlType != null ? AccessTools.Method(_pulleyCtrlType, "Awake", Type.EmptyTypes) : null;
                _mPulleySetup = _pulleyCtrlType != null ? AccessTools.Method(_pulleyCtrlType, "Setup", Type.EmptyTypes) : null;
                _fPulleySetup = _pulleyCtrlType != null ? AccessTools.Field(_pulleyCtrlType, "setup") : null;
                _fPulleySail = _pulleyCtrlType != null ? AccessTools.Field(_pulleyCtrlType, "sail") : null;
                _fPulleyLeftAtt = _pulleyCtrlType != null ? AccessTools.Field(_pulleyCtrlType, "leftAtt") : null;
                _fPulleyRightAtt = _pulleyCtrlType != null ? AccessTools.Field(_pulleyCtrlType, "rightAtt") : null;
                _fPulleyLastDist = _pulleyCtrlType != null ? AccessTools.Field(_pulleyCtrlType, "lastDistance") : null;

                _syncEnabled = _fShip != null && _fBoat != null && _fCutterActive != null &&
                              _mCannonFire != null && _mCarriageMove != null && _mOarExtraLateUpdate != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo("[LeopardCompat] HMS Leopard detected; multi-ship & cutter sync enabled.");
                else
                    Plugin.Logger.LogWarning("[LeopardCompat] HMS Leopard detected, but required members did not resolve.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[LeopardCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!_syncEnabled) return;
            try
            {
                if (_mBellActivate != null)
                    harmony.Patch(_mBellActivate, postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostBellActivate)));
                harmony.Patch(AccessTools.Method(typeof(GPButtonTrapdoor), "OnActivate", Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreTrapdoorActivate)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostTrapdoorActivate)));

                if (_mCarriageActivate != null)
                    harmony.Patch(_mCarriageActivate, prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCarriageActivate)));
                harmony.Patch(_mCarriageMove,
                    prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCarriageMove)),
                    postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostCarriageMove)),
                    finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndCarriageScope)));

                if (_mCannonActivate != null)
                    harmony.Patch(_mCannonActivate,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCannonActivate)),
                        finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndScopedShipOnly)));
                if (_mCannonUpdate != null)
                    harmony.Patch(_mCannonUpdate,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCannonUpdate)),
                        finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndScopedShipOnly)));
                harmony.Patch(_mCannonFire,
                    prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCannonFire)),
                    postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostCannonFire)),
                    finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndCannonFireScope)));

                if (_mCutterActivate != null)
                    harmony.Patch(_mCutterActivate,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCutterLaunch)),
                        postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostCutterToggle)));
                if (_mCutterRopeActivate != null)
                    harmony.Patch(_mCutterRopeActivate,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCutterHoist)),
                        postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostCutterToggle)));

                if (_mOarAwake != null)
                    harmony.Patch(_mOarAwake, prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCloneOarAwake)) { priority = Priority.First });
                if (_mOarActivate != null)
                    harmony.Patch(_mOarActivate, prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreOarActivate)));
                harmony.Patch(_mOarExtraLateUpdate,
                    postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostOarExtraLateUpdate)));

                // Multi-instance clone parity patches (so cloned HMS Leopards behave identically to canonical #207).
                var mSailApplyForce = AccessTools.Method(typeof(Sail), "ApplyForce", Type.EmptyTypes);
                if (mSailApplyForce != null)
                    harmony.Patch(mSailApplyForce, prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCloneSailApplyForce)) { priority = Priority.First });

                var mDischarge = AccessTools.Method(typeof(Shipyard), "DischargeShip", Type.EmptyTypes);
                if (mDischarge != null)
                    harmony.Patch(mDischarge, prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCloneDischargeShip)) { priority = Priority.Last });

                var mSailCol = AccessTools.Method(typeof(ShipyardSailColChecker), "OnTriggerEnter", new[] { typeof(Collider) });
                if (mSailCol != null)
                    harmony.Patch(mSailCol, postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostCloneSailAngle)));

                var mWinchAttach = AccessTools.Method(typeof(GPButtonRopeWinch), "AttachToController", new[] { typeof(RopeController) });
                if (mWinchAttach != null)
                    harmony.Patch(mWinchAttach,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreWinchAttachScope)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndScopedShipOnly)));

                if (_mBowspritSetup != null)
                    harmony.Patch(_mBowspritSetup,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreComponentShipScope)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndScopedShipOnly)));
                if (_mPulleyAwake != null)
                    harmony.Patch(_mPulleyAwake,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreComponentShipScope)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(LeopardCompat), nameof(PostClonePulleyAwake)),
                        finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndScopedShipOnly)));
                if (_mPulleySetup != null)
                    harmony.Patch(_mPulleySetup,
                        prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreComponentShipScope)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(LeopardCompat), nameof(EndScopedShipOnly)));

                var mInteriorExit = AccessTools.Method(typeof(InteriorEffectsTrigger), "OnTriggerExit", new[] { typeof(Collider) });
                if (mInteriorExit != null)
                    harmony.Patch(mInteriorExit, prefix: new HarmonyMethod(typeof(LeopardCompat), nameof(PreCloneInteriorExit)) { priority = Priority.First });
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[LeopardCompat] Patching threw: " + e.Message);
            }
        }

        public static bool IsSlaved(Transform body) => body != null && _slavedCutterBodies.Contains(body);

        internal static void OnCloneCreated(int cloneSceneIndex, GameObject clonedBody)
        {
            if (!_syncEnabled || clonedBody == null || !IsClonedLeopardName(clonedBody.name)) return;
            if (cloneSceneIndex <= 0 || cloneSceneIndex >= ushort.MaxValue) return;
            try
            {
                var ctx = GetOrBuildShipContext((ushort)cloneSceneIndex, clonedBody);
                if (ctx != null)
                {
                    ResetCloneTransientState(ctx);
                    ReplayPending(ctx);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LeopardCompat] OnCloneCreated: " + e.Message);
            }
        }

        private static void ResetCloneTransientState(ShipContext ctx)
        {
            if (ctx?.Ship == null || !ctx.IsClone) return;
            // Prototype capture may happen while #207 has its cutter deployed or cannons mid-recoil.
            ctx.CutterActive = false;
            var rowboat = ctx.Ship.transform.Find("boat leopard/structure_container/Wooden Rowboat");
            var rope = ctx.Ship.transform.Find("boat leopard/structure_container/rowboat rope");
            if (rowboat != null) rowboat.gameObject.SetActive(true);
            if (rope != null) rope.gameObject.SetActive(false);

            if (ctx.Cannons != null && _fCannonFiring != null)
            {
                for (int i = 0; i < ctx.Cannons.Length; i++)
                    if (ctx.Cannons[i] != null) _fCannonFiring.SetValue(ctx.Cannons[i], false);
            }
            if (ctx.Carriages != null && _fCarriageMoving != null)
            {
                for (int i = 0; i < ctx.Carriages.Length; i++)
                    if (ctx.Carriages[i] != null) _fCarriageMoving.SetValue(ctx.Carriages[i], false);
            }
        }

        internal static void OnCloneRemoved(int cloneSceneIndex)
        {
            if (cloneSceneIndex <= 0 || cloneSceneIndex >= ushort.MaxValue) return;
            ushort key = (ushort)cloneSceneIndex;
            _pendingSnapshots.Remove(key);
            _pendingCutterStates.Remove(key);
            if (!_ships.TryGetValue(key, out var ctx)) return;
            _ships.Remove(key);
            DestroyCloneCutter(ctx);
        }

        public static void OnAuthorityChanged()
        {
            foreach (var ctx in _ships.Values)
            {
                if (ctx.RemoteOarsShown && ctx.Cutter != null && _oarType != null)
                {
                    try
                    {
                        var oar = ctx.Cutter.GetComponentInChildren(_oarType, true);
                        if (oar != null) _mOarSetOars?.Invoke(oar, new object[] { false });
                    }
                    catch { }
                }
                ReleaseCutterSlave(ctx);
                ctx.HostSnapshotSent = false;
                if (ctx.WasSimulator && ctx.CutterProjection.TryClear())
                    ctx.CutterOrder.Reset();
                ctx.WasSimulator = false;
                ctx.SimulationTransfer = 0;
                ctx.LastLocalOarMask = 0;
                ctx.RemoteOarMask = 0;
                ctx.RemoteOarsShown = false;
                ctx.HostLocalOarMask = 0;
                ctx.HostRemoteOars.Clear();
                ctx.HostCombinedOarMask = 0;
                ctx.CutterSendAccum = 0f;
                ctx.CutterHasSentPose = false;
                ctx.CutterLastSentAt = float.NegativeInfinity;
            }
            _applying = false;
            _lastFireAllFrame = -1;
            _shiftKTargetFrame = -1;
            _shiftKTarget = null;
        }

        public static void Reset()
        {
            OnAuthorityChanged();
            foreach (var ctx in _ships.Values)
                if (ctx.IsClone) DestroyCloneCutter(ctx);
            _ships.Clear();
            _cutterOwnerByBody.Clear();
            _slavedCutterBodies.Clear();
            _pendingSnapshots.Clear();
            _pendingCutterStates.Clear();
        }

        public static void ClearRemoteActor(uint actor)
        {
            if (!Host) return;
            foreach (var ctx in _ships.Values)
            {
                if (ctx.HostRemoteOars.Remove(actor))
                    UpdateHostCombinedOars(ctx);
            }
        }

        private static GameObject FindLeopardRoot(Transform t)
        {
            for (Transform cur = t; cur != null; cur = cur.parent)
                if (IsLeopardHullName(cur.name)) return cur.gameObject;
            return null;
        }

        private static ushort BoatIndexOfRoot(GameObject ship)
        {
            if (ship == null) return 0;
            var so = ship.GetComponent<SaveableObject>();
            if (so != null && so.sceneIndex > 0 && so.sceneIndex < ushort.MaxValue)
                return (ushort)so.sceneIndex;
            return string.Equals(ship.name, CanonicalHullName, StringComparison.Ordinal) ? CanonicalBoatIndex : (ushort)0;
        }

        private static ShipContext TryGetShipContext(Transform member)
        {
            GameObject root = FindLeopardRoot(member);
            if (root == null) return null;
            ushort idx = BoatIndexOfRoot(root);
            return idx != 0 ? GetOrBuildShipContext(idx, root) : null;
        }

        private static ShipContext TryGetShipContext(ushort boatIndex)
        {
            ushort key = NormalizeBoat(boatIndex);
            if (_ships.TryGetValue(key, out var cached) && cached.Ship != null)
                return cached;

            GameObject ship = null;
            if (key == CanonicalBoatIndex)
            {
                ship = _fShip?.GetValue(null) as GameObject;
            }
            else
            {
                var so = DynamicBoatCloneManager.RegisteredObject(key);
                if (so != null && IsClonedLeopardName(so.gameObject.name))
                    ship = so.gameObject;
            }
            return ship != null ? GetOrBuildShipContext(key, ship) : null;
        }

        private static ShipContext GetOrBuildShipContext(ushort boatIndex, GameObject ship)
        {
            if (ship == null) return null;
            if (_ships.TryGetValue(boatIndex, out var existing))
            {
                if (ReferenceEquals(existing.Ship, ship)) return existing;
                if (existing.IsClone) DestroyCloneCutter(existing);
                else ReleaseCutterSlave(existing);
            }

            var ctx = new ShipContext
            {
                BoatIndex = boatIndex,
                Ship = ship,
                WalkCol = boatIndex == CanonicalBoatIndex
                    ? _fEmbarkLeopard?.GetValue(null) as GameObject
                    : ship.GetComponent<BoatRefs>()?.walkCol?.gameObject,
            };

            var cannonsRoot = ship.transform.Find("boat leopard/structure_container/CANNONS");
            if (cannonsRoot != null)
            {
                var cannons = new List<Component>(60);
                var carriages = new List<Component>(60);
                for (int d = 0; d < cannonsRoot.childCount; d++)
                {
                    var deck = cannonsRoot.GetChild(d);
                    for (int g = 0; g < deck.childCount; g++)
                    {
                        var gun = deck.GetChild(g);
                        var cannonTr = gun.Find("cannon");
                        var cannon = cannonTr != null ? cannonTr.GetComponent(_cannonType) : null;
                        var carriageTr = cannonTr != null ? cannonTr.Find("carriage") : null;
                        var carriage = carriageTr != null ? carriageTr.GetComponent(_carriageType) : null;
                        if (cannon != null && carriage != null)
                        {
                            cannons.Add(cannon);
                            carriages.Add(carriage);
                        }
                    }
                }
                ctx.Cannons = cannons.ToArray();
                ctx.Carriages = carriages.ToArray();
            }

            if (boatIndex == CanonicalBoatIndex)
            {
                ctx.LowerGunports = _fLowerGunports?.GetValue(null) as List<Transform>;
                ctx.UpperGunports = _fUpperGunports?.GetValue(null) as List<Transform>;
                ctx.QuarterGunports = _fQuarterGunports?.GetValue(null) as List<Transform>;
                ctx.Overflows = _fOverflows?.GetValue(null) as List<GameObject>;
                ctx.Cutter = _fBoat?.GetValue(null) as GameObject;
                if (ctx.Cutter != null) _cutterOwnerByBody[ctx.Cutter.transform] = ctx;
                ctx.CutterActive = _fCutterActive != null && (bool)_fCutterActive.GetValue(null);
            }
            else
            {
                ctx.LowerGunports = new List<Transform>();
                ctx.UpperGunports = new List<Transform>();
                ctx.QuarterGunports = new List<Transform>();
                ctx.Overflows = new List<GameObject>();
                var hull = ship.transform.Find("boat leopard");
                if (hull != null)
                {
                    for (int i = 0; i < hull.childCount; i++)
                    {
                        var ch = hull.GetChild(i);
                        if (ch.name.IndexOf("gunport", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (ch.name.IndexOf("lower", StringComparison.OrdinalIgnoreCase) >= 0) ctx.LowerGunports.Add(ch);
                        if (ch.name.IndexOf("upper", StringComparison.OrdinalIgnoreCase) >= 0) ctx.UpperGunports.Add(ch);
                        if (ch.name.IndexOf("quarter", StringComparison.OrdinalIgnoreCase) >= 0) ctx.QuarterGunports.Add(ch);
                    }
                }
                string[] overflowNames =
                {
                    "overflow particles lower 1", "overflow particles lower 2", "overflow particles lower 3", "overflow particles lower 4",
                    "overflow particles upper 1", "overflow particles upper 2", "overflow particles upper 3", "overflow particles upper 4", "overflow particles upper 5",
                };
                for (int i = 0; i < overflowNames.Length; i++)
                {
                    var ov = ship.transform.Find(overflowNames[i]);
                    if (ov != null) ctx.Overflows.Add(ov.gameObject);
                }
            }

            _ships[boatIndex] = ctx;
            return ctx;
        }

        private static GameObject EnsureCutter(ShipContext ctx)
        {
            if (ctx == null) return null;
            if (!ctx.IsClone)
            {
                if (ctx.Cutter == null)
                {
                    ctx.Cutter = _fBoat?.GetValue(null) as GameObject;
                    if (ctx.Cutter != null) _cutterOwnerByBody[ctx.Cutter.transform] = ctx;
                }
                return ctx.Cutter;
            }
            if (ctx.Cutter != null) return ctx.Cutter;

            var prefab = _fCutterPrefab?.GetValue(null) as GameObject;
            Transform shiftingWorld = Refs.shiftingWorld ?? ctx.Ship?.transform.parent;
            if (prefab == null || shiftingWorld == null) return null;

            GameObject cutter = UnityEngine.Object.Instantiate(prefab, shiftingWorld);
            cutter.name = "BOAT CUTTER (212)(Clone)_CoopClone_" + ctx.BoatIndex;
            cutter.SetActive(false);

            var so = cutter.GetComponent<SaveableObject>();
            if (so != null)
            {
                so.sceneIndex = 0;
                so.extraSetting = false;
            }

            Transform wc = cutter.GetComponent<BoatRefs>()?.walkCol ?? cutter.transform.Find("WALK boat cutter");
            if (wc != null)
            {
                wc.name = "WALK boat cutter_CoopClone_" + ctx.BoatIndex;
                Transform walkCols = GameObject.Find("walk cols")?.transform;
                if (walkCols != null) wc.SetParent(walkCols, false);
                int ord = BoatClonePolicy.WalkColliderOrdinal(ctx.BoatIndex);
                wc.localPosition = new Vector3(-400f - ord * 60f, 400f, 100f);
                ctx.CutterWalkCol = wc.gameObject;
            }

            var canonicalCutter = _fBoat?.GetValue(null) as GameObject;
            if (canonicalCutter != null)
            {
                CopyRendererMaterial(canonicalCutter, cutter, "boat cutter/mask");
                CopyRendererMaterial(canonicalCutter, cutter, "WaterObjectInteractionSphereBack");
                CopyRendererMaterial(canonicalCutter, cutter, "WaterObjectInteractionSphereFront");
                CopyRendererMaterial(canonicalCutter, cutter, "water foam");
            }

            var paddlesTr = cutter.transform.Find("boat cutter/structure_container/hull/paddles");
            if (paddlesTr != null && _oarType != null)
            {
                var oar = paddlesTr.GetComponent(_oarType) ?? paddlesTr.gameObject.AddComponent(_oarType);
                if (oar != null)
                {
                    var leftOar = cutter.transform.Find("boat cutter/structure_container/hull/oar left")?.gameObject;
                    var rightOar = cutter.transform.Find("boat cutter/structure_container/hull/oar right")?.gameObject;
                    _fOarRb?.SetValue(oar, cutter.GetComponent<Rigidbody>());
                    _fOarLeft?.SetValue(oar, leftOar);
                    _fOarRight?.SetValue(oar, rightOar);
                    _fOarPaddles?.SetValue(oar, paddlesTr.gameObject);
                    var lm = leftOar?.GetComponent<MeshRenderer>();
                    if (lm != null) lm.enabled = false;
                    var rm = rightOar?.GetComponent<MeshRenderer>();
                    if (rm != null) rm.enabled = false;
                }
            }

            ctx.Cutter = cutter;
            _cutterOwnerByBody[cutter.transform] = ctx;
            return cutter;
        }

        private static void CopyRendererMaterial(GameObject srcRoot, GameObject dstRoot, string relPath)
        {
            var src = srcRoot.transform.Find(relPath)?.GetComponent<MeshRenderer>();
            var dst = dstRoot.transform.Find(relPath)?.GetComponent<MeshRenderer>();
            if (src != null && dst != null) dst.material = src.sharedMaterial ?? src.material;
        }

        private static void DestroyCloneCutter(ShipContext ctx)
        {
            if (ctx == null) return;
            ReleaseCutterSlave(ctx);
            if (ctx.Cutter != null)
            {
                _cutterOwnerByBody.Remove(ctx.Cutter.transform);
                if (ctx.IsClone)
                {
                    var cutterHull = ctx.Cutter.transform.Find("boat cutter");
                    if (cutterHull != null && GameState.currentBoat == cutterHull)
                        CoopBehaviour.Instance?.Teleport?.Request();
                    try { UnityEngine.Object.Destroy(ctx.Cutter); } catch { }
                    ctx.Cutter = null;
                }
            }
            if (ctx.CutterWalkCol != null && ctx.IsClone)
            {
                try { UnityEngine.Object.Destroy(ctx.CutterWalkCol); } catch { }
                ctx.CutterWalkCol = null;
            }
        }

        private static ShipContext ContextOfOar(Component oar)
        {
            if (oar == null) return null;
            for (Transform cur = oar.transform; cur != null; cur = cur.parent)
                if (_cutterOwnerByBody.TryGetValue(cur, out var found)) return found;
            var canon = TryGetShipContext(CanonicalBoatIndex);
            if (canon != null && canon.Cutter != null && oar.transform.IsChildOf(canon.Cutter.transform))
                return canon;
            return null;
        }

        private static bool IsCutterActive(ShipContext ctx) =>
            ctx != null && (ctx.IsClone ? ctx.CutterActive : (_fCutterActive != null && (bool)_fCutterActive.GetValue(null)));

        private static void SetCutterActiveFlag(ShipContext ctx, bool active)
        {
            if (ctx == null) return;
            ctx.CutterActive = active;
            if (!ctx.IsClone) _fCutterActive?.SetValue(null, active);
        }

        private static int IndexOfCannon(ShipContext ctx, Component c)
        {
            if (ctx?.Cannons == null) return -1;
            for (int i = 0; i < ctx.Cannons.Length; i++) if (ReferenceEquals(ctx.Cannons[i], c)) return i;
            return -1;
        }

        private static int IndexOfCarriage(ShipContext ctx, Component c)
        {
            if (ctx?.Carriages == null) return -1;
            for (int i = 0; i < ctx.Carriages.Length; i++) if (ReferenceEquals(ctx.Carriages[i], c)) return i;
            return -1;
        }

        private static int GunportGroupOf(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf("gunport", StringComparison.OrdinalIgnoreCase) < 0) return -1;
            if (name.IndexOf("lower", StringComparison.OrdinalIgnoreCase) >= 0) return 0;
            if (name.IndexOf("upper", StringComparison.OrdinalIgnoreCase) >= 0) return 1;
            if (name.IndexOf("quarter", StringComparison.OrdinalIgnoreCase) >= 0) return 2;
            return -1;
        }

        private static List<Transform> GunportList(ShipContext ctx, int group)
        {
            if (ctx == null) return null;
            if (group == 0) return ctx.LowerGunports;
            if (group == 1) return ctx.UpperGunports;
            if (group == 2) return ctx.QuarterGunports;
            return null;
        }

        private static GPButtonTrapdoor FirstLiveTrapdoor(List<Transform> list)
        {
            if (list == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var tr = list[i];
                if (tr == null) continue;
                var td = tr.GetComponent<GPButtonTrapdoor>();
                if (td != null) return td;
            }
            return null;
        }

        private static void Send(LeopardStateMsg msg, DeliveryMethod delivery = DeliveryMethod.ReliableOrdered)
            => SessionGateway.SendMod(msg, ModFeatures.Leopard, delivery);

        private static bool CanControlLeopard(ShipContext ctx, bool notify = true)
        {
            if (ctx?.Ship == null) return true;
            return DedicatedBoatAccess.CanUseBoat(ctx.Ship.transform, notify);
        }

        private static bool SimulatesLeopard(ShipContext ctx)
        {
            if (ctx?.Ship == null) return false;
            if (SessionGateway.IsDedicatedActive)
                return SessionGateway.SimulatesBoat(ctx.BoatIndex) && !BoatSync.IsHandoverAwaitingSnapshot(ctx.BoatIndex);
            ushort id = BoatLocator.IndexOf(ctx.Ship.transform);
            if (id == BoatLocator.NoBoat && ctx.IsClone) id = ctx.BoatIndex;
            if (id != BoatLocator.NoBoat &&
                (SessionGateway.IsDedicatedKnownVessel(id) || SessionGateway.IsDedicatedBubbleBoat(id)))
                return SessionGateway.SimulatesBoat(id);
            return Host && IsLocalPlayerOnOrNear(ctx.Ship);
        }

        private static bool IsLocalPlayerOnOrNear(GameObject ship)
        {
            if (ship == null) return false;
            if (GameState.currentBoat != null && GameState.currentBoat.IsChildOf(ship.transform)) return true;
            Transform observer = Refs.observerMirror != null
                ? Refs.observerMirror.transform
                : (Camera.main != null ? Camera.main.transform : null);
            if (observer == null) return false;
            return (observer.position - ship.transform.position).sqrMagnitude <= 60f * 60f;
        }

        private static ShipContext ResolveShiftKTarget()
        {
            if (_shiftKTargetFrame == Time.frameCount) return _shiftKTarget;
            _shiftKTargetFrame = Time.frameCount;
            _shiftKTarget = null;

            TryGetShipContext(CanonicalBoatIndex);

            if (GameState.currentBoat != null)
            {
                var boarded = TryGetShipContext(GameState.currentBoat);
                if (boarded != null)
                {
                    _shiftKTarget = boarded;
                    return boarded;
                }
                for (Transform cur = GameState.currentBoat; cur != null; cur = cur.parent)
                {
                    if (_cutterOwnerByBody.TryGetValue(cur, out var cutterOwner))
                    {
                        _shiftKTarget = cutterOwner;
                        return cutterOwner;
                    }
                }
                return null;
            }

            Transform observer = Refs.observerMirror != null
                ? Refs.observerMirror.transform
                : (Camera.main != null ? Camera.main.transform : null);
            if (observer == null) return null;

            ShipContext bestAllowed = null;
            float bestAllowedDist = 60f * 60f;
            ShipContext bestAny = null;
            float bestAnyDist = 60f * 60f;
            foreach (var ctx in _ships.Values)
            {
                if (ctx?.Ship == null) continue;
                float sqr = (observer.position - ctx.Ship.transform.position).sqrMagnitude;
                if (sqr > 60f * 60f) continue;
                if (CanControlLeopard(ctx, notify: false))
                {
                    if (sqr < bestAllowedDist) { bestAllowedDist = sqr; bestAllowed = ctx; }
                }
                if (sqr < bestAnyDist) { bestAnyDist = sqr; bestAny = ctx; }
            }
            _shiftKTarget = bestAllowed ?? bestAny;
            return _shiftKTarget;
        }

        // Scoped swapping of Patches.ship / Patches.embarkLeopard so vanilla HMS Leopard methods & coroutines
        // execute seamlessly on cloned hulls without mutating canonical #207.

        private struct ShipScopeState
        {
            public bool SwappedShip;
            public object PrevShip;
            public bool SwappedWalk;
            public object PrevWalk;
        }

        private static ShipScopeState EnterShipScope(GameObject targetShip, GameObject targetWalk = null)
        {
            var s = default(ShipScopeState);
            if (targetShip != null && _fShip != null)
            {
                object cur = _fShip.GetValue(null);
                if (!ReferenceEquals(cur, targetShip))
                {
                    s.SwappedShip = true;
                    s.PrevShip = cur;
                    _fShip.SetValue(null, targetShip);
                }
            }
            if (targetWalk != null && _fEmbarkLeopard != null)
            {
                object curW = _fEmbarkLeopard.GetValue(null);
                if (!ReferenceEquals(curW, targetWalk))
                {
                    s.SwappedWalk = true;
                    s.PrevWalk = curW;
                    _fEmbarkLeopard.SetValue(null, targetWalk);
                }
            }
            return s;
        }

        private static void ExitShipScope(ShipScopeState s)
        {
            if (s.SwappedShip && _fShip != null) _fShip.SetValue(null, s.PrevShip);
            if (s.SwappedWalk && _fEmbarkLeopard != null) _fEmbarkLeopard.SetValue(null, s.PrevWalk);
        }

        private static void EndScopedShipOnly(ShipScopeState __state)
        {
            try { ExitShipScope(__state); }
            catch { }
        }

        private static void PreComponentShipScope(Component __instance, out ShipScopeState __state)
        {
            __state = default;
            try
            {
                if (__instance == null) return;
                GameObject root = FindLeopardRoot(__instance.transform);
                if (root != null && IsClonedLeopardName(root.name))
                    __state = EnterShipScope(root);
            }
            catch { __state = default; }
        }

        private static void PostClonePulleyAwake(Component __instance)
        {
            try
            {
                if (__instance == null) return;
                GameObject root = FindLeopardRoot(__instance.transform);
                if (root == null || !IsClonedLeopardName(root.name)) return;
                // DynamicBoatCloneManager strips copied sails from the prototype while Unity preserves
                // serialized PulleyController.setup = true; reset until AttachToController calls Setup().
                _fPulleySetup?.SetValue(__instance, false);
                _fPulleySail?.SetValue(__instance, null);
                _fPulleyLeftAtt?.SetValue(__instance, null);
                _fPulleyRightAtt?.SetValue(__instance, null);
                _fPulleyLastDist?.SetValue(__instance, 0f);
            }
            catch { }
        }

        private static bool PreCloneOarAwake(Component __instance)
        {
            try
            {
                if (__instance == null) return true;
                Transform cutterRoot = null;
                for (Transform cur = __instance.transform; cur != null; cur = cur.parent)
                {
                    if (IsClonedCutterName(cur.name)) { cutterRoot = cur; break; }
                }
                if (cutterRoot == null) return true;

                // Bind directly to this cloned cutter instead of letting OarController.Awake() read
                // canonical Patches.boat and GameObject.Find("BOAT CUTTER (212)(Clone)/...").
                var leftOar = cutterRoot.Find("boat cutter/structure_container/hull/oar left")?.gameObject;
                var rightOar = cutterRoot.Find("boat cutter/structure_container/hull/oar right")?.gameObject;
                _fOarRb?.SetValue(__instance, cutterRoot.GetComponent<Rigidbody>());
                _fOarLeft?.SetValue(__instance, leftOar);
                _fOarRight?.SetValue(__instance, rightOar);
                _fOarPaddles?.SetValue(__instance, __instance.gameObject);
                _fOarOutline?.SetValue(__instance, __instance.gameObject.GetComponent<cakeslice.Outline>());
                var lm = leftOar != null ? leftOar.GetComponent<MeshRenderer>() : null;
                if (lm != null) lm.enabled = false;
                var rm = rightOar != null ? rightOar.GetComponent<MeshRenderer>() : null;
                if (rm != null) rm.enabled = false;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LeopardCompat] PreCloneOarAwake: " + e.Message);
                return true;
            }
        }

        private static void PreWinchAttachScope(GPButtonRopeWinch __instance, out ShipScopeState __state)
        {
            __state = default;
            try
            {
                if (__instance == null || string.IsNullOrEmpty(__instance.description) || !__instance.description.Contains("custom"))
                    return;
                GameObject root = FindLeopardRoot(__instance.transform);
                if (root != null && IsClonedLeopardName(root.name))
                    __state = EnterShipScope(root);
            }
            catch { __state = default; }
        }

        // Per-clone physics, shipyard and interior parity patches

        private static bool PreCloneSailApplyForce(Sail __instance, float ___unamplifiedForwardForce,
            float ___unamplifiedSidewayForce, Transform ___windcenter, ref float ___outFinalForwardForce)
        {
            try
            {
                if (__instance == null || __instance.shipRigidbody == null || ___windcenter == null) return true;
                if (!IsClonedLeopardName(__instance.shipRigidbody.name)) return true;

                float num = __instance.GetRealSailPower();
                if (__instance.category == SailCategory.junk) num *= 0.75f;
                if (__instance.category == SailCategory.gaff) num *= 0.85f;
                if (__instance.category == SailCategory.staysail) num *= 0.7f;

                const float num2 = 250f;
                const float d = 1.5f;
                __instance.shipRigidbody.AddForceAtPosition(
                    __instance.shipRigidbody.transform.forward * ___unamplifiedForwardForce * num * num2,
                    ___windcenter.position, ForceMode.Force);
                __instance.shipRigidbody.AddForceAtPosition(
                    __instance.shipRigidbody.transform.right * ___unamplifiedSidewayForce * num * num2 * d,
                    ___windcenter.position, ForceMode.Force);
                ___outFinalForwardForce = ___unamplifiedForwardForce * num2 * num;
                return false;
            }
            catch { return true; }
        }

        private static void PreCloneDischargeShip(GameObject ___currentShip)
        {
            try
            {
                if (___currentShip == null || !IsClonedLeopardName(___currentShip.name)) return;
                Shipyard shipyard = GameState.currentShipyard;
                if (shipyard == null) return;
                string name = shipyard.transform.name;
                if (name == "shipyard Al'Ankh")
                {
                    var rp = GameObject.Find("shipyard Al'Ankh/ship release pos");
                    if (rp != null) rp.transform.localPosition = new Vector3(-46.8f, -9.85f, -1.1f);
                }
                else if (name == "shipyard Aestrin")
                {
                    var rp = GameObject.Find("shipyard Aestrin/ship release pos");
                    if (rp != null) rp.transform.localPosition = new Vector3(-26.8f, -12.4f, -8.1f);
                }
                else if (name == "shipyard Lagoon")
                {
                    var rp = GameObject.Find("shipyard Lagoon/ship release pos");
                    if (rp != null) rp.transform.localPosition = new Vector3(12.9f, -1.4f, -18.3f);
                }
            }
            catch { }
        }

        private static void PostCloneSailAngle(Sail ___sail)
        {
            try
            {
                if (___sail == null) return;
                GameObject root = FindLeopardRoot(___sail.transform);
                if (root == null || !IsClonedLeopardName(root.name)) return;
                Transform mast = ___sail.transform.parent;
                if (___sail.category == SailCategory.square)
                {
                    ___sail.minAngle = -60f;
                    ___sail.maxAngle = 60f;
                }
                else if (___sail.category == SailCategory.gaff && mast != null && mast.name == "mizzen mast")
                {
                    ___sail.minAngle = -22f;
                    ___sail.maxAngle = 22f;
                }
            }
            catch { }
        }

        private static bool PreCloneInteriorExit(InteriorEffectsTrigger __instance, Collider other)
        {
            try
            {
                if (__instance == null || other == null || !other.CompareTag("Player")) return true;
                string sibling = __instance.name == "interior trigger 2" ? "interior trigger 1"
                    : __instance.name == "interior trigger 1" ? "interior trigger 2" : null;
                if (sibling == null) return true;
                GameObject root = FindLeopardRoot(__instance.transform);
                if (root == null || !IsClonedLeopardName(root.name)) return true;
                var player = GameObject.Find("OVRPlayerController (observer)")?.GetComponent<Collider>();
                var interior = __instance.transform.parent?.Find(sibling)?.GetComponent<Collider>();
                if (player != null && interior != null && player.bounds.Intersects(interior.bounds))
                    return false;
                return true;
            }
            catch { return true; }
        }

        // Per-frame tick (runs before Players.ApplyRemotes so passengers aboard any cutter get current-frame pose)

        public static void Tick(float dt)
        {
            if (!Active || !GameState.playing || GameState.currentlyLoading) return;
            try
            {
                // Ensure canonical #207 is tracked if present.
                TryGetShipContext(CanonicalBoatIndex);

                // Prune destroyed hulls and replay any pending snapshots for newly loaded clones.
                _removeScratch.Clear();
                foreach (var kv in _ships)
                    if (kv.Value.Ship == null) _removeScratch.Add(kv.Key);
                for (int i = 0; i < _removeScratch.Count; i++)
                {
                    ushort dead = _removeScratch[i];
                    if (_ships.TryGetValue(dead, out var deadCtx))
                    {
                        if (deadCtx.IsClone) DestroyCloneCutter(deadCtx);
                        else ReleaseCutterSlave(deadCtx);
                        _ships.Remove(dead);
                    }
                }

                if (_pendingSnapshots.Count > 0 || _pendingCutterStates.Count > 0)
                {
                    _removeScratch.Clear();
                    foreach (var key in _pendingSnapshots.Keys) _removeScratch.Add(key);
                    foreach (var key in _pendingCutterStates.Keys)
                        if (!_pendingSnapshots.ContainsKey(key)) _removeScratch.Add(key);
                    for (int i = 0; i < _removeScratch.Count; i++)
                    {
                        var ctx = TryGetShipContext(_removeScratch[i]);
                        if (ctx != null) ReplayPending(ctx);
                    }
                }

                _tickScratch.Clear();
                foreach (var ctx in _ships.Values) _tickScratch.Add(ctx);
                for (int i = 0; i < _tickScratch.Count; i++)
                {
                    var ctx = _tickScratch[i];
                    if (ctx.Ship == null) continue;
                    bool simulates = SimulatesLeopard(ctx);
                    uint transfer = 0;
                    if (simulates && CoopBehaviour.Instance?.Authority?.TryGetActiveScopedLease(ctx.BoatIndex, out var lease) == true)
                        transfer = lease.Transfer;
                    if (simulates != ctx.WasSimulator || transfer != ctx.SimulationTransfer)
                    {
                        ctx.WasSimulator = simulates;
                        ctx.SimulationTransfer = transfer;
                        ctx.HostSnapshotSent = false;
                        if (!simulates && ctx.CutterProjection.TryClear())
                            ctx.CutterOrder.Reset();
                    }
                    if (simulates)
                    {
                        if (ctx.SlavedCutterBody != null) ReleaseCutterSlave(ctx);
                        if (!EnsureConfirmedCutterProjected(ctx)) continue;
                        if (!ctx.HostSnapshotSent && !SessionGateway.IsDedicatedCatchingUp)
                            TrySendInitialSnapshot(ctx);
                        TickHostCutter(ctx, dt);
                    }
                    else if (SessionGateway.HasRemoteModFeature(ModFeatures.Leopard))
                    {
                        TickClientCutter(ctx);
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LeopardCompat] Tick: " + e.Message);
            }
        }

        private static void TrySendInitialSnapshot(ShipContext ctx)
        {
            if (ctx?.Ship == null || !SimulatesLeopard(ctx) || !SessionGateway.HasRemoteModFeature(ModFeatures.Leopard)) return;

            byte gunMask = 0;
            if (FirstLiveTrapdoor(GunportList(ctx, 0))?.IsOpen() == true) gunMask |= 1;
            if (FirstLiveTrapdoor(GunportList(ctx, 1))?.IsOpen() == true) gunMask |= 2;
            if (FirstLiveTrapdoor(GunportList(ctx, 2))?.IsOpen() == true) gunMask |= 4;

            ulong readyMask = 0UL;
            if (ctx.Cannons != null && _fCannonReady != null)
            {
                for (int i = 0; i < ctx.Cannons.Length && i < 64; i++)
                    if (ctx.Cannons[i] != null && (bool)_fCannonReady.GetValue(ctx.Cannons[i]))
                        readyMask |= 1UL << i;
            }

            bool cutterActive = IsCutterActive(ctx);
            if (cutterActive && !ctx.IsClone) EnsureCanonicalCutterStreamable(ctx, true);
            if (!TryCaptureCutterPose(ctx, cutterActive, out var real, out var rot)) return;
            if (!BroadcastCutterToggle(ctx, cutterActive)) return;
            ctx.HostSnapshotSent = true;
            if (ctx.CutterProjection.TryClear()) ctx.CutterOrder.Reset();
            Send(new LeopardStateMsg
            {
                Kind = LeopardEventKind.Snapshot,
                Index = gunMask,
                Flag = cutterActive,
                Extra = ctx.HostCombinedOarMask,
                ReadyMask = readyMask,
                X = real.x, Y = real.y, Z = real.z,
                Rx = rot.x, Ry = rot.y, Rz = rot.z, Rw = rot.w,
                BoatIndex = WireBoat(ctx.BoatIndex),
            });
        }

        private static void TickHostCutter(ShipContext ctx, float dt)
        {
            if (!ctx.HostSnapshotSent || !IsCutterActive(ctx) || !SimulatesLeopard(ctx)) return;
            var cutter = EnsureCutter(ctx);
            if (cutter == null || !cutter.activeInHierarchy) return;
            var clock = Clock;
            if (clock == null) return;

            ctx.CutterSendAccum += dt;
            if (ctx.CutterSendAccum < CutterSendInterval) return;
            ctx.CutterSendAccum = 0f;

            Vector3 realPos = CoordSpace.LocalToReal(cutter.transform.position);
            Quaternion rot = cutter.transform.rotation;
            if (!IsFinite(realPos) || !IsFinite(rot)) return;

            float now = Time.unscaledTime;
            if (ctx.CutterHasSentPose &&
                now - ctx.CutterLastSentAt < CutterKeepaliveSeconds &&
                (realPos - ctx.CutterLastSentPos).sqrMagnitude < CutterMinPosDeltaSq &&
                Quaternion.Angle(rot, ctx.CutterLastSentRot) < CutterMinRotDeltaDeg)
                return;

            ctx.CutterHasSentPose = true;
            ctx.CutterLastSentPos = realPos;
            ctx.CutterLastSentRot = rot;
            ctx.CutterLastSentAt = now;

            Send(new LeopardStateMsg
            {
                Kind = LeopardEventKind.CutterState,
                Index = 1,
                Flag = true,
                ReadyMask = LeopardCutterOrder.NextWireTick(clock.ServerTick, ref ctx.CutterLastWireTick),
                X = realPos.x, Y = realPos.y, Z = realPos.z,
                Rx = rot.x, Ry = rot.y, Rz = rot.z, Rw = rot.w,
                BoatIndex = WireBoat(ctx.BoatIndex),
            }, DeliveryMethod.Unreliable);
        }

        private static bool EnsureConfirmedCutterProjected(ShipContext ctx)
        {
            var confirmed = ctx.CutterProjection.Confirmed;
            if (confirmed == null) return true;
            // An absent hoisted canonical cutter is safe. Bind it if native loading provides it later.
            if (!confirmed.Flag && !ctx.IsClone && ctx.Cutter == null) EnsureCutter(ctx);
            bool needsProjection = ctx.CutterProjection.Pending || (confirmed.Flag
                ? ctx.Cutter == null || !ctx.Cutter.activeInHierarchy || !IsCutterActive(ctx)
                : IsCutterActive(ctx) || ctx.Cutter != null && ctx.Cutter.activeSelf);
            if (!needsProjection) return true;
            ctx.CutterProjection.BeginRetry();
            if (Time.unscaledTime < ctx.NextCutterProjectionAt) return false;
            ctx.NextCutterProjectionAt = Time.unscaledTime + 0.25f;
            return ctx.CutterProjection.Complete(ApplyClientCutter(ctx, confirmed.Flag,
                new Vector3(confirmed.X, confirmed.Y, confirmed.Z),
                new Quaternion(confirmed.Rx, confirmed.Ry, confirmed.Rz, confirmed.Rw), ctx.CutterOrder.TransitionTick));
        }

        private static void TickClientCutter(ShipContext ctx)
        {
            if (!EnsureConfirmedCutterProjected(ctx)) return;
            bool cutterActive = IsCutterActive(ctx);
            var cutter = ctx.Cutter;
            if (!cutterActive || cutter == null || !cutter.activeInHierarchy)
            {
                if (ctx.SlavedCutterBody != null) ReleaseCutterSlave(ctx);
                return;
            }
            EngageCutterSlave(ctx, cutter);
            if (!ctx.CutterNet.HasData || Time.timeScale <= 0.0001f) return;
            var clock = Clock;
            if (clock == null) return;
            double localNow = clock.LocalTimeMs;
            double serverNow = localNow + clock.OffsetMs;
            double renderTick = ctx.CutterPlayback.AdvanceExact(serverNow, localNow, 180f);
            ctx.CutterNet.ApplyAt(cutter.transform, renderTick);
        }

        private static void EngageCutterSlave(ShipContext ctx, GameObject cutter)
        {
            if (ctx == null || cutter == null) return;
            Transform tr = cutter.transform;
            if (ReferenceEquals(ctx.SlavedCutterBody, tr))
            {
                if (ctx.SlavedCutterRb != null && !ctx.SlavedCutterRb.isKinematic)
                    ctx.SlavedCutterRb.isKinematic = true;
                return;
            }
            ReleaseCutterSlave(ctx);
            var rb = cutter.GetComponent<Rigidbody>();
            ctx.SlavedCutterBody = tr;
            ctx.SlavedCutterRb = rb;
            _slavedCutterBodies.Add(tr);
            if (rb != null)
            {
                ctx.SlavedCutterPrevKinematic = rb.isKinematic;
                ctx.SlavedCutterPrevInterp = rb.interpolation;
                rb.isKinematic = true;
                rb.interpolation = RigidbodyInterpolation.None;
            }
        }

        private static void ReleaseCutterSlave(ShipContext ctx)
        {
            if (ctx == null) return;
            try
            {
                if (ctx.SlavedCutterRb != null)
                {
                    ctx.SlavedCutterRb.isKinematic = ctx.SlavedCutterPrevKinematic;
                    ctx.SlavedCutterRb.interpolation = ctx.SlavedCutterPrevInterp;
                }
            }
            catch { }
            if (ctx.SlavedCutterBody != null)
                _slavedCutterBodies.Remove(ctx.SlavedCutterBody);
            ctx.SlavedCutterBody = null;
            ctx.SlavedCutterRb = null;
            ctx.CutterNet.Clear();
            ctx.CutterPlayback.Reset();
            ctx.CutterLatestTick = long.MinValue;
        }

        // Bell

        private static void PostBellActivate(Component __instance)
        {
            try
            {
                if (_applying || !Active || __instance == null) return;
                var ctx = TryGetShipContext(__instance.transform);
                Send(new LeopardStateMsg
                {
                    Kind = LeopardEventKind.Bell,
                    BoatIndex = ctx != null ? WireBoat(ctx.BoatIndex) : (ushort)0,
                });
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PostBellActivate: " + e.Message); }
        }

        // Gunports

        private static bool PreTrapdoorActivate(GPButtonTrapdoor __instance)
        {
            try
            {
                if (__instance == null) return true;
                if (_fRecursive != null && (bool)_fRecursive.GetValue(null)) return true;
                int group = GunportGroupOf(__instance.name);
                if (group < 0) return true;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx == null) return true;

                if (!_applying && Active && DedicatedBoatAccess.BlocksLocalHatch(__instance)) return false;

                if (!_applying && ClientActive)
                {
                    Send(new LeopardStateMsg
                    {
                        Kind = LeopardEventKind.GunportToggle,
                        Index = (byte)group,
                        BoatIndex = WireBoat(ctx.BoatIndex),
                    });
                    return false;
                }

                if (!_applying && Active && !SimulatesLeopard(ctx)) return false;

                // For cloned Leopards, handle group toggle locally without letting GunportController touch #207.
                if (ctx.IsClone)
                {
                    ToggleCloneGunportGroup(ctx, group, allowAudio: true);
                    if (!_applying && Host && Active && SimulatesLeopard(ctx))
                    {
                        var first = FirstLiveTrapdoor(GunportList(ctx, group));
                        if (first != null)
                        {
                            Send(new LeopardStateMsg
                            {
                                Kind = LeopardEventKind.GunportState,
                                Index = (byte)group,
                                Flag = first.IsOpen(),
                                BoatIndex = WireBoat(ctx.BoatIndex),
                            });
                        }
                    }
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LeopardCompat] PreTrapdoorActivate: " + e.Message);
                return true;
            }
        }

        private static void PostTrapdoorActivate(GPButtonTrapdoor __instance, bool __runOriginal)
        {
            try
            {
                if (_applying || !__runOriginal || !Host || !Active || __instance == null) return;
                if (_fRecursive != null && (bool)_fRecursive.GetValue(null)) return;
                int group = GunportGroupOf(__instance.name);
                if (group < 0) return;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx == null || ctx.IsClone || !SimulatesLeopard(ctx)) return;
                var first = FirstLiveTrapdoor(GunportList(ctx, group));
                if (first == null) return;
                Send(new LeopardStateMsg
                {
                    Kind = LeopardEventKind.GunportState,
                    Index = (byte)group,
                    Flag = first.IsOpen(),
                    BoatIndex = WireBoat(ctx.BoatIndex),
                });
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PostTrapdoorActivate: " + e.Message); }
        }

        private static bool HasReadyCannonsBlockingGunport(ShipContext ctx, int group)
        {
            if (ctx?.Ship == null || _fCannonReady == null) return false;
            string deckName = group == 0 ? "lower" : group == 1 ? "upper" : null;
            if (deckName == null) return false;
            var deck = ctx.Ship.transform.Find("boat leopard/structure_container/CANNONS/" + deckName);
            if (deck == null) return false;
            for (int i = 0; i < deck.childCount; i++)
            {
                var gun = deck.GetChild(i);
                var cannonTr = gun.Find("cannon");
                var cannon = cannonTr != null ? cannonTr.GetComponent(_cannonType) : null;
                if (cannon == null || !(bool)_fCannonReady.GetValue(cannon)) continue;
                if (group == 0) return true;
                var carriageTr = cannonTr.Find("carriage");
                var cg = carriageTr != null && _carriageGunportType != null ? carriageTr.GetComponent(_carriageGunportType) : null;
                bool hasGp = cg != null && _fCarriageGunportRef != null && (_fCarriageGunportRef.GetValue(cg) as UnityEngine.Object) != null;
                if (hasGp) return true;
            }
            return false;
        }

        private static void ToggleCloneGunportGroup(ShipContext ctx, int group, bool allowAudio)
        {
            var list = GunportList(ctx, group);
            if (list == null || list.Count == 0) return;
            var first = FirstLiveTrapdoor(list);
            if (first == null) return;
            bool targetOpen = !first.IsOpen();
            if (!targetOpen && HasReadyCannonsBlockingGunport(ctx, group)) return;
            ApplyGunportGroup(ctx, group, targetOpen, allowAudio);
        }

        // Carriages

        private struct CarriageMoveState
        {
            public bool WasMoving;
            public bool WasReady;
            public ShipScopeState Scope;
        }

        private static bool PreCarriageActivate(Component __instance)
        {
            try
            {
                var ctx = __instance != null ? TryGetShipContext(__instance.transform) : null;
                if (ctx == null) return true;
                if (!_applying && Active && !CanControlLeopard(ctx)) return false;
                if (_applying || !ClientActive) return _applying || !Active || SimulatesLeopard(ctx);
                int idx = IndexOfCarriage(ctx, __instance);
                if (idx < 0 || idx > 255) return !Active || SimulatesLeopard(ctx);
                Send(new LeopardStateMsg
                {
                    Kind = LeopardEventKind.CarriageReq,
                    Index = (byte)idx,
                    Flag = Input.GetKey(KeyCode.LeftShift),
                    BoatIndex = WireBoat(ctx.BoatIndex),
                });
                return false;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PreCarriageActivate: " + e.Message); return true; }
        }

        private static bool PreCarriageMove(Component __instance, out CarriageMoveState __state)
        {
            __state = default;
            try
            {
                if (__instance == null) return true;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx != null && !_applying && Active && !SimulatesLeopard(ctx)) return false;
                if (ctx != null && ctx.IsClone)
                    __state.Scope = EnterShipScope(ctx.Ship, ctx.WalkCol);
                if (!Host || !Active || ctx == null) return true;
                if (_fCarriageMoving != null)
                    __state.WasMoving = (bool)_fCarriageMoving.GetValue(__instance);
                int idx = IndexOfCarriage(ctx, __instance);
                if (idx >= 0 && ctx.Cannons != null && idx < ctx.Cannons.Length && ctx.Cannons[idx] != null && _fCannonReady != null)
                    __state.WasReady = (bool)_fCannonReady.GetValue(ctx.Cannons[idx]);
            }
            catch { __state = default; }
            return true;
        }

        private static void PostCarriageMove(Component __instance, CarriageMoveState __state, bool __runOriginal)
        {
            try
            {
                if (!__runOriginal || _applying || !Host || !Active || __instance == null || __state.WasMoving) return;
                if (!(bool)_fCarriageMoving.GetValue(__instance)) return;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx == null || !SimulatesLeopard(ctx)) return;
                int idx = IndexOfCarriage(ctx, __instance);
                if (idx < 0 || idx > 255) return;
                // Pull() synchronously sets cannon.ready = false before Move() returns, so derive
                // target ready state from the pre-Move ready value captured in PreCarriageMove.
                Send(new LeopardStateMsg
                {
                    Kind = LeopardEventKind.CarriageMove,
                    Index = (byte)idx,
                    Flag = !__state.WasReady,
                    BoatIndex = WireBoat(ctx.BoatIndex),
                });
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PostCarriageMove: " + e.Message); }
        }

        private static void EndCarriageScope(CarriageMoveState __state)
        {
            try { ExitShipScope(__state.Scope); }
            catch { }
        }

        private static void EndCannonFireScope(CannonFireState __state)
        {
            try { ExitShipScope(__state.Scope); }
            catch { }
        }

        // Cannons

        private struct CannonFireState
        {
            public bool WasFiring;
            public ShipScopeState Scope;
        }

        private static bool PreCannonActivate(Component __instance, out ShipScopeState __state)
        {
            __state = default;
            try
            {
                var ctx = __instance != null ? TryGetShipContext(__instance.transform) : null;
                if (ctx == null) return true;
                if (!_applying && Active && !CanControlLeopard(ctx)) return false;
                if (!_applying && ClientActive)
                {
                    int idx = IndexOfCannon(ctx, __instance);
                    if (idx < 0 || idx > 255) return !Active || SimulatesLeopard(ctx);
                    Send(new LeopardStateMsg
                    {
                        Kind = LeopardEventKind.CannonFireReq,
                        Index = (byte)idx,
                        Flag = Input.GetKey(KeyCode.LeftShift),
                        BoatIndex = WireBoat(ctx.BoatIndex),
                    });
                    return false;
                }
                if (!_applying && Active && !SimulatesLeopard(ctx)) return false;
                if (ctx.IsClone) __state = EnterShipScope(ctx.Ship, ctx.WalkCol);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PreCannonActivate: " + e.Message); return true; }
        }

        // Per-frame on ~50 cannons per Leopard: plain fast-path, zero allocations.
        private static bool PreCannonUpdate(Component __instance, out ShipScopeState __state)
        {
            __state = default;
            if (!Input.GetKeyDown(KeyCode.K) || !Input.GetKey(KeyCode.LeftShift)) return true;
            try
            {
                var ctx = __instance != null ? TryGetShipContext(__instance.transform) : null;
                if (ctx == null) return true;
                var target = ResolveShiftKTarget();
                if (target == null || !ReferenceEquals(ctx, target)) return false;
                if (Active && !CanControlLeopard(ctx, notify: _lastFireAllFrame != Time.frameCount))
                {
                    _lastFireAllFrame = Time.frameCount;
                    return false;
                }
                if (ClientActive)
                {
                    if (_lastFireAllFrame != Time.frameCount)
                    {
                        _lastFireAllFrame = Time.frameCount;
                        int idx = IndexOfCannon(ctx, __instance);
                        Send(new LeopardStateMsg
                        {
                            Kind = LeopardEventKind.CannonFireAllReq,
                            Index = idx >= 0 && idx <= 255 ? (byte)idx : (byte)0,
                            BoatIndex = WireBoat(ctx.BoatIndex),
                        });
                    }
                    return false;
                }
                if (Active && !SimulatesLeopard(ctx)) return false;
                if (ctx.IsClone) __state = EnterShipScope(ctx.Ship, ctx.WalkCol);
                return true;
            }
            catch { return true; }
        }

        private static bool PreCannonFire(Component __instance, out CannonFireState __state)
        {
            __state = default;
            try
            {
                if (__instance == null) return true;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx != null && !_applying && Active && !SimulatesLeopard(ctx)) return false;
                if (ctx != null && ctx.IsClone)
                    __state.Scope = EnterShipScope(ctx.Ship, ctx.WalkCol);
                if (Host && Active && _fCannonFiring != null)
                    __state.WasFiring = (bool)_fCannonFiring.GetValue(__instance);
            }
            catch { __state = default; }
            return true;
        }

        private static void PostCannonFire(Component __instance, CannonFireState __state, bool __runOriginal)
        {
            try
            {
                if (!__runOriginal || _applying || !Host || !Active || __instance == null || __state.WasFiring) return;
                if (!(bool)_fCannonFiring.GetValue(__instance)) return;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx == null || !SimulatesLeopard(ctx)) return;
                int idx = IndexOfCannon(ctx, __instance);
                if (idx < 0 || idx > 255) return;
                Send(new LeopardStateMsg
                {
                    Kind = LeopardEventKind.CannonFired,
                    Index = (byte)idx,
                    BoatIndex = WireBoat(ctx.BoatIndex),
                });
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PostCannonFire: " + e.Message); }
        }

        // Cutter launch & hoist

        private static bool PreCutterLaunch(Component __instance, out bool __state)
        {
            __state = false;
            try
            {
                var ctx = __instance != null ? TryGetShipContext(__instance.transform) : null;
                if (ctx == null) return true;
                __state = IsCutterActive(ctx);
                if (!_applying && Active && !CanControlLeopard(ctx)) return false;
                if (!_applying && ClientActive)
                {
                    Send(new LeopardStateMsg
                    {
                        Kind = LeopardEventKind.CutterLaunchReq,
                        BoatIndex = WireBoat(ctx.BoatIndex),
                    });
                    return false;
                }
                if (!_applying && Active && (!SimulatesLeopard(ctx) || !EnsureConfirmedCutterProjected(ctx))) return false;
                if (ctx.IsClone)
                {
                    LaunchCloneCutter(ctx);
                    return false;
                }
                return true;
            }
            catch { return true; }
        }

        private static bool PreCutterHoist(Component __instance, out bool __state)
        {
            __state = false;
            try
            {
                var ctx = __instance != null ? TryGetShipContext(__instance.transform) : null;
                if (ctx == null) return true;
                __state = IsCutterActive(ctx);
                if (!_applying && Active && !CanControlLeopard(ctx)) return false;
                if (!_applying && ClientActive)
                {
                    Send(new LeopardStateMsg
                    {
                        Kind = LeopardEventKind.CutterHoistReq,
                        BoatIndex = WireBoat(ctx.BoatIndex),
                    });
                    return false;
                }
                if (!_applying && Active && (!SimulatesLeopard(ctx) || !EnsureConfirmedCutterProjected(ctx))) return false;
                if (ctx.IsClone)
                {
                    HoistCloneCutter(ctx);
                    return false;
                }
                return true;
            }
            catch { return true; }
        }

        private static void PostCutterToggle(Component __instance, bool __state)
        {
            try
            {
                if (!Host || !Active || __instance == null) return;
                var ctx = TryGetShipContext(__instance.transform);
                if (ctx == null || ctx.IsClone || !SimulatesLeopard(ctx)) return;
                bool nowActive = IsCutterActive(ctx);
                if (nowActive == __state) return;
                SetCutterActiveFlag(ctx, nowActive);
                EnsureCanonicalCutterStreamable(ctx, nowActive);
                BroadcastCutterToggle(ctx, nowActive);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LeopardCompat] PostCutterToggle: " + e.Message); }
        }

        private static void LaunchCloneCutter(ShipContext ctx)
        {
            if (ctx?.Ship == null) return;
            var rb = ctx.Ship.GetComponent<Rigidbody>();
            if (rb != null && rb.velocity.magnitude > 1.5f) return;

            var cutter = EnsureCutter(ctx);
            if (cutter == null) return;
            cutter.SetActive(true);
            SetCutterActiveFlag(ctx, true);

            var damage = cutter.GetComponent<BoatDamage>();
            if (damage != null) { damage.waterLevel = 0f; damage.hullDamage = 0f; damage.oakum = 0f; }

            Vector3 pos = ctx.Ship.transform.position;
            Quaternion rot = ctx.Ship.transform.rotation;
            float azimuth = ctx.Ship.transform.eulerAngles.y;
            float x = Mathf.Cos(azimuth * Mathf.Deg2Rad) * 10f;
            float z = Mathf.Sin((azimuth - 180f) * Mathf.Deg2Rad) * 10f;
            cutter.transform.SetPositionAndRotation(new Vector3(pos.x + x, pos.y, pos.z + z), rot);

            var horizon = cutter.transform.Find("boat cutter")?.GetComponent<BoatHorizon>();
            if (horizon != null && _fBoatHorizonCooldown != null) _fBoatHorizonCooldown.SetValue(horizon, 0f);

            var rowboat = ctx.Ship.transform.Find("boat leopard/structure_container/Wooden Rowboat");
            var rope = ctx.Ship.transform.Find("boat leopard/structure_container/rowboat rope");
            if (rowboat != null) rowboat.gameObject.SetActive(false);
            if (rope != null) rope.gameObject.SetActive(true);

            if (Host && Active) BroadcastCutterToggle(ctx, true);
        }

        private static void HoistCloneCutter(ShipContext ctx)
        {
            if (ctx?.Ship == null || ctx.Cutter == null) return;
            var hull = ctx.Cutter.transform.Find("boat cutter");
            if (hull != null && hull.childCount > 4) return;
            var rb = ctx.Ship.GetComponent<Rigidbody>();
            if (rb != null && rb.velocity.magnitude > 1.5f) return;

            ctx.Cutter.SetActive(false);
            SetCutterActiveFlag(ctx, false);

            var rowboat = ctx.Ship.transform.Find("boat leopard/structure_container/Wooden Rowboat");
            var rope = ctx.Ship.transform.Find("boat leopard/structure_container/rowboat rope");
            if (rowboat != null) rowboat.gameObject.SetActive(true);
            if (rope != null) rope.gameObject.SetActive(false);

            if (Host && Active) BroadcastCutterToggle(ctx, false);
        }

        private static bool BroadcastCutterToggle(ShipContext ctx, bool nowActive)
        {
            // The caller has completed an authoritative local transition (or initial cut).
            // It supersedes any already projected inherited cut, even if capture must retry.
            if (ctx.CutterProjection.TryClear()) ctx.CutterOrder.Reset();
            ctx.CutterHasSentPose = false;
            ctx.CutterSendAccum = 0f;
            if (!TryCaptureCutterPose(ctx, nowActive, out var real, out var rot))
            {
                ctx.HostSnapshotSent = false;
                return false;
            }
            Send(new LeopardStateMsg
            {
                Kind = LeopardEventKind.CutterState,
                Flag = nowActive,
                ReadyMask = LeopardCutterOrder.NextWireTick(Clock?.ServerTick ?? 0L, ref ctx.CutterLastWireTick),
                X = real.x, Y = real.y, Z = real.z,
                Rx = rot.x, Ry = rot.y, Rz = rot.z, Rw = rot.w,
                BoatIndex = WireBoat(ctx.BoatIndex),
            });
            return true;
        }

        private static bool TryCaptureCutterPose(ShipContext ctx, bool active, out Vector3 real, out Quaternion rot)
        {
            real = Vector3.zero;
            rot = Quaternion.identity;
            if (!active) return true;
            var cutter = EnsureCutter(ctx);
            if (cutter == null || !cutter.activeInHierarchy || !CoordSpace.Ready) return false;
            real = CoordSpace.LocalToReal(cutter.transform.position);
            rot = cutter.transform.rotation;
            return IsFinite(real) && IsFinite(rot);
        }

        private static void EnsureCanonicalCutterStreamable(ShipContext ctx, bool active)
        {
            if (ctx == null || ctx.IsClone) return;
            var cutter = EnsureCutter(ctx);
            if (cutter == null) return;
            var so = cutter.GetComponent<SaveableObject>();
            if (so != null && so.extraSetting != active)
            {
                so.extraSetting = active;
                BoatLocator.Invalidate();
            }
        }

        // Cutter rowing (OarController)

        private static bool PreOarActivate(Component __instance)
        {
            try
            {
                if (!Active || __instance == null) return true;
                var ctx = ContextOfOar(__instance);
                return ctx == null || CanControlLeopard(ctx);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LeopardCompat] PreOarActivate: " + e.Message);
                return true;
            }
        }

        // Runs every frame while cutter is active: plain try/catch, zero allocations.
        private static void PostOarExtraLateUpdate(GoPointerButton __instance)
        {
            if (!Active || __instance == null) return;
            try
            {
                var ctx = ContextOfOar(__instance);
                if (ctx == null) return;

                bool localHeld = (_fBtnStickyBy != null && (_fBtnStickyBy.GetValue(__instance) as UnityEngine.Object) != null) ||
                                 (_fBtnIsClicked != null && (bool)_fBtnIsClicked.GetValue(__instance));
                byte localMask = 0;
                if (localHeld)
                {
                    localMask |= 0x10;
                    if (GameInput.GetKey((InputName)0)) localMask |= 1;
                    if (GameInput.GetKey((InputName)1)) localMask |= 2;
                    if (GameInput.GetKey((InputName)2)) localMask |= 4;
                    if (GameInput.GetKey((InputName)3)) localMask |= 8;
                }

                if (!SimulatesLeopard(ctx))
                {
                    if (localMask != ctx.LastLocalOarMask)
                    {
                        ctx.LastLocalOarMask = localMask;
                        Send(new LeopardStateMsg
                        {
                            Kind = LeopardEventKind.OarInput,
                            Index = localMask,
                            BoatIndex = WireBoat(ctx.BoatIndex),
                        });
                    }
                    if (localHeld) ctx.RemoteOarsShown = false;
                    else DriveRemoteOarVisuals(ctx, __instance, ctx.RemoteOarMask);
                    return;
                }

                ctx.HostLocalOarMask = localMask;
                UpdateHostCombinedOars(ctx);

                byte remoteOnly = 0;
                foreach (var kv in ctx.HostRemoteOars) remoteOnly |= kv.Value;
                byte remoteExtra = (byte)(remoteOnly & ~localMask);
                if ((remoteExtra & 0x0F) != 0)
                {
                    var rb = _fOarRb?.GetValue(__instance) as Rigidbody;
                    if (rb != null && !rb.isKinematic)
                    {
                        float force = _fOarForce != null ? (float)_fOarForce.GetValue(__instance) : 1000f;
                        float turn = _fOarTurn != null ? (float)_fOarTurn.GetValue(__instance) : 3f;
                        if ((remoteExtra & 1) != 0) rb.AddForce(rb.transform.forward * force, ForceMode.Force);
                        if ((remoteExtra & 2) != 0) rb.AddForce(-rb.transform.forward * force, ForceMode.Force);
                        if ((remoteExtra & 4) != 0) rb.AddTorque(Vector3.up * -force * turn, ForceMode.Force);
                        if ((remoteExtra & 8) != 0) rb.AddTorque(Vector3.up * force * turn, ForceMode.Force);
                    }
                }
                if (localHeld) ctx.RemoteOarsShown = false;
                else DriveRemoteOarVisuals(ctx, __instance, remoteOnly);
            }
            catch { }
        }

        private static void UpdateHostCombinedOars(ShipContext ctx)
        {
            byte combined = ctx.HostLocalOarMask;
            foreach (var kv in ctx.HostRemoteOars) combined |= kv.Value;
            if (combined == ctx.HostCombinedOarMask) return;
            ctx.HostCombinedOarMask = combined;
            Send(new LeopardStateMsg
            {
                Kind = LeopardEventKind.OarState,
                Index = combined,
                BoatIndex = WireBoat(ctx.BoatIndex),
            });
        }

        private static void DriveRemoteOarVisuals(ShipContext ctx, GoPointerButton oar, byte mask)
        {
            bool active = (mask & 0x10) != 0;
            if (active != ctx.RemoteOarsShown)
            {
                ctx.RemoteOarsShown = active;
                _mOarSetOars?.Invoke(oar, new object[] { active });
            }
            if (!active || (mask & 0x0F) == 0) return;

            var left = _fOarLeft?.GetValue(oar) as GameObject;
            var right = _fOarRight?.GetValue(oar) as GameObject;
            if (left == null || right == null) return;

            float t = _fOarTime != null ? (float)_fOarTime.GetValue(oar) : 0f;
            float inc = _fOarTimeInc != null ? (float)_fOarTimeInc.GetValue(oar) : 3f;
            float fwd = _fOarFwdAngle != null ? (float)_fOarFwdAngle.GetValue(oar) : 30f;
            float up = _fOarUpAngle != null ? (float)_fOarUpAngle.GetValue(oar) : 20f;

            if ((mask & 1) != 0) t += Time.deltaTime * inc;
            else if ((mask & 2) != 0) t -= Time.deltaTime * inc;
            else if ((mask & 12) != 0) t += Time.deltaTime * inc;
            _fOarTime?.SetValue(oar, t);

            float a = Mathf.Sin(t) * fwd;
            float b = -Mathf.Sin(t + 1.5f) * up;
            if ((mask & 4) != 0)
            {
                left.transform.localRotation = Quaternion.Euler(-b, 0f, a);
                right.transform.localRotation = Quaternion.Euler(-b, 0f, -a);
            }
            else if ((mask & 8) != 0)
            {
                left.transform.localRotation = Quaternion.Euler(b, 0f, a);
                right.transform.localRotation = Quaternion.Euler(b, 0f, -a);
            }
            else
            {
                left.transform.localRotation = Quaternion.Euler(b, 0f, a);
                right.transform.localRotation = Quaternion.Euler(-b, 0f, -a);
            }
        }

        // Network receive & resync

        public static void OnRemote(LeopardStateMsg msg, NetPeer fromPeer)
        {
            if (!Active || msg == null) return;
            try
            {
                bool serverPush = SessionGateway.IsDedicatedCatchingUp || SessionGateway.IsServerPushInDedicated(fromPeer);
                if (serverPush || !Host) HandleOnClient(msg);
                else HandleOnHost(msg);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LeopardCompat] OnRemote: " + e.Message);
            }
        }

        private static void HandleOnHost(LeopardStateMsg msg)
        {
            var ctx = TryGetShipContext(msg.BoatIndex);
            if (ctx == null || msg.Kind != LeopardEventKind.Bell && !SimulatesLeopard(ctx)) return;
            uint actor = SessionGateway.SenderNetId();
            switch (msg.Kind)
            {
                case LeopardEventKind.Bell:
                    InvokeBell(ctx);
                    break;
                case LeopardEventKind.GunportToggle:
                    HandleGunportToggleRequest(ctx, msg.Index);
                    break;
                case LeopardEventKind.CarriageReq:
                    if (ctx.Carriages != null && msg.Index < ctx.Carriages.Length && ctx.Carriages[msg.Index] != null)
                    {
                        var c = ctx.Carriages[msg.Index] as MonoBehaviour;
                        if (msg.Flag && _mCarriageMoveAll != null)
                            c?.StartCoroutine((IEnumerator)_mCarriageMoveAll.Invoke(c, null));
                        else
                            _mCarriageMove.Invoke(c, null);
                    }
                    break;
                case LeopardEventKind.CannonFireReq:
                    if (ctx.Cannons != null && msg.Index < ctx.Cannons.Length && ctx.Cannons[msg.Index] != null)
                    {
                        var c = ctx.Cannons[msg.Index] as MonoBehaviour;
                        if (msg.Flag && _mCannonFireAll != null)
                        {
                            var scope = ctx.IsClone ? EnterShipScope(ctx.Ship, ctx.WalkCol) : default;
                            try { c?.StartCoroutine((IEnumerator)_mCannonFireAll.Invoke(c, null)); }
                            finally { ExitShipScope(scope); }
                        }
                        else
                        {
                            _mCannonFire.Invoke(c, null);
                        }
                    }
                    break;
                case LeopardEventKind.CannonFireAllReq:
                    if (ctx.Cannons != null && ctx.Cannons.Length > 0 && _mCannonFireAll != null)
                    {
                        MonoBehaviour portCannon = null, stbdCannon = null;
                        for (int i = 0; i < ctx.Cannons.Length && (portCannon == null || stbdCannon == null); i++)
                        {
                            var c = ctx.Cannons[i] as MonoBehaviour;
                            if (c == null) continue;
                            bool isPort = _fCannonPort != null && (bool)_fCannonPort.GetValue(c);
                            if (isPort && portCannon == null) portCannon = c;
                            else if (!isPort && stbdCannon == null) stbdCannon = c;
                        }
                        var scope = ctx.IsClone ? EnterShipScope(ctx.Ship, ctx.WalkCol) : default;
                        try
                        {
                            if (portCannon != null) portCannon.StartCoroutine((IEnumerator)_mCannonFireAll.Invoke(portCannon, null));
                            if (stbdCannon != null) stbdCannon.StartCoroutine((IEnumerator)_mCannonFireAll.Invoke(stbdCannon, null));
                        }
                        finally { ExitShipScope(scope); }
                    }
                    break;
                case LeopardEventKind.CutterLaunchReq:
                {
                    if (!EnsureConfirmedCutterProjected(ctx)) break;
                    if (ctx.IsClone) LaunchCloneCutter(ctx);
                    else
                    {
                        var tr = ctx.Ship?.transform.Find("boat leopard/structure_container/Wooden Rowboat");
                        var ctrl = tr != null ? tr.GetComponent(_cutterCtrlType) : null;
                        if (ctrl != null) _mCutterActivate?.Invoke(ctrl, new object[] { null });
                    }
                    break;
                }
                case LeopardEventKind.CutterHoistReq:
                {
                    if (!EnsureConfirmedCutterProjected(ctx)) break;
                    if (ctx.IsClone) HoistCloneCutter(ctx);
                    else
                    {
                        var tr = ctx.Ship?.transform.Find("boat leopard/structure_container/rowboat rope");
                        var ctrl = tr != null ? tr.GetComponent(_cutterRopeType) : null;
                        if (ctrl != null) _mCutterRopeActivate?.Invoke(ctrl, null);
                    }
                    break;
                }
                case LeopardEventKind.OarInput:
                    if (actor != 0)
                    {
                        if (msg.Index == 0) ctx.HostRemoteOars.Remove(actor);
                        else ctx.HostRemoteOars[actor] = msg.Index;
                        UpdateHostCombinedOars(ctx);
                    }
                    break;
            }
        }

        private static void HandleGunportToggleRequest(ShipContext ctx, byte group)
        {
            if (!SimulatesLeopard(ctx) || group > 2) return;
            if (ctx.IsClone)
                ToggleCloneGunportGroup(ctx, group, allowAudio: true);
            else
            {
                var native = FirstLiveTrapdoor(GunportList(ctx, group));
                if (native == null) return;
                _applying = true;
                try { native.OnActivate(); }
                finally { _applying = false; }
            }
            // Forwarded actions are authoritative requests, not server projections.
            // The native postfix is deliberately suppressed, so publish the actual result once.
            if (!SimulatesLeopard(ctx)) return;
            var first = FirstLiveTrapdoor(GunportList(ctx, group));
            if (first == null) return;
            Send(new LeopardStateMsg
            {
                Kind = LeopardEventKind.GunportState,
                Index = group,
                Flag = first.IsOpen(),
                BoatIndex = WireBoat(ctx.BoatIndex),
            });
        }

        private static void HandleOnClient(LeopardStateMsg msg)
        {
            var ctx = TryGetShipContext(msg.BoatIndex);
            ushort key = NormalizeBoat(msg.BoatIndex);
            if (ctx == null || _pendingSnapshots.ContainsKey(key) || _pendingCutterStates.ContainsKey(key))
            {
                bool cached = CachePendingLeopardState(key, msg);
                if (ctx == null) return;
                ReplayPending(ctx);
                if (cached) return;
            }
            ApplyPendingMessage(ctx, msg);
        }

        private static bool CachePendingLeopardState(ushort key, LeopardStateMsg msg)
        {
            if (msg.Kind == LeopardEventKind.Snapshot)
            {
                // A snapshot covers earlier reliable lifecycle changes. Preserve the stamped cut
                // if it describes this same phase, with the snapshot's newer confirmed position.
                _pendingSnapshots[key] = msg;
                if (_pendingCutterStates.TryGetValue(key, out var cut))
                {
                    if (cut.Flag != msg.Flag) _pendingCutterStates.Remove(key);
                    else _pendingCutterStates[key] = CutterCut(msg, cut.ReadyMask);
                }
                return true;
            }
            if (msg.Kind != LeopardEventKind.CutterState || msg.Index != 0) return false;
            _pendingCutterStates[key] = msg;
            return true;
        }

        private static LeopardStateMsg CutterCut(LeopardStateMsg msg, ulong tick) => new LeopardStateMsg
        {
            Kind = LeopardEventKind.CutterState, Flag = msg.Flag, ReadyMask = tick, BoatIndex = msg.BoatIndex,
            X = msg.X, Y = msg.Y, Z = msg.Z, Rx = msg.Rx, Ry = msg.Ry, Rz = msg.Rz, Rw = msg.Rw,
        };

        private static void ReplayPending(ShipContext ctx)
        {
            if (_pendingSnapshots.TryGetValue(ctx.BoatIndex, out var snapshot))
            {
                _pendingSnapshots.Remove(ctx.BoatIndex);
                ApplyPendingMessage(ctx, snapshot, applyCutter: !_pendingCutterStates.ContainsKey(ctx.BoatIndex));
            }
            if (_pendingCutterStates.TryGetValue(ctx.BoatIndex, out var cut))
            {
                _pendingCutterStates.Remove(ctx.BoatIndex);
                ApplyPendingMessage(ctx, cut);
            }
        }

        private static void ApplyPendingMessage(ShipContext ctx, LeopardStateMsg msg, bool applyCutter = true)
        {
            switch (msg.Kind)
            {
                case LeopardEventKind.Bell:
                    InvokeBell(ctx);
                    break;
                case LeopardEventKind.GunportState:
                    ApplyGunportGroup(ctx, msg.Index, msg.Flag, allowAudio: true);
                    break;
                case LeopardEventKind.CarriageMove:
                    if (ctx.Carriages != null && msg.Index < ctx.Carriages.Length && ctx.Carriages[msg.Index] != null)
                    {
                        var carriage = ctx.Carriages[msg.Index];
                        var cannon = ctx.Cannons[msg.Index];
                        bool curReady = cannon != null && (bool)_fCannonReady.GetValue(cannon);
                        bool moving = _fCarriageMoving != null && (bool)_fCarriageMoving.GetValue(carriage);
                        if (curReady != msg.Flag && !moving)
                        {
                            _applying = true;
                            try { _mCarriageMove.Invoke(carriage, null); }
                            finally { _applying = false; }
                        }
                    }
                    break;
                case LeopardEventKind.CannonFired:
                    if (ctx.Cannons != null && msg.Index < ctx.Cannons.Length && ctx.Cannons[msg.Index] != null)
                    {
                        var cannon = ctx.Cannons[msg.Index];
                        _fCannonReady?.SetValue(cannon, true);
                        _applying = true;
                        try { _mCannonFire.Invoke(cannon, null); }
                        finally { _applying = false; }
                    }
                    break;
                case LeopardEventKind.CutterState:
                {
                    var pos = new Vector3(msg.X, msg.Y, msg.Z);
                    var rot = new Quaternion(msg.Rx, msg.Ry, msg.Rz, msg.Rw);
                    if (msg.Index == 1 && msg.Flag)
                        ApplyClientCutterPose(ctx, msg.ReadyMask, pos, rot);
                    else
                        ApplyConfirmedCutter(ctx, msg, snapshot: false);
                    break;
                }
                case LeopardEventKind.OarState:
                    ctx.RemoteOarMask = msg.Index;
                    break;
                case LeopardEventKind.Snapshot:
                    ctx.HostSnapshotSent = true;
                    ApplyGunportGroup(ctx, 0, (msg.Index & 1) != 0, allowAudio: false);
                    ApplyGunportGroup(ctx, 1, (msg.Index & 2) != 0, allowAudio: false);
                    ApplyGunportGroup(ctx, 2, (msg.Index & 4) != 0, allowAudio: false);
                    SnapClientCannons(ctx, msg.ReadyMask);
                    if (applyCutter) ApplyConfirmedCutter(ctx, msg, snapshot: true);
                    ctx.RemoteOarMask = msg.Extra;
                    break;
            }
        }

        private static void InvokeBell(ShipContext ctx)
        {
            var tr = ctx?.Ship?.transform.Find("boat leopard/structure_container/bell");
            var bell = tr != null && _bellType != null ? tr.GetComponent(_bellType) : null;
            if (bell == null || _mBellActivate == null) return;
            _applying = true;
            try { _mBellActivate.Invoke(bell, new object[] { null }); }
            finally { _applying = false; }
        }

        private static void ApplyGunportGroup(ShipContext ctx, int group, bool open, bool allowAudio)
        {
            var list = GunportList(ctx, group);
            if (list == null || list.Count == 0) return;
            _applying = true;
            if (_fRecursive != null) _fRecursive.SetValue(null, true);
            try
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var tr = list[i];
                    var td = tr != null ? tr.GetComponent<GPButtonTrapdoor>() : null;
                    if (td != null && td.IsOpen() != open) td.OnActivate();
                }
            }
            finally
            {
                if (_fRecursive != null) _fRecursive.SetValue(null, false);
                _applying = false;
            }

            var ship = ctx.Ship;
            if (ship == null) return;
            if (group == 0)
            {
                if (!ctx.IsClone)
                {
                    _mToggleOverflows?.Invoke(null, null);
                }
                else if (ctx.Overflows != null)
                {
                    for (int i = 0; i < ctx.Overflows.Count; i++)
                        if (ctx.Overflows[i] != null) ctx.Overflows[i].SetActive(open);
                }
                var half = ship.transform.Find("boat leopard/mask water half");
                var full = ship.transform.Find("boat leopard/mask water full");
                if (half != null) half.gameObject.SetActive(open);
                if (full != null) full.gameObject.SetActive(!open);
                SyncInteriorTrigger(ctx, "interior trigger 2", open, allowAudio);
            }
            else if (group == 1)
            {
                SyncInteriorTrigger(ctx, "interior trigger 3", open, allowAudio);
            }
        }

        private static void SyncInteriorTrigger(ShipContext ctx, string triggerName, bool open, bool allowAudio)
        {
            var ship = ctx?.Ship;
            if (ship == null) return;
            var hull = ship.transform.Find("boat leopard");
            if (!ctx.IsClone && allowAudio && hull != null && GameState.currentBoat == hull && _mToggleAudio != null)
            {
                _mToggleAudio.Invoke(null, new object[] { triggerName });
                return;
            }
            var trig = ship.transform.Find("boat leopard/structure_container/" + triggerName);
            if (trig != null) trig.gameObject.SetActive(!open);
            if (ctx.IsClone && allowAudio && hull != null && GameState.currentBoat == hull && AudioMixers.instance != null)
            {
                if (open) AudioMixers.instance.outdoorSnapshot?.TransitionTo(2f);
                else AudioMixers.instance.indoorSnapshot?.TransitionTo(2f);
            }
        }

        private static void SnapClientCannons(ShipContext ctx, ulong readyMask)
        {
            if (ctx?.Cannons == null || ctx.Carriages == null) return;
            var embark = ctx.WalkCol;
            for (int i = 0; i < ctx.Cannons.Length && i < 64; i++)
            {
                var cannon = ctx.Cannons[i];
                var carriage = ctx.Carriages[i];
                if (cannon == null || carriage == null) continue;
                bool targetReady = (readyMask & (1UL << i)) != 0;
                bool curReady = (bool)_fCannonReady.GetValue(cannon);
                if (curReady == targetReady) continue;

                bool port = _fCarriagePort != null && (bool)_fCarriagePort.GetValue(carriage);
                var cannonTr = _fCarriageCannon?.GetValue(carriage) as Transform ?? cannon.transform;
                var deck = _fCarriageDeck?.GetValue(carriage) as Transform;
                Vector3 pos = targetReady ? Vector3.zero : new Vector3(0f, port ? 0.3f : -0.3f, 0f);
                Quaternion rot = targetReady ? Quaternion.Euler(0f, 0f, port ? 0f : 180f) : Quaternion.Euler(0f, 0f, -90f);

                cannonTr.localPosition = pos;
                cannonTr.localRotation = rot;
                if (embark != null && deck != null && cannonTr.parent != null)
                {
                    var walk = embark.transform.Find("structure_container/CANNONS/" + deck.name + "/" + cannonTr.parent.name + "/cannon");
                    if (walk != null)
                    {
                        walk.localPosition = pos;
                        walk.localRotation = rot;
                    }
                }
                _fCannonReady.SetValue(cannon, targetReady);
            }
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);
        private static bool IsFinite(Quaternion q) => IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w);

        private static void ApplyConfirmedCutter(ShipContext ctx, LeopardStateMsg msg, bool snapshot)
        {
            if (!snapshot && msg.Index != 0) return;
            var pos = new Vector3(msg.X, msg.Y, msg.Z);
            var rot = new Quaternion(msg.Rx, msg.Ry, msg.Rz, msg.Rw);
            if (!IsFinite(pos) || !IsFinite(rot)) return;
            bool accepted = snapshot ? ctx.CutterOrder.ApplySnapshot(msg.Flag) :
                ctx.CutterOrder.ApplyTransition(msg.Flag, msg.ReadyMask);
            if (!accepted) return;
            ctx.CutterProjection.Confirm(CutterCut(msg, ctx.CutterOrder.TransitionTick));
            ctx.CutterProjection.Complete(ApplyClientCutter(ctx, msg.Flag, pos, rot, ctx.CutterOrder.TransitionTick));
        }

        private static void ApplyClientCutterPose(ShipContext ctx, ulong tickRaw, Vector3 realPos, Quaternion rot)
        {
            if (ctx == null || ctx.CutterProjection.Pending || !IsFinite(realPos) || !IsFinite(rot) || !ctx.CutterOrder.Known || !ctx.CutterOrder.Active) return;
            var cutter = ctx.Cutter;
            if (cutter == null || !IsCutterActive(ctx) || !cutter.activeInHierarchy || !ctx.CutterOrder.AcceptPose(tickRaw)) return;
            EngageCutterSlave(ctx, cutter);
            var clock = Clock;
            if (clock == null) return;
            long tick = (long)tickRaw;
            ctx.CutterNet.Push(tick, realPos, rot);
            if (tick > ctx.CutterLatestTick)
            {
                ctx.CutterLatestTick = tick;
                double localNow = clock.LocalTimeMs;
                ctx.CutterPlayback.Observe(tick, localNow + clock.OffsetMs, localNow);
            }
        }

        private static bool ApplyClientCutter(ShipContext ctx, bool active, Vector3 realPos, Quaternion rot, ulong confirmedTick)
        {
            if (ctx == null) return false;
            var ship = ctx.Ship;
            var cutter = active || !ctx.IsClone ? EnsureCutter(ctx) : ctx.Cutter;

            SetCutterActiveFlag(ctx, active);
            if (ship != null)
            {
                var rowboat = ship.transform.Find("boat leopard/structure_container/Wooden Rowboat");
                var rope = ship.transform.Find("boat leopard/structure_container/rowboat rope");
                if (rowboat != null) rowboat.gameObject.SetActive(!active);
                if (rope != null) rope.gameObject.SetActive(active);
            }

            if (cutter == null) return !active;

            if (active)
            {
                if (!CoordSpace.Ready || !IsFinite(realPos) || !IsFinite(rot)) return false;
                EnsureCanonicalCutterStreamable(ctx, true);
                cutter.SetActive(true);
                if (!cutter.activeInHierarchy) return false;
                cutter.transform.SetPositionAndRotation(CoordSpace.RealToLocal(realPos), rot);
                var horizon = cutter.transform.Find("boat cutter")?.GetComponent<BoatHorizon>();
                if (horizon != null && _fBoatHorizonCooldown != null)
                    _fBoatHorizonCooldown.SetValue(horizon, 0f);
                if (!SimulatesLeopard(ctx))
                {
                    EngageCutterSlave(ctx, cutter);
                    ctx.CutterNet.Clear();
                    ctx.CutterPlayback.Reset();
                    ctx.CutterLatestTick = long.MinValue;
                    var clock = Clock;
                    if (clock != null && IsFinite(realPos) && IsFinite(rot))
                    {
                        long tick = confirmedTick != 0 ? (long)confirmedTick : clock.ServerTick;
                        ctx.CutterNet.Push(tick, realPos, rot);
                        ctx.CutterLatestTick = tick;
                        double localNow = clock.LocalTimeMs;
                        ctx.CutterPlayback.Observe(tick, localNow + clock.OffsetMs, localNow);
                    }
                }
            }
            else
            {
                ReleaseCutterSlave(ctx);
                EnsureCanonicalCutterStreamable(ctx, false);
                var cutterHull = cutter.transform.Find("boat cutter");
                if (cutterHull != null && GameState.currentBoat == cutterHull)
                    CoopBehaviour.Instance?.Teleport?.Request();
                cutter.SetActive(false);
            }
            return true;
        }
    }
}
