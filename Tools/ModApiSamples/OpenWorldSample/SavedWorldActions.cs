using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using Bridge = SailwindCoop.ModBridge.CoopModBridge;
using Key = SailwindCoop.ModBridge.CoopModBridge.StateKey;

namespace OpenWorldSample
{
    // Paid actions that survive a lost answer and a closed game. The request ID and the terms are saved before the
    // first message. While the outcome is unknown, the server is asked about that ID; when it has no receipt, the same
    // terms are offered again under the same ID. The server applies one ID at most once. Use one instance per session.
    internal sealed class SavedWorldActions
    {
        internal const ushort HouseOwner = 4, WorldMark = 6;
        private const float FirstPause = 5f, LongestPause = 60f;

        private sealed class Entry
        {
            internal Guid Id;
            internal string Terms;
            internal bool Waiting; // One question or offer is on its way.
            internal float Left, Pause = FirstPause; // Seconds to the next question. Each pause is twice as long.
        }

        private readonly string _mod;
        private readonly ushort _timerKey;
        private readonly double _timerHours;
        private readonly Func<byte[]> _readMark;
        private readonly Func<ushort, Guid> _currentVessel;
        private readonly Func<Guid, string> _load;
        private readonly Func<Guid, string, bool> _save;
        private readonly Action<Guid, byte, uint[], string> _finished;
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Entry _mark = new Entry { Id = Guid.NewGuid(), Terms = "mark|" + Guid.NewGuid().ToString("N") };
        private bool _markSettled;
        private Guid _world;

        /// <param name="readMark">Reads the global state WorldMark, or null while it is unknown.</param>
        /// <param name="load">Reads what was saved for a world and this player; null or empty when there is nothing.</param>
        /// <param name="save">Replaces it. False when it could not be written: the action is then not sent. Must not throw.</param>
        /// <param name="finished">The final outcome of an action, also of one started before the game was closed. The saved
        /// entry is removed only after this returns. If it throws, or the game closes first, it is called again with the
        /// same ID and result, so it must recognise an ID it has already handled.</param>
        internal SavedWorldActions(string mod, ushort timerKey, double timerHours, Func<byte[]> readMark,
            Func<Guid, string> load, Func<Guid, string, bool> save, Action<Guid, byte, uint[], string> finished,
            Func<ushort, Guid> currentVessel)
        {
            _mod = mod; _timerKey = timerKey; _timerHours = timerHours;
            _readMark = readMark; _load = load; _save = save; _finished = finished; _currentVessel = currentVessel;
        }

        internal bool Ready { get { return _world != Guid.Empty && Bridge.IsWorldOperationAvailable(_mod); } }
        internal int Unfinished { get { return _entries.Count; } }

        /// <summary>One charge and one owner. Revision zero means that nobody has owned the place yet.</summary>
        internal bool TryBuyPlace(string place, int currency, int price, Guid owner, out Guid request)
        {
            return TryStart(string.Join("|", "buy", Text(currency), Text(price), owner.ToString("N"),
                Convert.ToBase64String(Encoding.UTF8.GetBytes(place))), out request);
        }

        /// <summary>Takes one item and creates two. The position is local to the boat, or a world position ashore.</summary>
        internal bool TryExchange(uint item, int firstPrefab, int secondPrefab, ushort? boat, Vector3 pos, out Guid request)
        {
            // Local shore coordinates mean another place after the origin moves or the game restarts.
            request = Guid.Empty;
            Guid vessel = boat.HasValue ? _currentVessel(boat.Value) : Guid.Empty;
            if (boat.HasValue && vessel == Guid.Empty) return false;
            Vector3 stable = boat.HasValue ? pos : Bridge.ToRealPos(pos);
            return TryStart(string.Join("|", "swap", item.ToString(CultureInfo.InvariantCulture), Text(firstPrefab), Text(secondPrefab),
                boat.HasValue ? Text(boat.Value) : "shore", Text(stable.x), Text(stable.y), Text(stable.z), vessel.ToString("N")), out request);
        }

        /// <summary>Throws while the saved text cannot be read. Nothing is bought then and the text is left alone.</summary>
        internal void Tick(float seconds)
        {
            if (_world == Guid.Empty && !TryFindWorld())
            {
                if (!_markSettled) Tick(_mark, seconds);
                return;
            }
            foreach (Entry entry in _entries.ToArray()) Tick(entry, seconds);
        }

        private void Tick(Entry entry, float seconds)
        {
            if (entry.Waiting || (entry.Left -= seconds) > 0f) return;
            float pause = entry.Pause;
            entry.Left = pause;
            entry.Pause = Math.Min(pause * 2f, LongestPause);
            entry.Waiting = Bridge.QueryWorldOperation(_mod, entry.Id, (s, created, error) => Answered(entry, true, s, created, error));
            if (!entry.Waiting) { entry.Left = FirstPause; entry.Pause = pause; } // Nothing was asked yet, for example while joining.
        }

