using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace ProtocolSmoke
{
    internal static class BaselineWireGoldens
    {
        private static readonly Guid Actor = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

        private static IEnumerable<KeyValuePair<string, INetMessage>> Samples()
        {
            yield return Sample("classic-hello", new HelloMsg
            {
                ProtocolVersion = 142, ModVersion = "0.13.0", WorldId = "fixture",
                PlayerName = "Test Sailor", SelectedAvatar = "npc:auto",
                PlayerGuid = Actor.ToString("D"), GameBuild = "0.41.1",
            });
            yield return Sample("classic-offer", new MoneyOfferMsg
            {
                FromNetId = 3, ToNetId = 7, Kind = (MoneyOfferKind)1, Currency = 2, Amount = 75,
            });
            yield return Sample("classic-transfer", new MoneyTransferMsg
            {
                FromNetId = 3, ToNetId = 7, Currency = 2, Amount = 75,
            });
            yield return Sample("classic-mission-reward", new MissionRewardMsg
            {
                Region = 2, Amount = 0, OriginRegion = 2, DestinationRegion = 1,
                RepAmount = 4, GoodPrefabIndex = 122, DestinationName = "Test Port", ExpectedReward = 10,
            });
            yield return Sample("dedicated-probe", new HelloExtMsg
            {
                ProtocolVersion = 143, PlayerName = "Test Sailor", SupportsInteractiveSpawn = true,
            });
            yield return Sample("dedicated-auth", new HelloExtMsg
            {
                ProtocolVersion = 143, RequestedMode = 1, WorldId = "fixture", PlayerName = "Test Sailor",
                SupportsInteractiveSpawn = true, IdentityPubKey = new byte[] { 1, 2, 3 },
                AuthSignature = new byte[] { 4, 5, 6 }, Passcode = "synthetic",
                GameBuild = "0.41.1", CoreFeatures = HelloExtClientFeatures.DeckHandoverFence |
                    HelloExtClientFeatures.VanillaWarehouseCheckout | HelloExtClientFeatures.VanillaShelfReservations,
            });
            yield return Sample("dedicated-session", new HelloExtAckMsg
            {
                Mode = 1, WorldId = "fixture", SessionId = 200, AssignedNetId = 7, PlayerId = Actor,
                ServerTick = 8000, WorldEpoch = 5, TemplateRawBytes = 32, TemplateSha256 = new string('b', 64),
                ServerFlags = (uint)(HelloExtServerFlags.DeckHandoverFence |
                    HelloExtServerFlags.VanillaWarehouseCheckout | HelloExtServerFlags.VanillaShelfReservations),
            });
            yield return Sample("dedicated-bootstrap", new JoinBootstrapBeginMsg
            {
                SessionId = 200, BaselineTick = 8000, TotalBytes = 64, ChunkCount = 1, RawBytes = 80, PayloadCrc32 = 77,
            });
            yield return Sample("dedicated-grant", new SpawnGrantMsg
            {
                BubbleId = 21, BubbleEpoch = 3, LeaderNetId = 7, SupportKind = 1, VesselId = Actor,
                BoatIndex = 1000, Generation = 17, PosePos = new Vector3(1f, 2f, -3f),
                CatchUpBarrierSeq = new uint[] { 11, 12, 13 },
            });
            yield return Sample("dedicated-barrier", new CatchUpBarrierMsg
            {
                SubscriptionId = 21, ChannelIndex = 2, Seq = 13,
            });
            yield return Sample("dedicated-ack", new CatchUpAckMsg { SubscriptionId = 21, LastSeq = 13 });
            yield return Sample("dedicated-recover", new RecoverVesselRequestMsg
            {
                Mode = RecoverVesselRequestMsg.ModePlayerAndVessel, BoatIndex = 1000, DestinationPortIndex = 5,
                ClientRequestId = 707,
            });
            yield return Sample("dedicated-legacy-admin-envelope", new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.VanillaExchange, Payload = new byte[] { 1, 2, 3 },
            });
        }

        private static KeyValuePair<string, INetMessage> Sample(string name, INetMessage msg)
            => new KeyValuePair<string, INetMessage>(name, msg);

        // Captured using the unmodified 7f4b868d5fb1574c8a745e48c8e90f2c603aeb6f serializers.
        // Payloads and identities are synthetic. New negotiated lanes need separate
        // fixtures; do not update this baseline to approve an accidental wire change.
        private static readonly Dictionary<string, string> LegacyBytes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "classic-hello", "AY4AAAAHADAuMTMuMAgAZml4dHVyZQwAVGVzdCBTYWlsb3IJAG5wYzphdXRvJQAwMDExMjIzMy00NDU1LTY2NzctODg5OS1h" +
                "YWJiY2NkZGVlZmYHADAuNDEuMQ==" },
            { "classic-offer", "cgMAAAAHAAAAAQJLAAAA" },
            { "classic-transfer", "cQMAAAAHAAAAAksAAAAA" },
            { "classic-mission-reward", "RwIAAAAAAAAAAgAAAAEAAAAEAAAAegAAAAoAVGVzdCBQb3J0CgAAAAAAAAAAAAAAAAA=" },
            { "dedicated-probe", "yI8AAAAAAAAMAFRlc3QgU2FpbG9yAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAE=" },
            { "dedicated-auth", "yI8AAAABCABmaXh0dXJlDABUZXN0IFNhaWxvcgAAAwAAAAECAwMAAAAEBQYAAAAAAAAAAAcAMC40MS4xAAABCQAAAHN5bnRo" +
                "ZXRpY1NDRjEIMAAA" },
            { "dedicated-session", "yQEIAGZpeHR1cmXIAAAAAAAAAAcAAAAzIhEAVUR3ZoiZqrvM3e7/QB8AAAAAAAAAAAAAQQBiYmJiYmJiYmJiYmJiYmJiYmJi" +
                "YmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiIAAAAAAACGAAAAAAAAAAAAAAAAAFAAAAAAAA" +
                "AA==" },
            { "dedicated-bootstrap", "zcgAAAAAAAAAQB8AAAAAAABAAAAAAQAAAFAAAABNAAAA" },
            { "dedicated-grant", "0RUAAAADAAAABwAAAAEzIhEAVUR3ZoiZqrvM3e7/6AMRAAAAAACAPwAAAEAAAEDAAAAAAAAAAAAAAAAAAACAPwMACwAAAAwA" +
                "AAANAAAA" },
            { "dedicated-barrier", "0hUAAAACDQAAAA==" },
            { "dedicated-ack", "0xUAAAANAAAA" },
            { "dedicated-recover", "8AHoAwUAwwIAAA==" },
            { "dedicated-legacy-admin-envelope", "/6IAAwAAAAECAw==" },
        };

        internal static void Run(List<string> failures)
        {
            foreach (var sample in Samples())
            {
                byte[] original = Convert.FromBase64String(LegacyBytes[sample.Key]);
                var reader = new NetDataReader(original, 1, original.Length);
                var decoded = Protocol.ReadBody((MsgType)original[0], reader);
                if (decoded == null || reader.AvailableBytes != 0 || decoded.GetType() != sample.Value.GetType() ||
                    !original.SequenceEqual(Protocol.Write(decoded).CopyData()))
                    failures.Add("Baseline reader drift: " + sample.Key);
                if (!original.SequenceEqual(Protocol.Write(sample.Value).CopyData()))
                    failures.Add("Baseline writer drift: " + sample.Key);
            }

            // Flags may be extended, but no two named capabilities can alias
            // and none may cease to be a single-bit flag.
            CheckFlagSlots<HelloExtServerFlags>(failures);
            CheckFlagSlots<HelloExtClientFeatures>(failures);
            CheckUniqueIds<WorldAdminSubType>(failures);
            if (Protocol.VersionForHost(false) != 142 || Protocol.VersionForHost(true) != 143)
                failures.Add("Classic/Dedicated baseline transport contract changed");
        }

        private static void CheckFlagSlots<T>(List<string> failures) where T : Enum
        {
            var values = Enum.GetValues(typeof(T)).Cast<T>().Select(v => Convert.ToUInt32(v)).ToArray();
            if (values.Distinct().Count() != values.Length || values.Any(v => (v & (v - 1u)) != 0))
                failures.Add("Conflicting " + typeof(T).Name + " slot allocation");
        }

        private static void CheckUniqueIds<T>(List<string> failures) where T : Enum
        {
            var values = Enum.GetValues(typeof(T)).Cast<T>().ToArray();
            if (values.Distinct().Count() != values.Length)
                failures.Add("Conflicting " + typeof(T).Name + " numeric ids");
        }
    }
}
