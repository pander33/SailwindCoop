using System;
using System.IO;
using System.Text;

namespace OpenWorldSample
{
    // One small text file for each world and player, always replaced as a whole. A save that fails or is interrupted
    // leaves the previous text readable. Load may throw; Save never does.
    internal sealed class SavedActionsFile
    {
        private readonly string _folder, _mod, _player;
        private readonly Action<string> _warn;

        internal SavedActionsFile(string folder, string mod, Guid player, Action<string> warn)
        {
            _folder = folder; _mod = mod; _player = player.ToString("N"); _warn = warn;
        }

        internal string PathFor(Guid world)
        {
            return Path.Combine(_folder, _mod + "." + world.ToString("N") + "." + _player + ".txt");
        }

        internal string Load(Guid world)
        {
            string path = PathFor(world);
            if (!File.Exists(path)) path += ".bak"; // Windows can stop between the two renames of a replace.
            if (!File.Exists(path)) return null; // Never .tmp: that text was not saved.
            string text = File.ReadAllText(path);
            if (text.Length == 0) throw new FormatException("The saved actions are empty."); // Save removes the file instead.
            return text;
        }

        internal bool Save(Guid world, string text)
        {
            try
            {
                string path = PathFor(world), next = path + ".tmp", previous = path + ".bak";
                if (text.Length == 0)
                {
                    File.Delete(previous); // First, or Load would find it.
                    File.Delete(path);
                    return true;
                }
                using (var file = new FileStream(next, FileMode.Create, FileAccess.Write))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(next, path, previous); else File.Move(next, path);
                return true;
            }
            catch (Exception e) // Whatever the reason: not saved means not sent.
            {
                _warn("Cannot save the paid actions: " + e.Message);
                return false;
            }
        }
    }
}
