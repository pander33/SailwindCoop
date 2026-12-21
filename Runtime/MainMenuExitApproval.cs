using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // One explicit confirmation, not permission to leave whichever world
    // happens to occupy the same role after a reconnect or a scene change.
    internal sealed class MainMenuExitApproval
    {
        internal readonly MainMenuExitMode Mode;
        private readonly int _scene, _nativeSlot, _clientSlot, _profileRevision, _sessionGeneration;
        private readonly string _profileId;
        private readonly DedicatedClientSession _client;
        private readonly long _joinTicket;
        private readonly ulong _clientSession;
        private readonly uint _actor;
        private readonly DedicatedClientState _clientState;
        private readonly EmbeddedHostController _embedded;
        private readonly object _host;
        private readonly CoopNet _classic;

        internal MainMenuExitApproval(MainMenuExitMode mode, int scene, int nativeSlot,
            int clientSlot, int profileRevision, string profileId, int sessionGeneration,
            DedicatedClientSession client, long joinTicket, ulong clientSession, uint actor,
            DedicatedClientState clientState, EmbeddedHostController embedded, object host, CoopNet classic)
        {
            Mode = mode;
            _scene = scene;
            _nativeSlot = nativeSlot;
            _clientSlot = clientSlot;
            _profileRevision = profileRevision;
            _profileId = profileId;
            _sessionGeneration = sessionGeneration;
            _client = client;
            _joinTicket = joinTicket;
            _clientSession = clientSession;
            _actor = actor;
            _clientState = clientState;
            _embedded = embedded;
            _host = host;
            _classic = classic;
        }

        private bool MatchesSceneAndAttempt(MainMenuExitApproval current) =>
            current != null && Mode == current.Mode && _scene == current._scene &&
            _nativeSlot == current._nativeSlot && _clientSlot == current._clientSlot &&
            _profileRevision == current._profileRevision &&
            string.Equals(_profileId, current._profileId, StringComparison.Ordinal) &&
            _sessionGeneration == current._sessionGeneration &&
            ReferenceEquals(_client, current._client) && _joinTicket == current._joinTicket &&
            ReferenceEquals(_embedded, current._embedded) && ReferenceEquals(_classic, current._classic);

        private bool MatchesRoute(MainMenuExitApproval current) =>
            _clientSession == current._clientSession && _actor == current._actor && _clientState == current._clientState;

        internal bool Matches(MainMenuExitApproval current, bool stoppedEmbedded = false) =>
            MatchesSceneAndAttempt(current) && MatchesRoute(current) &&
            (stoppedEmbedded ? Mode == MainMenuExitMode.EmbeddedHost && _host != null && current._host == null :
                ReferenceEquals(_host, current._host));

        // Departure only, after the caller has confirmed that the controller
        // has no retained writer, listener or replacement candidate. A native
        // disconnect can zero the old peer before the same borrowed scene leaves.
        internal bool MatchesReleasedOwner(MainMenuExitApproval current, EmbeddedHostController.OwnerLink owner) =>
            Mode == MainMenuExitMode.EmbeddedHost && owner != null &&
            _client != null && _joinTicket > 0 && _clientSession != 0 && _actor != 0 &&
            _clientState == DedicatedClientState.Playing && MatchesSceneAndAttempt(current) &&
            ReferenceEquals(_host, owner) && ReferenceEquals(current._host, owner) &&
            (MatchesRoute(current) || (current._clientState == DedicatedClientState.Idle ||
                current._clientState == DedicatedClientState.Failed) && current._clientSession == 0 && current._actor == 0);
    }
}
