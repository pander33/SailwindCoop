using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // Run on the Unity main thread at the Hello and save boundaries, never during plugin startup.
    // The title menu shares the ocean scene. Its registered slot array, not scene enumeration
    // order, is what SaveableObject.Load uses to turn extraValue into a dock.
    internal static class ClassicDockRegistry
    {
        internal static byte[] Capture()
        {
            var registry = Moorings.instance;
            var world = Refs.shiftingWorld;
            if (registry == null || world == null) return null;
            var ordinals = new Dictionary<Transform, int>();
            int Ordinal(Transform node)
            {
                if (ordinals.TryGetValue(node, out int result)) return result;
                var parent = node.parent;
                if (parent == null || parent.childCount > 8192 || ordinals.Count + parent.childCount > 131072)
                    throw new InvalidDataException("The registered dock hierarchy exceeds its bounds.");
                var byName = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < parent.childCount; i++)
                {
                    var child = parent.GetChild(i);
                    string name = child.name;
                    byName.TryGetValue(name, out int n);
                    ordinals[child] = n; byName[name] = n + 1;
                }
                if (!ordinals.TryGetValue(node, out result)) throw new InvalidDataException("Dock hierarchy changed.");
                return result;
            }

            return ClassicMooringLayout.Fingerprint(registry.moorings, (writer, dock) =>
            {
                if (dock == null) throw new InvalidDataException("Destroyed dock in the native registry.");
                var path = new List<Transform>();
                for (var t = dock.transform; t != world; t = t.parent)
                {
                    if (t == null || path.Count >= 24) throw new InvalidDataException("Dock is not under the shifting world.");
                    path.Add(t);
                }
                if (path.Count < 2) throw new InvalidDataException("Dock has no stable island or site.");
                Text(writer, dock.gameObject.scene.path);
                writer.Write((byte)path.Count);
                for (int j = path.Count - 1; j >= 0; j--)
                {
                    var node = path[j]; Text(writer, node.name); writer.Write(Ordinal(node));
                    // A shared world or world-layout mod can legitimately shift the ocean or the island;
                    // a dock is identified by its site and its pose BELOW that site, not world coordinates.
                    if (j == path.Count - 1) continue;
                    Vector3 pos = node.localPosition, scale = node.localScale;
                    Quaternion rot = node.localRotation;
                    Number(writer, pos.x, 1000); Number(writer, pos.y, 1000); Number(writer, pos.z, 1000);
                    // q and -q denote one rotation.
                    float sign = rot.w != 0 ? Math.Sign(rot.w) : rot.x != 0 ? Math.Sign(rot.x) : rot.y != 0 ? Math.Sign(rot.y) : Math.Sign(rot.z);
                    Number(writer, rot.x * sign, 10000); Number(writer, rot.y * sign, 10000);
                    Number(writer, rot.z * sign, 10000); Number(writer, rot.w * sign, 10000);
                    Number(writer, scale.x, 10000); Number(writer, scale.y, 10000); Number(writer, scale.z, 10000);
                }
                var components = dock.GetComponents<GPButtonDockMooring>();
                int component = Array.IndexOf(components, dock);
                if (component < 0 || components.Length > 32) throw new InvalidDataException("Invalid dock component slot.");
                writer.Write(component);
            });
        }

        private static void Text(BinaryWriter w, string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 256) throw new InvalidDataException("Invalid dock name.");
            w.Write(text);
        }
        private static void Number(BinaryWriter w, float n, int scale)
        {
            if (float.IsNaN(n) || float.IsInfinity(n)) throw new InvalidDataException("Invalid dock pose.");
            w.Write(checked((int)Math.Round((double)n * scale, MidpointRounding.AwayFromZero)));
        }
    }
}
