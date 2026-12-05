using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using PsychoticLab;
using UnityEngine;

namespace SailwindCoop.Avatar
{
    /// <summary>Ensures each modular NPC model's private material copy is destroyed when the avatar goes away.</summary>
    internal sealed class NpcOwnedMaterial : MonoBehaviour
    {
        public Material Material;
        public Material SourceMaterial;

        private void OnDestroy()
        {
            if (Material != null)
            {
                Destroy(Material);
                Material = null;
            }
            SourceMaterial = null;
        }
    }

    /// <summary>
    /// Captures one clean stripped Synty NPC template (preferring persistent PortDude in the ocean scene),
    /// indexes all 43 modular groups directly without runtime CharacterCustomizer scripts, builds/restyles
    /// customized sailor avatars in-place with zero material leaks, and catalogs encountered world NPCs.
    /// </summary>
    public static class NpcSkinLibrary
    {
        public const string KeyPrefix = NpcAppearance.KeyPrefix;
        public const float ScanCooldownSec = 5f;

        public sealed class Skin
        {
            public string Key;
            public string DisplayName;
        }

        private sealed class TemplateIndex
        {
            public readonly Dictionary<string, List<string>> GroupPaths =
                new Dictionary<string, List<string>>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> PartNameToPath =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> PartPathToGroup =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly List<string> AllPartPaths = new List<string>();
        }

        private static readonly string[] StanceBones = { "Shoulder_L", "Shoulder_R", "Elbow_L", "Elbow_R" };
        private static readonly FieldInfo NpcBreathePartsField = AccessTools.Field(typeof(NPCAnimations), "breatheParts");
        private static readonly FieldInfo NpcBaseRotsField = AccessTools.Field(typeof(NPCAnimations), "baseRots");
        private static readonly FieldInfo NpcHeadField = AccessTools.Field(typeof(NPCAnimations), "head");
        private static readonly FieldInfo NpcHeadInitRotField = AccessTools.Field(typeof(NPCAnimations), "headInitialRot");

        private static readonly Dictionary<string, Skin> _skins =
            new Dictionary<string, Skin>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Material> _materials =
            new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);

        private static GameObject _template;
        private static Material _baseMaterial;
        private static TemplateIndex _index;
        private static MaterialPropertyBlock _sharedBlock;
        private static float _nextScanAt;

        public static IReadOnlyList<Skin> Skins =>
            _skins.Values.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

        public static bool CanBuild => _template != null && _index != null && _baseMaterial != null;
        public static Material SharedBaseMaterial => _baseMaterial;

        public static bool IsNpcKey(string selection) => NpcAppearance.IsNpcKey(selection);

        public static void Scan() => Scan(force: true);

        public static void Scan(bool force)
        {
            float now = Time.realtimeSinceStartup;
            if (!force && now < _nextScanAt) return;
            _nextScanAt = now + ScanCooldownSec;

            int before = _skins.Count;
            try
            {
                if (!CanBuild) EnsureTemplate();

                var found = Resources.FindObjectsOfTypeAll<CharacterCustomizer>();
                for (int i = 0; i < found.Length; i++)
                {
                    CharacterCustomizer cc = found[i];
                    if (cc == null || cc.gameObject == null) continue;
                    if (IsRejectedObject(cc.gameObject)) continue;
                    if (!HasLiveSkinnedBody(cc.gameObject)) continue;

                    CacheMaterialCopy(ResolveCustomizerMaterial(cc));
                    if (!CanBuild && HasFullRigAndParts(cc))
                        CaptureTemplateFrom(cc.gameObject, cc);

                    string key = BuildLegacyKey(cc);
                    if (key == null || _skins.ContainsKey(key)) continue;
                    _skins[key] = new Skin { Key = key, DisplayName = MakeDisplayName(cc) };
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] NPC scan: " + e.Message);
            }

            if (_skins.Count != before || _skins.Count > 0)
            {
                Plugin.Logger?.LogInfo("[NpcSkins] NPC skins in catalog: " + _skins.Count +
                    ", template " + (CanBuild ? "present" : "NONE") +
                    ", materials " + _materials.Count);
            }
        }

        public static int GetWearableCount(int slotIndex, bool isFemale)
        {
            if (!CanBuild || slotIndex < 0 || slotIndex >= NpcAppearance.Slots.Length) return 0;
            if (slotIndex == 0) return 2;
            NpcPartSlot slot = NpcAppearance.Slots[slotIndex];
            string group = slot.GroupName(isFemale);
            return GetGroupCount(group);
        }

        public static int GetGroupCount(string groupName)
        {
            if (_index == null || string.IsNullOrEmpty(groupName)) return 0;
            return _index.GroupPaths.TryGetValue(groupName, out List<string> list) ? list.Count : 0;
        }

