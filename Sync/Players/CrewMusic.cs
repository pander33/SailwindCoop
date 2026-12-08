using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class CrewMusic
    {
        internal static bool SyncEnabled => VikingHornCompat.SyncEnabled || MusicModCompat.SyncEnabled;
        internal static CoopNet Net => CoopBehaviour.Instance?.Net;
        internal static bool Active => CoopBehaviour.Instance?.PlayingCoop == true;
        internal static float InstrumentVolume => Plugin.Cfg != null ? UnityEngine.Mathf.Clamp01(Plugin.Cfg.CrewMusicVolume.Value) : 1f;

        internal static void Apply(Harmony harmony)
        {
            VikingHornCompat.Init();
            VikingHornCompat.ApplyPatches(harmony);
            MusicModCompat.Init();
            MusicModCompat.ApplyPatches(harmony);
        }

        internal static bool Send(ShipItem item, CrewNoteKind kind, int note, bool playing)
        {
            if (!Active || ItemSync.Instance == null || !ItemSync.Instance.TrySharedIdentity(item, out int id, out int prefab))
                return false;
            SessionGateway.Send(Net, new CrewNoteMsg
            {
                Kind = kind, Actor = SessionGateway.LocalNetId(Net), ItemInstanceId = id, PrefabIndex = prefab,
                Note = note, Playing = playing,
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        internal static void Receive(CrewNoteMsg packet, NetPeer from)
        {
            if (!Active) return;
            if (SessionGateway.IsP2PHost(Net))
            {
                packet.Actor = Net.PlayerNetIdForPeer(from);
                Net.RelayExcept(packet, from, DeliveryMethod.ReliableOrdered);
            }
            else if (!SessionGateway.IsFromServerOrHost(Net, from))
            {
                return;
            }
            if (packet.Actor != SessionGateway.LocalNetId(Net)) MusicModCompat.OnRemoteNote(packet);
        }

        internal static void Tick()
        {
            VikingHornCompat.Tick();
            MusicModCompat.Tick();
        }

        internal static void ClearRemoteActor(uint actor)
        {
            if (actor == 0) return;
            try { MusicModCompat.ClearRemoteActor(actor); } catch { }
            try { VikingHornCompat.ClearRemoteActor(actor); } catch { }
        }

        internal static void Clear()
        {
            VikingHornCompat.Reset();
            MusicModCompat.Reset();
        }
    }
}
