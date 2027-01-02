using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal struct VanillaHomePose
    {
        public Vector3 RealPos;
        public Quaternion Rot;

        internal bool IsNear(Vector3 realPos)
            => (realPos - RealPos).sqrMagnitude < 7f * 7f;
    }

    internal sealed class StockRigSnapshot
    {
        public NetSailConfiguration[] Sails;
        public string ModRig;
        public int[] PartLayout;
        public int[] HullColors;
    }

    internal sealed class HullPrototype
    {
        public int PrefabIndex;
        public GameObject Container;
        public GameObject Body;
        public GameObject WalkCol;
        public GameObject AnchorObj;
        public int BodyChildIndex;
        public int WalkColChildIndex = -1;
        public int AnchorChildIndex = -1;
        public Transform WalkColParent;
        public Vector3 WalkColBasePos;
        public Quaternion WalkColBaseRot;
        public float BaseMass;
        public float BaseBuoyancy;
        public bool ProbesAlreadyScaled;
    }

    /// <summary>
    /// Owns pristine pre-load hull prototypes and stock rig snapshots used to stamp out
    /// isolated multi-ship boat clones without inheriting runtime save/cargo mutations.
    /// </summary>
    internal sealed class BoatPrototypePool
    {
        private readonly Dictionary<int, StockRigSnapshot> _stockRigs = new Dictionary<int, StockRigSnapshot>();
        private readonly Dictionary<int, HullPrototype> _prototypes = new Dictionary<int, HullPrototype>();
        private readonly Dictionary<int, VanillaHomePose> _vanillaHomePoses = new Dictionary<int, VanillaHomePose>();
        private GameObject _prototypeRoot;

        public int PrototypeCount => _prototypes.Count;
        public int StockRigCount => _stockRigs.Count;
        public int VanillaHomePoseCount => _vanillaHomePoses.Count;
        internal IEnumerable<int> VanillaHomeSlots => _vanillaHomePoses.Keys;

        public bool HasVanillaHomePose(int sceneIndex) => _vanillaHomePoses.ContainsKey(sceneIndex);

        public bool TryGetVanillaHomePose(int sceneIndex, out VanillaHomePose pose)
            => _vanillaHomePoses.TryGetValue(sceneIndex, out pose);

        public void SetVanillaHomePose(int sceneIndex, Vector3 realPos, Quaternion rot)
        {
            // Reject invalid floating-origin samples and zero/uninitialized rotations.
            float norm = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w;
            if (sceneIndex <= 0 || !(realPos.sqrMagnitude < float.PositiveInfinity) ||
                !(norm > 0.99f && norm < 1.01f)) return;
            _vanillaHomePoses[sceneIndex] = new VanillaHomePose { RealPos = realPos, Rot = rot };
        }

        public bool HasStockRig(int prefabIndex) => _stockRigs.ContainsKey(prefabIndex);

        public bool TryGetStockRig(int prefabIndex, out StockRigSnapshot snapshot)
            => _stockRigs.TryGetValue(prefabIndex, out snapshot) && snapshot != null;

        public void SetStockRig(int prefabIndex, StockRigSnapshot snapshot)
        {
            if (prefabIndex <= 0 || snapshot == null) return;
            _stockRigs[prefabIndex] = snapshot;
        }

        public bool HasValidPrototype(int prefabIndex)
            => _prototypes.TryGetValue(prefabIndex, out HullPrototype proto) &&
               proto != null && proto.Container != null && proto.Body != null;

        public bool TryGetPrototype(int prefabIndex, out HullPrototype prototype)
        {
            if (_prototypes.TryGetValue(prefabIndex, out prototype) &&
                prototype != null && prototype.Container != null && prototype.Body != null)
                return true;
            prototype = null;
            return false;
        }

        public void StorePrototype(int prefabIndex, HullPrototype prototype)
        {
            if (prefabIndex <= 0 || prototype == null) return;
            _prototypes[prefabIndex] = prototype;
        }

        public GameObject EnsurePrototypeRoot()
        {
            if (_prototypeRoot == null)
            {
                _prototypeRoot = new GameObject("CoopBoatPrototypes");
                _prototypeRoot.SetActive(false);
            }
            return _prototypeRoot;
        }

        public void Clear()
        {
            foreach (var proto in _prototypes.Values)
                if (proto != null && proto.Body != null)
                    BoatCloneMaterials.ReleaseBeforeDestroy(proto.Body);
            _stockRigs.Clear();
            _prototypes.Clear();
            _vanillaHomePoses.Clear();
            if (!ReferenceEquals(_prototypeRoot, null))
            {
                DestroyPrototypeRoot();
                _prototypeRoot = null;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void DestroyPrototypeRoot()
        {
            if (_prototypeRoot != null)
                UnityEngine.Object.Destroy(_prototypeRoot);
        }
    }
}