        public static GameObject BuildModel(string key)
        {
            if (!IsNpcKey(key)) return null;
            if (NpcAppearance.IsAutoKey(key, out ulong seed, out bool hasSeed))
                return BuildModel(NpcAppearance.FromSeed(hasSeed ? seed : NpcAppearance.ComputeIdentitySeed("", "")));
            if (NpcAppearance.TryParseCustomKey(key, out NpcAppearance custom))
                return BuildModel(custom);
            return BuildLegacyModel(key, collisionTintId: 0);
        }

        public static GameObject BuildModel(NpcAppearance appearance)
        {
            if (appearance == null) return null;
            try
            {
                if (!CanBuild) Scan(force: false);
                if (!CanBuild) return null;

                GameObject model = UnityEngine.Object.Instantiate(_template);
                model.name = "NpcSkin";
                if (!TryRestyleModel(model, appearance))
                {
                    UnityEngine.Object.Destroy(model);
                    return null;
                }
                model.SetActive(true);
                return model;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] BuildModel(appearance): " + e.Message);
                return null;
            }
        }

        public static GameObject BuildLegacyModel(string key, uint collisionTintId = 0)
        {
            try
            {
                if (!IsNpcKey(key)) return null;
                if (!CanBuild) Scan(force: false);
                if (!CanBuild) return null;

                GameObject model = UnityEngine.Object.Instantiate(_template);
                model.name = "NpcSkin";
                if (!TryRestyleLegacyModel(model, key, collisionTintId))
                {
                    UnityEngine.Object.Destroy(model);
                    return null;
                }
                model.SetActive(true);
                return model;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] BuildLegacyModel: " + e.Message);
                return null;
            }
        }

        public static bool TryRestyleModel(GameObject model, NpcAppearance appearance)
        {
            if (model == null || appearance == null || !CanBuild) return false;
            try
            {
                Material owned = EnsureOwnedMaterial(model, _baseMaterial);
                if (owned == null) return false;

                ApplyWholeBodyColors(owned, _baseMaterial, appearance);
                Rgb24 skinColor = appearance.EffectiveBodyColor(0, p => ReadTemplateRgb(_baseMaterial, p));

                DeactivateAllWearables(model);

                var activeGroups = new Dictionary<string, int>(24, StringComparer.Ordinal);
                appearance.ResolveActiveGroups(GetGroupCount, activeGroups);
                bool effectiveFemale = appearance.IsEffectiveFemale(GetGroupCount);

                // Build reverse map from active group name -> owning paintable slot index.
                var paintSlotByGroup = new Dictionary<string, int>(24, StringComparer.Ordinal);
                for (int s = 1; s < NpcAppearance.Slots.Length; s++)
                {
                    NpcPartSlot slot = NpcAppearance.Slots[s];
                    if (!slot.Paintable) continue;
                    string g = slot.GroupName(effectiveFemale);
                    if (!string.IsNullOrEmpty(g)) paintSlotByGroup[g] = s;
                    string pg = slot.PairGroupName(effectiveFemale);
                    if (!string.IsNullOrEmpty(pg)) paintSlotByGroup[pg] = s;
                }

                string[] sleeves = effectiveFemale ? NpcAppearance.FemaleSleeveGroups : NpcAppearance.MaleSleeveGroups;
                for (int i = 0; i < sleeves.Length; i++) paintSlotByGroup[sleeves[i]] = 6; // torso owns sleeves
                int handOwner = appearance.GlovesOwnHands ? 16 : 6;
                paintSlotByGroup[effectiveFemale ? "Female_08_Hand_Right" : "Male_08_Hand_Right"] = handOwner;
                paintSlotByGroup[effectiveFemale ? "Female_09_Hand_Left" : "Male_09_Hand_Left"] = handOwner;

                int enabledCount = 0;
                foreach (var kv in activeGroups)
                {
                    if (!_index.GroupPaths.TryGetValue(kv.Key, out List<string> paths)) continue;
                    if (kv.Value < 0 || kv.Value >= paths.Count) continue;

                    Transform part = model.transform.Find(paths[kv.Value]);
                    if (part == null) continue;
                    ActivateHierarchyToModel(part, model.transform);
                    var smr = part.GetComponent<SkinnedMeshRenderer>();
                    if (smr == null) continue;

                    smr.sharedMaterial = owned;
                    enabledCount++;

                    if (paintSlotByGroup.TryGetValue(kv.Key, out int ownerSlot) &&
                        HasAnyPerPartRgb(appearance, ownerSlot))
                    {
                        MaterialPropertyBlock block = EnsureSharedBlock();
                        block.Clear();
                        bool any = appearance.ResolvePartShaderColors(ownerSlot, skinColor, (prop, rgb) => {
                            if (owned.HasProperty(prop))
                                block.SetColor(prop, new Color(rgb.Rf, rgb.Gf, rgb.Bf, owned.GetColor(prop).a));
                        });
                        if (any) smr.SetPropertyBlock(block);
                        else if (smr.HasPropertyBlock()) smr.SetPropertyBlock(null);
                    }
                    else if (smr.HasPropertyBlock())
                    {
                        smr.SetPropertyBlock(null);
                    }
                }

                return enabledCount > 0;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] TryRestyleModel: " + e.Message);
                return false;
            }
        }

        public static bool TryRestyleLegacyModel(GameObject model, string key, uint collisionTintId = 0)
        {
            if (model == null || !IsNpcKey(key) || !CanBuild) return false;
            try
            {
                string body = key.Substring(KeyPrefix.Length);
                int sep = body.IndexOf('|');
                if (sep < 0) return false;

                string matName = body.Substring(0, sep);
                var wanted = new HashSet<string>(
                    body.Substring(sep + 1).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.OrdinalIgnoreCase);
                if (wanted.Count == 0) return false;

                Material sourceMat = null;
                if (!string.IsNullOrEmpty(matName) && (!_materials.TryGetValue(matName, out sourceMat) || sourceMat == null))
                {
                    Scan(force: false);
                    _materials.TryGetValue(matName, out sourceMat);
                }
                if (sourceMat == null) sourceMat = _baseMaterial;

                Material owned = EnsureOwnedMaterial(model, sourceMat);
                if (owned == null) return false;

                DeactivateAllWearables(model);

                MaterialPropertyBlock collisionBlock = null;
                if (collisionTintId != 0)
                {
                    NpcAppearance.GetCollisionClothPair(collisionTintId, out Rgb24 pCol, out Rgb24 sCol);
                    collisionBlock = EnsureSharedBlock();
                    collisionBlock.Clear();
                    if (owned.HasProperty("_Color_Primary"))
                        collisionBlock.SetColor("_Color_Primary", new Color(pCol.Rf, pCol.Gf, pCol.Bf, owned.GetColor("_Color_Primary").a));
                    if (owned.HasProperty("_Color_Secondary"))
                        collisionBlock.SetColor("_Color_Secondary", new Color(sCol.Rf, sCol.Gf, sCol.Bf, owned.GetColor("_Color_Secondary").a));
                }

                int matched = 0;
                foreach (string partName in wanted)
                {
                    if (!_index.PartNameToPath.TryGetValue(partName, out string relPath)) continue;
                    Transform t = model.transform.Find(relPath);
                    if (t == null) continue;
                    ActivateHierarchyToModel(t, model.transform);
                    var smr = t.GetComponent<SkinnedMeshRenderer>();
                    if (smr == null) continue;
                    smr.sharedMaterial = owned;
                    if (collisionBlock != null) smr.SetPropertyBlock(collisionBlock);
                    else if (smr.HasPropertyBlock()) smr.SetPropertyBlock(null);
                    matched++;
                }

                return matched > 0;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] TryRestyleLegacyModel: " + e.Message);
                return false;
            }
        }

        public static bool TryExtractAppearance(string legacyKey, out NpcAppearance appearance)
        {
            appearance = null;
            if (!CanBuild || !NpcAppearance.IsLegacyNpcKey(legacyKey)) return false;

            string body = legacyKey.Substring(KeyPrefix.Length);
            int sep = body.IndexOf('|');
            if (sep < 0) return false;

            string matName = body.Substring(0, sep);
            string[] partNames = body.Substring(sep + 1).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (partNames.Length == 0) return false;

            var app = NpcAppearance.Default();
            bool isFemale = false;
            var activeGroups = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < partNames.Length; i++)
            {
                if (!_index.PartNameToPath.TryGetValue(partNames[i], out string path)) continue;
                if (!_index.PartPathToGroup.TryGetValue(path, out string group)) continue;
                if (group.StartsWith("Female_", StringComparison.Ordinal)) isFemale = true;
                if (!_index.GroupPaths.TryGetValue(group, out List<string> paths)) continue;
                int idx = paths.IndexOf(path);
                if (idx >= 0) activeGroups[group] = idx;
            }

            string headAllGroup = isFemale ? "Female_Head_All_Elements" : "Male_Head_All_Elements";
            string headNoElemGroup = isFemale ? "Female_Head_No_Elements" : "Male_Head_No_Elements";
            string torsoGroup = isFemale ? "Female_03_Torso" : "Male_03_Torso";
            if (!activeGroups.ContainsKey(headAllGroup) &&
                !activeGroups.ContainsKey(headNoElemGroup) &&
                !activeGroups.ContainsKey(torsoGroup))
                return false;

            app[0] = isFemale ? (byte)2 : (byte)1;
            int torsoZero = 0;
            for (int s = 1; s < NpcAppearance.Slots.Length; s++)
            {
                NpcPartSlot slot = NpcAppearance.Slots[s];
                string g = slot.GroupName(isFemale);
                if (string.IsNullOrEmpty(g) || !activeGroups.TryGetValue(g, out int zero))
                {
                    if (s == 1)
                    {
                        int headCount = GetGroupCount(headAllGroup);
                        if (activeGroups.TryGetValue(headNoElemGroup, out int noElemZero) && headCount > 0)
                            app[1] = (byte)Mathf.Clamp((noElemZero % headCount) + 1, 1, 255);
                        else
                            app[1] = 1;
                    }
                    else if (slot.AllowsNone && !slot.MatchesTorso)
                    {
                        app[s] = 0;
                    }
                    continue;
                }
                if (slot.Key == "torso") torsoZero = zero;
                if (slot.MatchesTorso)
                {
                    int handCount = GetGroupCount(g);
                    if (handCount > 0 && zero == (torsoZero % handCount))
                    {
                        app[s] = 0; // matches torso
                        continue;
                    }
                }
                app[s] = (byte)Mathf.Clamp(zero + 1, 0, 255);
            }

            Material mat = _baseMaterial;
            if (!string.IsNullOrEmpty(matName) && _materials.TryGetValue(matName, out Material cached) && cached != null)
                mat = cached;

            if (mat != null)
            {
                for (int c = 0; c < NpcAppearance.ColorSlots.Length; c++)
                {
                    string prop = NpcAppearance.ColorSlots[c].Props[0];
                    if (!mat.HasProperty(prop)) continue;
                    Color unityCol = mat.GetColor(prop);
                    Rgb24 rgb = Rgb24.FromFloats(unityCol.r, unityCol.g, unityCol.b);
                    int nearest = NpcAppearance.NearestPaletteIndex(c, rgb);
                    app.SetColor(c, (byte)nearest);
                    if (nearest > 0 && rgb.DistanceSq(NpcAppearance.ColorSlots[c].Palette[nearest - 1].Color) > 0.004f)
                        app.SetRgbRaw(c, rgb);
                }

                if (mat.HasProperty("_Color_Skin") && mat.HasProperty("_Color_Stubble"))
                {
                    Rgb24 skinRgb = ReadTemplateRgb(mat, "_Color_Skin");
                    Rgb24 stubbleRgb = ReadTemplateRgb(mat, "_Color_Stubble");
                    if (stubbleRgb.DistanceSq(skinRgb) <= 0.0025f)
                    {
                        app.Stubble = 2;
                    }
                    else if (mat.HasProperty("_Color_Hair"))
                    {
                        Rgb24 hairRgb = ReadTemplateRgb(mat, "_Color_Hair");
                        Rgb24 fullStubble = Rgb24.Lerp(hairRgb, skinRgb, 0.5f);
                        Rgb24 lightStubble = Rgb24.Lerp(fullStubble, skinRgb, 0.6f);
                        app.Stubble = stubbleRgb.DistanceSq(lightStubble) < stubbleRgb.DistanceSq(fullStubble)
                            ? (byte)1
                            : (byte)0;
                    }
                }
            }

            appearance = app;
            return true;
        }

        // ---- Template acquisition & sanitization -----------------------------------------------------

        private static void EnsureTemplate()
        {
            if (CanBuild) return;

            GameObject src = PickTemplateSource<PortDude>() ?? PickTemplateSource<Shopkeeper>();
            if (src == null) return;

            var cc = src.GetComponentInChildren<CharacterCustomizer>(true);
            if (cc == null) return;
            CaptureTemplateFrom(src, cc);
        }

        private static GameObject PickTemplateSource<T>() where T : Component
        {
            return PickTemplateSource<T>(activeOnly: true) ?? PickTemplateSource<T>(activeOnly: false);
        }

        private static GameObject PickTemplateSource<T>(bool activeOnly) where T : Component
        {
            var roots = new List<GameObject>();
            var keys = new List<string>();
            var scores = new List<int>();
            var stances = new List<Quaternion[]>();

            foreach (T comp in Resources.FindObjectsOfTypeAll<T>())
            {
                if (comp == null || comp.gameObject == null) continue;
                GameObject go = comp.gameObject;
                if (IsRejectedObject(go)) continue;
                if (activeOnly && !go.activeInHierarchy) continue;

                GameObject root = FindCharacterRoot(go);
                if (root == null) continue;

                int score = 0;
                Vector3 ls = root.transform.localScale;
                if (Mathf.Abs(ls.x - 1f) < 0.01f && Mathf.Abs(ls.y - 1f) < 0.01f && Mathf.Abs(ls.z - 1f) < 0.01f)
                    score += 1;

                roots.Add(root);
                keys.Add((go.transform.parent != null ? go.transform.parent.name : "") + "/" + go.name);
                scores.Add(score);
                stances.Add(ReadArmStance(root.transform));
            }

            int[] alike = new int[roots.Count];
            int maxAlike = 0;
            for (int i = 0; i < roots.Count; i++)
            {
                if (stances[i] == null) continue;
                for (int j = 0; j < roots.Count; j++)
                    if (stances[j] != null && SameStance(stances[i], stances[j]))
                        alike[i]++;
                if (alike[i] > maxAlike) maxAlike = alike[i];
            }

            GameObject best = null;
            int bestScore = int.MinValue;
            string bestKey = null;
            for (int i = 0; i < roots.Count; i++)
            {
                int total = scores[i] + (maxAlike > 1 && alike[i] == maxAlike ? 4 : 0);
                if (total > bestScore || (total == bestScore && string.CompareOrdinal(keys[i], bestKey) < 0))
                {
                    best = roots[i];
                    bestScore = total;
                    bestKey = keys[i];
                }
            }
            return best;
        }

        private static GameObject FindCharacterRoot(GameObject go)
        {
            for (Transform t = go.transform; t != null; t = t.parent)
            {
                var cc = t.GetComponent<CharacterCustomizer>();
                if (cc == null) continue;
                if (IsRejectedObject(cc.gameObject)) return null;
                return HasFullRigAndParts(cc) ? t.gameObject : null;
            }
            var childCc = go.GetComponentInChildren<CharacterCustomizer>(true);
            if (childCc != null && !IsRejectedObject(childCc.gameObject) && HasFullRigAndParts(childCc))
                return childCc.gameObject;
            return null;
        }

        private static bool IsRejectedObject(GameObject go)
        {
            if (go == null) return true;
            if (!go.scene.IsValid()) return true;
            if (string.Equals(go.scene.name, "DontDestroyOnLoad", StringComparison.Ordinal)) return true;
            if (go.hideFlags != HideFlags.None) return true;

            for (Transform cur = go.transform; cur != null; cur = cur.parent)
                if (ContainsRejectedToken(cur.name)) return true;

            foreach (Transform t in go.GetComponentsInChildren<Transform>(true))
            {
                string n = t.name;
                if (n.IndexOf("combiner", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static bool ContainsRejectedToken(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("combiner", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Ghost", StringComparison.OrdinalIgnoreCase) >= 0
                || HasWordToken(name, "test")
                || name.IndexOf("CoopNpc", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("CoopPlayer", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasWordToken(string name, string token)
        {
            int start = -1;
            for (int i = 0; i <= name.Length; i++)
            {
                bool boundary = i == name.Length || !char.IsLetterOrDigit(name[i]);
                if (!boundary && start >= 0 && i > start && char.IsUpper(name[i]) &&
                    (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                {
                    if (i - start == token.Length && string.Compare(name, start, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0)
                        return true;
                    start = i;
                }
                if (boundary)
                {
                    if (start >= 0 && i - start == token.Length &&
                        string.Compare(name, start, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0)
                        return true;
                    start = -1;
                }
                else if (start < 0)
                {
                    start = i;
                }
            }
            return false;
        }

        private static bool HasFullRigAndParts(CharacterCustomizer cc)
        {
            if (cc == null || !HasLiveSkinnedBody(cc.gameObject)) return false;
            return HasWearablesInGroup(cc.transform, "Male_Head_All_Elements")
                && HasWearablesInGroup(cc.transform, "Male_03_Torso")
                && HasWearablesInGroup(cc.transform, "Female_Head_All_Elements")
                && HasWearablesInGroup(cc.transform, "Female_03_Torso")
                && HasWearablesInGroup(cc.transform, "All_01_Hair")
                && HasWearablesInGroup(cc.transform, "HeadCoverings_Base_Hair");
        }

        private static bool HasWearablesInGroup(Transform root, string groupName)
        {
            Transform group = FindDeep(root, groupName);
            if (group == null) return false;
            for (int i = 0; i < group.childCount; i++)
                if (IsWearable(group.GetChild(i).gameObject)) return true;
            return false;
        }

        private static bool IsWearable(GameObject go)
        {
            if (go == null) return false;
            var smr = go.GetComponent<SkinnedMeshRenderer>();
            return smr != null && smr.sharedMesh != null && smr.sharedMesh.vertexCount > 0;
        }

        private static Quaternion[] ReadArmStance(Transform root)
        {
            Transform[] breathe = null;
            Quaternion[] rest = null;
            try
            {
                var anim = root.GetComponentInChildren<NPCAnimations>(true);
                if (anim != null)
                {
                    breathe = NpcBreathePartsField?.GetValue(anim) as Transform[];
                    rest = NpcBaseRotsField?.GetValue(anim) as Quaternion[];
                }
            }
            catch { breathe = null; rest = null; }

            var q = new Quaternion[StanceBones.Length];
            for (int i = 0; i < StanceBones.Length; i++)
            {
                Transform b = FindDeep(root, StanceBones[i]);
                if (b == null) return null;
                q[i] = b.localRotation;
                if (breathe != null && rest != null)
                {
                    for (int k = 0; k < breathe.Length && k < rest.Length; k++)
                    {
                        if (breathe[k] == b) { q[i] = rest[k]; break; }
                    }
                }
            }
            return q;
        }

        private static bool SameStance(Quaternion[] a, Quaternion[] b)
        {
            for (int i = 0; i < a.Length; i++)
                if (Quaternion.Angle(a[i], b[i]) > 10f) return false;
            return true;
        }

        private static void CaptureTemplateFrom(GameObject src, CharacterCustomizer cc)
        {
            if (_template != null) return;
            GameObject holder = null;
            try
            {
                Material srcMat = ResolveCustomizerMaterial(cc, src);
                if (srcMat == null) return;

                // Always clone under an inactive temporary parent so scene Awake()/OnEnable()
                // (e.g. PortDude registering with Port) never runs before StripComponents removes scripts.
                holder = new GameObject("CoopNpcTemplateHolder");
                holder.SetActive(false);
                GameObject clone = UnityEngine.Object.Instantiate(src, holder.transform, false);
                RestoreNpcRestPose(src, clone);
                StripComponents(clone);

                clone.name = "CoopNpcSkinTemplate";
                clone.SetActive(false);
                clone.transform.SetParent(null, false);
                UnityEngine.Object.DontDestroyOnLoad(clone);
                clone.hideFlags = HideFlags.HideInHierarchy;
                clone.transform.localScale = src.transform.lossyScale;

                _baseMaterial = new Material(srcMat)
                {
                    name = CleanMatName(srcMat.name) + " (CoopBase)",
                    hideFlags = HideFlags.HideAndDontSave,
                };
                UnityEngine.Object.DontDestroyOnLoad(_baseMaterial);

                CacheMaterialCopy(srcMat);
                _index = BuildTemplateIndex(clone);
                _template = clone;

                Plugin.Logger?.LogInfo("[NpcSkins] NPC template captured from '" + src.name +
                    "' (scale=" + clone.transform.localScale.x.ToString("F2") +
                    ", baseMat='" + _baseMaterial.name + "')");
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] Failed to capture template: " + e.Message);
                if (_template == null && _baseMaterial != null)
                {
                    UnityEngine.Object.DestroyImmediate(_baseMaterial);
                    _baseMaterial = null;
                }
            }
            finally
            {
                if (holder != null) UnityEngine.Object.Destroy(holder);
            }
        }

        private static void RestoreNpcRestPose(GameObject src, GameObject clone)
        {
            try
            {
                var from = src.GetComponentInChildren<NPCAnimations>(true);
                var to = clone.GetComponentInChildren<NPCAnimations>(true);
                if (from == null || to == null) return;

                var baseRots = NpcBaseRotsField?.GetValue(from) as Quaternion[];
                var toBreathe = NpcBreathePartsField?.GetValue(to) as Transform[];
                if (baseRots != null && toBreathe != null)
                {
                    for (int i = 0; i < baseRots.Length && i < toBreathe.Length; i++)
                        if (toBreathe[i] != null) toBreathe[i].localRotation = baseRots[i];
                }

                var toHead = NpcHeadField?.GetValue(to) as Transform;
                if (toHead != null && NpcHeadInitRotField != null)
                {
                    object initRot = NpcHeadInitRotField.GetValue(from);
                    if (initRot is Quaternion q && (q.x != 0f || q.y != 0f || q.z != 0f || q.w != 0f))
                        toHead.localRotation = q;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcSkins] Could not reset cloned NPC head/breathing pose: " + e.Message);
            }
        }

        private static void StripComponents(GameObject clone)
        {
            foreach (var b in clone.GetComponentsInChildren<Behaviour>(true))
                if (b != null) b.enabled = false;
            foreach (var col in clone.GetComponentsInChildren<Collider>(true))
                if (col != null) col.enabled = false;

            foreach (var mb in clone.GetComponentsInChildren<MonoBehaviour>(true))
                if (mb != null) UnityEngine.Object.DestroyImmediate(mb);
            foreach (var col in clone.GetComponentsInChildren<Collider>(true))
                if (col != null) UnityEngine.Object.DestroyImmediate(col);
            foreach (var rb in clone.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) UnityEngine.Object.DestroyImmediate(rb);
            foreach (var an in clone.GetComponentsInChildren<Animator>(true))
                if (an != null) UnityEngine.Object.DestroyImmediate(an);

            var mr = clone.GetComponent<MeshRenderer>();
            if (mr != null) UnityEngine.Object.DestroyImmediate(mr);
            var mf = clone.GetComponent<MeshFilter>();
            if (mf != null) UnityEngine.Object.DestroyImmediate(mf);
        }

        private static TemplateIndex BuildTemplateIndex(GameObject templateRoot)
        {
            var index = new TemplateIndex();
            Transform rootT = templateRoot.transform;

            for (int g = 0; g < NpcAppearance.AllKnownGroups.Length; g++)
            {
                string groupName = NpcAppearance.AllKnownGroups[g];
                Transform group = FindDeep(rootT, groupName);
                if (group == null) continue;

                ActivateHierarchyToModel(group, rootT);
                var paths = new List<string>();
                for (int i = 0; i < group.childCount; i++)
                {
                    Transform child = group.GetChild(i);
                    var smr = child.GetComponent<SkinnedMeshRenderer>();
                    if (smr != null)
                    {
                        child.gameObject.SetActive(false);
                        string rel = RelativePath(rootT, child);
                        if (!index.PartNameToPath.ContainsKey(child.name))
                            index.PartNameToPath[child.name] = rel;
                        index.PartPathToGroup[rel] = groupName;
                        index.AllPartPaths.Add(rel);
                        if (smr.sharedMesh != null && smr.sharedMesh.vertexCount > 0)
                            paths.Add(rel);
                    }
                    else
                    {
                        // Handle nested wearable folders cleanly if present; forbidden folders stay off.
                        foreach (var nested in child.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                        {
                            nested.gameObject.SetActive(false);
                            string rel = RelativePath(rootT, nested.transform);
                            if (!index.PartNameToPath.ContainsKey(nested.gameObject.name))
                                index.PartNameToPath[nested.gameObject.name] = rel;
                            index.PartPathToGroup[rel] = groupName;
                            index.AllPartPaths.Add(rel);
                            if (nested.sharedMesh != null && nested.sharedMesh.vertexCount > 0)
                                paths.Add(rel);
                        }
                    }
                }
                index.GroupPaths[groupName] = paths;
            }

            // Pick up any SMR outside the 43 named groups and switch it off cleanly on the template.
            foreach (var smr in templateRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                string rel = RelativePath(rootT, smr.transform);
                if (!index.PartNameToPath.ContainsKey(smr.gameObject.name))
                    index.PartNameToPath[smr.gameObject.name] = rel;
                if (!index.PartPathToGroup.ContainsKey(rel))
                    index.AllPartPaths.Add(rel);
                smr.gameObject.SetActive(false);
            }
            return index;
        }

        // ---- Shared color & renderer helpers ---------------------------------------------------------

        private static Material EnsureOwnedMaterial(GameObject model, Material sourceMat)
        {
            if (sourceMat == null) return null;
            var holder = model.GetComponent<NpcOwnedMaterial>();
            if (holder == null) holder = model.AddComponent<NpcOwnedMaterial>();

            if (holder.Material == null || holder.SourceMaterial != sourceMat)
            {
                if (holder.Material != null) UnityEngine.Object.Destroy(holder.Material);
                holder.SourceMaterial = sourceMat;
                holder.Material = new Material(sourceMat)
                {
                    name = CleanMatName(sourceMat.name) + " (CoopAvatar)",
                    hideFlags = HideFlags.HideAndDontSave,
                };
            }
            return holder.Material;
        }

        private static Material ResolveCustomizerMaterial(CharacterCustomizer cc, GameObject fallbackRoot = null)
        {
            if (cc != null && cc.mat != null) return cc.mat;
            GameObject root = cc != null ? cc.gameObject : fallbackRoot;
            if (root == null) return null;
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr != null && smr.enabled && smr.sharedMaterial != null)
                    return smr.sharedMaterial;
            }
            return null;
        }

        private static void ApplyWholeBodyColors(Material owned, Material baseMat, NpcAppearance appearance)
        {
            appearance.ResolveBodyShaderColors(
                prop => ReadTemplateRgb(baseMat, prop),
                (prop, rgb) => SetMaterialColorPreservingAlpha(owned, prop, rgb));
        }

        private static Rgb24 ReadTemplateRgb(Material mat, string prop)
        {
            if (mat == null || string.IsNullOrEmpty(prop) || !mat.HasProperty(prop)) return default;
            Color c = mat.GetColor(prop);
            return Rgb24.FromFloats(c.r, c.g, c.b);
        }

        private static void SetMaterialColorPreservingAlpha(Material mat, string prop, Rgb24 rgb)
        {
            if (!rgb.IsSet || mat == null || !mat.HasProperty(prop)) return;
            Color old = mat.GetColor(prop);
            mat.SetColor(prop, new Color(rgb.Rf, rgb.Gf, rgb.Bf, old.a));
        }

        private static bool HasAnyPerPartRgb(NpcAppearance appearance, int slotIndex)
        {
            if (appearance.HasPartColors(slotIndex)) return true;
            return false;
        }

        private static void DeactivateAllWearables(GameObject model)
        {
            for (int i = 0; i < _index.AllPartPaths.Count; i++)
            {
                Transform t = model.transform.Find(_index.AllPartPaths[i]);
                if (t == null) continue;
                var smr = t.GetComponent<SkinnedMeshRenderer>();
                if (smr != null && smr.HasPropertyBlock()) smr.SetPropertyBlock(null);
                if (t.gameObject.activeSelf) t.gameObject.SetActive(false);
            }
        }

        private static void ActivateHierarchyToModel(Transform target, Transform modelRoot)
        {
            for (Transform cur = target; cur != null && cur != modelRoot; cur = cur.parent)
                if (!cur.gameObject.activeSelf) cur.gameObject.SetActive(true);
        }

        private static string RelativePath(Transform root, Transform child)
        {
            if (child == root) return "";
            var stack = new Stack<string>();
            for (Transform cur = child; cur != null && cur != root; cur = cur.parent)
                stack.Push(cur.name);
            return string.Join("/", stack.ToArray());
        }

        private static Transform FindDeep(Transform root, string name)
        {
            if (root == null) return null;
            if (string.Equals(root.name, name, StringComparison.Ordinal)) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDeep(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }

        private static MaterialPropertyBlock EnsureSharedBlock()
        {
            if (_sharedBlock == null) _sharedBlock = new MaterialPropertyBlock();
            return _sharedBlock;
        }

        // ---- World NPC key & catalog helpers ---------------------------------------------------------

        private static string BuildLegacyKey(CharacterCustomizer cc)
        {
            var parts = new List<string>();
            foreach (var smr in cc.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!smr.enabled || smr.sharedMesh == null || smr.bones.Length == 0) continue;
                bool activePart = true;
                for (Transform t = smr.transform; t != cc.transform && t != null; t = t.parent)
                    if (!t.gameObject.activeSelf) { activePart = false; break; }
                if (activePart) parts.Add(smr.gameObject.name);
            }
            if (parts.Count == 0) return null;
            parts.Sort(StringComparer.OrdinalIgnoreCase);

            Material mat = ResolveCustomizerMaterial(cc);
            var sb = new StringBuilder(KeyPrefix);
            sb.Append(CleanMatName(mat != null ? mat.name : ""));
            sb.Append('|');
            sb.Append(string.Join(",", parts));
            return sb.ToString();
        }

        private static bool HasLiveSkinnedBody(GameObject go)
        {
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (smr.enabled && smr.sharedMesh != null && smr.bones.Length > 0) return true;
            return false;
        }

        private static void CacheMaterialCopy(Material mat)
        {
            if (mat == null) return;
            string name = CleanMatName(mat.name);
            if (string.IsNullOrEmpty(name)) return;
            if (_materials.TryGetValue(name, out Material existing) && existing != null) return;

            var copy = new Material(mat)
            {
                name = name,
                hideFlags = HideFlags.HideAndDontSave,
            };
            UnityEngine.Object.DontDestroyOnLoad(copy);
            _materials[name] = copy;
        }

        private static string CleanMatName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string n = raw;
            while (n.EndsWith(" (Instance)", StringComparison.OrdinalIgnoreCase))
                n = n.Substring(0, n.Length - " (Instance)".Length);
            while (n.EndsWith(" (CoopBase)", StringComparison.OrdinalIgnoreCase))
                n = n.Substring(0, n.Length - " (CoopBase)".Length);
            while (n.EndsWith(" (CoopAvatar)", StringComparison.OrdinalIgnoreCase))
                n = n.Substring(0, n.Length - " (CoopAvatar)".Length);
            return n.Replace('|', '_').Replace(',', '_').Trim();
        }

        private static string MakeDisplayName(CharacterCustomizer cc)
        {
            string raw = cc.gameObject.name;
            Transform parent = cc.transform.parent;
            if (parent != null && parent.GetComponent<NPCPlayerCol>() != null) raw = parent.name;
            raw = raw.Replace("(Clone)", "").Trim();
            string name = "NPC: " + raw;

            int n = 2;
            string candidate = name;
            while (_skins.Values.Any(s => string.Equals(s.DisplayName, candidate, StringComparison.OrdinalIgnoreCase)))
                candidate = name + " #" + n++;
            return candidate;
        }
    }
}
