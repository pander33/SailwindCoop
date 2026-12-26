using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class PlayerPoseStreamTests
{
    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("R5 player pose survives a NetClock warmup step through NetTransform", () => Program.WithRuntimeAssembly(asm =>
        {
            var clock = new NetClock();
            var sender = new PlayerPoseSender();
            var receiver = new Receiver(asm);
            clock.OnReply(1000, 1500, 1500);
            long first = (long)Math.Round(1550 + clock.OffsetMs);
            sender.CaptureDue(1, 0, 0, 0.05f, out _);
            assert(sender.TrySend(true, 1.55f, first, out uint id, out long tick) && id == 1 && tick == 1800,
                "first capture did not use the initial offset");
            assert(receiver.Receive(id, tick, 1570, 1) && receiver.Read(1570) == 1, "initial pose missing");
            clock.OnReply(1580, 1590, 1600);
            long second = (long)Math.Round(1600 + clock.OffsetMs);
            assert(first == 1800 && second == 1600, "R5 did not reverse the raw clock");
            assert(sender.CaptureDue(1, 0, 0.05f, 0.05f, out _) &&
                sender.TrySend(true, 1.60f, second, out id, out tick) && id == 2 && tick == 1801,
                "sender failed to advance or accumulated future time");
            assert(receiver.Receive(id, tick, 1620, 2) && receiver.Count == 2 &&
                receiver.Read(1720) == 2, "fresh movement blocked past the normal 100 ms buffer");
            assert(sender.TrySend(true, 1.85f, 1850, out id, out tick) && tick == 1850,
                "sender remained ahead after the clock caught up");
        }));

        test("player pose send numbering follows idle policy, teleport epoch and connection lifetime", () =>
        {
            var sender = new PlayerPoseSender();
            assert(sender.CaptureDue(1, 0, 0, .05f, out bool reset) && reset &&
                sender.TrySend(false, 0, 100, out uint seq, out _) && seq == 1, "first pose suppressed");
            assert(sender.TrySend(true, .5f, 600, out seq, out _) && seq == 2 &&
                sender.TrySend(false, .89f, 990, out seq, out _) && seq == 3 &&
                !sender.TrySend(false, .95f, 1050, out _, out _), "did not reach idle suppression");
            assert(!sender.CaptureDue(1, 0, .01f, .05f, out _) && sender.CaptureDue(1, 7, 0, .05f, out reset) && reset &&
                sender.TrySend(false, .96f, 1050, out seq, out _) && seq == 4, "teleport did not force the next pose");
            sender.Suspend();
            assert(sender.CaptureDue(1, 7, 0, .05f, out reset) && reset &&
                sender.TrySend(false, .97f, 1060, out seq, out _) && seq == 5, "resume lost numbering or retained velocity");
            object boxed = sender;
            typeof(PlayerPoseSender).GetField("_sequence", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(boxed, uint.MaxValue);
            sender = (PlayerPoseSender)boxed;
            assert(sender.TrySend(true, 1, 1100, out seq, out _) && seq == 0, "sender skipped zero on wrap");
            assert(sender.CaptureDue(2, 0, 0, .05f, out reset) && reset &&
                sender.TrySend(false, 1, 10, out seq, out long tick) && seq == 1 && tick == 10,
                "new session retained its previous cadence, clock or sequence");
        });

        test("player pose reorder fills only unplayed holes and preserves latest support", () => Program.WithRuntimeAssembly(asm =>
        {
            var r = new Receiver(asm);
            assert(r.Receive(uint.MaxValue - 1, 100, 110, 1) && r.Receive(0, 200, 210, 3, boat: true),
                "loss or wrap blocked a fresh deck pose");
            assert(!r.Receive(uint.MaxValue, 150, 215, 2) && r.Count == 3 && r.OnDeck,
                "missing pose did not fill history or displaced the latest support");
            assert(!r.Receive(uint.MaxValue, 175, 216, 99) && !r.Receive(0, 300, 218, 99) &&
                !r.Receive(0x80000000u, 301, 219, 99) && r.Count == 3 && r.OnDeck, "duplicate or half-range mutated history");
            assert(r.Receive(1, 250, 260, 4) && !r.OnDeck && r.Read(410) == 4, "fresh disembark failed");
            r = new Receiver(asm);
            assert(r.Receive(0, 100, 110, 1) && r.Receive(2, 200, 210, 3), "zero first sequence failed");
            r.Prune(155);
            assert(!r.Receive(1, 150, 220, 2, boat: true) && r.Count == 2 && !r.OnDeck, "reopened a played transition");
        }));

        test("player pose sequence survives bubble departure and clears with the session", () => Program.WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Sync.PlayerSync", true);
            var sync = Activator.CreateInstance(type, Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetClock", true)));
            var sequences = (IDictionary)type.GetField("_lastPoseSequences", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(sync);
            sequences[88u] = 17u;
            type.GetMethod("RemoveRemote").Invoke(sync, new object[] { 88u });
            assert((uint)sequences[88u] == 17u, "old datagrams can recreate a departed avatar");
            // Session teardown destroys GameObjects via Unity's native API. Verify the call in the built IL.
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var clear = plugin.MainModule.GetType(type.FullName).Methods.Single(m => m.Name == "Clear");
            assert(clear.Body.Instructions.Any(i => i.Operand is Mono.Cecil.FieldReference field &&
                field.Name == "_lastPoseSequences" && i.Next.Operand is Mono.Cecil.MethodReference call &&
                call.Name == "Clear"), "a new world inherited remote sequence numbers");
        }));

        test("player pose reanchors clocks and teleports without treating silence as a clock jump", () => Program.WithRuntimeAssembly(asm =>
        {
            var r = new Receiver(asm);
            assert(r.Receive(1, 1000, 1010, 1) && r.Read(1010) == 1 &&
                r.Receive(50, 5000, 5010, 2) && r.Count == 2, "ordinary packet gap broke the stream");
            assert(r.Receive(51, 5050, 5060, 3, offset: -3000) && r.Count == 1 && r.Read(5160, -3000) == 3,
                "observer correction kept the old time base");
            assert(r.Receive(52, 5100, 5110, 4, offset: -3000, epoch: 1) && r.Count == 1 &&
                !r.Receive(51, 2100, 5120, 99, offset: -3000) && r.Read(5210, -3000) == 4,
                "old epoch was interpolated through teleport");
            assert(r.Receive(53, 2000, 5160, 5, epoch: 1) && r.Count == 1 && r.Read(5260) == 5,
                "forward clock step left playback stranded");
            assert(r.Receive(54, 5290, 5300, 6, epoch: 1) && r.Count == 1 &&
                r.Receive(55, 5340, 5350, 7, epoch: 1) && r.Read(5450) == 7,
                "sender clock recovery retained a large artificial delay");
        }));
    }

    // Exercise the built plugin's actual pose segments with no GameObject or native Unity calls.
    // SampleAt requires native Unity quaternion calls even to JIT on .NET Framework. Check
    // the playback deadline against the actual buffered endpoint before that native step.
    private sealed class Receiver
    {
        private readonly object _avatar;
        private readonly Type _message;
        private readonly MethodInfo _receive;
        private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

        internal Receiver(Assembly asm)
        {
            var player = asm.GetType("SailwindCoop.Sync.PlayerSync", true);
            _avatar = Activator.CreateInstance(player.GetNestedType("RemoteAvatar", BindingFlags.NonPublic));
            _message = asm.GetType("SailwindCoop.Net.PlayerStateMsg", true);
            _receive = player.GetMethod("TryBufferRemotePose", BindingFlags.NonPublic | BindingFlags.Static);
        }

        private object Field(string name) => _avatar.GetType().GetField(name).GetValue(_avatar);
        internal bool OnDeck => Field("LastPoseFrame").ToString() == "Boat";
        internal int Count => (int)Field("History").GetType().GetProperty("Count", Hidden).GetValue(Field("History"));
        internal void Prune(long tick) => Field("History").GetType().GetMethod("Prune", Hidden)
            .Invoke(Field("History"), new object[] { tick });

        internal bool Receive(uint sequence, long tick, long local, float x, bool boat = false, long offset = 0, uint epoch = 0)
        {
            var msg = Activator.CreateInstance(_message);
            void Set(string name, object value) => _message.GetField(name).SetValue(msg, value);
            Set("PoseSequence", sequence);
            Set("PoseEpoch", epoch);
            Set("Tick", tick);
            Set("Frame", Enum.Parse(_message.GetField("Frame").FieldType, boat ? "Boat" : "World"));
            Set("Pos", Activator.CreateInstance(_message.GetField("Pos").FieldType, x, 0f, 0f));
            Set("Rot", Activator.CreateInstance(_message.GetField("Rot").FieldType, 0f, 0f, 0f, 1f));
            return (bool)_receive.Invoke(null, new[] { _avatar, msg, (double)local, (double)local + offset });
        }

        internal float Read(long local, long offset = 0)
        {
            var playback = Field("Playback");
            double tick = (double)playback.GetType().GetMethod("AdvanceExact", Hidden)
                .Invoke(playback, new object[] { (double)local + offset, (double)local, 100f });
            var segments = (IList)Field("Poses");
            object segment = segments[segments.Count - 1];
            object net = segment.GetType().GetField("Net").GetValue(segment);
            var buffer = net.GetType().GetField("_buf", Hidden).GetValue(net);
            int count = (int)net.GetType().GetProperty("SampleCount").GetValue(net);
            object last = buffer.GetType().GetProperty("Item", Hidden).GetValue(buffer, new object[] { count - 1 });
            long end = (long)last.GetType().GetField("Tick").GetValue(last);
            if ((count > 1 || segments.Count > 1) && tick < end || Math.Abs(tick - end) > 100)
                throw new Exception($"playback at {tick} is not aligned with the endpoint at {end}");
            object pos = last.GetType().GetField("RealPos").GetValue(last);
            return (float)pos.GetType().GetField("x").GetValue(pos);
        }
    }
}
