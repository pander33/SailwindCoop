using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal static class SimpleJson
    {
        public static string SerializeObject(Dictionary<string, object> fields)
        {
            var sb = new StringBuilder(512);
            sb.AppendLine("{");
            int idx = 0;
            int count = fields.Count;
            foreach (var kv in fields)
            {
                idx++;
                sb.Append("  \"");
                AppendEscaped(sb, kv.Key);
                sb.Append("\": ");
                AppendValue(sb, kv.Value);
                sb.AppendLine(idx < count ? "," : "");
            }
            sb.AppendLine("}");
            return sb.ToString();
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Empty JSON content.");
            int pos = 0;
            SkipWhitespace(json, ref pos);
            var obj = ParseObjectInternal(json, ref pos);
            SkipWhitespace(json, ref pos);
            if (pos != json.Length)
                throw new InvalidDataException("Unexpected trailing JSON tokens.");
            return obj;
        }

        private static void AppendValue(StringBuilder sb, object val)
        {
            if (val == null)
            {
                sb.Append("null");
            }
            else if (val is bool b)
            {
                sb.Append(b ? "true" : "false");
            }
            else if (val is int i)
            {
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is long l)
            {
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is ulong ul)
            {
                sb.Append(ul.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is IList<string> list)
            {
                sb.Append('[');
                for (int n = 0; n < list.Count; n++)
                {
                    if (n > 0) sb.Append(", ");
                    sb.Append('"');
                    AppendEscaped(sb, list[n] ?? "");
                    sb.Append('"');
                }
                sb.Append(']');
            }
            else
            {
                sb.Append('"');
                AppendEscaped(sb, Convert.ToString(val, CultureInfo.InvariantCulture) ?? "");
                sb.Append('"');
            }
        }

        private static void AppendEscaped(StringBuilder sb, string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        }

        private static Dictionary<string, object> ParseObjectInternal(string s, ref int pos)
        {
            ExpectChar(s, ref pos, '{');
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}') { pos++; return dict; }

            while (pos < s.Length)
            {
                SkipWhitespace(s, ref pos);
                string key = ParseString(s, ref pos);
                SkipWhitespace(s, ref pos);
                ExpectChar(s, ref pos, ':');
                SkipWhitespace(s, ref pos);
                object value = ParseValue(s, ref pos);
                dict[key] = value;

                SkipWhitespace(s, ref pos);
                if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                ExpectChar(s, ref pos, '}');
                return dict;
            }
            throw new InvalidDataException("Unterminated JSON object.");
        }

        private static object ParseValue(string s, ref int pos)
        {
            if (pos >= s.Length) throw new InvalidDataException("Unexpected end of JSON.");
            char c = s[pos];
            if (c == '"') return ParseString(s, ref pos);
            if (c == '[') return ParseStringArray(s, ref pos);
            if (c == 't' && MatchKeyword(s, ref pos, "true")) return true;
            if (c == 'f' && MatchKeyword(s, ref pos, "false")) return false;
            if (c == 'n' && MatchKeyword(s, ref pos, "null")) return null;
            if (c == '-' || char.IsDigit(c)) return ParseNumber(s, ref pos);
            throw new InvalidDataException("Unsupported JSON token at " + pos);
        }

        private static List<string> ParseStringArray(string s, ref int pos)
        {
            ExpectChar(s, ref pos, '[');
            var items = new List<string>();
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']') { pos++; return items; }

            while (pos < s.Length)
            {
                SkipWhitespace(s, ref pos);
                items.Add(ParseString(s, ref pos));
                SkipWhitespace(s, ref pos);
                if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                ExpectChar(s, ref pos, ']');
                return items;
            }
            throw new InvalidDataException("Unterminated JSON array.");
        }

        private static long ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (s[pos] == '-') pos++;
            while (pos < s.Length && char.IsDigit(s[pos])) pos++;
            string slice = s.Substring(start, pos - start);
            if (!long.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
                throw new InvalidDataException("Invalid integer token: " + slice);
            return val;
        }

        private static string ParseString(string s, ref int pos)
        {
            ExpectChar(s, ref pos, '"');
            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
                    if (pos >= s.Length) throw new InvalidDataException("Unterminated escape.");
                    char esc = s[pos++];
                    switch (esc)
                    {
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case '/': sb.Append('/'); break;
                        default: sb.Append(esc); break;
                    }
                }
                else sb.Append(c);
            }
            throw new InvalidDataException("Unterminated JSON string.");
        }

        private static bool MatchKeyword(string s, ref int pos, string keyword)
        {
            if (pos + keyword.Length > s.Length) return false;
            if (string.CompareOrdinal(s, pos, keyword, 0, keyword.Length) != 0) return false;
            pos += keyword.Length;
            return true;
        }

        private static void ExpectChar(string s, ref int pos, char expected)
        {
            if (pos >= s.Length || s[pos] != expected)
                throw new InvalidDataException("Expected '" + expected + "' at position " + pos);
            pos++;
        }

        public static string GetString(Dictionary<string, object> map, string key, string fallback)
            => map.TryGetValue(key, out object v) && v is string s ? s : fallback;

        public static int GetInt(Dictionary<string, object> map, string key, int fallback)
            => map.TryGetValue(key, out object v) && v is long l ? (int)l : fallback;

        public static long GetLong(Dictionary<string, object> map, string key, long fallback)
            => map.TryGetValue(key, out object v) && v is long l ? l : fallback;

        public static bool GetBool(Dictionary<string, object> map, string key, bool fallback)
            => map.TryGetValue(key, out object v) && v is bool b ? b : fallback;

        public static List<string> GetStringList(Dictionary<string, object> map, string key)
            => map.TryGetValue(key, out object v) && v is List<string> list ? new List<string>(list) : new List<string>();
    }

    public sealed class ServerConfig
    {
        public string WorldId = Guid.NewGuid().ToString("N");
        public string WorldName = "Sailwind Dedicated World";
        public string BindAddress = "0.0.0.0";
        public int Port = 7777;
        public string PublicEndpoint = "";
        public int MaxClients = 16;
        public int CheckpointIntervalSeconds = 60;
        public int BubbleCheckpointIntervalMs = 1500;
        public int HandoverTimeoutMs = 1500;
        public int CatchUpMaxPendingDeltas = 2048;
        public int CatchUpMaxLoadSeconds = 30;
        public bool AllowSteamFriendJoin = true;
        public bool AllowAllOnlineSleepFastForward = true;
        public bool SharedCrewWalletDefault;
        public bool PauseWhenEmpty;
        public int TicksPerSecond = 20;
        public int TemplateChunkBytes = 16384;
        public int TemplateChunksPerTickPerClient = 16;
        public int JoinBootstrapChunkBytes = 32768;
        public int WalSegmentRotateBytes = 16 * 1024 * 1024;
        public int ReceiptRetentionCount = 16384;
        public int ReceiptRetentionHours = 24;
        public string Passcode = "";
        public string AdminToken = "";
        public List<string> AdminIds = new List<string>();
        public List<string> WhitelistIds = new List<string>();
        public List<string> BlacklistIds = new List<string>();
        public List<string> RequiredModGuids = new List<string>();
        public bool PinFirstClientMods;
        /// <summary>Starting region when creating a brand-new world: 0 = Al'Ankh, 1 = Emerald, 2 = Aestrin.</summary>
        public int StartRegion;
        /// <summary>When true, brand-new worlds seed real Sailwind starter boat sceneIndices and dock poses.</summary>
        public bool UseRealStarterWorld;
        /// <summary>Transient CLI path to import an existing vanilla slot*.save on first boot (not persisted to JSON).</summary>
        public string ImportSavePath = "";

        public string ToJson()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "WorldId", WorldId ?? "" },
                { "WorldName", WorldName ?? "" },
                { "BindAddress", BindAddress ?? "0.0.0.0" },
                { "Port", Port },
                { "PublicEndpoint", PublicEndpoint ?? "" },
                { "MaxClients", MaxClients },
                { "CheckpointIntervalSeconds", CheckpointIntervalSeconds },
                { "BubbleCheckpointIntervalMs", BubbleCheckpointIntervalMs },
                { "HandoverTimeoutMs", HandoverTimeoutMs },
                { "CatchUpMaxPendingDeltas", CatchUpMaxPendingDeltas },
                { "CatchUpMaxLoadSeconds", CatchUpMaxLoadSeconds },
                { "AllowSteamFriendJoin", AllowSteamFriendJoin },
                { "AllowAllOnlineSleepFastForward", AllowAllOnlineSleepFastForward },
                { "SharedCrewWalletDefault", SharedCrewWalletDefault },
                { "PauseWhenEmpty", PauseWhenEmpty },
                { "TicksPerSecond", TicksPerSecond },
                { "TemplateChunkBytes", TemplateChunkBytes },
                { "TemplateChunksPerTickPerClient", TemplateChunksPerTickPerClient },
                { "JoinBootstrapChunkBytes", JoinBootstrapChunkBytes },
                { "WalSegmentRotateBytes", WalSegmentRotateBytes },
                { "ReceiptRetentionCount", ReceiptRetentionCount },
                { "ReceiptRetentionHours", ReceiptRetentionHours },
                { "Passcode", Passcode ?? "" },
                { "AdminToken", AdminToken ?? "" },
                { "AdminIds", AdminIds ?? new List<string>() },
                { "WhitelistIds", WhitelistIds ?? new List<string>() },
                { "BlacklistIds", BlacklistIds ?? new List<string>() },
                { "RequiredModGuids", RequiredModGuids ?? new List<string>() },
                { "PinFirstClientMods", PinFirstClientMods },
                { "StartRegion", StartRegion },
            };
            return SimpleJson.SerializeObject(dict);
        }

        public static ServerConfig FromJson(string json)
        {
            var map = SimpleJson.ParseObject(json);
            var cfg = new ServerConfig();
            cfg.WorldId = SimpleJson.GetString(map, "WorldId", cfg.WorldId);
            cfg.WorldName = SimpleJson.GetString(map, "WorldName", cfg.WorldName);
            cfg.BindAddress = SimpleJson.GetString(map, "BindAddress", cfg.BindAddress);
            cfg.Port = SimpleJson.GetInt(map, "Port", cfg.Port);
            cfg.PublicEndpoint = SimpleJson.GetString(map, "PublicEndpoint", cfg.PublicEndpoint);
            cfg.MaxClients = SimpleJson.GetInt(map, "MaxClients", cfg.MaxClients);
            cfg.CheckpointIntervalSeconds = SimpleJson.GetInt(map, "CheckpointIntervalSeconds", cfg.CheckpointIntervalSeconds);
            cfg.BubbleCheckpointIntervalMs = SimpleJson.GetInt(map, "BubbleCheckpointIntervalMs", cfg.BubbleCheckpointIntervalMs);
            cfg.HandoverTimeoutMs = SimpleJson.GetInt(map, "HandoverTimeoutMs", cfg.HandoverTimeoutMs);
            cfg.CatchUpMaxPendingDeltas = SimpleJson.GetInt(map, "CatchUpMaxPendingDeltas", cfg.CatchUpMaxPendingDeltas);
            cfg.CatchUpMaxLoadSeconds = SimpleJson.GetInt(map, "CatchUpMaxLoadSeconds", cfg.CatchUpMaxLoadSeconds);
            cfg.AllowSteamFriendJoin = SimpleJson.GetBool(map, "AllowSteamFriendJoin", cfg.AllowSteamFriendJoin);
            cfg.AllowAllOnlineSleepFastForward = SimpleJson.GetBool(map, "AllowAllOnlineSleepFastForward", cfg.AllowAllOnlineSleepFastForward);
            cfg.SharedCrewWalletDefault = SimpleJson.GetBool(map, "SharedCrewWalletDefault", cfg.SharedCrewWalletDefault);
            cfg.PauseWhenEmpty = SimpleJson.GetBool(map, "PauseWhenEmpty", cfg.PauseWhenEmpty);
            cfg.TicksPerSecond = SimpleJson.GetInt(map, "TicksPerSecond", cfg.TicksPerSecond);
            cfg.TemplateChunkBytes = SimpleJson.GetInt(map, "TemplateChunkBytes", cfg.TemplateChunkBytes);
            cfg.TemplateChunksPerTickPerClient = SimpleJson.GetInt(map, "TemplateChunksPerTickPerClient", cfg.TemplateChunksPerTickPerClient);
            cfg.JoinBootstrapChunkBytes = SimpleJson.GetInt(map, "JoinBootstrapChunkBytes", cfg.JoinBootstrapChunkBytes);
            cfg.WalSegmentRotateBytes = SimpleJson.GetInt(map, "WalSegmentRotateBytes", cfg.WalSegmentRotateBytes);
            cfg.ReceiptRetentionCount = SimpleJson.GetInt(map, "ReceiptRetentionCount", cfg.ReceiptRetentionCount);
            cfg.ReceiptRetentionHours = SimpleJson.GetInt(map, "ReceiptRetentionHours", cfg.ReceiptRetentionHours);
            cfg.Passcode = SimpleJson.GetString(map, "Passcode", cfg.Passcode);
            cfg.AdminToken = SimpleJson.GetString(map, "AdminToken", cfg.AdminToken);
            cfg.AdminIds = SimpleJson.GetStringList(map, "AdminIds");
            cfg.WhitelistIds = SimpleJson.GetStringList(map, "WhitelistIds");
            cfg.BlacklistIds = SimpleJson.GetStringList(map, "BlacklistIds");
            cfg.RequiredModGuids = SimpleJson.GetStringList(map, "RequiredModGuids");
            cfg.PinFirstClientMods = SimpleJson.GetBool(map, "PinFirstClientMods", cfg.PinFirstClientMods);
            cfg.StartRegion = Math.Max(0, Math.Min(2, SimpleJson.GetInt(map, "StartRegion", cfg.StartRegion)));
            return cfg;
        }

        public static ServerConfig LoadOrCreate(string worldDir)
        {
            if (string.IsNullOrWhiteSpace(worldDir))
                throw new ArgumentException("World directory must not be empty.", nameof(worldDir));

            Directory.CreateDirectory(worldDir);
            string path = Path.Combine(worldDir, "server.config.json");
            if (File.Exists(path) || File.Exists(path + ".bak"))
            {
                return AtomicSaveFile.Read(path, s =>
                {
                    using (var r = new StreamReader(s, Encoding.UTF8))
                    {
                        ServerConfig loaded = FromJson(r.ReadToEnd());
                        loaded.UseRealStarterWorld = true;
                        return loaded;
                    }
                }, out _);
            }

            var created = new ServerConfig { UseRealStarterWorld = true };
            created.Save(path);
            return created;
        }

        public void Save(string path)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(ToJson());
            AtomicSaveFile.Write(path, s => s.Write(bytes, 0, bytes.Length), preserveBackup: false);
        }
    }
}
