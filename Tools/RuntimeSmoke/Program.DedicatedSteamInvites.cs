using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunDedicatedSteamInviteTests()
    {
        Test("Dedicated Steam public endpoint only; same invite link for warm and cold joins", () =>
        {
            bool Link(string raw, out string link) => DedicatedSteamInviteState.TryFormatPublicConnect(raw, 7777, 143, out link);

            Assert(Link(" play.example ", out var normal) && normal == "+sailwind_coop_join srv:play.example:7777",
                "a public DNS endpoint uses the connected UDP port when the config omits a port");
            Assert(Link("play.example:8888", out var alternate) && alternate.EndsWith(":8888"), "valid explicit port");
            Assert(Link("2001:db8::44", out var v6) && v6.EndsWith("[2001:db8::44]:7777"), "bare global-unicast IPv6");
            Assert(Link("[2001:db8::44]:9999", out var bracketed) && bracketed.EndsWith("]:9999"), "IPv6 port override");
            Assert(SteamJoinLink.TryParseTarget(normal, out var warm) &&
                   SteamJoinLink.TryParseTarget(new[] { "Sailwind.exe", "+sailwind_coop_join", "srv:play.example:7777" }, out var cold) &&
                   warm.Kind == JoinLinkTargetKind.DedicatedServer && cold.Kind == warm.Kind &&
                   cold.Host == warm.Host && cold.Port == warm.Port, "accepted Steam invite has the same target warm and cold");

            foreach (string value in new[] {
                null, "", "localhost", "localhost.", "server.local", "server.internal", "127.0.0.1",
                "0.0.0.0", "192.168.1.1", "10.0.0.1", "100.64.0.1", "169.254.1.1", "172.16.0.1",
                "::", "::1", "fd00::4", "::ffff:192.168.1.1", "ff00::1", "fe80::1%12",
                "play.example:0", "play.example:65536", "play.example:wxyz", "play.example:7777 extra",
                "play.example:7777\u0000", "play.example:7777\t", "play.example:7777?passcode=test",
                "user:secret@play.example", "https://play.example", "[play.example]:8888", "[2001:db8::44",
                "steam:76561198000000000", string.Join(".", Enumerable.Repeat(new string('a', 60), 4))
            })
            {
                // A surrounding ASCII space is intentionally accepted, but controls never are.
                Assert(!Link(value, out _), "malformed, private or oversized endpoint accepted: " + value);
            }
        });

        Test("Dedicated Steam retries are bounded, rearm explicitly, and publish when Steam appears later", () =>
        {
            var state = new DedicatedSteamInviteState();
            int inits = 0, publishes = 0;
            bool initialized = false, acceptPublish = false;
            bool Init() { inits++; return initialized; }
            bool Publish(DedicatedSteamInviteSnapshot shot) { publishes++; return acceptPublish; }
            state.Arm(false, "play.example", 7777, 143);
            state.Tick(0f, false, Init, Publish);
            Assert(state.Current == null && inits == 0, "opt-out must never initialize Steam");
            state.Arm(true, "play.example", 7777, 143);
            foreach (float now in new[] { 0f, 0.1f, 1f, 2f, 5f, 6f, 13f, 14f, 40f, 60f })
                state.Tick(now, false, Init, Publish);
            Assert(inits == 4 && publishes == 0, "consecutive Steam init failures must back off and stop");
            Assert(state.RetryInit(61f) && !state.RetryInit(61.5f), "explicit user retry restarts the init budget with its own cooldown");
            state.Tick(61f, false, Init, Publish);
            Assert(inits == 5 && publishes == 0, "explicit retry attempts Steam immediately");
            initialized = true;
            state.Tick(61.5f, true, Init, Publish);
            state.Tick(62f, true, Init, Publish);
            Assert(publishes == 1, "late external Steam initialization publishes without waiting for the init retry");
            acceptPublish = true;
            state.Tick(66.5f, true, Init, Publish);
            state.Tick(70f, true, Init, Publish);
            Assert(publishes == 2, "failed writes retry at a bounded interval; successful presence does not spam");
        });

        Test("Dedicated Steam session snapshot and presence lease reject stale selections and late clears", () =>
        {
            var state = new DedicatedSteamInviteState();
            var lease = new DedicatedSteamPresenceLease();
            state.Arm(true, "play.example", 7777, 143);
            DedicatedSteamInviteSnapshot first = state.Current;
            lease.Claim(first);
            bool invalidatedBeforeClear = false;
            state.Release(old =>
            {
                invalidatedBeforeClear = old == first && !state.IsCurrent(old) && lease.Release(old);
            });
            Assert(invalidatedBeforeClear && lease.ClearPending, "disconnect must invalidate an invite before cleanup");
            state.Arm(true, "play.example", 7777, 143);
            DedicatedSteamInviteSnapshot next = state.Current;
            lease.Claim(next);
            Assert(state.IsCurrent(next) && !state.IsCurrent(first) && !lease.Release(first) && !lease.ClearPending,
                "same endpoint after reconnect must still reject an old picker and an old clear");
            lease.Invalidate(); // New Classic/Embedded presence supersedes the shared Steam keys.
            Assert(!lease.Release(next) && !lease.HasOwner && !lease.ClearPending, "old Dedicated disconnect must not clear Classic");
        });

        Test("Dedicated Steam session and transport use the intended production hooks", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                MethodDefinition Find(string name, string method) => plugin.MainModule.Types
                    .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
                bool Calls(MethodDefinition m, string type, string name) =>
                    m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);

                Assert(Calls(Find("DedicatedClientSession", "HandleHelloExtAck"), "DedicatedClientSession", "ArmSteamInvite") &&
                       Calls(Find("DedicatedClientSession", "PollAndTick"), "DedicatedClientSession", "TickSteamInvite") &&
                       Calls(Find("DedicatedClientSession", "Stop"), "DedicatedClientSession", "StopCore") &&
                       Calls(Find("DedicatedClientSession", "EndLink"), "DedicatedClientSession", "StopCore") &&
                       Calls(Find("DedicatedClientSession", "StopCore"), "DedicatedClientSession", "ReleaseSteamInvite"),
                    "authentication must arm, active runtime must retry, disconnect must release the current invite");
                Assert(Calls(Find("DedicatedClientSession", "TrySendSteamInvite"), "DedicatedClientSession", "ValidateSteamInvite") &&
                       Calls(Find("SteamNative", "SendDedicatedInvite"), "Friend", "get_IsFriend") &&
                       Calls(Find("SteamNative", "SendDedicatedInvite"), "Friend", "InviteToGame"),
                    "the send path must recheck the selected session and Steam friend before a single native invite");
                Assert(Calls(Find("SteamNative", "OnJoinRequested"), "SteamJoinLink", "TryParseTarget") &&
                       Calls(Find("CoopBehaviour", "TickSteamJoin"), "Environment", "GetCommandLineArgs") &&

                       Calls(Find("CoopBehaviour", "TickSteamJoin"), "CoopBehaviour", "StartDedicatedClientSession"),
                    "warm callback and cold launch must route the dedicated token through normal join");
                var session = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
                Assert(session.Fields.All(f => f.FieldType.Name != "DatagramTunnel") &&
                       session.Methods.SelectMany(m => m.Parameters).All(p => p.ParameterType.Name != "DatagramTunnel") &&
                       !Calls(Find("DedicatedClientSession", "ConnectSteam"), "DedicatedClientSession", "ConnectCore") &&
                       Calls(Find("CoopBehaviour", "Update"), "SteamLink", "Tick") &&
                       !Calls(Find("CoopBehaviour", "Update"), "CoopNet", "PollEvents") &&
                       Calls(Find("CoopBehaviour", "Update"), "DedicatedClientSession", "PollAndTick"),
                    "client game traffic has no Steam relay; the regular runtime still pumps Steam invitations");
            }
        });
    }
}
