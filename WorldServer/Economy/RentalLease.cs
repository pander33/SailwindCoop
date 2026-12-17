using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Private server inputs only. No packet may set these values. The native sign, lease
    // projection and capture handshake must exist before a host can admit requests.
    internal sealed class RentalTariff124
    {
        internal int Scene, Port, Berth, Currency, Price, Deposit, Daily, FxDay;
        internal double GoldRate, HomeRate;
        internal string EconomyDigest, GameDigest, SettingsDigest;

        internal RentalTariff124 Copy() => (RentalTariff124)MemberwiseClone();

        // Rental V1 receipts were written under these historical reference values and
        // a pinned 1.0.2 game assembly. Do not validate durable terms against the mutable
        // current sale catalogue: future vanilla price changes must not invalidate replay.
        private static int Version1ReferencePrice(int scene)
        {
            switch (scene)
            {
                case 10: case 40: case 90: return 2500;
                case 20: return 16000;
                case 30: return 42000;
                case 50: return 18000;
                case 70: return 45000;
                case 80: return 15000;
                case 252: return 5000;
                default: return 0;
            }
        }

        internal bool Verified(out WorldDatabase.StarterPierBerth home)
        {
            home = default;
            if (EconomyDigest != CargoPriceGridProvider.ReleasedEoDigest ||
                GameDigest != CargoPriceGridProvider.GameAssemblyDigest ||
                SettingsDigest == null || SettingsDigest.Length != 64 || SettingsDigest.Any(c => !Uri.IsHexDigit(c)) ||
                FxDay < 1 || FxDay > 10000000 || Currency < 0 || Currency > 2 ||
                !(GoldRate >= 0.00001 && GoldRate <= 10000 && HomeRate >= 0.00001 && HomeRate <= 10000) ||
                !WorldPortCatalog.TryGetPort(Port, out var port) || port.Region != Currency ||
                !VesselCatalogService.Default.TryGetVessel(Scene, out var hull) ||
                hull.IsHouse || !hull.IsPurchasable || hull.Region != Currency ||
                Price <= 0 || Price != Version1ReferencePrice(Scene)) return false;
            var berths = VesselSpawnService.GetPortPierBerths(Port);
            if (Berth < 0 || Berth >= berths.Length) return false;
            home = berths[Berth];
            // EO Rules.RentalValue, RentalDeposit and RentalDaily. The order and
            // double precision are significant for midpoint prices.
            double value = Price / GoldRate * HomeRate;
            return Deposit > 0 && Deposit <= 100000000 && Daily > 0 && Daily <= 5000000 &&
                Deposit == Math.Round(0.2 * value, MidpointRounding.ToEven) &&
                Daily == Math.Round(0.05 * value, MidpointRounding.ToEven);
        }
    }

    internal enum RentalChange : byte { Rent = 1, Collect = 2, Return = 3, Arrears = 4 }

    // One bounded, private checkpoint per surveyed scene. Keep a tombstone revision
    // after return so an old confirmation cannot reopen a lease after receipt expiry.
    internal sealed class RentalLease
    {
        internal RentalTariff124 Terms;
        internal Guid Payer, Crew, Vessel;
        internal ushort Boat;
        internal uint Revision;
        internal int Day, Charges;
        internal RentalChange Change;
        internal bool Active => Change != RentalChange.Return;
        internal RentalLease Copy() => (RentalLease)MemberwiseClone();
        internal string Key => Prefix + Terms.Scene.ToString(System.Globalization.CultureInfo.InvariantCulture);
        internal const int Size = 176;
        internal const string Prefix = "eo.rental.124.v1.";

        internal byte[] Encode()
        {
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write((byte)1); w.Write((byte)Change); w.Write(Revision);
                w.Write(Payer.ToByteArray()); w.Write(Crew.ToByteArray()); w.Write(Vessel.ToByteArray());
                w.Write(Boat); w.Write(Day); w.Write(Charges);
                w.Write(Terms.Scene); w.Write(Terms.Port); w.Write(Terms.Berth);
                w.Write(Terms.Currency); w.Write(Terms.Price); w.Write(Terms.FxDay);
                w.Write(Terms.GoldRate); w.Write(Terms.HomeRate);
                w.Write(Terms.Deposit); w.Write(Terms.Daily);
                w.Write(System.Text.Encoding.ASCII.GetBytes(Terms.SettingsDigest));
                return stream.ToArray();
            }
        }

        internal static RentalLease Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length != Size) throw new InvalidDataException("Invalid rental length.");
            using (var r = new BinaryReader(new MemoryStream(bytes, false)))
            {
                if (r.ReadByte() != 1) throw new InvalidDataException("Unknown rental version.");
                var row = new RentalLease
                {
                    Change = (RentalChange)r.ReadByte(), Revision = r.ReadUInt32(),
                    Payer = new Guid(r.ReadBytes(16)), Crew = new Guid(r.ReadBytes(16)), Vessel = new Guid(r.ReadBytes(16)),
                    Boat = r.ReadUInt16(), Day = r.ReadInt32(), Charges = r.ReadInt32(),
                    Terms = new RentalTariff124
                    {
                        Scene = r.ReadInt32(), Port = r.ReadInt32(), Berth = r.ReadInt32(),
                        Currency = r.ReadInt32(), Price = r.ReadInt32(), FxDay = r.ReadInt32(),
                        GoldRate = r.ReadDouble(), HomeRate = r.ReadDouble(),
                        Deposit = r.ReadInt32(), Daily = r.ReadInt32(),
                        SettingsDigest = System.Text.Encoding.ASCII.GetString(r.ReadBytes(64)),
                        // V1 has no game field: replay under its original surveyed
                        // rules even when a newer native build is known to the mod.
                        GameDigest = SailwindBuildProfile.Assembly102,
                        EconomyDigest = CargoPriceGridProvider.ReleasedEoDigest,
                    }
                };
                if (row.Revision == 0 || row.Payer == Guid.Empty || row.Crew == Guid.Empty || row.Vessel == Guid.Empty ||
                    row.Boat < WorldDatabase.FirstClonedBoatIndex || row.Day < row.Terms.FxDay || row.Day > 10000000 ||
                    row.Charges < 0 || 20L * row.Charges > row.Day - row.Terms.FxDay ||
                    !Enum.IsDefined(typeof(RentalChange), row.Change) || !row.Terms.Verified(out _))
                    throw new InvalidDataException("Invalid rental terms.");
                return row;
            }
        }
    }
}
