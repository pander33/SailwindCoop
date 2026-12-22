using System;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

internal static partial class Program
{
    /// <summary>The simulator lets go of a rope: only its holder hears it, and the item is free again.</summary>
    private static void AssertThrowingHookLeaderRelease(CapturingTransport cap, Action<uint, INetMessage> send,
        uint leader, uint holder, uint other)
    {
        INetMessage Pull(ThrowingHookPullKind kind, int item) => new ThrowingHookPullMsg
        { Kind = kind, InstanceId = item, PrefabIndex = 12, HandReal = new Vector3(1f, 2f, 3f), RopeLength = 3f };
        bool Released(uint sid) => cap.Sent.Any(p => p.SessionId == sid && p.Msg is ThrowingHookPullMsg m &&
            m.Kind == ThrowingHookPullKind.Release && m.InstanceId == 700);
        bool Forwarded() => cap.Sent.Any(p => p.SessionId == leader && p.Msg is RelayStampedEnvelopeMsg e &&
            e.InnerMsgType == MsgType.ThrowingHookPull);

        cap.Sent.Clear();
        send(other, Pull(ThrowingHookPullKind.Update, 701));
        send(leader, Pull(ThrowingHookPullKind.Release, 700));
        Assert(Released(holder) && !Released(other), "a simulator's release reaches the holder of that rope only");
        cap.Sent.Clear();
        send(other, Pull(ThrowingHookPullKind.Release, 701));
        send(other, Pull(ThrowingHookPullKind.Update, 700));
        Assert(Forwarded() && !Released(other), "a released item can be roped by another player at once");
        send(other, Pull(ThrowingHookPullKind.Release, 700));
        cap.Sent.Clear();
        send(holder, Pull(ThrowingHookPullKind.Update, 700));
        Assert(Forwarded() && !Released(holder), "a player's own release frees the item for the first player");
    }
}
