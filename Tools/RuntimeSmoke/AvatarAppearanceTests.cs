using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Avatar;
using SailwindCoop.Runtime;

namespace SailwindCoop.RuntimeSmoke
{
    internal static class AvatarAppearanceTests
    {
        public static void Run(Action<string, Action> test, Action<bool, string> assert, string tempDir)
        {
            test("NpcAppearance serialize/deserialize round-trips slots, colors, stubble, and per-part overrides", () =>
            {
                var a = new NpcAppearance();
                a[0] = 2;
                a[1] = 11;
                a[2] = 7;
                a[5] = 4;
                a[6] = 19;
                a[14] = 3;
                a[16] = 2;
                a.SetColor(0, 3);
                a.SetColor(1, 5);
                a.SetRgb(2, new Rgb24(0x22, 0x33, 0x5C));
                a.SetPartRgb(5, 2, new Rgb24(0xB2, 0x2E, 0x29));
                a.SetPartRgb(1, 2, new Rgb24(0xFF, 0x00, 0x00)); // head is non-paintable -> ignored
                a.Stubble = 2;

                string wire = a.ToCustomKey();
                assert(NpcAppearance.IsNpcKey(wire) && NpcAppearance.IsCustomKey(wire), "custom prefix missing");
                assert(NpcAppearance.TryParseCustomKey(wire, out NpcAppearance parsed), "failed to parse wire key");
                assert(parsed[0] == 2 && parsed[1] == 11 && parsed[2] == 7 && parsed[5] == 4 && parsed[6] == 19 && parsed[14] == 3 && parsed[16] == 2,
                    "slot values did not round-trip");
                assert(parsed.Stubble == 2, "stubble did not round-trip");
                assert(parsed.GetColor(0) == 3 && parsed.GetColor(1) == 5, "palette colors did not round-trip");
                assert(parsed.TryGetRgb(2, out Rgb24 bodyCloth) && bodyCloth.R == 0x22 && bodyCloth.G == 0x33 && bodyCloth.B == 0x5C,
                    "body custom rgb did not round-trip");
                assert(parsed.GetColor(2) > 0, "SetRgb did not record nearest cloth palette index");
                assert(parsed.TryGetPartRgb(5, 2, out Rgb24 hatCloth) && hatCloth.ToHex() == "B22E29",
                    "per-part rgb did not round-trip");
                assert(!parsed.TryGetPartRgb(1, 2, out _), "head should ignore per-part painting");

                NpcAppearance tolerate = NpcAppearance.Deserialize("gender=2;unknown_future_slot=99;torso=7;stubble=999;c_primary=abc");
                assert(tolerate[0] == 2 && tolerate[6] == 7 && tolerate.Stubble == 2 && tolerate.GetColor(2) == 0,
                    "deserializer failed on unknown/malformed keys");

                string sanitizedCtrl = NpcAppearance.SanitizeSelection("  npc:custom|\r\n\tgender=2\0  ");
                assert(sanitizedCtrl == "npc:custom|gender=2", "control characters were not stripped from selection");

                string oversized = NpcAppearance.SanitizeSelection("npc:custom|" + new string('a', NpcAppearance.MaxAvatarKeyChars + 10));
                assert(oversized == NpcAppearance.AutoKey, "oversized key did not fall back safely");

                var def = NpcAppearance.Default();
                assert(def[0] == 1 && def[1] == 1 && def[3] == 1 && def[6] == 1 && def[7] == 1 && def[8] == 1 && def[4] == 0,
                    "Default() body slot indices or clean-shaven facialhair default incorrect");
            });

            test("NpcAppearance normalizes indices and enforces hood/face/female/sleeve/gloves rules", () =>
            {
                assert(NpcAppearance.NormalizeValue(0, 2, 0) == 2, "gender 0 should wrap to 2");
                assert(NpcAppearance.NormalizeValue(0, 2, 3) == 1, "gender 3 should wrap to 1");
                assert(NpcAppearance.NormalizeValue(1, 10, 0) == 10, "non-nullable slot 0 should wrap to count");
                assert(NpcAppearance.NormalizeValue(1, 10, 11) == 1, "non-nullable slot count+1 should wrap to 1");
                assert(NpcAppearance.NormalizeValue(5, 11, 0) == 0, "hat AllowsNone=true must preserve 0");
                assert(NpcAppearance.NormalizeValue(5, 11, 12) == 0, "hat should wrap past count back to 0");
                assert(NpcAppearance.Slots[4].AllowsNone && NpcAppearance.NormalizeValue(4, 18, 0) == 0 &&
                       NpcAppearance.NormalizeValue(4, 18, 19) == 0,
                    "facialhair AllowsNone=true must preserve clean-shaven 0");
                assert(NpcAppearance.NormalizeValue(5, 0, 3) == 0, "empty slot count must return 0");

                int Counts(string group)
                {
                    switch (group)
                    {
                        case "Male_Head_All_Elements": return 22;
                        case "Female_Head_All_Elements": return 20;
                        case "Male_01_Eyebrows": return 10;
                        case "Female_01_Eyebrows": return 7;
                        case "Male_02_FacialHair": return 18;
                        case "Male_03_Torso": return 29;
                        case "Female_03_Torso": return 29;
                        case "Male_04_Arm_Upper_Right":
                        case "Male_05_Arm_Upper_Left":
                        case "Female_04_Arm_Upper_Right":
                        case "Female_05_Arm_Upper_Left": return 21;
                        case "Male_06_Arm_Lower_Right":
                        case "Male_07_Arm_Lower_Left":
                        case "Female_06_Arm_Lower_Right":
                        case "Female_07_Arm_Lower_Left": return 19;
                        case "Male_08_Hand_Right":
                        case "Male_09_Hand_Left": return 18;
                        case "Female_08_Hand_Right":
                        case "Female_09_Hand_Left": return 20;
                        case "Male_10_Hips":
                        case "Female_10_Hips": return 29;
                        case "Male_11_Leg_Right":
                        case "Male_12_Leg_Left":
                        case "Female_11_Leg_Right":
                        case "Female_12_Leg_Left": return 20;
                        case "All_01_Hair": return 38;
                        case "HeadCoverings_Base_Hair": return 11;
                        case "HeadCoverings_No_Hair": return 13;
                        case "HeadCoverings_No_FacialHair": return 4;
                        case "All_10_Knee_Attachement_Right":
                        case "All_11_Knee_Attachement_Left": return 11;
                        default: return 10;
                    }
                }

                var active = new Dictionary<string, int>(StringComparer.Ordinal);
                var look = new NpcAppearance();
                look[0] = 1; // Male
                look[2] = 5; // Hair
                look[4] = 3; // FacialHair
                look[5] = 2; // Hat
                look[6] = 25; // Torso -> zero-based 24
                look[9] = 1; // Hood active -> suppresses Hair & Hat
                look[10] = 1; // Face cover active -> suppresses FacialHair
                look[14] = 4; // Knees -> preserves Synty Attachement spelling
                look[16] = 0; // Gloves=0 -> match Torso

                look.ResolveActiveGroups(Counts, active);
                assert(!active.ContainsKey("All_01_Hair") && !active.ContainsKey("HeadCoverings_Base_Hair"),
                    "hood did not suppress hair and hat");
                assert(look[2] == 5 && look[5] == 2, "hood erased stored hair/hat indices");
                assert(!active.ContainsKey("Male_02_FacialHair") && look[4] == 3,
                    "face cover did not suppress facial hair or mutated stored index");
                assert(active.TryGetValue("Male_04_Arm_Upper_Right", out int upperR) && upperR == (24 % 21),
                    "upper arm did not track torso modulo limb count");
                assert(active.TryGetValue("Male_08_Hand_Right", out int handR) && handR == (24 % 18),
                    "gloves=0 did not match torso");
                assert(active.TryGetValue("All_10_Knee_Attachement_Right", out int kneeR) && kneeR == 3 &&
                       active.TryGetValue("All_11_Knee_Attachement_Left", out int kneeL) && kneeL == 3,
                    "knee Attachement group spelling or pairing wrong");

                look[16] = 7; // explicit gloves override torso match
                look.ResolveActiveGroups(Counts, active);
                assert(active["Male_08_Hand_Right"] == 6 && active["Male_09_Hand_Left"] == 6,
                    "explicit gloves did not override hands");

                // Female falls back to male when rig lacks female parts
                look[0] = 2;
                look[9] = 0;
                look[10] = 0;
                look.ResolveActiveGroups(g => g.StartsWith("Female_", StringComparison.Ordinal) ? 0 : Counts(g), active);
                assert(active.ContainsKey("Male_03_Torso") && !active.ContainsKey("Female_03_Torso"),
                    "missing female rig did not fall back to male");
            });

            test("NpcAppearance resolves body colors, scar/stubble/leather/metal shading, and nearest palette", () =>
            {
                var a = new NpcAppearance();
                a.SetRgb(0, new Rgb24(200, 150, 120));
                a.SetRgb(1, new Rgb24(40, 30, 20));
                a.SetColor(4, 2); // Saddle leather
                a.SetColor(5, 5); // Gold metal
                a.Stubble = 2;    // None -> skin color

                var props = new Dictionary<string, Rgb24>(StringComparer.Ordinal);
                a.ResolveBodyShaderColors(p => new Rgb24(250, 250, 250), (k, v) => props[k] = v);
                assert(props["_Color_Skin"].Equals(new Rgb24(200, 150, 120)), "skin color mismatch");
                assert(props["_Color_Stubble"].Equals(new Rgb24(200, 150, 120)), "Stubble=None must equal skin");
                assert(props.ContainsKey("_Color_Scar") && props.ContainsKey("_Color_Leather_Secondary") && props.ContainsKey("_Color_Metal_Dark"),
                    "derived shader colors missing");
            });

            test("NpcAppearance differentiates colliding auto and legacy keys by NetId while preserving custom uniforms", () =>
            {
                string wireA = NpcAppearance.FormatAutoWireKey("guid-host", "Captain");
                string wireB = NpcAppearance.FormatAutoWireKey("guid-guest", "Sailor");
                assert(wireA != wireB && NpcAppearance.IsAutoKey(wireA, out ulong seedA, out bool hasA) && hasA && seedA != 0,
                    "distinct identities generated same auto key");

                // Simulates two local test copies launched from one install folder with identical wire key
                var peers = new List<KeyValuePair<uint, string>>
                {
                    new KeyValuePair<uint, string>(1, wireA),
                    new KeyValuePair<uint, string>(2, wireA),
                };

                NpcAppearance.ResolvePeerAppearance(1, wireA, peers, out var app1, out bool leg1, out uint tint1, out string sig1);
                NpcAppearance.ResolvePeerAppearance(2, wireA, peers, out var app2, out bool leg2, out uint tint2, out string sig2);
                assert(!leg1 && !leg2 && tint1 == 0 && tint2 == 0, "auto mode unexpectedly set legacy tint");
                assert(sig1 != sig2 && app1.Serialize() != app2.Serialize(),
                    "colliding auto keys on NetId 1 and 2 were not differentiated");

                // Same check from observer NetId 3 perspective -> NetId 2 signature must remain identical
                peers.Add(new KeyValuePair<uint, string>(3, wireB));
                NpcAppearance.ResolvePeerAppearance(2, wireA, peers, out _, out _, out _, out string sig2FromPeer3);
                assert(sig2 == sig2FromPeer3, "auto collision resolution was not deterministic across observers");

                // Legacy NPC collision -> NetId 2 gets cloth tint shift while NetId 1 keeps native NPC colors
                string sameNpc = "npc:NPC East|Chr_Head_Male_00,Chr_Torso_Male_14";
                var npcPeers = new[]
                {
                    new KeyValuePair<uint, string>(1, sameNpc),
                    new KeyValuePair<uint, string>(2, sameNpc),
                };
                NpcAppearance.ResolvePeerAppearance(1, sameNpc, npcPeers, out _, out bool isLeg1, out uint npcTint1, out _);
                NpcAppearance.ResolvePeerAppearance(2, sameNpc, npcPeers, out _, out bool isLeg2, out uint npcTint2, out _);
                assert(isLeg1 && isLeg2 && npcTint1 == 0 && npcTint2 == 2,
                    "legacy NPC collision did not isolate tint shift to higher NetId");

                // Custom uniform -> untouched across peers
                string uniform = new NpcAppearance { [5] = 3, [6] = 8 }.ToCustomKey();
                var customPeers = new[]
                {
                    new KeyValuePair<uint, string>(1, uniform),
                    new KeyValuePair<uint, string>(2, uniform),
                };
                NpcAppearance.ResolvePeerAppearance(1, uniform, customPeers, out _, out _, out uint cTint1, out string cSig1);
                NpcAppearance.ResolvePeerAppearance(2, uniform, customPeers, out _, out _, out uint cTint2, out string cSig2);
                assert(cTint1 == 0 && cTint2 == 0 && cSig1 == cSig2, "explicit custom uniform must remain identical");
            });

            test("AvatarOutfitStore merges external lines on save, preserves comments, and refuses invalid UTF-8 overwrite", () =>
            {
                string outfitsPath = Path.Combine(tempDir, "outfits.txt");
                var store = new AvatarOutfitStore();
                store.Load(outfitsPath);
                assert(!store.LoadFailed && store.Upsert("  #First Mate\r\n", new NpcAppearance().ToCustomKey(), out string cleaned) && cleaned == "First Mate",
                    "name sanitization failed");
                assert(store.Save(outfitsPath), "initial save failed");

                // Simulate external edit while screen is open
                File.AppendAllText(outfitsPath, "# external comment\r\nNavigator\tnpc:custom|gender=2;head=3\r\n", new UTF8Encoding(false));
                store.Upsert("Bosun", "npc:custom|head=2\r\nFake\tnpc:auto", out _);
                store.Upsert("Bosun", new NpcAppearance { [5] = 4 }.ToCustomKey(), out _);
                string refused = "";
                assert(store.Save(outfitsPath, reason => refused = reason), "merge save failed: " + refused);

                var reloaded = new AvatarOutfitStore();
                reloaded.Load(outfitsPath);
                assert(reloaded.Outfits.Count == 3, "expected merged outfit count 3, got " + reloaded.Outfits.Count);
                string rawText = File.ReadAllText(outfitsPath, Encoding.UTF8);
                assert(rawText.Contains("# external comment"), "external comment lost during save");
                assert(!rawText.Contains("Fake\tnpc:auto"), "newline injection survived into outfits.txt");

                // Corrupt UTF-8 bytes (without UTF-16 BOM) must block Load and Save so outfits cannot be clobbered
                string badPath = Path.Combine(tempDir, "outfits_corrupt.txt");
                byte[] badBytes = { (byte)'#', (byte)' ', 0xFF, 0x80, 0xFE };
                File.WriteAllBytes(badPath, badBytes);
                store.Load(badPath);
                assert(store.LoadFailed, "corrupt UTF-8 file should mark LoadFailed");
                assert(!store.Save(badPath), "Save must refuse overwriting corrupt file");
                assert(File.ReadAllBytes(badPath).Length == badBytes.Length, "corrupt file was modified");
            });

            test("NpcAppearance provides positive offline fallback counts for all slots and detects unseeded npc:auto|", () =>
            {
                assert(NpcAppearance.GetFallbackWearableCount(0, false) == 2 &&
                       NpcAppearance.GetFallbackWearableCount(0, true) == 2,
                    "gender fallback count must be 2");
                assert(NpcAppearance.GetFallbackWearableCount(4, false) == 18 &&
                       NpcAppearance.GetFallbackWearableCount(4, true) == 0,
                    "facialhair fallback count must be 18 for male and 0 for female");

                for (int s = 1; s < NpcAppearance.Slots.Length; s++)
                {
                    if (s == 4) continue;
                    assert(NpcAppearance.GetFallbackWearableCount(s, false) > 0 &&
                           NpcAppearance.GetFallbackWearableCount(s, true) > 0,
                        "expected positive offline fallback count for slot " + NpcAppearance.Slots[s].Key);
                }

                assert(NpcAppearance.IsAutoKey("npc:auto|", out ulong zeroSeed, out bool hasEmptySeed) &&
                       zeroSeed == 0UL && !hasEmptySeed,
                    "unseeded npc:auto| should be detected with hasExplicitSeed=false");
            });

            test("CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar gates BoatCamera and FreeCam/PhotoMode visibility cleanly", () =>
            {
                assert(CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: true, loading: false, hasBody: true,
                    boatCamOn: true, freeCamOrPhotoOn: false, cameraFarFromHead: false),
                    "BoatCamera third-person should always show local avatar");

                assert(!CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: true, loading: false, hasBody: true,
                    boatCamOn: false, freeCamOrPhotoOn: false, cameraFarFromHead: true),
                    "first-person must never show local avatar");

                assert(!CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: true, loading: false, hasBody: true,
                    boatCamOn: false, freeCamOrPhotoOn: true, cameraFarFromHead: false),
                    "free-cam / photo mode must stay hidden while camera is still at head");

