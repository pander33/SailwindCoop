using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class OfficeTimingTests
{
    internal static void Run(byte[] snapshot)
    {
        EconomyOverhaulCompat.UseWorld<NewWorld>(typeof(NewOffice));
        NewWorld.State = null;
        var sync = new OfficeStateSync(new CoopNet());
        var msg = new OfficeStateMsg { Data = snapshot };
        SessionGateway.IsDedicatedCatchingUp = true;
        sync.Receive(msg);
        SessionGateway.IsDedicatedCatchingUp = false;
        SessionGateway.Authority = true;
        sync.OnEconomyAuthorityChanged(true);
        sync.Tick();
        NewWorld.State = new NewWorld();
        NewWorld.Ready = false;
        sync.Tick();
        if (SessionGateway.Sent != null || NewWorld.State.office != null)
            throw new Exception("Promoted authority must wait for EO World.Load");
        NewWorld.Ready = true;
        sync.Tick();
        if (NewWorld.State.office?.treasuryRegions != 4 || SessionGateway.Sent?.Data.Length != snapshot.Length)
            throw new Exception("Must restore the pending baseline before first publication");

        SessionGateway.Authority = false;
        Program.RejectedPacket = null;
        sync.Receive(msg);
        if (Program.RejectedPacket != null) throw Program.RejectedPacket;
        GameState.currentlyLoading = true;
        sync.Receive(msg);
        sync.Receive(new OfficeStateMsg { Data = Array.Empty<byte>() });
        GameState.currentlyLoading = false;
        sync.Tick();
        if (NewWorld.State.office != null) throw new Exception("A newer clear supersedes pending data");

        GameState.currentlyLoading = true;
        sync.Receive(msg);
        sync.Clear();
        GameState.currentlyLoading = false;
        sync.Tick();
        if (NewWorld.State.office != null) throw new Exception("Pending data must not leak across sessions");
        Console.WriteLine("Office timing: native readiness, promotion, refresh cache, clear and teardown passed");
    }
}

internal static class GameState
{
    public static bool playing = true, currentlyLoading;
}

namespace UnityEngine
{
    internal static class Time { public static float unscaledTime => 1f; }
}

namespace SailwindCoop.Net
{
    public enum ModFeatures { EconomyOverhaul, EconomyOfficeActions124, EconomyOfficeReceipts124 }
    public sealed class OfficeStateMsg
    {
        public const int MaxBytes = 64 * 1024;
        public byte[] Data;
    }

    public sealed class CoopNet
    {
        public uint[] ReadyClientIds(ModFeatures feature) => SessionGateway.ModeClassic ? new uint[] { 7 } : Array.Empty<uint>();
        public uint PlayerNetIdForPeer(NetPeer peer) => 7;
        public void SendToPlayer(uint id, OfficeStateMsg msg, DeliveryMethod method) => SessionGateway.Sent = msg;
    }

    internal static partial class SessionGateway
    {
        public static bool IsDedicatedCatchingUp, Authority;
        public static bool IsDedicatedPlaying => !ModeClassic && !IsDedicatedCatchingUp;
        public static OfficeStateMsg Sent;
        public static bool IsEconomyAuthority(CoopNet net) => Authority;
        public static bool IsP2PHost(CoopNet net) => ModeClassic && Authority;
        public static bool CanReceiveClientModState(CoopNet net) => true;
        public static bool HasPeerModFeature(CoopNet net, NetPeer peer, ModFeatures feature) => true;
        public static bool HasRemoteModFeature(CoopNet net, ModFeatures feature) =>
            feature != ModFeatures.EconomyOfficeReceipts124 || OfficeReceiptsEnabled;
        public static void SendMod(CoopNet net, OfficeStateMsg msg, ModFeatures feature, DeliveryMethod method) => Sent = msg;
        public static void Send(this NetPeer peer, OfficeStateMsg msg, DeliveryMethod method) => throw new NotSupportedException();
    }
}
