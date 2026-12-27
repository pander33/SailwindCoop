using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // EO office wage payment identifies one existing debt; never a free-form wallet amount.
    internal readonly struct OfficeWagesRequest
    {
        internal readonly ushort House;
        internal readonly int Day, Since, Amount, Currency;
        internal const ModFeatures Feature = ModFeatures.EconomyOfficeActions124;

        internal OfficeWagesRequest(ushort house, int day, int since, int amount, int currency)
        {
            House = house; Day = day; Since = since; Amount = amount; Currency = currency;
        }

        // EO stores the first unpaid day plus one, so a debt made this midnight has Since = Day + 1.
        internal bool Valid => House != 0 && Day >= 0 && Since >= 0 && Since - 1 <= Day &&
            Amount > 0 && Currency >= 0 && Currency < EconomyStateMsg.MaxClassicFeeAccounts;

        internal OfficeWagesRequest OnDay(int day) => new OfficeWagesRequest(House, day, Since, Amount, Currency);

        internal bool CanPay(OfficeWagesRequest current, int treasury) =>
            Valid && House == current.House && Day == current.Day && Since == current.Since &&
            Amount == current.Amount && Currency == current.Currency && treasury >= current.Amount;

        internal WorldAdminEnvelopeMsg Encode()
        {
            var w = new NetDataWriter();
            w.Put(House); w.Put(Day); w.Put(Since); w.Put(Amount); w.Put(Currency);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.EconomyOfficePayWages, Payload = w.CopyData() };
        }

        internal static bool TryRead(WorldAdminEnvelopeMsg msg, out OfficeWagesRequest value)
        {
            value = default;
            if (msg == null || msg.SubType != (ushort)WorldAdminSubType.EconomyOfficePayWages || msg.Payload?.Length != 18) return false;
            var r = new NetDataReader(msg.Payload);
            value = new OfficeWagesRequest(r.GetUShort(), r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt());
            return value.Valid;
        }
    }
}