                assert(CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: true, loading: false, hasBody: true,
                    boatCamOn: false, freeCamOrPhotoOn: true, cameraFarFromHead: true),
                    "free-cam / photo mode should show local avatar once camera moves clear of head");

                assert(!CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: false, loading: false, hasBody: true,
                    boatCamOn: true, freeCamOrPhotoOn: true, cameraFarFromHead: true),
                    "main menu (not playing) must hide local avatar");

                assert(!CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: true, loading: true, hasBody: true,
                    boatCamOn: true, freeCamOrPhotoOn: true, cameraFarFromHead: true),
                    "loading screen must hide local avatar");

                assert(!CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(
                    playing: true, loading: false, hasBody: false,
                    boatCamOn: true, freeCamOrPhotoOn: true, cameraFarFromHead: true),
                    "missing playerObserver body must hide local avatar");
            });

            test("Local avatar first-person shadows follow camera, quality, loading and player lifetime", () =>
            {
                CoopSettingsLogic.LocalAvatarView View(bool playing = true, bool loading = false, bool body = true,
                    bool boat = false, bool photo = false, bool far = false, bool shadows = true) =>
                    CoopSettingsLogic.ResolveLocalAvatarView(playing, loading, body, boat, photo, far, shadows);
                var shadow = CoopSettingsLogic.LocalAvatarView.ShadowOnly;
                var visible = CoopSettingsLogic.LocalAvatarView.Visible;
                var hidden = CoopSettingsLogic.LocalAvatarView.Hidden;
                assert(View() == shadow && View(photo: true) == shadow, "first person and near photo camera cast only");
                assert(View(photo: true, far: true) == visible && View(boat: true, shadows: false) == visible,
                    "detached views draw the sailor regardless of the shadow setting");
                assert(View(shadows: false) == hidden && View(playing: false, boat: true) == hidden &&
                    View(loading: true, boat: true) == hidden && View(body: false) == hidden,
                    "no shadow rig when disabled, loading, in menus or missing the body");
            });

            test("A remote avatar around the camera hides its body with hysteresis", () =>
            {
                assert(CoopSettingsLogic.CameraInsideAvatar(false, 0f) && CoopSettingsLogic.CameraInsideAvatar(false, 0.44f),
                    "a guest who starts on the host must not cover the view");
                assert(!CoopSettingsLogic.CameraInsideAvatar(false, 0.5f) && CoopSettingsLogic.CameraInsideAvatar(true, 0.5f),
                    "no flicker between the two distances");
                assert(!CoopSettingsLogic.CameraInsideAvatar(true, 0.6f) && !CoopSettingsLogic.CameraInsideAvatar(false, 2f),
                    "a player standing next to you stays visible");
            });

            test("NpcAppearance.NormalizeNpcSelection migrates legacy bundle/malformed selections to npc:auto and OutfitStore enforces valid outfit keys", () =>
            {
                assert(NpcAppearance.NormalizeNpcSelection(null) == NpcAppearance.AutoKey, "null should normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("   ") == NpcAppearance.AutoKey, "whitespace should normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("avatar.bundle") == NpcAppearance.AutoKey, "legacy avatar.bundle should migrate to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("avatar_pirate.bundle") == NpcAppearance.AutoKey, "custom .bundle should migrate to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("npc:") == NpcAppearance.AutoKey, "bare 'npc:' must normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("npc:custom") == NpcAppearance.AutoKey, "malformed 'npc:custom' without pipe must normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("npc:auto:1234") == NpcAppearance.AutoKey, "malformed 'npc:auto:1234' with colon must normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("npc:PortDude_Aestrin") == NpcAppearance.AutoKey, "legacy key without '|parts' must normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("npc:NPC East| , ") == NpcAppearance.AutoKey, "legacy key with empty parts list must normalize to npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection("npc:auto|0123456789abcdef") == "npc:auto|0123456789abcdef", "seeded npc:auto key must stay intact");
                assert(NpcAppearance.NormalizeNpcSelection("npc:custom|gender=2;torso=5") == "npc:custom|gender=2;torso=5", "custom npc key must stay intact");
                const string validLegacy = "npc:NPC East|Chr_Head_Male_00,Chr_Torso_Male_14";
                assert(NpcAppearance.IsLegacyNpcKey(validLegacy) &&
                       NpcAppearance.NormalizeNpcSelection(validLegacy) == validLegacy,
                    "valid captured world NPC key must stay intact");

                string oversizedNonNpc = "avatar_" + new string('x', NpcAppearance.MaxAvatarKeyChars + 10) + ".bundle";
                assert(NpcAppearance.SanitizeSelection(oversizedNonNpc) == "",
                    "oversized non-NPC key must sanitize to empty string rather than npc:auto");
                assert(NpcAppearance.NormalizeNpcSelection(oversizedNonNpc) == NpcAppearance.AutoKey,
                    "oversized non-NPC key must still normalize to npc:auto for avatar selection");

                var peers = new Dictionary<uint, string>
                {
                    { 1u, "avatar.bundle" },
                    { 2u, "avatar2.bundle" },
                };
                NpcAppearance.ResolvePeerAppearance(1u, "avatar.bundle", peers,
                    out NpcAppearance resolved1, out bool isLegacy1, out _, out string sig1);
                NpcAppearance.ResolvePeerAppearance(2u, "avatar2.bundle", peers,
                    out NpcAppearance resolved2, out bool isLegacy2, out _, out string sig2);
                assert(!isLegacy1 && resolved1 != null && sig1.StartsWith("auto:", StringComparison.Ordinal),
                    "legacy bundle selection on peer 1 must resolve as modular auto sailor");
                assert(!isLegacy2 && resolved2 != null && sig2.StartsWith("auto:", StringComparison.Ordinal) && sig1 != sig2,
                    "two peers migrating from bundle keys must differentiate instead of colliding");

                var store = new AvatarOutfitStore();
                assert(!store.Upsert("Legacy Bundle", "avatar.bundle", out _),
                    "AvatarOutfitStore.Upsert must reject non-NPC bundle keys");
                assert(!store.Upsert("Oversized Bundle", oversizedNonNpc, out _),
                    "AvatarOutfitStore.Upsert must reject oversized non-NPC keys");
                assert(!store.Upsert("Auto Bare", "npc:auto", out _) &&
                       !store.Upsert("Auto Seeded", "npc:auto|0123456789abcdef", out _),
                    "AvatarOutfitStore.Upsert must reject npc:auto keys");
                assert(store.Upsert("World Sailor", validLegacy, out _),
                    "AvatarOutfitStore.Upsert must accept valid world NPC keys");

                string outfitsPath = Path.Combine(tempDir, "outfits_oversized_non_npc.txt");
                string rawGarbageLine = "NotAnOutfit\t" + oversizedNonNpc;
                File.WriteAllText(outfitsPath, rawGarbageLine + "\r\nValid\tnpc:custom|gender=1;torso=3\r\n", Encoding.UTF8);
                var loaded = new AvatarOutfitStore();
                loaded.Load(outfitsPath);
                assert(loaded.Outfits.Count == 1 && loaded.Outfits[0].Name == "Valid",
                    "oversized non-NPC line in outfits.txt must not load as an npc:auto outfit");
                loaded.Save(outfitsPath);
                string savedText = File.ReadAllText(outfitsPath, Encoding.UTF8);
                assert(savedText.Contains(rawGarbageLine),
                    "unrecognized oversized line in outfits.txt must be preserved verbatim");
            });

            test("AvatarSelectLayout scales proportionally for 1080p, 1440p, ultrawide and 4K and clamps small windows", () =>
            {
                var hd = AvatarSelectLayout.Compute(1280, 720);
                assert(Math.Abs(hd.Scale - 1f) < 0.001f &&
                       Math.Abs(hd.WindowWidth - 760f) < 0.5f &&
                       Math.Abs(hd.WindowHeight - 520f) < 0.5f &&
                       Math.Abs(hd.LeftColumnWidth - 266f) < 0.5f,
                    "720p must preserve base 760x520 Character Studio metrics");

                var fhd = AvatarSelectLayout.Compute(1920, 1080);
                assert(Math.Abs(fhd.Scale - 1.5f) < 0.001f &&
                       Math.Abs(fhd.WindowWidth - 1140f) < 0.5f &&
                       Math.Abs(fhd.WindowHeight - 780f) < 0.5f &&
                       Math.Abs(fhd.LeftColumnWidth - 399f) < 0.5f,
                    "1080p must scale 1.5x to 1140x780");

                var qhd = AvatarSelectLayout.Compute(2560, 1440);
                assert(Math.Abs(qhd.Scale - 2f) < 0.001f &&
                       Math.Abs(qhd.WindowWidth - 1520f) < 0.5f &&
                       Math.Abs(qhd.WindowHeight - 1040f) < 0.5f &&
                       Math.Abs(qhd.LeftColumnWidth - 532f) < 0.5f,
                    "1440p must scale 2.0x to 1520x1040");

                var uw = AvatarSelectLayout.Compute(3440, 1440);
                assert(Math.Abs(uw.Scale - 2f) < 0.001f &&
                       Math.Abs(uw.WindowWidth - 1520f) < 0.5f &&
                       Math.Abs(uw.WindowHeight - 1040f) < 0.5f &&
                       uw.WindowX > 900f && uw.WindowY > 150f,
                    "3440x1440 ultrawide must stay height-bounded at 2.0x and centered");

                var uhd = AvatarSelectLayout.Compute(3840, 2160);
                assert(Math.Abs(uhd.Scale - 3f) < 0.001f &&
                       Math.Abs(uhd.WindowWidth - 2280f) < 0.5f &&
                       Math.Abs(uhd.WindowHeight - 1560f) < 0.5f &&
                       Math.Abs(uhd.LeftColumnWidth - 798f) < 0.5f,
                    "4K must scale 3.0x to 2280x1560");

                var small = AvatarSelectLayout.Compute(640, 480);
                assert(Math.Abs(small.Scale - 1f) < 0.001f &&
                       small.WindowWidth <= 616f && small.WindowHeight <= 456f &&
                       small.LeftColumnWidth < small.WindowWidth * 0.45f,
                    "640x480 must stay at 1.0x and clamp cleanly inside screen margins");

                assert(AvatarSelectLayout.ScaleInt(12, uhd.Scale) == 36 &&
                       AvatarSelectLayout.ScaleInt(1, 0.1f) == 1,
                    "ScaleInt must scale font/padding sizes cleanly with minimum 1");
            });
        }
    }
}
