using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Immutable live prefab inventory captured on the main thread before unloading the
    // confirmed Solo scene. Bound to the exact post-save digest and launch attempt so
    // background staging never touches Unity or mixes requirements across saves/attempts.
    internal sealed class HostThisGamePrefabSnapshot
    {
        internal readonly string SourceDigest;
        internal readonly Guid HostAttempt;
        private readonly int[] _savedNonVanillaIds;
        private readonly ClientPrefabGroup[] _groups;
        private readonly ModCapabilityEntry[] _capabilities;
        private readonly string[] _legacyRequirements;

        private HostThisGamePrefabSnapshot(string sourceDigest, Guid hostAttempt, int[] savedNonVanillaIds,
            ClientPrefabGroup[] groups, ModCapabilityEntry[] capabilities, string[] legacyRequirements)
        {
            SourceDigest = sourceDigest;
            HostAttempt = hostAttempt;
            _savedNonVanillaIds = savedNonVanillaIds;
            _groups = groups;
            _capabilities = capabilities;
            _legacyRequirements = legacyRequirements;
        }

        internal int[] CopySavedNonVanillaIds() => (int[])_savedNonVanillaIds.Clone();
        internal ClientPrefabGroup[] CopyGroups() => HostedPrefabRequirementPlan.CloneGroups(_groups);
        internal ModCapabilityEntry[] CopyCapabilities() => HostedPrefabRequirementPlan.CloneCapabilities(_capabilities);
        internal string[] CopyLegacyRequirements() => (string[])_legacyRequirements.Clone();

        internal static HostThisGamePrefabSnapshot Create(SaveContainer source, string sourceDigest, Guid hostAttempt,
            ClientPrefabGroup[] groups, ModCapabilityEntry[] capabilities, string[] legacyRequirements)
        {
            if (source == null || string.IsNullOrWhiteSpace(sourceDigest) || hostAttempt == Guid.Empty)
                throw new InvalidDataException("Cannot capture local item mod requirements without a confirmed save and launch attempt.");
            var clonedGroups = HostedPrefabRequirementPlan.CloneGroups(groups);
            PrefabInventoryWire.Write(new NetDataWriter(), clonedGroups);
            var clonedCapabilities = HostedPrefabRequirementPlan.CloneCapabilities(capabilities);
            var clonedLegacy = legacyRequirements == null || legacyRequirements.Length == 0
                ? Array.Empty<string>()
                : (string[])legacyRequirements.Clone();
            var savedNonVanillaIds = HostedPrefabRequirementPlan.ExtractSavedNonVanillaIds(
                source.savedPrefabs?.Where(row => row != null).Select(row => row.prefabIndex));
            return new HostThisGamePrefabSnapshot(sourceDigest, hostAttempt, savedNonVanillaIds,
                clonedGroups, clonedCapabilities, clonedLegacy);
        }

        internal static HostThisGamePrefabSnapshot CaptureLive(SaveContainer source, string sourceDigest, Guid hostAttempt)
        {
            if (source == null || string.IsNullOrWhiteSpace(sourceDigest) || hostAttempt == Guid.Empty)
                throw new InvalidDataException("Cannot capture local item mod requirements without a confirmed save and launch attempt.");
            var groups = ClientPrefabScanner.Scan();
            var capabilities = DedicatedModCapabilities.CollectLocalCapabilities(null);
            var savedIds = (source.savedPrefabs ?? new List<SavePrefabData>())
                .Where(row => row != null).Select(row => row.prefabIndex).ToArray();
            string[] legacy = ModApi.ModApiRuntime.ImportedLegacyRequirements(savedIds, requireLive: true);
            return Create(source, sourceDigest, hostAttempt, groups, capabilities, legacy);
        }

        internal void RequireMatches(string sourceDigest, Guid hostAttempt, SaveContainer source = null)
        {
            if (!string.Equals(SourceDigest, sourceDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The selected slot changed after local item mod requirements were captured. Hosting stopped; the original save was not replaced.");
            if (hostAttempt != Guid.Empty && HostAttempt != hostAttempt)
                throw new InvalidDataException("The captured local item mod requirements do not belong to this host attempt. Hosting stopped; the original save was not replaced.");
            if (source != null)
            {
                var actual = HostedPrefabRequirementPlan.ExtractSavedNonVanillaIds(
                    source.savedPrefabs?.Where(row => row != null).Select(row => row.prefabIndex));
                if (!actual.SequenceEqual(_savedNonVanillaIds))
                    throw new InvalidDataException("The saved item list changed after local item mod requirements were captured. Hosting stopped; the original save was not replaced.");
            }
        }
    }

    // One immutable, local-only support anchor for the exact confirmed post-save bytes.
    // The only live scene fact needed is the native hull/body relation and actual embark parent;
    // the position and rotation themselves are derived from SaveObjectData, never a later frame.
    internal sealed class HostThisGameSourcePose
    {
        internal PlayerHomeSoloPin Home { get; set; } // populated synchronously before leaving the confirmed solo scene
        internal uint[] StockFishingHooks { get; set; } // exact post-save live rod IDs; never inferred from tag zero
        internal HostThisGamePrefabSnapshot Prefabs { get; set; } // immutable live prefab inventory captured before unload
        internal readonly string SourceDigest;
        internal readonly int VesselScene;
        internal readonly Vector3 Position;
        internal readonly Quaternion Rotation;
        internal readonly string SceneKey;
        internal readonly Vector3 HullOffsetInBody;
        internal readonly Quaternion HullRotationInBody;

        private HostThisGameSourcePose(string digest, int vesselScene, Vector3 position, Quaternion rotation, string sceneKey,
            Vector3 hullOffsetInBody, Quaternion hullRotationInBody)
        {
            SourceDigest = digest;
            VesselScene = vesselScene;
            Position = position;
            Rotation = rotation;
            SceneKey = sceneKey;
            HullOffsetInBody = hullOffsetInBody;
            HullRotationInBody = hullRotationInBody;
        }

        internal readonly struct NativeFrame
        {
            internal readonly int Scene;
            internal readonly Vector3 Offset;
            internal readonly Quaternion Rotation;
            internal NativeFrame(int scene, Vector3 offset, Quaternion rotation)
            { Scene = scene; Offset = offset; Rotation = rotation; }

            internal bool Matches(NativeFrame other)
            {
                if (Scene != other.Scene || (Offset - other.Offset).sqrMagnitude > .0001f) return false;
                float dot = Rotation.x * other.Rotation.x + Rotation.y * other.Rotation.y +
                    Rotation.z * other.Rotation.z + Rotation.w * other.Rotation.w;
                return Math.Abs(dot) > .9999f;
            }
        }

        internal static NativeFrame CaptureNativeFrame()
        {
            // GameState.currentBoat can lag when touching another embark trigger. The native
            // observer's parent chain is the actual attached frame; never choose a nearby boat.
            var embark = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            if (embark == null || embark.playerObserver == null)
                throw InvalidPose("Cannot determine the player's native support.");
            int scene = 0;
            Vector3 offset = Vector3.zero;
            Quaternion relative = Quaternion.identity;
            for (Transform cur = embark.playerObserver.parent; cur != null; cur = cur.parent)
            {
                ushort index = BoatLocator.IndexOf(cur);
                if (index == BoatLocator.NoBoat) continue;
                if (!BoatLocator.TryGetVesselRoot(index, out ushort root, out bool purchased) ||
                    !purchased || index != root)
                    throw InvalidPose("The player's current hull is not an owned, canonical Solo vessel.");
                var registry = SaveLoadManager.instance?.GetCurrentObjects();
                if (registry == null || root >= registry.Length || registry[root] == null ||
                    registry[root].sceneIndex != root)
                    throw InvalidPose("Cannot identify the player's saved vessel.");
                Transform body = BoatSync.ResolveSaveableBody(cur);
                if (body == null || registry[root].transform != body)
                    throw InvalidPose("Cannot verify the player's deck frame against its saveable body.");
                scene = root;
                var frame = BoatLocator.FindByIndex(root);
                offset = Quaternion.Inverse(body.rotation) * (frame.position - body.position);
                relative = Quaternion.Inverse(body.rotation) * frame.rotation;
                break;
            }
            if (scene == 0 && GameState.currentBoat != null)
                throw InvalidPose("The native embark state does not identify a supported vessel.");
            return new NativeFrame(scene, offset, relative);
        }

        // Pure projection, also used by detached tests. Native scene facts have already been
        // sampled while the approved Solo game is paused and loaded.
        internal static HostThisGameSourcePose FromSavedPose(SaveContainer source, string digest,
            int vesselScene, Vector3 hullOffsetInBody, Quaternion hullRotationInBody)
        {
            if (source?.savedObjects == null || string.IsNullOrEmpty(digest))
                throw InvalidPose("The saved player's pose is unavailable.");
            var rows = source.savedObjects.Where(o => o != null && o.sceneIndex == 0).ToArray();
            if (rows.Length != 1) throw InvalidPose("The selected save does not identify exactly one player pose.");
            Vector3 worldPos = rows[0].position;
            Quaternion worldRot = rows[0].rotation;
            if (!WorldServerHost.IsReasonablePos(worldPos) || worldPos == Vector3.zero || !ValidRotation(worldRot))
                throw InvalidPose("The saved player's pose is not valid.");
            string sceneKey = WorldPortCatalog.FindNearestPort(worldPos, out var port, out _)
                ? (port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh") : "AlAnkh";
            if (vesselScene == 0)
                return new HostThisGameSourcePose(digest, 0, worldPos, worldRot, sceneKey, Vector3.zero, Quaternion.identity);
            var boats = source.savedObjects.Where(o => o != null && o.sceneIndex == vesselScene && o.extraSetting).ToArray();
            if (boats.Length != 1 || !WorldServerHost.IsReasonablePos(boats[0].position) ||
                !ValidRotation(boats[0].rotation) || !WorldServerHost.IsFinite(hullOffsetInBody) ||
                !ValidRotation(hullRotationInBody))
                throw InvalidPose("The owner's support vessel is missing or ambiguous in the saved game.");
            Quaternion inverseBody = WorldPortCatalog.InverseOrIdentity(boats[0].rotation);
            Quaternion inverseHull = WorldPortCatalog.InverseOrIdentity(hullRotationInBody);
            Vector3 bodyLocal = inverseBody * (worldPos - (Vector3)boats[0].position);
            Vector3 position = inverseHull * (bodyLocal - hullOffsetInBody);
            Quaternion rotation = WorldPortCatalog.NormalizeOrIdentity(inverseHull * inverseBody * worldRot);
            // The same limits used by fresh-join synthesis: otherwise a relaunch could silently
            // switch to its generic fallback rather than to the confirmed deck point.
            if (!WorldServerHost.IsFinite(position) || position == Vector3.zero || position.sqrMagnitude >= 10000f)
                throw InvalidPose("The player's saved deck offset cannot be represented safely.");
            return new HostThisGameSourcePose(digest, vesselScene, position, rotation, sceneKey, hullOffsetInBody, hullRotationInBody);
        }

        internal void Apply(WorldDatabase db, PlayerRecord owner, string digest)
        {
            if (!string.Equals(SourceDigest, digest, StringComparison.OrdinalIgnoreCase) || owner.PlayerId == Guid.Empty)
                throw InvalidPose("The approved owner pose no longer belongs to the selected source.");
            owner.SupportPos = Position;
            owner.SupportRot = Rotation;
            owner.SupportSceneKey = SceneKey;
            if (VesselScene == 0) return;
            var matches = db.Vessels.Values.Where(v => v.PrefabIndex == VesselScene).ToArray();
            if (matches.Length != 1 || matches[0].BoatIndex != VesselScene)
                throw InvalidPose("The player's vessel could not be matched to the imported fleet.");
            owner.SupportKind = SupportAnchorKind.Vessel;
            owner.SupportVesselId = matches[0].VesselId;
            owner.SupportBoatIndex = matches[0].BoatIndex;
        }

        // The freshly loaded title may have no live hull registry and TeardownSession clears
        // the general hull/body cache. Use the one-shot frame captured from the approved Solo,
        // but only for the identical support grant in the authenticated owner bootstrap.
        internal void ApplyToSynthesized(SaveContainer target, JoinBootstrapData bootstrap)
        {
            var p = bootstrap?.Player;
            if (p == null || !p.HasCompletedInitialSpawn ||
                !p.SupportPos.Equals(Position) || !p.SupportRot.Equals(Rotation) ||
                p.SupportKind != (VesselScene == 0 ? SupportAnchorKind.Shore : SupportAnchorKind.Vessel))
                throw InvalidPose("The server did not commit the confirmed owner support.");
            Vector3 worldPos = p.SupportPos;
            Quaternion worldRot = p.SupportRot;
            if (VesselScene != 0)
            {
                var vessel = bootstrap.Vessels.SingleOrDefault(v => v.VesselId == p.SupportVesselId);
                if (vessel == null || vessel.PrefabIndex != VesselScene || vessel.BoatIndex != p.SupportBoatIndex ||
                    !WorldServerHost.IsReasonablePos(vessel.RealPos) || !ValidRotation(vessel.Rot))
                    throw InvalidPose("The confirmed support vessel is missing from the owner's bootstrap.");
                Quaternion bodyRot = WorldPortCatalog.NormalizeOrIdentity(vessel.Rot);
                worldPos = vessel.RealPos + bodyRot * (HullOffsetInBody + HullRotationInBody * p.SupportPos);
                worldRot = WorldPortCatalog.NormalizeOrIdentity(bodyRot * HullRotationInBody * p.SupportRot);
            }
            else if (p.SupportVesselId != Guid.Empty || p.SupportBoatIndex != 0)
                throw InvalidPose("The world support unexpectedly names a vessel.");
            if (!WorldServerHost.IsReasonablePos(worldPos) || !ValidRotation(worldRot))
                throw InvalidPose("The confirmed owner support cannot be projected into the loaded world.");
            var rows = target.savedObjects.Where(o => o != null && o.sceneIndex == 0).ToArray();
            if (rows.Length != 1) throw InvalidPose("Cannot identify the synthesized player pose.");
            rows[0].position = worldPos;
            rows[0].rotation = worldRot;
        }

        private static bool ValidRotation(Quaternion q)
        {
            float norm = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            return WorldServerHost.IsFinite(q) && norm > .5f && norm < 1.5f;
        }

        private static InvalidDataException InvalidPose(string why) =>
            new InvalidDataException(why + " Hosting stopped; the original save was not replaced.");
    }
}
