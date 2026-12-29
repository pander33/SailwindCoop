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
        private static readonly object BoxedTrue = true;

        private abstract class IntStoreReader
        {
            internal abstract object Read(int id);

            private sealed class ClassImpl<TValue> : IntStoreReader where TValue : class
            {
                private readonly Dictionary<int, TValue> _dict;
                internal ClassImpl(Dictionary<int, TValue> dict) => _dict = dict;
                internal override object Read(int id) => _dict.TryGetValue(id, out var value) ? value : null;
            }

            private sealed class ValueImpl<TValue> : IntStoreReader
            {
                private readonly Dictionary<int, TValue> _dict;
                internal ValueImpl(Dictionary<int, TValue> dict) => _dict = dict;
                internal override object Read(int id) => _dict.TryGetValue(id, out var value) ? (object)value : null;
            }

            private sealed class FallbackImpl : IntStoreReader
            {
                private readonly IDictionary _store;
                internal FallbackImpl(IDictionary store) => _store = store;
                internal override object Read(int id) => _store.Contains(id) ? _store[id] : null;
            }

            internal static IntStoreReader Create(object store, Type valueType)
            {
                if (store != null && valueType != null &&
                    store.GetType().IsGenericType && store.GetType().GetGenericTypeDefinition() == typeof(Dictionary<,>))
                {
                    try
                    {
                        var implType = (valueType.IsValueType ? typeof(ValueImpl<>) : typeof(ClassImpl<>)).MakeGenericType(valueType);
                        return (IntStoreReader)Activator.CreateInstance(
                            implType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { store }, null);
                    }
                    catch { }
                }
                return store is IDictionary dict ? new FallbackImpl(dict) : null;
            }
        }

        private sealed class StateRecord
        {
            internal Type Component;
            internal IDictionary Store;
            internal IntStoreReader StoreReader;
            internal HashSet<int> Flags;
            internal Type RecordType;
            internal FieldInfo[] Fields;

            internal object Read(ShipItem item, int id)
            {
                if (Component != null) return item.GetComponent(Component);
                if (Flags != null) return Flags.Contains(id) ? BoxedTrue : null;
                if (StoreReader != null) return StoreReader.Read(id);
                return Store.Contains(id) ? Store[id] : null;
            }
        }

        private static StateRecord[] _records;
        private static HashSet<int> _thin, _drying;
        private const int LegacyStateRecords = 19;
        private static Type _skillet;
        private static FieldInfo _nativeVersion, _panTrigger, _bakeProgress, _bakeKinds, _jarSealed;
        private static FieldInfo _flockEggs, _sealedFood;
        private static StateRecord _bakeRecord, _jarRecord, _flourRecord, _flockRecord, _sealedRecord, _brineRecord;
        private static MethodInfo _soakPlaces, _standSoak, _protoOfSealed, _plural, _cratesKindIn, _cratesFit;
        private static MethodInfo _mindClear, _mindScaleDrinks, _mindClearDrinks, _jarsForget, _jarRefresh, _bowlReset;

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
                return new StateRecord { Store = (IDictionary)value, StoreReader = IntStoreReader.Create(value, record),
                    RecordType = record, Fields = fields.Select(key => Field(record, key)).ToArray() };
            }

            _skillet = TypeOf("SkilletItem");
            _panTrigger = Field(_skillet, "pan");
            _nativeVersion = Field(TypeOf("MindVittles"), "Version");
            var bakeLoad = assembly.GetType("Vittles.Bake+Load", throwOnError: true);
            _bakeProgress = Field(bakeLoad, "progress");
            _bakeKinds = Field(bakeLoad, "kinds");
            _jarSealed = Field(assembly.GetType("Vittles.Jars+Content", throwOnError: true), "sealedJar");
            var saltMeat = TypeOf("SaltMeat");
            _soakPlaces = Method(saltMeat, "SoakPlaces", typeof(ShipItemSoup), typeof(bool));
            _standSoak = Method(saltMeat, "Stand", typeof(StoveCookTrigger), typeof(ShipItemFood), typeof(ShipItemSoup));
            _plural = Method(saltMeat, "Plural", typeof(string));
            var crates = TypeOf("Crates");
            _cratesKindIn = Method(crates, "KindIn", typeof(ShipItem));
            _cratesFit = Method(crates, "Fit", typeof(GameObject), typeof(int), typeof(int));
            var mind = TypeOf("MindVittles");
            _mindClear = Method(mind, "Clear", typeof(Component));
            _mindScaleDrinks = Method(mind, "ScaleDrinks", typeof(Component), typeof(float));
            _mindClearDrinks = Method(mind, "ClearDrinks", typeof(Component));
            _jarsForget = Method(TypeOf("Jars"), "Forget", typeof(Component));
            _jarRefresh = Method(_jar, "Refresh");
            _bowlReset = Method(_bowl, "Reset");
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
                _flockRecord = Store("Hens", "_flocks", "portions", "eggs", "lastDay", "fedUntil"),
                Store("SaltMeat", "_casks", "closed", "openDays"),
                _sealedRecord = Store("SaltMeat", "_sealed", "day", "spoil", "dried", "how", "kind", "food"),
                Store("SaltMeat", "_clocks", "state", "hours", "packedDay"),
                _brineRecord = Store("SaltMeat", "_brine"),
            };
            _thin = AccessTools.Field(TypeOf("MindVittles"), "_thin")?.GetValue(null) as HashSet<int>;
            _drying = AccessTools.Field(saltMeat, "_drying")?.GetValue(null) as HashSet<int>;
            if (_thin != null && _drying != null)
                _records = _records.Concat(new[] { new StateRecord { Flags = _thin }, new StateRecord { Flags = _drying } }).ToArray();
            _flockEggs = Field(_flockRecord.RecordType, "eggs");
            _sealedFood = Field(_sealedRecord.RecordType, "food");
            _protoOfSealed = Method(saltMeat, "ProtoOf", _sealedRecord.RecordType);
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

        internal static bool TryGetSoakSlot(StoveCookTrigger trigger, out int potId, out int slotIndex)
        {
            potId = 0;
            slotIndex = -1;
            if (!Ready || trigger == null || trigger.stove != null) return false;
            var pot = trigger.GetComponentInParent<ShipItemSoup>();
            int id = Id(pot);
            if (pot == null || id == 0) return false;
            try
            {
                if (!(_soakPlaces.Invoke(null, new object[] { pot, false }) is IList list)) return false;
                int idx = list.IndexOf(trigger);
                if (idx < 0) return false;
                potId = id;
                slotIndex = idx;
                return true;
            }
            catch (Exception error) { Warn(error); return false; }
        }

        internal static StoveCookTrigger FindSoakSlot(int potId, int slotIndex)
        {
            if (!Ready || potId == 0 || slotIndex < 0 || slotIndex >= 8) return null;
            var pot = ItemSync.Instance?.FindByInstanceId(potId) as ShipItemSoup;
            if (pot == null) return null;
            try
            {
                if (!(_soakPlaces.Invoke(null, new object[] { pot, true }) is IList list)) return null;
                return slotIndex < list.Count ? list[slotIndex] as StoveCookTrigger : null;
            }
            catch (Exception error) { Warn(error); return null; }
        }

        internal static void StandInSoakSlot(StoveCookTrigger trigger, ShipItem item, int potId)
        {
            if (!Ready || trigger == null || !(item is ShipItemFood food)) return;
            var pot = ItemSync.Instance?.FindByInstanceId(potId) as ShipItemSoup;
            if (pot == null) return;
            try { _standSoak.Invoke(null, new object[] { trigger, food, pot }); }
            catch (Exception error) { Warn(error); }
        }

        internal static void SyncHostOperationChange(ShipItem item, float previousWater, ItemOperationChange change)
        {
            if (!Ready || item == null || change == null) return;
            try
            {
                if (item is ShipItemSoup soup && change.Has(ItemOperationFields.SoupDrink))
                {
                    float keep = previousWater > 0.0001f ? Mathf.Clamp01(soup.currentWater / previousWater) : 0f;
                    _mindScaleDrinks.Invoke(null, new object[] { soup, keep });
                    if (soup.currentWater <= 0.001f && soup.currentEnergy + soup.currentUncookedEnergy <= 0.01f)
                    {
                        _mindClear.Invoke(null, new object[] { soup });
                        _mindClearDrinks.Invoke(null, new object[] { soup });
                    }
                    soup.UpdateLookText();
                    return;
                }
                if (item is ShipItemBottle bottle && change.Has(ItemOperationFields.Health | ItemOperationFields.Amount) &&
                    bottle.health <= 0.001f)
                {
                    if (bottle.GetComponent(_jar) is Component jar && jar != null)
                    {
                        _jarsForget.Invoke(null, new object[] { bottle });
                        _jarRefresh.Invoke(jar, null);
                        bottle.UpdateLookText();
                    }
                    else if (bottle.GetComponent(_bowl) is Component bowl && bowl != null)
                    {
                        _bowlReset.Invoke(bowl, null);
                        bottle.UpdateLookText();
                    }
                }
            }
            catch (Exception error) { Warn(error); }
        }

        private static void SyncCrateAppearance(ShipItemCrate crate, int id)
        {
            var sealedEntry = _sealedRecord.Read(crate, id);
            if (sealedEntry != null)
            {
                var proto = _protoOfSealed.Invoke(null, new object[] { sealedEntry }) as GameObject;
                if (proto != null) ItemComponents.Set(crate, "containedPrefab", proto);
                crate.smokedFood = false;
                string food = _sealedFood.GetValue(sealedEntry) as string ?? "";
                if (!string.IsNullOrEmpty(food))
                    crate.name = "crate of " + (string)_plural.Invoke(null, new object[] { food });
                var protoItem = proto != null ? proto.GetComponent<ShipItem>() : null;
                if (protoItem != null)
                    crate.value = Mathf.Max(1, Mathf.Max(1, protoItem.value) * Mathf.Max(1, Mathf.RoundToInt(crate.amount)));
                return;
            }
            int kind = (int)_cratesKindIn.Invoke(null, new object[] { crate });
            if (kind >= 0)
            {
                float amount = crate.amount;
                float health = crate.health;
                _cratesFit.Invoke(null, new object[] { crate.gameObject, kind, Mathf.RoundToInt(amount) });
                crate.amount = amount;
                crate.health = health;
            }
        }

        [ThreadStatic]
        private static MemoryStream _captureStream;
        [ThreadStatic]
        private static BinaryWriter _captureWriter;

        private static bool BytesEqual(byte[] buffer, byte[] other, int length)
        {
            if (other == null || other.Length != length) return false;
            for (int i = 0; i < length; i++)
                if (buffer[i] != other[i]) return false;
            return true;
        }

        internal static byte[] CaptureState(ShipItem item, int instanceId = 0, byte[] previous = null, bool strict = false)
        {
            if (!Ready || item == null) return null;
            int id = instanceId != 0 ? instanceId : (item.GetComponent<SaveablePrefab>()?.instanceId ?? 0);
            if (id == 0) return null;
            try
            {
                int mask = 0;
                MemoryStream stream = _captureStream;
                BinaryWriter writer = _captureWriter;
                if (stream != null)
                {
                    stream.SetLength(0);
                    stream.Position = 0;
                }
                for (int i = 0; i < (strict ? _records.Length : LegacyStateRecords); i++)
                {
                    var record = _records[i];
                    if (i == 0 && !(item is ShipItemSoup)) continue;
                    if ((i == 1 || i == 2) && !(item is ShipItemBottle)) continue;
                    object value = record.Read(item, id);
                    if (value == null) continue;
                    if (i == 2 && (item.health <= 0f || item.amount != 16f)) continue;
                    mask |= 1 << i;
                    if (record.Flags != null) continue;
                    if (stream == null)
                    {
                        _captureStream = stream = new MemoryStream(256);
                        _captureWriter = writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                    }
                    if (stream.Length < sizeof(int))
                    {
                        stream.SetLength(sizeof(int));
                        stream.Position = sizeof(int);
                    }
                    if (record.Fields.Length == 0) WriteValue(writer, value);
                    else
                    {
                        for (int f = 0; f < record.Fields.Length; f++)
                            WriteValue(writer, record.Fields[f].GetValue(value));
                    }
                }
                if (mask == 0) { if (!strict) NoticeNativeCapture(item, id, null); return null; }
                if (stream == null)
                {
                    _captureStream = stream = new MemoryStream(64);
                    _captureWriter = writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                }
                if (stream.Length < sizeof(int)) stream.SetLength(sizeof(int));
                stream.Position = 0;
                writer.Write(mask);
                writer.Flush();
                int length = checked((int)stream.Length);
                if (length > ItemDetails.MaxVittlesData) throw new InvalidDataException("Vittles item exceeds the state limit.");
                byte[] buffer = stream.GetBuffer();
                if (previous != null && BytesEqual(buffer, previous, length)) { if (!strict) NoticeNativeCapture(item, id, previous); return previous; }
                byte[] result = new byte[length];
                Buffer.BlockCopy(buffer, 0, result, 0, length);
                if (!strict) NoticeNativeCapture(item, id, result);
                return result;
            }
            catch (Exception error) { if (strict) throw; Warn(error); return previous; }
            finally
            {
                if (_captureStream != null)
                {
                    _captureStream.SetLength(0);
                    _captureStream.Position = 0;
                }
            }
        }

        internal static void ApplyState(ShipItem item, byte[] payload, bool bound = false)
        {
            if (!Ready || (!bound && !Guest)) return;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || save.instanceId == 0) return;
            try
            {
                int id = save.instanceId;
                if (!bound && HasConfirmedBinding(item, id)) return;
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
                        if (!bound && i >= LegacyStateRecords) continue;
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
                    if (item is ShipItemCrate crate) SyncCrateAppearance(crate, id);
                }
            }
            catch (Exception error) { if (bound) throw; Warn(error); }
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
