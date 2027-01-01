using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class FurstMateCompat
    {
        // World snapshot

        private static void SendWorld()
        {
            var plugin = PluginInst;
            var keeper = CatKeeperInst;
            var bk = BirdKeeperInst;
            var dog = Dog;
            var cat = Cat;
            var bird = Bird;

            string homes = "";
            try { homes = Call(_hSaveString, null) as string ?? ""; } catch { }
            string dogSave = dog != null ? Call(_dSave, dog) as string ?? "" : "";
            string catSave = cat != null ? Call(_cSave, cat) as string ?? "" : "";
            int birdIdx = bird != null ? SceneIndexOf(Get<BoatRefs>(_bShipOf, bk)) : -1;

            Send(MsgWorld, w =>
            {
                w.Write(homes);
                w.Write(dogSave); w.Write(Gen(dog));
                w.Write(Get<float>(_pFood, plugin)); w.Write(Get<int>(_pBoughtDay, plugin));
                w.Write(catSave); w.Write(Gen(cat));
                w.Write(Get<float>(_kFood, keeper)); w.Write(Get<bool>(_kFed, keeper)); w.Write(Get<bool>(_kSunk, keeper));
                w.Write(bird != null ? (RuntimeHelpersHash(bird)) : 0); w.Write(birdIdx);
                w.Write(bk != null ? Convert.ToInt32(_bStage.GetValue(bk)) : 0);
                w.Write(Get<float>(_bFood, bk));
                var size = bk != null ? _bSize.GetValue(bk) as BepInEx.Configuration.ConfigEntry<float> : null;
                w.Write(size != null ? Mathf.Clamp(size.Value, 0.7f, 1.5f) : 1f);
            });
        }

        private static int RuntimeHelpersHash(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o) | 1;

        private static void OnWorld(BinaryReader r, byte[] rawPayload = null)
        {
            long startPos = r.BaseStream.CanSeek ? r.BaseStream.Position : -1;
            string homes = r.ReadString();
            string dogSave = r.ReadString(); string dogGen = r.ReadString();
            float dogFood = r.ReadSingle(); int bought = r.ReadInt32();
            string catSave = r.ReadString(); string catGen = r.ReadString();
            float catFood = r.ReadSingle(); bool fed = r.ReadBoolean(); bool sunk = r.ReadBoolean();
            int birdGen = r.ReadInt32(); int birdIdx = r.ReadInt32(); int stage = r.ReadInt32(); float birdFood = r.ReadSingle();
            float birdSize = r.ReadSingle();

            var plugin = PluginInst;
            var keeper = CatKeeperInst;
            var bk = BirdKeeperInst;
            bool missingBoat = false;
            if (rawPayload == null) ClearPendingWorld();

            if (homes != _lastWorldHomes)
            {
                _lastWorldHomes = homes;
                try { Call(_hLoad, null, homes); } catch { }
            }

            // Dog state
            if (plugin != null)
            {
                _pFood.SetValue(plugin, dogFood);
                _pBoughtDay.SetValue(plugin, bought);
                int gen = int.Parse(dogGen, CultureInfo.InvariantCulture);
                if (gen != _dogGen || (gen != 0 && (Dog == null || AttachmentChanged(_dogSave,dogSave))))
                {
                    if (dogSave.Length == 0)
                    {
                        _dogGen = 0;
                        var old = Dog;
                        _pHadDog.SetValue(plugin, false);
                        _pDog.SetValue(plugin, null);
                        if (old != null) UnityEngine.Object.Destroy(old.gameObject);
                    }
                    else if (TryParseSave(dogSave, out int idx, out var pos, out var fwd, out string cmd, 8))
                    {
                        var boat = ResolveBoat(idx);
                        if (boat != null)
                        {
                            object command = ParseCommand(cmd);
                            Call(_pSpawn, plugin, boat, (Vector3?)pos, command, (Vector3?)fwd);
                            _dogGen = gen;
                            _dogSave = dogSave;
                        }
                        else missingBoat = true;
                    }
                }
            }

            // Cat state
            if (keeper != null)
            {
                _kFood.SetValue(keeper, catFood);
                _kFed.SetValue(keeper, fed);
                int gen = int.Parse(catGen, CultureInfo.InvariantCulture);
                if (gen != _catGen || (gen != 0 && (Cat == null || AttachmentChanged(_catSave,catSave))))
                {
                    if (catSave.Length == 0)
                    {
                        _catGen = 0;
                        var old = Cat;
                        _kHadCat.SetValue(keeper, false);
                        _kCat.SetValue(keeper, null);
                        if (old != null) UnityEngine.Object.Destroy(old.gameObject);
                    }
                    else if (TryParseSave(catSave, out int idx, out var pos, out var fwd, out _, -1))
                    {
                        var boat = ResolveBoat(idx);
                        if (boat != null)
                        {
                            Call(_kSpawn, keeper, boat, (Vector3?)pos, (Vector3?)fwd);
                            _catGen = gen;
                            _catSave = catSave;
                        }
                        else missingBoat = true;
                    }
                }
                _kSunk.SetValue(keeper, sunk);
                var cat = Cat;
                if (cat != null && cat.gameObject.activeSelf == sunk) cat.gameObject.SetActive(!sunk);
            }

            // Bird state
            if (bk != null)
            {
                _bStage.SetValue(bk, Enum.ToObject(_stage, stage));
                _bFood.SetValue(bk, birdFood);
                if (birdGen != _birdGen || (birdGen != 0 && (Bird == null || birdIdx!=_birdVessel)))
                {
                    if (Bird != null)
                    {
                        try { Call(_bForget, bk); } catch { }
                    }
                    _birdGen = 0; _birdVessel=-1;
                    _birdPose = null;
                    var birdBoat = ResolveBoat(birdIdx);
                    if (birdGen != 0)
                    {
                        if (birdBoat != null && BuildBirdPuppet(bk, birdBoat, birdSize)) { _birdGen = birdGen; _birdVessel=birdIdx; }
                        else if (birdBoat == null && birdIdx >= 0) missingBoat = true;
                    }
                }
            }

            if (missingBoat)
            {
                if (rawPayload != null)
                    _pendingWorldPayload = rawPayload;
                else if (startPos >= 0 && r.BaseStream.CanSeek)
                {
                    long endPos = r.BaseStream.Position;
                    int len = (int)(endPos - startPos);
                    if (len > 0 && endPos <= r.BaseStream.Length)
                    {
                        var copy = new byte[len];
                        r.BaseStream.Position = startPos;
                        int read = 0;
                        while (read < len)
                        {
                            int n = r.BaseStream.Read(copy, read, len - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        r.BaseStream.Position = endPos;
                        if (read == len)
                            _pendingWorldPayload = copy;
                    }
                }
                if (rawPayload == null) CapturePendingWorldScope();
                _nextPendingWorldRetry = Time.unscaledTime + 0.5f;
            }
            else ClearPendingWorld();
        }

        // Position/heading can change every snapshot. Recreate only on a real attachment change.
        private static bool AttachmentChanged(string previous,string current)
        {
            if (string.IsNullOrEmpty(previous) || string.IsNullOrEmpty(current)) return false;
            int a=previous.IndexOf('|'), b=current.IndexOf('|');
            if (a<0 || b<0) return false;
            int ae=previous.IndexOf('|',a+1),be=current.IndexOf('|',b+1);
            return ae>a && be>b && (ae-a!=be-b || string.CompareOrdinal(previous,a+1,current,b+1,ae-a-1)!=0);
        }

        /// <summary>Read the scene index, position and forward vector from the pet save record. Field 8 holds the dog command.</summary>
        private static bool TryParseSave(string s, out int idx, out Vector3 pos, out Vector3 fwd, out string cmd, int cmdField)
        {
            idx = -1; pos = fwd = Vector3.zero; cmd = null;
            var f = s.Split('|');
            if (f.Length < 8 || !int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out idx)) return false;
            float P(int i) => float.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
            pos = new Vector3(P(2), P(3), P(4));
            fwd = new Vector3(P(5), P(6), P(7));
            if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.forward;
            if (cmdField >= 0 && f.Length > cmdField) cmd = f[cmdField];
            return true;
        }

        private static object ParseCommand(string name)
        {
            try { return Enum.Parse(_command, name ?? "Heel", true); }
            catch { return Enum.ToObject(_command, 0); }
        }

        // Pose replication

        private static void SendPoses()
        {
            var dog = Dog;
            if (dog != null)
            {
                var anim = Get<Animator>(_wAnim, dog);
                Send(MsgDogPose, w =>
                {
                    w.Write(int.Parse(Gen(dog), CultureInfo.InvariantCulture));
                    w.Write(Get<bool>(_dPlaced, dog));
                    WriteV3(w, dog.transform.localPosition); WriteQ(w, dog.transform.localRotation);
                    w.Write(Get<int>(_wState, dog));
                    w.Write(anim != null ? anim.GetFloat("WalkSpeed") : 0f);
                    w.Write(Convert.ToInt32(_dCmd.GetValue(dog)));
                    w.Write(Get<int>(_dPirate, dog));
                    w.Write(Flags(Time.time < Get<float>(_dPetUntil, dog), Get<bool>(_dShiver, dog), Get<bool>(_wRough, dog),
                                  Get<bool>(_wSevere, dog), Get<bool>(_wStormy, dog), false));
                    w.Write(_dogLoop ?? "");
                }, reliable: false);
            }

            var cat = Cat;
            if (cat != null && cat.gameObject.activeSelf)
            {
                var anim = Get<Animator>(_wAnim, cat);
                Send(MsgCatPose, w =>
                {
                    w.Write(int.Parse(Gen(cat), CultureInfo.InvariantCulture));
                    w.Write(Get<bool>(_cPlaced, cat));
                    WriteV3(w, cat.transform.localPosition); WriteQ(w, cat.transform.localRotation);
                    w.Write(Get<int>(_wState, cat));
                    w.Write(anim != null ? anim.GetFloat("WalkSpeed") : 0f);
                    w.Write(0); w.Write(0);
                    w.Write(Flags(Time.time < Get<float>(_cPetUntil, cat), Get<bool>(_cShiver, cat), Get<bool>(_wRough, cat),
                                  Get<bool>(_wSevere, cat), Get<bool>(_wStormy, cat), Get<int>(_cHunt, cat) > 0));
                    w.Write("");
                }, reliable: false);
            }

            var bird = Bird;
            var bk = BirdKeeperInst;
            var world = bk != null ? _bWorld.GetValue(bk) : null;
            var model = world != null ? _gModel.GetValue(world) as Transform : null;
            if (bird != null && model != null)
            {
                var root = _fRoot.GetValue(bird) as Transform;
                var cur = _fCur.GetValue(bird);
                var f = _fF.GetValue(bird);
                var anim = cur != null ? _bodyAnim.GetValue(cur) as Animator : null;
                var fGo = f != null ? _bodyGo.GetValue(f) as GameObject : null;
                if (root == null) return;
                AnimatorStateInfo info = anim != null && anim.isActiveAndEnabled ? anim.GetCurrentAnimatorStateInfo(0) : default;
                Send(MsgBirdPose, w =>
                {
                    w.Write(RuntimeHelpersHash(bird));
                    w.Write(Convert.ToInt32(_fMode.GetValue(bird)));
                    w.Write(cur != null && ReferenceEquals(cur, f));
                    w.Write(fGo != null && fGo.activeSelf);
                    WriteV3(w, model.InverseTransformPoint(root.position));
                    WriteQ(w, Quaternion.Inverse(model.rotation) * root.rotation);
                    w.Write(Get<int>(_fState, bird));
                    w.Write(info.shortNameHash);
                    w.Write(info.normalizedTime);
                }, reliable: false);
            }
        }

        private static byte Flags(bool a, bool b, bool c, bool d, bool e, bool f)
        {
            return (byte)((a ? 1 : 0) | (b ? 2 : 0) | (c ? 4 : 0) | (d ? 8 : 0) | (e ? 16 : 0) | (f ? 32 : 0));
        }

        private static PetPose ReadPetPose(BinaryReader r)
        {
            var p = new PetPose
            {
                Gen = r.ReadInt32(), Placed = r.ReadBoolean(), Pos = ReadV3(r), Rot = ReadQ(r),
                State = r.ReadInt32(), WalkSpeed = r.ReadSingle(), Cmd = r.ReadInt32(), Pirate = r.ReadInt32(),
            };
            byte fl = r.ReadByte();
            p.Petting = (fl & 1) != 0; p.Shiver = (fl & 2) != 0; p.Rough = (fl & 4) != 0;
            p.Severe = (fl & 8) != 0; p.Stormy = (fl & 16) != 0; p.Hunting = (fl & 32) != 0;
            p.Loop = r.ReadString();
            return p;
        }

        private static void OnEvent(BinaryReader r)
        {
            byte pet = r.ReadByte(); byte ev = r.ReadByte(); string name = r.ReadString(); var v = ReadV3(r); int i = r.ReadInt32();
            try
            {
                if (pet == PetDog)
                {
                    var dog = Dog;
                    if (dog == null) return;
                    if (ev == EvSay) Call(_dSay, dog, name);
                    else if (ev == EvBark) Call(_dBark, dog);
                    else if (ev == EvHowl)
                    {
                        // This event comes from the native solitude-call timer,
                        // not pirate warnings. Native UpdateVoice guards sleep.
                        if (!FurstMateAudioPolicy.ShouldReplaySolitudeHowl(GameState.sleeping)) return;
                        var far = _dFar.GetValue(dog) as AudioSource;
                        var clip = Call(_sClip, null, name) as AudioClip;
                        if (far != null && clip != null) far.PlayOneShot(clip, (float)_dVolume.GetValue(dog, null));
                    }
                }
                else if (pet == PetCat)
                {
                    var cat = Cat;
                    if (cat == null) return;
                    if (ev == EvSay) Call(_cSay, cat, name);
                    else if (ev == EvPounce)
                    {
                        var anim = Get<Animator>(_wAnim, cat);
                        if (anim != null && anim.isActiveAndEnabled) { anim.Play("Pounce", 0, 0f); Call(_wSetState, cat, 10); }
                    }
                }
                else if (pet == PetBird)
                {
                    var bk = BirdKeeperInst;
                    var bird = Bird;
                    var world = bk != null ? _bWorld.GetValue(bk) : null;
                    if (bird == null || world == null) return;
                    if (ev == EvSay) Call(_gPlay, world, name);
                    else if (ev == EvSplash)
                    {
                        var model = _gModel.GetValue(world) as Transform;
                        if (model != null) Call(_gSplash, world, model.TransformPoint(v));
                    }
                    else if (ev == EvCarry)
                    {
                        var dir = PrefabsDirectory.instance;
                        _guestFish = i >= 0 && dir != null && i < dir.directory.Length ? dir.directory[i] : null;
                        Call(_fCarry, bird, i >= 0 && _guestFish != null);
                    }
                }
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static bool TryPay(int price, out int[] charge)
        {
            charge = null;
            var wallet = PlayerGold.currency;
            if (wallet == null) return false;
            var before = (int[])wallet.Clone();
            try
            {
                if (!(bool)Call(_pPay, null, price, 2))
                {
                    Array.Copy(before, wallet, wallet.Length);
                    return false;
                }
                charge = before;
                for (int i = 0; i < charge.Length; i++) charge[i] -= wallet[i];
                return true;
            }
            catch
            {
                Array.Copy(before, wallet, wallet.Length);
                throw;
            }
        }

        private static void Refund(int[] charge, int[] wallet, int sign = 1)
        {
            if (charge == null || wallet == null) return;
            for (int i = 0; i < Math.Min(charge.Length, wallet.Length); i++) wallet[i] += sign * charge[i];
        }

        private static void SettleDogPurchase(Guid world, Guid id, bool success, string message)
        {
            if (world != _dogPurchaseWorld || !PendingPurchases.TryGetValue(world, out var charge) ||
                charge.Purchase != id) return;
            // An unpatched p158 server/leader can still send the synthetic
            // unknown result. Keep the pending charge, never mint a refund.
            if (SessionGateway.IsDedicatedActive && !FurstMatePurchaseOutcome.IsWitnessed(success, message)) return;
            var wallet = WalletSync.WalletForProfile;
            // This pending charge came from the player's personal wallet. A
            // later switch to a shared wallet must not redirect the refund.
            if (!success && charge.Currency.Length > 0 && (wallet == null || WalletSync.Instance?.Shared == true)) return;
            if (!success) Refund(charge.Currency, wallet);
            PendingPurchases.Remove(world);
            if (!SessionGateway.IsDedicatedPlaying && !CoopProfile.SaveFromGame())
            {
                PendingPurchases.Add(world, charge);
                if (!success) Refund(charge.Currency, wallet, -1);
                return;
            }
            if (SessionGateway.IsDedicatedPlaying)
                CoopBehaviour.Instance?.Dedicated?.FlushCharacterState(force: true);
            Note(message);
        }

        private static Guid HostPurchaseWorld()
        {
            if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
            if (SessionGateway.IsDedicatedPlaying && _dogPurchaseWorld != System.Guid.Empty)
                return _dogPurchaseWorld;
            return DiceJournal.Associate(GameState.modData);
        }

        private static void WritePurchaseId(BinaryWriter writer, Guid world, Guid purchase)
        {
            writer.Write(world.ToByteArray());
            writer.Write(purchase.ToByteArray());
        }

        private static void ReplyDogPurchase(NetPeer sender, Guid world, Guid purchase, string result)
        {
            var clock = Clock;
            if (clock == null) return;
            SessionGateway.Send(CreateMessage(clock, MsgDogPurchase, w =>
            {
                WritePurchaseId(w, world, purchase); w.Write(result[0] == '1'); w.Write(result.Substring(1));
            }), DeliveryMethod.ReliableOrdered);
        }

        private static void QueryDogPurchase(BinaryReader reader, NetPeer sender)
        {
            var world = new Guid(reader.ReadBytes(16));
            var purchase = new Guid(reader.ReadBytes(16));
            if (world != HostPurchaseWorld()) return;
            var result = DogPurchaseJournal.QueryResult(GameState.modData, world, purchase, closeMissing: !SessionGateway.IsDedicatedPlaying);
            if (result != null) ReplyDogPurchase(sender, world, purchase, result);
        }

        private static void BuyDog(BinaryReader reader, NetPeer sender)
        {
            var world = new Guid(reader.ReadBytes(16));
            var purchase = new Guid(reader.ReadBytes(16));
            int index = reader.ReadInt32();
            var feet = ReadV3(reader);
            int offeredPrice = reader.ReadInt32();
            bool shared = reader.ReadBoolean();
            if (world != HostPurchaseWorld()) return;
            var previous = DogPurchaseJournal.GetResult(GameState.modData, world, purchase);
            if (previous != null)
            {
                ReplyDogPurchase(sender, world, purchase, previous);
                return;
            }
            string result = "The dog purchase did not complete.";
            int[] charge = null;
            object changedPlugin = null;
            float previousFood = 0f;
            int previousBoughtDay = 0;
            try
            {
                var plugin = PluginInst;
                var boat = ResolveBoat(index);
                var price = plugin != null ? _pPrice.GetValue(plugin) as BepInEx.Configuration.ConfigEntry<int> : null;
                if (price == null || offeredPrice != price.Value || shared != (WalletSync.Instance?.Shared == true))
                    result = "The dog price or wallet changed. Ask for the price again.";
                else if (Dog != null || boat == null || boat.walkCol == null)
                    result = "The dog is no longer available for this boat.";
                else if (shared && !TryPay(price.Value, out charge))
                    result = "The crew cannot afford the dog.";
                else
                {
                    previousFood = Get<float>(_pFood, plugin);
                    previousBoughtDay = Get<int>(_pBoughtDay, plugin);
                    changedPlugin = plugin;
                    _pFood.SetValue(plugin, 100f);
                    _pBoughtDay.SetValue(plugin, GameState.day);
                    Call(_pSpawn, plugin, boat, (Vector3?)feet, Enum.ToObject(_command, 0), null);
                }
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
            bool success = changedPlugin != null && Dog != null;
            if (success)
                result = "You bought the dog.";
            else
            {
                Refund(charge, PlayerGold.currency);
                if (changedPlugin != null)
                {
                    try
                    {
                        _pFood.SetValue(changedPlugin, previousFood);
                        _pBoughtDay.SetValue(changedPlugin, previousBoughtDay);
                    }
                    catch (Exception error) { PatchGuard.Fail(Report, error); }
                }
            }
            string receipt = DogPurchaseJournal.RecordResult(GameState.modData, world, purchase, success, result);
            ReplyDogPurchase(sender, world, purchase, receipt);
        }

        // Guest request handlers

        private static void OnRequest(byte kind, BinaryReader r, NetPeer sender)
        {
            var plugin = PluginInst;
            var keeper = CatKeeperInst;
            var bk = BirdKeeperInst;
            _replaying = true;
            try
            {
                switch (kind)
                {
                    case ReqDogCmd:
                    {
                        int c = r.ReadInt32();
                        var dog = Dog;
                        if (dog != null) Call(_dGive, dog, Enum.ToObject(_command, c));
                        break;
                    }
                    case ReqSleepSpot:
                    {
                        int idx = r.ReadInt32(); var spot = ReadV3(r);
                        var boat = ResolveBoat(idx);
                        if (plugin != null && boat != null) Call(_pSetSleepSpot, plugin, boat, spot);
                        break;
                    }
                    case ReqPet:
                    {
                        byte pet = r.ReadByte();
                        var who = pet == PetDog ? Dog : Cat;
                        if (who == null) break;
                        (pet == PetDog ? _dPetUntil : _cPetUntil).SetValue(who, Time.time + (pet == PetDog ? 12f : 15f));
                        _wRoute.SetValue(who, null);
                        break;
                    }
                    case ReqFeed:
                    {
                        byte pet = r.ReadByte(); float delta = r.ReadSingle(); bool tamed = r.ReadBoolean();
                        if (pet == PetDog && plugin != null)
                            _pFood.SetValue(plugin, Mathf.Clamp(Get<float>(_pFood, plugin) + delta, 0f, 100f));
                        else if (pet == PetCat && keeper != null)
                        {
                            _kFood.SetValue(keeper, Mathf.Clamp(Get<float>(_kFood, keeper) + delta, 0f, 100f));
                            var cat = Cat;
                            if (cat != null) Call(_cThanks, cat);
                        }
                        else if (pet == PetBird && bk != null)
                        {
                            bool visiting = Convert.ToInt32(_bStage.GetValue(bk)) == 1;
                            if (tamed && visiting) Call(_bTame, bk);
                            else
                            {
                                _bFood.SetValue(bk, Mathf.Clamp(Get<float>(_bFood, bk) + delta, 0f, 100f));
                                _bZeroHours.SetValue(bk, 0f);
                            }
                            var bird = Bird;
                            if (bird != null) Call(_fFed, bird);
                        }
                        break;
                    }
                    case ReqHere:
                    {
                        int idx = r.ReadInt32(); var feet = ReadV3(r);
                        var target = ResolveBoat(idx);
                        if (target == null || !(bool)Call(_pOwned, null, target)) break;
                        var dog = Dog;
                        if (dog != null && plugin != null && !Get<bool>(_wSevere, dog))
                        {
                            if (Get<BoatRefs>(_wBoat, dog) == target) Call(_dGive, dog, Enum.ToObject(_command, 0));
                            else if (target.walkCol != null) Call(_pSpawn, plugin, target, (Vector3?)feet, Enum.ToObject(_command, 0), null);
                        }
                        var cat = Cat;
                        if (cat != null && keeper != null && target.walkCol != null)
                        {
                            var catBoat = Get<BoatRefs>(_wBoat, cat);
                            bool toHome = _home.IsInstanceOfType(target), fromHome = _home.IsInstanceOfType(catBoat);
                            if (catBoat != target && (toHome || fromHome)) Call(_kSpawn, keeper, target, (Vector3?)feet, null);
                        }
                        break;
                    }
                    case ReqBuyDog:
                        BuyDog(r, sender); break;
                    case ReqDogPurchaseStatus:
                        QueryDogPurchase(r, sender); break;
                    case ReqCatTame:
                    {
                        int idx = r.ReadInt32(); var feet = ReadV3(r);
                        if (keeper == null || Get<bool>(_kFed, keeper)) break;
                        var old = Cat;
                        if (old != null) { _kCat.SetValue(keeper, null); UnityEngine.Object.Destroy(old.gameObject); }
                        _kFood.SetValue(keeper, 100f);
                        _kSunk.SetValue(keeper, false);
                        _kHadCat.SetValue(keeper, false);
                        _kFed.SetValue(keeper, true);
                        var boat = ResolveBoat(idx);
                        if (boat != null && boat.walkCol != null && (bool)Call(_pOwned, null, boat))
                        {
                            Call(_kSpawn, keeper, boat, (Vector3?)feet, null);
                            _kFed.SetValue(keeper, false);
                        }
                        break;
                    }
                    case ReqBirdBeg:
                    {
                        var bird = Bird;
                        if (bird != null) Call(_fBeg, bird);
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[FurstMateCompat] A crewmate's pet request {kind} failed: {e.Message}");
            }
            finally
            {
                _replaying = false;
            }
            _nextWorld = 0f; // The next state update publishes the outcome.
        }

        // Incoming pet messages

        public static void Receive(PetMessage message, NetPeer sender)
        {
            if (message is PetRequestMsg)
            {
                if (!Host || !SessionGateway.HasPeerModFeature(ModFeatures.FurstMate)) return;
            }
            else if (!Guest && !(SyncEnabled && (SessionGateway.IsDedicatedCatchingUp || SessionGateway.IsServerPushInDedicated(sender)) &&
                SessionGateway.HasRemoteModFeature(ModFeatures.FurstMate))) return;
            if (!SessionGateway.IsDedicatedCatchingUp && (!GameState.playing || GameState.currentlyLoading)) return;
            using (var data = new MemoryStream(message.Data, writable: false))
            using (var reader = new BinaryReader(data))
            {
                byte kind = reader.ReadByte();
                long tick = reader.ReadInt64();
                if (message is PetRequestMsg)
                {
                    if (kind >= ReqDogCmd) OnRequest(kind, reader, sender);
                    return;
                }
                ReceiveState(kind, tick, reader);
            }
        }

        private static void ReceiveState(byte kind, long tick, BinaryReader reader)
        {
            switch (kind)
            {
                case MsgWorld: OnWorld(reader); break;
                case MsgDogPose: ReceivePetPose(reader, tick, _dogMotion, ref _dogPose); break;
                case MsgCatPose: ReceivePetPose(reader, tick, _catMotion, ref _catPose); break;
                case MsgBirdPose:
                    var birdPose = new BirdPose
                    {
                        Gen = reader.ReadInt32(), Mode = reader.ReadInt32(), Fly = reader.ReadBoolean(), FlyActive = reader.ReadBoolean(),
                        Pos = ReadV3(reader), Rot = ReadQ(reader), State = reader.ReadInt32(), Hash = reader.ReadInt32(),
                        Norm = reader.ReadSingle(),
                    };
                    if (_birdMotion.Push(tick, birdPose.Gen, birdPose.Pos, birdPose.Rot))
                        _birdPose = birdPose;
                    break;
                case MsgEvent: OnEvent(reader); break;
                case MsgDogPurchase:
                    SettleDogPurchase(new Guid(reader.ReadBytes(16)), new Guid(reader.ReadBytes(16)),
                        reader.ReadBoolean(), reader.ReadString());
                    break;
                case MsgDogPurchaseWorld:
                    var received = new Guid(reader.ReadBytes(16));
                    bool unresolved = PendingPurchases.TryGetValue(_dogPurchaseWorld, out var charge);
                    if (!DogPurchaseJournal.CanAcceptWorldToken(_dogPurchaseWorld, received,
                        SessionGateway.IsDedicatedActive, unresolved))
                    {
                        if (received != System.Guid.Empty && unresolved && _warnedPurchase != charge.Purchase)
                        {
                            _warnedPurchase = charge.Purchase;
                            Note("Dog purchase world identity changed. The previous purchase is unconfirmed. Do not buy again; contact the server administrator.");
                        }
                        break;
                    }
                    _dogPurchaseWorld = received;
                    _nextPurchaseStatus = 0f;
                    break;
            }
        }
    }
}
