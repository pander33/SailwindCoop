using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    // An offline authoring aid, not a startup/admission check. No world directory, socket, plugin
    // or checkpoint is opened. Runtime interpretation comes from the same PortCatalogService.
    internal static class PortOverrideCheckCli
    {
        private const string Usage = "--check-port-override <file> [--json] [--require-no-retained-berths]";
        private const int MaxBytes = 4 * 1024 * 1024;
        // Author-tool budget only. At the 25 rows scanned by VesselSpawnService this allows
        // 1,600 candidates and a 256-byte float offset array. Shipped surveyed grids use 4–5.
        private const int MaxAuthorAnchorageColumns = 64;

        private sealed class Report
        {
            public bool Ok => Errors.Count == 0;
            public string Scope => "ports-only";
            public string Digest { get; set; }
            public List<object> Ports { get; } = new List<object>();
            public List<string> Errors { get; } = new List<string>();
            public List<string> Warnings { get; } = new List<string>();
            internal readonly List<string> Summaries = new List<string>();

            internal void Issue(string path, string message, bool error = true)
            {
                var issues = error ? Errors : Warnings;
                if (issues.Count < 32) issues.Add(path + ": " + message);
                else if (issues.Count == 32) issues.Add("Additional diagnostics omitted.");
            }
        }

        public static int Run(string[] args, TextWriter output, TextWriter error)
        {
            bool json = false, strict = false;
            if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
            { error.WriteLine(Usage); return 2; }
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--json" && !json) json = true;
                else if (args[i] == "--require-no-retained-berths" && !strict) strict = true;
                else { error.WriteLine(Usage); return 2; }
            }
            var report = new Report();
            try
            {
                using var input = File.OpenRead(args[1]);
                if (input.Length <= 0 || input.Length > MaxBytes)
                    throw new InvalidDataException("Provide a non-empty UTF-8 port override of at most 4 MiB.");
                var image = new byte[checked((int)input.Length)];
                input.ReadExactly(image);
                if (input.ReadByte() != -1) throw new IOException("The input changed while it was read; retry.");
                Inspect(image, strict, report);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                ex is JsonException || ex is InvalidDataException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            { report.Issue("$", ex.Message); }
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            if (json) output.WriteLine(JsonSerializer.Serialize(report, options));
            else
            {
                output.WriteLine("Port override: " + (report.Ok ? "PASS" : "FAIL") + " (ports only; not map or mod compatibility)");
                foreach (string summary in report.Summaries) output.WriteLine("  " + summary);
                foreach (string warning in report.Warnings) output.WriteLine("WARNING " + warning);
                foreach (string issue in report.Errors) error.WriteLine("ERROR " + issue);
            }
            return report.Ok ? 0 : 1;
        }

        private static void Inspect(byte[] image, bool strict, Report report)
        {
            // Validate authored types and duplicates before the permissive runtime reader can silently
            // discard a row or coerce a typo to a zero vector. This is not a second catalog decoder.
            int start = image.Length >= 3 && image[0] == 0xef && image[1] == 0xbb && image[2] == 0xbf ? 3 : 0;
            using var doc = JsonDocument.Parse(image.AsMemory(start), new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
            var root = doc.RootElement;
            if (!Fields(root, "$", report, "ports schemaVersion notes surveyedDate")) return;
            if (!root.TryGetProperty("ports", out var ports) || ports.ValueKind != JsonValueKind.Array || ports.GetArrayLength() == 0)
            { report.Issue("$.ports", "Provide a nonempty array of port definitions."); return; }

            var indices = new HashSet<int>();
            var ordered = new List<int>();
            int i = -1;
            foreach (var p in ports.EnumerateArray())
            {
                ++i;
                if (report.Errors.Count >= 32) break;
                string path = "$.ports[" + i + "]";
                if (!Fields(p, path, report, "portIndex name region isShipyardHub portPos pos berths anchorage notes")) continue;
                if (!p.TryGetProperty("portIndex", out var key) || !Int32(key, out int id) || id < 0)
                { report.Issue(path + ".portIndex", "Supply a nonnegative integer port index."); continue; }
                if (!indices.Add(id))
                { report.Issue(path + ".portIndex", "Duplicate port " + id + "; later rows replace earlier rows."); continue; }
                ordered.Add(id);
                bool vanilla = WorldPortCatalog.TryGetPort(id, out _);
                Vector(p, path, report, "portPos", "pos", !vanilla, 2, 3);
                if (p.TryGetProperty("region", out var region) && !Int32(region, out _))
                    report.Issue(path + ".region", "Supply an integer region index.");
                if (p.TryGetProperty("name", out var name) && (name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString())))
                    report.Issue(path + ".name", "Supply a non-empty name.");
                if (p.TryGetProperty("isShipyardHub", out var hub) && hub.ValueKind != JsonValueKind.True && hub.ValueKind != JsonValueKind.False)
                    report.Issue(path + ".isShipyardHub", "Use a JSON boolean.");
                if (p.TryGetProperty("berths", out var berths))
                {
                    if (berths.ValueKind != JsonValueKind.Array) report.Issue(path + ".berths", "Supply an array of berths.");
                    else
                    {
                        int n = 0;
                        foreach (var b in berths.EnumerateArray())
                        {
                            CheckBerth(b, path + ".berths[" + n++ + "]", report);
                            if (report.Errors.Count >= 32) break;
                        }
                    }
                }
                if (p.TryGetProperty("anchorage", out var a)) CheckAnchorage(a, path + ".anchorage", report);
            }
            if (!report.Ok) return;
            var catalog = new PortCatalogService();
            catalog.ApplyWorldOverrideImage(image);
            report.Digest = catalog.OverrideDigestHex;
            for (i = 0; i < ordered.Count; i++)
            {
                int id = ordered[i];
                string path = "$.ports[" + i + "]";
                if (!catalog.HasPortOverride(id) || !catalog.TryGetPort(id, out var port))
                { report.Issue(path, "The WorldServer did not register this port index."); continue; }
                var surveyed = VesselSpawnService.GetSurveyedBerths(id);
                var actual = catalog.GetBerthsForPort(id);
                bool moved = WorldPortCatalog.TryGetPort(id, out var original) && (original.X != port.X || original.Z != port.Z);
                string anchorage = catalog.TryGetCustomAnchorageForPort(id, out var customAnchorage) ? "authored" :
                    catalog.TryGetAnchorageForPort(id, out _) ? "surveyed" : "none";
                int? authoredAnchorageColumns = null;
                if (customAnchorage != null)
                {
                    // Counts were bounded before decoding. Occupancy can select any cell or the fallback.
                    var grid = VesselSpawnService.ResolveCustomAnchorageGrid(id, customAnchorage);
                    authoredAnchorageColumns = grid.ColOffsets.Length;
                    CheckGridPositions(grid, path + ".anchorage", report);
                }
                var first = actual.Count == 0 ? null : new { position = new[] { actual[0].Pos.x, actual[0].Pos.y, actual[0].Pos.z }, bollard = actual[0].BollardA };
                report.Ports.Add(new { portIndex = id, name = port.Name, region = port.Region, positionXZ = new[] { port.X, port.Z },
                    movedVanillaCenter = moved, authoredBerths = actual.Count - surveyed.Length, retainedSurveyedBerths = surveyed.Length,
                    firstCandidate = first, anchorage, authoredAnchorageColumns });
                report.Summaries.Add(FormattableString.Invariant($"Port {id} ({port.Name}), region {port.Region}, center X/Z {port.X}/{port.Z}; authored berths: {actual.Count - surveyed.Length}, retained surveyed: {surveyed.Length}, anchorage: {anchorage}."));
                if (authoredAnchorageColumns.HasValue) report.Summaries.Add("  Effective anchorage columns: " + authoredAnchorageColumns.Value + ".");
                if (first != null) report.Summaries.Add(FormattableString.Invariant($"  First candidate: {first.bollard}, X/Y/Z {first.position[0]}/{first.position[1]}/{first.position[2]}."));
                if (customAnchorage != null && ports[i].TryGetProperty("anchorage", out var authored))
                {
                    // Report what the actual decoder selected; do not reproduce its defaults/clamping.
                    foreach (var field in new[] { "baseDist", "colSpacing", "rowSpacing", "rowStep" })
                        if (authored.TryGetProperty(field, out var supplied))
                        {
                            float effective = field == "baseDist" ? customAnchorage.BaseDist :
                                field == "colSpacing" ? customAnchorage.ColSpacing : customAnchorage.RowSpacing;
                            if (supplied.GetSingle() != effective) report.Issue(path + ".anchorage." + field,
                                FormattableString.Invariant($"WorldServer resolves this value to {effective}; supply the intended usable value or omit the field."));
                        }
                }
                if (surveyed.Length != 0) report.Issue(path + ".berths",
                    (moved ? "Port center moved, but " : "") + surveyed.Length + " vanilla surveyed berth(s) remain ahead of authored berths. " +
                    "The first free one can still be selected at its original position. This file cannot replace or relocate them.", strict);
                if (moved && anchorage == "surveyed") report.Issue(path + ".anchorage",
                    "The unchanged surveyed anchorage can still be used. Provide the relocated anchorage if required.", false);
            }
        }

        private static void CheckGridPositions(VesselSpawnService.HarbourAnchorageSpec grid, string path, Report report)
        {
            if (grid.ColOffsets.Any(n => !float.IsFinite(n))) report.Issue(path + ".colSpacing",
                "WorldServer resolves non-finite column offsets; reduce the spacing or use finite explicit colOffsets.");

            var fallback = grid.FallbackPosition();
            if (!float.IsFinite(fallback.x) || !float.IsFinite(fallback.z)) report.Issue(path,
                "The WorldServer fallback has non-finite X/Z; reduce the origin, base distance, or row spacing.");

            for (int row = 0; row < VesselSpawnService.HarbourAnchorageSpec.RowCount; row++)
                for (int column = 0; column < grid.ColOffsets.Length; column++)
                {
                    var candidate = grid.CandidateAt(row, column);
                    if (float.IsFinite(candidate.x) && float.IsFinite(candidate.z)) continue;
                    report.Issue(path, FormattableString.Invariant($"WorldServer row {row}, column {column} (zero-based) has non-finite X/Z; reduce the origin, base distance, spacing, or offsets."));
                    return; // identify the first bad cell without flooding the author
                }
        }

        private static bool Fields(JsonElement row, string path, Report r, string names)
        {
            if (row.ValueKind != JsonValueKind.Object) { r.Issue(path, "Supply a JSON object."); return false; }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in row.EnumerateObject())
            {
                if (!seen.Add(field.Name)) r.Issue(path + "." + field.Name, "Duplicate property; use one unambiguous value.");
                else if (!names.Split(' ').Contains(field.Name, StringComparer.Ordinal))
                    r.Issue(path + "." + field.Name, "Unrecognized author field; use the documented spelling. Allowed: " + names + ".");
            }
            return true;
        }

        private static bool Int32(JsonElement e, out int v)
        { v = 0; return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out v); }
        private static bool Number(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetSingle(out var n) && float.IsFinite(n);

        private static bool Field(JsonElement row, string path, Report r, string canonical, string alias, bool required, out JsonElement value)
        {
            bool found = row.TryGetProperty(canonical, out value);
            if (alias != null && row.TryGetProperty(alias, out var alt))
            {
                if (found) r.Issue(path, "Specify " + canonical + " or " + alias + ", not both.");
                else { value = alt; found = true; }
            }
            if (!found && required) r.Issue(path + "." + canonical, "Supply an explicit " + canonical + ".");
            return found;
        }

        private static void Vector(JsonElement row, string path, Report r, string key, string alias, bool required, int min, int max)
        {
            if (!Field(row, path, r, key, alias, required, out var v)) return;
            if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < min || v.GetArrayLength() > max || !v.EnumerateArray().All(Number))
            { r.Issue(path + "." + key, "Use " + (min == max ? min.ToString() : min + " or " + max) + " finite JSON numbers."); return; }
            if (min == 4 && v.EnumerateArray().All(x => x.GetSingle() == 0f))
                r.Issue(path + "." + key, "A zero quaternion has no orientation; provide a rotation or omit it.");
            if ((key == "waterward" || key == "lateral") && v[0].GetSingle() == 0f && v[2].GetSingle() == 0f)
                r.Issue(path + "." + key, "The horizontal direction is zero; the server would use its fallback axis.");
        }

        private static void CheckBerth(JsonElement b, string path, Report r)
        {
            if (!Fields(b, path, r, "boatPos pos boatRot rot playerPos playerRot firstBollard bollardA secondBollard bollardB notes")) return;
            Vector(b, path, r, "boatPos", "pos", true, 3, 3);
            Vector(b, path, r, "boatRot", "rot", false, 4, 4);
            Vector(b, path, r, "playerPos", null, false, 3, 3);
            Vector(b, path, r, "playerRot", null, false, 4, 4);
            if (Field(b, path, r, "firstBollard", "bollardA", true, out var first) &&
                (first.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(first.GetString())))
                r.Issue(path + ".firstBollard", "Supply the first dock object's non-empty name.");
            if (Field(b, path, r, "secondBollard", "bollardB", false, out var second) && second.ValueKind != JsonValueKind.String)
                r.Issue(path + ".secondBollard", "Supply a dock object name as a JSON string or omit it.");
        }

        private static void CheckAnchorage(JsonElement a, string path, Report r)
        {
            if (!Fields(a, path, r, "origin waterward lateral waterlineY defaultRot rot colOffsets baseDist rowStep rowSpacing columns colSpacing notes")) return;
            Vector(a, path, r, "origin", null, true, 3, 3);
            Vector(a, path, r, "waterward", null, true, 3, 3);
            Vector(a, path, r, "lateral", null, false, 3, 3);
            Vector(a, path, r, "defaultRot", "rot", false, 4, 4);
            if (Field(a, path, r, "rowStep", "rowSpacing", false, out var step) && !Number(step)) r.Issue(path + ".rowStep", "Supply a finite row spacing.");
            foreach (string f in new[] { "waterlineY", "baseDist", "colSpacing" })
                if (a.TryGetProperty(f, out var v) && !Number(v)) r.Issue(path + "." + f, "Supply a finite JSON number.");
            bool hasColumns = a.TryGetProperty("columns", out var c);
            int cols = 0;
            if (hasColumns && (!Int32(c, out cols) || cols < 1 || cols > MaxAuthorAnchorageColumns))
                r.Issue(path + ".columns", "The author preflight accepts 1–" + MaxAuthorAnchorageColumns + " integer columns per anchorage.");
            if (!a.TryGetProperty("colOffsets", out var offsets)) return;
            if (offsets.ValueKind != JsonValueKind.Array || offsets.GetArrayLength() < 1 ||
                offsets.GetArrayLength() > MaxAuthorAnchorageColumns)
            { r.Issue(path + ".colOffsets", "The author preflight accepts 1–" + MaxAuthorAnchorageColumns + " explicit offsets."); return; }
            if (!offsets.EnumerateArray().All(Number)) r.Issue(path + ".colOffsets", "Use finite JSON numbers.");
            if (hasColumns && cols != offsets.GetArrayLength()) r.Issue(path + ".columns",
                "columns conflicts with the number of colOffsets; remove it or make the counts match.");
            if (a.TryGetProperty("colSpacing", out _)) r.Issue(path + ".colSpacing",
                "colSpacing is ignored when colOffsets is supplied. Choose explicit offsets or a regular grid.");
        }
    }
}
