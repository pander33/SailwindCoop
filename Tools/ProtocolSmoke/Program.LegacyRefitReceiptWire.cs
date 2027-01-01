using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestLegacyRefitReceiptOffer(List<string> failures)
        {
            foreach(byte mode in new byte[]{0,1})
            {
                var ack=new HelloExtAckMsg
                {
                    Mode=mode,WorldId="shipyard",WorldEpoch=1,
                    NativeRescueV2=true,HandTransfersV1=true,CanonicalMissionAcceptV1=true,
                    ScopedItemStreamsV1=true,NativeDomainContracts=true,NativeWaterReceiptV3=true,
                    AtomicNativeWaterV1=true,AtomicStarterSetV1=true,NativeConsumptionV1=true,
                    CompleteNativeConsumption=true,DeckCharts=true,DedicatedCaulkV1=true,
                    NativeOnsenPurchaseV1=true,NativeShelfCheckoutV1=true,
                    WorldContentScrollPresentation=true,StampedBoatState=true,
                    EffectiveModFeatures=(ulong)ModFeatures.ShipyardExpansion
                };
                byte[] original=Protocol.Write(ack).CopyData();
                ack.EffectiveModFeatures |= HelloExtMsg.LegacyRefitReceiptOffer;
                byte[] offered=Protocol.Write(ack).CopyData();
                HelloExtAckMsg Read(byte[] input)=>Protocol.ReadBody(MsgType.HelloExtAck,new NetDataReader(input,1,input.Length)) as HelloExtAckMsg;
                var a=Read(original);var b=Read(offered);
                if(a==null || b==null || HelloExtMsg.HasLegacyRefitReceipts(a.EffectiveModFeatures) ||
                   !HelloExtMsg.HasLegacyRefitReceipts(b.EffectiveModFeatures) ||
                   (b.EffectiveModFeatures & ~HelloExtMsg.LegacyRefitReceiptOffer)!=a.EffectiveModFeatures ||
                   original.Length!=offered.Length || original.Zip(offered,(x,y)=>(byte)(x^y)).Count(x=>x!=0)!=1 ||
                   original.Zip(offered,(x,y)=>(byte)(x^y)).SingleOrDefault(x=>x!=0)!=0x40)
                    failures.Add("Legacy refit receipt transport offer changed the existing mask/ack byte layout or the old-server fallback.");
            }
        }
    }
}
