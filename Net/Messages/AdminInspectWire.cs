using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    internal enum InspectFrame : byte { None, Real, VesselBody }
    internal enum InspectAgeBasis : byte { Unknown, Receipt, SourceEstimate, Metadata }
    internal sealed class AdminInspectSnapshot
    {
        internal AdminTargetRef Target;
        internal AdminObservationSource Source;
        internal InspectFrame Frame;
        internal long AgeMs = -1; // unknown, not zero
        internal InspectAgeBasis AgeBasis;
        internal int LinkSamples;
        internal float JitterMs=-1;
        internal uint Producer;
        internal string Name="", Provider="";
        internal uint[] Members=Array.Empty<uint>();
        internal int ConfiguredTps;
        internal float X,Y,Z;
        internal Guid Owner, Holder;
        internal uint Parent, Writer;
        internal bool Handover;
        internal byte Placement;
        internal int MemberCount, SimulatedCount, PrewarmCount, HorizonCount;
        internal int PingMs = -1;
        internal long LogicStampMs;
    }

    // One bounded current view. It contains neither history nor an authorization to mutate.
    internal static class AdminInspectWire
    {
        private const byte Version = 1;
        private static readonly UTF8Encoding Text=new UTF8Encoding(false,true);
        internal const int MaxBytes = 512;

        internal static bool SameTarget(AdminTargetRef a, AdminTargetRef b) =>
            a.IsValid && b.IsValid && a.WorldId == b.WorldId && a.WorldEpoch == b.WorldEpoch &&
            a.Kind == b.Kind && a.Id == b.Id && a.NumericId == b.NumericId &&
            (a.Kind != AdminTargetKind.Item || a.PrefabIndex == b.PrefabIndex &&
                (a.LifecycleRevision == 0 || a.LifecycleRevision == b.LifecycleRevision)) &&
            (a.Kind != AdminTargetKind.Vessel || a.BoatIndex == b.BoatIndex && a.Generation == b.Generation) &&
            (a.Kind != AdminTargetKind.Bubble || a.BubbleId == b.BubbleId && a.BubbleEpoch == b.BubbleEpoch);

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool Valid(AdminInspectSnapshot s) =>
            s != null && s.Target.IsValid && s.Source >= AdminObservationSource.LocalLive &&
            s.Source <= AdminObservationSource.LastKnown && s.Frame <= InspectFrame.VesselBody &&
            s.AgeBasis<=InspectAgeBasis.Metadata && (s.AgeBasis==InspectAgeBasis.Unknown?s.AgeMs==-1:s.AgeMs>=0) &&
            s.LinkSamples>=0 && s.LinkSamples<=32 && Finite(s.JitterMs) && s.JitterMs>=-1 && s.LogicStampMs >= 0 && Finite(s.X) && Finite(s.Y) && Finite(s.Z) &&
            (s.Frame != InspectFrame.VesselBody || s.Target.VesselId != Guid.Empty && s.Target.Generation != 0) &&
            s.MemberCount >= 0 && s.SimulatedCount >= 0 && s.PrewarmCount >= 0 && s.HorizonCount >= 0 &&
            s.PingMs >= -1 && s.Placement <= 6 && s.Members!=null && s.Members.Length<=16 &&
            s.Members.Length<=s.MemberCount && s.Name==AdminObservationWire.BoundName(s.Name) &&
            s.Provider==AdminObservationWire.BoundName(s.Provider) && s.ConfiguredTps>=1&&s.ConfiguredTps<=60;

        internal static byte[] Encode(AdminInspectSnapshot s)
        {
            if (!Valid(s)) throw new ArgumentException("Invalid inspect snapshot.");
            byte[] target = s.Target.Encode();
            using (var stream = new MemoryStream(MaxBytes))
            using (var w = new BinaryWriter(stream))
            {
                w.Write(Version); w.Write((ushort)target.Length); w.Write(target);
                w.Write((byte)s.Source); w.Write((byte)s.Frame); w.Write(s.AgeMs);
                w.Write(s.X); w.Write(s.Y); w.Write(s.Z);
                w.Write(s.Owner.ToByteArray()); w.Write(s.Holder.ToByteArray());
                w.Write(s.Parent); w.Write(s.Writer); w.Write((byte)(s.Handover ? 1 : 0));
                w.Write(s.Placement); w.Write(s.MemberCount); w.Write(s.SimulatedCount);
                w.Write(s.PrewarmCount); w.Write(s.HorizonCount); w.Write(s.PingMs); w.Write(s.LogicStampMs);
                w.Write((byte)s.AgeBasis); w.Write(s.Producer); w.Write(s.LinkSamples); w.Write(s.JitterMs);
                WriteText(w,s.Name); WriteText(w,s.Provider); w.Write((byte)s.Members.Length);
                foreach(uint id in s.Members) w.Write(id); w.Write(s.ConfiguredTps);
                if(stream.Length>MaxBytes)throw new ArgumentException("Inspect snapshot too large."); return stream.ToArray();
            }
        }

        private static void WriteText(BinaryWriter writer,string value)
        {
            byte[] data=Text.GetBytes(value);
            if(data.Length>AdminObservationWire.MaxNameBytes)throw new ArgumentException("Inspect text too long.");
            writer.Write((byte)data.Length);writer.Write(data);
        }

        private static string ReadText(BinaryReader reader)
        {
            int length=reader.ReadByte();
            if(length>AdminObservationWire.MaxNameBytes||length>reader.BaseStream.Length-reader.BaseStream.Position)
                throw new IOException("Invalid inspect text.");
            return Text.GetString(reader.ReadBytes(length));
        }

        internal static bool TryRead(byte[] data,out AdminInspectSnapshot result)
        {
            result=null;
            if(data == null || data.Length > MaxBytes || data.Length < 3) return false;
            try
            {
                using(var stream=new MemoryStream(data,false))
                using(var r=new BinaryReader(stream))
                {
                    if(r.ReadByte()!=Version) return false;
                    int n=r.ReadUInt16();
                    if(n>MaxBytes-3 || n>stream.Length-stream.Position ||
                        !AdminTargetRef.TryRead(r.ReadBytes(n),out var t)) return false;
                    var s=new AdminInspectSnapshot { Target=t, Source=(AdminObservationSource)r.ReadByte(),
                        Frame=(InspectFrame)r.ReadByte(), AgeMs=r.ReadInt64(), X=r.ReadSingle(), Y=r.ReadSingle(),Z=r.ReadSingle(),
                        Owner=new Guid(r.ReadBytes(16)), Holder=new Guid(r.ReadBytes(16)),
                        Parent=r.ReadUInt32(),Writer=r.ReadUInt32() };
                    byte handover=r.ReadByte(); if(handover>1) return false;
                    s.Handover=handover==1; s.Placement=r.ReadByte(); s.MemberCount=r.ReadInt32();
                    s.SimulatedCount=r.ReadInt32(); s.PrewarmCount=r.ReadInt32(); s.HorizonCount=r.ReadInt32();
                    s.PingMs=r.ReadInt32(); s.LogicStampMs=r.ReadInt64();
                    s.AgeBasis=(InspectAgeBasis)r.ReadByte(); s.Producer=r.ReadUInt32(); s.LinkSamples=r.ReadInt32(); s.JitterMs=r.ReadSingle();
                    s.Name=ReadText(r); s.Provider=ReadText(r); int members=r.ReadByte(); if(members>16)return false;
                    s.Members=new uint[members]; for(int i=0;i<members;i++){s.Members[i]=r.ReadUInt32();if(s.Members[i]<=1)return false;}
                    s.ConfiguredTps=r.ReadInt32();
                    if(stream.Position!=stream.Length||!Valid(s)) return false;
                    result=s; return true;
                }
            }
            catch(Exception e) when(e is IOException || e is ArgumentException) { return false; }
        }
    }
}
