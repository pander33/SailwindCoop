using System.Collections.Generic;
using System.IO;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // -----------------------------------------------------------------
        // Avatar selection: called by CoopBehaviour on handshake / change
        // -----------------------------------------------------------------

        /// <summary>Host-side: remember which avatar bundle a freshly accepted client chose.
        /// Used when their first PlayerState arrives so we instantiate the right model.</summary>
        public void RegisterRemoteAvatarFile(uint netId, string bundleFile)
        {
            uint myId = SessionGateway.LocalNetId(_net);
            if (netId == 0u || (myId != 0u && netId == myId) || _gone.Contains(netId)) return;
            string key = ResolveBundleKey(bundleFile);
            _remoteAvatarFile[netId] = key;
            RefreshNpcCollisions();
        }

        /// <summary>Called when an AvatarChange message arrives (host rebroadcast or our own).
        /// Updates the per-player file map and rebuilds (or restyles in place) the remote avatar.</summary>
        public void ApplyAvatarChange(uint netId, string bundleFile)
        {
            uint myId = SessionGateway.LocalNetId(_net);
            if (netId == 0u || (myId != 0u && netId == myId) || _gone.Contains(netId)) return;
            string key = ResolveBundleKey(bundleFile);
            _remoteAvatarFile[netId] = key;
            _npcRetryAt.Remove(netId); // fresh selection restarts the build/fallback cycle

            if (_remotes.TryGetValue(netId, out var existing) && existing.Go != null)
            {
                if (NpcAppearance.IsNpcKey(key) && existing.NpcLoco != null && existing.Body != null && NpcSkinLibrary.CanBuild)
                {
                    if (ResolveRemoteNpcAppearance(netId, key, out NpcAppearance resolved, out bool isLegacy,
                            out uint tintId, out string sig))
                    {
                        if (string.Equals(existing.AppliedAvatarSignature, sig, System.StringComparison.Ordinal))
                        {
                            RefreshNpcCollisions();
                            return;
                        }

                        if (TryApplyResolvedNpcInPlace(existing, resolved, isLegacy, key, tintId, sig))
                        {
                            Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                                  "' (restyled NPC in place)");
                            RefreshNpcCollisions();
                            return;
                        }
                    }
                }

                Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                      "' (recreating avatar)");
                // Tear down the old avatar; the next PlayerState will rebuild from the new bundle.
                DestroyRemoteAvatarGo(existing);
                _remotes.Remove(netId);
            }
            else
            {
                Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                      "' (avatar not created yet, selection remembered)");
            }

            RefreshNpcCollisions();
        }

        public void OnLocalSelectionChanged()
        {
            RefreshLocalAvatarAppearance();
            RefreshNpcCollisions();
        }

        public bool ResolveLocalPreview(
            string selection,
            out NpcAppearance resolved,
            out bool isLegacy,
            out string legacyKey,
            out uint tintId,
            out string sig)
        {
            resolved = null;
            isLegacy = false;
            legacyKey = "";
            tintId = 0;
            sig = "";

            string clean = NpcAppearance.SanitizeSelection(selection);
            if (!NpcAppearance.IsNpcKey(clean)) return false;

            string wire = clean;
            if (NpcAppearance.IsAutoKey(clean, out _, out bool hasSeed) && !hasSeed)
            {
                string guid = _net != null ? _net.PlayerGuid : "";
                string name = _net != null ? _net.PlayerName : "Player";
                wire = NpcAppearance.FormatAutoWireKey(guid, name);
            }

            uint localId = SessionGateway.LocalNetId(_net);
            uint myId = (SessionGateway.IsConnected(_net) && localId != 0u) ? localId : 1u;
            var peers = CollectSessionAvatarPeers();
            peers[myId] = wire;
            NpcAppearance.ResolvePeerAppearance(myId, wire, peers, out resolved, out isLegacy, out tintId, out sig);
            legacyKey = wire;
            return isLegacy || resolved != null;
        }

        private string ResolveBundleKey(string bundleFile)
        {
            string fallback = AvatarCatalog.HasDefaultBundle ? AvatarCatalog.DefaultBundleFile : NpcAppearance.AutoKey;
            if (string.IsNullOrWhiteSpace(bundleFile)) return fallback;
            string s = NpcAppearance.SanitizeSelection(bundleFile);
            return string.IsNullOrEmpty(s) ? fallback : s;
        }

        private Dictionary<uint, string> CollectSessionAvatarPeers()
        {
            var peers = new Dictionary<uint, string>();
            uint myId = SessionGateway.LocalNetId(_net);
            foreach (var kv in _remoteAvatarFile)
            {
                if (kv.Key == 0u || kv.Key == myId) continue;
                string k = ResolveBundleKey(kv.Value);
                if (!string.IsNullOrEmpty(k)) peers[kv.Key] = k;
            }
            if (_net != null && myId != 0u)
            {
                string localWire = ResolveBundleKey(AvatarCatalog.WireSelection(_net.PlayerGuid, _net.PlayerName));
                if (!string.IsNullOrEmpty(localWire)) peers[myId] = localWire;
            }
            return peers;
        }

        private bool ResolveRemoteNpcAppearance(
            uint netId,
            string key,
            out NpcAppearance resolved,
            out bool isLegacy,
            out uint tintId,
            out string sig)
        {
            if (!NpcAppearance.IsNpcKey(key))
            {
                resolved = null;
                isLegacy = false;
                tintId = 0;
                sig = "";
                return false;
            }
            var peers = CollectSessionAvatarPeers();
            NpcAppearance.ResolvePeerAppearance(netId, key, peers, out resolved, out isLegacy, out tintId, out sig);
            return isLegacy || resolved != null;
        }

        private bool TryApplyResolvedNpcInPlace(
            RemoteAvatar a,
            NpcAppearance resolved,
            bool isLegacy,
            string legacyKey,
            uint tintId,
            string sig)
        {
            if (a == null || a.Go == null || a.Body == null || a.NpcLoco == null) return false;
            bool ok = isLegacy
                ? NpcSkinLibrary.TryRestyleLegacyModel(a.Body.gameObject, legacyKey, tintId)
                : NpcSkinLibrary.TryRestyleModel(a.Body.gameObject, resolved);
            if (!ok) return false;

            SetLayerRecursive(a.Body, a.Go.layer);
            a.AppliedAvatarSignature = sig;
            bool nextFemale = !isLegacy && resolved != null && resolved.IsFemale;
            if (isLegacy != a.AppliedNpcLegacy || nextFemale != a.AppliedNpcFemale)
                a.NpcFitPending = true;
            a.AppliedNpcFemale = nextFemale;
            a.AppliedNpcLegacy = isLegacy;
            return true;
        }

        public void RefreshNpcCollisions()
        {
            RefreshLocalAvatarAppearance();
            if (_remotes.Count == 0 || !NpcSkinLibrary.CanBuild) return;
            List<uint> ids = null;
            foreach (var kv in _remotes)
            {
                if (kv.Value != null && kv.Value.NpcLoco != null && kv.Value.Body != null)
                {
                    if (ids == null) ids = new List<uint>();
                    ids.Add(kv.Key);
                }
            }
            if (ids == null) return;

            var peers = CollectSessionAvatarPeers();
            for (int i = 0; i < ids.Count; i++)
            {
                uint id = ids[i];
                if (!_remotes.TryGetValue(id, out var a) || a == null || a.Go == null || a.Body == null) continue;
                if (!_remoteAvatarFile.TryGetValue(id, out string rawKey)) continue;
                string key = ResolveBundleKey(rawKey);
                if (!NpcAppearance.IsNpcKey(key)) continue;

                NpcAppearance.ResolvePeerAppearance(id, key, peers,
                    out NpcAppearance resolved, out bool isLegacy, out uint tintId, out string sig);
                if (string.Equals(a.AppliedAvatarSignature, sig, System.StringComparison.Ordinal)) continue;

                if (TryApplyResolvedNpcInPlace(a, resolved, isLegacy, key, tintId, sig))
                    Plugin.Logger.LogInfo("[PlayerSync] Refreshed NPC collision NetId=" + id);
            }
        }

        private RemoteAvatar CreateLocalAvatar(string bundleFile)
        {
            _localAvatarKey = bundleFile;
            if (NpcSkinLibrary.IsNpcKey(bundleFile) && !NpcSkinLibrary.CanBuild)
                NpcSkinLibrary.Scan(force: false);

            RemoteAvatar bundled = TryCreateBundledAvatar(0u, bundleFile, isLocal: true);
            if (bundled != null) return bundled;
            return CreatePrimitiveAvatar(0u, isLocal: true);
        }

        private RemoteAvatar CreateAvatar(uint netId)
        {
            string bundleFile;
            if (!_remoteAvatarFile.TryGetValue(netId, out bundleFile))
                bundleFile = AvatarCatalog.HasDefaultBundle ? AvatarCatalog.DefaultBundleFile : NpcAppearance.AutoKey;
            else
                bundleFile = ResolveBundleKey(bundleFile);
            RemoteAvatar bundled = TryCreateBundledAvatar(netId, bundleFile, isLocal: false);
            if (bundled != null) return bundled;
            return CreatePrimitiveAvatar(netId, isLocal: false);
        }

        private RemoteAvatar CreatePrimitiveAvatar(uint netId, bool isLocal)
        {
            string goName = isLocal ? "CoopLocalAvatar" : ("CoopPlayer_" + netId);
            var go = new GameObject(goName);
            go.name = goName;

            // Put the avatar on a layer the render camera actually draws. The local
            // player sits on a "Player" layer the first-person camera culls (so you
            // don't see your own body); we must avoid that layer and pick one in the
            // camera's culling mask.
            go.layer = PickVisibleLayer();

            // CreatePrimitive's Standard material doesn't render reliably in the shipped
            // build. Use unlit, always-visible materials for the simple Stage 3 proxy.
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) sh = Shader.Find("Standard");

            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "Body";
            body.transform.SetParent(go.transform, false);
            body.transform.localPosition = new Vector3(0f, -0.45f, 0f);
            body.transform.localScale = new Vector3(0.45f, 0.65f, 0.45f);
            body.layer = go.layer;
            var bodyCol = body.GetComponent<Collider>();
            if (bodyCol != null) Object.Destroy(bodyCol);
            SetUnlit(body.GetComponent<Renderer>(), sh, new Color(0.15f, 0.6f, 1f));

            var head = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            head.name = "Head";
            head.transform.SetParent(go.transform, false);
            head.transform.localPosition = new Vector3(0f, 0.35f, 0f);
            head.transform.localScale = new Vector3(0.32f, 0.32f, 0.32f);
            head.layer = go.layer;
            var headCol = head.GetComponent<Collider>();
            if (headCol != null) Object.Destroy(headCol);
            SetUnlit(head.GetComponent<Renderer>(), sh, new Color(0.95f, 0.85f, 0.65f));

            var look = GameObject.CreatePrimitive(PrimitiveType.Cube);
            look.name = "LookDir";
            look.transform.SetParent(head.transform, false);
            look.transform.localPosition = new Vector3(0f, 0f, 0.28f);
            look.transform.localScale = new Vector3(0.08f, 0.08f, 0.22f);
            look.layer = go.layer;
            var lookCol = look.GetComponent<Collider>();
            if (lookCol != null) Object.Destroy(lookCol);
            SetUnlit(look.GetComponent<Renderer>(), sh, new Color(0.1f, 0.1f, 0.12f));

            Plugin.Logger.LogInfo("[PlayerSync] Avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  " shader='" + (sh != null ? sh.name : "NO") +
                                  "' layer=" + go.layer);

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created player avatar " + (isLocal ? "local" : ("NetId=" + netId)));
            return new RemoteAvatar { NetId = isLocal ? 0u : netId, Go = go, Body = body.transform, Head = head.transform };
        }

        private RemoteAvatar TryCreateBundledAvatar(uint netId, string bundleFile, bool isLocal = false)
        {
            // NPC-скин: строится из клона игрового NPC, а не из бандла. При неудаче
            // (шаблон ещё не захвачен — остров с NPC не подгружался) — обычный fallback.
            if (NpcSkinLibrary.IsNpcKey(bundleFile))
            {
                RemoteAvatar npc = TryCreateNpcAvatar(netId, bundleFile, isLocal);
                if (npc != null)
                {
                    if (isLocal) _localNpcRetryAt = 0f;
                    else _npcRetryAt.Remove(netId);
                    return npc;
                }
                // Remember the debt: retry periodically and rebuild the
                // avatar with the NPC skin once a template gets captured.
                if (isLocal) _localNpcRetryAt = Time.realtimeSinceStartup + NpcRetrySec;
                else _npcRetryAt[netId] = Time.realtimeSinceStartup + NpcRetrySec;
                Plugin.Logger.LogWarning("[PlayerSync] NPC skin unavailable (template missing), fallback to " +
                                         AvatarCatalog.DefaultBundleFile + "; retry scheduled");
                bundleFile = AvatarCatalog.DefaultBundleFile;
            }

            GameObject prefab = GetAvatarPrefab(bundleFile);
            if (prefab == null) return null;

            var go = new GameObject(isLocal ? "CoopLocalAvatar" : ("CoopPlayer_" + netId));
            var model = Object.Instantiate(prefab);
            model.name = prefab.name;
            model.transform.SetParent(go.transform, false);
            float verticalOffset = AvatarVerticalOffset;
            model.transform.localPosition = new Vector3(0f, verticalOffset, 0f);
            model.transform.localRotation = Quaternion.identity;
            model.transform.localScale = Vector3.one;
            var offsetDriver = model.AddComponent<AvatarVisualOffsetDriver>();
            offsetDriver.OffsetY = verticalOffset;
            int layer = PickVisibleLayer();
            SetLayerRecursive(go.transform, layer);
            StripColliders(go);
            StripRigidbodies(go);

            var animator = model.GetComponentInChildren<Animator>(true);
            bool hasSpeed = false;
            bool hasTurn = false;
            bool hasCrouchFloat = false;
            bool hasCrouchBool = false;
            bool hasIsCrouching = false;
            if (animator != null)
            {
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.updateMode = AnimatorUpdateMode.Normal;
                animator.applyRootMotion = false;
                animator.enabled = true;
                foreach (var p in animator.parameters)
                {
                    if (p.type == AnimatorControllerParameterType.Float)
                    {
                        if (p.name == "Speed") hasSpeed = true;
                        if (p.name == "Turn") hasTurn = true;
                        if (p.name == "Crouch") hasCrouchFloat = true;
                    }
                    else if (p.type == AnimatorControllerParameterType.Bool)
                    {
                        if (p.name == "Crouch") hasCrouchBool = true;
                        if (p.name == "IsCrouching") hasIsCrouching = true;
                    }
                }
                Plugin.Logger.LogInfo("[PlayerSync] Animator params: Speed=" + hasSpeed +
                                      ", Turn=" + hasTurn +
                                      ", CrouchFloat=" + hasCrouchFloat +
                                      ", CrouchBool=" + hasCrouchBool +
                                      ", IsCrouching=" + hasIsCrouching);
            }

            Transform head = null, spine = null, chest = null, neck = null;
            if (animator != null && animator.isHuman)
            {
                try
                {
                    head = animator.GetBoneTransform(HumanBodyBones.Head);
                    neck = animator.GetBoneTransform(HumanBodyBones.Neck);
                    spine = animator.GetBoneTransform(HumanBodyBones.Spine);
                    chest = animator.GetBoneTransform(HumanBodyBones.Chest);
                    if (chest == null) chest = animator.GetBoneTransform(HumanBodyBones.UpperChest);
                }
                catch { }
            }
            if (head == null) head = FindFirstChild(model.transform, "Head", "mixamorig:Head", "Neck", "mixamorig:Neck");
            if (neck == null) neck = FindFirstChild(model.transform, "Neck", "mixamorig:Neck");
            if (spine == null) spine = FindFirstChild(model.transform, "Spine", "Spine_01", "mixamorig:Spine");
            if (chest == null) chest = FindFirstChild(model.transform, "Spine1", "Chest", "Spine_02", "mixamorig:Spine1", "mixamorig:Spine2");
            var pose = model.AddComponent<AvatarPoseDriver>();
            pose.Spine = spine;
            pose.Chest = chest;
            pose.Neck = neck;
            pose.Head = head;
            pose.PhaseOffset = isLocal ? 0.42f : (netId * 1.73f) % 6.283f;
            pose.CaptureBase();

            var sitDriver = model.AddComponent<AvatarSitDriver>();
            sitDriver.SourceAnimator = animator;
            sitDriver.RestoreBind = animator == null;
            offsetDriver.SitDriver = sitDriver;

            AvatarArmIk ik = AvatarArmIk.TryCreate(go.transform, model.transform, animator);
            if (ik != null) ik.RestoreBind = false;
            var rig = model.AddComponent<AvatarRigDriver>();
            rig.Offset = offsetDriver;
            rig.Sit = sitDriver;
            rig.Pose = pose;
            rig.Ik = ik;
            rig.IkRoot = go.transform;
            rig.IkAnimator = animator;
            rig.IkRetryFrames = ik == null && animator != null ? 30 : 0;
            rig.PoseRetryFrames = animator != null && animator.isHuman && (head == null || neck == null || spine == null) ? 30 : 0;

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created avatar.bundle avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  ", head=" + (head != null ? head.name : "none") +
                                  ", offsetY=" + verticalOffset.ToString("F2"));
            Plugin.Logger.LogInfo("[PlayerSync] Pose bones: spine=" + (spine != null ? spine.name : "none") +
                                  ", chest=" + (chest != null ? chest.name : "none") +
                                  ", neck=" + (neck != null ? neck.name : "none") +
                                  ", arms=" + ArmsText(ik));
            return new RemoteAvatar
            {
                NetId = isLocal ? 0u : netId,
                Go = go,
                Body = model.transform,
                Head = head,
                Animator = animator,
                PoseDriver = pose,
                SitDriver = sitDriver,
                HeadDrivenByAnimator = animator != null || (head != null && head.parent != go.transform),
                HasSpeedParam = hasSpeed,
                HasTurnParam = hasTurn,
                HasCrouchFloatParam = hasCrouchFloat,
                HasCrouchBoolParam = hasCrouchBool,
                HasIsCrouchingParam = hasIsCrouching,
                VisualOffsetY = verticalOffset,
                Rig = rig,
            };
        }

        /// <summary>
        /// Аватар из NPC-скина. Модель — клон игрового NPC (кости в естественной позе),
        /// без Animator: походку, приседание и взгляд ведёт NpcLocomotionDriver.
        /// Он восстанавливает исходные повороты костей каждый кадр, поэтому поза
        /// не накапливается. Сетевой корень и вертикальная подгонка остаются отдельными.
        /// </summary>
        private RemoteAvatar TryCreateNpcAvatar(uint netId, string key, bool isLocal = false)
        {
            NpcAppearance resolved;
            bool isLegacy;
            uint tintId;
            string sig;
            string legacyKey = key;
            if (isLocal)
            {
                if (!ResolveLocalPreview(key, out resolved, out isLegacy, out legacyKey, out tintId, out sig))
                    return null;
            }
            else
            {
                if (!ResolveRemoteNpcAppearance(netId, key, out resolved, out isLegacy, out tintId, out sig))
                    return null;
            }

            GameObject model = isLegacy
                ? NpcSkinLibrary.BuildLegacyModel(legacyKey, tintId)
                : NpcSkinLibrary.BuildModel(resolved);
            if (model == null) return null;

            var go = new GameObject(isLocal ? "CoopLocalAvatar" : ("CoopPlayer_" + netId));
            // worldPositionStays:false сохраняет локальный TRS модели — масштаб шаблона
            // (lossyScale исходного NPC) НЕ сбрасываем в 1, иначе получится великан.
            model.transform.SetParent(go.transform, false);
            float verticalOffset = AvatarVerticalOffset;
            model.transform.localPosition = new Vector3(0f, verticalOffset, 0f);
            model.transform.localRotation = Quaternion.identity;
            var offsetDriver = model.AddComponent<AvatarVisualOffsetDriver>();
            offsetDriver.OffsetY = verticalOffset;
            SetLayerRecursive(go.transform, PickVisibleLayer());
            StripColliders(go);
            StripRigidbodies(go);

            Transform head = FindChildRecursive(model.transform, "Head");
            if (head == null) head = FindChildRecursive(model.transform, "Neck");

            var loco = model.AddComponent<NpcLocomotionDriver>();
            loco.Setup();
            loco.PhaseOffset = isLocal ? 0.42f : (netId * 1.73f) % 6.283f;
            offsetDriver.NpcLoco = loco;
            AvatarArmIk ik = AvatarArmIk.TryCreate(go.transform, model.transform, null);
            // Плечо и локоть каждый кадр сбрасывает походка; если она не поднялась — сам IK.
            if (ik != null) ik.RestoreBind = !loco.Ready;
            var rig = model.AddComponent<AvatarRigDriver>();
            rig.Offset = offsetDriver;
            rig.Loco = loco;
            rig.Ik = ik;

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created NPC skin avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  ", head=" + (head != null ? head.name : "none") +
                                  ", offsetY=" + verticalOffset.ToString("F2") +
                                  ", scale=" + model.transform.localScale.x.ToString("F2") +
                                  ", loco=" + loco.Ready +
                                  ", arms=" + ArmsText(ik));
            return new RemoteAvatar
            {
                NetId = isLocal ? 0u : netId,
                Go = go,
                Body = model.transform,
                Head = head,
                Animator = null,
                PoseDriver = null,
                // Не даём ApplyAvatarPolish крутить кость головы: формула локального
                // поворота рассчитана на голову-примитив (прямой ребёнок корня), а у
                // скелетной кости родитель — шея, и та же формула сворачивает шею.
                HeadDrivenByAnimator = true,
                VisualOffsetY = verticalOffset,
                NpcLoco = loco,
                NpcFitPending = true,
                Rig = rig,
                AppliedAvatarSignature = sig,
                AppliedNpcFemale = !isLegacy && resolved != null && resolved.IsFemale,
                AppliedNpcLegacy = isLegacy,
            };
        }

        private static string ArmsText(AvatarArmIk ik)
        {
            if (ik == null) return "none";
            return (ik.RightUsable ? "R" : "-") + (ik.LeftUsable ? "L" : "-");
        }

        /// <summary>
        /// Разовая вертикальная подгонка NPC-аватара: ставим ноги (низ skinned-bounds) на ту же
        /// локальную высоту, где у bundle-модели находится пивот (VisualOffsetY). Масштаб клона
        /// зависит от захваченного NPC, поэтому фиксированный конфиг-оффсет сам по себе не
        /// гарантирует ноги на палубе. Отложено до валидных bounds (первые кадры они пустые).
        /// </summary>
        private void FitNpcBody(RemoteAvatar a)
        {
            try
            {
                if (a.Body == null || a.Go == null) { a.NpcFitPending = false; return; }
                var drv = a.Body.GetComponent<AvatarVisualOffsetDriver>();
                // Wait until upright and stationary so crouching/sitting/lying blends or leg lift do not bake into VisualOffsetY.
                if (a.Sitting || (a.Hands & (PlayerStateMsg.Sitting | PlayerStateMsg.Lying)) != 0 ||
                    a.AnimTargetCrouch > 0.02f || a.AnimCrouch > 0.02f || a.NpcTargetSpeedMps > 0.15f ||
                    (drv != null && !drv.IsStandingUpright))
                    return;

                var rends = a.Body.GetComponentsInChildren<Renderer>();
                if (rends.Length == 0) { a.NpcFitPending = false; return; }

                Bounds wb = default(Bounds);
                bool hasBounds = false;
                for (int i = 0; i < rends.Length; i++)
                {
                    Renderer r = rends[i];
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    Bounds b = r.bounds;
                    if (b.size.sqrMagnitude < 0.0001f) continue;
                    if (!hasBounds) { wb = b; hasBounds = true; }
                    else wb.Encapsulate(b);
                }
                if (!hasBounds || wb.size.y < 0.5f) return; // bounds ещё не готовы — повторим в следующем кадре

                float feetLocalY = a.Go.transform.InverseTransformPoint(
                    new Vector3(wb.center.x, wb.min.y, wb.center.z)).y;
                float shift = AvatarVerticalOffset - feetLocalY;
                a.VisualOffsetY += shift;
                if (drv != null) drv.OffsetY = a.VisualOffsetY;
                var lp = a.Body.localPosition;
                lp.y = a.VisualOffsetY;
                a.Body.localPosition = lp;
                a.NpcFitPending = false;
                Plugin.Logger.LogInfo("[PlayerSync] NPC body fit: shift=" + shift.ToString("F2") +
                                      ", offsetY=" + a.VisualOffsetY.ToString("F2"));
            }
            catch (System.Exception e)
            {
                a.NpcFitPending = false;
                Plugin.Logger.LogWarning("[PlayerSync] FitNpcBody: " + e.Message);
            }
        }

        private GameObject GetAvatarPrefab(string bundleFile)
        {
            if (string.IsNullOrWhiteSpace(bundleFile)) bundleFile = AvatarCatalog.DefaultBundleFile;
            string key = bundleFile.Trim();

            // Cache hit — return the same prefab for repeat instantiations.
            if (_prefabCache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            string path = AvatarCatalog.ResolvePath(key);
            if (string.IsNullOrEmpty(path))
            {
                // Fallback chain: requested bundle missing locally -> default avatar.bundle -> primitive.
                if (!string.Equals(key, AvatarCatalog.DefaultBundleFile, System.StringComparison.OrdinalIgnoreCase))
                {
                    Plugin.Logger.LogWarning("[PlayerSync] '" + key + "' not found, fallback to " +
                                             AvatarCatalog.DefaultBundleFile);
                    return GetAvatarPrefab(AvatarCatalog.DefaultBundleFile);
                }
                Plugin.Logger.LogInfo("[PlayerSync] " + AvatarCatalog.DefaultBundleFile +
                                      " not found, using primitive avatar");
                return null;
            }

            var bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null)
            {
                Plugin.Logger.LogWarning("[PlayerSync] Failed to load " + key + ": " + path +
                                         " (" + ReadBundleHeader(path) + ")");
                if (!string.Equals(key, AvatarCatalog.DefaultBundleFile, System.StringComparison.OrdinalIgnoreCase))
                    return GetAvatarPrefab(AvatarCatalog.DefaultBundleFile);
                return null;
            }

            var prefab = bundle.LoadAsset<GameObject>("Modular Fantasy Character");
            if (prefab == null) prefab = bundle.LoadAsset<GameObject>("Modular Fantasy Character.prefab");
            if (prefab == null) prefab = bundle.LoadAsset<GameObject>("Cowboy");
            var names = bundle.GetAllAssetNames();
            string listed = names != null && names.Length > 0 ? string.Join(", ", names) : "<empty>";
            Plugin.Logger.LogInfo("[PlayerSync] " + key + " assets: " + listed);

            if (prefab == null && names != null)
                prefab = PickAvatarPrefab(bundle, names, "modular fantasy character");
            if (prefab == null && names != null)
                prefab = PickAvatarPrefab(bundle, names, preferCowboy: true);
            if (prefab == null && names != null)
                prefab = PickAvatarPrefab(bundle, names, preferCowboy: false);

            if (prefab == null)
            {
                Plugin.Logger.LogWarning("[PlayerSync] In " + key + " GameObject prefab not found");
                bundle.Unload(false);
                if (!string.Equals(key, AvatarCatalog.DefaultBundleFile, System.StringComparison.OrdinalIgnoreCase))
                    return GetAvatarPrefab(AvatarCatalog.DefaultBundleFile);
                return null;
            }

            _bundleCache[key] = bundle;
            _prefabCache[key] = prefab;
            Plugin.Logger.LogInfo("[PlayerSync] Loaded '" + key + "' prefab '" + prefab.name + "'");
            return prefab;
        }

        /// <summary>How far the model stands below the networked player position, the same for
        /// every player. It was a config entry (two, host and client) until 2026-10-10.</summary>
        private const float AvatarVerticalOffset = -0.6f;

        private GameObject PickAvatarPrefab(AssetBundle bundle, string[] names, string contains)
        {
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (name.ToLowerInvariant().IndexOf(contains) < 0) continue;

                var go = bundle.LoadAsset<GameObject>(name);
                if (go != null)
                {
                    Plugin.Logger.LogInfo("[PlayerSync] selected asset '" + name + "' -> '" + go.name + "'");
                    return go;
                }
            }
            return null;
        }

        private GameObject PickAvatarPrefab(AssetBundle bundle, string[] names, bool preferCowboy)
        {
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (preferCowboy && name.ToLowerInvariant().IndexOf("cowboy") < 0) continue;

                var go = bundle.LoadAsset<GameObject>(name);
                if (go != null)
                {
                    Plugin.Logger.LogInfo("[PlayerSync] selected asset '" + name + "' -> '" + go.name + "'");
                    return go;
                }
            }
            return null;
        }

        private string ReadBundleHeader(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                int n = Mathf.Min(bytes.Length, 96);
                string header = System.Text.Encoding.ASCII.GetString(bytes, 0, n).Replace('\0', ' ');
                return header.Trim();
            }
            catch (System.Exception e)
            {
                return "header read failed: " + e.Message;
            }
        }

        private void SetUnlit(Renderer rend, Shader sh, Color color)
        {
            if (rend == null) return;
            var mat = new Material(sh) { color = color };
            rend.material = mat;
            rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            rend.receiveShadows = false;
        }

        private void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null) return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }

        private void StripColliders(GameObject root)
        {
            if (root == null) return;
            foreach (var col in root.GetComponentsInChildren<Collider>(true))
                if (col != null) Object.Destroy(col);
        }

        private void StripRigidbodies(GameObject root)
        {
            if (root == null) return;
            foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Object.Destroy(rb);
        }

        private Transform FindFirstChild(Transform root, params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                Transform found = FindChildRecursive(root, names[i]);
                if (found != null) return found;
            }
            return null;
        }

        private Transform FindChildRecursive(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>Pick a layer the active camera renders, avoiding the player's culled layer.</summary>
        private int PickVisibleLayer()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                // Highest-depth enabled camera is usually the main render camera.
                Camera best = null;
                foreach (var c in Camera.allCameras)
                    if (c.enabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
                cam = best;
            }

            int mask = cam != null ? cam.cullingMask : ~0;
            int playerLayer = _localPlayer != null ? _localPlayer.gameObject.layer : -1;

            // Prefer Default(0) if rendered and not the player's layer.
            if ((mask & 1) != 0 && playerLayer != 0) return 0;
            for (int l = 0; l < 32; l++)
                if (l != playerLayer && (mask & (1 << l)) != 0) return l;
            return 0;
        }
    }
}
