using System;
using System.IO;
using System.Globalization;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestDurableNativeRescueEffects(string tempRoot)
    {
        foreach (var sample in new[]
        {
            (Meters: 4999.999f, Rate: 5), (Meters: 5000f, Rate: 10), (Meters: 5000.001f, Rate: 10),
            (Meters: 29999.99f, Rate: 10), (Meters: 30000f, Rate: 15), (Meters: 30000.01f, Rate: 15),
            (Meters: 69999.9f, Rate: 15), (Meters: 70000f, Rate: 20), (Meters: 70000.1f, Rate: 20),
        })
            Assert(NativeRescueEffects.PercentageFor(new Vector3(0f, sample.Meters, 0f), Vector3.zero) == sample.Rate,
                "three-dimensional threshold at " + sample.Meters);
        Assert(NativeRescueEffects.RoundNativeCharge(2.5f) == 2 && NativeRescueEffects.RoundNativeCharge(3.5f) == 4 &&
               NativeRescueEffects.DebitFor(50, 5, RescueWalletAccount.Personal) == 2 &&
               NativeRescueEffects.DebitFor(70, 5, RescueWalletAccount.PersonalReserve) == 3 &&
               NativeRescueEffects.DebitFor(-50, 5, RescueWalletAccount.Personal) == -2 &&
               NativeRescueEffects.DebitFor(-50, 5, RescueWalletAccount.PersonalReserve) == 0 &&
               NativeRescueEffects.DebitFor(int.MaxValue, 20, RescueWalletAccount.PersonalReserve) == 429496704,
            "banker's rounding and signed native balance, but no credit from a shared player's negative reserve");

        var features = DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1;
        string world = Path.Combine(tempRoot, "durable-rescue-native-effects");
        string worldId = "durable-rescue-native-effects";
        var snapshot = WorldDatabase.CreateDefault(worldId);
        snapshot.InitializeDurableCommandWorld(features);
        Guid actorId = Guid.NewGuid(), otherId = Guid.NewGuid(), crewId = Guid.NewGuid(), ticket = Guid.NewGuid();
        var crew = new CrewRecord
        {
            CrewId = crewId, LeaderPlayerId = otherId, IsExplicitTeam = true,
            UseSharedTreasury = true, Treasury = new[] { 811, 812, 813, 814 },
        };
        crew.MemberPlayerIds.Add(actorId);
        crew.MemberPlayerIds.Add(otherId);
        snapshot.Crews.Add(crewId, crew);
        var actor = new PlayerRecord
        {
            PlayerId = actorId, CrewId = crewId, SupportPos = new Vector3(1f, 3f, 5f),
            PersonalReserve = new[] { 50, 70, 10, 123 }, Currencies = new[] { 901, 902, 903, 904 },
            Food = 1f, FoodDebt = 2f, Water = 3f, Sleep = 4f, SleepDebt = 5f, Vitamins = 6f, Protein = 7f,
            Alcohol = 8f, Tobacco = 9f,
        };
        snapshot.Players.Add(actorId, actor);
        snapshot.Players.Add(otherId, new PlayerRecord
        { PlayerId = otherId, CrewId = crewId, Water = 55f, PersonalReserve = new[] { 65, 75, 85, 95 } });
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(features);
            seed.WriteCheckpoint(snapshot, Array.Empty<OperationReceiptRecord>());
        }

        Assert(WorldPortCatalog.TryGetPort(0, out var port), "fixture port exists");
        Vector3 surveyedShore;
        Quaternion surveyedRotation;
        using (var csv = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("SailwindCoop.Smoke.VanillaRecoveryPorts")))
        {
            var rows = csv.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .Select(line => line.Split(',')).ToDictionary(fields => int.Parse(fields[0], CultureInfo.InvariantCulture));
            Assert(rows.Count == 30 && !rows.ContainsKey(24) && !rows.ContainsKey(33),
                "only enabled, directly linked recovery nodes; no fabricated On'na or Saffron fallback");
            string[] goldRock = rows[0];
            float Part(int i) => float.Parse(goldRock[i], CultureInfo.InvariantCulture);
            surveyedShore = new Vector3(Part(2), Part(3), Part(4));
            surveyedRotation = new Quaternion(Part(5), Part(6), Part(7), Part(8));
            Assert(goldRock[1] == "177713" && surveyedShore.y == 2.145f &&
                   NativeRescueEffects.PercentageFor(new Vector3(port.X + 4950f, surveyedShore.y, port.Z), surveyedShore) == 10,
                "a native recovery point differs enough from the market center to change the fee tier");
        }
        var shore = new RecoveryShorePlacement(port, surveyedShore);
        var cfg = new ServerConfig { WorldId = worldId, UseRealStarterWorld = false };
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ulong committed;
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(world, new NullTransport(), cfg); });
        using (var host = new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            Assert(!host.DurableRescueAvailable && host.Database.RequiredDurableFeatures == features,
                "the effects reader is installed, but the provisional movement endpoint cannot write here");
            var live = host.Database.Players[actorId];
            var facts = DurableRescueFacts.CaptureNative(host.Economy, host.Database, live, shore, surveyedRotation,
                shore.RealPos + new Vector3(4000f, 0f, 0f), vessel: null, DurableRescueOutcome.ShoreOnly);
            Assert(facts.Effects.Account == RescueWalletAccount.PersonalReserve && facts.Effects.Percentage == 5,
                "capture exact personal reserve even when the displayed wallet is the treasury");
            var movementOnly = DurableRescueFacts.Capture(host.Database, live, shore, vessel: null, DurableRescueOutcome.ShoreOnly);
            var wal = new RescueWal(host.WalTx);
            bool rejectedMovementOnly = false;
            try { wal.Commit(actorId, ticket, utc, movementOnly); }
            catch (InvalidDataException) { rejectedMovementOnly = true; }
            Assert(rejectedMovementOnly && host.Database.LastOperationId == host.Wal.LastOperationId,
                "version 1 can't leak a free recovery into a world requiring version 2");
            live.PersonalReserve[0]++;
            bool rejectedStale = false;
            try { wal.Commit(actorId, ticket, utc, facts); }
            catch (InvalidDataException) { rejectedStale = true; }
            live.PersonalReserve[0]--;
            Assert(rejectedStale && live.Water == 3f && live.SupportPos != shore.RealPos, "stale wallet must reject before any append");
            ulong cut = host.Database.LastOperationId;
            committed = cut + 1;
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination after atomic recovery flush");
            ExpectWalFence(() => wal.Commit(actorId, ticket, utc, facts));
            Assert(host.Database.LastOperationId == cut && live.PersonalReserve.SequenceEqual(new[] { 50, 70, 10, 123 }) &&
                   live.Water == 3f && live.SupportPos != shore.RealPos, "no live projection after an uncertain durability boundary");
            host.SimulateCrashDispose();
        }
        string movementReader = Environment.GetEnvironmentVariable("SAILWIND_WST8_MOVEMENT_BASELINE_DLL");
        if (!string.IsNullOrWhiteSpace(movementReader))
        {
            AssertOldServerRefuses(movementReader, world);
            Console.WriteLine("Verified movement-only ab569edf refuses native-effects world without changes.");
        }
        using (var resumed = new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            actor = resumed.Database.Players[actorId];
            var other = resumed.Database.Players[otherId];
            Assert(resumed.Database.LastOperationId == committed && actor.SupportPos == shore.RealPos &&
                   actor.SupportRot.Equals(surveyedRotation) && actor.PersonalReserve.SequenceEqual(new[] { 48, 67, 10, 117 }) &&
                   actor.Currencies.SequenceEqual(new[] { 901, 902, 903, 904 }) &&
                   resumed.Database.Crews[crewId].Treasury.SequenceEqual(new[] { 811, 812, 813, 814 }) &&
                   other.Water == 55f && other.PersonalReserve.SequenceEqual(new[] { 65, 75, 85, 95 }),
                "replay applies one exact move and charges only the accepted reserve");
            Assert(new[] { actor.Food, actor.FoodDebt, actor.Water, actor.Sleep, actor.SleepDebt, actor.Vitamins, actor.Protein }
                       .All(value => value == 100f) && actor.Alcohol == 8f && actor.Tobacco == 9f,
                "replay resets exactly seven native needs, preserving unrelated values");
            Assert(resumed.WalTx.TryGetCachedReceipt(actorId, ticket, utc, out var receipt) &&
                   receipt.OperationId == committed && receipt.ResultPayload[0] == RescueWal.NativeEffectsVersion &&
                   !resumed.WalTx.TryGetCachedReceipt(otherId, ticket, utc, out _),
                "restore exact version 2 receipt only for the durable actor");
            resumed.WriteEmbeddedCheckpoint();
        }
        using (var reopened = new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
            Assert(reopened.Database.Players[actorId].PersonalReserve.SequenceEqual(new[] { 48, 67, 10, 117 }) &&
                   reopened.WalTx.TryGetCachedReceipt(actorId, ticket, utc, out var afterCheckpoint) &&
                   afterCheckpoint.OperationId == committed,
                "checkpoint reload preserves original receipt and no second debit");
    }
}
