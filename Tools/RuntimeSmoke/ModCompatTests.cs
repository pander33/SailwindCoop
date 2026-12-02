using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class ModCompatTests
{
    private static TarpRecordView Tarp(int ship, float wear, float x, float[] turn = null) => new TarpRecordView
    {
        Ship = ship,
        Wear = wear,
        Corners = new[] { x, 0f, 0f, x + 2f, 0f, 0f, x + 2f, 0f, 2f },
        Turns = turn ?? new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f },
    };

    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Climate join requires every shared setting to match", () =>
        {
            var host = new List<ModSetting>();
            var guest = new List<ModSetting>();
            foreach (var rule in ModCatalog.SimulationSettings)
            {
                if (rule.Guid != ModCatalog.ClimateGuid) continue;
                host.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "40" });
                guest.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "40" });
            }
            assert(host.Count > 0 && ModCatalog.ClimateSettingsProblem(host, guest) == null, "matching settings refused");
            guest[0].Value = "50";
            string problem = ModCatalog.ClimateSettingsProblem(host, guest);
            assert(problem.Contains(guest[0].Key) && problem.Contains("40"), "setting mismatch was not explained");
            guest.RemoveAt(0);
            assert(ModCatalog.ClimateSettingsProblem(host, guest).Contains("Could not read"), "a missing setting was accepted");
        });

        test("world join registry detects conflicting item slots and carries required boat bundles", () =>
        {
            var manifest = new JoinWorldManifest();
            var hostHash = new byte[JoinWorldManifest.PrefabHashBytes];
            var conflictingHash = (byte[])hostHash.Clone();
            conflictingHash[0] = 73;
            manifest.Prefabs.Add(300, new JoinWorldManifest.PrefabIdentity("guest lantern pole", hostHash));
            manifest.Boats.Add(160, new JoinWorldManifest.BoatRequirement("1.2.0", new byte[JoinWorldManifest.BundleHashBytes]));
            manifest.TerraWorld = new byte[] { 50, 41, 12 };
            var remote = JoinWorldManifest.Decode(manifest.Encode());

            assert(remote.Boats[160].Version == "1.2.0" && remote.Boats[160].Hash.Length == JoinWorldManifest.BundleHashBytes,
                "the required boat lost its plugin version or bundle identity");
            assert(ModCatalog.Equal(remote.TerraWorld, manifest.TerraWorld), "the Terra Incognita descriptor changed on the wire");
            assert(remote.ItemProblem(300, new JoinWorldManifest.PrefabIdentity("localized display name", hostHash)) == null,
                "a different display label was considered a different prefab");
            string collision = remote.ItemProblem(300, new JoinWorldManifest.PrefabIdentity("decorated shelf", conflictingHash));
            assert(collision.Contains("300") && collision.Contains("guest lantern pole") && collision.Contains("decorated shelf"),
                "the same slot's two different prefabs did not produce both diagnostic names");
            assert(remote.ItemProblem(300, null).Contains("missing here"), "an absent shared prefab was accepted");
            assert(remote.ItemProblem(301, null).Contains("missing on the host"), "a stale host save's item index was accepted");
        });

        test("world join registry rejects truncated, duplicate and trailing records", () =>
        {
            var manifest = new JoinWorldManifest();
            var prefab = new JoinWorldManifest.PrefabIdentity("mug", new byte[JoinWorldManifest.PrefabHashBytes]);
            manifest.Prefabs.Add(300, prefab);
            manifest.Prefabs.Add(301, prefab);
            var complete = manifest.Encode();
            for (int length = 0; length < complete.Length; length++)
            {
                var truncated = new byte[length];
                Array.Copy(complete, truncated, length);
                assert(!CanReadWorldManifest(truncated), "a truncated manifest was accepted at byte " + length);
            }

            var duplicate = (byte[])complete.Clone();
            const int firstIndex = sizeof(byte) + sizeof(ushort);
            int recordLength = sizeof(int) + JoinWorldManifest.PrefabHashBytes + sizeof(byte) + "mug".Length;
            Array.Copy(complete, firstIndex, duplicate, firstIndex + recordLength, sizeof(int));
            assert(!CanReadWorldManifest(duplicate), "a duplicate item index was accepted");
            Array.Resize(ref complete, complete.Length + 1);
            assert(!CanReadWorldManifest(complete), "trailing garbage was accepted");
            assert(!CanReadWorldManifest(new byte[JoinWorldManifest.MaxBytes + 1]), "an oversized manifest was accepted");
        });

        test("tarp snapshots match order-free within tolerance and treat q and -q alike", () =>
        {
            var a = new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5f) };
            var b = new List<TarpRecordView> { Tarp(40, 21.5f, 5.03f), Tarp(-1, 10f, 0.01f) };
            assert(TarpSnapshotMath.SameSet(a, b), "reordered tarps with float noise did not match");

            var flipped = Tarp(-1, 10f, 0f, new[] { 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f });
            assert(TarpSnapshotMath.SameRecord(Tarp(-1, 10f, 0f), flipped), "negated quaternion treated as a different turn");

            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f) }), "missing tarp matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(50, 20f, 5f) }), "other ship matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5.2f) }), "moved corner matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 25f, 5f) }), "repaired tarp matched");
            assert(!TarpSnapshotMath.SameSet(new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(-1, 10f, 0f) },
                new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5f) }), "one record matched twice");
            var nan = Tarp(-1, 10f, 0f); nan.Corners[0] = float.NaN;
            assert(!TarpSnapshotMath.SameRecord(nan, nan), "NaN corner matched");
            assert(TarpSnapshotMath.SameSet(new List<TarpRecordView>(), null), "two empty tarp sets differ");
        });

        test("tarp payload cap counts UTF-8 bytes, not characters", () =>
        {
            assert(TarpSnapshotMath.FitsPayload(null, 10) && TarpSnapshotMath.FitsPayload("0123456789", 10), "payload at the cap rejected");
            assert(!TarpSnapshotMath.FitsPayload("01234567890", 10), "payload over the cap accepted");
            assert(!TarpSnapshotMath.FitsPayload(new string('\u044f', 6), 10), "multi-byte payload measured in characters");
        });

        test("photo mode clock keeps running and rolls the day over at midnight", () =>
        {
            PhotoModeClock.Extrapolate(3, 10f, 11f, 0.01f, 100f, out int day, out float global, out float local);
            assert(day == 3 && Math.Abs(global - 11f) < 1e-4f && Math.Abs(local - 12f) < 1e-4f, "clock did not advance at the sampled rate");
            PhotoModeClock.Extrapolate(3, 23.5f, 23.9f, 0.01f, 100f, out day, out global, out local);
            assert(day == 4 && Math.Abs(global - 0.5f) < 1e-3f && Math.Abs(local - 0.9f) < 1e-3f, "midnight did not roll the day");
            PhotoModeClock.Extrapolate(3, 10f, 10f, -1f, 100f, out day, out global, out _);
            assert(day == 3 && global == 10f, "negative rate moved the clock back");
            PhotoModeClock.Extrapolate(3, 10f, 10f, float.NaN, 100f, out day, out global, out _);
            assert(day == 3 && global == 10f, "NaN rate corrupted the clock");

            assert(PhotoModeClock.SampleRate(23.9f, 0.1f, 20f, out float rate) && Math.Abs(rate - 0.01f) < 1e-4f, "midnight wrap broke the rate sample");
            assert(!PhotoModeClock.SampleRate(10f, 10.5f, 0.01f, out _), "too short a sample accepted");
            assert(!PhotoModeClock.SampleRate(10f, 5f, 10f, out _), "backwards scrub accepted as a rate");
        });
    }

    private static bool CanReadWorldManifest(byte[] bytes)
    {
        try { JoinWorldManifest.Decode(bytes); return true; }
        catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException) { return false; }
    }
}
