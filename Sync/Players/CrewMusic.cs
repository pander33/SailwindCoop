using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class CrewMusic
    {
        private struct ActorPlayState
        {
            public CrewNoteKind Kind;
            public float StartedAt;
            public float StrikeUntil;
            public bool SustainedPlaying;
            public uint StrikeSeq;
        }

        private static readonly Dictionary<uint, ActorPlayState> ActorPlays = new Dictionary<uint, ActorPlayState>();
        private static uint _nextStrikeSeq;

        internal static bool SyncEnabled => VikingHornCompat.SyncEnabled || MusicModCompat.SyncEnabled;
        internal static CoopNet Net => CoopBehaviour.Instance?.Net;
        internal static bool Active => CoopBehaviour.Instance?.PlayingCoop == true;
        internal static float InstrumentVolume => Plugin.Cfg != null ? Mathf.Clamp01(Plugin.Cfg.CrewMusicVolume.Value) : 1f;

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
            RecordActorPlay(0u, kind, playing);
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
                if (packet.Actor == 0) return;
                Net.RelayExcept(packet, from, DeliveryMethod.ReliableOrdered);
            }
            else if (!SessionGateway.IsFromServerOrHost(Net, from))
            {
                return;
            }
            if (packet.Actor == 0 || packet.Actor == SessionGateway.LocalNetId(Net)) return;
            RecordActorPlay(packet.Actor, packet.Kind, packet.Playing);
            MusicModCompat.OnRemoteNote(packet);
        }

        private static void RecordActorPlay(uint actor, CrewNoteKind kind, bool playing)
        {
            float now = Time.unscaledTime;
            ActorPlays.TryGetValue(actor, out var st);
            st.Kind = kind;
            if (kind == CrewNoteKind.Strike)
            {
                if (playing)
                {
                    st.StartedAt = now;
                    st.StrikeUntil = now + 0.34f;
                    st.SustainedPlaying = false;
                    if (++_nextStrikeSeq == 0) ++_nextStrikeSeq;
                    st.StrikeSeq = _nextStrikeSeq;
                    ActorPlays[actor] = st;
                }
                else
                {
                    ActorPlays.Remove(actor);
                }
                return;
            }

            if (playing)
            {
                st.StartedAt = now;
                st.StrikeUntil = 0f;
                st.SustainedPlaying = true;
                ActorPlays[actor] = st;
            }
            else
            {
                ActorPlays.Remove(actor);
            }
        }

        internal static bool TryGetActorInstrument(uint netId, out byte param, out uint strikeSeq)
        {
            param = 0;
            strikeSeq = 0;
            if (!Active || !ActorPlays.TryGetValue(netId, out var st))
                return false;

            float now = Time.unscaledTime;
            if (now - st.StartedAt > 1.5f)
            {
                ShipItem held = netId == 0u ? ItemSync.Instance?.LocalHeldItem : ItemSync.Instance?.HeldItemOf(netId);
                if (held == null)
                {
                    ActorPlays.Remove(netId);
                    return false;
                }
            }

            if (st.Kind == CrewNoteKind.Strike)
            {
                if (now >= st.StrikeUntil)
                {
                    ActorPlays.Remove(netId);
                    return false;
                }
                param = 0;
                strikeSeq = st.StrikeSeq;
                return true;
            }

            if (!st.SustainedPlaying || now - st.StartedAt > 45f)
            {
                ActorPlays.Remove(netId);
                return false;
            }

            param = st.Kind == CrewNoteKind.Horn ? (byte)2 : (byte)1;
            strikeSeq = st.StrikeSeq;
            return true;
        }

        internal static void Tick()
        {
            VikingHornCompat.Tick();
            MusicModCompat.Tick();
        }

        internal static void ClearRemoteActor(uint actor)
        {
            if (actor == 0) return;
            ActorPlays.Remove(actor);
            try { MusicModCompat.ClearRemoteActor(actor); } catch { }
            try { VikingHornCompat.ClearRemoteActor(actor); } catch { }
        }

        internal static void Clear()
        {
            ActorPlays.Clear();
            ObserverMooringHands.ClearAll();
            VikingHornCompat.Reset();
            MusicModCompat.Reset();
        }
    }
}
