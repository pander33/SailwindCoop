using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using Wire=SailwindCoop.Net.VirtualCrewPayrollWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private int _vcDay=int.MinValue;
        private Queue<Guid> _vcPayees=new Queue<Guid>();
        private readonly HashSet<WorldClientSession> _vcOutbound=new HashSet<WorldClientSession>();
        private void HandleVirtualCrew(WorldClientSession s,ModPacketReliableMsg packet)
        {
            if(s==null||s.Stage!=PeerJoinStage.Playing||!_sessionsById.TryGetValue(s.SessionId,out var owner)||!ReferenceEquals(s,owner)||
                !Wire.ReadPage(packet.Payload,out var page)||page.Epoch!=Database.WorldEpoch)return;
            if(s.VirtualCrewIngress==null)s.VirtualCrewIngress=new Wire.AssemblyBuffer();
            if(!s.VirtualCrewIngress.Receive(page,out var all)||all==null)return;
            Wire.Data req;try{req=Wire.Decode(all);}catch(InvalidDataException){return;}catch(EndOfStreamException){return;}
            if(req.Kind!=Wire.Action.Query&&req.Kind!=Wire.Action.Replace||req.Kind==Wire.Action.Replace&&(IsDraining||IsPaused))return;
            var wal=new VirtualCrewPayrollWal(WalTx);
            // Never mutate unstaged crew/charge a different crew for missed days. Finish old payroll first.
            Wire.Data result;
            if(req.Kind==Wire.Action.Replace&&(Database.RequiredDurableFeatures&DurableWorldFeatures.VirtualCrewPayrollV1)==0&&
                _sessionsById.Values.Any(other=>Wire.HasVendor(other.Capabilities)&&!Wire.Negotiated(other.EffectiveModApis)))
            {
                // A legacy session is already running local wages. Never silently adopt it into two payroll clocks.
                result=wal.Get(s.PlayerId);result.Kind=Wire.Action.RetryUpgrade;
            }
            else result=wal.Update(s.PlayerId,page.Exchange,req,Math.Max(0,Database.GameDay),DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Checkpoints.FenceOptionalFeature,Economy);
            if(req.Kind==Wire.Action.Replace&&result.Kind==Wire.Action.Current)BroadcastWalletStateToCrew(s.PlayerId);
            if(req.Kind==Wire.Action.Query&&req.Revision==result.Revision)result.Roster=Array.Empty<byte>();
            s.VirtualCrewReply=Wire.Pages(Database.WorldEpoch,page.Exchange,Wire.Encode(result)).GetEnumerator();
            _vcOutbound.Add(s);
            FlushVirtualCrewReply(s);
        }
        private void FlushVirtualCrewReply(WorldClientSession s)
        {
            if(!_sessionsById.TryGetValue(s.SessionId,out var live)||!ReferenceEquals(live,s)||s.Stage!=PeerJoinStage.Playing||s.VirtualCrewReply==null){_vcOutbound.Remove(s);s.VirtualCrewReply=null;return;}
            if(!s.VirtualCrewReply.MoveNext()){s.VirtualCrewReply.Dispose();s.VirtualCrewReply=null;_vcOutbound.Remove(s);return;}
            s.VirtualCrewNextSend=CurrentLogicMs()+125;
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,new ModPacketReliableMsg{
                RoutingTarget=ModRoutingTarget.ToSpecificPlayer,ModId=Wire.Mod,MessageId=Wire.Egress,PeerNetId=1u,BubbleEpoch=s.Routing.BubbleEpoch,Payload=s.VirtualCrewReply.Current});
        }
        private void TickVirtualCrew(long logicNowMs)
        {
            if(_vcOutbound.Count!=0)foreach(var s in _vcOutbound.ToArray())if(s.VirtualCrewNextSend<=logicNowMs)FlushVirtualCrewReply(s);
            if((Database.RequiredDurableFeatures&DurableWorldFeatures.VirtualCrewPayrollV1)==0||IsDraining||IsPaused)return;
            int day=Math.Max(0,Database.GameDay);
            if(_vcDay!=day){_vcDay=day;_vcPayees=new Queue<Guid>(Database.Players.Keys.Where(id=>Database.Sidecars.ContainsKey("vc_pay1_"+id.ToString("N"))).OrderBy(id=>id));}
            int budget=Math.Min(4,_vcPayees.Count);
            if(budget==0)return;
            var service=new VirtualCrewPayrollWal(WalTx);
            while(budget-->0&&_vcPayees.Count!=0)
            {
                var id=_vcPayees.Peek();
                if(service.PayOneDay(id,day,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Economy,Checkpoints.FenceOptionalFeature))
                { _vcPayees.Dequeue();_vcPayees.Enqueue(id);BroadcastWalletStateToCrew(id); }
                else _vcPayees.Dequeue();
            }
        }
    }
}
