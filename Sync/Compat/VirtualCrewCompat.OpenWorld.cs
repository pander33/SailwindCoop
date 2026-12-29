using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;
using Wire=SailwindCoop.Net.VirtualCrewPayrollWire;

namespace SailwindCoop.Sync
{
    internal static partial class VirtualCrewCompat
    {
        private static VirtualCrew043Native _vc;
        private static ICoopModHandle _vcHandle;
        private static DedicatedClientSession _vcClient;
        private static ulong _vcSession;
        private static long _vcTicket;
        private static bool _vcReady, _vcCaptureSoon, _vcInRestore, _vcLogFailure, _vcJournalReady, _vcTouchedNative;
        private static object _vcManager;
        private static Wire.Data _vcOriginal,_vcCut;
        private static readonly Wire.AssemblyBuffer _vcReply=new Wire.AssemblyBuffer();
        private static Guid _vcAwait;
        private static IEnumerator<byte[]> _vcSend;
        private static float _vcNextPage,_vcNextRead,_vcNextOffer,_vcNextSample,_vcReplyUntil;
        private static string _vcPendingPath;
        private static float _vcBindAfter;
        private static Guid _vcIntent;
        private static uint _vcExpected;
        private static byte[] _vcDesired,_vcNext,_vcObserved;
        private static bool VcNegotiated=>_vcHandle!=null&&AdapterOn&&ModApiRuntime.IsVirtualCrewPayrollNegotiated();
        private static bool VcWorld=>VcNegotiated&&CoopBehaviour.Instance?.Dedicated?.IsActive==true;
        private static void InstallOpenWorldCrew(Harmony harmony,Assembly assembly)
        {
            _vc=new VirtualCrew043Native(assembly);
            // Do not suppress any foreign hook until the complete adapter qualified and this connection opted in.
            harmony.Patch(_vc.LoadHook,transpiler:Hook(nameof(IsolateNativeLoad)));
            if(!_replacedLoad)throw new MissingMemberException("0.4.3 profile load shape");
            harmony.Patch(_vc.SaveHook,prefix:Hook(nameof(VcBeforeSave)));
            harmony.Patch(_vc.SalaryHook,prefix:Hook(nameof(VcBeforeSalary)));
            harmony.Patch(_vc.CanHireHook,prefix:Hook(nameof(VcCanHire)));
            harmony.Patch(_vc.PostHook,postfix:Hook(nameof(VcChanged)));
            harmony.Patch(_vc.HireHook,postfix:Hook(nameof(VcChanged)));
            harmony.Patch(_vc.FireHook,postfix:Hook(nameof(VcChanged)));
            _vcHandle=CoopModApi.RegisterMod(new ModRegistrationSpec{ModGuid=Wire.GuidName,DisplayName="Virtual Crew: server roster",ModVersion=Wire.Version,
                SchemaVersion=Wire.Schema,Requirement=ModRequirementPolicy.ClientOptional,Flags=Wire.Flag});
            _vcHandle.Net.RegisterReliableHandler(Wire.Egress,(ctx,r)=>{if(ctx.Reliable&&ctx.SenderNetId==1)VcReceive(r.ReadRemainingBytes());});
            _vcHandle.SessionEnded+=_=>VcEnd();
        }
        // Keep the native port pools intact. A member reinstated by the server can still be present
        // in a locally generated pool; refuse only that duplicate identity, never edit a solo pool.
        private static bool VcCanHire(object __instance,object __0,ref string __1,ref bool __result)
        {
            if(!VcWorld||__0==null)return true;
            if(_vcReady&&!_vc.IsHired(__instance,__0))return true;
            __1=_vcReady?"Already hired.":"Loading the crew roster.";__result=false;return false;
        }
        private static bool VcBeforeSave(){if(!VcWorld)return true;VcChanged();if(_vcReady&&!_vcInRestore)VcSafe(VcSaveLocal);return false;}
        private static bool VcBeforeSalary()=>!VcWorld;
        private static void VcChanged(){if(_vcInRestore||!VcWorld)return;_vcCaptureSoon=true;if(_vcReady&&_vcManager!=null)VcSafe(VcSample);}
        private static void VcSafe(Action action)
        {try{action();}catch(Exception e){if(!_vcLogFailure){_vcLogFailure=true;Report(e);}}}
        private static void VcTick()
        {
            if(!VcWorld||!GameState.playing||GameState.currentlyLoading)return;
            var client=CoopBehaviour.Instance?.Dedicated;
            if(client==null||!client.HasPublishedWorldSession||client.PlayerId==Guid.Empty||client.SessionId==0)return;
            VcSafe(()=>
            {
                if(_vcClient!=client||_vcSession!=client.SessionId||_vcTicket!=client.JoinTicket)
                {
                    if(Time.unscaledTime<_vcBindAfter)return;
                    if(_vcClient!=null)VcEnd();_vcBindAfter=Time.unscaledTime+1f;
                    var m=_vc.Manager;if(m==null)return;
                    if(!ReferenceEquals(m,_vcManager)||_vcOriginal==null){_vcOriginal=_vc.CaptureOriginal(m);_vcManager=m;}
                    var world=TradeWorldIdentity.DeriveDedicated(client.WorldId,client.WorldEpoch);
                    if(world==Guid.Empty)return;
                    _vcPendingPath=DedicatedProfilePath(Application.persistentDataPath,LocalInstanceSlot.CurrentSlot,world,client.PlayerId)+".pending043";
                    VcRecoverPending();_vcJournalReady=true;VcEnsureLocal();
                    _vcClient=client;_vcSession=client.SessionId;_vcTicket=client.JoinTicket;
                }
                float now=Time.unscaledTime;
                if(!_vcJournalReady)VcWritePending();
                if(_vcReady&&(_vcCaptureSoon||now>=_vcNextSample))VcSample();
                if(_vcSend!=null&&now>=_vcNextPage)
                {
                    if(_vcSend.MoveNext()){client.Send(new ModPacketReliableMsg{RoutingTarget=ModRoutingTarget.ToWorldServer,ModId=Wire.Mod,MessageId=Wire.Ingress,
                        PeerNetId=client.AssignedNetId,BubbleEpoch=CoopBehaviour.Instance?.Authority?.ActiveBubbleEpoch??0,Payload=_vcSend.Current},LiteNetLib.DeliveryMethod.ReliableOrdered);_vcNextPage=now+.15f;}
                    else {_vcSend.Dispose();_vcSend=null;_vcReplyUntil=now+15f;}
                }
                if(_vcSend!=null)return;
                if(_vcAwait!=Guid.Empty&&now<_vcReplyUntil)return;
                bool offer=_vcReady&&_vcDesired!=null;
                if(offer?now<_vcNextOffer:now<_vcNextRead)return;
                _vcAwait=offer?_vcIntent:Guid.NewGuid();
                var req=offer?new Wire.Data{Kind=Wire.Action.Replace,Revision=_vcExpected,Roster=_vcDesired}:
                    new Wire.Data{Kind=Wire.Action.Query,Revision=_vcReady?_vcCut.Revision:uint.MaxValue};
                _vcSend=Wire.Pages(client.WorldEpoch,_vcAwait,Wire.Encode(req)).GetEnumerator();_vcNextRead=now+5f;_vcNextPage=now;
            });
        }
        private static void VcSample()
        {
            if(!_vcReady||_vcInRestore||_vcManager==null)return;
            _vcCaptureSoon=false;_vcNextSample=Time.unscaledTime+20f;
            byte[] body=_vc.Capture(_vcManager);
            if(_vcObserved!=null&&body.SequenceEqual(_vcObserved))return;
            if(_vcDesired==null){_vcExpected=_vcCut.Revision;_vcDesired=body;_vcIntent=Guid.NewGuid();}
            else _vcNext=body;
            VcWritePending();_vcObserved=body;
        }
        private static void VcReceive(byte[] bytes)
        {
            var client=CoopBehaviour.Instance?.Dedicated;
            if(!VcWorld||client!=_vcClient||_vcManager==null||_vcSession!=client.SessionId||_vcTicket!=client.JoinTicket||
                !Wire.ReadPage(bytes,out var page)||page.Epoch!=client.WorldEpoch||page.Exchange!=_vcAwait)return;
            _vcReplyUntil=Time.unscaledTime+15f;
            if(!_vcReply.Receive(page,out var all)||all==null)return;
            Wire.Data result;try{result=Wire.Decode(all);}catch(InvalidDataException){return;}catch(EndOfStreamException){return;}
            if(result.Kind==Wire.Action.RetryUpgrade&&!_vcLogFailure){_vcLogFailure=true;Plugin.Logger.LogWarning("[Virtual Crew] Waiting for the captain with an older Virtual Crew adapter to leave or update. The pending roster has not been charged.");}
            if(result.Kind==Wire.Action.RetryPayday||result.Kind==Wire.Action.RetryUpgrade){_vcAwait=Guid.Empty;_vcNextOffer=Time.unscaledTime+2f;return;}
            if(result.Kind!=Wire.Action.Current&&result.Kind!=Wire.Action.Conflict)return;
            VcSafe(()=>
            {
                bool wasReady=_vcReady;_vcInRestore=true;
                try
                {
                    bool accepted=_vcDesired!=null&&result.Roster.Length>0&&(result.Roster.SequenceEqual(_vcDesired)||
                        result.LastRosterRequest==_vcIntent&&result.Revision==_vcExpected+1);
                    bool conflict=_vcDesired!=null&&!accepted&&(result.Revision!=_vcExpected||result.Kind==Wire.Action.Conflict);
                    if(!wasReady||conflict||result.Roster.Length>0&&_vcCut!=null&&result.Revision!=_vcCut.Revision&&!accepted)
                    {
                        _vcTouchedNative=true;_vc.Restore(_vcManager,result);
                        _vcObserved=_vc.Capture(_vcManager);
                    }
                    else if(_vcCut==null||result.PaidDay!=_vcCut.PaidDay)_vc.RestorePayOnly(_vcManager,result);
                    if(conflict){Plugin.Logger.LogWarning("[Virtual Crew] The server roster changed before this update; the server copy was restored.");_vcDesired=_vcNext=null;VcWritePending();}
                    else if(accepted)
                    {
                        _vcDesired=_vcNext;_vcNext=null;_vcExpected=result.Revision;_vcIntent=_vcDesired==null?Guid.Empty:Guid.NewGuid();VcWritePending();
                    }
                    if(!wasReady&&_vcDesired!=null&&!conflict)
                    {
                        var local=new Wire.Data{Roster=_vcNext??_vcDesired,Salaries=result.Salaries,UnpaidDays=result.UnpaidDays};
                        _vc.Restore(_vcManager,local);_vcObserved=_vc.Capture(_vcManager);
                    }
                    if(result.Roster.Length==0&&_vcCut!=null&&result.Revision==_vcCut.Revision)result.Roster=_vcCut.Roster;
                    if(wasReady&&_vcCut!=null&&(result.PaidDay!=_vcCut.PaidDay||result.Revision!=_vcCut.Revision))VcSafe(()=>_vc.NotifyPaid(_vcCut,result));
                    _vcCut=result;_vcReady=true;_vcAwait=Guid.Empty;_vcNextRead=Time.unscaledTime+5f;
                }
                finally{_vcInRestore=false;}
            });
        }
        private static void VcWritePending()
        {
            _vcJournalReady=false;
            if(string.IsNullOrEmpty(_vcPendingPath))throw Wire.Bad();
            // Only the pending roster command and its latest coalesced successor.
            // A stale journal can never overwrite a later server revision.
            if(_vcDesired==null){if(File.Exists(_vcPendingPath))File.Delete(_vcPendingPath);if(File.Exists(_vcPendingPath+".bak"))File.Delete(_vcPendingPath+".bak");_vcJournalReady=true;return;}
            using var payload=new MemoryStream();
            using(var w=new BinaryWriter(payload,System.Text.Encoding.UTF8,true))
            {
                w.Write((byte)2);w.Write(_vcIntent.ToByteArray());w.Write(_vcExpected);w.Write(_vcDesired.Length);w.Write(_vcDesired);
                w.Write(_vcNext?.Length??0);if(_vcNext!=null)w.Write(_vcNext);
            }
            byte[] body=payload.ToArray();using var digest=System.Security.Cryptography.SHA256.Create();byte[] sum=digest.ComputeHash(body);
            AtomicSaveFile.Write(_vcPendingPath,stream=>{stream.Write(sum,0,sum.Length);stream.Write(body,0,body.Length);},preserveBackup:false);_vcJournalReady=true;
        }
        private static void VcReadPending()=>VcReadPendingAt(_vcPendingPath);
        private static void VcRecoverPending()
        {
            try{VcReadPending();}
            catch(Exception e) when(e is InvalidDataException||e is EndOfStreamException)
            {
                bool recovered=false;
                try{recovered=VcReadPendingAt(_vcPendingPath+".bak");}
                catch(Exception backup) when(backup is InvalidDataException||backup is EndOfStreamException){}
                VirtualCrewProfileFile.SetAside(_vcPendingPath);
                if(recovered)VcWritePending();
                Plugin.Logger.LogWarning(recovered?"[Virtual Crew] Damaged pending changes preserved; the previous unconfirmed copy will be reconciled with the server.":"[Virtual Crew] Damaged pending changes preserved; restoring the current server roster. No charge was inferred.");
            }
        }
        private static bool VcReadPendingAt(string path)
        {
            using(var file=OpenPending(path)){if(file==null)return false;
                if(file.Length<=32||file.Length>Wire.MaxBody*2L+96)throw Wire.Bad();
                byte[] body,stored;
                using(var raw=new BinaryReader(file)){stored=Wire.Exact(raw,32);body=Wire.Exact(raw,(int)(file.Length-file.Position));}
                using(var sha=System.Security.Cryptography.SHA256.Create())if(!stored.SequenceEqual(sha.ComputeHash(body)))throw Wire.Bad();
                using(var f=new MemoryStream(body,false))using(var r=new BinaryReader(f)){if(r.ReadByte()!=2)throw Wire.Bad();
                    Guid id=new Guid(Wire.Exact(r,16));uint rev=r.ReadUInt32();byte[] desired=Wire.Exact(r,r.ReadInt32());var next=Wire.Exact(r,r.ReadInt32());
                    if(id==Guid.Empty||f.Position!=f.Length)throw Wire.Bad();Wire.UnpackRoster(desired,null,out _);if(next.Length!=0)Wire.UnpackRoster(next,null,out _);
                    _vcIntent=id;_vcExpected=rev;_vcDesired=desired;_vcNext=next.Length==0?null:next;return true;}}
        }
        private static FileStream OpenPending(string path)
        {try{return File.OpenRead(path);}catch(FileNotFoundException){return null;}catch(DirectoryNotFoundException){return null;}}
        private static void VcEnd()
        {
            if(_vcManager!=null&&_vcOriginal!=null&&_vcTouchedNative){
                if(_vcReady&&VcWorld&&_vcClient==CoopBehaviour.Instance?.Dedicated&&_vcSession==_vcClient.SessionId&&_vcTicket==_vcClient.JoinTicket&&ReferenceEquals(_vcManager,_vc.Manager)&&GameState.playing&&!GameState.currentlyLoading){VcSafe(VcSample);VcSafe(VcSaveLocal);}
                VcSafe(()=>{_vcInRestore=true;try{if(_vcPreviousSettings!=null&&ReferenceEquals(_vcManager,_vc.Manager))_vc.RestoreLocalSettings(_vcPreviousSettings);_vc.Restore(_vcManager,_vcOriginal);}finally{_vcInRestore=false;}});}
            _vcMissingLocal=false;_vcSettingsLoaded=_vcPreserveSettingsBackup=_vcPreviousSettings=null;
            _vcManager=null;_vcOriginal=_vcCut=null;_vcClient=null;_vcReady=_vcInRestore=_vcLogFailure=_vcCaptureSoon=_vcJournalReady=_vcTouchedNative=false;
            _vcSession=0;_vcTicket=0;_vcSend?.Dispose();_vcSend=null;_vcBindAfter=_vcNextRead=_vcNextPage=_vcNextOffer=_vcNextSample=_vcReplyUntil=0;
            _vcDesired=_vcNext=_vcObserved=null;_vcIntent=_vcAwait=Guid.Empty;_vcPendingPath=null;_vcExpected=0;
        }
    }
}
