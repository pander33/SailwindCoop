using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // Optional renderer for a caller that owns a verified staged session. The
    // regular PortDude/menu/Harmony paths do not call this panel.
    internal static class AtomicMissionHandInPanel
    {
        internal static void Draw(AtomicMissionHandInClient client, Func<WorldAdminEnvelopeMsg, bool> sendReliableMarket)
        {
            if (client == null || sendReliableMarket == null || !client.Visible) return;
            void Send(WorldAdminEnvelopeMsg packet)
            {
                if (packet != null && !sendReliableMarket(packet)) client.ReportSendUncertain();
            }

            GUILayout.Label("Cargo hand-in: " + AtomicBoundMissionPresentation.Destination);
            if (client.Message.Length != 0) GUILayout.Label(client.Message);
            var ready = client.Ready;
            if (ready != null)
            {
                GUILayout.Label("Crate #" + ready.Cargo.Item + " is ready for a server quote.");
                if (GUILayout.Button("Get delivery quote")) Send(client.PrepareDisplayed(ready));
            }
            else if (client.ObservationExpired)
                GUILayout.Label("The observation expired. Move the crate out of the turn-in area and try again.");

            var quote = client.Quote;
            if (quote != null)
            {
                var t = quote.Terms;
                GUILayout.Label("Crate #" + quote.Cargo.Item + ": mission " + (t.Slot + 1) +
                    ", " + t.Next + " / " + t.Total + " crates after this hand-in.");
                GUILayout.Label(t.Amount + " Gold Lions to the crew treasury; reputation +" + t.Reputation + ".");
                if (t.Nominal > t.Amount) GUILayout.Label((t.Nominal - t.Amount) + " Gold Lions withheld.");
                if (t.Next == t.Total) GUILayout.Label("This is the final crate for the mission.");
                if (GUILayout.Button("Hand in this crate")) Send(client.ConfirmDisplayed(quote));
            }
            else if (client.QuoteExpired)
                GUILayout.Label("This quote can no longer be confirmed. Check status or cancel.");

            var recovery = client.RecoveredOpen;
            if (recovery != null)
            {
                GUILayout.Label("Previous delivery for crate #" + recovery.Cargo.Item + " needs review.");
                if (GUILayout.Button("Review previous hand-in")) client.AdoptDisplayed(recovery);
            }
            if (GUILayout.Button("Check delivery status")) Send(client.ReadStatus());
            if (client.Pending is AtomicIntentWire.Key pending && !client.NeedsSnapshot &&
                GUILayout.Button("Cancel or get final result")) Send(client.CancelDisplayed(pending));
        }
    }
}
