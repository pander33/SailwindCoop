using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestFastSleep157Wire(List<string> failures)
        {
            INetMessage RoundTrip(INetMessage msg)
            {
                var w = Protocol.Write(msg);
                var r = new NetDataReader(w.Data, 1, w.Length);
                return Protocol.ReadBody((MsgType)w.Data[0], r);
            }

            // WorldClockStateMsg with explicit SeaPhysics and Timeskip modes round-trips.
            foreach (var mode in new[] { SleepWarpMode.SeaPhysics, SleepWarpMode.Timeskip })
            {
                var clock = new WorldClockStateMsg
                {
                    ServerLogicClockMs = 99999L,
                    GameDay = 42,
                    GlobalTimeOfDay = 8.5f,
                    TimeScale = mode == SleepWarpMode.SeaPhysics ? 16f : 144f,
                    WarpActive = true,
                    SleepingCount = 2,
                    EligibleCount = 2,
                    AfkCount = 0,
                    WarpMode = mode,
                };
                var read = RoundTrip(clock) as WorldClockStateMsg;
                if (read == null || read.WarpMode != mode || !read.WarpActive || Math.Abs(read.TimeScale - clock.TimeScale) > 0.001f)
                    failures.Add("WorldClockStateMsg WarpMode round-trip failed for " + mode);
            }

            // Reject invalid WarpMode > 2 and WarpActive/WarpMode mismatch on wire.
            var baseClock = Protocol.Write(new WorldClockStateMsg
            {
                ServerLogicClockMs = 100L, GameDay = 1, GlobalTimeOfDay = 6f, TimeScale = 1f, WarpActive = false,
            }).CopyData();

            void CheckBadClock(bool warpActive, byte rawMode, string label)
            {
                var w = new NetDataWriter();
                w.Put(100L); w.Put(1); w.Put(6f); w.Put(warpActive ? 16f : 1f);
                w.Put(warpActive); w.Put((byte)1); w.Put((byte)1); w.Put((byte)0); w.Put(rawMode);
                if (Protocol.ReadBody(MsgType.WorldClockState, new NetDataReader(w.Data, 0, w.Length)) != null)
                    failures.Add("WorldClockStateMsg accepted " + label);
            }
            CheckBadClock(true, 3, "unknown WarpMode=3");
            CheckBadClock(false, (byte)SleepWarpMode.SeaPhysics, "WarpActive=false with WarpMode=SeaPhysics");
            CheckBadClock(true, (byte)SleepWarpMode.None, "WarpActive=true with explicit WarpMode=None trailer");
            CheckBadClock(false, (byte)SleepWarpMode.None, "non-canonical WarpActive=false with explicit 0x00 trailer");

            // Extra trailing bytes rejected.
            var extraClock = new NetDataWriter();
            extraClock.Put(100L); extraClock.Put(1); extraClock.Put(6f); extraClock.Put(16f);
            extraClock.Put(true); extraClock.Put((byte)1); extraClock.Put((byte)1); extraClock.Put((byte)0);
            extraClock.Put((byte)1); extraClock.Put((byte)0);
            if (Protocol.ReadBody(MsgType.WorldClockState, new NetDataReader(extraClock.Data, 0, extraClock.Length)) != null)
                failures.Add("WorldClockStateMsg accepted extra trailing bytes");

            // SleepPresenceMsg with full pacing telemetry trailer round-trips.
            var pres = new SleepPresenceMsg
            {
                Flags = (byte)(SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.BlackoutReady),
                MaxSupportedSeaRate = 16,
                SustainableSeaRate = 12,
                ProximityCapRate = 8,
                HazardFlags = (byte)(SleepPresenceMsg.HazardNearLand | SleepPresenceMsg.HazardRenderSheddingActive),
            };
            var presRead = RoundTrip(pres) as SleepPresenceMsg;
            if (presRead == null || presRead.Flags != pres.Flags ||
                presRead.MaxSupportedSeaRate != 16 || presRead.SustainableSeaRate != 12 ||
                presRead.ProximityCapRate != 8 || presRead.HazardFlags != pres.HazardFlags)
                failures.Add("SleepPresenceMsg telemetry round-trip failed");

            // Partial telemetry trailer (1..3 extra bytes) must be rejected.
            for (int extra = 1; extra <= 3; extra++)
            {
                var w = new NetDataWriter();
                w.Put(pres.Flags);
                for (int i = 0; i < extra; i++) w.Put((byte)8);
                if (Protocol.ReadBody(MsgType.SleepPresence, new NetDataReader(w.Data, 0, w.Length)) != null)
                    failures.Add("SleepPresenceMsg accepted partial telemetry trailer of " + extra + " bytes");
            }

            // Out-of-bounds sea rates (> 64), non-canonical all-zero trailer, and undefined hazard bits must be rejected.
            foreach (var bad in new[]
            {
                new byte[] { 65, 8, 8, 0 },
                new byte[] { 16, 65, 8, 0 },
                new byte[] { 16, 8, 65, 0 },
                new byte[] { 0, 0, 0, 0 },
                new byte[] { 16, 8, 8, 64 },
                new byte[] { 16, 8, 8, 128 },
            })
            {
                var w = new NetDataWriter();
                w.Put(pres.Flags);
                for (int i = 0; i < bad.Length; i++) w.Put(bad[i]);
                if (Protocol.ReadBody(MsgType.SleepPresence, new NetDataReader(w.Data, 0, w.Length)) != null)
                    failures.Add("SleepPresenceMsg accepted invalid telemetry bytes: " + string.Join(",", bad));
            }
        }
    }
}
