using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

internal static partial class Program
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LinkOwnerDisplayFixture(string alias, string primary, IntPtr attributes);

    // Same exact profile operation used by the internal stock New command.
    // These are exclusive test slot locks and fixture-only files, not a Unity profile.
    private static void VerifyExplicitNewEmbeddedOwnerProfile()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, true);
            object Invoke(Type target, object receiver, string name, params object[] args) =>
                target.GetMethod(name, all).Invoke(receiver, args);
            var slots = Runtime("LocalInstanceSlot");
            var profileType = Runtime("EmbeddedOwnerProfile");
            var identity = assembly.GetType("SailwindCoop.WorldServer.IdentityCrypto", true);
            var slot = slots.GetField("_processLease", all);
            var prior = slot.GetValue(null);
            string root = Path.Combine(Path.GetTempPath(), "sw-m3-explicit-new-" + Guid.NewGuid().ToString("N"));
            string config = Path.Combine(root, "bepin-config"), profiles = Path.Combine(config, "SailwindCoop");
            string saves = Path.Combine(root, "unity-profile"), locks = Path.Combine(root, "slot-locks");
            string key = Path.Combine(profiles, "coop_identity.2.key"), backup = key + ".bak";
            string stale = Path.Combine(saves, "coop_profile.2.dat");
            string display = Path.Combine(profiles, "player-identity.2.txt");
            string alias = Path.Combine(profiles, "display-alias.txt");
            string marker = Path.Combine(locks, "slot-2.lock.reset.pending");
            string racingKey = Path.Combine(profiles, "race.key");
            string worlds = Path.Combine(profiles, "embedded-worlds");
            byte[] generated = null;
            byte[] known = { 12, 3, 5 };
            IDisposable held = null;
            bool Initialize(out object value, bool mayCreate = true)
            {
                object[] args = { config, saves, mayCreate, null, false, null };
                bool ok = (bool)Invoke(profileType, null, "TryInitializeForExplicitNew", args);
                value = args[3];
                return ok;
            }
            bool ReadOnly() => (bool)Invoke(profileType, null, "TryRead", config, null);
            Guid Player(object value) => (Guid)profileType.GetProperty("PlayerId", all).GetValue(value);
            string PublicKey(object value) => (string)profileType.GetProperty("PublicKey", all).GetValue(value);

            Directory.CreateDirectory(config);
            Directory.CreateDirectory(saves);
            try
            {
                slot.SetValue(null, null);
                Assert(!Initialize(out _) && !Directory.Exists(profiles), "New must not allocate an unheld slot");
                object[] request = { locks, 2, null, "" };
                Assert((bool)Invoke(slots, null, "TryAcquireSpecificInDirectory", request), "an exact fixture slot is held");
                held = (IDisposable)request[2];
                slot.SetValue(null, held);
                Assert(!ReadOnly() && !Directory.Exists(profiles), "the read-only selector cannot seed a cold profile");
                Assert(!Initialize(out _, mayCreate: false) && !Directory.Exists(profiles),
                    "a session that has cached an actor may only reuse a proven existing profile");

                File.WriteAllBytes(stale, known);
                Assert(!Initialize(out _) && !Directory.Exists(profiles) && File.ReadAllBytes(stale).SequenceEqual(known),
                    "a slot with existing character data but no key is not empty");
                File.Delete(stale);

                File.WriteAllBytes(marker, known);
                Assert(!Initialize(out _) && !Directory.Exists(profiles), "a pending reset blocks explicit New");
                File.Delete(marker);

                Directory.CreateDirectory(profiles);
                File.WriteAllBytes(key, known);
                Assert(!Initialize(out _) && File.ReadAllBytes(key).SequenceEqual(known) && !File.Exists(backup),
                    "New must not recover or replace a damaged primary");
                File.Delete(key);
                File.WriteAllBytes(backup, known);
                Assert(!Initialize(out _) && File.ReadAllBytes(backup).SequenceEqual(known) && !File.Exists(key),
                    "even a damaged backup refuses a new identity");
                File.Delete(backup);

                var token = (IDisposable)Invoke(slots, null, "TryBeginOwnerKeyInitialization", held);
                Assert(token != null, "the current exact lease can reserve a key commit");
                try
                {
                    Assert(!(bool)Invoke(slots, null, "TrySwitchSlot", 4, "") &&
                        !(bool)Invoke(slots, null, "TryCycleSlot", 1, 0, "") &&
                        !(bool)Invoke(slots, null, "TrySwitchToFreshSlot", profiles, saves, 0, false, "") &&
                        !(bool)Invoke(slots, null, "TryResetActiveSlotCharacterFiles", profiles, saves, 0, "") &&
                        !Initialize(out _) && !File.Exists(key), "slot reset, switching and another New cannot overtake the held commit");
                }
                finally { token.Dispose(); }

                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    var classic = assembly.GetType("SailwindCoop.Sync.CoopIdentity", true);
                    Guid generatedDisplay = (Guid)Invoke(classic, null, "Load", profiles);
                    Assert(generatedDisplay != Guid.Empty && File.Exists(display) && !File.Exists(key),
                        "the very same Awake helper writes the display sidecar without a WorldServer actor");
                    byte[] displayBytes = File.ReadAllBytes(display);

                    File.WriteAllText(display, "not a generated identity");
                    Assert(!Initialize(out _) && !File.Exists(key), "an incompatible display file is not an empty slot");
                    File.WriteAllBytes(display, displayBytes);
                    File.WriteAllBytes(display + ".bak", displayBytes);
                    Assert(!Initialize(out _) && !File.Exists(key), "a display backup is still recovery evidence");
                    File.Delete(display + ".bak");
                    File.WriteAllBytes(display + ".interrupted.tmp", displayBytes);
                    Assert(!Initialize(out _) && !File.Exists(key), "a staged display write is still recovery evidence");
                    File.Delete(display + ".interrupted.tmp");
                    Directory.CreateDirectory(display + ".interrupted.tmp");
                    Assert(!Initialize(out _) && !File.Exists(key),
                        "a directory in the temporary identity family is malformed, not an empty slot");
                    Directory.Delete(display + ".interrupted.tmp");
                    File.WriteAllBytes(stale, known);
                    Assert(!Initialize(out _) && !File.Exists(key), "a valid display does not mask an actual character save");
                    File.Delete(stale);
                    Assert(LinkOwnerDisplayFixture(alias, display, IntPtr.Zero), "fixture filesystem can make a hard link");
                    Assert(!Initialize(out _) && !File.Exists(key), "a hard-linked display file is not an ordinary local primary");
                    File.Delete(alias);

                    Assert(Initialize(out var withDisplay) && withDisplay != null && File.Exists(key) &&
                        !File.Exists(backup) && File.ReadAllBytes(display).SequenceEqual(displayBytes) &&
                        (Guid)Invoke(classic, null, "Load", profiles) == generatedDisplay,
                        "explicit New creates a WorldServer actor despite Awake's lone display GUID, without replacing that GUID");
                }
                Assert(Initialize(out var created) && created != null && File.Exists(key) && !File.Exists(backup),
                    "explicit New opens the primary in the selected slot");
                generated = File.ReadAllBytes(key);
                Assert(ReadOnly() && Initialize(out var reopened, mayCreate: false) && Player(created) != Guid.Empty &&
                    Player(created) == Player(reopened) && PublicKey(created) == PublicKey(reopened) &&
                    File.ReadAllBytes(key).SequenceEqual(generated) && !File.Exists(backup) && !Directory.Exists(worlds),
                    "the ordinary reader opens the same identity, and repeat New cannot rewrite it or open a world");
                File.WriteAllBytes(marker, known);
                Assert(!Initialize(out _, mayCreate: false) && !Initialize(out _) &&
                    File.ReadAllBytes(key).SequenceEqual(generated),
                    "an interrupted reset fences explicit New even if the old key is still readable");
                File.Delete(marker);

                int polls = 0;
                Func<bool> raced = () =>
                {
                    if (++polls == 2) File.WriteAllBytes(racingKey + ".bak", known);
                    return true;
                };
                bool refused = false;
                try { Invoke(identity, null, "TryCreateMissingOwnerKeyFile", racingKey, raced); }
                catch (TargetInvocationException e) when (e.InnerException is IOException) { refused = true; }
                Assert(refused && polls == 2 && !File.Exists(racingKey) && File.ReadAllBytes(racingKey + ".bak").SequenceEqual(known) &&
                    !Directory.EnumerateFiles(profiles, "*.tmp").Any(), "a late backup wins the checkpoint and staging is unwound");
            }
            finally
            {
                if (generated != null) Array.Clear(generated, 0, generated.Length);
                slot.SetValue(null, prior);
                held?.Dispose();
                foreach (string file in new[] { marker, stale, key, backup, display, alias, display + ".bak",
                    display + ".interrupted.tmp", racingKey, racingKey + ".bak", Path.Combine(locks, "slot-2.lock") })
                    if (File.Exists(file)) File.Delete(file);
                foreach (string dir in new[] { display + ".interrupted.tmp", locks, saves, profiles, config, root })
                    if (Directory.Exists(dir)) Directory.Delete(dir);
            }
        });
    }
}
