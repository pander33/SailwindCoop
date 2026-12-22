using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Exercise the common server's real menu checkpoint and independently
    // reopened primary on scratch storage. No transport, Unity or owner
    // publication is manufactured by these filesystem boundary tests.
    private static void TestEmbeddedStopKnownPrimaryRetry(string root)
    {
        if (!OperatingSystem.IsWindows()) return; // Windows sharing denial is the deterministic refusal here.
        string world = Path.Combine(root, "embedded-stop-known-primary");
        string pointer = Path.Combine(world, "current.manifest");
        var cfg = new ServerConfig { WorldId = "embedded-stop-known-primary", UseRealStarterWorld = false,
            PauseWhenEmpty = false };
        var transport = new MainMenuExitTransport();
        long savedGeneration;
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            host.OnPeerConnected(1, "stop pointer fixture");
            long oldGeneration = host.WriteEmbeddedCheckpoint().Generation;
            byte[] old = File.ReadAllBytes(pointer);
            int writes = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () => writes++;
            Assert(host.TryPrepareMenuStop(), "own the actual menu save preparation");
            using (var denyReplacement = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert(!host.TrySaveAndDrainEmbeddedForMenu(null, out _) && !host.RequiresStorageRecovery &&
                    !host.IsDraining && host.ConnectedPeerCount == 1 && transport.Disconnects == 0 &&
                    host.Checkpoints.CurrentGeneration == oldGeneration && writes == 1 &&
                    File.ReadAllBytes(pointer).SequenceEqual(old),
                    "a real denied rename with the exact prior pointer intact is retryable without disconnecting");
            }
            host.CancelMenuStop();
            Assert(!host.PreparingStop && host.TryPrepareMenuStop() && host.TrySaveAndDrainEmbeddedForMenu(null, out _) &&
                host.HasSavedFinalDrain && host.IsDraining && transport.Disconnects == 1 && writes == 2,
                "after releasing the sharing lease, an explicit retry saves then drains once");
            savedGeneration = host.Checkpoints.CurrentGeneration;
            Assert(savedGeneration > oldGeneration && host.TryFinalizeShutdown(out _) && writes == 2,
                "the successful stop cannot trigger a second checkpoint on cleanup");
        }
        using var reopened = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(reopened.Checkpoints.CurrentGeneration == savedGeneration &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var current) &&
            current.Generation == savedGeneration,
            "a new writer opens the exact confirmed primary, not a backup or a staged failed generation");
    }

    private static void TestEmbeddedStopUncertainPrimaryFence(string root)
    {
        const string failure = "simulated lost acknowledgement after a real scratch pointer rename";
        string world = Path.Combine(root, "embedded-stop-uncertain-primary");
        string pointer = Path.Combine(world, "current.manifest");
        var cfg = new ServerConfig { WorldId = "embedded-stop-uncertain-primary", UseRealStarterWorld = false };
        var transport = new MainMenuExitTransport();
        long stagedGeneration;
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            host.OnPeerConnected(1, "stop pointer fixture");
            long oldGeneration = host.WriteEmbeddedCheckpoint().Generation;
            stagedGeneration = oldGeneration + 1;
            int attempts = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                attempts++;
                string staged = Path.Combine(world, "generations", stagedGeneration.ToString("D6", CultureInfo.InvariantCulture),
                    "manifest.json");
                // The old primary is no longer visible when this I/O failure
                // reaches the writer. This simulates losing the result, not a
                // physical power failure or an unsigned/forged world source.
                byte[] ready = File.ReadAllBytes(staged);
                AtomicSaveFile.Write(pointer, s => s.Write(ready, 0, ready.Length));
                throw new IOException(failure);
            };
            Assert(host.TryPrepareMenuStop() && !host.TrySaveAndDrainEmbeddedForMenu(null, out string error) &&
                error.Contains("publication", StringComparison.OrdinalIgnoreCase) && host.HasTerminalDrainFailure &&
                host.Wal.RecoveryFailure == WalRecoveryFailure.CheckpointPublicationUncertain &&
                host.Checkpoints.CurrentGeneration == oldGeneration && transport.Disconnects == 0 && attempts == 1,
                "advancing the actual pointer without confirmation fences the writer despite an unchanged in-memory generation");
            host.CancelMenuStop();
            Assert(host.PreparingStop && host.IsDraining &&
                !host.TryPrepareMenuStop() && !host.TrySaveAndDrainEmbeddedForMenu(null, out _) &&
                !host.TryFinalizeShutdown(out _) && attempts == 1,
                "an uncertain stop never unlocks the gate or republishes on retry/disposal");
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var visible) &&
            visible.Generation == stagedGeneration, "terminal disposal preserves the visible verified cut");
        using var reopened = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(reopened.Checkpoints.CurrentGeneration == stagedGeneration && !reopened.RequiresStorageRecovery,
            "explicit reopen reauthenticates the verified primary and acquires the old lock");
    }

    private static void TestEmbeddedTerminalRecoveryReleasesOwnership(string root)
    {
        const string failure = "injected peer-close failure after publication";
        var cfg = new ServerConfig { WorldId = "embedded-terminal-recovery", Port = 0, ShareMods = false,
            UseRealStarterWorld = false, PauseWhenEmpty = false };
        string world = Path.Combine(root, cfg.WorldId);
        bool WriterStillOwnsLock()
        {
            // The real stopped-world probe does not modify the lock marker or
            // stage any state, even if a regression allows it to acquire the lock.
            try { using var competing = CheckpointWriter.OpenExistingStoppedWorld(world); return false; }
            catch (IOException) when (File.Exists(Path.Combine(world, "world.lock"))) { return true; }
        }

        var transport = new TerminalRecoveryTransport();
        var plugin = new TerminalRecoveryPlugin();
        long stopGeneration;
        Guid vesselId;
        var lastPosition = new Vector3(30, 0, 40);
        var host = new WorldServerHost(world, transport, cfg);
        using (host)
        {
            var vessel = host.Database.AddStarterVessel(101, new Vector3(10, 0, 20));
            vesselId = vessel.VesselId;
            var old = host.WriteEmbeddedCheckpoint();
            vessel.RealPos = lastPosition;
            vessel.SimState = VesselSimState.Simulated;
            vessel.AssignedBubbleId = 3;
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            host.OnPeerConnected(1, "first");
            host.OnPeerConnected(2, "second");

            bool lockedAtFailure = false, lockedAtStop = false, detachedAtUnload = false, lockedAtUnload = false;
            transport.OnSecondDrainAttempt = () =>
            {
                lockedAtFailure = WriterStillOwnsLock();
                throw new IOException(failure);
            };
            plugin.Stopping = () => lockedAtStop = WriterStillOwnsLock();
            plugin.Unloading = () =>
            {
                detachedAtUnload = !host.Events.HasSubscribers<CheckpointWrittenEvent>();
                host.Dispose(); // A loader callback must not re-enter release and drop ownership early.
                lockedAtUnload = WriterStillOwnsLock();
            };
            host.RegisterServerPluginV4(plugin, loaderHandle: plugin);
            int writes = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () => writes++;

            Assert(host.TryPrepareMenuStop() && !host.TrySaveAndDrainEmbeddedForMenu(null, out string error) &&
                error.Contains(failure, StringComparison.Ordinal) && host.HasTerminalDrainFailure && host.IsDraining &&
                !host.RequiresStorageRecovery && lockedAtFailure,
                "a disconnect exception after a confirmed checkpoint must be terminal, not a reversible write failure");
            stopGeneration = host.Checkpoints.CurrentGeneration;
            Assert(stopGeneration > old.Generation && writes == 1 && plugin.Generations.SequenceEqual(new[] { stopGeneration }) &&
                transport.DrainAttempts.Distinct().Count() == 2 && transport.IndividualCloses == 1 &&
                CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var current) &&
                current.Generation == stopGeneration && saved.Vessels[vesselId].RealPos.Equals(lastPosition) &&
                saved.Vessels[vesselId].SimState == VesselSimState.Parked,
                "the exact parked checkpoint is already readable after only one individual peer close");

            host.CancelMenuStop();
            host.OnPeerConnected(3, "127.0.0.1:7777");
            long tick = host.Database.ServerTick;
            host.Tick(host.ClockMs + 6000L);
            Assert(host.PreparingStop && !host.Sessions.ById.ContainsKey(3) && transport.LockedPeer == 3 &&
                host.Database.ServerTick == tick &&
                host.ExecuteAdminCommand("save").StartsWith("Final shutdown", StringComparison.Ordinal) &&
                !host.TrySaveAndDrainEmbeddedForMenu(null, out _) && !host.TryFinalizeShutdown(out _) &&
                writes == 1 && transport.DrainAttempts.Count == 2 && plugin.Stops == 0 && WriterStillOwnsLock(),
                "a terminal world must not admit even a loopback reconnect, tick, save, or replay partial cleanup");

            host.Dispose();
            host.Dispose();
            Assert(lockedAtStop && detachedAtUnload && lockedAtUnload && plugin.Stops == 1 && plugin.Unloads == 1 &&
                transport.DisposeCalls == 1 && transport.DrainAttempts.Count == 2 && writes == 1 &&
                !host.Events.HasSubscribers<CheckpointWrittenEvent>(),
                "terminal disposal detaches owners before releasing storage, and re-entrant disposal does not replay cleanup");
        }

        using var reopened = new WorldServerHost(world, new NullTransport(), cfg);
        host.Dispose(); // A late stop callback is still harmless after the next writer starts.
        Assert(!reopened.HasTerminalDrainFailure && reopened.Checkpoints.CurrentGeneration == stopGeneration &&
            reopened.Database.Vessels[vesselId].RealPos.Equals(lastPosition) &&
            reopened.Database.Vessels[vesselId].SimState == VesselSimState.Parked &&
            transport.DisposeCalls == 1 && WriterStillOwnsLock(),
            "a normal fresh writer acquires the lock and loads exactly the parked checkpoint; late disposal cannot affect it");
    }

    private sealed class TerminalRecoveryTransport : IWorldServerTransport, IDisposable
    {
        internal readonly List<uint> DrainAttempts = new List<uint>();
        internal int IndividualCloses, DisposeCalls;
        internal uint LockedPeer;
        internal Action OnSecondDrainAttempt;
        public void SendToPeer(uint peer, byte channel, DeliveryMethod method, INetMessage msg) { }
        public void SendRawEnvelope(uint peer, byte channel, DeliveryMethod method, uint bubble, uint epoch,
            uint sender, MsgType inner, ArraySegment<byte> payload) { }
        public void SendRawDirect(uint peer, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload) { }
        public void DisconnectPeer(uint peer, RejectReason reason, string detail)
        {
            if (reason == RejectReason.SessionLocked) { LockedPeer = peer; return; }
            DrainAttempts.Add(peer);
            if (DrainAttempts.Count == 2) OnSecondDrainAttempt?.Invoke();
            IndividualCloses++;
        }
        public void Dispose() => DisposeCalls++;
    }

    private sealed class TerminalRecoveryPlugin : ServerPluginBase, IDisposable
    {
        public override PluginMetadata Metadata { get; } = new PluginMetadata
        { Guid = "com.smoke.embedded.terminalrecovery", DisplayName = "Terminal recovery probe", Version = "1.0", ApiVersion = 1,
            RequestedPermissions = PluginPermission.WorldRead };
        internal readonly List<long> Generations = new List<long>();
        internal int Stops, Unloads;
        internal Action Stopping, Unloading;
        public override void OnStart(IPluginContext context) => context.Events.Subscribe<CheckpointWrittenEvent>(ev => Generations.Add(ev.Generation));
        public override void OnStop() { Stops++; Stopping?.Invoke(); }
        public void Dispose() { Unloads++; Unloading?.Invoke(); }
    }
}
