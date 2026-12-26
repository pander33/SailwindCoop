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

        Case("only the exact sole server-advertised Embedded host option can select automatically", f =>
        {
            var session = f.CreateDedicatedSession();
            Type optionType = f.Asm.GetType("SailwindCoop.Net.SpawnOptionDto", true);
            Type optionsType = f.Asm.GetType("SailwindCoop.Net.SpawnOptionsMsg", true);
            object option = Activator.CreateInstance(optionType);
            object packet = Activator.CreateInstance(optionsType);
            f.SetField(packet,"DefaultRegion",(byte)1);
            f.SetField(option,"Region",(byte)1);
            f.SetField(option,"OptionId",(byte)1);
            void Options(params object[] entries)
            {
                var array = Array.CreateInstance(optionType, entries.Length);
                for (int i=0; i<entries.Length; ++i) array.SetValue(entries[i],i);
                f.SetField(packet,"Options",array);
            }
            void Check(bool expectAuto, bool expectMalformed)
            {
                object[] args = { packet, null, false };
                bool actual = (bool)f.Invoke(session,"TryGetEmbeddedHostSpawnOption",args);
                Assert(actual==expectAuto && (bool)args[2]==expectMalformed &&
                    (!actual || ReferenceEquals(args[1],option)),
                    "wrong embedded spawn classification");
            }
            Options(option); Check(false,false); // ordinary RegionStarter
            f.SetField(option,"Kind",(byte)1); Check(false,false); // ordinary CrewVessel
            f.SetField(option,"Kind",(byte)2); Check(true,false);
            Options(option,Activator.CreateInstance(optionType)); Check(false,true);
            Options(option); f.SetField(option,"OptionId",(byte)2); Check(false,true);
            f.SetField(option,"OptionId",(byte)1); f.SetField(option,"Region",(byte)2); Check(false,true);
            f.SetField(option,"Region",(byte)1); f.SetField(option,"VesselId",Guid.NewGuid()); Check(false,true);
            f.SetField(option,"VesselId",Guid.Empty); f.SetField(option,"BoatIndex",(ushort)1); Check(false,true);
            f.SetField(option,"BoatIndex",(ushort)0); Check(true,false);
        });
        Case("Embedded auto selects the existing readable profile or fresh character once, never an unreadable one", f =>
        {
            string dir = f.MakeDir("auto-profile");
            var overlay = new OverlayFixture(f.Asm);
            var source = f.Make0145Profile(new[] { 777,-9,23,1 },1,new[] { 50,1,2,3 },
                new[] { new LegacyProfileFixture.BeltSpec(0,88,1f,1f,0), new LegacyProfileFixture.BeltSpec(4,98765,1f,2f,0) });
            overlay.Fill(source,9);
            string primary = Path.Combine(dir,"coop_profile.dat");
            byte[] before = f.WriteBinaryProfile(primary,source);
            var complete = f.Read(dir, isKnown: n => n == 88 || n == 98765);
            var readable = f.Read(dir, resolveName: n => n==98765 ? "Old Mod Lantern" : null);
            var missing = f.Read(f.MakeDir("auto-missing"));
            string badDir=f.MakeDir("auto-damaged");
            File.WriteAllBytes(Path.Combine(badDir,"coop_profile.dat"),new byte[]{1,2,3});
            var unreadable=f.Read(badDir);
            Assert(f.Status(readable)=="Readable" && f.Status(missing)=="Missing" && f.Status(unreadable)=="Unreadable",
                "fixture profile status");
            Type optionType=f.Asm.GetType("SailwindCoop.Net.SpawnOptionDto",true);
            Type optionsType=f.Asm.GetType("SailwindCoop.Net.SpawnOptionsMsg",true);
            var decisions=f.Asm.GetType("SailwindCoop.Sync.LegacyProfileDecision",true);
            foreach (var profile in new[]{readable,complete,missing,unreadable,null})
            {
                var session=f.CreateDedicatedSession(); var boot=f.Get(session,"Bootstrap");
                Guid actor=Guid.NewGuid();
                f.SetSessionContext(session,"embedded-auto",99UL,actor,"WaitingSpawnSelection",false,false,true,false,beginJoinAttempt:true);
                var option=Activator.CreateInstance(optionType); var packet=Activator.CreateInstance(optionsType);
                f.SetField(option,"Kind",(byte)2); f.SetField(option,"OptionId",(byte)1);
                var opts=Array.CreateInstance(optionType,1);opts.SetValue(option,0);
                f.SetField(packet,"Options",opts); f.SetField(packet,"AllowOldCharacters",profile!=null);
                void Arm()
                {
                    f.SetSessionContext(session,"embedded-auto",99UL,actor,"WaitingSpawnSelection",false,false,true,false);
                    f.SetProp(session,"PendingSpawnOptions",packet);
                    f.SetProp(session,"PendingLegacyProfile",profile);
                    f.SetProp(session,"PendingLegacyDecision",Enum.Parse(decisions,
                        profile==null || ReferenceEquals(profile,missing) ? "NotApplicable" : "Undecided"));
                }
                Arm();
                object[] args={option,null};
                bool succeeded=(bool)f.Invoke(session,"TrySelectEmbeddedHostSpawn",args);
                if (ReferenceEquals(profile,readable))
                {
                    Assert(!succeeded && ((string)args[1]).Contains("Old Mod Lantern") &&
                        f.Get(session,"State").ToString()=="WaitingSpawnSelection" &&
                        f.Invoke(boot,"GetLegacyGuestPersonalSource","embedded-auto",99UL,actor)==null,
                        "an unknown belt prefab cannot consume the automatic one-shot import");
                    continue;
                }
                if (ReferenceEquals(profile,unreadable))
                {
                    Assert(!succeeded && ((string)args[1]).Contains("could not be read") &&
                        f.Get(session,"State").ToString()=="WaitingSpawnSelection", "unreadable profile must not silently spawn fresh");
                    continue;
                }
                Assert(succeeded && f.Get(session,"State").ToString()=="LoadingBootstrap" &&
                    f.Get(session,"PendingSpawnOptions")==null, "automatic offer left a spawn picker active");
                object Journal()=>f.Invoke(boot,"GetLegacyGuestPersonalSource","embedded-auto",99UL,actor);
                Assert((Journal()!=null)==ReferenceEquals(profile,complete),"wrong legacy journal source");

                Arm(); object[] replay={option,null};
                Assert(!(bool)f.Invoke(session,"TrySelectEmbeddedHostSpawn",replay) &&
                    (Journal()!=null)==ReferenceEquals(profile,complete),"repeat offer replaced the accepted legacy source");
            }
            Assert(File.ReadAllBytes(primary).SequenceEqual(before),"legacy source file changed");
            Assert(File.ReadAllBytes(Path.Combine(badDir,"coop_profile.dat")).SequenceEqual(new byte[]{1,2,3}),"unreadable source file changed");
        });
        Case("authenticated receive auto picks only Embedded offers, ordinary server retains native picker", f =>
        {
            Type optionType=f.Asm.GetType("SailwindCoop.Net.SpawnOptionDto",true);
            Type optionsType=f.Asm.GetType("SailwindCoop.Net.SpawnOptionsMsg",true);
            var msgType=Enum.Parse(f.Asm.GetType("SailwindCoop.Net.MsgType",true),"SpawnOptions");
            foreach (byte kind in new byte[]{0,1,2})
            {
                var session=f.CreateDedicatedSession();
                f.SetSessionContext(session,"authenticated-world",7UL,Guid.NewGuid(),"LoadingBootstrap",
                    false,false,true,false,beginJoinAttempt:true);
                f.SetProp(session,"SessionId",701UL);
                f.SetProp(session,"AssignedNetId",12u);
                // Synthetic proof of a verified template; no real user profile path
                // is used because this server did not offer legacy import.
                f.SetField(f.Get(session,"Bootstrap"),"_cachedTemplateBytes",new byte[]{7});
                var option=Activator.CreateInstance(optionType); var packet=Activator.CreateInstance(optionsType);
                f.SetField(option,"Kind",kind); f.SetField(option,"OptionId",(byte)1);
                var opts=Array.CreateInstance(optionType,1);opts.SetValue(option,0);
                f.SetField(packet,"Options",opts);
                f.Invoke(session,"HandleMessage",msgType,packet,null);
                Assert(f.Get(session,"State").ToString()==(kind==2?"LoadingBootstrap":"WaitingSpawnSelection") &&
                    (kind==2? f.Get(session,"PendingSpawnOptions")==null : ReferenceEquals(packet,f.Get(session,"PendingSpawnOptions"))),
                    "actual receive path left an automatic picker or changed an ordinary Dedicated selection");
            }
        });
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

            // Persistent-until-Playing bootstrap binding: keyed by (worldId, epoch, playerId), survives Reset and repeated reads,
            // ignored by other worlds/epochs/players, and cleared only for the matching key.
            var synthType = f.Asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            var synth = Activator.CreateInstance(synthType);
            var bind = synthType.GetMethod("BindLegacyGuestPersonalSource", LegacyProfileFixture.All);
            var get = synthType.GetMethod("GetLegacyGuestPersonalSource", LegacyProfileFixture.All);
            var clear = synthType.GetMethod("ClearLegacyGuestPersonalSource", LegacyProfileFixture.All);
            var reset = synthType.GetMethod("Reset", LegacyProfileFixture.All);
            Assert(bind != null && get != null && clear != null && reset != null, "legacy guest personal source binding exists");
            var p1 = Guid.NewGuid();
            var p2 = Guid.NewGuid();
            bind.Invoke(synth, new object[] { legacy, "w1", 7UL, p1, 5 });
            Assert(get.Invoke(synth, new object[] { "other", 7UL, p1 }) == null &&
                get.Invoke(synth, new object[] { "w1", 8UL, p1 }) == null &&
                get.Invoke(synth, new object[] { "w1", 7UL, p2 }) == null,
                "wrong world, epoch or player does not read the pending source");
            Assert(get.Invoke(synth, new object[] { "w1", 7UL, p1 }) != null &&
                get.Invoke(synth, new object[] { "w1", 7UL, p1 }) != null,
                "matching world/epoch/player can apply repeatedly until Playing");
            reset.Invoke(synth, null);
            Assert(get.Invoke(synth, new object[] { "w1", 7UL, p1 }) != null,
                "Bootstrap.Reset preserves pending legacy guest journals across interrupted joins");
            clear.Invoke(synth, new object[] { "other", 7UL, p1 });
            Assert(get.Invoke(synth, new object[] { "w1", 7UL, p1 }) != null,
                "clearing another world leaves the pending world untouched");
            clear.Invoke(synth, new object[] { "w1", 7UL, p1 });
            Assert(get.Invoke(synth, new object[] { "w1", 7UL, p1 }) == null,
                "clear for matching world/epoch/player forgets legacy guest personal source");
        });

        Case("interrupted first join (after choice, during bootstrap, after bootstrap) keeps journals without taking wallet, belt or active missions", f =>
        {
            var overlay = new OverlayFixture(f.Asm);
            var legacy = overlay.Save();
            overlay.Fill(legacy, 9);
            overlay.Set(legacy, "playerGold", 99999);
            overlay.Set(legacy, "playerCurrency", new[] { 99999, 88888, 77777, 66666 });
            var legacyActive = overlay.Rows("SaveMissionData",
                FormatterServices.GetUninitializedObject(Assembly.Load("Assembly-CSharp").GetType("SaveMissionData", true)), 1);
            overlay.Set(legacy, "savedMissions", legacyActive);
            var legacyPrefabs = (IList)Activator.CreateInstance(legacy.GetType().GetField("savedPrefabs").FieldType);
            var legacyBeltItem = FormatterServices.GetUninitializedObject(Assembly.Load("Assembly-CSharp").GetType("SavePrefabData", true));
            overlay.Set(legacyBeltItem, "prefabIndex", 88);
            overlay.Set(legacyBeltItem, "inventorySlot", 0);
            overlay.Set(legacyBeltItem, "itemParentObject", 0);
            overlay.Set(legacyBeltItem, "instanceId", 701);
            legacyPrefabs.Add(legacyBeltItem);
            overlay.Set(legacy, "savedPrefabs", legacyPrefabs);

            var p1 = Guid.NewGuid();
            var session = f.CreateDedicatedSession();
            var boot = f.Get(session, "Bootstrap");

            // Drive real ChooseBringLegacyCharacter -> SelectSpawnOption choice path.
            var dir = f.MakeDir("choice-flow");
            var payloadSrc = f.Make0145Profile(new[] { 99999, 0, 0, 0 }, 0, new[] { 50, 0, 0, 0 },
                new[] { new LegacyProfileFixture.BeltSpec(0, 88, 1f, 1f, 0) });
            overlay.Fill(payloadSrc, 9);
            overlay.Set(payloadSrc, "savedMissions", legacyActive);
            f.WriteBinaryProfile(Path.Combine(dir, "coop_profile.dat"), payloadSrc);
            var readRes = f.Read(dir);
            Assert(f.Status(readRes) == "Readable", "readable profile for choice flow");
            f.SetSessionContext(session, "world-a", 11UL, p1, stateName: "WaitingSpawnSelection",
                joinCommitted: false, projectingScoped: false, scopedAuthority: true, scopedLive: false);
            f.SetProp(session, "PendingSpawnOptions", Activator.CreateInstance(f.Asm.GetType("SailwindCoop.Net.SpawnOptionsMsg", true)));
            f.SetProp(session, "PendingLegacyProfile", readRes);
            f.SetProp(session, "PendingLegacyDecision", Enum.Parse(f.Asm.GetType("SailwindCoop.Sync.LegacyProfileDecision", true), "Undecided"));
            Assert((bool)f.Invoke(session, "ChooseBringLegacyCharacter"), "ChooseBringLegacyCharacter binds immediately");
            Assert(boot.GetType().GetMethod("GetLegacyGuestPersonalSource", LegacyProfileFixture.All)
                .Invoke(boot, new object[] { "world-a", 11UL, p1 }) != null, "Bring it immediately persists snapshot in memory");
            var spawnOpt = Activator.CreateInstance(f.Asm.GetType("SailwindCoop.Net.SpawnOptionDto", true));
            Assert((bool)f.Invoke(session, "SelectSpawnOption", spawnOpt), "SelectSpawnOption accepts after Bring it");

            // Mutate the original deserialized profile after binding to prove the stored snapshot is detached.
            overlay.FillExisting(f.Get(readRes, "PersonalSource"), 77);

            void AssertAppliedWithoutServerFields(object sc, string stage, int expectedQuestLen = 0)
            {
                overlay.Check(sc, 9, 9);
                if (expectedQuestLen > 0)
                    Assert(((int[])overlay.Get(sc, "quests")).Length == expectedQuestLen, stage + ": quests keep native length");
                Assert(((int[])overlay.Get(sc, "playerCurrency"))[0] == 321 && overlay.Num(sc, "playerGold") == 0,
                    stage + ": wallet comes from server bootstrap, never from legacy personal source");
                var active = (Array)overlay.Get(sc, "savedMissions");
                Assert(active != null && active.Cast<object>().All(m => m == null),
                    stage + ": active missions are never taken from legacy personal source");
                var prefabs = ((IList)overlay.Get(sc, "savedPrefabs")).Cast<object>().ToList();
                Assert(prefabs.Any(p => (int)f.Get(p, "prefabIndex") == 55 && (int)f.Get(p, "inventorySlot") == 2) &&
                    prefabs.All(p => (int)f.Get(p, "prefabIndex") != 88),
                    stage + ": belt comes from server bootstrap, never from legacy personal source");
            }

            // 1. Break right after the real ChooseBringLegacyCharacter -> SelectSpawnOption flow (without re-binding).
            // Also pass a template carrying non-empty template dayLogs to verify ResetPersonalState clears it.
            var templateWithDayLogs = overlay.Save();
            overlay.Fill(templateWithDayLogs, 3);
            byte[] customTemplateBytes = overlay.Bytes(templateWithDayLogs);
            f.Invoke(boot, "Reset");
            var sc1 = f.RunColdBootstrap(boot, "world-a", 11UL, p1, serverCurrency0: 321, serverBeltPrefab: 55, serverBeltSlot: 2,
                templateOverride: customTemplateBytes);
            Assert(sc1 != null, "retry after break-after-choice succeeds");
            AssertAppliedWithoutServerFields(sc1, "after-choice");

            // Direct in-memory snapshot independence: two ApplyTo calls never share arrays/entries before serialization.
            var snapType = f.Asm.GetType("SailwindCoop.Sync.LegacyGuestPersonalSnapshot", true);
            var snap = Activator.CreateInstance(snapType, LegacyProfileFixture.All, null, new object[] { legacy, 5 }, null);
            overlay.FillExisting(legacy, 88);
            var dst1 = overlay.Save();
            var dst2 = overlay.Save();
            f.Invoke(snap, "ApplyTo", dst1);
            overlay.FillExisting(dst1, 66);
            f.Invoke(snap, "ApplyTo", dst2);
            overlay.Check(dst2, 9, 9);
            Assert(((int[])overlay.Get(dst2, "quests")).Length == 5, "snapshot keeps native quest length and independent copies");

            // 2a. Break during bootstrap (End Ok=false followed by disconnect Reset).
            f.Invoke(boot, "Reset");
            Assert(f.RunColdBootstrap(boot, "world-a", 11UL, p1, 321, 55, 2, failEndNotOk: true) == null, "Ok=false bootstrap fails");
            // 2b. Break during bootstrap (Ok=true with corrupt CRC-32 followed by disconnect Reset).
            f.Invoke(boot, "Reset");
            Assert(f.RunColdBootstrap(boot, "world-a", 11UL, p1, 321, 55, 2, corruptCrc: true) == null &&
                ((string)f.Get(boot, "LastError")).Contains("CRC-32"), "corrupt CRC bootstrap fails on CRC check");
            f.Invoke(boot, "Reset");
            var sc2 = f.RunColdBootstrap(boot, "world-a", 11UL, p1, serverCurrency0: 321, serverBeltPrefab: 55, serverBeltSlot: 2);
            Assert(sc2 != null, "retry after failed bootstrap succeeds");
            AssertAppliedWithoutServerFields(sc2, "during-bootstrap");

            // 3a. Break after bootstrap: temporary Playing during scoped projection must NOT clear it.
            f.SetSessionContext(session, "world-a", 11UL, p1, stateName: "Playing", joinCommitted: false, projectingScoped: true, scopedAuthority: true, scopedLive: false);
            long ticket = (long)f.Get(session, "JoinTicket");
            f.Invoke(session, "CompletePublishedLegacyGuestPersonalSource", ticket);
            // 3b. Publication rolled back inside OnJoinFinished (simulating AbortOwnerSession -> teardown before CompletePublished).
            f.SetSessionContext(session, "world-a", 11UL, p1, stateName: "Idle", joinCommitted: false, projectingScoped: false, scopedAuthority: true, scopedLive: false);
            f.Invoke(session, "CompletePublishedLegacyGuestPersonalSource", ticket);
            f.Invoke(boot, "Reset");
            var sc3 = f.RunColdBootstrap(boot, "world-a", 11UL, p1, serverCurrency0: 321, serverBeltPrefab: 55, serverBeltSlot: 2);
            Assert(sc3 != null, "retry after break-after-bootstrap succeeds");
            AssertAppliedWithoutServerFields(sc3, "after-bootstrap");

            // 4. Empty ACK PlayerId must never apply pending legacy journals.
            f.Invoke(boot, "Reset");
            var scNoAckPlayer = f.RunColdBootstrap(boot, "world-a", 11UL, p1, serverCurrency0: 321, serverBeltPrefab: 55, serverBeltSlot: 2,
                ackPlayerIdOverride: Guid.Empty);
            Assert(scNoAckPlayer != null, "bootstrap completes");
            var ovType = f.Asm.GetType("SailwindCoop.Sync.OwnerPersonalOverlay", true);
            var hasLogged = ovType.GetMethods(LegacyProfileFixture.All)
                .Single(x => x.Name == "HasContent" && x.GetParameters()[0].ParameterType == scNoAckPlayer.GetType().GetField("loggedMissions").FieldType);
            Assert(!(bool)hasLogged.Invoke(null, new[] { overlay.Get(scNoAckPlayer, "loggedMissions") }),
                "empty ACK PlayerId cannot apply pending legacy journals");
        });

        Case("17+ interrupted worlds keep every pending legacy journal without evicting the first", f =>
        {
            var overlay = new OverlayFixture(f.Asm);
            var p1 = Guid.NewGuid();
            var session = f.CreateDedicatedSession();
            var boot = f.Get(session, "Bootstrap");
            for (int i = 1; i <= 18; i++)
            {
                var legacy = overlay.Save();
                overlay.Fill(legacy, i);
                f.BindLegacySource(boot, legacy, "world-" + i, (ulong)i, p1, 5);
            }
            f.Invoke(boot, "Reset");
            var first = f.RunColdBootstrap(boot, "world-1", 1UL, p1, 100, 55, 1);
            overlay.Check(first, 1, 1);
            f.Invoke(boot, "Reset");
            var last = f.RunColdBootstrap(boot, "world-18", 18UL, p1, 100, 55, 1);
            overlay.Check(last, 18, 18);
        });

        Case("another world, epoch or player in between does not receive legacy journals and preserves the original world", f =>
        {
            var overlay = new OverlayFixture(f.Asm);
            var legacy = overlay.Save();
            overlay.Fill(legacy, 9);
            var p1 = Guid.NewGuid();
            var p2 = Guid.NewGuid();
            var session = f.CreateDedicatedSession();
            var boot = f.Get(session, "Bootstrap");
            f.BindLegacySource(boot, legacy, "world-a", 11UL, p1, 5);

            void AssertEmptyJournals(object sc, string stage)
            {
                var ov = f.Asm.GetType("SailwindCoop.Sync.OwnerPersonalOverlay", true);
                bool Has(string prop)
                {
                    object val = overlay.Get(sc, prop);
                    var m = ov.GetMethods(LegacyProfileFixture.All).Single(x => x.Name == "HasContent" &&
                        x.GetParameters()[0].ParameterType == sc.GetType().GetField(prop).FieldType);
                    return (bool)m.Invoke(null, new[] { val });
                }
                Assert(!Has("loggedMissions") && !Has("tradeReceipts") && !Has("quests") &&
                    !Has("playerKnownPrices") && !Has("currencyDayLogs") && !Has("dayLogs"),
                    stage + ": must not receive legacy journals");
            }

            // Another world in between: gets no journals, and reaching Playing there does not erase world-a.
            f.Invoke(boot, "Reset");
            var otherWorld = f.RunColdBootstrap(boot, "world-b", 22UL, p1, serverCurrency0: 100, serverBeltPrefab: 55, serverBeltSlot: 1);
            AssertEmptyJournals(otherWorld, "other-world");
            f.SetSessionContext(session, "world-b", 22UL, p1, stateName: "Playing", joinCommitted: true, projectingScoped: false, scopedAuthority: true, scopedLive: true);
            f.Invoke(session, "CompletePublishedLegacyGuestPersonalSource", (long)f.Get(session, "JoinTicket"));

            // Different epoch of world-a and different player in world-a get no journals.
            f.Invoke(boot, "Reset");
            var otherEpoch = f.RunColdBootstrap(boot, "world-a", 12UL, p1, serverCurrency0: 100, serverBeltPrefab: 55, serverBeltSlot: 1);
            AssertEmptyJournals(otherEpoch, "other-epoch");
            f.Invoke(boot, "Reset");
            var otherPlayer = f.RunColdBootstrap(boot, "world-a", 11UL, p2, serverCurrency0: 100, serverBeltPrefab: 55, serverBeltSlot: 1);
            AssertEmptyJournals(otherPlayer, "other-player");

            // Returning to world-a still applies the pending journals.
            f.Invoke(boot, "Reset");
            var backToA = f.RunColdBootstrap(boot, "world-a", 11UL, p1, serverCurrency0: 100, serverBeltPrefab: 55, serverBeltSlot: 1);
            overlay.Check(backToA, 9, 9);
        });

        Case("Start new, a new SpawnOptions for the same world, and first Playing remove pending legacy journals", f =>
        {
            var overlay = new OverlayFixture(f.Asm);
            var legacyA = overlay.Save(); overlay.Fill(legacyA, 9);
            var legacyB = overlay.Save(); overlay.Fill(legacyB, 5);
            var p1 = Guid.NewGuid();
            var session = f.CreateDedicatedSession();
            var boot = f.Get(session, "Bootstrap");

            bool HasAnyJournal(object sc)
            {
                var ov = f.Asm.GetType("SailwindCoop.Sync.OwnerPersonalOverlay", true);
                foreach (string prop in new[] { "loggedMissions", "tradeReceipts", "quests", "playerKnownPrices", "currencyDayLogs", "dayLogs" })
                {
                    var m = ov.GetMethods(LegacyProfileFixture.All).Single(x => x.Name == "HasContent" &&
                        x.GetParameters()[0].ParameterType == sc.GetType().GetField(prop).FieldType);
                    if ((bool)m.Invoke(null, new[] { overlay.Get(sc, prop) })) return true;
                }
                return false;
            }

            // 1. ChooseStartNewCharacter removes world-a's pending source without touching world-b.
            f.BindLegacySource(boot, legacyA, "world-a", 11UL, p1, 5);
            f.BindLegacySource(boot, legacyB, "world-b", 22UL, p1, 5);
            f.SetSessionContext(session, "world-a", 11UL, p1, stateName: "WaitingSpawnSelection", joinCommitted: false, projectingScoped: false, scopedAuthority: true, scopedLive: false);
            f.SetProp(session, "PendingSpawnOptions", Activator.CreateInstance(f.Asm.GetType("SailwindCoop.Net.SpawnOptionsMsg", true)));
            var decisionEnum = f.Asm.GetType("SailwindCoop.Sync.LegacyProfileDecision", true);
            f.SetProp(session, "PendingLegacyDecision", Enum.Parse(decisionEnum, "Undecided"));
            Assert((bool)f.Invoke(session, "ChooseStartNewCharacter"), "ChooseStartNewCharacter succeeds");
            Assert(!HasAnyJournal(f.RunColdBootstrap(boot, "world-a", 11UL, p1, 100, 55, 1)),
                "Start new clears world-a pending journals");
            f.Invoke(boot, "Reset");
            overlay.Check(f.RunColdBootstrap(boot, "world-b", 22UL, p1, 100, 55, 1), 5, 5);

            // 2. A new SpawnOptionsMsg for world-a (server did not complete spawn) removes world-a without touching world-b.
            f.BindLegacySource(boot, legacyA, "world-a", 11UL, p1, 5);
            f.SetSessionContext(session, "world-a", 11UL, p1, stateName: "LoadingBootstrap", joinCommitted: false, projectingScoped: false, scopedAuthority: true, scopedLive: false, beginJoinAttempt: true);
            var spawnOpts = Activator.CreateInstance(f.Asm.GetType("SailwindCoop.Net.SpawnOptionsMsg", true));
            var msgTypeEnum = f.Asm.GetType("SailwindCoop.Net.MsgType", true);
            f.Invoke(session, "HandleMessage", Enum.Parse(msgTypeEnum, "SpawnOptions"), spawnOpts, null);
            f.Invoke(boot, "Reset");
            Assert(!HasAnyJournal(f.RunColdBootstrap(boot, "world-a", 11UL, p1, 100, 55, 1)),
                "new SpawnOptions for world-a clears its pending journals");
            f.Invoke(boot, "Reset");
            overlay.Check(f.RunColdBootstrap(boot, "world-b", 22UL, p1, 100, 55, 1), 5, 5);

            // 3. After first Playing in world-a, the next join does not apply legacy journals again.
            f.BindLegacySource(boot, legacyA, "world-a", 11UL, p1, 5);
            f.Invoke(boot, "Reset");
            overlay.Check(f.RunColdBootstrap(boot, "world-a", 11UL, p1, 100, 55, 1), 9, 9);
            f.SetSessionContext(session, "world-a", 11UL, p1, stateName: "Playing", joinCommitted: true, projectingScoped: false, scopedAuthority: true, scopedLive: true);
            f.Invoke(session, "CompletePublishedLegacyGuestPersonalSource", (long)f.Get(session, "JoinTicket"));
            f.Invoke(boot, "Reset");
            Assert(!HasAnyJournal(f.RunColdBootstrap(boot, "world-a", 11UL, p1, 100, 55, 1)),
                "after first Playing, next join in world-a does not re-apply legacy journals");
        });

        Case("journals already saved on this PC for this world win over the old 0.14.x profile", f =>
        {
            var overlay = new OverlayFixture(f.Asm);
            var legacy = overlay.Save(); overlay.Fill(legacy, 9);
            var savedOnPc = overlay.Save(); overlay.Fill(savedOnPc, 4);

            // 1. Direct ApplyPersonalFields never overwrites populated journals already present on hosted.
            var hosted = overlay.Save();
            overlay.Fill(hosted, 4);
            f.ApplyPersonalFields(hosted, legacy, nativeQuestLength: 5);
            overlay.Check(hosted, 4, 4);

            // 2. Canonical OwnerPersonalSource for this world wins over a pending legacy guest source in OnJoinBootstrapEnd.
            var p1 = Guid.NewGuid();
            var session = f.CreateDedicatedSession();
            var boot = f.Get(session, "Bootstrap");
            f.BindLegacySource(boot, legacy, "world-a", 11UL, p1, 5);
            f.Invoke(boot, "BindCanonicalOwnerPersonalSource", savedOnPc, "world-a", 11UL, 5, (Func<bool>)(() => true));
            var sc = f.RunColdBootstrap(boot, "world-a", 11UL, p1, 100, 55, 1);
            overlay.Check(sc, 4, 4);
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
            bool OrderedCalls(Mono.Cecil.TypeDefinition t, string method, params string[] targets)
            {
                foreach (var m in t.Methods.Where(x => x.Name == method && x.HasBody))
                {
                    int at = 0;
                    foreach (var ins in m.Body.Instructions)
                        if (at < targets.Length && ins.Operand is Mono.Cecil.MethodReference r && r.Name == targets[at]) at++;
                    if (at == targets.Length) return true;
                }
                return false;
            }
            Assert(CallsDirect(session, "SelectSpawnOption", "get_NeedsLegacyProfileDecision") &&
                CallsDirect(session, "ChooseBringLegacyCharacter", "BindLegacyGuestPersonalSource") &&
                CallsDirect(session, "SelectSpawnOption", "BindLegacyGuestPersonalSource") &&
                CallsDirect(session, "ChooseStartNewCharacter", "ClearLegacyGuestPersonalSource") &&
                CallsDirect(session, "HandleMessage", "ClearLegacyGuestPersonalSource") &&
                OrderedCalls(session, "TryCompleteCatchUp", "ReportJoinResult", "CompletePublishedLegacyGuestPersonalSource") &&
                OrderedCalls(session, "FinishScopedGrant", "ReportJoinResult", "CompletePublishedLegacyGuestPersonalSource") &&
                OrderedCalls(session, "FinishScopedRefresh", "ReportJoinResult", "CompletePublishedLegacyGuestPersonalSource") &&
                !CallsDirect(boot, "Reset", "ClearLegacyGuestPersonalSource") &&
                CallsDirect(boot, "OnJoinBootstrapEnd", "GetLegacyGuestPersonalSource"),
                "session and bootstrap wire persistent-until-Playing legacy guest import in exact order");
            Assert(OrderedCalls(session, "HandleMessage", "TryGetEmbeddedHostSpawnOption", "ClearLegacyGuestPersonalSource",
                "TrySelectEmbeddedHostSpawn") &&
                OrderedCalls(session, "TrySelectEmbeddedHostSpawn", "ChooseBringLegacyCharacter", "SelectSpawnOption") &&
                CallsDirect(session, "HandleMessage", "EndLink"),
                "automatic receive must validate the typed option, reuse T21 and end a failed choice instead of waiting for F8");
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

        internal void SetProp(object obj, string name, object value) =>
            obj.GetType().GetProperty(name, All).SetValue(obj, value);

        internal void SetField(object obj, string name, object value) =>
            obj.GetType().GetField(name, All).SetValue(obj, value);

        internal object Invoke(object obj, string method, params object[] args)
        {
            var candidates = obj.GetType().GetMethods(All)
                .Where(m => m.Name == method && m.GetParameters().Length == args.Length)
                .ToArray();
            Assert(candidates.Length == 1, "expected unique method " + obj.GetType().Name + "." + method + "/" + args.Length);
            return candidates[0].Invoke(obj, args);
        }

        internal object CreateDedicatedSession()
        {
            var sessionType = Asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var ctx = Activator.CreateInstance(Asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
            return Activator.CreateInstance(sessionType, ctx, null, null, null);
        }

        internal void BindLegacySource(object boot, object legacySave, string worldId, ulong epoch, Guid playerId, int nativeQuestLength) =>
            Invoke(boot, "BindLegacyGuestPersonalSource", legacySave, worldId, epoch, playerId, nativeQuestLength);

        internal void SetSessionContext(object session, string worldId, ulong epoch, Guid playerId,
            string stateName, bool joinCommitted, bool projectingScoped, bool scopedAuthority, bool scopedLive,
            bool beginJoinAttempt = false)
        {
            SetProp(session, "WorldId", worldId);
            SetProp(session, "WorldEpoch", epoch);
            SetProp(session, "PlayerId", playerId);
            var stateEnum = Asm.GetType("SailwindCoop.Runtime.DedicatedClientState", true);
            SetProp(session, "State", Enum.Parse(stateEnum, stateName));
            SetField(session, "_joinCommitted", joinCommitted);
            SetField(session, "_projectingScopedJoin", projectingScoped);
            SetProp(session, "SupportsScopedAuthorityV1", scopedAuthority);
            SetField(session, "_scopedLiveReceived", scopedLive);
            if (beginJoinAttempt)
            {
                var attemptType = Asm.GetType("SailwindCoop.Runtime.DedicatedJoinAttempt", true);
                var attempt = Activator.CreateInstance(attemptType, All, null, new object[] { (Func<double>)(() => 1.0) }, null);
                SetField(session, "_joinAttempt", attempt);
                attemptType.GetMethod("Begin", All).Invoke(attempt, null);
            }
        }

        internal object RunColdBootstrap(object boot, string worldId, ulong epoch, Guid playerId,
            int serverCurrency0, int serverBeltPrefab, byte serverBeltSlot,
            bool failEndNotOk = false, bool corruptCrc = false, byte[] templateOverride = null, Guid? ackPlayerIdOverride = null)
        {
            byte[] template = templateOverride ?? Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n");
            var shaType = Asm.GetType("SailwindCoop.WorldServer.CheckpointWriter", true);
            string sha = (string)shaType.GetMethod("ComputeSha256Hex", All).Invoke(null, new object[] { template });

            var ackType = Asm.GetType("SailwindCoop.Net.HelloExtAckMsg", true);
            var ack = Activator.CreateInstance(ackType);
            SetField(ack, "Mode", (byte)1);
            SetField(ack, "WorldId", worldId);
            SetField(ack, "WorldEpoch", epoch);
            SetField(ack, "SessionId", 501UL);
            SetField(ack, "PlayerId", ackPlayerIdOverride ?? playerId);
            SetField(ack, "TemplateSha256", sha);
            SetField(ack, "TemplateRawBytes", template.Length);

            var sendType = typeof(Action<,>).MakeGenericType(
                Asm.GetType("SailwindCoop.Net.INetMessage", true),
                typeof(LiteNetLib.DeliveryMethod));
            var noopSend = Delegate.CreateDelegate(sendType,
                typeof(LegacyProfileFixture).GetMethod(nameof(NoopSend), All)
                    .MakeGenericMethod(Asm.GetType("SailwindCoop.Net.INetMessage", true)));

            Invoke(boot, "OnHelloExtAck", ack, noopSend, "");
            if (!(bool)Get(boot, "TemplateReady"))
            {
                var tChunk = Activator.CreateInstance(Asm.GetType("SailwindCoop.Net.TemplateChunkMsg", true));
                SetField(tChunk, "ChunkIndex", 0);
                SetField(tChunk, "Data", template);
                Invoke(boot, "OnTemplateChunk", tChunk);
                var tEnd = Activator.CreateInstance(Asm.GetType("SailwindCoop.Net.TemplateEndMsg", true));
                SetField(tEnd, "Ok", true);
                SetField(tEnd, "TemplateSha256", sha);
                Invoke(boot, "OnTemplateEnd", tEnd);
            }

            var worldDbType = Asm.GetType("SailwindCoop.WorldServer.WorldDatabase", true);
            var jbd = Activator.CreateInstance(Asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", true));
            SetField(jbd, "WorldId", worldId);
            SetField(jbd, "SchemaVersion", worldDbType.GetField("CurrentSchemaVersion", All).GetValue(null));
            SetField(jbd, "WorldEpoch", epoch);
            SetField(jbd, "BaselineTick", 100L);
            SetField(jbd, "GameDay", 3);
            SetField(jbd, "TimeOfDay", 12f);

            var player = Activator.CreateInstance(Asm.GetType("SailwindCoop.WorldServer.PlayerRecord", true));
            SetField(player, "PlayerId", playerId);
            SetField(player, "Name", "Guest");
            SetField(player, "Currencies", new[] { serverCurrency0, 0, 0, 0 });
            SetField(player, "CurrentCurrency", (byte)0);
            SetField(player, "HasCompletedInitialSpawn", true);
            SetField(jbd, "Player", player);

            var item = Activator.CreateInstance(Asm.GetType("SailwindCoop.WorldServer.ItemRecord", true));
            SetField(item, "ItemId", 9001u);
            SetField(item, "PrefabIndex", serverBeltPrefab);
            SetField(item, "HolderPlayerId", playerId);
            SetField(item, "SlotKey", serverBeltSlot);
            var placementEnum = Asm.GetType("SailwindCoop.WorldServer.ItemPlacementKind", true);
            SetField(item, "Placement", Enum.Parse(placementEnum, "PlayerBelt"));
            SetField(item, "Health", 1f);
            SetField(item, "Amount", 1f);
            SetField(item, "IsSold", true);
            ((IList)Get(jbd, "Items")).Add(item);

            var codecType = Asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", true);
            byte[] raw = (byte[])codecType.GetMethod("Encode", All).Invoke(null, new[] { jbd });
            var crcType = Asm.GetType("SailwindCoop.Net.Crc32", true);
            uint crc = (uint)crcType.GetMethod("Compute", All, null, new[] { typeof(byte[]) }, null).Invoke(null, new object[] { raw });

            var begin = Activator.CreateInstance(Asm.GetType("SailwindCoop.Net.JoinBootstrapBeginMsg", true));
            SetField(begin, "SessionId", 501UL);
            SetField(begin, "BaselineTick", 100L);
            SetField(begin, "TotalBytes", raw.Length);
            SetField(begin, "RawBytes", raw.Length);
            SetField(begin, "ChunkCount", 1);
            SetField(begin, "PayloadCrc32", corruptCrc ? crc ^ 1u : crc);
            Invoke(boot, "OnJoinBootstrapBegin", begin);

            var chunk = Activator.CreateInstance(Asm.GetType("SailwindCoop.Net.JoinBootstrapChunkMsg", true));
            SetField(chunk, "SessionId", 501UL);
            SetField(chunk, "ChunkIndex", 0);
            SetField(chunk, "Data", raw);
            Invoke(boot, "OnJoinBootstrapChunk", chunk);

            var end = Activator.CreateInstance(Asm.GetType("SailwindCoop.Net.JoinBootstrapEndMsg", true));
            SetField(end, "SessionId", 501UL);
            SetField(end, "BaselineTick", 100L);
            SetField(end, "Ok", !failEndNotOk);
            bool ok = (bool)Invoke(boot, "OnJoinBootstrapEnd", end, 6, noopSend, false);
            if (!ok) return null;

            byte[] bytes = (byte[])Get(boot, "LastSynthesizedSaveBytes");
            Assert(bytes != null && bytes.Length > 0, "synthesized save bytes produced");
            using var ms = new MemoryStream(bytes, writable: false);
            return new BinaryFormatter().Deserialize(ms);
        }

        private static void NoopSend<T>(T msg, LiteNetLib.DeliveryMethod method) { }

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
