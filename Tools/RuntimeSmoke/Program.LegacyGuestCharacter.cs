using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;

internal static partial class Program
{
    private static void RunLegacyGuestCharacterTests(string root)
    {
        void Case(string name, Action<LegacyProfileFixture> check) =>
            Test("HostThisGame T21: " + name, () => WithRuntimeAssembly(a => check(new LegacyProfileFixture(a, root))));

        Case("missing profile gives Missing status and leaves spawn choice unchanged", f =>
        {
            string dir = f.MakeDir("missing");
            var res = f.Read(dir);
            Assert(f.Status(res) == "Missing" && f.Get(res, "Payload") == null, "missing profile reports Missing");
        });

        Case("0.14.5 profile extracts exact money, debt, rep, needs, tobacco, belt and keeps files byte-identical", f =>
        {
            string dir = f.MakeDir("readable");
            var sc = f.Make0145Profile(
                currencies: new[] { 1400, -250, 90, 0 },
                currentCurrency: 1,
                reputation: new[] { 600, -15, 220, 40 },
                beltSpecs: new[] { new LegacyProfileFixture.BeltSpec(0, 80, 0.75f, 1f, 2), new LegacyProfileFixture.BeltSpec(4, 98765, 1f, 3f, 0) });
            string primary = Path.Combine(dir, "coop_profile.dat");
            byte[] beforePrimary = f.WriteBinaryProfile(primary, sc);
            string bak = primary + ".bak";
            byte[] beforeBak = f.WriteBinaryProfile(bak, sc);

            var res = f.Read(dir, resolveName: p => p == 98765 ? "Old Mod Lantern" : null);
            Assert(f.Status(res) == "Readable" && !(bool)f.Get(res, "UsedBackup"), "readable from primary");
            Assert((int)f.Get(res, "TotalBeltItemCount") == 2 && (int)f.Get(res, "KnownBeltItemCount") == 1,
                "counts known vs total belt items");
            var unknown = (Array)f.Get(res, "UnknownBeltItems");
            Assert(unknown.Length == 1 && (string)f.Get(unknown.GetValue(0), "DisplayName") == "Old Mod Lantern",
                "unknown prefab reports name before confirming");

            var payload = f.Get(res, "Payload");
            Assert(((int[])f.Get(payload, "Currencies")).SequenceEqual(new[] { 1400, -250, 90, 0 }), "currencies with debt");
            Assert((byte)f.Get(payload, "CurrentCurrency") == 1, "current currency");
            Assert(((int[])f.Get(payload, "Reputation")).SequenceEqual(new[] { 600, -15, 220, 40 }), "reputation");
            Assert((float)f.Get(payload, "Food") == 77.5f && (float)f.Get(payload, "TobaccoBlack") == 0.3f, "needs & tobacco");
            Assert(((byte[])f.Get(payload, "ProfileDigest")).Length == 32, "SHA-256 profile digest");

            var belt = (Array)f.Get(payload, "BeltItems");
            Assert(belt.Length == 1 && (byte)f.Get(belt.GetValue(0), "Slot") == 0 &&
                (int)f.Get(belt.GetValue(0), "PrefabIndex") == 80 &&
                (float)f.Get(belt.GetValue(0), "Health") == 0.75f &&
                (int)f.Get(belt.GetValue(0), "DaysInStorage") == 2, "known belt item preserved with exact slot/values");

            // Exact prompt text and answers per rule 2.
            Assert(f.PromptQuestion() == "Bring your character from the earlier co-op version?", "exact question text");
            Assert(f.AnswerBringIt() == "Bring it" && f.AnswerStartNew() == "Start new", "exact answer labels");
            string money = f.FormatMoney((int[])f.Get(payload, "Currencies"));
            Assert(money.Contains("1400") && money.Contains("-250"), "money summary shows amounts and debt: " + money);

            // Profile and .bak must be byte-identical afterwards.
            Assert(File.ReadAllBytes(primary).SequenceEqual(beforePrimary) && File.ReadAllBytes(bak).SequenceEqual(beforeBak),
                "profile and .bak are byte-identical after read");
        });

        Case("unknown prefab falls back to number when no local name is available", f =>
        {
            string dir = f.MakeDir("unknown-num");
            var sc = f.Make0145Profile(currencies: new[] { 10, 0, 0, 0 }, currentCurrency: 0, reputation: new[] { 0, 0, 0, 0 },
                beltSpecs: new[] { new LegacyProfileFixture.BeltSpec(1, 77777, 1f, 1f, 0) });
            f.WriteBinaryProfile(Path.Combine(dir, "coop_profile.dat"), sc);
            var res = f.Read(dir, resolveName: null);
            var unknown = (Array)f.Get(res, "UnknownBeltItems");
            Assert(unknown.Length == 1 && ((string)f.Get(unknown.GetValue(0), "DisplayName")).Contains("77777"),
                "unknown prefab without local name reports its number");
        });

        Case("damaged primary falls back to .bak and leaves both files byte-identical", f =>
        {
            string dir = f.MakeDir("damaged-primary");
            var sc = f.Make0145Profile(currencies: new[] { 555, 0, 0, 0 }, currentCurrency: 0, reputation: new[] { 12, 0, 0, 0 },
                beltSpecs: Array.Empty<LegacyProfileFixture.BeltSpec>());
            string primary = Path.Combine(dir, "coop_profile.dat");
            string bak = primary + ".bak";
            byte[] corrupt = new byte[] { 1, 2, 3, 4, 5, 6, 7 };
            File.WriteAllBytes(primary, corrupt);
            byte[] goodBak = f.WriteBinaryProfile(bak, sc);

            var res = f.Read(dir);
            Assert(f.Status(res) == "Readable" && (bool)f.Get(res, "UsedBackup"), "falls back to .bak");
            var payload = f.Get(res, "Payload");
            Assert(((int[])f.Get(payload, "Currencies")).SequenceEqual(new[] { 555, 0, 0, 0 }) &&
                ((Array)f.Get(payload, "BeltItems")).Length == 0, "empty belt and money recovered from .bak");
            Assert(File.ReadAllBytes(primary).SequenceEqual(corrupt) && File.ReadAllBytes(bak).SequenceEqual(goodBak),
                "damaged primary and .bak are untouched and byte-identical");
        });

        Case("damaged primary and damaged .bak return exact unreadable message without modifying files", f =>
        {
            string dir = f.MakeDir("damaged-both");
            string primary = Path.Combine(dir, "coop_profile.dat");
            string bak = primary + ".bak";
            byte[] corrupt1 = Encoding.ASCII.GetBytes("corrupt-primary");
            byte[] corrupt2 = Encoding.ASCII.GetBytes("corrupt-backup");
            File.WriteAllBytes(primary, corrupt1);
            File.WriteAllBytes(bak, corrupt2);

            var res = f.Read(dir);
            Assert(f.Status(res) == "Unreadable", "both damaged reports Unreadable");
            string err = (string)f.Get(res, "Error");
            string msg = f.FormatUnreadable(err);
            Assert(!string.IsNullOrWhiteSpace(err) &&
                msg.StartsWith("Your earlier co-op character could not be read: ", StringComparison.Ordinal) &&
                msg.EndsWith(".", StringComparison.Ordinal), "exact unreadable message format: " + msg);
            Assert(File.ReadAllBytes(primary).SequenceEqual(corrupt1) && File.ReadAllBytes(bak).SequenceEqual(corrupt2),
                "both corrupt files remain byte-identical");
        });

        Case("Rule 4 applies journals, receipts, day logs, known prices and quests with T06 rules without active missions", f =>
        {
            var overlay = new OverlayFixture(f.Asm);
            var legacy = overlay.Save();
            overlay.Fill(legacy, 9);
            overlay.Set(legacy, "playerGold", 9999);
            overlay.Set(legacy, "playerCurrency", new[] { 9999, 0, 0, 0 });
            var legacyActiveMissions = overlay.Rows("SaveMissionData",
                FormatterServices.GetUninitializedObject(Assembly.Load("Assembly-CSharp").GetType("SaveMissionData", true)), 1);
            overlay.Set(legacy, "savedMissions", legacyActiveMissions);

            var hosted = overlay.Save();
            overlay.Set(hosted, "playerGold", 0);
            overlay.Set(hosted, "playerCurrency", new[] { 42, 0, 0, 0 });
            var hostActiveMissions = overlay.Rows("SaveMissionData", null, 0);
            overlay.Set(hosted, "savedMissions", hostActiveMissions);

            f.ApplyPersonalFields(hosted, legacy, nativeQuestLength: 5);
            overlay.Check(hosted, 9, 9);
            Assert(((int[])overlay.Get(hosted, "quests")).Length == 5, "quests respect native length");
            Assert(((int[])overlay.Get(hosted, "playerCurrency"))[0] == 42 && overlay.Num(hosted, "playerGold") == 0,
                "Rule 4 local overlay never touches wallet/gold");
            Assert(ReferenceEquals(overlay.Get(hosted, "savedMissions"), hostActiveMissions),
                "active missions from 0.14.x are NOT carried");

            // One-shot bootstrap binding: consumed once, cleared on ClearLegacyGuestPersonalSource/Reset, wrong world/epoch ignored.
            var synthType = f.Asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            var synth = Activator.CreateInstance(synthType);
            var bind = synthType.GetMethod("BindLegacyGuestPersonalSource", LegacyProfileFixture.All);
            var take = synthType.GetMethod("TakeLegacyGuestPersonalSource", LegacyProfileFixture.All);
            var clear = synthType.GetMethod("ClearLegacyGuestPersonalSource", LegacyProfileFixture.All);
            Assert(bind != null && take != null && clear != null, "legacy guest personal source binding exists");
            bind.Invoke(synth, new object[] { legacy, "w1", 7UL, 5 });
            Assert(take.Invoke(synth, new object[] { "other", 7UL }) == null && take.Invoke(synth, new object[] { "w1", 7UL }) == null,
                "wrong world consumes and refuses");
            bind.Invoke(synth, new object[] { legacy, "w1", 7UL, 5 });
            var consumed = take.Invoke(synth, new object[] { "w1", 7UL });
            Assert(consumed != null && take.Invoke(synth, new object[] { "w1", 7UL }) == null, "exact match consumes once");
            bind.Invoke(synth, new object[] { legacy, "w1", 7UL, 5 });
            clear.Invoke(synth, null);
            Assert(take.Invoke(synth, new object[] { "w1", 7UL }) == null, "clear forgets legacy guest personal source");
        });

        Case("session refuses silent spawn before explicit decision and both menus wire the prompt", f =>
        {
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            bool CallsDirect(Mono.Cecil.TypeDefinition t, string method, string target) =>
                t.Methods.Any(m => m.Name == method && m.HasBody &&
                    m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == target));
            bool CallsInTypeOrClosures(Mono.Cecil.TypeDefinition t, string target) =>
                t.Methods.Concat(t.NestedTypes.SelectMany(n => n.Methods)).Any(m => m.HasBody &&
                    m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == target));
            var f8 = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopMenuUI");
            var menu3d = plugin.MainModule.GetType("SailwindCoop.Runtime.GameMenuUI");
            var session = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var boot = plugin.MainModule.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer");
            Assert(CallsDirect(f8, "DrawSessionConnecting", "get_NeedsLegacyProfileDecision") &&
                CallsDirect(f8, "DrawSessionConnecting", "ChooseBringLegacyCharacter") &&
                CallsDirect(f8, "DrawSessionConnecting", "ChooseStartNewCharacter") &&
                CallsDirect(f8, "DrawSessionConnecting", "FormatUnreadableMessage"), "F8 menu wires Bring it / Start new / Unreadable prompt");
            Assert(CallsDirect(menu3d, "BuildSpawnSelection", "get_NeedsLegacyProfileDecision") &&
                CallsDirect(menu3d, "BuildSpawnSelection", "FormatUnreadableMessage") &&
                CallsInTypeOrClosures(menu3d, "ChooseBringLegacyCharacter") &&
                CallsInTypeOrClosures(menu3d, "ChooseStartNewCharacter"), "3D menu wires Bring it / Start new / Unreadable prompt");
            Assert(CallsDirect(session, "SelectSpawnOption", "get_NeedsLegacyProfileDecision") &&
                CallsDirect(session, "SelectSpawnOption", "BindLegacyGuestPersonalSource") &&
                CallsDirect(boot, "Reset", "ClearLegacyGuestPersonalSource") &&
                CallsDirect(boot, "OnJoinBootstrapEnd", "TakeLegacyGuestPersonalSource"), "session and bootstrap wire legacy guest import");
        });

        Case("3D menu legacy prompt layout fits 4 currencies, belt count, up to 5 unknown prefabs and long Rule 8 error without truncation", f =>
        {
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var menu3d = plugin.MainModule.GetType("SailwindCoop.Runtime.GameMenuUI");
            bool UsesField(string method, string field) =>
                menu3d.Methods.Single(m => m.Name == method).Body.Instructions.Any(i =>
                    i.Operand is Mono.Cecil.FieldReference member && member.Name == field);
            var layoutField = menu3d.Fields.FirstOrDefault(fld => fld.Name == "_legacyPromptLayout");
            Assert(layoutField != null, "GameMenuUI defines _legacyPromptLayout for the compact top-anchored prompt layout");
            Assert(UsesField("BuildSpawnSelection", "_legacyPromptLayout") &&
                UsesField("BeginPage", "_legacyPromptLayout") &&
                UsesField("Show", "_legacyPromptLayout"),
                "BuildSpawnSelection enables _legacyPromptLayout, BeginPage resets it, and Show applies it");

            object Constant(string name)
            {
                var fld = menu3d.Fields.FirstOrDefault(x => x.Name == name);
                Assert(fld != null, "GameMenuUI constant " + name + " exists");
                return fld.Constant;
            }
            int bodyLines = (int)Constant("LegacyPromptBodyLines");
            int bodyWidth = (int)Constant("LegacyPromptBodyWidth");
            float bodyY = (float)Constant("LegacyPromptBodyY");
            float bodyScale = (float)Constant("LegacyPromptBodyScale");
            float normalBodyY = (float)Constant("BodyY");
            float normalBodyScale = (float)Constant("BodyScale");
            int normalBodyWidth = (int)Constant("BodyWidth");
            Assert(bodyLines >= 7 && bodyLines <= 8, "LegacyPromptBodyLines is 7-8");
            Assert(bodyY >= normalBodyY && bodyScale >= 0.0110f && bodyScale <= 0.0115f && bodyScale < normalBodyScale,
                "legacy prompt layout uses compact top-anchored position and scale");
            Assert(bodyWidth * bodyScale <= normalBodyWidth * normalBodyScale + 0.001f,
                "legacy prompt width stays within the scroll's physical horizontal bounds");

            var menuType = f.Asm.GetType("SailwindCoop.Runtime.GameMenuUI", true);
            var wrap = menuType.GetMethod("Wrap", LegacyProfileFixture.All);
            Assert(wrap != null, "GameMenuUI.Wrap exists");
            string WrapLegacy(string text) => (string)wrap.Invoke(null, new object[] { text, bodyWidth, bodyLines });

            // Profile with 4 non-zero currencies (including debt), backup note, and 5 unknown prefabs.
            string dir = f.MakeDir("menu-wrap-4cur-5unk");
            var sc = f.Make0145Profile(
                currencies: new[] { 123456, -25000, 98765, 4321 },
                currentCurrency: 2,
                reputation: new[] { 100, 200, 300, 400 },
                beltSpecs: new[]
                {
                    new LegacyProfileFixture.BeltSpec(0, 90001, 1f, 1f, 0),
                    new LegacyProfileFixture.BeltSpec(1, 90002, 1f, 1f, 0),
                    new LegacyProfileFixture.BeltSpec(2, 90003, 1f, 1f, 0),
                    new LegacyProfileFixture.BeltSpec(3, 90004, 1f, 1f, 0),
                    new LegacyProfileFixture.BeltSpec(4, 90005, 1f, 1f, 0),
                });
            string primary = Path.Combine(dir, "coop_profile.dat");
            File.WriteAllBytes(primary, Encoding.ASCII.GetBytes("bad-primary"));
            f.WriteBinaryProfile(primary + ".bak", sc);
            var res = f.Read(dir, resolveName: p => p == 90001 ? "Old Mod Lantern" : null);
            var payload = f.Get(res, "Payload");

            string body = f.PromptQuestion() + "\n" +
                "Money: " + f.FormatMoney((int[])f.Get(payload, "Currencies")) + "\n" +
                "Belt items: " + f.FormatBelt(res) + ((bool)f.Get(res, "UsedBackup") ? " (from backup)" : "") + "\n" +
                f.FormatUnknownWarning(res);
            string wrapped = WrapLegacy(body);
            string flat = wrapped.Replace('\n', ' ');
            Assert(!wrapped.EndsWith("...", StringComparison.Ordinal), "readable legacy prompt is not truncated: " + wrapped);
            Assert(flat.Contains(f.PromptQuestion()), "question preserved");
            Assert(flat.Contains("123456") && flat.Contains("-25000") && flat.Contains("98765") && flat.Contains("4321"),
                "all 4 currencies preserved");
            Assert(flat.Contains("Belt items: 0 of 5 (from backup)"), "belt count preserved");
            Assert(flat.Contains("Skipped (unknown in this world, kept in file):") &&
                flat.Contains("Old Mod Lantern") && flat.Contains("Prefab #90002") &&
                flat.Contains("Prefab #90003") && flat.Contains("Prefab #90004") && flat.Contains("Prefab #90005"),
                "all 5 unknown prefabs preserved: " + wrapped);

            // Rule 8 long error message (160-char sanitized reason).
            string longReason = "deserialization failed because stream header magic bytes did not match expected SaveContainer binary layout at byte offset 0x00001234 inside coop_profile.dat.bak";
            string errBody = f.FormatUnreadable(longReason);
            string wrappedErr = WrapLegacy(errBody);
            string flatErr = wrappedErr.Replace('\n', ' ');
            Assert(!wrappedErr.EndsWith("...", StringComparison.Ordinal), "Rule 8 error is not truncated: " + wrappedErr);
            Assert(flatErr == errBody, "full Rule 8 error preserved verbatim: " + wrappedErr);
        });
    }

    private sealed class LegacyProfileFixture
    {
        internal readonly Assembly Asm;
        private readonly Assembly _game;
        private readonly string _root;
        private readonly Type _legacy;
        internal const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        internal LegacyProfileFixture(Assembly asm, string root)
        {
            Asm = asm;
            _game = Assembly.Load("Assembly-CSharp");
            _root = root;
            _legacy = asm.GetType("SailwindCoop.Sync.LegacyGuestCharacter", true);
        }

        internal string MakeDir(string name)
        {
            string d = Path.Combine(_root, "t21-" + name + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(d);
            return d;
        }

        internal object Get(object obj, string member)
        {
            var t = obj.GetType();
            var f = t.GetField(member, All);
            if (f != null) return f.GetValue(obj);
            var p = t.GetProperty(member, All);
            return p.GetValue(obj);
        }

        internal string Status(object res) => Get(res, "Status").ToString();

        internal object Read(string dir, Func<int, bool> isKnown = null, Func<int, string> resolveName = null)
        {
            var m = _legacy.GetMethod("ReadFromDirectory", All);
            Assert(m != null, "LegacyGuestCharacter.ReadFromDirectory missing");
            return m.Invoke(null, new object[] { dir, 0, isKnown, resolveName });
        }

        internal string PromptQuestion() => (string)_legacy.GetField("PromptQuestion", All).GetValue(null);
        internal string AnswerBringIt() => (string)_legacy.GetField("AnswerBringIt", All).GetValue(null);
        internal string AnswerStartNew() => (string)_legacy.GetField("AnswerStartNew", All).GetValue(null);
        internal string FormatMoney(int[] cur) => (string)_legacy.GetMethod("FormatMoneySummary", All).Invoke(null, new object[] { cur });
        internal string FormatBelt(object res) => (string)_legacy.GetMethod("FormatBeltSummary", All).Invoke(null, new object[] { res });
        internal string FormatUnknownWarning(object res) => (string)_legacy.GetMethod("FormatUnknownItemsWarning", All).Invoke(null, new object[] { res });
        internal string FormatUnreadable(string reason) => (string)_legacy.GetMethod("FormatUnreadableMessage", All).Invoke(null, new object[] { reason });
        internal void ApplyPersonalFields(object hosted, object legacy, int nativeQuestLength) =>
            _legacy.GetMethod("ApplyPersonalFields", All).Invoke(null, new object[] { hosted, legacy, nativeQuestLength });

        internal readonly struct BeltSpec
        {
            internal readonly int Slot, Prefab, Days;
            internal readonly float Health, Amount;
            internal BeltSpec(int slot, int prefab, float health, float amount, int days)
            { Slot = slot; Prefab = prefab; Health = health; Amount = amount; Days = days; }
        }

        internal object Make0145Profile(int[] currencies, int currentCurrency, int[] reputation, BeltSpec[] beltSpecs)
        {
            var sc = FormatterServices.GetUninitializedObject(_game.GetType("SaveContainer", true));
            void Set(object o, string f, object v) => o.GetType().GetField(f).SetValue(o, v);
            Set(sc, "playerGold", 0);
            Set(sc, "playerCurrency", currencies);
            Set(sc, "currentCurrency", currentCurrency);
            Set(sc, "playerReputation", reputation);
            Set(sc, "food", 77.5f);
            Set(sc, "foodDebt", 92.0f);
            Set(sc, "water", 64.0f);
            Set(sc, "sleep", 58.0f);
            Set(sc, "sleepDebt", 81.0f);
            Set(sc, "vitamins", 70.0f);
            Set(sc, "protein", 75.0f);
            Set(sc, "alcohol", 5.5f);
            Set(sc, "tobaccoWhite", 0.5f);
            Set(sc, "tobaccoGreen", 0.4f);
            Set(sc, "tobaccoBlack", 0.3f);
            Set(sc, "tobaccoBrown", 0.2f);

            var listType = sc.GetType().GetField("savedPrefabs").FieldType;
            var list = (IList)Activator.CreateInstance(listType);
            var prefabType = _game.GetType("SavePrefabData", true);
            int nextInst = 500;
            foreach (var b in beltSpecs)
            {
                var p = FormatterServices.GetUninitializedObject(prefabType);
                Set(p, "prefabIndex", b.Prefab);
                Set(p, "inventorySlot", b.Slot);
                Set(p, "itemParentObject", 0);
                Set(p, "crateId", 0);
                Set(p, "instanceId", nextInst++);
                Set(p, "isSold", true);
                Set(p, "isNailed", false);
                Set(p, "itemHealth", b.Health);
                Set(p, "itemAmount", b.Amount);
                Set(p, "daysInStorage", b.Days);
                Set(p, "extraValue0", 1f);
                Set(p, "extraValue1", 2f);
                Set(p, "extraValue2", 3f);
                Set(p, "extraValue3", 4f);
                Set(p, "extraValue4", 5f);
                list.Add(p);
            }
            Set(sc, "savedPrefabs", list);
            return sc;
        }

        internal byte[] WriteBinaryProfile(string path, object sc)
        {
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                new BinaryFormatter().Serialize(ms, sc);
                bytes = ms.ToArray();
            }
            File.WriteAllBytes(path, bytes);
            return bytes;
        }
    }
}
