using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestNativeWaterReceiptCapability(List<string> failures)
        {
            HelloExtAckMsg ReadAck(byte[] frame) =>
                Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(frame, 1, frame.Length)) as HelloExtAckMsg;
            HelloExtMsg ReadHello(byte[] frame) =>
                Protocol.ReadBody(MsgType.HelloExt, new NetDataReader(frame, 1, frame.Length)) as HelloExtMsg;

            foreach (byte mode in new byte[] { 0, 1 })
            {
                // All existing CAP1 features: ensure the new appended ID and
                // count remain compatible with the original 16-entry limit.
                var ack = new HelloExtAckMsg
                {
                    Mode = mode, WorldId = "water-receipts", WorldEpoch = 5,
                    NativeRescueV2 = true, HandTransfersV1 = true, CanonicalMissionAcceptV1 = true,
                    PreparedMissionHistory = true, AtomicNativeShipyardV1 = true, NativeShipyardLeaseContinuity = true,
                    NativeOnsenPurchaseV1 = true, ScopedItemStreamsV1 = true, DedicatedCaulkV1 = true,
                    NativeConsumptionV1 = true, AtomicNativeWaterV1 = true, AtomicStarterSetV1 = true,
                    DeckCharts = true, NativeShelfCheckoutV1 = true, CompleteNativeConsumption = true,
                };
                byte[] old = Protocol.Write(ack).CopyData();
                ack.NativeWaterReceiptV3 = true;
                byte[] upgraded = Protocol.Write(ack).CopyData();
                var parsed = ReadAck(upgraded);
                if (ReadAck(old) is not HelloExtAckMsg legacy || !legacy.AtomicNativeWaterV1 ||
                    legacy.HasCurrentNativeWaterContract ||
                    upgraded.Length != old.Length + sizeof(ushort) || parsed?.HasCurrentNativeWaterContract != true ||
                    !parsed.NativeShipyardLeaseContinuity || !parsed.DeckCharts || !parsed.NativeShelfCheckoutV1 ||
                    ReadAck(upgraded.Take(upgraded.Length - 1).ToArray()) != null)
                    failures.Add("Dedicated water must not treat a legacy challenge/grant as the current contract; the full CAP1 trailer must still fit and reject truncation.");
                ack.NativeDomainContracts = true;
                var domains = Protocol.Write(ack).CopyData();
                if (domains.Length != upgraded.Length + sizeof(ushort) || ReadAck(domains)?.NativeDomainContracts != true ||
                    ReadAck(upgraded)?.NativeDomainContracts != false || ReadAck(domains.Take(domains.Length-1).ToArray()) != null)
                    failures.Add("NCP1 negotiation must fit the original CAP1 limit even with every other native adapter.");
            }

            var hello = new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 1,
                CoreFeatures = HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.NativeConsumptionV1,
                DeckCharts = true, CompleteNativeConsumption = true,
            };
            byte[] baseline = Protocol.Write(hello).CopyData();
            hello.NativeWaterReceiptV3 = true;
            byte[] current = Protocol.Write(hello).CopyData();
            var oldReceipt = (byte[])current.Clone();
            oldReceipt[oldReceipt.Length - 1] = (byte)'2';
            if (ReadHello(oldReceipt)?.NativeWaterReceiptV3 == true)
                failures.Add("A market-ordered NWR2 sender cannot negotiate the NWR3 item ordering contract.");
            var decoded = ReadHello(current);
            if (ReadHello(baseline)?.NativeWaterReceiptV3 != false ||
                current.Length != baseline.Length + sizeof(uint) ||
                !current.Take(baseline.Length).SequenceEqual(baseline) ||
                decoded?.NativeWaterReceiptV3 != true || !decoded.DeckCharts || !decoded.CompleteNativeConsumption)
                failures.Add("NWR3 must append to a qualified client's existing Hello in a deterministic order, never reinterpreting V1.");
            for (int i = baseline.Length + 1; i < current.Length; ++i)
                if (ReadHello(current.Take(i).ToArray()) != null)
                    failures.Add("Incomplete NWR3 capability was accepted.");

            hello.NativeDomains = NativeDomainContract.Meals | NativeDomainContract.Charts;
            var withDomains = Protocol.Write(hello).CopyData();
            if (!withDomains.Take(current.Length).SequenceEqual(current) || ReadHello(withDomains)?.NativeDomains != hello.NativeDomains ||
                ReadHello(current)?.NativeDomains != NativeDomainContract.None || ReadHello(withDomains.Take(withDomains.Length-1).ToArray()) != null)
                failures.Add("NCP1 must append to a qualified hello without changing legacy bytes; reject an incomplete mask.");
            foreach (byte invalid in new byte[] { 0, 0x80 })
            {
                var altered = (byte[])withDomains.Clone();
                altered[altered.Length - 1] = invalid;
                if (ReadHello(altered) != null) failures.Add("Unknown or empty explicit native domain mask.");
            }
            hello.NativeDomains = NativeDomainContract.None;
            hello.CoreFeatures = HelloExtClientFeatures.NativeConsumptionV1;
            if (ReadHello(Protocol.Write(hello).CopyData())?.NativeWaterReceiptV3 != false)
                failures.Add("A world without atomic water must not qualify NWR3.");
        }
    }
}
