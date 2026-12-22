using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    /// <summary>How the current world treats one mod. The server decides; the mod author only declares needs.</summary>
    public enum ModWorldStatus : byte
    {
        /// <summary>The mod runs; players without it can still join.</summary>
        Optional = 0,
        /// <summary>The server requires the mod from everyone.</summary>
        Required = 1,
        /// <summary>The mod must not change shared state in this world.</summary>
        Inactive = 2,
    }

    /// <summary>Payloads of the Mod API v5 subtypes carried by <see cref="BubbleControlEnvelopeMsg"/>.</summary>
    internal static class ModScopeWire
    {
        /// <summary>Bit of <see cref="ModRegistrationRecord.Flags"/>: the mod replaces its built-in adapter.</summary>
        internal const uint SelfSyncedRegistration = 0x200u;

        /// <summary>Bit of <see cref="ModRegistrationRecord.Flags"/>, set by Sailwind Co-op itself: this client
        /// understands <see cref="ModWritePolicy.ScopeAuthorityOnly"/> and the subtypes 103-105.</summary>
        internal const uint ScopeAwareRegistration = 0x400u;
        /// <summary>Bit of <see cref="NegotiatedModApiEntry.NegotiatedFlags"/>: this server assigns responsibility.</summary>
        internal const uint ScopesNegotiated = 0x400u;

        internal const int MaxStatusRows = 128;
        private const int MaxGuidChars = 256; // The capability inventory limit, not the shorter Mod API one.

        internal static BubbleControlEnvelopeMsg WriteStatusList(IReadOnlyList<KeyValuePair<string, ModWorldStatus>> rows)
        {
            int count = Math.Min(rows?.Count ?? 0, MaxStatusRows);
            var w = new NetDataWriter();
            w.Put((byte)count);
            for (int i = 0; i < count; i++)
            {
                w.Put(rows[i].Key ?? "");
                w.Put((byte)rows[i].Value);
            }
            return Envelope(ModBubbleControlSubType.ModWorldStatusList, w);
        }

        internal static bool TryReadStatusList(byte[] payload, out KeyValuePair<string, ModWorldStatus>[] rows)
        {
            rows = Array.Empty<KeyValuePair<string, ModWorldStatus>>();
            if (payload == null) return false;
            try
            {
                var r = new NetDataReader(payload);
                int count = r.GetByte();
                if (count > MaxStatusRows) return false;
                var list = new KeyValuePair<string, ModWorldStatus>[count];
                for (int i = 0; i < count; i++)
                {
                    string guid = r.GetString(MaxGuidChars);
                    byte status = r.GetByte();
                    if (string.IsNullOrEmpty(guid) || guid.Length > MaxGuidChars || status > (byte)ModWorldStatus.Inactive)
                        return false;
                    list[i] = new KeyValuePair<string, ModWorldStatus>(guid, (ModWorldStatus)status);
                }
                if (!r.EndOfData) return false;
                rows = list;
                return true;
            }
            catch (Exception)
            {
                return false; // LiteNetLib reports a short buffer by throwing.
            }
        }

        internal static BubbleControlEnvelopeMsg WriteSceneRequest(uint modId, string sceneKey, float x, float y, float z, bool acquire)
        {
            var w = new NetDataWriter();
            w.Put(modId);
            w.Put(ModIdHasher.SanitizeSceneKey(sceneKey));
            w.Put(x);
            w.Put(y);
            w.Put(z);
            w.Put(acquire);
            return Envelope(ModBubbleControlSubType.SceneAuthorityRequest, w);
        }

        internal static bool TryReadSceneRequest(byte[] payload, out uint modId, out string sceneKey,
            out float x, out float y, out float z, out bool acquire)
        {
            modId = 0u; sceneKey = ""; x = y = z = 0f; acquire = false;
            if (payload == null) return false;
            try
            {
                var r = new NetDataReader(payload);
                modId = r.GetUInt();
                sceneKey = ModIdHasher.SanitizeSceneKey(r.GetString(ModIdHasher.MaxSceneKeyChars));
                x = r.GetFloat();
                y = r.GetFloat();
                z = r.GetFloat();
                acquire = r.GetBool();
                return r.EndOfData && modId != 0u && sceneKey.Length > 0 && IsValidCoord(x) && IsValidCoord(y) && IsValidCoord(z);
            }
            catch (Exception)
            {
                return false; // LiteNetLib reports a short buffer by throwing.
            }
        }

        internal static BubbleControlEnvelopeMsg WriteExecutorReady(uint modId, bool ready)
        {
            var w = new NetDataWriter();
            w.Put(modId);
            w.Put(ready);
            return Envelope(ModBubbleControlSubType.WorldExecutorReady, w);
        }

        internal static bool TryReadExecutorReady(byte[] payload, out uint modId, out bool ready)
        {
            modId = 0u; ready = false;
            if (payload == null || payload.Length != 5) return false;
            var r = new NetDataReader(payload);
            modId = r.GetUInt();
            ready = r.GetBool();
            return modId != 0u;
        }

        internal static BubbleControlEnvelopeMsg WriteAuthorityChanged(uint modId, ModStateScope scope, string sceneKey, bool granted)
        {
            var w = new NetDataWriter();
            w.Put(modId);
            w.Put((byte)scope);
            w.Put(sceneKey ?? "");
            w.Put(granted);
            return Envelope(ModBubbleControlSubType.ScopeAuthorityChanged, w);
        }

        internal static bool TryReadAuthorityChanged(byte[] payload, out uint modId, out ModStateScope scope, out string sceneKey, out bool granted)
        {
            modId = 0u; scope = ModStateScope.Global; sceneKey = ""; granted = false;
            if (payload == null) return false;
            try
            {
                var r = new NetDataReader(payload);
                modId = r.GetUInt();
                scope = (ModStateScope)r.GetByte();
                sceneKey = r.GetString(ModIdHasher.MaxSceneKeyChars);
                granted = r.GetBool();
                return r.EndOfData && (scope == ModStateScope.Global || scope == ModStateScope.Scene && sceneKey.Length > 0);
            }
            catch (Exception)
            {
                return false; // LiteNetLib reports a short buffer by throwing.
            }
        }

        /// <summary>Older clients drop a whole message over an unknown policy. They never write under it, so show it as read-only.</summary>
        internal static ModStateDeltaEntry ForClient(ModStateDeltaEntry entry, ModRegistrationRecord[] clientMods)
        {
            if (entry == null || entry.WritePolicy <= ModWritePolicy.ServerPluginOnly || IsScopeAware(clientMods, entry.ModId)) return entry;
            ModStateDeltaEntry copy = entry.Clone();
            copy.WritePolicy = ModWritePolicy.ServerPluginOnly;
            return copy;
        }

        internal static bool IsScopeAware(ModRegistrationRecord[] mods, uint modId) => mods != null &&
            Array.Exists(mods, m => m != null && m.ModId == modId && (m.Flags & ScopeAwareRegistration) != 0u);

        internal const float MaxCoordAbs = 1e7f;
        internal static bool IsValidCoord(float v) => !float.IsNaN(v) && !float.IsInfinity(v) && Math.Abs(v) <= MaxCoordAbs;

        private static BubbleControlEnvelopeMsg Envelope(ModBubbleControlSubType subType, NetDataWriter w) =>
            new BubbleControlEnvelopeMsg { SubType = (ushort)subType, Payload = w.CopyData() };
    }
}
