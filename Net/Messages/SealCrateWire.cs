using System;
using System.IO;
using System.Collections.Generic;

namespace SailwindCoop.Net
{
    // Negotiated Better Fishing application protocol, not a new game MsgType.
    internal static class SealCrateWire
    {
        internal static readonly bool NativeProjectionQualified = true; // Enabled for live acceptance; Unity parity not yet verified.
        internal const string ModGuid = "com.pander33.sailwind.betterfishing.sealcrate";
        internal const ushort Schema = 1, RequestId = 0xFB18, ResponseId = 0xFB19;
        internal const uint Flag = 0x2000u;
        internal static readonly uint ModId = ModIdHasher.ComputeModId(ModGuid);
        internal const int HammerPrefab=159, NailsPrefab=802, EmptyCratePrefab=800, MaxFish=20;
        internal static bool IsCompatible(ModRegistrationRecord row) => row!=null && row.ModId==ModId && row.ModGuid==ModGuid &&
            row.SchemaVersion==Schema && row.ModVersion=="1.7.2" && row.Requirement==ModRequirementPolicy.ClientOptional &&
            (row.Flags&Flag)!=0 && row.PrefabFingerprint==0x21D1A590u;
        internal static bool TryRecipe(int fish,out int crate,out int count)
        {
            switch(fish)
            {
                case 32: crate=9;count=16;return true;
                case 46: crate=6;count=16;return true;
                case 33: crate=1;count=12;return true;
                case 34: crate=19;count=9;return true;
                case 36: crate=18;count=16;return true;
                case 37: crate=14;count=16;return true;
                default: crate=count=0;return false;
            }
        }
        internal static bool BlockNativeDuringTransition(bool qualified,bool adapterOwns,bool borrowedScene)=>qualified&&adapterOwns&&borrowedScene;
        internal static bool UseAtomicSealing(bool qualified,bool negotiated)=>qualified&&negotiated;
        // A speculative local pose may advance the native item revision while the server is committing
        // this debit. Stock nails only decrease in a promoted world; never let a late debit restore units.
        internal static bool TryProjectNewerNailDebit(int prefab,bool retired,uint revision,uint appliedRevision,float current,float canonical,out float amount)
        {
            amount=current;
            if(prefab!=NailsPrefab||retired||revision==0||revision<appliedRevision||float.IsNaN(canonical)||float.IsInfinity(canonical)||canonical<0f)return false;
            amount=float.IsNaN(current)||float.IsInfinity(current)?canonical:Math.Min(current,canonical);
            return true;
        }
        internal static bool ValidId(uint id) => id>0 && id<int.MaxValue;
        internal readonly struct Ref
        {
            internal readonly uint Id, Revision;
            internal Ref(uint id,uint revision) {Id=id;Revision=revision;}
            internal bool Valid=>ValidId(Id)&&Revision>0&&Revision<uint.MaxValue;
            internal void Write(BinaryWriter w){w.Write(Id);w.Write(Revision);}
            internal static Ref Read(BinaryReader r)=>new Ref(r.ReadUInt32(),r.ReadUInt32());
        }
        internal readonly struct Request
        {
            internal readonly Guid Id;
            internal readonly ulong Epoch;
            internal readonly uint Bubble,BubbleEpoch;
            internal readonly Ref Crate,Nails,Hammer;
            internal readonly Ref[] Fish;
            internal Request(Guid id,ulong epoch,Ref crate,Ref nails,Ref hammer,Ref[] fish,uint bubble=1,uint bubbleEpoch=1)
            {Id=id;Epoch=epoch;Crate=crate;Nails=nails;Hammer=hammer;Fish=fish;Bubble=bubble;BubbleEpoch=bubbleEpoch;}
            internal bool Valid
            {
                get
                {
                    if(Id==Guid.Empty||Epoch==0||Bubble==0||BubbleEpoch==0||!Crate.Valid||!Nails.Valid||!Hammer.Valid||Fish==null||Fish.Length==0||Fish.Length>MaxFish)return false;
                    var ids=new HashSet<uint>();if(!ids.Add(Crate.Id)||!ids.Add(Nails.Id)||!ids.Add(Hammer.Id))return false;
                    uint prev=0;foreach(var f in Fish){if(!f.Valid||f.Id<=prev||!ids.Add(f.Id))return false;prev=f.Id;}return true;
                }
            }
            internal byte[] Encode()
            {using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){w.Write(Id.ToByteArray());w.Write(Epoch);w.Write(Bubble);w.Write(BubbleEpoch);Crate.Write(w);Nails.Write(w);Hammer.Write(w);w.Write((byte)Fish.Length);foreach(var f in Fish)f.Write(w);return m.ToArray();}}
        }
        internal sealed class Reply
        {
            internal Guid Id;
            internal uint Output;
            internal bool Applied=>Output!=0;
            internal byte[] Encode(){using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){w.Write(Id.ToByteArray());w.Write(Output);return m.ToArray();}}
        }
        internal static bool TryRead(byte[] b,out Request q)
        {
            q=default;if(b==null||b.Length<57+8||b.Length>57+8*MaxFish||b[56]<1||b[56]>MaxFish||b.Length!=57+8*b[56])return false;
            using(var r=new BinaryReader(new MemoryStream(b,false)))
            {var id=new Guid(r.ReadBytes(16));var epoch=r.ReadUInt64();var bubble=r.ReadUInt32();var bubbleEpoch=r.ReadUInt32();var crate=Ref.Read(r);var nails=Ref.Read(r);var hammer=Ref.Read(r);var fish=new Ref[r.ReadByte()];for(int i=0;i<fish.Length;i++)fish[i]=Ref.Read(r);q=new Request(id,epoch,crate,nails,hammer,fish,bubble,bubbleEpoch);return q.Valid;}
        }
        internal static bool TryRead(byte[] b,out Reply reply)
        {
            reply=null;if(b?.Length!=20)return false;
            using(var r=new BinaryReader(new MemoryStream(b,false))){var a=new Reply{Id=new Guid(r.ReadBytes(16)),Output=r.ReadUInt32()};if(a.Id==Guid.Empty||a.Output!=0&&!ValidId(a.Output))return false;reply=a;return true;}
        }
    }
}
