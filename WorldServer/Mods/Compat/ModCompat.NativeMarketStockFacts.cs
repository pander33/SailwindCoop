using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // This is the stock half of a future authoritative checkout, not a quote
        // provider. Call only with independently authorized terms, and write the
        // facts inside the SAME WAL operation as the wallet, item and receipt.
        // No packet handler, dispatch flag, debit, or market mutation here.
        internal sealed class NativeMarketStockFacts
        {
            private const byte Version = 1;
            private const int HashBytes = 32, EncodedBytes = 61;
            private ulong _epoch, _revision;
            private int _day;
            private short _port, _good;
            private int _quantity;
            private byte[] _basisHash;

            internal byte[] Encode()
            {
                using var buffer = new MemoryStream(EncodedBytes);
                using var w = new BinaryWriter(buffer);
                w.Write(Version); w.Write(_epoch); w.Write(_revision); w.Write(_day);
                w.Write(_port); w.Write(_good); w.Write(_quantity); w.Write(_basisHash);
                return buffer.ToArray();
            }

            internal static NativeMarketStockFacts Decode(byte[] raw)
            {
                if (raw?.Length != EncodedBytes) throw new InvalidDataException("Invalid market stock facts size.");
                using var r = new BinaryReader(new MemoryStream(raw, writable: false));
                if (r.ReadByte() != Version) throw new InvalidDataException("Unknown market stock facts version.");
                var result = new NativeMarketStockFacts
                {
                    _epoch = r.ReadUInt64(), _revision = r.ReadUInt64(), _day = r.ReadInt32(),
                    _port = r.ReadInt16(), _good = r.ReadInt16(), _quantity = r.ReadInt32(),
                    _basisHash = r.ReadBytes(HashBytes),
                };
                if (!result.Bounds()) throw new InvalidDataException("Invalid market stock facts.");
                return result;
            }

            private bool Bounds() => _epoch != 0 && _revision != 0 && _revision < ulong.MaxValue && _day >= 0 &&
                _port >= 0 && _good > 0 && _good < EconomyStateMsg.MaxGoods && _quantity > 0 && _quantity <= CargoTxWire.NativeLimit;

            internal static NativeMarketStockFacts Prepare(WorldDatabase db, NativeMarketQuoteBasis basis)
            {
                var result = new NativeMarketStockFacts
                {
                    _epoch = basis.Epoch, _revision = basis.Revision, _day = basis.Day, _port = basis.Port, _good = basis.Good,
                    _quantity = basis.Quantity, _basisHash = (byte[])basis.Hash.Clone(),
                };
                return result.Bounds() && result.TryStage(db, out _) ? result : null;
            }

            internal static byte[] Digest(byte[] bytes)
            {
                using var sha = SHA256.Create();
                return sha.ComputeHash(bytes);
            }

            // Replay works before the coordinator is constructed. Never repair
            // a missing basis by re-pricing from telemetry or a newer checkpoint.
            // At live commit the exact basis must already be durable (checkpoint
            // or observation WAL). A mismatch leaves every domain untouched.
            internal bool TryStage(WorldDatabase db, out byte[] replacement)
            {
                replacement = null;
                if (!Bounds() || db.WorldEpoch != _epoch ||
                    !db.Sidecars.TryGetValue(SidecarMarket, out var raw) || raw == null ||
                    !_basisHash.SequenceEqual(Digest(raw))) return false;
                try
                {
                    using var r = new BinaryReader(new MemoryStream(raw, writable: false));
                    if (r.ReadUInt32() != SidecarMagic) return false;
                    int len = ReadBoundedCount(r, 2 * 1024 * 1024);
                    var body = new NetDataReader(r.ReadBytes(len));
                    var state = new EconomyStateMsg();
                    state.ReadState(body);
                    if (body.AvailableBytes != 0 || !ValidateEconomyStateMsg(state) || state.VanillaStock ||
                        !state.HasFx || state.FxDay != _day || !IsValidPositiveRates(state.Smooth)) return false;
                    var row = state.Ports.SingleOrDefault(p => p.Port == _port);
                    if (row.Supply == null || _good >= row.Supply.Length) return false;
                    float before = row.Supply[_good];
                    double next = (double)before - _quantity;
                    // Large or awkward float values must not produce a no-op
                    // or round into a different unit count during replay.
                    if (!(next >= 0) || next != (float)next) return false;
                    row.Supply[_good] = (float)next;
                    long pressureAt = r.BaseStream.Position;
                    for (int i = 0; i < 8; i++) if (!IsFinite(r.ReadDouble())) return false;
                    if (r.ReadUInt32() != MarketRevisionFooter || r.ReadUInt64() != _revision) return false;
                    long continuationAt = r.BaseStream.Position;
                    byte marker = r.ReadByte();
                    byte[] fleet = null;
                    if (marker == EconomyStateMsg.PairedFleetMarker)
                    {
                        int size = ReadBoundedCount(r, EoTraderFleetMsg.MaxPayload);
                        fleet = r.ReadBytes(size);
                        if (fleet.Length != size) return false;
                    }
                    else if (marker != EoMarketContinuation.Marker) return false;
                    int clockSize = ReadBoundedCount(r, 64 * 1024);
                    if (r.BaseStream.Length - r.BaseStream.Position != clockSize) return false;
                    var clock = EoMarketContinuation.Read(new NetDataReader(r.ReadBytes(clockSize)));
                    if (!clock.IsValid(state) || !EoMarketContinuation.ValidSettings(clock.SettingsSha256) ||
                        !clock.Clocks.Any(c => c.Port == _port) ||
                        (fleet != null && !EoTraderFleetState.Decode(fleet).Covers(clock))) return false;
                    var result = new NetDataWriter();
                    state.WriteState(result);
                    if (result.Length != len) return false;
                    using var output = new MemoryStream(raw.Length);
                    using var w = new BinaryWriter(output);
                    w.Write(SidecarMagic); w.Write(len); w.Write(result.Data, 0, len);
                    w.Write(raw, (int)pressureAt, 8 * sizeof(double));
                    w.Write(MarketRevisionFooter); w.Write(_revision + 1);
                    w.Write(raw, (int)continuationAt, raw.Length - (int)continuationAt);
                    replacement = output.ToArray();
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is InvalidOperationException ||
                    ex is ArgumentException || ex is IndexOutOfRangeException || ex is OverflowException || ex is FormatException)
                {
                    return false;
                }
            }
        }

        // The challenge basis is internal and short-lived. It is not a
        // price, and never derives from MarketQuotesMsg display telemetry.
        internal sealed class NativeMarketQuoteBasis
        {
            internal readonly ulong Epoch, Revision;
            internal readonly uint Authority;
            internal readonly Guid Lease;
            internal readonly int Day, Quantity;
            internal readonly short Port, Good;
            internal readonly string Settings;
            internal readonly byte[] Hash;

            internal NativeMarketQuoteBasis(ulong epoch, ulong revision, uint authority, Guid lease,
                int day, short port, short good, int quantity, string settings, byte[] hash)
            {
                Epoch = epoch; Revision = revision; Authority = authority; Lease = lease;
                Day = day; Port = port; Good = good; Quantity = quantity; Settings = settings; Hash = hash;
            }
        }

        internal NativeMarketQuoteBasis CaptureNativeMarketQuoteBasis(ulong revision, short port, short good, int quantity)
        {
            if (_eoFleetInvalid || CargoPriceGridActive || !_hasMarket || _marketVanillaStock || _marketContinuation == null ||
                _primaryEconomyNetId == 0 || _marketRevision != revision || _marketFxDay != _db.GameDay ||
                !EoMarketContinuation.ValidSettings(_marketContinuation.SettingsSha256) ||
                !_db.Sidecars.TryGetValue(SidecarMarket, out var raw) || raw == null ||
                !_marketPorts.TryGetValue(port, out var stock) || stock.Supply == null || good <= 0 ||
                good >= stock.Supply.Length || quantity <= 0 || quantity > CargoTxWire.NativeLimit || stock.Supply[good] < quantity)
                return null;
            return new NativeMarketQuoteBasis(_db.WorldEpoch, revision, _primaryEconomyNetId, _fleetWriterLease,
                _marketFxDay, port, good, quantity, _marketContinuation.SettingsSha256, NativeMarketStockFacts.Digest(raw));
        }

        // Must run under the server transaction boundary after independently
        // certifying the issuer and exact price. Does not spend anything yet.
        internal NativeMarketStockFacts PrepareNativeMarketStock(NativeMarketQuoteBasis basis, ModCompatSenderContext issuer)
        {
            if (basis == null || issuer == null || !issuer.IsPlaying || !issuer.IsBubbleLeader || !IsEconomyAuthoritySender(issuer) ||
                (issuer.ModFeatures & ModFeatures.EoMarketContinuation124) == 0 ||
                issuer.EoMarketSettings != basis.Settings || basis.Authority != _primaryEconomyNetId ||
                basis.Lease != _fleetWriterLease || _eoFleetInvalid || CargoPriceGridActive ||
                _marketContinuation?.SettingsSha256 != basis.Settings ||
                _marketRevision != basis.Revision || _marketFxDay != basis.Day || _db.GameDay != basis.Day)
                return null;
            return NativeMarketStockFacts.Prepare(_db, basis);
        }
    }
}
