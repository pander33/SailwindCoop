using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal enum HostedSlotState { Open, Publishing, Closed, Abandoned }
    internal enum HostedSlotDecision { None, OfferRestore, OfferRestoreDiverged }

    // Crash marker for one vanilla slot and one local Co-op profile. It does not open a game save.
    internal sealed class HostedSlotLink
    {
        private const string Format = "SailwindCoop.HostedSlotLink/1";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly int _slot, _profile;
        private byte[] _expectedPredecessor; // Null for a new link; otherwise SHA-256 of exact persisted bytes.
        private bool _canRetryPublication; // Run-local evidence; never infer it from the marker alone.
        internal Guid WorldId, WrittenBackWorldId;
        internal HostedSlotState State;
        internal string SourceDigest = "", PublishedDigest = "";
        internal List<Guid> CreatedWorlds = new List<Guid>();

        internal HostedSlotLink(int slot, int profile)
        {
            if (slot < 1 || slot > 6) throw new ArgumentOutOfRangeException(nameof(slot));
            if (profile < 0 || profile >= EmbeddedLocalProfilePaths.SlotCount) throw new ArgumentOutOfRangeException(nameof(profile));
            _slot = slot;
            _profile = profile;
        }

        private string LinkPath(string configRoot)
        {
            if (string.IsNullOrWhiteSpace(configRoot)) throw new ArgumentException("Missing config root.");
            string name = string.Format(CultureInfo.InvariantCulture, "slot{0}-p{1}.json", _slot, _profile);
            return Path.Combine(configRoot, "SailwindCoop", "host-links", name);
        }

        internal void Begin(Guid world, string sourceDigest)
        {
            if (world == Guid.Empty || !IsDigest(sourceDigest)) throw new ArgumentException("Invalid hosted world or source digest.");
            if (!CreatedWorlds.Contains(world)) CreatedWorlds.Add(world);
            _canRetryPublication = false;
            WorldId = world;
            SourceDigest = sourceDigest;
            PublishedDigest = "";
            State = HostedSlotState.Open;
        }

        internal void MarkPublishing(string digest)
        {
            if (WorldId == Guid.Empty || !(State == HostedSlotState.Open ||
                (State == HostedSlotState.Publishing && _canRetryPublication)))
                throw new InvalidOperationException("Check the current slot before retrying an unfinished publication.");
            if (!IsDigest(digest)) throw new ArgumentException("Invalid published digest.", nameof(digest));
            _canRetryPublication = false;
            PublishedDigest = digest;
            State = HostedSlotState.Publishing;
        }

        internal void MarkPublished()
        {
            if (State != HostedSlotState.Publishing || !IsDigest(PublishedDigest))
                throw new InvalidOperationException("No hosted save is being published.");
            WrittenBackWorldId = WorldId;
            State = HostedSlotState.Closed;
        }

        internal void Abandon() => State = HostedSlotState.Abandoned;

        // Another playthrough begins in the slot: nothing of the hosted games before it belongs to it. The worlds themselves are not touched.
        internal void StartOver()
        {
            State = HostedSlotState.Abandoned;
            WrittenBackWorldId = Guid.Empty;
        }

        internal void Forget(IEnumerable<Guid> removed)
        {
            var ids = new HashSet<Guid>(removed);
            if (ids.Contains(WorldId) || ids.Contains(WrittenBackWorldId))
                throw new InvalidOperationException("A hosted world which this slot still needs cannot be forgotten.");
            CreatedWorlds.RemoveAll(ids.Contains);
        }

        // Rollback a synchronous failed fresh launch only. Persist with the same
        // predecessor CAS as Begin; never forget the ID of either imported world.
        internal sealed class Unpublished
        {
            internal Guid World;
            internal HostedSlotState State;
            internal string Source, Published;
        }

        internal Unpublished CaptureUnpublished() => WorldId != Guid.Empty &&
            (State == HostedSlotState.Open || State == HostedSlotState.Publishing)
                ? new Unpublished { World = WorldId, State = State, Source = SourceDigest, Published = PublishedDigest }
                : null;

        internal void RestoreUnpublished(Unpublished prior)
        {
            if (prior == null || !CreatedWorlds.Contains(prior.World) || prior.World == WorldId)
                throw new InvalidOperationException("Invalid prior hosted slot link.");
            WorldId = prior.World; State = prior.State; SourceDigest = prior.Source; PublishedDigest = prior.Published;
            _canRetryPublication = false;
        }

        // The solo game went on after the hosted one stopped. The same world continues over the present slot.
        // The result puts everything back when the start does not happen.
        internal Unpublished Rebase(string currentSlotDigest)
        {
            if (!IsDigest(currentSlotDigest)) throw new ArgumentException("Invalid source digest.", nameof(currentSlotDigest));
            var prior = CaptureUnpublished() ?? throw new InvalidOperationException("No unfinished hosted game belongs to this slot.");
            SourceDigest = currentSlotDigest;
            PublishedDigest = "";
            State = HostedSlotState.Open;
            _canRetryPublication = false;
            return prior;
        }

        internal void Rebase(Unpublished prior)
        {
            if (prior == null || prior.World != WorldId) throw new InvalidOperationException("Invalid prior hosted slot link.");
            State = prior.State; SourceDigest = prior.Source; PublishedDigest = prior.Published;
            _canRetryPublication = false;
        }

        private static bool IsDigest(string value) =>
            value != null && value.Length == 64 && value.All(Uri.IsHexDigit);

        private bool MatchesPublished(string digest) => State == HostedSlotState.Publishing &&
            IsDigest(digest) && string.Equals(PublishedDigest, digest, StringComparison.OrdinalIgnoreCase);

        internal HostedSlotDecision Decide(string currentSlotDigest)
        {
            if (State == HostedSlotState.Closed || State == HostedSlotState.Abandoned || MatchesPublished(currentSlotDigest))
                return HostedSlotDecision.None;
            return IsDigest(currentSlotDigest) && string.Equals(SourceDigest, currentSlotDigest, StringComparison.OrdinalIgnoreCase)
                ? HostedSlotDecision.OfferRestore : HostedSlotDecision.OfferRestoreDiverged;
        }

        internal bool CompleteIfPublished(string currentSlotDigest)
        {
            // A retry can prepare new bytes only after the caller has observed the exact unchanged
            // source (not a missing/diverged slot). Check the published digest first if they are equal.
            _canRetryPublication = false;
            if (!MatchesPublished(currentSlotDigest))
            {
                _canRetryPublication = State == HostedSlotState.Publishing && IsDigest(currentSlotDigest) &&
                    string.Equals(SourceDigest, currentSlotDigest, StringComparison.OrdinalIgnoreCase);
                return false;
            }
            MarkPublished();
            return true;
        }

        internal void Write(string configRoot)
        {
            Validate();
            string path = LinkPath(configRoot);
            var fields = new Dictionary<string, object>
            {
                ["format"] = Format, ["slot"] = _slot, ["profile"] = _profile, ["worldId"] = WorldId.ToString("D"),
                ["state"] = State.ToString(), ["sourceDigest"] = SourceDigest, ["publishedDigest"] = PublishedDigest,
                ["writtenBackWorldId"] = WrittenBackWorldId.ToString("D"),
                ["createdWorlds"] = CreatedWorlds.Select(id => id.ToString("D")).ToArray()
            };
            byte[] data = Utf8.GetBytes(SimpleJson.SerializeObject(fields));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (AtomicSaveFile.AcquireVanillaSlotWriter(path))
            {
                byte[] predecessor = Fingerprint(ReadLinkBytes(path));
                if (!SameFingerprint(_expectedPredecessor, predecessor))
                    throw new IOException("Hosted slot link changed since it was read; reload before writing.");
                AtomicSaveFile.Write(path, stream => stream.Write(data, 0, data.Length), preserveBackup: true);
                // Advance the expected predecessor only after confirming the published bytes.
                byte[] written = ReadLinkBytes(path);
                if (written == null || !data.SequenceEqual(written))
                    throw new IOException("Could not verify the published hosted slot link.");
                _expectedPredecessor = Fingerprint(written);
            }
        }

        private static byte[] ReadLinkBytes(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("A hosted slot link must be a regular file.");
                return File.ReadAllBytes(path);
            }
            catch (FileNotFoundException) { return null; }
        }

        private static byte[] Fingerprint(byte[] bytes)
        {
            if (bytes == null) return null;
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private static bool SameFingerprint(byte[] a, byte[] b) =>
            a == null ? b == null : b != null && a.SequenceEqual(b);

        internal static HostedSlotLink Read(string configRoot, int slot, int profile)
        {
            try
            {
                var result = new HostedSlotLink(slot, profile);
                string path = result.LinkPath(configRoot);
                if (!File.Exists(path)) return null;
                // Keep a cooperating writer from publishing a healthy successor between validation and quarantine.
                using (AtomicSaveFile.AcquireVanillaSlotWriter(path))
                {
                    if (!File.Exists(path)) return null;
                    try
                    {
                        byte[] bytes = ReadLinkBytes(path);
                        if (bytes == null) return null;
                        using (var input = new MemoryStream(bytes, writable: false))
                        using (var reader = new StreamReader(input, Utf8))
                            result.Decode(reader.ReadToEnd());
                        result._expectedPredecessor = Fingerprint(bytes);
                        return result;
                    }
                    catch (Exception e)
                    {
                        Warn("Cannot read " + Path.GetFileName(path) + ": " + e.Message);
                        string bad = path + ".bad";
                        if (File.Exists(bad) || Directory.Exists(bad)) bad = path + "." + Guid.NewGuid().ToString("N") + ".bad";
                        File.Move(path, bad);
                        return null;
                    }
                }
            }
            catch (Exception e)
            {
                Warn("Could not read or quarantine the hosted slot link: " + e.Message);
                return null;
            }
        }

        private static void Warn(string message) => Plugin.Logger?.LogWarning("[Hosted slot] " + message);

        private void Decode(string json)
        {
            // The schema has a single object and one flat GUID array. Reject nested foreign documents
            // before the general recursive parser; no legitimate string in this format contains these delimiters.
            if (json.Count(c => c == '{') != 1 || json.Count(c => c == '[') != 1)
                throw new InvalidDataException("Not a hosted slot link.");
            // Every accepted text field is a tag, enum, GUID or hex digest. None can contain a
            // colon. Count the nine required member separators before SimpleJson folds duplicate
            // keys (including case variants); a repeat cannot turn a foreign link into a local one.
            if (json.Count(c => c == ':') != 9) throw new InvalidDataException("Ambiguous hosted slot link fields.");
            var fields = SimpleJson.ParseObject(json);
            string Text(string key) => fields.TryGetValue(key, out var value) && value is string s ? s :
                throw new InvalidDataException("Missing or invalid " + key + ".");
            bool NumberIs(string key, int expected) => fields.TryGetValue(key, out var value) && value is long n && n == expected;
            if (Text("format") != Format || !NumberIs("slot", _slot) || !NumberIs("profile", _profile))
                throw new InvalidDataException("Foreign hosted slot link.");
            string state = Text("state");
            if (!Enum.TryParse(state, out State) || !Enum.IsDefined(typeof(HostedSlotState), State) || State.ToString() != state)
                throw new InvalidDataException("Unknown hosted slot state.");
            WorldId = Guid.ParseExact(Text("worldId"), "D");
            WrittenBackWorldId = Guid.ParseExact(Text("writtenBackWorldId"), "D");
            SourceDigest = Text("sourceDigest");
            PublishedDigest = Text("publishedDigest");
            if (!fields.TryGetValue("createdWorlds", out var history) || !(history is List<object> ids))
                throw new InvalidDataException("Invalid hosted world history.");
            CreatedWorlds = ids.Select(id => Guid.ParseExact(id as string ?? "", "D")).ToList();
            Validate();
        }

        private void Validate()
        {
            if (WorldId == Guid.Empty || !IsDigest(SourceDigest) || PublishedDigest == null ||
                (PublishedDigest.Length != 0 && !IsDigest(PublishedDigest)) ||
                !Enum.IsDefined(typeof(HostedSlotState), State) ||
                ((State == HostedSlotState.Publishing || State == HostedSlotState.Closed) && !IsDigest(PublishedDigest)) ||
                (State == HostedSlotState.Closed && WrittenBackWorldId != WorldId) ||
                CreatedWorlds == null || !CreatedWorlds.Contains(WorldId) || CreatedWorlds.Contains(Guid.Empty) ||
                (WrittenBackWorldId != Guid.Empty && !CreatedWorlds.Contains(WrittenBackWorldId)) ||
                CreatedWorlds.Distinct().Count() != CreatedWorlds.Count)
                throw new InvalidDataException("Inconsistent hosted slot link.");
        }
    }
}
