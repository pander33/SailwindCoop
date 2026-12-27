using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // A verified, genesis-only WST8 feature is in both the physical layout
    // and checkpoint provenance. The operational loose marker is only a
    // one-launch witness; deleting it cannot turn a checkpoint into LIVE.
    internal static class AdminLabFence
    {
        internal const string MarkerName = "admin-lab-session.v1";
        internal const string Refusal = "Disposable LAB worlds cannot be reopened, backed up, restored, or transferred into ordinary worlds.";
        internal static bool IsLab(DurableWorldFeatures features) => (features & DurableWorldFeatures.AdminLabV1) != 0;
        internal static bool IsLab(WorldDatabase db) => db != null && IsLab(db.RequiredDurableFeatures);
        internal static bool HasLooseMarker(string directory)
        {
            string path = Path.Combine(directory, MarkerName);
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
        internal static void RequireOrdinary(DurableWorldFeatures features)
        {
            if (IsLab(features)) throw new InvalidDataException(Refusal);
        }
        internal static void RequireOrdinary(string directory)
        {
            if (HasLooseMarker(directory)) throw new InvalidDataException(Refusal);
            if (CheckpointWriter.HasDurableCommandLayoutIn(directory))
                RequireOrdinary(DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(directory)));
        }
    }
}
