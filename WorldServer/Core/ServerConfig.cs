using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal static class SimpleJson
    {
        public static string SerializeObject(IDictionary<string, object> fields, bool pretty = true)
        {
            var sb = new StringBuilder(512);
            if (pretty) sb.AppendLine("{");
            else sb.Append('{');
            int idx = 0;
            int count = fields.Count;
            foreach (var kv in fields)
            {
                idx++;
                if (pretty) sb.Append("  \"");
                else sb.Append('"');
                AppendEscaped(sb, kv.Key ?? "");
                sb.Append("\": ");
                AppendValue(sb, kv.Value);
                if (pretty) sb.AppendLine(idx < count ? "," : "");
                else if (idx < count) sb.Append(", ");
            }
            if (pretty) sb.AppendLine("}");
            else sb.Append('}');
            return sb.ToString();
        }

#if EMBEDDED_OWNER_UNITY_QA
        public static Dictionary<string, object> ParseObject(string json) =>
            ParseObjectWithBudget(json, int.MaxValue, -1);

        // Only the private browser elects a budget. Keep the existing grammar,
        // including comments, quoted punctuation and nested permissions.
        internal static Dictionary<string, object> ParseObjectWithBudget(string json, int remainingDepth, int remainingValues)
#else
        public static Dictionary<string, object> ParseObject(string json)
#endif
        {
            if (json == null)
                throw new InvalidDataException("Empty JSON content.");
            if (json.Length > 0 && json[0] == '\uFEFF')
                json = json.Substring(1);
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Empty JSON content.");
            int pos = 0;
            SkipWhitespace(json, ref pos);
            var obj = ParseObjectInternal(json, ref pos
#if EMBEDDED_OWNER_UNITY_QA
                , remainingDepth, ref remainingValues
#endif
            );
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
            else if (val is string strVal)
            {
                sb.Append('"');
                AppendEscaped(sb, strVal);
                sb.Append('"');
            }
            else if (val is bool b)
            {
                sb.Append(b ? "true" : "false");
            }
            else if (val is int i)
            {
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is uint ui)
            {
                sb.Append(ui.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is long l)
            {
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is ulong ul)
            {
                sb.Append(ul.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is short s16)
            {
                sb.Append(s16.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is ushort u16)
            {
                sb.Append(u16.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is byte b8)
            {
                sb.Append(b8.ToString(CultureInfo.InvariantCulture));
            }
            else if (val is float f)
            {
                if (float.IsNaN(f) || float.IsInfinity(f)) sb.Append("0");
                else sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
            }
            else if (val is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("0");
                else sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
            }
            else if (val is IDictionary<string, object> obj)
            {
                sb.Append('{');
                int idx = 0;
                foreach (var kv in obj)
                {
                    if (idx++ > 0) sb.Append(", ");
                    sb.Append('"');
                    AppendEscaped(sb, kv.Key ?? "");
                    sb.Append("\": ");
                    AppendValue(sb, kv.Value);
                }
                sb.Append('}');
            }
            else if (val is System.Collections.IDictionary dict)
            {
                sb.Append('{');
                int idx = 0;
                foreach (System.Collections.DictionaryEntry de in dict)
                {
                    if (idx++ > 0) sb.Append(", ");
                    sb.Append('"');
                    AppendEscaped(sb, Convert.ToString(de.Key, CultureInfo.InvariantCulture) ?? "");
                    sb.Append("\": ");
                    AppendValue(sb, de.Value);
                }
                sb.Append('}');
            }
            else if (val is IEnumerable seq)
            {
                sb.Append('[');
                int n = 0;
                foreach (object elem in seq)
                {
                    if (n++ > 0) sb.Append(", ");
                    AppendValue(sb, elem);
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
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                if (char.IsWhiteSpace(s[pos]))
                {
                    pos++;
                    continue;
                }
                if (s[pos] == '/' && pos + 1 < s.Length)
                {
                    if (s[pos + 1] == '/')
                    {
                        pos += 2;
                        while (pos < s.Length && s[pos] != '\n' && s[pos] != '\r') pos++;
                        continue;
                    }
                    if (s[pos + 1] == '*')
                    {
                        pos += 2;
                        while (pos + 1 < s.Length && !(s[pos] == '*' && s[pos + 1] == '/')) pos++;
                        if (pos + 1 >= s.Length)
                            throw new InvalidDataException("Unterminated block comment in JSON.");
                        pos += 2;
                        continue;
                    }
                }
                break;
            }
        }

        private static Dictionary<string, object> ParseObjectInternal(string s, ref int pos
#if EMBEDDED_OWNER_UNITY_QA
            , int remainingDepth, ref int remainingValues
#endif
        )
        {
#if EMBEDDED_OWNER_UNITY_QA
            RequireContainerBudget(remainingDepth);
#endif
            ExpectChar(s, ref pos, '{');
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}') { pos++; return dict; }

            while (pos < s.Length)
            {
                SkipWhitespace(s, ref pos);
                string key = ParseString(s, ref pos);
                SkipWhitespace(s, ref pos);
                ExpectChar(s, ref pos, ':');
                SkipWhitespace(s, ref pos);
                object value = ParseValue(s, ref pos
#if EMBEDDED_OWNER_UNITY_QA
                    , remainingDepth - 1, ref remainingValues
#endif
                );
                dict[key] = value;

                SkipWhitespace(s, ref pos);
                if (pos < s.Length && s[pos] == ',')
                {
                    pos++;
                    SkipWhitespace(s, ref pos);
                    if (pos < s.Length && s[pos] == '}') { pos++; return dict; }
                    continue;
                }
                ExpectChar(s, ref pos, '}');
                return dict;
            }
            throw new InvalidDataException("Unterminated JSON object.");
        }

        private static object ParseValue(string s, ref int pos
#if EMBEDDED_OWNER_UNITY_QA
            , int remainingDepth, ref int remainingValues
#endif
        )
        {
#if EMBEDDED_OWNER_UNITY_QA
            if (remainingValues >= 0 && remainingValues-- == 0)
                throw new InvalidDataException("The selected configuration exceeds the listing's value budget.");
#endif
            if (pos >= s.Length) throw new InvalidDataException("Unexpected end of JSON.");
            char c = s[pos];
            if (c == '"') return ParseString(s, ref pos);
            if (c == '[') return ParseArray(s, ref pos
#if EMBEDDED_OWNER_UNITY_QA
                , remainingDepth, ref remainingValues
#endif
            );
            if (c == '{') return ParseObjectInternal(s, ref pos
#if EMBEDDED_OWNER_UNITY_QA
                , remainingDepth, ref remainingValues
#endif
            );
            if (c == 't' && MatchKeyword(s, ref pos, "true")) return true;
            if (c == 'f' && MatchKeyword(s, ref pos, "false")) return false;
            if (c == 'n' && MatchKeyword(s, ref pos, "null")) return null;
            if (c == '-' || char.IsDigit(c)) return ParseNumber(s, ref pos);
            throw new InvalidDataException("Unsupported JSON token at " + pos);
        }

#if EMBEDDED_OWNER_UNITY_QA
        private static void RequireContainerBudget(int remainingDepth)
        {
            if (remainingDepth <= 0)
                throw new InvalidDataException("The selected configuration exceeds the listing's nesting budget.");
        }
#endif

        private static List<object> ParseArray(string s, ref int pos
#if EMBEDDED_OWNER_UNITY_QA
            , int remainingDepth, ref int remainingValues
#endif
        )
        {
#if EMBEDDED_OWNER_UNITY_QA
            RequireContainerBudget(remainingDepth);
#endif
            ExpectChar(s, ref pos, '[');
            var items = new List<object>();
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']') { pos++; return items; }

            while (pos < s.Length)
            {
                SkipWhitespace(s, ref pos);
                object elem = ParseValue(s, ref pos
#if EMBEDDED_OWNER_UNITY_QA
                    , remainingDepth - 1, ref remainingValues
#endif
                );
                items.Add(elem);
                SkipWhitespace(s, ref pos);
                if (pos < s.Length && s[pos] == ',')
                {
                    pos++;
                    SkipWhitespace(s, ref pos);
                    if (pos < s.Length && s[pos] == ']') { pos++; return items; }
                    continue;
                }
                ExpectChar(s, ref pos, ']');
                return items;
            }
            throw new InvalidDataException("Unterminated JSON array.");
        }

        private static object ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (s[pos] == '-') pos++;
            while (pos < s.Length && char.IsDigit(s[pos])) pos++;
            bool isFloat = false;
            if (pos < s.Length && s[pos] == '.')
            {
                isFloat = true;
                pos++;
                while (pos < s.Length && char.IsDigit(s[pos])) pos++;
            }
            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                isFloat = true;
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                while (pos < s.Length && char.IsDigit(s[pos])) pos++;
            }
            string slice = s.Substring(start, pos - start);
            if (!isFloat && long.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
                return val;
            if (double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double dval) &&
                !double.IsNaN(dval) && !double.IsInfinity(dval))
            {
                return dval;
            }
            throw new InvalidDataException("Invalid number token: " + slice);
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
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case '/': sb.Append('/'); break;
                        case 'u':
                            if (pos + 4 > s.Length) throw new InvalidDataException("Incomplete \\u escape in JSON string.");
                            string hex = s.Substring(pos, 4);
                            for (int hi = 0; hi < 4; hi++)
                            {
                                char hc = hex[hi];
                                bool isHex = (hc >= '0' && hc <= '9') || (hc >= 'a' && hc <= 'f') || (hc >= 'A' && hc <= 'F');
                                if (!isHex)
                                    throw new InvalidDataException("Invalid \\u escape in JSON string: \\u" + hex);
                            }
                            if (!int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int cp))
                                throw new InvalidDataException("Invalid \\u escape in JSON string: \\u" + hex);
                            sb.Append((char)cp);
                            pos += 4;
                            break;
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
            => map != null && map.TryGetValue(key, out object v) && v is string s ? s : fallback;

        public static int GetInt(Dictionary<string, object> map, string key, int fallback)
        {
            if (map == null || !map.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is int i) return i;
            if (v is long l)
            {
                if (l > int.MaxValue) return int.MaxValue;
                if (l < int.MinValue) return int.MinValue;
                return (int)l;
            }
            if (v is short s) return s;
            if (v is ushort us) return us;
            if (v is byte b) return b;
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                if (d >= int.MaxValue) return int.MaxValue;
                if (d <= int.MinValue) return int.MinValue;
                return (int)d;
            }
            return fallback;
        }

        public static long GetLong(Dictionary<string, object> map, string key, long fallback)
        {
            if (map == null || !map.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is short s) return s;
            if (v is ushort us) return us;
            if (v is byte b) return b;
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                if (d >= long.MaxValue) return long.MaxValue;
                if (d <= long.MinValue) return long.MinValue;
                return (long)d;
            }
            return fallback;
        }

        public static bool GetBool(Dictionary<string, object> map, string key, bool fallback)
            => map != null && map.TryGetValue(key, out object v) && v is bool b ? b : fallback;

        public static float GetFloat(Dictionary<string, object> map, string key, float fallback)
        {
            if (map == null || !map.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is double d) return (float)d;
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is float f) return f;
            return fallback;
        }

        public static List<string> GetStringList(Dictionary<string, object> map, string key)
        {
            var result = new List<string>();
            if (map == null || !map.TryGetValue(key, out object v) || !(v is IEnumerable seq) || v is string)
                return result;
            foreach (object elem in seq)
            {
                if (elem is string str)
                    result.Add(str);
            }
            return result;
        }

        public static List<Dictionary<string, object>> GetObjectList(Dictionary<string, object> map, string key)
        {
            var result = new List<Dictionary<string, object>>();
            if (map == null || !map.TryGetValue(key, out object v) || !(v is IEnumerable seq) || v is string)
                return result;
            foreach (object elem in seq)
            {
                if (elem is Dictionary<string, object> dict)
                    result.Add(dict);
            }
            return result;
        }
    }

    public sealed class ServerConfig
    {
        public const string CrewModeSoloTeams = "solo_teams";
        public const string CrewModeSingleCrew = "single_crew";
        public const string SpawnPolicyPlayerChoice = "player_choice";
        public const string SpawnPolicyServerRegion = "server_region";

        public string WorldId = Guid.NewGuid().ToString("N");
        public string WorldName = "Sailwind Dedicated World";
        /// <summary>Runtime-only SailwindCoop release version advertised on protocol mismatch (not persisted to config JSON).</summary>
        public string ServerModVersion = "";
        /// <summary>Directory where world checkpoints and WAL live (relative to config directory or absolute).</summary>
        public string WorldDirectory = "world";
        /// <summary>Starting region when creating a brand-new world: 0 = Al'Ankh, 1 = Emerald, 2 = Aestrin.</summary>
        public int StartRegion;
        /// <summary>Optional path to a vanilla slot*.save file imported on first world creation.</summary>
        public string ImportSave = "";
        /// <summary>Verified player UUID allowed to claim private imported profile fields on their first spawn.</summary>
        public Guid ImportOwnerPlayerId;
        public string BindAddress = "0.0.0.0";
        public int Port = 7777;
        public string PublicEndpoint = "";
        public int MaxClients = 16;
        public int CheckpointIntervalSeconds = 60;
        /// <summary>Maximum checkpoint generations retained during automatic pruning (0 = keep all; positive values clamped to >= 3).</summary>
        public int CheckpointKeepGenerations = 10;
        public int CheckpointRetainTenMinSlots = 6;
        // Legacy layout hints for fixture/embedded initialization. Standalone uses its new-world policy and the saved layout.
        public bool? DurableCommandWorld;
        public bool? DurableRescueV1;
        public bool? DurableHandTransfersV1;
        public bool? DurableNativeConsumptionV1;

        internal void ValidateDurableCommandSource(string worldDirectory, bool importOnCommandLine = false,
            bool standardStandaloneWorlds = false)
        {
            bool existingDurableWorld = CheckpointWriter.HasDurableCommandLayoutIn(worldDirectory);
            if (!standardStandaloneWorlds && DurableNativeConsumptionV1 == true && DurableCommandWorld != true && !existingDurableWorld)
                throw new InvalidDataException("DurableNativeConsumptionV1 requires a fresh, isolated durable command world.");
            if (!standardStandaloneWorlds && DurableHandTransfersV1 == true && DurableCommandWorld != true && !existingDurableWorld)
                throw new InvalidDataException("DurableHandTransfersV1 requires a fresh, isolated durable command world.");
            if (DurableRescueV1 == true && DurableCommandWorld != true && !existingDurableWorld)
                throw new InvalidDataException("DurableRescueV1 requires a fresh, isolated durable command world.");
            if ((DurableCommandWorld == true || existingDurableWorld) &&
                (importOnCommandLine || !string.IsNullOrWhiteSpace(ImportSave) || !string.IsNullOrWhiteSpace(ImportSavePath)))
                throw new InvalidDataException("Durable command worlds cannot be created or opened with a vanilla import. Remove ImportSave/ImportSavePath or --import-save, or choose another world.");
        }
        // Older configs remain opt-in. The standalone first-launch path enables backups.
        public int BackupIntervalMinutes;
        public int BackupKeepCount = 24;
        public int BubbleCheckpointIntervalMs = 1500;
        public int HandoverTimeoutMs = 1500;
        public int CatchUpMaxPendingDeltas = 2048;
        public int CatchUpMaxLoadSeconds = 30;
        // Opt in before startup; all clients on this world must negotiate it.
        public bool RequireScopedAuthorityV1;
        public bool AllowSteamFriendJoin = true;
        public bool AllowOldCharacters = true;
        public bool AllowAllOnlineSleepFastForward = true;
        public float MaxSeaSleepRate = WorldClockRates.DefaultMaxSeaSleep;
        public float MinSeaSleepRate = WorldClockRates.SeaSleep;
        public bool EnableAdaptiveSleepPacing = true;
        public bool NativeOnsenPurchases;
        public bool AtomicNativeWater;
        public string CrewMode = CrewModeSoloTeams;
        public bool SharedCrewWalletDefault;
        public string SpawnPolicy = SpawnPolicyPlayerChoice;
        public bool AllowCrewVesselTeleport = true;
        public bool LockVesselsToCrew;
        /// <summary>When false (default), passing out from needs on a boat wakes the player in place on that boat.
        /// When true, passing out recovers to the last visited port like vanilla (with the boat if alone aboard, or alone if others are aboard).</summary>
        public bool PassOutRecoverToPort;
        /// <summary>Keeps shops and shipyards open from 18:00 to 07:00 local solar time, when vanilla closes them.</summary>
        public bool ShopsOpenAtNight;
        public const int DefaultSecretItemRespawnDays = 100;
        public const int MaxSecretItemRespawnDays = 3650;
        /// <summary>In-game days after pickup before one-time / secret WorldItemSpawner spots respawn across the world (0 = never respawn, vanilla).</summary>
        public int SecretItemRespawnDays = DefaultSecretItemRespawnDays;
        public ItemOwnershipPolicy ItemOwnershipPolicy;
        public bool PauseWhenEmpty;
        public const string WorldTime = "WorldTime", CrewOnlineTime = "CrewOnlineTime", NoDeadline = "NoDeadline";
        public string MissionTimerMode = WorldTime;

        private static string ParseMissionTimerMode(string value)
        {
            foreach (string mode in new[] { WorldTime, CrewOnlineTime, NoDeadline })
                if (string.Equals(value?.Trim(), mode, StringComparison.OrdinalIgnoreCase)) return mode;
            throw new InvalidDataException("MissionTimerMode must be WorldTime, CrewOnlineTime or NoDeadline.");
        }

        /// <summary>Days of owner inactivity before an untouched starter boat still in its starter harbour is moved to storage (0 = disabled).</summary>
        public int StoreIdleStarterBoatAfterDays = 7;

        public bool IsSingleCrewMode
            => string.Equals(CrewMode, CrewModeSingleCrew, StringComparison.OrdinalIgnoreCase) || SharedCrewWalletDefault;

        public string NormalizedCrewMode => IsSingleCrewMode ? CrewModeSingleCrew : CrewModeSoloTeams;

        public string NormalizedSpawnPolicy
            => string.Equals(SpawnPolicy, SpawnPolicyServerRegion, StringComparison.OrdinalIgnoreCase)
                ? SpawnPolicyServerRegion
                : SpawnPolicyPlayerChoice;
        public int TicksPerSecond = 20;
        public int TemplateChunkBytes = 16384;
        public int TemplateChunksPerTickPerClient = 16;
        public int JoinBootstrapChunkBytes = 32768;
        public int WalSegmentRotateBytes = 16 * 1024 * 1024;
        public int ReceiptRetentionCount = 16384;
        public int ReceiptRetentionHours = 24;
        public string Passcode = "";
        // Per-launch Embedded restrictions. Never add these to the saved config.
        internal string EmbeddedSessionPasscode;
        internal int EmbeddedSessionLimit;
        internal bool EmbeddedGuestsStartInHostCrew = true;
        internal string EffectivePasscode => !string.IsNullOrEmpty(Passcode) ? Passcode : EmbeddedSessionPasscode ?? "";
        internal int EmbeddedCapacity => EmbeddedSessionLimit > 0 ? EmbeddedSessionLimit : MaxClients;
        public string AdminToken = "";
        public List<string> AdminIds = new List<string>();
        // Explicit identity-only, lower-privilege workbench grants; changes take effect at startup.
        public List<string> AdminWorkbenchObserverIds = new List<string>();
        public List<string> AdminWorkbenchTesterIds = new List<string>();
        public List<string> WhitelistIds = new List<string>();
        public List<string> BlacklistIds = new List<string>();
        public bool RequireVerifiedSteamIdentity;
        public List<string> RequiredModGuids = new List<string>();
        /// <summary>Operator-verified plugin builds without item prefabs. Never grants slots or requires installation.</summary>
        public List<string> ConfirmedNonItemMods = new List<string>();
        internal string ConfirmedNonItemModsProblem = "";

        internal static bool ValidNonItemSpec(string spec)
        {
            int at = spec?.IndexOf('@') ?? -1;
            return at > 0 && ModIdHasher.IsValidModGuid(spec.Substring(0, at)) &&
                Version.TryParse(spec.Substring(at + 1), out var version) &&
                spec.Substring(at + 1) == version.ToString();
        }
        public bool PinFirstClientMods;
        /// <summary>When false (default), rejects known map-override mods (Terra Incognita, Scrambled Seas, Ship Shuffle) unless explicitly listed in RequiredModGuids or self-synced via Mod API.</summary>
        public bool AllowUnsupportedDedicatedMods;
        public const string UnknownModsAllow = "Allow", UnknownModsAsk = "Ask", UnknownModsRefuse = "Refuse";
        // Only the embedded shell supplies a trusted, live directory. Never read this from JSON.
        internal ClientPrefabGroup[] EmbeddedPrefabs = null;
        internal ModCapabilityEntry[] EmbeddedPlugins = null;

        internal void RequireEmbeddedItemMods()
        {
            if (EmbeddedPrefabs == null || EmbeddedPlugins == null) return;
            foreach (var group in EmbeddedPrefabs)
            {
                if (group.OwnerGuid.Length == 0 || ServerModCompatCoordinator.ConfigNames(this, group.OwnerGuid) ||
                    ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(group.OwnerGuid)) continue;
                var plugin = Array.Find(EmbeddedPlugins, c => string.Equals(c.Guid, group.OwnerGuid, StringComparison.OrdinalIgnoreCase));
                if (plugin != null) RequiredModGuids.Add(plugin.Guid + (string.IsNullOrEmpty(plugin.Version) ? "" : "@" + plugin.Version));
            }
        }

        /// <summary>Trash preserves removed mod items in admin trash. Warn keeps them out of join projections only.</summary>
        public string OrphanedPrefabPolicy = "Trash";
        internal string OrphanedPrefabPolicyProblem = "";
        /// <summary>What happens to a player whose mod neither this build nor the operator knows. Allow (default) tells the player, Ask also waits for their answer, Refuse does not let them in.</summary>
        public string UnknownModPolicy = UnknownModsAllow;
        /// <summary>Mods the operator has checked: never treated as unknown. This does not require them.</summary>
        public List<string> ApprovedModGuids = new List<string>();

        /// <summary>Why the configured policy was not used (not persisted to JSON). Empty when it is valid.</summary>
        internal string UnknownModPolicyProblem = "";

        // A typo must not throw: the loader would then take every setting from an older .bak file.
        private void ReadUnknownModPolicy(object raw)
        {
            string value = (raw as string)?.Trim();
            UnknownModPolicy = UnknownModsRefuse;
            foreach (string policy in new[] { UnknownModsAllow, UnknownModsAsk, UnknownModsRefuse })
                if (string.Equals(value, policy, StringComparison.OrdinalIgnoreCase))
                {
                    UnknownModPolicy = policy;
                    return;
                }
            UnknownModPolicyProblem = "UnknownModPolicy must be Allow, Ask or Refuse. The value in server.config.json is not valid, so Refuse is used.";
        }

        /// <summary>When true, restricts Mod API atomic world operations (ModWorldOperationV1) to mods with an explicit server-side recipe. Default false (co-op trust model: structural, custody, wallet, CAS and WAL invariants are always enforced).</summary>
        public bool RequireModWorldRecipes;
        /// <summary>When true, requires all simulation mods present in the server's client catalog on every joining client.</summary>
        public bool AutoRequireSharedClientMods;
        /// <summary>When true, rejects clients whose simulation mod config entries differ from server client_configs/.</summary>
        public bool EnforceSimulationConfigs;
        /// <summary>Optional directory (relative to server/world root) containing BepInEx .cfg files for ModCatalog.SimulationSettings comparison.</summary>
        public string ClientConfigsDirectory = "";
        public bool AuthoritativeCargoTrade;
        // Opt-in checkout against the elected vanilla writer, never the static pilot ledger.
        public bool VanillaWarehouseCheckout;
        // Experimental; requires the verified 1.0.4 client adapter everywhere in this world.
        public bool AtomicNativeShipyard;
        public bool AuthoritativeCargoCarrierFees;
        // Opt-in physical shelf contention guard, not an authoritative economic settlement.
        public bool VanillaShelfReservations;
        public bool AllowCargoMarketReseed;
        public bool OwnerBoundFinancedCargo;

        internal const string IncompatibleCargoModes = "Owner-bound cargo cannot use legacy collateral or server checkout.";

        internal void ValidateCargoTradeModes()
        {
            if (VanillaWarehouseCheckout && (AuthoritativeCargoTrade || OwnerBoundFinancedCargo || AuthoritativeCargoCarrierFees))
                throw new InvalidDataException("VanillaWarehouseCheckout cannot use a second cargo provider or financing.");
            if (OwnerBoundFinancedCargo && AuthoritativeCargoTrade)
                throw new InvalidDataException(IncompatibleCargoModes);
        }
#if !THUNDERSTORE
        public bool ShareMods = true;
        public string ClientModsDirectory = "";
#endif
        public bool EnableServerPlugins;
        public string ServerPluginsDirectory = "server_plugins";
        public Dictionary<string, List<string>> ServerPluginPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public int ModApiMaxBytesPerMod = ModStateStore.DefaultMaxBytesPerMod;
        public int ModApiMaxTotalBytes = ModStateStore.DefaultMaxTotalBytes;
        /// <summary>When true, brand-new worlds seed real Sailwind starter boat sceneIndices and dock poses.</summary>
        public bool UseRealStarterWorld;
        /// <summary>Transient resolved path to import an existing vanilla slot*.save on first boot (not persisted to JSON).</summary>
        public string ImportSavePath = "";
        /// <summary>Transient path of the active server.config.json file loaded for this session (not persisted to JSON).</summary>
        public string ConfigFilePath = "";
        /// <summary>Transient secondary directory scanned for dropped *.save files on first boot (not persisted to JSON).</summary>
        public string SecondarySaveSearchDir = "";

        public static bool TryParseRegion(string raw, out int region)
        {
            region = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (string.Equals(s, "0", StringComparison.Ordinal) ||
                s.StartsWith("al", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("gold", StringComparison.OrdinalIgnoreCase))
            {
                region = 0;
                return true;
            }
            if (string.Equals(s, "1", StringComparison.Ordinal) ||
                s.StartsWith("em", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("dragon", StringComparison.OrdinalIgnoreCase))
            {
                region = 1;
                return true;
            }
            if (string.Equals(s, "2", StringComparison.Ordinal) ||
                s.StartsWith("ae", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("me", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("fort", StringComparison.OrdinalIgnoreCase))
            {
                region = 2;
                return true;
            }
            return false;
        }

        public static string FormatRegionName(int region)
        {
            switch (region)
            {
                case 1: return "emerald";
                case 2: return "aestrin";
                default: return "alankh";
            }
        }

        public static bool IsPlaceholderOrEmptyWorldId(string worldId)
        {
            return string.IsNullOrWhiteSpace(worldId) ||
                   string.Equals(worldId.Trim(), "replace-with-unique-world-id", StringComparison.OrdinalIgnoreCase);
        }

        public string ResolveSavePath(string fallbackWorldDir)
        {
            return !string.IsNullOrWhiteSpace(ConfigFilePath)
                ? ConfigFilePath
                : Path.Combine(fallbackWorldDir, "server.config.json");
        }

        public string ResolveWorldDirectory(string baseDir) => ResolveWorldDirectory(baseDir, WorldDirectory);

        internal bool PointsAtWorld(string configPath, string worldPath)
        {
            string target = ResolveWorldDirectory(Path.GetDirectoryName(Path.GetFullPath(configPath)));
            var comparison = Path.DirectorySeparatorChar == '\\' ?
                StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(
                target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(worldPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                comparison);
        }

        private static string ResolveWorldDirectory(string baseDir, string configuredDirectory)
        {
            string raw = string.IsNullOrWhiteSpace(configuredDirectory) ? "world" : configuredDirectory.Trim();
            return Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(baseDir, raw));
        }

        // Runtime provenance only. Offline readers keep the original layout semantics.
        internal bool CanonicalDedicatedGameplay;
        // A temporary --world override can reuse settings without binding
        // access writes to a config whose default target is another world.
        internal bool AccessChangesSessionOnly;
        // A live launcher rechecks the prepared source after taking the world
        // lock. This does not hold a lease over an external editor.
        internal Action RevalidateStartupConfig;
        // The literal bytes actually parsed by strict Owned Continue. A
        // transfer-bound selection compares this rather than rereading a name
        // that may no longer be the file supplying the prepared access rules.
        internal string ExactPrimaryStartupDigest { get; private set; }

        public string ToJson() => SimpleJson.SerializeObject(ToFields());

        private Dictionary<string, object> ToFields()
        {
            var defaults = new ServerConfig();
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                { "WorldName", WorldName ?? "" },
                { "WorldDirectory", string.IsNullOrWhiteSpace(WorldDirectory) ? "world" : WorldDirectory.Trim() },
                { "StartRegion", FormatRegionName(StartRegion) },
                { "Port", Port },
                { "BindAddress", BindAddress ?? "0.0.0.0" },
                { "PublicEndpoint", PublicEndpoint ?? "" },
                { "MaxClients", MaxClients },
                { "Passcode", Passcode ?? "" },
                { "PauseWhenEmpty", PauseWhenEmpty },
                { "MissionTimerMode", MissionTimerMode },
                { "BackupIntervalMinutes", BackupIntervalMinutes },
                { "BackupKeepCount", BackupKeepCount },
                { "CrewMode", NormalizedCrewMode },
                { "SharedCrewWalletDefault", IsSingleCrewMode },
                { "SpawnPolicy", NormalizedSpawnPolicy },
                { "AllowCrewVesselTeleport", AllowCrewVesselTeleport },
                { "LockVesselsToCrew", LockVesselsToCrew },
                { "PassOutRecoverToPort", PassOutRecoverToPort },
                { "ShopsOpenAtNight", ShopsOpenAtNight },
                { "SecretItemRespawnDays", SecretItemRespawnDays },
                { "ItemOwnershipPolicy", ItemOwnershipPolicy.ToString() },
                { "AllowSteamFriendJoin", AllowSteamFriendJoin },
                { "AdminIds", AdminIds ?? new List<string>() },
                { "AdminWorkbenchObserverIds", AdminWorkbenchObserverIds ?? new List<string>() },
                { "AdminWorkbenchTesterIds", AdminWorkbenchTesterIds ?? new List<string>() },
                { "WhitelistIds", WhitelistIds ?? new List<string>() },
                { "BlacklistIds", BlacklistIds ?? new List<string>() },
                { "WorldId", WorldId ?? "" },
            };

            if (!string.IsNullOrWhiteSpace(ImportSave)) dict["ImportSave"] = ImportSave.Trim();
            if (ImportOwnerPlayerId != Guid.Empty) dict["ImportOwnerPlayerId"] = ImportOwnerPlayerId.ToString("D");
            if (!string.IsNullOrEmpty(AdminToken)) dict["AdminToken"] = AdminToken;
            if (RequireVerifiedSteamIdentity) dict["RequireVerifiedSteamIdentity"] = true;
            if (RequiredModGuids != null && RequiredModGuids.Count > 0) dict["RequiredModGuids"] = RequiredModGuids;
            if (ConfirmedNonItemMods != null && ConfirmedNonItemMods.Count > 0) dict["ConfirmedNonItemMods"] = ConfirmedNonItemMods;
            if (PinFirstClientMods != defaults.PinFirstClientMods) dict["PinFirstClientMods"] = PinFirstClientMods;
            if (AllowUnsupportedDedicatedMods != defaults.AllowUnsupportedDedicatedMods) dict["AllowUnsupportedDedicatedMods"] = AllowUnsupportedDedicatedMods;
            if (OrphanedPrefabPolicy != defaults.OrphanedPrefabPolicy) dict["OrphanedPrefabPolicy"] = OrphanedPrefabPolicy;
            if (UnknownModPolicy != defaults.UnknownModPolicy) dict["UnknownModPolicy"] = UnknownModPolicy;
            if (ApprovedModGuids != null && ApprovedModGuids.Count > 0) dict["ApprovedModGuids"] = ApprovedModGuids;
            if (RequireModWorldRecipes != defaults.RequireModWorldRecipes) dict["RequireModWorldRecipes"] = RequireModWorldRecipes;
            if (AutoRequireSharedClientMods != defaults.AutoRequireSharedClientMods) dict["AutoRequireSharedClientMods"] = AutoRequireSharedClientMods;
            if (EnforceSimulationConfigs != defaults.EnforceSimulationConfigs) dict["EnforceSimulationConfigs"] = EnforceSimulationConfigs;
            if (!string.IsNullOrWhiteSpace(ClientConfigsDirectory)) dict["ClientConfigsDirectory"] = ClientConfigsDirectory.Trim();
            if (VanillaWarehouseCheckout) dict["VanillaWarehouseCheckout"] = true;
            if (AtomicNativeShipyard) dict["AtomicNativeShipyard"] = true;
            if (NativeOnsenPurchases) dict["NativeOnsenPurchases"] = true;
            if (AtomicNativeWater) dict["AtomicNativeWater"] = true;
            if (AuthoritativeCargoTrade) dict["AuthoritativeCargoTrade"] = true;
            if (AuthoritativeCargoCarrierFees) dict["AuthoritativeCargoCarrierFees"] = true;
            if (VanillaShelfReservations) dict["VanillaShelfReservations"] = true;
            if (OwnerBoundFinancedCargo) dict["OwnerBoundFinancedCargo"] = true;
            if (AllowCargoMarketReseed) dict["AllowCargoMarketReseed"] = true;
#if !THUNDERSTORE
            if (ShareMods != defaults.ShareMods) dict["ShareMods"] = ShareMods;
            if (!string.IsNullOrWhiteSpace(ClientModsDirectory)) dict["ClientModsDirectory"] = ClientModsDirectory.Trim();
#endif
            if (AllowAllOnlineSleepFastForward != defaults.AllowAllOnlineSleepFastForward) dict["AllowAllOnlineSleepFastForward"] = AllowAllOnlineSleepFastForward;
            if (Math.Abs(MaxSeaSleepRate - defaults.MaxSeaSleepRate) > 0.001f) dict["MaxSeaSleepRate"] = MaxSeaSleepRate;
            if (Math.Abs(MinSeaSleepRate - defaults.MinSeaSleepRate) > 0.001f) dict["MinSeaSleepRate"] = MinSeaSleepRate;
            if (EnableAdaptiveSleepPacing != defaults.EnableAdaptiveSleepPacing) dict["EnableAdaptiveSleepPacing"] = EnableAdaptiveSleepPacing;
            if (AllowOldCharacters != defaults.AllowOldCharacters) dict["AllowOldCharacters"] = AllowOldCharacters;
            if (StoreIdleStarterBoatAfterDays != defaults.StoreIdleStarterBoatAfterDays) dict["StoreIdleStarterBoatAfterDays"] = StoreIdleStarterBoatAfterDays;
            if (CheckpointIntervalSeconds != defaults.CheckpointIntervalSeconds) dict["CheckpointIntervalSeconds"] = CheckpointIntervalSeconds;
            if (CheckpointRetainTenMinSlots != defaults.CheckpointRetainTenMinSlots)
                dict["CheckpointRetainTenMinSlots"] = Math.Max(0, Math.Min(12, CheckpointRetainTenMinSlots));
            if (CheckpointKeepGenerations != defaults.CheckpointKeepGenerations) dict["CheckpointKeepGenerations"] = CheckpointKeepGenerations;
            if (DurableCommandWorld.HasValue) dict["DurableCommandWorld"] = DurableCommandWorld.Value;
            if (DurableRescueV1.HasValue) dict["DurableRescueV1"] = DurableRescueV1.Value;
            if (DurableNativeConsumptionV1.HasValue) dict["DurableNativeConsumptionV1"] = DurableNativeConsumptionV1.Value;
            if (DurableHandTransfersV1.HasValue) dict["DurableHandTransfersV1"] = DurableHandTransfersV1.Value;
            if (BubbleCheckpointIntervalMs != defaults.BubbleCheckpointIntervalMs) dict["BubbleCheckpointIntervalMs"] = BubbleCheckpointIntervalMs;
            if (HandoverTimeoutMs != defaults.HandoverTimeoutMs) dict["HandoverTimeoutMs"] = HandoverTimeoutMs;
            if (CatchUpMaxPendingDeltas != defaults.CatchUpMaxPendingDeltas) dict["CatchUpMaxPendingDeltas"] = CatchUpMaxPendingDeltas;
            if (CatchUpMaxLoadSeconds != defaults.CatchUpMaxLoadSeconds) dict["CatchUpMaxLoadSeconds"] = CatchUpMaxLoadSeconds;
            if (RequireScopedAuthorityV1) dict["RequireScopedAuthorityV1"] = true;
            if (TicksPerSecond != defaults.TicksPerSecond) dict["TicksPerSecond"] = TicksPerSecond;
            if (TemplateChunkBytes != defaults.TemplateChunkBytes) dict["TemplateChunkBytes"] = TemplateChunkBytes;
            if (TemplateChunksPerTickPerClient != defaults.TemplateChunksPerTickPerClient) dict["TemplateChunksPerTickPerClient"] = TemplateChunksPerTickPerClient;
            if (JoinBootstrapChunkBytes != defaults.JoinBootstrapChunkBytes) dict["JoinBootstrapChunkBytes"] = JoinBootstrapChunkBytes;
            if (WalSegmentRotateBytes != defaults.WalSegmentRotateBytes) dict["WalSegmentRotateBytes"] = WalSegmentRotateBytes;
            if (ReceiptRetentionCount != defaults.ReceiptRetentionCount) dict["ReceiptRetentionCount"] = ReceiptRetentionCount;
            if (ReceiptRetentionHours != defaults.ReceiptRetentionHours) dict["ReceiptRetentionHours"] = ReceiptRetentionHours;
            if (EnableServerPlugins != defaults.EnableServerPlugins) dict["EnableServerPlugins"] = EnableServerPlugins;
            if (!string.Equals(ServerPluginsDirectory ?? "server_plugins", defaults.ServerPluginsDirectory, StringComparison.Ordinal))
                dict["ServerPluginsDirectory"] = string.IsNullOrWhiteSpace(ServerPluginsDirectory) ? "server_plugins" : ServerPluginsDirectory.Trim();
            if (ServerPluginPermissions != null && ServerPluginPermissions.Count > 0)
            {
                var permOut = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in ServerPluginPermissions)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        permOut[kv.Key.Trim()] = new List<string>(kv.Value);
                }
                if (permOut.Count > 0)
                    dict["ServerPluginPermissions"] = permOut;
            }
            if (ModApiMaxBytesPerMod != defaults.ModApiMaxBytesPerMod) dict["ModApiMaxBytesPerMod"] = ModApiMaxBytesPerMod;
            if (ModApiMaxTotalBytes != defaults.ModApiMaxTotalBytes) dict["ModApiMaxTotalBytes"] = ModApiMaxTotalBytes;
            if (CanonicalDedicatedGameplay) DedicatedGameplayPolicy.RemoveRetiredKeys(dict);

            return dict;
        }

        public static ServerConfig FromJson(string json) => FromFields(SimpleJson.ParseObject(json));

        private static ServerConfig FromFields(Dictionary<string, object> map, bool canonicalDedicated = false)
        {
            if (canonicalDedicated)
            {
                // Keep the original raw map for transactional config edits.
                // Retired values must not enter the typed reader, even if they
                // were mis-typed, or a stale .bak could silently select a world.
                map = new Dictionary<string, object>(map, map.Comparer);
                DedicatedGameplayPolicy.RemoveRetiredKeys(map, checkCargoConflict: true);
            }
            var cfg = new ServerConfig();
            cfg.WorldId = SimpleJson.GetString(map, "WorldId", cfg.WorldId);
            cfg.WorldName = SimpleJson.GetString(map, "WorldName", cfg.WorldName);
            string worldDir = SimpleJson.GetString(map, "WorldDirectory", cfg.WorldDirectory);
            cfg.WorldDirectory = string.IsNullOrWhiteSpace(worldDir) ? "world" : worldDir.Trim();
            if (map.TryGetValue("StartRegion", out object rawReg))
            {
                if (rawReg is long rl)
                    cfg.StartRegion = (int)Math.Max(0L, Math.Min(2L, rl));
                else if (rawReg is string rs && TryParseRegion(rs, out int parsedReg))
                    cfg.StartRegion = parsedReg;
            }
            cfg.ImportSave = SimpleJson.GetString(map, "ImportSave", cfg.ImportSave) ?? "";
            Guid.TryParse(SimpleJson.GetString(map, "ImportOwnerPlayerId", ""), out cfg.ImportOwnerPlayerId);
            cfg.BindAddress = SimpleJson.GetString(map, "BindAddress", cfg.BindAddress);
            cfg.Port = SimpleJson.GetInt(map, "Port", cfg.Port);
            if (cfg.Port < 1 || cfg.Port > 65535) cfg.Port = 7777;
            cfg.PublicEndpoint = SimpleJson.GetString(map, "PublicEndpoint", cfg.PublicEndpoint);
            cfg.MaxClients = Math.Max(1, Math.Min(250, SimpleJson.GetInt(map, "MaxClients", cfg.MaxClients)));
            cfg.CheckpointIntervalSeconds = Math.Max(5, SimpleJson.GetInt(map, "CheckpointIntervalSeconds", cfg.CheckpointIntervalSeconds));
            cfg.CheckpointRetainTenMinSlots = Math.Max(0, Math.Min(12,
                SimpleJson.GetInt(map, "CheckpointRetainTenMinSlots", cfg.CheckpointRetainTenMinSlots)));
            int keepGens = SimpleJson.GetInt(map, "CheckpointKeepGenerations", cfg.CheckpointKeepGenerations);
            cfg.CheckpointKeepGenerations = keepGens <= 0 ? 0 : Math.Max(3, keepGens);
            if (map.TryGetValue("DurableCommandWorld", out object durableMode))
            {
                if (!(durableMode is bool enabled))
                    throw new InvalidDataException("DurableCommandWorld must be true or false when specified.");
                cfg.DurableCommandWorld = enabled;
            }
            if (map.TryGetValue("DurableNativeConsumptionV1", out object consumeMode))
            {
                if (!(consumeMode is bool enabled))
                    throw new InvalidDataException("DurableNativeConsumptionV1 must be true or false when specified.");
                cfg.DurableNativeConsumptionV1 = enabled;
            }
            if (map.TryGetValue("DurableHandTransfersV1", out object transferMode))
            {
                if (!(transferMode is bool enabled))
                    throw new InvalidDataException("DurableHandTransfersV1 must be true or false when specified.");
                cfg.DurableHandTransfersV1 = enabled;
            }
            if (map.TryGetValue("DurableRescueV1", out object rescueMode))
            {
                if (!(rescueMode is bool enabled))
                    throw new InvalidDataException("DurableRescueV1 must be true or false when specified.");
                cfg.DurableRescueV1 = enabled;
            }
            cfg.BubbleCheckpointIntervalMs = Math.Max(100, SimpleJson.GetInt(map, "BubbleCheckpointIntervalMs", cfg.BubbleCheckpointIntervalMs));
            cfg.HandoverTimeoutMs = Math.Max(100, SimpleJson.GetInt(map, "HandoverTimeoutMs", cfg.HandoverTimeoutMs));
            cfg.CatchUpMaxPendingDeltas = Math.Max(64, SimpleJson.GetInt(map, "CatchUpMaxPendingDeltas", cfg.CatchUpMaxPendingDeltas));
            cfg.CatchUpMaxLoadSeconds = Math.Max(5, SimpleJson.GetInt(map, "CatchUpMaxLoadSeconds", cfg.CatchUpMaxLoadSeconds));
            cfg.RequireScopedAuthorityV1 = SimpleJson.GetBool(map, "RequireScopedAuthorityV1", false);
            cfg.AllowSteamFriendJoin = SimpleJson.GetBool(map, "AllowSteamFriendJoin", cfg.AllowSteamFriendJoin);
            cfg.AllowOldCharacters = SimpleJson.GetBool(map, "AllowOldCharacters", cfg.AllowOldCharacters);
            cfg.AllowAllOnlineSleepFastForward = SimpleJson.GetBool(map, "AllowAllOnlineSleepFastForward", cfg.AllowAllOnlineSleepFastForward);
            float rawMaxSea = SimpleJson.GetFloat(map, "MaxSeaSleepRate", cfg.MaxSeaSleepRate);
            if (float.IsNaN(rawMaxSea) || float.IsInfinity(rawMaxSea)) rawMaxSea = WorldClockRates.DefaultMaxSeaSleep;
            cfg.MaxSeaSleepRate = Math.Max(1f, Math.Min(WorldClockRates.HardMaxSeaSleep, rawMaxSea));
            float rawMinSea = SimpleJson.GetFloat(map, "MinSeaSleepRate", cfg.MinSeaSleepRate);
            if (float.IsNaN(rawMinSea) || float.IsInfinity(rawMinSea)) rawMinSea = WorldClockRates.SeaSleep;
            cfg.MinSeaSleepRate = Math.Max(1f, Math.Min(cfg.MaxSeaSleepRate, rawMinSea));
            cfg.EnableAdaptiveSleepPacing = SimpleJson.GetBool(map, "EnableAdaptiveSleepPacing", cfg.EnableAdaptiveSleepPacing);
            bool legacyShared = SimpleJson.GetBool(map, "SharedCrewWalletDefault", false);
            if (map.TryGetValue("CrewMode", out object rawCrewMode) && rawCrewMode is string rawCrewStr && !string.IsNullOrWhiteSpace(rawCrewStr))
            {
                cfg.CrewMode = string.Equals(rawCrewStr.Trim(), CrewModeSingleCrew, StringComparison.OrdinalIgnoreCase)
                    ? CrewModeSingleCrew
                    : CrewModeSoloTeams;
                cfg.SharedCrewWalletDefault = cfg.CrewMode == CrewModeSingleCrew;
            }
            else
            {
                cfg.SharedCrewWalletDefault = legacyShared;
                cfg.CrewMode = legacyShared ? CrewModeSingleCrew : CrewModeSoloTeams;
            }
            string rawSpawnPolicy = SimpleJson.GetString(map, "SpawnPolicy", cfg.SpawnPolicy);
            cfg.SpawnPolicy = string.Equals((rawSpawnPolicy ?? "").Trim(), SpawnPolicyServerRegion, StringComparison.OrdinalIgnoreCase)
                ? SpawnPolicyServerRegion
                : SpawnPolicyPlayerChoice;
            cfg.AllowCrewVesselTeleport = SimpleJson.GetBool(map, "AllowCrewVesselTeleport", cfg.AllowCrewVesselTeleport);
            if (map.TryGetValue("ItemOwnershipPolicy", out object policy) &&
                Enum.TryParse(policy as string, true, out ItemOwnershipPolicy parsedPolicy) &&
                Enum.IsDefined(typeof(ItemOwnershipPolicy), parsedPolicy))
                cfg.ItemOwnershipPolicy = parsedPolicy;
            cfg.LockVesselsToCrew = SimpleJson.GetBool(map, "LockVesselsToCrew", cfg.LockVesselsToCrew);
            cfg.PassOutRecoverToPort = SimpleJson.GetBool(map, "PassOutRecoverToPort", cfg.PassOutRecoverToPort);
            cfg.ShopsOpenAtNight = SimpleJson.GetBool(map, "ShopsOpenAtNight", cfg.ShopsOpenAtNight);
            cfg.SecretItemRespawnDays = Math.Max(0, Math.Min(MaxSecretItemRespawnDays,
                SimpleJson.GetInt(map, "SecretItemRespawnDays", cfg.SecretItemRespawnDays)));
            if (map.TryGetValue("MissionTimerMode", out object timer))
                cfg.MissionTimerMode = ParseMissionTimerMode(timer as string);
            cfg.PauseWhenEmpty = SimpleJson.GetBool(map, "PauseWhenEmpty", cfg.PauseWhenEmpty);
            cfg.BackupIntervalMinutes = Math.Max(0, SimpleJson.GetInt(map, "BackupIntervalMinutes", cfg.BackupIntervalMinutes));
            cfg.BackupKeepCount = Math.Max(1, SimpleJson.GetInt(map, "BackupKeepCount", cfg.BackupKeepCount));
            cfg.StoreIdleStarterBoatAfterDays = Math.Max(0, SimpleJson.GetInt(map, "StoreIdleStarterBoatAfterDays", cfg.StoreIdleStarterBoatAfterDays));
            cfg.TicksPerSecond = Math.Max(1, Math.Min(60, SimpleJson.GetInt(map, "TicksPerSecond", cfg.TicksPerSecond)));
            cfg.TemplateChunkBytes = Math.Max(1024, Math.Min(65536, SimpleJson.GetInt(map, "TemplateChunkBytes", cfg.TemplateChunkBytes)));
            cfg.TemplateChunksPerTickPerClient = Math.Max(1, Math.Min(256, SimpleJson.GetInt(map, "TemplateChunksPerTickPerClient", cfg.TemplateChunksPerTickPerClient)));
            cfg.JoinBootstrapChunkBytes = Math.Max(1024, Math.Min(65536, SimpleJson.GetInt(map, "JoinBootstrapChunkBytes", cfg.JoinBootstrapChunkBytes)));
            cfg.WalSegmentRotateBytes = Math.Max(64 * 1024, SimpleJson.GetInt(map, "WalSegmentRotateBytes", cfg.WalSegmentRotateBytes));
            cfg.ReceiptRetentionCount = Math.Max(64, SimpleJson.GetInt(map, "ReceiptRetentionCount", cfg.ReceiptRetentionCount));
            cfg.ReceiptRetentionHours = Math.Max(1, SimpleJson.GetInt(map, "ReceiptRetentionHours", cfg.ReceiptRetentionHours));
            cfg.Passcode = SimpleJson.GetString(map, "Passcode", cfg.Passcode);
            cfg.AdminToken = SimpleJson.GetString(map, "AdminToken", cfg.AdminToken);
            cfg.AdminIds = SimpleJson.GetStringList(map, "AdminIds");
            cfg.AdminWorkbenchObserverIds = SimpleJson.GetStringList(map, "AdminWorkbenchObserverIds");
            cfg.AdminWorkbenchTesterIds = SimpleJson.GetStringList(map, "AdminWorkbenchTesterIds");
            cfg.WhitelistIds = SimpleJson.GetStringList(map, "WhitelistIds");
            cfg.BlacklistIds = SimpleJson.GetStringList(map, "BlacklistIds");
            cfg.RequireVerifiedSteamIdentity = SimpleJson.GetBool(map, "RequireVerifiedSteamIdentity", cfg.RequireVerifiedSteamIdentity);
            cfg.RequiredModGuids = SimpleJson.GetStringList(map, "RequiredModGuids");
            cfg.ConfirmedNonItemMods = SimpleJson.GetStringList(map, "ConfirmedNonItemMods");
            cfg.ConfirmedNonItemMods.RemoveAll(spec => !ValidNonItemSpec(spec));
            if (map.TryGetValue("ConfirmedNonItemMods", out object declarations) &&
                (!(declarations is List<object> list) || list.Count != cfg.ConfirmedNonItemMods.Count))
                cfg.ConfirmedNonItemModsProblem = "Ignored invalid ConfirmedNonItemMods value. Expected an array of guid@version strings.";
            cfg.PinFirstClientMods = SimpleJson.GetBool(map, "PinFirstClientMods", cfg.PinFirstClientMods);
            cfg.AllowUnsupportedDedicatedMods = SimpleJson.GetBool(map, "AllowUnsupportedDedicatedMods", cfg.AllowUnsupportedDedicatedMods);
            if (map.TryGetValue("OrphanedPrefabPolicy", out object orphanPolicy))
            {
                if (string.Equals((orphanPolicy as string)?.Trim(), "Warn", StringComparison.OrdinalIgnoreCase))
                    cfg.OrphanedPrefabPolicy = "Warn";
                else if (!string.Equals((orphanPolicy as string)?.Trim(), "Trash", StringComparison.OrdinalIgnoreCase))
                    cfg.OrphanedPrefabPolicyProblem = "OrphanedPrefabPolicy must be Trash or Warn. Using Trash.";
            }
            if (map.TryGetValue("UnknownModPolicy", out object unknownMods))
                cfg.ReadUnknownModPolicy(unknownMods);
            cfg.ApprovedModGuids = SimpleJson.GetStringList(map, "ApprovedModGuids");
            cfg.RequireModWorldRecipes = SimpleJson.GetBool(map, "RequireModWorldRecipes", cfg.RequireModWorldRecipes);
            cfg.AutoRequireSharedClientMods = SimpleJson.GetBool(map, "AutoRequireSharedClientMods", cfg.AutoRequireSharedClientMods);
            cfg.EnforceSimulationConfigs = SimpleJson.GetBool(map, "EnforceSimulationConfigs", cfg.EnforceSimulationConfigs);
            cfg.ClientConfigsDirectory = (SimpleJson.GetString(map, "ClientConfigsDirectory", cfg.ClientConfigsDirectory) ?? "").Trim();
            cfg.VanillaWarehouseCheckout = SimpleJson.GetBool(map, "VanillaWarehouseCheckout", false);
            cfg.AtomicNativeShipyard = SimpleJson.GetBool(map, "AtomicNativeShipyard", false);
            cfg.NativeOnsenPurchases = SimpleJson.GetBool(map, "NativeOnsenPurchases", false);
            cfg.AtomicNativeWater = SimpleJson.GetBool(map, "AtomicNativeWater", false);
            cfg.AuthoritativeCargoTrade = SimpleJson.GetBool(map, "AuthoritativeCargoTrade", false);
            cfg.AuthoritativeCargoCarrierFees = SimpleJson.GetBool(map, "AuthoritativeCargoCarrierFees", false);
            cfg.VanillaShelfReservations = SimpleJson.GetBool(map, "VanillaShelfReservations", false);
            cfg.OwnerBoundFinancedCargo = SimpleJson.GetBool(map, "OwnerBoundFinancedCargo", false);
            cfg.AllowCargoMarketReseed = SimpleJson.GetBool(map, "AllowCargoMarketReseed", false);
#if !THUNDERSTORE
            cfg.ShareMods = SimpleJson.GetBool(map, "ShareMods", cfg.ShareMods);
            cfg.ClientModsDirectory = (SimpleJson.GetString(map, "ClientModsDirectory", cfg.ClientModsDirectory) ?? "").Trim();
#endif
            cfg.EnableServerPlugins = SimpleJson.GetBool(map, "EnableServerPlugins", cfg.EnableServerPlugins);
            string plugDir = SimpleJson.GetString(map, "ServerPluginsDirectory", cfg.ServerPluginsDirectory);
            cfg.ServerPluginsDirectory = string.IsNullOrWhiteSpace(plugDir) ? "server_plugins" : plugDir.Trim();
            if (map.TryGetValue("ServerPluginPermissions", out object rawPerms) && rawPerms is Dictionary<string, object> permDict)
            {
                foreach (var kv in permDict)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    var perms = new List<string>();
                    if (kv.Value is IEnumerable seq && !(kv.Value is string))
                    {
                        foreach (object item in seq)
                        {
                            if (item is string s && !string.IsNullOrWhiteSpace(s))
                                perms.Add(s.Trim());
                        }
                    }
                    else if (kv.Value is string single && !string.IsNullOrWhiteSpace(single))
                    {
                        perms.Add(single.Trim());
                    }
                    cfg.ServerPluginPermissions[kv.Key.Trim()] = perms;
                }
            }
            cfg.ModApiMaxBytesPerMod = Math.Max(65536, Math.Min(ModStateStore.DefaultMaxTotalBytes, SimpleJson.GetInt(map, "ModApiMaxBytesPerMod", cfg.ModApiMaxBytesPerMod)));
            cfg.ModApiMaxTotalBytes = Math.Max(65536, Math.Min(ModStateStore.DefaultMaxTotalBytes, SimpleJson.GetInt(map, "ModApiMaxTotalBytes", cfg.ModApiMaxTotalBytes)));
            cfg.UseRealStarterWorld = true;
            return cfg;
        }

        public static ServerConfig LoadOrCreateFromFile(string configFilePath, string templateFallbackPath = null)
        {
            return LoadOrCreateFromFile(configFilePath, out _, defaultWorldDirectory: "world");
        }

        public static ServerConfig LoadReadOnlyFromFile(string configFilePath)
        {
            return TryLoadReadOnlyFromFile(configFilePath, out ServerConfig cfg, out _) ? cfg : null;
        }

        public static bool TryLoadReadOnlyFromFile(string configFilePath, out ServerConfig config, out string error)
            => TryLoadReadOnlyFromFile(configFilePath, out config, out error, canonicalDedicated: false);

        internal static bool TryLoadReadOnlyFromFile(string configFilePath, out ServerConfig config, out string error,
            bool canonicalDedicated, Action<ServerConfig, Dictionary<string, object>> validateBinding = null)
            => TryReadConfig(configFilePath, out config, out error, _ => canonicalDedicated, validateBinding);

        internal static bool TryLoadReadOnlyForWorld(string configFilePath, string worldDirectory, string configDirectory,
            out ServerConfig config, out string error)
            => TryReadConfig(configFilePath, out config, out error, fields =>
                DedicatedWorldProfile.HasCurrentMarker(!string.IsNullOrWhiteSpace(worldDirectory)
                    ? worldDirectory
                    : ResolveWorldDirectory(configDirectory, SimpleJson.GetString(fields, "WorldDirectory", "world"))));

        private static bool TryReadConfig(string configFilePath, out ServerConfig config, out string error,
            Func<Dictionary<string, object>, bool> usesDedicatedGrammar,
            Action<ServerConfig, Dictionary<string, object>> validateBinding = null)
        {
            config = null;
            error = "";
            if (string.IsNullOrWhiteSpace(configFilePath))
                return false;

            string fullPath = Path.GetFullPath(configFilePath);
            string bakPath = fullPath + ".bak";
            bool hasPrimary = File.Exists(fullPath);
            bool hasBak = File.Exists(bakPath);
            if (!hasPrimary && !hasBak)
                return false;

            // Explicit offline maintenance must fail closed on a broken primary. A backup
            // may point at a different world; do not silently select it for an explicit read.
            string pathToRead = hasPrimary ? fullPath : bakPath;
            try
            {
                string text;
                using (var fs = new FileStream(pathToRead, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs, Encoding.UTF8))
                {
                    text = r.ReadToEnd();
                }

                var fields = SimpleJson.ParseObject(text);
                bool canonical = usesDedicatedGrammar(fields);
                ServerConfig loaded = FromFields(fields, canonical);
                if (canonical)
                {
                    loaded.ValidateCargoTradeModes();
                    DedicatedGameplayPolicy.Apply(loaded);
                }
                loaded.UseRealStarterWorld = true;
                loaded.ConfigFilePath = fullPath;
                validateBinding?.Invoke(loaded, fields);
                config = loaded;
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed to read server configuration '" + pathToRead + "': " + ex.Message;
                return false;
            }
        }

        public static ServerConfig LoadOrCreateFromFile(string configFilePath, out bool createdNew, string defaultWorldDirectory = "world")
            => LoadOrCreateGuarded(configFilePath, out createdNew, defaultWorldDirectory, beforeWrite: null);

        internal static ServerConfig LoadOrCreateGuarded(string configFilePath, out bool createdNew,
            string defaultWorldDirectory, Action<ServerConfig> beforeWrite, bool canonicalDedicated = false)
        {
            var cfg = PrepareLoadOrCreate(configFilePath, out createdNew, defaultWorldDirectory, beforeWrite,
                out var publish, canonicalDedicated);
            cfg.RevalidateStartupConfig?.Invoke();
            publish(cfg.WorldId);
            return cfg;
        }

        // Capture the operator fields before CLI overrides. The live host can
        // defer writing defaults/identity until checkpoint and WAL verification.
        internal static ServerConfig PrepareLoadOrCreate(string configFilePath, out bool createdNew,
            string defaultWorldDirectory, Action<ServerConfig> beforeWrite, out Action<string> publish,
            bool canonicalDedicated = false, bool requireExactPrimary = false)
        {
            if (string.IsNullOrWhiteSpace(configFilePath))
                throw new ArgumentException("Config file path must not be empty.", nameof(configFilePath));

            string fullPath = Path.GetFullPath(configFilePath);
            if (requireExactPrimary)
            {
                // Owned Embedded Continue is a new hosting decision, not an
                // operator request to restore older access rules from a backup.
                var loaded = ReadRequiredPrimaryConfig(fullPath, canonicalDedicated, out string digest);
                loaded.ExactPrimaryStartupDigest = digest;
                beforeWrite?.Invoke(loaded);
                loaded.RevalidateStartupConfig = () =>
                {
                    ReadRequiredPrimaryConfig(fullPath, canonicalDedicated, out string currentDigest);
                    if (!string.Equals(digest, currentDigest, StringComparison.Ordinal)) throw StartupConfigChanged();
                };
                createdNew = false;
                publish = _ => { };
                return loaded;
            }
            if (canonicalDedicated && Directory.Exists(fullPath))
                throw new InvalidDataException("The selected server configuration path is a directory, not a file.");

            if (File.Exists(fullPath) || File.Exists(fullPath + ".bak"))
            {
                string originalText = null;
                var fields = ReadFields(fullPath, out ServerConfig loaded, out bool recovered, canonicalDedicated,
                    canonicalDedicated ? text => originalText = text : (Action<string>)null);
                loaded.UseRealStarterWorld = true;
                loaded.ConfigFilePath = fullPath;
                string storedId = SimpleJson.GetString(fields, "WorldId", "");
                bool missingId = IsPlaceholderOrEmptyWorldId(storedId);
                if (missingId) loaded.WorldId = Guid.NewGuid().ToString("N");
                beforeWrite?.Invoke(loaded);
                if (canonicalDedicated)
                {
                    void ConfirmSelectedConfig()
                    {
                        try
                        {
                            string currentText = null;
                            ReadFields(fullPath, out _, out bool currentRecovered, canonicalDedicated: true,
                                observeText: text => currentText = text);
                            if (recovered == currentRecovered && string.Equals(originalText, currentText, StringComparison.Ordinal))
                                return;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                            ex is InvalidDataException || ex is AggregateException)
                        {
                            throw StartupConfigChanged(ex);
                        }
                        throw StartupConfigChanged();
                    }

                    loaded.RevalidateStartupConfig = ConfirmSelectedConfig;
                    // Booting is never an edit to an existing operator config.
                    // In particular a .bak stays a .bak, and a restored world's
                    // verified UUID in memory wins over copied config metadata.
                    publish = _ => { };
                }
                else
                {
                    publish = authoritativeWorldId =>
                    {
                        if (!missingId) return;
                        fields["WorldId"] = authoritativeWorldId;
                        WriteFields(fullPath, fields, recovered, loaded.CanonicalDedicatedGameplay);
                    };
                }
                createdNew = false;
                return loaded;
            }

            var created = new ServerConfig
            {
                WorldDirectory = string.IsNullOrWhiteSpace(defaultWorldDirectory) ? "world" : defaultWorldDirectory.Trim(),
                PauseWhenEmpty = true,
                BackupIntervalMinutes = 60,
                UseRealStarterWorld = true,
                ConfigFilePath = fullPath,
            };
            beforeWrite?.Invoke(created);
            var defaults = created.ToFields();
            void RequireNoNewConfig()
            {
                if (File.Exists(fullPath) || Directory.Exists(fullPath) ||
                    File.Exists(fullPath + ".bak") || Directory.Exists(fullPath + ".bak"))
                    throw StartupConfigChanged();
            }
            if (canonicalDedicated) created.RevalidateStartupConfig = RequireNoNewConfig;
            publish = authoritativeWorldId =>
            {
                string parentDir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);
                defaults["WorldId"] = authoritativeWorldId;
                if (!canonicalDedicated)
                {
                    WriteFields(fullPath, defaults, recovered: false);
                    return;
                }

                byte[] bytes = Encoding.UTF8.GetBytes(SimpleJson.SerializeObject(defaults));
                // WriteNew uses non-overwriting File.Move. An editor winning
                // after the final existence probe still keeps its primary file.
                try { AtomicSaveFile.WriteNew(fullPath, s => s.Write(bytes, 0, bytes.Length), RequireNoNewConfig); }
                catch (IOException ex) when (File.Exists(fullPath) || Directory.Exists(fullPath)) { throw StartupConfigChanged(ex); }
            };
            createdNew = true;
            return created;
        }

        internal static ServerConfig ReadRequiredPrimaryConfig(string path, bool canonicalDedicated, out string digest)
            => ReadRequiredPrimaryConfig(path, canonicalDedicated, out digest, out _);

