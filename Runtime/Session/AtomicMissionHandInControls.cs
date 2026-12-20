using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal static partial class AtomicMissionHandInPanel
    {
        // Shared by the actual optional panel and the executable control-flow
        // fixture. Explicitly opening it only exposes read-only recovery, never a quote.
        internal static void Render(AtomicMissionHandInClient client, bool explicitlyOpen,
            Func<WorldAdminEnvelopeMsg, bool> sendReliableMarket, Action<string> label, Func<string, bool> button)
        {
            if (client == null || sendReliableMarket == null || label == null || button == null ||
                !client.CanDrawPanel(explicitlyOpen)) return;
            void Send(WorldAdminEnvelopeMsg packet)
            {
                if (packet != null && !sendReliableMarket(packet)) client.ReportSendUncertain();
            }

            label("Cargo hand-in: " + AtomicBoundMissionPresentation.Destination);
            if (client.Message.Length != 0) label(client.Message);
            var ready = client.Ready;
            bool showStatusInQuoteStep = false;
            if (ready != null)
            {
                if (client.CanRequestQuote)
                {
                    label("Crate #" + ready.Cargo.Item + " is ready for a server quote.");
                    if (button("Get delivery quote")) Send(client.PrepareDisplayed(ready));
                }
                else if (client.HeadHasOpenIntent)
                    label("Resolve the previous operation before asking for a new quote.");
                else
                {
                    showStatusInQuoteStep = true;
                    label(client.AwaitingHead
                        ? "Waiting for delivery status. No hand-in has been requested."
                        : "Check the server for any earlier delivery before requesting a quote.");
                    if (button("Check server before quoting")) Send(client.ReadStatus());
                }
            }
            else if (client.ObservationExpired)
                label("The observation expired. Move the crate out of the turn-in area and try again.");

            var quote = client.Quote;
            if (quote != null)
            {
                var t = quote.Terms;
                label("Crate #" + quote.Cargo.Item + ": mission " + (t.Slot + 1) +
                    ", " + t.Next + " / " + t.Total + " crates after this hand-in.");
                label(t.Amount + " Gold Lions to the crew treasury; reputation +" + t.Reputation + ".");
                if (t.Nominal > t.Amount) label((t.Nominal - t.Amount) + " Gold Lions withheld.");
                if (t.Next == t.Total) label("This is the final crate for the mission.");
                if (button("Hand in this crate")) Send(client.ConfirmDisplayed(quote));
            }
            else if (client.QuoteExpired)
                label("This quote can no longer be confirmed. Check status or cancel.");

            var recovery = client.RecoveredOpen;
            if (recovery != null)
            {
                label("Previous delivery for crate #" + recovery.Cargo.Item + " needs review.");
                if (button("Review previous hand-in")) client.AdoptDisplayed(recovery);
            }
            if (!showStatusInQuoteStep && button("Check delivery status")) Send(client.ReadStatus());
            if (client.Pending is AtomicIntentWire.Key pending && !client.NeedsSnapshot &&
                button("Cancel or get final result")) Send(client.CancelDisplayed(pending));
        }
    }
}
