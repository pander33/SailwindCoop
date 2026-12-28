using System;
using System.IO;
using System.Security.Cryptography;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Local, explicit F8 action only. Never read a game save, template, profile or
    // mod sidecar. Unity is consulted for its native scene/prefab registry, not state.
    internal static partial class PortableTransferAuthoring
    {
        private const string Input = "WorldTransfer.json";

        // The scene and prefab registries of 1.0.3 were surveyed in full.
        private static readonly SailwindBuildProfile VerifiedNativeCopyBuild =
            SailwindBuildProfile.FindCatalog("1.0.3", "27456040", SailwindBuildProfile.Assembly103);

        // Verified 1.0.3 keeps its legacy path; 1.0.6+ qualifies automatically whenever the
        // loaded module's structural save/rig IL, SavedLength mooring layout, and level24
        // port/dock/hull scene contract all match (Variant A). Detached write verification
        // stays mandatory in every edition.
        private static bool QualifiesNativeCopy(Guid loadedModule, Guid verifiedModule,
            bool soloCopyVerified, NativeMooringLayout layout)
        {
            if (VerifiedNativeCopyBuild != null && loadedModule == VerifiedNativeCopyBuild.ModuleId) return true;
            return soloCopyVerified && layout == NativeMooringLayout.SavedLength &&
                loadedModule != Guid.Empty && loadedModule == verifiedModule;
        }

        internal static bool SupportsNativeCopy =>
            QualifiesNativeCopy(typeof(SaveContainer).Module.ModuleVersionId,
                NativeSailwindBuild.VerifiedModuleId, NativeSailwindBuild.SoloCopyVerified,
                NativeSailwindBuild.MooringLayout) &&
            NativeSailwindBuild.Supports(SailwindBuildCapability.VanillaMissionScene);

        internal static string Preview(Func<Guid> identity, out string digest, out bool ownerCopy)
        {
            var transfer = ReadInput();
            ownerCopy = transfer.HasOwner;
            if (ownerCopy) transfer.RequireOwner(identity());
            BuildContainer(transfer); // Complete preflight without serializing or writing.
            digest = transfer.Digest;
            var world = transfer.Bootstrap;
            return (ownerCopy ? "Private owner copy, day " : "Partial copy, day ") + world.GameDay + ": " + world.Vessels.Count + " ships, " +
                world.Items.Count + " items. Excluded: " + transfer.ExcludedShips + " ships, " +
                transfer.ExcludedItems + " items, " + transfer.ExcludedLinks + " links. Markets: " +
                transfer.MarketState + ".";
        }

        internal static string Publish(string approvedDigest, Func<Guid> identity, Func<bool> canPublish)
        {
            var transfer = ReadInput();
            Require(transfer.Digest == approvedDigest, "Transfer changed. Preview it again.");
            if (transfer.HasOwner) transfer.RequireOwner(identity());
            SaveContainer save = BuildContainer(transfer);
            byte[] data = ClientBootstrapSynthesizer.SerializeContainer(save);
            return PublishVerifiedCopy(SafeRoot(), transfer, save, data, canPublish);
        }

        // Separate the live scene from the final detached boundary. No file is staged (and
        // no slot approval requested) if the bounded independent reader cannot recover the rig.
        private static string PublishVerifiedCopy(string root, PortableTransferReader transfer, SaveContainer save,
            byte[] data, Func<bool> canPublish)
        {
            Require(data != null && data.Length > 0 && data.Length <= ClientBootstrapSynthesizer.MaxTemplateBytes,
                "Invalid native output length.");
            VerifyNativeCopy(save, data);
            Require(canPublish?.Invoke() == true, "The loaded Solo save changed. Preview the transfer again.");
            return PublishNewFile(root, transfer, data, canPublish);
        }

        internal static string PublishNewFile(string root, PortableTransferReader transfer, byte[] data, Func<bool> canPublish)
        {
            string stem = (transfer.HasOwner ? "OwnerCopy-" : "WorldOnly-") + transfer.Digest.Substring(0, 16);
            string output = Path.Combine(root, stem + ".save");
            string stage = output + ".stage-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    created = true;
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                    stream.Position = 0;
                    using (var hash = SHA256.Create())
                        Require(stream.Length == data.Length && BitConverter.ToString(hash.ComputeHash(stream)) ==
                            BitConverter.ToString(hash.ComputeHash(data)), "Native save write verification failed.");
                }
                Require(canPublish?.Invoke() == true, "The loaded Solo save changed. Preview the transfer again.");
                File.Move(stage, output); // Same folder; no existing save can be overwritten.
                created = false;
                return "Created BepInEx/" + Path.GetFileName(output) + ". No game slot changed.";
            }
            finally
            {
                if (created) File.Delete(stage);
            }
        }

        private static string SafeRoot()
        {
            string root = Path.GetFullPath(Paths.BepInExRootPath);
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                Require(dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) == 0,
                    "Transfer requires a local folder without links.");
            return root;
        }

        private static PortableTransferReader ReadInput()
        {
            var input = new FileInfo(Path.Combine(SafeRoot(), Input));
            Require(input.Exists && (input.Attributes & FileAttributes.ReparsePoint) == 0,
                "Place the original CLI export at BepInEx/" + Input + " (no links).");
            using (var file = new FileStream(input.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long length = file.Length;
                Require(length > 0 && length <= PortableTransferReader.MaxBytes, "Invalid transfer length.");
                var bytes = new byte[(int)length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = file.Read(bytes, offset, bytes.Length - offset);
                    Require(read != 0, "Transfer truncated.");
                    offset += read;
                }
                Require(file.ReadByte() == -1, "Transfer changed.");
                return PortableTransferReader.Parse(bytes);
            }
        }

        private static void Require(bool valid, string message)
        {
            if (!valid) throw new InvalidDataException(message);
        }

        private static SaveContainer BuildContainer(PortableTransferReader transfer)
        {
            Require(SupportsNativeCopy, "Native copy is not available for this Sailwind build or scene.");
            Require(GameState.playing && !GameState.currentlyLoading && SaveLoadManager.instance != null &&
                PrefabsDirectory.instance != null && PlayerGold.currency != null && PlayerGold.currency.Length == 4,
                "Load a local vanilla-compatible world first.");
            SaveableObject[] registry = SaveLoadManager.instance.GetCurrentObjects();
            var prefabs = PrefabsDirectory.instance;
            Require(registry != null && registry.Length > 0 && registry[0] != null && registry[0].sceneIndex == 0 &&
                prefabs.directory != null, "Missing native scene registry.");
            var world = transfer.Bootstrap;
            var save = new SaveContainer
            {
                gameVersion = 1, day = world.GameDay, time = world.TimeOfDay, lastVisitedPort = -1,
                food = 100, water = 100, sleep = 100, vitamins = 100, protein = 100,
                wavesRotation = Quaternion.identity, wavesInertia = 10, wavesMagnitude = 5,
                currencyRates = transfer.Rates, wind = new Vector3(3, 0, 2),
            };
            ClientBootstrapSynthesizer.ResetPersonalState(save);
            WorldDatabase.GetRegionStarterSpec(0, out _, out _, out _, out Vector3 dock, out Quaternion rotation,
                out _, out _, out _, out _, out _);
            if (transfer.HasOwner)
            {
                ValidateOwnerRegistry(transfer, registry, prefabs, out dock, out rotation);
                ApplyOwner(save, transfer);
            }
            save.savedObjects.Add(new SaveObjectData(dock, rotation, Quaternion.identity, 0, false,
                0, 0, 0, null, null, null));

            foreach (ushort house in world.PlayerCrewHouses)
                save.savedObjects.Add(new SaveObjectData(Vector3.zero, Quaternion.identity, Quaternion.identity,
                    house, true, 0, 0, 0, null, null, null));
            foreach (var ship in world.Vessels)
            {
                int scene = ship.PrefabIndex;
                Require(scene < registry.Length && registry[scene] != null && registry[scene].sceneIndex == scene &&
                    (registry[scene].customization != null || registry[scene].GetComponent<Crest.BoatProbes>() != null),
                    "Missing native hull #" + scene);
                Require(!ship.AnchorSet && ship.AnchorLength == 0, "Anchor position unavailable for hull #" + scene);
                var hull = registry[scene];
                var customization = Customization(hull.customization, ship, prefabs);
                save.savedObjects.Add(new SaveObjectData(ship.RealPos, ship.Rot, Quaternion.identity, scene,
                    true, ship.WaterLevel, ship.HullDamage, ship.Oakum, null, null, customization));
                if (ship.Moorings.Count == 0) continue;
                var gear = hull.GetComponentInChildren<BoatMooringRopes>(true);
                if (gear == null) gear = hull.GetComponentInParent<BoatMooringRopes>();
                foreach (var link in ship.Moorings)
                {
                    Require(gear != null && gear.ropes != null && link.MooringIndex < gear.ropes.Length &&
                        gear.ropes[link.MooringIndex] != null, "Missing native rope on hull #" + scene);
                    var rope = gear.ropes[link.MooringIndex].GetComponent<SaveableObject>();
                    Require(rope != null && rope.sceneIndex > scene && rope.sceneIndex < registry.Length &&
                        registry[rope.sceneIndex] == rope && ProjectSceneDockRope(save, ship, scene, rope.sceneIndex, link),
                        "Cannot verify the native dock or rope length for hull #" + scene + ". No save was written.");
                }
            }

            foreach (var item in world.Items)
            {
                if (SailwindCoop.Net.CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount))
                    continue;
                var prefab = item.PrefabIndex < prefabs.directory.Length ? prefabs.directory[item.PrefabIndex] : null;
                var native = prefab != null ? prefab.GetComponent<SaveablePrefab>() : null;
                var physical = prefab != null ? prefab.GetComponents<ShipItem>() : null;
                Require(native != null && native.prefabIndex == item.PrefabIndex &&
                    physical != null && physical.Length == 1 && physical[0] != null &&
                    physical[0].GetType().Assembly == typeof(ShipItem).Assembly &&
                    physical[0].GetType().Name == PortableItemCatalog103.ItemType(item.PrefabIndex),
                    "Missing or incompatible native item #" + item.PrefabIndex);
                var ship = transfer.VesselFor(item);
                Require(ship == null || registry[ship.PrefabIndex].localItems != null, "Missing vessel item cache.");
                save.savedPrefabs.Add(ProjectItem(item, ship, dock));
            }

            if (transfer.Markets.Count != 0)
            {
                Require(Port.ports != null, "Missing vanilla ports.");
                save.marketsSupply = new float[Port.ports.Length][];
                save.marketsKnownPrices = new PriceReport[Port.ports.Length][];
                foreach (var entry in transfer.Markets)
                {
                    int port = entry.Key;
                    Require(port < Port.ports.Length && Port.ports[port] != null && Port.ports[port].portIndex == port,
                        "Missing market port #" + port);
                    IslandMarket market = Port.ports[port].GetComponent<IslandMarket>();
                    Require(market != null && market.currentSupply != null && market.currentSupply.Length == entry.Value.Length,
                        "Market shape mismatch at port #" + port);
                    save.marketsSupply[port] = entry.Value;
                    save.marketsKnownPrices[port] = Array.Empty<PriceReport>();
                }
            }
            return save;
        }

        private static SaveBoatCustomizationData Customization(SaveableBoatCustomization hull, VesselRecord ship,
            PrefabsDirectory prefabs)
        {
            if (!ship.HasCustomRig && ship.Sails.Length == 0 && ship.PartLayout.Length == 0 && ship.HullColors.Length == 0)
                return null; // No explicit rig: leave the vanilla hull's factory installation intact.
            Require(hull != null, "Hull #" + ship.PrefabIndex + " cannot be customized in this game.");
            Require(ship.HasCustomRig || ship.Sails.Length > 0, "No confirmed sail layout for customized hull #" + ship.PrefabIndex);
            Require(ship.Sails.Length <= VesselManifestDto.MaxSails,
                "Too many sails to verify a lossless native copy of hull #" + ship.PrefabIndex + ".");
            var result = new SaveBoatCustomizationData();
            var parts = hull.GetComponent<BoatCustomParts>();
            var refs = hull.GetComponent<BoatRefs>();
            Require(parts != null && parts.availableParts != null && parts.availableParts.Count == ship.PartLayout.Length &&
                refs != null && refs.masts != null, "Hull configuration differs from the native scene.");
            for (int i = 0; i < ship.PartLayout.Length; i++)
            {
                var part = parts.availableParts[i];
                int option = ship.PartLayout[i];
                Require(part != null && part.partOptions != null && option < part.partOptions.Count &&
                    part.partOptions[option] != null, "Missing hull part option.");
                result.partActiveOptions.Add(option);
            }
            if (ship.HullColors.Length > 0)
            {
                Require(hull.GetComponent<BoatCustomColors>() != null, "Native hull does not support custom colors.");
                foreach (int color in ship.HullColors)
                    Require(color == -1 || (prefabs.sailColors != null && color < prefabs.sailColors.Length),
                        "Missing native hull color.");
                result.customColors = ship.HullColors;
            }
            foreach (var s in ship.Sails)
            {
                Require(s.Mast < refs.masts.Length && refs.masts[s.Mast] != null &&
                    prefabs.sails != null && s.Prefab < prefabs.sails.Length && prefabs.sails[s.Prefab] != null &&
                    prefabs.sails[s.Prefab].GetComponent<Sail>() != null &&
                    prefabs.sails[s.Prefab].GetComponent<SailConnections>() != null &&
                    prefabs.sailColors != null && s.Color >= 0 && s.Color < prefabs.sailColors.Length,
                    "Missing native mast, sail or color.");
                result.sails.Add(new SaveSailData
                {
                    prefabIndex = s.Prefab, mastIndex = s.Mast, sailColor = s.Color, installHeight = s.Height,
                    minAngle = s.MinAngle, maxAngle = s.MaxAngle, health = s.Health, scaleY = s.ScaleY, scaleZ = s.ScaleZ,
                });
            }
            return result;
        }
    }
}
