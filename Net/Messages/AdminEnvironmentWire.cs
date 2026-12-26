using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace SailwindCoop.Net
{
    // Bounded, versioned payloads. The diagnostic DTO deliberately has no
    // names, addresses, identities, paths, free text or mod/private player state.
    internal static class AdminEnvironmentWire
    {
        internal const int MaxMarks = 16;
        internal static byte[] Calendar(int day, float hour)
        {
            using var stream = new MemoryStream(8);
            using var writer = new BinaryWriter(stream);
            writer.Write(day); writer.Write(hour);
            return stream.ToArray();
        }

        internal static bool TryCalendar(byte[] bytes, out int day, out float hour)
        {
            day = 0; hour = 0;
            if (bytes == null || bytes.Length != 8) return false;
            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            day = reader.ReadInt32(); hour = reader.ReadSingle();
            return day >= 1 && day < int.MaxValue && !float.IsNaN(hour) && !float.IsInfinity(hour) && hour >= 0f && hour < 24f;
        }

        internal static byte[] ScopedStorm(float x, float y, float z, uint bubble, uint epoch)
        {
            using var stream = new MemoryStream(20);
            using var writer = new BinaryWriter(stream);
            writer.Write(x); writer.Write(y); writer.Write(z); writer.Write(bubble); writer.Write(epoch);
            return stream.ToArray();
        }

        internal static bool MatchesScopedStorm(byte[] payload, uint bubble, uint epoch, bool isLeader)
        {
            if (payload == null || payload.Length != 20 || !isLeader || bubble == 0 || epoch == 0) return false;
            using var reader = new BinaryReader(new MemoryStream(payload, false));
            for (int i = 0; i < 3; i++)
            {
                float value = reader.ReadSingle();
                if (float.IsNaN(value) || float.IsInfinity(value) || Math.Abs(value) > 2000000f) return false;
            }
            return reader.ReadUInt32() == bubble && reader.ReadUInt32() == epoch;
        }
        internal static byte[] EncodeEnvironment(AdminEnvironmentState state)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write((byte)1); writer.Write(state.Day); writer.Write(state.Hour);
            writer.Write(state.Paused); writer.Write(state.PauseRevision);
            writer.Write(state.SleepWarp); writer.Write(state.NativeMarket); writer.Write(state.StormAvailable);
            writer.Write(state.BubbleId); writer.Write(state.BubbleEpoch);
            return stream.ToArray();
        }

        internal static bool TryReadEnvironment(byte[] bytes, out AdminEnvironmentState state)
        {
            state = null;
            if (bytes == null || bytes.Length != 25) return false;
            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            if (reader.ReadByte() != 1) return false;
            int day = reader.ReadInt32(); float hour = reader.ReadSingle();
            byte paused = reader.ReadByte(); uint rev = reader.ReadUInt32();
            byte warp = reader.ReadByte(), market = reader.ReadByte(), storm = reader.ReadByte();
            uint bubble = reader.ReadUInt32(), epoch = reader.ReadUInt32();
            if (day < 1 || float.IsNaN(hour) || float.IsInfinity(hour) || hour < 0 || hour >= 24f ||
                paused > 1 || warp > 1 || market > 1 || storm > 1) return false;
            state = new AdminEnvironmentState(day, hour, paused != 0, rev, warp != 0, market != 0, storm != 0, bubble, epoch);
            return true;
        }

        internal static byte[] EncodeDiagnostic(AdminDiagnosticSnapshot data)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write((byte)1); writer.Write(data.CapturedUtcMs); writer.Write(data.Tick);
            writer.Write(data.Playing); writer.Write(data.Connected); writer.Write(data.Bubbles);
            writer.Write(data.Checkpoint); writer.Write(data.TickSamples); writer.Write(data.TickP95Ms);
            writer.Write(data.TickP99Ms); writer.Write(data.PollGapMaxMs); writer.Write(data.CheckpointBlockedMaxMs);
            writer.Write(data.JoinSamples); writer.Write(data.JoinP95Ms); writer.Write(data.CatchUpMessages);
            writer.Write((byte)data.Marks.Count);
            foreach (var mark in data.Marks)
            {
                writer.Write(mark.Sequence); writer.Write(mark.UtcMs); writer.Write(mark.Tick); writer.Write((byte)mark.Kind);
            }
            return stream.ToArray();
        }

        internal static bool TryReadDiagnostic(byte[] bytes, out AdminDiagnosticSnapshot data)
        {
            data = null;
            const int header = 102, row = 25;
            if (bytes == null || bytes.Length < header || bytes.Length > header + MaxMarks * row) return false;
            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            if (reader.ReadByte() != 1) return false;
            long time = reader.ReadInt64(), tick = reader.ReadInt64();
            int playing = reader.ReadInt32(), connected = reader.ReadInt32(), bubbles = reader.ReadInt32();
            long cp = reader.ReadInt64(), samples = reader.ReadInt64();
            double p95 = reader.ReadDouble(), p99 = reader.ReadDouble(), poll = reader.ReadDouble(), blocked = reader.ReadDouble();
            long joins = reader.ReadInt64(); double join95 = reader.ReadDouble(); long queue = reader.ReadInt64();
            int count = reader.ReadByte();
            if (count > MaxMarks || bytes.Length != header + count * row ||
                playing < 0 || connected < playing || bubbles < 0 || cp < 0 || tick < 0 || time < 0 ||
                samples < 0 || joins < 0 || queue < 0 || !Metric(p95) || !Metric(p99) ||
                !Metric(poll) || !Metric(blocked) || !Metric(join95)) return false;
            var marks = new List<AdminDiagnosticMark>(count);
            long previous = 0;
            for (int i = 0; i < count; i++)
            {
                long seq = reader.ReadInt64(), utc = reader.ReadInt64(), atTick = reader.ReadInt64();
                var kind = (AdminDiagnosticMarkKind)reader.ReadByte();
                if (seq <= previous || utc < 0 || atTick < 0 || !IsMark(kind)) return false;
                marks.Add(new AdminDiagnosticMark(seq, utc, atTick, kind)); previous = seq;
            }
            data = new AdminDiagnosticSnapshot(time, tick, playing, connected, bubbles, cp, samples, p95, p99, poll, blocked, joins, join95, queue, marks);
            return true;
        }

        private static bool Metric(double value) => value >= 0 && !double.IsInfinity(value) && !double.IsNaN(value);
        internal static bool IsMark(AdminDiagnosticMarkKind kind) => kind >= AdminDiagnosticMarkKind.Checkpoint && kind <= AdminDiagnosticMarkKind.TestEnd;
    }

    internal sealed class AdminEnvironmentState
    {
        internal readonly int Day;
        internal readonly float Hour;
        internal readonly bool Paused, SleepWarp, NativeMarket, StormAvailable;
        internal readonly uint PauseRevision, BubbleId, BubbleEpoch;
        internal AdminEnvironmentState(int day, float hour, bool paused, uint revision, bool warp, bool market, bool storm, uint bubble, uint epoch)
        {
            Day = day; Hour = hour; Paused = paused; PauseRevision = revision; SleepWarp = warp;
            NativeMarket = market; StormAvailable = storm; BubbleId = bubble; BubbleEpoch = epoch;
        }
    }

    internal enum AdminRecipeStep : byte { Pause = 1, Resume, AssertPaused, AssertRunning, MarkReproduction, MarkTestStart, MarkTestEnd }

    internal enum AdminDiagnosticMarkKind : byte { Checkpoint = 1, Reproduction, Network, Visual, TestStart, TestEnd }

    internal readonly struct AdminDiagnosticMark
    {
        internal readonly long Sequence, UtcMs, Tick;
        internal readonly AdminDiagnosticMarkKind Kind;
        internal AdminDiagnosticMark(long seq, long utc, long tick, AdminDiagnosticMarkKind kind)
        { Sequence = seq; UtcMs = utc; Tick = tick; Kind = kind; }
    }

    internal sealed class AdminDiagnosticSnapshot
    {
        internal readonly long CapturedUtcMs, Tick, Checkpoint, TickSamples, JoinSamples, CatchUpMessages;
        internal readonly int Playing, Connected, Bubbles;
        internal readonly double TickP95Ms, TickP99Ms, PollGapMaxMs, CheckpointBlockedMaxMs, JoinP95Ms;
        internal readonly ReadOnlyCollection<AdminDiagnosticMark> Marks;
        internal AdminDiagnosticSnapshot(long utc, long tick, int playing, int connected, int bubbles, long cp, long samples,
            double p95, double p99, double poll, double blocked, long joins, double join95, long queue,
            IEnumerable<AdminDiagnosticMark> marks)
        {
            CapturedUtcMs = utc; Tick = tick; Playing = playing; Connected = connected; Bubbles = bubbles;
            Checkpoint = cp; TickSamples = samples; TickP95Ms = p95; TickP99Ms = p99; PollGapMaxMs = poll;
            CheckpointBlockedMaxMs = blocked; JoinSamples = joins; JoinP95Ms = join95; CatchUpMessages = queue;
            Marks = new List<AdminDiagnosticMark>(marks).AsReadOnly();
        }

        internal AdminDiagnosticSnapshot WithMarks(IEnumerable<AdminDiagnosticMark> marks) =>
            new AdminDiagnosticSnapshot(CapturedUtcMs, Tick, Playing, Connected, Bubbles, Checkpoint, TickSamples,
                TickP95Ms, TickP99Ms, PollGapMaxMs, CheckpointBlockedMaxMs, JoinSamples, JoinP95Ms, CatchUpMessages, marks);
    }
}
