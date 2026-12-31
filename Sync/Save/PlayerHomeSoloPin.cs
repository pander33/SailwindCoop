using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    // One session, one exact slot. Never deserialize a vendor file or its embedded BinaryFormatter
    // item blobs. We author bytes from known, already loaded native types and compare their digests.
    // The external SMH file remains the other half of the save, never a private file to overwrite.
    internal sealed class PlayerHomeSoloPin
    {
        private const int MaxBytes = 16 * 1024 * 1024, MaxItemBytes = 2 * 1024 * 1024, MaxItems = 8192;
        private readonly string _primary, _sidecar, _digest;
        private readonly string[] _titles;
        private readonly Dictionary<int, string> _items;

        private PlayerHomeSoloPin(string primary, string sidecar, string digest, string[] titles, Dictionary<int,string> items)
        { _primary = primary; _sidecar = sidecar; _digest = digest; _titles = titles; _items = items; }

        private static InvalidDataException Fail(string reason) => new InvalidDataException(
            "Player Home: " + reason + ". The slot and its house file were not replaced. Keep the co-op world or use a full World Pack.");

        private static string Sidecar(string primary, int slot)
        {
            string leaf = "slot" + slot.ToString(CultureInfo.InvariantCulture);
            if (!Path.IsPathRooted(primary) || !string.Equals(Path.GetFullPath(primary), primary, EmbeddedLocalOwnerPin.PathComparison) ||
                Path.GetFileName(primary) != leaf + ".save" || slot < CoopSettingsLogic.MinSaveSlot ||
                slot > CoopSettingsLogic.MaxVanillaSaveSlot || CoopSettingsLogic.IsDedicatedCoopSlot(slot))
                throw Fail("the selected native slot is not the house slot");
            var directory = Path.Combine(Path.GetDirectoryName(primary), leaf);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: true);
            return Path.Combine(directory, PlayerHomeDeed.Vendor + ".save");
        }

        internal static bool Exists(string primary, int slot)
        {
            string path = Sidecar(primary, slot);
            return StoppedWorldPackProof.MarkerExists(Path.GetDirectoryName(path), Path.GetFileName(path));
        }

        internal static void RequireAbsent(string primary, int slot)
        {
            if (Exists(primary, slot))
                throw Fail("a separate house file appeared after the selected slot was imported");
        }

        private static object Read(object data, string member) =>
            data?.GetType().GetField(member, BindingFlags.Instance | BindingFlags.Public)?.GetValue(data);
        private static IList List(object row, string field, int max)
        {
            if (!(Read(row, field) is IList list) || list.Count > max ||
                !(list.GetType().GetProperty("Capacity")?.GetValue(list, null) is int c) || c > Math.Max(16,max*2))
                throw Fail("the native " + field + " list is missing or outside its safe bounds");
            return list;
        }

        private static string Hash(Stream stream)
        { using var sha = SHA256.Create(); return Convert.ToBase64String(sha.ComputeHash(stream)); }

        // Serialization here only writes the real game's native SavePrefabData or the loaded, typed
        // Player Home 1.0.0 DTO graph. Neither vendor input nor network data initializes any CLR type.
        private static string NativeHash(object known)
        {
            using var sha = SHA256.Create();
            using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            new BinaryFormatter().Serialize(sink, known);
            sink.FlushFinalBlock();
            return Convert.ToBase64String(sha.Hash);
        }

        internal static PlayerHomeSoloPin CaptureNative(string primary, int slot, object data, Assembly vendor, SaveContainer source)
        {
            string path = Sidecar(primary, slot);
            bool exists = Exists(primary, slot);
            if (data == null && !exists) return null;
            if (source == null || vendor == null || vendor.GetName().Name != "PlayerHome" ||
                vendor.ManifestModule.ModuleVersionId != new Guid("4ea982b5-8594-4b5e-a149-fba21656207a") ||
                data?.GetType() != vendor.GetType("PlayerHome.SaveData", false))
                throw Fail("load this slot with the matching Player Home 1.0.0 adapter before hosting it");

            var titles = new HashSet<string>(StringComparer.Ordinal);
            foreach (object value in List(data, "ownedIds", PlayerHomeStateMsg.MaxIds))
                if (!(value is string id) || !PlayerHomeDeed.ValidId(id) || !titles.Add(id)) throw Fail("a deed ID is missing or duplicated");
            var warehouses = new HashSet<string>(StringComparer.Ordinal);
            var expected = new HashSet<string>(StringComparer.Ordinal);
            long chars = 0;
            foreach (object row in List(data, "warehouses", PlayerHomeStateMsg.MaxIds))
            {
                if (row?.GetType() != vendor.GetType("PlayerHome.Warehouse", false) || !(Read(row, "homeId") is string id) ||
                    !titles.Contains(id) || !warehouses.Add(id)) throw Fail("a warehouse has no unique owned house");
                foreach (object entry in List(row, "items", MaxItems))
                {
                    if (entry?.GetType() != vendor.GetType("PlayerHome.StoredItem", false) || !(Read(entry, "blob") is string blob) ||
                        !(Read(entry, "prefab") is string prefab) || prefab.Length > 512 || blob.Length == 0 || blob.Length > MaxItemBytes ||
                        (chars += blob.Length + prefab.Length) > MaxBytes || expected.Count >= MaxItems)
                        throw Fail("a warehouse item is missing or too large");
                    string token;
                    try { using var bytes = new MemoryStream(Convert.FromBase64String(blob), false); token = Hash(bytes); }
                    catch (FormatException) { throw Fail("a warehouse item is unreadable"); }
                    if (!expected.Add(token)) throw Fail("the same item is archived more than once");
                }
            }

            if (!exists)
            {
                if (titles.Count != 0 || expected.Count != 0) throw Fail("the loaded deeds have no matching on-disk house file");
                return null;
            }
            if (new FileInfo(path).Length > MaxBytes) throw Fail("the native house file is too large");
            string digest = NativeHash(data);
            var items = new Dictionary<int,string>();
            if (expected.Count != 0)
            {
                var ids = new HashSet<int>();
                foreach (var row in source.savedPrefabs ?? new List<SavePrefabData>())
                {
                    if (row == null) continue;
                    if (row.instanceId > 0 && !ids.Add(row.instanceId)) throw Fail("the native slot has duplicate item IDs");
                    if (expected.Count == 0 || !Floor(row)) continue;
                    string token = NativeHash(row);
                    if (expected.Remove(token)) items.Add(row.instanceId, token);
                }
                if (expected.Count != 0) throw new InvalidDataException("Player Home: a warehouse item is missing or different in this solo save. Visit that house in solo so its items load, save, then try hosting again. Neither file was replaced.");
            }
            var result = new PlayerHomeSoloPin(primary, path, digest, titles.OrderBy(x => x,StringComparer.Ordinal).ToArray(), items);
            using (result.OpenWitness(primary)) { }
            return result;
        }

        private static bool Floor(SavePrefabData row) => row.instanceId > 0 && row.prefabIndex > 0 &&
            row.isSold && row.itemParentObject <= 0 && row.crateId <= 0 && row.inventorySlot < 0 && row.chartData == null;

        // Local continuation proof, separate from the version-1 slot link. A world ID is allocated
        // only once; it is recorded before Begin and never replaced on rebase or a failed stop.
        internal static string HostedPinPath(string config, int slot, int profile, Guid world) =>
            Path.ChangeExtension(OwnerPersonalJournal.PathFor(config, slot, profile, world), ".home-pin");

        internal void SaveHostedPin(string config, int slot, int profile, Guid world, string primary)
        {
            using var home = OpenWitness(primary);
            string path = HostedPinPath(config, slot, profile, world);
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                writer.Write("SWHP1"); writer.Write(world.ToByteArray()); writer.Write(slot); writer.Write(profile);
                writer.Write(StoppedWorldPackProof.PathPin(primary)); writer.Write(_digest);
                writer.Write(_titles.Length);
                foreach (string title in _titles) writer.Write(title);
                writer.Write(_items.Count);
                foreach (var item in _items.OrderBy(p => p.Key)) { writer.Write(item.Key); writer.Write(item.Value); }
            }
            byte[] bytes = stream.ToArray();
            using var sha = SHA256.Create();
            byte[] checksum = sha.ComputeHash(bytes);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (AtomicSaveFile.AcquireVanillaSlotWriter(path))
            {
                if (File.Exists(path)) throw Fail("the hosted house proof already exists");
                AtomicSaveFile.Write(path, output => { output.Write(bytes, 0, bytes.Length); output.Write(checksum, 0, checksum.Length); }, preserveBackup: false);
            }
        }

        internal static PlayerHomeSoloPin ReadHostedPin(string config, int slot, int profile, Guid world, string primary)
        {
            string path = HostedPinPath(config, slot, profile, world);
            if (!File.Exists(path)) return null; // Legacy links must not acquire trust in current vendor bytes.
            using var file = PreparedSoloWorldImport.OpenPrimary(path);
            if (file.Length < 64 || file.Length > 1024 * 1024) throw Fail("the hosted house proof is unreadable");
            using var reader = new BinaryReader(file);
            byte[] bytes = reader.ReadBytes((int)file.Length - 32), checksum = reader.ReadBytes(32);
            using var sha = SHA256.Create();
            if (!sha.ComputeHash(bytes).SequenceEqual(checksum)) throw Fail("the hosted house proof changed");
            using var payload = new MemoryStream(bytes, false);
            using var r = new BinaryReader(payload);
            if (r.ReadString() != "SWHP1" || new Guid(r.ReadBytes(16)) != world || r.ReadInt32() != slot || r.ReadInt32() != profile ||
                r.ReadString() != StoppedWorldPackProof.PathPin(primary)) throw Fail("the hosted house proof belongs to another import");
            string DigestToken()
            {
                string value = r.ReadString();
                if (value.Length != 44 || Convert.FromBase64String(value).Length != 32) throw Fail("the hosted house proof has an invalid digest");
                return value;
            }
            string digest = DigestToken();
            int n = r.ReadInt32();
            if (n < 0 || n > PlayerHomeStateMsg.MaxIds) throw Fail("the hosted house proof has an invalid title count");
            var titles = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                string title = r.ReadString();
                if (!PlayerHomeDeed.ValidId(title) || !titles.Add(title)) throw Fail("the hosted house proof has an invalid title");
            }
            n = r.ReadInt32();
            if (n < 0 || n > MaxItems) throw Fail("the hosted house proof has an invalid item count");
            var items = new Dictionary<int, string>();
            for (int i = 0; i < n; i++)
            {
                int id = r.ReadInt32(); string token = DigestToken();
                if (id <= 0 || items.ContainsKey(id)) throw Fail("the hosted house proof has an invalid item ID");
                items.Add(id, token);
            }
            if (payload.Position != payload.Length) throw Fail("the hosted house proof contains unexpected data");
            return new PlayerHomeSoloPin(primary, Sidecar(primary, slot - 1), digest, titles.OrderBy(x => x, StringComparer.Ordinal).ToArray(), items);
        }
        internal IDisposable OpenWitness(string primary)
        {
            if (!string.Equals(primary, _primary, EmbeddedLocalOwnerPin.PathComparison)) throw Fail("this is not the approved house slot");
            var file = PreparedSoloWorldImport.OpenPrimary(_sidecar);
            try
            {
                if (file.Length <= 0 || file.Length > MaxBytes || Hash(file) != _digest)
                    throw Fail("the separate house file changed after the native save");
                return file; // FileShare.Read: hold against writes, renames and deletion through primary replacement.
            }
            catch { file.Dispose(); throw; }
        }

        internal void Seed(WorldDatabase fresh, Guid recipient, SaveContainer source)
        {
            RequirePublishedItems(source);
            if (_items.Count != 0)
                foreach (var row in source.savedPrefabs)
                {
                    if (row == null || !_items.ContainsKey(row.instanceId)) continue;
                    uint id = (uint)row.instanceId;
                    var rot = WorldPortCatalog.NormalizeOrIdentity(row.rotation);
                    if (!fresh.Items.TryGetValue(id, out var item) || item?.ItemId != id || item.PrefabIndex != row.prefabIndex ||
                        item.Placement != ItemPlacementKind.WorldShore || item.ParentItemId != 0 || item.HolderPlayerId != Guid.Empty ||
                        item.Health != row.itemHealth || item.Amount != row.itemAmount || item.Nailed != row.isNailed ||
                        item.IsSold != row.isSold || item.MissionIndex != row.itemMissionIndex || item.DaysInStorage != row.daysInStorage ||
                        item.LocalPos.x != row.position.x || item.LocalPos.y != row.position.y || item.LocalPos.z != row.position.z ||
                        item.LocalRot.x != rot.x || item.LocalRot.y != rot.y || item.LocalRot.z != rot.z || item.LocalRot.w != rot.w ||
                        item.ExtraValues == null || !item.ExtraValues.SequenceEqual(new[]{row.extraValue0,row.extraValue1,row.extraValue2,row.extraValue3,row.extraValue4}))
                        throw Fail("a house-floor item changed or was renumbered during import");
                }
            if (_titles.Length != 0) PlayerHomeDeeds.SeedVerifiedSolo(fresh, recipient, _titles);
        }

        internal OwnerExportView OwnerView(WorldDatabase world, Guid owner) =>
            OwnerExportView.CreateForUnchangedHomeFile(world, owner, _titles);

        internal void RequirePublishedItems(SaveContainer projected)
        {
            if (_items.Count == 0) return;
            var seen = new HashSet<int>();
            foreach (var item in projected?.savedPrefabs ?? new List<SavePrefabData>())
            {
                if (item == null || !_items.TryGetValue(item.instanceId, out var approved)) continue;
                if (!seen.Add(item.instanceId) || !Floor(item) || NativeHash(item) != approved)
                    throw Fail("an archived floor item changed; the native house file would restore a stale item");
            }
            if (seen.Count != _items.Count) throw Fail("a stored item no longer has the same floor item in this slot");
        }
    }
}
