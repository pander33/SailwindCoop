using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Economy Overhaul 1.2.0's trade offices (<c>World.State.office</c>, an <c>OfficeState</c>), mirrored
    /// from the host (<see cref="OfficeStateSync"/>). The offices are the host's: a client refuses the
    /// actions and skips the office's midnight and its fleet's trades, so its copy only changes through
    /// this mirror. EO redraws offices, clerks and cart prices from the state once a second
    /// (<c>OfficeSites.Poll</c>); a received state also asks it to redraw at once.
    ///
    /// <para>The fields travel by name: arrays of int, float and string, plus the layout of the
    /// treasury arrays, and from EO 1.3.3 the councils and developed ports
    /// (<c>EconomyOverhaulCompat.Council.cs</c>). Left out: the trade fleet's
    /// per-ship arrays (<c>fleet*</c>, indexed like the save's <c>playerFleet</c>, which is not
    /// mirrored) and <c>playerLook</c> (the local player's own look while Player Model edits a clerk).</para>
    /// </summary>
    internal static partial class EconomyOverhaulCompat
    {
        private const byte OfficeWireVersion = 1;
        private const byte KindInts = 1, KindFloats = 2, KindStrings = 3;
        private const string TreasuryRegionsField = "treasuryRegions";
        private const string RegionDayField = "regionDay";

        private static bool _officeResolved;
        private static FieldInfo _officeField, _officeTreasuryRegions, _officeWorldReady, _normalizedOffice;
        private static Type _officeType;
        private static FieldInfo[] _officeFields;
        private static Dictionary<string, FieldInfo> _officeByName;
        private static MethodInfo _officeRefresh;
        private static Func<int[]> _readOfficeHouses;

        internal static bool OfficesOn => AdapterOn && ResolveOffice();

        internal static bool OfficeWorldReady => AdapterOn && ResolveOffice() &&
            (_officeWorldReady == null || _officeWorldReady.GetValue(null) is true) && _state.GetValue(null) != null;

        private static bool ResolveOffice()
        {
            if (_officeResolved) return _officeFields != null;
            if (!Present || _state == null) return false;   // _state is found in Apply
            _officeResolved = true;
            try
            {
                _officeType = T("OfficeState");
                var stateType = _state?.FieldType;
                _officeField = stateType != null ? AccessTools.Field(stateType, "office") : null;
                if (_officeType == null || _officeField == null) return false;
                const BindingFlags fields = BindingFlags.Public | BindingFlags.Instance;
                var treasuryRegions = _officeType.GetField(TreasuryRegionsField, fields);
                if (treasuryRegions?.FieldType == typeof(int) && !treasuryRegions.IsInitOnly)
                    _officeTreasuryRegions = treasuryRegions;
                var list = new List<FieldInfo>();
                foreach (var f in _officeType.GetFields(fields))
                {
                    if (f.Name.StartsWith("fleet", StringComparison.Ordinal) || f.Name == "playerLook") continue;
                    if (f.FieldType == typeof(int[]) || f.FieldType == typeof(float[]) || f.FieldType == typeof(string[]) ||
                        (f.Name == RegionDayField && f.FieldType == typeof(int) && !f.IsInitOnly)) list.Add(f);
                }
                _officeFields = list.ToArray();
                _officeByName = new Dictionary<string, FieldInfo>();
                foreach (var f in _officeFields) _officeByName[f.Name] = f;
                var office = T("Office");
                var ready = _state.DeclaringType?.GetField("Ready", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                _officeWorldReady = ready?.FieldType == typeof(bool) ? ready : null;
                var normalized = office?.GetField("normalized", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                _normalizedOffice = normalized?.FieldType == _officeType && !normalized.IsInitOnly ? normalized : null;
                _officeRefresh = AccessTools.Method(T("OfficeSites"), "Refresh", new[] { typeof(int) });
                _readOfficeHouses = ResolveOfficeHouses(office);
                ResolveCouncil();
                Plugin.Logger.LogInfo("[EconomyOverhaul] trade offices mirrored: " + _officeFields.Length + " fields");
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[EconomyOverhaul] trade offices: " + e.Message);
                _officeFields = null;
                return false;
            }
        }

        private static Func<int[]> ResolveOfficeHouses(Type office)
        {
            if (office == null) return null;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            // EO 1.2.4 exposes a lazy property. Resolve the member now, but do not
            // read the catalog until applying a freshly received office snapshot.
            var property = office.GetProperty("Houses", flags, null, typeof(int[]), Type.EmptyTypes, null);
            var getter = property?.GetGetMethod(nonPublic: true);
            if (getter != null && getter.IsStatic)
                return () => (int[])getter.Invoke(null, null);

            // Older EO releases expose the same list as a static field.
            var field = office.GetField("Houses", flags);
            if (field != null && field.FieldType == typeof(int[]))
                return () => (int[])field.GetValue(null);
            return null;
        }

        /// <summary>Host: empty bytes clear the office mirror. Null means no state could be read.</summary>
        internal static byte[] ReadOffice()
        {
            if (!ResolveOffice()) return null;
            try
            {
                var state = _state.GetValue(null);
                if (state == null) return null;
                var office = _officeField.GetValue(state);
                if (office == null) return Array.Empty<byte>();
                int treasuryRegions = _officeTreasuryRegions != null ? (int)_officeTreasuryRegions.GetValue(office) : -1;
                var wagesRouting = ReadOfficeWageRouting(office, treasuryRegions);
                int[] council = ReadCouncil(office), growth = ReadPortGrowth();
                var w = new NetDataWriter();
                w.Put(OfficeWireVersion);
                w.Put(checked((byte)(_officeFields.Length + (treasuryRegions >= 0 ? 1 : 0) + (wagesRouting != null ? 1 : 0) +
                    (council != null ? 1 : 0) + (growth != null ? 1 : 0))));
                foreach (var f in _officeFields)
                {
                    w.Put(f.Name);
                    var value = f.GetValue(office);
                    if (f.FieldType == typeof(int))
                    {
                        w.Put(KindInts);
                        w.Put(1);
                        w.Put((int)value);
                    }
                    else if (f.FieldType == typeof(int[]))
                    {
                        w.Put(KindInts);
                        var a = (int[])value; w.Put(a != null ? a.Length : -1);
                        if (a != null) foreach (int v in a) w.Put(v);
                    }
                    else if (f.FieldType == typeof(float[]))
                    {
                        w.Put(KindFloats);
                        var a = (float[])value; w.Put(a != null ? a.Length : -1);
                        if (a != null) foreach (float v in a) w.Put(v);
                    }
                    else
                    {
                        w.Put(KindStrings);
                        var a = (string[])value; w.Put(a != null ? a.Length : -1);
                        if (a != null) foreach (string v in a) { w.Put(v != null); if (v != null) w.Put(v); }
                    }
                }
                // V1 already skips unrecognized named arrays. Older Coop readers can
                // continue to apply the other fields, and the server stores this blob unchanged.
                void Extra(string name, int[] extra)
                {
                    if (extra == null) return;
                    w.Put(name);
                    w.Put(KindInts);
                    w.Put(extra.Length);
                    foreach (int value in extra) w.Put(value);
                }
                Extra(TreasuryRegionsField, treasuryRegions >= 0 ? new[] { treasuryRegions } : null);
                Extra(OfficeWagesReceipt.TreasuryRoutingField, wagesRouting);
                Extra(CouncilWireField, council);
                Extra(GrowthWireField, growth);
                return w.CopyData();
            }
            catch (Exception e) { Fault("read offices", e); return null; }
        }

        /// <summary>Client: the host's office state over the local copy, then the offices redrawn.</summary>
        internal static bool WriteOffice(byte[] data)
        {
            if (data == null || !OfficeWorldReady) return false;
            try
            {
                var state = _state.GetValue(null);
                if (state == null) return false;
                if (data.Length == 0)
                {
                    if (_officeField.GetValue(state) == null) return true;
                    _officeField.SetValue(state, null);
                    AccessTools.Method(T("OfficeSites"), "Clear")?.Invoke(null, null);
                    AccessTools.Method(T("OfficeCarts"), "Restore")?.Invoke(null, null);
                    WritePortGrowth(Array.Empty<int>()); // ports are developed only through an office
                    RefreshCouncil();
                    return true;
                }
                var r = new NetDataReader(data);
                if (r.GetByte() != OfficeWireVersion) return false;
                int count = r.GetByte();
                if (count == 0) return false;
                // Read whole before touching the state: a malformed packet leaves the copy as it was.
                var values = new List<KeyValuePair<FieldInfo, object>>(count);
                var names = new HashSet<string>(StringComparer.Ordinal);
                int? treasuryRegions = null;
                bool hasCouncil = false;
                Array council = null;
                int[] growth = null;
                for (int i = 0; i < count; i++)
                {
                    string name = r.GetString();
                    if (!names.Add(name)) throw new FormatException("Duplicate office field " + name);
                    byte kind = r.GetByte();
                    int length = r.GetInt();
                    if (length < -1 || length > r.AvailableBytes) throw new FormatException("office field " + name + " length " + length);
                    object value = null;
                    if (kind == KindInts)
                    {
                        if (length >= 0) { var a = new int[length]; for (int k = 0; k < length; k++) a[k] = r.GetInt(); value = a; }
                    }
                    else if (kind == KindFloats)
                    {
                        if (length >= 0) { var a = new float[length]; for (int k = 0; k < length; k++) a[k] = r.GetFloat(); value = a; }
                    }
                    else if (kind == KindStrings)
                    {
                        if (length >= 0) { var a = new string[length]; for (int k = 0; k < length; k++) a[k] = r.GetBool() ? r.GetString() : null; value = a; }
                    }
                    else throw new FormatException("office field " + name + " kind " + kind);
                    if (_officeTreasuryRegions != null && name == TreasuryRegionsField)
                    {
                        if (treasuryRegions.HasValue || !(value is int[] regions) || regions.Length != 1 || regions[0] < 0)
                            throw new FormatException("Invalid office treasury region count");
                        treasuryRegions = regions[0];
                        continue;
                    }
                    if (_council != null && name == CouncilWireField)
                    {
                        council = DecodeCouncil(value as int[]);
                        hasCouncil = true;
                        continue;
                    }
                    if (_developed != null && name == GrowthWireField)
                    {
                        CheckPortGrowth(growth = value as int[]);
                        continue;
                    }
                    // Unknown names stay extensible. A mistyped known field must not
                    // leave the previous office balance in an apparently applied snapshot.
                    if (_officeByName.TryGetValue(name, out var field))
                    {
                        if (field.FieldType == typeof(int))
                        {
                            if (!(value is int[] day) || day.Length != 1)
                                throw new FormatException("Invalid office " + name);
                            values.Add(new KeyValuePair<FieldInfo, object>(field, day[0]));
                            continue;
                        }
                        byte expected = field.FieldType == typeof(int[]) ? KindInts :
                            field.FieldType == typeof(float[]) ? KindFloats : KindStrings;
                        if (kind != expected) throw new FormatException("Wrong office field type for " + name);
                        values.Add(new KeyValuePair<FieldInfo, object>(field, value));
                    }
                }
                if (r.AvailableBytes != 0 || values.Count == 0) return false;
                if (treasuryRegions.GetValueOrDefault() > 0)
                {
                    // EO treats a partial row as unusable. Reject before applying
                    // anything rather than allow Refresh to zero the received arrays.
                    foreach (var pair in values)
                        if ((pair.Key.Name == "treasury" || pair.Key.Name == "earned") &&
                            pair.Value is int[] entries && entries.Length % treasuryRegions.Value != 0)
                            throw new FormatException("Invalid office " + pair.Key.Name + " layout");
                }
                var existing = _officeField.GetValue(state);
                var office = existing ?? Activator.CreateInstance(_officeType);
                // EO may reshape treasury and earnings as soon as the office is read.
                // Apply the sender's row count before publishing or refreshing the snapshot.
                if (treasuryRegions.HasValue) _officeTreasuryRegions.SetValue(office, treasuryRegions.Value);
                foreach (var pair in values) pair.Key.SetValue(office, pair.Value);
                if (hasCouncil) _council.SetValue(office, council);
                if (existing == null) _officeField.SetValue(state, office);
                // EO 1.2.4 caches normalization by object identity. Replacing the arrays
                // in-place must let Slots() merge the local house catalog again, even if
                // the same OfficeState was normalized during the previous refresh.
                else if (ReferenceEquals(_normalizedOffice?.GetValue(null), office))
                    _normalizedOffice.SetValue(null, null);
                if (growth != null) WritePortGrowth(growth);
                RefreshCouncil();
                if (_officeRefresh != null && _readOfficeHouses != null)
                {
                    var houses = _readOfficeHouses();
                    if (houses != null)
                        foreach (int house in houses) _officeRefresh.Invoke(null, new object[] { house });
                }
                return true;
            }
            catch (Exception e) { Fault("write offices", e); return false; }
        }
    }
}
