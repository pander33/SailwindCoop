using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public struct TradePurchaseLine
    {
        public Guid Author;
        public FishCatchMsg Item;
        public int CargoPort;
    }

    public struct TradeSaleLine
    {
        public Guid Author;
        public int Instance, Prefab;
    }

    public struct TradeMarketEffect
    {
        public short Port, Good;
        public float Supply, Traded;
    }

    /// <summary>A completed local trade, with one receipt for its cargo, public stock and shared funds.</summary>
    public sealed class TradePurchaseMsg : INetMessage
    {
        private const int MaxLines = 512;
        public Guid World, Trade;
        public bool BetterTradeBook;
        public TradePurchaseLine[] Purchases = Array.Empty<TradePurchaseLine>();
        public TradeSaleLine[] Sales = Array.Empty<TradeSaleLine>();
        public TradeMarketEffect[] Market = Array.Empty<TradeMarketEffect>();
        public int[] SharedWallet = Array.Empty<int>();
        public int[] PersonalWallet = Array.Empty<int>();
        internal bool PersonalWalletUnknown;
        // Network-only optional marker for a guest's exact item-backed payment.
        // Never set on the saved local profile or forward to a legacy leader.
        internal bool WalletBackedSale;
        private const byte WalletBackedSaleTag = 0xD9;

        internal TradePurchaseMsg ForWalletBackedSale(uint[] ids)
        {
            if (ids == null || ids.Length != Sales.Length) throw new ArgumentException("Missing sale identities.");
            var copy = (TradePurchaseMsg)MemberwiseClone();
            copy.Sales = (TradeSaleLine[])Sales.Clone();
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] == 0) throw new ArgumentException("Unbound sale identity.");
                // A legacy leader resolves Author *instead of* Instance. Its local
                // mapping must not override the server-assigned ID in this order.
                copy.Sales[i].Author = Guid.Empty;
                copy.Sales[i].Instance = checked((int)ids[i]);
            }
            copy.WalletBackedSale = true;
            return copy;
        }
        public EconomyDeltaMsg Overhaul;
        // Older versions appended this marker to Classic EO orders, and profiles may still hold them.
        // Nothing sets it now; a marked order is neither sent nor applied.
        public int ClassicCurrency = -1;
        public int ClassicCart = -1;
        public int ClassicOffice;
        public MsgType Type => MsgType.TradePurchase;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(World.ToByteArray());
            writer.Put(Trade.ToByteArray());
            writer.Put(BetterTradeBook);
            PutCount(writer, Purchases.Length);
            foreach (var line in Purchases)
            {
                writer.Put(line.Author.ToByteArray());
                line.Item.Serialize(writer);
                writer.Put(line.CargoPort);
            }
            PutCount(writer, Sales.Length);
            foreach (var line in Sales)
            {
                writer.Put(line.Author.ToByteArray());
                writer.Put(line.Instance);
                writer.Put(line.Prefab);
            }
            PutCount(writer, Market.Length);
            foreach (var effect in Market)
            {
                writer.Put(effect.Port);
                writer.Put(effect.Good);
                writer.Put(effect.Supply);
                writer.Put(effect.Traded);
            }
            if (SharedWallet.Length > byte.MaxValue) throw new InvalidDataException("too many trade currencies");
            writer.Put((byte)SharedWallet.Length);
            foreach (int value in SharedWallet) writer.Put(value);
            writer.Put(Overhaul != null);
            Overhaul?.Serialize(writer);
            if (PersonalWallet.Length > byte.MaxValue) throw new InvalidDataException("too many trade currencies");
            writer.Put((byte)PersonalWallet.Length);
            foreach (int value in PersonalWallet) writer.Put(value);
            if (ClassicCurrency != -1)
            {
                if (ClassicCurrency < 0 || ClassicCurrency > 3 || Overhaul == null)
                    throw new InvalidDataException("invalid Classic cargo currency");
                writer.Put((byte)(0xE0 | ClassicCurrency));
                writer.Put(ClassicCart);
                writer.Put(ClassicOffice);
            }
            if (WalletBackedSale)
            {
                if (!BetterTradeBook || Overhaul != null || ClassicCurrency != -1 || Purchases.Length != 0 ||
                    Sales.Length == 0) throw new InvalidDataException("Invalid wallet-backed native sale.");
                writer.Put(WalletBackedSaleTag);
            }
        }

        public void Deserialize(NetDataReader reader) => Read(reader, profile: false);

        internal void Read(NetDataReader reader, bool profile)
        {
            World = TradeSaleMsg.ReadId(reader);
            Trade = TradeSaleMsg.ReadId(reader);
            BetterTradeBook = reader.GetBool();
            Purchases = new TradePurchaseLine[Count(reader, 24)];
            for (int i = 0; i < Purchases.Length; i++)
            {
                var author = TradeSaleMsg.ReadId(reader);
                var item = new FishCatchMsg();
                item.Deserialize(reader);
                Purchases[i] = new TradePurchaseLine { Author = author, Item = item, CargoPort = reader.GetInt() };
            }
            Sales = new TradeSaleLine[Count(reader, 24)];
            for (int i = 0; i < Sales.Length; i++)
                Sales[i] = new TradeSaleLine
                {
                    Author = TradeSaleMsg.ReadId(reader), Instance = reader.GetInt(), Prefab = reader.GetInt(),
                };
            Market = new TradeMarketEffect[Count(reader, 12)];
            for (int i = 0; i < Market.Length; i++)
                Market[i] = new TradeMarketEffect
                {
                    Port = reader.GetShort(), Good = reader.GetShort(), Supply = reader.GetFloat(), Traded = reader.GetFloat(),
                };
            int currencies = reader.GetByte();
            if (currencies > reader.AvailableBytes / sizeof(int)) throw new InvalidDataException("truncated trade wallet");
            SharedWallet = new int[currencies];
            for (int i = 0; i < currencies; i++) SharedWallet[i] = reader.GetInt();
            if (reader.GetBool())
            {
                Overhaul = new EconomyDeltaMsg();
                Overhaul.Deserialize(reader);
            }
            if (profile && reader.AvailableBytes == 0)
            {
                PersonalWalletUnknown = SharedWallet.Length == 0;
                return; // Protocol 120 profile record.
            }
            int personal = reader.GetByte();
            if (personal > reader.AvailableBytes / sizeof(int)) throw new InvalidDataException("truncated personal trade wallet");
            PersonalWallet = new int[personal];
            for (int i = 0; i < personal; i++) PersonalWallet[i] = reader.GetInt();
            ClassicCurrency = -1;
            ClassicCart = -1;
            ClassicOffice = 0;
            WalletBackedSale = false;
            if (!profile && reader.AvailableBytes == 1)
            {
                if (reader.GetByte() != WalletBackedSaleTag || !BetterTradeBook || Overhaul != null ||
                    Purchases.Length != 0 || Sales.Length == 0) throw new InvalidDataException("Invalid wallet-backed native sale.");
                WalletBackedSale = true;
            }
            if (reader.AvailableBytes > (profile ? 1 : 0))
            {
                byte tag = reader.GetByte();
                if ((tag & 0xFC) != 0xE0 || Overhaul == null || reader.AvailableBytes != (profile ? 9 : 8))
                    throw new InvalidDataException("invalid Classic cargo order");
                ClassicCurrency = tag & 3;
                ClassicCart = reader.GetInt();
                ClassicOffice = reader.GetInt();
                if (ClassicCart < -1) throw new InvalidDataException("invalid Classic cargo carrier");
            }
            if (profile && reader.AvailableBytes != 0) PersonalWalletUnknown = reader.GetBool();
        }

        private static void PutCount(NetDataWriter writer, int count)
        {
            if (count > MaxLines) throw new InvalidDataException("too many trade lines");
            writer.Put((ushort)count);
        }

        private static int Count(NetDataReader reader, int minimumBytes)
        {
            int count = reader.GetUShort();
            if (count > MaxLines || count > reader.AvailableBytes / minimumBytes)
                throw new InvalidDataException("invalid trade line count");
            return count;
        }
    }
}
