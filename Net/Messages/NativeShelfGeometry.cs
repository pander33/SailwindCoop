using System;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Same-prefab spawners on the 1.0.2 map are as close as 2.1 cm vertically.
    // Far islands need more horizontal tolerance due to float origin shifts.
    internal static class NativeShelfGeometry
    {
        internal static bool Same(Vector3 a, Vector3 b)
        {
            var d = a - b;
            return Math.Abs(d.y) < 0.009f && d.x * d.x + d.z * d.z < 0.04f * 0.04f;
        }
    }
}
