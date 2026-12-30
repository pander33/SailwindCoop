using System;
using System.IO;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class VirtualCrewCompat
    {
        private static bool _vcMissingLocal;
        private static string _vcSettingsLoaded, _vcPreserveSettingsBackup, _vcPreviousSettings;
        private static string VcSettingsPath()
        {
            var c=CoopBehaviour.Instance?.Dedicated;
            if(c==null||!c.IsActive||c.PlayerId==Guid.Empty||c.WorldEpoch==0)return null;
            var world=TradeWorldIdentity.DeriveDedicated(c.WorldId,c.WorldEpoch);if(world==Guid.Empty)return null;
            return DedicatedProfilePath(Application.persistentDataPath,LocalInstanceSlot.CurrentSlot,world,c.PlayerId)+".settings043";
        }
        private static void VcRememberNative(object m)
        {
            if(m==null||(ReferenceEquals(m,_vcManager)&&_vcOriginal!=null))return;
            var original=_vc.CaptureOriginal(m);
            var settings=_vc.CaptureLocalSettings();
            if(_vcManager!=null){_vcSettingsLoaded=null;_vcMissingLocal=false;_vcTouchedNative=false;}
            _vcManager=m;_vcOriginal=original;_vcPreviousSettings=settings;
        }
        private static string VcLoadLocal(string path)
        {
            var result=VirtualCrewProfileFile.Read(path,_vc.LocalSections,out string local,out bool recovered,out var err);
            if(result==VirtualCrewProfileFile.ReadResult.Retry)throw err??new IOException("The Virtual Crew settings are busy.");
            if(result==VirtualCrewProfileFile.ReadResult.Damaged){VirtualCrewProfileFile.SetAside(path);Plugin.Logger.LogWarning("[Virtual Crew] Damaged local settings preserved. The server roster was not changed.");}
            _vcPreserveSettingsBackup=recovered?path:null;
            VcRememberNative(_vc.Manager);
            _vcMissingLocal=local==null;_vcSettingsLoaded=path;return local;
        }
        // Normal mod load consumes the ordinary settings/services as before. If auth finished later
        // than that load, apply these once before hydrating the server roster; never read the solo path.
        private static bool VcReadLocal<T>(out T data)
        {
            data=default;string path=VcSettingsPath();if(path==null)return false;
            string local=null;VcSafe(()=>local=VcLoadLocal(path));
            if(local is T typed){_vcTouchedNative=true;data=typed;return true;}return false;
        }
        private static void VcEnsureLocal()
        {
            string path=VcSettingsPath();if(path==null)return;
            if(path!=_vcSettingsLoaded)
            {
                string local=VcLoadLocal(path);
                if(local!=null)try{_vcTouchedNative=true;_vc.RestoreLocalSettings(local);}catch{_vcSettingsLoaded=null;throw;}
            }
            // Do not leak the solo trade book into the new world's first local vendor profile.
            if(_vcMissingLocal){_vcTouchedNative=true;_vc.ResetLocalTrade(_vc.Manager);_vcMissingLocal=false;}
        }
        private static void VcSaveLocalAt(string path)
        {
            VirtualCrewProfileFile.Write(path,_vc.CaptureLocalSettings(),string.Equals(path,_vcPreserveSettingsBackup,StringComparison.Ordinal));
            _vcPreserveSettingsBackup=null;
        }
    }
}
