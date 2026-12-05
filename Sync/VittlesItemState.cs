using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class VittlesCompat
    {
        private sealed class StateRecord
        {
            internal Type Component;
            internal IDictionary Store;
            internal HashSet<int> Flags;
            internal Type RecordType;
            internal FieldInfo[] Fields;

            internal object Read(ShipItem item, int id)
            {
                if (Component != null) return item.GetComponent(Component);
                if (Flags != null) return Flags.Contains(id) ? (object)true : null;
                return Store.Contains(id) ? Store[id] : null;
            }
        }

        private static StateRecord[] _records;
        private static FieldInfo _nativeVersion, _panTrigger, _bakeProgress, _bakeKinds, _jarSealed;
        private static StateRecord _bakeRecord, _jarRecord, _flourRecord;

        private static void BindState(Assembly assembly)
        {
            Type TypeOf(string name) => assembly.GetType("Vittles." + name, throwOnError: true);
            StateRecord Record(string type, params string[] fields)
            {
                var component = TypeOf(type);
                return new StateRecord { Component = component, Fields = fields.Select(name => Field(component, name)).ToArray() };
            }
            StateRecord Store(string type, string name, params string[] fields)
            {
                var field = Field(TypeOf(type), name);
                object value = field.GetValue(null);
                if (value is HashSet<int> flags) return new StateRecord { Flags = flags };
                var record = field.FieldType.GetGenericArguments()[1];
                return new StateRecord { Store = (IDictionary)value, RecordType = record,
                    Fields = fields.Select(key => Field(record, key)).ToArray() };
            }

            _panTrigger = Field(TypeOf("SkilletItem"), "pan");
            _nativeVersion = Field(TypeOf("MindVittles"), "Version");
            var bakeLoad = assembly.GetType("Vittles.Bake+Load", throwOnError: true);
            _bakeProgress = Field(bakeLoad, "progress");
            _bakeKinds = Field(bakeLoad, "kinds");
            _jarSealed = Field(assembly.GetType("Vittles.Jars+Content", throwOnError: true), "sealedJar");
            _records = new[]
            {
                Record("SkilletItem", "overcook", "kind0", "kind1", "kind2", "_kindE"),
                Record("BowlItem", "foodPerUnit", "vitPerUnit", "protPerUnit", "saltPerUnit", "heat", "spoil",
                    "look", "k0", "k1", "k2", "cold", "pie"),
                Record("SoupMug", "foodPerUnit", "vitPerUnit", "protPerUnit", "heat", "spoil"),
                Store("MindVittles", "_mix"), Store("MindVittles", "_drinks"),
                Store("MindVittles", "_heated"), Store("MindVittles", "_baked"), Store("MindVittles", "_fresh"),
                Store("MindVittles", "_pieFull"), Store("MindVittles", "_cure"),
                _flourRecord = Store("Dry", "_flour"), Store("Dry", "_onlyRice"),
                _bakeRecord = Store("Bake", "_loads", "kinds", "salted", "progress"),
                _jarRecord = Store("Jars", "_c", "food", "vit", "prot", "salt", "spoil", "hours", "heat", "soup", "sealedJar", "method"),
                Store("Hens", "_flocks", "portions", "eggs", "lastDay", "fedUntil"),
                Store("SaltMeat", "_casks", "closed", "openDays"),
                Store("SaltMeat", "_sealed", "day", "spoil", "dried", "how", "kind", "food"),
                Store("SaltMeat", "_clocks", "state", "hours", "packedDay"),
                Store("SaltMeat", "_brine"),
            };
        }

        private static bool JarSealed(ShipItem item)
        {
            var record = _jarRecord.Read(item, Id(item));
            return record != null && (bool)_jarSealed.GetValue(record);
        }

        private static bool BakedPieceAvailable(ShipItem item)
        {
            var load = _bakeRecord.Read(item, Id(item));
            return load != null && (float)_bakeProgress.GetValue(load) >= 1f && ((IList)_bakeKinds.GetValue(load)).Count != 0;
        }

        internal static int PanId(StoveCookTrigger trigger)
        {
            if (!Ready || trigger == null || trigger.stove != null) return 0;
            var skillet = trigger.GetComponentInParent(_panTrigger.DeclaringType);
            if (skillet == null || (StoveCookTrigger)_panTrigger.GetValue(skillet) != trigger) return 0;
            return skillet.GetComponent<SaveablePrefab>()?.instanceId ?? 0;
        }

        internal static StoveCookTrigger FindPan(int id)
        {
            if (!Ready || id == 0) return null;
            var skillet = ItemSync.Instance?.FindByInstanceId(id)?.GetComponent(_panTrigger.DeclaringType);
            return skillet != null ? (StoveCookTrigger)_panTrigger.GetValue(skillet) : null;
        }

        internal static byte[] CaptureState(ShipItem item)
        {
            if (!Ready) return null;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || save.instanceId == 0) return null;
            try
            {
                int mask = 0;
                MemoryStream stream = null;
                try
                {
                    for (int i = 0; i < _records.Length; i++)
                    {
                        var record = _records[i];
                        if (i == 0 && !(item is ShipItemSoup)) continue;
                        if ((i == 1 || i == 2) && !(item is ShipItemBottle)) continue;
                        object value = record.Read(item, save.instanceId);
                        if (value == null) continue;
                        if (i == 2 && (item.health <= 0f || item.amount != 16f)) continue;
                        mask |= 1 << i;
                        if (record.Flags != null) continue;
                        if (stream == null) { stream = new MemoryStream(); stream.Position = sizeof(int); }
                        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                        {
                            if (record.Fields.Length == 0) WriteValue(writer, value);
                            else foreach (var field in record.Fields) WriteValue(writer, field.GetValue(value));
                        }
                    }
                    if (mask == 0) return null;
                    stream ??= new MemoryStream();
                    stream.Position = 0;
                    using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true)) writer.Write(mask);
                    if (stream.Length > ItemDetails.MaxVittlesData) throw new InvalidDataException("Vittles item exceeds the state limit.");
                    return stream.ToArray();
                }
                finally { stream?.Dispose(); }
            }
            catch (Exception error) { Warn(error); return null; }
        }

        internal static void ApplyState(ShipItem item, byte[] payload)
        {
            if (!Ready || !Guest) return;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || save.instanceId == 0) return;
            try
            {
                int id = save.instanceId;
                if (item is ShipItemBottle) BetterStovesCompat.ClearPending(id);
                using (var stream = new MemoryStream(payload ?? Array.Empty<byte>(), writable: false))
                using (var reader = new BinaryReader(stream))
                {
                    int mask = payload != null ? reader.ReadInt32() : 0;
                    var changed = payload != null;
                    var values = payload != null ? new object[_records.Length] : null;
                    if ((uint)mask >= (1u << _records.Length)) throw new InvalidDataException("Unknown Vittles state bits.");
                    for (int i = 0; i < _records.Length; i++)
                    {
                        var record = _records[i];
                        if ((mask & (1 << i)) == 0 || record.Flags != null) continue;
                        if (record.Fields.Length == 0) values[i] = ReadValue(reader, record.RecordType);
                        else values[i] = record.Fields.Select(field => ReadValue(reader, field.FieldType)).ToArray();
                    }
                    if (stream.Position != stream.Length) throw new InvalidDataException("Unconsumed Vittles state.");
                    for (int i = 0; i < _records.Length; i++)
                    {
                        var record = _records[i];
                        bool present = (mask & (1 << i)) != 0;
                        if (record.Flags != null)
                        {
                            changed |= present ? record.Flags.Add(id) : record.Flags.Remove(id);
                            continue;
                        }
                        if (!present)
                        {
                            if (record.Store != null && record.Store.Contains(id)) { record.Store.Remove(id); changed = true; }
                            else if (i == 2 && item is ShipItemBottle && item.GetComponent(record.Component) is Component mug && mug != null)
                                UnityEngine.Object.Destroy(mug);
                            continue;
                        }
                        if (record.Fields.Length == 0) { record.Store[id] = values[i]; continue; }
                        object target;
                        if (record.Component != null)
                        {
                            var component = item.GetComponent(record.Component);
                            if (component == null && i == 2) component = item.gameObject.AddComponent(record.Component);
                            if (component == null) continue;
                            target = component;
                        }
                        else
                        {
                            target = record.Read(item, id) ?? Activator.CreateInstance(record.RecordType, nonPublic: true);
                            record.Store[id] = target;
                        }
                        var fields = (object[])values[i];
                        for (int j = 0; j < fields.Length; j++) SetField(record.Fields[j], target, fields[j]);
                    }
                    if (changed) _nativeVersion.SetValue(null, unchecked((int)_nativeVersion.GetValue(null) + 1));
                }
            }
            catch (Exception error) { Warn(error); }
        }

        private static void SetField(FieldInfo field, object target, object value)
        {
            if (field.IsInitOnly && field.GetValue(target) is IDictionary existing)
            {
                existing.Clear();
                foreach (DictionaryEntry pair in (IDictionary)value) existing.Add(pair.Key, pair.Value);
            }
            else field.SetValue(target, value);
        }

        private static void WriteValue(BinaryWriter w, object value)
        {
            switch (value)
            {
                case float number: w.Write(number); break;
                case int number: w.Write(number); break;
                case bool flag: w.Write(flag); break;
                case string label: w.Write(label); break;
                case null: w.Write(""); break;
                case Vector2 pair: w.Write(pair.x); w.Write(pair.y); break;
                case Enum kind: w.Write(Convert.ToInt32(kind)); break;
                case IList list:
                    w.Write(checked((ushort)list.Count));
                    foreach (var element in list) WriteValue(w, element);
                    break;
                case IDictionary map:
                    w.Write(checked((ushort)map.Count));
                    var keys = map.Keys.Cast<object>().ToArray();
                    if (map is Dictionary<string, float>) Array.Sort(keys, (a, b) => string.CompareOrdinal((string)a, (string)b));
                    else Array.Sort(keys);
                    foreach (var key in keys) { WriteValue(w, key); WriteValue(w, map[key]); }
                    break;
                default: throw new InvalidDataException("Unrecognized Vittles field type " + value.GetType().Name);
            }
        }

        private static object ReadValue(BinaryReader r, Type type)
        {
            if (type == typeof(float)) return r.ReadSingle();
            if (type == typeof(bool)) return r.ReadBoolean();
            if (type == typeof(int)) return r.ReadInt32();
            if (type == typeof(string)) return r.ReadString();
            if (type == typeof(Vector2)) return new Vector2(r.ReadSingle(), r.ReadSingle());
            if (type.IsEnum) return Enum.ToObject(type, r.ReadInt32());
            int count = r.ReadUInt16();
            if (count > r.BaseStream.Length - r.BaseStream.Position)
                throw new InvalidDataException("Truncated Vittles collection.");
            if (type == typeof(float[]))
            {
                var array = new float[count];
                for (int i = 0; i < count; i++) array[i] = r.ReadSingle();
                return array;
            }
            var arguments = type.GetGenericArguments();
            if (Activator.CreateInstance(type) is IList list)
            {
                for (int i = 0; i < count; i++) list.Add(ReadValue(r, arguments[0]));
                return list;
            }
            var map = (IDictionary)Activator.CreateInstance(type);
            for (int i = 0; i < count; i++) map.Add(ReadValue(r, arguments[0]), ReadValue(r, arguments[1]));
            return map;
        }
    }
}
