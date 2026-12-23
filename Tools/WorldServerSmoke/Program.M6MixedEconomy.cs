using System;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Prove the transports meet above admission too: send the ordinary in-world hand offer
    // through direct UDP, receive and take it over Relay, then let WorldServer commit it.
    private static void M6MixedHandTransfer(TestUdpClient payer, TestUdpClient payee, TestUdpClient bystander,
        WorldServerHost server, Action<TestUdpClient, Func<bool>, string> wait)
    {
        Assert(new[] { payer, payee }.All(c => c.ReceivedAll.OfType<HelloExtAckMsg>().Single(m => m.Mode != 0).HandTransfersV1),
            "both real handshakes negotiated hand transfers");
        wait(payer, () =>
        {
            var a = server.Sessions.ByNetId[payer.AssignedNetId].Routing;
            var b = server.Sessions.ByNetId[payee.AssignedNetId].Routing;
            return a.BubbleId != 0 && a.BubbleId == b.BubbleId && a.BubbleEpoch == b.BubbleEpoch;
        }, "direct and Relay sailors on the same boat");

        var nonce = Guid.NewGuid();
        const int amount = 7;
        var source = server.Database.Players[payer.Identity.PlayerId].Currencies;
        var target = server.Database.Players[payee.Identity.PlayerId].Currencies;
        var other = server.Database.Players[bystander.Identity.PlayerId].Currencies;
        int original = source[0], wanted = target[0], untouched = other[0];
        void Send(TestUdpClient client, INetMessage value) =>
            client.Peer.Send(Protocol.Write(value), PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
        Send(payer, TestHandMoneyOffer(payee.AssignedNetId, nonce, MoneyOfferKind.OfferExact, amount));
        wait(payee, () => payee.ReceivedAll.OfType<MoneyOfferMsg>().Any(m =>
            m.Generation == nonce && m.Kind == MoneyOfferKind.OfferExact && m.FromNetId == payer.AssignedNetId &&
            m.ToNetId == payee.AssignedNetId && m.Amount == amount), "Relay guest receives direct guest's exact offer");
        Send(payee, TestHandMoneyOffer(payer.AssignedNetId, nonce, MoneyOfferKind.ReceivedExact, amount));
        Send(payee, TestHandMoneyOffer(payer.AssignedNetId, nonce, MoneyOfferKind.TakeExact, amount));
        HandTransferWire.Control control = default;
        Guid ticket = Guid.Empty;
        bool Find(HandTransferWire.Kind action) =>
            payer.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Any(m => HandTransferWire.TryRead(m, true, out control) &&
                control.Action == action && (action == HandTransferWire.Kind.Authorize ? control.Nonce == nonce : control.Ticket == ticket));
        wait(payer, () => Find(HandTransferWire.Kind.Authorize), "direct guest receives transfer authorization");
        ticket = control.Ticket;
        Send(payer, control.Confirm().Encode());
        wait(payer, () => Find(HandTransferWire.Kind.Result) && control.Ticket == ticket &&
            control.Status == HandTransferWire.Outcome.Committed, "WorldServer commits the cross-route payment");
        bystander.Net.PollEvents();
        Assert(source[0] == original - amount && target[0] == wanted + amount && other[0] == untouched &&
            !bystander.ReceivedAll.OfType<MoneyOfferMsg>().Any(m => m.Generation == nonce),
            "one authoritative transfer; the other direct player receives neither its offer nor its money");
    }
}
