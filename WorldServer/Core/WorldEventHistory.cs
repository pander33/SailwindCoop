using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    /// <summary>What happened to ships and players, as a file of lines that the web panel reads, also while the server is
    /// stopped. Not part of the world: losing it loses nothing but the past.</summary>
    internal sealed class WorldEventHistory : IDisposable
    {
        private const int MaxWaiting = 1000, MaxText = 200;

        private struct Seen
        {
            internal Guid Owner, Crew;
            internal bool Private;
            internal ushort Boat;
            internal string Name;
        }

        private readonly string _file;
        private readonly Action<string> _log;
        private readonly long _maxBytes;
        private readonly List<string> _waiting = new List<string>();
        private Dictionary<Guid, Seen> _ships;
        private Dictionary<Guid, Guid> _crews;
        private bool _failed, _exists;

        /// <summary>The admin action that causes what is written now, or empty.</summary>
        internal string Operation { get; set; } = "";

        internal WorldEventHistory(string file, Action<string> log, long maxBytes = 4194304)
        {
            _file = file;
            _log = log;
            _maxBytes = maxBytes;
        }

        /// <summary>The panel builds the same name from the world ID.</summary>
        internal static string FileNameFor(string worldId)
        {
            worldId = worldId ?? "";
            if (Regex.IsMatch(worldId, @"\A[A-Za-z0-9_-]{1,100}\z")) return worldId;
            using (SHA256 sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(worldId)).Select(b => b.ToString("x2")));
        }

        internal void Append(string kind, Guid vessel, ushort boat, Guid player, string name, string text)
        {
            var row = new Row { ["utcMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["kind"] = kind };
            if (vessel != Guid.Empty) row["vesselId"] = vessel.ToString("N");
            if (boat != 0) row["boat"] = (int)boat;
            if (player != Guid.Empty) row["playerId"] = player.ToString("N");
            if (!string.IsNullOrEmpty(name)) row["name"] = OneLine(name);
            if (!string.IsNullOrEmpty(Operation)) row["op"] = Operation;
            if (!string.IsNullOrEmpty(text)) row["text"] = OneLine(text);
            _waiting.Add(SimpleJson.SerializeObject(row, false));
            if (_waiting.Count > MaxWaiting) _waiting.RemoveRange(0, _waiting.Count - MaxWaiting);
        }

        private static string OneLine(string value)
        {
            var line = new StringBuilder(value.Length <= MaxText ? value : value.Substring(0, MaxText));
            for (int i = 0; i < line.Length; i++) if (char.IsControl(line[i])) line[i] = ' ';
            return line.ToString();
        }

        /// <summary>Writes what changed since the last call. The first call only remembers.</summary>
        internal void ObserveOwnership(WorldDatabase db)
        {
            string Player(Guid id) => id == Guid.Empty ? "—" : db.Players.TryGetValue(id, out PlayerRecord p) && !string.IsNullOrEmpty(p?.Name) ? p.Name : "?";
            string Crew(Guid id) => id == Guid.Empty ? "—" : db.Crews.TryGetValue(id, out CrewRecord c) && !string.IsNullOrEmpty(c?.Name) ? c.Name : "?";
            var ships = new Dictionary<Guid, Seen>(db.Vessels.Count);
            foreach (VesselRecord ship in db.Vessels.Values)
            {
                if (ship == null) continue;
                Seen now = See(ship);
                ships[ship.VesselId] = now;
                if (_ships == null || !_ships.TryGetValue(ship.VesselId, out Seen old)) continue;
                if (old.Owner != now.Owner) Append("owner", ship.VesselId, now.Boat, Guid.Empty, now.Name, Player(old.Owner) + " → " + Player(now.Owner));
                if (old.Crew != now.Crew) Append("crew", ship.VesselId, now.Boat, Guid.Empty, now.Name, Crew(old.Crew) + " → " + Crew(now.Crew));
                if (old.Private != now.Private) Append("access", ship.VesselId, now.Boat, Guid.Empty, now.Name, now.Private ? "owner" : "all");
            }
            if (_ships != null)
                foreach (KeyValuePair<Guid, Seen> gone in _ships)
                    if (!ships.ContainsKey(gone.Key)) Append("removed", gone.Key, gone.Value.Boat, Guid.Empty, gone.Value.Name, "");
            _ships = ships;

            var crews = new Dictionary<Guid, Guid>(db.Players.Count);
            foreach (PlayerRecord player in db.Players.Values)
            {
                if (player == null) continue;
                crews[player.PlayerId] = player.CrewId;
                if (_crews != null && _crews.TryGetValue(player.PlayerId, out Guid old) && old != player.CrewId)
                    Append("player_crew", Guid.Empty, 0, player.PlayerId, player.Name, Crew(old) + " → " + Crew(player.CrewId));
            }
            _crews = crews;
        }

        /// <summary>A new ship, so that its sale a moment later is noticed too.</summary>
        internal void Remember(VesselRecord ship)
        {
            if (_ships != null) _ships[ship.VesselId] = See(ship);
        }

        private static Seen See(VesselRecord ship) => new Seen
        {
            Owner = ship.OriginalOwnerPlayerId, Crew = ship.OwnerCrewId, Private = ship.PrivateControls, Boat = ship.BoatIndex, Name = Label(ship),
        };

        internal static string Label(VesselRecord ship) =>
            !string.IsNullOrWhiteSpace(ship.CustomName) ? ship.CustomName : WorldPortCatalog.DescribeHull(ship.PrefabIndex);

        internal void Flush()
        {
            if (_waiting.Count == 0 && _exists) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                byte[] bytes = Encoding.UTF8.GetBytes(string.Concat(_waiting.Select(line => line + "\n")));
                var info = new FileInfo(_file);
                if (info.Exists && info.Length > 0 && info.Length + bytes.Length > _maxBytes)
                {
                    string old = Path.Combine(Path.GetDirectoryName(_file), Path.GetFileNameWithoutExtension(_file) + ".prev.jsonl");
                    File.Delete(old);
                    File.Move(_file, old);
                }
                using (var stream = new FileStream(_file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > 0 && bytes.Length > 0)
                    {
                        // A crash may have cut the last line. Keep it from swallowing the next one.
                        stream.Seek(-1, SeekOrigin.End);
                        if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
                    }
                    stream.Write(bytes, 0, bytes.Length);
                }
                _waiting.Clear();
                _exists = true;
                _failed = false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is NotSupportedException)
            {
                if (!_failed) _log?.Invoke("[History] Could not write the event history: " + e.Message);
                _failed = true;
            }
        }

        public void Dispose() => Flush();
    }

    public sealed partial class WorldServerHost
    {
        private const long HistoryIntervalMs = 5000L;
        private long _nextHistoryMs;

        /// <summary>Set by the dedicated server only.</summary>
        internal WorldEventHistory History { get; set; }

        private void TickHistory(long clockMs)
        {
            if (History == null || clockMs < _nextHistoryMs) return;
            _nextHistoryMs = clockMs + HistoryIntervalMs;
            History.ObserveOwnership(Database);
            History.Flush();
        }

        private void CloseHistory()
        {
            if (History == null) return;
            History.ObserveOwnership(Database);
            History.Dispose();
        }

        // The other kinds are changes that the comparison finds by itself.
        private void RecordLifecycle(string kind, VesselRecord vessel)
        {
            if (History == null || kind == "updated" || kind == "transferred" || kind == "removed" || string.IsNullOrEmpty(kind)) return;
            History.Append(kind, vessel.VesselId, vessel.BoatIndex, Guid.Empty, WorldEventHistory.Label(vessel), "");
            if (kind == "spawned") History.Remember(vessel);
        }

        private void RecordIncident(Row alert)
        {
            if (History == null || !Guid.TryParse(Field(alert, "vesselId"), out Guid id)) return;
            Database.Vessels.TryGetValue(id, out VesselRecord ship);
            History.Append(Field(alert, "event"), id, (ushort)alert["boatIndex"], Guid.Empty, ship != null ? WorldEventHistory.Label(ship) : Field(alert, "hull"),
                Math.Round((float)alert["waterLevel"] * 100f).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>Runs an admin action and writes one line for everything it was applied to.</summary>
        private Row RecordAdminAction(Row request, Func<Row> run)
        {
            string op = Field(request, "operationId");
            if (History == null || Field(request, "mode").Trim().ToLowerInvariant() != "apply" || EconomyEngine.FindAdminReceipt(Database, op) != null) return run();
            string entity = Field(request, "entity").Trim().ToLowerInvariant(), action = Field(request, "action").Trim().ToLowerInvariant();
            if (entity.Length == 0) entity = "vessel";
            if (entity == "batch")
            {
                entity = Field(SubObj(request, "target") ?? new Row(), "entity").Trim().ToLowerInvariant();
                if (entity.Length == 0) entity = Field(request, "targetEntity").Trim().ToLowerInvariant();
            }
            History.ObserveOwnership(Database); // what players did before is not the work of the admin
            History.Operation = op;
            try
            {
                Row reply = run();
                if (reply == null || !SimpleJson.GetBool(reply, "applied", false)) return reply;
                var done = new List<string>();
                if (reply.TryGetValue("results", out object results) && results is System.Collections.IEnumerable rows)
                {
                    foreach (object item in rows)
                        if (item is Row row && Field(row, "status") == "applied" && !SimpleJson.GetBool(row, "idempotent", false)) done.Add(Field(row, "id"));
                }
                else if (!SimpleJson.GetBool(reply, "idempotent", false)) done.Add(Field(request, "id"));
                foreach (string id in done)
                {
                    string what = action.Length > 0 ? entity + "." + action : entity;
                    Guid.TryParse(id, out Guid guid);
                    if (Database.Vessels.TryGetValue(guid, out VesselRecord ship)) History.Append("admin", guid, ship.BoatIndex, Guid.Empty, WorldEventHistory.Label(ship), what);
                    else if (guid != Guid.Empty && Database.Players.TryGetValue(guid, out PlayerRecord player)) History.Append("admin", Guid.Empty, 0, guid, player.Name, what);
                    else History.Append("admin", Guid.Empty, 0, Guid.Empty, id, what);
                }
                return reply;
            }
            finally
            {
                History.ObserveOwnership(Database);
                History.Operation = "";
            }
        }
    }
}
