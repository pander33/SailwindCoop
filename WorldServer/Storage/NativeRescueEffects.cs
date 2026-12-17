using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal enum RescueWalletAccount : byte { Personal = 1, PersonalReserve = 2 }

    /// <summary>
    /// Surveyed Sailwind 1.0.2 recovery consequences. This is a staged WAL-only policy;
    /// no network message can call it. Resolve incident and destination server-side before capture.
    /// </summary>
    internal sealed class NativeRescueEffects
    {
        internal const int CurrencyCount = 4;
        internal readonly RescueWalletAccount Account;
        internal readonly byte Percentage;
        private readonly int[] _before;
        private readonly int[] _after;

        private NativeRescueEffects(RescueWalletAccount account, byte percentage, int[] before, int[] after)
        {
            Account = account;
            Percentage = percentage;
            _before = before;
            _after = after;
            ValidateValues();
        }

        internal static byte PercentageFor(Vector3 incidentReal, Vector3 nativeRecoveryPortReal)
        {
            // Assembly-CSharp 218c0960: Recovery.GetRecoveryPercentageCost compares a
            // single-precision 3D Vector3.Distance (observer, RecoveryPort) strictly below each bound.
            if (!WorldServerHost.IsFinite(incidentReal) || !WorldServerHost.IsFinite(nativeRecoveryPortReal))
                throw new InvalidDataException("A recovery distance needs two finite positions.");
            float dx = incidentReal.x - nativeRecoveryPortReal.x;
            float dy = incidentReal.y - nativeRecoveryPortReal.y;
            float dz = incidentReal.z - nativeRecoveryPortReal.z;
            float squared = dx * dx + dy * dy + dz * dz;
            if (float.IsInfinity(squared) || float.IsNaN(squared))
                throw new InvalidDataException("Recovery distance exceeds representable world bounds.");
            float meters = (float)Math.Sqrt(squared);
            return meters < 5000f ? (byte)5 : meters < 30000f ? (byte)10 : meters < 70000f ? (byte)15 : (byte)20;
        }

        internal static int DebitFor(int balance, byte percentage, RescueWalletAccount account)
        {
            if (percentage != 5 && percentage != 10 && percentage != 15 && percentage != 20)
                throw new InvalidDataException("Unknown native recovery percentage.");
            if (account == RescueWalletAccount.PersonalReserve)
                balance = Math.Max(0, balance); // Dedicated's MoveFeeToOwn never charges the crew treasury.
            else if (account != RescueWalletAccount.Personal)
                throw new InvalidDataException("Unknown native recovery wallet account.");
            // Unity Mathf.RoundToInt rounds midpoint to even after the float multiplication.
            float percentageCost = percentage * 0.01f;
            float charge = balance * percentageCost;
            return RoundNativeCharge(charge);
        }

        internal static int RoundNativeCharge(float charge)
            => checked((int)Math.Round((double)charge, MidpointRounding.ToEven));

        internal static NativeRescueEffects Capture(EconomyEngine economy, PlayerRecord actor, Vector3 incidentReal, Vector3 nativeRecoveryPortReal)
        {
            if (economy == null || actor == null)
                throw new InvalidDataException("A recovery requires the current canonical player and wallet.");
            economy.ResolveActiveWallet(actor, out CrewRecord sharedCrew);
            RescueWalletAccount account = sharedCrew != null ? RescueWalletAccount.PersonalReserve : RescueWalletAccount.Personal;
            int[] wallet = ResolveAccount(actor, account);
            byte percentage = PercentageFor(incidentReal, nativeRecoveryPortReal);
            var prior = (int[])wallet.Clone();
            var after = new int[CurrencyCount];
            for (int i = 0; i < after.Length; i++)
                after[i] = checked(prior[i] - DebitFor(prior[i], percentage, account));
            return new NativeRescueEffects(account, percentage, prior, after);
        }

        internal void ValidateAccount(PlayerRecord actor)
        {
            int[] wallet = ResolveAccount(actor, Account);
            for (int i = 0; i < CurrencyCount; i++)
                if (wallet[i] != _before[i])
                    throw new InvalidDataException("The exact recovery wallet has changed before apply or replay.");
        }

        internal void Apply(PlayerRecord actor)
        {
            // The account identity is part of the accepted facts. Never look up the current
            // crew or run pricing again after restart.
            Array.Copy(_after, ResolveAccount(actor, Account), CurrencyCount);
            actor.Food = actor.FoodDebt = actor.Water = actor.Sleep = actor.SleepDebt =
                actor.Vitamins = actor.Protein = 100f;
        }

        internal void WriteFacts(BinaryWriter writer)
        {
            writer.Write((byte)Account);
            writer.Write(Percentage);
            for (int i = 0; i < CurrencyCount; i++) writer.Write(_before[i]);
            for (int i = 0; i < CurrencyCount; i++) writer.Write(_after[i]);
        }

        internal static NativeRescueEffects ReadFacts(BinaryReader reader)
        {
            var account = (RescueWalletAccount)reader.ReadByte();
            byte percentage = reader.ReadByte();
            var before = new int[CurrencyCount];
            var after = new int[CurrencyCount];
            for (int i = 0; i < CurrencyCount; i++) before[i] = reader.ReadInt32();
            for (int i = 0; i < CurrencyCount; i++) after[i] = reader.ReadInt32();
            return new NativeRescueEffects(account, percentage, before, after);
        }

        internal void WriteResult(BinaryWriter writer)
        {
            writer.Write((byte)Account);
            writer.Write(Percentage);
            for (int i = 0; i < CurrencyCount; i++) writer.Write(_before[i] - _after[i]);
            for (int i = 0; i < CurrencyCount; i++) writer.Write(_after[i]);
        }

        private void ValidateValues()
        {
            for (int i = 0; i < CurrencyCount; i++)
                if (_after[i] != (long)_before[i] - DebitFor(_before[i], Percentage, Account))
                    throw new InvalidDataException("Native recovery balance does not match the fixed fee rule.");
        }

        private static int[] ResolveAccount(PlayerRecord actor, RescueWalletAccount account)
        {
            int[] wallet = account == RescueWalletAccount.Personal ? actor?.Currencies :
                account == RescueWalletAccount.PersonalReserve ? actor?.PersonalReserve : null;
            if (wallet == null || wallet.Length != CurrencyCount)
                throw new InvalidDataException("Invalid canonical recovery wallet account.");
            return wallet;
        }
    }
}
