using System;
using System.IO;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class FurstMateCompat
    {
        // Dog and cat playback

        private static bool DogUpdatePrefix(Component __instance, out float __state)
        {
            __state = float.NaN;
            if (!SyncEnabled) return true;
            try
            {
                if (GuestWorld)
                {
                    DrivePet(__instance, _dogPose, _dogGen, isDog: true);
                    return false;
                }
                if (Host) __state = Get<float>(_dCallUntil, __instance);
                return true;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                return true;
            }
        }

        // UpdateVoice advances the solitude timer when the dog howls. Observe that transition on the host.
        private static void DogUpdatePostfix(Component __instance, float __state)
        {
            try
            {
                if (!Host || float.IsNaN(__state)) return;
                if (!Mathf.Approximately(Get<float>(_dCallUntil, __instance), __state))
                {
                    bool pup = PluginInst != null && (bool)_pPuppyVoice.GetValue(PluginInst, null);
                    SendEvent(PetDog, EvHowl, pup ? "puppy_whine" : "howl", Vector3.zero, 0);
                }
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static bool CatUpdatePrefix(Component __instance)
        {
            if (!SyncEnabled) return true;
            try
            {
                if (!GuestWorld) return true;
                DrivePet(__instance, _catPose, _catGen, isDog: false);
                return false;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                return true;
            }
        }

        private static void DrivePet(Component pet, PetPose pose, int gen, bool isDog)
        {
            try
            {
                float dt = Time.deltaTime;
                if (dt <= 0f)
                {
                    Call1(isDog ? _dHush : _cHush, pet, BoxTrue);
                    return;
                }
                Call1(isDog ? _dHush : _cHush, pet, BoxFalse);
                if (pose == null || pose.Gen != gen) return;

                // Mirror the pet's visibility when its player boards.
                var placedField = isDog ? _dPlaced : _cPlaced;
                var model = Get<GameObject>(_wModel, pet);
                var box = Get<BoxCollider>(isDog ? _dBox : _cBox, pet);
                if (Get<bool>(placedField, pet) != pose.Placed || (model != null && model.activeSelf != pose.Placed))
                {
                    placedField.SetValue(pet, Box(pose.Placed));
                    if (model != null) model.SetActive(pose.Placed);
                    if (box != null) box.enabled = pose.Placed;
                    _wState.SetValue(pet, BoxInt(-1));
                }

                (isDog ? _dogMotion : _catMotion).Apply(pet.transform, gen);

                if (Get<int>(_wState, pet) != pose.State) Call1(_wSetState, pet, BoxInt(pose.State));
                var anim = Get<Animator>(_wAnim, pet);
                if (anim != null && anim.isActiveAndEnabled) anim.SetFloat(WalkSpeedHash, pose.WalkSpeed);

                _wRough.SetValue(pet, Box(pose.Rough));
                _wSevere.SetValue(pet, Box(pose.Severe));
                _wStormy.SetValue(pet, Box(pose.Stormy));
                if (isDog)
                {
                    _dCmd.SetValue(pet, BoxEnum(_command, _cmdEnums, pose.Cmd));
                    _dPirate.SetValue(pet, BoxInt(pose.Pirate));
                    _dShiver.SetValue(pet, Box(pose.Shiver));
                    _dPetUntil.SetValue(pet, pose.Petting ? (object)(Time.time + 1f) : BoxFloatNegOne);
                    // Followers play the simulator's loop directly, bypassing native
                    // 0.9.9 UpdateVoice. Keep its local sleeping storm-pant gate.
                    AudioClip loop = FurstMateAudioPolicy.ShouldReplayDogLoop(GameState.sleeping, pose.Petting,
                        pose.Stormy, pose.Severe, pose.Loop) ? Call1(_sClip, null, pose.Loop) as AudioClip : null;
                    Call2(_dRunLoop, pet, loop, dt);
                }
                else
                {
                    _cShiver.SetValue(pet, Box(pose.Shiver));
                    _cHunt.SetValue(pet, pose.Hunting ? BoxInts[2] : BoxInts[1]);
                    _cPetUntil.SetValue(pet, pose.Petting ? (object)(Time.time + 1f) : BoxFloatNegOne);
                    Call2(_cUpdateVoice, pet, Box(pose.Petting), dt);
                }

                float due = isDog ? _nextDogBox : _nextCatBox;
                if (Time.unscaledTime >= due)
                {
                    if (isDog) _nextDogBox = Time.unscaledTime + 0.5f; else _nextCatBox = Time.unscaledTime + 0.5f;
                    Call0(isDog ? _dSizeBox : _cSizeBox, pet);
                }
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        // Bird playback

        private static bool BuildBirdPuppet(object keeper, BoatRefs boat, float size)
        {
            if (boat == null || boat.walkCol == null) return false;
            try
            {
                var perchPrefab = _bPerchPrefab.GetValue(keeper) as GameObject;
                var flyPrefab = _bFlyPrefab.GetValue(keeper) as GameObject;
                if (perchPrefab == null || flyPrefab == null) return false;
                var onYards = _bOnYards.GetValue(keeper) as BepInEx.Configuration.ConfigEntry<bool>;
                var scan = _ctorPerches.Invoke(new object[] { boat, onYards != null && onYards.Value });
                var world = _ctorGameBird.Invoke(new object[] { keeper, boat, scan });
                var flight = _ctorFlight.Invoke(new object[] { perchPrefab, flyPrefab, world, size });
                _gBird.SetValue(world, flight);
                var root = _fRoot.GetValue(flight) as Transform;
                Call(_gVoice, world, root.gameObject);
                _bBird.SetValue(keeper, flight);
                _bWorld.SetValue(keeper, world);
                _bShipOf.SetValue(keeper, boat);
                _bPerches.SetValue(keeper, scan);
                Call(_bAddLook, keeper);
                var model = _gModel.GetValue(world) as Transform;
                if (model != null) Call(_fHang, flight, model);

                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[FurstMateCompat] Could not build the booby for a crewmate's ship: " + e.Message);
                return false;
            }
        }

        private static void BirdLateUpdatePostfix(object __instance)
        {
            try
            {
                if (!Guest) return;
                var bird = _bBird.GetValue(__instance);
                var pose = _birdPose;
                if (bird == null || pose == null || pose.Gen != _birdGen) return;
                try
                {
                    var world = _bWorld.GetValue(__instance);
                    var model = world != null ? _gModel.GetValue(world) as Transform : null;
                    var root = _fRoot.GetValue(bird) as Transform;
                    if (model == null || root == null) return;

                    if (root.parent != model) Call1(_fHang, bird, model);
                    _fMode.SetValue(bird, BoxEnum(_mode, _modeEnums, pose.Mode));

                    var p = _fP.GetValue(bird);
                    var f = _fF.GetValue(bird);
                    var want = pose.Fly ? f : p;
                    var wantAnim = _bodyAnim.GetValue(want) as Animator;
                    if (!ReferenceEquals(_fCur.GetValue(bird), want))
                    {
                        Call1(_fShow, bird, want);
                        if (wantAnim != null) { wantAnim.Rebind(); if (pose.Hash != 0) wantAnim.Play(pose.Hash, 0, pose.Norm); }
                    }
                    var fGo = _bodyGo.GetValue(f) as GameObject;
                    if (pose.Fly && fGo != null && fGo.activeSelf != pose.FlyActive) fGo.SetActive(pose.FlyActive);

                    float dt = Time.deltaTime;
                    _birdMotion.Apply(root, _birdGen);

                    if (Get<int>(_fState, bird) != pose.State) Call1(_fSetState, bird, BoxInt(pose.State));
                    // Brief actions use a State pulse. A longer clip change can be played directly.
                    if (wantAnim != null && wantAnim.isActiveAndEnabled && pose.Hash != 0 && !wantAnim.IsInTransition(0))
                    {
                        if (wantAnim.GetCurrentAnimatorStateInfo(0).shortNameHash != pose.Hash)
                        {
                            if (_hashMismatchSince < 0f) _hashMismatchSince = Time.unscaledTime;
                            else if (Time.unscaledTime - _hashMismatchSince > 0.25f)
                            {
                                wantAnim.Play(pose.Hash, 0, pose.Norm);
                                _hashMismatchSince = -1f;
                            }
                        }
                        else _hashMismatchSince = -1f;
                    }
                    if (pose.Fly && pose.FlyActive) Call0(_fBeats, bird);
                }
                catch (Exception error) { PatchGuard.Fail(Report, error); }
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        // Guest AI overrides

        private static bool GuestSkipPrefix() => !GuestWorld;

        // Host pet events

        private static void SendEvent(byte pet, byte ev, string name, Vector3 v, int i)
        {
            Send(MsgEvent, w => { w.Write(pet); w.Write(ev); w.Write(name ?? ""); WriteV3(w, v); w.Write(i); });
        }

        private static void DogSayPrefix(string sound)
        {
            if (!SyncEnabled) return;
            try { if (Host) SendEvent(PetDog, EvSay, sound, Vector3.zero, 0); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }
        private static void DogBarkPostfix()
        {
            try
            {
                if (Host) SendEvent(PetDog, EvBark, "", Vector3.zero, 0);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }
        private static void CatSayPrefix(string sound)
        {
            if (!SyncEnabled) return;
            try { if (Host) SendEvent(PetCat, EvSay, sound, Vector3.zero, 0); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void DogRunLoopPrefix(AudioClip want)
        {
            if (!SyncEnabled) return;
            try
            {
                if (!Host) return;
                string n = want != null ? want.name : "";
                _dogLoop = n.StartsWith("furstmate ", StringComparison.Ordinal) ? n.Substring(10) : n;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        // Send the pounce as an event because it can finish between two pose samples.
        private static void WalkerSetStatePostfix(Component __instance, int s)
        {
            try
            {
                if (Host && s == 10 && _cat.IsInstanceOfType(__instance)) SendEvent(PetCat, EvPounce, "", Vector3.zero, 0);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdPlayPostfix(string sound)
        {
            try
            {
                // Each animator supplies wing beats locally. Only bird calls need an event.
                if (Host && sound != "beat") SendEvent(PetBird, EvSay, sound, Vector3.zero, 0);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdSplashPostfix(object __instance, Vector3 at)
        {
            try
            {
                if (!Host) return;
                var model = _gModel.GetValue(__instance) as Transform;
                if (model != null) SendEvent(PetBird, EvSplash, "", model.InverseTransformPoint(at), 0);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdCarryPostfix(object __instance, bool on)
        {
            try
            {
                if (!Host) return;
                var world = _fW.GetValue(__instance);
                var fish = world != null ? _gFish.GetValue(world) as GameObject : null;
                var sp = fish != null ? fish.GetComponent<SaveablePrefab>() : null;
                SendEvent(PetBird, EvCarry, "", Vector3.zero, on && sp != null ? sp.prefabIndex : -1);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        // Publish the dropped fish through item sync after FurstMate creates it.
        private static bool HostDropFishPrefix(object __instance, Vector3 at)
        {
            if (!Host) return true;
            try
            {
                var fish = _gFish.GetValue(__instance) as GameObject;
                var boat = _gBoat.GetValue(__instance) as BoatRefs;
                if (fish == null && OceanFishes.instance != null && boat != null) fish = OceanFishes.instance.GetFish(boat.transform);
                if (fish == null) return false;
                var go = UnityEngine.Object.Instantiate(fish, at, Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f));
                var item = go.GetComponent<ShipItem>();
                if (item == null) { UnityEngine.Object.Destroy(go); return false; }
                ItemSync.DisableTemplateMeshCollider(item);
                item.sold = true;
                var sp = go.GetComponent<SaveablePrefab>();
                if (sp != null) { sp.Start(); sp.RegisterToSave(); }
                _gFish.SetValue(__instance, null);
                ItemSync.Instance?.HostRefreshNextTick();

            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[FurstMateCompat] The booby's fish could not be dropped: " + e.Message);
            }
            return false;
        }

        // Display the fish selected by the host.
        private static bool GuestFishLookPrefix(object __instance, ref GameObject __result)
        {
            if (!Guest) return true;
            try
            {
                __result = null;
                var fish = _guestFish;
                _gFish.SetValue(__instance, fish);
                var mf = fish != null ? fish.GetComponent<MeshFilter>() : null;
                var mr = fish != null ? fish.GetComponent<MeshRenderer>() : null;
                if (mf == null || mr == null) return false;
                var go = new GameObject("the fish in her bill");
                go.AddComponent<MeshFilter>().sharedMesh = mf.sharedMesh;
                go.AddComponent<MeshRenderer>().sharedMaterials = mr.sharedMaterials;
                go.transform.localScale = fish.transform.lossyScale;
                __result = go;
                return false;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                __result = null;
                return false;
            }
        }

        private static bool NotePrefix() => !_replaying;

        // Crew-aware player lookup

        private static bool CrewmateAboard(BoatRefs boat, Transform frame, Vector3 near, bool home, out Vector3 feetWorld)
        {
            feetWorld = Vector3.zero;
            var players = CoopBehaviour.Instance?.Players;
            if (players == null || boat == null || frame == null) return false;
            float radius = 20f;
            if (home) { try { radius = (float)_hRadius.GetValue(null, null); } catch { } }
            return players.TryGetNearestCrewFeet(frame, near, home ? radius : 0f, home ? null : boat.transform, out feetWorld);
        }

        private static void WalkerPlayerAboardPostfix(Component __instance, ref bool __result, ref Vector3 pl)
        {
            try
            {
                if (!Host || __result) return;
                var boat = Get<BoatRefs>(_wBoat, __instance);
                var frame = Get<Transform>(_wWorldBoat, __instance);
                if (boat == null || frame == null) return;
                if (!CrewmateAboard(boat, frame, __instance.transform.position, _home.IsInstanceOfType(boat), out var feet)) return;
                pl = frame.InverseTransformPoint(feet);
                __result = true;
                if (_subFrame != Time.frameCount) { _subFrame = Time.frameCount; _subFeet.Clear(); }
                _subFeet[__instance] = pl;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void WalkerPlayerFeetPostfix(Component __instance, ref Vector3 __result)
        {
            try
            {
                if (!Host || _subFrame != Time.frameCount) return;
                if (_subFeet.TryGetValue(__instance, out var feet)) __result = feet;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdPlayerAboardPostfix(object __instance, ref bool __result)
        {
            try
            {
                if (!Host || __result) return;
                var boat = _gBoat.GetValue(__instance) as BoatRefs;
                var model = _gModel.GetValue(__instance) as Transform;
                if (model != null && CrewmateAboard(boat, model, model.position, false, out _)) __result = true;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdPlayerFeetPostfix(object __instance, ref Vector3 __result)
        {
            try
            {
                if (!Host) return;
                var boat = _gBoat.GetValue(__instance) as BoatRefs;
                if (boat == null || BoatOf(GameState.currentBoat) == boat) return;
                var model = _gModel.GetValue(__instance) as Transform;
                if (model != null && CrewmateAboard(boat, model, model.position, false, out var feet)) __result = feet;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        // Forwarding guest interactions

        private static void Request(byte kind, Action<BinaryWriter> body)
        {

            Send(kind, body);
        }

        private static bool GuestGivePrefix(object[] __args)
        {
            if (!Guest) return true;
            try
            {
                if (__args == null || __args.Length == 0) return false;
                int c = Convert.ToInt32(__args[0]);
                Request(ReqDogCmd, w => w.Write(c));
                return false;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                return false;
            }
        }

        private static void GuestSleepSpotPrefix(Component __instance)
        {
            if (!Guest) return;
            try
            {
                var args = new object[] { Vector3.zero };
                if (!(bool)_wPlayerAboard.Invoke(__instance, args)) return;
                var spot = (Vector3)Call(_wSettle, __instance, (Vector3)args[0], 0.2f, 2.5f);
                int idx = SceneIndexOf(Get<BoatRefs>(_wBoat, __instance));
                Request(ReqSleepSpot, w => { w.Write(idx); WriteV3(w, spot); });
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void PetUntilPrefix(Component __instance, out float __state)
        {
            __state = float.MaxValue;
            if (!Guest) return;
            try { __state = Get<float>(_dPetUntil, __instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void CatPetUntilPrefix(Component __instance, out float __state)
        {
            __state = float.MaxValue;
            if (!Guest) return;
            try { __state = Get<float>(_cPetUntil, __instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void DogPettedPostfix(Component __instance, float __state)
        {
            try
            {
                if (Guest && Get<float>(_dPetUntil, __instance) > __state) Request(ReqPet, w => w.Write(PetDog));
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void CatPettedPostfix(Component __instance, float __state)
        {
            try
            {
                if (Guest && Get<float>(_cPetUntil, __instance) > __state) Request(ReqPet, w => w.Write(PetCat));
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void DogFoodPrefix(object __instance, out float __state)
        {
            __state = float.MaxValue;
            if (!Guest) return;
            try { __state = Get<float>(_pFood, __instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void DogFoodPostfix(object __instance, float __state)
        {
            try
            {
                float delta = Get<float>(_pFood, __instance) - __state;
                if (Guest && delta > 0f) Request(ReqFeed, w => { w.Write(PetDog); w.Write(delta); w.Write(false); });
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void CatFoodPrefix(object __instance, out float __state)
        {
            __state = float.MaxValue;
            if (!Guest) return;
            try { __state = Get<float>(_kFood, __instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void CatFoodPostfix(object __instance, float __state)
        {
            try
            {
                float delta = Get<float>(_kFood, __instance) - __state;
                if (Guest && delta > 0f) Request(ReqFeed, w => { w.Write(PetCat); w.Write(delta); w.Write(false); });
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void CatFedPrefix(object __instance, out bool __state)
        {
            __state = true;
            if (!Guest) return;
            try { __state = Get<bool>(_kFed, __instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void CatTavernPostfix(object __instance, bool __state)
        {
            try
            {
                if (!Guest || __state || !Get<bool>(_kFed, __instance)) return;
                var boat = BoatOf(GameState.currentBoat);
                int idx = SceneIndexOf(boat);
                var feet = LocalFeet(boat);
                Request(ReqCatTame, w => { w.Write(idx); WriteV3(w, feet); });
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdOfferPrefix(object __instance, out float __state)
        {
            __state = float.NaN;
            if (!Guest) return;
            try { __state = Get<float>(_bFood, __instance) + 1000f * Convert.ToInt32(_bStage.GetValue(__instance)); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void BirdOfferPostfix(object __instance, float __state, bool __result)
        {
            try
            {
                if (!Guest || !__result || float.IsNaN(__state)) return;
                int stageBefore = Mathf.FloorToInt((__state + 1f) / 1000f);
                float foodBefore = __state - stageBefore * 1000f;
                int stageNow = Convert.ToInt32(_bStage.GetValue(__instance));
                float delta = Mathf.Max(0f, Get<float>(_bFood, __instance) - foodBefore);
                bool tamed = stageNow != stageBefore;
                Request(ReqFeed, w => { w.Write(PetBird); w.Write(delta); w.Write(tamed); });
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static bool GuestBegPrefix()
        {
            if (!Guest) return true;
            try
            {
                Request(ReqBirdBeg, w => { });
                return false;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                return false;
            }
        }

        private static bool GuestCallHerePrefix()
        {
            if (!Guest) return true;
            try
            {
                BoatRefs target = BoatOf(GameState.currentBoat);
                if (target == null)
                {
                    try { target = AccessTools.Method(_home, "Here")?.Invoke(null, null) as BoatRefs; } catch { }
                }
                if (target == null)
                {
                    Note("Stand on a ship of yours, or in a home of yours, to call her.");
                    return false;
                }
                int idx = SceneIndexOf(target);
                var feet = LocalFeet(target);
                Request(ReqHere, w => { w.Write(idx); WriteV3(w, feet); });
                return false;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                return false;
            }
        }

        private static bool GuestBuyClickPrefix(object __instance)
        {
            // Promotion does not settle a speculative guest charge. Fence the
            // native shop path before deciding which role handles this click.
            if (SyncEnabled && SessionGateway.IsDedicatedActive &&
                CoopProfile.DogPurchases.BlocksNativePurchase(_dogPurchaseWorld))
                return false;
            if (!Guest) return true;
            try { return RequestDogPurchase(__instance); }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                return false;
            }
        }

        private static bool RequestDogPurchase(object plugin)
        {
            Guid world = _dogPurchaseWorld;
            if (PendingPurchases.ContainsKey(world)) return false;
            float asked = Get<float>(_pBuyAskedAt, plugin);
            if (Dog != null || Time.time - asked > 8f) return true; // Let FurstMate show the purchase price or explain why the purchase is unavailable.
            if (world == System.Guid.Empty)
            {
                Note("The host's dog shop is still loading. Try again shortly.");
                return false;
            }
            _pBuyAskedAt.SetValue(plugin, -100f);
            var boat = BoatOf(GameState.currentBoat) ?? BoatOf(GameState.lastOwnedBoat);
            var price = _pPrice.GetValue(plugin) as BepInEx.Configuration.ConfigEntry<int>;
            if (price == null || boat == null || boat.walkCol == null) return false;
            int idx = SceneIndexOf(boat);
            var feet = LocalFeet(boat);
            bool shared = WalletSync.Instance?.Shared == true;
            int[] charge = Array.Empty<int>();
            if (!shared && !TryPay(price.Value, out charge))
            {
                Note("You cannot afford the dog.");
                return false;
            }
            var purchase = new DogPurchaseJournal.Charge { Purchase = System.Guid.NewGuid(), Currency = charge };
            PendingPurchases.Add(world, purchase);
            if (!SessionGateway.IsDedicatedPlaying && !CoopProfile.SaveFromGame())
            {
                PendingPurchases.Remove(world);
                Refund(charge, WalletSync.WalletForProfile);
                Note("Could not save your character profile. The dog purchase was cancelled.");
                return false;
            }
            _nextPurchaseStatus = Time.unscaledTime + 3f;
            Request(ReqBuyDog, w =>
            {
                WritePurchaseId(w, world, purchase.Purchase);
                w.Write(idx); WriteV3(w, feet); w.Write(price.Value); w.Write(shared);
            });
            return false;
        }
    }
}
