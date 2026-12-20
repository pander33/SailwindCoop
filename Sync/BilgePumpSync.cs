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
            public ushort BoatIndex, Index;
            public float OutRotation, OutEffort, InRotation, InEffort;
            public PumpVisualMotion GuestMotion;
            public AudioSource RemoteAudio;
            public float RemoteAudioLevel;
            public ShipItem PortableItem;
            public PortablePumpTarget Target;
            public Vector3 Axis;
            public float Sign;
        }

        private sealed class Hull
        {
            public Transform Boat;
            public Pump[] Pumps;
        }

        private const float SendInterval = 0.05f;
        private static readonly FieldInfo PumpAudioField = AccessTools.Field(typeof(BilgePump), "audio");
        private readonly CoopNet _net;
        private readonly Dictionary<ushort, Hull> _hulls = new Dictionary<ushort, Hull>();
        private readonly Dictionary<BilgePump, Pump> _bindings = new Dictionary<BilgePump, Pump>();
        private float _sendTimer;

        internal BilgePumpSync(CoopNet net) { _net = net; }

        internal void Record(BilgePump handle, float input)
        {
            if (input <= 0f || Time.deltaTime <= 0f || !Ready || InteractionContext.Suppressed) return;
            var movable = KemyPortableBilgePump.MovableRoot(handle);
            if (movable != null)
            {
                if (KemyPortableBilgePump.IsPortableItem(movable)) RecordPortable(handle, movable, input);
                return; // A movable item never reserves a fixed stock index.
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
            if (_net.Role == Role.Client) pump.OutEffort += effort;
        }

        internal void Receive(PumpStrokeMsg msg, NetPeer peer)
        {
            if (!Ready) return;
            bool host = _net.Role == Role.Host;
            if (host ? _net.PlayerNetIdForPeer(peer) == 0 : !_net.IsHostPeer(peer)) return;
            if (msg.IsPortable)
            {
                ReceivePortable(msg, peer, host);
                return;
            }

            var boat = BoatLocator.FindByIndex(msg.BoatIndex);
            if (boat == null) return;
            var hull = ResolveHull(msg.BoatIndex, boat);
            if (!PortablePumpTarget.LegacySafe(PeerUsesFixedPumpMap(peer, host), LegacyPumpMapSafe(msg.BoatIndex, hull))) return;
            if (msg.PumpIndex >= hull.Pumps.Length) return;
            var pump = hull.Pumps[msg.PumpIndex];
            if (pump.Handle == null) return;
            if (!host)
            {
                pump.GuestMotion.Add(msg.Rotation);
                return;
            }

            pump.InRotation += msg.Rotation;
            if (BoatLocator.FindBoats().Contains(boat)) pump.InEffort += msg.Effort;
            msg.Effort = 0f;
            if (LegacyPumpMapSafe(msg.BoatIndex, hull)) _net.RelayExcept(msg, peer, DeliveryMethod.ReliableOrdered);
            else _net.SendMod(msg, ModFeatures.KemyFurnitureInteractions, DeliveryMethod.ReliableOrdered, peer);
        }

        internal void Tick(float dt)
        {
            if (!Ready || dt <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
            {
                SilenceAllPumpAudio();
                return;
            }
            _sendTimer += dt;
            bool send = _sendTimer >= SendInterval;
            if (send) _sendTimer %= SendInterval;
            bool guest = _net.Role == Role.Client;
            float blend = guest ? 0f : 1f - Mathf.Exp(-dt / SendInterval);
            _stalePortable.Clear();
            foreach (var pump in _bindings.Values)
            {
                var handle = pump.Handle;
                bool portable = pump.Target.Valid;
                if (handle == null || ShipyardSync.Suspended(pump.BoatIndex) ||
                    (portable && !SamePortablePlacement(pump)))
                {
                    DestroyPumpAudio(pump);
                    if (portable) _stalePortable.Add(handle);
                    continue;
                }
                float step;
                if (guest) step = pump.GuestMotion.Advance(dt);
                else
                {
                    step = Mathf.Abs(pump.InRotation) < 0.05f ? pump.InRotation : pump.InRotation * blend;
                    pump.InRotation -= step;
                }
                if (step != 0f) handle.transform.Rotate(portable ? pump.Axis : Vector3.forward,
                    portable ? step * pump.Sign : step, Space.Self);
                UpdatePumpAudio(pump, handle, step, dt);
                if (pump.InEffort != 0f)
                {
                    var damage = handle.damage;
                    if (damage != null && !damage.sunk)
                        damage.waterLevel = Mathf.Max(0f, damage.waterLevel - pump.InEffort * handle.drainRate);
                    pump.InEffort = 0f;
                }
                if (!send || (pump.OutRotation == 0f && pump.OutEffort == 0f)) continue;
                if (portable) SendPortable(pump.Target, pump.OutRotation, pump.OutEffort);
                else
                {
                    var message = new PumpStrokeMsg
                    {
                        BoatIndex = pump.BoatIndex, Generation = BoatGenerationBook.Session.Get(pump.BoatIndex),
                        PumpIndex = pump.Index, Rotation = pump.OutRotation, Effort = pump.OutEffort
                    };
                    if (_hulls.TryGetValue(pump.BoatIndex, out var hull) && LegacyPumpMapSafe(pump.BoatIndex, hull))
                        _net.Broadcast(message, DeliveryMethod.ReliableOrdered);
                    else if (guest ? KemyFurnitureProtocol.CanExchange(_net.HostModFeatures) : KemyFurnitureProtocol.LocalFeature != ModFeatures.None)
                        _net.SendMod(message, ModFeatures.KemyFurnitureInteractions, DeliveryMethod.ReliableOrdered);
                    else if (guest)
                        KemyPortableBilgePump.Notice("A portable pump changed this boat's layout. Update the host to sync its fixed pumps.");
                }
                pump.OutRotation = pump.OutEffort = 0f;
            }
            foreach (var handle in _stalePortable) _bindings.Remove(handle);
            _stalePortable.Clear();
        }

        private bool Ready => _net.State == LinkState.Connected && GameState.playing && !GameState.currentlyLoading;

        private Hull ResolveHull(ushort id, Transform boat)
        {
            if (_hulls.TryGetValue(id, out var hull) && hull.Boat == boat) return hull;
            Invalidate(id);
            var handles = KemyPortableBilgePump.FixedHandles(boat);
            hull = new Hull { Boat = boat, Pumps = new Pump[handles.Length] };
            for (int i = 0; i < handles.Length; i++)
            {
                var pump = new Pump { Handle = handles[i], BoatIndex = id, Index = (ushort)i };
                hull.Pumps[i] = pump;
                _bindings.Add(pump.Handle, pump);
            }
            _hulls.Add(id, hull);
            return hull;
        }

        internal void Invalidate(ushort id)
        {
            _stockProbeFrames.Remove(id);
            if (_hulls.TryGetValue(id, out var hull))
            {
                foreach (var pump in hull.Pumps)
                {
                    DestroyPumpAudio(pump);
                    _bindings.Remove(pump.Handle);
                }
                _hulls.Remove(id);
            }
            _stalePortable.Clear();
            foreach (var pump in _bindings.Values)
                if (pump.Target.Valid && pump.BoatIndex == id)
                {
                    DestroyPumpAudio(pump);
                    _stalePortable.Add(pump.Handle);
                }
            foreach (var handle in _stalePortable) _bindings.Remove(handle);
            _stalePortable.Clear();
        }

        internal void Clear()
        {
            foreach (var pump in _bindings.Values)
                DestroyPumpAudio(pump);
            _hulls.Clear();
            _bindings.Clear();
            _legacyHistory.Reset();
            _stockProbeFrames.Clear();
            _stalePortable.Clear();
            _sendTimer = 0f;
        }

        private void SilenceAllPumpAudio()
        {
            foreach (var pump in _bindings.Values)
            {
                pump.RemoteAudioLevel = 0f;
                if (pump.RemoteAudio != null && pump.RemoteAudio.isPlaying)
                    pump.RemoteAudio.Stop();
            }
        }

        private static bool IsLocallyHeld(BilgePump handle)
            => handle != null && (handle.IsStickyClicked() || handle.IsCliked());

        private static void DestroyPumpAudio(Pump pump)
        {
            if (pump == null) return;
            pump.RemoteAudioLevel = 0f;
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
                if (pump.RemoteAudio != null && pump.RemoteAudio.isPlaying)
                    pump.RemoteAudio.Stop();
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
            if (remote.clip != clip) remote.clip = clip;
            remote.pitch = hasWater ? 0.94f : 1.18f;
            remote.volume = pump.RemoteAudioLevel * (hasWater ? 0.72f : 0.36f) * master;
            if (!remote.isPlaying && remote.isActiveAndEnabled)
                remote.Play();
        }
    }
}