#if EMBEDDED_OWNER_UNITY_QA
        internal static ServerConfig ReadRequiredPrimaryConfig(string path, bool canonicalDedicated, out string digest,
            out Dictionary<string, object> originalFields) =>
            ReadRequiredPrimaryConfigCore(path, canonicalDedicated, out digest, out originalFields, listing: false);

        internal static ServerConfig ReadPrivateQaWorldListPrimaryConfig(string path) =>
            ReadRequiredPrimaryConfigCore(path, canonicalDedicated: true, out _, out _, listing: true);

        private static ServerConfig ReadRequiredPrimaryConfigCore(string path, bool canonicalDedicated, out string digest,
            out Dictionary<string, object> originalFields, bool listing)
#else
        internal static ServerConfig ReadRequiredPrimaryConfig(string path, bool canonicalDedicated, out string digest,
            out Dictionary<string, object> originalFields)
#endif
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("A linked file or directory cannot be the primary configuration.");
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
#if EMBEDDED_OWNER_UNITY_QA
                if (listing && !SailwindCoop.Runtime.EmbeddedUnityQaRegularHandle.Matches(input, path))
                    throw new InvalidDataException("The selected configuration is not the exact unlinked primary file.");
#endif
                long length = input.Length;
                if (length == 0 || length > 256 * 1024)
                    throw new InvalidDataException("The primary configuration is outside its expected size.");
                using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
                byte[] bytes = reader.ReadBytes((int)length);
                if (bytes.Length != length || input.ReadByte() != -1) throw StartupConfigChanged();

                // Use the ordinary config grammar, but compare the exact bytes
                // consumed from this handle and never reopen the name or .bak.
                using var text = new StreamReader(new MemoryStream(bytes, writable: false), new UTF8Encoding(false, true));
