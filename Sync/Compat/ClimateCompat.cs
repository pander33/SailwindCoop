using System;
using System.Collections;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Climate derives its wind field, precipitation and instruments from two pressure
    /// models. The host generates their random inputs. Guests rebuild Climate's derived wind
    /// field locally; EnvironmentSync already carries the wind that drives the boat.</summary>
    internal sealed class ClimateCompat
    {
        public const string Guid = "com.raddude.climate";
        private static ClimateCompat _instance;
        internal static bool Ready => _instance != null && ModApi.ModSyncOwnership.AdapterMayRun(Guid);

        private readonly NetClock _clock;
        private Type _cellType;
        private FieldInfo _cells, _systems;
        private FieldInfo _origin, _velocity, _radius, _intensity, _moistureDelta, _spawnDay, _lifespanDays;
        private FieldInfo _systemX, _systemY, _systemAmplitude;
        private MethodInfo _updateWindField;

        private bool _dirty = true;
        private bool _warned;
        private int _daySent = int.MinValue;
        private long _lastTick = long.MinValue, _lastPublish = -1;
        private int _observedDay = int.MinValue, _leaseDay = int.MinValue;
        private ulong _writerLease;
        private bool UsesLease => (Runtime.CoopBehaviour.Instance?.Dedicated?.EffectiveModFeatures & ClimateStateMsg.LeaseFeature)==ClimateStateMsg.LeaseFeature;
        private ClimateStateMsg _pending;

        internal ClimateCompat(NetClock clock) { _clock = clock ?? throw new ArgumentNullException(nameof(clock)); }

        internal void InstallPatches(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null || !info.Instance.enabled)
                return;
            var assembly = info.Instance.GetType().Assembly;
            _cellType = assembly.GetType("Climate.PressureCell", true);
            var pressureSystem = assembly.GetType("Climate.PressureSystem", true);
            var windService = assembly.GetType("Climate.WindService", true);
            _cells = Field(_cellType, "cells", typeof(IList));
            _systems = Field(pressureSystem, "systems", typeof(IList));
            _origin = Field(_cellType, "origin", typeof(Vector2));
            _velocity = Field(_cellType, "velocity", typeof(Vector2));
            _radius = Field(_cellType, "radius", typeof(float));
            _intensity = Field(_cellType, "intensity", typeof(float));
            _moistureDelta = Field(_cellType, "moistureDelta", typeof(float));
            _spawnDay = Field(_cellType, "spawnDay", typeof(int));
            _lifespanDays = Field(_cellType, "lifespanDays", typeof(int));
            _systemX = Field(pressureSystem, "dx", typeof(float));
            _systemY = Field(pressureSystem, "dy", typeof(float));
            _systemAmplitude = Field(pressureSystem, "da", typeof(float));
            _updateWindField = StaticMethod(windService, "UpdateDailyWindField");
            var updateCells = StaticMethod(_cellType, "UpdatePressureCells");
            var updateSystems = StaticMethod(pressureSystem, "UpdateAllWiggles");
            var loadCells = StaticMethod(_cellType, "LoadPressureCells");

            var type = typeof(ClimateCompat);
            var prefix = new HarmonyMethod(type, nameof(PreRandomize));
            var postfix = new HarmonyMethod(type, nameof(PostChange));
            harmony.Patch(updateCells, prefix: prefix, postfix: postfix);
            harmony.Patch(updateSystems, prefix: prefix, postfix: postfix);
            harmony.Patch(loadCells, postfix: postfix);
            _instance = this;
            Plugin.Logger.LogInfo("[Climate] Pressure-state sync ready for " + info.Metadata.Version + ".");
        }

        private static FieldInfo Field(Type owner, string name, Type expected)
        {
            var field = AccessTools.DeclaredField(owner, name);
            if (field == null || !expected.IsAssignableFrom(field.FieldType)) throw new MissingFieldException(owner.FullName, name);
            return field;
        }

        private static MethodInfo StaticMethod(Type owner, string name)
        {
            var method = AccessTools.DeclaredMethod(owner, name, Type.EmptyTypes);
            if (method == null || !method.IsStatic || method.ReturnType != typeof(void)) throw new MissingMethodException(owner.FullName, name);
            return method;
        }

        private static bool IsClimateAuthoritative => SessionGateway.IsEconomyAuthority();

        private bool GuestWorld => Ready && SessionGateway.IsConnected() && !IsClimateAuthoritative &&
            SessionGateway.HasRemoteModFeature(ModFeatures.Climate) && GameState.playing && !GameState.currentlyLoading;

        private static bool PreRandomize() => _instance?.GuestWorld != true;

        private static void PostChange()
        {
            try
            {
                if (_instance != null && IsClimateAuthoritative) _instance._dirty = true;
            }
            catch (Exception e) { _instance?.Warn(e); }
        }

        internal void Resync() => _dirty = true;

        internal void Clear()
        {
            _dirty = true;
            _daySent = int.MinValue;
            _lastTick = long.MinValue;
            _lastPublish = -1;
            _writerLease = 0; _leaseDay = int.MinValue;
            _observedDay = int.MinValue;
            _pending = null;
            _warned = false;
        }

        internal static void OnAuthorityChanged()
        {
            if (_instance == null) return;
            _instance._dirty = true;
            _instance._daySent = int.MinValue;
            // Accepted server revisions are continuous across authority transfers.
            // A same-tenure economy writer rebase can briefly signal false/true without a new grant.
            // Actual demotion prevents publishing; a new tenure has a fresh server-side fence.
        }

        internal void Receive(ClimateStateMsg state)
        {
            bool serverPush = SessionGateway.IsServerPushInDedicated();
            bool canReceive = !IsClimateAuthoritative ||
                SessionGateway.IsDedicatedCatchingUp || serverPush;
            if (_instance != this || !Ready || state == null || !canReceive ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.Climate))
                return;
            if (state.LeaseOp!=0)
            {
                if (state.LeaseOp==1 && UsesLease && serverPush && Runtime.CoopBehaviour.Instance?.Dedicated?.IsEconomyAuthority == true && state.WriterLease!=0 &&
                    (_writerLease!=state.WriterLease || _leaseDay!=state.Day))
                { _writerLease=state.WriterLease; _leaseDay=state.Day; _dirty=true; }
                return;
            }
            if (!state.CanReceiveAfter(_lastTick,UsesLease,serverPush))
                return;
            _lastTick = state.Tick;
            _pending = state;
        }

        internal void Tick()
        {
            if (_instance != this || !Ready || !SessionGateway.IsConnected() || !GameState.playing || GameState.currentlyLoading) return;
            try
            {
                var env = Runtime.CoopBehaviour.Instance?.Env;
                if (env == null || !env.HasDedicatedWorldClock) return;
                int day = env.DedicatedAuthoritativeDay;
                if (_observedDay != day && _observedDay != int.MinValue && _pending != null && _pending.Day != day)
                    _pending = null;
                _observedDay = day;
                if (GameState.day != day) return;
                if (_pending != null && _pending.Day == day)
                {
                    // Rebuild only on the matching authoritative calendar day. Waiting for a
                    // packet from another day never stops the elected writer publishing today.
                    if (Apply(_pending))
                    {
                        _daySent = _pending.Day;
                        _pending = null;
                        _dirty = false;
                    }
                    return;
                }
                if (IsClimateAuthoritative && (_dirty || _daySent != GameState.day))
                {
                    if (UsesLease && (_writerLease==0 || _leaseDay!=day)) return;
                    var snapshot = Capture();
                    if (snapshot == null) return;
                    SessionGateway.SendMod(snapshot, ModFeatures.Climate, DeliveryMethod.ReliableOrdered);
                    _dirty = false;
                    _daySent = GameState.day;
                }
            }
            catch (Exception e)
            {
                _pending = null;
                Warn(e);
            }
        }

        private ClimateStateMsg Capture()
        {
            var cells = _cells.GetValue(null) as IList;
            var systems = _systems.GetValue(null) as IList;
            if (cells == null || systems == null) return null;
            if (cells.Count > byte.MaxValue || systems.Count > byte.MaxValue)
                throw new InvalidOperationException("Climate registered too many pressure features for the co-op snapshot.");
            var state = new ClimateStateMsg
            {
                Day = GameState.day,
                LeaseOp = UsesLease ? (byte)2 : (byte)0,
                WriterLease = UsesLease ? _writerLease : 0,
                Tick = _lastPublish = Math.Max(_clock.LocalTick, _lastPublish + 1),
                Cells = new ClimateCellState[cells.Count],
                PressureSystems = new Vector3[systems.Count],
            };
            for (int i = 0; i < cells.Count; i++)
            {
                object cell = cells[i];
                state.Cells[i] = new ClimateCellState
                {
                    Origin = (Vector2)_origin.GetValue(cell),
                    Velocity = (Vector2)_velocity.GetValue(cell),
                    Radius = (float)_radius.GetValue(cell),
                    Intensity = (float)_intensity.GetValue(cell),
                    MoistureDelta = (float)_moistureDelta.GetValue(cell),
                    SpawnDay = (int)_spawnDay.GetValue(cell),
                    LifespanDays = (int)_lifespanDays.GetValue(cell),
                };
            }
            for (int i = 0; i < systems.Count; i++)
            {
                object system = systems[i];
                state.PressureSystems[i] = new Vector3((float)_systemX.GetValue(system), (float)_systemY.GetValue(system), (float)_systemAmplitude.GetValue(system));
            }
            return state;
        }

        private bool Apply(ClimateStateMsg state)
        {
            var systems = _systems.GetValue(null) as IList;
            var cells = _cells.GetValue(null) as IList;
            if (systems == null || cells == null || (systems.Count == 0 && state.PressureSystems.Length > 0))
                return false;
            if (systems.Count != state.PressureSystems.Length)
                throw new InvalidOperationException("The host and guest registered different Climate pressure systems. Match their mod sets.");

            var replacement = new object[state.Cells.Length];
            for (int i = 0; i < replacement.Length; i++)
            {
                ClimateCellState record = state.Cells[i];
                object cell = Activator.CreateInstance(_cellType, true);
                _origin.SetValue(cell, record.Origin);
                _velocity.SetValue(cell, record.Velocity);
                _radius.SetValue(cell, record.Radius);
                _intensity.SetValue(cell, record.Intensity);
                _moistureDelta.SetValue(cell, record.MoistureDelta);
                _spawnDay.SetValue(cell, record.SpawnDay);
                _lifespanDays.SetValue(cell, record.LifespanDays);
                replacement[i] = cell;
            }

            for (int i = 0; i < systems.Count; i++)
            {
                Vector3 wiggles = state.PressureSystems[i];
                _systemX.SetValue(systems[i], wiggles.x);
                _systemY.SetValue(systems[i], wiggles.y);
                _systemAmplitude.SetValue(systems[i], wiggles.z);
            }
            cells.Clear();
            foreach (object cell in replacement) cells.Add(cell);
            _updateWindField.Invoke(null, null);
            return true;
        }

        private void Warn(Exception e)
        {
            if (_warned) return;
            _warned = true;
            Plugin.Logger.LogWarning("[Climate] Could not sync pressure: " + (e.InnerException ?? e).Message);
        }
    }
}
