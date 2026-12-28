using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Transfers completed work in finite batches, independently of who holds the handle.</summary>
    internal sealed partial class BilgePumpSync
    {
        private sealed class Pump
        {
            public BilgePump Handle;
            public Transform Boat;
            public ushort BoatIndex, Index;
            public ShipItem PortableItem;
            public PortablePumpTarget Target;
            public Vector3 Axis = Vector3.forward;
            public float Sign = 1f;
            public float OutRotation, OutEffort, InEffort;
            public PumpVisualMotion GuestMotion, HostMotion;
            public AudioSource RemoteAudio;
            public AudioLowPassFilter RemoteFilter;
            public WorldAudioOcclusion.Tracker Occlusion;
            public float RemoteAudioLevel;
        }

        private sealed class Hull
        {
            public Transform Boat;
            public Pump[] Pumps;
        }

        private const float SendInterval = 0.05f;
        private static readonly FieldInfo PumpAudioField = AccessTools.Field(typeof(BilgePump), "audio");
        private readonly Dictionary<ushort, Hull> _hulls = new Dictionary<ushort, Hull>();
        private readonly Dictionary<BilgePump, Pump> _bindings = new Dictionary<BilgePump, Pump>();
        private float _sendTimer;

        internal void Record(BilgePump handle, float input)
        {
            if (input <= 0f || Time.deltaTime <= 0f || !Ready || InteractionContext.Suppressed) return;
            var movable = KemyPortableBilgePump.MovableRoot(handle);
            if (KemyPortableBilgePump.HasKemyCompanion(movable))
            {
                RecordPortable(handle, movable, input);
                return;
            }
            if (!_bindings.TryGetValue(handle, out var pump))
            {
                for (var t = handle.transform; t != null; t = t.parent)
                {
                    ushort id = BoatLocator.IndexOf(t);
                    if (id == BoatLocator.NoBoat) continue;
                    ResolveHull(id, t);
                    break;
                }
                if (!_bindings.TryGetValue(handle, out pump)) return;
            }
            if (ShipyardSync.Suspended(pump.BoatIndex)) return;

            // ApplyRotation uses this same effort and wet/dry multiplier. The hook
            // runs before vanilla applies this frame's change to the water level.
            float effort = input * Time.deltaTime;
            float multiplier = handle.damage.waterLevel > 0f ? 0.75f : 2.25f;
            pump.OutRotation += effort * 1.4f * handle.rotationSpeed * multiplier;
            if (!SessionGateway.SimulatesBoat(pump.BoatIndex)) pump.OutEffort += effort;
        }

        internal void Receive(PumpStrokeMsg msg, NetPeer peer)
        {
            if (!Ready) return;
            if (SessionGateway.IsDedicatedPlaying &&
                SessionGateway.SenderNetId() == SessionGateway.LocalNetId() &&
                SessionGateway.LocalNetId() != 0u) return;
            if (msg.IsPortable)
            {
                ReceivePortable(msg, peer);
                return;
            }
            bool simulates = SessionGateway.SimulatesBoat(msg.BoatIndex);
            if (simulates ? SessionGateway.SenderNetId() == 0 : !SessionGateway.IsFromServer(peer)) return;

            var boat = BoatLocator.FindByIndex(msg.BoatIndex);
            if (boat == null) return;
            var hull = ResolveHull(msg.BoatIndex, boat);
            if (msg.PumpIndex >= hull.Pumps.Length) return;
            var pump = hull.Pumps[msg.PumpIndex];
            if (pump.Handle == null) return;
            if (!simulates)
            {
                if (!IsLocallyHeld(pump.Handle)) pump.GuestMotion.Add(msg.Rotation);
                return;
            }

            if (!IsLocallyHeld(pump.Handle)) pump.HostMotion.Add(msg.Rotation);
            if (BoatLocator.FindBoats().Contains(boat)) pump.InEffort += msg.Effort;
            msg.Effort = 0f;
            SessionGateway.RelayBubble(msg, DeliveryMethod.ReliableOrdered);
        }

        internal void Tick(float dt)
        {
            if (!Ready || dt <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
            {
                SilenceAllPumpAudio();
                return;
            }
            // Real time during shared sleep: the animation below runs on scaled time, the messages must not.
            _sendTimer += SleepPhysics.Active ? Time.unscaledDeltaTime : dt;
            bool send = _sendTimer >= SendInterval;
            if (send) _sendTimer %= SendInterval;
            _stalePortable.Clear();
            foreach (var pump in _bindings.Values)
            {
                var handle = pump.Handle;
                if (pump.Target.Valid && !SamePortablePlacement(pump))
                {
                    DestroyPumpAudio(pump);
                    if (handle != null) _stalePortable.Add(handle);
                    continue;
                }
                if (handle == null || ShipyardSync.Suspended(pump.BoatIndex))
                {
                    DestroyPumpAudio(pump);
                    continue;
                }
                bool guest = !SessionGateway.SimulatesBoat(pump.BoatIndex);
                if (IsLocallyHeld(handle))
                {
                    pump.GuestMotion.Clear();
                    pump.HostMotion.Clear();
                    SilencePumpAudio(pump);
                }
                else
                {
                    if (guest) pump.HostMotion.Clear();
                    else pump.GuestMotion.Clear();
                    float step = guest ? pump.GuestMotion.Advance(dt) : pump.HostMotion.Advance(dt);
                    if (step != 0f) handle.transform.Rotate(pump.Axis, step * pump.Sign, Space.Self);
                    UpdatePumpAudio(pump, handle, step, dt);
                }
                if (!guest && pump.OutEffort > 0f)
                {
                    pump.InEffort += pump.OutEffort;
                    pump.OutEffort = 0f;
                }
                if (pump.InEffort != 0f)
                {
                    var damage = handle.damage;
                    if (damage != null && !damage.sunk)
                        damage.waterLevel = Mathf.Max(0f, damage.waterLevel - pump.InEffort * handle.drainRate);
                    pump.InEffort = 0f;
                }
                if (!send || (pump.OutRotation == 0f && pump.OutEffort == 0f)) continue;
                if (pump.Target.Valid)
                    SendPortable(pump.Target, pump.OutRotation, pump.OutEffort);
                else
                    SessionGateway.Send(new PumpStrokeMsg
                    {
                        BoatIndex = pump.BoatIndex, Generation = BoatGenerationBook.Session.Get(pump.BoatIndex),
                        PumpIndex = pump.Index, Rotation = pump.OutRotation, Effort = pump.OutEffort
                    }, DeliveryMethod.ReliableOrdered);
                pump.OutRotation = pump.OutEffort = 0f;
            }
            for (int i = 0; i < _stalePortable.Count; i++)
                _bindings.Remove(_stalePortable[i]);
            _stalePortable.Clear();
        }

        private bool Ready => SessionGateway.IsGameplayConnected() && GameState.playing && !GameState.currentlyLoading;

        private Hull ResolveHull(ushort id, Transform boat)
        {
            if (_hulls.TryGetValue(id, out var hull) && hull.Boat == boat) return hull;
            Invalidate(id);
            var handles = KemyPortableBilgePump.FixedHandles(boat);
            hull = new Hull { Boat = boat, Pumps = new Pump[handles.Length] };
            for (int i = 0; i < handles.Length; i++)
            {
                var pump = new Pump { Handle = handles[i], Boat = boat, BoatIndex = id, Index = (ushort)i };
                hull.Pumps[i] = pump;
                _bindings.Add(pump.Handle, pump);
            }
            _hulls.Add(id, hull);
            return hull;
        }

        internal void Invalidate(ushort id)
        {
            if (!_hulls.TryGetValue(id, out var hull)) return;
            foreach (var pump in hull.Pumps)
            {
                DestroyPumpAudio(pump);
                _bindings.Remove(pump.Handle);
            }
            _hulls.Remove(id);
        }

        internal void Clear()
        {
            foreach (var pump in _bindings.Values)
                DestroyPumpAudio(pump);
            _hulls.Clear();
            _bindings.Clear();
            _sendTimer = 0f;
        }

        private void SilenceAllPumpAudio()
        {
            foreach (var pump in _bindings.Values)
                SilencePumpAudio(pump);
        }

        private static void SilencePumpAudio(Pump pump)
        {
            pump.RemoteAudioLevel = 0f;
            pump.Occlusion.Reset();
            if (pump.RemoteAudio != null && pump.RemoteAudio.isPlaying)
                pump.RemoteAudio.Stop();
            if (pump.RemoteAudio != null && pump.RemoteFilter != null && pump.RemoteFilter.enabled)
                WorldAudioOcclusion.ApplyFilterAndGetGain(pump.RemoteAudio, ref pump.RemoteFilter, 0f);
        }

        private static bool IsLocallyHeld(BilgePump handle)
            => handle != null && (handle.IsStickyClicked() || handle.IsCliked());

        private static void DestroyPumpAudio(Pump pump)
        {
            if (pump == null) return;
            pump.RemoteAudioLevel = 0f;
            pump.Occlusion.Reset();
            pump.RemoteFilter = null;
            var src = pump.RemoteAudio;
            pump.RemoteAudio = null;
            if (src == null) return;
            if (src.isPlaying) src.Stop();
            Object.Destroy(src.gameObject);
        }

        private static void UpdatePumpAudio(Pump pump, BilgePump handle, float step, float dt)
        {
            bool remoteMoving = !IsLocallyHeld(handle) && dt > 0f && Mathf.Abs(step) > 0.5f * dt;
            pump.RemoteAudioLevel = remoteMoving
                ? Mathf.Min(1f, pump.RemoteAudioLevel + dt * 5f)
                : Mathf.Max(0f, pump.RemoteAudioLevel - dt * 3f);

            float master = PlayerActionAudioCatalog.CrewVolume;
            bool paused = CoopBehaviour.Instance?.WorldGameplayPaused == true;
            if (pump.RemoteAudioLevel <= 0.001f || master <= 0.001f || paused)
            {
                pump.Occlusion.Reset();
                if (pump.RemoteAudio != null && pump.RemoteAudio.isPlaying)
                    pump.RemoteAudio.Stop();
                if (pump.RemoteAudio != null && pump.RemoteFilter != null && pump.RemoteFilter.enabled)
                    WorldAudioOcclusion.ApplyFilterAndGetGain(pump.RemoteAudio, ref pump.RemoteFilter, 0f);
                return;
            }

            AudioSource localAudio = PumpAudioField?.GetValue(handle) as AudioSource;
            bool hasWater = handle.damage != null && !handle.damage.sunk && handle.damage.waterLevel > 0f;
            AudioClip clip = localAudio != null && localAudio.clip != null
                ? localAudio.clip
                : PlayerActionAudioCatalog.UiClip(UISounds.winchClick);
            if (clip == null) return;

            if (pump.RemoteAudio == null)
            {
                var go = new GameObject("CoopRemotePumpAudio");
                go.transform.SetParent(handle.transform, false);
                var src = go.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.loop = true;
                src.spatialBlend = 1f;
                src.dopplerLevel = 0f;
                src.rolloffMode = AudioRolloffMode.Logarithmic;
                src.minDistance = localAudio != null ? Mathf.Max(1f, localAudio.minDistance) : 1.5f;
                src.maxDistance = localAudio != null ? Mathf.Max(12f, localAudio.maxDistance) : 16f;
                if (localAudio != null && localAudio.outputAudioMixerGroup != null)
                    src.outputAudioMixerGroup = localAudio.outputAudioMixerGroup;
                else if (StepSounds.StepTemplate != null)
                    src.outputAudioMixerGroup = StepSounds.StepTemplate.outputAudioMixerGroup;
                pump.RemoteAudio = src;
            }

            var remote = pump.RemoteAudio;
            float occ = pump.Occlusion.Update(
                (uint)((pump.BoatIndex << 8) ^ pump.Index ^ 0x6200),
                handle.transform.position,
                pump.Boat,
                remote.maxDistance + 1f,
                Mathf.Max(dt, Time.unscaledDeltaTime));
            float occGain = WorldAudioOcclusion.ApplyFilterAndGetGain(remote, ref pump.RemoteFilter, occ);
            if (remote.clip != clip) remote.clip = clip;
            remote.pitch = hasWater ? 0.94f : 1.18f;
            remote.volume = pump.RemoteAudioLevel * (hasWater ? 0.72f : 0.36f) * master * occGain;
            if (!remote.isPlaying && remote.isActiveAndEnabled)
                remote.Play();
        }
    }
}
