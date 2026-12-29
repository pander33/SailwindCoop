using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    // Private per-captain profile, independent of who leads the spatial bubble. No Unity types in stored data.
    internal static partial class VirtualCrewPayrollWire
    {
        internal const string GuidName="com.pander33.sailwind.virtualcrew.payroll", Vendor="com.zorkinian.virtualcrew", Version="0.4.3";
        internal const ushort Schema=1, Ingress=0xfc60, Egress=0xfc61;
        internal const uint Flag=0x100000;
        internal static readonly uint Mod=ModIdHasher.ComputeModId(GuidName);
        internal const int MaxBody=512*1024, PartBytes=12*1024;
        internal static bool HasVendor(ModCapabilityEntry[] caps)=>caps!=null&&Array.Exists(caps,c=>c!=null&&string.Equals(c.Guid,Vendor,StringComparison.OrdinalIgnoreCase));
        internal static bool Matches(ModRegistrationRecord row, ModCapabilityEntry[] caps)=>row!=null&&row.ModId==Mod&&row.ModGuid==GuidName&&row.ModVersion==Version&&row.SchemaVersion==Schema&&
            row.Requirement==ModRequirementPolicy.ClientOptional&&(row.Flags&Flag)!=0&&caps!=null&&Array.Exists(caps,c=>c!=null&&c.Guid==Vendor&&c.Version==Version);
        internal static bool Negotiated(NegotiatedModApiEntry[] rows)=>rows!=null&&Array.Exists(rows,r=>r!=null&&r.ModId==Mod&&(r.NegotiatedFlags&Flag)!=0);
        internal sealed class Page
        {
            internal Guid Exchange;
            internal ulong Epoch;
            internal int Total, Offset;
            internal byte[] Data;
        }
        internal sealed class AssemblyBuffer
        {
            private Guid exchange;
            private ulong epoch;
            private int used;
            private byte[] bytes;
            internal bool Receive(Page p,out byte[] whole)
            {
                whole=null;
                if(p.Offset==0) { exchange=p.Exchange; epoch=p.Epoch; bytes=new byte[p.Total]; used=0; }
                if(bytes==null||p.Exchange!=exchange||p.Epoch!=epoch||p.Total!=bytes.Length||used!=p.Offset)return false;
                Buffer.BlockCopy(p.Data,0,bytes,used,p.Data.Length);used+=p.Data.Length;
                if(used==bytes.Length){whole=bytes;bytes=null;}
                return true;
            }
        }
        // One contiguous reliable ordered series; no open-ended buffering of fragments or request IDs.
        internal static IEnumerable<byte[]> Pages(ulong epoch,Guid exchange,byte[] body)
        {
            if(epoch==0||exchange==Guid.Empty||body==null||body.Length==0||body.Length>MaxBody)throw Bad();
            for(int n=0;n<body.Length;n+=PartBytes){int i=n,len=Math.Min(PartBytes,body.Length-n);
                yield return Write(w=>{w.Write((byte)1);w.Write(epoch);w.Write(exchange.ToByteArray());w.Write(body.Length);w.Write(i);w.Write(body,i,len);});}
        }
        internal static bool ReadPage(byte[] packet,out Page page)
        {
            page=null;
            if(packet==null||packet.Length<=33||packet.Length>33+PartBytes)return false;
            try {page=Read(packet,r=>{if(r.ReadByte()!=1)throw Bad();var p=new Page { Epoch=r.ReadUInt64(),Exchange=new Guid(Exact(r,16)),Total=r.ReadInt32(),Offset=r.ReadInt32() };
                if(p.Epoch==0||p.Exchange==Guid.Empty||p.Total<=0||p.Total>MaxBody||p.Offset<0||p.Offset>=p.Total||p.Offset%PartBytes!=0)throw Bad();
                p.Data=Exact(r,Math.Min(PartBytes,p.Total-p.Offset));return p;});return true;}catch(InvalidDataException){return false;}catch(EndOfStreamException){return false;}
        }
        internal enum Action : byte { Query=0, Replace=1, Current=2, Conflict=3, RetryPayday=4, RetryUpgrade=5 }
        internal sealed class Data
        {
            internal Action Kind;
            internal uint Revision;
            internal Guid LastRosterRequest;
            internal int PaidDay=-1, LastShareDay=-1, UnpaidDays;
            internal int[] Salaries=new int[4];
            internal byte[] Roster=Array.Empty<byte>();
        }
        // Roster is a list of native crewman JSON entries with stable IDs, followed by a single native
        // JSON object for vessel postings, profit/share records and related persistent roster state.
        internal static byte[] PackRoster(IList<KeyValuePair<string,string>> members,string extra)
        {
            return EncodeImage(new Image{Members=new List<KeyValuePair<string,string>>(members),Extra=extra});
        }
        internal static int UnpackRoster(byte[] bytes,List<KeyValuePair<string,string>> output,out string extra)
        {
            var img=DecodeImage(bytes);output?.AddRange(img.Members);extra=img.Extra;return img.Members.Count;
        }
        internal static byte[] Encode(Data d)=>Write(w=>{w.Write((byte)d.Kind);w.Write(d.Revision);
            if(d.Kind==Action.Query)return;
            if(d.Kind!=Action.Replace){w.Write(d.LastRosterRequest.ToByteArray());w.Write(d.LastShareDay);w.Write(d.PaidDay);w.Write(d.UnpaidDays);foreach(var x in d.Salaries)w.Write(x);}
            w.Write(d.Roster.Length);w.Write(d.Roster);});
        internal static Data Decode(byte[] body)=>Read(body,r=>{var d=new Data{Kind=(Action)r.ReadByte(),Revision=r.ReadUInt32()};if((byte)d.Kind>5)throw Bad();
            if(d.Kind==Action.Query)return d;
            if(d.Kind!=Action.Replace){d.LastRosterRequest=new Guid(Exact(r,16));d.LastShareDay=r.ReadInt32();d.PaidDay=r.ReadInt32();d.UnpaidDays=r.ReadInt32();for(int i=0;i<4;i++){d.Salaries[i]=r.ReadInt32();if(d.Salaries[i]<0)throw Bad();}
                if(d.PaidDay< -1||d.LastShareDay< -1||d.UnpaidDays<0)throw Bad();}
            int n=r.ReadInt32();if(n<0||n>MaxBody-64||d.Kind==Action.Replace&&n==0)throw Bad();d.Roster=Exact(r,n);
            if(n!=0)UnpackRoster(d.Roster,null,out _);return d;});
        internal static byte[] Write(System.Action<BinaryWriter> write){using(var s=new MemoryStream()){using(var w=new BinaryWriter(s,Encoding.UTF8,true))write(w);if(s.Length>MaxBody+256)throw Bad();return s.ToArray();}}
        internal static T Read<T>(byte[] bytes,Func<BinaryReader,T> read){if(bytes==null||bytes.Length>MaxBody+256)throw Bad();using(var s=new MemoryStream(bytes,false))using(var r=new BinaryReader(s)){T result=read(r);if(s.Position!=s.Length)throw Bad();return result;}}
        internal static byte[] Exact(BinaryReader r,int length){if(length<0||length>r.BaseStream.Length-r.BaseStream.Position)throw Bad();return r.ReadBytes(length);}
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
        private static void Text(BinaryWriter w,string s){if(s==null)throw Bad();byte[] b=Utf8.GetBytes(s);if(b.Length>MaxBody)throw Bad();w.Write(b.Length);w.Write(b);}
        private static string Text(BinaryReader r){try{return Utf8.GetString(Exact(r,r.ReadInt32()));}catch(DecoderFallbackException){throw Bad();}}
        internal static InvalidDataException Bad()=>new InvalidDataException("Invalid Virtual Crew payroll profile.");
    }
}
