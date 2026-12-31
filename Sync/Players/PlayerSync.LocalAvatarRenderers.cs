using UnityEngine;
using UnityEngine.Rendering;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // Only the original body renderers belong here (the local avatar, or a remote one around the camera), never held world items, belt copies or FX.
        // Include inactive outfit parts: native restyling switches them on and off without replacing them.
        private sealed class LocalAvatarRenderers
        {
            private struct Part
            {
                internal Renderer Renderer;
                internal ShadowCastingMode OriginalMode;
                internal bool Enabled, UpdateOffscreen, PrimitiveBody;
                internal Material PrimitiveVisibleMaterial;
            }

            private readonly Part[] _parts;
            private readonly Material _primitiveShadow;
            private bool _shadowsOnly;

            internal LocalAvatarRenderers(RemoteAvatar avatar, Material primitiveShadow)
            {
                _primitiveShadow = primitiveShadow;
                var renderers = avatar.Go.GetComponentsInChildren<Renderer>(true);
                _parts = new Part[renderers.Length];
                for (int i = 0; i < renderers.Length; i++)
                {
                    var r = renderers[i];
                    // The primitive fallback body and head can cast; the look-direction debug marker cannot.
                    bool primitive = avatar.NpcLoco == null && (r.transform == avatar.Body || r.transform == avatar.Head);
                    _parts[i] = new Part {
                        Renderer = r, OriginalMode = r.shadowCastingMode, Enabled = r.enabled,
                        UpdateOffscreen = r is SkinnedMeshRenderer skin && skin.updateWhenOffscreen,
                        PrimitiveBody = primitive, PrimitiveVisibleMaterial = primitive ? r.sharedMaterial : null
                    };
                }
            }

            internal void SetShadowOnly(bool shadowOnly)
            {
                if (_shadowsOnly == shadowOnly) return;
                _shadowsOnly = shadowOnly;
                for (int i = 0; i < _parts.Length; i++)
                {
                    var p = _parts[i];
                    var r = p.Renderer;
                    if (r == null || !p.Enabled) continue;
                    bool proxy = p.PrimitiveBody && _primitiveShadow != null;
                    if (p.OriginalMode == ShadowCastingMode.Off && !proxy)
                    {
                        // Off means visibly rendered with no shadow. Hide it in first person;
                        // do not manufacture shadows for parts deliberately authored without one.
                        r.enabled = !shadowOnly;
                        continue;
                    }
                    if (proxy) r.sharedMaterial = shadowOnly ? _primitiveShadow : p.PrimitiveVisibleMaterial;
                    r.shadowCastingMode = shadowOnly ? ShadowCastingMode.ShadowsOnly : p.OriginalMode;
                    if (r is SkinnedMeshRenderer skin)
                        skin.updateWhenOffscreen = shadowOnly || p.UpdateOffscreen;
                }
            }
        }
    }
}