#if EMBEDDED_OWNER_UNITY_QA
                string json = text.ReadToEnd();
                originalFields = listing ? SimpleJson.ParseObjectWithBudget(json, 8, 16 * 1024) : SimpleJson.ParseObject(json);
#else
                originalFields = SimpleJson.ParseObject(text.ReadToEnd());
#endif
                if (IsPlaceholderOrEmptyWorldId(SimpleJson.GetString(originalFields, "WorldId", "")))
                    throw new InvalidDataException("An explicit WorldId in the primary configuration is required.");
                ServerConfig config = FromFields(originalFields, canonicalDedicated);
                config.ConfigFilePath = path;
                config.UseRealStarterWorld = true;
                digest = CheckpointWriter.ComputeSha256Hex(bytes);
#if EMBEDDED_OWNER_UNITY_QA
                if (listing && !SailwindCoop.Runtime.EmbeddedUnityQaRegularHandle.Matches(input, path))
                    throw new InvalidDataException("The selected configuration handle changed during the private listing.");
#endif
                return config;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException ||
                ex is FormatException || ex is ArgumentException)
            {
                throw new InvalidDataException("The selected world requires a valid primary server configuration. Restore it explicitly before hosting.", ex);
            }
        }

        private static InvalidDataException StartupConfigChanged(Exception inner = null) =>
            new InvalidDataException("Server configuration changed during startup. The newer file was not replaced. Restart to use it.", inner);

        public static ServerConfig LoadOrCreate(string worldDir)
        {
            if (string.IsNullOrWhiteSpace(worldDir))
                throw new ArgumentException("World directory must not be empty.", nameof(worldDir));

            Directory.CreateDirectory(worldDir);
            return LoadOrCreateFromFile(Path.Combine(worldDir, "server.config.json"), out _, defaultWorldDirectory: ".");
        }

        public bool TryGetPluginPermissionCap(string pluginGuid, out SailwindCoop.Server.Contracts.PluginPermission cap)
        {
            cap = SailwindCoop.Server.Contracts.PluginPermission.All;
            if (ServerPluginPermissions == null || ServerPluginPermissions.Count == 0)
                return false;
            List<string> list = null;
            if (!string.IsNullOrWhiteSpace(pluginGuid) && ServerPluginPermissions.TryGetValue(pluginGuid.Trim(), out List<string> specific))
                list = specific;
            else if (ServerPluginPermissions.TryGetValue("*", out List<string> wildcard))
                list = wildcard;
            if (list == null)
                return false;

            SailwindCoop.Server.Contracts.PluginPermission mask = SailwindCoop.Server.Contracts.PluginPermission.None;
            for (int i = 0; i < list.Count; i++)
            {
                string raw = (list[i] ?? "").Trim();
                if (raw.Length == 0) continue;
                if (raw == "*" || string.Equals(raw, "All", StringComparison.OrdinalIgnoreCase))
                {
                    mask = SailwindCoop.Server.Contracts.PluginPermission.All;
                    break;
                }
                if (Enum.TryParse(raw, ignoreCase: true, out SailwindCoop.Server.Contracts.PluginPermission flag))
                    mask |= flag;
            }
            cap = mask;
            return true;
        }

        // Parse inside Read so both JSON syntax and config conversion participate in recovery.
        internal static Dictionary<string, object> ReadFields(string path, out ServerConfig config, out bool recovered,
            bool canonicalDedicated = false, Action<string> observeText = null)
        {
            ServerConfig loaded = null;
            var fields = AtomicSaveFile.Read(path, stream =>
            {
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string text = reader.ReadToEnd();
                    var map = SimpleJson.ParseObject(text);
                    loaded = FromFields(map, canonicalDedicated);
                    observeText?.Invoke(text);
                    return map;
                }
            }, out recovered);
            config = loaded;
            return fields;
        }

        internal static void WriteFields(string path, Dictionary<string, object> fields, bool recovered,
            bool canonicalDedicated = false)
        {
            if (canonicalDedicated) DedicatedGameplayPolicy.RemoveRetiredKeys(fields);
            byte[] bytes = Encoding.UTF8.GetBytes(SimpleJson.SerializeObject(fields));
            AtomicSaveFile.Write(path, s => s.Write(bytes, 0, bytes.Length), preserveBackup: recovered);
        }

        internal static void PreflightSave(string path)
        {
            if (File.Exists(path) || File.Exists(path + ".bak")) ReadFields(path, out _, out _);
        }

        private Dictionary<string, object> ReadExistingFields(string path, out ServerConfig config, out bool recovered)
        {
            config = null;
            recovered = false;
            return File.Exists(path) || File.Exists(path + ".bak")
                ? ReadFields(path, out config, out recovered, CanonicalDedicatedGameplay)
                : null;
        }

        public void Save(string path)
        {
            var fields = ToFields();
            // Embedded and export can save after recovery or with an override config.
            // Inspect the actual target rather than trusting state from a different path.
            var original = ReadExistingFields(path, out ServerConfig previous, out bool recovered);
            if (original != null)
            {
                var previousFields = previous.ToFields();
                foreach (var kv in original)
                {
                    // Carry extension data through full writes, but don't restore a known
                    // optional setting that was explicitly changed back to its default.
                    if (!previousFields.ContainsKey(kv.Key) && !fields.ContainsKey(kv.Key))
                        fields[kv.Key] = kv.Value;
                }
            }
            WriteFields(path, fields, recovered, CanonicalDedicatedGameplay);
        }
    }
}
