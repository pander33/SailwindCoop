using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private readonly AdminGiveVesselWitnessRetry _giveVesselWitness=new AdminGiveVesselWitnessRetry();
        private bool _giveVesselSurveyWarning;

        private void ResetGiveVesselWitness(){_giveVesselWitness.Reset();_giveVesselSurveyWarning=false;}

        // Authenticate only the current joined link; the native observation is
        // a compatibility self-report, not cryptographic scene attestation.
        private bool ReceiveGiveVesselWitness(WorldAdminEnvelopeMsg msg)=>
            AdminWorkbenchWire.TryReadReply(msg,out var reply)&&_giveVesselWitness.Receive(JoinTicket,reply);

        // One successful native survey per connection, cached for bounded retries.
        // A dropped request (stop preparation or ingress budget) never marks it accepted.
        private void TickGiveVesselWitness()
        {
            if(!SupportsAdminWorkbenchV1||!HasPublishedWorldSession||
                !_giveVesselWitness.TakeAttempt(JoinTicket,Time.realtimeSinceStartup))return;
            try
            {
                if(_giveVesselWitness.Packet==null)
                {
                    var profile=NativeSailwindBuild.ObservedExactProfile;
                    var registry=SaveLoadManager.instance?.GetCurrentObjects();
                    if(registry==null)return;
                    byte mask=0;
                    if(profile?.GameVersion=="1.0.7"&&string.Equals(profile.AssemblySha256,SailwindBuildProfile.Assembly107,StringComparison.OrdinalIgnoreCase))
                        foreach(int prefab in AdminNativeVesselSpawnWire.NativeHullIds)
                        {
                            var source=prefab<registry.Length?registry[prefab]:null;
                            if(source!=null&&source.sceneIndex==prefab&&source.customization!=null&&source.GetComponentInChildren<BoatRefs>(true)!=null)
                                mask|=AdminGiveVesselWire.HullMask(prefab);
                        }
                    _giveVesselWitness.Observe(profile?.AssemblySha256,mask);
                }
                SendWorkbenchEnvelope(_giveVesselWitness.Packet);
            }
            catch(Exception ex)
            {
                if(!_giveVesselSurveyWarning)
                {
                    _giveVesselSurveyWarning=true;
                    Plugin.Logger?.LogWarning("[GiveBoat] Native template witness unavailable: "+ex.Message);
                }
            }
        }
    }
}
