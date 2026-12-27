#if HEADLESS_SERVER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Net;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // One-launch witness. A folder name, copied marker, JSON flag or client
    // request cannot instantiate this private capability. No existing world is
    // accepted by CreateFresh; even a prior LAB must remain closed.
    internal sealed class AdminLabProvision
    {
        internal const string MarkerName = AdminLabFence.MarkerName;
        internal const int MaxPlayers = 8;
        internal readonly string Directory, WorldId;
        internal readonly Guid Owner;
        internal readonly bool AllowBodyNoclip; // immutable, one process, never from config/marker/checkpoint
        internal readonly int Port;
        private readonly byte[] _marker;
        private readonly Guid[] _guests;
        internal Guid[] AllowedPlayers => new[] { Owner }.Concat(_guests).ToArray();

        private AdminLabProvision(string directory, string worldId, Guid owner, int port, Guid[] guests, byte[] marker, bool allowBodyNoclip)
        { Directory = directory; WorldId = worldId; Owner = owner; Port = port; _guests = guests; _marker = marker; AllowBodyNoclip=allowBodyNoclip; }

        internal static AdminLabProvision CreateFresh(string parent, Guid owner, int port, IEnumerable<Guid> guests = null, bool allowBodyNoclip = false)
        {
            if (owner == Guid.Empty || port < 1 || port > 65535) throw new ArgumentException("LAB requires an exact owner UUID and UDP port.");
            var invited = (guests ?? Array.Empty<Guid>()).Take(MaxPlayers).ToArray();
            if (invited.Length >= MaxPlayers || invited.Any(g => g == Guid.Empty || g == owner) ||
                invited.Distinct().Count() != invited.Length) throw new ArgumentException("Invalid LAB guests.");
            string fullParent = Path.GetFullPath(parent);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(fullParent, allowMissing: false);
            RequirePrivateParent(fullParent);
            string id = Guid.NewGuid().ToString("N");
            string directory = Path.Combine(fullParent, "test-" + id);
            if (File.Exists(directory) || System.IO.Directory.Exists(directory)) throw new IOException("LAB directory collision.");
            System.IO.Directory.CreateDirectory(directory);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
            if (System.IO.Directory.EnumerateFileSystemEntries(directory).Any()) throw new IOException("LAB destination is not empty.");
            byte[] marker = Encoding.UTF8.GetBytes("SailwindCoop one-launch LAB v1\n" + id + "\n" + Guid.NewGuid().ToString("N") + "\n");
            WriteNew(Path.Combine(directory, MarkerName), marker);
            var cfg = new ServerConfig
            {
                WorldId = id, WorldName = "TEST LAB " + id.Substring(0, 8), WorldDirectory = ".",
                BindAddress = "127.0.0.1", Port = port, PublicEndpoint = "", AllowSteamFriendJoin = false,
                MaxClients = invited.Length + 1, EnableServerPlugins = false, AdminIds = new List<string> { owner.ToString("N") },
                WhitelistIds = new List<string> { owner.ToString("N") }, ShareMods = false
            };
            cfg.WhitelistIds.AddRange(invited.Select(g => g.ToString("N")));
            WriteNew(Path.Combine(directory, "server.config.json"), Encoding.UTF8.GetBytes(cfg.ToJson()));
            return new AdminLabProvision(directory, id, owner, port, invited, marker, allowBodyNoclip);
        }

        private static void RequirePrivateParent(string directory)
        {
            // Do not put a disposable LAB inside any initialized world,
            // game installation or prior LAB even if a caller supplies that parent.
            for (var cursor = new DirectoryInfo(directory); cursor != null; cursor = cursor.Parent)
                foreach (string marker in new[] { "current.manifest", "previous.manifest", "server.config.json",
                    "world.lock", "Sailwind.exe", "BepInEx", MarkerName })
                    if (File.Exists(Path.Combine(cursor.FullName, marker)) || System.IO.Directory.Exists(Path.Combine(cursor.FullName, marker)))
                        throw new IOException("Choose a private parent outside an existing world, LAB or game installation.");
        }
        private static void WriteNew(string path, byte[] content)
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(content, 0, content.Length);
            file.Flush(true);
        }

        internal static bool HasMarker(string directory) => AdminLabFence.HasLooseMarker(directory);

        internal bool Matches(string directory, string worldId, Guid owner)
        {
            if (owner != Owner || worldId != WorldId) return false;
            try
            {
                if (!string.Equals(Path.GetFullPath(directory), Directory, EmbeddedLocalOwnerPin.PathComparison)) return false;
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(Directory, allowMissing: false);
                string marker = Path.Combine(Directory, MarkerName);
                if ((File.GetAttributes(marker) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
                using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length != _marker.Length) return false;
                for (int i = 0; i < _marker.Length; i++)
                    if (stream.ReadByte() != _marker[i]) return false;
                return stream.ReadByte() == -1;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            { return false; }
        }

        internal bool MatchesConfig(ServerConfig cfg)
        {
            if (cfg == null || cfg.WorldId != WorldId || cfg.BindAddress != "127.0.0.1" || cfg.Port != Port ||
                !string.IsNullOrEmpty(cfg.PublicEndpoint) || cfg.AllowSteamFriendJoin || cfg.EnableServerPlugins || cfg.ShareMods ||
                !string.IsNullOrEmpty(cfg.AdminToken) || !string.IsNullOrEmpty(cfg.Passcode) || cfg.RequireVerifiedSteamIdentity || !string.IsNullOrEmpty(cfg.ImportSave) ||
                !string.IsNullOrEmpty(cfg.ImportSavePath) || cfg.MaxClients != _guests.Length + 1 ||
                cfg.AdminIds == null || cfg.WhitelistIds == null || cfg.BlacklistIds == null || cfg.BlacklistIds.Count != 0 || cfg.AdminWorkbenchObserverIds == null || cfg.AdminWorkbenchTesterIds == null ||
                cfg.AdminWorkbenchObserverIds.Count != 0 || cfg.AdminWorkbenchTesterIds.Count != 0 || cfg.AdminIds.Count != 1 || cfg.AdminIds[0] != Owner.ToString("N") ||
                cfg.WhitelistIds.Count != _guests.Length + 1) return false;
            var expected = new HashSet<string>(_guests.Select(g => g.ToString("N")), StringComparer.Ordinal);
            expected.Add(Owner.ToString("N"));
            try { return expected.SetEquals(cfg.WhitelistIds) && cfg.PointsAtWorld(cfg.ConfigFilePath, Directory); }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is NotSupportedException) { return false; }
        }
    }

    public sealed partial class LiteNetLibWorldTransport
    {
        private bool _adminLabLoopback;
        internal bool IsBoundAdminLabLoopback => _adminLabLoopback && !_disposed && _net.IsRunning;
        internal bool StartAdminLabLoopback(int port, int maxClients)
        {
            if (port < 1 || port > 65535 || maxClients < 1 || maxClients > AdminLabProvision.MaxPlayers ||
                HasOwnerLoopback || !IsIdleUnboundCandidate || _paidFixtureLoopback) return false;
            _maxClients = maxClients;
            _net.IPv6Enabled = false;
            _net.UnconnectedMessagesEnabled = false;
            _net.BroadcastReceiveEnabled = false;
            _adminLabLoopback = RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port));
            return _adminLabLoopback;
        }
    }

    public sealed partial class WorldServerHost
    {
        partial void ResolveBodyLabNoclipOwner(ref Guid owner)
        {
            if (_adminLabProvision?.AllowBodyNoclip==true && AdminLabHealth(force:false)) owner=_adminLabProvision.Owner;
        }
        private AdminLabProvision _adminLabProvision;
        private bool _adminLabProofLost;
        private string _adminLabTerminalSaveError;
        internal bool AdminLabDrainFailed => _adminLabTerminalSaveError != null;
        private long _adminLabNextCheckMs;

        private void SetFreshAdminLabProof(AdminLabProvision proof, string directory, ServerConfig config, bool productionWorld)
        {
            if (proof == null) return;
            if (!productionWorld || _adminLabProvision != null ||
                !(_transport is LiteNetLibWorldTransport transport) || !transport.IsBoundAdminLabLoopback ||
                transport.BoundPort != proof.Port || transport.LanHostProvider != null ||
                !proof.Matches(directory, config?.WorldId, proof.Owner) || !proof.MatchesConfig(config) ||
                DedicatedWorldProfile.IsInitializedOrIncomplete(directory) || CheckpointWriter.HasDurableCommandLayoutIn(directory))
                throw new InvalidDataException("A LAB requires a fresh, private world and its exact loopback transport.");
            _adminLabProvision = proof;
        }

        private bool AdminLabHealth(bool force)
        {
            var proof = _adminLabProvision;
            if (proof == null) return !AdminLabFence.IsLab(Database);
            if (_adminLabProofLost) return false;
            long now = ClockMs;
            if (!force && now < _adminLabNextCheckMs) return true;
            _adminLabNextCheckMs = now + 1000;
            if (!_disposed && AdminLabFence.IsLab(Database) && _transport is LiteNetLibWorldTransport transport &&
                transport.IsBoundAdminLabLoopback && transport.BoundPort == proof.Port && transport.LanHostProvider == null &&
                proof.Matches(_worldDir, Database.WorldId, proof.Owner) && proof.MatchesConfig(Config) && LabDiskLayoutMatches())
                return true;
            // Do not fall back to LIVE. Refuse all subsequent admission and
            // admin effects; the normal host tick drains the private server.
            _adminLabProofLost = true;
            _draining = true;
            EmitLog("[LAB] Isolation proof changed; shutting down the disposable world.");
            return false;
        }

        private bool LabDiskLayoutMatches()
        {
            try
            {
                var physical = DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(_worldDir));
                return AdminLabFence.IsLab(physical) && DurableWorldLayout.MarkerCovers(physical, Database.RequiredDurableFeatures);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
            { return false; }
        }

        private void DrainLostAdminLab()
        {
            if (_adminLabTerminalSaveError != null) return;
            // Do normal final cleanup, but a damaged physical layout refuses
            // checkpoint publication. Keep the explicit failure terminal so
            // the standalone loop cannot report a successful shutdown or retry
            // the same corrupt layout during FinishShutdown/Dispose.
            if (!TryFinalizeShutdown(out string error))
            {
                _adminLabTerminalSaveError = string.IsNullOrEmpty(error) ? "Unknown final checkpoint failure." : error;
                EmitLog("[LAB] Shutdown did not confirm a final checkpoint: " + _adminLabTerminalSaveError);
            }
        }

        partial void CheckAdminWorkbenchLab(ref bool isolated) =>
            isolated = _adminLabProvision != null && AdminLabHealth(force: true);
    }
}
#endif