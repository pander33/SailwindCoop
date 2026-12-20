using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestKemyPortablePump(List<string> failures)
        {
            void Check(bool good, string note) { if (!good) failures.Add("Portable pump: " + note); }
            PumpStrokeMsg Read(byte[] data)
            {
                var r = new NetDataReader(data, 0, data.Length);
                return Protocol.ReadBody((MsgType)r.GetByte(), r) as PumpStrokeMsg;
            }
            byte[] Bytes(PumpStrokeMsg msg) => Protocol.Write(msg).CopyData();

            var stock = new PumpStrokeMsg { BoatIndex = 10, Generation = 3, PumpIndex = 1, Rotation = 7f, Effort = .5f };
            var exactOldBytes = new NetDataWriter();
            exactOldBytes.Put((byte)MsgType.PumpStroke);
            exactOldBytes.Put((ushort)10); exactOldBytes.Put((uint)3); exactOldBytes.Put((ushort)1);
            exactOldBytes.Put(7f); exactOldBytes.Put(.5f);
            var modern = Bytes(stock);
            var old = exactOldBytes.CopyData();
            var decodedOld = Read(old);
            Check(Protocol.Version == 132 && modern.SequenceEqual(old) && decodedOld != null &&
                !decodedOld.IsPortable && decodedOld.PumpIndex == 1 && decodedOld.Effort == .5f,
                "v0.14.2 stock bytes and v0.14.1 input remain identical in both directions");

            var keyA = new PortablePumpTarget(77, 9, 10, 3);
            var keyB = new PortablePumpTarget(78, 9, 10, 3);
            Check(keyA.MatchesGuestProjection(true, false, 9) &&
                !keyA.MatchesGuestProjection(false, false, 9) &&
                !keyA.MatchesGuestProjection(true, true, 9) &&
                !keyA.MatchesGuestProjection(true, false, 10) &&
                !default(PortablePumpTarget).MatchesGuestProjection(true, false, 0),
                "guest visual needs the latest canonically applied placement and cannot use a pending or stale one");
            var installed = new[] { keyB, keyA }; // one peer's enumeration differs from the other's.
            var stroke = new PumpStrokeMsg { BoatIndex = 10, Generation = 3, PumpIndex = PortablePumpTarget.Marker,
                PortableTarget = keyA, Rotation = 7f, Effort = .5f };
            byte[] data = Bytes(stroke);
            var observed = Read(data);
            Check(data.Length == old.Length + PortablePumpTarget.TrailerBytes && observed.IsPortable &&
                installed.Single(t => t.IsSame(observed.PortableTarget)).Equals(keyA) &&
                !keyB.IsSame(observed.PortableTarget), "two same-prefab pumps resolve by exact shared key, not array order");
            Check(!keyA.IsSame(new PortablePumpTarget(77, 9, 11, 3)) &&
                !keyA.IsSame(new PortablePumpTarget(77, 9, 10, 4)) &&
                !keyA.IsSame(new PortablePumpTarget(77, 10, 10, 3)) &&
                !keyA.IsSame(default), "moved, re-nailed, replaced, and missing installations do not match previous work");
            Check(Read(data.Take(data.Length - 1).ToArray()).IsPortable &&
                !Read(data.Take(data.Length - 1).ToArray()).PortableTarget.Valid &&
                !Read(data.Concat(new byte[] { 0 }).ToArray()).PortableTarget.Valid,
                "bad optional shape cannot fall through as a fixed pump");
            Check(!PortablePumpTarget.ValidStroke(float.NaN, 1f) && !PortablePumpTarget.ValidStroke(0f, float.PositiveInfinity) &&
                !PortablePumpTarget.ValidStroke(0f, 0f), "unbounded/nonexistent work is refused");
            Check(PortablePumpTarget.TryCanonicalDrain(.12f, .5f, .0005f, out var updated) &&
                Math.Abs(updated - .11975f) < .000001f &&
                !PortablePumpTarget.TryCanonicalDrain(.12f, 0f, .0005f, out var observer) && observer == .12f &&
                PortablePumpTarget.TryCanonicalDrain(.0001f, 20f, .0005f, out var dry) && dry == 0f,
                "only credited positive work drains native water; observer motion applies no drain");
            // Values are stand-ins for distinct native objects. Only the
            // supplied actual companion witness can leave the stock map.
            var stockAndOtherMod = new[] { "stock-A", "unrelated movable #498", "stock-B" };
            Predicate<string> kemyWitness = handle => handle == "actual Kemy companion";
            Check(ReferenceEquals(PortablePumpTarget.FixedRoster(stockAndOtherMod, kemyWitness), stockAndOtherMod),
                "no actual Kemy leaves the same raw roster, including unrelated movable items and numeric slot overlap");
            var mixed = new[] { "actual Kemy companion", stockAndOtherMod[0], stockAndOtherMod[1], stockAndOtherMod[2],
                "actual Kemy companion" };
            Check(PortablePumpTarget.FixedRoster(mixed, kemyWitness).SequenceEqual(stockAndOtherMod),
                "two genuine portable handles alone leave the fixed roster; ordinary mod indices retain baseline order");
            Check(!PortablePumpTarget.NativeUpdateAllowed(true, true) &&
                PortablePumpTarget.NativeUpdateAllowed(true, false) &&
                PortablePumpTarget.NativeUpdateAllowed(false, true),
                "pause fence applies before native updates only to qualified Kemy portable handles");

            var history = new StockPumpLegacyHistory();
            history.ObserveMovable(10); // canonical placement arrives before any local stock probe
            history.ObserveMovable(11); // moved/removed from the first hull before the new client acts
            Check(history.HasSeenMovable(10) && history.HasSeenMovable(11) && !history.HasSeenMovable(12) &&
                !PortablePumpTarget.LegacySafe(false, !history.HasSeenMovable(10)) &&
                PortablePumpTarget.LegacySafe(true, !history.HasSeenMovable(10)),
                "removed/moved pump still closes the old unproven slot on affected hulls only");
            history.Reset();
            Check(!history.HasSeenMovable(10), "a new authenticated session does not inherit staging history");
            Check(!PortablePumpTarget.Supports(ModFeatures.None) &&
                PortablePumpTarget.Supports(ModFeatures.KemyFurnitureInteractions) &&
                PortablePumpTarget.LegacySafe(false, true) &&
                !PortablePumpTarget.LegacySafe(false, false) &&
                PortablePumpTarget.LegacySafe(true, false),
                "ordinary v0.14.1 works, unnegotiated mixed ordinal is closed, and negotiated fixed map survives");
        }
    }
}
