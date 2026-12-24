using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;
using Wire=SailwindCoop.Net.SealCrateWire;

namespace SailwindCoop.Sync
{
    internal static class BetterFishingSealCrateClient
    {
        private static ICoopModHandle _handle;
        internal static bool RegistrationReady { get; private set; }
        private static Wire.Request _pending;
        private static float _lastSent;
        private static ulong Epoch=>CoopBehaviour.Instance?.Dedicated?.WorldEpoch??0;
        private static bool Active=>_handle!=null&&ModApiRuntime.IsSealCrateNegotiated()&&CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession==true;
        internal static void Init(Assembly vendor,Version version)
        {
            if(!Wire.NativeProjectionQualified||_handle!=null||vendor==null||!BetterFishingShopMeshContract.IsReleasedBuild(version,vendor.ManifestModule.ModuleVersionId,vendor.Location))return;
            _handle=CoopModApi.RegisterMod(new ModRegistrationSpec{ModGuid=Wire.ModGuid,DisplayName="Better Fishing crate transaction",ModVersion="1.7.2",SchemaVersion=Wire.Schema,Requirement=ModRequirementPolicy.ClientOptional,Flags=Wire.Flag,PrefabFingerprint=0x21D1A590u});
            _handle.Net.RegisterReliableHandler(Wire.ResponseId,(ctx,r)=>{if(ctx.SenderNetId==1&&Wire.TryRead(r.ReadRemainingBytes(),out Wire.Reply reply))Receive(reply);});
            _handle.SessionStarted+=_=>Clear();_handle.SessionEnded+=_=>Clear();
            _handle.NetworkTick+=_=>{if(Active&&_pending.Valid&&_pending.Epoch==Epoch&&Time.realtimeSinceStartup-_lastSent>=1f)Send();};
            RegistrationReady=true;
        }
        private static void Clear(){_pending=default;_lastSent=0;}
        private static void Send()
        {
            _lastSent=Time.realtimeSinceStartup;
            try{_handle.Net.SendToWorldServer(Wire.RequestId,w=>w.WriteRawBytes(_pending.Encode()));}
            catch(Exception e){PatchGuard.Fail(ex=>Plugin.Logger.LogWarning("[SealCrateV1] "+ex),e);}
        }
        private static void Receive(Wire.Reply reply)
        {
            if(!Active||!_pending.Valid||_pending.Epoch!=Epoch||reply.Id!=_pending.Id)return;
            Clear(); // ACK is only completion, canonical item snapshots apply separately.
            try
            {
                if(reply.Applied)UISoundPlayer.instance?.PlaySmallItemDropSound();
                else CoopBehaviour.Instance?.ShowToast("The server could not seal this crate. Your items were not changed.");
            }
            catch(Exception e){PatchGuard.Fail(ex=>Plugin.Logger.LogWarning("[SealCrateV1] "+ex),e);}
        }
        internal static bool TryRequest(ShipItemCrate crate,ShipItem nails,ShipItemHammer hammer,List<ShipItem> contents)
        {
            if(!Active||ItemSync.Instance==null||contents==null||contents.Count<1||contents.Count>Wire.MaxFish)return false;
            if(_pending.Valid)return true; // one pending command; exact retry, no second mutation.
            bool Read(ShipItem item,out Wire.Ref reference)
            {
                reference=default;
                if(item==null||!_handle.Entities.TryGetItemId(item,out uint id)||!Wire.ValidId(id))return false;
                reference=new Wire.Ref(id,ItemSync.Instance.GetTrackedRevision((int)id));return reference.Valid;
            }
            if(!Read(crate,out var c)||!Read(nails,out var n)||!Read(hammer,out var h))return false;
            var fish=new Wire.Ref[contents.Count];for(int i=0;i<fish.Length;i++)if(!Read(contents[i],out fish[i]))return false;
            var q=new Wire.Request(Guid.NewGuid(),Epoch,c,n,h,fish.OrderBy(f=>f.Id).ToArray(),_handle.Authority.BubbleId,_handle.Authority.BubbleEpoch);
            if(!q.Valid)return false;
            _pending=q;Send();return true;
        }
    }
}