        // A saved purchase must never be completed in another world. The world carries a random mark for this, written
        // once by whoever comes first, in the same way as a paid action; no world leader is needed.
        private bool TryFindWorld()
        {
            byte[] mark = _readMark();
            if (mark == null || mark.Length != 16) return false;
            var world = new Guid(mark);
            string text = _load(world) ?? "";
            if (text.Length > 0 && text[text.Length - 1] != '\n') throw new FormatException("The saved actions are cut off.");
            var saved = new List<Entry>();
            foreach (string line in text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int cut = line.IndexOf('|');
                if (cut < 0) throw new FormatException("A saved action is damaged.");
                var entry = new Entry { Id = Guid.ParseExact(line.Substring(0, cut), "N"), Terms = line.Substring(cut + 1) };
                Describe(entry.Terms);
                saved.Add(entry);
            }
            _entries.AddRange(saved);
            _world = world;
            return true;
        }

        // False: nothing was sent and nothing will be. True: the outcome comes later, also when the first message failed.
        private bool TryStart(string terms, out Guid request)
        {
            request = Guid.Empty;
            if (!Ready) return false;
            var entry = new Entry { Id = Guid.NewGuid(), Terms = terms };
            Bridge.WorldOperation operation = Describe(terms);
            _entries.Add(entry);
            if (!Save()) { _entries.Remove(entry); return false; } // First the note, then the message.
            entry.Waiting = CanOfferSavedTerms(entry.Terms, _currentVessel) && Bridge.SubmitWorldOperation(_mod, entry.Id, operation, (s, created, error) => Answered(entry, false, s, created, error));
            if (!entry.Waiting)
            {
                _entries.Remove(entry);
                if (Save()) return false;
                _entries.Add(entry); // The note cannot be taken back, so a later game could still act on it.
            }
            request = entry.Id;
            return true;
        }

        private void Answered(Entry entry, bool asked, byte status, uint[] created, string error)
        {
            entry.Waiting = false;
            if (status == Bridge.ReceiptApplied || status == Bridge.ReceiptDuplicateCached ||
                status == Bridge.ReceiptRejected || status == Bridge.ReceiptConflict)
            {
                // Applied, or somebody else was first: the mark arrives as state. A refused mark is not tried again.
                if (entry == _mark) { _markSettled = true; return; }
                _finished(entry.Id, status, created, error); // First use the result, then forget it.
                _entries.Remove(entry);
                Save(); // If this fails, the next game brings the same result once more.
                return;
            }
            // An offer without an answer, or one whose ID already has a receipt: ask at a later tick. A question
            // without a receipt: offer the same action again. It is refused when this ID was applied in the meantime.
            if (asked && status == Bridge.ReceiptUnknownOrArchived && CanOfferSavedTerms(entry.Terms, _currentVessel))
                entry.Waiting = Bridge.RetryWorldOperation(_mod, entry.Id, Describe(entry.Terms),
                    (s, items, why) => Answered(entry, false, s, items, why));
        }

        // Queries are safe even if a target vanished. Only unknown outcomes may be offered again, and only if
        // the local vessel map confirms the original hull at the original wire slot. Older notes have no proof of boat identity.
        internal static bool CanOfferSavedTerms(string terms, Func<ushort, Guid> currentVessel)
        {
            string[] p = terms.Split('|');
            if (p[0] != "swap") return true;
            if (p.Length < 8) return false;
            if (p[4] == "shore") return true;
            Guid target;
            ushort slot;
            return p.Length == 9 && ushort.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out slot) &&
                Guid.TryParseExact(p[8], "N", out target) && target != Guid.Empty && currentVessel(slot) == target;
        }

        private bool Save()
        {
            var text = new StringBuilder();
            foreach (Entry entry in _entries) text.Append(entry.Id.ToString("N")).Append('|').Append(entry.Terms).Append('\n');
            return _save(_world, text.ToString());
        }

        private Bridge.WorldOperation Describe(string terms)
        {
            string[] p = terms.Split('|');
            if (p[0] == "mark" && p.Length == 2)
                return new Bridge.WorldOperation().PutState(Key.Global(), WorldMark, Guid.ParseExact(p[1], "N").ToByteArray(), 0u);
            if (p[0] == "buy" && p.Length == 5)
                return new Bridge.WorldOperation().Charge(Int(p[1]), Int(p[2])).PutBoundState(
                    Key.Scene(Encoding.UTF8.GetString(Convert.FromBase64String(p[4]))), HouseOwner, Guid.ParseExact(p[3], "N").ToByteArray(), 0u);
            if (p[0] != "swap" || (p.Length != 8 && p.Length != 9)) throw new FormatException("A saved action is damaged.");
            var operation = new Bridge.WorldOperation().Consume(uint.Parse(p[1], NumberStyles.None, CultureInfo.InvariantCulture));
            var pos = new Vector3(Float(p[5]), Float(p[6]), Float(p[7]));
            for (int i = 0; i < 2; i++)
            {
                var place = new Vector3(pos.x + 0.25f * i, pos.y, pos.z);
                var upright = new Quaternion(0f, 0f, 0f, 1f);
                int made = p[4] == "shore" ? operation.CreateOnShore(Int(p[2 + i]), Bridge.ToLocalPos(place), upright)
                    : operation.CreateOnBoat(Int(p[2 + i]), (ushort)Int(p[4]), place, upright);
                operation.CreatedItemBoundState(made, _timerKey, BitConverter.GetBytes(_timerHours));
            }
            return operation;
        }

        private static string Text(int value) { return value.ToString(CultureInfo.InvariantCulture); }
        private static string Text(float value) { return value.ToString("R", CultureInfo.InvariantCulture); }
        private static int Int(string value) { return int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture); }
        private static float Float(string value) { return float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture); }
    }
}
