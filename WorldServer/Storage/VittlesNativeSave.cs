using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Native persistence contract from released Vittles 1.0.80 MindVittles, Dry, Bake, Jars, Hens and SaltMeat.
    // Deliberately admit only rows whose inverse native representation we can prove.
    // Component-packed data and other stores must not disappear during a partial projection.
    internal static class VittlesNativeSave
    {
        private static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
        private sealed class Format
        {
            internal readonly int Bit;
            internal readonly string Key;
            internal readonly char Row, Separator;
            internal Format(int bit,string key,char row,char separator)
            {Bit=bit;Key=key;Row=row;Separator=separator;}
        }
        private static readonly Format[] Formats={
            new Format(3,"StirFry.vittles",';','='),
            new Format(4,"Vittles.drinks",';','='),
            new Format(5,"Vittles.heated",',','\0'),
            new Format(6,"Vittles.baked",',','\0'),
            new Format(8,"Vittles.pies",',',':'),
            new Format(9,"Vittles.cure",',',':'),
            new Format(10,"Vittles.flour",';','='),
            new Format(12,"Vittles.bake",';','='),
            new Format(13,"Vittles.jars",';','='),
            new Format(14,"Vittles.hens",';','='),
            new Format(15,"Vittles.casks",';','='),
            new Format(16,"Vittles.sealed",';','='),
            new Format(17,"Vittles.meat",';','='),
            new Format(18,"Vittles.brine",',','\0'),
            new Format(19,"Vittles.thin",',','\0'),
        };
        private static readonly HashSet<string> Keys=new HashSet<string>(Formats.Select(f=>f.Key),StringComparer.Ordinal);
        private static readonly int Mask=Formats.Sum(f=>1<<f.Bit)|(1<<1)|(1<<2);
        private static readonly string Error="Native Solo export cannot preserve the current Vittles item details. Your save was not overwritten. Keep the hosted world or use a full WorldPack.";
        private static InvalidDataException Bad()=>new InvalidDataException(Error);
        private static bool Marked(WorldDatabase db)=>(db.RequiredDurableFeatures&DurableWorldFeatures.VittlesScopedItemsV1)!=0;
        internal static Dictionary<uint,int> Index(IEnumerable<KeyValuePair<int,int>> source)
        {
            var ids=new Dictionary<uint,int>();
            foreach(var row in source)
                if(row.Key>0){uint id=(uint)row.Key;ids[id]=ids.ContainsKey(id)?0:row.Value;}
            return ids;
        }
        private static bool KnownKey(string key)=>key=="StirFry.vittles"||key.StartsWith("Vittles.",StringComparison.Ordinal);
        private static bool Live(WorldDatabase db,uint id,out ItemRecord item) =>
            db.Items.TryGetValue(id,out item)&&item!=null&&item.Placement!=ItemPlacementKind.Tombstone;
        private static float Number(string text)
        {
            if(!float.TryParse(text,NumberStyles.Float,Inv,out float v)||float.IsNaN(v)||float.IsInfinity(v))throw Bad();
            return v;
        }
        private static string Number(float v)
        {
            if(float.IsNaN(v)||float.IsInfinity(v))throw Bad();
            return v.ToString("R",Inv);
        }
        private static float Positive(float v)
        {if(!(v>0f))throw Bad();return v;}
        private static string PositiveText(float v)=>Number(Positive(v));
        private static uint Id(string text)
        {
            if(!uint.TryParse(text,NumberStyles.None,Inv,out uint id)||id==0||id>int.MaxValue)throw Bad();
            return id;
        }
        private static string Label(string text)
        {
            if(string.IsNullOrEmpty(text)||text.IndexOfAny(new[]{';',',','='})>=0)throw Bad();
            return text;
        }
        private static string Cure(float a,float b)
        {
            if(a<0f||a>=.999f||b<0f)throw Bad(); // the exact native reader otherwise clamps or drops the row
            return Number(a)+":"+Number(b);
        }

        private static string[] Parts(string value,int count,char separator=',')
        {var parts=value.Split(separator);if(parts.Length!=count)throw Bad();return parts;}
        private static int Int(string value,int min=int.MinValue,int max=int.MaxValue)
        {if(!int.TryParse(value,NumberStyles.Integer,Inv,out int n)||n<min||n>max)throw Bad();return n;}
        private static string Int(int value,int min=int.MinValue,int max=int.MaxValue)
        {if(value<min||value>max)throw Bad();return value.ToString(Inv);}
        private static bool Flag(string value)
        {if(value!="0"&&value!="1")throw Bad();return value=="1";}
        private static string Flag(bool value)=>value?"1":"0";
        private static bool Bool(BinaryReader r)
        {byte b=r.ReadByte();if(b>1)throw Bad();return b!=0;}
        private static float Unit(float value)
        {if(!(value>=0f&&value<=1f))throw Bad();return value;}
        private static string FoodLabel(string value)
        {if(value.IndexOfAny(new[]{',',';','='})>=0)throw Bad();return value;}
        private static string Floats(BinaryReader r,int count)=>string.Join(",",Enumerable.Range(0,count).Select(_=>Number(r.ReadSingle())));
        private static void Floats(BinaryWriter w,string[] parts,int count)
        {for(int i=0;i<count;i++)w.Write(Number(parts[i]));}

        // Decode the vendor's exact field order, not a Unity or template snapshot.
        private static Dictionary<int,string> Decode(byte[] payload,bool nativeProjection=true)
        {
            var result=new Dictionary<int,string>();
            if(payload==null)return result;
            try
            {
                using var s=new MemoryStream(payload,false);
                using var r=new BinaryReader(s);
                int mask=r.ReadInt32();
                const int transportOnlyBits=(1<<0)|(1<<7)|(1<<11)|(1<<20);
                if(mask==0||(mask&~(nativeProjection?Mask:Mask|transportOnlyBits))!=0)throw Bad();
                if((mask&1)!=0)
                {
                    Number(r.ReadSingle()); // SkilletItem.overcook
                    for(int i=0;i<3;i++)r.ReadInt32(); // kind0/kind1/kind2
                    int count=r.ReadUInt16(); // exact _kindE int->float dictionary
                    if(count>(s.Length-s.Position)/8)throw Bad();
                    var kinds=new HashSet<int>();
                    for(int i=0;i<count;i++)
                    {if(!kinds.Add(r.ReadInt32()))throw Bad();Number(r.ReadSingle());}
                    result.Add(0,"");
                }
                if((mask&(1<<7))!=0)result.Add(7,""); // MindVittles._fresh is a flag set
                if((mask&(1<<1))!=0)
                    result.Add(1,Floats(r,6)+","+Int(r.ReadInt32())+","+Int(r.ReadInt32())+","+Int(r.ReadInt32())+","+Int(r.ReadInt32())+","+Flag(Bool(r))+","+Int(r.ReadInt32()));
                if((mask&(1<<2))!=0)result.Add(2,Floats(r,5));
                foreach(var f in Formats)
                {
                    // Bit 11 is the scalar _onlyRice bool, between flour and Bake.
                    if(f.Bit==12&&(mask&(1<<11))!=0){Bool(r);result.Add(11,"");}
                    if((mask&(1<<f.Bit))==0)continue;
                    string value;
                    switch(f.Bit)
                    {
                        case 3:case 4:
                            int n=r.ReadUInt16(); if(n==0||n>s.Length-s.Position)throw Bad();
                            var records=new SortedDictionary<string,string>(StringComparer.Ordinal);
                            for(int i=0;i<n;i++)records.Add(Label(r.ReadString()),PositiveText(r.ReadSingle()));
                            value=string.Join(",",records.Select(row=>row.Key+":"+row.Value));break;
                        case 8:case 10:value=PositiveText(r.ReadSingle());break;
                        case 9:value=Cure(r.ReadSingle(),r.ReadSingle());break;
                        case 12:
                            int kinds=r.ReadUInt16();if(kinds==0||kinds>(s.Length-s.Position)/4)throw Bad();
                            var dough=new string[kinds];for(int i=0;i<kinds;i++)dough[i]=Int(r.ReadInt32(),0,3);
                            if(r.ReadUInt16()!=kinds)throw Bad();
                            for(int i=0;i<kinds;i++)if(Bool(r))dough[i]+="s";
                            value=Number(r.ReadSingle())+":"+string.Join(",",dough);break;
                        case 13:
                            string contents=Floats(r,6);
                            float heat=Unit(r.ReadSingle());
                            value=contents+","+Flag(Bool(r))+","+Flag(Bool(r))+","+Int(r.ReadInt32(),0,4)+","+Number(heat);break;
                        case 14:
                            string hen=Floats(r,3);if(r.ReadUInt16()!=3)throw Bad();value=hen+","+Floats(r,3);break;
                        case 15:value=Flag(Bool(r))+","+Number(r.ReadSingle());break;
                        case 16:value=Floats(r,3)+","+Int(r.ReadInt32())+","+Int(r.ReadInt32())+","+FoodLabel(r.ReadString());break;
                        case 17:value=Int(r.ReadInt32(),1,4)+","+Floats(r,2);break;
                        case 18:if(!Bool(r))throw Bad();value="";break;
                        default:value="";break;
                    }
                    result.Add(f.Bit,value);
                }
                if((mask&(1<<20))!=0)result.Add(20,""); // SaltMeat._drying: membership only, never native modData
                if(s.Position!=s.Length)throw Bad();
                return result;
            }
            catch(Exception e) when(e is IOException||e is ArgumentException||e is FormatException||e is OverflowException)
            {throw Bad();}
        }

        private static void WriteValue(BinaryWriter w,int bit,string value)
        {
            switch(bit)
            {
                case 1:
                    var bowl=Parts(value,12);Floats(w,bowl,6);
                    for(int i=6;i<10;i++)w.Write(Int(bowl[i]));
                    w.Write(Flag(bowl[10]));w.Write(Int(bowl[11]));break;
                case 2:Floats(w,Parts(value,5),5);break;
                case 3:case 4:
                    var map=new SortedDictionary<string,float>(StringComparer.Ordinal);
                    foreach(string part in value.Split(','))
                    {
                        int cut=part.LastIndexOf(':');if(cut<=0)throw Bad();
                        string key=Label(part.Substring(0,cut));float v=Positive(Number(part.Substring(cut+1)));
                        if(map.ContainsKey(key))throw Bad();map.Add(key,v);
                    }
                    if(map.Count==0||map.Count>ushort.MaxValue)throw Bad();
                    w.Write((ushort)map.Count);
                    foreach(var pair in map){w.Write(pair.Key);w.Write(pair.Value);}break;
                case 8:case 10:w.Write(Positive(Number(value)));break;
                case 9:
                    string[] pairValues=value.Split(':');if(pairValues.Length!=2)throw Bad();
                    float a=Number(pairValues[0]),b=Number(pairValues[1]);Cure(a,b);w.Write(a);w.Write(b);break;
                case 12:
                    int cutIndex=value.IndexOf(':');if(cutIndex<=0)throw Bad();
                    var dough=value.Substring(cutIndex+1).Split(',');if(dough.Length==0||dough.Length>ushort.MaxValue)throw Bad();
                    w.Write((ushort)dough.Length);
                    foreach(var kind in dough)w.Write(Int(kind.EndsWith("s",StringComparison.Ordinal)?kind.Substring(0,kind.Length-1):kind,0,3));
                    w.Write((ushort)dough.Length);
                    foreach(var kind in dough)w.Write(kind.EndsWith("s",StringComparison.Ordinal));
                    w.Write(Number(value.Substring(0,cutIndex)));break;
                case 13:
                    var jar=Parts(value,10);Floats(w,jar,6);w.Write(Unit(Number(jar[9])));w.Write(Flag(jar[6]));w.Write(Flag(jar[7]));w.Write(Int(jar[8],0,4));break;
                case 14:
                    var hen=Parts(value,6);Floats(w,hen,3);w.Write((ushort)3);
                    for(int i=3;i<6;i++)w.Write(Number(hen[i]));break;
                case 15:
                    var cask=Parts(value,2);w.Write(Flag(cask[0]));w.Write(Number(cask[1]));break;
                case 16:
                    var seal=Parts(value,6);Floats(w,seal,3);w.Write(Int(seal[3]));w.Write(Int(seal[4]));w.Write(FoodLabel(seal[5]));break;
                case 17:
                    var clock=Parts(value,3);w.Write(Int(clock[0],1,4));w.Write(Number(clock[1]));w.Write(Number(clock[2]));break;
                case 18:w.Write(true);break;
            }
        }
        private static byte[] Encode(Dictionary<int,string> values)
        {
            using var s=new MemoryStream();
            using var w=new BinaryWriter(s);
            w.Write(values.Keys.Sum(bit=>1<<bit));
            foreach(var pair in values.OrderBy(row=>row.Key))WriteValue(w,pair.Key,pair.Value);
            var bytes=s.ToArray();Decode(bytes);return bytes;
        }

        private static Dictionary<uint,Dictionary<int,string>> ParseNative(Dictionary<string,string> data)
        {
            var result=new Dictionary<uint,Dictionary<int,string>>();
            if(data==null)return result;
            foreach(var row in data)
                if(KnownKey(row.Key)&&!Keys.Contains(row.Key)&&!string.IsNullOrEmpty(row.Value))
                    throw Bad();
            foreach(var f in Formats)
            {
                if(!data.TryGetValue(f.Key,out var value)||string.IsNullOrEmpty(value))continue;
                foreach(string row in value.Split(f.Row))
                {
                    int split=f.Separator=='\0'?-1:row.IndexOf(f.Separator);
                    if(f.Separator!='\0'&&split<=0)throw Bad();
                    var id=Id(split<0?row:row.Substring(0,split));
                    // Native MindVittles.Read intentionally discards empty ingredient maps.
                    if((f.Bit==3||f.Bit==4)&&split==row.Length-1)continue;
                    if(!result.TryGetValue(id,out var item))result.Add(id,item=new Dictionary<int,string>());
                    if(item.ContainsKey(f.Bit))throw Bad();
                    item.Add(f.Bit,split<0?"":row.Substring(split+1));
                }
            }
            return result;
        }

        private static float Water(ItemRecord item)=>
            item.PrefabIndex==156||item.PrefabIndex==157||item.PrefabIndex==32707||item.PrefabIndex==32711 ? item.Health:0f;
        private static bool IsBowl(ItemRecord item)=>item.PrefabIndex>=32708&&item.PrefabIndex<=32710;
        private static bool IsVanillaBottle(ItemRecord item)=>
            VanillaItemCatalog.Items.TryGetValue(item.PrefabIndex,out var prefab)&&prefab.Component=="ShipItemBottle";
        private static int Liquid(ItemRecord item)
        {
            if(float.IsNaN(item.Amount)||float.IsInfinity(item.Amount)||item.Amount<0f||item.Amount>10000f)throw Bad();
            return item.Health>0f?(int)Math.Round(item.Amount,MidpointRounding.ToEven):0;
        }
        private static string Extras(ItemRecord item)
        {
            if(item.ExtraValues==null||item.ExtraValues.Length!=5)throw Bad();
            return string.Join(",",item.ExtraValues.Select(Number));
        }
        // Bowl liquid 18 and mug liquid 16 use five direct fields. Packed liquid 17 uses
        // a scene-discovered Slices id map, not the prefab id; do not guess that map.
        private static void VerifyComponent(ItemRecord item,Dictionary<int,string> model,bool nativeProjection=true)
        {
            if(model.ContainsKey(0)&&(item.PrefabIndex!=32707&&item.PrefabIndex!=32711||
                model.ContainsKey(1)||model.ContainsKey(2)))throw Bad();
            if(model.TryGetValue(1,out string bowl))
            {
                if(!IsBowl(item)||model.ContainsKey(2))throw Bad();
                var fields=Parts(bowl,12);int liquid=Liquid(item);
                if(liquid==17)
                {
                    // Scoped transport contains the native packed Slices details. It is
                    // sufficient for a guest to keep the exact live record, but NOT for
                    // reconstructing those fields from a native standalone save.
                    if(nativeProjection)throw Bad();
                    return;
                }
                if(liquid!=18)
                {
                    if(fields.Take(10).Any(v=>Number(v)!=0f)||Flag(fields[10])||Int(fields[11])!=0)throw Bad();
                    return;
                }
                if(Number(fields[3])!=0f||fields.Skip(6).Take(4).Any(v=>Int(v)!=0)||Flag(fields[10])||Int(fields[11])!=0)throw Bad();
                var expected=new[]{Number(fields[0]),Number(fields[1]),Number(fields[2]),Unit(Number(fields[4])),Unit(Number(fields[5]))};
                if(item.ExtraValues==null||!item.ExtraValues.SequenceEqual(expected))throw Bad();
            }
            if(model.TryGetValue(2,out string mug))
            {
                if(!IsVanillaBottle(item)||Liquid(item)!=16)throw Bad();
                float[] expected=Parts(mug,5).Select(Number).ToArray();
                Unit(expected[3]);Unit(expected[4]);
                if(item.ExtraValues==null||!item.ExtraValues.SequenceEqual(expected))throw Bad();
            }
        }
        private static void AddNativeComponents(WorldDatabase db,Dictionary<string,string> native,Dictionary<uint,Dictionary<int,string>> rows)
        {
            // Better Stoves alone also uses soup mug 16. The Vittles native namespace
            // identifies which serializer owns that item; a vanilla/Better-Stoves-only save does not elect VIT1.
            if(native==null||!native.Keys.Any(Keys.Contains))return;
            foreach(var item in db.Items.Values)
            {
                if(item==null||item.Placement==ItemPlacementKind.Tombstone)continue;
                int bit=-1;string record=null;
                if(IsBowl(item))
                {
                    int liquid=Liquid(item);
                    if(liquid==18)
                    {
                        var e=Parts(Extras(item),5);
                        record=string.Join(",",e.Take(3))+",0,"+e[3]+","+e[4]+",0,0,0,0,0,0";bit=1;
                    }
                    else if(liquid!=17){record="0,0,0,0,0,0,0,0,0,0,0,0";bit=1;}
                    // The initial vanilla packed fields are retained by the base importer; no reconstruction
                    // from modData can resolve the regular Slices ids. A later captured packed state refuses writeback.
                }
                else if(IsVanillaBottle(item)&&Liquid(item)==16){bit=2;record=Extras(item);}
                if(bit<0)continue;
                if(!rows.TryGetValue(item.ItemId,out var model))rows.Add(item.ItemId,model=new Dictionary<int,string>());
                model.Add(bit,record);VerifyComponent(item,model);
            }
        }

        // Seed all representable native rows into the actual persistent scoped endpoint,
        // before publication. No consent or client-local scene can replace this state later.
        internal static void Seed(WorldDatabase db,Dictionary<string,string> native,Dictionary<uint,int> sourceIds)
        {
            var rows=ParseNative(native);
            AddNativeComponents(db,native,rows);
            if(rows.Count==0)return;
            if(!db.IsDurableCommandWorld||Marked(db))throw Bad();
            var packed=new Dictionary<uint,byte[]>();
            foreach(var pair in rows)
            {
                if(!Live(db,pair.Key,out var item)||item.ItemId!=pair.Key||
                    !sourceIds.TryGetValue(pair.Key,out int prefab)||prefab!=item.PrefabIndex)throw Bad();
                var body=GalleyScopedItem.Pack(item.PrefabIndex,Water(item),0,Encode(pair.Value));
                using var s=new MemoryStream();
                using(var w=new BinaryWriter(s, System.Text.Encoding.UTF8,true))
                {w.Write((byte)1);w.Write(db.GameDay*24d+db.TimeOfDay);w.Write(body);}
                packed.Add(pair.Key,s.ToArray());
            }
            var store=new ModStateStore(db);
            foreach(var pair in packed)
                if(!store.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,pair.Key,"",pair.Value,
                    ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out _))throw Bad();
            // The initializer validates required-feature compatibility. The same sidecar
            // marker keeps all pre-VIT1 readers out before replay.
            db.InitializeDurableCommandWorld(db.RequiredDurableFeatures|DurableWorldFeatures.VittlesScopedItemsV1);
            store.SaveToSidecar(db);
        }

        // A confirmed ordinary serving with no model bytes, nutrients, grog or bonus needs
        // no proportional recipe correction. Only the canonical native quantity matters.
        // Never reconstruct a recipe, accept a refill, or treat a stale cut as native genesis.
        private static bool PlainWaterDrain(ItemRecord item,float previous,byte[] payload,GalleyPotProfile? serving) =>
            payload==null && NativeSoupSlice.IsPot(item.PrefabIndex) && serving.HasValue &&
            serving.Value.SameServing(new GalleyPotProfile(1,0,0,0,0,0)) &&
            previous<=NativeWaterWal.Capacity(item.PrefabIndex) && item.Health>=0 && item.Health<previous &&
            item.Amount==0 && item.ExtraValues?.Length==5 && item.ExtraValues.All(v=>v==0);

        private static Dictionary<uint,Dictionary<int,string>> Rows(WorldDatabase db,bool nativeProjection=true,
            bool allowPlainWaterDrain=true,HashSet<uint> drainedPlainWater=null)
        {
            bool marked=Marked(db);
            var store=ModStateStore.ReadForNativeProjection(db,marked?GalleyScopedItem.ModId:0u,out bool pruned);
            var keys=store.EnumerateKeys(GalleyScopedItem.ModId,ModStateScope.Item).Where(k=>k.Persistent).ToArray();
            if(keys.Length==0&&!marked)return null;
            if(!marked || (keys.Length==0&&!pruned))throw Bad();
            // A proven empty namespace is still authoritative. Continue through imported-row and
            // late-overlay checks and clear consumed rows from native modData; null means unmanaged.
            var result=new Dictionary<uint,Dictionary<int,string>>();
            foreach(var k in keys)
            {
                if(!Live(db,k.EntityUInt,out var item))continue; // tombstone or a row left in the original guest world
                if(k.KeyId!=GalleyScopedItem.Key||k.EntityUInt>int.MaxValue||
                    !store.TryGetItem(k.EntityUInt,GalleyScopedItem.ModId,k.KeyId,out var value,out _)||
                    value.Length<22||value[0]!=1)throw Bad();
                double stamp=BitConverter.ToDouble(value,1);if(double.IsNaN(stamp)||double.IsInfinity(stamp))throw Bad();
                var payload=GalleyScopedItem.Unpack(value.Skip(9).ToArray(),item.PrefabIndex,out float water,out _,out var serving);
                // Between authoritative intake and the next item snapshot, an older recipe
                // may have its previous amounts. Only an exact pure-water proof has nothing to adjust.
                if(water!=Water(item))
                {
                    if(!allowPlainWaterDrain||!PlainWaterDrain(item,water,payload,serving))throw Bad();
                    drainedPlainWater?.Add(item.ItemId);
                }
                var model=Decode(payload,nativeProjection);VerifyComponent(item,model,nativeProjection);result.Add(k.EntityUInt,model);
            }
            // Imported native rows that never acquired an authoritative scoped record
            // are not safe to replace. Preserve their original Solo slot instead.
            var original=VanillaExportState.ReadModData(db);
            if(pruned && original==null && db.Sidecars.ContainsKey(VanillaExportState.ModDataKey))throw Bad();
            var imported=ParseNative(original);
            foreach(var row in imported)
                if(Live(db,row.Key,out _)&&!result.ContainsKey(row.Key))throw Bad();
            return result;
        }
        internal static void RequireExportable(WorldDatabase db)=>Rows(db);
        // Only a scoped cut that preserves its exact rows for retained guests may use
        // transport-only evidence. Raw native genesis, whole-world export and late native
        // overlays always retain the strict inverse native representation gate.
        internal static void RequireScopedCut(WorldDatabase db)=>Rows(db,nativeProjection:false);

        // Independent feature proof for the genesis verifier. The caller must also
        // validate every other durable bit (including a Player Home deed proof).
        internal static bool ValidGenesis(WorldDatabase db)
        {
            try
            {
                var rows=Rows(db,allowPlainWaterDrain:false);
                return rows==null || rows.Count!=0;
            }
            catch(InvalidDataException){return false;}
        }

        internal static bool ValidSoloFeatures(WorldDatabase db,DurableWorldFeatures baseline) =>
            (db.RequiredDurableFeatures&~DurableWorldFeatures.VittlesScopedItemsV1)==baseline && ValidGenesis(db);

        internal static HashSet<uint> Project(WorldDatabase db,Dictionary<string,string> native,Dictionary<uint,int> retained)
        {
            var drainedPlainWater=new HashSet<uint>();
            var rows=Rows(db,drainedPlainWater:drainedPlainWater);
            if(rows==null)return new HashSet<uint>();
            // The late native overlay may contain rows that the original import did not.
            // Never silently remove a retained, unbound record or an unsupported new store.
            var liveNative=ParseNative(native);
            foreach(var row in liveNative)
                if(retained.ContainsKey(row.Key)&&(!rows.ContainsKey(row.Key)||drainedPlainWater.Contains(row.Key)))throw Bad(); // conflicting late recipe
            // Validate all retained IDs before touching any native modData.
            foreach(var row in rows)
                if(!retained.TryGetValue(row.Key,out int prefab)||prefab!=db.Items[row.Key].PrefabIndex)throw Bad();
            var staged=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var f in Formats)
                staged.Add(f.Key,string.Join(f.Row.ToString(),rows.OrderBy(r=>r.Key).Where(r=>r.Value.ContainsKey(f.Bit))
                    .Select(r=>r.Key.ToString(Inv)+(f.Separator=='\0'?"":f.Separator+r.Value[f.Bit]))));
            foreach(var entry in native.Keys.Where(KnownKey).ToArray())native.Remove(entry);
            foreach(var row in staged)native[row.Key]=row.Value;
            drainedPlainWater.UnionWith(rows.Where(row=>row.Value.ContainsKey(1)||row.Value.ContainsKey(2)).Select(row=>row.Key));
            return drainedPlainWater;
        }

        internal static void VerifyProjectedComponent(WorldDatabase db,uint id,int prefab,float health,float amount,float[] extras)
        {
            if(!Live(db,id,out var item)||item.PrefabIndex!=prefab||item.Health!=health||item.Amount!=amount||
                item.ExtraValues==null||!item.ExtraValues.SequenceEqual(extras))throw Bad();
        }

        internal static void PreserveCarryoverMarker(WorldDatabase fresh,WorldDatabase old,IReadOnlyDictionary<uint,uint> carriedIds)
        {
            if(!Marked(old))return;
            var source=new ModStateStore(old);
            var state=new ModStateStore(fresh);
            // Other cosmetic mod data can be reported as left behind if the merged sidecar
            // exceeds capacity or fails decoding. VIT1 is different: its item details are
            // required durable state. The fresh candidate must prove each carried live
            // item's precise remap, unchanged payload and revision before publishing.
            foreach(var key in source.EnumerateKeys(GalleyScopedItem.ModId,ModStateScope.Item))
            {
                if(!key.Persistent || !carriedIds.TryGetValue(key.EntityUInt,out uint mapped))continue;
                if(!Live(old,key.EntityUInt,out var from)||from.ItemId!=key.EntityUInt||
                    !Live(fresh,mapped,out var to)||to.ItemId!=mapped||to.PrefabIndex!=from.PrefabIndex||
                    !source.TryGetItem(key.EntityUInt,GalleyScopedItem.ModId,key.KeyId,out var expected,out uint oldRevision)||
                    !state.TryGetItem(mapped,GalleyScopedItem.ModId,key.KeyId,out var actual,out uint newRevision)||
                    oldRevision!=newRevision||!expected.SequenceEqual(actual))
                    throw new InvalidDataException("A Vittles recipe of the guests could not be preserved. Keep the previous hosted world or transfer a full WorldPack.");
            }
            if(state.EnumerateKeys(GalleyScopedItem.ModId,ModStateScope.Item).Any(k=>k.Persistent)&&!Marked(fresh))
                fresh.InitializeDurableCommandWorld(fresh.RequiredDurableFeatures|DurableWorldFeatures.VittlesScopedItemsV1);
        }
    }
}
