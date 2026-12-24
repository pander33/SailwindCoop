using System;
using System.Reflection;

namespace SailwindCoop.Sync
{
    // Never use reflection on BetterFishing.Lure here: Mono may run its static
    // constructor while preparing a Harmony detour. The verified Items type has
    // no static constructor, and its eight auto-property fields are plain storage.
    internal static class BetterFishingAssetReadiness
    {
        internal static readonly string[] Names = { "EmptyCrate", "SealingNails", "SpoonLure", "SwimbaitLure", "TopwaterLure", "CrateSpoonLures", "CrateSwimbaitLures", "CrateTopwaterLures" };
        internal static FieldInfo[] Bind(Type items,Type assetType)
        {
            if(items==null||items.TypeInitializer!=null)return null;
            var fields=new FieldInfo[Names.Length];
            for(int i=0;i<fields.Length;i++)
            {
                var f=items.GetField("<"+Names[i]+">k__BackingField",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly);
                if(f==null||f.FieldType!=assetType||!f.IsStatic)return null;
                fields[i]=f;
            }
            return fields;
        }
        internal static bool TryRead(FieldInfo[] fields,Func<object,bool> present,out object[] assets)
        {
            assets=null;if(fields==null||fields.Length!=Names.Length||present==null)return false;
            var result=new object[fields.Length];
            for(int i=0;i<result.Length;i++)
            {
                // Bind established a cctor-free type; do not invoke any vendor method.
                object value=fields[i].GetValue(null);if(!present(value))return false;result[i]=value;
            }
            assets=result;return true;
        }
    }
}
