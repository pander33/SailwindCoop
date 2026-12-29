using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using BepInEx;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class VirtualCrewCompat
    {
        private const string ProfilePrefix = "SailwindCoop.VirtualCrew.";
        private static bool _profileReady, _replacedLoad;
        private static PropertyInfo _manager, _crew, _salary, _share, _cargoPay;
        private static MethodInfo _saveCrewman, _restoreCrew, _restorePay, _nativeLoad, _pay;
        private static Type _crewmanData, _cargoData;
        private static FieldInfo _cargoId;
        private static readonly Dictionary<string, string> Profiles = new Dictionary<string, string>();
        private static CrewProfile _previous;
        private static object _previousManager;
        private static Guid _world;
        private static bool _dedicatedSession;
        private static string _dedicatedProfilePath;
        // The primary file was unreadable at load, so the next save must not rotate it over the good backup.
        private static bool _dedicatedKeepBackup;
        private static bool _dedicatedReadFailing;
        private static float _nextDedicatedRead;
        private const float DedicatedReadRetrySeconds = 5f;
        private static int _paidDay = -1;
        private static int _hostDay = -1, _runningSalaryDay = -1;

        [Serializable]
        private sealed class CrewProfile
        {
            public string[] Crew = Array.Empty<string>();
            public string[] Cargo = Array.Empty<string>();
            public int Salary;
            public int[] Shares = Array.Empty<int>();
            public int PaidDay = -1;
        }

        private static void InstallProfile(Harmony harmony, Assembly assembly)
        {
            const string ns = "SailwindVirtualCrew.";
            var manager = assembly.GetType(ns + "VirtualCrewManager", true);
            var saveHooks = assembly.GetType(ns + "SaveLoadPatches", true);
            var crewman = assembly.GetType(ns + "Crewman", true);
            _crewmanData = assembly.GetType(ns + "CrewmanSaveData", true);
            _cargoData = assembly.GetType(ns + "CargoPaySaveData", true);
            _cargoId = AccessTools.Field(_cargoData, "instanceId");
            _manager = AccessTools.Property(manager, "Instance");
            _crew = AccessTools.Property(manager, "Crew");
            _salary = AccessTools.Property(manager, "TotalSalaryPay");
            _share = AccessTools.Property(manager, "TotalSharePayByCurrency");
            _cargoPay = AccessTools.Property(manager, "CargoPayRecords");
            _saveCrewman = AccessTools.DeclaredMethod(crewman, "ToSaveData", Type.EmptyTypes);
            _restoreCrew = AccessTools.DeclaredMethod(manager, "RestoreShipCrew", new[] { typeof(List<>).MakeGenericType(_crewmanData) });
            _restorePay = AccessTools.DeclaredMethod(manager, "RestorePayData",
                new[] { typeof(int), typeof(int[]), typeof(Dictionary<,>).MakeGenericType(typeof(int), _cargoData) });
            _pay = AccessTools.DeclaredMethod(manager, "PayDailySalaries", Type.EmptyTypes);
            var load = AccessTools.DeclaredMethod(saveHooks, "DoLoad", Type.EmptyTypes);
            var save = AccessTools.DeclaredMethod(saveHooks, "DoSave", Type.EmptyTypes);
            if (_manager == null || _crew == null || _salary == null || _share == null || _cargoPay == null || _cargoId == null ||
                _saveCrewman == null || _restoreCrew == null || _restorePay == null || _pay == null || load == null || save == null)
                throw new MissingMemberException("Virtual Crew profile bindings");
            harmony.Patch(load, transpiler: Hook(nameof(IsolateNativeLoad)));
            if (!_replacedLoad) throw new MissingMethodException("Virtual Crew ModSave.Load call");
            harmony.Patch(save, prefix: Hook(nameof(BeforeNativeSave)));
            harmony.Patch(_pay, prefix: Hook(nameof(BeforePay)), finalizer: Hook(nameof(AfterPay)));
            _profileReady = true;
        }

        // The foreign hook still runs its own scene and cargo cleanup before asking for the sidecar.
        private static IEnumerable<CodeInstruction> IsolateNativeLoad(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var matches = code.Where(instruction => instruction.opcode == OpCodes.Call &&
                instruction.operand is MethodInfo method && method.DeclaringType?.FullName == "ModSaveBackups.ModSave" &&
                method.Name == "Load" && method.IsGenericMethod && method.ReturnType == typeof(bool) &&
                method.GetParameters().Length == 2 && method.GetParameters()[0].ParameterType == typeof(PluginInfo) &&
                method.GetParameters()[1].IsOut).ToList();
            _replacedLoad = matches.Count == 1;
            if (_replacedLoad)
            {
                _nativeLoad = (MethodInfo)matches[0].operand;
                matches[0].operand = AccessTools.DeclaredMethod(typeof(VirtualCrewCompat), nameof(ReadNative))
                    .MakeGenericMethod(_nativeLoad.GetGenericArguments());
            }
            return code;
        }

        private static bool ReadNative<T>(PluginInfo info, out T data)
        {
            if(VcWorld)return VcReadLocal(out data);
            if (ProfileReady && SessionGateway.IsGuestWorld())
            {
                data = default;
                return false;
            }
            object[] args = { info, null };
            try
            {
                bool loaded = (bool)_nativeLoad.Invoke(null, args);
                data = args[1] is T value ? value : default;
                return loaded;
            }
            catch (TargetInvocationException error) when (error.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        private static bool BeforeNativeSave()
            => !ProfileReady || (!SessionGateway.IsGuestWorld() && ItemSync.Instance?.IsClientSession != true);

        internal static void ObserveHostDay(int day) { if (ProfileReady) _hostDay = day; }

        internal static void Tick()
        {
            if(_vcHandle!=null){VcTick();return;}
            if (!ProfileReady || !GameState.playing || GameState.currentlyLoading) return;
            if (SessionGateway.IsDedicatedActive)
            {
                var coop = CoopBehaviour.Instance;
                var dedicated = coop?.Dedicated;
                if (dedicated == null || !dedicated.HasPublishedWorldSession || dedicated.PlayerId == Guid.Empty) return;
                if (coop.IsInOwnHostedBubbleWorld) return;
                Guid world = TradeWorldIdentity.DeriveDedicated(dedicated.WorldId, dedicated.WorldEpoch);
                if (world == Guid.Empty) return;

                if (_world == world && _dedicatedSession)
                {
                    if (_hostDay > _paidDay)
                        PatchGuard.Run(() =>
                        {
                            _runningSalaryDay = _paidDay + 1;
                            try { _pay.Invoke(_previousManager, null); }
                            finally { _runningSalaryDay = -1; }
                        }, Report);
                    return;
                }
                if (_world != Guid.Empty && _world != world)
                    Reset();
                if (Time.unscaledTime < _nextDedicatedRead) return;

                PatchGuard.Run(() =>
                {
                    var manager = _manager.GetValue(null);
                    if (manager == null) return;
                    _nextDedicatedRead = Time.unscaledTime + DedicatedReadRetrySeconds;
                    string path = DedicatedProfilePath(Application.persistentDataPath, LocalInstanceSlot.CurrentSlot, world, dedicated.PlayerId);
                    // Stay unbound until the profile is really known: an unbound session never saves over it.
                    if (!LoadDedicatedProfile(path, out var profile)) return;
                    if (!ReferenceEquals(_previousManager, manager))
                    {
                        // A retry after a failed Restore must not record that half-restored crew as the original.
                        _previous = Capture(manager);
                        _previousManager = manager;
                    }
                    Restore(manager, profile);
                    _paidDay = Math.Max(profile.PaidDay, _hostDay >= 0 ? _hostDay : GameState.day);
                    _world = world;
                    _dedicatedSession = true;
                    _dedicatedProfilePath = path;
                }, Report);
                return;
            }

            var items = ItemSync.Instance;
            if (items?.CanQueueCargoTrade != true) return;
            if (_world != Guid.Empty)
            {
                if (_hostDay > _paidDay)
                    PatchGuard.Run(() =>
                    {
                        _runningSalaryDay = _paidDay + 1;
                        try { _pay.Invoke(_previousManager, null); }
                        finally { _runningSalaryDay = -1; }
                    }, Report);
                return;
            }
            PatchGuard.Run(() =>
            {
                var manager = _manager.GetValue(null);
                if (manager == null) return;
                Guid world = items.CargoTradeWorld;
                string key = ProfilePrefix + world.ToString("N");
                var profile = Profiles.TryGetValue(key, out string json) ? JsonUtility.FromJson<CrewProfile>(json) : new CrewProfile();
                _previous = Capture(manager);
                _previousManager = manager;
                Restore(manager, profile);
                _paidDay = Math.Max(profile.PaidDay, _hostDay >= 0 ? _hostDay : GameState.day);
                _world = world;
            }, Report);
        }

        private static string DedicatedProfilePath(string rootDir, int slot, Guid world, Guid playerId)
        {
            string prefix = LocalInstanceSlot.FormatSlotFileName("coop-vcrew", slot);
            return Path.Combine(rootDir, prefix + "." + world.ToString("N") + "." + playerId.ToString("N") + ".json");
        }

        private static bool LoadDedicatedProfile(string path, out CrewProfile profile)
        {
            var result = VirtualCrewProfileFile.Read(path, json => JsonUtility.FromJson<CrewProfile>(json),
                out profile, out bool recovered, out Exception error);
            if (error != null && !_dedicatedReadFailing) Report(error);
            _dedicatedReadFailing = result == VirtualCrewProfileFile.ReadResult.Retry;
            if (_dedicatedReadFailing) return false;
            if (result == VirtualCrewProfileFile.ReadResult.Damaged)
            {
                VirtualCrewProfileFile.SetAside(path);
                Plugin.Logger.LogWarning("[Virtual Crew] Both copies of the crew profile are damaged. They were kept as *.damaged-* next to " +
                    path + " and a new profile was started.");
            }
            _dedicatedKeepBackup = recovered;
            if (profile == null) profile = new CrewProfile();
            return true;
        }

        private static void SaveDedicatedProfile(string path, CrewProfile profile)
        {
            if (string.IsNullOrEmpty(path) || profile == null) return;
            VirtualCrewProfileFile.Write(path, JsonUtility.ToJson(profile), _dedicatedKeepBackup);
            _dedicatedKeepBackup = false;
        }

        private static bool IsActiveProfileSession() => _dedicatedSession || ItemSync.Instance?.IsClientSession == true;

        private static bool AwaitingDedicatedProfile() => _profileReady && !_dedicatedSession &&
            SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld != true;

        private struct PayAttempt
        {
            public int[] OriginalWallet, PayingWallet, Before;
            public bool ReplacedWallet;
        }

        private static bool BeforePay(out PayAttempt __state)
        {
            __state = default;
            try
            {
                if (!ProfileReady) return true;
                // The crew on screen is not this world's crew until the profile is read. Do not pay it.
                if (AwaitingDedicatedProfile()) return false;
                if (!IsActiveProfileSession()) return true;
                if (_world == Guid.Empty || _runningSalaryDay <= _paidDay) return false;
                var wallet = WalletSync.WalletForProfile;
                if (wallet == null) return true;
                __state.OriginalWallet = PlayerGold.currency;
                __state.PayingWallet = wallet;
                __state.Before = (int[])wallet.Clone();
                __state.ReplacedWallet = true;
                PlayerGold.currency = wallet;
                return true;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                if (__state.ReplacedWallet) PlayerGold.currency = __state.OriginalWallet;
                __state = default;
                return true;
            }
        }

        private static void AfterPay(PayAttempt __state, bool __runOriginal, Exception __exception)
        {
            try
            {
                if (!ProfileReady || !__runOriginal || _world == Guid.Empty ||
                    !IsActiveProfileSession() || _runningSalaryDay <= _paidDay) return;
                // Virtual Crew logs/shows the payment after debiting it. A UI failure cannot open the day again.
                if (__exception != null && (__state.Before == null || __state.PayingWallet == null || __state.Before.SequenceEqual(__state.PayingWallet))) return;
                _paidDay = _runningSalaryDay;
                if (_dedicatedSession && _previousManager != null)
                    PatchGuard.Run(() => SaveDedicatedProfile(_dedicatedProfilePath, Capture(_previousManager)), Report);
                else
                    PatchGuard.Run(() => CoopProfile.SaveFromGame(), Report);
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
            }
            finally
            {
                if (__state.ReplacedWallet) PlayerGold.currency = __state.OriginalWallet;
            }
        }

        private static CrewProfile Capture(object manager)
        {
            var crew = ((IEnumerable)_crew.GetValue(manager)).Cast<object>();
            var cargo = (IDictionary)_cargoPay.GetValue(manager);
            return new CrewProfile
            {
                Crew = crew.Select(member => JsonUtility.ToJson(_saveCrewman.Invoke(member, null))).ToArray(),
                Cargo = cargo == null ? Array.Empty<string>() : cargo.Values.Cast<object>().Select(JsonUtility.ToJson).ToArray(),
                Salary = (int)_salary.GetValue(manager),
                Shares = (int[])((int[])_share.GetValue(manager)).Clone(),
                PaidDay = _paidDay,
            };
        }

        private static void Restore(object manager, CrewProfile profile)
        {
            var crew = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(_crewmanData));
            foreach (string value in profile.Crew) crew.Add(JsonUtility.FromJson(value, _crewmanData));
            var cargo = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), _cargoData));
            foreach (string value in profile.Cargo)
            {
                var record = JsonUtility.FromJson(value, _cargoData);
                cargo[_cargoId.GetValue(record)] = record;
            }
            _restoreCrew.Invoke(manager, new object[] { crew });
            _restorePay.Invoke(manager, new object[] { profile.Salary, profile.Shares, cargo });
        }

        internal static void LoadProfile(Dictionary<string, string> data)
        {
            Profiles.Clear();
            if (data == null) return;
            foreach (var pair in data)
                if (pair.Key.StartsWith(ProfilePrefix, StringComparison.Ordinal)) Profiles.Add(pair.Key, pair.Value);
        }

        internal static void SaveProfile(Dictionary<string, string> data)
        {
            if (_world != Guid.Empty && _previousManager != null)
                PatchGuard.Run(() => Profiles[ProfilePrefix + _world.ToString("N")] =
                    JsonUtility.ToJson(Capture(_previousManager)), Report);
            foreach (var pair in Profiles) data[pair.Key] = pair.Value;
        }

        internal static void OnAuthorityChanged()
        {
            if(_vcHandle!=null)return; // Player scope is independent of every physics handoff.
            if (_profileReady && _world != Guid.Empty && _previousManager != null)
            {
                if (_dedicatedSession)
                {
                    // Intra-session Bubble Leader promotion/demotion must persist Dedicated/Embedded
                    // crew state WITHOUT resetting/wiping the active crew back to _previous.
                    PatchGuard.Run(() => SaveDedicatedProfile(_dedicatedProfilePath, Capture(_previousManager)), Report);
                    return;
                }
                PatchGuard.Run(() =>
                {
                    Profiles[ProfilePrefix + _world.ToString("N")] = JsonUtility.ToJson(Capture(_previousManager));
                    if (CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld != true &&
                        GameState.playing && !GameState.currentlyLoading)
                        CoopProfile.SaveFromGame();
                }, Report);
            }
            Reset();
        }

        internal static void Reset()
        {
            if(_vcHandle!=null)VcEnd();
            if (_dedicatedSession && _profileReady && _world != Guid.Empty && _previousManager != null)
                PatchGuard.Run(() => SaveDedicatedProfile(_dedicatedProfilePath, Capture(_previousManager)), Report);
            if (_previousManager != null && _previous != null)
                PatchGuard.Run(() => Restore(_previousManager, _previous), Report);
            _previousManager = null;
            _previous = null;
            _world = Guid.Empty;
            _dedicatedSession = false;
            _dedicatedProfilePath = null;
            _dedicatedKeepBackup = _dedicatedReadFailing = false;
            _nextDedicatedRead = 0f;
            _paidDay = -1;
            _hostDay = _runningSalaryDay = -1;
        }
    }
}
