using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib.Utils;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// EO 1.3.3: the Council Chamber and the ports the offices developed. Both decide a port's capacity
    /// (<c>Economy.Cap</c>) and the council also prices trades and spends the treasury at midnight, so
    /// every machine and the next economy authority need the same ones.
    ///
    /// <para>They travel inside the office snapshot (<see cref="ReadOffice"/>) as two named int arrays.
    /// An older reader skips unknown names, and the server stores the snapshot unchanged.</para>
    /// </summary>
    internal static partial class EconomyOverhaulCompat
    {
        private const string CouncilWireField = "coopCouncil", GrowthWireField = "coopPortGrowth";
        private const int MaxCouncils = 64, MaxCouncilBytes = 40 * 1024, MaxDevelopLevel = 64;

        private static FieldInfo _council, _developed, _kept;
        private static FieldInfo[] _councilFields, _traderFields;
        private static MethodInfo _councilRefresh;
        private static int _councilSchema;

        private static void ResolveCouncil()
        {
            _council = _developed = _kept = null;
            _councilFields = _traderFields = null;
            _councilRefresh = null;
            var market = T("MarketState");
            var developed = market != null ? AccessTools.Field(market, "developed") : null;
            var kept = market != null ? AccessTools.Field(market, "kept") : null;
            if (developed?.FieldType == typeof(int) && kept?.FieldType == typeof(float)) { _developed = developed; _kept = kept; }

            var council = _officeType.GetField("council", BindingFlags.Public | BindingFlags.Instance);
            var councilType = council?.FieldType.IsArray == true ? council.FieldType.GetElementType() : null;
            var traderType = T("TraderState");
            var refresh = T("Council") != null ? AccessTools.Method(T("Council"), "Refresh", new[] { typeof(int) }) : null;
            if (councilType == null || traderType == null || refresh == null) return;
            var councilFields = CopiedFields(councilType, traderType);
            var traderFields = CopiedFields(traderType, null);
            if (councilFields == null || traderFields == null)
            {
                Plugin.Logger.LogWarning("[EconomyOverhaul] council state has an unknown layout; it is not mirrored");
                return;
            }
            _council = council; _councilFields = councilFields; _traderFields = traderFields; _councilRefresh = refresh;
            uint hash = 2166136261;
            foreach (var fields in new[] { councilFields, traderFields })
                foreach (var f in fields)
                    foreach (char c in f.Name + ":" + f.FieldType.Name + ";") hash = unchecked((hash ^ c) * 16777619);
            _councilSchema = unchecked((int)hash);
        }

        private static FieldInfo[] CopiedFields(Type type, Type nested)
        {
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
            Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var f in fields)
            {
                var t = f.FieldType;
                if (t != typeof(int) && t != typeof(float) && t != typeof(double) && t != typeof(bool) && t != typeof(string) &&
                    t != typeof(int[]) && t != typeof(double[]) && (nested == null || t != nested.MakeArrayType())) return null;
            }
            return fields;
        }

        /// <summary>Null when this EO has no council; empty when the office has none.</summary>
        private static int[] ReadCouncil(object office)
        {
            if (_council == null) return null;
            if (!(_council.GetValue(office) is Array councils)) return Array.Empty<int>();
            var w = new NetDataWriter();
            w.Put(_councilSchema);
            w.Put(councils.Length);
            foreach (object council in councils) PutObject(w, council, _councilFields);
            if (councils.Length > MaxCouncils || w.Length > MaxCouncilBytes)
            {
                Fault("read council", new InvalidOperationException("too large to send: " + w.Length + " bytes"));
                return null;
            }
            var packed = new int[1 + (w.Length + 3) / 4];
            packed[0] = w.Length;
            Buffer.BlockCopy(w.Data, 0, packed, sizeof(int), w.Length);
            return packed;
        }

        // Reads the whole council before anything is applied. Throws on a malformed one.
        private static Array DecodeCouncil(int[] packed)
        {
            if (packed == null) throw new FormatException("Missing council");
            if (packed.Length == 0) return null;
            int bytes = packed[0];
            if (bytes < 8 || bytes > MaxCouncilBytes || packed.Length != 1 + (bytes + 3) / 4) throw new FormatException("Invalid council length");
            var data = new byte[bytes];
            Buffer.BlockCopy(packed, sizeof(int), data, 0, bytes);
            var r = new NetDataReader(data);
            if (r.GetInt() != _councilSchema) throw new FormatException("Council layout differs");
            int count = r.GetInt();
            if (count < 0 || count > MaxCouncils) throw new FormatException("Invalid council count");
            var type = _council.FieldType.GetElementType();
            var result = Array.CreateInstance(type, count);
            for (int i = 0; i < count; i++) result.SetValue(GetObject(r, type, _councilFields), i);
            if (r.AvailableBytes != 0) throw new FormatException("Trailing council data");
            return result;
        }

        // Most fields of a trader are empty, so a bitmap names the ones that follow.
        private static void PutObject(NetDataWriter w, object source, FieldInfo[] fields)
        {
            w.Put(source != null);
            if (source == null) return;
            var values = new object[fields.Length];
            var present = new byte[(fields.Length + 7) / 8];
            for (int i = 0; i < fields.Length; i++)
            {
                var value = fields[i].GetValue(source);
                if (value == null || value is int n && n == 0 || value is bool b && !b ||
                    value is double d && BitConverter.DoubleToInt64Bits(d) == 0 || value is float f && f == 0f) continue;
                values[i] = value;
                present[i / 8] |= (byte)(1 << (i % 8));
            }
            foreach (byte part in present) w.Put(part);
            foreach (var value in values)
            {
                switch (value)
                {
                    case null: break;
                    case int v: w.Put(v); break;
                    case float v: w.Put(v); break;
                    case double v: w.Put(v); break;
                    case bool _: break; // its bit is the value
                    case string v: w.Put(v); break;
                    case int[] v: w.Put(v.Length); foreach (int x in v) w.Put(x); break;
                    case double[] v: w.Put(v.Length); foreach (double x in v) w.Put(x); break;
                    case Array v: w.Put(v.Length); foreach (object x in v) PutObject(w, x, _traderFields); break;
                }
            }
        }

        private static object GetObject(NetDataReader r, Type type, FieldInfo[] fields)
        {
            if (!r.GetBool()) return null;
            var present = new byte[(fields.Length + 7) / 8];
            for (int i = 0; i < present.Length; i++) present[i] = r.GetByte();
            var result = Activator.CreateInstance(type);
            for (int i = 0; i < fields.Length; i++)
            {
                var t = fields[i].FieldType;
                bool set = (present[i / 8] & (1 << (i % 8))) != 0;
                object value;
                if (!set) value = t.IsValueType ? Activator.CreateInstance(t) : null;
                else if (t == typeof(int)) value = r.GetInt();
                else if (t == typeof(float)) value = r.GetFloat();
                else if (t == typeof(double)) value = r.GetDouble();
                else if (t == typeof(bool)) value = true;
                else if (t == typeof(string)) value = r.GetString();
                else
                {
                    int length = r.GetInt();
                    int size = t == typeof(int[]) ? sizeof(int) : t == typeof(double[]) ? sizeof(double) : 1;
                    if (length < 0 || length > r.AvailableBytes / size) throw new FormatException("council field " + fields[i].Name + " length " + length);
                    var item = t.GetElementType();
                    var array = Array.CreateInstance(item, length);
                    for (int k = 0; k < length; k++)
                        array.SetValue(item == typeof(int) ? r.GetInt() : item == typeof(double) ? r.GetDouble() : GetObject(r, item, _traderFields), k);
                    value = array;
                }
                fields[i].SetValue(result, value);
            }
            return result;
        }

        /// <summary>(port, level, bits of the kept capacity) of every developed port, in port order.</summary>
        private static int[] ReadPortGrowth()
        {
            if (_developed == null || !(_worldMarkets?.GetValue(null) is IDictionary markets)) return null;
            var ports = new List<int>();
            foreach (DictionaryEntry pair in markets)
                if (pair.Value != null && ((int)_developed.GetValue(pair.Value) != 0 || (float)_kept.GetValue(pair.Value) != 0f)) ports.Add((int)pair.Key);
            ports.Sort();
            var result = new int[ports.Count * 3];
            for (int i = 0; i < ports.Count; i++)
            {
                result[3 * i] = ports[i];
                result[3 * i + 1] = (int)_developed.GetValue(markets[ports[i]]);
                result[3 * i + 2] = BitConverter.ToInt32(BitConverter.GetBytes((float)_kept.GetValue(markets[ports[i]])), 0);
            }
            return result;
        }

        private static float KeptCapacity(int bits) => BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);

        private static void CheckPortGrowth(int[] rows)
        {
            if (rows == null || rows.Length % 3 != 0) throw new FormatException("Invalid port growth");
            for (int i = 0; i < rows.Length; i += 3)
            {
                float kept = KeptCapacity(rows[i + 2]);
                if (rows[i] < 0 || rows[i] > short.MaxValue || i > 0 && rows[i] <= rows[i - 3] ||
                    rows[i + 1] < 0 || rows[i + 1] > MaxDevelopLevel || float.IsNaN(kept) || float.IsInfinity(kept))
                    throw new FormatException("Invalid port growth row");
            }
        }

        private static void WritePortGrowth(int[] rows)
        {
            if (_developed == null || _marketData == null || !(_worldMarkets?.GetValue(null) is IDictionary markets)) return;
            var next = new Dictionary<int, int>();
            for (int i = 0; i < rows.Length; i += 3) next[rows[i]] = i;
            var ports = new HashSet<int>(next.Keys);
            foreach (object port in markets.Keys) ports.Add((int)port);
            foreach (int port in ports)
            {
                bool listed = next.TryGetValue(port, out int at);
                var market = listed ? _marketData.Invoke(null, new object[] { port }) : markets[port];
                if (market == null) continue;
                int level = listed ? rows[at + 1] : 0;
                float kept = listed ? KeptCapacity(rows[at + 2]) : 0f;
                if ((int)_developed.GetValue(market) == level && (float)_kept.GetValue(market) == kept) continue;
                _developed.SetValue(market, level);
                _kept.SetValue(market, kept);
                ApplyCapacity(market, port, (float)_bonus.GetValue(market));
            }
        }

        /// <summary>
        /// Applies a bonus as EO does. <c>Award</c> also cuts the stored bonus down to the local limit,
        /// which is too low until the port's level and council arrive. <c>Cap</c> limits it when it is
        /// read, so the authority's value is put back.
        /// </summary>
        private static void ApplyCapacity(object market, int port, float bonus)
        {
            _bonus.SetValue(market, bonus);
            _award.Invoke(null, new object[] { port, 0f });
            _bonus.SetValue(market, bonus);
        }

        /// <summary>
        /// A mirroring client skips the council's midnight, where EO recalculates its effects. They also
        /// depend on the house, which can arrive after the snapshot, so the client asks for them regularly.
        /// </summary>
        internal static void RefreshCouncil()
        {
            if (_councilRefresh == null || !OfficeWorldReady) return;
            try
            {
                var office = _officeField.GetValue(_state.GetValue(null));
                int regions = office != null && _council.GetValue(office) is Array councils ? councils.Length : 0;
                // Also the regions of a council that is gone: EO ignores numbers above its own count.
                _councilRegions = Math.Max(_councilRegions, regions);
                for (int region = 0; region < _councilRegions; region++) _councilRefresh.Invoke(null, new object[] { region });
            }
            catch (Exception e) { Fault("refresh council", e); }
        }

        private static int _councilRegions;
    }
}
