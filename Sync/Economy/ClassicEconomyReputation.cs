using System;
using System.Collections.Generic;
using System.Globalization;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Tariff reputation is earned only in this host world. Steam reconnects use the
    /// identity bound to the transport; unauthenticated LAN endpoints use a session ledger.
    /// No client-provided profile, player name, GUID, tariff or reputation reaches this ledger.
    /// </summary>
    internal sealed class ClassicEconomyReputation
    {
        private const string Prefix = "SailwindCoop.EO.FeeReputation.Steam.";
        internal const int PointsCap = 999999;
        private readonly Dictionary<uint, int[]> _lanPoints = new Dictionary<uint, int[]>();

        internal void Clear() => _lanPoints.Clear();

        internal static bool HasPrivateEntries(Dictionary<string, string> save)
        {
            if (save == null) return false;
            foreach (string key in save.Keys)
                if (key.StartsWith(Prefix, StringComparison.Ordinal)) return true;
            return false;
        }

        internal static bool StripFromGuestSnapshot(Dictionary<string, string> save)
        {
            if (save == null) return false;
            var privateKeys = new List<string>();
            foreach (string key in save.Keys)
                if (key.StartsWith(Prefix, StringComparison.Ordinal)) privateKeys.Add(key);
            foreach (string key in privateKeys) save.Remove(key);
            return privateKeys.Count != 0;
        }

        internal int[] Read(Dictionary<string, string> save, uint actor, ulong steamId, int accounts)
        {
            var points = new int[accounts];
            if (actor == 0) return points;
            if (steamId == 0)
            {
                if (_lanPoints.TryGetValue(actor, out int[] existing))
                    Array.Copy(existing, points, Math.Min(existing.Length, points.Length));
                return points;
            }

            if (save == null || !save.TryGetValue(Key(steamId), out string raw) || raw == null ||
                raw.Length > 8 * Math.Max(accounts, 32)) return points;
            string[] rows = raw.Split(',');
            for (int i = 0; i < Math.Min(rows.Length, points.Length); i++)
                if (int.TryParse(rows[i], NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                    points[i] = Math.Min(PointsCap, value);
            return points;
        }

        internal bool Add(Dictionary<string, string> save, uint actor, ulong steamId, int[] deltas)
        {
            if (actor == 0 || (steamId != 0 && save == null)) return false;
            var points = Read(save, actor, steamId, deltas.Length);
            bool changed = false;
            for (int i = 0; i < points.Length; i++)
            {
                int next = (int)Math.Max(0, Math.Min(PointsCap, (long)points[i] + deltas[i]));
                changed |= next != points[i];
                points[i] = next;
            }
            if (!changed) return false;
            if (steamId == 0) _lanPoints[actor] = points;
            else
            {
                string[] rows = Array.ConvertAll(points, x => x.ToString(CultureInfo.InvariantCulture));
                save[Key(steamId)] = string.Join(",", rows);
            }
            return true;
        }

        internal static void RecordAward(int[] awards, int account, int amount)
        {
            if (awards == null || account < 0 || account >= awards.Length) return;
            awards[account] = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, (long)awards[account] + amount));
        }

        private static string Key(ulong steamId) => Prefix + steamId.ToString(CultureInfo.InvariantCulture);
    }
}
