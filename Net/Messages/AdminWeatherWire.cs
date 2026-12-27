using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Additive AWB actions; Protocol 152 and old Env/StormState packets remain unchanged.
    internal static class AdminWeatherWire
    {
        internal const string Read = "env.weather", VerifiedStorm = AdminWeatherScope.VerifiedStorm, WindSeed = AdminWeatherScope.WindSeed;
        internal const string Peer = "env.peer", Ack = "env.peer.ack";
        internal static readonly Guid Family = new Guid("1b143e6f-cb8f-4451-b295-f154e25ec201");
        internal const ushort DirectiveSubtype = 0x6ab0;
        internal const int TimeoutMs = 5000, FreshMs = AdminWeatherScope.FreshMs;
        internal const byte NotApplied = 0, Observed = 1, Uncertain = 2;
        internal const byte StormDirective = 0, WindDirective = 1;
        internal static bool TryWindPreset(byte[] b,out Vector3 wind)
        {
            wind=default;
            if(b?.Length!=1 || b[0]<1 || b[0]>2)return false;
            wind=new Vector3(b[0]==1?6f:12f,0f,0f);
            return true;
        }
        internal static bool IsWindPreset(Vector3 wind) => wind.y==0f && wind.z==0f && (wind.x==6f || wind.x==12f);
        internal static bool IsNativeAction(string action) => AdminWeatherScope.IsNativeAction(action);

        // Observation only: match StormStateMsg's existing wire layout without
        // allocating its position/active arrays or changing the gameplay decoder.
        // 1 count byte, count * (3 floats + one bool), 22-byte fixed tail.
        internal static bool TryReadStormObservation(ArraySegment<byte> body,out AdminStormObservation sample)
        {
            sample=default;
            if(body.Array==null || body.Count<23)return false;
            var r=new NetDataReader(body.Array,body.Offset,body.Offset+body.Count);
            byte count=r.GetByte();
            if(r.AvailableBytes!=count*13+22)return false;
            byte active=0;
            for(int i=0;i<count;i++)
            {
                if(!Reasonable(r.GetVector3()))return false;
                if(r.GetBool())active++;
            }
            float distance=r.GetFloat(),attraction=r.GetFloat();
            if(!Finite(distance)||!Finite(attraction))return false;
            r.GetUInt(); // attraction revision
            long tick=r.GetLong();
            r.GetUShort(); // BetterStorm enablement bits
            if(!r.EndOfData)return false;
            sample=new AdminStormObservation(count,active,distance,tick);
            return true;
        }

        // Freeze the displayed authority at Prepare. A newer server assignment
        // may not silently turn a click from the old UI into a new target.
        internal static byte[] Intent(AdminWeatherScope scope,byte preset=0)
        {
            using var m=new MemoryStream(13); using var w=new BinaryWriter(m);
            w.Write(scope.Bubble); w.Write(scope.Epoch); w.Write(scope.Leader);
            if(preset!=0)w.Write(preset);
            return m.ToArray();
        }
        internal static bool TryIntent(byte[] payload,bool wind,out AdminWeatherScope scope,out Vector3 target)
        {
            scope=default; target=default;
            if(payload?.Length!=(wind?13:12))return false;
            using var r=new BinaryReader(new MemoryStream(payload,false));
            scope=new AdminWeatherScope(r.ReadUInt32(),r.ReadUInt32(),r.ReadUInt32());
            return scope.Valid && (!wind || TryWindPreset(new[]{r.ReadByte()},out target));
        }

        internal static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        internal static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
        internal static bool Reasonable(Vector3 v) => Finite(v) && Math.Abs(v.x) <= 2000000f &&
            Math.Abs(v.y) <= 2000000f && Math.Abs(v.z) <= 2000000f;

        internal static WorldAdminEnvelopeMsg Hello() => Control(Peer, Array.Empty<byte>());
        internal static WorldAdminEnvelopeMsg Acknowledge(Guid nonce, byte result)
        {
            using var m = new MemoryStream(17); using var w = new BinaryWriter(m);
            w.Write(nonce.ToByteArray()); w.Write(result);
            return Control(Ack, m.ToArray());
        }
        private static WorldAdminEnvelopeMsg Control(string action, byte[] payload) => AdminWorkbenchWire.PackRequest(
            new AdminWorkbenchRequest { Phase=AdminWorkbenchPhase.Query, RequestId=Guid.NewGuid(),
                RunId=Family, ActionId=action, Payload=payload });
        internal static bool TryAck(byte[] b, out Guid nonce, out byte result)
        {
            nonce = Guid.Empty; result = NotApplied;
            if (b?.Length != 17) return false;
            using var r = new BinaryReader(new MemoryStream(b,false));
            nonce = new Guid(r.ReadBytes(16)); result = r.ReadByte();
            return nonce != Guid.Empty && result <= Uncertain;
        }

        internal static WorldAdminEnvelopeMsg Directive(Guid nonce,uint bubble,uint epoch,long deadline, Vector3 pos,byte kind=StormDirective)
        {
            using var m = new MemoryStream(45); using var w = new BinaryWriter(m);
            w.Write(nonce.ToByteArray()); w.Write(bubble); w.Write(epoch); w.Write(deadline);
            w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); w.Write(kind);
            return new WorldAdminEnvelopeMsg { SubType=DirectiveSubtype, Payload=m.ToArray() };
        }
        internal static bool TryDirective(byte[] b,out Guid nonce,out uint bubble,out uint epoch,out long deadline,out Vector3 pos) =>
            TryDirective(b,out nonce,out bubble,out epoch,out deadline,out pos,out _);
        internal static bool TryDirective(byte[] b,out Guid nonce,out uint bubble,out uint epoch,out long deadline,out Vector3 pos,out byte kind)
        {
            nonce=Guid.Empty; bubble=epoch=0; deadline=0; pos=default; kind=byte.MaxValue;
            if(b?.Length != 45) return false;
            using var r = new BinaryReader(new MemoryStream(b,false));
            nonce=new Guid(r.ReadBytes(16)); bubble=r.ReadUInt32(); epoch=r.ReadUInt32(); deadline=r.ReadInt64();
            pos=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            kind=r.ReadByte();
            return nonce!=Guid.Empty && bubble!=0 && epoch!=0 && deadline>0 &&
                (kind==StormDirective && Reasonable(pos) || kind==WindDirective && IsWindPreset(pos));
        }
        internal static bool CanApply(uint bubble,uint epoch,long deadline,uint currentBubble,uint currentEpoch,
            bool leader,bool clockReady,long serverNow) => leader && clockReady && bubble!=0 && epoch!=0 &&
            bubble==currentBubble && epoch==currentEpoch && serverNow>=0 && deadline>serverNow &&
            deadline-serverNow <= TimeoutMs + 1000;

        internal static byte[] Encode(AdminWeatherSnapshot s)
        {
            using var m = new MemoryStream(59); using var w = new BinaryWriter(m);
            w.Write((byte)1); w.Write(s.Bubble); w.Write(s.Epoch); w.Write(s.Leader);
            w.Write(s.EnvironmentAgeMs); w.Write(s.Wind.x); w.Write(s.Wind.y); w.Write(s.Wind.z);
            w.Write(s.HasWaves); w.Write(s.WavesMagnitude); w.Write(s.WavesInertia);
            w.Write(s.HasCrest); w.Write(s.CrestMultiplier);
            w.Write(s.StormAgeMs); w.Write(s.StormCount); w.Write(s.ActiveStorms); w.Write(s.StormDistance);
            w.Write(s.VerifiedStormAvailable);
            return m.ToArray();
        }
        internal static bool TryDecode(byte[] b,out AdminWeatherSnapshot s)
        {
            s=null;
            if(b?.Length!=54)return false;
            using var r=new BinaryReader(new MemoryStream(b,false));
            if(r.ReadByte()!=1)return false;
            var a=new AdminWeatherSnapshot { Bubble=r.ReadUInt32(), Epoch=r.ReadUInt32(), Leader=r.ReadUInt32(),
                EnvironmentAgeMs=r.ReadInt32(), Wind=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle()) };
            byte waves=r.ReadByte(); a.WavesMagnitude=r.ReadSingle(); a.WavesInertia=r.ReadSingle();
            byte crest=r.ReadByte(); a.CrestMultiplier=r.ReadSingle();
            a.StormAgeMs=r.ReadInt32(); a.StormCount=r.ReadByte(); a.ActiveStorms=r.ReadByte(); a.StormDistance=r.ReadSingle();
            byte verified=r.ReadByte();
            if(waves>1||crest>1||verified>1 || a.EnvironmentAgeMs < -1 || a.StormAgeMs < -1 ||
                !Finite(a.Wind)||!Finite(a.WavesMagnitude)||!Finite(a.WavesInertia)||!Finite(a.CrestMultiplier)||
                !Finite(a.StormDistance)||a.ActiveStorms>a.StormCount ||
                a.Bubble==0 && (a.Epoch!=0 || a.Leader!=0 || a.EnvironmentAgeMs!=-1 || a.StormAgeMs!=-1 || verified!=0) ||
                a.Bubble!=0 && (a.Epoch==0 || a.Leader==0) ||
                a.EnvironmentAgeMs==-1 && (waves!=0 || crest!=0))
                return false;
            a.HasWaves=waves!=0; a.HasCrest=crest!=0; a.VerifiedStormAvailable=verified!=0;
            s=a;
            return true;
        }
    }

    internal readonly struct AdminStormObservation
    {
        internal readonly byte Count,Active;
        internal readonly float Distance;
        internal readonly long Tick;
        internal AdminStormObservation(byte count,byte active,float distance,long tick)
        { Count=count; Active=active; Distance=distance; Tick=tick; }
    }

    internal sealed class AdminWeatherSnapshot
    {
        internal uint Bubble, Epoch, Leader;
        internal int EnvironmentAgeMs=-1, StormAgeMs=-1;
        internal Vector3 Wind;
        internal bool HasWaves, HasCrest, VerifiedStormAvailable;
        internal float WavesMagnitude,WavesInertia,CrestMultiplier,StormDistance;
        internal byte StormCount,ActiveStorms;
        internal AdminWeatherScope Scope=>new AdminWeatherScope(Bubble,Epoch,Leader);
    }
}