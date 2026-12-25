using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using static SailwindCoop.Net.ScopedPageMirrorWire;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestPrivateMirrorEnvelope(List<string> failures)
        {
            void Check(bool ok,string reason){if(!ok) failures.Add("Private mirror wire: "+reason);}
            var probe=new Frame{Op=Kind.Probe,Challenge=123};
            byte[] p=probe.Pack();
            Check(p.Length==Header&&BitConverter.ToUInt64(p,12)==123&&ReadRequest(p,out var x)&&x.Op==Kind.Probe,"exact optional probe without private bytes");
            for(int i=0;i<p.Length;++i) Check(!ReadRequest(p.Take(i).ToArray(),out _),"truncated probe accepted");
            Check(!ReadRequest(p.Concat(new byte[]{1}).ToArray(),out _),"trailing bytes accepted");
            var snapshot=new Frame{Op=Kind.Snapshot,World=1,Challenge=2,Bubble=3,Epoch=4,Item=5,Prefab=24640,Revision=8,Life=9,Token=10,Seq=11,Body=new byte[MaxBody]};
            byte[] bytes=snapshot.Pack();
            Check(bytes.Length==Header+MaxBody&&ReadRequest(bytes,out var y)&&y.Seq==11&&y.Life==9&&y.Body.Length==MaxBody,"bounded mirror payload");
            bytes[56]=9; Check(!ReadRequest(bytes,out _),"client actor spoof accepted"); bytes[56]=0;
            bytes[1]=(byte)Kind.ReaderGrant; Check(!ReadRequest(bytes,out _),"server response in client lane");
            bytes[1]=(byte)Kind.Snapshot; bytes[2]++; Check(!ReadRequest(bytes,out _),"size mismatch accepted");
            Check(!ReadRequest(new byte[Header+MaxBody+1],out _),"oversize accepted");
            snapshot.Life=0; Check(!ReadRequest(snapshot.Pack(),out _),"snapshot lacking incarnation accepted");
            snapshot.Life=9;snapshot.Token=0; Check(!ReadRequest(snapshot.Pack(),out _),"snapshot lacking server lease accepted");
            var begin=new Frame{Op=Kind.Begin,World=1,Challenge=2,Bubble=3,Epoch=4,Item=5,Prefab=24640,Revision=8,Seq=1};
            Check(ReadRequest(begin.Pack(),out _),"begin accepted"); begin.Body=new byte[]{1};
            Check(!ReadRequest(begin.Pack(),out _),"private bytes before grant accepted");
        }
    }
}