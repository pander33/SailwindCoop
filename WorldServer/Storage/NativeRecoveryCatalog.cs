using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal static class NativeRecoveryCatalog
    {
        // A server-side declaration of the exact 1.0.3 survey, not a live-play qualification.
        internal const string CompatibleGameVersion = "1.0.3";
        internal const string GameAssemblyDigest = SailwindBuildProfile.Assembly103;
        internal const string GameSceneDigest = "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad";
        internal const string ManagersDigest = "ff186a01c3778da98ca4d714d2d9a121791aa596b2952521e019849629530717";
        private const string SurveySha256 = "123eab6f0370cc2b6c31475998177d93a6f8ed571bfcae610dc536f46027fd65";

        internal static bool MatchesGame(string version, string assembly, string scene) =>
            version == CompatibleGameVersion && SailwindBuildProfile.FindCatalog(version, "27456040", assembly) != null &&
            string.Equals(scene, GameSceneDigest, StringComparison.OrdinalIgnoreCase);

        internal const float VisitRadiusMeters = 1000f;
        private const float AmbiguousDistanceMeters = 0.125f;
        private static readonly Lazy<Site[]> Sites = new Lazy<Site[]>(Load);

        internal readonly struct Site
        {
            internal readonly PortCatalogEntry Port;
            internal readonly Vector3 RealPos;
            internal readonly Quaternion Rotation;

            internal Site(PortCatalogEntry port, Vector3 pos, Quaternion rotation)
            { Port = port; RealPos = pos; Rotation = rotation; }
        }

        internal static bool TryFind(PortCatalogService ports, short visited, Vector3 acceptedReal, out Site site)
        {
            site = default;
            if (ports == null || !WorldServerHost.IsFinite(acceptedReal)) return false;
            if (visited >= 0)
            {
                if (!TryKnown(visited, out var bound) || ports.HasPortOverride(visited)) return false;
                site = bound;
                return true;
            }

            // Native fallback uses 3D distance between the observer and enabled RecoveryPorts.
            // Close ties depend on the scene's registration order; do not infer a winner.
            float best = float.MaxValue, next = float.MaxValue;
            Site candidate = default;
            foreach (var each in Sites.Value)
            {
                float distance = (each.RealPos - acceptedReal).magnitude;
                if (distance < best)
                { next = best; best = distance; candidate = each; }
                else if (distance < next) next = distance;
            }
            if (best >= 1e9f || next - best <= AmbiguousDistanceMeters || ports.HasPortOverride(candidate.Port.PortIndex)) return false;
            site = candidate;
            return true;
        }

        // Direct newcomer bootstrap is not the native recovery coroutine.
        // Its 1.0.3 recovery node may be over water in 1.0.7 (Neverdin).
        // Prefer the existing explicit player berth survey, never infer a
        // dock position from a hull, an overridden port or imported spawn.
        // Equal-distance choices resolve by port and then berth order.
        internal static bool TryFindGuestFallback(PortCatalogService ports,Vector3 real,out Site site)
        {
            site=default;if(ports==null||!WorldServerHost.IsReasonablePos(real))return false;
            float best=float.MaxValue;bool found=false;
            foreach(var port in WorldPortCatalog.Ports)
            {
                if(ports.HasPortOverride(port.PortIndex))continue;
                foreach(var berth in VesselSpawnService.GetAllPortPierBerths(port.PortIndex))
                {
                    var position=berth.PlayerDockPos;
                    // Missing optional playerPos is represented by Vector3.zero.
                    if(position==Vector3.zero||!WorldServerHost.IsReasonablePos(position))continue;
                    float distance=(position-real).sqrMagnitude;
                    if(distance>best||found&&distance==best&&port.PortIndex>=site.Port.PortIndex)continue;
                    best=distance;site=new Site(port,position,berth.PlayerDockRot);found=true;
                }
            }
            return found;
        }

        internal static bool TryKnown(int port, out Site site)
        {
            foreach (var each in Sites.Value)
                if (each.Port.PortIndex == port) { site = each; return true; }
            site = default;
            return false;
        }

        private static Site[] Load()
        {
            const string asset = "SailwindCoop.WorldServer.Data.vanilla-recovery-ports-27456040.csv";
            using var stream = typeof(NativeRecoveryCatalog).Assembly.GetManifestResourceStream(asset);
            if (stream == null) throw new InvalidDataException("Missing pinned native recovery catalog.");
            using var reader = new StreamReader(stream, Encoding.ASCII);
            string csv = reader.ReadToEnd().Replace("\r\n", "\n");
            using var sha = SHA256.Create();
            if (!string.Equals(IdentityCrypto.ToHex(sha.ComputeHash(Encoding.ASCII.GetBytes(csv))),
                SurveySha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The native recovery survey fingerprint does not match.");
            var rows = new List<Site>();
            var ids = new HashSet<int>();
            using var lines = new StringReader(csv);
            if (lines.ReadLine() != "portId,recoveryNodeId,x,y,z,qx,qy,qz,qw")
                throw new InvalidDataException("Invalid native recovery catalog header.");
            string line;
            while ((line = lines.ReadLine()) != null)
            {
                string[] cells = line.Split(',');
                if (cells.Length != 9 || !int.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ||
                    !ids.Add(id) || !WorldPortCatalog.TryGetPort(id, out var port))
                    throw new InvalidDataException("Invalid native recovery port binding.");
                float Cell(int i) => float.Parse(cells[i], NumberStyles.Float, CultureInfo.InvariantCulture);
                var pos = new Vector3(Cell(2), Cell(3), Cell(4));
                var rot = new Quaternion(Cell(5), Cell(6), Cell(7), Cell(8));
                float norm = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w;
                if (!WorldServerHost.IsFinite(pos) || !WorldServerHost.IsFinite(rot) || Math.Abs(norm - 1f) > 0.001f)
                    throw new InvalidDataException("Invalid native recovery point.");
                rows.Add(new Site(port, pos, rot));
            }
            if (rows.Count != 30) throw new InvalidDataException("Wrong number of surveyed recovery points.");
            return rows.ToArray();
        }
    }
}
