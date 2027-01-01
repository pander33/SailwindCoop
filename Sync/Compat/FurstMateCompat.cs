using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    /// Shares pets from Dixiecapt's FurstMate. Reflection bindings checked against released 0.9.6 and 0.9.9 DLLs.
    /// The WorldServer bubble leader runs pet AI. Guests render relayed poses and send interactions through WorldServer.
    /// Missing bindings disable pet synchronization.
    /// </summary>
    public static partial class FurstMateCompat
    {
        public const string Guid = "com.roy.furstmate";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static NetClock Clock => CoopBehaviour.Instance?.SessionClock;
        private static bool Guest => SyncEnabled &&
            (CoopBehaviour.Instance?.PlayingCoop == true || SessionGateway.IsDedicatedCatchingUp) &&
            !SessionGateway.IsHostOrBubbleLeader() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.FurstMate);
        private static bool GuestWorld => SyncEnabled && !Host &&
            SessionGateway.HasRemoteModFeature(ModFeatures.FurstMate) &&
            (SessionGateway.IsDedicatedCatchingUp || Guest);
        private static bool Host => SyncEnabled && CoopBehaviour.Instance?.PlayingCoop == true &&
            SessionGateway.IsHostOrBubbleLeader();

        // FurstMate packet payload tags
        private const byte MsgWorld = 1, MsgDogPose = 2, MsgCatPose = 3, MsgBirdPose = 4, MsgEvent = 5;
        private const byte MsgDogPurchase = 6, MsgDogPurchaseWorld = 7;
        private const byte ReqDogCmd = 10, ReqSleepSpot = 11, ReqPet = 12, ReqFeed = 13, ReqHere = 14, ReqBuyDog = 15,
                           ReqCatTame = 16, ReqBirdBeg = 17, ReqDogPurchaseStatus = 18;
        private const byte PetDog = 0, PetCat = 1, PetBird = 2;
        private const byte EvSay = 1, EvBark = 2, EvHowl = 3, EvPounce = 4, EvSplash = 5, EvCarry = 6;

        private const float PoseInterval = 0.1f;
        private const float WorldInterval = 1f;
        private static Guid _dogPurchaseWorld;
        private static float _nextPurchaseStatus;
        private static float _nextPurchaseWorldAnnounce;
        private static float _nextPurchaseWarning;
        private static Guid _warnedPurchase;
        private static byte[] _pendingWorldPayload;
        private static float _nextPendingWorldRetry;
        private static uint _pendingWorldBubble, _pendingWorldEpoch, _pendingWorldLeader;
        private static Dictionary<Guid, DogPurchaseJournal.Charge> PendingPurchases => CoopProfile.DogPurchases.Pending;

        // Reflected FurstMate API
        private static Type _plugin, _walker, _dog, _cat, _catKeeper, _birdKeeper, _flight, _gameBird, _perches, _home, _sounds,
                            _command, _stage, _mode, _body;
        private static FieldInfo _pInstance, _pDog, _pFood, _pBoughtDay, _pHadDog, _pBuyAskedAt, _pPrice, _pSpots;
        private static MethodInfo _pSpawn, _pBoatOf, _pNote, _pSaveObjectOf, _pOwned, _pPay, _pSetSleepSpot;
        private static PropertyInfo _pPuppyVoice;
        private static FieldInfo _wBoat, _wWorldBoat, _wWalkCol, _wAnim, _wModel, _wState, _wRough, _wSevere, _wStormy, _wRoute;
        private static MethodInfo _wSetState, _wPlayerAboard, _wSettle;
        private static FieldInfo _dCmd, _dPirate, _dPlaced, _dBox, _dPetUntil, _dShiver, _dFar, _dCallUntil;
        private static MethodInfo _dSay, _dBark, _dRunLoop, _dHush, _dSizeBox, _dSave, _dGive;
        private static PropertyInfo _dVolume;
        private static FieldInfo _cPlaced, _cBox, _cPetUntil, _cHunt, _cShiver;
        private static MethodInfo _cSay, _cUpdateVoice, _cHush, _cSizeBox, _cSave, _cThanks;
        private static FieldInfo _kInstance, _kCat, _kFood, _kFed, _kSunk, _kHadCat;
        private static MethodInfo _kSpawn;
        private static FieldInfo _bInstance, _bBird, _bWorld, _bShipOf, _bPerches, _bStage, _bFood, _bZeroHours, _bPerchPrefab,
                                 _bFlyPrefab, _bSize, _bOnYards;
        private static MethodInfo _bForget, _bAddLook, _bTame;
        private static FieldInfo _fRoot, _fP, _fF, _fCur, _fMode, _fState, _fW;
        private static MethodInfo _fShow, _fHang, _fSetState, _fBeats, _fCarry, _fBeg, _fFed;
        private static FieldInfo _bodyGo, _bodyAnim;
        private static FieldInfo _gBird, _gFish, _gBoat, _gModel;
        private static MethodInfo _gVoice, _gPlay, _gSplash;
        private static ConstructorInfo _ctorPerches, _ctorGameBird, _ctorFlight;
        private static MethodInfo _hFor, _hSaveString, _hLoad;
        private static PropertyInfo _hRadius;
        private static MethodInfo _sClip;

        private static readonly int WalkSpeedHash = Animator.StringToHash("WalkSpeed");
        private static readonly object BoxTrue = true;
        private static readonly object BoxFalse = false;
        private static readonly object BoxFloatNegOne = -1f;
        private static readonly object[] BoxInts = CreateBoxedInts(-1, 16);
        private static Dictionary<int, object> _cmdEnums, _modeEnums;
        private static readonly object[] _args0 = Array.Empty<object>();
        private static object[] _args1 = new object[1];
        private static object[] _args2 = new object[2];

        private static object[] CreateBoxedInts(int min, int max)
        {
            var arr = new object[max - min + 1];
            for (int i = 0; i < arr.Length; i++) arr[i] = min + i;
            return arr;
        }

        private static object Box(bool value) => value ? BoxTrue : BoxFalse;
        private static object BoxInt(int value) => value >= -1 && value <= 16 ? BoxInts[value + 1] : (object)value;

        private static Dictionary<int, object> BuildEnumMap(Type enumType)
        {
            if (enumType == null || !enumType.IsEnum) return null;
            var map = new Dictionary<int, object>();
            foreach (var v in Enum.GetValues(enumType)) map[Convert.ToInt32(v)] = v;
            return map;
        }

        private static object BoxEnum(Type enumType, Dictionary<int, object> cache, int value)
            => cache != null && cache.TryGetValue(value, out var boxed) ? boxed : Enum.ToObject(enumType, value);

        private static readonly List<string> _missing = new List<string>();

        // Session state
        private static bool _replaying;          // Suppress host notifications while replaying a guest interaction.
        private static float _nextPose, _nextWorld;
        private static string _lastWorldHomes;
        private static string _dogLoop = "";     // Remember the last loop requested by the host dog.
        private static readonly Dictionary<object, Vector3> _subFeet = new Dictionary<object, Vector3>();
        private static int _subFrame = -1;

        // The first snapshot must also apply an absent pet. A guest may already have loaded one from its own save.
        // Use a sentinel outside the host generation range to force that initial reconciliation.
        private const int NoGen = int.MinValue;
        private static int _dogGen = NoGen, _catGen = NoGen, _birdGen = NoGen;
        private static string _dogSave, _catSave;
        private static int _birdVessel = -1;
        private static PetPose _dogPose, _catPose;
        private static readonly PetPlayback _dogMotion = new PetPlayback();
        private static readonly PetPlayback _catMotion = new PetPlayback();
        private static readonly PetPlayback _birdMotion = new PetPlayback();

        private sealed class PetPlayback
        {
            private const float PetInterpDelayMs = 150f;
            private readonly NetTransform _motion = new NetTransform
            {
                InterpDelayMs = PetInterpDelayMs,
                SmoothUnderruns = true,
            };
            private Transform _parent;
            private int _generation;
            private long _latest = long.MinValue;
            private Vector3 _lastPos;
            private bool _hasLast;

            public PetPlayback()
            {
                _motion.ToWorldPos = position => _parent != null ? _parent.TransformPoint(position) : CoordSpace.RealToLocal(position);
                _motion.ToWorldRot = rotation => _parent != null ? _parent.rotation * rotation : rotation;
            }

            public void Clear()
            {
                _generation = 0;
                _latest = long.MinValue;
                _parent = null;
                _lastPos = Vector3.zero;
                _hasLast = false;
                _motion.Clear();
            }

            public bool Push(long tick, int generation, Vector3 position, Quaternion rotation)
            {
                if (tick < _latest && generation != _generation) return false;
                if (generation != _generation)
                {
                    _motion.Clear();
                    _generation = generation;
                    _hasLast = false;
                }
                Vector3 vel = Vector3.zero;
                if (_hasLast && tick > _latest)
                {
                    double dtSec = (tick - _latest) * 0.001;
                    if (dtSec > 0.0001 && dtSec <= 2.0)
                    {
                        Vector3 diff = position - _lastPos;
                        if (diff.sqrMagnitude <= 100f)
                            vel = diff / (float)dtSec;
                    }
                }
                _motion.Push(tick, position, rotation, vel);
                if (tick < _latest) return false;
                _lastPos = position;
                _hasLast = true;
                _latest = tick;
                return true;
            }

            public void Apply(Transform target, int generation)
            {
                if (target.parent == null || generation != _generation) return;
                var clock = Clock;
                if (clock == null) return;
                _parent = target.parent;
                _motion.InterpDelayMs = Mathf.Max(PetInterpDelayMs, Plugin.Cfg.InterpDelayMs.Value);
                _motion.Apply(target, clock.ServerTimeMs);
            }
        }

        private static void ReceivePetPose(BinaryReader reader, long tick, PetPlayback playback, ref PetPose current)
        {
            var pose = ReadPetPose(reader);
            if (playback.Push(tick, pose.Gen, pose.Pos, pose.Rot)) current = pose;
        }
        private static BirdPose _birdPose;
        private static float _nextDogBox, _nextCatBox;
        private static GameObject _guestFish;     // Fish held by the remote bird
        private static float _hashMismatchSince = -1f;

        private class PetPose
        {
            public int Gen;
            public bool Placed, Petting, Shiver, Rough, Severe, Stormy, Hunting;
            public Vector3 Pos;
            public Quaternion Rot;
            public int State, Cmd, Pirate;
            public float WalkSpeed;
            public string Loop = "";
        }

        private class BirdPose
        {
            public int Gen, Mode, State, Hash;
            public bool Fly, FlyActive;
            public Vector3 Pos;
            public Quaternion Rot;
            public float Norm;
        }

        // Plugin discovery

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            _missing.Clear();
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                {
                    Plugin.Logger.LogInfo("[FurstMateCompat] FurstMate not installed.");
                    return;
                }
                IsInstalled = true;
                string version = info.Metadata.Version.ToString();
                var asm = info.Instance != null ? info.Instance.GetType().Assembly
                    : AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "FurstMate");

                _plugin = T(asm, "FurstMate.FurstMatePlugin");
                _walker = T(asm, "FurstMate.DeckWalker");
                _dog = T(asm, "FurstMate.ShepherdDog");
                _cat = T(asm, "FurstMate.ShipCat");
                _catKeeper = T(asm, "FurstMate.CatKeeper");
                _birdKeeper = T(asm, "FurstMate.BirdKeeper");
                _flight = T(asm, "FurstMate.BirdFlight");
                _gameBird = T(asm, "FurstMate.GameBird");
                _perches = T(asm, "FurstMate.BirdPerches");
                _home = T(asm, "FurstMate.HomeRefs");
                _sounds = T(asm, "FurstMate.DogSounds");
                _command = T(asm, "FurstMate.Command");
                _stage = T(asm, "FurstMate.BirdKeeper+Stage");
                _mode = T(asm, "FurstMate.BirdFlight+Mode");
                _body = T(asm, "FurstMate.BirdFlight+Body");

                if (_missing.Count == 0)
                {
                    _pInstance = F(_plugin, "Instance"); _pDog = F(_plugin, "Dog"); _pFood = F(_plugin, "Food");
                    _pBoughtDay = F(_plugin, "BoughtDay"); _pHadDog = F(_plugin, "_hadDog"); _pBuyAskedAt = F(_plugin, "_buyAskedAt");
                    _pPrice = F(_plugin, "Price"); _pSpots = F(_plugin, "_spots");
                    _pSpawn = M(_plugin, "Spawn", typeof(BoatRefs), typeof(Vector3?), _command, typeof(Vector3?));
                    _pBoatOf = M(_plugin, "BoatOf", typeof(Transform)); _pNote = M(_plugin, "Note", typeof(string));
                    _pSaveObjectOf = M(_plugin, "SaveObjectOf", typeof(BoatRefs)); _pOwned = M(_plugin, "Owned", typeof(BoatRefs));
                    _pPay = M(_plugin, "Pay", typeof(int), typeof(int)); _pSetSleepSpot = M(_plugin, "SetSleepSpot", typeof(BoatRefs), typeof(Vector3));
                    _pPuppyVoice = P(_plugin, "PuppyVoice");

                    _wBoat = F(_walker, "Boat"); _wWorldBoat = F(_walker, "WorldBoat"); _wWalkCol = F(_walker, "WalkCol");
                    _wAnim = F(_walker, "_anim"); _wModel = F(_walker, "_model"); _wState = F(_walker, "_state");
                    _wRough = F(_walker, "_rough"); _wSevere = F(_walker, "_severe"); _wStormy = F(_walker, "_stormy"); _wRoute = F(_walker, "_route");
                    _wSetState = M(_walker, "SetState", typeof(int));
                    _wPlayerAboard = M(_walker, "PlayerAboard", typeof(Vector3).MakeByRefType());
                    _wSettle = M(_walker, "Settle", typeof(Vector3), typeof(float), typeof(float));

                    _dCmd = F(_dog, "Cmd"); _dPirate = F(_dog, "PirateStage"); _dPlaced = F(_dog, "_placed"); _dBox = F(_dog, "_box");
                    _dPetUntil = F(_dog, "_petUntil"); _dShiver = F(_dog, "_shiver"); _dFar = F(_dog, "_far"); _dCallUntil = F(_dog, "_callUntil");
                    _dSay = M(_dog, "Say", typeof(string)); _dBark = M(_dog, "Bark"); _dRunLoop = M(_dog, "RunLoop", typeof(AudioClip), typeof(float));
                    _dHush = M(_dog, "HushVoice", typeof(bool)); _dSizeBox = M(_dog, "SizeBox"); _dSave = M(_dog, "SaveString");
                    _dGive = M(_dog, "Give", _command); _dVolume = P(_dog, "Volume");

                    _cPlaced = F(_cat, "_placed"); _cBox = F(_cat, "_box"); _cPetUntil = F(_cat, "_petUntil"); _cHunt = F(_cat, "_hunt");
                    _cShiver = F(_cat, "_shiver");
                    _cSay = M(_cat, "Say", typeof(string)); _cUpdateVoice = M(_cat, "UpdateVoice", typeof(bool), typeof(float));
                    _cHush = M(_cat, "Hush", typeof(bool)); _cSizeBox = M(_cat, "SizeBox"); _cSave = M(_cat, "SaveString"); _cThanks = M(_cat, "Thanks");

                    _kInstance = F(_catKeeper, "Instance"); _kCat = F(_catKeeper, "Cat"); _kFood = F(_catKeeper, "Food");
                    _kFed = F(_catKeeper, "_fed"); _kSunk = F(_catKeeper, "_sunk"); _kHadCat = F(_catKeeper, "_hadCat");
                    _kSpawn = M(_catKeeper, "Spawn", typeof(BoatRefs), typeof(Vector3?), typeof(Vector3?));

                    _bInstance = F(_birdKeeper, "Instance"); _bBird = F(_birdKeeper, "Bird"); _bWorld = F(_birdKeeper, "_world");
                    _bShipOf = F(_birdKeeper, "_shipOf"); _bPerches = F(_birdKeeper, "_perches"); _bStage = F(_birdKeeper, "_stage");
                    _bFood = F(_birdKeeper, "Food"); _bZeroHours = F(_birdKeeper, "_zeroHours"); _bPerchPrefab = F(_birdKeeper, "_perchPrefab");
                    _bFlyPrefab = F(_birdKeeper, "_flyPrefab"); _bSize = F(_birdKeeper, "BirdSize"); _bOnYards = F(_birdKeeper, "OnYards");
                    _bForget = M(_birdKeeper, "ForgetBird"); _bAddLook = M(_birdKeeper, "AddLook"); _bTame = M(_birdKeeper, "Tame");

                    _fRoot = F(_flight, "Root"); _fP = F(_flight, "_p"); _fF = F(_flight, "_f"); _fCur = F(_flight, "_cur");
                    _fMode = F(_flight, "_mode"); _fState = F(_flight, "_state"); _fW = F(_flight, "W");
                    _fShow = M(_flight, "Show", _body); _fHang = M(_flight, "Hang", typeof(Transform)); _fSetState = M(_flight, "SetState", typeof(int));
                    _fBeats = M(_flight, "Beats"); _fCarry = M(_flight, "Carry", typeof(bool)); _fBeg = M(_flight, "Beg"); _fFed = M(_flight, "Fed");
                    _bodyGo = F(_body, "go"); _bodyAnim = F(_body, "anim");

                    _gBird = F(_gameBird, "Bird"); _gFish = F(_gameBird, "_fish"); _gBoat = F(_gameBird, "_boat"); _gModel = F(_gameBird, "_model");
                    _gVoice = M(_gameBird, "Voice", typeof(GameObject)); _gPlay = M(_gameBird, "Play", typeof(string));
                    _gSplash = M(_gameBird, "Splash", typeof(Vector3));

                    _ctorPerches = C(_perches, typeof(BoatRefs), typeof(bool));
                    _ctorGameBird = C(_gameBird, _birdKeeper, typeof(BoatRefs), _perches);
                    _ctorFlight = C(_flight, typeof(GameObject), typeof(GameObject), T(asm, "FurstMate.BirdWorld"), typeof(float));

                    _hFor = M(_home, "For", typeof(SaveableObject)); _hSaveString = M(_home, "SaveString"); _hLoad = M(_home, "Load", typeof(string));
                    _hRadius = P(_home, "Radius");
                    _sClip = M(_sounds, "Clip", typeof(string));
                }

                _syncEnabled = _missing.Count == 0;
                if (_syncEnabled)
                {
                    _cmdEnums = BuildEnumMap(_command);
                    _modeEnums = BuildEnumMap(_mode);
                    Plugin.Logger.LogInfo($"[FurstMateCompat] FurstMate v{version} detected; the host's pets are shared with the crew.");
                }
                else
                    Plugin.Logger.LogWarning($"[FurstMateCompat] FurstMate v{version} detected, but {_missing.Count} member(s) did not resolve " +
                        $"({string.Join(", ", _missing.Take(8).ToArray())}). Pet sync disabled, so each crewmate keeps their own pets. " +
                        "Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[FurstMateCompat] Detection threw. Pet sync disabled. " + e);
            }
        }

        private static Type T(Assembly asm, string name)
        {
            var t = asm?.GetType(name);
            if (t == null) _missing.Add(name);
            return t;
        }

        private static FieldInfo F(Type t, string name)
        {
            var f = t != null ? AccessTools.Field(t, name) : null;
            if (f == null) _missing.Add((t?.Name ?? "?") + "." + name);
            return f;
        }

        private static PropertyInfo P(Type t, string name)
        {
            var p = t != null ? AccessTools.Property(t, name) : null;
            if (p == null) _missing.Add((t?.Name ?? "?") + "." + name);
            return p;
        }

        private static MethodInfo M(Type t, string name, params Type[] args)
        {
            var m = t != null && args.All(a => a != null) ? AccessTools.Method(t, name, args) : null;
            if (m == null) _missing.Add((t?.Name ?? "?") + "." + name + "()");
            return m;
        }

        private static ConstructorInfo C(Type t, params Type[] args)
        {
            var c = t != null && args.All(a => a != null) ? AccessTools.Constructor(t, args) : null;
            if (c == null) _missing.Add((t?.Name ?? "?") + ".ctor");
            return c;
        }

        // Harmony registration

        private static HarmonyLib.Harmony _harmony;

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (!_syncEnabled) return;
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); } catch { }
                _harmony = null;
            }
            var dedicated = new HarmonyLib.Harmony((harmony?.Id ?? Plugin.Guid) + ".furstmate");
            try
            {
                var me = typeof(FurstMateCompat);
                HarmonyMethod H(string n) => new HarmonyMethod(me, n);
                MethodInfo Own(Type t, string n, params Type[] a) => AccessTools.Method(t, n, a);
                MethodInfo Require(MethodInfo m, string label) => m ?? throw new MissingMethodException("FurstMate", label);

                // Replace guest pet saves and AI updates with the host's snapshots.
                var guestSkips = new[]
                {
                    Require(Own(_plugin, "DogTick"), "FurstMatePlugin.DogTick"),
                    Require(Own(_plugin, "SpawnFromSave", typeof(string)), "FurstMatePlugin.SpawnFromSave(string)"),
                    Require(Own(_catKeeper, "Tick"), "CatKeeper.Tick"),
                    Require(Own(_catKeeper, "FromSave", typeof(string)), "CatKeeper.FromSave(string)"),
                    Require(Own(_birdKeeper, "Tick"), "BirdKeeper.Tick"),
                    Require(Own(_flight, "Tick", typeof(float)), "BirdFlight.Tick(float)"),
                    Require(Own(_gameBird, "DropFish", typeof(Vector3)), "GameBird.DropFish(Vector3)"),
                };
                foreach (var m in guestSkips)
                    dedicated.Patch(m, prefix: H(nameof(GuestSkipPrefix)));

                dedicated.Patch(Require(Own(_dog, "Update"), "ShepherdDog.Update"), prefix: H(nameof(DogUpdatePrefix)), postfix: H(nameof(DogUpdatePostfix)));
                dedicated.Patch(Require(Own(_cat, "Update"), "ShipCat.Update"), prefix: H(nameof(CatUpdatePrefix)));
                dedicated.Patch(Require(Own(_birdKeeper, "LateUpdate"), "BirdKeeper.LateUpdate"), postfix: H(nameof(BirdLateUpdatePostfix)));

                // Capture pet events on the host.
                dedicated.Patch(_dSay, prefix: H(nameof(DogSayPrefix)));
                dedicated.Patch(_dBark, postfix: H(nameof(DogBarkPostfix)));
                dedicated.Patch(_dRunLoop, prefix: H(nameof(DogRunLoopPrefix)));
                dedicated.Patch(_cSay, prefix: H(nameof(CatSayPrefix)));
                dedicated.Patch(_wSetState, postfix: H(nameof(WalkerSetStatePostfix)));
                dedicated.Patch(_gPlay, postfix: H(nameof(BirdPlayPostfix)));
                dedicated.Patch(_gSplash, postfix: H(nameof(BirdSplashPostfix)));
                dedicated.Patch(_fCarry, postfix: H(nameof(BirdCarryPostfix)));
                dedicated.Patch(Require(Own(_gameBird, "DropFish", typeof(Vector3)), "GameBird.DropFish(Vector3)"), prefix: H(nameof(HostDropFishPrefix)));
                dedicated.Patch(Require(Own(_gameBird, "FishLook"), "GameBird.FishLook"), prefix: H(nameof(GuestFishLookPrefix)));
                dedicated.Patch(_pNote, prefix: H(nameof(NotePrefix)));

                // When the host is ashore, pets can follow the nearest player on deck.
                dedicated.Patch(_wPlayerAboard, postfix: H(nameof(WalkerPlayerAboardPostfix)));
                dedicated.Patch(Require(Own(_walker, "PlayerFeet"), "DeckWalker.PlayerFeet"), postfix: H(nameof(WalkerPlayerFeetPostfix)));
                dedicated.Patch(Require(AccessTools.PropertyGetter(_gameBird, "PlayerAboard"), "GameBird.get_PlayerAboard"), postfix: H(nameof(BirdPlayerAboardPostfix)));
                dedicated.Patch(Require(AccessTools.PropertyGetter(_gameBird, "PlayerFeet"), "GameBird.get_PlayerFeet"), postfix: H(nameof(BirdPlayerFeetPostfix)));

                // Forward local guest interactions.
                dedicated.Patch(_dGive, prefix: H(nameof(GuestGivePrefix)));
                dedicated.Patch(Require(Own(_dog, "MarkSleepSpot"), "ShepherdDog.MarkSleepSpot"), prefix: H(nameof(GuestSleepSpotPrefix)));
                dedicated.Patch(Require(Own(_dog, "GetPetted"), "ShepherdDog.GetPetted"), prefix: H(nameof(PetUntilPrefix)), postfix: H(nameof(DogPettedPostfix)));
                dedicated.Patch(Require(Own(_cat, "GetPetted"), "ShipCat.GetPetted"), prefix: H(nameof(CatPetUntilPrefix)), postfix: H(nameof(CatPettedPostfix)));
                dedicated.Patch(Require(Own(_plugin, "Feed", typeof(PickupableItem)), "FurstMatePlugin.Feed(PickupableItem)"), prefix: H(nameof(DogFoodPrefix)), postfix: H(nameof(DogFoodPostfix)));
                dedicated.Patch(Require(Own(_catKeeper, "FeedAboard", typeof(PickupableItem)), "CatKeeper.FeedAboard(PickupableItem)"), prefix: H(nameof(CatFoodPrefix)), postfix: H(nameof(CatFoodPostfix)));
                dedicated.Patch(Require(Own(_catKeeper, "FeedAtTavern", typeof(PickupableItem)), "CatKeeper.FeedAtTavern(PickupableItem)"), prefix: H(nameof(CatFedPrefix)), postfix: H(nameof(CatTavernPostfix)));
                dedicated.Patch(Require(Own(_birdKeeper, "Offer", typeof(PickupableItem)), "BirdKeeper.Offer(PickupableItem)"), prefix: H(nameof(BirdOfferPrefix)), postfix: H(nameof(BirdOfferPostfix)));
                dedicated.Patch(_fBeg, prefix: H(nameof(GuestBegPrefix)));
                dedicated.Patch(Require(Own(_plugin, "CallHere"), "FurstMatePlugin.CallHere"), prefix: H(nameof(GuestCallHerePrefix)));
                dedicated.Patch(Require(Own(_plugin, "BuyClick"), "FurstMatePlugin.BuyClick"), prefix: H(nameof(GuestBuyClickPrefix)));

                _harmony = dedicated;
            }
            catch (Exception e)
            {
                try { dedicated.UnpatchSelf(); } catch { }
                _harmony = null;
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[FurstMateCompat] Patching threw. Pet sync disabled. " + e);
            }
        }

        public static void Unpatch()
        {
            try { _harmony?.UnpatchSelf(); } catch { }
            _harmony = null;
        }

        public static void OnAuthorityChanged()
        {
            _replaying = false;
            _nextPurchaseWorldAnnounce = 0f;
            if (_pendingWorldPayload != null && !PendingWorldMatchesCurrentScope()) ClearPendingWorld();
            _dogGen = _catGen = _birdGen = NoGen;
            _birdVessel=-1;
            _dogSave = _catSave = null;
            _dogPose = _catPose = null;
            _dogMotion.Clear();
            _catMotion.Clear();
            _birdMotion.Clear();
            _birdPose = null;
            _guestFish = null;
            _lastWorldHomes = null;
            _nextWorld = _nextPose = _nextDogBox = _nextCatBox = 0f;
            _hashMismatchSince = -1f;
            _dogLoop = null;
            _subFeet.Clear();
        }

        public static void Reset()
        {
            _dogPurchaseWorld = System.Guid.Empty;
            _nextPurchaseStatus = 0f;
            _nextPurchaseWorldAnnounce = 0f;
            _nextPurchaseWarning = 0f;
            _warnedPurchase = System.Guid.Empty;
            ClearPendingWorld();
            _replaying = false;
            _dogGen = _catGen = _birdGen = NoGen;
            _birdVessel=-1;
            _dogSave = _catSave = null;
            _dogPose = _catPose = null;
            _dogMotion.Clear(); _catMotion.Clear(); _birdMotion.Clear();
            _birdPose = null;
            _guestFish = null;
            _lastWorldHomes = null;
            _nextWorld = _nextPose = _nextDogBox = _nextCatBox = 0f;
            _hashMismatchSince = -1f;
            _dogLoop = null;
            _subFeet.Clear();
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[FurstMateCompat] " + error.Message);

        // Pet and world lookups

        private static object PluginInst => _pInstance?.GetValue(null);
        private static object CatKeeperInst => _kInstance?.GetValue(null);
        private static object BirdKeeperInst => _bInstance?.GetValue(null);
        private static Component Dog => PluginInst != null ? _pDog.GetValue(PluginInst) as Component : null;
        private static Component Cat => CatKeeperInst != null ? _kCat.GetValue(CatKeeperInst) as Component : null;
        private static object Bird => BirdKeeperInst != null ? _bBird.GetValue(BirdKeeperInst) : null;

        private static T Get<T>(FieldInfo f, object o) => o != null && f.GetValue(o) is T v ? v : default;
        private static object Call(MethodInfo m, object o, params object[] a) => m.Invoke(o, a);
        private static object Call0(MethodInfo m, object o) => m.Invoke(o, _args0);
        private static object Call1(MethodInfo m, object o, object a0)
        {
            var args = System.Threading.Interlocked.Exchange(ref _args1, null) ?? new object[1];
            args[0] = a0;
            try { return m.Invoke(o, args); }
            finally
            {
                args[0] = null;
                System.Threading.Interlocked.CompareExchange(ref _args1, args, null);
            }
        }
        private static object Call2(MethodInfo m, object o, object a0, object a1)
        {
            var args = System.Threading.Interlocked.Exchange(ref _args2, null) ?? new object[2];
            args[0] = a0;
            args[1] = a1;
            try { return m.Invoke(o, args); }
            finally
            {
                args[0] = null;
                args[1] = null;
                System.Threading.Interlocked.CompareExchange(ref _args2, args, null);
            }
        }

        private static BoatRefs BoatOf(Transform t) => t != null ? Call(_pBoatOf, null, t) as BoatRefs : null;

        private static int SceneIndexOf(BoatRefs b)
        {
            var so = b != null ? Call(_pSaveObjectOf, null, b) as SaveableObject : null;
            return so != null ? so.sceneIndex : -1;
        }

        /// <summary>Resolve a saved ship or home index using FurstMate's lookup rules.</summary>
        private static BoatRefs ResolveBoat(int sceneIndex)
        {
            if (sceneIndex < 0 || SaveLoadManager.instance == null) return null;
            var so = SaveLoadManager.instance.GetObject(sceneIndex);
            if (so == null) return null;
            BoatRefs home = null;
            try { home = Call(_hFor, null, so) as BoatRefs; } catch { }
            return home ?? BoatOf(so.transform);
        }

        private static string Gen(Component c) => c != null ? c.gameObject.GetInstanceID().ToString(CultureInfo.InvariantCulture) : "0";

        private static void Note(string text)
        {
            try { Call(_pNote, null, text); } catch { }
        }

        private static void Send(byte kind, Action<BinaryWriter> body, bool reliable = true)
        {
            if (!Host && !Guest) return;
            var clock = Clock;
            if (clock == null) return;
            SessionGateway.SendMod(CreateMessage(clock, kind, body), ModFeatures.FurstMate,
                reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }

        private static PetMessage CreateMessage(NetClock clock, byte kind, Action<BinaryWriter> body)
        {
            var data = FurstMatePacket.Write(clock, kind, body);
            PetMessage message = Host ? (PetMessage)new PetStateMsg() : new PetRequestMsg();
            message.Data = data;
            return message;
        }

        private static void WriteV3(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        private static Vector3 ReadV3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        private static void WriteQ(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }
        private static Quaternion ReadQ(BinaryReader r) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        private static Vector3 LocalFeet(BoatRefs boat)
        {
            var cc = Refs.charController;
            var walk = boat != null ? boat.walkCol : null;
            if (cc == null || walk == null) return Vector3.zero;
            return walk.InverseTransformPoint(cc.transform.position);
        }

        private static void ClearPendingWorld()
        {
            _pendingWorldPayload = null;
            _nextPendingWorldRetry = 0f;
            _pendingWorldBubble = _pendingWorldEpoch = _pendingWorldLeader = 0;
        }

        private static void CapturePendingWorldScope()
        {
            var route = CoopBehaviour.Instance?.Authority;
            if (route?.HasBubbleAssignment != true) return;
            _pendingWorldBubble = route.ActiveBubbleId;
            _pendingWorldEpoch = route.ActiveBubbleEpoch;
            _pendingWorldLeader = route.LeaderNetId;
        }

        private static bool PendingWorldMatchesCurrentScope()
        {
            var route = CoopBehaviour.Instance?.Authority;
            if (route?.HasBubbleAssignment != true) return _pendingWorldBubble == 0;
            // A catch-up baseline can precede the very first assignment.
            if (_pendingWorldBubble == 0) CapturePendingWorldScope();
            return _pendingWorldBubble == route.ActiveBubbleId && _pendingWorldEpoch == route.ActiveBubbleEpoch &&
                _pendingWorldLeader == route.LeaderNetId;
        }

        // Periodic pet updates
        public static void Tick()
        {
            if (_pendingWorldPayload != null && !PendingWorldMatchesCurrentScope()) ClearPendingWorld();
            if (Guest && _pendingWorldPayload != null && Time.unscaledTime >= _nextPendingWorldRetry)
            {
                _nextPendingWorldRetry = Time.unscaledTime + 0.5f;
                byte[] retryData = _pendingWorldPayload;
                _pendingWorldPayload = null;
                try
                {
                    using (var ms = new MemoryStream(retryData, writable: false))
                    using (var reader = new BinaryReader(ms))
                        OnWorld(reader, retryData);
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[FurstMateCompat] Pending world retry failed: " + e.Message); }
            }
            float now = Time.unscaledTime;
            if (_dogPurchaseWorld != System.Guid.Empty && PendingPurchases.TryGetValue(_dogPurchaseWorld, out var purchase))
            {
                if (Guest && now >= _nextPurchaseStatus)
                {
                    _nextPurchaseStatus = now + 3f;
                    Request(ReqDogPurchaseStatus, w => WritePurchaseId(w, _dogPurchaseWorld, purchase.Purchase));
                }
                if (_nextPurchaseWarning == 0f) _nextPurchaseWarning = now + 9f;
                if (now >= _nextPurchaseWarning && _warnedPurchase != purchase.Purchase)
                {
                    _warnedPurchase = purchase.Purchase;
                    Note("Dog purchase outcome is unconfirmed. Do not buy again; contact the server administrator if it remains unresolved.");
                }
            }
            else
            {
                _nextPurchaseWarning = 0f;
                _warnedPurchase = System.Guid.Empty;
            }
            if (!Host) return;
            if (SessionGateway.IsDedicatedPlaying && _dogPurchaseWorld == System.Guid.Empty && now >= _nextPurchaseWorldAnnounce)
            {
                _nextPurchaseWorldAnnounce = now + 3f;
                var world = HostPurchaseWorld();
                // Do not publish our provisional token as a confirmed world.
                // The server echoes the durable canonical token to its author.
                Send(MsgDogPurchaseWorld, w => w.Write(world.ToByteArray()));
            }
            if (now >= _nextWorld)
            {
                _nextWorld = now + WorldInterval;
                try { SendWorld(); } catch (Exception e) { Plugin.Logger.LogWarning("[FurstMateCompat] World send failed: " + e.Message); }
            }
            if (now >= _nextPose)
            {
                _nextPose = now + PoseInterval;
                try { SendPoses(); } catch (Exception e) { Plugin.Logger.LogWarning("[FurstMateCompat] Pose send failed: " + e.Message); }
            }
        }
    }

    // Pure playback policy; only guest presentation calls it, never native AI
    // or a leader's original audio. Preserve petting pant and pirate warnings.
    internal static class FurstMateAudioPolicy
    {
        internal static bool ShouldReplayDogLoop(bool sleeping, bool petting, bool stormy, bool severe, string sound) =>
            !string.IsNullOrEmpty(sound) &&
            !(sleeping && !petting && (stormy || severe) && string.Equals(sound, "pant", StringComparison.Ordinal));

        internal static bool ShouldReplaySolitudeHowl(bool sleeping) => !sleeping;
    }

    internal static class FurstMatePacket
    {
        internal static byte[] Write(NetClock clock, byte kind, Action<BinaryWriter> body)
        {
            using (var data = new MemoryStream())
            using (var writer = new BinaryWriter(data))
            {
                writer.Write(kind);
                writer.Write(clock.ServerTick);
                body(writer);
                writer.Flush();
                return data.ToArray();
            }
        }
    }

}
