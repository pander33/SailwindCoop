using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // A selected native authority chooses its real treasury
    // slot (region-to-currency mapping), but cannot use a wage receipt to change other fields.
    internal static class OfficeWagesSnapshot
    {
        private static readonly string[] Records = { "recDay", "recHouse", "recKind", "recCoin", "recAmount" };
        private static readonly string[] RegionTotals = { "regionShares", "regionWages", "regionClerk", "regionCouncil", "regionFrom", "regionDay" };

        private sealed class Field
        {
            internal ArraySegment<byte> Raw;
            internal int[] Integers;
        }

        internal static bool IsPayment(byte[] before, byte[] after, OfficeWagesRequest debt, double[] smooth = null)
        {
            if (!debt.Valid || !TryRead(before, out var a) || !TryRead(after, out var b) || a.Count != b.Count)
                return false;
            bool regional = a.ContainsKey("regionDay");
            foreach (var f in a)
            {
                if (!b.TryGetValue(f.Key, out var next)) return false;
                if (regional && Array.IndexOf(RegionTotals, f.Key) >= 0) continue;
                if (f.Key == "treasury" || f.Key == "wages" || f.Key == "owedSince" || Array.IndexOf(Records, f.Key) >= 0)
                    continue;
                if (!SameBytes(f.Value.Raw, next.Raw)) return false;
            }
            int[] houses = Ints(a, "houses");
            if (houses == null) return false;
            int slot = Array.IndexOf(houses, (int)debt.House);
            if (slot < 0 || Array.LastIndexOf(houses, (int)debt.House) != slot) return false;
            if (!UpdatedCell(Ints(a, "wages"), Ints(b, "wages"), slot, debt.Amount) ||
                !UpdatedCell(Ints(a, "owedSince"), Ints(b, "owedSince"), slot, debt.Since)) return false;
            var regions = Ints(a, "treasuryRegions");
            var oldFunds = Ints(a, "treasury");
            var newFunds = Ints(b, "treasury");
            if (regions?.Length != 1 || regions[0] <= 0 || oldFunds == null || newFunds == null ||
                oldFunds.Length != newFunds.Length || oldFunds.Length % regions[0] != 0) return false;
            int row = oldFunds.Length / regions[0];
            int[] routing = Ints(a, OfficeWagesReceipt.TreasuryRoutingField);
            if (routing == null || routing.Length != 2 * houses.Length || row <= debt.Currency) return false;
            int region = routing[2 * slot];
            if (region < 0 || region >= regions[0] || routing[2 * slot + 1] != debt.Currency) return false;
            int expectedIndex = region * row + debt.Currency;
            for (int i = 0; i < oldFunds.Length; i++)
            {
                if (i == expectedIndex)
                {
                    if (oldFunds[i] < debt.Amount || oldFunds[i] - debt.Amount != newFunds[i]) return false;
                }
                else if (oldFunds[i] != newFunds[i]) return false;
            }
            return UpdatedRecords(a, b, debt, houses, routing, region) &&
                (!regional || UpdatedRegionTotals(a, b, debt, region, regions[0], smooth));
        }

        private static bool UpdatedRegionTotals(Dictionary<string, Field> before, Dictionary<string, Field> after,
            OfficeWagesRequest debt, int region, int regions, double[] smooth)
        {
            const int days = 30;
            var previous = Ints(before, "regionDay");
            var current = Ints(after, "regionDay");
            if (previous?.Length != 1 || current?.Length != 1 || previous[0] < 0 || previous[0] > debt.Day ||
                current[0] != debt.Day || smooth == null || debt.Currency >= smooth.Length ||
                !(smooth[debt.Currency] > 0) || double.IsInfinity(smooth[debt.Currency])) return false;
            double debit = Math.Round(debt.Amount / smooth[debt.Currency]);
            int elapsed = Math.Min(days, debt.Day - previous[0]);
            foreach (string name in RegionTotals)
            {
                if (name == "regionDay") continue;
                var next = Ints(after, name);
                if (next == null || !before.TryGetValue(name, out var original) ||
                    original.Raw.Array[original.Raw.Offset] != 1) return false;
                var prior = original.Integers ?? Array.Empty<int>();
                bool start = name == "regionFrom";
                if (next.Length != Math.Max(prior.Length, regions * (start ? 1 : days))) return false;
                for (int index = 0; index < next.Length; index++)
                {
                    int expected = index < prior.Length ? prior[index] : 0;
                    if (start)
                    {
                        if (index == region && expected <= 0) expected = debt.Day + 1;
                    }
                    else
                    {
                        int age = (debt.Day % days + days - index % days) % days;
                        if (age < elapsed) expected = 0;
                        if (name == "regionClerk" && index / days == region && age == 0)
                            expected = (int)Math.Max(int.MinValue, expected - debit);
                    }
                    if (next[index] != expected) return false;
                }
            }
            return true;
        }

        private static bool SameBytes(ArraySegment<byte> a, ArraySegment<byte> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a.Array[a.Offset + i] != b.Array[b.Offset + i]) return false;
            return true;
        }

        private static bool UpdatedCell(int[] a, int[] b, int slot, int expected)
        {
            if (a == null || b == null || a.Length != b.Length || slot >= a.Length || a[slot] != expected || b[slot] != 0)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (i != slot && a[i] != b[i]) return false;
            return true;
        }

        private static bool UpdatedRecords(Dictionary<string, Field> a, Dictionary<string, Field> b,
            OfficeWagesRequest debt, int[] houses, int[] routing, int region)
        {
            var old = new int[Records.Length][];
            var next = new int[Records.Length][];
            for (int i = 0; i < Records.Length; i++)
            {
                old[i] = Ints(a, Records[i]) ?? Array.Empty<int>();
                next[i] = Ints(b, Records[i]);
                if (next[i] == null || next[i].Length == 0 || next[i].Length != next[0].Length ||
                    old[i].Length != old[0].Length) return false;
            }
            int n = next[0].Length - 1;
            if (n > old[0].Length || old[0].Length - n > 1 ||
                next[0][n] != debt.Day || next[1][n] != debt.House || next[2][n] != 3 ||
                next[3][n] != debt.Currency || next[4][n] != -debt.Amount) return false;
            // WagesPaid never merges. Native only prunes the oldest record in
            // this region when its journal already has 40 entries.
            int oldestInRegion = -1, entriesHere = 0;
            for (int r = 0; r < old[0].Length; r++)
            {
                int recordSlot = Array.IndexOf(houses, old[1][r]);
                if (recordSlot < 0 || routing[2 * recordSlot] < 0) return false;
                if (routing[2 * recordSlot] != region) continue;
                if (oldestInRegion < 0) oldestInRegion = r;
                entriesHere++;
            }
            if (entriesHere > 40 || old[0].Length - n != (entriesHere == 40 ? 1 : 0)) return false;
            int nextIndex = 0;
            for (int r = 0; r < old[0].Length; r++)
            {
                if (entriesHere == 40 && r == oldestInRegion) continue;
                for (int f = 0; f < Records.Length; f++)
                    if (old[f][r] != next[f][nextIndex]) return false;
                nextIndex++;
            }
            return nextIndex == n;
        }

        private static int[] Ints(Dictionary<string, Field> fields, string name) =>
            fields.TryGetValue(name, out Field field) ? field.Integers : null;

        private static bool TryRead(byte[] data, out Dictionary<string, Field> fields)
        {
            fields = null;
            if (data == null || data.Length < 2 || data.Length > OfficeStateMsg.MaxBytes) return false;
            try
            {
                var r = new NetDataReader(data);
                if (r.GetByte() != 1) return false;
                int count = r.GetByte();
                if (count == 0 || count > 64) return false;
                var values = new Dictionary<string, Field>(count, StringComparer.Ordinal);
                for (int f = 0; f < count; f++)
                {
                    if (!r.TryGetString(out string name) || string.IsNullOrEmpty(name) || name.Length > 40 ||
                        r.AvailableBytes < 5 || values.ContainsKey(name)) return false;
                    int start = r.Position;
                    byte kind = r.GetByte();
                    int len = r.GetInt();
                    if (len < -1 || kind < 1 || kind > 3) return false;
                    int[] ints = null;
                    if (len >= 0)
                    {
                        if (kind == 1 || kind == 2)
                        {
                            if (len > r.AvailableBytes / sizeof(int)) return false;
                            if (kind == 1)
                            {
                                ints = new int[len];
                                for (int i = 0; i < len; i++) ints[i] = r.GetInt();
                            }
                            else r.SkipBytes(len * sizeof(float));
                        }
                        else
                        {
                            if (len > r.AvailableBytes) return false;
                            for (int i = 0; i < len; i++)
                            {
                                if (r.AvailableBytes == 0) return false;
                                byte present = r.GetByte();
                                if (present > 1 || present == 1 && !r.TryGetString(out _)) return false;
                            }
                        }
                    }
                    values.Add(name, new Field { Integers = ints, Raw = new ArraySegment<byte>(data, start, r.Position - start) });
                }
                if (r.AvailableBytes != 0) return false;
                fields = values;
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
