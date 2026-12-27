using System;
using System.Collections.Generic;
using System.Diagnostics;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        internal const string CarriedGuestNotice = "Your boats and items from the last session are here.";
        private HashSet<Guid> _carriedGuestsToTell;

        private HostedGuestCarryoverReport CarryGuests(HostedCarryoverSource source, WorldDatabase fresh)
        {
            if (source == null) return null;
            var watch = Stopwatch.StartNew();
            var report = source.ApplyTo(fresh);
            if (report != null)
                EmitLog("[Host] Guests from world " + source.WorldId.ToString("N") + " (generation " + source.Generation + "): players " +
                    report.Players + ", boats " + report.Vessels + ", items " + report.Items + ", moved to a dock " + report.MovedToDock +
                    ", records left out: " + (report.LeftOutSidecars.Count == 0 ? "none" : string.Join(", ", report.LeftOutSidecars)) +
                    ". Reading " + source.ReadMs + " ms, adding " + watch.ElapsedMilliseconds + " ms.");
            return report;
        }

        private void ReadCarriedGuests()
        {
            try
            {
                if (HostedGuestCarryover.TryReadMark(Database, out var mark) && mark.Told.Length != 0)
                    _carriedGuestsToTell = new HashSet<Guid>(mark.Told);
            }
            catch (Exception e) { EmitLog("[Host] Could not read which guests came from the last hosted game: " + e.Message); }
        }

        // Once per guest and server run.
        internal void TellCarriedGuest(Guid player, uint sessionId)
        {
            if (_carriedGuestsToTell?.Remove(player) != true) return;
            _transport.SendToPeer(sessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new GameplayNoticeMsg { Kind = GameplayNoticeKind.ActionUnavailable, Detail = CarriedGuestNotice });
        }
    }
}
