using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private long _giveVesselWitnessTicket=long.MinValue;

        private void ResetGiveVesselWitness()=>_giveVesselWitnessTicket=long.MinValue;

        // Once for this joined link, no actual cloning/loading or extra world mutation.
        // Old clients/servers remain compatible; a missing witness simply closes the gift.
        private void TickGiveVesselWitness()
        {
            if(!SupportsAdminWorkbenchV1||!HasPublishedWorldSession||_giveVesselWitnessTicket==JoinTicket)return;
            try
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
                if(SendWorkbenchEnvelope(AdminGiveVesselWire.Witness(profile?.AssemblySha256,mask)))
                    _giveVesselWitnessTicket=JoinTicket;
            }
            catch(Exception ex)
            {
                _giveVesselWitnessTicket=JoinTicket;
                Plugin.Logger?.LogWarning("[GiveBoat] Native template witness unavailable: "+ex.Message);
            }
        }
    }
}
