using System;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>Binary compatibility surface for the retired Classic save transfer.
    /// Both WorldServer shells load through ClientBootstrapSynthesizer, not these callbacks.</summary>
    public sealed class SaveTransferSync
    {
        public const int FastResumeRawSentinel = -1;
        public const int FastResumeRejectRawSentinel = -2;
        // Old local save readers still recognize this key and strip the host's session marker.
        public const string LiveHostSessionModKey = "SailwindCoop.LiveHostSession";
        public int CoopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;

        internal SaveTransferSync() { }
        public SaveTransferSync(CoopNet net) { }

        // Retain publicly compiled members without retaining a host socket, a save payload or
        // a way for retired frames to start a local game load or grant a join completion.
        public event Action<bool> OnSaveLoaded { add { } remove { } }
        public Action OnFastResumeCompleted;
        public Action OnFastReconnectFallbackRequired;
        public Func<bool> CanCompleteFastResume;
        public bool Failed => false;
        public bool Receiving => false;
        public bool CheckingWorldCompatibility => false;
        public float Progress => 0f;
        public void OnBegin(SaveSnapshotBeginMsg msg) { }
        public void OnChunk(SaveSnapshotChunkMsg msg) { }
        public void OnEnd(SaveSnapshotEndMsg msg) { }

        internal bool LoadingHostWorld => false;
        internal bool LoadingHostCopyFor(int slot) => false;
        internal bool DiscardLoadedWorld { get; set; }
        internal bool ProtectLocalSlot => DiscardLoadedWorld;
        public void Reset()
        {
            // Preserve cleanup of a native compatibility load, but never clear the separate
            // Dedicated stage, change SaveSlots.currentSlot, or discard a retained scene.
            if (!GameState.currentlyLoading) TerraIncognitaCompat.EndGuestLoad();
        }

        /// <summary>True while <c>SaveLoadManager.DoSaveGame</c> is mid-write (its private <c>busy</c> flag).
        /// Used by native transitions that must not interrupt a local save.</summary>
        public static bool HostSaveBusy()
        {
            try
            {
                var slm = SaveLoadManager.instance;
                if (slm == null) return false;
                var f = typeof(SaveLoadManager).GetField("busy", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) return (bool)f.GetValue(slm);
            }
            catch { }
            return false;
        }
    }
}
