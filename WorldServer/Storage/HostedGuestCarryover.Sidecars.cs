using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static partial class HostedGuestCarryover
    {
        private const uint CompatMagic = 0x534D4331u; // "SMC1"
        private const int MaxCompatRows = 4096;
        private const string FreightPrefix = "freight:v1:", CreditKey = "cargo.v1.credit", CreditCargoKey = "cargo.v1.pricegrid.items",
            LoanKey = "compat:owner_bound_cargo.v1", LurePrefix = "bf_lure_v1_", StarterBeltPrefix = "world.content.v1.starter-belt.";

        // Facts of the old world only, or state of the world which the slot gives. Everything else is reported.
        private static readonly string[] LeftByRule =
        {
            "embedded:", HostCrewRecord.Key, HostLeftBehind.SidecarKey, SidecarKey, "vanilla", "wst8_", "world_", "world.content.",
            "legacy.character.", "legacy-native-freight-detached:", "mission-accept-fence:", "mission-history:", "admin.workbench.", AdminItemTrash.Key, WorldPrefabAuthority.Key,
            "mod_ops_v1_", "bf_seal_v1_", "atomic-", "dice", "cargo.v1.", "carrier.v1.", "eo.", "native-shelf:", "native-mushroom:",
            "item:cargo_storage_calendar.", CargoCarrierOwnership.SidecarKey, "coop.guide.", FreightPrefix, LoanKey,
            "compat:pinned_caps", "compat:catalog_overrides_pin", "compat:native_catalog_v1:", "compat:climate", "compat:market",
            "compat:economicevents", "compat:encounters", "compat:fishingboats", "compat:sealife", "compat:betterports", "compat:vittles",
            "compat:leopard", "compat:officestate", "compat:playerhome", "compat:tarps", "compat:hammock-save-incomplete",
        };

        // Copies one row and answers whether it is kept. A row of the old world is translated on the way.
        private delegate bool CopyRow(BinaryReader from, BinaryWriter to, bool old);

        private static void RequireSameContent(WorldDatabase fresh, WorldDatabase old, uint[] items)
        {
            if (SameSidecar(fresh, old, WorldContentCatalog.PinKey)) return;
            foreach (uint id in items)
                if (old.Items[id].PrefabIndex >= ModConsumable.FirstWorldContentPrefab && old.Items[id].PrefabIndex <= short.MaxValue)
                    throw new InvalidDataException("An item of the guests needs the added content that the previous hosted world used.");
        }

        private static bool SameSidecar(WorldDatabase a, WorldDatabase b, string key)
        {
            bool first = a.Sidecars.TryGetValue(key, out var x), second = b.Sidecars.TryGetValue(key, out var y);
            return first == second && (!first || x != null && y != null && x.SequenceEqual(y));
        }

        private static void CarrySidecars(Work w)
        {
            var handled = new HashSet<string>(StringComparer.Ordinal);
            void Carry(string key, Action carry)
            {
                handled.Add(key);
                if (!w.Old.Sidecars.ContainsKey(key)) return;
                w.Fresh.Sidecars.TryGetValue(key, out var before);
                try { carry(); }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException || e is IndexOutOfRangeException)
                {
                    // One damaged record of a mod costs that record, like in the mod's own loader.
                    if (before == null) w.Fresh.Sidecars.Remove(key);
                    else w.Fresh.Sidecars[key] = before;
                    w.Report.LeftOutSidecars.Add(key);
                }
            }
            void Rows(string key, params CopyRow[] sections) => Carry(key, () => MergeRows(w, key, sections));

            Rows(ServerModCompatCoordinator.SidecarAlarmClock, (r, o, old) =>
            {
                bool keep = CopyItem(w, r, o, old);
                o.Write(r.ReadInt32()); o.Write(r.ReadInt32()); o.Write(r.ReadBoolean()); o.Write(r.ReadDouble()); o.Write(r.ReadUInt32());
                return keep;
            });
            Rows(ServerModCompatCoordinator.SidecarSoupMug, (r, o, old) =>
            {
                bool keep = CopyItem(w, r, o, old);
                CopyFloats(r, o, 5);
                return keep;
            });
            Rows(ServerModCompatCoordinator.SidecarItemDetails, (r, o, old) =>
            {
                bool keep = CopyItem(w, r, o, old);
                o.Write(r.ReadString()); o.Write(r.ReadByte());
                return keep;
            });
            Rows(ServerModCompatCoordinator.SidecarKeepsakes, (r, o, old) =>
            {
                bool rack = CopyItem(w, r, o, old);
                o.Write(r.ReadSByte());
                bool item = CopyItem(w, r, o, old, noneAllowed: true);
                o.Write(r.ReadBoolean());
                return rack && item;
            }, (r, o, old) =>
            {
                bool keep = CopyItem(w, r, o, old);
                o.Write(r.ReadBoolean());
                return keep;
            }, (r, o, old) =>
            {
                o.Write(r.ReadInt32()); CopyFloats(r, o, 3);
                return !old; // treasures are state of the world
            });
            Rows(ServerModCompatCoordinator.SidecarHooksHangMore, (r, o, old) =>
            {
                o.Write(r.ReadByte()); o.Write(r.ReadBoolean());
                ushort boat = r.ReadUInt16();
                bool known = !old || boat == 0 || boat == ushort.MaxValue || w.BoatIndex.TryGetValue(boat, out boat);
                o.Write(boat);
                bool hook = CopyItem(w, r, o, old);
                o.Write(r.ReadInt32());
                bool item = CopyItem(w, r, o, old, noneAllowed: true);
                o.Write(r.ReadInt32());
                return known && hook && item;
            });
            Rows(ServerModCompatCoordinator.SidecarBoatColors, (r, o, old) =>
            {
                bool keep = CopyBoatKey(w, r, o, old);
                CopyFloats(r, o, 4);
                return keep;
            });
            Rows(ServerModCompatCoordinator.SidecarSailPaint, (r, o, old) =>
            {
                bool keep = CopyBoatKey(w, r, o, old);
                o.Write(r.ReadString());
                return keep;
            });
            Rows(ServerModCompatCoordinator.SidecarSailDamage, (r, o, old) =>
            {
                bool keep = CopyBoatKey(w, r, o, old);
                CopyFloats(r, o, SailDamageEntry.ValueCount);
                return keep;
            });
            // Both are saved by the lasting id of the boat, which a carried boat keeps.
            foreach (string key in new[] { ServerModCompatCoordinator.StableTarps, ServerModCompatCoordinator.StableTarpTombstones })
                Rows(key, (r, o, old) =>
                {
                    bool keep = CopyCarriedBoat(w, r, o, old);
                    o.Write(r.ReadBoolean()); o.Write(r.ReadString());
                    return keep;
                });
            Carry(ServerModCompatCoordinator.StablePets, () => MergeRows(w, ServerModCompatCoordinator.StablePets, new CopyRow[] { (r, o, old) =>
            {
                bool keep = CopyCarriedBoat(w, r, o, old);
                CopyBlob(r, o);
                return keep;
            } }, tail: (r, o) => { if (r == null) o.Write(0); else CopyBlob(r, o); }));
            handled.Add(ServerModCompatCoordinator.SidecarPet); // replaced by the record above and ignored by the server
            Carry(ServerModCompatCoordinator.SidecarClothesline, () => CarryClothesline(w));
            Carry(ServerModCompatCoordinator.SidecarPaintings, () => CarryPaintings(w));
            Carry(HammockSaveLedger.Key, () => CarryHammocks(w));
            Carry(DurableChartCheckpoint.Sidecar, () => CarryCharts(w));
            Carry(ModStateStore.SidecarKey, () => CarryModState(w));
            VittlesNativeSave.PreserveCarryoverMarker(w.Fresh,w.Old,w.ItemIds);

            CarryDebts(w);
            handled.Add(ServerModCompatCoordinator.SidecarFinancedCargo);
            CarryFreight(w);
            foreach (string key in w.Old.Sidecars.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (handled.Contains(key)) continue;
                if (CoopGuideScrollPolicy.IsReservedSidecar(key) || key.StartsWith(StarterBeltPrefix, StringComparison.Ordinal))
                    CarryIssuedItem(w, key);
                else if (key.StartsWith(LurePrefix, StringComparison.Ordinal))
                {
                    // The record holds receipts and the lure together and needs a layout which the new world does not have yet.
                    if (!w.Report.LeftOutSidecars.Contains(LurePrefix)) w.Report.LeftOutSidecars.Add(LurePrefix);
                }
                else if (!Array.Exists(LeftByRule, prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
                    w.Report.LeftOutSidecars.Add(key);
            }
        }

        // "Already issued": without it a returning guest would get the guide or the starter goods again.
        private static void CarryIssuedItem(Work w, string key)
        {
            int dot = key.LastIndexOf('.');
            if (!Guid.TryParseExact(key.Substring(dot + 1), "N", out Guid player) || !w.Carried.Contains(player)) return;
            byte[] bytes = w.Old.Sidecars[key];
            uint next = 0u;
            if (bytes != null && bytes.Length == 4) w.ItemIds.TryGetValue(BitConverter.ToUInt32(bytes, 0), out next);
            w.Fresh.Sidecars[key] = BitConverter.GetBytes(next);
        }

        private static void MergeRows(Work w, string key, CopyRow[] sections, Action<BinaryReader, BinaryWriter> tail = null)
        {
            var rows = sections.Select(_ => new List<byte[]>()).ToArray();
            byte[] end = null;
            int added = 0;
            foreach (bool old in new[] { false, true })
            {
                if (!(old ? w.Old : w.Fresh).Sidecars.TryGetValue(key, out byte[] bytes)) continue;
                using (var reader = OpenCompat(bytes))
                {
                    for (int s = 0; s < sections.Length; s++)
                        for (int left = ReadCount(reader); left > 0; left--)
                        {
                            bool keep = false;
                            byte[] row = Written(o => keep = sections[s](reader, o, old));
                            if (!keep) continue;
                            rows[s].Add(row);
                            if (old) added++;
                        }
                    if (tail != null && !old) end = Written(o => tail(reader, o));
                }
            }
            if (added == 0) return;
            if (rows.Any(list => list.Count > MaxCompatRows)) throw new InvalidDataException("Too many rows.");
            w.Fresh.Sidecars[key] = Written(o =>
            {
                o.Write(CompatMagic);
                foreach (var list in rows)
                {
                    o.Write(list.Count);
                    foreach (byte[] row in list) o.Write(row);
                }
                if (tail == null) return;
                if (end != null) o.Write(end);
                else tail(null, o);
            });
        }

        private static byte[] Written(Action<BinaryWriter> write)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                write(writer);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static BinaryReader OpenCompat(byte[] bytes)
        {
            var reader = new BinaryReader(new MemoryStream(bytes ?? Array.Empty<byte>(), false), Encoding.UTF8);
            if (reader.ReadUInt32() != CompatMagic) throw new InvalidDataException("Unknown record.");
            return reader;
        }

        private static int ReadCount(BinaryReader reader, int max = MaxCompatRows)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > max) throw new InvalidDataException("Invalid count.");
            return count;
        }

        private static byte[] ReadExact(BinaryReader reader, int length)
        {
            byte[] bytes = reader.ReadBytes(length);
            if (length < 0 || bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }

        private static void CopyBlob(BinaryReader r, BinaryWriter o)
        {
            byte[] bytes = ReadExact(r, r.ReadInt32());
            o.Write(bytes.Length);
            o.Write(bytes);
        }

        private static void CopyFloats(BinaryReader r, BinaryWriter o, int count)
        {
            for (int i = 0; i < count; i++) o.Write(r.ReadSingle());
        }

        private static bool CopyItem(Work w, BinaryReader r, BinaryWriter o, bool old, bool noneAllowed = false)
        {
            uint id = r.ReadUInt32(), next = id;
            bool keep = !old || noneAllowed && id == 0u || w.ItemIds.TryGetValue(id, out next);
            o.Write(next);
            return keep;
        }

        private static bool CopyCarriedBoat(Work w, BinaryReader r, BinaryWriter o, bool old)
        {
            var id = new Guid(ReadExact(r, 16));
            o.Write(id.ToByteArray());
            return !old || w.CarriedBoats.Contains(id);
        }

        private static bool CopyBoatKey(Work w, BinaryReader r, BinaryWriter o, bool old)
        {
            string key = r.ReadString();
            bool keep = !old || TryTranslateBoatKey(w, key, out key);
            o.Write(key);
            return keep;
        }

        private static bool TryTranslateBoatKey(Work w, string key, out string translated)
        {
            translated = key;
            // Vessel IDs do not change when a ship is carried over.
            if (ServerModCompatCoordinator.TryReadVesselKey(key, out Guid vessel)) return w.CarriedBoats.Contains(vessel);
            if (!ServerModCompatCoordinator.TryFindBoatNumber(key, out int start, out int end, out ushort old) ||
                !w.BoatIndex.TryGetValue(old, out ushort index) ||
                !w.CarriedBoats.Contains(w.Fresh.VesselByBoatIndex[index])) return false;
            translated = key.Substring(0, start) + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + key.Substring(end);
            return true;
        }

        private static void CarryClothesline(Work w)
        {
            const string key = ServerModCompatCoordinator.SidecarClothesline;
            var lines = new List<ClotheslineStateMsg.Line>();
            foreach (var db in new[] { w.Fresh, w.Old })
            {
                if (!db.Sidecars.TryGetValue(key, out byte[] bytes)) continue;
                var msg = new ClotheslineStateMsg();
                using (var reader = OpenCompat(bytes)) msg.Deserialize(new NetDataReader(ReadExact(reader, ReadCount(reader, 1024 * 1024))));
                foreach (var line in msg.Lines)
                {
                    if (db == w.Old)
                    {
                        if (!w.ItemIds.TryGetValue((uint)line.HookA, out uint a) || !w.ItemIds.TryGetValue((uint)line.HookB, out uint b)) continue;
                        line.HookA = (int)a;
                        line.HookB = (int)b;
                        line.Items = line.Items.Where(hung => w.ItemIds.ContainsKey((uint)hung.Item)).Select(hung =>
                        {
                            hung.Item = (int)w.ItemIds[(uint)hung.Item];
                            return hung;
                        }).ToArray();
                    }
                    lines.Add(line);
                }
            }
            if (lines.Count == 0) return;
            var writer = new NetDataWriter();
            new ClotheslineStateMsg { Lines = lines.ToArray() }.Serialize(writer);
            w.Fresh.Sidecars[key] = Written(o =>
            {
                o.Write(CompatMagic);
                o.Write(writer.Length);
                o.Write(writer.Data, 0, writer.Length);
            });
        }

        private static void CarryPaintings(Work w)
        {
            const string key = ServerModCompatCoordinator.SidecarPaintings;
            var paintings = new List<PaintingStateMsg>();
            var images = new Dictionary<string, KeyValuePair<byte[], int>>(StringComparer.Ordinal);
            var used = new List<string>();
            foreach (var db in new[] { w.Fresh, w.Old })
            {
                if (!db.Sidecars.TryGetValue(key, out byte[] bytes)) continue;
                using (var reader = OpenCompat(bytes))
                {
                    for (int left = ReadCount(reader); left > 0; left--)
                    {
                        var state = new PaintingStateMsg();
                        state.Deserialize(new NetDataReader(ReadExact(reader, ReadCount(reader, 1024))));
                        if (db == w.Old)
                        {
                            if (!w.ItemIds.TryGetValue((uint)state.InstanceId, out uint next)) continue;
                            state.InstanceId = (int)next;
                        }
                        paintings.Add(state);
                        if (state.HasPicture && !used.Contains(Convert.ToBase64String(state.ImageHash)))
                            used.Add(Convert.ToBase64String(state.ImageHash));
                    }
                    for (int left = ReadCount(reader, ServerModCompatCoordinator.MaxStoredPaintingImages); left > 0; left--)
                    {
                        int hashLen = ReadCount(reader, PaintingStateMsg.HashBytes);
                        if (hashLen != PaintingStateMsg.HashBytes)
                            throw new InvalidDataException("Invalid painting image hash length.");
                        byte[] hash = ReadExact(reader, hashLen);
                        byte format = reader.ReadByte();
                        if (format > (byte)PaintingImageFormat.Png)
                            throw new InvalidDataException("Invalid painting image format.");
                        int imageLen = ReadCount(reader, PaintingImageChunkMsg.MaxImageBytes);
                        if (imageLen < 1)
                            throw new InvalidDataException("Empty painting image payload.");
                        byte[] image = ReadExact(reader, imageLen);
                        string hashKey = Convert.ToBase64String(hash);
                        if (images.ContainsKey(hashKey)) continue;
                        byte[] actual;
                        using (var sha = SHA256.Create())
                            actual = sha.ComputeHash(image);
                        if (!actual.SequenceEqual(hash)) continue;
                        images[hashKey] = new KeyValuePair<byte[], int>(Written(o =>
                        {
                            o.Write(hash.Length); o.Write(hash); o.Write(format); o.Write(image.Length); o.Write(image);
                        }), image.Length);
                    }
                }
            }
            if (paintings.Count > MaxCompatRows) throw new InvalidDataException("Too many paintings.");
            if (paintings.Count == 0)
            {
                w.Fresh.Sidecars.Remove(key);
                return;
            }
            // The server asks the players again for a picture it does not hold.
            var kept = new List<byte[]>();
            long keptBytes = 0;
            foreach (string hash in used)
            {
                if (kept.Count >= ServerModCompatCoordinator.MaxStoredPaintingImages) break;
                if (!images.TryGetValue(hash, out var entry)) continue;
                if (keptBytes + entry.Value > ServerModCompatCoordinator.MaxStoredPaintingTotalBytes) continue;
                kept.Add(entry.Key);
                keptBytes += entry.Value;
            }
            w.Fresh.Sidecars[key] = Written(o =>
            {
                o.Write(CompatMagic);
                o.Write(paintings.Count);
                foreach (var state in paintings)
                {
                    var writer = new NetDataWriter();
                    state.Serialize(writer);
                    o.Write(writer.Length);
                    o.Write(writer.Data, 0, writer.Length);
                }
                o.Write(kept.Count);
                foreach (byte[] row in kept) o.Write(row);
            });
        }

        private static void CarryHammocks(Work w)
        {
            var rows = HammockSaveLedger.Read(w.Fresh);
            int before = rows.Count;
            foreach (var row in HammockSaveLedger.Read(w.Old))
                if (w.ItemIds.TryGetValue(row.Key, out uint next)) rows[next] = row.Value;
            if (rows.Count != before && !HammockSaveLedger.Write(w.Fresh, rows)) throw new InvalidDataException("Too many hammocks.");
        }

        private static void CarryCharts(Work w)
        {
            const int maxDocuments = 128, maxBytes = 4 * 1024 * 1024;
            const uint magic = 0x31534D43u; // see DurableChartCheckpoint
            var rows = new SortedDictionary<uint, byte[]>();
            var world = Guid.Parse(w.Fresh.WorldId);
            int added = 0;
            foreach (var db in new[] { w.Fresh, w.Old })
            {
                if (!db.Sidecars.TryGetValue(DurableChartCheckpoint.Sidecar, out byte[] bytes)) continue;
                using (var reader = new BinaryReader(new MemoryStream(bytes ?? Array.Empty<byte>(), false)))
                {
                    if (reader.ReadUInt32() != magic) throw new InvalidDataException("Unknown chart record.");
                    for (int left = reader.ReadUInt16(); left > 0; left--)
                    {
                        byte[] payload = ReadExact(reader, reader.ReadInt32());
                        if (!DurableChartSnapshot.TryDecode(payload, out var witness, out ulong revision, out var marks))
                            throw new InvalidDataException("Damaged chart.");
                        if (db == w.Fresh) { rows[witness.Item] = payload; continue; }
                        if (!w.ItemIds.TryGetValue(witness.Item, out uint item) || !w.Boats.TryGetValue(witness.Vessel, out var boat)) continue;
                        // A chart which has moved on keeps its older generation, so that its marks can still follow it.
                        uint generation = witness.VesselGeneration == w.Old.Vessels[witness.Vessel].Generation
                            ? boat.Generation : witness.VesselGeneration;
                        if (generation > boat.Generation) continue;
                        if (!DurableChartSnapshot.TryEncode(new DurableChartSnapshot.Witness(world, w.Fresh.WorldEpoch, item, witness.Prefab,
                                witness.Lifecycle, boat.VesselId, generation), revision, marks, out payload))
                            throw new InvalidDataException("Damaged chart.");
                        rows[item] = payload;
                        added++;
                    }
                }
            }
            if (added == 0) return;
            if (rows.Count > maxDocuments || 6 + rows.Values.Sum(p => 4 + p.Length) > maxBytes) throw new InvalidDataException("Too many charts.");
            w.Fresh.Sidecars[DurableChartCheckpoint.Sidecar] = Written(o =>
            {
                o.Write(magic);
                o.Write((ushort)rows.Count);
                foreach (byte[] payload in rows.Values) { o.Write(payload.Length); o.Write(payload); }
            });
        }

        // State of mods by scope. Global and scene rows are state of the world and come from the slot.
        private static void CarryModState(Work w)
        {
            var revisions = new SortedDictionary<uint, uint>();
            var parked = new Dictionary<Guid, double>();
            var rows = new List<byte[]>();
            var mods = new HashSet<uint>();
            int added = 0;
            foreach (bool old in new[] { false, true })
            {
                if (!(old ? w.Old : w.Fresh).Sidecars.TryGetValue(ModStateStore.SidecarKey, out byte[] raw)) continue;
                int body = (raw?.Length ?? 0) - 8;
                if (body < 2 || BitConverter.ToUInt32(raw, 0) != ModStateStore.MagicSma1 || Crc32.Compute(raw, 4, body) != ReadUInt(raw, body + 4))
                    throw new InvalidDataException("Damaged mod state.");
                using (var r = new BinaryReader(new MemoryStream(raw, 4, body, false), Encoding.UTF8))
                {
                    if (r.ReadUInt16() != ModStateStore.FormatVersion) throw new InvalidDataException("Unknown mod state.");
                    var highest = new Dictionary<uint, uint>();
                    for (int left = ReadCount(r, 65536); left > 0; left--) highest[r.ReadUInt32()] = r.ReadUInt32();
                    if (!old) foreach (var row in highest) revisions[row.Key] = row.Value;
                    for (int left = ReadCount(r, 65536); left > 0; left--)
                    {
                        var boat = new Guid(ReadExact(r, 16));
                        double hours = r.ReadDouble();
                        if (old && !w.CarriedBoats.Contains(boat)) continue;
                        parked[boat] = hours;
                        if (old) added++;
                    }
                    for (int left = ReadCount(r, ModStateStore.MaxEntriesTotal); left > 0; left--)
                    {
                        uint mod = 0u, revision = 0u;
                        bool keep = true;
                        byte[] row = Written(o =>
                        {
                            o.Write(mod = r.ReadUInt32()); o.Write(r.ReadUInt16());
                            var scope = (ModStateScope)r.ReadByte();
                            o.Write((byte)scope); o.Write(r.ReadByte()); o.Write(r.ReadByte()); o.Write(r.ReadUInt16());
                            var entity = new Guid(ReadExact(r, 16));
                            uint item = r.ReadUInt32();
                            if (old)
                                keep = scope == ModStateScope.Vessel ? w.CarriedBoats.Contains(entity)
                                    : scope == ModStateScope.Player ? w.Carried.Contains(entity)
                                    : scope == ModStateScope.Item && w.ItemIds.TryGetValue(item, out item);
                            o.Write(entity.ToByteArray()); o.Write(item); o.Write(r.ReadString());
                            o.Write(revision = r.ReadUInt32()); o.Write(r.ReadInt64());
                            CopyBlob(r, o);
                        });
                        if (!keep) continue;
                        rows.Add(row);
                        if (!old) continue;
                        added++;
                        if (highest.TryGetValue(mod, out uint high)) revision = Math.Max(revision, high);
                        revisions.TryGetValue(mod, out uint known);
                        revisions[mod] = Math.Max(revision, known);
                    }
                }
            }
            if (added == 0) return;
            if (rows.Count > ModStateStore.MaxEntriesTotal) throw new InvalidDataException("Too much mod state.");
            byte[] result = Written(o =>
            {
                o.Write(ModStateStore.FormatVersion);
                o.Write(revisions.Count);
                foreach (var row in revisions) { o.Write(row.Key); o.Write(row.Value); }
                o.Write(parked.Count);
                foreach (var row in parked.OrderBy(p => p.Key)) { o.Write(row.Key.ToByteArray()); o.Write(row.Value); }
                o.Write(rows.Count);
                foreach (byte[] row in rows) o.Write(row);
            });
            w.Fresh.Sidecars[ModStateStore.SidecarKey] = Written(o =>
            {
                o.Write(ModStateStore.MagicSma1); o.Write(result); o.Write(Crc32.Compute(result));
            });
        }

        // A crate must not come back without its debt, so nothing here is left out quietly.
        private static void CarryDebts(Work w)
        {
            const int creditRow = 33, creditLimit = 4096;
            var credit = new SortedDictionary<uint, byte[]>();
            bool owed = false;
            foreach (bool old in new[] { false, true })
            {
                if (!(old ? w.Old : w.Fresh).Sidecars.TryGetValue(CreditKey, out byte[] bytes)) continue;
                if (bytes == null || bytes.Length % creditRow != 0) throw new InvalidDataException("The cargo credit of the guests is damaged.");
                for (int at = 0; at < bytes.Length; at += creditRow)
                {
                    var row = new byte[creditRow];
                    Array.Copy(bytes, at, row, 0, creditRow);
                    uint item = BitConverter.ToUInt32(row, 0);
                    if (old)
                    {
                        if (!w.ItemIds.TryGetValue(item, out item)) continue;
                        var debtor = new byte[16];
                        Array.Copy(row, 4, debtor, 0, 16);
                        if (new Guid(debtor) != w.Owner && !w.Carried.Contains(new Guid(debtor)))
                            throw new InvalidDataException("A financed crate of the previous hosted world has no debtor.");
                        BitConverter.GetBytes(item).CopyTo(row, 0);
                        owed = true;
                    }
                    credit[item] = row;
                }
            }
            bool samePrices = SameSidecar(w.Fresh, w.Old, CargoTradeCatalog.PinKey);
            if (owed)
            {
                if (!samePrices || credit.Count > creditLimit)
                    throw new InvalidDataException("The new world cannot hold the cargo debts of the guests.");
                w.Fresh.Sidecars[CreditKey] = credit.Values.SelectMany(row => row).ToArray();
            }

            // Crates bought at verified prices. The debts above are only accepted for crates of this list.
            if (samePrices && w.Old.Sidecars.TryGetValue(CreditCargoKey, out byte[] paid) && paid != null && paid.Length % 4 == 0)
            {
                var crates = new SortedSet<uint>();
                if (w.Fresh.Sidecars.TryGetValue(CreditCargoKey, out byte[] own) && own != null)
                    for (int at = 0; at + 4 <= own.Length; at += 4) crates.Add(BitConverter.ToUInt32(own, at));
                int before = crates.Count;
                for (int at = 0; at < paid.Length; at += 4)
                    if (w.ItemIds.TryGetValue(BitConverter.ToUInt32(paid, at), out uint next)) crates.Add(next);
                if (crates.Count > creditLimit) throw new InvalidDataException("The new world cannot hold the paid cargo of the guests.");
                if (crates.Count > before) w.Fresh.Sidecars[CreditCargoKey] = crates.SelectMany(BitConverter.GetBytes).ToArray();
            }

            // Loans bound to their owner need a world which was created for them. An import never is.
            if (w.Old.Sidecars.TryGetValue(LoanKey, out byte[] loans))
                using (var r = OpenCompat(loans))
                {
                    r.ReadUInt64();
                    for (int left = ReadCount(r); left > 0; left--)
                    {
                        ReadExact(r, 16);
                        uint item = r.ReadUInt32();
                        ReadExact(r, 4 * 4 + 8 + 1);
                        if (w.ItemIds.ContainsKey(item))
                            throw new InvalidDataException("The new world cannot hold the cargo loans of the guests.");
                    }
                }

            const string financed = ServerModCompatCoordinator.SidecarFinancedCargo;
            if (!w.Old.Sidecars.TryGetValue(financed, out byte[] locked)) return;
            var ids = new List<int>();
            bool enabled = false;
            int carried = 0;
            foreach (byte[] bytes in new[] { w.Fresh.Sidecars.TryGetValue(financed, out byte[] slot) ? slot : null, locked })
            {
                if (bytes == null) continue;
                using (var r = OpenCompat(bytes))
                {
                    r.ReadBoolean();
                    enabled |= r.ReadBoolean();
                    for (int left = ReadCount(r); left > 0; left--)
                    {
                        int id = r.ReadInt32();
                        if (bytes != locked) ids.Add(id);
                        else if (w.ItemIds.TryGetValue((uint)id, out uint next)) { ids.Add((int)next); carried++; }
                    }
                }
            }
            if (carried == 0) return;
            if (ids.Count > FinancedCargoMsg.Limit) throw new InvalidDataException("The new world cannot hold the financed cargo of the guests.");
            w.Fresh.Sidecars[financed] = Written(o =>
            {
                o.Write(CompatMagic); o.Write(true); o.Write(enabled); o.Write(ids.Count);
                foreach (int id in ids) o.Write(id);
            });
        }

        // The crates which a carried crew was given for its missions.
        private static void CarryFreight(Work w)
        {
            foreach (string key in w.Old.Sidecars.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!key.StartsWith(FreightPrefix, StringComparison.Ordinal) || key.Length < FreightPrefix.Length + 32 ||
                    !Guid.TryParseExact(key.Substring(FreightPrefix.Length, 32), "N", out Guid crew) || !w.CarriedCrews.Contains(crew)) continue;
                using (var r = new BinaryReader(new MemoryStream(w.Old.Sidecars[key], false)))
                    w.Fresh.Sidecars[key] = Written(o =>
                    {
                        o.Write(ReadExact(r, 16));
                        WorldDatabase.WriteSavedMission(o, WorldDatabase.ReadSavedMission(r));
                        int count = ReadCount(r, 256);
                        o.Write(count);
                        // A crate which was delivered or lost still counts as given out. Its place takes a number nobody will get,
                        // otherwise the crew could take the same goods a second time.
                        for (; count > 0; count--)
                            o.Write(w.ItemIds.TryGetValue(r.ReadUInt32(), out uint next) ? next : w.Fresh.AllocateItemId());
                    });
            }
        }
    }
}
