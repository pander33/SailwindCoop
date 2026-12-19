using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

internal static class NativeShelfCheckoutWireTests
{
    internal static void Run(List<string> failures)
    {
        void Require(bool good, string description)
        {
            if (!good) failures.Add("Native shelf: " + description);
        }

        bool Price(int value, float multiplier, int reputation, double fx, int expected) =>
            NativeShelfVanillaPrice104.TryPrice(value, multiplier, reputation, fx, out int quoted) && quoted == expected;
        Require(Price(120, 1f, 0, 0.22, 26) && Price(120, 1f, 0, 0.5, 60) &&
            Price(120, 1f, 299, 1, 120) && Price(120, 1f, 300, 1.25, 142) &&
            Price(120, 1f, 1200, 1.125, 122) && Price(120, 1f, 576000, 1, 60) &&
            Price(5, 0.5f, 0, 1.75, 4), "native two-stage rounding and regional reputation boundaries");
        Require(!NativeShelfVanillaPrice104.TryPrice(120, 1f, 0, double.NaN, out _) &&
            !NativeShelfVanillaPrice104.TryPrice(int.MaxValue, 2f, 0, 1, out _),
            "refuse missing/non-finite FX and overflowing catalogue values");

        Guid request = Guid.NewGuid();
        foreach (uint revision in new[] { 0u, 34u, NativeShelfCheckoutWire.QuoteRevision, NativeShelfCheckoutWire.StatusRevision })
        {
            bool isStatus = revision == NativeShelfCheckoutWire.StatusRevision;
            var intent = NativeShelfCheckoutWire.EncodeIntent(new NativeShelfCheckoutWire.Intent(
                request, 19, isStatus ? 0u : 2u, isStatus ? 0u : 4u, revision));
            Require(NativeShelfCheckoutWire.TryIntent(intent, out var decoded) &&
                decoded.Id == request && decoded.Site == 19 && decoded.ExpectedRevision == revision &&
                decoded.Bubble == (isStatus ? 0 : 2), "stable intent round trip");
            var bytes = intent.Payload;
            intent.Payload = bytes.Concat(new byte[] { 1 }).ToArray();
            Require(!NativeShelfCheckoutWire.TryIntent(intent, out _), "reject trailing request bytes");
        }

        var virgin = new NativeShelfCheckoutWire.Projection(19, 0, 80, 2, 60, 400, 0, 0);
        var quote = new NativeShelfCheckoutWire.Projection(19, 0, 80, 2, 60, 400, 34, 1234000);
        var bought = new NativeShelfCheckoutWire.Projection(19, 9001, 80, 2, 60, 340, 35, 1234567);
        foreach (var projection in new[] { virgin, quote, bought })
        {
            var bytes = NativeShelfCheckoutWire.EncodeProjection(projection);
            ulong op = projection.ItemId == 0 ? 0UL : 200UL;
            var message = NativeShelfCheckoutWire.EncodeResult(new OperationReceiptMsg
            {
                ClientRequestGuid = request,
                OperationId = op,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = projection.Revision,
                ResultPayload = bytes,
            });
            Require(NativeShelfCheckoutWire.TryResult(message, out var received) &&
                received.OperationId == op && received.ClientRequestGuid == request &&
                NativeShelfCheckoutWire.TryProjection(received.ResultPayload, out var parsed) &&
                parsed.ItemId == projection.ItemId && parsed.Revision == projection.Revision &&
                parsed.Debit == projection.Debit, "quote and purchase have distinct transaction validity");
            message.Payload = message.Payload.Take(message.Payload.Length - 1).ToArray();
            Require(!NativeShelfCheckoutWire.TryResult(message, out _), "reject incomplete receipt");
            bytes[0] ^= 0x80;
            Require(!NativeShelfCheckoutWire.TryProjection(bytes, out _), "reject receipt from a different domain");
        }

        bool ValidProjection(uint item, int prefab, int debit, int balance, uint revision, long restock) =>
            NativeShelfCheckoutWire.TryProjection(NativeShelfCheckoutWire.EncodeProjection(
                new NativeShelfCheckoutWire.Projection(19, item, prefab, 2, debit, balance, revision, restock)), out _);
        Require(!ValidProjection(0, 0, 60, 400, 0, 0) && !ValidProjection(0, 80, 0, 400, 0, 0) &&
            !ValidProjection(0, 80, 60, -1, 0, 0) && !ValidProjection(0, 80, 60, 400, 2, 0) &&
            !ValidProjection(0, 80, 60, 400, 0, 1234000) && !ValidProjection(9001, 80, 60, 340, 0, 0) &&
            ValidProjection(9001, 80, 60, 0, 1, 1234000),
            "quote, journal and committed projection use the same paid-catalogue and stock invariants");
        Require(!NativeShelfCheckoutWire.HasConflictingMods(null) &&
            NativeShelfCheckoutWire.HasConflictingMods(new[] { new ModCapabilityEntry
            {
                Guid = "DogEggz.EconomyOverhaul", FeatureFlags = (ulong)ModFeatures.SharedMarkets
            } }), "admission does not negotiate native shelves with a known competing market adapter");

        var lookup = new NativeShelfCheckoutWire.Intent(request, 19, 0, 0, NativeShelfCheckoutWire.StatusRevision);
        var archivedPacket = NativeShelfCheckoutWire.EncodeResult(NativeShelfCheckoutWire.ArchivedStatus(lookup));
        Require(NativeShelfCheckoutWire.TryResult(archivedPacket, out var archived) &&
            archived.Status == (byte)OperationReceiptStatus.Conflict && archived.OperationId == 0 &&
            NativeShelfCheckoutWire.IsArchivedStatus(archived, request, 19) &&
            !NativeShelfCheckoutWire.IsArchivedStatus(archived, request, 20) &&
            !NativeShelfCheckoutWire.IsArchivedStatus(archived, Guid.NewGuid(), 19),
            "unknown settled outcome stays a backwards-readable Conflict and matches the exact pending ID and site");

        var stock = NativeShelfCheckoutWire.EncodeStock(new NativeShelfCheckoutWire.Stock(19, 35, 1234567, 1200000));
        Require(NativeShelfCheckoutWire.TryStock(stock, out var sale) &&
            sale.Site == 19 && sale.Revision == 35 && sale.ServerUnixMs == 1200000 && sale.RestockUnixMs - sale.ServerUnixMs == 34567,
            "server-stamped stock countdown round trip independent of the client clock");
        Require(!NativeShelfCheckoutWire.TryResult(stock, out _), "do not decode public stock as a private receipt");

        foreach (byte mode in new byte[] { 0, 1 })
        {
            var ack = new HelloExtAckMsg
            {
                Mode = mode, WorldId = "shelf-wire-fixture", WorldEpoch = 5,
                DeckCharts = true, CompleteNativeConsumption = true, NativeShelfCheckoutV1 = true,
            };
            var bytes = Protocol.Write(ack).CopyData();
            var decoded = Protocol.ReadBody(MsgType.HelloExtAck,new NetDataReader(bytes, 1, bytes.Length)) as HelloExtAckMsg;
            Require(decoded != null && decoded.NativeShelfCheckoutV1 && decoded.DeckCharts &&
                decoded.CompleteNativeConsumption, "ordered shelf acknowledgement without replacing another capability");
            ack.NativeShelfCheckoutV1 = false;
            bytes = Protocol.Write(ack).CopyData();
            decoded = Protocol.ReadBody(MsgType.HelloExtAck,new NetDataReader(bytes, 1, bytes.Length)) as HelloExtAckMsg;
            Require(decoded != null && !decoded.NativeShelfCheckoutV1, "legacy world keeps the earlier checkout path");
        }
    }
}
