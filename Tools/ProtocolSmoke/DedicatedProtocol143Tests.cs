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

            Assert(Protocol.CanJoinAdvertised(164, worldServer: true) && !Protocol.CanJoinAdvertised(163, worldServer: true) && !Protocol.CanJoinAdvertised(162, worldServer: true) && !Protocol.CanJoinAdvertised(161, worldServer: true) &&
                !Protocol.CanJoinAdvertised(164, worldServer: false) && !Protocol.CanJoinAdvertised(163, worldServer: false) && !Protocol.CanJoinAdvertised(162, worldServer: false) && !Protocol.CanJoinAdvertised(161, worldServer: false),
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
                PassOutRecoverToPort = true,
                OnlinePlayers = new[]
                {
                    new OnlinePlayerEntryDto { PlayerId = Guid.NewGuid(), PingMs = 57 },
                    new OnlinePlayerEntryDto { PlayerId = Guid.NewGuid() },
                },
            }).CopyData()) as CrewRosterStateMsg;
            Assert(roster?.OnlinePlayers?.Length == 2 && roster.OnlinePlayers[0].PingMs == 57 &&
                roster.OnlinePlayers[1].PingMs == OnlinePlayerEntryDto.UnknownPing &&
                roster.PassOutRecoverToPort,
                "both measured and unknown roster ping and PassOutRecoverToPort must round-trip");

            for (int rules = 0; rules < 4; rules++)
            {
                byte[] bytes = Protocol.Write(new CrewRosterStateMsg
                {
                    PassOutRecoverToPort = (rules & 1) != 0, ShopsOpenAtNight = (rules & 2) != 0,
                }).CopyData();
                var decoded = Decode(bytes) as CrewRosterStateMsg;
                Assert(decoded != null && decoded.PassOutRecoverToPort == ((rules & 1) != 0) &&
                    decoded.ShopsOpenAtNight == ((rules & 2) != 0), "world rules " + rules + " must round-trip independently");
                if (rules == 0) continue;
                bytes[bytes.Length - 1] = 4;
                bool rejected;
                try { rejected = Decode(bytes) == null; }
                catch (Exception) { rejected = true; }
                Assert(rejected, "an unknown world rule must be rejected");
            }

            var recoverAboard = Decode(Protocol.Write(new RecoverVesselRequestMsg
            {
                Mode = RecoverVesselRequestMsg.ModePlayerAndVesselAboard,
                BoatIndex = 1000,
                DestinationPortIndex = 12,
                ClientRequestId = 0x80000001u,
            }).CopyData()) as RecoverVesselRequestMsg;
            Assert(recoverAboard != null &&
                recoverAboard.Mode == RecoverVesselRequestMsg.ModePlayerAndVesselAboard &&
                recoverAboard.BoatIndex == 1000 && recoverAboard.DestinationPortIndex == 12 &&
                recoverAboard.ClientRequestId == 0x80000001u,
                "RecoverVesselRequestMsg ModePlayerAndVesselAboard must round-trip");

            var recovered = Decode(Protocol.Write(new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                RequestId = 0x80000001u,
                PoseEpoch = 7u,
                RecoveryFlags = VesselLifecycleStateMsg.RecoveryFlagStayAboard | VesselLifecycleStateMsg.RecoveryFlagUsedPierBerth,
                DestinationPortIndex = 14,
                Succeeded = true,
                BoatIndex = 1000,
                VesselId = Guid.NewGuid(),
            }).CopyData()) as VesselLifecycleStateMsg;
            Assert(recovered != null && recovered.StayAboard && recovered.UsedPierBerth &&
                recovered.DestinationPortIndex == 14 && recovered.PoseEpoch == 7u,
                "VesselLifecycleStateMsg recovery flags and destination port must round-trip");
        }
    }
}
