using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Climate 1.5.1 writes invariant numeric rows with one feature per line. Only these
    // two public world fields cross into vanilla templates; never copy a namespace.
    internal static class ClimateSaveBaseline
    {
        private const string Cells = "com.raddude.climate.PressureCells";
        private const string Systems = "com.raddude.climate.PressureSystems";
        private const int MaxText = 128 * 1024;
        private const uint Magic = 0x534D4331; // existing compat:climate envelope
        // One checkpoint slot, not a second marker beside active weather. An imported
        // native dictionary does not establish that its mod is running in this session.
        internal const string ImportedSidecar = "compat:climate-imported-v1";
        internal const string RevisionSidecar = "compat:climate-revision-v1";
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

        internal static void Seed(WorldDatabase db, Dictionary<string,string> source)
        {
            if (!TryParse(source, db.GameDay, out var state)) return;
            var writer = new NetDataWriter();
            state.Serialize(writer);
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write(Magic); w.Write(writer.Length); w.Write(writer.Data, 0, writer.Length);
            db.Sidecars[ImportedSidecar] = stream.ToArray();
        }

        internal static void CopyNativeForFirstLoad(Dictionary<string,string> source, Dictionary<string,string> target)
        {
            if (!TryParse(source, 1, out _)) return;
            target[Cells] = source[Cells]; target[Systems] = source[Systems];
        }

        // An imported private source or the disk/live native dictionary can still contain the
        // old weather. On export the last accepted world pressure replaces both fields together.
        internal static ClimateStateMsg ForExport(WorldDatabase db)
        {
            if (!db.Sidecars.TryGetValue(ServerModCompatCoordinator.SidecarClimate, out var blob))
            {
                if (db.Sidecars.ContainsKey(RevisionSidecar))
                    throw Invalid("waiting for pressure for the current world day; retry before saving");
                return null; // dormant native import or no authoritative pressure history
            }
            if (blob == null || blob.Length < 8 || blob.Length > MaxText)
                throw Invalid("incomplete stored pressure");
            using var reader = new BinaryReader(new MemoryStream(blob, false));
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != blob.Length - 8)
                throw Invalid("invalid stored pressure");
            var input = new NetDataReader(reader.ReadBytes(blob.Length - 8));
            var state = new ClimateStateMsg();
            state.Deserialize(input);
            if (input.AvailableBytes != 0 || state.Day != db.GameDay)
                throw Invalid("no accepted pressure for the current world day; wait for the weather and retry");
            return state;
        }

        internal static void WriteNativeForExport(Dictionary<string,string> target, ClimateStateMsg state,
            WorldDatabase db, Dictionary<string,string> original)
        {
            if (state != null)
            {
                WriteNative(target, state);
                return;
            }
            if (db == null || !db.Sidecars.ContainsKey(ImportedSidecar)) return;
            // A dormant native import is not a simulation update, even if a stale
            // live/disk overlay still contains these same public keys. Preserve the
            // source text exactly, including order and formatting. No other key is owned.
            if (original == null || !original.TryGetValue(Cells,out var cells) || !original.TryGetValue(Systems,out var systems))
                throw Invalid("missing the original imported pressure fields");
            target[Cells] = cells; target[Systems] = systems;
        }

        internal static void WriteNative(Dictionary<string,string> target, ClimateStateMsg state)
        {
            if (state == null) return;
            string Number(float n) => n.ToString("R", Culture);
            var cells = new StringBuilder(); var systems = new StringBuilder();
            foreach (var c in state.Cells)
                cells.AppendLine(string.Join("|", new[]{ Number(c.Origin.x), Number(c.Origin.y), Number(c.Velocity.x),
                    Number(c.Velocity.y), Number(c.Radius), Number(c.Intensity), Number(c.MoistureDelta),
                    c.SpawnDay.ToString(Culture), c.LifespanDays.ToString(Culture) }));
            foreach (var s in state.PressureSystems)
                systems.AppendLine(Number(s.x) + "|" + Number(s.y) + "|" + Number(s.z));
            target[Cells] = cells.ToString(); target[Systems] = systems.ToString();
        }

        private static bool TryParse(Dictionary<string,string> source, int day, out ClimateStateMsg state)
        {
            state = null;
            if (source == null || (!source.ContainsKey(Cells) && !source.ContainsKey(Systems))) return false;
            if (!source.TryGetValue(Cells,out var cells) || !source.TryGetValue(Systems,out var systems))
                throw Invalid("missing one of the two pressure fields");
            state = new ClimateStateMsg { Day = day, Tick = 0,
                Cells = ParseRows(cells, 9, f => new ClimateCellState {
                    Origin = new Vector2(Number(f[0]), Number(f[1])), Velocity = new Vector2(Number(f[2]), Number(f[3])),
                    Radius = Number(f[4]), Intensity = Number(f[5]), MoistureDelta = Number(f[6]),
                    SpawnDay = Integer(f[7]), LifespanDays = Integer(f[8]) }),
                PressureSystems = ParseRows(systems, 3, f => new Vector3(Number(f[0]), Number(f[1]), Number(f[2]))) };
            return true;
        }

        private static T[] ParseRows<T>(string text, int width, Func<string[],T> parse)
        {
            if (text == null || text.Length > MaxText) throw Invalid("invalid pressure field size");
            var result = new List<T>();
            using var r = new StringReader(text);
            string row;
            while ((row = r.ReadLine()) != null)
            {
                if (row.Length == 0) continue;
                if (row.Length > 1024 || result.Count == byte.MaxValue) throw Invalid("pressure array exceeds limit");
                var f = row.Split('|');
                if (f.Length != width) throw Invalid("unsupported native pressure row");
                result.Add(parse(f));
            }
            return result.ToArray();
        }
        private static float Number(string raw)
        {
            if (!float.TryParse(raw, NumberStyles.Float, Culture, out var number) || float.IsNaN(number) || float.IsInfinity(number))
                throw Invalid("invalid pressure number");
            return number;
        }
        private static int Integer(string raw)
        {
            if (!int.TryParse(raw, NumberStyles.Integer, Culture, out var number)) throw Invalid("invalid pressure day");
            return number;
        }
        private static InvalidDataException Invalid(string reason) => new InvalidDataException("Climate: " + reason + ".");
    }
}
