using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One deliberately narrow grammar, shared by the .NET smoke tests and Unity/Mono.
    // Accept only the CLI's compact versioned field order. No reflection, recursive generic JSON
    // parsing, duplicate/unknown fields, CLR type names or arbitrary byte streams.
    internal sealed partial class PortableTransferReader
    {
        internal const int MaxBytes = 64 * 1024 * 1024 + 1024;
        private const string Prefix = "{\"format\":\"sailwind-world-transfer.v1\",\"mode\":\"world-only-partial\",\"payloadSha256\":\"";
        private const string PublicPrefix = "{\"format\":\"sailwind-world-transfer.v2\",\"mode\":\"world-only-partial\",\"payloadSha256\":\"";
        private const string OwnerPrefix = "{\"format\":\"sailwind-world-transfer.v2\",\"mode\":\"owner-copy\",\"payloadSha256\":\"";
        private const string Middle = "\",\"payload\":";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly string _json;
        private int _at;
        private readonly Dictionary<Guid, VesselRecord> _ships = new Dictionary<Guid, VesselRecord>();
        private readonly Dictionary<uint, ItemRecord> _items = new Dictionary<uint, ItemRecord>();
        internal readonly JoinBootstrapData Bootstrap = new JoinBootstrapData();
        internal readonly Dictionary<int, float[]> Markets = new Dictionary<int, float[]>();
        internal string Digest, MarketState;
        internal int ExcludedShips, ExcludedLinks, ExcludedItems;
        internal float[] Rates;
        internal long Generation;
        internal ulong ThroughOperationId;

        private PortableTransferReader(string json) { _json = json; }

        internal static PortableTransferReader Parse(byte[] bytes)
        {
            Require(bytes != null && bytes.Length > Prefix.Length + 64 && bytes.Length <= MaxBytes &&
                bytes[bytes.Length - 1] == (byte)'}', "Invalid transfer length/envelope.");
            string start = Encoding.ASCII.GetString(bytes, 0, Prefix.Length);
            string prefix = start.StartsWith(OwnerPrefix, StringComparison.Ordinal) ? OwnerPrefix :
                start == PublicPrefix ? PublicPrefix : Prefix;
            int offset = prefix.Length + 64 + Middle.Length;
            Require(bytes.Length > offset + 2, "Truncated transfer header.");
            string header = Encoding.ASCII.GetString(bytes, 0, offset);
            Require(header.StartsWith(prefix, StringComparison.Ordinal) && header.EndsWith(Middle, StringComparison.Ordinal),
                "Expected the original CLI transfer JSON.");
            string digest;
            using (var sha = SHA256.Create())
                digest = BitConverter.ToString(sha.ComputeHash(bytes, offset, bytes.Length - offset - 1)).Replace("-", "");
            Require(header == prefix + digest + Middle, "Transfer payload checksum mismatch.");
            try
            {
                var reader = new PortableTransferReader(StrictUtf8.GetString(bytes, offset, bytes.Length - offset - 1))
                    { Digest = digest, HasOwner = prefix == OwnerPrefix };
                if (prefix == Prefix) reader.ReadPayload(false);
                else reader.ReadV2();
                Require(reader._at == reader._json.Length, "Trailing transfer data.");
                return reader;
            }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 transfer.", e); }
        }

        private void ReadPayload(bool v2)
        {
            First("worldId"); Bootstrap.WorldId = WorldIdentity();
            Require(!string.IsNullOrWhiteSpace(Bootstrap.WorldId), "Missing world identity.");
            Next("worldEpoch"); Bootstrap.WorldEpoch = Unsigned();
            Next("sourceSchema"); Bootstrap.SchemaVersion = Int(1, v2 ? WorldDatabase.DurableCommandSchemaVersion : WorldDatabase.CurrentSchemaVersion);
            Next("checkpointGeneration"); Generation = (long)Unsigned(long.MaxValue);
            Next("checkpointTick"); Bootstrap.BaselineTick = (long)Unsigned(long.MaxValue);
            Next("throughOperationId"); ThroughOperationId = Unsigned();
            Require(Bootstrap.WorldEpoch != 0 && Generation > 0, "Invalid world generation.");
            Next("day"); Bootstrap.GameDay = Int(1, int.MaxValue - 1);
            Next("timeOfDay"); Bootstrap.TimeOfDay = Real(0, 24);
            Next("fx");
            if (!Take("null"))
            {
                First("FxDay"); Int(0, int.MaxValue);
                Next("Rates"); Rates = Many(4, () => Real(0.0001f, 1000000)).ToArray();
                Require(Rates.Length == 4, "Expected four vanilla FX rates.");
                Expect("}");
            }
            Next("ships"); Bootstrap.Vessels = Many(WorldDatabase.MaxVesselRecords, ReadShip);
            var indices = new HashSet<ushort>();
            var scenes = new HashSet<int>();
            foreach (var ship in Bootstrap.Vessels)
            {
                Require(ship.VesselId != Guid.Empty && !_ships.ContainsKey(ship.VesselId) && indices.Add(ship.BoatIndex) && scenes.Add(ship.PrefabIndex),
                    "Duplicate or empty vessel identity.");
                _ships.Add(ship.VesselId, ship);
            }
            Next("items"); Bootstrap.Items = Many(50000, ReadItem);
            foreach (var item in Bootstrap.Items)
            {
                Require(item.ItemId != 0 && !_items.ContainsKey(item.ItemId), "Duplicate or empty item identity.");
                _items.Add(item.ItemId, item);
            }
            foreach (var item in Bootstrap.Items) VesselFor(item);
            Next("markets");
            bool missing = Take("null");
            if (!missing)
            {
                Many(1024, () =>
                {
                    First("Port"); int port = Int(0, 1023);
                    Next("Supply"); float[] row = Many(1024, () => Real(-10000000, 10000000)).ToArray();
                    Require(row.Length > 0 && !Markets.ContainsKey(port), "Empty or duplicate market.");
                    Markets.Add(port, row);
                    Expect("}");
                    return port;
                });
            }
            Next("marketState"); MarketState = Quoted(120);
            Require(missing ? MarketState == "omitted: authoritative cargo ledger" ||
                MarketState == "omitted: no verified vanilla market snapshot" :
                MarketState == "saved vanilla market quantities, not a quote", "Inconsistent market coverage.");
            Next("omissions"); First("vesselsExcluded"); ExcludedShips = Int(0, int.MaxValue);
            Next("crossVesselMooringsExcluded"); ExcludedLinks = Int(0, int.MaxValue);
            Next("itemsExcluded"); ExcludedItems = Int(0, int.MaxValue);
            Next("domains"); var domains = Many(3, () => Quoted(180));
            if (HasOwner)
                Require(domains.Count == 3 && domains[0] == OwnerOmissions[0] && domains[1] == OwnerOmissions[1] &&
                    domains[2] == OwnerOmissions[2], "Unsupported owner transfer coverage.");
            else Require(domains.Count == 3 &&
                domains[0] == "profiles, wallets, ownership, houses, private items, missions and contracts" &&
                domains[1] == "mods, custom rigs, plugin files, scene props, chart drawings, logs and receipts" &&
                domains[2] == "vessel control transients, weather, event and shelf state, item extras and scene metadata",
                "Unsupported transfer coverage.");
            Expect("}}");
        }

        private VesselRecord ReadShip()
        {
            var v = new VesselRecord();
            First("VesselId"); v.VesselId = Id();
            Next("BoatIndex"); v.BoatIndex = (ushort)Int(1, HasOwner ? 65400 : WorldDatabase.FirstClonedBoatIndex - 1);
            Next("PrefabIndex"); v.PrefabIndex = Int(1, WorldDatabase.FirstClonedBoatIndex - 1);
            Require(HasOwner || !v.IsDynamicClone, "A cloned vessel in a world-only transfer.");
            // A ship that only a mod lists stays a ship.
            Require(!VesselCatalogService.Default.TryGetVessel(v.PrefabIndex, out var hull) || !hull.IsHouse, "A house is not a vessel.");
            Next("realPosition"); v.RealPos = Point();
            Next("orientation"); v.Rot = Rotation();
            Next("AnchorSet"); v.AnchorSet = Bool();
            Next("AnchorLength"); v.AnchorLength = Real(0, 1.05f);
            Next("HullDamage"); v.HullDamage = Real(0, 100000);
            Next("WaterLevel"); v.WaterLevel = Real(0, 100000);
            Next("Oakum"); v.Oakum = Real(0, 100000);
            Next("PartLayout"); v.PartLayout = Many(256, () => Int(0, 4096)).ToArray();
            Next("HullColors"); v.HullColors = Many(5, () => Int(-1, 255)).ToArray();
            Require(v.HullColors.Length == 0 || v.HullColors.Length == 5, "Invalid hull colors.");
            Next("HasCustomRig"); v.HasCustomRig = Bool();
            Next("sails"); v.Sails = Many(256, () =>
            {
                var sail = new NetSailConfiguration();
                First("Prefab"); sail.Prefab = Int(0, 65535);
                Next("Mast"); sail.Mast = Int(0, 255);
                Next("Color"); sail.Color = Int(0, 255);
                Next("Height"); sail.Height = Real(-1000, 1000);
                Next("MinAngle"); sail.MinAngle = Real(-360, 360);
                Next("MaxAngle"); sail.MaxAngle = Real(-360, 360);
                Next("Health"); sail.Health = Real(0, 100000);
                Next("ScaleY"); sail.ScaleY = Real(0.001f, 100);
                Next("ScaleZ"); sail.ScaleZ = Real(0.001f, 100);
                Expect("}");
                return sail;
            }).ToArray();
            var seen = new HashSet<byte>();
            Next("dockMoorings"); v.Moorings = Many(256, () =>
            {
                var link = new MooringLinkDto { IsActive = true };
                First("MooringIndex"); link.MooringIndex = (byte)Int(0, 255);
                // The authority writes a signed stable hash (including negative Int32 values), never a native array slot.
                Next("TargetDockId"); link.TargetDockId = Int(int.MinValue, int.MaxValue);
                Next("SpringLength"); link.SpringLength = Real(0, 120);
                Next("target"); link.TargetRealPos = Point();
                Require(seen.Add(link.MooringIndex), "Duplicate dock rope.");
                Expect("}");
                return link;
            });
            Expect("}");
            return v;
        }

        private ItemRecord ReadItem()
        {
            var item = new ItemRecord();
            First("ItemId"); item.ItemId = (uint)Unsigned(int.MaxValue);
            Next("PrefabIndex"); item.PrefabIndex = Int(0, 65535);
            // Public handoffs omit personal item extras and keep their original cargo-only scope.
            Require(PortableItemCatalog103.ItemType(item.PrefabIndex) != null &&
                (HasOwner || PortableItemCatalog103.IsMissionGood(item.PrefabIndex)), "Unknown item prefab.");
            Next("Placement"); item.Placement = (ItemPlacementKind)Int(0, HasOwner ? 4 : 2);
            Require(item.Placement != ItemPlacementKind.Fixture, "Native fixture data is not portable.");
            Next("VesselId"); item.VesselId = Id();
            Next("ParentItemId"); item.ParentItemId = (uint)Unsigned(int.MaxValue);
            Next("position"); item.LocalPos = Point();
            Next("orientation"); item.LocalRot = Rotation();
            Next("Nailed"); item.Nailed = Bool();
            Next("Health"); item.Health = Real(0, 1000000);
            Next("Amount"); item.Amount = Real(0, 1000000);
            Next("IsSold"); item.IsSold = Bool();
            Next("DaysInStorage"); item.DaysInStorage = Int(-1, int.MaxValue);
            Expect("}");
            return item;
        }

        internal VesselRecord VesselFor(ItemRecord item)
        {
            ItemRecord current = item;
            for (int depth = 0; depth < 16; depth++)
            {
                if (current.Placement == ItemPlacementKind.Container)
                {
                    Require(_items.TryGetValue(current.ParentItemId, out current) &&
                        PortableItemCatalog103.IsCrate(current.PrefabIndex),
                        "Missing or invalid container.");
                    continue;
                }
                Require(current.ParentItemId == 0 && (item.VesselId == Guid.Empty || item.VesselId == current.VesselId),
                    "Inconsistent item parent.");
                if (HasOwner && current == item && item.Placement == ItemPlacementKind.PlayerBelt &&
                    current.VesselId == Guid.Empty && !item.Nailed && item.IsSold) return null;
                if (current.Placement == ItemPlacementKind.WorldShore && current.VesselId == Guid.Empty) return null;
                if (current.Placement == ItemPlacementKind.VesselDeck && _ships.TryGetValue(current.VesselId, out var vessel))
                    return vessel;
                throw new InvalidDataException("Invalid item vessel.");
            }
            throw new InvalidDataException("Cyclic or too deeply nested container.");
        }

        private static void Require(bool ok, string error)
        {
            if (!ok) throw new InvalidDataException(error);
        }

        private bool Take(string token)
        {
            if (_json.Length - _at < token.Length || string.CompareOrdinal(_json, _at, token, 0, token.Length) != 0)
                return false;
            _at += token.Length;
            return true;
        }

        private void Expect(string token)
        {
            if (!Take(token)) throw new InvalidDataException("Unsupported transfer field at " + _at + ": expected " + token);
        }

        private void First(string field) => Expect("{\"" + field + "\":");
        private void Next(string field) => Expect(",\"" + field + "\":");
        private bool Bool() { if (Take("true")) return true; Expect("false"); return false; }

        private string Quoted(int limit)
        {
            Expect("\"");
            int start = _at;
            while (_at < _json.Length && _json[_at] != '"')
            {
                Require(_at - start < limit && _json[_at] >= ' ' && _json[_at] != '\\', "Unsupported string in transfer.");
                _at++;
            }
            string value = _json.Substring(start, _at - start);
            Expect("\"");
            return value;
        }

        // System.Text.Json escapes non-ASCII and HTML-sensitive characters in world IDs.
        // Consume only one bounded JSON string; do not invoke a generic recursive JSON parser.
        private string WorldIdentity()
        {
            Expect("\"");
            var value = new StringBuilder();
            while (!Take("\""))
            {
                Require(_at < _json.Length && value.Length < 512, "Invalid or oversized world identity.");
                char c = _json[_at++];
                if (c == '\\')
                {
                    if (Take("u"))
                    {
                        if (_json.Length - _at < 4 || !ushort.TryParse(_json.Substring(_at, 4),
                            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code))
                            throw new InvalidDataException("Invalid world identity escape.");
                        c = (char)code;
                        _at += 4;
                    }
                    else if (!Take("\\")) throw new InvalidDataException("Invalid world identity escape.");
                }
                Require(!char.IsControl(c), "Invalid world identity.");
                value.Append(c);
            }
            string id = value.ToString();
            try { StrictUtf8.GetByteCount(id); }
            catch (EncoderFallbackException e) { throw new InvalidDataException("Invalid world identity.", e); }
            return id;
        }

        private Guid Id()
        {
            if (Guid.TryParseExact(Quoted(36), "D", out var id)) return id;
            throw new InvalidDataException("Invalid transfer GUID.");
        }

        private List<T> Many<T>(int max, Func<T> read)
        {
            var values = new List<T>();
            Expect("[");
            if (!Take("]"))
            {
                do
                {
                    Require(values.Count < max, "Too many transfer entries.");
                    values.Add(read());
                } while (Take(","));
                Expect("]");
            }
            return values;
        }

        private bool Digit => _at < _json.Length && _json[_at] >= '0' && _json[_at] <= '9';
        private void Digits()
        {
            Require(Digit, "Expected number.");
            int start = _at;
            while (Digit && _at - start < 24) _at++;
            Require(!Digit, "Number too long.");
        }

        private string Number(bool floating)
        {
            int start = _at;
            Take("-");
            if (!Take("0")) Digits();
            if (floating)
            {
                if (Take(".")) Digits();
                if (Take("E") || Take("e")) { if (!Take("-")) Take("+"); Digits(); }
            }
            return _json.Substring(start, _at - start);
        }

        private ulong Unsigned(ulong max = ulong.MaxValue)
        {
            if (ulong.TryParse(Number(false), NumberStyles.None, CultureInfo.InvariantCulture, out ulong n) && n <= max)
                return n;
            throw new InvalidDataException("Invalid unsigned transfer value.");
        }

        private int Int(int min, int max)
        {
            if (int.TryParse(Number(false), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n)
                && n >= min && n <= max) return n;
            throw new InvalidDataException("Invalid transfer index or count.");
        }

        private float Real(float min, float max)
        {
            if (float.TryParse(Number(true), NumberStyles.Float, CultureInfo.InvariantCulture, out float n)
                && n >= min && n <= max) return n;
            throw new InvalidDataException("Invalid transfer coordinate or value.");
        }

        private Vector3 Point()
        {
            Expect("["); float x = Real(-1000000, 1000000);
            Expect(","); float y = Real(-10000, 10000);
            Expect(","); float z = Real(-1000000, 1000000);
            Expect("]");
            return new Vector3(x, y, z);
        }

        private Quaternion Rotation()
        {
            Expect("["); float x = Real(-1.001f, 1.001f);
            Expect(","); float y = Real(-1.001f, 1.001f);
            Expect(","); float z = Real(-1.001f, 1.001f);
            Expect(","); float w = Real(-1.001f, 1.001f);
            Expect("]");
            Require(Math.Abs(x*x + y*y + z*z + w*w - 1f) < 0.002f, "Invalid transfer rotation.");
            return new Quaternion(x, y, z, w);
        }
    }
}
