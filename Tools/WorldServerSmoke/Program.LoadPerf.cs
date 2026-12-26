using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // --load-perf: synthetic many-items/many-players benchmark against the real
    // WorldServerHost, WorldDatabase, clustering, routing, panel status and
    // checkpoint storage. No Unity, no game process and no sockets.
    private sealed class LoadPerfTransport : IWorldServerTransport, IWorldFrameTransport
    {
        public long Frames, Sends, Bytes;
        public uint WatchSession;
        public HelloExtAckMsg Ack0, Ack1;
        public CatchUpBarrierMsg Barrier;
        public RejectMsg Reject;
        public bool Disconnected;

        public void Watch(uint sessionId)
        {
            WatchSession = sessionId;
            Ack0 = Ack1 = null;
            Barrier = null;
            Reject = null;
            Disconnected = false;
        }

        public void ResetCounters()
        {
            Frames = Sends = Bytes = 0;
        }

        public void SendToPeer(uint id, byte channel, DeliveryMethod method, INetMessage msg)
        {
            NetDataWriter frame = Protocol.Write(msg);
            Frames++;
            Sends++;
            Bytes += frame.Length;
            if (id != WatchSession) return;
            if (msg is HelloExtAckMsg ack)
            {
                if (ack.Mode == 0) Ack0 = ack;
                else Ack1 = ack;
            }
            else if (msg is CatchUpBarrierMsg barrier) Barrier = barrier;
            else if (msg is RejectMsg reject) Reject = reject;
        }

        public void SendRawEnvelope(uint id, byte channel, DeliveryMethod method, uint bubbleId, uint bubbleEpoch,
            uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload)
        {
            Frames++;
            Sends++;
            Bytes += 25 + innerPayload.Count;
        }

        public void SendRawDirect(uint id, byte channel, DeliveryMethod method, MsgType msgType,
            ArraySegment<byte> payload)
        {
            Frames++;
            Sends++;
            Bytes += 1 + payload.Count;
        }

        public void SendFrame(uint id, byte channel, DeliveryMethod method, MsgType type, NetDataWriter frame, bool first)
        {
            if (first) Frames++;
            Sends++;
            Bytes += frame.Length;
        }

        public void DisconnectPeer(uint id, RejectReason reason, string detail)
        {
            if (id == WatchSession) Disconnected = true;
        }
    }

    private static void SendLoadWireMsg(WorldServerHost host, uint sid, INetMessage msg)
    {
        NetDataWriter w = new NetDataWriter();
        msg.Serialize(w);
        byte[] b = w.CopyData();
        host.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered,
            msg.Type, new ArraySegment<byte>(b, 0, b.Length));
    }

    private static byte[] LoadWirePayload(INetMessage msg)
    {
        NetDataWriter w = new NetDataWriter();
        msg.Serialize(w);
        return w.CopyData();
    }

    private static uint AuthenticateLoadClient(WorldServerHost host, LoadPerfTransport transport, uint sid,
        ClientIdentity id, string name)
    {
        transport.Watch(sid);
        host.OnPeerConnected(sid, "198.51.100." + ((sid % 200) + 1).ToString(CultureInfo.InvariantCulture) + ":5000");
        SendLoadWireMsg(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 0,
            WorldId = host.Config.WorldId,
            PlayerName = name,
            IdentityPubKey = id.PublicKey,
        });
        Assert(transport.Ack0 != null, "load-perf: missing mode 0 HelloExtAck for " + name);
        byte[] sig = IdentityCrypto.Sign(id.PrivateKey,
            IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, host.Config.WorldId,
                id.PublicKey, transport.Ack0.ChallengeOrAck));
        SendLoadWireMsg(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 1,
            WorldId = host.Config.WorldId,
            PlayerName = name,
            IdentityPubKey = id.PublicKey,
            AuthSignature = sig,
            CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            ClientModApis = Array.Empty<ModRegistrationRecord>(),
            Capabilities = Array.Empty<ModCapabilityEntry>(),
        });
        Assert(!transport.Disconnected && transport.Reject == null, "load-perf: join rejected for " + name);
        Assert(transport.Ack1 != null && transport.Ack1.AssignedNetId != 0u,
            "load-perf: missing mode 1 HelloExtAck for " + name);
        SendLoadWireMsg(host, sid, new TemplateRequestMsg
        {
            TemplateSha256 = host.Checkpoints.TemplateSha256,
            ResumeChunkIndex = -1,
        });
        SendLoadWireMsg(host, sid, new ClientBootstrapReadyMsg
        {
            SessionId = sid,
            AppliedBaselineTick = 0,
            SceneLoadOk = true,
        });
        Assert(transport.Barrier != null, "load-perf: missing CatchUpBarrier for " + name);
        SendLoadWireMsg(host, sid, new CatchUpAckMsg
        {
            SubscriptionId = transport.Barrier.SubscriptionId,
            LastSeq = transport.Barrier.Seq,
        });
        uint netId = transport.Ack1.AssignedNetId;
        transport.Watch(0);
        return netId;
    }

    private static void LoadPerfMemory(out long managedBytes, out long workingSetBytes)
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
        }
        managedBytes = GC.GetTotalMemory(true);
        using (Process p = Process.GetCurrentProcess())
            workingSetBytes = p.WorkingSet64;
    }

    private static void SeedLoadPerfWorld(WorldServerHost host, int players, int items, int bubbles,
        ClientIdentity[] ids, Vector3[] positions, out Vector3[] centers)
    {
        WorldDatabase db = host.Database;
        db.Players.Clear();
        db.Crews.Clear();
        db.Items.Clear();
        db.Vessels.Clear();
        db.VesselByBoatIndex.Clear();
        db.Contracts.Clear();
        db.OwnedHouses.Clear();
        db.OwnedHouseOriginalBuyers.Clear();
        db.ServerTick = 0;
        db.GameDay = 1;
        db.TimeOfDay = 10f;
        db.LastOperationId = 0;
        db.WorldEpoch = 1;
        db.NextItemId = 1000u + (uint)items + 1u;
        db.NextBoatIndex = 1;

        int bubbleCount = Math.Max(1, bubbles);
        centers = new Vector3[bubbleCount];
        Guid[] vesselIdByGroup = new Guid[bubbleCount];
        for (int b = 0; b < bubbleCount; b++)
        {
            // 2.5 km grid spacing keeps each bubble isolated under 900/1350 m hysteresis.
            centers[b] = new Vector3((b % 4) * 2500f, 0f, (b / 4) * 2500f);
            ushort boatIndex = db.AllocateBoatIndex();
            Guid vesselId = new Guid(0x70000000, (short)b, 1, 0, 0, 0, 0, 0, 0, 0, 1);
            var vessel = new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = 1,
                PrefabIndex = 10,
                RealPos = centers[b],
                Rot = Quaternion.identity,
                SimState = VesselSimState.Parked,
            };
            db.Vessels[vesselId] = vessel;
            db.VesselByBoatIndex[boatIndex] = vesselId;
            vesselIdByGroup[b] = vesselId;
        }
        for (int i = 0; i < players; i++)
        {
            Guid pid = ids[i].PlayerId;
            Guid crewId = new Guid(0x10000000, (short)i, 1, 0, 0, 0, 0, 0, 0, 0, 1);
            var crew = new CrewRecord
            {
                CrewId = crewId,
                Name = "crew-" + i,
                LeaderPlayerId = pid,
                IsExplicitTeam = false,
                UseSharedTreasury = false,
            };
            crew.MemberPlayerIds.Add(pid);
            db.Crews[crewId] = crew;

            int g = i % bubbleCount;
            Vector3 pos = centers[g] + new Vector3((i % 7) * 0.4f, 0f, ((i / 7) % 5) * 0.4f);
            positions[i] = pos;
            db.Players[pid] = new PlayerRecord
            {
                PlayerId = pid,
                Name = "player-" + i,
                CrewId = crewId,
                HasCompletedInitialSpawn = true,
                StarterBoatGranted = true,
                SupportKind = SupportAnchorKind.Shore,
                SupportSceneKey = "",
                SupportPos = pos,
                LastSeenUtcMs = i,
                IsOnline = false,
            };

            if (i < bubbleCount && db.Vessels.TryGetValue(vesselIdByGroup[g], out VesselRecord groupVessel))
            {
                groupVessel.OwnerCrewId = crewId;
                crew.OwnedVesselIds.Add(groupVessel.VesselId);
            }

            for (int c = 0; c < 4; c++)
            {
                Guid cid = new Guid(0x30000000, (short)i, (short)(c + 1), 0, 0, 0, 0, 0, 0, 0, 1);
                var contract = new ContractRecord
                {
                    ContractId = cid,
                    CrewId = crewId,
                    Completed = false,
                    Abandoned = false,
                    IsCrewContract = true,
                };
                db.Contracts[cid] = contract;
                crew.ActiveContracts.Add(cid);
            }
        }

        for (int i = 0; i < items; i++)
        {
            uint id = (uint)(1000 + i);
            int g = i % bubbleCount;
            Vector3 pos = centers[g] + new Vector3((i % 19) * 0.35f, 0f, ((i / 19) % 11) * 0.35f);
            db.Items[id] = new ItemRecord
            {
                ItemId = id,
                PrefabIndex = 42,
                Placement = ItemPlacementKind.WorldShore,
                LocalPos = pos,
                LastConfirmedPos = pos,
                LocalRot = Quaternion.identity,
                LastConfirmedRot = Quaternion.identity,
                LastConfirmedKind = SupportAnchorKind.Shore,
                IsSold = true,
                ItemRevision = 1,
                LifecycleRevision = 1,
                Health = 100f,
                Amount = 1f,
            };
        }
        db.Sidecars["perf"] = new byte[256 * 1024];
    }

    private static void LoadPerfMeasure(string name, int warmupSamples, int samples, int opsPerSample,
        Action<int> run, Action afterWarmup, out double p50us, out double p95us, out double allocPerOp)
    {
        for (int i = 0; i < warmupSamples; i++) run(opsPerSample);
        afterWarmup?.Invoke();
        var times = new double[samples];
        long bytes = 0;
        for (int s = 0; s < samples; s++)
        {
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            run(opsPerSample);
            times[s] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000.0 / opsPerSample;
            bytes += GC.GetAllocatedBytesForCurrentThread() - a0;
        }
        Array.Sort(times);
        p50us = times[(samples - 1) / 2];
        p95us = times[(int)Math.Ceiling(samples * .95) - 1];
        allocPerOp = bytes / (double)samples / opsPerSample;
    }

    private static double LoadPerfPercentile(double[] sorted, double percentile)
        => sorted[Math.Min(sorted.Length - 1, Math.Max(0, (int)Math.Ceiling(sorted.Length * percentile) - 1))];

    private static long LoadPerfDirectoryBytes(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    private static int RunLoadPerf(bool vpsProfile = false, bool acceptanceProfile = false)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string affinityNote = "default";
        if (vpsProfile)
        {
            try
            {
                using (Process p = Process.GetCurrentProcess())
                {
                    if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                    {
                        p.ProcessorAffinity = (IntPtr)0x3; // pin to 2 logical cores even when DOTNET_PROCESSOR_COUNT=2
                        affinityNote = "pinned=2 (0x3)";
                    }
                }
            }
            catch (Exception ex)
            {
                affinityNote = "pin-failed(" + ex.GetType().Name + ")";
            }
        }
        GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
        double availMiB = gcInfo.TotalAvailableMemoryBytes / 1048576.0;
        Console.WriteLine("Synthetic load benchmark (no Unity, no game, no sockets): .NET " + Environment.Version
            + ", profile=" + (vpsProfile ? "vps(2vCPU/1152MiB/200Mbps)" : acceptanceProfile ? "acceptance-v1" : "default")
            + ", logical processors=" + Environment.ProcessorCount
            + ", affinity=" + affinityNote
            + ", gcAvail=" + availMiB.ToString("F0", CultureInfo.InvariantCulture) + "MiB"
            + ", server GC=" + (System.Runtime.GCSettings.IsServerGC ? "on" : "off")
            + ", every scenario uses a real WorldServerHost + synthetic WorldDatabase");
        // Fixed world/item topology for attributable fanout comparisons. Do not
        // change acceptance-v1; benchmark any new profile under another name.
        var scenarios = acceptanceProfile
            ? new[]
            {
                (Players: 2, Items: 1500, Bubbles: 1),
                (Players: 8, Items: 1500, Bubbles: 1),
                (Players: 16, Items: 1500, Bubbles: 1),
                (Players: 32, Items: 1500, Bubbles: 1),
            }
            : vpsProfile
            ? new[]
            {
                (Players: 8, Items: 1500, Bubbles: 1),
                (Players: 16, Items: 3000, Bubbles: 1),
                (Players: 16, Items: 5000, Bubbles: 2),
                (Players: 32, Items: 10000, Bubbles: 4),
                (Players: 32, Items: 10000, Bubbles: 1),
                (Players: 64, Items: 20000, Bubbles: 8),
                (Players: 128, Items: 30000, Bubbles: 8),
            }
            : new[]
            {
                (Players: 16, Items: 1500, Bubbles: 1),
                (Players: 32, Items: 5000, Bubbles: 2),
                (Players: 64, Items: 15000, Bubbles: 4),
                (Players: 128, Items: 30000, Bubbles: 8),
                (Players: 250, Items: 50000, Bubbles: 16),
            };
        DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("sailwind-load-perf-");
        try
        {
            if (vpsProfile)
            {
                // Warm up JIT/tiered compilation before scenario 1 so small scenarios are not skewed.
                RunLoadPerfScenario(tempRoot.FullName, 8, 500, 1, vpsProfile: true, quiet: true);
            }
            if (acceptanceProfile)
                RunLoadPerfScenario(tempRoot.FullName, 2, 500, 1, quiet: true);
            foreach (var scenario in scenarios)
            {
                RunLoadPerfScenario(tempRoot.FullName, scenario.Players, scenario.Items, scenario.Bubbles, vpsProfile, quiet: false);
            }
            if (vpsProfile)
            {
                Console.WriteLine("--- REAL UDP LOOPBACK (LiteNetLibWorldTransport + real NetManager clients on 127.0.0.1, 20 TPS wall-clock) ---");
                var udpScenarios = new[]
                {
                    (Players: 16, Items: 3000, Bubbles: 1),
                    (Players: 32, Items: 10000, Bubbles: 4),
                    (Players: 32, Items: 10000, Bubbles: 1),
                };
                foreach (var u in udpScenarios)
                {
                    RunLoadPerfUdpScenario(tempRoot.FullName, u.Players, u.Items, u.Bubbles);
                }
            }
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
        return 0;
    }

    private static void RunLoadPerfScenario(string tempRoot, int players, int items, int bubbles,
        bool vpsProfile = false, bool quiet = false)
    {
        string tag = "players=" + players + " items=" + items + " bubbles=" + bubbles;
        string worldDir = Path.Combine(tempRoot, (quiet ? "warmup-" : "world-") + players + "-" + items + "-" + bubbles);
        var cfg = new ServerConfig
        {
            WorldId = "load-perf-" + players + "-" + items,
            Port = 0,
            MaxClients = Math.Max(players, 16),
            UseRealStarterWorld = false,
            ShareMods = false,
            CheckpointIntervalSeconds = 3600,
            CheckpointKeepGenerations = 3,
            StoreIdleStarterBoatAfterDays = 0,
            PauseWhenEmpty = false,
        };
        var transport = new LoadPerfTransport();
        var setup = Stopwatch.StartNew();
        using var host = new WorldServerHost(worldDir, transport, cfg);
        var udpLogs = new List<string>();
        host.LogSink = msg => { if (udpLogs.Count < 40) udpLogs.Add(msg); };
        var ids = new ClientIdentity[players];
        for (int i = 0; i < players; i++) ids[i] = IdentityCrypto.GenerateIdentity();
        var positions = new Vector3[players];
        SeedLoadPerfWorld(host, players, items, bubbles, ids, positions, out Vector3[] centers);

        var sids = new uint[players];
        var netIds = new uint[players];
        var headlessJoinMs = new double[players];
        for (int i = 0; i < players; i++)
        {
            uint sid = 100u + (uint)i;
            sids[i] = sid;
            long joined = Stopwatch.GetTimestamp();
            netIds[i] = AuthenticateLoadClient(host, transport, sid, ids[i], "player-" + i);
            headlessJoinMs[i] = Stopwatch.GetElapsedTime(joined).TotalMilliseconds;
        }
        Array.Sort(headlessJoinMs);

        byte[][] playerPayloads = new byte[players][];
        var poseSequences = new uint[players];
        for (int i = 0; i < players; i++)
        {
            playerPayloads[i] = LoadWirePayload(new PlayerStateMsg
            {
                NetId = netIds[i],
                Tick = 1,
                Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue,
                Pos = positions[i],
                Rot = Quaternion.identity,
                HeadRot = Quaternion.identity,
                HasLocalAnim = true,
                MoveSpeed = 1f,
            });
            host.OnPacketReceived(sids[i], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                MsgType.PlayerState, new ArraySegment<byte>(playerPayloads[i], 0, playerPayloads[i].Length));
        }

        long tickStart = host.ClockMs + 1000L;
        host.Tick(tickStart);
        host.Tick(tickStart + 250L);
        int activeBubbles = host.ActiveBubbleCount;
        Assert(activeBubbles == Math.Max(1, bubbles),
            "load-perf " + tag + ": expected " + bubbles + " active bubbles, got " + activeBubbles);
        Assert(host.PlayingCount == players, "load-perf " + tag + ": expected " + players + " playing, got " + host.PlayingCount);
        setup.Stop();

        var leadersByGroup = new uint[Math.Max(1, bubbles)];
        for (int i = 0; i < players; i++)
        {
            Assert(host.Sessions.TryGetByNetId(netIds[i], out WorldClientSession sess), "load-perf: missing session for netId " + netIds[i]);
            if (sess.Routing.IsBubbleLeader) leadersByGroup[i % Math.Max(1, bubbles)] = sids[i];
        }
        for (int g = 0; g < leadersByGroup.Length; g++)
            Assert(leadersByGroup[g] != 0u, "load-perf: no leader in group " + g);

        LoadPerfMemory(out long heapBefore, out long wsBefore);

        // 1) Real server tick loop: 200 ticks at 20 TPS (10 s simulated), 4 Hz clustering included.
        const int tickSamples = 200;
        var tickMs = new double[tickSamples];
        long tickAllocated = 0;
        transport.ResetCounters();
        long tickNow = tickStart + 1000L;
        for (int t = 0; t < tickSamples; t++)
        {
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            host.Tick(tickNow + t * 50L);
            tickMs[t] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            tickAllocated += GC.GetAllocatedBytesForCurrentThread() - a0;
        }
        double[] tickSorted = (double[])tickMs.Clone();
        Array.Sort(tickSorted);
        double tickP50 = tickSorted[(tickSamples - 1) / 2];
        double tickP95 = LoadPerfPercentile(tickSorted, .95);
        double tickP99 = LoadPerfPercentile(tickSorted, .99);
        double tickMax = tickSorted[tickSamples - 1];
        double tickAvgBytes = tickAllocated / (double)tickSamples;
        long tickSends = transport.Sends;
        long tickBytes = transport.Bytes;

        // 2) PlayerState fan-in: every player sends its pose; server broadcasts within bubble.
        int playerOps = Math.Max(2000, players * 8);
        int playerSamples = 9;
        void SendPlayerStates(int count)
        {
            for (int k = 0; k < count; k++)
            {
                int i = k % players;
                byte[] payload = playerPayloads[i];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), ++poseSequences[i]);
                host.OnPacketReceived(sids[i], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                    MsgType.PlayerState, new ArraySegment<byte>(payload, 0, payload.Length));
            }
        }
        LoadPerfMeasure("playerState", 3, playerSamples, playerOps, SendPlayerStates,
            transport.ResetCounters, out double psP50us, out double psP95us, out double psAlloc);
        double psSends = transport.Sends / (double)(playerSamples * playerOps);
        double psBytes = transport.Bytes / (double)(playerSamples * playerOps);

        // 3) ItemState fan-in: each bubble leader streams item poses for its bubble.
        int sampleItems = Math.Min(items, 2000);
        var itemPayloads = new byte[sampleItems][];
        for (int j = 0; j < sampleItems; j++)
        {
            uint itemId = (uint)(1000 + j);
            ItemRecord rec = host.Database.Items[itemId];
            itemPayloads[j] = LoadWirePayload(new ItemStateMsg
            {
                Index = (ushort)(j & 0xFFFF),
                InstanceId = (int)itemId,
                PrefabIndex = rec.PrefabIndex,
                Tick = 1,
                Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue,
                Pos = rec.LocalPos,
                Rot = Quaternion.identity,
                Vel = Vector3.zero,
                HolderNetId = 0u,
                Amount = 1f,
                Health = 100f,
                Sold = true,
                CrateId = 0,
                CargoPort = -1,
                InventorySlot = -1,
                Revision = 1u,
            });
        }
        int itemOps = Math.Max(sampleItems, 1500);
        int itemSamples = 9;
        void SendItemStates(int count)
        {
            for (int k = 0; k < count; k++)
            {
                int j = k % sampleItems;
                byte[] payload = itemPayloads[j];
                uint leaderSid = leadersByGroup[j % leadersByGroup.Length];
                host.OnPacketReceived(leaderSid, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                    MsgType.ItemState, new ArraySegment<byte>(payload, 0, payload.Length));
            }
        }
        LoadPerfMeasure("itemState", 3, itemSamples, itemOps, SendItemStates,
            transport.ResetCounters, out double isP50us, out double isP95us, out double isAlloc);
        double isSends = transport.Sends / (double)(itemSamples * itemOps);
        double isBytes = transport.Bytes / (double)(itemSamples * itemOps);

        // 3b) Combined realistic 20 TPS server tick:
        // - every player sends PlayerState (20 Hz)
        // - every bubble leader sends BoatState (20 Hz) + up to 50 active ItemState updates/tick
        // - 25% of players per bubble (min 1) speak via Opus 48 kbps VoiceData (50 Hz = 2.5 frames/tick, 120 B)
        // - host.Tick() runs at 20 TPS (includes 4 Hz clustering)
        int bubbleCount = Math.Max(1, bubbles);
        var boatPayloads = new byte[bubbleCount][];
        for (int g = 0; g < bubbleCount; g++)
        {
            ushort boatIdx = (ushort)(g + 1);
            boatPayloads[g] = LoadWirePayload(new BoatStateMsg
            {
                NetId = (uint)(500 + g),
                BoatIndex = boatIdx,
                Tick = 1,
                RealPos = centers[g],
                Rot = Quaternion.identity,
                RealVel = new Vector3(2.5f, 0f, 0.5f),
            });
        }
        var voicePayloadTemplate = new VoiceDataMsg
        {
            SpeakerNetId = 0,
            Sequence = 1,
            Flags = 0,
            Length = 120,
        };
        for (int b = 0; b < 120; b++) voicePayloadTemplate.Buffer[b] = (byte)(b * 3 + 1);
        byte[] voicePayload = LoadWirePayload(voicePayloadTemplate);
        var speakerIndices = new List<int>();
        for (int g = 0; g < bubbleCount; g++)
        {
            int membersInGroup = 0;
            for (int i = 0; i < players; i++) if (i % bubbleCount == g) membersInGroup++;
            int speakersWanted = Math.Max(1, membersInGroup / 4);
            int added = 0;
            for (int i = 0; i < players && added < speakersWanted; i++)
            {
                if (i % bubbleCount == g)
                {
                    speakerIndices.Add(i);
                    added++;
                }
            }
        }

        int activeItemsPerBubble = Math.Min(Math.Max(1, items / bubbleCount), 50);
        int combinedItemPacketsPerTick = Math.Min(sampleItems, activeItemsPerBubble * bubbleCount);
        var combinedMs = new double[tickSamples];
        transport.ResetCounters();
        long combinedNow = tickNow + tickSamples * 50L + 1000L;
        int itemCursor = 0;
        for (int t = 0; t < tickSamples; t++)
        {
            int voiceFramesThisTick = (t % 2 == 0) ? 2 : 3; // 2.5 frames/tick = 50 Hz (20 ms Opus)
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < players; i++)
            {
                byte[] payload = playerPayloads[i];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), ++poseSequences[i]);
                host.OnPacketReceived(sids[i], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                    MsgType.PlayerState, new ArraySegment<byte>(payload, 0, payload.Length));
            }
            for (int g = 0; g < bubbleCount; g++)
            {
                byte[] bPayload = boatPayloads[g];
                host.OnPacketReceived(leadersByGroup[g], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                    MsgType.BoatState, new ArraySegment<byte>(bPayload, 0, bPayload.Length));
            }
            for (int m = 0; m < combinedItemPacketsPerTick; m++)
            {
                int j = itemCursor++ % sampleItems;
                byte[] payload = itemPayloads[j];
                uint leaderSid = leadersByGroup[j % leadersByGroup.Length];
                host.OnPacketReceived(leaderSid, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                    MsgType.ItemState, new ArraySegment<byte>(payload, 0, payload.Length));
            }
            for (int s = 0; s < speakerIndices.Count; s++)
            {
                uint spSid = sids[speakerIndices[s]];
                for (int vf = 0; vf < voiceFramesThisTick; vf++)
                {
                    host.OnPacketReceived(spSid, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                        MsgType.VoiceData, new ArraySegment<byte>(voicePayload, 0, voicePayload.Length));
                }
            }
            host.Tick(combinedNow + t * 50L);
            combinedMs[t] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        double[] combinedSorted = (double[])combinedMs.Clone();
        Array.Sort(combinedSorted);
        double combinedP50 = combinedSorted[(tickSamples - 1) / 2];
        double combinedP95 = LoadPerfPercentile(combinedSorted, .95);
        double combinedP99 = LoadPerfPercentile(combinedSorted, .99);
        double combinedMax = combinedSorted[tickSamples - 1];
        double combinedBytesPerTick = transport.Bytes / (double)tickSamples;
        double combinedSendsPerTick = transport.Sends / (double)tickSamples;
        double combinedEgressMbps = (combinedBytesPerTick * 20.0 * 8.0) / 1_000_000.0;
        // Include ~32 B IPv4 (20) + UDP (8) + LiteNetLib header (4) per datagram
        double combinedWireMbps = ((combinedBytesPerTick + combinedSendsPerTick * 32.0) * 20.0 * 8.0) / 1_000_000.0;
        double combinedCpuPct1Core = (combinedP95 / 50.0) * 100.0;

        // 4) Panel/server.status.json snapshot (same payload the writer serializes).
        long statusBytes = 0;
        void BuildStatus(int count)
        {
            for (int k = 0; k < count; k++)
            {
                Dictionary<string, object> payload = host.BuildPanelStatusObject("running", 7777, 1000L + k, "load-perf");
                string json = SimpleJson.SerializeObject(payload, pretty: true);
                statusBytes = Encoding.UTF8.GetByteCount(json);
            }
        }
        LoadPerfMeasure("panel", 3, 15, 1, BuildStatus, null, out double panelP50us, out double panelP95us, out double panelAlloc);

        // 5) Durable checkpoint (write + verify + prune) and verified read-only restore.
        int cpSamples = (players >= 128 || items >= 30000) ? 3 : 5;
        GenerationManifest lastManifest = null;
        host.Database.ServerTick++;
        host.Storage.WriteAndPruneCheckpoint(host.Config, host.ModApi);
        var cpMs = new double[cpSamples];
        for (int s = 0; s < cpSamples; s++)
        {
            host.Database.ServerTick++;
            long start = Stopwatch.GetTimestamp();
            lastManifest = host.Storage.WriteAndPruneCheckpoint(host.Config, host.ModApi);
            cpMs[s] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        double[] cpSorted = (double[])cpMs.Clone();
        Array.Sort(cpSorted);
        long worldStateBytes = 0;
        long generationBytes = 0;
        string genDir = Path.Combine(worldDir, "generations", lastManifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
        string worldStatePath = Path.Combine(genDir, "world-state.bin");
        if (File.Exists(worldStatePath)) worldStateBytes = new FileInfo(worldStatePath).Length;
        generationBytes = LoadPerfDirectoryBytes(genDir);

        var restoreMs = new double[3];
        for (int s = 0; s < restoreMs.Length; s++)
        {
            long start = Stopwatch.GetTimestamp();
            bool ok = CheckpointWriter.TryLoadLatestValidReadOnly(worldDir, out WorldDatabase loaded,
                out _, out GenerationManifest restored);
            restoreMs[s] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert(ok && restored.Generation == lastManifest.Generation, "load-perf restore failed for " + tag);
            Assert(loaded.Items.Count == items && loaded.Players.Count == players &&
                loaded.Crews.Count == players && loaded.Sidecars.ContainsKey("perf") &&
                loaded.Sidecars["perf"].Length == 256 * 1024, "load-perf restore counts mismatch for " + tag);
            GC.KeepAlive(loaded);
        }
        Array.Sort(restoreMs);

        LoadPerfMemory(out long heapAfter, out long wsAfter);
        if (quiet) return;

        double keep10GenMiB = (generationBytes * 10.0) / 1048576.0;
        Console.WriteLine("LOAD-PERF scenario " + tag
            + " crews=" + host.Database.Crews.Count
            + " contracts=" + host.Database.Contracts.Count
            + " activeBubbles=" + activeBubbles
            + " setupMs=" + setup.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture));
        Console.WriteLine("  memory managed=" + (heapAfter / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)
            + "MiB workingSet=" + (wsAfter / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)
            + "MiB (afterSetupHeap=" + (heapBefore / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)
            + "MiB setupWS=" + (wsBefore / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + "MiB)");
        Console.WriteLine("  tick samples=" + tickSamples + " p50=" + tickP50.ToString("F3", CultureInfo.InvariantCulture)
            + "ms p95=" + tickP95.ToString("F3", CultureInfo.InvariantCulture)
            + "ms p99=" + tickP99.ToString("F3", CultureInfo.InvariantCulture)
            + "ms max=" + tickMax.ToString("F3", CultureInfo.InvariantCulture)
            + "ms B/tick=" + tickAvgBytes.ToString("F0", CultureInfo.InvariantCulture)
            + " sends/tick=" + (tickSends / (double)tickSamples).ToString("F1", CultureInfo.InvariantCulture)
            + " bytes/tick=" + (tickBytes / (double)tickSamples).ToString("F0", CultureInfo.InvariantCulture));
        Console.WriteLine("  combined20Hz items/tick=" + combinedItemPacketsPerTick
            + " speakers=" + speakerIndices.Count
            + " p50=" + combinedP50.ToString("F3", CultureInfo.InvariantCulture)
            + "ms p95=" + combinedP95.ToString("F3", CultureInfo.InvariantCulture)
            + "ms p99=" + combinedP99.ToString("F3", CultureInfo.InvariantCulture)
            + "ms max=" + combinedMax.ToString("F3", CultureInfo.InvariantCulture)
            + "ms cpu1Core=" + combinedCpuPct1Core.ToString("F1", CultureInfo.InvariantCulture)
            + "% payload=" + combinedEgressMbps.ToString("F2", CultureInfo.InvariantCulture)
            + "Mbps wire=" + combinedWireMbps.ToString("F2", CultureInfo.InvariantCulture) + "Mbps");
        Console.WriteLine("  join synthetic=" + players + " p50=" + LoadPerfPercentile(headlessJoinMs, .50).ToString("F3", CultureInfo.InvariantCulture)
            + "ms p95=" + LoadPerfPercentile(headlessJoinMs, .95).ToString("F3", CultureInfo.InvariantCulture)
            + "ms (auth, baseline and legacy ack; no Unity or network transport)");
        Console.WriteLine("  playerState ops=" + (playerSamples * playerOps) + " p50=" + psP50us.ToString("F2", CultureInfo.InvariantCulture)
            + "us p95=" + psP95us.ToString("F2", CultureInfo.InvariantCulture)
            + "us B/msg=" + psAlloc.ToString("F0", CultureInfo.InvariantCulture)
            + " sends/msg=" + psSends.ToString("F2", CultureInfo.InvariantCulture)
            + " bytes/msg=" + psBytes.ToString("F0", CultureInfo.InvariantCulture));
        Console.WriteLine("  itemState ops=" + (itemSamples * itemOps) + " itemsPerPass=" + sampleItems
            + " p50=" + isP50us.ToString("F2", CultureInfo.InvariantCulture)
            + "us p95=" + isP95us.ToString("F2", CultureInfo.InvariantCulture)
            + "us B/msg=" + isAlloc.ToString("F0", CultureInfo.InvariantCulture)
            + " sends/msg=" + isSends.ToString("F2", CultureInfo.InvariantCulture)
            + " bytes/msg=" + isBytes.ToString("F0", CultureInfo.InvariantCulture));
        Console.WriteLine("  panel p50=" + (panelP50us / 1000.0).ToString("F3", CultureInfo.InvariantCulture)
            + "ms p95=" + (panelP95us / 1000.0).ToString("F3", CultureInfo.InvariantCulture)
            + "ms B/op=" + panelAlloc.ToString("F0", CultureInfo.InvariantCulture)
            + " statusJsonBytes=" + statusBytes);
        Console.WriteLine("  checkpoint samples=" + cpSamples + " p50=" + cpSorted[(cpSamples - 1) / 2].ToString("F1", CultureInfo.InvariantCulture)
            + "ms p95=" + LoadPerfPercentile(cpSorted, .95).ToString("F1", CultureInfo.InvariantCulture)
            + "ms worldStateBytes=" + worldStateBytes
            + " generationBytes=" + generationBytes
            + " keep10GenMiB=" + keep10GenMiB.ToString("F1", CultureInfo.InvariantCulture)
            + " restoreP50=" + restoreMs[(restoreMs.Length - 1) / 2].ToString("F1", CultureInfo.InvariantCulture) + "ms");
        Console.WriteLine("LOAD-PERF-SUMMARY players=" + players + " items=" + items + " bubbles=" + bubbles
            + " tickP95Ms=" + tickP95.ToString("F3", CultureInfo.InvariantCulture)
            + " combinedP95Ms=" + combinedP95.ToString("F3", CultureInfo.InvariantCulture)
            + " combinedMaxMs=" + combinedMax.ToString("F3", CultureInfo.InvariantCulture)
            + " wireMbps=" + combinedWireMbps.ToString("F2", CultureInfo.InvariantCulture)
            + " playerStateP95Us=" + psP95us.ToString("F2", CultureInfo.InvariantCulture)
            + " itemStateP95Us=" + isP95us.ToString("F2", CultureInfo.InvariantCulture)
            + " panelMs=" + (panelP95us / 1000.0).ToString("F3", CultureInfo.InvariantCulture)
            + " statusBytes=" + statusBytes
            + " checkpointP95Ms=" + LoadPerfPercentile(cpSorted, .95).ToString("F1", CultureInfo.InvariantCulture)
            + " keep10GenMiB=" + keep10GenMiB.ToString("F1", CultureInfo.InvariantCulture)
            + " restoreP50Ms=" + restoreMs[(restoreMs.Length - 1) / 2].ToString("F1", CultureInfo.InvariantCulture)
            + " heapMiB=" + (heapAfter / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)
            + " wsMiB=" + (wsAfter / 1048576.0).ToString("F1", CultureInfo.InvariantCulture));
    }

    private sealed class UdpLoadClient
    {
        public readonly int Index;
        public readonly ClientIdentity Identity;
        public readonly EventBasedNetListener Listener = new EventBasedNetListener();
        public readonly NetManager Net;
        private readonly SecureTestHandshake _secure = new SecureTestHandshake();
        public NetPeer Peer;
        public uint AssignedNetId;
        public long PacketsReceived;
        public long BytesReceived;
        public bool Playing;
        private readonly string _worldId;
        private readonly string _templateSha;

        public UdpLoadClient(int index, ClientIdentity id, string worldId, string templateSha)
        {
            Index = index;
            Identity = id;
            _worldId = worldId;
            _templateSha = templateSha;
            Net = new NetManager(Listener, _secure.Layer)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 5,
                DisconnectTimeout = 45000,
                AutoRecycle = true,
            };
            Listener.PeerConnectedEvent += p =>
            {
                Peer = p;
                Send(new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = _worldId,
                    PlayerName = "udp-" + Index,
                    IdentityPubKey = Identity.PublicKey,
                }, DeliveryMethod.ReliableOrdered);
            };
            Listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
            {
                int avail = reader.AvailableBytes;
                PacketsReceived++;
                BytesReceived += avail;
                if (avail < 1) return;
                MsgType type = (MsgType)reader.GetByte();
                if (type == MsgType.SecureOffer) _secure.TryHandle(peer, Protocol.ReadBody(type, reader));
                else if (type == MsgType.HelloExtAck)
                {
                    var ack = new HelloExtAckMsg();
                    ack.Deserialize(reader);
                    _secure.TryHandle(peer, ack);
                    if (ack.Mode == 0)
                    {
                        byte[] sig = IdentityCrypto.Sign(Identity.PrivateKey,
                            IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, _worldId,
                                Identity.PublicKey, ack.ChallengeOrAck));
                        Send(new HelloExtMsg
                        {
                            ProtocolVersion = Protocol.Version,
                            RequestedMode = 1,
                            WorldId = _worldId,
                            PlayerName = "udp-" + Index,
                            IdentityPubKey = Identity.PublicKey,
                            AuthSignature = sig,
                            CachedTemplateSha256 = _templateSha,
                            ClientModApis = Array.Empty<ModRegistrationRecord>(),
                            Capabilities = Array.Empty<ModCapabilityEntry>(),
                        }, DeliveryMethod.ReliableOrdered);
                    }
                    else if (ack.Mode == 1 && ack.AssignedNetId != 0u)
                    {
                        AssignedNetId = ack.AssignedNetId;
                        Send(new TemplateRequestMsg
                        {
                            TemplateSha256 = _templateSha,
                            ResumeChunkIndex = -1,
                        }, DeliveryMethod.ReliableOrdered);
                    }
                }
                else if (type == MsgType.JoinBootstrapEnd)
                {
                    Send(new ClientBootstrapReadyMsg
                    {
                        SessionId = 0,
                        AppliedBaselineTick = 0,
                        SceneLoadOk = true,
                    }, DeliveryMethod.ReliableOrdered);
                }
                else if (type == MsgType.CatchUpBarrier)
                {
                    var barrier = new CatchUpBarrierMsg();
                    barrier.Deserialize(reader);
                    if (barrier.ChannelIndex == PeerExt.BulkStateChannel)
                    {
                        Send(new CatchUpAckMsg
                        {
                            SubscriptionId = barrier.SubscriptionId,
                            LastSeq = barrier.Seq,
                        }, DeliveryMethod.ReliableOrdered);
                        Playing = true;
                    }
                }
            };
        }

        public void Send(INetMessage msg, DeliveryMethod method)
        {
            if (Peer == null) return;
            NetDataWriter w = Protocol.Write(msg);
            Peer.Send(w, PeerExt.ChannelFor(msg.Type), method);
        }

        public void SendRaw(byte[] framed, byte channel, DeliveryMethod method)
        {
            if (Peer == null) return;
            Peer.Send(framed, 0, framed.Length, channel, method);
        }
    }

    // --load-perf-udp: only the real loopback scenario, long enough to compare two builds.
    private static int RunLoadPerfUdpOnly()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var (from, to) = SecurePair();
        var frame = new byte[1200 + SailwindCoop.Net.Secure.SecureSession.Overhead];
        const int rounds = 20000;
        Stopwatch clock = null;
        for (int i = -2000; i < rounds; i++)
        {
            if (i == 0) clock = Stopwatch.StartNew();
            int length = 1200;
            from.Seal(frame, ref length);
            Assert(to.TryOpen(frame, ref length) && length == 1200, "sealed frame did not open");
        }
        Console.WriteLine("SEAL+OPEN 1200 bytes: " + (clock.Elapsed.TotalMilliseconds * 1000.0 / rounds).ToString("F2") + " us");
        DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("sailwind-load-perf-udp-");
        try { RunLoadPerfUdpScenario(tempRoot.FullName, 32, 5000, 2, 240); }
        finally { tempRoot.Delete(true); }
        return 0;
    }

    private static void RunLoadPerfUdpScenario(string tempRoot, int players, int items, int bubbles, int udpTicks = 100)
    {
        string tag = "players=" + players + " items=" + items + " bubbles=" + bubbles;
        string worldDir = Path.Combine(tempRoot, "udp-world-" + players + "-" + items + "-" + bubbles);
        var cfg = new ServerConfig
        {
            WorldId = "udp-perf-" + players + "-" + items,
            BindAddress = "127.0.0.1",
            Port = 0,
            MaxClients = Math.Max(players, 16),
            UseRealStarterWorld = false,
            ShareMods = false,
            CheckpointIntervalSeconds = 3600,
            CheckpointKeepGenerations = 10,
            StoreIdleStarterBoatAfterDays = 0,
            PauseWhenEmpty = false,
        };
        using var transport = new LiteNetLibWorldTransport(2, 45000);
        Assert(transport.Start("127.0.0.1", 0, cfg.MaxClients), "udp-perf: failed to bind 127.0.0.1:0");
        int port = transport.BoundPort;
        using var host = new WorldServerHost(worldDir, transport, cfg);
        var udpLogs = new List<string>();
        host.LogSink = msg => { if (udpLogs.Count < 40) udpLogs.Add(msg); };
        var ids = new ClientIdentity[players];
        for (int i = 0; i < players; i++) ids[i] = IdentityCrypto.GenerateIdentity();
        var positions = new Vector3[players];
        SeedLoadPerfWorld(host, players, items, bubbles, ids, positions, out Vector3[] centers);

        var clients = new UdpLoadClient[players];
        try
        {
            // Connect in waves of 4 using real wall-clock timestamps so handshake timeouts stay accurate.
            const int waveSize = 4;
            var joinClock = Stopwatch.StartNew();
            long baseClockMs = host.ClockMs;
            for (int waveStart = 0; waveStart < players; waveStart += waveSize)
            {
                int waveEnd = Math.Min(players, waveStart + waveSize);
                for (int i = waveStart; i < waveEnd; i++)
                {
                    clients[i] = new UdpLoadClient(i, ids[i], cfg.WorldId, host.Checkpoints.TemplateSha256);
                    Assert(clients[i].Net.Start(), "udp-perf: client start failed");
                    clients[i].Net.Connect("127.0.0.1", port, LiteNetLibWorldTransport.ConnectionKey);
                }

                long waveDeadlineMs = joinClock.ElapsedMilliseconds + 15000;
                while (joinClock.ElapsedMilliseconds < waveDeadlineMs)
                {
                    transport.PollEvents();
                    host.Tick(baseClockMs + joinClock.ElapsedMilliseconds);
                    int playing = 0;
                    for (int i = 0; i < waveEnd; i++)
                    {
                        clients[i].Net.PollEvents();
                        if (clients[i].Playing) playing++;
                    }
                    if (playing == waveEnd && host.PlayingCount == waveEnd) break;
                    System.Threading.Thread.Sleep(5);
                }
                if (host.PlayingCount != waveEnd)
                {
                    foreach (string line in udpLogs) Console.WriteLine("  [udp-log] " + line);
                }
                Assert(host.PlayingCount == waveEnd, "udp-perf " + tag + ": only " + host.PlayingCount + "/" + waveEnd + " joined");
            }

            // Pre-frame wire packets (including MsgType byte) for real UDP sends.
            int bubbleCount = Math.Max(1, bubbles);
            var playerFrames = new byte[players][];
            for (int i = 0; i < players; i++)
            {
                playerFrames[i] = Protocol.Write(new PlayerStateMsg
                {
                    NetId = clients[i].AssignedNetId,
                    Tick = 1,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = positions[i],
                    Rot = Quaternion.identity,
                    HeadRot = Quaternion.identity,
                    HasLocalAnim = true,
                    MoveSpeed = 1f,
                }).CopyData();
                clients[i].SendRaw(playerFrames[i], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
            }

            // Pump a couple ticks so bubble clustering places all players and elects leaders.
            for (int k = 0; k < 10; k++)
            {
                transport.PollEvents();
                host.Tick(host.ClockMs + 50);
                for (int i = 0; i < players; i++) clients[i].Net.PollEvents();
                System.Threading.Thread.Sleep(10);
            }

            var leaderClientByGroup = new int[bubbleCount];
            for (int g = 0; g < bubbleCount; g++) leaderClientByGroup[g] = -1;
            for (int i = 0; i < players; i++)
            {
                if (host.Sessions.TryGetByNetId(clients[i].AssignedNetId, out WorldClientSession sess) && sess.Routing.IsBubbleLeader)
                    leaderClientByGroup[i % bubbleCount] = i;
            }
            for (int g = 0; g < bubbleCount; g++)
                Assert(leaderClientByGroup[g] >= 0, "udp-perf " + tag + ": missing leader for group " + g);

            var boatFrames = new byte[bubbleCount][];
            for (int g = 0; g < bubbleCount; g++)
            {
                boatFrames[g] = Protocol.Write(new BoatStateMsg
                {
                    NetId = (uint)(500 + g),
                    BoatIndex = (ushort)(g + 1),
                    Tick = 1,
                    RealPos = centers[g],
                    Rot = Quaternion.identity,
                    RealVel = new Vector3(2.5f, 0f, 0.5f),
                }).CopyData();
            }

            int activeItemsPerBubble = Math.Min(Math.Max(1, items / bubbleCount), 50);
            int sampleItems = Math.Min(items, activeItemsPerBubble * bubbleCount);
            var itemFrames = new byte[sampleItems][];
            for (int j = 0; j < sampleItems; j++)
            {
                uint itemId = (uint)(1000 + j);
                ItemRecord rec = host.Database.Items[itemId];
                itemFrames[j] = Protocol.Write(new ItemStateMsg
                {
                    Index = (ushort)(j & 0xFFFF),
                    InstanceId = (int)itemId,
                    PrefabIndex = rec.PrefabIndex,
                    Tick = 1,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = rec.LocalPos,
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                    HolderNetId = 0u,
                    Amount = 1f,
                    Health = 100f,
                    Sold = true,
                    CrateId = 0,
                    CargoPort = -1,
                    InventorySlot = -1,
                    Revision = 1u,
                }).CopyData();
            }

            var voiceMsg = new VoiceDataMsg { SpeakerNetId = 0, Sequence = 1, Flags = 0, Length = 120 };
            for (int b = 0; b < 120; b++) voiceMsg.Buffer[b] = (byte)(b * 5 + 3);
            byte[] voiceFrame = Protocol.Write(voiceMsg).CopyData();
            var speakerClients = new List<int>();
            for (int g = 0; g < bubbleCount; g++)
            {
                int membersInGroup = 0;
                for (int i = 0; i < players; i++) if (i % bubbleCount == g) membersInGroup++;
                int wanted = Math.Max(1, membersInGroup / 4);
                int added = 0;
                for (int i = 0; i < players && added < wanted; i++)
                {
                    if (i % bubbleCount == g) { speakerClients.Add(i); added++; }
                }
            }

            // Reset client counters and run 100 real-time 50 ms ticks (5 seconds at 20 TPS) over real UDP.
            for (int i = 0; i < players; i++)
            {
                clients[i].PacketsReceived = 0;
                clients[i].BytesReceived = 0;
            }
            TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            var serverTickMs = new double[udpTicks];
            var runSw = Stopwatch.StartNew();
            long simClock = host.ClockMs + 1000L;
            for (int t = 0; t < udpTicks; t++)
            {
                long targetMs = t * 50L;
                int voiceFramesThisTick = (t % 2 == 0) ? 2 : 3;
                for (int i = 0; i < players; i++)
                {
                    // This buffer includes the message type before NetId.
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(playerFrames[i].AsSpan(5), (uint)t + 1);
                    clients[i].SendRaw(playerFrames[i], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
                }
                for (int g = 0; g < bubbleCount; g++)
                    clients[leaderClientByGroup[g]].SendRaw(boatFrames[g], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
                for (int j = 0; j < sampleItems; j++)
                    clients[leaderClientByGroup[j % bubbleCount]].SendRaw(itemFrames[j], PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
                for (int s = 0; s < speakerClients.Count; s++)
                {
                    for (int vf = 0; vf < voiceFramesThisTick; vf++)
                        clients[speakerClients[s]].SendRaw(voiceFrame, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
                }

                // Wait slightly for loopback UDP delivery, then measure server PollEvents + Tick.
                while (runSw.ElapsedMilliseconds < targetMs + 25L)
                {
                    for (int i = 0; i < players; i++) clients[i].Net.PollEvents();
                    System.Threading.Thread.Sleep(1);
                }

                long s0 = Stopwatch.GetTimestamp();
                transport.PollEvents();
                host.Tick(simClock + t * 50L);
                serverTickMs[t] = Stopwatch.GetElapsedTime(s0).TotalMilliseconds;

                while (runSw.ElapsedMilliseconds < targetMs + 50L)
                {
                    for (int i = 0; i < players; i++) clients[i].Net.PollEvents();
                    System.Threading.Thread.Sleep(1);
                }
            }
            // Drain final client receives
            for (int d = 0; d < 10; d++)
            {
                for (int i = 0; i < players; i++) clients[i].Net.PollEvents();
                System.Threading.Thread.Sleep(5);
            }

            long totalClientPackets = 0;
            long totalClientBytes = 0;
            for (int i = 0; i < players; i++)
            {
                totalClientPackets += clients[i].PacketsReceived;
                totalClientBytes += clients[i].BytesReceived;
            }
            Array.Sort(serverTickMs);
            double p50 = serverTickMs[(udpTicks - 1) / 2];
            double p95 = LoadPerfPercentile(serverTickMs, .95);
            double max = serverTickMs[udpTicks - 1];
            double seconds = udpTicks * 0.05;
            double cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalMilliseconds;
            double rxWireMbps = ((totalClientBytes + totalClientPackets * 32.0) * 8.0) / (seconds * 1_000_000.0);
            LoadPerfMemory(out long heapBytes, out long wsBytes);
            Console.WriteLine("UDP-LOOPBACK " + tag
                + " bubbles=" + host.ActiveBubbleCount
                + " serverTickP50=" + p50.ToString("F3", CultureInfo.InvariantCulture) + "ms"
                + " p95=" + p95.ToString("F3", CultureInfo.InvariantCulture) + "ms"
                + " max=" + max.ToString("F3", CultureInfo.InvariantCulture) + "ms"
                + " cpuOfOneCore=" + (cpuMs / seconds / 10.0).ToString("F0", CultureInfo.InvariantCulture) + "%"
                + " clientRxPkts/s=" + (totalClientPackets / seconds).ToString("F0", CultureInfo.InvariantCulture)
                + " rxWireMbps=" + rxWireMbps.ToString("F2", CultureInfo.InvariantCulture)
                + " heap=" + (heapBytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + "MiB"
                + " ws=" + (wsBytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + "MiB");
        }
        finally
        {
            for (int i = 0; i < players; i++)
            {
                try { clients[i]?.Net?.Stop(); } catch { }
            }
        }
    }
}
