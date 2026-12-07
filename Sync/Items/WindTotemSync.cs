using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Phase 1 — the wind totem orb (<c>WindTotemOrb</c>, a non-ShipItem PickupableItem).
    /// While a player holds the orb the vanilla orb drives <c>Wind.instance.ForceNewWind</c>
    /// every frame, steering the global wind. Wind is host-authoritative
    /// (<see cref="EnvironmentSync"/> disables the client's local Wind sim), so a client
    /// holding the orb has no effect locally. We fix that by forwarding the orb's computed
    /// wind vector to the host; the host applies <c>ForceNewWind</c> and EnvironmentSync
    /// distributes the result to everyone like any other wind snapshot.
    ///
    /// The host's own orb use already works through vanilla + EnvironmentSync, so this sync
    /// only sends from the client side.
    /// </summary>
    public sealed partial class WindTotemSync
    {
        private readonly CoopNet _net;
        private GoPointer _gp;
        private float _sendTimer;
        private bool _active;          // overlay: client currently steering the wind
        private Vector3 _lastWind;

        /// <summary>Forward rate while holding the orb (Hz). The orb updates wind every frame.</summary>
        public float SendHz = 15f;

        public bool Active => _active;
        public Vector3 LastWind => _lastWind;

        private bool IsConnectedSession =>
            _net.State == LinkState.Connected &&
            (_net.Role != Role.Client || Runtime.CoopBehaviour.Instance?.ClientAwaitingWorldSync != true);
        private bool IsClientSession =>
            _net.Role == Role.Client &&
            _net.State == LinkState.Connected &&
            Runtime.CoopBehaviour.Instance?.ClientAwaitingWorldSync != true;

        public WindTotemSync(CoopNet net) { _net = net; Instance = this; }

        public void Tick(float dt)
        {
            TickOrbs(dt);
            if (!IsClientSession)
            {
                _active = false;
                return;
            }

            var orb = HeldOrb();
            if (orb == null || orb.totem == null)
            {
                _active = false;
                return;
            }

            float interval = 1f / Mathf.Max(1f, SendHz);
            _sendTimer += dt;
            if (_sendTimer < interval) return;
            _sendTimer = 0f;

            Vector3 wind = ComputeOrbWind(orb);
            _lastWind = wind;
            _active = true;
            var carry = BindOrb(orb);
            if (carry == null) return;
            // An orb held still asks for the same wind: nothing to send.
            var mode = _windStream.Next(!_haveSentWind || (wind - _sentWind).sqrMagnitude > 1e-8f);
            if (mode == StreamSend.None) return;
            _sentWind = wind; _haveSentWind = true;
            _net.Broadcast(new WindRequestMsg { Wind = wind, OrbId = carry.Id, RequestId = carry.Request },
                mode == StreamSend.Reliable ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
        }
        private readonly ChangeStream _windStream = new ChangeStream();
        private Vector3 _sentWind;
        private bool _haveSentWind;

        public void OnWindRequest(WindRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_net.Role != Role.Host) return;
            uint actor = _net.PlayerNetIdForPeer(fromPeer); if (actor == 0) return;
            var carry = FindOrb(msg.OrbId);
            if (carry == null || !carry.Order.Accept(actor, msg.RequestId, true)) return;
            var wind = global::Wind.instance;
            if (wind == null) return;
            // Apply authoritatively; EnvironmentSync.Tick will broadcast the new currentWind.
            wind.ForceNewWind(msg.Wind);
            _lastWind = msg.Wind;
        }

        public void Clear()
        {
            ClearOrbs();
            _windStream.Reset();
            _haveSentWind = false;
            _sentWind = Vector3.zero;
            _gp = null;
            _sendTimer = 0f;
            _active = false;
            _lastWind = Vector3.zero;
        }

        /// <summary>Mirror of <c>WindTotemOrb.Update</c>'s wind computation (vanilla formula).</summary>
        private static Vector3 ComputeOrbWind(WindTotemOrb orb)
        {
            var wind = global::Wind.instance;
            float minMag = wind != null ? wind.minimumMagnitude : 0f;
            float maxMag = wind != null ? wind.maximumMagnitude : 1f;
            float dist = Vector3.Distance(orb.transform.position, orb.totem.position);
            float t = orb.maxCarryDistance > 0.0001f ? dist / orb.maxCarryDistance : 0f;
            float magnitude = Mathf.Lerp(minMag, maxMag, t);
            return orb.totem.forward * magnitude;
        }

        private WindTotemOrb HeldOrb()
        {
            var held = HeldItem();
            return held as WindTotemOrb;
        }

        private PickupableItem HeldItem()
        {
            try
            {
                if (_gp == null) _gp = Object.FindObjectOfType<GoPointer>();
                return _gp != null ? _gp.GetHeldItem() : null;
            }
            catch { return null; }
        }
    }
}
