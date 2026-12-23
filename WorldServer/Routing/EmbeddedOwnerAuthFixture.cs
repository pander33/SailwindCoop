#if HEADLESS_SERVER
using System;
using System.Net;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Private headless verification only. The optional ingress is never
    // registered by DedicatedServerApp, Embedded menu, or any public startup.
    internal sealed class EmbeddedOwnerAuthFixture
    {
        internal readonly EmbeddedOwnerAttemptLifetime Admission;
        internal readonly EmbeddedOwnerConnectData ConnectData;
        internal readonly Guid SelectedPlayerId;
        internal readonly bool AllowCanonicalSpawn;
        internal EmbeddedOwnerRoute Route;
        internal uint Session;
        internal bool VerifiedIdentity;
        internal bool CompletedModCheck;
        internal bool PassedPreAllocation;
        internal bool Terminal;

        internal EmbeddedOwnerAuthFixture(Guid id, string publicKey, bool allowCanonicalSpawn,
            Func<long> clock, long windowTicks)
        {
            SelectedPlayerId = id;
            AllowCanonicalSpawn = allowCanonicalSpawn;
            Admission = clock == null ? new EmbeddedOwnerAttemptLifetime(id, publicKey) :
                new EmbeddedOwnerAttemptLifetime(id, publicKey, clock, windowTicks);
            ConnectData = new EmbeddedOwnerConnectData(Admission);
        }

        // This headless probe must stop before native scene readiness. No
        // ClientBootstrapReady, JoinApplied envelope, or gameplay input can
        // reach the common dispatch over this unpublished fixture mode.
        internal static bool AllowsSetupMessage(MsgType type) =>
            type == MsgType.HelloExt || type == MsgType.SecureStart || type == MsgType.ModSyncResult || type == MsgType.ModFileRequest ||
            type == MsgType.TemplateRequest || type == MsgType.SpawnSelect;

        internal bool TryClaim(NetPeer peer, uint session)
        {
            if (!ConnectData.TryClaimAcceptedPeer(peer, session, out var route)) return false;
            Route = route;
            Session = session;
            return true;
        }

        internal bool TryVerify(uint session, Guid id, string key)
        {
            if (session != Session || !Admission.TryAcceptVerifiedIdentity(Route, session, id, key))
                return false;
            return VerifiedIdentity = true;
        }

        internal bool TryCompleteMods(uint session, Guid id, string key)
        {
            if (session != Session || !Admission.TryAcceptModCheck(Route, session, id, key)) return false;
            return CompletedModCheck = true;
        }

        internal bool IsCurrentAfterMods(uint session) => Session == session && CompletedModCheck &&
            Admission.MaintainsPendingRoute(Route, session);

        internal bool MarkPreAllocationCut(uint session)
        {
            if (PassedPreAllocation || !IsCurrentAfterMods(session)) return false;
            return PassedPreAllocation = true;
        }

        internal void Cleanup(NetPeer peer, uint session)
        {
            if (!ConnectData.ObserveDisconnect(peer, session)) return;
            Terminal = true;
            Route = null;
            Session = 0;
        }

        internal void PollExpiry()
        {
            if (!ConnectData.TryExpire(out var expired)) return;
            Terminal = true;
            Route = null;
            Session = 0;
            expired?.Disconnect();
        }
    }

    public sealed partial class LiteNetLibWorldTransport
    {
        internal EmbeddedOwnerAuthFixture OwnerAuthFixture { get; private set; }

        internal bool TryStartOwnerAuthFixture(Guid id, string key, bool allowCanonicalSpawn,
            Func<long> clock, long windowTicks, out string data)
        {
            data = null;
            if (!IsIdleUnboundCandidate || OwnerAuthFixture != null) return false;
            var fixture = new EmbeddedOwnerAuthFixture(id, key, allowCanonicalSpawn, clock, windowTicks);
            if (!fixture.ConnectData.TryBegin(out _, out var candidate)) return false;
            _net.IPv6Enabled = false;
            _net.UnconnectedMessagesEnabled = false;
            _net.BroadcastReceiveEnabled = false;
            OwnerAuthFixture = fixture;
            try
            {
                if (!RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0))) return false;
                data = candidate;
                return true;
            }
            finally
            {
                if (data == null)
                {
                    fixture.ConnectData.CloseGeneration();
                    OwnerAuthFixture = null;
                }
            }
        }
    }
}
#endif
