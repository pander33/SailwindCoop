using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class Dedicated143WireGoldens
    {
        private static readonly Guid Actor = new Guid("00112233-4455-6677-8899-aabbccddeeff");

        private static HelloExtMsg NativeHello(bool waterReceipt, NativeDomainContract domains)
            => new HelloExtMsg { ProtocolVersion = 143, RequestedMode = 1, WorldId = "w", PlayerName = "s",
                GameBuild = "1.0.6", SupportsInteractiveSpawn = true, CoreFeatures = HelloExtClientFeatures.AtomicNativeWaterV1,
                NativeWaterReceiptV3 = waterReceipt, NativeDomains = domains };

        internal static void Run(List<string> failures)
        {
            void Check(string name, INetMessage value, string expected, params int[] cuts)
                => CheckFixture(failures, name, value, expected, cuts);

            // Packet IDs and bytes are literal. The CAP1 list is ordered and includes 23 (receipt)
            // and 24 (native domains). The authenticated mode alone also carries the world epoch.
            Check("hello-cap1-challenge", new HelloExtAckMsg { WorldId = "w", ChallengeOrAck = new byte[] { 0xA1, 0xB2 },
                AtomicNativeWaterV1 = true, NativeWaterReceiptV3 = true, NativeDomainContracts = true },
                "C90002007700000000000000000000000000000000000000000000000000000000000000000000000002000000A1B2000000000000000000000000000000000000000000004341503103000E0017001800", 1, 7);
            Check("hello-cap1-joined", new HelloExtAckMsg { Mode = 1, WorldId = "w", SessionId = 200, AssignedNetId = 7,
                PlayerId = Actor, ServerTick = 8000, WorldEpoch = 5, CanonicalMissionAcceptV1 = true,
                PreparedMissionHistory = true, AtomicNativeWaterV1 = true, NativeWaterReceiptV3 = true,
                NativeDomainContracts = true },
                "C901020077C8000000000000000700000033221100554477668899AABBCCDDEEFF401F00000000000000000000000000000000000000000000000000000000000000000500000000000000434150310500030007000E0017001800", 1, 11);
            Check("hello-nwr3-ncp1", NativeHello(waterReceipt: true,
                domains: NativeDomainContract.Meals | NativeDomainContract.Water | NativeDomainContract.Freight),
                "C88F000000010200770200730000000000000000000000000000000000000600312E302E360000010000000053434631000000804E5752334E4350310B", 1, 2, 6, 8);
            Check("hello-nwr3", NativeHello(waterReceipt: true, domains: NativeDomainContract.None),
                "C88F000000010200770200730000000000000000000000000000000000000600312E302E360000010000000053434631000000804E575233", 1, 2, 3);
            Check("hello-pre-native-trailers", NativeHello(waterReceipt: false, domains: NativeDomainContract.None),
                "C88F000000010200770200730000000000000000000000000000000000000600312E302E36000001000000005343463100000080", 1, 5);
            Check("template-request", new TemplateRequestMsg { TemplateSha256 = "synthetic", ResumeChunkIndex = 3 },
                "CA0A0073796E74686574696303000000", 1, 6);
            Check("template-chunk", new TemplateChunkMsg { ChunkIndex = 3, Data = new byte[] { 1, 0, 255 } },
                "CB03000000030000000100FF", 1, 4);
            Check("template-end", new TemplateEndMsg { TemplateSha256 = "synthetic", Error = "retry" },
                "CC000A0073796E74686574696306007265747279", 1, 6);
            Check("bootstrap-chunk", new JoinBootstrapChunkMsg { SessionId = 200, ChunkIndex = 3, Data = new byte[] { 1, 0, 255 } },
                "CEC80000000000000003000000030000000100FF", 1, 4);
            Check("bootstrap-end", new JoinBootstrapEndMsg { SessionId = 200, BaselineTick = 8000, Ok = true },
                "CFC800000000000000401F000000000000010000", 1, 3);
            Check("bootstrap-ready", new ClientBootstrapReadyMsg { SessionId = 200, AppliedBaselineTick = 8000, Error = "retry" },
                "D0C800000000000000401F0000000000000006007265747279", 1, 6);
            Check("spawn-select", new SpawnSelectMsg { OptionId = 3, Kind = 1, Region = 2, VesselId = Actor },
                "E603010233221100554477668899AABBCCDDEEFF", 1, 16);
            Check("world-clock", new WorldClockStateMsg { ServerLogicClockMs = 12345, GameDay = 17, GlobalTimeOfDay = 12.5f,
                TimeScale = 2f, WarpActive = true, SleepingCount = 2, EligibleCount = 3, AfkCount = 1 },
                "EE393000000000000011000000000048410000004001020301", 1, 4);

            void Admin(WorldAdminSubType type, string utf8, string expected)
                => Check("admin-" + type, new WorldAdminEnvelopeMsg { SubType = (ushort)type,
                    Payload = Encoding.UTF8.GetBytes(utf8) }, expected, 1, 3);
            // These are offline byte fixtures only; no action is dispatched and no credentials occur.
            Admin(WorldAdminSubType.None, "status", "FF000006000000737461747573");
            Admin(WorldAdminSubType.StatusQuery, "", "FF010000000000");
            Admin(WorldAdminSubType.SaveNow, "", "FF030000000000");
            Admin(WorldAdminSubType.Drain, "", "FF040000000000");
            Admin(WorldAdminSubType.Kick, "7", "FF05000100000037");
            Admin(WorldAdminSubType.Ban, "test-player", "FF06000B000000746573742D706C61796572");
            Admin(WorldAdminSubType.ImportOwner, "", "FF070000000000");
            Admin(WorldAdminSubType.PauseToggle, "on", "FF0800020000006F6E");
            Admin(WorldAdminSubType.CommandResult, "saved", "FF6400050000007361766564");
            Dedicated143EnumGoldens.Run(failures);
        }

        private static void CheckFixture(List<string> failures, string name, INetMessage value, string hex, params int[] cuts)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);

            INetMessage Decode(byte[] packet, int logicalLength)
                => Protocol.ReadBody((MsgType)packet[0], new NetDataReader(packet, 1, logicalLength));

            if (!bytes.SequenceEqual(Protocol.Write(value).CopyData()))
                failures.Add("Dedicated 143 golden writer drift: " + name);
            INetMessage decoded = Decode(bytes, bytes.Length);
            if (decoded == null || decoded.GetType() != value.GetType() ||
                !bytes.SequenceEqual(Protocol.Write(decoded).CopyData()))
                failures.Add("Dedicated 143 golden reader drift: " + name);

            // Test real truncation and truncation in a pooled backing array whose
            // unused tail still contains the original data. Cut inside a field;
            // dropping a whole optional trailer can be a valid older frame.
            foreach (int cut in cuts)
            {
                int length = bytes.Length - cut;
                if (Decode(bytes.Take(length).ToArray(), length) != null || Decode(bytes, length) != null)
                    failures.Add("Dedicated 143 golden accepted a truncated packet: " + name + " (-" + cut + ")");
            }
        }
    }
}
