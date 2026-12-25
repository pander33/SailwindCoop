using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class DedicatedProtocol143Tests
    {
        internal static void Run(List<string> failures)
        {
            void Assert(bool check, string error)
            {
                if (!check) failures.Add("Dedicated 143: " + error);
            }

            INetMessage Decode(byte[] packet)
                => Protocol.ReadBody((MsgType)packet[0], new NetDataReader(packet, 1, packet.Length));

            Assert(Protocol.CanJoinAdvertised(146, worldServer: true) && !Protocol.CanJoinAdvertised(145, worldServer: true) &&
                !Protocol.CanJoinAdvertised(146, worldServer: false) && !Protocol.CanJoinAdvertised(145, worldServer: false),
                "only a WorldServer of this version can be joined");
            var probe = new HelloExtMsg
            {
                ProtocolVersion = 142,
                RequestedMode = 0,
                PlayerName = "sailor",
                SupportsInteractiveSpawn = true,
            };
            byte[] oldProbe = Protocol.Write(probe).CopyData();
            probe.ProtocolVersion = 143;
            byte[] newProbe = Protocol.Write(probe).CopyData();
            Assert(oldProbe.Length == newProbe.Length && oldProbe.Skip(5).SequenceEqual(newProbe.Skip(5)),
                "initial 143 probe must be readable by the 142 version-mismatch gate");
            Assert((Decode(oldProbe) as HelloExtMsg)?.ProtocolVersion == 142 &&
                   (Decode(newProbe) as HelloExtMsg)?.ProtocolVersion == 143,
                "both probe frames must decode before admission policy");

            probe.RequestedMode = 1;
            probe.Passcode = "synthetic-ключ";
            var auth = Decode(Protocol.Write(probe).CopyData()) as HelloExtMsg;
            Assert(auth != null && auth.Passcode == probe.Passcode && auth.SteamTicketOpt.Length == 0,
                "signed hello must keep passcode and Steam evidence separate");
            byte[] ordinary = Protocol.Write(probe).CopyData();
            probe.CargoProviderAssembly = new string('a', 64);
            probe.CargoProviderSettings = new string('b', 64);
            Assert(ordinary.SequenceEqual(Protocol.Write(probe).CopyData()), "ordinary auth emits no pilot bytes");
            probe.RequestedMode |= HelloExtMsg.ModeFlagCargoPriceGrid;
            byte[] pilot = Protocol.Write(probe).CopyData();
            var proof = Decode(pilot) as HelloExtMsg;
            Assert(proof?.CargoProviderAssembly == probe.CargoProviderAssembly && proof.CargoProviderSettings == probe.CargoProviderSettings &&
                proof.Passcode == probe.Passcode, "negotiated proof round-trips separately from authentication");
            bool rejectedTruncatedProof = false;
            try { rejectedTruncatedProof = Decode(pilot.Take(pilot.Length - 1).ToArray()) == null; }
            catch (Exception) { rejectedTruncatedProof = true; }
            Assert(rejectedTruncatedProof, "truncated pilot proof does not decode as a valid hello");

            var challenge = Decode(Protocol.Write(new HelloExtAckMsg { Mode = 0, WorldEpoch = 5 }).CopyData()) as HelloExtAckMsg;
            var joined = Decode(Protocol.Write(new HelloExtAckMsg { Mode = 1, WorldEpoch = 5 }).CopyData()) as HelloExtAckMsg;
            Assert(challenge != null && challenge.WorldEpoch == 0UL && joined != null && joined.WorldEpoch == 5UL,
                "epoch belongs only to the authenticated acknowledgement");

            var roster = Decode(Protocol.Write(new CrewRosterStateMsg
            {
                OnlinePlayers = new[]
                {
                    new OnlinePlayerEntryDto { PlayerId = Guid.NewGuid(), PingMs = 57 },
                    new OnlinePlayerEntryDto { PlayerId = Guid.NewGuid() },
                },
            }).CopyData()) as CrewRosterStateMsg;
            Assert(roster?.OnlinePlayers?.Length == 2 && roster.OnlinePlayers[0].PingMs == 57 &&
                roster.OnlinePlayers[1].PingMs == OnlinePlayerEntryDto.UnknownPing,
                "both measured and unknown roster ping must round-trip");
        }
    }
}
