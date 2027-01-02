using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestCabinDoorWire(List<string> failures)
        {
            HouseDoorMsg Decode(byte[] frame) =>
                Protocol.ReadBody((MsgType)frame[0], new NetDataReader(frame, 1, frame.Length)) as HouseDoorMsg;
            var island = Protocol.Write(new HouseDoorMsg { Door = 0x2A03, Open = true }).CopyData();
            if (!island.SequenceEqual(new byte[] { 106, 3, 42, 1 }) || Decode(island)?.BoatIndex != 0)
                failures.Add("HouseDoor island wire changed");
            const ushort highKey = (201 << 8) | 4;
            var high = Protocol.Write(new HouseDoorMsg { Door = highKey }).CopyData();
            if (high.Length != 4 || Decode(high)?.Door != highKey || Decode(high)?.BoatIndex != 0)
                failures.Add("High island scene keys must retain all 16 bits");
            Guid id = Guid.NewGuid();
            foreach (ushort boat in new ushort[] { 30, 10040, 65534 })
            {
                var frame = Protocol.Write(new HouseDoorMsg { BoatIndex = boat, VesselId = id, Generation = 0xDEADBEEF, Door = 255, Open = true }).CopyData();
                var msg = Decode(frame);
                if (frame.Length != 26 || msg == null || msg.BoatIndex != boat || msg.VesselId != id ||
                    msg.Generation != 0xDEADBEEF || msg.Door != 255 || !msg.Open)
                    failures.Add("Cabin door lost its address or target on boat " + boat);
                // Exactly four bytes (type + ushort + bool) form a complete island frame.
                // The optional 22-byte cabin extension must be present in full or absent.
                for (int i = 1; i < frame.Length; i++)
                {
                    var prefix = Decode(frame.Take(i).ToArray());
                    if (i == 4 ? prefix?.BoatIndex != 0 || prefix.Door != 255 : prefix != null)
                        failures.Add("Invalid HouseDoor prefix handling at length " + i);
                }
                if (Decode(frame.Concat(new byte[] { 0 }).ToArray()) != null)
                    failures.Add("Trailing cabin bytes accepted");
                foreach (ushort invalidBoat in new ushort[] { 0, ushort.MaxValue })
                {
                    var invalid = (byte[])frame.Clone();
                    invalid[4] = (byte)invalidBoat;
                    invalid[5] = (byte)(invalidBoat >> 8);
                    if (Decode(invalid) != null) failures.Add("Cabin accepted slot " + invalidBoat);
                }
                var overflow = (byte[])frame.Clone();
                overflow[1] = 0;
                overflow[2] = 1;
                if (Decode(overflow) != null) failures.Add("Cabin accepted ordinal 256");
                Array.Clear(frame, 6, 16);
                if (Decode(frame) != null) failures.Add("Cabin door accepted an empty vessel identity");
            }
        }

        private static void TestCargoUnitQuoteWire(List<string> failures)
        {
            void Check(bool ok,string message) { if (!ok) failures.Add("Itemized cargo quote: "+message); }
            var legacy = new CargoTradeQuoteMsg { RequestId=Guid.NewGuid(), QuoteId=Guid.NewGuid(), Code=CargoTxCode.Ok,
                NetCost=20, PortRevision=3, Detail="Repays cargo credit." };
            byte[] Raw(CargoTradeQuoteMsg q) { var w=new NetDataWriter(); q.Serialize(w); return w.CopyData(); }
            CargoTradeQuoteMsg Read(byte[] b) { var q=new CargoTradeQuoteMsg(); q.Deserialize(new NetDataReader(b)); return q; }
            bool Reject(byte[] b) { try { Read(b); return false; } catch(Exception) { return true; } }
            var old=Raw(legacy);
            Check(Read(old).UnitTerms.Length==0,"legacy bytes must remain valid");
            legacy.UnitTerms=new[]{new CargoUnitTerm{ItemId=43,Good=4,Price=70,Principal=100,Interest=30},
                new CargoUnitTerm{ItemId=44,Good=4,Price=40}};
            var framed=Raw(legacy);
            var decoded=Read(framed);
            Check(framed.Take(old.Length).SequenceEqual(old) && framed.Length==old.Length+42 &&
                decoded.TryMerchandiseTotal(out int total) && total==110 && decoded.UnitTerms[1].ItemId==44,"typed bounded rows survive roundtrip, unchanged base prefix");
            for (int n=old.Length+1;n<framed.Length;n++) Check(Reject(framed.Take(n).ToArray()),"accepted partial unit attachment at "+n);
            var duplicate=(byte[])framed.Clone(); Array.Copy(duplicate,old.Length+2,duplicate,old.Length+22,4);
            var unknown=(byte[])framed.Clone(); unknown[old.Length]=2;
            var wrongNet=(byte[])framed.Clone(); wrongNet[old.Length+2+8]++;
            Check(Reject(duplicate) && Reject(unknown) && Reject(wrongNet) && Reject(framed.Concat(new byte[]{1}).ToArray()),
                "duplicate crate, unknown version, inconsistent funds or surplus bytes accepted");
        }

        private static WavePhasesMsg NewWavePhasesFixture(int phasesPerSet = 2)
        {
            float[] Make(float start) => Enumerable.Range(0, phasesPerSet).Select(i => (start + i * 0.1f) % 6.283f).ToArray();
            return new WavePhasesMsg
            {
                SourceBubble = 1u, SourceEpoch = 2u, SourceLeader = 3u, BaseId = 4u,
                ServerTick = 8000L, OceanTime = 500f, Rate = 1f, PauseRevision = 0u,
                OriginX = 512f, OriginZ = -512f, WavesUp = 1, ActiveMask = 7,
                CurrentMult = 0.25f, TargetInertiaAngle = 120f, WavesInertia = 15f,
                DistanceToLand = 600f, EyesClosed = false,
                Layouts = new uint[] { 10u, 11u, 12u },
                Directions = new float[] { 0f, -120f, -125f },
                Weights = new float[] { 0.5f, 1.5f, 3.200464f },
                Sets = new[] { Make(0.1f), Make(0.2f), Make(0.3f) },
            };
        }

        private static void TestProtocol161CrestWaveWire(List<string> failures)
        {
            INetMessage Decode(byte[] frame) =>
                Protocol.ReadBody((MsgType)frame[0], new NetDataReader(frame, 1, frame.Length));

            // Full vanilla size (3 x 112) and maximum wire limit (3 x 192) with native weights > 1.0
            foreach (int n in new[] { 112, WavePhasesMsg.MaxPhasesPerSet })
            {
                var src = NewWavePhasesFixture(n);
                byte[] bytes = Protocol.Write(src).CopyData();
                var dst = Decode(bytes) as WavePhasesMsg;
                if (dst == null || dst.BaseId != 4u || dst.SourceBubble != 1u || dst.SourceEpoch != 2u ||
                    dst.SourceLeader != 3u || dst.OceanTime != 500f || dst.OriginX != 512f || dst.OriginZ != -512f ||
                    dst.Weights[1] != 1.5f || dst.Weights[2] != 3.200464f || dst.Directions[1] != -120f ||
                    dst.Directions[2] != -125f || dst.Sets[0].Length != n || dst.Sets[1].Length != n || dst.Sets[2].Length != n ||
                    !bytes.SequenceEqual(Protocol.Write(dst).CopyData()))
                    failures.Add("Protocol 161 WavePhasesMsg failed round-trip at count=" + n);

                // Truncation rejection
                for (int cut = 1; cut <= 40; cut += 7)
                {
                    int len = bytes.Length - cut;
                    if (len > 1 && Protocol.ReadBody(MsgType.WavePhases, new NetDataReader(bytes, 1, len)) != null)
                        failures.Add("Protocol 161 WavePhasesMsg accepted truncated payload -" + cut);
                }
            }

            // Invalid fields must fail serialization/deserialization
            void ExpectInvalidWrite(string label, Action<WavePhasesMsg> mutate)
            {
                var m = NewWavePhasesFixture(2);
                mutate(m);
                bool failed = false;
                try { Protocol.Write(m); } catch { failed = true; }
                if (!failed) failures.Add("Protocol 161 WavePhasesMsg allowed " + label);
            }
            ExpectInvalidWrite("NaN weight", m => m.Weights[1] = float.NaN);
            ExpectInvalidWrite("Inf weight", m => m.Weights[1] = float.PositiveInfinity);
            ExpectInvalidWrite("negative weight", m => m.Weights[1] = -0.01f);
            ExpectInvalidWrite("huge weight", m => m.Weights[1] = WavePhasesMsg.MaxWaveWeight + 1f);
            ExpectInvalidWrite("NaN phase", m => m.Sets[2][0] = float.NaN);
            ExpectInvalidWrite("BaseId=0", m => m.BaseId = 0u);
            ExpectInvalidWrite("WavesUp=2", m => m.WavesUp = 2);
            ExpectInvalidWrite("ActiveMask=8", m => m.ActiveMask = 8);
            ExpectInvalidWrite("empty set", m => m.Sets[0] = Array.Empty<float>());
            ExpectInvalidWrite("oversized set", m => m.Sets[0] = new float[WavePhasesMsg.MaxPhasesPerSet + 1]);

            // CrestPrewarmVisualMsg also preserves native inertia weights > 1.0
            var prewarm = NewCrestFixture();
            prewarm.Sets[1].Weight = 1.5f;
            prewarm.Sets[2].Weight = 3.200464f;
            var decPrewarm = Decode(Protocol.Write(prewarm).CopyData()) as CrestPrewarmVisualMsg;
            if (decPrewarm == null || decPrewarm.Sets[1].Weight != 1.5f || decPrewarm.Sets[2].Weight != 3.200464f)
                failures.Add("Protocol 161 CrestPrewarmVisualMsg rejected valid native weights > 1.0");
        }

        private static CrestPrewarmVisualMsg NewCrestFixture() => new CrestPrewarmVisualMsg
        {
            SourceBubble = 2, SourceEpoch = 5, SourceLeader = 7, ReceiverBubble = 4,
            ReceiverEpoch = 9, ServerTick = 8000, OriginX = -12000f, OriginZ = 25000f,
            OceanTime = 500f, Rate = 1f,
            Sets = new[]
            {
                new CrestPrewarmVisualMsg.Set { Layout = 10, Weight = .2f, Active = true, Phases = new[] { .1f } },
                new CrestPrewarmVisualMsg.Set { Layout = 11, Weight = .45f, Active = true, Direction = 15f, Phases = new[] { .2f, .3f } },
                new CrestPrewarmVisualMsg.Set { Layout = 12, Weight = .1f, Active = false, Direction = -20f, Phases = new[] { .4f } },
            },
        };

        private static void TestLegacyCharacterWire(List<string> failures)
        {
            INetMessage RoundTrip(INetMessage msg)
            {
                var w = Protocol.Write(msg);
                var r = new NetDataReader(w.Data, 0, w.Length);
                return Protocol.ReadBody((MsgType)r.GetByte(), r);
            }

            // SpawnOptionsMsg without old character support emits no trailer.
            var baseOpts = new SpawnOptionsMsg
            {
                CrewMode = 0,
                DefaultRegion = 1,
                Options = new[] { new SpawnOptionDto { OptionId = 1, Kind = 0, Region = 0, Title = "Al'Ankh" } },
            };
            var baseRead = RoundTrip(baseOpts) as SpawnOptionsMsg;
            if (baseRead == null || baseRead.AllowOldCharacters || (baseRead.ExtraKnownPrefabs?.Length ?? 0) != 0)
                failures.Add("SpawnOptionsMsg default trailer drift");

            // SpawnOptionsMsg with AllowOldCharacters and ExtraKnownPrefabs round-trips.
            var oldOpts = new SpawnOptionsMsg
            {
                CrewMode = 0,
                DefaultRegion = 2,
                Options = baseOpts.Options,
                AllowOldCharacters = true,
                ExtraKnownPrefabs = new[] { 9001, 9002 },
            };
            var oldRead = RoundTrip(oldOpts) as SpawnOptionsMsg;
            if (oldRead == null || !oldRead.AllowOldCharacters || oldRead.ExtraKnownPrefabs == null ||
                !oldRead.ExtraKnownPrefabs.SequenceEqual(new[] { 9001, 9002 }))
                failures.Add("SpawnOptionsMsg AllowOldCharacters/ExtraKnownPrefabs did not round-trip");

            // SpawnSelectMsg with full LegacyCharacterImportDto (including debts and 5 belt items).
            var digest = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray();
            var select = new SpawnSelectMsg
            {
                OptionId = 2,
                Kind = 0,
                Region = 1,
                VesselId = Guid.Empty,
                LegacyCharacter = new LegacyCharacterImportDto
                {
                    ProfileDigest = digest,
                    Currencies = new[] { 1250, -340, 80, 0 },
                    CurrentCurrency = 1,
                    Reputation = new[] { 500, -25, 120, 0 },
                    Food = 82.5f,
                    FoodDebt = 95.0f,
                    Water = 71.25f,
                    Sleep = 64.5f,
                    SleepDebt = 88.0f,
                    Vitamins = 90.0f,
                    Protein = 85.0f,
                    Alcohol = 12.5f,
                    TobaccoWhite = 0.4f,
                    TobaccoGreen = 0.2f,
                    TobaccoBlack = 0.1f,
                    TobaccoBrown = 0.3f,
                    BeltItems = new[]
                    {
                        new LegacyBeltItemDto
                        {
                            Slot = 0, PrefabIndex = 80, Health = 0.9f, Amount = 1f, IsSold = true, IsNailed = false, DaysInStorage = 3,
                            ExtraValues = new[] { 1f, 2f, 3f, 4f, 5f },
                        },
                        new LegacyBeltItemDto
                        {
                            Slot = 4, PrefabIndex = 160, Health = 1f, Amount = 2.5f, IsSold = true, IsNailed = true, DaysInStorage = 0,
                            ExtraValues = new[] { 0.5f, 0f, -1f, 0f, 0f },
                        },
                    },
                },
            };
            byte[] encoded = Protocol.Write(select).CopyData();
            var decoded = Protocol.ReadBody((MsgType)encoded[0], new NetDataReader(encoded, 1, encoded.Length)) as SpawnSelectMsg;
            if (decoded == null || decoded.LegacyCharacter == null ||
                !decoded.LegacyCharacter.ProfileDigest.SequenceEqual(digest) ||
                !decoded.LegacyCharacter.Currencies.SequenceEqual(new[] { 1250, -340, 80, 0 }) ||
                decoded.LegacyCharacter.CurrentCurrency != 1 ||
                !decoded.LegacyCharacter.Reputation.SequenceEqual(new[] { 500, -25, 120, 0 }) ||
                decoded.LegacyCharacter.Food != 82.5f || decoded.LegacyCharacter.Alcohol != 12.5f ||
                decoded.LegacyCharacter.TobaccoBrown != 0.3f ||
                decoded.LegacyCharacter.BeltItems.Length != 2 ||
                decoded.LegacyCharacter.BeltItems[0].Slot != 0 || decoded.LegacyCharacter.BeltItems[0].PrefabIndex != 80 ||
                decoded.LegacyCharacter.BeltItems[0].DaysInStorage != 3 ||
                !decoded.LegacyCharacter.BeltItems[0].ExtraValues.SequenceEqual(new[] { 1f, 2f, 3f, 4f, 5f }) ||
                decoded.LegacyCharacter.BeltItems[1].Slot != 4 || !decoded.LegacyCharacter.BeltItems[1].IsNailed)
                failures.Add("SpawnSelectMsg LegacyCharacterImportDto did not round-trip");

            // Truncated SpawnSelectMsg legacy payload must be rejected.
            for (int cut = 1; cut < encoded.Length - 20; cut += 7)
            {
                int len = encoded.Length - cut;
                if (Protocol.ReadBody((MsgType)encoded[0], new NetDataReader(encoded, 1, len)) != null)
                {
                    failures.Add("Truncated SpawnSelectMsg LegacyCharacter accepted at -" + cut);
                    break;
                }
            }

            // Invalid fields must fail serialization/deserialization.
            byte[] trailingGarbage = encoded.Concat(new byte[] { 0xFF }).ToArray();
            if (Protocol.ReadBody((MsgType)trailingGarbage[0], new NetDataReader(trailingGarbage, 1, trailingGarbage.Length)) != null)
                failures.Add("SpawnSelectMsg with trailing garbage accepted");

            // Corrupt tag byte after base SpawnSelectMsg must be rejected.
            byte[] badTag = Protocol.Write(new SpawnSelectMsg { OptionId = 1 }).CopyData().Concat(new byte[] { 2 }).ToArray();
            if (Protocol.ReadBody((MsgType)badTag[0], new NetDataReader(badTag, 1, badTag.Length)) != null)
                failures.Add("SpawnSelectMsg with invalid trailer tag accepted");

            // Non-finite needs must fail serialization.
            bool threw = false;
            try
            {
                var bad = select.LegacyCharacter.Clone();
                bad.Food = float.NaN;
                Protocol.Write(new SpawnSelectMsg { LegacyCharacter = bad });
            }
            catch (Exception) { threw = true; }
            if (!threw) failures.Add("LegacyCharacterImportDto allowed NaN need");
        }

        private static void TestPayoffWire(List<string> failures)
        {
            byte[] Encode(CargoTradeQuoteRequestMsg request)
            {
                var writer = new NetDataWriter();
                request.Serialize(writer);
                return writer.CopyData();
            }
            var empty = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = -1, Currency = byte.MaxValue };
            var plain = Encode(empty);
            empty.Borrow = true;
            if (plain.Length != 23 || !Encode(empty).SequenceEqual(plain.Concat(new byte[] { 1 })))
                failures.Add("Legacy cargo quote or borrow framing changed");
            empty.Borrow = false;
            empty.PayoffItemId = 170;
            var payload = Encode(empty);
            var decoded = new CargoTradeQuoteRequestMsg();
            decoded.Deserialize(new NetDataReader(payload));
            if (payload.Length != 28 || payload[23] != 2 || !decoded.IsStandalonePayoff ||
                decoded.PayoffItemId != 170 || decoded.RequestId != empty.RequestId)
                failures.Add("Payoff must carry only tag and collateral id");
            decoded.Deserialize(new NetDataReader(plain));
            if (decoded.PayoffItemId != 0 || decoded.Borrow) failures.Add("Reused request retained payable state");
            empty.PayoffItemId = 0;
            empty.Buys = new[] { new CargoBuyLine { Good = 1, Quantity = 1 } };
            foreach (var malformed in new[] {
                payload.Take(27).ToArray(), payload.Concat(new byte[] { 0 }).ToArray(),
                plain.Concat(new byte[] { 2, 0, 0, 0, 0 }).ToArray(),
                plain.Concat(new byte[] { 2, 0, 0, 0, 128 }).ToArray(),
                Encode(empty).Concat(payload.Skip(23)).ToArray()
            })
            {
                try { decoded.Deserialize(new NetDataReader(malformed)); failures.Add("Invalid payoff accepted"); }
                catch (FormatException) { }
            }
        }

        private static void TestHorizonVisualWire(List<string> failures)
        {
            INetMessage RoundTrip(INetMessage msg)
            {
                var bytes = Protocol.Write(msg);
                var reader = new NetDataReader(bytes.Data, 0, bytes.Length);
                return Protocol.ReadBody((MsgType)reader.GetByte(), reader);
            }
            var lamps = new FarBoatVisualMsg
            {
                BoatIndex = 42, Generation = 3, Tick = 100, ReceiverBubble = 56, ReceiverEpoch = 4,
                LitPoints = new[] { new UnityEngine.Vector3(1f, 2f, -3f) },
            };
            var read = RoundTrip(lamps) as FarBoatVisualMsg;
            if (read == null || read.Generation != 3 || read.ReceiverBubble != 56 || read.ReceiverEpoch != 4 ||
                read.LitPoints.Length != 1 || read.LitPoints[0].z != -3f ||
                MessageDirection.AcceptOnWorldServer(MsgType.FarBoatVisual, true, true))
                failures.Add("Dedicated horizon lamp wire did not preserve the scoped marker");
            lamps.LitPoints = Array.Empty<UnityEngine.Vector3>();
            if ((RoundTrip(lamps) as FarBoatVisualMsg)?.LitPoints.Length != 0)
                failures.Add("Dedicated horizon lamp extinction was not preserved");

            var decoded = RoundTrip(NewCrestFixture()) as CrestPrewarmVisualMsg;
            if (decoded == null || decoded.ReceiverEpoch != 9 || decoded.SourceEpoch != 5 ||
                decoded.OriginZ != 25000f || decoded.Sets.Length != 3 || decoded.Sets[1].Weight != .45f ||
                decoded.Sets[1].Phases.Length != 2 || decoded.Sets[2].Active)
                failures.Add("Dedicated Crest sample did not preserve independent phase sets and weights");
        }

        private static void TestMarketQuotes(List<string> failures)
        {
            var port = new MarketPort { Port = 7, Supply = new[] { 0f, 4f, -2f } };
            var stock = (float[])port.Supply.Clone();
            MarketQuotesMsg Capture(ulong revision, MarketQuotesMsg previous, int rate) =>
                SailwindCoop.Sync.MarketQuoteBuilder.Capture(port, stock, revision, 2, previous,
                    i => i != 0, i => stock[i] > 0,
                    i => 100 - (int)stock[i], i => 90 - (int)stock[i],
                    raw => raw * rate + 1, raw => raw * rate - 1, 2, true, -36f);

            stock[1] = 3;
            if (Capture(1, null, 2) != null) failures.Add("Unconfirmed local stock was quoted");
            stock[1] = 4;
            var first = Capture(1, null, 2);
            if (first == null || first.Port != 7 || first.CurrencyIndex != 2 || first.MarketRevision != 1 ||
                !first.Buy.SequenceEqual(new[] { 0, 193, 0 }) || !first.Sell.SequenceEqual(new[] { -1, 171, 183 }))
                failures.Add("Wrong market availability, buy/sell conversion or good index");
            if (!(first is TradeBookQuotesMsg book) || !book.Available.SequenceEqual(new[] { 0, 41, 0 }))
                failures.Add("Amount for sale must use the port limit and HasGood");
            if (Capture(2, first, 2) != null) failures.Add("Unrelated revision resent identical quotes");
            var converted = Capture(2, first, 3);
            if (converted == null || converted.Buy[1] != 289 || converted.Sell[2] != 275)
                failures.Add("Currency change did not refresh quotes");
            var limitPort = new MarketPort { Supply = new[] { 1.99f, 2f, 2.99f, 3f, -2f } };
            TradeBookQuotesMsg LimitQuote(MarketQuotesMsg previous) =>
                MarketQuoteBuilder.Capture(limitPort, limitPort.Supply, 1, 0, previous,
                    i => true, i => limitPort.Supply[i] >= 2, i => 38, i => 37, x => x, x => x, 0, false, 2f);
            var limit = LimitQuote(null);
            if (!limit.Available.SequenceEqual(new[] { 0, 1, 1, 2, 0 }) || limit.Sell[4] != 37)
                failures.Add("Purchase threshold, fractional supply or selling at negative supply");
            limitPort.Supply[3] = 4;
            if (LimitQuote(limit)?.Available[3] != 3)
                failures.Add("Availability-only update was suppressed");
            var zero = MarketQuoteBuilder.Capture(port, stock, 1, 2, null, i => i != 0,
                i => false, i => 0, i => 1, x => x, x => 0, 2, true, 0);
            var legacy = MarketQuoteBuilder.ForServer((TradeBookQuotesMsg)first, false);
            if (legacy.Type != MsgType.MarketQuotes || legacy.CurrencyIndex != 2 || legacy.Port != 7 ||
                !legacy.Sell.SequenceEqual(new[] { 0, 171, 183 }) || !legacy.Buy.SequenceEqual(first.Buy) ||
                MarketQuoteBuilder.ForServer(zero, true).Type != MsgType.TradeBookQuotes ||
                !zero.Sell.SequenceEqual(new[] { -1, 0, 0 }))
                failures.Add("Legacy fallback or zero sale encoding failed");
            var pending = new[] { 0.1, 0.0 };
            var confirmed = new[] { 1.1, 0.5 };
            var actual = new[] { 1f, 0.5f };
            if (MarketQuoteBuilder.RateReady(0, pending, confirmed, actual) ||
                !MarketQuoteBuilder.RateReady(1, pending, confirmed, actual))
                failures.Add("Pending FX must block only its own currency");
            Array.Clear(pending, 0, pending.Length);
            if (MarketQuoteBuilder.RateReady(0, pending, confirmed, actual))
                failures.Add("Unapplied FX must not be used for quotes");
            actual[0] = 1.1f;
            if (!MarketQuoteBuilder.RateReady(0, pending, confirmed, actual))
                failures.Add("Confirmed FX must resume quotes after a timeout");
            var sent = new Dictionary<short, MarketQuotesMsg> {
                [1] = new MarketQuotesMsg { CurrencyIndex = 0 }, [2] = new MarketQuotesMsg { CurrencyIndex = 1 }
            };
            MarketQuoteBuilder.InvalidateChangedRates(sent, new[] { 1.0, 0.5 }, confirmed);
            if (sent.Count != 1 || !sent.ContainsKey(2))
                failures.Add("FX refresh must keep unchanged currency quotes");
        }

        private static void TestMissionPortPolicyAcknowledgement(List<string> failures)
        {
            var ack = new HelloExtAckMsg { Mode = 0, WorldId = "policy-fixture", WorldEpoch = 5, AssignedNetId = 7 };
            var challenge = Protocol.Write(ack).CopyData();
            ack.PreparedMissionPortMask = 0UL;
            if (!Protocol.Write(ack).CopyData().SequenceEqual(challenge))
                failures.Add("Mission port policy must not change the mode-zero challenge.");

            ack.Mode = 1;
            ack.PreparedMissionPortMask = null;
            var baseline = Protocol.Write(ack).CopyData();
            HelloExtAckMsg Decode(byte[] frame) =>
                Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(frame, 1, frame.Length)) as HelloExtAckMsg;
            var emptyBaseline = Decode(baseline);
            if (emptyBaseline == null || emptyBaseline.PreparedMissionPortMask.HasValue || emptyBaseline.WorldEpoch != 5)
                failures.Add("The legacy mode-one acknowledgement must keep its epoch and unknown policy.");

            foreach (ulong mask in new[] { 0UL, (1UL << 0) | (1UL << 22) | (1UL << 33) })
            {
                ack.PreparedMissionPortMask = mask;
                byte[] frame = Protocol.Write(ack).CopyData();
                if (frame.Length != baseline.Length + sizeof(uint) + sizeof(ulong) ||
                    !frame.Take(baseline.Length).SequenceEqual(baseline) || Decode(frame)?.PreparedMissionPortMask != mask)
                    failures.Add("The explicit mission mask must round-trip without changing the existing acknowledgement prefix.");
                for (int length = baseline.Length + 1; length < frame.Length; length++)
                    if (Decode(frame.Take(length).ToArray()) != null)
                        failures.Add("An incomplete mission mask was accepted at packet length " + length + ".");
            }
        }

        private static void TestDedicatedRiskCapabilities(List<string> failures)
        {
            foreach (byte mode in new byte[] { 0, 1 })
            {
                var ack = new HelloExtAckMsg
                {
                    Mode = mode, WorldId = "dedicated-capabilities", ScopedItemStreamsV1 = true,
                    NativeConsumptionV1 = true, DedicatedCaulkV1 = true, AtomicNativeWaterV1 = true, AtomicStarterSetV1 = true, DeckCharts = true, CompleteNativeConsumption = true,
                };
                byte[] frame = Protocol.Write(ack).CopyData();
                var decoded = Protocol.ReadBody(MsgType.HelloExtAck,
                    new NetDataReader(frame, 1, frame.Length)) as HelloExtAckMsg;
                if (decoded == null || !decoded.ScopedItemStreamsV1 || !decoded.NativeConsumptionV1 ||
                    !decoded.DedicatedCaulkV1 || !decoded.AtomicNativeWaterV1 || !decoded.AtomicStarterSetV1 || !decoded.DeckCharts || !decoded.CompleteNativeConsumption)
                    failures.Add("Dedicated item, consumption and caulk capabilities must coexist with their original mode gates.");
                var oldAck = (byte[])frame.Clone();
                foreach (byte previous in new byte[] { 17, 18 })
                {
                    oldAck[oldAck.Length - sizeof(ushort)] = previous;
                    var decodedOld = Protocol.ReadBody(MsgType.HelloExtAck,
                        new NetDataReader(oldAck, 1, oldAck.Length)) as HelloExtAckMsg;
                    if (decodedOld == null || !decodedOld.NativeConsumptionV1 || decodedOld.CompleteNativeConsumption)
                        failures.Add("Old complete-consumption acknowledgement must not enable mushroom recovery.");
                }
                ack.ScopedItemStreamsV1 = ack.NativeConsumptionV1 = ack.DedicatedCaulkV1 = ack.DeckCharts = ack.CompleteNativeConsumption = ack.AtomicNativeWaterV1 = ack.AtomicStarterSetV1 = false;
                frame = Protocol.Write(ack).CopyData();
                var reset = Protocol.ReadBody(MsgType.HelloExtAck,
                    new NetDataReader(frame, 1, frame.Length)) as HelloExtAckMsg;
                if (reset == null || reset.ScopedItemStreamsV1 || reset.NativeConsumptionV1 || reset.DedicatedCaulkV1 || reset.AtomicNativeWaterV1 || reset.AtomicStarterSetV1 || reset.DeckCharts || reset.CompleteNativeConsumption)
                    failures.Add("Existing acknowledgements must not enable an unadvertised Dedicated feature.");
            }

            var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 1,
                CoreFeatures = HelloExtClientFeatures.NativeConsumptionV1, DeckCharts = true };
            byte[] baselineHello = Protocol.Write(hello).CopyData();
            hello.CompleteNativeConsumption = true;
            byte[] completeHello = Protocol.Write(hello).CopyData();
            HelloExtMsg DecodeHello(byte[] data) => Protocol.ReadBody(MsgType.HelloExt,
                new NetDataReader(data, 1, data.Length)) as HelloExtMsg;
            if (!completeHello.Take(baselineHello.Length).SequenceEqual(baselineHello) ||
                DecodeHello(baselineHello)?.CompleteNativeConsumption != false ||
                DecodeHello(completeHello) is not HelloExtMsg decodedHello || !decodedHello.CompleteNativeConsumption || !decodedHello.DeckCharts)
                failures.Add("Complete native consumption must coexist with the chart challenge trailer.");
            var oldHello = (byte[])completeHello.Clone();
            foreach (char previous in "12")
            {
                oldHello[oldHello.Length - 1] = (byte)previous;
                if (DecodeHello(oldHello) is not HelloExtMsg legacyHello || legacyHello.CompleteNativeConsumption || !legacyHello.DeckCharts)
                    failures.Add("Old complete consumption marker must allow refusal without negotiating mushroom recovery.");
            }
            for (int end = baselineHello.Length + 1; end < completeHello.Length; end++)
                if (DecodeHello(completeHello.Take(end).ToArray()) != null)
                    failures.Add("Truncated complete native consumption extension was accepted.");

            var claim = new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterSet, TargetBoatIndex = 10 };
            byte[] legacy = Protocol.Write(claim).CopyData();
            claim.StarterItems = new[] { new StarterItemTemplate
            {
                PrefabIndex = 49, BoatLocalPos = new UnityEngine.Vector3(1, 2, 3), BoatLocalRot = UnityEngine.Quaternion.identity,
                Amount = 3, Health = 75
            } };
            byte[] packet = Protocol.Write(claim).CopyData();
            CrewActionRequestMsg ReadClaim(int end) => Protocol.ReadBody(MsgType.CrewActionRequest,
                new NetDataReader(packet, 1, end)) as CrewActionRequestMsg;
            if (!packet.Take(legacy.Length).SequenceEqual(legacy) || ReadClaim(legacy.Length)?.StarterItems != null ||
                !Equal(ReadClaim(packet.Length)?.StarterItems, claim.StarterItems))
                failures.Add("Starter set extension changed legacy bytes or lost a template.");
            for (int end = legacy.Length + 1; end < packet.Length; end++)
                if (ReadClaim(end) != null) failures.Add("Partial starter set accepted at length " + end);
            packet[legacy.Length] = 0;
            if (ReadClaim(packet.Length) != null) failures.Add("Empty starter set with trailing bytes accepted.");
        }

        private static void TestCargoAgeNegotiationWire(List<string> failures)
        {
            var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 1 };
            byte[] baseline = Protocol.Write(hello).CopyData();
            hello.CoreFeatures = HelloExtClientFeatures.CargoStorageAge;
            byte[] extended = Protocol.Write(hello).CopyData();
            if (extended.Length != baseline.Length + 8 || !extended.Take(baseline.Length).SequenceEqual(baseline))
                failures.Add("Dedicated cargo age capability disturbed the legacy HelloExt prefix.");
            HelloExtMsg Decode(byte[] frame) =>
                Protocol.ReadBody(MsgType.HelloExt, new NetDataReader(frame, 1, frame.Length)) as HelloExtMsg;
            if (Decode(baseline)?.CoreFeatures != HelloExtClientFeatures.None ||
                Decode(extended)?.CoreFeatures != HelloExtClientFeatures.CargoStorageAge)
                failures.Add("Dedicated optional cargo age capability did not round-trip.");
            for (int length = baseline.Length + 1; length < extended.Length; length++)
                if (Decode(extended.Take(length).ToArray()) != null)
                    failures.Add("Dedicated HelloExt accepted a partial core-feature footer.");
            if (MessageDirection.AcceptOnWorldServer(MsgType.CargoStorageAge, true, true))
                failures.Add("Dedicated accepted CargoStorageAge from a client.");

            hello.CoreFeatures |= HelloExtClientFeatures.AuthoritativeCargoCarrierFees;
            hello.CarrierGameAssembly = new string('a',64);
            hello.CarrierEoAssembly = new string('b',64);
            hello.CarrierEoSettings = new string('c',64);
            byte[] carrier = Protocol.Write(hello).CopyData();
            var decoded = Decode(carrier);
            if (decoded == null || decoded.CoreFeatures != hello.CoreFeatures ||
                decoded.CarrierGameAssembly != hello.CarrierGameAssembly ||
                decoded.CarrierEoAssembly != hello.CarrierEoAssembly || decoded.CarrierEoSettings != hello.CarrierEoSettings)
                failures.Add("Dedicated managed carrier fingerprints failed to round-trip.");
            for (int length = baseline.Length + 1; length < carrier.Length; length++)
                if (Decode(carrier.Take(length).ToArray()) != null)
                    failures.Add("Dedicated HelloExt accepted a partial carrier fingerprint extension.");
        }

        private static void TestCargoAgeReplica(List<string> failures)
        {
            CargoStorageAgeMsg.Row Row(int cart, int days, uint stay) => new CargoStorageAgeMsg.Row
                { ItemId = 105, PrefabIndex = 53, Carrier = cart, Days = days, Revision = stay };
            var age = new CargoStorageAgeReplica();
            age.ConfirmMembership(1, 15); // join snapshot pose, not the age epoch
            if (!age.Receive(Row(1, 6, 8)) || !age.TryGetDays(53, 1, out int seen) || seen != 6)
                failures.Add("Snapshot pose revision must not hide a valid earlier cargo stay.");
            age.ConfirmMembership(1, 16); // unrelated pose
            if (!age.Receive(Row(1, 7, 8)) || !age.TryGetDays(53, 1, out seen) || seen != 7)
                failures.Add("A pose cannot advance the accepted stay floor.");
            age.ConfirmMembership(-1, 17);
            age.ConfirmMembership(1, 18);
            if (age.TryGetDays(53, 1, out _) || age.Receive(Row(1, 8, 8)))
                failures.Add("Delayed old age cannot apply to a new stay at the same cart.");
            if (!age.Receive(Row(1, 0, 18)) || !age.TryGetDays(53, 1, out seen) || seen != 0)
                failures.Add("State-before-age applies new stay.");
            age.InvalidateLocalMove(19); // optimistic withdrawal/redeposit
            if (age.TryGetDays(53, 1, out _) || age.Receive(Row(1, 1, 18)))
                failures.Add("Optimistic local membership must invalidate old stored age.");
            if (!age.Receive(Row(2, 0, 21)) || age.TryGetDays(53, 1, out _))
                failures.Add("Future age should buffer, not be applied to a different active cart.");
            age.ConfirmMembership(2, 21);
            if (!age.TryGetDays(53, 2, out seen) || seen != 0)
                failures.Add("Age-before-item-state applies after matching carrier materializes.");
        }

        private static void TestCargoAgeRetirement(List<string> failures)
        {
            var cache = new CargoStorageAgeCache(1);
            var ledger = new ClientItemLedger();
            CargoStorageAgeMsg.Row Row(int id, int days, uint stay) => new CargoStorageAgeMsg.Row
                { ItemId = id, PrefabIndex = 53, Carrier = 1, Days = days, Revision = stay };
            bool Receive(CargoStorageAgeMsg.Row row)
            {
                ledger.TryGet((uint)row.ItemId, out var item);
                return cache.Receive(row, item.IsTombstone, item.CargoAgeGenerationFloor);
            }
            // No live item exists yet; a trusted pending bootstrap age may reserve a slot.
            if (!Receive(Row(101, 6, 12)) || Receive(Row(102, 3, 10)))
                failures.Add("Cargo age cache did not buffer a pending replica within its capacity.");
            ledger.MarkTombstone(101, 12);
            ledger.RecordRetiredCargoAge(101, cache.Forget(101));
            if (Receive(Row(101, 7, 12)) || cache.TryGet(101, out _) || !Receive(Row(102, 3, 10)))
                failures.Add("Late age resurrected a retired replica or consumed the released capacity.");

            cache.Forget(102);
            ledger.TryAcceptSnapshot(101, 13, 0, 0, isBaseline: true, explicitRestore: true);
            if (Receive(Row(101, 7, 12)) || !Receive(Row(101, 0, 13)) ||
                !cache.TryGet(101, out var restored) || !restored.TryGetDays(53, 1, out int seen) || seen != 0)
                failures.Add("A same-ID authoritative restore accepted the retired stay or lost its current age.");

            // This and the authoritative item ledger are both cleared at the
            // session boundary. An old world must not pin capacity in a new one.
            cache.Clear();
            ledger.Clear();
            if (cache.TryGet(101, out _) || !Receive(Row(101, 2, 1)))
                failures.Add("World teardown retained the previous age or its generation fence.");
        }

        private static void TestExactMoneyOffers(List<string> failures)
        {
            byte[] Payload(MoneyOfferMsg msg)
            {
                var writer = new NetDataWriter();
                msg.Serialize(writer);
                return writer.CopyData();
            }
            MoneyOfferMsg Read(byte[] body) => Protocol.ReadBody(MsgType.MoneyOffer, new NetDataReader(body)) as MoneyOfferMsg;
            var id = new Guid("11223344-5566-7788-99aa-bbccddeeff00");
            var frame = new MoneyOfferMsg { FromNetId = 7, ToNetId = 8, Kind = MoneyOfferKind.Take, Currency = 2, Amount = 75 };
            var legacy = new byte[] { 7, 0, 0, 0, 8, 0, 0, 0, 2, 2, 75, 0, 0, 0 };
            if (!Payload(frame).SequenceEqual(legacy) || Read(legacy)?.Generation != Guid.Empty)
                failures.Add("Legacy money offer bytes changed");
            frame.Kind = MoneyOfferKind.TakeExact;
            frame.Generation = id;
            var exact = Payload(frame);
            legacy[8] = 5;
            if (!exact.SequenceEqual(legacy.Concat(id.ToByteArray())) ||
                Read(exact)?.Terms.Same(frame.Terms) != true ||
                Read(legacy) != null || Read(exact.Take(29).ToArray()) != null ||
                Read(exact.Concat(new byte[] { 1 }).ToArray()) != null ||
                Read(legacy.Concat(new byte[16]).ToArray()) != null)
                failures.Add("Exact offer generation was not proved by its fixed-size payload");
            var terms = frame.Terms;
            var next = new MoneyOfferTerms(Guid.NewGuid(), terms.Currency, terms.Amount);
            var unbound = new MoneyOfferTerms(Guid.Empty, terms.Currency, terms.Amount);
            if (!terms.AllowsTake(terms, id, 1f) ||
                terms.AllowsTake(next, id, 1f) || next.AllowsTake(terms, next.Generation, 1f) ||
                next.AllowsTake(next, id, 1f) || terms.AllowsTake(terms, id, 3.01f) ||
                terms.AllowsTake(new MoneyOfferTerms(id, 1, 75), id, 1f) ||
                terms.AllowsTake(new MoneyOfferTerms(id, 2, 74), id, 1f) ||
                terms.AllowsTake(default, id, 1f) || !unbound.AllowsTake(default, Guid.Empty, 1f) ||
                unbound.AllowsTake(new MoneyOfferTerms(Guid.Empty, 2, 74), Guid.Empty, 1f))
                failures.Add("Changed, republished, expired or legacy takes escaped the offer terms fence");

            var refused = frame.Refusal(MoneyOfferKind.UpgradeRequiredExact);
            var expected = (byte[])exact.Clone();
            expected[0] = 8; expected[4] = 7; expected[8] = 8;
            if (!Payload(refused).SequenceEqual(expected) ||
                Read(expected)?.IsRelayRefusal != true || !terms.MatchesStatus(refused, 8, id, 1f) ||
                terms.MatchesStatus(refused, 9, id, 1f) || next.MatchesStatus(refused, 8, next.Generation, 1f) ||
                terms.MatchesStatus(refused, 8, id, 3.01f) ||
                terms.DeliveryState(0.1f, null, 0) != MoneyOfferDeliveryState.Waiting ||
                terms.DeliveryState(3.01f, null, 0) != MoneyOfferDeliveryState.TimedOut ||
                terms.DeliveryState(7f, MoneyOfferKind.UpgradeRequiredExact, .1f) != MoneyOfferDeliveryState.UpgradeRequired ||
                terms.DeliveryState(7f, MoneyOfferKind.ReceivedExact, .1f) != MoneyOfferDeliveryState.Received ||
                terms.DeliveryState(7f, MoneyOfferKind.ReceivedExact, 3.01f) != MoneyOfferDeliveryState.TimedOut ||
                unbound.DeliveryState(90f, null, 0) != MoneyOfferDeliveryState.Legacy)
                failures.Add("Exact offer status must bind the active generation, recipient and timeout");
        }

        private static void TestDeckFenceAndAnchorWire(List<string> failures)
        {
            void Assert(bool cond, string msg) { if (!cond) failures.Add("Protocol " + Protocol.Version + ": " + msg); }

            // 1. BubbleAssignMsg FencedBoatIndices validated against Simulated U Slaved
            var memberAssign = new BubbleAssignMsg
            {
                BubbleId = 1, BubbleEpoch = 8, LeaderNetId = 2, Reason = BubbleAssignReason.Merge,
                MemberNetIds = new uint[] { 2, 3 },
                SimulatedBoatIndices = Array.Empty<ushort>(),
                SlavedBoatIndices = new ushort[] { 10, 1000 },
                PendingHandoverBoatIndices = Array.Empty<ushort>(),
                ProducerFeatures = ModFeatures.RandomEncounters,
                FencedBoatIndices = new ushort[] { 1000 },
                AnchorTransfers = new uint[] { 97,0 },
            };
            byte[] rawAssign = Protocol.Write(memberAssign).CopyData();
            var decAssign = Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(rawAssign, 1, rawAssign.Length)) as BubbleAssignMsg;
            Assert(decAssign != null && decAssign.AnchorTransfers != null && decAssign.AnchorTransfers.SequenceEqual(new uint[] { 97,0 }) && decAssign.FencedBoatIndices != null &&
                decAssign.FencedBoatIndices.Length == 1 && decAssign.FencedBoatIndices[0] == 1000 &&
                decAssign.PendingHandoverBoatIndices != null && decAssign.PendingHandoverBoatIndices.Length == 0,
                "member FencedBoatIndices must round-trip while leader PendingHandoverBoatIndices stays empty");

            // Invalid FencedBoatIndices (not in Simulated U Slaved) must fail serialization
            bool threw = false;
            try
            {
                Protocol.Write(new BubbleAssignMsg
                {
                    BubbleId = 1, BubbleEpoch = 8, LeaderNetId = 2,
                    SlavedBoatIndices = new ushort[] { 10 },
                    FencedBoatIndices = new ushort[] { 999 },
                });
            }
            catch { threw = true; }
            Assert(threw, "FencedBoatIndices outside Simulated U Slaved must be rejected");

            // A whole full server in one port, with more boats than the old limit of 512.
            var boats = Enumerable.Range(1, 5000).Select(i => (ushort)i).ToArray();
            byte[] crowd = Protocol.Write(new BubbleAssignMsg
            {
                BubbleId = 1, BubbleEpoch = 8, LeaderNetId = 2,
                MemberNetIds = Enumerable.Range(2, 250).Select(i => (uint)i).ToArray(),
                SimulatedBoatIndices = boats, PendingHandoverBoatIndices = boats, FencedBoatIndices = boats,
            }).CopyData();
            var crowdRead = Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(crowd, 1, crowd.Length)) as BubbleAssignMsg;
            Assert(crowdRead != null && crowdRead.MemberNetIds.Length == 250 && crowdRead.SimulatedBoatIndices.SequenceEqual(boats) &&
                crowdRead.FencedBoatIndices.SequenceEqual(boats), "a full server in one bubble must receive its assignment");

            // 2. DeckFenceWire FenceState & ItemRequestRejected round-trip + truncation rejection
            var fenceEnv = DeckFenceWire.EncodeFenceState(new DeckFenceStateFrame(1, 8, 1000, 2, false, 97));
            byte[] fenceBytes = Protocol.Write(fenceEnv).CopyData();
            var fenceDec = Protocol.ReadBody(MsgType.BubbleControlEnvelope, new NetDataReader(fenceBytes, 1, fenceBytes.Length)) as BubbleControlEnvelopeMsg;
            Assert(DeckFenceWire.TryReadFenceState(fenceDec, out var f) &&
                f.BubbleId == 1 && f.BubbleEpoch == 8 && f.BoatIndex == 1000 && f.Generation == 2 && !f.Fenced && f.AuthorityTransfer == 97,
                "DeckFenceState must round-trip cleanly");
            var cutFence = new BubbleControlEnvelopeMsg { SubType=fenceEnv.SubType, Payload=new byte[fenceEnv.Payload.Length-1] };
            Array.Copy(fenceEnv.Payload,cutFence.Payload,cutFence.Payload.Length);
            Assert(!DeckFenceWire.TryReadFenceState(cutFence,out _),"a truncated anchor grant must not reopen the fence");

            var rejEnv = DeckFenceWire.EncodeItemRequestRejected(new ItemRequestRejectedFrame(
                42, 1191441931, ItemAction.Drop, 1000, 1, 8, ItemRejectReason.HandoverFence));
            byte[] rejBytes = Protocol.Write(rejEnv).CopyData();
            var rejDec = Protocol.ReadBody(MsgType.BubbleControlEnvelope, new NetDataReader(rejBytes, 1, rejBytes.Length)) as BubbleControlEnvelopeMsg;
            Assert(DeckFenceWire.TryReadItemRequestRejected(rejDec, out var rj) &&
                rj.RequestId == 42 && rj.InstanceId == 1191441931 && rj.Action == ItemAction.Drop &&
                rj.BoatIndex == 1000 && rj.Reason == ItemRejectReason.HandoverFence,
                "ItemRequestRejected must round-trip cleanly");

            // 2b. ShipyardPreviewWire round-trip, clear (BoatIndex=0), and malformed payload rejection
            var spEnv = ShipyardPreviewWire.Encode(3, 9, 101);
            byte[] spBytes = Protocol.Write(spEnv).CopyData();
            Assert(ShipyardPreviewWire.IsEnvelope(new ArraySegment<byte>(spBytes, 1, spBytes.Length - 1)),
                "ShipyardPreviewWire.IsEnvelope must match encoded subtype");
            var spDec = Protocol.ReadBody(MsgType.BubbleControlEnvelope, new NetDataReader(spBytes, 1, spBytes.Length)) as BubbleControlEnvelopeMsg;
            Assert(ShipyardPreviewWire.TryRead(spDec, out var spFrame) &&
                spFrame.BubbleId == 3 && spFrame.BubbleEpoch == 9 && spFrame.BoatIndex == 101,
                "ShipyardPreviewWire active frame must round-trip");
            var spClearEnv = ShipyardPreviewWire.Encode(3, 9, 0);
            byte[] spClearBytes = Protocol.Write(spClearEnv).CopyData();
            var spClearDec = Protocol.ReadBody(MsgType.BubbleControlEnvelope, new NetDataReader(spClearBytes, 1, spClearBytes.Length)) as BubbleControlEnvelopeMsg;
            Assert(ShipyardPreviewWire.TryRead(spClearDec, out var spClear) &&
                spClear.BubbleId == 3 && spClear.BubbleEpoch == 9 && spClear.BoatIndex == 0,
                "ShipyardPreviewWire clear frame must round-trip");
            Assert(!ShipyardPreviewWire.TryRead(new BubbleControlEnvelopeMsg { SubType = ShipyardPreviewWire.Subtype, Payload = new byte[4] }, out _),
                "ShipyardPreviewWire must reject truncated payloads");
            Assert(!ShipyardPreviewWire.TryRead(ShipyardPreviewWire.Encode(3, 9, ushort.MaxValue), out _),
                "ShipyardPreviewWire must reject sentinel BoatIndex=ushort.MaxValue");

            // 3. AnchorSnapshotDto v2 with pose round-trip
            var sinkRot = new UnityEngine.Quaternion(0.1f, 0.2f, 0.3f, 0.92736185f);
            var snap = new VesselHandoverSnapshotMsg
            {
                HandoverId = 9, NewEpoch = 8, BoatIndex = 1000, Generation = 2, Tick = 5000L,
                WaterIntakeChunk = .625f, Sunk = true, SunkTime = .375f, SinkRotation = sinkRot,
                Damage = new BoatDamageDto { WaterLevel = 1f },
                RealPos = new UnityEngine.Vector3(10f, 0f, 20f), Rot = UnityEngine.Quaternion.identity,
                Anchor = new AnchorSnapshotDto
                {
                    Set = false, Held = false, CurrentLength = 0.25f, HasPose = true,
                    Frame = CoordFrame.World,
                    Pos = new UnityEngine.Vector3(12f, -3.5f, 24f),
                    Rot = UnityEngine.Quaternion.identity,
                },
            };
            byte[] snapBytes = Protocol.Write(snap).CopyData();
            var snapDec = Protocol.ReadBody(MsgType.VesselHandoverSnapshot, new NetDataReader(snapBytes, 1, snapBytes.Length)) as VesselHandoverSnapshotMsg;
            Assert(snapDec != null && snapDec.Anchor.HasPose && snapDec.Anchor.Frame == CoordFrame.World &&
                Math.Abs(snapDec.Anchor.Pos.y - (-3.5f)) < 1e-4f,
                "AnchorSnapshotDto v2 live pose must round-trip");

            Assert(snapDec != null && snapDec.WaterIntakeChunk == .625f && snapDec.Sunk && snapDec.SunkTime == .375f &&
                snapDec.Damage.WaterLevel == 1f &&
                Math.Abs(snapDec.SinkRotation.x - sinkRot.x) < 1e-5f &&
                Math.Abs(snapDec.SinkRotation.y - sinkRot.y) < 1e-5f &&
                Math.Abs(snapDec.SinkRotation.z - sinkRot.z) < 1e-5f &&
                Math.Abs(snapDec.SinkRotation.w - sinkRot.w) < 1e-5f, "live handover lost bilge or sink rotation state");
            var bilge = new BoatDamageStateMsg { BoatIndex = 1000, Generation = 2, Sunk = true, SunkTime = .375f, WaterLevel = 1f, SinkRotation = sinkRot };
            byte[] bilgeBytes = Protocol.Write(bilge).CopyData();
            var decoded = Protocol.ReadBody(MsgType.BoatDamageState, new NetDataReader(bilgeBytes, 1, bilgeBytes.Length)) as BoatDamageStateMsg;
            Assert(decoded != null && decoded.Sunk && decoded.SunkTime == .375f &&
                Math.Abs(decoded.SinkRotation.x - sinkRot.x) < 1e-5f &&
                Math.Abs(decoded.SinkRotation.w - sinkRot.w) < 1e-5f &&
                bilgeBytes.Length == 60, "late join lost sinking progress or sink rotation");
            var opHull = new ItemOperationResultMsg { OperationId = 7, Actor = 2, Hull = new[] { bilge } };
            byte[] opHullBytes = Protocol.Write(opHull).CopyData();
            var opHullDec = Protocol.ReadBody(MsgType.ItemOperationResult, new NetDataReader(opHullBytes, 1, opHullBytes.Length)) as ItemOperationResultMsg;
            Assert(opHullDec != null && opHullDec.Hull.Length == 1 &&
                Math.Abs(opHullDec.Hull[0].SinkRotation.z - sinkRot.z) < 1e-5f,
                "ItemOperationResult hull entry must round-trip 59-byte BoatDamageStateMsg");

            // 4. BoatStateMsg & FarBoatStateMsg SimWaveYmm encoding/decoding
            Assert(BoatStateMsg.EncodeSimWaveY(float.NaN) == 0 &&
                BoatStateMsg.EncodeSimWaveY(float.PositiveInfinity) == 0 &&
                BoatStateMsg.EncodeSimWaveY(50f) == 32000 &&
                BoatStateMsg.EncodeSimWaveY(-50f) == -32000 &&
                Math.Abs(BoatStateMsg.DecodeSimWaveY(BoatStateMsg.EncodeSimWaveY(-1.425f)) - (-1.425f)) < 0.002f,
                "SimWaveY fixed-point codec must clamp extremes and preserve millimeter precision");

            var bs = new BoatStateMsg { NetId = 3, BoatIndex = 1000, Tick = 100, MotionRate = 8f, SimWaveYmm = BoatStateMsg.EncodeSimWaveY(1.234f) };
            byte[] bsBytes = Protocol.Write(bs).CopyData();
            var bsDec = Protocol.ReadBody(MsgType.BoatState, new NetDataReader(bsBytes, 1, bsBytes.Length)) as BoatStateMsg;
            Assert(bsDec != null && bsDec.SimWaveYmm == 1234 && bsDec.MotionRate == 8f, "BoatStateMsg SimWaveYmm must round-trip");
            INetMessage BoatRoundTrip(INetMessage message)
            {
                var bytes = Protocol.Write(message).CopyData();
                return Protocol.ReadBody(message.Type, new NetDataReader(bytes, 1, bytes.Length));
            }
            var offer = (HelloExtAckMsg)BoatRoundTrip(new HelloExtAckMsg { Mode = 0, StampedBoatState = true });
            var proof = new HelloExtMsg
            {
                RequestedMode = 1 | HelloExtMsg.ModeFlagWorldContent, ProtocolVersion = Protocol.Version,
                CoreFeatures = HelloExtClientFeatures.ScopedItemStreamsV1, WorldContentScrollPresentation = true
            };
            Assert(!((HelloExtMsg)BoatRoundTrip(proof)).StampedBoatState, "R06 legacy proof keeps direct poses");
            proof.StampedBoatState = offer.StampedBoatState;
            Assert(BoatRoundTrip(proof) is HelloExtMsg echoed && echoed.StampedBoatState &&
                echoed.WorldContentScrollPresentation, "R06 negotiate stamped BoatState alongside other capabilities");

            RelayStampedEnvelopeMsg RelayPose(long tick, uint epoch, uint leader)
            {
                bs.Tick = tick;
                bs.RealPos = new UnityEngine.Vector3(leader, 0, 0);
                var body = new NetDataWriter();
                bs.Serialize(body);
                var bytes = Protocol.Write(new RelayStampedEnvelopeMsg
                {
                    BubbleId = 7, BubbleEpoch = epoch, TrueSenderNetId = leader,
                    InnerMsgType = MsgType.BoatState, InnerPayload = body.CopyData()
                }).CopyData();
                return (RelayStampedEnvelopeMsg)Protocol.ReadBody(MsgType.RelayStampedEnvelope,
                    new NetDataReader(bytes, 1, bytes.Length));
            }
            var delayedA1 = RelayPose(1100, 8, 41);
            var delayedA2 = RelayPose(1150, 8, 41);
            Assert(BoatStateMsg.ReadCurrentRelay(delayedA1, 7, 8, 41)?.Tick == 1100 &&
                BoatStateMsg.ReadCurrentRelay(delayedA1, 7, 9, 42) == null &&
                BoatStateMsg.ReadCurrentRelay(delayedA2, 7, 9, 42) == null &&
                BoatStateMsg.ReadCurrentRelay(delayedA2, 7, 9, 41) == null &&
                BoatStateMsg.ReadCurrentRelay(delayedA2, 7, 8, 42) == null &&
                BoatStateMsg.ReadCurrentRelay(delayedA2, 6, 8, 41) == null,
                "R06 delayed A pair must not enter C's pose buffer after reassignment");
            var firstB = BoatStateMsg.ReadCurrentRelay(RelayPose(1125, 9, 42), 7, 9, 42);
            Assert(firstB?.Tick == 1125 && firstB.RealPos.x == 42, "R06 accept first B below delayed A tick");

            var fbs = new FarBoatStateMsg { BoatIndex = 10, Generation = 1, Tick = 200, MotionRate = 2f, SimWaveYmm = BoatStateMsg.EncodeSimWaveY(-2.345f) };
            byte[] fbsBytes = Protocol.Write(fbs).CopyData();
            var fbsDec = Protocol.ReadBody(MsgType.FarBoatState, new NetDataReader(fbsBytes, 1, fbsBytes.Length)) as FarBoatStateMsg;
            Assert(fbsDec != null && fbsDec.SimWaveYmm == -2345 && fbsDec.MotionRate == 2f, "FarBoatStateMsg SimWaveYmm must round-trip");
        }

        private static void TestWalletTradeWire(List<string> failures)
        {
            WalletDeltaMsg Decode(byte[] packet) => Protocol.ReadBody(MsgType.WalletDelta,
                new NetDataReader(packet, 1, packet.Length)) as WalletDeltaMsg;
            var msg = new WalletDeltaMsg
            {
                Seq = 0x80000002u, TradeId = Guid.NewGuid(), Sale = true, Delta = new[] { 5, 0, 0, 0 },
                TradeItems = Enumerable.Range(1, WalletDeltaMsg.MaxTradeItems).Select(i => (uint)i).ToArray()
            };
            byte[] valid = Protocol.Write(msg).CopyData();
            var roundTrip = Decode(valid);
            if (roundTrip == null || !roundTrip.Sale || roundTrip.TradeId != msg.TradeId ||
                roundTrip.Seq != msg.Seq || !roundTrip.TradeItems.SequenceEqual(msg.TradeItems))
                failures.Add("WalletDelta lost a grouped trade or shared wallet bit");
            int firstId = valid.Length - 4 * msg.TradeItems.Length;
            void Reject(string reason, Action<byte[]> corrupt)
            {
                var bytes = (byte[])valid.Clone();
                corrupt(bytes);
                if (Decode(bytes) != null) failures.Add("WalletDelta accepted " + reason);
            }
            Reject("a duplicate item", b => Array.Copy(b, firstId, b, firstId + 4, 4));
            Reject("an empty item", b => Array.Clear(b, firstId, 4));
            Reject("an invalid direction", b => b[firstId - 1] = 2);
            Reject("a missing operation key", b => Array.Clear(b, firstId - 17, 16));
            Reject("a mismatched count", b => b[firstId - 19]++);
            if (Decode(valid.Concat(new byte[] { 1 }).ToArray()) != null)
                failures.Add("WalletDelta accepted trailing data");
        }

        private static int Main(string[] args)
        {
            var failures = new List<string>();
            NativeWaterProjectionTests.Run(failures);
            DeckChartEditRetryTests.Run(failures);
            ItemTemplateWireTests.Run(failures);
            NativeShelfCheckoutWireTests.Run(failures);
            TestWalletTradeWire(failures);
            TestCargoUnitQuoteWire(failures);
            TestCabinDoorWire(failures);
            int wireVersion = Protocol.Version;
            if (wireVersion != 164 || Protocol.CanJoinAdvertised(wireVersion - 1, true) ||
                !Protocol.CanJoinAdvertised(wireVersion, true) || Protocol.CanJoinAdvertised(wireVersion, false))
                failures.Add("accelerated mod file transfer requires a matching WorldServer protocol 164");
            TestProtocol161CrestWaveWire(failures);
            TestTicket163CartAndAckWire(failures);
            TestTicket163CatalogWire(failures);
            TestTicket163WriterAndWaveWire(failures);
            TestTicket163EconomyWire(failures);
            TestPrefabInventory(failures);
            TestDeckFenceAndAnchorWire(failures);
            var anchorWire = Protocol.Write(new AnchorStateMsg { CanPull = true }).CopyData();
            var modLoad = new AnchorStateMsg { Resistance = -2.5f, AuthorityTransfer = 17 };
            var modWire = Protocol.Write(modLoad).CopyData();
            var modRead = Protocol.ReadBody(MsgType.AnchorState, new NetDataReader(modWire, 1, modWire.Length)) as AnchorStateMsg;
            if (modRead?.Resistance != -2.5f || modRead.AuthorityTransfer != 17)
                failures.Add("Finite mod-supplied load or transfer changed in transit.");
            foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            {
                Array.Copy(BitConverter.GetBytes(invalid), 0, anchorWire, anchorWire.Length - sizeof(float), sizeof(float));
                if (Protocol.ReadBody(MsgType.AnchorState, new NetDataReader(anchorWire, 1, anchorWire.Length)) != null)
                    failures.Add("Invalid anchor resistance was accepted.");
            }
            TestLegacyCharacterWire(failures);
            TestFastSleep157Wire(failures);
            TestAdminQuarantineProjection(failures);
            DedicatedProtocol143Tests.Run(failures);
            BaselineWireGoldens.Run(failures);
            Dedicated143WireGoldens.Run(failures);
            Routed143WireGoldens.Run(failures);
            var mooringCancel = new MooringCarryCancelMsg
            {
                BoatIndex = 1000, LayoutHash = 0x12345678, Generation = 9, Index = 2,
                PreviousLeader = 7, PickupRequestId = 0x01abcdef, Bubble = 21, Epoch = 16,
            };
            if (BitConverter.ToString(Protocol.Write(mooringCancel).CopyData()) !=
                    "B6-E8-03-78-56-34-12-09-00-00-00-02-00-07-00-00-00-EF-CD-AB-01-15-00-00-00-10-00-00-00" ||
                !MessageDirection.IsBubbleLeaderRequest(MsgType.MooringCarryCancel) ||
                MessageDirection.IsBubbleBroadcastState(MsgType.MooringCarryCancel) ||
                PeerExt.ChannelFor(MsgType.MooringCarryCancel) != PeerExt.ChannelFor(MsgType.MooringCarryRequest))
                failures.Add("Native 1.0.3 mooring cancel bytes, direction or ordered channel drift");
            ScopedAuthorityProtocolTests.Run(failures);
            JoinRefreshWireTests.Run(failures);
            ModWorldOperationProtocolTests.Run(failures);
            NativeLampSocketWireTests.Run(failures);
            NativeLampSocketProjectionTests.Run(failures);
            TestHorizonVisualWire(failures);
            TestExactMoneyOffers(failures);
            SecureCryptoTests.Run(failures);
            TestPayoffWire(failures);
            TestCargoAgeNegotiationWire(failures);
            TestMissionPortPolicyAcknowledgement(failures);
            TestDedicatedRiskCapabilities(failures);
            TestNativeWaterReceiptCapability(failures);
            TestLegacyRefitReceiptOffer(failures);
            TestScrollPresentationCapability(failures);
            TestPrivateMirrorEnvelope(failures);
            TestCargoAgeReplica(failures);
            TestCargoAgeRetirement(failures);
            if (args.Contains("--dedicated-parity-only"))
            {
                TestDirection(failures);
                foreach (string failure in failures) Console.Error.WriteLine("FAIL " + failure);
                if (failures.Count == 0) Console.WriteLine("PASS Dedicated 143 wire, message direction (2 groups)");
                return failures.Count == 0 ? 0 : 1;
            }
            TestMarketQuotes(failures);
            var messageTypes = typeof(INetMessage).Assembly.GetTypes()
                .Where(t => typeof(INetMessage).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null)
                .OrderBy(t => t.Name)
                .ToList();

            if (args.Contains("--routing-matrix"))
            {
                foreach (string row in RoutingMatrix(messageTypes)) Console.WriteLine(row);
                return 0;
            }
            CheckRoutingMatrix(messageTypes, failures);

            foreach (var type in messageTypes)
            {
                try
                {
                    var msg = type == typeof(CrestPrewarmVisualMsg)
                        ? NewCrestFixture()
                        : type == typeof(WavePhasesMsg)
                            ? NewWavePhasesFixture()
                            : (INetMessage)Activator.CreateInstance(type);
                    var writer = Protocol.Write(msg);
                    var reader = new NetDataReader(writer.Data, 0, writer.Length);
                    var wireType = (MsgType)reader.GetByte();
                    if (wireType != msg.Type)
                    {
                        failures.Add(type.Name + ": wrote " + wireType + ", expected " + msg.Type);
                        continue;
                    }

                    var clone = Protocol.ReadBody(wireType, reader);
                    if (clone == null)
                    {
                        failures.Add(type.Name + ": Protocol.ReadBody returned null for " + wireType);
                        continue;
                    }
                    if (clone.GetType() != type)
                        failures.Add(type.Name + ": decoded as " + clone.GetType().Name);
                }
                catch (Exception e)
                {
                    failures.Add(type.Name + ": " + e.GetType().Name + " " + e.Message);
                }
            }

            foreach (MsgType type in Enum.GetValues(typeof(MsgType)))
            {
                if (type == MsgType.InteractRequest || type == MsgType.Hello || type == MsgType.HelloAck ||
                    type == MsgType.PauseRequest || type == MsgType.SaveSnapshotBegin || type == MsgType.SaveSnapshotChunk ||
                    type == MsgType.SaveSnapshotEnd || type == MsgType.ClientWorldLoaded || type == MsgType.SessionRoster)
                    continue; // reserved numbers without a message body; TestDirection checks they stay closed
                if (!messageTypes.Any(t => ((INetMessage)Activator.CreateInstance(t)).Type == type))
                    failures.Add("MsgType " + type + " has no INetMessage implementation");
            }

            TestSleepOrdering(failures);
            TestDirection(failures);
            TestOversizedCounts(failures);
            TestDeckForceBatches(failures);
            TestOperationFieldMerge(failures);
            TestVittlesState(failures);
            TestCargoTradeJournal(failures);
            // The old frame remains valid and has a null pending list. An opted-in
            // server can explicitly say that a new vessel has no handover underway.
            var handoverAssign = new BubbleAssignMsg { BubbleId = 1, BubbleEpoch = 4, LeaderNetId = 2,
                SimulatedBoatIndices = new ushort[] { 1020, 1021 }, PendingHandoverBoatIndices = new ushort[] { 1020 } };
            var armed = Protocol.Write(handoverAssign).CopyData();
            var roundtripAssign = Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(armed, 1, armed.Length)) as BubbleAssignMsg;
            if (roundtripAssign == null || !roundtripAssign.PendingHandoverBoatIndices.SequenceEqual(new ushort[] { 1020 }))
                failures.Add("Negotiated handover must only fence boat #1020.");
            if (Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(armed, 1, armed.Length - 1)) != null)
                failures.Add("Truncated deck fence was accepted.");
            handoverAssign.PendingHandoverBoatIndices = Array.Empty<ushort>();
            var cold = Protocol.Write(handoverAssign).CopyData();
            var coldAssign = Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(cold, 1, cold.Length)) as BubbleAssignMsg;
            if (coldAssign?.PendingHandoverBoatIndices?.Length != 0)
                failures.Add("Explicit cold wake was not distinguished from a legacy assignment.");
            handoverAssign.PendingHandoverBoatIndices = null;
            var legacyAssign = Protocol.Write(handoverAssign).CopyData();
            if (!(Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(legacyAssign, 1, legacyAssign.Length)) is BubbleAssignMsg legacyHandover) ||
                legacyHandover.PendingHandoverBoatIndices != null || legacyAssign.Length + 3 != cold.Length)
                failures.Add("Legacy BubbleAssign framing changed.");
            handoverAssign.PendingHandoverBoatIndices = new ushort[] { 1022 };
            try { Protocol.Write(handoverAssign); failures.Add("Deck fence named an unassigned vessel."); }
            catch (System.IO.InvalidDataException) { }
            if (!NpcBoatRouting.ProducerChanged(7, 42, 7, 43) ||
                !NpcBoatRouting.ProducerChanged(7, 42, 8, 42) ||
                NpcBoatRouting.ProducerChanged(7, 42, 7, 42))
                failures.Add("NPC mirror must retire on source change, not ordinary same-source traffic.");
            float lease = NpcBoatRouting.SlotLeaseSeconds(32, 8, 5f);
            float silent = 0f;
            for (int i = 0; i < 200; i++)
                if (NpcBoatRouting.AdvanceLease(ref silent, 0.25f, true, lease))
                    failures.Add("Paused NPC slot lost its authority lease.");
            if (silent != 0f || NpcBoatRouting.AdvanceLease(ref silent, 60f, false, lease) || silent > 0.25f)
                failures.Add("A single stall retired a valid NPC slot.");
            for (int i = 1; i < 47; i++)
                if (NpcBoatRouting.AdvanceLease(ref silent, 0.25f, false, lease))
                    failures.Add("NPC mirror expired too early.");
            if (!NpcBoatRouting.AdvanceLease(ref silent, 0.25f, false, lease) ||
                NpcBoatRouting.SlotLeaseSeconds(1024, 8, 5f) < 100f)
                failures.Add("NPC mirror failed to expire or ignored the dormant sweep budget.");
            int populated = 0, truncated = 0;
            TestChannelRouting(failures);
            TestVoiceProtocol(failures);
            TestPooledDeserialization(failures);
            TestNetRegistry(failures);
            TestRadioAndPaintingsProtocol(failures);
            TestModApiProtocol(failures);
            EconomyManifestWireTests.Run(failures);
            TestWorldGameplayProtocol(failures, ref populated, ref truncated);
            foreach (PlayerSoundKind kind in Enum.GetValues(typeof(PlayerSoundKind)))
                CheckPopulatedMessage(new PlayerSoundMsg { ActorNetId = 3, Kind = kind, Flags = 1, Param = 42 },
                    failures, ref populated, ref truncated);
            CheckPopulatedMessage(new PauseStateMsg { Revision = 19, Reasons = WorldPauseReason.Manual | WorldPauseReason.Loading, HostTimeScale = 4f }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new EnvStateMsg { Tick = 12000, PauseRevision = 19, HostTimeScale = 4f, HasSun = true, InitialTimescale = 1.5f }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceRequestMsg { Action = DiceAction.Place, TableId = 38, Epoch = 14, RequestId = 77, Revision = 90, TurnId = 2, BoatIndex = 511, Stake = 15, MatchId = Guid.NewGuid().ToString("N"), Mask = 5, Flag = true, X = 2.5f, Y = 1.3f, Z = -4, Yaw = 120 }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceStateMsg { TableId = 38, Epoch = 14, Revision = 99, TurnId = 3, RollId = 4, ClockRevision = 7, OwnerNetId = 3, Stake = 25, StakeCurrency = 2, StakesAllowed = true, BoatIndex = 511, MatchId = Guid.NewGuid().ToString("N"), ClockEpoch = "clock", Phase = 4, ResumePhase = 3, Faces = new byte[] { 4, 4, 2 }, HeldMask = 3, RollHeldMask = 3, Running = true, AnchorTick = 1000, ElapsedMs = 700, PresentationAtMs = 500, Players = Enumerable.Range(0, 5).Select(i => new DicePlayerData { Identity = Guid.NewGuid().ToString("N"), Name = "Player " + i, NetId = (uint) i + 1, Connected = true, Ready = true, Scores = new[] { 14, 21, 30 }, Scored = new[] { true, true, true } }).ToArray() }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceResultMsg { RequestId = 7, Revision = 90, Result = DiceResultKind.ResyncNeeded, Detail = "changed" }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceBaselineMsg { Revision = 100, Tables = new uint[] { 3, 4, 5 } }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceJournalMsg { Text = "Player 1: 42 points" }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceRequestMsg { Action = DiceAction.LiarBid, TableId = 18, Revision = 7, TurnId = 3, Stake = 12, Mask = 5 }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new DiceStateMsg { Mode = 1, TableId = 18, Phase = 11, ResumePhase = 11, Seat = 1,
                LiarFace = 5, LiarQuantity = 12, LiarSeat = 0, LiarRound = 4, DiceLeft = new byte[] { 3, 4, 0, 0, 0 },
                LiarHands = Enumerable.Range(0, 25).Select(i => i >= 5 && i < 9 ? (byte) 5 : (byte) 0).ToArray(),
                Players = new[] { new DicePlayerData { Name = "Host", NetId = 1 }, new DicePlayerData { Name = "Guest", NetId = 2 } }
            }, failures, ref populated, ref truncated);
            foreach (var type in messageTypes.Where(t => t.GetField("LayoutHash") != null || t == typeof(SpawnObjectMsg) ||
                t == typeof(FishCatchMsg) || t == typeof(ItemRequestMsg) || t == typeof(ItemStateMsg) || t == typeof(StormStateMsg) || t == typeof(ChartRequestMsg) || t == typeof(ChartStateMsg) || t == typeof(DirtRequestMsg) || t == typeof(DirtStateMsg) || t == typeof(OrbRequestMsg) || t == typeof(OrbStateMsg) || t == typeof(WindRequestMsg) || t == typeof(InstrumentRequestMsg) || t == typeof(InstrumentStateMsg) || t == typeof(ItemOperationResultMsg) || typeof(RefitBody).IsAssignableFrom(t)))
            {
                foreach (ushort boat in new ushort[] { 1, 511, 65534 })
                {
                    try
                    {
                        var msg = (INetMessage)Activator.CreateInstance(type);
                        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                            field.SetValue(msg, Sample(field.FieldType));
                        type.GetField("BoatIndex")?.SetValue(msg, boat);
                        type.GetField("LayoutHash")?.SetValue(msg, 0xFEDCBA98u);
                        if (msg is MooringStateMsg mooring)
                        {
                            mooring.StateAvailable = boat != 511;
                            mooring.IsInteraction = boat != 511;
                        }
                        if (msg is HatchSnapshotMsg hatch) hatch.Open = boat != 511;
                        if (msg is SpawnObjectMsg spawn) { spawn.IsSnapshot = boat != 511; spawn.IsBaselineItem = boat == 511; }
                        if (msg is AnchorRequestMsg anchorRequest) { anchorRequest.Held = boat != 511; anchorRequest.Frame = boat == 511 ? CoordFrame.World : CoordFrame.Boat; }
                        if (msg is AnchorStateMsg anchorState) anchorState.Set = boat != 511;
                        if (msg is ItemStateMsg itemState)
                        {
                            itemState.Amount = boat == 511 ? 0f : 1f;
                            itemState.PoseTick = boat == 511 ? long.MinValue : itemState.Tick - 143;
                        }
                        if (msg is ItemRequestMsg itemRequest) { itemRequest.Action = ItemAction.State; itemRequest.Amount = boat == 511 ? 0f : 1f; }
                        if (msg is DirtStateMsg dirt) { dirt.Chunk = 1; dirt.Chunks = 2; }
                        if (msg is RefitBody refit)
                        {
                            // Shipyard Expansion adds paint slots after the game's five.
                            refit.CustomColors = boat == 511 ? new[] { -1, 0, 7, 18, 5 } : new[] { -1, 0, 7, 18, 5, -1, 3 };
                            refit.CleanedSurfaces = new[] { -1, 2 };
                        }
                        if (msg is ChartStateMsg chart) { chart.Chunk = 1; chart.Chunks = 2; }
                        var writer = Protocol.Write(msg);
                        var reader = new NetDataReader(writer.Data, 1, writer.Length);
                        var clone = Protocol.ReadBody(msg.Type, reader);
                        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                            if (!Equal(field.GetValue(msg), field.GetValue(clone)))
                                throw new Exception("round-trip mismatch: " + field.Name);
                        if (reader.AvailableBytes != 0) throw new Exception("unconsumed payload");
                        populated++;
                        for (int length = 0; length < writer.Length - 1; length++)
                        {
                            byte[] cut = new byte[length];
                            Buffer.BlockCopy(writer.Data, 1, cut, 0, length);
                            if (Protocol.ReadBody(msg.Type, new NetDataReader(cut)) != null)
                                throw new Exception("accepted truncated body length " + length);
                            truncated++;
                            if (Protocol.ReadBody(msg.Type, new NetDataReader(writer.Data, 1, length + 1)) != null)
                                throw new Exception("accepted truncated pooled body length " + length);
                            truncated++;
                        }
                    }
                    catch (Exception e) { failures.Add(type.Name + " boat=" + boat + ": " + e.Message); }
                }
            }

            foreach (int colors in new[] { 1, 4, 33 })
            {
                bool refused = false;
                try { Protocol.Write(new RefitStateMsg { CustomColors = new int[colors] }); }
                catch (System.IO.InvalidDataException) { refused = true; }
                if (!refused) failures.Add("RefitState accepted " + colors + " hull colors.");
            }

            var freightSpawn = new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = 71, PrefabIndex = 12,
                MissionIndex = 1, AuthorRequester = 12, Revision = 4, NativeConsumeRevision = 17,
            };
            var legacyFreight = Protocol.Write(freightSpawn);
            var legacyDecoded = Protocol.ReadBody(MsgType.SpawnObject,
                new NetDataReader(legacyFreight.Data, 1, legacyFreight.Length)) as SpawnObjectMsg;
            if (legacyDecoded == null || legacyDecoded.FreightId != Guid.Empty)
                failures.Add("Legacy SpawnObject corrupts the optional freight identity.");
            if (legacyDecoded?.NativeConsumeRevision != 0)
                failures.Add("SpawnObject leaked client-only consumption metadata.");
            freightSpawn.Given = true;
            var givenSpawn = Protocol.Write(freightSpawn);
            var givenDecoded = Protocol.ReadBody(MsgType.SpawnObject, new NetDataReader(givenSpawn.Data, 1, givenSpawn.Length)) as SpawnObjectMsg;
            if (legacyDecoded == null || legacyDecoded.Given || givenDecoded == null || !givenDecoded.Given || givenSpawn.Length != legacyFreight.Length)
                failures.Add("SpawnObject lost the mark of a given item.");
            else populated++;
            freightSpawn.Given = false;
            freightSpawn.FreightId = new Guid("32d9d930-c996-4f8e-b47d-78839979e130");
            var managedFreight = Protocol.Write(freightSpawn);
            var managedDecoded = Protocol.ReadBody(MsgType.SpawnObject,
                new NetDataReader(managedFreight.Data, 1, managedFreight.Length)) as SpawnObjectMsg;
            if (managedDecoded == null || managedDecoded.FreightId != freightSpawn.FreightId ||
                managedFreight.Length != legacyFreight.Length + 16 ||
                !managedFreight.Data.Take(legacyFreight.Length).SequenceEqual(legacyFreight.Data.Take(legacyFreight.Length)))
                failures.Add("Bound SpawnObject did not preserve its legacy prefix and freight identity.");
            else populated++;
            for (var n = legacyFreight.Length + 1; n < managedFreight.Length; n++)
            {
                if (Protocol.ReadBody(MsgType.SpawnObject, new NetDataReader(managedFreight.Data, 1, n)) != null)
                    failures.Add("SpawnObject accepted a partial freight identity.");
                else truncated++;
            }

            foreach (INetMessage msg in new INetMessage[] {
                new ItemOperationRequestMsg
                {
                    OperationId = 29,
                    Changes = Enum.GetValues(typeof(ItemOperationFields)).Cast<ItemOperationFields>()
                        .Where(field => field != ItemOperationFields.None).Select(field => new ItemOperationChange
                        {
                            Fields = field, OilSourceId = 17, OilSourcePrefab = 9,
                            Values = (ItemStateMsg)Sample(typeof(ItemStateMsg)),
                        }).ToArray(),
                },
                new ItemOperationRequestMsg
                {
                    OperationId = 30, WorldEffects = ItemOperationBody.SealCrate,
                    SealNailsId = 12, SealNailsPrefab = 14, SealNailsDelta = -1,
                    Created = new[] { new CreatedItemState { LocalId = 32, State = new ItemStateMsg { PrefabIndex = 42, CargoPort = -1 } } },
                    Consumed = new[] { 32, 33 },
                },
                new EconomicEventsStateMsg
                {
                    Revision = 20, BaseRevision = 19,
                    Entries = new[] { new EconomicEventEntry { Port = 3, Event = 7, StartDay = 21, EndDay = 28 },
                        new EconomicEventEntry { Port = 4, Event = -1, StartDay = -1, EndDay = -1 } },
                },
                new TradePurchaseMsg
                {
                    World = Guid.NewGuid(), Trade = Guid.NewGuid(), BetterTradeBook = true,
                    Purchases = new[] { new TradePurchaseLine { Author = Guid.NewGuid(), CargoPort = 2,
                        Item = new FishCatchMsg { RequestId = 15, PrefabIndex = 19, Sold = true } } },
                    Sales = new[] { new TradeSaleLine { Author = Guid.NewGuid(), Instance = 29, Prefab = 19 } },
                    Market = new[] { new TradeMarketEffect { Port = 2, Good = 7, Supply = -1, Traded = -1 } },
                    SharedWallet = new[] { 0, -17, -2 },
                    PersonalWallet = new[] { 0, 0, 3 },
                },
                new ItemOperationRequestMsg
                {
                    OperationId = 44, WorldEffects = ItemOperationBody.Caulk, CaulkAmount = 2,
                    CaulkTarget = new CaulkIntent(2, 3, 4, 5, 6, 789, 11, 12),
                },
                new ItemOperationRequestMsg
                {
                    OperationId = 45, WorldEffects = ItemOperationRequestMsg.KemySinkPair,
                    Sink = new KemySinkRequest(1, 500, 488, 3u, 501, 20, 4u),
                },
                new ItemOperationResultMsg
                {
                    Actor = 10, OperationId = 44, WorldEffects = ItemOperationBody.Caulk, CaulkLease = 13,
                    CaulkTarget = new CaulkIntent(2, 3, 4, 5, 6, 789, 11, 12), Status = ItemOperationBody.MissingTarget,
                },
                new ItemOperationResultMsg { Actor = 10, OperationId = 41, Status = ItemOperationBody.WaitingTarget },
                new ItemOperationResultMsg { Actor = 10, OperationId = 41, Status = ItemOperationBody.PartialFault,
                    WorldEffects = 1, Consumed = new[] { 901 } },
                new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 902, PrefabIndex = 12,
                    AuthorRequester = 10, AuthorRequestId = 42, Revision = 1, Tick = 200 },
                new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 901, PrefabIndex = 12,
                    AuthorRequester = 10, AuthorRequestId = 41, Revision = 1, Tick = 201 },
                new SleepStateMsg { Revision = 23, CycleActor = 0x12345678, CycleId = 91, Requester = 0x87654321,
                    RequestId = 92, Phase = SleepPhase.Sleeping, Reply = SleepReply.Applied,
                    Address = new SleepAddress { Source = SleepSource.Tavern, Path = "island/tavern[2]", Timeskip = true },
                    EntranceCommitted = true, Entrance = new SleepAddress { Source = SleepSource.Onsen, Path = "island/onsen[1]" } },
                new SleepRequestMsg { RequestId = 104, CycleActor = 0x12345678, CycleId = 91, Phase = SleepPhase.Sleeping,
                    Address = new SleepAddress { Source = SleepSource.ItemBed, InstanceId = 55, PrefabIndex = 12, Timeskip = true } },
                new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip },
                new ResyncRequestMsg { BoatIndex = 7, Domain = ResyncDomain.Damage },
                new HouseDoorMsg { Door = 0x2A03, Open = true },
                new MoneyTransferMsg { FromNetId = 0x12345678, ToNetId = 0x87654321, Currency = 3, Amount = 1250, Returned = true },
                new WalletStateMsg { Shared = true, AckSeq = 0x01020304, Currency = new[] { 120, 0, -5, 99999 } },
                new WalletDeltaMsg { Seq = 0x0A0B0C0D, Delta = new[] { -30, 0, 0, 12 } },
                new WalletDeltaMsg { Seq = 7, Delta = new[] { 30, 0, 0, 0 }, Sale = true,
                    TradeId = Guid.NewGuid(), TradeItems = new uint[] { 4300, 4311 } },
                new FinancedCargoMsg { Enabled = true, InstanceIds = new[] { 1001, 927381, int.MaxValue } },
                new OfficeStateMsg { Data = new byte[] { 1, 2, 0, 255, 7 } },
                new OfficeStateMsg { Data = Array.Empty<byte>() },
                new FishCatchMsg { RequestId = 82, PrefabIndex = 452, TradeAuthor = "00112233445566778899aabbccddeeff" },
                new TradeSaleMsg { World = new Guid("d7346b10-28b4-43ed-af26-ddad04db40d0"), Sale = Guid.NewGuid(),
                    Author = Guid.NewGuid(), Prefab = 452 },
                new TradeSaleReceiptMsg { World = new Guid("d7346b10-28b4-43ed-af26-ddad04db40d0"), Sale = Guid.NewGuid() },
                new TradeSaleReceiptMsg { World = Guid.NewGuid(), Sale = Guid.NewGuid(), CargoStatus = CargoTradeReceipt.AwaitingSave },
                new TradeSaleReceiptMsg
                {
                    World = Guid.NewGuid(), Sale = Guid.NewGuid(), CargoStatus = CargoTradeReceipt.Rejected,
                    RestoredCargo = new[] { 29, 42 },
                },
                new CrewNoteMsg { Kind = CrewNoteKind.Voice, Actor = 17, ItemInstanceId = 1901, PrefabIndex = 510, Note = 8, Playing = true },
                new HookAttachmentMsg { Kind = HookAttachmentKind.Anchor, BoatIndex = 15, HookId = 273, HookPrefab = 503, Attached = true },
                new SailDamageMsg { ReplaceAll = true, Entries = new[] {
                    new SailDamageEntry { Key = "16/1/233/0", Values = new[] { 0.75f, 0.125f, 0f, 0f, 0.5f, 0.25f } },
                    new SailDamageEntry { Key = "16/2/236/0", Mend = true } } },
                new SailDamageMsg { RepairAck = true, Entries = new[] {
                    new SailDamageEntry { Key = "16/1/233/0", Values = new[] { 0.45f, 0.125f, 0f, 0f, 0.3f, 0.25f } } } },
                new SailPaintMsg { Key = "boat:16/mast:1/sail:0", Paint = "existing:star" },
                new SailPaintMsg { BaselineEnd = true },
                new AlarmClockStateMsg { Action = AlarmClockAction.Setting, InstanceId = 512, PrefabIndex = 230, Minute = 435, Enabled = true, NextDue = 182.5 },
                new AlarmClockStateMsg { Action = AlarmClockAction.Dismiss, InstanceId = 512, PrefabIndex = 230 },
                new AlarmClockStateMsg { Action = AlarmClockAction.Wake, InstanceId = 512, PrefabIndex = 230, Cycle = 7 },
                new ClimateStateMsg { Tick = 9001, Day = 42,
                    Cells = new[] { new ClimateCellState { Origin = new UnityEngine.Vector2(10f, -20f), Velocity = new UnityEngine.Vector2(0.5f, 0.25f), Radius = 1200f, Intensity = 0.8f, MoistureDelta = 0.2f, SpawnDay = 40, LifespanDays = 5 } },
                    PressureSystems = new[] { new UnityEngine.Vector3(1f, 2f, 3f) } },
                new ThrowingHookPullMsg { Kind = ThrowingHookPullKind.Update, InstanceId = 700, PrefabIndex = 120, HandReal = new UnityEngine.Vector3(12f, 3f, -4f), RopeLength = 6.5f },
                new ThrowingHookPullMsg { Kind = ThrowingHookPullKind.Release, InstanceId = 700, PrefabIndex = 120 },
                new SeaLifeMsg { Action = SeaLifeAction.Spawn, Tick = 1234, Prefab = "OrcaPrefab", Male = true,
                    Scale = new UnityEngine.Vector3(1.2f, .9f, 1.1f), Spawn = SampleSeaLifePose(125) },
                new SeaLifeMsg { Action = SeaLifeAction.Poses, Tick = 1456,
                    Poses = Enumerable.Range(1, SeaLifeMsg.PosesPerPacket).Select(id => SampleSeaLifePose((uint)id)).ToArray() },
                new SeaLifeMsg { Action = SeaLifeAction.Despawn, DespawnId = 125 },
                new EoTraderFleetMsg(),
                new EoTraderFleetMsg { Stage = EoTraderFleetMsg.Phase.Seed, Lease = Guid.NewGuid() },
                new EoTraderFleetMsg { Stage = EoTraderFleetMsg.Phase.View, Lease = Guid.NewGuid(), Sequence = 1,
                    Data = new EoTraderFleetState { TrafficTime = 75.5 }.Encode() },
                new EoTraderVisualMsg { Source = 2, Sequence = 4, Center = UnityEngine.Vector3.zero,
                    Actors = new[] { new EoTraderVisualMsg.Entry { Id = 0, Rig = "Al'Ankh:rig", Good = 22,
                        RealPos = new UnityEngine.Vector3(10, 0, -13), Rotation = UnityEngine.Quaternion.identity, Lit = true } } },
                new EoTraderVisualMsg { Source = 2, Sequence = 5, Center = UnityEngine.Vector3.zero },
                new CargoStorageAgeMsg { Rows = new[] { new CargoStorageAgeMsg.Row
                { ItemId = 1021, PrefabIndex = 53, Carrier = 1, Days = 6, Revision = 20 } } },
                new MissionDeliverMsg { InstanceId = 781, PrefabIndex = 499, PortIndex = 13, PostalDropOff = true, RequestId = 57 },
                new MissionDeliverResultMsg { Delivered = false, Text = "Closed", RequestId = 57 },
                new PetStateMsg { Data = new byte[] { 0, 230, 33, 0, 0, 0, 0, 0, 0, 12, 255 } },
                new PetRequestMsg { Data = new byte[] { 64, 11, 0, 0, 0, 0, 0, 0, 0, 1 } },
                new PostalBoardMsg { Address = new PostalBoardRequestMsg { Request = 51, Port = 9, Page = 3, Tab = 2 },
                    Total = 18, Offers = new MissionJournalMsg { Missions = new[] {
                        new MissionEntry { MissionIndex = 2, OriginPort = 9, DestinationPort = 7, GoodPrefabIndex = 1203,
                            GoodCount = 1, TotalPrice = 250, DueDay = 93, PostalKind = 3, PostalTab = 2, PostalLetterId = "letter9" } } } },
                new TradeBookQuotesMsg { MarketRevision = 42, Port = 3, Buy = new[] { 0, 38 }, Sell = new[] { 69, 37 }, Available = new[] { 0, 41 } },
                new TradeBookQuotesMsg { MarketRevision = 43, CurrencyIndex = 1, AllowsConversion = true, Buy = new[] { 15 }, Sell = new[] { 13 } },
                new MarketQuotesMsg { MarketRevision = 42, Port = 3, Buy = new[] { 0, 130 }, Sell = new[] { 94, 120 } },
                new EconomyStateMsg { AckSeq = 0x0B0C0D0E, MarketRevision = 0x100000002UL, HasFx = true, FxDay = 812,
                    Rates = new[] { 0.221, 1.93, 0.498, 0.006 }, Basis = new[] { 0.22, 1.9, 0.5, 0.006 },
                    Smooth = new[] { 0.2205, 1.91, 0.499, 0.006 }, Closes = new[] { 0.22, 1.9, 0.5, 0.219, 1.92, 0.51 },
                    HasDemand = true, Events = new[] { new MarketEvent { Id = 17, Demand = 4, Producer = 12, Good = 9, StartDay = 800, Amount = 61.5f, Added = 12f } },
                    Ports = new[] { new MarketPort { Port = 3, Bonus = 25f, Supply = new[] { 0f, -12.5f, 48f, 100f } },
                                    new MarketPort { Port = 33, Bonus = float.NaN, Supply = new[] { 0f, 7f } } } },
                new EconomyDeltaMsg { Seq = 0x01020305, Changes = new[] { new MarketChange { Port = 3, Good = 2, Delta = -10f }, new MarketChange { Port = 3, Good = 9, Delta = 1f } },
                    Cargo = new[] { -0.0004, 0, 0, 0 }, Shops = new double[0], Rates = new[] { 0.0012, -0.003, 0, 0 } },
                new ShopTakenMsg { PrefabIndex = 137, Pos = new UnityEngine.Vector3(218.3f, 5.7f, -356f), RemainingMs = 32123 },
                new ShopRequestMsg { Kind = ShopKind.ReserveShelf, InstanceId = 79, KeeperIndex = 180, PrefabIndex = 119,
                    RealPos = new UnityEngine.Vector3(28411.245f, 1.023f, -70724.297f), ShelfBubble = 12, ShelfEpoch = 3, ShelfLeader = 7 },
                new ShopResultMsg { Kind = ShopKind.ReserveShelf, Ok = true, InstanceId = 79 },
                new MissionRewardMsg { Region = 2, Amount = 123, LocalDelivery = true },
                new ForageTakenMsg { Spawner = 41, Cooldown = 1834.5f },
                new BeltStateMsg { NetId = 0x12345678, Prefabs = new[] { 110, 0, 57, 0, 233 }, Lit = 0x01 },
                new PumpStrokeMsg { BoatIndex = 30, Generation = 7, PumpIndex = 2, Rotation = 42.5f, Effort = 1.25f },
                new PumpStrokeMsg
                {
                    BoatIndex = 30, Generation = 7, PumpIndex = PortablePumpTarget.Marker, Rotation = 18.5f, Effort = 0.75f,
                    PortableTarget = new PortablePumpTarget(712, 9u, 30, 7u),
                },
                new MoneyOfferMsg { FromNetId = 0x12345678, ToNetId = 0x87654321, Kind = MoneyOfferKind.Take, Currency = 2, Amount = 75 },
                new ModManifestMsg { FilesOffered = true, Features = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.VittlesSoup | ModFeatures.Clothesline | ModFeatures.SailwindRadio | ModFeatures.CustomPaintings, Mods = new[] {
                    new ModEntry { Folder = "SeaLifeMod", Complete = true,
                        Plugins = new[] { new ModPlugin { Guid = "com.example.sealife", Name = "Sea Life", Version = "1.2.0" } },
                        Files = new[] { new ModListFile { Path = "SeaLifeMod.dll", Size = 14336, Hash = SampleHash(1) },
                                        new ModListFile { Path = "data/assets", Size = 8376605, Hash = SampleHash(2) } } },
                    new ModEntry { Folder = "", Complete = false,
                        Plugins = new[] { new ModPlugin { Guid = "a", Name = "A", Version = "0.1" }, new ModPlugin { Guid = "b", Name = "B", Version = "2" } },
                        Files = new[] { new ModListFile { Path = "Lone.dll", Size = 1, Hash = SampleHash(3) } } } },
                    Settings = new[] {
                        new ModSetting { Guid = "com.nandbrew.towableboats", Section = "Settings", Key = "Small boats can tow", Value = "true" },
                        new ModSetting { Guid = "com.nandbrew.shipyardexpansion", Section = "Settings", Key = "Add lug sails", Value = "false" } },
                    HostModApis = new[] {
                        new ModRegistrationRecord { ModGuid = "com.example.modapi", DisplayName = "Example Mod API", ModVersion = "1.0.0", ModId = ModIdHasher.ComputeModId("com.example.modapi"), SchemaVersion = 2, Requirement = ModRequirementPolicy.SessionSymmetric, ConfigFingerprint = 0xAABBCCDDu, PrefabFingerprint = 0x11223344u, Flags = 3u } } },
                new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, Missing = 3, Different = 1, Features = ModFeatures.ShipyardExpansion | ModFeatures.CustomPaintings,
                    ClientModApis = new[] {
                        new ModRegistrationRecord { ModGuid = "com.example.modapi", DisplayName = "Example Mod API", ModVersion = "1.0.0", ModId = ModIdHasher.ComputeModId("com.example.modapi"), SchemaVersion = 2, Requirement = ModRequirementPolicy.SessionSymmetric, ConfigFingerprint = 0xAABBCCDDu, PrefabFingerprint = 0x11223344u, Flags = 3u } } },
                new MissionAcceptMsg { Mission = new MissionEntry { OriginPort = 4, DestinationPort = 17, GoodPrefabIndex = 210, GoodCount = 24,
                    TotalPrice = 1830, InsuranceLevel = 0.5f, Distance = 212.5f, DueDay = 41, ModModifiers = 5, ModFlags = 3, ModOffered = 30 } },
                new MissionJournalMsg { Missions = new[] {
                    new MissionEntry { MissionIndex = 0, OriginPort = 4, DestinationPort = 17, GoodPrefabIndex = 210, GoodCount = 24, TotalPrice = 1830,
                        InsuranceLevel = 0.5f, Distance = 212.5f, DeliveredGoods = 6, DueDay = 41, ModModifiers = 9, ModFlags = 1, ModOffered = 30 },
                    new MissionEntry { MissionIndex = 4, OriginPort = 1, DestinationPort = 2, GoodPrefabIndex = 133, GoodCount = 3, TotalPrice = 90,
                        Distance = 40f, DueDay = 12 } } },
                new BoatPurchaseMsg { SceneIndex = 207, Owned = false },
                new ModFileRequestMsg { Mod = 2, File = 511, TransferId = 19 },
                new ModFileChunkMsg { Mod = 2, File = 511, TransferId = 19, Encoding = ModFileEncoding.FramedDeflate, Index = 77, Data = new byte[] { 1, 2, 3, 250 } },
                new ModFileEndMsg { Mod = 2, File = 511, TransferId = 19, Ok = true, Encoding = ModFileEncoding.FramedDeflate, TotalChunks = 78 },
                new ModFileEndMsg { Mod = 2, File = 511, TransferId = 20, Ok = false, Encoding = ModFileEncoding.Raw, TotalChunks = 0 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.PipeExhale, Flags = 1, Param = 85 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.RodReel, Flags = 1, Param = 0 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.OarRow, Flags = 0, Param = 0 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.HammerTap, Flags = 0, Param = 1 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.OakumCaulk, Flags = 0, Param = 0 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.RiggingClimb, Flags = 0, Param = 1 },
                new PlayerSoundMsg { ActorNetId = 3, Kind = PlayerSoundKind.StomachGrowl, Flags = 0, Param = 0 },
                new PlayerSoundMsg { ActorNetId = 2, Kind = PlayerSoundKind.ItemCatch, Flags = 0, Param = 1 },
                new ChartCursorMsg
                {
                    ActorNetId = 3, InstanceId = 101, PrefabIndex = 88,
                    Flags = (byte)(ChartCursorMsg.Active | ChartCursorMsg.OnPaper | ChartCursorMsg.DrawingPreview | ChartCursorMsg.ToolProtractor),
                    X = 0.14f, Y = -0.22f, StartX = -0.05f, StartY = 0.08f,
                },
                new ChartCursorMsg { ActorNetId = 3, InstanceId = 101, PrefabIndex = 88, Flags = 0 },
                new VoiceDataMsg
                {
                    SpeakerNetId = 7, Sequence = 42, Flags = (byte)(VoiceFlags.Shout | VoiceFlags.SpeakerUnderwater),
                    Length = VoiceDataMsg.MaxPayloadBytes,
                    Buffer = Enumerable.Range(0, VoiceDataMsg.MaxPayloadBytes).Select(i => (byte)(i * 3 + 1)).ToArray(),
                },
                new VittlesPourRequestMsg { RequestId = 10, PotId = 101, MugId = 102 },
                new BetterPortsDockMsg { Closed = true },
                new VittlesActionMsg { Action = VittlesAction.Grind, Request = 41, Target = 103,
                    Mill = new UnityEngine.Vector3(10, 4, -20) },
                new VittlesActionMsg { Action = VittlesAction.Cut, Request = 42, Target = 103, Ingredient = 104 },
                new VittlesActionMsg { Action = VittlesAction.TakeDryBall, Request = 44, Target = 105 },
                new VittlesActionMsg { Action = VittlesAction.TakeSoakedMeat, Request = 45, Target = 105 },
                new VittlesActionMsg { Action = VittlesAction.DiscardBrine, Request = 46, Target = 105 },
                new VittlesPourRequestMsg { RequestId = 43, PotId = 106, MugId = 107, Ladle = true },
                new OvenDoorRequestMsg { Stove = 102, Open = true },
                new ItemStateMsg { Details = new ItemDetails { Vittles = new byte[] { 1, 0, 0, 0, 19, 255 }, OvenDoor = 2 } },
                new ClotheslineRequestMsg { Action = ClotheslineAction.Hang, HookA = 8, HookB = 9, Item = 11, Along = 0.4f, Side = -1 },
                new ClotheslineStateMsg { Lines = new[] { new ClotheslineStateMsg.Line
                {
                    HookA = 8, HookB = 9, Items = new[] { new ClotheslineStateMsg.Hung { Item = 11, Along = 0.4f, Side = -1 } },
                } } },
                new PlayerStateMsg
                {
                    NetId = 4, Tick = 7777, Frame = CoordFrame.Boat, BoatIndex = 12,
                    Pos = new UnityEngine.Vector3(1f, 2f, 3f), Rot = new UnityEngine.Quaternion(0f, 0.6f, 0f, 0.8f),
                    HeadRot = new UnityEngine.Quaternion(0f, 0f, 0f, 1f), Vel = new UnityEngine.Vector3(0f, -1.5f, 0f),
                    Hands = (byte)(PlayerStateMsg.Sitting | PlayerStateMsg.HandRight | 0x08),
                    SitFlags = PlayerStateMsg.SitLeanRail,
                    HandR = new UnityEngine.Vector3(0.25f, 0.1f, 0.55f),
                    Emote = 12, EmoteTick = 7500,
                    Alcohol = 65,
                },
                new RadioStateMsg
                {
                    ActiveRadioId = 42,
                    Title = "Sea Shanty",
                    Artist = "Sailor",
                    Album = "Aloft",
                    Devices = new[]
                    {
                        new RadioDeviceEntry
                        {
                            InstanceId = 42,
                            Flags = RadioDeviceFlags.Powered | RadioDeviceFlags.SpeakerEnabled | RadioDeviceFlags.Shuffle,
                            Volume = 0.8f,
                            LocalVolume = 0.65f,
                            Bass = 0.5f,
                            StackedKinds = new byte[] { 1, 2 },
                        },
                        new RadioDeviceEntry
                        {
                            InstanceId = -100,
                            Flags = RadioDeviceFlags.Paused,
                            Volume = 0.4f,
                            LocalVolume = 0.3f,
                            Bass = 0.25f,
                            StackedKinds = Array.Empty<byte>(),
                        },
                    },
                },
                new RadioRequestMsg { Kind = RadioRequestKind.Action, DeviceId = 42, Code = 3 },
                new RadioRequestMsg { Kind = RadioRequestKind.Knob, DeviceId = 42, Code = 2, Level = 0.75f },
                new RadioRequestMsg { Kind = RadioRequestKind.Stack, DeviceId = 10, OtherDeviceId = 11 },
                new RadioRequestMsg { Kind = RadioRequestKind.Unstack, DeviceId = 10 },
                new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = "spawn-world",
                    PlayerName = "Navigator",
                    Avatar = "npc:sailor",
                    IdentityPubKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(),
                    AuthSignature = Enumerable.Range(1, 64).Select(i => (byte)i).ToArray(),
                    CachedTemplateSha256 = new string('a', 64),
                    Capabilities = new[] { new ModCapabilityEntry { Guid = "com.sailwind.coop", Version = "1.0.0", FeatureFlags = 1UL } },
                    GameBuild = "0.41",
                    ClientModApis = Array.Empty<ModRegistrationRecord>(),
                    SupportsInteractiveSpawn = true,
                },
                new BubblePrewarmMsg
                {
                    TargetLeaderNetId = 2u,
                    LeaderOriginStepsX = 1,
                    LeaderOriginStepsZ = -2,
                    IncomingVessels = new[]
                    {
                        new VesselManifestDto
                        {
                            VesselId = Guid.NewGuid(),
                            BoatIndex = 1000,
                            Generation = 4u,
                            PrefabIndex = 10,
                            RealPos = new UnityEngine.Vector3(120f, 0f, -45f),
                            Rot = new UnityEngine.Quaternion(0f, 0.5f, 0f, 0.8660254f),
                            PartLayout = new[] { 1, 2 },
                            HullColors = new[] { 3 },
                            DeckItems = Array.Empty<ItemManifestDto>(),
                            RopeLengths = new[] { 0.25f, 0.75f },
                            RudderInput = -0.2f,
                            WheelLocked = true,
                            Anchor = new AnchorSnapshotDto { Set = true, Held = true, CurrentLength = 8.5f },
                            Damage = new BoatDamageDto { WaterLevel = 0.05f, HullDamage = 0.02f, Oakum = 0.9f },
                            Moorings = new[]
                            {
                                new MooringLinkDto
                                {
                                    MooringIndex = 1,
                                    IsVesselTarget = false,
                                    TargetDockId = 42,
                                    TargetBoatIndex = 0,
                                    TargetCleatIndex = 2,
                                    SpringLength = 3.5f,
                                    IsActive = true,
                                    TargetRealPos = new UnityEngine.Vector3(124f, 1.5f, -40f),
                                }
                            },
                            NeedsInitialDockMooring = true,
                            OwnerCrewId = Guid.NewGuid(),
                            CustomName = "Sea Swallow",
                            PurchasePriceGold = 2500,
                            StarterSetPending = true,
                            HasCustomRig = true,
                            Sails = new[] { new NetSailConfiguration { Prefab = 3, Mast = 1, Color = 2, Height = 0.5f, MinAngle = -45f, MaxAngle = 45f, Health = 1f, ScaleY = 1.1f, ScaleZ = 0.9f } },
                            ModRig = "rig-json",
                        }
                    },
                    Cycle = new WaveCycleDto { ServerTick = 500, CurrentTime = 12.5f, DistanceToLand = 40f, WindWeight = 0.6f, WindDir = new UnityEngine.Vector3(1f, 0f, 0f) },
                    PhasesWindAndInertia = new[] { 0.1f, 0.2f },
                },
                new SpawnOptionsMsg
                {
                    CrewMode = 0,
                    DefaultRegion = 1,
                    Options = new[]
                    {
                        new SpawnOptionDto
                        {
                            OptionId = 0,
                            Kind = 0,
                            Region = 0,
                            VesselId = Guid.Empty,
                            BoatIndex = 10,
                            Title = "Al'Ankh",
                            Subtitle = "Dhow Starter",
                            HullName = "Dhow",
                            StarterAmount = 500,
                            CurrencyRegion = 0,
                        },
                        new SpawnOptionDto
                        {
                            OptionId = 1,
                            Kind = 1,
                            Region = 1,
                            VesselId = Guid.NewGuid(),
                            BoatIndex = 40,
                            Title = "Crew Kakam",
                            Subtitle = "Join Crew Vessel",
                            HullName = "Kakam",
                            StarterAmount = 1200,
                            CurrencyRegion = 1,
                        },
                    },
                },
                new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 2, VesselId = Guid.NewGuid() },
                new CrewRosterStateMsg
                {
                    CrewMode = 0,
                    AllowCrewVesselTeleport = true,
                    LockVesselsToCrew = true,
                    ViewerIsAdmin = true,
                    LocalPlayerId = Guid.NewGuid(),
                    CrewId = Guid.NewGuid(),
                    CrewName = "Windrunners",
                    Teams = new[] { new PublicTeamDto { CrewId = Guid.NewGuid(), Name = "Sea", MemberCount = 2,
                        JoinPolicy = 2, Applied = true, Shared = true, LeaderName = "A" } },
                    Applications = new[] { new CrewMemberDto { PlayerId = Guid.NewGuid(), Name = "Applicant" } },
                    SoloMissions = 2, OwnershipPolicy = 1, JoinPolicy = 2,
                    LeaderPlayerId = Guid.NewGuid(),
                    IsSoloCrew = false,
                    UseSharedTreasury = true,
                    CanClaimStarterBoat = true,
                    Treasury = new[] { 100, 200, 300, 400 },
                    PersonalCurrencies = new[] { 10, 20, 30, 40 },
                    PersonalReserve = new[] { 50, 60, 70, 80 },
                    Members = new[]
                    {
                        new CrewMemberDto { PlayerId = Guid.NewGuid(), Name = "Captain", OnlineNetId = 2u, Online = true, IsLeader = true, AboardBoatIndex = 10, LocationHint = "near Gold Rock (2 km NE)" },
                    },
                    CrewBoatIndices = new ushort[] { 10, 1000 },
                    BoatOwners = new[]
                    {
                        new BoatCrewOwnerDto { IsPersonalOwner = true, PrivateControls = true, BoatIndex = 1000, VesselId = Guid.NewGuid(), PrefabIndex = 10, OwnerCrewId = Guid.NewGuid(), OwnerName = "Windrunners", VesselName = "Sea Swallow", SellRefundGold = 1250, LocationHint = "moored at Gold Rock" },
                    },
                    OnlinePlayers = new[]
                    {
                        new OnlinePlayerEntryDto { PlayerId = Guid.NewGuid(), NetId = 2u, Name = "Captain", CrewId = Guid.NewGuid(), CrewName = "Windrunners", IsSolo = false },
                    },
                    PendingInvites = new[]
                    {
                        new CrewInviteDto { InviteId = 9u, FromPlayerId = Guid.NewGuid(), FromPlayerName = "Bosun", CrewId = Guid.NewGuid(), CrewName = "Sea Wolves", UseSharedTreasury = true },
                    },
                },
                new ItemOwnershipMsg { ItemId = 42, Owner = Guid.NewGuid(), Mode = 2, MissionIndex = 3 },
                new CrewActionRequestMsg
                {
                    Action = CrewActionKind.RenameVessel,
                    TargetCrewId = Guid.NewGuid(), TargetItemId = 42,
                    TargetPlayerId = Guid.NewGuid(),
                    TargetVesselId = Guid.NewGuid(),
                    InviteId = 9u,
                    TextArg = "Windrunners",
                    BoolArg = true,
                    CurrencyRegion = 2,
                    Amount = 250,
                    TargetBoatIndex = 1000,
                },
                new CrewMissionRequestMsg
                {
                    BaseMissions = new[] { new MissionEntry { MissionIndex = 1, GoodPrefabIndex = 210, GoodCount = 12, PostalLetterId = null } },
                    Op = CrewMissionOp.DeliverCargo,
                    Missions = new[]
                    {
                        new MissionEntry { MissionIndex = 1, OriginPort = 4, DestinationPort = 7, GoodPrefabIndex = 210, GoodCount = 12, TotalPrice = 900, InsuranceLevel = 0.25f, Distance = 110f, DeliveredGoods = 4, DueDay = 15, PostalLetterId = "p1" },
                    },
                    Slot = 1,
                    DeliveredIncrement = 4,
                    RewardAmount = 900,
                    CurrencyRegion = 1,
                    RepRegion = 1,
                    RepAmount = 120,
                    MissionCompleted = true,
                },
                new CrewMissionStateMsg
                {
                    CrewId = Guid.NewGuid(),
                    Revision = 7u,
                    Missions = new[]
                    {
                        new MissionEntry { MissionIndex = 2, OriginPort = 1, DestinationPort = 9, GoodPrefabIndex = 133, GoodCount = 6, TotalPrice = 420, Distance = 65f, DueDay = 20 },
                    },
                    HasRewardNotice = true,
                    RewardAmount = 420,
                    CurrencyRegion = 0,
                    RepRegion = 0,
                    RepAmount = 60,
                    MissionCompleted = true,
                },
                new RadioAudioMsg
                {
                    RadioId = 15,
                    Sequence = 77,
                    Flags = RadioAudioFlags.Discontinuity,
                    Length = 120,
                    Buffer = Enumerable.Range(0, 120).Select(i => (byte)(i * 5 + 3)).ToArray(),
                },
                new PaintingStateMsg { InstanceId = 71, PrefabIndex = 310, HasPicture = false },
                new PaintingStateMsg
                {
                    InstanceId = 72,
                    PrefabIndex = 310,
                    HasPicture = true,
                    ImageHash = SampleHash(5),
                    Format = PaintingImageFormat.Jpg,
                    FitMode = 1,
                    Background = "#1a2b3c",
                    Rotation = 180,
                    Filter = 2,
                },
                new PaintingImageRequestMsg { ImageHash = SampleHash(6) },
                new PaintingImageChunkMsg
                {
                    ImageHash = SampleHash(7),
                    Format = PaintingImageFormat.Png,
                    TotalBytes = 12000,
                    ChunkIndex = 1,
                    ChunkCount = 2,
                    Data = new byte[] { 9, 8, 7, 6 },
                },
                new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = "archipelago-alpha",
                    PlayerName = "Navigator", Avatar = "avatar2.bundle",
                    IdentityPubKey = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray(),
                    AuthSignature = Enumerable.Range(0, 64).Select(i => (byte)(255 - i)).ToArray(),
                    SteamTicketOpt = new byte[] { 10, 20, 30 },
                    CachedTemplateSha256 = "0123456789abcdef0123456789abcdef",
                    Capabilities = new[] { new ModCapabilityEntry { Guid = "com.example.mod", Version = "1.0.0", FeatureFlags = 7UL | (ulong)ModFeatures.CustomPaintings } },
                    GameBuild = "1.0-beta",
                    ClientModApis = new[]
                    {
                        new ModRegistrationRecord { ModGuid = "com.example.alpha", DisplayName = "Alpha Mod", ModVersion = "2.1.0", ModId = ModIdHasher.ComputeModId("com.example.alpha"), SchemaVersion = 3, Requirement = ModRequirementPolicy.WorldCritical, ConfigFingerprint = 0x12345678u, PrefabFingerprint = 0x87654321u, Flags = 1u },
                    },
                },
                new HelloExtAckMsg
                {
                    Mode = 1, WorldId = "archipelago-alpha", SessionId = 9876543210UL, AssignedNetId = 14,
                    PlayerId = Guid.NewGuid(), ServerTick = 42000L,
                    ChallengeOrAck = new byte[] { 1, 2, 3, 4 },
                    TemplateSha256 = "fedcba9876543210", TemplateRawBytes = 654321,
                    ServerFlags = (uint)HelloExtServerFlags.AllowSteamFriendJoin,
                    EffectiveModFeatures = (ulong)(ModFeatures.SailwindRadio | ModFeatures.CustomPaintings),
                    EffectiveModApis = new[]
                    {
                        new NegotiatedModApiEntry { ModId = ModIdHasher.ComputeModId("com.example.alpha"), SchemaVersion = 3, Requirement = ModRequirementPolicy.WorldCritical, NegotiatedFlags = 1u },
                    },
                },
                new SecureOfferMsg
                {
                    ServerPublicKey = Enumerable.Repeat((byte)1, 32).ToArray(), EphemeralPublicKey = Enumerable.Repeat((byte)2, 32).ToArray(),
                    WorldId = "archipelago-alpha", Signature = Enumerable.Repeat((byte)3, 64).ToArray(), Challenge = Enumerable.Repeat((byte)4, 32).ToArray(),
                },
                new SecureStartMsg { EphemeralPublicKey = Enumerable.Repeat((byte)5, 32).ToArray() },
                new TemplateRequestMsg { TemplateSha256 = "deadbeef", ResumeChunkIndex = 3 },
                new TemplateChunkMsg { ChunkIndex = 3, Data = new byte[] { 9, 8, 7, 6, 5 } },
                new TemplateEndMsg { Ok = true, TemplateSha256 = "deadbeef", Error = "" },
                new JoinBootstrapBeginMsg { SessionId = 1234UL, BaselineTick = 50000L, TotalBytes = 12000, ChunkCount = 2, RawBytes = 40000, PayloadCrc32 = 0x12345678u },
                new JoinBootstrapChunkMsg { SessionId = 1234UL, ChunkIndex = 1, Data = new byte[] { 4, 5, 6, 7 } },
                new JoinBootstrapEndMsg { SessionId = 1234UL, BaselineTick = 50000L, Ok = true, Error = "" },
                new ClientBootstrapReadyMsg { SessionId = 1234UL, AppliedBaselineTick = 50000L, SceneLoadOk = true, Error = "" },
                new SpawnGrantMsg
                {
                    BubbleId = 11, BubbleEpoch = 3, LeaderNetId = 2, SupportKind = 1, VesselId = Guid.NewGuid(),
                    BoatIndex = 15, Generation = 4,
                    PosePos = new UnityEngine.Vector3(1f, 2f, 3f),
                    PoseRot = new UnityEngine.Quaternion(0f, 0.5f, 0f, 0.8660254f),
                    CatchUpBarrierSeq = new uint[] { 10, 20, 30 },
                },
                new CatchUpBarrierMsg { SubscriptionId = 77, ChannelIndex = 2, Seq = 44 },
                new CatchUpAckMsg { SubscriptionId = 77, LastSeq = 44 },
                new BubbleAssignMsg
                {
                    BubbleId = 11, BubbleEpoch = 4, LeaderNetId = 3, Reason = BubbleAssignReason.Merge,
                    MemberNetIds = new uint[] { 3, 4, 5 },
                    SimulatedBoatIndices = new ushort[] { 15, 22 },
                    SlavedBoatIndices = new ushort[] { 30 },
                },
                new FarBoatStateMsg
                {
                    BoatIndex = 22, Generation = 2, Tick = 8888L,
                    RealPos = new UnityEngine.Vector3(1000f, 0.2f, -3000f),
                    Rot = new UnityEngine.Quaternion(0f, 0.7071f, 0f, 0.7071f),
                    RealVel = new UnityEngine.Vector3(3.5f, 0f, -1.2f),
                    SailUnrollCompact = new byte[] { 100, 50, 0 },
                },
                new BubblePrewarmMsg
                {
                    TargetLeaderNetId = 3, LeaderOriginStepsX = 12, LeaderOriginStepsZ = -8,
                    IncomingVessels = new[]
                    {
                        new VesselManifestDto
                        {
                            VesselId = Guid.NewGuid(), BoatIndex = 22, Generation = 2, PrefabIndex = 2,
                            RealPos = new UnityEngine.Vector3(1500f, 0f, -1000f),
                            Rot = UnityEngine.Quaternion.identity,
                            PartLayout = new[] { 1, 2, 3 }, HullColors = new[] { 0, 5, 12 },
                            DeckItems = new[] { new ItemManifestDto { ItemId = 500, PrefabIndex = 88, LocalPos = new UnityEngine.Vector3(0.5f, 1f, 0.2f), LocalRot = UnityEngine.Quaternion.identity, Nailed = true, ItemRevision = 3, Health = 100f, Amount = 1f } },
                        },
                    },
                    Cycle = new WaveCycleDto { ServerTick = 9999L, CurrentTime = 12.5f, DistanceToLand = 400f, WindWeight = 0.75f, WindDir = new UnityEngine.Vector3(1f, 0f, 0f) },
                    PhasesWindAndInertia = new[] { 1.1f, 2.2f, 3.3f },
                },
                new VesselHandoverFreezeMsg { HandoverId = 91, NewBubbleId = 11, NewEpoch = 5, NewLeaderNetId = 3, BoatIndices = new ushort[] { 22 } },
                new VesselHandoverSnapshotMsg
                {
                    HandoverId = 91, NewEpoch = 5, BoatIndex = 22, Generation = 2, Tick = 10050L,
                    RealPos = new UnityEngine.Vector3(900f, 0.1f, -50f), Rot = UnityEngine.Quaternion.identity,
                    LinearVel = new UnityEngine.Vector3(2f, 0f, 0f), AngularVel = new UnityEngine.Vector3(0f, 0.05f, 0f),
                    RopeLengths = new[] { 0.4f, 0.8f }, RudderInput = -0.25f, WheelLocked = true,
                    Anchor = new AnchorSnapshotDto { Set = true, Held = false, CurrentLength = 12.5f },
                    Moorings = new[] { new MooringLinkDto { MooringIndex = 1, IsVesselTarget = true, TargetDockId = -1, TargetBoatIndex = 15, TargetCleatIndex = 2, SpringLength = 6.5f, IsActive = true } },
                    Damage = new BoatDamageDto { HullDamage = 0.1f, WaterLevel = 0.02f, Oakum = 0.9f },
                    LiveItems = new[] { new DeckItemPoseDto { ItemId = 500, PrefabIndex = 88, LocalPos = new UnityEngine.Vector3(0.1f, 0.2f, 0.3f), LocalRot = UnityEngine.Quaternion.identity, LinearVel = UnityEngine.Vector3.zero, AngularVel = UnityEngine.Vector3.zero, ItemRevision = 4 } },
                },
                new VesselHandoverCommitMsg { HandoverId = 91, NewEpoch = 5, BoatIndex = 22, EngagedAtTick = 10055L },
                new BubbleCheckpointMsg
                {
                    BubbleId = 11, BubbleEpoch = 5, Tick = 11000L,
                    Vessels = new[]
                    {
                        new VesselCheckpointDto
                        {
                            VesselId = Guid.NewGuid(), BoatIndex = 22, Generation = 2,
                            RealPos = new UnityEngine.Vector3(910f, 0f, -45f), Rot = UnityEngine.Quaternion.identity,
                            LinearVel = UnityEngine.Vector3.zero, AngularVel = UnityEngine.Vector3.zero,
                            RopeLengths = new[] { 0.5f }, RudderInput = 0f, WheelLocked = false,
                            Anchor = new AnchorSnapshotDto { Set = false, Held = false, CurrentLength = 0f },
                            Moorings = Array.Empty<MooringLinkDto>(),
                            Damage = new BoatDamageDto { HullDamage = 0f, WaterLevel = 0f, Oakum = 1f },
                        },
                    },
                    SettledItems = new[] { new SettledItemPoseDto { ItemId = 501, VesselId = Guid.NewGuid(), LocalPos = new UnityEngine.Vector3(0f, 0.5f, 0f), LocalRot = UnityEngine.Quaternion.identity, Nailed = false, ItemRevision = 2, Health = 95f, Amount = 1f } },
                },
                new CarrierQuoteRequestMsg { RequestId = Guid.NewGuid(), WorldEpoch = 5, ItemId = 8, ItemRevision = 9, PortId = 2, Withdraw = true },
                new CarrierQuoteMsg { RequestId = Guid.NewGuid(), QuoteId = Guid.NewGuid(), Code = CargoTxCode.Ok, Fee = 50, Currency = 2 },
                new CarrierCommitMsg { RequestId = Guid.NewGuid(), QuoteId = Guid.NewGuid(), WorldEpoch = 5 },
                new CarrierStatusMsg { RequestId = Guid.NewGuid(), WorldEpoch = 5 },
                new CarrierReceiptMsg { RequestId = Guid.NewGuid(), WorldEpoch = 5, OperationId = 10, Code = CargoTxCode.Ok,
                    Fee = 50, Currency = 2, ItemId = 8, ItemRevision = 10 },
                new CarrierPlacementMsg { WorldEpoch = 5, ActorNetId = 4,
                    Item = new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 8, PrefabIndex = 53, Revision = 10,
                        IsBaselineItem = true, CargoPort = 2, Amount = 8, Health = 99 } },
                new MarketQueryMsg { RequestId = 12, PortId = 5, LastKnownPortRevision = 88 },
                new MarketSnapshotMsg
                {
                    RequestId = 12, PortId = 5, PortRevision = 89,
                    Goods = new[] { new MarketGoodsDto { GoodId = 101, Supply = 18.5f, BasePrice = 40f, CurrentPrice = 52f } },
                    CurrencyRates = new CurrencyRatesDto { Rates = new[] { 1.0, 0.25, 0.5, 2.0 }, FxDay = 15 },
                    Events = new[] { new ActiveEventsDto { EventId = 3, PortId = 5, GoodId = 101, StartDay = 14, EndDay = 18, Amount = 25f } },
                },
                new OperationReceiptMsg { OperationId = 9001UL, ClientRequestGuid = Guid.NewGuid(), Status = (byte)OperationReceiptStatus.Applied, DomainRevision = 42, ResultPayload = new byte[] { 1, 2, 3 } },
                new OperationReceiptMsg { OperationId = 0UL, ClientRequestGuid = Guid.NewGuid(), Status = (byte)OperationReceiptStatus.UnknownOrArchived, DomainRevision = 42, ResultPayload = Array.Empty<byte>() },
                new OperationReceiptMsg { OperationId = 0UL, ClientRequestGuid = Guid.NewGuid(), Status = (byte)OperationReceiptStatus.Pending, DomainRevision = 42, ResultPayload = Array.Empty<byte>() },
                new RelayStampedEnvelopeMsg { BubbleId = 11, BubbleEpoch = 5, TrueSenderNetId = 4, InnerMsgType = MsgType.SteerRequest, InnerPayload = new byte[] { 7, 8, 9, 10 } },
                new BubbleControlEnvelopeMsg { SubType = 42, Payload = new byte[] { 11, 12, 13 } },
                new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.StatusQuery, Payload = new byte[] { 1, 0, 2 } },
                new ModPacketReliableMsg
                {
                    RoutingTarget = ModRoutingTarget.ToBoatSimulators,
                    Flags = ModPacketReliableMsg.FlagIncludeSelf | ModPacketReliableMsg.FlagRequireSchemaMatch,
                    ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                    MessageId = 77,
                    PeerNetId = 4,
                    ScopeRef = 22,
                    BubbleEpoch = 9,
                    Payload = new byte[] { 10, 20, 30, 40, 50 },
                },
                new ModPacketUnreliableMsg
                {
                    RoutingTarget = ModRoutingTarget.ToNearbyPeers,
                    Flags = ModPacketUnreliableMsg.FlagHasProximityRange | ModPacketUnreliableMsg.FlagRequireSchemaMatch,
                    ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                    MessageId = 12,
                    PeerNetId = 4,
                    ServerTick = 123456u,
                    BoatOrRangeRef = 15,
                    ProximityMeters = 350,
                    Payload = new byte[] { 1, 2, 3, 4 },
                },
                new ModStateWriteMsg
                {
                    ClientRequestGuid = Guid.NewGuid(),
                    WriteMode = ModStateWriteMode.DurableWalTransaction,
                    ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                    BubbleEpoch = 5,
                    Ops = Array.Empty<ModStateWriteOp>(),
                },
                new ModStateWriteMsg
                {
                    ClientRequestGuid = Guid.NewGuid(),
                    WriteMode = ModStateWriteMode.DurableWalTransaction,
                    ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                    BubbleEpoch = 5,
                    Ops = new[]
                    {
                        new ModStateWriteOp
                        {
                            Scope = ModStateScope.Vessel,
                            OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision,
                            Visibility = ModVisibility.Public,
                            WritePolicy = ModWritePolicy.TransactionalCasOnly,
                            KeyId = 1,
                            EntityGuid = Guid.NewGuid(),
                            EntityUInt = 15,
                            EntitySceneKey = "",
                            ExpectedRevision = 7,
                            Value = new byte[] { 9, 8, 7 },
                        },
                        new ModStateWriteOp
                        {
                            Scope = ModStateScope.Scene,
                            OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.Delete,
                            Visibility = ModVisibility.BubbleOnly,
                            WritePolicy = ModWritePolicy.AnyAuthenticatedPeer,
                            KeyId = 2,
                            EntityGuid = Guid.Empty,
                            EntityUInt = 0,
                            EntitySceneKey = "port:3:dock_a",
                            ExpectedRevision = 0,
                            Value = Array.Empty<byte>(),
                        },
                    },
                },
                new ModStateDeltaMsg
                {
                    ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                    SourceNetId = 3,
                    Entries = new[]
                    {
                        new ModStateDeltaEntry
                        {
                            SourceSchema = 7,
                            ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                            Scope = ModStateScope.Item,
                            DeltaFlags = ModStateDeltaFlags.Persistent | ModStateDeltaFlags.FromServerPlugin,
                            Visibility = ModVisibility.Public,
                            WritePolicy = ModWritePolicy.BubbleLeaderOnly,
                            KeyId = 10,
                            EntityGuid = Guid.Empty,
                            EntityUInt = 5001,
                            EntitySceneKey = "",
                            Revision = 12,
                            Value = new byte[] { 4, 5, 6, 7 },
                        },
                    },
                },
                new ModStateBaselineMsg
                {
                    Reason = ModBaselineReason.VesselHandover,
                    BaselineId = 44,
                    BatchIndex = 0,
                    BatchCount = 1,
                    ElapsedGameHours = 12.5,
                    ElapsedRealSeconds = 950.25,
                    Entries = new[]
                    {
                        new ModStateDeltaEntry
                        {
                            ModId = ModIdHasher.ComputeModId("com.example.alpha"),
                            Scope = ModStateScope.Player,
                            DeltaFlags = ModStateDeltaFlags.Persistent,
                            Visibility = ModVisibility.OwnerOnly,
                            WritePolicy = ModWritePolicy.EntityOwnerOnly,
                            KeyId = 3,
                            EntityGuid = Guid.NewGuid(),
                            EntityUInt = 0,
                            EntitySceneKey = "",
                            Revision = 8,
                            Value = new byte[] { 11, 22, 33 },
                        },
                    },
                },
                new ModStreamChunkMsg
                {
                    ModId = ModIdHasher.ComputeModId("com.example.artwork"),
                    StreamId = 9001,
                    PeerNetId = 3,
                    Stage = ModStreamStage.Begin,
                    MediaKind = ModMediaKind.Png,
                    TotalBytes = 128,
                    ChunkIndex = 0,
                    HeaderSha256 = SampleHash(9),
                    Data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 },
                },
            })
                CheckPopulatedMessage(msg, failures, ref populated, ref truncated);

            if (failures.Count == 0)
            {
                Console.WriteLine("Protocol smoke OK: " + messageTypes.Count + " message types, " + populated +
                    " populated round-trips, " + truncated + " truncated packets rejected, protocol " + Protocol.Version);
                return 0;
            }

            Console.Error.WriteLine("Protocol smoke FAILED:");
            foreach (var failure in failures)
                Console.Error.WriteLine(" - " + failure);
            return 1;
        }

        private static byte[] SampleHash(byte seed)
        {
            var hash = new byte[ModLimits.HashBytes];
            for (int i = 0; i < hash.Length; i++) hash[i] = (byte)(seed * 31 + i);
            return hash;
        }

        private static SeaLifePose SampleSeaLifePose(uint id) => new SeaLifePose
        {
            Id = id,
            Position = new UnityEngine.Vector3(2123.375f, -1.5f, -500f),
            Rotation = new UnityEngine.Quaternion(0f, .6f, 0f, .8f),
            Velocity = new UnityEngine.Vector3(4f, -.3f, .07f),
            Animation = -847281,
            Phase = .375f,
            Swim = 1.25f,
            Bend = -.7f,
        };

        private static object Sample(Type type)
        {
            if (type == typeof(byte)) return (byte)193;
            if (type == typeof(sbyte)) return (sbyte)2;
            if (type == typeof(int)) return 123456;
            if (type == typeof(ushort)) return (ushort)65534;
            if (type == typeof(uint)) return 0xFEDCBA98u;
            if (type == typeof(ulong)) return 0xFEDCBA9812345678ul;
            if (type == typeof(Guid)) return Guid.Empty; // Optional extensions get explicit fixtures below.
            if (type == typeof(long)) return 9876543210L;
            if (type == typeof(float)) return 0.375f;
            if (type == typeof(bool)) return true;
            if (type == typeof(string)) return "Island/dock[1]/bollard[2]";
            if (type == typeof(UnityEngine.Vector3)) return new UnityEngine.Vector3(12.5f, -8.25f, 100.75f);
            if (type == typeof(UnityEngine.Quaternion)) return new UnityEngine.Quaternion(0f, 0.6f, 0f, 0.8f);
            if (type.IsEnum) { var values = Enum.GetValues(type); return values.GetValue(values.Length - 1); }
            if (type.IsArray)
            {
                var array = Array.CreateInstance(type.GetElementType(), 2);
                for (int i = 0; i < 2; i++) array.SetValue(Sample(type.GetElementType()), i);
                return array;
            }
            if (type == typeof(ItemDetails) || type == typeof(CreatedItemState) || type == typeof(ControlEpoch) || type == typeof(ChartMark) || type == typeof(NetSailConfiguration) || type == typeof(FishingBoatEntry) || typeof(INetMessage).IsAssignableFrom(type))
            {
                var value = Activator.CreateInstance(type);
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) field.SetValue(value, Sample(field.FieldType));
                return value;
            }
            throw new Exception("no sample for " + type.Name);
        }

        private static void TestDeckForceBatches(List<string> failures)
        {
            var timeline = new SailwindCoop.Sync.DeckForceTimeline();
            // Three delayed batches arrive together. The last contains a short release tail.
            foreach (int frames in new[] { 4, 4, 1 })
            {
                var batch = new SailwindCoop.Sync.DeckForceBatch();
                for (int i = 0; i < frames; i++)
                    batch.Add(new UnityEngine.Vector3(10f, 0f, 0f), new UnityEngine.Vector3(0f, 2f, 0f), 0.02f);
                timeline.Enqueue(batch);
            }
            float linear = 0f, torque = 0f;
            int steps = 0;
            while (!timeline.Empty && steps < 20)
            {
                timeline.Advance(0.02f, out var force, out var moment);
                if (force.x > 0.401f) failures.Add("Deck force: one physics step applied more than twice the nominal impulse");
                linear += force.x;
                torque += moment.z;
                steps++;
            }
            if (!timeline.Empty || steps < 5 || Math.Abs(linear - 1.8f) > 0.0001f || Math.Abs(torque + 3.6f) > 0.0001f)
                failures.Add("Deck force: burst playback did not preserve the force, torque and release tail");
        }

        private static void TestVittlesState(List<string> failures)
        {
            var host = new ItemDetails { Vittles = new byte[] { 1, 2 }, OvenDoor = 2 };
            var incoming = new ItemDetails { Vittles = new byte[] { 1, 3 }, OvenDoor = 1 };
            if (host.Equals(incoming, ageing: false))
                failures.Add("ItemDetails: changed Vittles state and oven phase must be published.");
            incoming.TakeWorldOwned(host);
            if (!incoming.Equals(host))
                failures.Add("ItemDetails: a guest hand report overwrote host-owned Vittles or oven state.");
            incoming.Reset();
            if (incoming.Vittles != null || incoming.OvenDoor != 0)
                failures.Add("ItemDetails: the next item reused another item's Vittles or oven state.");
            if (MessageDirection.Of(MsgType.VittlesAction) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.VittlesPourRequest) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.OvenDoorRequest) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.SoupMugState) != MsgFlow.ToClient)
                failures.Add("Vittles and Better Stoves: requests and results have different authorities.");
            byte voiceId = (byte)MsgType.VoiceData;
            byte pourId = (byte)MsgType.VittlesPourRequest;
            if (voiceId != 160 || pourId != 166)
                failures.Add("MsgType 160 must belong to VoiceData and 166 to VittlesPourRequest.");
        }

        private static void TestOperationFieldMerge(List<string> failures)
        {
            var before = new ItemStateMsg { Details = new ItemDetails { HasFood = true, Spoiled = .2f } };
            var after = new ItemStateMsg { Details = new ItemDetails { HasFood = true, Spoiled = .2f, Salted = 1f } };
            var host = new ItemStateMsg { Details = new ItemDetails { HasFood = true, Spoiled = .4f } };
            ItemOperationChange.Between(before, after).Merge(host);
            if (host.Details.Spoiled != .4f || host.Details.Salted != 1f)
                failures.Add("ItemOperationChange: salting rewound host ageing");
            host.Details = new ItemDetails { Water = 8f, Energy = 2f, UncookedEnergy = 1f, SoupSpoiled = .5f };
            new ItemOperationChange
            {
                Fields = ItemOperationFields.SoupDrink,
                Values = new ItemStateMsg { Details = new ItemDetails { Water = 2f } },
            }.Merge(host);
            if (host.Details.Water != 6f || host.Details.Energy != 1.5f ||
                host.Details.UncookedEnergy != .75f || host.Details.SoupSpoiled != .125f)
                failures.Add("ItemOperationChange: drinking did not use the host's recipe");

            var salt = new ItemOperationChange
            {
                Fields = ItemOperationFields.AmountSpent, Values = new ItemStateMsg { Amount = 2f },
            };
            host.Amount = 7f;
            salt.Merge(host);
            salt.Merge(host);
            if (host.Amount != 3f) failures.Add("ItemOperationChange: separate salt uses did not accumulate");
            salt.Merge(host);
            salt.Merge(host);
            if (host.Amount != 0f) failures.Add("ItemOperationChange: delayed salt use exhausted the host supply below zero");

            var mugBefore = new ItemStateMsg { Details = new ItemDetails { HasMug = true, MugHeat = 0.1f } };
            var mugAfter = new ItemStateMsg { Details = new ItemDetails { HasMug = true, MugHeat = 0.85f } };
            var mugHost = new ItemStateMsg { Details = new ItemDetails { HasMug = true, MugHeat = 0.2f } };
            var mugOp = ItemOperationChange.Between(mugBefore, mugAfter);
            if ((mugOp.Fields & ItemOperationFields.MugHeat) == 0)
                failures.Add("ItemOperationChange: MugHeat delta bit was not detected");
            mugOp.Merge(mugHost);
            if (Math.Abs(mugHost.Details.MugHeat - 0.85f) > 0.0001f)
                failures.Add("ItemOperationChange: MugHeat merge failed");

            var badCursor = new ChartCursorMsg
            {
                ActorNetId = 3, InstanceId = 1, PrefabIndex = 1,
                Flags = (byte)(ChartCursorMsg.Active | ChartCursorMsg.OnPaper),
                X = float.NaN, Y = 0.2f,
            };
            var badCursorWriter = Protocol.Write(badCursor);
            if (Protocol.ReadBody(badCursor.Type, new NetDataReader(badCursorWriter.Data, 1, badCursorWriter.Length)) != null)
                failures.Add("ChartCursorMsg: accepted NaN coordinate");

            var mugIncoming = new ItemDetails { HasMug = true, MugHeat = 0.2f };
            mugIncoming.TakeWorldOwned(new ItemDetails { HasMug = true, MugHeat = 1.4f });
            if (Math.Abs(mugIncoming.MugHeat - 1.4f) > 0.0001f)
                failures.Add("ItemDetails.TakeWorldOwned: failed to preserve host MugHeat");

            var badSpyDetails = new ItemStateMsg
            {
                Rot = new UnityEngine.Quaternion(0f, 0f, 0f, 1f),
                Details = new ItemDetails { HasSpyglass = true, SpyglassZoom = float.NaN },
            };
            var badSpyWriter = Protocol.Write(badSpyDetails);
            if (Protocol.ReadBody(badSpyDetails.Type, new NetDataReader(badSpyWriter.Data, 1, badSpyWriter.Length)) != null)
                failures.Add("ItemDetails: accepted NaN SpyglassZoom");

            var badOpHeat = new ItemOperationRequestMsg
            {
                Changes = new[]
                {
                    new ItemOperationChange
                    {
                        Fields = ItemOperationFields.MugHeat,
                        Values = new ItemStateMsg { Details = new ItemDetails { MugHeat = float.PositiveInfinity } },
                    }
                },
            };
            var badOpHeatWriter = Protocol.Write(badOpHeat);
            if (Protocol.ReadBody(badOpHeat.Type, new NetDataReader(badOpHeatWriter.Data, 1, badOpHeatWriter.Length)) != null)
                failures.Add("ItemOperationChange: accepted infinite MugHeat");

            var invalid = new ItemOperationRequestMsg
            {
                Changes = new[] { new ItemOperationChange { Fields = (ItemOperationFields)(1u << 31) } },
            };
            var writer = Protocol.Write(invalid);
            if (Protocol.ReadBody(invalid.Type, new NetDataReader(writer.Data, 1, writer.Length)) != null)
                failures.Add("ItemOperationChange: accepted an unknown field bit");

            var badVittles = new NetDataWriter();
            badVittles.Put((byte)(VittlesAction.DiscardBrine + 1));
            badVittles.Put(1u);
            badVittles.Put(2);
            badVittles.Put(0);
            if (Protocol.ReadBody(MsgType.VittlesAction, new NetDataReader(badVittles.Data, 0, badVittles.Length)) != null)
                failures.Add("VittlesActionMsg: accepted an unknown action");
        }

        // The rows are written byte by byte: older versions left them in profiles and worlds.
        private static void TestClassicCarrierStorage(List<string> failures)
        {
            var world = new Guid("0f0e0d0c-0b0a-0908-0706-050403020100");
            byte[] Row(byte step, bool personal, bool withdraw = true) => new[] { step }.Concat(world.ToByteArray())
                .Concat(Guid.Parse("11111111-2222-3333-4444-555555555555").ToByteArray())
                .Concat(Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa").ToByteArray())
                .Concat(new[] { 417, 5, 39, 50, 2 }.SelectMany(BitConverter.GetBytes)).Concat(new byte[] { (byte)(withdraw ? 1 : 0) })
                .Concat(personal ? new byte[] { 1 } : new byte[0]).ToArray();
            const string prefix = "SailwindCoop.ClassicCarrierEscrow.v1.";
            string steamKey = prefix + "76561197934567890.76561197934567891." + world.ToString("N");
            string lanKey = prefix + "lan." + new string('a', 64) + "." + new string('b', 64) + "." + world.ToString("N");
            string held = Convert.ToBase64String(Row(3, true)), deposit = Convert.ToBase64String(Row(3, true, withdraw: false));
            var profile = new Dictionary<string, string> { [steamKey] = held, [lanKey] = deposit, ["unrelated"] = "untouched" };
            var escrow = new SailwindCoop.Sync.ClassicCarrierEscrow();
            escrow.LoadProfile(profile);
            var saved = new Dictionary<string, string>();
            escrow.SaveProfile(saved);
            if (saved.Count != 2 || saved[steamKey] != held || saved[lanKey] != deposit)
                failures.Add("Classic cart: a fee set aside by an older version was lost or changed");
            escrow.LoadProfile(null);
            saved.Clear();
            escrow.SaveProfile(saved);
            if (saved.Count != 0) failures.Add("Classic cart: another character inherited a fee set aside");
            foreach (var bad in new[]
            {
                new KeyValuePair<string, string>(steamKey, "not a row"),
                new KeyValuePair<string, string>(steamKey, Convert.ToBase64String(Row(2, true))),
                new KeyValuePair<string, string>(steamKey, Convert.ToBase64String(Row(3, false))),
                new KeyValuePair<string, string>(prefix + "1.1." + world.ToString("N"), held),
                new KeyValuePair<string, string>(prefix + "1.2." + Guid.Empty.ToString("N"), held),
                new KeyValuePair<string, string>(prefix + "01.2." + world.ToString("N"), held),
                new KeyValuePair<string, string>(prefix + "lan." + new string('a', 64) + "." + new string('a', 64) + "." + world.ToString("N"), held),
                new KeyValuePair<string, string>(prefix + "lan." + new string('A', 64) + "." + new string('b', 64) + "." + world.ToString("N"), held),
            })
                try
                {
                    new SailwindCoop.Sync.ClassicCarrierEscrow().LoadProfile(new Dictionary<string, string> { [bad.Key] = bad.Value });
                    failures.Add("Classic cart: an unreadable fee was accepted and would be overwritten");
                }
                catch (FormatException) { }
            string receipt = "SailwindCoop.ClassicCarrier.v1." + world.ToString("N") + ".76561197934567891.latest";
            var guest = new Dictionary<string, string>(profile) { [receipt] = "any" };
            if (!SailwindCoop.Sync.ClassicCarrierJournal.StripFromGuestSnapshot(guest) || guest.Count != 3 ||
                !SailwindCoop.Sync.ClassicCarrierEscrow.StripFromGuestSnapshot(guest) || guest.Count != 1 ||
                guest["unrelated"] != "untouched" || SailwindCoop.Sync.ClassicCarrierJournal.StripFromGuestSnapshot(guest))
                failures.Add("Classic cart: a guest snapshot kept private receipts or lost other data");
        }

        private static void TestCargoTradeJournal(List<string> failures)
        {
            TestClassicCarrierStorage(failures);
            var ordinarySale = new TradePurchaseMsg
            {
                Trade = Guid.NewGuid(), World = Guid.NewGuid(), BetterTradeBook = true,
                Sales = new[] { new TradeSaleLine { Instance = 12, Prefab = 55 } },
                PersonalWallet = new[] { 10, 0, 0, 0 }
            };
            // A quick resale may still have the purchase's author instead of its
            // canonical ID in the local journal. A legacy leader resolves author first.
            // Never send both identities, and never modify the persisted original.
            var pendingSale = new TradePurchaseMsg { BetterTradeBook = true,
                Sales = new[] { new TradeSaleLine { Author = Guid.NewGuid(), Prefab = 55 } } };
            var resolved = pendingSale.ForWalletBackedSale(new uint[] { 91 }).Sales.Single();
            if (resolved.Instance != 91 || resolved.Author != Guid.Empty || pendingSale.Sales[0].Author == Guid.Empty ||
                pendingSale.Sales[0].Instance != 0) failures.Add("Native sale: legacy simulator could select a stale author instead of its canonical ID");
            var extendedSale = ordinarySale.ForWalletBackedSale(new uint[] { 12 });
            byte[] ordinaryBytes = Protocol.Write(ordinarySale).CopyData(), extendedBytes = Protocol.Write(extendedSale).CopyData();
            var decoded = Protocol.ReadBody(MsgType.TradePurchase, new NetDataReader(extendedBytes, 1, extendedBytes.Length)) as TradePurchaseMsg;
            if (decoded == null || !decoded.WalletBackedSale || ordinarySale.WalletBackedSale ||
                extendedBytes.Length != ordinaryBytes.Length + 1 || !ordinaryBytes.SequenceEqual(extendedBytes.Take(ordinaryBytes.Length)))
                failures.Add("Native sale: optional negotiated attachment does not preserve original wire prefix");
            else
            {
                decoded.WalletBackedSale = false;
                if (!Protocol.Write(decoded).CopyData().SequenceEqual(ordinaryBytes))
                    failures.Add("Native sale: ordinary simulator wire changes when attachment is removed");
            }
            var order = new TradePurchaseMsg
            {
                Trade = Guid.NewGuid(), World = Guid.NewGuid(), ClassicCurrency = 3, ClassicCart = 2, ClassicOffice = 18,
                Overhaul = new EconomyDeltaMsg(), PersonalWallet = new[] { 0, -3, 0, -10 },
                Market = new[] { new TradeMarketEffect { Port = 2, Good = 7, Supply = -1, Traded = -1 } },
            };
            var pending = new SailwindCoop.Sync.CargoTradeJournal();
            pending.Pending.Add(order);
            var profile = new Dictionary<string, string>();
            pending.SaveProfile(profile);
            pending.LoadProfile(profile);
            if (!Equal(order, pending.Pending.Single()))
                failures.Add("Classic cargo: order lost its wallet, currency or cart on reconnect");
            var encoded = Protocol.Write(order).CopyData();
            encoded[encoded.Length - 9] = 0xFF;
            if (Protocol.ReadBody(MsgType.TradePurchase, new NetDataReader(encoded, 1, encoded.Length)) != null)
                failures.Add("Classic cargo: malformed currency tag accepted");
            var page = new EconomyStateMsg
            {
                ClassicCargoReset = true,
                ClassicCargo = Enumerable.Range(1, ClassicCargoEntry.PageSize).Select(id =>
                    new ClassicCargoEntry { Id = id, Prefab = 39, Paid = 51, PaidPort = 6, PaidCurrency = 2,
                        FxCurrency = 2, Pressure = .00034, OfficePort = 6 }).ToArray(),
            };
            var wire = Protocol.Write(page).CopyData();
            if (!Equal(page, Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(wire, 1, wire.Length))))
                failures.Add("Classic cargo: late-join price and origin changed in transit");
            if (Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(wire, 1, wire.Length - 1)) != null)
                failures.Add("Classic cargo: truncated page accepted");
            var fees = new EconomyStateMsg { ClassicFeeLevels = new byte[] { 9, 1, 4, 10 } };
            var feeBytes = Protocol.Write(fees).CopyData();
            if (!Equal(fees, Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(feeBytes, 1, feeBytes.Length))))
                failures.Add("Classic cargo: canonical trade fee accounts changed in transit");
            if (Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(feeBytes, 1, feeBytes.Length - 1)) != null)
                failures.Add("Classic cargo: truncated fee accounts accepted");
            page.ClassicCargo[2].Pressure = double.NaN;
            wire = Protocol.Write(page).CopyData();
            if (Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(wire, 1, wire.Length)) != null)
                failures.Add("Classic cargo: non-finite FX pressure accepted");
            var world = Guid.NewGuid();
            var author = Guid.NewGuid();
            var journal = new SailwindCoop.Sync.CargoTradeJournal();
            journal.Pending.Add(new TradePurchaseMsg
            {
                World = world, Trade = Guid.NewGuid(),
                Purchases = new[] { new TradePurchaseLine { Author = author, Item = new FishCatchMsg { PrefabIndex = 42 } } },
                SharedWallet = new[] { -30 },
            });
            journal.Pending.Add(new TradePurchaseMsg
            {
                World = world, Trade = Guid.NewGuid(), Sales = new[] { new TradeSaleLine { Author = author, Prefab = 42 } },
            });
            var data = new Dictionary<string, string>();
            journal.SaveProfile(data);
            var restored = new SailwindCoop.Sync.CargoTradeJournal();
            restored.LoadProfile(data);
            if (!Equal(journal.Pending.ToArray(), restored.Pending.ToArray()))
                failures.Add("CargoTradeJournal: did not retain the purchase before its early sale");
            string key = data.Keys.OrderBy(value => value, StringComparer.Ordinal).Last();
            byte[] protocol120 = Convert.FromBase64String(data[key]);
            // Protocol 120 ended before the personal-wallet count and the local reconciliation flag.
            Array.Resize(ref protocol120, protocol120.Length - 2);
            data[key] = Convert.ToBase64String(protocol120);
            restored.LoadProfile(data);
            if (!Equal(journal.Pending.ToArray(), restored.Pending.ToArray()) || !restored.Pending[1].PersonalWalletUnknown)
                failures.Add("CargoTradeJournal: could not read the Protocol 120 profile record");
            restored.NeedsReconciliation.Add(restored.Pending[1]);
            restored.Pending.RemoveAt(1);
            var reconciled = new Dictionary<string, string>();
            restored.SaveProfile(reconciled);
            restored.LoadProfile(reconciled);
            if (restored.Pending.Count != 1 || restored.NeedsReconciliation.Count != 1 ||
                !restored.NeedsReconciliation[0].PersonalWalletUnknown)
                failures.Add("CargoTradeJournal: unresolved personal wallet change was lost or requeued");
        }

        private static void TestDirection(List<string> failures)
        {
            foreach (MsgType type in Enum.GetValues(typeof(MsgType)))
            {
                MsgFlow flow = MessageDirection.Of(type);
                bool retired = type == MsgType.HelloAck || type == MsgType.PauseRequest || type == MsgType.SaveSnapshotBegin ||
                    type == MsgType.SaveSnapshotChunk || type == MsgType.SaveSnapshotEnd || type == MsgType.ClientWorldLoaded ||
                    type == MsgType.SessionRoster;
                if ((retired || type == MsgType.Hello) &&
                    Protocol.ReadBody(type, new NetDataReader(new byte[64], 0, 64)) != null)
                    failures.Add("Removed Classic message " + type + " still has a codec");
                if (retired || type == MsgType.InteractRequest || type == MsgType.RodState)
                {
                    if (flow != MsgFlow.None || MessageDirection.Accept(type, true, true) ||
                        MessageDirection.Accept(type, false, true) || MessageDirection.AcceptOnWorldServer(type, true, true))
                        failures.Add("MessageDirection: reserved " + type + " must stay closed");
                    continue;
                }
                if (flow == MsgFlow.None) { failures.Add("MessageDirection: " + type + " has no direction"); continue; }
                // Nothing but the handshake itself may be read from a peer that has not finished it.
                bool session = type == MsgType.Hello ||
                               type == MsgType.HelloExt || type == MsgType.HelloExtAck ||
                               type == MsgType.SecureOffer || type == MsgType.SecureStart ||
                               type == MsgType.Reject || type == MsgType.Disconnect;
                if (!session && (MessageDirection.Accept(type, true, false) || MessageDirection.Accept(type, false, false)))
                    failures.Add("MessageDirection: " + type + " accepted before handshake");
                if (!session && flow == MsgFlow.ToHost && (!MessageDirection.Accept(type, true, true) || MessageDirection.Accept(type, false, true)))
                    failures.Add("MessageDirection: " + type + " must reach only the host");
                if (!session && flow == MsgFlow.ToClient && (MessageDirection.Accept(type, true, true) || !MessageDirection.Accept(type, false, true)))
                    failures.Add("MessageDirection: " + type + " must reach only a client");
                if (!session && flow == MsgFlow.Both && (!MessageDirection.Accept(type, true, true) || !MessageDirection.Accept(type, false, true)))
                    failures.Add("MessageDirection: " + type + " must reach both roles");
            }
            if (!MessageDirection.Accept(MsgType.Hello, true, false) || MessageDirection.Accept(MsgType.Hello, true, true) ||
                MessageDirection.Accept(MsgType.Hello, false, false))
                failures.Add("MessageDirection: Hello is a single host-side handshake step");
            if (!MessageDirection.Accept(MsgType.HelloExt, true, false) || MessageDirection.Accept(MsgType.HelloExt, true, true) ||
                MessageDirection.Accept(MsgType.HelloExt, false, false))
                failures.Add("MessageDirection: HelloExt is a single server-side handshake step");
            if (MessageDirection.Accept(MsgType.HelloExtAck, true, true) || !MessageDirection.Accept(MsgType.HelloExtAck, false, false) ||
                MessageDirection.Accept(MsgType.Reject, true, false) || !MessageDirection.Accept(MsgType.Reject, false, false))
                failures.Add("MessageDirection: HelloExtAck/Reject are server replies");
            if (MessageDirection.Accept((MsgType)250, true, true) || MessageDirection.Accept((MsgType)250, false, true))
                failures.Add("MessageDirection: unknown type accepted");
            for (byte reserved = 235; reserved <= 237; reserved++)
            {
                if (MessageDirection.Accept((MsgType)reserved, true, true) ||
                    MessageDirection.Accept((MsgType)reserved, false, true) ||
                    Protocol.ReadBody((MsgType)reserved, new NetDataReader(Array.Empty<byte>(), 0, 0)) != null)
                {
                    failures.Add("Reserved MsgType " + reserved + " must be rejected by Protocol and MessageDirection");
                }
            }
            if (!MessageDirection.IsBubbleLeaderRequest(MsgType.SteerRequest) ||
                !MessageDirection.IsBubbleLeaderRequest(MsgType.ItemRequest) ||
                MessageDirection.IsBubbleLeaderRequest(MsgType.MarketQuery) ||
                MessageDirection.IsBubbleLeaderRequest(MsgType.BubbleCheckpoint))
                failures.Add("MessageDirection: IsBubbleLeaderRequest classification mismatch");
        }

        /// <summary>A count field larger than the remaining payload must be refused before the
        /// array is allocated, not after reading stale pooled bytes.</summary>
        private static void TestOversizedCounts(List<string> failures)
        {
            var financed = new NetDataWriter();
            financed.Put(true); financed.Put(int.MaxValue);
            if (Protocol.ReadBody(MsgType.FinancedCargo, new NetDataReader(financed.Data, 0, financed.Length)) != null)
                failures.Add("FinancedCargoMsg: oversized id count accepted");
            var office = new NetDataWriter();
            office.Put(OfficeStateMsg.MaxBytes); office.Put((byte)1);
            if (Protocol.ReadBody(MsgType.OfficeState, new NetDataReader(office.Data, 0, office.Length)) != null)
                failures.Add("OfficeStateMsg: oversized byte count accepted");
            var wildlife = new NetDataWriter();
            wildlife.Put((byte)SeaLifeAction.Poses); wildlife.Put(0L); wildlife.Put((byte)(SeaLifeMsg.PosesPerPacket + 1));
            if (Protocol.ReadBody(MsgType.SeaLife, new NetDataReader(wildlife.Data, 0, wildlife.Length)) != null)
                failures.Add("SeaLifeMsg: oversized pose count accepted");
            var climate = new NetDataWriter();
            climate.Put(0L); climate.Put(1); climate.Put((byte)200);
            if (Protocol.ReadBody(MsgType.ClimateState, new NetDataReader(climate.Data, 0, climate.Length)) != null)
                failures.Add("ClimateStateMsg: oversized cell count accepted");
            var paint = new NetDataWriter();
            paint.Put(false); paint.Put((ushort)60000);
            if (Protocol.ReadBody(MsgType.SailPaint, new NetDataReader(paint.Data, 0, paint.Length)) != null)
                failures.Add("SailPaintMsg: oversized string length accepted");
            var control = new NetDataWriter();
            control.Put((ushort)1); control.Put(0u); control.Put(0u); control.Put(0L); control.Put(false);
            control.Put(ushort.MaxValue);
            if (Protocol.ReadBody(MsgType.ControlState, new NetDataReader(control.Data, 0, control.Length)) != null)
                failures.Add("ControlStateMsg: oversized wheel count accepted");
            var waves = new NetDataWriter();
            waves.Put(1u); waves.Put(2u); waves.Put(3u); waves.Put(1u); waves.Put(8000L);
            waves.Put(500f); waves.Put(1f); waves.Put(0u); waves.Put(0f); waves.Put(0f);
            waves.Put((byte)0); waves.Put((byte)7); waves.Put(0.1f); waves.Put(0f); waves.Put(10f); waves.Put(500f); waves.Put(false);
            waves.Put(10u); waves.Put(0f); waves.Put(0.5f); waves.Put((ushort)(WavePhasesMsg.MaxPhasesPerSet + 1));
            if (Protocol.ReadBody(MsgType.WavePhases, new NetDataReader(waves.Data, 0, waves.Length)) != null)
                failures.Add("WavePhasesMsg: oversized phase count accepted");
            var mods = new NetDataWriter();
            mods.Put(true); mods.Put((byte)(ModLimits.ModsPerPage + 1));
            if (Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(mods.Data, 0, mods.Length)) != null)
                failures.Add("ModManifestMsg: oversized mod count accepted");
            var files = new NetDataWriter();
            files.Put(true); files.Put((byte)1); files.Put("Mod"); files.Put(true); files.Put((byte)0); files.Put((ushort)ModLimits.MaxFilesPerMod);
            if (Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(files.Data, 0, files.Length)) != null)
                failures.Add("ModManifestMsg: file count beyond the payload accepted");
            var settings = new NetDataWriter();
            settings.Put(true); settings.Put((byte)0); settings.Put((byte)ModLimits.MaxSettings);
            if (Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(settings.Data, 0, settings.Length)) != null)
                failures.Add("ModManifestMsg: setting count beyond the payload accepted");
            var tooMany = new NetDataWriter();
            tooMany.Put(true); tooMany.Put((byte)0); tooMany.Put((byte)(ModLimits.MaxSettings + 1));
            if (Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(tooMany.Data, 0, tooMany.Length)) != null)
                failures.Add("ModManifestMsg: oversized setting count accepted");
            var chunk = new NetDataWriter();
            chunk.Put((ushort)0); chunk.Put((ushort)0); chunk.Put((ushort)1); chunk.Put((byte)ModFileEncoding.Raw); chunk.Put(0); chunk.Put(ushort.MaxValue);
            if (Protocol.ReadBody(MsgType.ModFileChunk, new NetDataReader(chunk.Data, 0, chunk.Length)) != null)
                failures.Add("ModFileChunkMsg: oversized chunk accepted");
            var badChunkEnc = new NetDataWriter();
            badChunkEnc.Put((ushort)0); badChunkEnc.Put((ushort)0); badChunkEnc.Put((ushort)1); badChunkEnc.Put((byte)9); badChunkEnc.Put(0); badChunkEnc.Put((ushort)0);
            if (Protocol.ReadBody(MsgType.ModFileChunk, new NetDataReader(badChunkEnc.Data, 0, badChunkEnc.Length)) != null)
                failures.Add("ModFileChunkMsg: unknown encoding accepted");
            var badEndRefused = new NetDataWriter();
            badEndRefused.Put((ushort)0); badEndRefused.Put((ushort)0); badEndRefused.Put((ushort)1); badEndRefused.Put(false); badEndRefused.Put((byte)ModFileEncoding.FramedDeflate); badEndRefused.Put(3);
            if (Protocol.ReadBody(MsgType.ModFileEnd, new NetDataReader(badEndRefused.Data, 0, badEndRefused.Length)) != null)
                failures.Add("ModFileEndMsg: refused end with non-zero chunks accepted");
            var badEndCount = new NetDataWriter();
            badEndCount.Put((ushort)0); badEndCount.Put((ushort)0); badEndCount.Put((ushort)1); badEndCount.Put(true); badEndCount.Put((byte)ModFileEncoding.Raw); badEndCount.Put(ModLimits.MaxChunksPerFile + 1);
            if (Protocol.ReadBody(MsgType.ModFileEnd, new NetDataReader(badEndCount.Data, 0, badEndCount.Length)) != null)
                failures.Add("ModFileEndMsg: oversized TotalChunks accepted");
            var chart = new NetDataWriter();
            chart.Put(1); chart.Put(2); chart.Put(3u); chart.Put(4u); chart.Put(5u);
            chart.Put((ushort)0); chart.Put((ushort)(ChartStateMsg.MaxChunks + 1)); chart.Put(false); chart.Put((ushort)0);
            if (Protocol.ReadBody(MsgType.ChartState, new NetDataReader(chart.Data, 0, chart.Length)) != null)
                failures.Add("ChartStateMsg: chunk count above MaxChunks accepted");
            var dirt = new NetDataWriter();
            dirt.Put(1); dirt.Put(2); dirt.Put(2u); dirt.Put(3u); dirt.Put(4u);
            dirt.Put((ushort)0); dirt.Put((ushort)(DirtStateMsg.MaxChunks + 1)); dirt.Put((byte)0); dirt.Put((ushort)0);
            if (Protocol.ReadBody(MsgType.DirtState, new NetDataReader(dirt.Data, 0, dirt.Length)) != null)
                failures.Add("DirtStateMsg: chunk count above MaxChunks accepted");
            var journal = new NetDataWriter();
            journal.Put((byte)5);
            if (Protocol.ReadBody(MsgType.MissionJournal, new NetDataReader(journal.Data, 0, journal.Length)) != null)
                failures.Add("MissionJournalMsg: entry count beyond payload accepted");
            var storm = new NetDataWriter();
            storm.Put((byte)2);
            if (Protocol.ReadBody(MsgType.StormState, new NetDataReader(storm.Data, 0, storm.Length)) != null)
                failures.Add("StormStateMsg: storm count beyond payload accepted");
            var npc = new NetDataWriter();
            npc.Put(0L); npc.Put((byte)2);
            if (Protocol.ReadBody(MsgType.NpcBoatState, new NetDataReader(npc.Data, 0, npc.Length)) != null)
                failures.Add("NpcBoatStateMsg: boat count beyond payload accepted");
            var econEvents = new NetDataWriter();
            econEvents.Put(0u); econEvents.Put(false); econEvents.Put(true); econEvents.Put((byte)2);
            if (Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(econEvents.Data, 0, econEvents.Length)) != null)
                failures.Add("EconomyStateMsg: demand event count beyond payload accepted");
            var econPorts = new NetDataWriter();
            econPorts.Put(0u); econPorts.Put(false); econPorts.Put(false); econPorts.Put((ushort)2);
            if (Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(econPorts.Data, 0, econPorts.Length)) != null)
                failures.Add("EconomyStateMsg: port count beyond payload accepted");
            var econGoods = new NetDataWriter();
            econGoods.Put(0u); econGoods.Put(false); econGoods.Put(false); econGoods.Put((ushort)1);
            econGoods.Put((short)1); econGoods.Put(0f); econGoods.Put((ushort)10);
            if (Protocol.ReadBody(MsgType.EconomyState, new NetDataReader(econGoods.Data, 0, econGoods.Length)) != null)
                failures.Add("EconomyStateMsg: good count beyond payload accepted");
            var econDelta = new NetDataWriter();
            econDelta.Put(0u); econDelta.Put((ushort)4);
            if (Protocol.ReadBody(MsgType.EconomyDelta, new NetDataReader(econDelta.Data, 0, econDelta.Length)) != null)
                failures.Add("EconomyDeltaMsg: change count beyond payload accepted");
            var pet = new NetDataWriter();
            pet.Put((ushort)100); pet.Put((byte)1);
            if (Protocol.ReadBody(MsgType.PetState, new NetDataReader(pet.Data, 0, pet.Length)) != null)
                failures.Add("PetStateMsg: byte length beyond payload accepted");
            var helloExtBad = new NetDataWriter();
            helloExtBad.Put(Protocol.Version); helloExtBad.Put((byte)1); helloExtBad.Put("w"); helloExtBad.Put("p"); helloExtBad.Put("a");
            helloExtBad.Put(int.MaxValue);
            if (Protocol.ReadBody(MsgType.HelloExt, new NetDataReader(helloExtBad.Data, 0, helloExtBad.Length)) != null)
                failures.Add("HelloExtMsg: oversized pubkey length accepted");
            var assignBad = new NetDataWriter();
            assignBad.Put(1u); assignBad.Put(2u); assignBad.Put(3u); assignBad.Put((byte)0); assignBad.Put(ushort.MaxValue);
            if (Protocol.ReadBody(MsgType.BubbleAssign, new NetDataReader(assignBad.Data, 0, assignBad.Length)) != null)
                failures.Add("BubbleAssignMsg: oversized member count accepted");
            var relayBad = new NetDataWriter();
            relayBad.Put(1u); relayBad.Put(2u); relayBad.Put(3u); relayBad.Put((byte)MsgType.SteerRequest); relayBad.Put(BubbleWire.MaxEnvelopeBytes + 1);
            if (Protocol.ReadBody(MsgType.RelayStampedEnvelope, new NetDataReader(relayBad.Data, 0, relayBad.Length)) != null)
                failures.Add("RelayStampedEnvelopeMsg: oversized payload accepted");
        }

        private static void TestSleepOrdering(List<string> failures)
        {
            var order = new SailwindCoop.Sync.SleepTransitionState();
            if (!order.AcceptRequest(10, uint.MaxValue) || !order.AcceptRequest(10, 1) || order.AcceptRequest(10, uint.MaxValue))
                failures.Add("SleepTransitionState: request wrap/duplicate order");
            if (!order.AcceptRequest(10, 2) || !order.Transition(10, 2, SleepPhase.Begin, 0, 0))
                failures.Add("SleepTransitionState: begin request");
            uint revision = order.Revision;
            if (order.AcceptRequest(10, 2) && order.Transition(10, 2, SleepPhase.Begin, 0, 0) || order.Revision != revision)
                failures.Add("SleepTransitionState: duplicate begin");
            if (!order.AcceptRequest(10, 3) || !order.Transition(10, 3, SleepPhase.Sleeping, 10, 2) ||
                order.Transition(10, 3, SleepPhase.Wake, 11, 2)) failures.Add("SleepTransitionState: competing/stale cycle");
            if (!order.ShouldPreservePresentationForRejectedAck(true, SleepReply.ObsoleteCycle, 1, 11) ||
                order.ShouldPreservePresentationForRejectedAck(false, SleepReply.ObsoleteCycle, 1, 11) ||
                order.ShouldPreservePresentationForRejectedAck(true, SleepReply.Applied, 1, 11) ||
                order.ShouldPreservePresentationForRejectedAck(true, SleepReply.ObsoleteCycle, 0, 11) ||
                order.ShouldPreservePresentationForRejectedAck(true, SleepReply.ObsoleteCycle, 1, 10))
                failures.Add("SleepTransitionState: rejected local intent must preserve foreign sleeping presentation");
            order.BeginPending(8); order.BeginEntrance(9);
            if (order.ReceiveEntrance(10, 9, 11) || !order.ReceiveEntrance(11, 9, 11) || order.Pending != 8 ||
                order.ReceiveEntrance(11, 9, 11)) failures.Add("SleepTransitionState: entrance acknowledgement correlation");
            if (!order.Receive(uint.MaxValue, 11, 8, 11, out var ack) || !ack || order.Pending != 0 ||
                !order.Receive(1, 0, 0, 11, out ack) || ack || order.Receive(1, 0, 0, 11, out ack))
                failures.Add("SleepTransitionState: revision wrap/ack ordering");
            order.BeginPending(10); order.Expire(11, 2);
            if (order.Expired) failures.Add("SleepTransitionState: wrong actor expiry");
            order.Expire(10, 2);
            if (!order.Expired || order.Pending != 0) failures.Add("SleepTransitionState: expiry");
            order.BeginEntrance(12);
            if (!order.ExpireEntrance(12) || order.PendingEntrance != 0 || order.ExpireEntrance(12))
                failures.Add("SleepTransitionState: entrance expiry");
            order.Clear();
            if (order.Active || order.Pending != 0 || order.PendingEntrance != 0 || order.Expired || order.Revision != 0)
                failures.Add("SleepTransitionState: reset");
        }

        private static void TestChannelRouting(List<string> failures)
        {
            int channelCount = PeerExt.ChannelCount;
            if (channelCount != 4)
                failures.Add("PeerExt.ChannelCount expected 4, got " + channelCount);
            foreach (MsgType t in new[]
            {
                MsgType.PlayerState, MsgType.BoatState, MsgType.ControlState, MsgType.EnvState, MsgType.TimeSync, MsgType.ItemRequest,
                MsgType.ItemState, MsgType.ItemExtra, MsgType.SpawnObject, MsgType.DespawnObject, MsgType.RefitState, MsgType.RefitRequest,
                MsgType.GameplayNotice, MsgType.DirtRequest, MsgType.BoatColorState, MsgType.SailPaint
            })
                if (PeerExt.ChannelFor(t) != PeerExt.InteractiveChannel)
                    failures.Add("ChannelFor(" + t + ") expected interactive (0), got " + PeerExt.ChannelFor(t));
            foreach (MsgType t in new[]
            {
                MsgType.EconomyState, MsgType.EconomyDelta, MsgType.MarketQuotes, MsgType.TradeBookQuotes, MsgType.OfficeState, MsgType.MissionJournal,
                MsgType.MissionReward, MsgType.PostalBoard, MsgType.EconomicEventsState,
                MsgType.TradeSale, MsgType.TradePurchase, MsgType.TradeSaleReceipt, MsgType.WalletState, MsgType.WalletDelta
            })
                if (PeerExt.ChannelFor(t) != PeerExt.MarketChannel)
                    failures.Add("ChannelFor(" + t + ") expected market (1), got " + PeerExt.ChannelFor(t));
            foreach (MsgType t in new[] { MsgType.DirtState, MsgType.WavePhases })
                if (PeerExt.ChannelFor(t) != PeerExt.BulkStateChannel)
                    failures.Add("ChannelFor(" + t + ") expected bulk (2), got " + PeerExt.ChannelFor(t));
            if (PeerExt.ChannelFor(MsgType.ControlState, oversizedFallback: true) != PeerExt.BulkStateChannel)
                failures.Add("ChannelFor(ControlState, oversized=true) did not route to BulkStateChannel");
            if (PeerExt.ChannelFor(MsgType.ItemState, oversizedFallback: true) != PeerExt.BulkStateChannel)
                failures.Add("ChannelFor(ItemState, oversized=true) did not route to BulkStateChannel");
            // Explicit ReliableOrdered messages must keep strict ordering on InteractiveChannel even above MTU.
            foreach (MsgType t in new[] { MsgType.ModManifest, MsgType.SpawnObject, MsgType.DespawnObject, MsgType.BoatDamageState })
            {
                byte ch = PeerExt.ChannelForSend(t, 1200, 508, LiteNetLib.DeliveryMethod.ReliableOrdered, out LiteNetLib.DeliveryMethod actual, out bool upgraded);
                if (ch != PeerExt.InteractiveChannel || actual != LiteNetLib.DeliveryMethod.ReliableOrdered || upgraded)
                    failures.Add("ChannelForSend(" + t + ", ReliableOrdered, oversized) diverted off InteractiveChannel: ch=" + ch);
            }
            byte snapCh = PeerExt.ChannelForSend(MsgType.ControlState, 1200, 508, LiteNetLib.DeliveryMethod.Unreliable, out LiteNetLib.DeliveryMethod snapActual, out bool snapUpgraded);
            if (snapCh != PeerExt.BulkStateChannel || snapActual != LiteNetLib.DeliveryMethod.ReliableOrdered || !snapUpgraded)
                failures.Add("ChannelForSend(ControlState, Unreliable, oversized) failed to upgrade onto BulkStateChannel");
            byte voiceCh = PeerExt.ChannelForSend(MsgType.VoiceData, 5000, 1000, LiteNetLib.DeliveryMethod.Unreliable, out LiteNetLib.DeliveryMethod voiceActual, out bool voiceUpgraded);
            if (voiceCh != PeerExt.InteractiveChannel || voiceActual != LiteNetLib.DeliveryMethod.Unreliable || voiceUpgraded)
                failures.Add("ChannelForSend(VoiceData) must remain Unreliable on InteractiveChannel without upgrade");
            byte voiceRelCh = PeerExt.ChannelForSend(MsgType.VoiceData, 120, 1000, LiteNetLib.DeliveryMethod.ReliableOrdered, out LiteNetLib.DeliveryMethod voiceRelActual, out bool voiceRelUpgraded);
            if (voiceRelCh != PeerExt.InteractiveChannel || voiceRelActual != LiteNetLib.DeliveryMethod.Unreliable || voiceRelUpgraded)
                failures.Add("ChannelForSend(VoiceData) must force Unreliable even if caller passes ReliableOrdered");
            foreach (MsgType t in new[] { MsgType.TemplateRequest, MsgType.TemplateChunk, MsgType.TemplateEnd })
                if (PeerExt.ChannelFor(t) != PeerExt.FileTransferChannel)
                    failures.Add("ChannelFor(" + t + ") expected file transfer (3), got " + PeerExt.ChannelFor(t));
            foreach (MsgType t in new[] { MsgType.MarketQuery, MsgType.MarketSnapshot, MsgType.OperationReceipt })
                if (PeerExt.ChannelFor(t) != PeerExt.MarketChannel)
                    failures.Add("ChannelFor(" + t + ") expected market (1), got " + PeerExt.ChannelFor(t));
            foreach (MsgType t in new[] { MsgType.JoinBootstrapBegin, MsgType.JoinBootstrapChunk, MsgType.JoinBootstrapEnd, MsgType.FarBoatState, MsgType.BubbleCheckpoint })
                if (PeerExt.ChannelFor(t) != PeerExt.BulkStateChannel)
                    failures.Add("ChannelFor(" + t + ") expected bulk (2), got " + PeerExt.ChannelFor(t));
#if !THUNDERSTORE
            foreach (MsgType t in new[] { MsgType.ModFileRequest, MsgType.ModFileChunk, MsgType.ModFileEnd })
                if (PeerExt.ChannelFor(t) != PeerExt.FileTransferChannel)
                    failures.Add("ChannelFor(" + t + ") expected file transfer (3), got " + PeerExt.ChannelFor(t));
#endif
        }

        private static void TestVoiceProtocol(List<string> failures)
        {
            var eob = new VoiceDataMsg { SpeakerNetId = 9, Sequence = 123, Flags = (byte)VoiceFlags.EndOfBurst, Length = 0 };
            var eobWriter = Protocol.Write(eob);
            var eobReader = new NetDataReader(eobWriter.Data, 1, eobWriter.Length);
            var eobParsed = Protocol.ReadBody(MsgType.VoiceData, eobReader) as VoiceDataMsg;
            if (eobParsed == null || eobParsed.SpeakerNetId != 9 || eobParsed.Sequence != 123 ||
                eobParsed.Flags != (byte)VoiceFlags.EndOfBurst || eobParsed.Length != 0 || eobReader.AvailableBytes != 0)
                failures.Add("VoiceDataMsg: 0-byte EndOfBurst round-trip failed");

            byte[] partialBuf = new byte[VoiceDataMsg.MaxPayloadBytes];
            for (int i = 0; i < 64; i++) partialBuf[i] = (byte)(255 - i);
            var partial = new VoiceDataMsg { SpeakerNetId = 11, Sequence = 65535, Flags = (byte)VoiceFlags.Shout, Length = 64, Buffer = partialBuf };
            var partWriter = Protocol.Write(partial);
            var partReader = new NetDataReader(partWriter.Data, 1, partWriter.Length);
            var partParsed = Protocol.ReadBody(MsgType.VoiceData, partReader) as VoiceDataMsg;
            if (partParsed == null || partParsed.Length != 64 || partReader.AvailableBytes != 0 ||
                !partParsed.Buffer.Take(64).SequenceEqual(partialBuf.Take(64)))
                failures.Add("VoiceDataMsg: 64-byte payload round-trip failed");

            var pooledReader = new NetDataReader(partWriter.Data, 1, partWriter.Length);
            var pooledParsed = Protocol.ReadBodyPooled(MsgType.VoiceData, pooledReader) as VoiceDataMsg;
            if (pooledParsed == null || pooledParsed.SpeakerNetId != 11 || pooledParsed.Sequence != 65535 ||
                pooledParsed.Flags != (byte)VoiceFlags.Shout || pooledParsed.Length != 64 || pooledReader.AvailableBytes != 0 ||
                !pooledParsed.Buffer.Take(64).SequenceEqual(partialBuf.Take(64)))
                failures.Add("VoiceDataMsg: ReadBodyPooled 64-byte payload round-trip failed");

            // Oversized length (>240) must be rejected cleanly on deserialization and clamped on serialization.
            var tooBig = new VoiceDataMsg { SpeakerNetId = 5, Sequence = 1, Length = 300, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] };
            var clampedWriter = Protocol.Write(tooBig);
            var clampedReader = new NetDataReader(clampedWriter.Data, 1, clampedWriter.Length);
            var clampedParsed = Protocol.ReadBody(MsgType.VoiceData, clampedReader) as VoiceDataMsg;
            if (clampedParsed == null || clampedParsed.Length != VoiceDataMsg.MaxPayloadBytes)
                failures.Add("VoiceDataMsg: Serialize did not clamp oversized length to MaxPayloadBytes");

            var rawBad = new NetDataWriter();
            rawBad.Put(5u);
            rawBad.Put((ushort)1);
            rawBad.Put((byte)0);
            rawBad.Put((byte)241);
            rawBad.Put(new byte[241]);
            if (Protocol.ReadBody(MsgType.VoiceData, new NetDataReader(rawBad.Data, 0, rawBad.Length)) != null)
                failures.Add("VoiceDataMsg: accepted invalid length > 240");
            if (Protocol.ReadBodyPooled(MsgType.VoiceData, new NetDataReader(rawBad.Data, 0, rawBad.Length)) != null)
                failures.Add("VoiceDataMsg: ReadBodyPooled accepted invalid length > 240");

            string k1 = VoiceKeyUtil.Derive("abc123", 2);
            string k2 = VoiceKeyUtil.Derive("  abc123 ", 9);
            string k3 = VoiceKeyUtil.Derive("xyz789", 2);
            string kFallback = VoiceKeyUtil.Derive("", 7);
            if (k1 != k2 || k1 == k3 || string.IsNullOrEmpty(k1) || k1.Length > 32 || kFallback != "netid-7")
                failures.Add("VoiceKeyUtil.Derive invariants failed: k1=" + k1 + " k2=" + k2 + " k3=" + k3 + " fb=" + kFallback);
        }

        private static void TestPooledDeserialization(List<string> failures)
        {
            if (Protocol.IsPooledScratch(null))
                failures.Add("Protocol.IsPooledScratch(null) returned true before all scratch slots were initialized");

            INetMessage RoundTripPooled(INetMessage src)
            {
                var w = Protocol.Write(src);
                var r = new NetDataReader(w.Data, 1, w.Length);
                var parsed = Protocol.ReadBodyPooled(src.Type, r);
                if (parsed == null || r.AvailableBytes != 0)
                    failures.Add(src.GetType().Name + ": ReadBodyPooled failed or left unread bytes");
                return parsed;
            }

            // BoatStateMsg: same scratch instance reused without leaking prior fields
            var boat1 = new BoatStateMsg { NetId = 10, BoatIndex = 1, Tick = 1000, RealPos = new UnityEngine.Vector3(1f, 2f, 3f), Rot = new UnityEngine.Quaternion(0.1f, 0.2f, 0.3f, 0.927f), RealVel = new UnityEngine.Vector3(4f, 5f, 6f) };
            var boat2 = new BoatStateMsg { NetId = 11, BoatIndex = 2, Tick = 2000, RealPos = new UnityEngine.Vector3(-7f, 0f, 9f), Rot = UnityEngine.Quaternion.identity, RealVel = UnityEngine.Vector3.zero };
            var bp1 = RoundTripPooled(boat1) as BoatStateMsg;
            var bp2 = RoundTripPooled(boat2) as BoatStateMsg;
            if (!ReferenceEquals(bp1, bp2) || !Protocol.IsPooledScratch(bp2) || Protocol.IsPooledScratch(boat2) ||
                bp2.NetId != 11 || bp2.BoatIndex != 2 || bp2.Tick != 2000 || bp2.RealPos != boat2.RealPos || bp2.RealVel != boat2.RealVel)
                failures.Add("BoatStateMsg: ReadBodyPooled reuse/overwrite mismatch");

            // EnvStateMsg: optional InitialTimescale and Protocol 161 Crest fields reset cleanly
            var env1 = new EnvStateMsg
            {
                Tick = 500, HasSun = true, InitialTimescale = 2.5f, HasWaves = true, HasCrest = true,
                CrestOceanTime = 42f, HostTimeScale = 1f, Day = 7,
                CrestSourceBubble = 4u, CrestSourceEpoch = 9u, CrestSourceLeader = 2u, CrestBaseId = 5u,
                CrestActiveMask = 7, CrestWindWavesWeight = 0.98f, CrestInertia0Weight = 1.5f, CrestInertia1Weight = 3.200464f,
                CrestWindDirection = 0f, CrestInertia0Direction = -124.2f, CrestInertia1Direction = -128.8f,
            };
            var env2 = new EnvStateMsg { Tick = 600, HasSun = false, InitialTimescale = 9f, HasWaves = false, HasCrest = false, HostTimeScale = 0f, Day = 8 };
            var ep1 = RoundTripPooled(env1) as EnvStateMsg;
            if (ep1 == null || ep1.CrestBaseId != 5u || ep1.CrestInertia0Weight != 1.5f || ep1.CrestInertia1Weight != 3.200464f ||
                ep1.CrestInertia0Direction != -124.2f || ep1.CrestInertia1Direction != -128.8f)
                failures.Add("EnvStateMsg: Protocol 161 Crest weights/directions did not round-trip");
            var ep2 = RoundTripPooled(env2) as EnvStateMsg;
            if (!ReferenceEquals(ep1, ep2) || !Protocol.IsPooledScratch(ep2) || ep2.HasSun || ep2.InitialTimescale != 0f ||
                ep2.HasWaves || ep2.HasCrest || ep2.Day != 8 || ep2.Tick != 600 ||
                ep2.CrestBaseId != 0u || ep2.CrestInertia0Weight != 0f || ep2.CrestInertia1Weight != 0f ||
                ep2.CrestInertia0Direction != 0f || ep2.CrestInertia1Direction != 0f || ep2.CrestActiveMask != 0)
                failures.Add("EnvStateMsg: ReadBodyPooled reuse or optional field reset failed");

            env1.Tick++;
            env1.ResetCrestSample();
            var absent = RoundTripPooled(env1) as EnvStateMsg;
            if (absent == null || absent.HasCrest || absent.CrestOceanTime != 0f || absent.HostTimeScale != 1f || absent.Tick != 501)
                failures.Add("Missing renderer leaked a previous Crest sample or cleared the independent host clock.");
            env1.Tick++;
            env1.CrestOceanTime = 72f;
            env1.HasCrest = env1.CrestInputsFinite();
            var restored = RoundTripPooled(env1) as EnvStateMsg;
            if (restored == null || !restored.HasCrest || restored.CrestOceanTime != 72f || restored.Tick != 502)
                failures.Add("Crest could not recover after an absent sample.");

            // TimeSyncMsg: request then reply reuse
            var ts1 = new TimeSyncMsg { ClientSendTick = 111, ServerTick = 0, IsReply = false };
            var ts2 = new TimeSyncMsg { ClientSendTick = 111, ServerTick = 222, IsReply = true };
            var tp1 = RoundTripPooled(ts1) as TimeSyncMsg;
            var tp2 = RoundTripPooled(ts2) as TimeSyncMsg;
            if (!ReferenceEquals(tp1, tp2) || !Protocol.IsPooledScratch(tp2) || !tp2.IsReply || tp2.ServerTick != 222)
                failures.Add("TimeSyncMsg: ReadBodyPooled reuse mismatch");

            // NpcBoatStateMsg: varying counts reuse per-count Entry[] without stale tails
            var npc3 = new NpcBoatStateMsg
            {
                Tick = 3000,
                MotionRate = 8f,
                Boats = new[]
                {
                    new NpcBoatStateMsg.Entry { Index = 1, RealPos = new UnityEngine.Vector3(1f, 0f, 2f), Rot = UnityEngine.Quaternion.identity, RealVel = new UnityEngine.Vector3(0.5f, 0f, 0f), TargetIndex = 3, DockIndex = -1, ParkedTimer = 1.5f },
                    new NpcBoatStateMsg.Entry { Index = 2, RealPos = new UnityEngine.Vector3(3f, 0f, 4f), Rot = UnityEngine.Quaternion.identity, TargetIndex = 4, DockIndex = 1, ParkedTimer = 2.5f },
                    new NpcBoatStateMsg.Entry { Index = 5, RealPos = new UnityEngine.Vector3(5f, 0f, 6f), Rot = UnityEngine.Quaternion.identity, TargetIndex = -1, DockIndex = 2, ParkedTimer = 3.5f },
                }
            };
            var npc1 = new NpcBoatStateMsg
            {
                Tick = 3100,
                MotionRate = 0f,
                Boats = new[] { new NpcBoatStateMsg.Entry { Index = 9, RealPos = new UnityEngine.Vector3(9f, 0f, 9f), Rot = UnityEngine.Quaternion.identity, TargetIndex = 7, DockIndex = -1, ParkedTimer = 0f } }
            };
            var npc0 = new NpcBoatStateMsg { Tick = 3200, Boats = Array.Empty<NpcBoatStateMsg.Entry>() };
            var npA = RoundTripPooled(npc3) as NpcBoatStateMsg;
            var arr3First = npA?.Boats;
            if (npA == null || !Protocol.IsPooledScratch(npA) || npA.Boats.Length != 3 || npA.Boats[2].Index != 5 || npA.MotionRate != 8f)
                failures.Add("NpcBoatStateMsg: pooled 3-entry decode failed");
            var npB = RoundTripPooled(npc1) as NpcBoatStateMsg;
            if (!ReferenceEquals(npA, npB) || npB.Boats.Length != 1 || npB.Boats[0].Index != 9 || npB.Tick != 3100 || npB.MotionRate != 0f)
                failures.Add("NpcBoatStateMsg: pooled 1-entry decode failed");
            var npC = RoundTripPooled(npc0) as NpcBoatStateMsg;
            if (!ReferenceEquals(npA, npC) || npC.Boats.Length != 0 || npC.Tick != 3200 || npC.MotionRate != 1f)
                failures.Add("NpcBoatStateMsg: pooled 0-entry decode failed");
            var npD = RoundTripPooled(npc3) as NpcBoatStateMsg;
            if (!ReferenceEquals(npA, npD) || !ReferenceEquals(arr3First, npD.Boats) || npD.Boats.Length != 3 || npD.Boats[1].Index != 2 || npD.MotionRate != 8f)
                failures.Add("NpcBoatStateMsg: pooled 3-entry array was not reused");
            var badNpc = Protocol.Write(npc3);
            if (Protocol.ReadBodyPooled(MsgType.NpcBoatState, new NetDataReader(badNpc.Data, 1, badNpc.Length - 5)) != null)
                failures.Add("NpcBoatStateMsg: ReadBodyPooled accepted truncated payload");

            // ControlStateMsg: pooled scratch clone survives subsequent overwrite
            var ctrl1 = new ControlStateMsg
            {
                BoatIndex = 1, LayoutHash = 123u, Generation = 2, Tick = 4000,
                Lengths = new[] { 0.25f, 0.75f },
                Rotations = new[] { new UnityEngine.Quaternion(0f, 0.38268f, 0f, 0.92388f) },
                WheelInputs = new[] { 0.5f },
                WheelLocks = new[] { true },
                RopeEpochs = new[] { new ControlEpoch { Revision = 1 }, new ControlEpoch { Revision = 2 } },
                WheelEpochs = new[] { new ControlEpoch { Revision = 3 } },
            };
            var ctrl2 = new ControlStateMsg
            {
                BoatIndex = 2, LayoutHash = 456u, Generation = 3, Tick = 5000,
                Lengths = new[] { 0.9f },
                Rotations = Array.Empty<UnityEngine.Quaternion>(),
                WheelInputs = Array.Empty<float>(),
                WheelLocks = Array.Empty<bool>(),
                RopeEpochs = new[] { new ControlEpoch { Revision = 9 } },
                WheelEpochs = Array.Empty<ControlEpoch>(),
            };
            var cp1 = RoundTripPooled(ctrl1) as ControlStateMsg;
            var cloned = cp1?.Clone();
            var cp2 = RoundTripPooled(ctrl2) as ControlStateMsg;
            if (!ReferenceEquals(cp1, cp2) || !Protocol.IsPooledScratch(cp2) || cloned == null || Protocol.IsPooledScratch(cloned) ||
                cloned.BoatIndex != 1 || cloned.Lengths.Length != 2 || cloned.Lengths[1] != 0.75f || cp2.Lengths.Length != 1)
                failures.Add("ControlStateMsg: pooled clone isolation failed");

            // PlayerStateMsg: pooled scratch reuses same instance and clears optional Hand/Lie/Sit/Emote fields when unset
            var ps1 = new PlayerStateMsg
            {
                NetId = 7, PoseSequence = uint.MaxValue, PoseEpoch = 5, Tick = 8100, Frame = CoordFrame.Boat, BoatIndex = 3,
                Pos = new UnityEngine.Vector3(1f, 2f, 3f),
                Rot = new UnityEngine.Quaternion(0f, 0.38268f, 0f, 0.92388f),
                HeadRot = new UnityEngine.Quaternion(0.1f, 0.2f, 0.3f, 0.927f),
                Vel = new UnityEngine.Vector3(0.5f, 0f, -0.5f),
                Crouch = true, HasLocalAnim = true, MoveSpeed = 3.2f, TurnRate = 45f,
                Hands = (byte)(PlayerStateMsg.HandRight | PlayerStateMsg.HandLeft | PlayerStateMsg.Lying | PlayerStateMsg.Sitting),
                SitFlags = PlayerStateMsg.SitLeanRail,
                HandR = new UnityEngine.Vector3(0.2f, 0.3f, 0.4f),
                HandL = new UnityEngine.Vector3(-0.2f, 0.1f, 0.5f),
                LieHead = new UnityEngine.Vector3(1f, 1.5f, 2f),
                LieDir = new UnityEngine.Vector3(0f, 0f, 1f),
                Emote = 4, EmoteTick = 7950, Alcohol = 55,
                UnsoldHeldPrefab = 160,
                UnsoldHeldPos = new UnityEngine.Vector3(0.3f, 0.2f, 0.5f),
                UnsoldHeldRot = new UnityEngine.Quaternion(0f, 0.7071068f, 0f, 0.7071068f),
            };
            var ps2 = new PlayerStateMsg
            {
                NetId = 8, Tick = 8250, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                Pos = new UnityEngine.Vector3(-4f, 1f, 9f),
                Rot = UnityEngine.Quaternion.identity, HeadRot = UnityEngine.Quaternion.identity,
                Vel = UnityEngine.Vector3.zero, Hands = 0, SitFlags = 0, Emote = 0, EmoteTick = 0, Alcohol = 0,
            };
            var pp1 = RoundTripPooled(ps1) as PlayerStateMsg;
            if (pp1 == null || pp1.PoseSequence != uint.MaxValue || pp1.PoseEpoch != 5 ||
                pp1.UnsoldHeldPrefab != 160 || pp1.UnsoldHeldPos != ps1.UnsoldHeldPos ||
                UnityEngine.Quaternion.Angle(pp1.UnsoldHeldRot, ps1.UnsoldHeldRot) > 0.01f)
                failures.Add("PlayerStateMsg lost sequence, epoch, or unsold held preview");
            var pp2 = RoundTripPooled(ps2) as PlayerStateMsg;
            if (!ReferenceEquals(pp1, pp2) || !Protocol.IsPooledScratch(pp2) || Protocol.IsPooledScratch(ps2) ||
                pp2.NetId != 8 || pp2.PoseSequence != 0 || pp2.PoseEpoch != 0 || pp2.Frame != CoordFrame.World || pp2.Crouch || pp2.HasLocalAnim ||
                pp2.Hands != 0 || pp2.SitFlags != 0 || pp2.Emote != 0 || pp2.EmoteTick != 0 || pp2.Alcohol != 0 ||
                pp2.HandR != UnityEngine.Vector3.zero || pp2.HandL != UnityEngine.Vector3.zero ||
                pp2.LieHead != UnityEngine.Vector3.zero || pp2.LieDir != UnityEngine.Vector3.zero ||
                pp2.UnsoldHeldPrefab != 0 || pp2.UnsoldHeldPos != UnityEngine.Vector3.zero ||
                pp2.UnsoldHeldRot != UnityEngine.Quaternion.identity)
                failures.Add("PlayerStateMsg: ReadBodyPooled reuse or optional field reset failed");

            // Reused outbound IBoatLayoutMessage instances must refresh Generation after BoatGenerationBook.Next when Generation is reset to 0
            ushort genBoat = 77;
            uint genBefore = BoatGenerationBook.Session.Get(genBoat);
            var reusedAnchor = new AnchorStateMsg { BoatIndex = genBoat, Generation = 0 };
            var reusedCarry = new MooringCarryStateMsg { BoatIndex = genBoat, Generation = 0 };
            var aw1 = Protocol.Write(reusedAnchor);
            var cw1 = Protocol.Write(reusedCarry);
            uint genAfter = BoatGenerationBook.Session.Next(genBoat);
            reusedAnchor.Generation = 0;
            reusedCarry.Generation = 0;
            var aw2 = Protocol.Write(reusedAnchor);
            var cw2 = Protocol.Write(reusedCarry);
            var ap1 = Protocol.ReadBody(MsgType.AnchorState, new NetDataReader(aw1.Data, 1, aw1.Length)) as AnchorStateMsg;
            var ap2 = Protocol.ReadBody(MsgType.AnchorState, new NetDataReader(aw2.Data, 1, aw2.Length)) as AnchorStateMsg;
            var mp1 = Protocol.ReadBody(MsgType.MooringCarryState, new NetDataReader(cw1.Data, 1, cw1.Length)) as MooringCarryStateMsg;
            var mp2 = Protocol.ReadBody(MsgType.MooringCarryState, new NetDataReader(cw2.Data, 1, cw2.Length)) as MooringCarryStateMsg;
            if (ap1 == null || ap2 == null || ap1.Generation != genBefore || ap2.Generation != genAfter ||
                mp1 == null || mp2 == null || mp1.Generation != genBefore || mp2.Generation != genAfter)
                failures.Add("Reused AnchorStateMsg/MooringCarryStateMsg failed to pick up bumped BoatGenerationBook generation");
        }

        private static void TestNetRegistry(List<string> failures)
        {
            var reg = new NetRegistry();
            uint first = reg.AllocateId();
            uint second = reg.AllocateId();
            if (first != 2 || second != 3)
                failures.Add("NetRegistry: allocator must start at 2 and increment monotonically");

            reg.Register(NetRegistry.HostPlayerNetId, NetObjKind.Player, NetRegistry.HostPlayerNetId, "host");
            reg.Register(first, NetObjKind.Player, first, "guest");
            reg.RegisterFixed(900000u, NetObjKind.Item, first, "fixed-item");
            if (reg.AllocateId() != 4)
                failures.Add("NetRegistry: RegisterFixed must not advance allocator");
            if (reg.PlayerCount != 2 || !reg.TryGet(first, out var ge) || (string)ge.Target != "guest")
                failures.Add("NetRegistry: player tracking or lookup failed");
            if (!reg.HasAuthority(900000u, first, actorIsHost: false) ||
                reg.HasAuthority(900000u, second, actorIsHost: false) ||
                !reg.HasAuthority(900000u, 999u, actorIsHost: true) ||
                reg.HasAuthority(123456u, first, actorIsHost: false))
                failures.Add("NetRegistry: HasAuthority semantics failed");

            reg.Register(100u, NetObjKind.Boat, NetRegistry.HostAuthority, "boat");
            if (reg.AllocateId() != 101u)
                failures.Add("NetRegistry: Register should advance allocator past explicit id");

            reg.Remove(first);
            if (reg.PlayerCount != 1 || reg.TryGet(first, out _))
                failures.Add("NetRegistry: Remove did not drop entry and player index");

            reg.Clear();
            if (reg.PlayerCount != 0 || reg.AllocateId() != 2)
                failures.Add("NetRegistry: Clear did not reset entries and allocator");
        }

        private static void TestRadioAndPaintingsProtocol(List<string> failures)
        {
            if (MessageDirection.Of(MsgType.RadioRequest) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.RadioState) != MsgFlow.ToClient ||
                MessageDirection.Of(MsgType.RadioAudio) != MsgFlow.ToClient ||
                MessageDirection.Of(MsgType.PaintingState) != MsgFlow.Both ||
                MessageDirection.Of(MsgType.PaintingImageRequest) != MsgFlow.Both ||
                MessageDirection.Of(MsgType.PaintingImageChunk) != MsgFlow.Both)
                failures.Add("Protocol 133 message directions mismatched");

            if (PeerExt.ChannelFor(MsgType.PaintingImageRequest) != PeerExt.FileTransferChannel ||
                PeerExt.ChannelFor(MsgType.PaintingImageChunk) != PeerExt.FileTransferChannel)
                failures.Add("Painting image messages must route to FileTransferChannel");

            byte radioChannel = PeerExt.ChannelForSend(
                MsgType.RadioAudio, 1500, 1000, LiteNetLib.DeliveryMethod.ReliableOrdered,
                out LiteNetLib.DeliveryMethod radioActual, out bool radioUpgraded);
            if (radioChannel != PeerExt.InteractiveChannel ||
                radioActual != LiteNetLib.DeliveryMethod.Unreliable ||
                radioUpgraded)
                failures.Add("RadioAudio must stay strictly Unreliable on InteractiveChannel without upgrade");

            byte[] audio120 = Enumerable.Range(0, 120).Select(i => (byte)(i * 7 + 1)).ToArray();
            byte[] audio32 = Enumerable.Range(0, 32).Select(i => (byte)(i * 11 + 5)).ToArray();
            var rw1 = Protocol.Write(new RadioAudioMsg
            {
                RadioId = 15, Sequence = 77, Flags = RadioAudioFlags.Discontinuity, Length = 120, Buffer = audio120,
            });
            var rw2 = Protocol.Write(new RadioAudioMsg
            {
                RadioId = 16, Sequence = 78, Flags = RadioAudioFlags.None, Length = 32, Buffer = audio32,
            });
            var rp1 = Protocol.ReadBodyPooled(MsgType.RadioAudio, new NetDataReader(rw1.Data, 1, rw1.Length)) as RadioAudioMsg;
            byte[] pooledBuffer = rp1?.Buffer;
            if (rp1 == null || !Protocol.IsPooledScratch(rp1) || rp1.Length != 120 ||
                pooledBuffer == null || !pooledBuffer.Take(120).SequenceEqual(audio120))
                failures.Add("RadioAudioMsg: pooled 120-byte decode failed");
            var rp2 = Protocol.ReadBodyPooled(MsgType.RadioAudio, new NetDataReader(rw2.Data, 1, rw2.Length)) as RadioAudioMsg;
            if (!ReferenceEquals(rp1, rp2) || !Protocol.IsPooledScratch(rp2) || !ReferenceEquals(pooledBuffer, rp2.Buffer) ||
                rp2.RadioId != 16 || rp2.Sequence != 78 || rp2.Length != 32 || !rp2.Buffer.Take(32).SequenceEqual(audio32))
                failures.Add("RadioAudioMsg: pooled scratch or buffer reuse failed");

            var badAudio = new NetDataWriter();
            badAudio.Put(15); badAudio.Put((ushort)1); badAudio.Put((byte)0);
            badAudio.Put((ushort)(RadioAudioMsg.MaxPayloadBytes + 1));
            badAudio.Put(new byte[RadioAudioMsg.MaxPayloadBytes + 1]);
            if (Protocol.ReadBody(MsgType.RadioAudio, new NetDataReader(badAudio.Data, 0, badAudio.Length)) != null ||
                Protocol.ReadBodyPooled(MsgType.RadioAudio, new NetDataReader(badAudio.Data, 0, badAudio.Length)) != null)
                failures.Add("RadioAudioMsg: accepted payload > MaxPayloadBytes");

            var rsTooMany = new NetDataWriter();
            rsTooMany.Put(1); rsTooMany.Put("t"); rsTooMany.Put("a"); rsTooMany.Put("al");
            rsTooMany.Put((ushort)(RadioStateMsg.MaxDevices + 1));
            if (Protocol.ReadBody(MsgType.RadioState, new NetDataReader(rsTooMany.Data, 0, rsTooMany.Length)) != null)
                failures.Add("RadioStateMsg: accepted device count > MaxDevices");

            var rsNanVol = new NetDataWriter();
            rsNanVol.Put(1); rsNanVol.Put("t"); rsNanVol.Put("a"); rsNanVol.Put("al");
            rsNanVol.Put((ushort)1); rsNanVol.Put(10); rsNanVol.Put((byte)1);
            rsNanVol.Put(float.NaN); rsNanVol.Put(0.5f); rsNanVol.Put(0.5f); rsNanVol.Put((byte)0);
            if (Protocol.ReadBody(MsgType.RadioState, new NetDataReader(rsNanVol.Data, 0, rsNanVol.Length)) != null)
                failures.Add("RadioStateMsg: accepted NaN volume");

            var rsDeepStack = new NetDataWriter();
            rsDeepStack.Put(1); rsDeepStack.Put("t"); rsDeepStack.Put("a"); rsDeepStack.Put("al");
            rsDeepStack.Put((ushort)1); rsDeepStack.Put(10); rsDeepStack.Put((byte)1);
            rsDeepStack.Put(0.5f); rsDeepStack.Put(0.5f); rsDeepStack.Put(0.5f);
            rsDeepStack.Put((byte)(RadioStateMsg.MaxStackDepth + 1));
            rsDeepStack.Put(new byte[RadioStateMsg.MaxStackDepth + 1]);
            if (Protocol.ReadBody(MsgType.RadioState, new NetDataReader(rsDeepStack.Data, 0, rsDeepStack.Length)) != null)
                failures.Add("RadioStateMsg: accepted stack depth > MaxStackDepth");

            var rqBadKind = new NetDataWriter();
            rqBadKind.Put((byte)99); rqBadKind.Put(1);
            if (Protocol.ReadBody(MsgType.RadioRequest, new NetDataReader(rqBadKind.Data, 0, rqBadKind.Length)) != null)
                failures.Add("RadioRequestMsg: accepted unknown Kind");

            var rqBadAction = new NetDataWriter();
            rqBadAction.Put((byte)RadioRequestKind.Action); rqBadAction.Put(1); rqBadAction.Put((byte)5);
            if (Protocol.ReadBody(MsgType.RadioRequest, new NetDataReader(rqBadAction.Data, 0, rqBadAction.Length)) != null)
                failures.Add("RadioRequestMsg: accepted action code > 4");

            var rqBadLevel = new NetDataWriter();
            rqBadLevel.Put((byte)RadioRequestKind.Knob); rqBadLevel.Put(1); rqBadLevel.Put((byte)0); rqBadLevel.Put(1.5f);
            if (Protocol.ReadBody(MsgType.RadioRequest, new NetDataReader(rqBadLevel.Data, 0, rqBadLevel.Length)) != null)
                failures.Add("RadioRequestMsg: accepted knob level > 1");

            var psBadRot = new NetDataWriter();
            psBadRot.Put(1); psBadRot.Put(2); psBadRot.Put(true); psBadRot.Put(SampleHash(1));
            psBadRot.Put((byte)0); psBadRot.Put((byte)0); psBadRot.Put("#000000"); psBadRot.Put((short)45); psBadRot.Put((byte)0);
            if (Protocol.ReadBody(MsgType.PaintingState, new NetDataReader(psBadRot.Data, 0, psBadRot.Length)) != null)
                failures.Add("PaintingStateMsg: accepted invalid rotation");

            var psBadFit = new NetDataWriter();
            psBadFit.Put(1); psBadFit.Put(2); psBadFit.Put(true); psBadFit.Put(SampleHash(1));
            psBadFit.Put((byte)0); psBadFit.Put((byte)3); psBadFit.Put("#000000"); psBadFit.Put((short)0); psBadFit.Put((byte)0);
            if (Protocol.ReadBody(MsgType.PaintingState, new NetDataReader(psBadFit.Data, 0, psBadFit.Length)) != null)
                failures.Add("PaintingStateMsg: accepted invalid fit mode");

            var reqShortHash = new NetDataWriter();
            reqShortHash.Put(new byte[16]);
            if (Protocol.ReadBody(MsgType.PaintingImageRequest, new NetDataReader(reqShortHash.Data, 0, reqShortHash.Length)) != null)
                failures.Add("PaintingImageRequestMsg: accepted 16-byte hash");

            var chBadIdx = new NetDataWriter();
            chBadIdx.Put(SampleHash(1)); chBadIdx.Put((byte)0); chBadIdx.Put(100);
            chBadIdx.Put((ushort)2); chBadIdx.Put((ushort)2); chBadIdx.Put((ushort)4); chBadIdx.Put(new byte[4]);
            if (Protocol.ReadBody(MsgType.PaintingImageChunk, new NetDataReader(chBadIdx.Data, 0, chBadIdx.Length)) != null)
                failures.Add("PaintingImageChunkMsg: accepted ChunkIndex >= ChunkCount");

            var chTooBig = new NetDataWriter();
            chTooBig.Put(SampleHash(1)); chTooBig.Put((byte)0); chTooBig.Put(PaintingImageChunkMsg.MaxImageBytes + 1);
            chTooBig.Put((ushort)0); chTooBig.Put((ushort)1); chTooBig.Put((ushort)4); chTooBig.Put(new byte[4]);
            if (Protocol.ReadBody(MsgType.PaintingImageChunk, new NetDataReader(chTooBig.Data, 0, chTooBig.Length)) != null)
                failures.Add("PaintingImageChunkMsg: accepted TotalBytes > MaxImageBytes");

            var chBigLen = new NetDataWriter();
            chBigLen.Put(SampleHash(1)); chBigLen.Put((byte)0); chBigLen.Put(100);
            chBigLen.Put((ushort)0); chBigLen.Put((ushort)1);
            chBigLen.Put((ushort)(PaintingImageChunkMsg.ChunkSize + 1));
            chBigLen.Put(new byte[PaintingImageChunkMsg.ChunkSize + 1]);
            if (Protocol.ReadBody(MsgType.PaintingImageChunk, new NetDataReader(chBigLen.Data, 0, chBigLen.Length)) != null)
                failures.Add("PaintingImageChunkMsg: accepted chunk len > ChunkSize");
        }

        private static void TestModApiProtocol(List<string> failures)
        {
            if (MessageDirection.Of(MsgType.ModStateWrite) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.ModStateDelta) != MsgFlow.ToClient ||
                MessageDirection.Of(MsgType.ModStateBaseline) != MsgFlow.ToClient ||
                MessageDirection.Of(MsgType.ModPacketReliable) != MsgFlow.Both ||
                MessageDirection.Of(MsgType.ModPacketUnreliable) != MsgFlow.Both ||
                MessageDirection.Of(MsgType.ModStreamChunk) != MsgFlow.Both)
                failures.Add("ModApi message directions mismatched");

            if (PeerExt.ChannelFor(MsgType.ModStreamChunk) != PeerExt.FileTransferChannel ||
                PeerExt.ChannelFor(MsgType.ModStateBaseline) != PeerExt.BulkStateChannel)
                failures.Add("ModApi channel mapping mismatched");

            byte unrelCh = PeerExt.ChannelForSend(
                MsgType.ModPacketUnreliable, 1500, 1000, LiteNetLib.DeliveryMethod.ReliableOrdered,
                out LiteNetLib.DeliveryMethod unrelActual, out bool unrelUpgraded);
            if (unrelCh != PeerExt.InteractiveChannel || unrelActual != LiteNetLib.DeliveryMethod.Unreliable || unrelUpgraded)
                failures.Add("ModPacketUnreliable must stay strictly Unreliable on InteractiveChannel without upgrade");

            if (ModIdHasher.IsValidModGuid("com.sailwind.coop") ||
                ModIdHasher.IsValidModGuid("com.sailwind.coop.test") ||
                ModIdHasher.IsValidModGuid(".bad") ||
                ModIdHasher.IsValidModGuid("ab") ||
                !ModIdHasher.IsValidModGuid("com.author.My_Mod-1"))
                failures.Add("ModIdHasher.IsValidModGuid invariants failed");

            if (ModIdHasher.ComputeModId("COM.Author.Mod") != ModIdHasher.ComputeModId(" com.author.mod ") ||
                ModIdHasher.ComputeModId("com.author.mod") == 0u)
                failures.Add("ModIdHasher.ComputeModId invariants failed");

            byte[] validHash = SampleHash(4);
            byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1 };
            byte[] jpg = { 0xFF, 0xD8, 0xFF, 0xE0 };
            byte[] webp = { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 };
            byte[] ogg = { 0x4F, 0x67, 0x67, 0x53, 0 };
            byte[] json = System.Text.Encoding.UTF8.GetBytes(" {\"ok\":true}");
            if (!ModStreamInspector.ValidateBeginPayload(ModMediaKind.Png, png, 64, validHash, out _) ||
                !ModStreamInspector.ValidateBeginPayload(ModMediaKind.Jpeg, jpg, 64, validHash, out _) ||
                !ModStreamInspector.ValidateBeginPayload(ModMediaKind.Webp, webp, 64, validHash, out _) ||
                !ModStreamInspector.ValidateBeginPayload(ModMediaKind.OggVorbis, ogg, 64, validHash, out _) ||
                !ModStreamInspector.ValidateBeginPayload(ModMediaKind.Utf8Json, json, 64, validHash, out _))
                failures.Add("ModStreamInspector rejected valid media payload");

            foreach (var badPair in new[]
            {
                Tuple.Create(ModMediaKind.RawNonExec, new byte[] { 0x4D, 0x5A, 0x90, 0x00 }), // MZ PE
                Tuple.Create(ModMediaKind.RawNonExec, new byte[] { 0x7F, 0x45, 0x4C, 0x46 }), // ELF
                Tuple.Create(ModMediaKind.RawNonExec, new byte[] { 0x50, 0x4B, 0x03, 0x04 }), // PK ZIP
                Tuple.Create(ModMediaKind.Png, new byte[] { 0x89, 0x50, 0x4E, 0x00, 0, 0, 0, 0 }), // bad PNG
                Tuple.Create(ModMediaKind.Utf8Json, new byte[] { (byte)'{', 0x00, (byte)'}' }), // NUL in JSON
            })
            {
                if (ModStreamInspector.ValidateBeginPayload(badPair.Item1, badPair.Item2, 64, validHash, out _))
                    failures.Add("ModStreamInspector accepted banned payload for " + badPair.Item1);
            }

            // Stream Begin with MZ disguised as RawNonExec must fail deserialization in Protocol.ReadBody.
            var badStreamWriter = new NetDataWriter();
            badStreamWriter.Put(1u); badStreamWriter.Put(2u); badStreamWriter.Put(3u);
            badStreamWriter.Put((byte)ModStreamStage.Begin);
            badStreamWriter.Put((byte)ModMediaKind.RawNonExec);
            badStreamWriter.Put(100u); badStreamWriter.Put((ushort)0);
            badStreamWriter.Put(32); badStreamWriter.Put(validHash);
            badStreamWriter.Put(4); badStreamWriter.Put(new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
            if (Protocol.ReadBody(MsgType.ModStreamChunk, new NetDataReader(badStreamWriter.Data, 0, badStreamWriter.Length)) != null)
                failures.Add("ModStreamChunkMsg: accepted MZ binary stream header");

            // Oversized ModPacketUnreliable (>900 bytes) must be refused on read.
            var badUnrel = new NetDataWriter();
            badUnrel.Put((byte)ModRoutingTarget.ToBubbleMembers); badUnrel.Put((byte)0);
            badUnrel.Put(1u); badUnrel.Put((ushort)1); badUnrel.Put(2u); badUnrel.Put(3u); badUnrel.Put((ushort)0);
            badUnrel.Put((ushort)(ModPacketUnreliableMsg.MaxPayloadBytes + 1));
            badUnrel.Put(new byte[ModPacketUnreliableMsg.MaxPayloadBytes + 1]);
            if (Protocol.ReadBody(MsgType.ModPacketUnreliable, new NetDataReader(badUnrel.Data, 0, badUnrel.Length)) != null)
                failures.Add("ModPacketUnreliableMsg: accepted payload > 900 bytes");
        }

        private static void TestWorldGameplayProtocol(List<string> failures, ref int populated, ref int truncated)
        {
            if (MessageDirection.Of(MsgType.WorldClockState) != MsgFlow.ToClient ||
                MessageDirection.Of(MsgType.PlayerCharacterState) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.RecoverVesselRequest) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.VesselPurchaseOrHouseRequest) != MsgFlow.ToHost ||
                MessageDirection.Of(MsgType.VesselLifecycleState) != MsgFlow.ToClient)
            {
                failures.Add("MessageDirection mismatch for WorldGameplay messages");
            }
            if (MessageDirection.AcceptOnWorldServer(MsgType.WorldClockState, senderHandshaked: true, senderIsBubbleLeader: true) ||
                !MessageDirection.AcceptOnWorldServer(MsgType.PlayerCharacterState, senderHandshaked: true, senderIsBubbleLeader: false) ||
                !MessageDirection.AcceptOnWorldServer(MsgType.RecoverVesselRequest, senderHandshaked: true, senderIsBubbleLeader: false) ||
                !MessageDirection.AcceptOnWorldServer(MsgType.VesselPurchaseOrHouseRequest, senderHandshaked: true, senderIsBubbleLeader: false) ||
                MessageDirection.AcceptOnWorldServer(MsgType.VesselLifecycleState, senderHandshaked: true, senderIsBubbleLeader: true))
            {
                failures.Add("AcceptOnWorldServer direction gate mismatch for WorldGameplay messages");
            }

            CheckPopulatedMessage(new WorldClockStateMsg
            {
                ServerLogicClockMs = 456789L,
                GameDay = 12,
                GlobalTimeOfDay = 23.25f,
                TimeScale = 128f,
                WarpActive = true,
                SleepingCount = 2,
                EligibleCount = 3,
                AfkCount = 1,
            }, failures, ref populated, ref truncated);

            CheckPopulatedMessage(new PlayerCharacterStateMsg
            {
                Food = 88.5f,
                FoodDebt = 92f,
                Water = 76.25f,
                Sleep = 64f,
                SleepDebt = 80f,
                Vitamins = 55f,
                Protein = 60f,
                Alcohol = 1.5f,
                TobaccoWhite = 2f,
                TobaccoGreen = 3f,
                TobaccoBlack = 4f,
                TobaccoBrown = 5f,
                LastVisitedPort = 7,
                Reputation = new[] { 10, 20, -5, 100, 0, 12, 33, 44 },
            }, failures, ref populated, ref truncated);

            CheckPopulatedMessage(new RecoverVesselRequestMsg
            {
                Mode = RecoverVesselRequestMsg.ModePlayerAndVessel,
                BoatIndex = 1000,
                DestinationPortIndex = 4,
                ClientRequestId = 77u,
            }, failures, ref populated, ref truncated);

            CheckPopulatedMessage(new VesselPurchaseOrHouseRequestMsg
            {
                SceneIndex = 20,
                Region = 0,
                ExpectedPrice = 16000,
                SpawnPos = new UnityEngine.Vector3(-420f, 0f, 1180f),
                SpawnRot = new UnityEngine.Quaternion(0f, 0.70710677f, 0f, 0.70710677f),
                ClientRequestId = 88u,
            }, failures, ref populated, ref truncated);

            foreach (byte kind in new[] { VesselLifecycleStateMsg.KindRecoveredVesselTeleport, VesselLifecycleStateMsg.KindVesselJoinCancelled })
                CheckPopulatedMessage(new VesselLifecycleStateMsg
                {
                    Kind = kind, RequestId = 91, PoseEpoch = 0xfe1234abu,
                    Succeeded = kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    VesselId = Guid.NewGuid(), Rot = UnityEngine.Quaternion.identity,
                }, failures, ref populated, ref truncated);

            CheckPopulatedMessage(new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                RequestId = 88u,
                Succeeded = true,
                ErrorReason = "",
                BoatIndex = 1000,
                VesselId = Guid.NewGuid(),
                RealPos = new UnityEngine.Vector3(-420f, 0f, 1180f),
                Rot = UnityEngine.Quaternion.identity,
                OwnerCrewId = Guid.NewGuid(),
                StarterRegion = 1,
                HouseSceneIndices = new ushort[] { 201, 203 },
                HouseOwnerCrewIds = new[] { Guid.NewGuid(), Guid.NewGuid() },
                Manifest = new VesselManifestDto
                {
                    VesselId = Guid.NewGuid(),
                    BoatIndex = 1000,
                    Generation = 2u,
                    PrefabIndex = 20,
                    RealPos = new UnityEngine.Vector3(-420f, 0f, 1180f),
                    Rot = UnityEngine.Quaternion.identity,
                    OwnerCrewId = Guid.NewGuid(),
                    CustomName = "Dawn Breaker",
                    PurchasePriceGold = 16000,
                    StarterSetPending = false,
                    HasCustomRig = true,
                    Sails = new[] { new NetSailConfiguration { Prefab = 4, Mast = 0, Color = 1, Height = 0.2f, MinAngle = -30f, MaxAngle = 30f, Health = 1f, ScaleY = 1f, ScaleZ = 1f } },
                    ModRig = "test-mod-rig",
                },
            }, failures, ref populated, ref truncated);

            CheckPopulatedMessage(new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindHouseOwnershipSync,
                RequestId = 0u,
                Succeeded = false,
                ErrorReason = "already owned",
                BoatIndex = 201,
                VesselId = Guid.Empty,
                RealPos = UnityEngine.Vector3.zero,
                Rot = UnityEngine.Quaternion.identity,
                OwnerCrewId = Guid.NewGuid(),
                StarterRegion = 0,
                HouseSceneIndices = new ushort[] { 201 },
                HouseOwnerCrewIds = new[] { Guid.NewGuid() },
                Manifest = null,
            }, failures, ref populated, ref truncated);

            byte morningBit = SleepPresenceMsg.MorningWindow;
            byte afkBit = SleepPresenceMsg.Afk;
            if (morningBit != 32 || afkBit != 64)
                failures.Add("SleepPresenceMsg flag bit values changed unexpectedly");
            CheckPopulatedMessage(new SleepPresenceMsg
            {
                Flags = (byte)(SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | morningBit | afkBit),
            }, failures, ref populated, ref truncated);

            byte[] expectedActions =
            {
                (byte)CrewActionKind.RenameVessel,
                (byte)CrewActionKind.SellVessel,
                (byte)CrewActionKind.TransferVesselToCrew,
                (byte)CrewActionKind.WithdrawFromTreasury,
                (byte)CrewActionKind.ClaimStarterSet,
            };
            for (int ai = 0; ai < expectedActions.Length; ai++)
            {
                if (expectedActions[ai] != (byte)(10 + ai))
                    failures.Add("CrewActionKind wire enum values changed unexpectedly");
            }
            CheckPopulatedMessage(new CrewActionRequestMsg
            {
                Action = CrewActionKind.SellVessel,
                TargetVesselId = Guid.NewGuid(),
                TargetBoatIndex = 1002,
            }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new CrewActionRequestMsg
            {
                Action = CrewActionKind.TransferVesselToCrew,
                TargetPlayerId = Guid.NewGuid(),
                TargetVesselId = Guid.NewGuid(),
                TargetBoatIndex = 1003,
            }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new CrewActionRequestMsg
            {
                Action = CrewActionKind.WithdrawFromTreasury,
                CurrencyRegion = 1,
                Amount = 500,
            }, failures, ref populated, ref truncated);
            CheckPopulatedMessage(new CrewActionRequestMsg
            {
                Action = CrewActionKind.ClaimStarterSet,
                TargetVesselId = Guid.NewGuid(),
                TargetBoatIndex = 1001,
            }, failures, ref populated, ref truncated);

            // Negative wire checks
            var badClock = new NetDataWriter();
            badClock.Put(100L); badClock.Put(1); badClock.Put(24.0f); badClock.Put(1f); badClock.Put(false); badClock.Put((byte)0); badClock.Put((byte)0); badClock.Put((byte)0);
            if (Protocol.ReadBody(MsgType.WorldClockState, new NetDataReader(badClock.Data, 0, badClock.Length)) != null)
                failures.Add("WorldClockStateMsg accepted GlobalTimeOfDay == 24.0");

            var badClockNaN = new NetDataWriter();
            badClockNaN.Put(100L); badClockNaN.Put(1); badClockNaN.Put(float.NaN); badClockNaN.Put(1f); badClockNaN.Put(false); badClockNaN.Put((byte)0); badClockNaN.Put((byte)0); badClockNaN.Put((byte)0);
            if (Protocol.ReadBody(MsgType.WorldClockState, new NetDataReader(badClockNaN.Data, 0, badClockNaN.Length)) != null)
                failures.Add("WorldClockStateMsg accepted NaN GlobalTimeOfDay");

            var badNeed = new NetDataWriter();
            badNeed.Put(float.PositiveInfinity);
            for (int i = 1; i < 12; i++) badNeed.Put(100f);
            badNeed.Put((short)0);
            for (int i = 0; i < 8; i++) badNeed.Put(0);
            if (Protocol.ReadBody(MsgType.PlayerCharacterState, new NetDataReader(badNeed.Data, 0, badNeed.Length)) != null)
                failures.Add("PlayerCharacterStateMsg accepted Infinity");

            var badRecover = new NetDataWriter();
            badRecover.Put((byte)5); badRecover.Put((ushort)10); badRecover.Put((ushort)1); badRecover.Put(1u);
            if (Protocol.ReadBody(MsgType.RecoverVesselRequest, new NetDataReader(badRecover.Data, 0, badRecover.Length)) != null)
                failures.Add("RecoverVesselRequestMsg accepted invalid Mode");

            var badPurchase = new NetDataWriter();
            badPurchase.Put((ushort)20); badPurchase.Put((byte)0); badPurchase.Put(-1); badPurchase.PutVector3(UnityEngine.Vector3.zero); badPurchase.PutQuaternion(UnityEngine.Quaternion.identity); badPurchase.Put(1u);
            if (Protocol.ReadBody(MsgType.VesselPurchaseOrHouseRequest, new NetDataReader(badPurchase.Data, 0, badPurchase.Length)) != null)
                failures.Add("VesselPurchaseOrHouseRequestMsg accepted ExpectedPrice < 0");

            var badLifecycle = new NetDataWriter();
            badLifecycle.Put((byte)99); badLifecycle.Put(1u); badLifecycle.Put(true); badLifecycle.Put("");
            if (Protocol.ReadBody(MsgType.VesselLifecycleState, new NetDataReader(badLifecycle.Data, 0, badLifecycle.Length)) != null)
                failures.Add("VesselLifecycleStateMsg accepted invalid Kind");
        }

        private static void CheckPopulatedMessage(INetMessage msg, List<string> failures, ref int populated, ref int truncated)
        {
            try
            {
                var writer = Protocol.Write(msg);
                var reader = new NetDataReader(writer.Data, 1, writer.Length);
                var clone = Protocol.ReadBody(msg.Type, reader);
                if (clone is ModStateDeltaMsg delta && delta.Entries.Any(e => e.SourceSchema != 0))
                    throw new Exception("Sender-only mod schema reached the wire.");
                foreach (var field in msg.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                    if (!Equal(field.GetValue(msg), field.GetValue(clone))) throw new Exception("round-trip mismatch: " + field.Name);
                if (reader.AvailableBytes != 0) throw new Exception("unconsumed payload");
                populated++;
                for (int length = 0; length < writer.Length - 1; length++)
                {
					byte[] cut = new byte[length];
					Buffer.BlockCopy(writer.Data, 1, cut, 0, length);
					if (Protocol.ReadBody(msg.Type, new NetDataReader(cut)) != null)
						throw new Exception("accepted truncated copied payload " + length);
					truncated++;
                    if (Protocol.ReadBody(msg.Type, new NetDataReader(writer.Data, 1, length + 1)) != null)
                        throw new Exception("accepted truncated pooled payload " + length);
                    truncated++;
                }
            }
            catch (Exception e) { failures.Add(msg.GetType().Name + " populated: " + e.Message); }
        }

        private static bool Equal(object a, object b)
        {
            if (a is ItemOperationChange before && b is ItemOperationChange after)
            {
                var left = new NetDataWriter();
                var right = new NetDataWriter();
                before.Serialize(left);
                after.Serialize(right);
                return left.CopyData().SequenceEqual(right.CopyData());
            }
            if (a is Array aa && b is Array bb)
            {
                if (aa.Length != bb.Length) return false;
                for (int i = 0; i < aa.Length; i++) if (!Equal(aa.GetValue(i), bb.GetValue(i))) return false;
                return true;
            }
            if (a != null && b != null && a.GetType() == b.GetType() &&
                (a is ItemDetails || a is CreatedItemState || a is ControlEpoch || a is ChartMark || a is NetSailConfiguration || a is SleepAddress || a is INetMessage ||
                  a is ModEntry || a is ModPlugin || a is ModListFile || a is ModSetting || a is DicePlayerData || a is MarketPort ||
                  a is SailDamageEntry || a is SeaLifePose || a is TradePurchaseLine || a is RadioDeviceEntry ||
                  a is ModCapabilityEntry || a is ItemManifestDto || a is VesselManifestDto || a is WaveCycleDto ||
                  a is AnchorSnapshotDto || a is MooringLinkDto || a is BoatDamageDto || a is DeckItemPoseDto ||
                  a is VesselCheckpointDto || a is SettledItemPoseDto || a is MarketGoodsDto || a is CurrencyRatesDto || a is ActiveEventsDto ||
                  a is ModRegistrationRecord || a is NegotiatedModApiEntry || a is ModStateWriteOp || a is ModStateDeltaEntry ||
                  a is SpawnOptionDto || a is PublicTeamDto || a is CrewMemberDto || a is BoatCrewOwnerDto || a is OnlinePlayerEntryDto || a is CrewInviteDto || a is MissionEntry))
                return a.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).All(f => Equal(f.GetValue(a), f.GetValue(b)));
            return object.Equals(a, b);
        }
    }
}
