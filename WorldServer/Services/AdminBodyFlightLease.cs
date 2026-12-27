using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Ephemeral by construction: only the authenticated WorldClientSession owns this record.
    // No PlayerRecord, checkpoint, WAL, mirror anchor or routing record references its visual pose.
    internal sealed class AdminBodyFlightLease
    {
        internal readonly uint Link,Net,Bubble,BubbleEpoch,NormalEpoch,Serial;
        internal readonly ulong WorldEpoch;
        internal readonly Guid Player; internal Guid Token = Guid.NewGuid();
        internal readonly Vector3 Anchor;
        internal readonly bool NoClip;
        internal Guid WorkbenchRun;
        internal ScopedJoinKey Join;
        internal uint Subscription;
        internal ulong Acl;
        internal readonly long StartedAt,ExpiresAt;
        internal long ReturnAt=-1, NextCheck;
        private long _lastAt; private uint _seq; private bool _hasFrame;
        private Vector3 _last;
        internal AdminBodyFlightLease(uint link,uint net,ulong world,Guid player,uint bubble,uint bubbleEpoch,uint normalEpoch,
            uint serial,Vector3 anchor,bool noclip,long now)
        {
            Link=link;Net=net;WorldEpoch=world;Player=player;Bubble=bubble;BubbleEpoch=bubbleEpoch;NormalEpoch=normalEpoch;
            Serial=serial;Anchor=_last=anchor;NoClip=noclip;StartedAt=_lastAt=now;ExpiresAt=now+AdminBodyFlightWire.DurationMs;
        }
        internal bool SameScope(uint link,uint net,ulong world,Guid player,uint bubble,uint bubbleEpoch,uint normalEpoch,uint serial) =>
            Link==link&&Net==net&&WorldEpoch==world&&Player==player&&Bubble==bubble&&BubbleEpoch==bubbleEpoch&&NormalEpoch==normalEpoch&&Serial==serial;
        internal bool AcceptProjection(long now,uint serial,uint seq,Vector3 pos)
        {
            if(ReturnAt>=0||now<StartedAt||now>=ExpiresAt||serial!=Serial||_hasFrame &&
                (unchecked((int)(seq-_seq))<=0||now-_lastAt<38))return false;
            var delta=pos-Anchor;
            if(!AdminBodyFlightWire.Finite(delta.x)||!AdminBodyFlightWire.Finite(delta.y)||!AdminBodyFlightWire.Finite(delta.z)||
                delta.y > AdminBodyFlightWire.Height||delta.y < -2f||
                delta.sqrMagnitude>AdminBodyFlightWire.Radius*AdminBodyFlightWire.Radius)return false;
            float travel=1.5f+(float)Math.Min((now-_lastAt)*0.001,2.0)*31f;
            if((pos-_last).sqrMagnitude>travel*travel)return false;
            _hasFrame=true;_seq=seq;_lastAt=now;_last=pos;return true;
        }
    }
}
