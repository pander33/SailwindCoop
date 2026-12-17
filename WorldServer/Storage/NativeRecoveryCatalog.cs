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
        internal const string GameAssemblyDigest = "218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4";
        internal const string GameSceneDigest = "d99ee3a127a404d7e455806a1ebdbac9806ea47af3f497fff3e8c30185094508";
        internal const string SurveySha256 = "4a03a378ad51e8a58f72c3f2fcd0646bd2958ecc55b7ec2ea1ea07bdc0803c69";
        internal const string CompatibleGameVersion = "1.0.2";
        internal const string HotGameVersion = "1.0.3";
        internal const string HotAssembly = "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d";
        internal const string HotScene = "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad";
        private const string HotSurvey = "123eab6f0370cc2b6c31475998177d93a6f8ed571bfcae610dc536f46027fd65";

        internal static bool MatchesGame(string version, string assembly, string scene) =>
            version == CompatibleGameVersion && MatchesDigest(assembly, GameAssemblyDigest) && MatchesDigest(scene, GameSceneDigest) ||
            version == HotGameVersion && MatchesDigest(assembly, HotAssembly) && MatchesDigest(scene, HotScene);

        internal static bool TryGetMetadataDigests(string version, out string managers, out string assets)
        {
            managers = assets = "";
            if (version == CompatibleGameVersion)
            {
                managers = "e67fc2a7a768873202bf4a3a91e1125db17a614477080a2e058b51ee99763090";
                assets = "b47b489be66e056e1e9ac2f53cebd46cf5f6bc247b8119c83c89c80266652bb4";
            }
            else if (version == HotGameVersion)
            {
                managers = "ff186a01c3778da98ca4d714d2d9a121791aa596b2952521e019849629530717";
                assets = "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df";
            }
            return managers.Length != 0;
        }

        internal static bool MatchesDigest(string value, string expected) =>
            string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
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

        internal static bool TryKnown(int port, out Site site)
        {
            foreach (var each in Sites.Value)
                if (each.Port.PortIndex == port) { site = each; return true; }
            site = default;
            return false;
        }

        private static Site[] Load()
        {
            const string stock = "SailwindCoop.WorldServer.Data.vanilla-recovery-ports";
            Site[] baseline = ReadSurvey(stock + ".csv", SurveySha256);
            Site[] hot = ReadSurvey(stock + "-27456040.csv", HotSurvey);
            // Steam 27456040 has different Unity object IDs but identical numeric
            // parent-port/transform facts. Prove geometry parity rather than reusing its IDs.
            for (int i = 0; i < baseline.Length; i++)
                if (baseline[i].Port.PortIndex != hot[i].Port.PortIndex ||
                    !baseline[i].RealPos.Equals(hot[i].RealPos) || !baseline[i].Rotation.Equals(hot[i].Rotation))
                    throw new InvalidDataException("Qualified recovery scene builds disagree on the canonical pose.");
            return baseline;
        }

        private static Site[] ReadSurvey(string asset, string expectedDigest)
        {
            using var stream = typeof(NativeRecoveryCatalog).Assembly.GetManifestResourceStream(asset);
            if (stream == null) throw new InvalidDataException("Missing pinned native recovery catalog.");
            using var reader = new StreamReader(stream, Encoding.ASCII);
            string csv = reader.ReadToEnd().Replace("\r\n", "\n");
            using var sha = SHA256.Create();
            if (!string.Equals(IdentityCrypto.ToHex(sha.ComputeHash(Encoding.ASCII.GetBytes(csv))),
                expectedDigest, StringComparison.OrdinalIgnoreCase))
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
