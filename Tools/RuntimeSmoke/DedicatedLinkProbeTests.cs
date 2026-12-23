using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;

internal static class DedicatedLinkProbeTests
{
    private const long Start = 10000;
    private const long Join = 10;
    private const ulong Session = 20;

    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Dedicated checks retire each exact current TimeSync echo once, in send order", () =>
        {
            var window = new DedicatedLinkProbeWindow();
            for (long t = 0; t <= 6500; t += 250)
            {
                long now = Start + t;
                window.BeginPoll(now, Join, Session, eligible: true);
                if (t <= 3000 && t % 1000 == 0)
                    assert(window.RecordQueued(Join, Session, now) == (t >= 3000), "warmup admitted a check");
                if (t == 3000)
                {
                    assert(!window.RecordQueued(Join, Session, now), "same queued stamp counted twice");
                    assert(!window.RecordReply(Join, Session, Start + 1000, now), "warmup echo found a pending match");
                }
                if (t == 4000)
                    assert(window.RecordQueued(Join, Session, now), "second periodic check was not admitted");
                if (t == 4250)
                {
                    assert(!window.RecordReply(Join + 1, Session, Start + 4000, now), "different join ticket accepted");
                    assert(!window.RecordReply(Join, Session + 1, Start + 4000, now), "different live session accepted");
                    assert(!window.RecordReply(Join, Session, Start + 4001, now), "unknown echo accepted");
                    assert(!window.RecordReply(Join, Session, Start + 4500, now), "future echo accepted");
                    assert(window.RecordReply(Join, Session, Start + 4000, now), "newer response did not match first");
                    assert(!window.RecordReply(Join, Session, Start + 4000, now), "duplicate response accepted");
                    assert(window.Status.Checked == 0, "early successful response biased the incomplete denominator");
                }
                if (t == 4500)
                    assert(window.RecordReply(Join, Session, Start + 3000, now), "late but timely out-of-order echo ignored");
                if (t == 5500)
                    assert(window.Status.Checked == 1 && window.Status.Unanswered == 0, "first check did not mature on time");
            }
            assert(window.Status.Checked == 2 && window.Status.Unanswered == 0 && !window.Status.Degraded,
                "timely echoes were not counted once each");
        });

        test("Dedicated check warning waits for a full window and clears after good checks arrive", () =>
        {
            var window = new DedicatedLinkProbeWindow();
            FeedUntil(window, 18500, firstThreeMissing: true, assert, (t, status) =>
            {
                if (t == 5500)
                {
                    assert(!window.RecordReply(Join, Session, Start + 3000, Start + t), "deadline-expired echo accepted");
                    assert(status.Checked == 1 && status.Unanswered == 1, "an unanswered check did not mature exactly at its deadline");
                }
                if (t == 16250) assert(status.Checked == 11 && !status.Degraded, "warning before twelve completed checks");
                if (t == 16500) assert(status.Checked == 12 && status.Unanswered == 3 && status.Degraded,
                    "three unanswered checks did not warn");
                if (t == 17500) assert(status.Checked == 12 && status.Unanswered == 2 && status.Degraded,
                    "two unanswered checks did not retain the warning");
                if (t == 18500) assert(status.Checked == 12 && status.Unanswered == 1 && !status.Degraded,
                    "one unanswered check did not clear the warning");
            });
        });

        test("Dedicated checks discard evidence across unready frames, poll stalls and session boundaries", () =>
        {
            var stalled = new DedicatedLinkProbeWindow();
            var paused = new DedicatedLinkProbeWindow();
            var rejoined = new DedicatedLinkProbeWindow();
            var newSession = new DedicatedLinkProbeWindow();
            var disconnected = new DedicatedLinkProbeWindow();
            foreach (var window in new[] { stalled, paused, rejoined, newSession, disconnected })
            {
                FeedUntil(window, 16500, firstThreeMissing: true, assert);
                assert(window.Status.Degraded, "fixture failed to establish a warning before reset");
            }
            long edge = Start + 17501;
            stalled.BeginPoll(edge, Join, Session, eligible: true);
            paused.BeginPoll(Start + 16750, Join, Session, eligible: false);
            rejoined.BeginPoll(Start + 16750, Join + 1, Session, eligible: true);
            newSession.BeginPoll(Start + 16750, Join, Session + 1, eligible: true);
            disconnected.Reset();

            foreach (var window in new[] { stalled, paused, rejoined, newSession, disconnected })
                assert(window.Status.Checked == 0 && window.Status.Unanswered == 0 && !window.Status.Degraded,
                    "old warning survived a fresh observing epoch");

            assert(!stalled.RecordReply(Join, Session, Start + 16000, edge), "post-stall reply from an old window accepted");
            assert(!paused.RecordQueued(Join, Session, Start + 16750), "counted an unchecked pause send");
            paused.BeginPoll(Start + 17000, Join, Session, eligible: true);
            assert(!paused.RecordQueued(Join, Session, Start + 17000), "resume skipped warmup");
            assert(!rejoined.RecordReply(Join + 1, Session, Start + 16000, Start + 16750),
                "old echo was relabelled as part of the current attempt");
            assert(!newSession.RecordReply(Join, Session + 1, Start + 16000, Start + 16750),
                "previous session evidence carried into a new session");
            assert(!disconnected.RecordReply(Join, Session, Start + 16000, Start + 16750),
                "recorded a reply after teardown");

            for (long t = 17250; t <= 20000; t += 250)
                paused.BeginPoll(Start + t, Join, Session, eligible: true);
            assert(paused.RecordQueued(Join, Session, Start + 20000), "same-session recovery did not start a new window");
        });

        test("Dedicated check window bounds pending sends and forgets stale completed evidence", () =>
        {
            var window = new DedicatedLinkProbeWindow();
            for (long t = 0; t <= 3000; t += 250)
                window.BeginPoll(Start + t, Join, Session, eligible: true);
            for (long i = 0; i < 10; i++)
                assert(window.RecordQueued(Join, Session, Start + 3000 + i) == (i < 8), "too many pending checks admitted");
            for (long t = 3250; t <= 5500; t += 250)
                window.BeginPoll(Start + t, Join, Session, eligible: true);
            assert(window.Status.Checked == 1, "incomplete probes were counted");
            assert(window.RecordQueued(Join, Session, Start + 5500), "matured check did not free a pending slot");
            for (long t = 5750; t <= 8000; t += 250)
                window.BeginPoll(Start + t, Join, Session, eligible: true);
            assert(window.Status.Checked == 9 && window.Status.Unanswered == 9 && !window.Status.Degraded,
                "rejected or incomplete probes altered the denominator");
            for (long t = 8250; t <= 28000; t += 250)
                window.BeginPoll(Start + t, Join, Session, eligible: true);
            assert(window.Status.Checked == 0 && window.Status.Unanswered == 0 && !window.Status.Degraded,
                "stale evidence was retained without periodic sends");
        });

        test("Dedicated HUD reports checks, keeps RTT and silence, and never inherits Classic loss", () =>
        {
            var mon = new LinkHealthMonitor();
            mon.Advance(0.0, true, 50.0, 10f, 100, 0, false, "host", 1);
            mon.Advance(4.1, true, 50.0, 10f, 112, 6, false, "host", 1);
            assert(mon.Issue == LinkIssueKind.PacketLoss && mon.TryTakeToast(out _), "Classic warning changed");

            mon.AdvanceDedicated(4.5, true, 350.0, 10f, false, "server", default);
            assert(mon.Issue == LinkIssueKind.None, "Classic ACK gaps remained active in Dedicated");
            mon.AdvanceDedicated(7.0, true, 350.0, 10f, false, "server", default);
            assert(mon.Issue == LinkIssueKind.HighPing && mon.TryTakeToast(out _), "Dedicated RTT no longer warns");

            var checks = new DedicatedProbeStatus(12, 3, degraded: true);
            mon.AdvanceDedicated(7.5, true, 350.0, 3000f, false, "server", checks);
            assert(mon.Issue == LinkIssueKind.HostSilent && mon.TryTakeToast(out _), "silence lost priority");
            mon.AdvanceDedicated(8.0, true, 50.0, 10f, false, "server", checks);
            assert(mon.Issue == LinkIssueKind.UnansweredServerChecks && mon.Metric == 3 &&
                mon.TryTakeToast(out string toast) && toast == "Server checks unanswered: 3/12", "misleading Dedicated text");
            mon.AdvanceDedicated(8.1, true, 50.0, 10f, false, "server", new DedicatedProbeStatus(12, 2, degraded: true));
            assert(mon.FormatBadge("server") == "Server checks unanswered: 2/12" && !mon.TryTakeToast(out _),
                "live badge or toast hysteresis broke");
            mon.AdvanceDedicated(8.2, true, 50.0, 10f, true, "server", checks);
            assert(mon.Issue == LinkIssueKind.None && !mon.TryTakeToast(out _), "loading did not suppress the banner");
        });

        test("Dedicated sampling follows the live poll, queued periodic TimeSync and current server receive paths", () =>
        {
            using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var session = assembly.MainModule.Types.Single(type => type.Name == "DedicatedClientSession");
            var coop = assembly.MainModule.Types.Single(type => type.Name == "CoopBehaviour");
            MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(method => method.Name == name);
            int CallIndex(MethodDefinition method, string name, string declaringType = null) =>
                method.Body.Instructions.ToList().FindIndex(ins => ins.Operand is MethodReference call && call.Name == name &&
                    (declaringType == null || call.DeclaringType.Name == declaringType));

            bool References(MethodDefinition method, string name) =>
                method.Body.Instructions.Any(ins => ins.Operand is FieldReference field && field.Name == name);

            var poll = Find(session, "PollAndTick");
            var send = Find(session, "Send");
            var hello = Find(session, "HandleHelloExtAck");
            var handler = Find(session, "HandleMessage");
            var receiver = session.Methods.Single(method => method.Name.EndsWith(".OnNetworkReceive", StringComparison.Ordinal));
            var update = Find(coop, "Update");
            int prePoll = CallIndex(poll, "BeginPoll", "DedicatedLinkProbeWindow");
            int networkPoll = CallIndex(poll, "PollEvents", "NetManager");
            int queued = CallIndex(send, "RecordQueued", "DedicatedLinkProbeWindow");
            int realSend = CallIndex(send, "Send", "PeerExt");
            var sendOps = send.Body.Instructions.ToList();
            int checkIdentity = sendOps.FindIndex(ins => ins.Operand is FieldReference field &&
                field.Name == "_periodicTimeSync" &&
                (ins.Next.OpCode.Code == Code.Bne_Un_S || ins.Next.OpCode.Code == Code.Bne_Un ||
                    ins.Next.Operand is MethodReference call && call.Name == "ReferenceEquals"));
            assert(prePoll >= 0 && prePoll < networkPoll && CallIndex(poll, "get_LinkWarningsSuspended", "CoopBehaviour") >= 0 &&
                poll.Body.Instructions.Any(ins => ins.Operand is FieldReference field && field.Name == "_joinCommitted"),
                "probe reset/warmup was not gated before events were polled");
            assert(realSend >= 0 && queued > realSend && CallIndex(poll, "Send", "DedicatedClientSession") > networkPoll &&
                References(poll, "_periodicTimeSync") && References(send, "_periodicTimeSync") &&
                checkIdentity > realSend && checkIdentity < queued &&
                CallIndex(hello, "Send", "DedicatedClientSession") >= 0 && !References(hello, "_periodicTimeSync"),
                "bootstrap sync was counted or a suppressed send became a check");
            assert(CallIndex(receiver, "IsServerPeer", "DedicatedClientSession") >= 0 &&
                CallIndex(handler, "RecordReply", "DedicatedLinkProbeWindow") >= 0 &&
                CallIndex(handler, "OnReply", "NetClock") >= 0 &&
                CallIndex(Find(session, "StopCore"), "Reset", "DedicatedLinkProbeWindow") >= 0,
                "the current session fence or independent RTT handler was lost");
            assert(CallIndex(update, "AdvanceDedicated", "LinkHealthMonitor") >= 0 &&
                CallIndex(update, "SampleTrafficStats", "DedicatedClientSession") < 0 &&
                CallIndex(update, "SampleTrafficStats", "CoopNet") < 0 &&
                CallIndex(update, "BroadcastRosterIfChanged", "CoopNet") < 0 &&
                CallIndex(update, "Advance", "LinkHealthMonitor") < 0,
                "link health and roster updates must not use the retired Classic session");
        });
    }

    private static void FeedUntil(DedicatedLinkProbeWindow window, long through, bool firstThreeMissing,
        Action<bool, string> assert, Action<long, DedicatedProbeStatus> visit = null)
    {
        for (long t = 0; t <= through; t += 250)
        {
            long now = Start + t;
            window.BeginPoll(now, Join, Session, eligible: true);
            if (t >= 3000 && t % 1000 == 0)
                assert(window.RecordQueued(Join, Session, now), "periodic check was skipped");
            if (t >= 3250 && t % 1000 == 250 && (!firstThreeMissing || t >= 6250))
                assert(window.RecordReply(Join, Session, now - 250, now), "periodic echo did not match");
            visit?.Invoke(t, window.Status);
        }
    }
}
