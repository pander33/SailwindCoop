using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    internal enum AdminObservationKind : byte { Player = 1, Vessel = 2, Bubble = 3 }
    internal enum AdminObservationSource : byte { LocalLive = 1, RemoteLive = 2, Horizon = 3, Prewarm = 4, LastKnown = 5 }

    internal sealed class AdminObservationQuery { internal AdminObservationKind Kind; internal ushort Page; }
    internal sealed class AdminObservationEntry
    {
        internal AdminObservationKind Kind;
        internal AdminObservationSource Source;
        internal Guid Id;
        internal uint NetId, Generation, BubbleId, Epoch;
        internal ushort BoatIndex, Count;
        internal string Name = "";
        internal float X,Y,Z;
    }
    internal sealed class AdminObservationMap
    {
        internal long StampMs;
        internal bool More;
        internal AdminObservationEntry[] Entries = Array.Empty<AdminObservationEntry>();
    }

    /// <summary>Bounded read-only view data: no private profile, inventory, endpoints, chat or commands.</summary>
    internal static class AdminObservationWire
    {
        internal const int MaxEntries = 24, MaxPage = 4096, MaxNameBytes = 96, MaxBytes = 4096;
        private const byte Version = 1;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static bool ValidKind(AdminObservationKind kind) => kind >= AdminObservationKind.Player && kind <= AdminObservationKind.Bubble;
        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool ValidIdentity(AdminObservationEntry e) => e != null && ValidKind(e.Kind) &&
            (e.Kind == AdminObservationKind.Player ? e.Id != Guid.Empty && e.NetId > 1 :
            e.Kind == AdminObservationKind.Vessel ? e.Id != Guid.Empty && e.Generation != 0 && e.BoatIndex != 0 && e.BoatIndex != ushort.MaxValue : e.BubbleId != 0 && e.Epoch != 0);
        private static bool Valid(AdminObservationEntry e) => ValidIdentity(e) && e.Source >= AdminObservationSource.LocalLive && e.Source <= AdminObservationSource.LastKnown &&
            Finite(e.X) && Finite(e.Y) && Finite(e.Z) && Utf8.GetByteCount(e.Name ?? "") <= MaxNameBytes && string.Equals(BoundName(e.Name),e.Name??"",StringComparison.Ordinal);

        internal static string BoundName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            // Avoid slicing a surrogate pair, normalize unpaired surrogates, and remove controls (including newlines).
            var clean = new StringBuilder(Math.Min(name.Length, MaxNameBytes));
            int bytes = 0;
            for (int i = 0; i < Math.Min(name.Length,256) && bytes < MaxNameBytes; i++)
            {
                char c = name[i];
                if (char.IsControl(c)) continue;
                string segment;
                if (char.IsHighSurrogate(c) && i+1 < name.Length && char.IsLowSurrogate(name[i+1])) segment = name.Substring(i++,2);
                else if (char.IsSurrogate(c)) segment = "?";
                else segment = c.ToString();
                int next = Utf8.GetByteCount(segment); if (bytes+next > MaxNameBytes) break;
                clean.Append(segment); bytes+=next;
            }
            return clean.ToString();
        }
        internal static byte[] EncodeQuery(AdminObservationQuery query)
        {
            if (query == null || !ValidKind(query.Kind) || query.Page > MaxPage) throw new ArgumentException("Invalid observe page");
            return new[] { Version, (byte)query.Kind, (byte)(query.Page & 255), (byte)(query.Page >> 8) };
        }
        internal static bool TryReadQuery(byte[] b, out AdminObservationQuery query)
        {
            query = null; if (b == null || b.Length != 4 || b[0]!=Version || !ValidKind((AdminObservationKind)b[1])) return false;
            ushort page = (ushort)(b[2] | b[3]<<8); if (page>MaxPage) return false;
            query = new AdminObservationQuery { Kind=(AdminObservationKind)b[1], Page=page }; return true;
        }
        // Identity-only inspection; no coordinates from client are used as evidence.
        internal static byte[] EncodeTarget(AdminObservationEntry target)
        {
            if (!ValidIdentity(target)) throw new ArgumentException("Invalid observe target");
            using(var stream=new MemoryStream()) using(var w=new BinaryWriter(stream))
            { w.Write(Version); WriteIdentity(w,target); return stream.ToArray(); }
        }
        internal static bool TryReadTarget(byte[] data,out AdminObservationEntry target)
        {
            target=null; if(data==null || data.Length!=36) return false;
            try { using(var stream=new MemoryStream(data,false)) using(var r=new BinaryReader(stream)) {
                if(r.ReadByte()!=Version) return false; var e=ReadIdentity(r);
                if(stream.Position!=stream.Length||!ValidIdentity(e))return false; target=e; return true;
            }} catch(Exception e) when (e is IOException || e is ArgumentException) { return false; }
        }
        private static void WriteIdentity(BinaryWriter w,AdminObservationEntry e)
        { w.Write((byte)e.Kind); w.Write(e.Id.ToByteArray()); w.Write(e.NetId); w.Write(e.BoatIndex); w.Write(e.Generation); w.Write(e.BubbleId); w.Write(e.Epoch); }
        private static AdminObservationEntry ReadIdentity(BinaryReader r) => new AdminObservationEntry {
            Kind=(AdminObservationKind)r.ReadByte(), Id=new Guid(r.ReadBytes(16)), NetId=r.ReadUInt32(), BoatIndex=r.ReadUInt16(), Generation=r.ReadUInt32(), BubbleId=r.ReadUInt32(), Epoch=r.ReadUInt32() };
        internal static byte[] EncodeMap(AdminObservationMap map)
        {
            if(map==null || map.StampMs<0 || map.Entries==null || map.Entries.Length>MaxEntries)throw new ArgumentException("Invalid observe map");
            using(var stream=new MemoryStream()) using(var writer=new BinaryWriter(stream)) {
                writer.Write(Version); writer.Write(map.StampMs); writer.Write((byte)(map.More?1:0)); writer.Write((byte)map.Entries.Length);
                foreach(var e in map.Entries){
                    if(!Valid(e))throw new ArgumentException("Invalid observe entry");
                    WriteIdentity(writer,e); writer.Write((byte)e.Source); writer.Write(e.Count); writer.Write(e.X); writer.Write(e.Y); writer.Write(e.Z);
                    byte[] name=Utf8.GetBytes(e.Name??""); writer.Write((byte)name.Length); writer.Write(name);
                }
                if(stream.Length>MaxBytes)throw new ArgumentException("Observe map too large"); return stream.ToArray();
            }
        }
        internal static bool TryReadMap(byte[] b,out AdminObservationMap map)
        {
            map=null; if(b==null || b.Length<11 || b.Length>MaxBytes)return false;
            try{using(var stream=new MemoryStream(b,false))using(var reader=new BinaryReader(stream)){
                if(reader.ReadByte()!=Version)return false; long stamp=reader.ReadInt64(); byte more=reader.ReadByte(), count=reader.ReadByte();
                if(stamp<0 || more>1 || count>MaxEntries)return false;
                var entries=new AdminObservationEntry[count];
                for(int i=0;i<count;i++){
                    var e=ReadIdentity(reader); e.Source=(AdminObservationSource)reader.ReadByte(); e.Count=reader.ReadUInt16(); e.X=reader.ReadSingle(); e.Y=reader.ReadSingle(); e.Z=reader.ReadSingle();
                    int length=reader.ReadByte(); if(length>MaxNameBytes || length>stream.Length-stream.Position)return false;
                    e.Name=Utf8.GetString(reader.ReadBytes(length)); if(!Valid(e))return false; entries[i]=e;
                }
                if(stream.Position!=stream.Length)return false; map=new AdminObservationMap{StampMs=stamp,More=more!=0,Entries=entries};return true;
            }}catch(Exception e) when(e is IOException||e is ArgumentException){return false;}
        }
    }
}
