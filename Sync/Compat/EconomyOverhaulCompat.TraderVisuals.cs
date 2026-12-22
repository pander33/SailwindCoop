using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        internal static bool TraderVisualsReady { get => _traderVisualsReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _traderVisualsReady = value; }
        private static bool _traderVisualsReady;

        private static class TraderView
        {
            internal static FieldInfo Shown, WorldReady, WorldLoading, Boat, Key, Copy, Placed, Rot, Tx, Tz, Target, Id;
            internal static FieldInfo Go, Body, CopyBoat, CopyShown, Lit, Cargo, Colliders, Pool, NextScan;
            internal static MethodInfo Release, Center, Take, Give, Looks, Enabled, Template, SetLit, SetCargo, ShowStep, ShowSteps, MayStep;
            internal static Func<Vector3, Vector3> Shifted;
            internal static readonly Dictionary<string, int> Need = new Dictionary<string, int>(StringComparer.Ordinal);
            internal static readonly HashSet<object> Reclaim = new HashSet<object>();
            internal static Type BoatType;
            internal static readonly Dictionary<int, Puppet> Puppets = new Dictionary<int, Puppet>();
            internal static readonly List<object> Retire = new List<object>();
            internal static readonly List<int> Remove = new List<int>();
            internal static readonly List<EoTraderVisualMsg.Entry> Capture = new List<EoTraderVisualMsg.Entry>(EoTraderVisualMsg.Limit);
            internal static readonly EoTraderVisualLease Remote = new EoTraderVisualLease();
            internal static EoTraderVisualMsg LastSent, ValidatedView;
            internal static bool Mirroring;
            internal static float SendAt, RetryAt;
            internal static ulong Sequence;

            internal sealed class Puppet
            {
                internal object Copy;
                internal GameObject GameObject;
                internal Vector3 RealPos;
                internal Quaternion Rot;
                internal string Rig;
                internal Collider[] Colliders;
                internal bool[] ColliderOn;
                internal int Step, Steps, Good = -1;
                internal bool Lit;
            }

            internal static bool Bind()
            {
                if (_assembly.GetName().Version != new Version(1, 2, 4, 0)) return false;
                var visual = T("VisibleTraders")?.GetNestedType("Visual", BindingFlags.Public | BindingFlags.NonPublic);
                var pool = T("TraderPool"); var copy = T("TraderCopy"); BoatType = T("BoatState");
                if (visual == null || pool == null || copy == null || BoatType == null ||
                    BoatType.GetConstructor(Type.EmptyTypes) == null) return false;
                Shown = Field("VisibleTraders", "shown"); WorldReady = Field("World", "Ready"); WorldLoading = Field("World", "Loading");
                Boat = AccessTools.Field(visual, "Boat"); Key = AccessTools.Field(visual, "Key");
                Copy = AccessTools.Field(visual, "Copy"); Placed = AccessTools.Field(visual, "Placed");
                Rot = AccessTools.Field(visual, "TargetRot"); Tx = AccessTools.Field(visual, "TX"); Tz = AccessTools.Field(visual, "TZ");
                Target = AccessTools.Field(visual, "TargetReal"); Id = Field("BoatState", "id"); Go = Field("TraderCopy", "Go");
                Body = Field("TraderCopy", "Body"); CopyBoat = Field("TraderCopy", "Boat"); CopyShown = Field("TraderCopy", "Shown");
                Lit = Field("TraderCopy", "Lit"); Cargo = Field("TraderCopy", "CargoGood");
                Colliders = Field("TraderCopy", "Colliders"); Pool = Field("TraderHulls", "pool");
                NextScan = Field("VisibleTraders", "nextScan");
                Release = AccessTools.Method(T("VisibleTraders"), "Release", new[] { visual });
                Center = AccessTools.Method(T("VisibleTraders"), "PlayerReal", Type.EmptyTypes);
                Take = AccessTools.Method(pool, "Take", new[] { typeof(string) });
                Give = AccessTools.Method(pool, "Give", new[] { copy });
                Looks = AccessTools.PropertyGetter(pool, "LooksReady");
                Enabled = AccessTools.PropertyGetter(T("Settings"), "VisibleTradersEnabled");
                Template = AccessTools.Method(T("TraderHulls"), "Template", new[] { typeof(string) });
                SetLit = AccessTools.Method(pool, "SetLit", new[] { copy, typeof(bool) });
                SetCargo = AccessTools.Method(pool, "SetCargo", new[] { copy, typeof(int) });
                ShowStep = AccessTools.Method(pool, "ShowStep", new[] { copy, typeof(int) });
                ShowSteps = AccessTools.Method(pool, "ShowSteps", new[] { copy });
                MayStep = AccessTools.Method(pool, "MayStep", new[] { copy, typeof(int) });
                var shifted = AccessTools.Method(T("VisibleTraders"), "Shifted", new[] { typeof(Vector3) });
                if (shifted?.IsStatic != true || shifted.ReturnType != typeof(Vector3)) return false;
                Shifted = (Func<Vector3, Vector3>)Delegate.CreateDelegate(typeof(Func<Vector3, Vector3>), shifted);
                return Shown?.IsStatic == true && typeof(IDictionary).IsAssignableFrom(Shown.FieldType) &&
                    Pool?.IsStatic == true && typeof(IDictionary).IsAssignableFrom(Pool.FieldType) &&
                    NextScan?.IsStatic == true && NextScan.FieldType == typeof(float) &&
                    WorldReady?.IsStatic == true && WorldReady.FieldType == typeof(bool) &&
                    WorldLoading?.IsStatic == true && WorldLoading.FieldType == typeof(bool) &&
                    Boat?.FieldType == BoatType && Key?.FieldType == typeof(string) &&
                    Copy?.FieldType == copy && Placed?.FieldType == typeof(bool) && Rot?.FieldType == typeof(Quaternion) &&
                    Tx?.FieldType == typeof(double) && Tz?.FieldType == typeof(double) && Target?.FieldType == typeof(Vector3) &&
                    Id?.FieldType == typeof(int) && Go?.FieldType == typeof(GameObject) && Body?.FieldType == typeof(Rigidbody) &&
                    CopyBoat?.FieldType == BoatType && CopyShown?.FieldType == typeof(bool) &&
                    Lit?.FieldType == typeof(bool) && Cargo?.FieldType == typeof(int) && Colliders?.FieldType == typeof(Collider[]) &&
                    Release != null && Center?.ReturnType == typeof(Vector2) && Take?.ReturnType == copy &&
                    Give != null && Looks?.ReturnType == typeof(bool) && Enabled?.ReturnType == typeof(bool) &&
                    Template != null && SetLit != null && SetCargo != null && ShowStep != null &&
                    ShowSteps?.ReturnType == typeof(int) && MayStep?.ReturnType == typeof(bool);
            }

            internal static bool DrawingReady => GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready &&
                (bool)WorldReady.GetValue(null) && !(bool)WorldLoading.GetValue(null) &&
                (bool)Enabled.Invoke(null, null) && (bool)Looks.Invoke(null, null);

            internal static bool TryCenter(out Vector3 position)
            {
                var native = (Vector2)Center.Invoke(null, null);
                position = new Vector3(native.x, 0, native.y);
                return EoTraderVisualMsg.ValidPoint(position);
            }
        }

        private static void ApplyTraderVisuals(Harmony harmony, ref int ok, ref int total)
        {
            try
            {
                if (!TraderView.Bind()) return;
                total += 2;
                bool begin = Patch(harmony, "VisibleTraders", "Begin", prefix: nameof(BeforeTraderBegin));
                bool update = Patch(harmony, "VisibleTraders", "Update", postfix: nameof(AfterTraderUpdate));
                if (begin) ok++;
                if (update) ok++;
                TraderVisualsReady = begin && update;
            }
            catch (Exception ex) { Fault("trader projection binding", ex); }
        }

        private static bool BeforeTraderBegin(object __0)
        {
            try
            {
                // Keep EO office-owned fleet copies on their native path. The scope
                // of this adapter is the NPC portion of EO's visible traffic only.
                if (!TraderView.Mirroring || __0 == null || TraderView.Id == null) return true;
                return !EoTraderVisualMsg.RegularId((int)TraderView.Id.GetValue(__0));
            }
            catch (Exception ex) { Fault("before trader begin", ex); return true; }
        }

        internal static void ReceiveTraderVisuals(CoopNet net, EoTraderVisualMsg message, NetPeer fromPeer)
        {
            if (!TraderVisualsReady || !SessionGateway.CanReceiveModState() ||
                !SessionGateway.HasRemoteModFeature(EoTraderVisualMsg.Feature) ||
                !SessionGateway.IsFromServer(fromPeer) || SessionGateway.IsEconomyAuthority() ||
                SessionGateway.IsDedicatedActive && (!SessionGateway.IsServerPushInDedicated(fromPeer) ||
                    CoopBehaviour.Instance?.Dedicated?.SupportsCargoPriceGrid == true))
                return;
            TraderView.Remote.Receive(message, Time.realtimeSinceStartup);
        }

        private static void AfterTraderUpdate()
        {
            if (!TraderVisualsReady) return;
            var net = CoopBehaviour.Instance?.Net;
            try
            {
                if (!SessionGateway.IsGameplayConnected() || FleetOwnsTraderVisuals(net) ||
                    CoopBehaviour.Instance?.Dedicated?.SupportsCargoPriceGrid == true)
                {
                    StopMirroring();
                    return;
                }
                bool authority = SessionGateway.IsEconomyAuthority();
                if (!(authority ? SessionGateway.HasAnyModPeer(EoTraderVisualMsg.Feature) :
                      TraderView.Remote.Current(Time.realtimeSinceStartup) != null) ||
                    !TraderView.DrawingReady || !TraderView.TryCenter(out var at))
                {
                    StopMirroring();
                    return;
                }
                if (authority)
                {
                    StopMirroring();
                    TraderView.Remote.Clear();
                    if (Time.unscaledTime >= TraderView.SendAt)
                    {
                        TraderView.SendAt = Time.unscaledTime + 0.5f;
                        var view = ReadTraderVisuals(at, SessionGateway.IsDedicatedPlaying ? 0u : SessionGateway.LocalNetId());
                        if (view == null) return;
                        TraderView.LastSent = view;
                        SessionGateway.SendMod(view, EoTraderVisualMsg.Feature, DeliveryMethod.ReliableOrdered);
                    }
                    return;
                }

                TraderView.LastSent = null;
                var observed = TraderView.Remote.Current(Time.realtimeSinceStartup);
                if (observed == null || !observed.Covers(at))
                {
                    StopMirroring();
                    return;
                }
                if (Time.unscaledTime < TraderView.RetryAt) return;
                if (!ReferenceEquals(observed, TraderView.ValidatedView))
                {
                    // Verify every advertised key is a real local native template
                    // before replacing any local NPC models.
                    if (!CanRenderTraderView(observed))
                    {
                        FallbackToNativeTraders();
                        return;
                    }
                    TraderView.ValidatedView = observed;
                }
                if (!TraderView.Mirroring)
                {
                    ReleaseNativeTraders();
                    TraderView.Mirroring = true;
                }
                if (!PaintTraders(observed)) FallbackToNativeTraders();
            }
            catch (Exception ex)
            {
                FallbackToNativeTraders();
                Fault("trader projection", ex);
            }
        }

        private static EoTraderVisualMsg ReadTraderVisuals(Vector3 at, uint source)
        {
            if (!(TraderView.Shown.GetValue(null) is IDictionary shown)) return null;
            var rows = TraderView.Capture;
            rows.Clear();
            foreach (DictionaryEntry pair in shown)
            {
                if (!(pair.Key is int id) || !EoTraderVisualMsg.RegularId(id) || pair.Value == null) continue;
                object visual = pair.Value, copy = TraderView.Copy.GetValue(visual);
                if (copy == null || !(bool)TraderView.Placed.GetValue(visual) || !(bool)TraderView.CopyShown.GetValue(copy)) continue;
                var go = (GameObject)TraderView.Go.GetValue(copy);
                if (go == null || !go.activeInHierarchy) continue;
                var row = new EoTraderVisualMsg.Entry
                {
                    Id = id, Rig = (string)TraderView.Key.GetValue(visual),
                    Rotation = (Quaternion)TraderView.Rot.GetValue(visual),
                    RealPos = new Vector3((float)(double)TraderView.Tx.GetValue(visual),
                        ((Vector3)TraderView.Target.GetValue(visual)).y, (float)(double)TraderView.Tz.GetValue(visual)),
                    Lit = (bool)TraderView.Lit.GetValue(copy),
                    Good = (ushort)Math.Min(4095, Math.Max(0, (int)TraderView.Cargo.GetValue(copy)))
                };
                if (EoTraderVisualMsg.ValidEntry(row, at)) rows.Add(row);
                // Don't silently truncate a complete view after a content expansion.
                if (rows.Count > EoTraderVisualMsg.Limit) return null;
            }
            if (rows.Count == 0 && (TraderView.LastSent == null || TraderView.LastSent.Actors.Length == 0)) return null;
            rows.Sort((a, b) => a.Id.CompareTo(b.Id));
            if (++TraderView.Sequence == 0) ++TraderView.Sequence;
            return new EoTraderVisualMsg { Center = at, Source = source, Sequence = TraderView.Sequence, Actors = rows.ToArray() };
        }

        internal static void SendTraderVisualBaseline(CoopNet net, NetPeer peer)
        {
            if (!TraderVisualsReady || !CoopNet.IsP2PHost(net) || peer == null ||
                !SessionGateway.HasPeerModFeature(EoTraderVisualMsg.Feature)) return;
            try
            {
                if (!TraderView.DrawingReady || !TraderView.TryCenter(out var at)) return;
                var view = ReadTraderVisuals(at, SessionGateway.LocalNetId());
                if (view != null) peer.Send(view, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { Fault("trader baseline", ex); }
        }

        private static void ReleaseNativeTraders()
        {
            if (!(TraderView.Shown.GetValue(null) is IDictionary shown)) return;
            var retire = TraderView.Retire;
            retire.Clear();
            foreach (DictionaryEntry pair in shown)
                if (pair.Key is int id && EoTraderVisualMsg.RegularId(id)) retire.Add(pair.Value);
            foreach (var visual in retire) TraderView.Release.Invoke(null, new[] { visual });
            retire.Clear();
        }

        private static bool CanRenderTraderView(EoTraderVisualMsg view)
        {
            if (!(TraderView.Pool.GetValue(null) is IDictionary pool) ||
                !(TraderView.Shown.GetValue(null) is IDictionary shown)) return false;
            var need = TraderView.Need;
            need.Clear();
            foreach (var row in view.Actors)
                need[row.Rig] = need.TryGetValue(row.Rig, out int count) ? count + 1 : 1;

            var reclaim = TraderView.Reclaim;
            reclaim.Clear();
            try
            {
                foreach (var puppet in TraderView.Puppets.Values) reclaim.Add(puppet.Copy);
                foreach (DictionaryEntry pair in shown)
                    if (pair.Key is int id && EoTraderVisualMsg.RegularId(id) && pair.Value != null)
                        reclaim.Add(TraderView.Copy.GetValue(pair.Value));

                foreach (var group in need)
                {
                    if (TraderView.Template.Invoke(null, new object[] { group.Key }) == null ||
                        !(pool[group.Key] is IEnumerable exactPool)) return false;
                    int count = 0;
                    foreach (var copy in exactPool)
                    {
                        if (copy == null || (GameObject)TraderView.Go.GetValue(copy) == null) continue;
                        // The native Take contract checks Go, !Shown and Boat==null.
                        // Only regular actors and copies we already own can be freed.
                        if (reclaim.Contains(copy) || (!(bool)TraderView.CopyShown.GetValue(copy) &&
                            TraderView.CopyBoat.GetValue(copy) == null)) count++;
                        if (count >= group.Value) break;
                    }
                    if (count < group.Value) return false;
                }
                return true;
            }
            finally
            {
                reclaim.Clear();
                need.Clear();
            }
        }

        private static void FallbackToNativeTraders()
        {
            bool hadNativeSuppressed = TraderView.Mirroring;
            StopMirroring();
            TraderView.RetryAt = Time.unscaledTime + 1f;
            if (hadNativeSuppressed) TraderView.NextScan?.SetValue(null, float.NegativeInfinity);
        }

        private static bool PaintTraders(EoTraderVisualMsg view)
        {
            var puppets = TraderView.Puppets;
            var remove = TraderView.Remove;
            remove.Clear();
            foreach (var pair in puppets)
            {
                bool keep = false;
                foreach (var row in view.Actors)
                    if (row.Id == pair.Key && row.Rig == pair.Value.Rig && pair.Value.GameObject != null)
                    { keep = true; break; }
                if (!keep) remove.Add(pair.Key);
            }
            foreach (int id in remove)
            {
                ReturnPuppet(puppets[id]);
                puppets.Remove(id);
            }

            int create = 2;  // bound costly pool activation across frames
            int show = 4;
            foreach (var row in view.Actors)
            {
                if (!puppets.TryGetValue(row.Id, out var puppet))
                {
                    if (create <= 0) continue;
                    object copy = TraderView.Take.Invoke(null, new object[] { row.Rig });
                    if (copy == null) return false;
                    var go = (GameObject)TraderView.Go.GetValue(copy);
                    if (go == null) { ReturnTraderCopy(copy); return false; }
                    --create;
                    var booking = Activator.CreateInstance(TraderView.BoatType);
                    // Reserve the pool object without adding any record to
                    // World.State.fleet, VisibleTraders.shown or TraderContacts.
                    TraderView.Id.SetValue(booking, row.Id);
                    TraderView.CopyBoat.SetValue(copy, booking);
                    var rb = (Rigidbody)TraderView.Body.GetValue(copy);
                    if (rb != null) { rb.isKinematic = true; rb.detectCollisions = false; }
                    puppets.Add(row.Id, puppet = new TraderView.Puppet
                    {
                        Copy = copy, GameObject = go, Rig = row.Rig, RealPos = row.RealPos, Rot = row.Rotation,
                        Steps = Math.Max(1, Math.Min(64, (int)TraderView.ShowSteps.Invoke(null, new[] { copy })))
                    });
                    var colliders = (Collider[])TraderView.Colliders.GetValue(copy);
                    if (colliders != null && colliders.Length > 0)
                    {
                        puppet.Colliders = colliders;
                        puppet.ColliderOn = new bool[colliders.Length];
                        for (int i = 0; i < colliders.Length; i++)
                            if (colliders[i] != null)
                            {
                                puppet.ColliderOn[i] = colliders[i].enabled;
                                colliders[i].enabled = false;
                            }
                    }
                }

                float alpha = (puppet.RealPos - row.RealPos).sqrMagnitude > 10000f ? 1f : Mathf.Clamp01(Time.unscaledDeltaTime * 8f);
                puppet.RealPos = Vector3.Lerp(puppet.RealPos, row.RealPos, alpha);
                puppet.Rot = Quaternion.Slerp(puppet.Rot, row.Rotation, alpha);
                puppet.GameObject.transform.SetPositionAndRotation(TraderView.Shifted(puppet.RealPos), puppet.Rot);
                if (puppet.Good != row.Good) { TraderView.SetCargo.Invoke(null, new[] { puppet.Copy, (object)(int)row.Good }); puppet.Good = row.Good; }
                if (puppet.Lit != row.Lit) { TraderView.SetLit.Invoke(null, new[] { puppet.Copy, (object)row.Lit }); puppet.Lit = row.Lit; }
                if (show > 0 && puppet.Step < puppet.Steps)
                {
                    var args = new[] { puppet.Copy, (object)puppet.Step };
                    if ((bool)TraderView.MayStep.Invoke(null, args))
                    {
                        TraderView.ShowStep.Invoke(null, args);
                        puppet.Step++;
                        --show;
                    }
                }
            }
            return true;
        }

        private static void ReturnTraderCopy(object copy)
        {
            try { TraderView.Give?.Invoke(null, new[] { copy }); }
            catch (Exception ex) { Fault("trader pool return", ex); }
        }

        private static void ReturnPuppet(TraderView.Puppet puppet)
        {
            if (puppet.Colliders != null)
                for (int i = 0; i < puppet.Colliders.Length; i++)
                    if (puppet.Colliders[i] != null) puppet.Colliders[i].enabled = puppet.ColliderOn[i];
            ReturnTraderCopy(puppet.Copy);
        }

        private static void StopMirroring()
        {
            TraderView.Mirroring = false;
            TraderView.ValidatedView = null;
            foreach (var puppet in TraderView.Puppets.Values) ReturnPuppet(puppet);
            TraderView.Puppets.Clear();
        }

        internal static void ClearTraderVisuals()
        {
            StopMirroring();
            TraderView.LastSent = null; TraderView.SendAt = TraderView.RetryAt = 0;
            TraderView.Remote.Clear();
            ClearTraderFleet();
            // The sequence stays monotone across authority changes in this process.
        }
    }
}
