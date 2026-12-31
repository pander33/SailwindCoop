using System.Collections.Generic;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // Avatar selection: called by CoopBehaviour on handshake / change

        private static Material _primBodyMat;
        private static Material _primHeadMat;
        private static Material _primLookMat;
        private static Material _primitiveShadowMaterial;

        /// <summary>Host-side: remember which NPC avatar appearance a freshly accepted client chose.
        /// Used when their first PlayerState arrives so we instantiate the right model.</summary>
        public void RegisterRemoteAvatarFile(uint netId, string avatarKey)
        {
            uint myId = SessionGateway.LocalNetId();
            if (netId == 0u || (myId != 0u && netId == myId) || _gone.Contains(netId)) return;
            string key = ResolveAvatarKey(avatarKey);
            _remoteAvatarFile[netId] = key;
            RefreshNpcCollisions();
        }

        /// <summary>Called when an AvatarChange message arrives (host rebroadcast or our own).
        /// Updates the per-player appearance map and restyles in place (or schedules rebuild).</summary>
        public void ApplyAvatarChange(uint netId, string avatarKey)
        {
            uint myId = SessionGateway.LocalNetId();
            if (netId == 0u || (myId != 0u && netId == myId) || _gone.Contains(netId)) return;
            string key = ResolveAvatarKey(avatarKey);
            _remoteAvatarFile[netId] = key;

            if (_remotes.TryGetValue(netId, out var existing) && existing.Go != null)
            {
                if (existing.NpcLoco != null && existing.Body != null && NpcSkinLibrary.CanBuild)
                {
                    _npcRetryAt.Remove(netId);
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
                else if (existing.NpcLoco == null && !NpcSkinLibrary.CanBuild)
                {
                    // Primitive fallback is already waiting for an NPC template; preserve an existing
                    // earlier deadline so rapid slider tweaks do not starve template capture retries.
                    if (!_npcRetryAt.ContainsKey(netId))
                        _npcRetryAt[netId] = Time.realtimeSinceStartup + NpcRetrySec;
                    RefreshNpcCollisions();
                    return;
                }

                _npcRetryAt.Remove(netId);
                Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                      "' (recreating avatar)");
                DestroyRemoteAvatarGo(existing);
                _remotes.Remove(netId);
            }
            else
            {
                _npcRetryAt.Remove(netId);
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
            string wire = ResolveAvatarKey(selection);
            if (NpcAppearance.IsAutoKey(wire, out _, out bool hasSeed) && !hasSeed)
            {
                var coop = Runtime.CoopBehaviour.Instance;
                string guid = coop?.LocalProfileGuid ?? "";
                string name = coop?.LocalPlayerName ?? "Player";
                wire = NpcAppearance.FormatAutoWireKey(guid, name);
            }

            uint localId = SessionGateway.LocalNetId();
            uint myId = (SessionGateway.IsConnected() && localId != 0u) ? localId : 1u;
            var peers = CollectSessionAvatarPeers();
            peers[myId] = wire;
            NpcAppearance.ResolvePeerAppearance(myId, wire, peers, out resolved, out isLegacy, out tintId, out sig);
            legacyKey = wire;
            return isLegacy || resolved != null;
        }

        private static string ResolveAvatarKey(string raw)
            => NpcAppearance.NormalizeNpcSelection(raw);

        private Dictionary<uint, string> CollectSessionAvatarPeers()
        {
            var peers = new Dictionary<uint, string>();
            uint myId = SessionGateway.LocalNetId();
            foreach (var kv in _remoteAvatarFile)
            {
                if (kv.Key == 0u || kv.Key == myId) continue;
                peers[kv.Key] = ResolveAvatarKey(kv.Value);
            }
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop != null && myId != 0u)
            {
                peers[myId] = ResolveAvatarKey(AvatarCatalog.WireSelection(coop.LocalProfileGuid, coop.LocalPlayerName));
            }
            return peers;
        }

        internal bool ShowCrewPortrait(uint netId, NpcPreviewStudio studio)
        {
            var peers = CollectSessionAvatarPeers();
            if (!peers.TryGetValue(netId, out string key)) return false;
            NpcAppearance.ResolvePeerAppearance(netId, key, peers, out var appearance, out bool legacy,
                out uint tint, out string signature);
            return legacy ? studio.ShowLegacyKey(key, tint, signature)
                : appearance != null && studio.ShowAppearance(appearance, signature);
        }

        private bool ResolveRemoteNpcAppearance(
            uint netId,
            string key,
            out NpcAppearance resolved,
            out bool isLegacy,
            out uint tintId,
            out string sig)
        {
            string normalized = ResolveAvatarKey(key);
            var peers = CollectSessionAvatarPeers();
            NpcAppearance.ResolvePeerAppearance(netId, normalized, peers, out resolved, out isLegacy, out tintId, out sig);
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
            if (!ok && isLegacy && NpcSkinLibrary.CanBuild)
            {
                ulong fbSeed = NpcAppearance.ComputeIdentitySeed("", legacyKey);
                NpcAppearance fallback = NpcAppearance.FromSeed(fbSeed);
                ok = NpcSkinLibrary.TryRestyleModel(a.Body.gameObject, fallback);
                if (ok) sig = "fallback:" + fbSeed.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            }
            if (!ok) return false;

            SetLayerRecursive(a.Body, a.Go.layer);
            a.AppliedAvatarSignature = sig;
            a.NpcFitPending = true;
            a.NpcFitReadyFrame = Time.frameCount + 1;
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
                string key = ResolveAvatarKey(rawKey);

                NpcAppearance.ResolvePeerAppearance(id, key, peers,
                    out NpcAppearance resolved, out bool isLegacy, out uint tintId, out string sig);
                if (string.Equals(a.AppliedAvatarSignature, sig, System.StringComparison.Ordinal)) continue;

                if (TryApplyResolvedNpcInPlace(a, resolved, isLegacy, key, tintId, sig))
                    Plugin.Logger.LogInfo("[PlayerSync] Refreshed NPC collision NetId=" + id);
            }
        }

        private RemoteAvatar CreateLocalAvatar(string avatarKey)
        {
            string key = ResolveAvatarKey(avatarKey);
            _localAvatarKey = key;
            if (!NpcSkinLibrary.CanBuild)
                NpcSkinLibrary.Scan(force: false);

            RemoteAvatar npc = TryCreateNpcAvatar(0u, key, isLocal: true);
            if (npc != null)
            {
                _localNpcRetryAt = 0f;
                return npc;
            }

            if (!NpcSkinLibrary.CanBuild)
            {
                _localNpcRetryAt = Time.realtimeSinceStartup + NpcRetrySec;
                Plugin.Logger.LogWarning("[PlayerSync] NPC template missing for local avatar; using primitive fallback (retry scheduled)");
            }
            else
            {
                _localNpcRetryAt = 0f;
                Plugin.Logger.LogWarning("[PlayerSync] Failed to build local NPC avatar; using primitive fallback");
            }
            return CreatePrimitiveAvatar(0u, isLocal: true);
        }

        private RemoteAvatar CreateAvatar(uint netId)
        {
            string key = _remoteAvatarFile.TryGetValue(netId, out string stored)
                ? ResolveAvatarKey(stored)
                : NpcAppearance.AutoKey;

            if (!NpcSkinLibrary.CanBuild)
                NpcSkinLibrary.Scan(force: false);

            RemoteAvatar npc = TryCreateNpcAvatar(netId, key, isLocal: false);
            if (npc != null)
            {
                _npcRetryAt.Remove(netId);
                npc.Renderers = new LocalAvatarRenderers(npc, null);
                return npc;
            }

            if (!NpcSkinLibrary.CanBuild)
            {
                _npcRetryAt[netId] = Time.realtimeSinceStartup + NpcRetrySec;
                Plugin.Logger.LogWarning("[PlayerSync] NPC template missing for NetId=" + netId +
                                         "; using primitive fallback (retry scheduled)");
            }
            else
            {
                _npcRetryAt.Remove(netId);
                Plugin.Logger.LogWarning("[PlayerSync] Failed to build NPC avatar for NetId=" + netId +
                                         "; using primitive fallback");
            }
            RemoteAvatar primitive = CreatePrimitiveAvatar(netId, isLocal: false);
            primitive.Renderers = new LocalAvatarRenderers(primitive, null);
            return primitive;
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

            const float PrimitiveBodyOffsetY = -0.45f;
            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "Body";
            body.transform.SetParent(go.transform, false);
            body.transform.localPosition = new Vector3(0f, PrimitiveBodyOffsetY, 0f);
            body.transform.localScale = new Vector3(0.45f, 0.65f, 0.45f);
            body.layer = go.layer;
            var bodyCol = body.GetComponent<Collider>();
            if (bodyCol != null) Object.Destroy(bodyCol);
            var bodyRenderer = body.GetComponent<Renderer>();
            // The unlit fallback is deliberately visible in third person but lacks a shadow pass.
            // Keep Unity's shared default primitive material for its shadow-only body and head.
            if (isLocal && _primitiveShadowMaterial == null) _primitiveShadowMaterial = bodyRenderer.sharedMaterial;
            SetSharedUnlit(bodyRenderer, ref _primBodyMat, sh, new Color(0.15f, 0.6f, 1f));

            var head = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            head.name = "Head";
            head.transform.SetParent(go.transform, false);
            head.transform.localPosition = new Vector3(0f, 0.35f, 0f);
            head.transform.localScale = new Vector3(0.32f, 0.32f, 0.32f);
            head.layer = go.layer;
            var headCol = head.GetComponent<Collider>();
            if (headCol != null) Object.Destroy(headCol);
            SetSharedUnlit(head.GetComponent<Renderer>(), ref _primHeadMat, sh, new Color(0.95f, 0.85f, 0.65f));

            var look = GameObject.CreatePrimitive(PrimitiveType.Cube);
            look.name = "LookDir";
            look.transform.SetParent(head.transform, false);
            look.transform.localPosition = new Vector3(0f, 0f, 0.28f);
            look.transform.localScale = new Vector3(0.08f, 0.08f, 0.22f);
            look.layer = go.layer;
            var lookCol = look.GetComponent<Collider>();
            if (lookCol != null) Object.Destroy(lookCol);
            SetSharedUnlit(look.GetComponent<Renderer>(), ref _primLookMat, sh, new Color(0.1f, 0.1f, 0.12f));

            Plugin.Logger.LogInfo("[PlayerSync] Avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  " shader='" + (sh != null ? sh.name : "NO") +
                                  "' layer=" + go.layer);

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created primitive fallback avatar " + (isLocal ? "local" : ("NetId=" + netId)));
            return new RemoteAvatar
            {
                NetId = isLocal ? 0u : netId,
                Go = go,
                Body = body.transform,
                Head = head.transform,
                VisualOffsetY = PrimitiveBodyOffsetY,
            };
        }

        /// <summary>
        /// Аватар из игрового модульного NPC-скина. Модель — клон игрового NPC (кости в естественной позе),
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
            if (model == null && isLegacy && NpcSkinLibrary.CanBuild)
            {
                ulong fbSeed = NpcAppearance.ComputeIdentitySeed("", legacyKey);
                model = NpcSkinLibrary.BuildModel(NpcAppearance.FromSeed(fbSeed));
                if (model != null)
                    sig = "fallback:" + fbSeed.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            }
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
            AvatarArmIk ik = AvatarArmIk.TryCreate(go.transform, model.transform);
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
            var avatar = new RemoteAvatar
            {
                NetId = isLocal ? 0u : netId,
                Go = go,
                Body = model.transform,
                Head = head,
                // Не даём ApplyAvatarPolish крутить кость головы напрямую: формула локального
                // поворота рассчитана на голову-примитив (прямой ребёнок корня), а у
                // скелетной кости родитель — шея, и взгляд ведёт NpcLocomotionDriver.
                SkeletalHead = true,
                VisualOffsetY = verticalOffset,
                NpcLoco = loco,
                NpcFitPending = true,
                NpcFitReadyFrame = Time.frameCount + 1,
                Rig = rig,
                AppliedAvatarSignature = sig,
            };
            rig.OwnerAvatar = avatar;
            return avatar;
        }

        private static string ArmsText(AvatarArmIk ik)
        {
            if (ik == null) return "none";
            return (ik.RightUsable ? "R" : "-") + (ik.LeftUsable ? "L" : "-");
        }

        /// <summary>
        /// Разовая вертикальная подгонка NPC-аватара: ставим ноги (низ skinned-bounds) на базовую
        /// локальную высоту опоры (VisualOffsetY). Масштаб клона зависит от захваченного NPC,
        /// поэтому фиксированный оффсет сам по себе не гарантирует ноги на палубе.
        /// Отложено до валидных bounds (первые кадры они пустые).
        /// </summary>
        private static readonly List<Renderer> FitRenderersScratch = new List<Renderer>(16);

        private void FitNpcBody(RemoteAvatar a)
        {
            try
            {
                if (a.Body == null || a.Go == null) { a.NpcFitPending = false; return; }
                if (Time.frameCount < a.NpcFitReadyFrame) return;
                if (StepSignal.Swims(a.Hands)) return;
                if (a.NetId != 0u && (!a.HasLastRecvSample || StepSignal.Ground(a.Hands) == StepGround.None))
                    return;
                var drv = a.Body.GetComponent<AvatarVisualOffsetDriver>();
                // Wait until upright and stationary so crouching/sitting/lying blends or leg lift do not bake into VisualOffsetY.
                if (a.Sitting || (a.Hands & (PlayerStateMsg.Sitting | PlayerStateMsg.Lying)) != 0 ||
                    a.AnimTargetCrouch > 0.02f || a.NpcTargetSpeedMps > 0.15f ||
                    (drv != null && !drv.IsStandingUpright))
                    return;

                FitRenderersScratch.Clear();
                a.Body.GetComponentsInChildren(false, FitRenderersScratch);
                if (FitRenderersScratch.Count == 0) { a.NpcFitPending = false; return; }

                Bounds wb = default(Bounds);
                bool hasBounds = false;
                for (int i = 0; i < FitRenderersScratch.Count; i++)
                {
                    Renderer r = FitRenderersScratch[i];
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    var smr = r as SkinnedMeshRenderer;
                    bool prevOffscreen = false;
                    if (smr != null)
                    {
                        prevOffscreen = smr.updateWhenOffscreen;
                        if (!prevOffscreen) smr.updateWhenOffscreen = true;
                    }
                    Bounds b;
                    try
                    {
                        b = r.bounds;
                    }
                    finally
                    {
                        if (smr != null && !prevOffscreen)
                            smr.updateWhenOffscreen = false;
                    }
                    if (b.size.sqrMagnitude < 0.0001f) continue;
                    if (!hasBounds) { wb = b; hasBounds = true; }
                    else wb.Encapsulate(b);
                }
                FitRenderersScratch.Clear();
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
                FitRenderersScratch.Clear();
                a.NpcFitPending = false;
                Plugin.Logger.LogWarning("[PlayerSync] FitNpcBody: " + e.Message);
            }
        }

        /// <summary>How far the model stands below the networked player position, the same for
        /// every player. It was a config entry (two, host and client) until 2026-10-10.</summary>
        private const float AvatarVerticalOffset = -0.6f;

        private static void SetSharedUnlit(Renderer rend, ref Material cached, Shader sh, Color color)
        {
            if (rend == null || sh == null) return;
            if (cached == null)
            {
                cached = new Material(sh) { color = color, hideFlags = HideFlags.HideAndDontSave };
            }
            rend.sharedMaterial = cached;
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
                Camera best = null;
                foreach (var c in Camera.allCameras)
                    if (c.enabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
                cam = best;
            }

            int mask = cam != null ? cam.cullingMask : ~0;
            int playerLayer = _localPlayer != null ? _localPlayer.gameObject.layer : -1;

            if ((mask & 1) != 0 && playerLayer != 0) return 0;
            for (int l = 0; l < 32; l++)
                if (l != playerLayer && (mask & (1 << l)) != 0) return l;
            return 0;
        }
    }
}
