using System;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Ensures Voyage Recorder gets a deterministic GameId on guests joining a host whose save
    /// lacks one, so guest reconnects to the same co-op world keep writing under the same id.
    /// </summary>
    internal static class VoyageRecorderCompat
    {
        public const string Guid = "com.skeptic043.sailwind.voyagerecorder";

        public static bool Ready { get; private set; }

        private static CoopLog.Repeat _faults;

        public static void Install(Harmony harmony)
        {
            Ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info?.Instance == null)
                return;

            var loadModData = AccessTools.DeclaredMethod(typeof(SaveLoadManager), nameof(SaveLoadManager.LoadModData), Type.EmptyTypes);
            if (loadModData == null)
                throw new MissingMemberException("SaveLoadManager.LoadModData could not be found.");

            harmony.Patch(loadModData, postfix: new HarmonyMethod(typeof(VoyageRecorderCompat), nameof(AfterLoadModData)));
            Ready = true;
            Plugin.Logger.LogInfo("[VoyageRecorderCompat] Ready for Voyage Recorder " + info.Metadata.Version);
        }

        private static void AfterLoadModData()
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop == null) return;
                bool guestWorld = SessionGateway.IsGuestWorld(coop.Net);
                if (!guestWorld || GameState.modData == null) return;

                if (GameState.modData.TryGetValue(Guid, out string existing) && !string.IsNullOrWhiteSpace(existing))
                    return;
                string seed = null;
                if (GameState.modData.TryGetValue(DiceJournal.SaveKey, out string journalId) && !string.IsNullOrWhiteSpace(journalId))
                    seed = journalId;
                else if (coop.IsDedicatedActive && !string.IsNullOrWhiteSpace(coop.Dedicated?.WorldId))
                    seed = coop.Dedicated.WorldId;
                if (string.IsNullOrWhiteSpace(seed))
                    return;

                GameState.modData[Guid] = DeriveGameId(seed);
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[VoyageRecorderCompat] Could not derive guest GameId", e, ref _faults);
            }
        }

        internal static string DeriveGameId(string worldIdentity)
        {
            string normalized = (worldIdentity ?? "").Trim().ToLowerInvariant();
            byte[] input = Encoding.UTF8.GetBytes("SailwindCoop.VoyageRecorder:" + normalized);
            byte[] hash;
            using (var sha = SHA256.Create())
                hash = sha.ComputeHash(input);

            var sb = new StringBuilder(12);
            for (int i = 0; i < 6; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
