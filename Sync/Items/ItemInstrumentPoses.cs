using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class Instrument
        {
            internal ShipItem Item;
            internal ShipItemFishingRod Rod;
            internal ShipItemChipLog Log;
            internal ConfigurableJoint Joint;
            internal Rigidbody Body;
            internal AudioSource ReelAudio;
            internal GameObject StaticBobber;
            internal FishingRodFish FishComp;
            internal MeshFilter FishMesh;
            internal Renderer FishRenderer;
            internal ParticleSystem FishParticles;
            internal AudioSource FishTensionAudio;
            internal Transform FishRotator;
            internal Transform RodSpinner;
            internal float RodSpinnerSpeed;
            internal float RodScrollRollSpeed;
            internal bool RodSpinnerResolved;
            internal float LastAppliedTargetLength;
            internal bool HasLastTargetLength;
            internal GameObject LastAppliedFishPrefab;
            internal Mesh LastAppliedFishMesh;
            internal GameObject LastCapturedFishPrefab;
            internal SaveablePrefab LastCapturedFishSaveable;
            internal long SettledAtTick = long.MinValue;
            internal InstrumentRequestMsg ReqA, ReqB;
            internal InstrumentStateMsg StateA, StateB;
            internal bool Slaved, OriginalKinematic;
            internal RigidbodyInterpolation OriginalInterpolation;
            internal uint Revision;
            internal readonly ChangeStream Stream = new ChangeStream();
            internal InstrumentBody Sent;
            internal InstrumentStateMsg Latest;
            internal uint SampleHolder;
            internal bool Resend;
            internal readonly ItemStateGate Gate = new ItemStateGate();
            internal readonly ItemRequestOrder Requests = new ItemRequestOrder();
            internal readonly PlayerPlaybackClock Playback = new PlayerPlaybackClock(90);
            internal readonly NetTransform Pose = new NetTransform { SmoothUnderruns = true };
            internal readonly NetTransform Rotator = new NetTransform { SmoothUnderruns = true };
            internal readonly SnapshotBuffer<InstrumentStateMsg> Visuals = new SnapshotBuffer<InstrumentStateMsg>(m => m.Tick, 32);
            internal readonly InstrumentRevisionQueue<InstrumentStateMsg> Pending = new InstrumentRevisionQueue<InstrumentStateMsg>(m => m.ParentRevision);
        }

        private static AccessTools.FieldRef<T, TField> CreateFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static Action<T> CreateAction<T>(string name)
        {
            try
            {
                var mi = typeof(T).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
                return mi != null ? AccessTools.MethodDelegate<Action<T>>(mi) : null;
            }
            catch { return null; }
        }

        private static readonly AccessTools.FieldRef<ShipItemFishingRod, ConfigurableJoint> RefRodJoint = CreateFieldRef<ShipItemFishingRod, ConfigurableJoint>("bobberJoint");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, Rigidbody> RefRodBody = CreateFieldRef<ShipItemFishingRod, Rigidbody>("bobberBody");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, float> RefRodTargetLength = CreateFieldRef<ShipItemFishingRod, float>("currentTargetLength");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, float> RefRodReelVolume = CreateFieldRef<ShipItemFishingRod, float>("targetReelVolume");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, bool> RefRodActivated = CreateFieldRef<ShipItemFishingRod, bool>("activated");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, bool> RefRodHolding = CreateFieldRef<ShipItemFishingRod, bool>("holding");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, bool> RefRodThrowing = CreateFieldRef<ShipItemFishingRod, bool>("throwing");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, AudioSource> RefRodReelAudio = CreateFieldRef<ShipItemFishingRod, AudioSource>("reelAudio");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, float> RefRodBend = CreateFieldRef<ShipItemFishingRod, float>("currentRodBend");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, GameObject> RefRodStaticBobber = CreateFieldRef<ShipItemFishingRod, GameObject>("staticBobber");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, FishingRodFish> RefRodFish = CreateFieldRef<ShipItemFishingRod, FishingRodFish>("fish");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, Transform> RefRodSpinner = CreateFieldRef<ShipItemFishingRod, Transform>("spinner");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, float> RefRodSpinnerSpeed = CreateFieldRef<ShipItemFishingRod, float>("spinnerSpeed");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, float> RefRodScrollRollSpeed = CreateFieldRef<ShipItemFishingRod, float>("scrollRollSpeed");
        private static readonly Action<ShipItemFishingRod> CallRodUpdateBend = CreateAction<ShipItemFishingRod>("UpdateBend");
        private static readonly Action<ShipItemFishingRod> CallRodUpdateRope = CreateAction<ShipItemFishingRod>("UpdateRope");

        private static readonly AccessTools.FieldRef<ShipItemChipLog, ConfigurableJoint> RefLogJoint = CreateFieldRef<ShipItemChipLog, ConfigurableJoint>("bobberJoint");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, Rigidbody> RefLogBody = CreateFieldRef<ShipItemChipLog, Rigidbody>("bobberBody");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, float> RefLogTargetLength = CreateFieldRef<ShipItemChipLog, float>("currentTargetLength");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, float> RefLogReelVolume = CreateFieldRef<ShipItemChipLog, float>("targetReelVolume");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, bool> RefLogActivated = CreateFieldRef<ShipItemChipLog, bool>("activated");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, bool> RefLogHolding = CreateFieldRef<ShipItemChipLog, bool>("holding");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, bool> RefLogThrowing = CreateFieldRef<ShipItemChipLog, bool>("throwing");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, AudioSource> RefLogReelAudio = CreateFieldRef<ShipItemChipLog, AudioSource>("reelAudio");
        private static readonly AccessTools.FieldRef<ShipItemChipLog, bool> RefLogThrown = CreateFieldRef<ShipItemChipLog, bool>("thrown");
        private static readonly Action<ShipItemChipLog> CallLogUpdateRope = CreateAction<ShipItemChipLog>("UpdateRope");

        private static readonly AccessTools.FieldRef<FishingRodFish, ShipItemFishingRod> RefFishRod = CreateFieldRef<FishingRodFish, ShipItemFishingRod>("rod");
        private static readonly AccessTools.FieldRef<FishingRodFish, Transform> RefFishRotator = CreateFieldRef<FishingRodFish, Transform>("rodRotator");
        private static readonly AccessTools.FieldRef<FishingRodFish, AudioSource> RefFishTensionAudio = CreateFieldRef<FishingRodFish, AudioSource>("tensionAudio");
        private static readonly AccessTools.FieldRef<FishingRodFish, float> RefFishEnergy = CreateFieldRef<FishingRodFish, float>("fishEnergy");
        private static readonly AccessTools.FieldRef<FishingRodFish, float> RefFishTension = CreateFieldRef<FishingRodFish, float>("currentTargetTension");
        private static readonly AccessTools.FieldRef<FishingRodFish, float> RefFishTimer = CreateFieldRef<FishingRodFish, float>("fishTimer");
        private static readonly AccessTools.FieldRef<FishingRodFish, float> RefFishPullForce = CreateFieldRef<FishingRodFish, float>("pullForce");
        private static readonly AccessTools.FieldRef<FishingRodFish, float> RefFishSnapTimer = CreateFieldRef<FishingRodFish, float>("snapTimer");
        private static readonly AccessTools.FieldRef<FishingRodFish, float> RefFishLastLineLength = CreateFieldRef<FishingRodFish, float>("lastLineLength");

        internal static ShipItemFishingRod ReadFishRod(FishingRodFish fish)
        {
            if (fish == null) return null;
            return RefFishRod != null ? RefFishRod(fish) : ItemComponents.Read<ShipItemFishingRod>(fish, "rod");
        }

        private static FishingRodFish ReadRodFish(ShipItemFishingRod rod)
        {
            if (rod == null) return null;
            return RefRodFish != null ? RefRodFish(rod) : ItemComponents.Read<FishingRodFish>(rod, "fish");
        }

        private static void CacheFishComponents(Instrument child, FishingRodFish fish)
        {
            child.FishComp = fish;
            if (fish == null)
            {
                child.FishMesh = null;
                child.FishRenderer = null;
                child.FishParticles = null;
                child.FishTensionAudio = null;
                child.FishRotator = null;
                return;
            }
            child.FishMesh = fish.GetComponent<MeshFilter>();
            child.FishRenderer = fish.GetComponent<Renderer>();
            child.FishParticles = fish.GetComponent<ParticleSystem>();
            child.FishTensionAudio = RefFishTensionAudio != null ? RefFishTensionAudio(fish) : ItemComponents.Read<AudioSource>(fish, "tensionAudio");
            child.FishRotator = RefFishRotator != null ? RefFishRotator(fish) : ItemComponents.Read<Transform>(fish, "rodRotator");
        }

        private readonly Dictionary<int, Instrument> _instruments = new Dictionary<int, Instrument>();
        private readonly Dictionary<int, InstrumentStateMsg> _waitingInstruments = new Dictionary<int, InstrumentStateMsg>();
        private float _instrumentTimer;
        private static bool HasInstrument(ShipItem item) => item is ShipItemChipLog || item is ShipItemFishingRod;
        private static bool LocalHand(ShipItem item) => item?.held != null && item.held.GetHeldItem() == item;
        private Instrument BindInstrument(ItemEntry entry)
        {
            if (entry?.Item == null || !HasInstrument(entry.Item) || (SessionGateway.IsBubbleMember() && !_hostIds.Contains(entry.InstanceId))) return null;
            if (_instruments.TryGetValue(entry.InstanceId, out var previous) && previous.Item == entry.Item &&
                previous.Joint != null && previous.Body != null) return previous;
            if (previous != null) RestoreInstrument(previous);
            var rod = entry.Item as ShipItemFishingRod;
            var log = entry.Item as ShipItemChipLog;
            ConfigurableJoint joint;
            Rigidbody body;
            AudioSource reelAudio;
            GameObject staticBobber = null;
            if (rod != null)
            {
                joint = RefRodJoint != null ? RefRodJoint(rod) : ItemComponents.Read<ConfigurableJoint>(rod, "bobberJoint");
                body = RefRodBody != null ? RefRodBody(rod) : ItemComponents.Read<Rigidbody>(rod, "bobberBody");
                reelAudio = RefRodReelAudio != null ? RefRodReelAudio(rod) : ItemComponents.Read<AudioSource>(rod, "reelAudio");
                staticBobber = RefRodStaticBobber != null ? RefRodStaticBobber(rod) : ItemComponents.Read<GameObject>(rod, "staticBobber");
            }
            else
            {
                joint = RefLogJoint != null ? RefLogJoint(log) : ItemComponents.Read<ConfigurableJoint>(log, "bobberJoint");
                body = RefLogBody != null ? RefLogBody(log) : ItemComponents.Read<Rigidbody>(log, "bobberBody");
                reelAudio = RefLogReelAudio != null ? RefLogReelAudio(log) : ItemComponents.Read<AudioSource>(log, "reelAudio");
            }
            if (joint == null || body == null) return null; // OnLoad has not bound the child's real-world body yet.
            var child = new Instrument { Item = entry.Item, Rod = rod, Log = log, Joint = joint, Body = body, ReelAudio = reelAudio, StaticBobber = staticBobber };
            if (rod != null) CacheFishComponents(child, ReadRodFish(rod));
            child.Rotator.ToWorldPos = p => child.Item.transform.TransformPoint(p);
            child.Rotator.ToWorldRot = r => child.Item.transform.rotation * r;
            _instruments[entry.InstanceId] = child; return child;
        }
        internal bool RemoteInstrument(ShipItem item)
        {
            if (!IsConnectedSession || !HasInstrument(item) || LocalHand(item) || !_byItem.TryGetValue(item, out var entry)) return false;
            return (SessionGateway.IsBubbleMember() && _hostIds.Contains(entry.InstanceId)) ||
                (SessionGateway.IsBubbleLeader() && entry.HolderNetId != 0 && entry.HolderNetId != SessionGateway.LocalNetId());
        }
        // Native callbacks can run between a root action and the next 15 Hz send pass.
        // Complete authority transfer before letting them simulate the child.
        internal bool SuppressInstrumentSimulation(ShipItem item)
        {
            bool remote = RemoteInstrument(item);
            if (IsConnectedSession && HasInstrument(item) && _byItem.TryGetValue(item, out var entry))
            {
                var child = BindInstrument(entry);
                if (child != null)
                {
                    if (remote) SlaveInstrument(child);
                    else if (child.Slaved) RestoreInstrument(child, child.Latest);
                    if (child.Slaved) return true;
                }
            }
            return remote;
        }
        private static void SlaveInstrument(Instrument child)
        {
            if (child.Slaved) return;
            child.Slaved = true; child.OriginalKinematic = child.Body.isKinematic;
            child.OriginalInterpolation = child.Body.interpolation;
            child.Item.StopAllCoroutines(); child.Body.isKinematic = true;
            child.Body.interpolation = RigidbodyInterpolation.None;
        }
        private static void SilenceInstrumentEffects(Instrument child)
        {
            if (child == null) return;
            if (child.Rod != null)
            {
                if (RefRodReelVolume != null) RefRodReelVolume(child.Rod) = 0f; else ItemComponents.Set(child.Rod, "targetReelVolume", 0f);
                if (child.ReelAudio == null && RefRodReelAudio != null) child.ReelAudio = RefRodReelAudio(child.Rod);
            }
            else if (child.Log != null)
            {
                if (RefLogReelVolume != null) RefLogReelVolume(child.Log) = 0f; else ItemComponents.Set(child.Log, "targetReelVolume", 0f);
                if (child.ReelAudio == null && RefLogReelAudio != null) child.ReelAudio = RefLogReelAudio(child.Log);
            }
            if (child.ReelAudio != null)
            {
                child.ReelAudio.volume = 0f;
            }
            if (child.FishTensionAudio != null && child.FishTensionAudio.isPlaying)
                child.FishTensionAudio.Stop();
            if (child.FishParticles != null)
            {
                var emission = child.FishParticles.emission;
                emission.enabled = false;
            }
        }
        private static void RestoreInstrument(Instrument child, InstrumentStateMsg handoff = null)
        {
            if (!child.Slaved) return;
            if (handoff == null) SilenceInstrumentEffects(child);
            if (child.Body != null)
            {
                if (handoff != null)
                {
                    if (child.Joint == null || !CoordSpace.Ready) return;
                    if (child.Rod != null)
                    {
                        var fish = ReadRodFish(child.Rod);
                        if (!ReferenceEquals(fish, child.FishComp)) CacheFishComponents(child, fish);
                        if (fish == null) return;
                        if (handoff.FishPrefab > 0)
                        {
                            var prefabs = PrefabsDirectory.instance?.directory;
                            if (prefabs == null || handoff.FishPrefab >= prefabs.Length || prefabs[handoff.FishPrefab] == null) return;
                        }
                    }
                    child.Pose.ApplyAt(child.Joint.transform, handoff.Tick);
                    ApplyInstrumentFields(child, handoff, handoff, 0f);
                    ResumeFishSimulation(child, handoff);
                }
                child.Body.isKinematic = handoff?.Kinematic ?? child.OriginalKinematic;
                child.Body.interpolation = child.OriginalInterpolation;
                if (handoff != null && !handoff.Kinematic) child.Body.velocity = handoff.Velocity;
            }
            if (child.Rod != null)
            {
                if (RefRodActivated != null) RefRodActivated(child.Rod) = false; else ItemComponents.Set(child.Rod, "activated", false);
                if (RefRodHolding != null) RefRodHolding(child.Rod) = false; else ItemComponents.Set(child.Rod, "holding", false);
                if (RefRodThrowing != null) RefRodThrowing(child.Rod) = false; else ItemComponents.Set(child.Rod, "throwing", false);
            }
            else if (child.Log != null)
            {
                if (RefLogActivated != null) RefLogActivated(child.Log) = false; else ItemComponents.Set(child.Log, "activated", false);
                if (RefLogHolding != null) RefLogHolding(child.Log) = false; else ItemComponents.Set(child.Log, "holding", false);
                if (RefLogThrowing != null) RefLogThrowing(child.Log) = false; else ItemComponents.Set(child.Log, "throwing", false);
            }
            child.Slaved = false;
            ClearInstrumentSamples(child);
            child.Pending.Clear();
        }
        private static void ResumeFishSimulation(Instrument child, InstrumentBody state)
        {
            if (child.Rod == null) return;
            var fish = ReadRodFish(child.Rod);
            if (!ReferenceEquals(fish, child.FishComp)) CacheFishComponents(child, fish);
            if (fish == null) return;
            if (RefFishLastLineLength != null) RefFishLastLineLength(fish) = state.Limit; else ItemComponents.Set(fish, "lastLineLength", state.Limit);
            if (RefFishTimer != null) RefFishTimer(fish) = state.FishTimer; else ItemComponents.Set(fish, "fishTimer", state.FishTimer);
            if (RefFishPullForce != null) RefFishPullForce(fish) = state.FishPullForce; else ItemComponents.Set(fish, "pullForce", state.FishPullForce);
            if (RefFishSnapTimer != null) RefFishSnapTimer(fish) = state.FishSnapTimer; else ItemComponents.Set(fish, "snapTimer", state.FishSnapTimer);
            child.Rotator.ApplyAt(child.FishRotator, state.Tick);
        }
        private static void ResetInstrumentOptionalFields(InstrumentBody msg)
        {
            msg.Thrown = false;
            msg.Bend = 0f;
            msg.StaticBobberActive = false;
            msg.FishPrefab = 0;
            msg.FishDead = false;
            msg.FishEnergy = 0f;
            msg.FishTension = 0f;
            msg.FishTimer = 0f;
            msg.FishPullForce = 0f;
            msg.FishSnapTimer = 0f;
            msg.Splash = false;
            msg.TensionSound = false;
            msg.RotatorPos = Vector3.zero;
            msg.RotatorRot = Quaternion.identity;
        }
        private void CaptureInstrument(ItemEntry entry, Instrument child, InstrumentBody msg)
        {
            ResetInstrumentOptionalFields(msg);
            msg.InstanceId = entry.InstanceId; msg.PrefabIndex = entry.PrefabIndex; msg.RequestId = entry.LastLocalRequest; msg.Tick = _net.Clock.ServerTick;
            msg.ParentRevision = SessionGateway.IsBubbleLeader() ? entry.Revision : entry.Gate.Version;
            msg.RealPos = CoordSpace.LocalToReal(child.Joint.transform.position); msg.Rot = child.Joint.transform.rotation;
            msg.Velocity = child.Body.velocity; msg.Kinematic = child.Body.isKinematic;
            msg.BodyActive = child.Body.gameObject.activeSelf;
            msg.Limit = child.Joint.linearLimit.limit;
            if (child.Rod != null)
            {
                var rod = child.Rod;
                msg.TargetLength = RefRodTargetLength != null ? RefRodTargetLength(rod) : ItemComponents.Read<float>(rod, "currentTargetLength");
                msg.Throwing = RefRodThrowing != null ? RefRodThrowing(rod) : ItemComponents.Read<bool>(rod, "throwing");
                msg.ReelVolume = RefRodReelVolume != null ? RefRodReelVolume(rod) : ItemComponents.Read<float>(rod, "targetReelVolume");
                msg.Bend = RefRodBend != null ? RefRodBend(rod) : ItemComponents.Read<float>(rod, "currentRodBend");
                if (child.StaticBobber == null && RefRodStaticBobber != null) child.StaticBobber = RefRodStaticBobber(rod);
                msg.StaticBobberActive = child.StaticBobber != null && child.StaticBobber.activeSelf;
                var fish = ReadRodFish(rod);
                if (!ReferenceEquals(fish, child.FishComp)) CacheFishComponents(child, fish);
                if (fish != null)
                {
                    if (fish.currentFish != child.LastCapturedFishPrefab)
                    {
                        child.LastCapturedFishPrefab = fish.currentFish;
                        child.LastCapturedFishSaveable = fish.currentFish != null ? fish.currentFish.GetComponent<SaveablePrefab>() : null;
                    }
                    msg.FishPrefab = child.LastCapturedFishSaveable != null ? child.LastCapturedFishSaveable.prefabIndex : 0;
                    msg.FishDead = fish.fishDead;
                    msg.FishEnergy = RefFishEnergy != null ? RefFishEnergy(fish) : ItemComponents.Read<float>(fish, "fishEnergy");
                    msg.FishTension = RefFishTension != null ? RefFishTension(fish) : ItemComponents.Read<float>(fish, "currentTargetTension");
                    msg.FishTimer = RefFishTimer != null ? RefFishTimer(fish) : ItemComponents.Read<float>(fish, "fishTimer");
                    msg.FishPullForce = RefFishPullForce != null ? RefFishPullForce(fish) : ItemComponents.Read<float>(fish, "pullForce");
                    msg.FishSnapTimer = RefFishSnapTimer != null ? RefFishSnapTimer(fish) : ItemComponents.Read<float>(fish, "snapTimer");
                    msg.Splash = child.FishParticles != null && child.FishParticles.emission.enabled;
                    msg.TensionSound = child.FishTensionAudio != null && child.FishTensionAudio.isPlaying;
                    if (child.FishRotator != null)
                    {
                        msg.RotatorPos = rod.transform.InverseTransformPoint(child.FishRotator.position);
                        msg.RotatorRot = Quaternion.Inverse(rod.transform.rotation) * child.FishRotator.rotation;
                    }
                }
            }
            else if (child.Log != null)
            {
                var log = child.Log;
                msg.TargetLength = RefLogTargetLength != null ? RefLogTargetLength(log) : ItemComponents.Read<float>(log, "currentTargetLength");
                msg.Throwing = RefLogThrowing != null ? RefLogThrowing(log) : ItemComponents.Read<bool>(log, "throwing");
                msg.ReelVolume = RefLogReelVolume != null ? RefLogReelVolume(log) : ItemComponents.Read<float>(log, "targetReelVolume");
                msg.Thrown = RefLogThrown != null ? RefLogThrown(log) : ItemComponents.Read<bool>(log, "thrown");
            }
        }
        private static InstrumentRequestMsg NextRequestMsg(Instrument child, bool final)
        {
            var req = ReferenceEquals(child.Sent, child.ReqA)
                ? (child.ReqB ?? (child.ReqB = new InstrumentRequestMsg()))
                : (child.ReqA ?? (child.ReqA = new InstrumentRequestMsg()));
            req.Final = final;
            return req;
        }
        private static InstrumentStateMsg NextStateMsg(Instrument child, bool final)
        {
            var state = ReferenceEquals(child.Sent, child.StateA)
                ? (child.StateB ?? (child.StateB = new InstrumentStateMsg()))
                : (child.StateA ?? (child.StateA = new InstrumentStateMsg()));
            state.Final = final;
            return state;
        }
        /// <summary>periodic: the pose-rate pass. It sends only while the child's captured state differs
        /// from the last packet, then one reliable resting state; a rod lying still sends nothing.</summary>
        private void SendInstrument(ItemEntry entry, Instrument child, bool final, bool periodic = false)
        {
            bool reliable = final;
            if (SessionGateway.IsBubbleMember())
            {
                var request = NextRequestMsg(child, final); CaptureInstrument(entry, child, request);
                if (periodic)
                {
                    var mode = child.Stream.Next(InstrumentChanged(child.Sent, request));
                    if (mode == StreamSend.None) return;
                    reliable = mode == StreamSend.Reliable;
                    // A periodic stream also has one reliable resting packet.
                    request.Final = reliable;
                }
                else child.Stream.Sent(final);
                child.Sent = request;
                child.Resend = false;
                SessionGateway.Send(request, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable); return;
            }
            var state = NextStateMsg(child, final);
            CaptureInstrument(entry, child, state);
            if (periodic)
            {
                var mode = child.Stream.Next(InstrumentChanged(child.Sent, state));
                if (mode == StreamSend.None) return;
                reliable = mode == StreamSend.Reliable;
                state.Final = reliable;
            }
            else child.Stream.Sent(final);
            state.Revision = ++child.Revision; child.Sent = state;
            child.Resend = false;
            SessionGateway.Send(state, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }
        private static bool InstrumentChanged(InstrumentBody a, InstrumentBody b)
            => a == null || a.ParentRevision != b.ParentRevision || a.RequestId != b.RequestId ||
               a.Kinematic != b.Kinematic || a.Thrown != b.Thrown || a.Throwing != b.Throwing || a.BodyActive != b.BodyActive ||
               a.StaticBobberActive != b.StaticBobberActive || a.FishPrefab != b.FishPrefab || a.FishDead != b.FishDead ||
               a.Splash != b.Splash || a.TensionSound != b.TensionSound ||
               !a.Limit.Equals(b.Limit) || !a.TargetLength.Equals(b.TargetLength) || !a.Bend.Equals(b.Bend) || !a.ReelVolume.Equals(b.ReelVolume) ||
               !a.FishEnergy.Equals(b.FishEnergy) || !a.FishTension.Equals(b.FishTension) ||
               !a.FishTimer.Equals(b.FishTimer) || !a.FishPullForce.Equals(b.FishPullForce) || !a.FishSnapTimer.Equals(b.FishSnapTimer) ||
               (a.RealPos - b.RealPos).sqrMagnitude > 1e-4f || (a.RotatorPos - b.RotatorPos).sqrMagnitude > 1e-6f ||
               (a.Velocity - b.Velocity).sqrMagnitude > 1e-4f ||
               Quaternion.Angle(a.Rot, b.Rot) > 0.1f || Quaternion.Angle(a.RotatorRot, b.RotatorRot) > 0.1f;
        /// <summary>Host: a client finished loading and has no instrument child state yet.</summary>
        public void ResyncInstruments()
        {
            foreach (var child in _instruments.Values) { child.Stream.Reset(); child.Resend = true; }
        }
        internal void OnScopedInstrumentRouteChanged(bool producerChanged)
        {
            // Called only after the stamped route has changed. Parent item
            // revisions and pending root actions are independently authoritative.
            _waitingInstruments.Clear();
            foreach (var child in _instruments.Values)
            {
                child.Pending.Clear();
                if (producerChanged)
                {
                    child.Gate.Clear();
                    child.Requests.Clear();
                    ClearInstrumentSamples(child);
                    child.SampleHolder = 0;
                }
                child.Stream.Reset();
                child.Sent = null;
                child.Resend = true;
            }
        }

        internal void InstrumentFinal(ShipItem item)
        {
            if (InteractionContext.Suppressed || !IsConnectedSession || !CoordSpace.Ready || !HasInstrument(item)) return;
            if (!_byItem.TryGetValue(item, out var entry)) return;
            var child = BindInstrument(entry); if (child == null) return;
            if (SessionGateway.IsBubbleMember() && !LocalHand(item)) return; // Drop uses its separate final hook below.
            SendInstrument(entry, child, true);
        }
        private void InstrumentPickedUp(ShipItem item)
        {
            if (!_byItem.TryGetValue(item, out var entry) || !HasInstrument(item)) return;
            var child = BindInstrument(entry);
            if (child == null) return;
            ApplyPendingInstrumentSamples(entry, child);
            RestoreInstrument(child, child.Latest);
            child.Stream.Reset();
        }
        internal void InstrumentDropped(ShipItem item)
        {
            if (InteractionContext.Suppressed || !IsConnectedSession || !CoordSpace.Ready || !HasInstrument(item)) return;
            if (!_byItem.TryGetValue(item, out var entry)) return;
            var child = BindInstrument(entry); if (child == null) return;
            SendInstrument(entry, child, true);
            if (SessionGateway.IsBubbleMember()) SlaveInstrument(child);
        }
        private void TickInstruments(float dt)
        {
            if (!CoordSpace.Ready || !GameState.playing || GameState.currentlyLoading) return;
            const float interval = 1f / 15f;
            _instrumentTimer += dt;
            bool send = _instrumentTimer >= interval;
            if (send) _instrumentTimer %= interval;
            if (!send) return;
            foreach (var pair in _instruments)
                if (!_byInstanceId.TryGetValue(pair.Key, out var alive) || alive.Item != pair.Value.Item ||
                    pair.Value.Joint == null || pair.Value.Body == null)
                    _expiredInstruments.Add(pair.Key);
            foreach (int id in _expiredInstruments)
            {
                RestoreInstrument(_instruments[id]);
                _instruments.Remove(id);
                if (!_byInstanceId.ContainsKey(id)) _waitingInstruments.Remove(id);
            }
            _expiredInstruments.Clear();
            for (int i = 0; i < _instrumentEntries.Count; i++)
            {
                var entry = _instrumentEntries[i];
                var child = BindInstrument(entry); if (child == null) continue;
                if (_waitingInstruments.TryGetValue(entry.InstanceId, out var waiting)) { ReceiveInstrument(entry, child, waiting); _waitingInstruments.Remove(entry.InstanceId); }
                bool remote = RemoteInstrument(child.Item);
                if (remote) SlaveInstrument(child); else RestoreInstrument(child, child.Latest);
                if (!remote && child.Slaved) continue; // A binding wait must not publish the stale local simulation.
                if (SessionGateway.IsBubbleLeader())
                {
                    if (!remote) SendInstrument(entry, child, child.Resend, periodic: !child.Resend);
                    else if (child.Resend && child.Latest != null && child.SampleHolder == entry.HolderNetId)
                    {
                        // Use the actual source snapshot for a joining peer, even if the guest stopped moving.
                        var resend = NextStateMsg(child, child.Latest.Final);
                        CopyInstrument(child.Latest, resend);
                        resend.ParentRevision = entry.Revision;
                        resend.Revision = ++child.Revision;
                        SessionGateway.Send(resend, DeliveryMethod.ReliableOrdered);
                        child.Resend = false;
                    }
                }
                else if (SessionGateway.IsBubbleMember() && LocalHand(child.Item)) SendInstrument(entry, child, child.Resend, periodic: !child.Resend);
            }
        }
        private readonly List<int> _expiredInstruments = new List<int>();

        internal void ApplyRemoteInstruments()
        {
            if (!SessionGateway.IsConnected() || !CoordSpace.Ready || !GameState.playing || GameState.currentlyLoading) return;
            if (Time.timeScale <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
            {
                foreach (var pair in _instruments)
                {
                    if (!pair.Value.Slaved) continue;
                    SilenceInstrumentEffects(pair.Value);
                    pair.Value.SettledAtTick = long.MinValue;
                }
                return;
            }
            double localNow = _net.Clock.LocalTimeMs;
            double serverNow = localNow + _net.Clock.OffsetMs;
            var players = CoopBehaviour.Instance?.Players;
            foreach (var pair in _instruments)
            {
                var child = pair.Value;
                if (child.Item == null || child.Body == null || child.Joint == null || !child.Slaved || !RemoteInstrument(child.Item) ||
                    !_byInstanceId.TryGetValue(pair.Key, out var entry)) continue;
                ApplyPendingInstrumentSamples(entry, child);
                if (child.Visuals.Count == 0) continue;
                double tick = child.SampleHolder != 0 && players != null &&
                    players.TryGetRenderTick(child.SampleHolder, localNow, serverNow, out double holderTick)
                    ? child.Playback.AdvanceTowardsExact(holderTick, localNow)
                    : child.Playback.AdvanceExact(serverNow, localNow, Mathf.Max(90f, InterpDelayMs));
                child.Pose.ApplyAt(child.Joint.transform, tick);
                var from = child.Visuals[0];
                var to = from;
                for (int i = 1; i < child.Visuals.Count && tick > from.Tick; i++)
                {
                    to = child.Visuals[i];
                    if (tick < to.Tick) break;
                    from = to;
                }
                bool settled = from == to && child.Pose.IsSettledAt(tick) && child.Rotator.IsSettledAt(tick);
                if (!settled || child.SettledAtTick != from.Tick)
                {
                    float blend = from == to ? 0f : Mathf.Clamp01((float)((tick - from.Tick) / (to.Tick - from.Tick)));
                    ApplyInstrumentFields(child, from, to, blend);
                    if (child.Rod != null)
                    {
                        var fish = ReadRodFish(child.Rod);
                        if (!ReferenceEquals(fish, child.FishComp)) CacheFishComponents(child, fish);
                        if (fish != null) child.Rotator.ApplyAt(child.FishRotator, tick);
                    }
                    child.SettledAtTick = settled ? from.Tick : long.MinValue;
                }
                else
                {
                    InvokeUpdateRope(child);
                }
            }
        }
        public void OnInstrumentRequest(InstrumentRequestMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId(); if (actor == 0) return;
            var entry = HostLookup(msg.InstanceId, msg.PrefabIndex); var child = BindInstrument(entry);
            if (child == null || !entry.Requests.Accept(actor, msg.RequestId, true)) return;
            uint parentRevision = BuildState(entry, _net.Clock.ServerTick).Revision;
            // A preceding handoff's child stream cannot cross a later root action. A final
            // drop may still carry the pre-ack revision when it names that exact root request.
            if (!entry.InstrumentEpoch.Accept(msg.ParentRevision, parentRevision, actor, msg.RequestId)) return;
            if (!child.Requests.AcceptPose(actor, msg.RequestId, msg.Tick)) return;
            bool remote = RemoteInstrument(child.Item);
            if (remote) SlaveInstrument(child); else RestoreInstrument(child, child.Latest);
            // Keep the original capture time so the same sample can play with the owner's root pose.
            var state = new InstrumentStateMsg { Final = msg.Final, ParentRevision = parentRevision, Revision = ++child.Revision };
            CopyInstrument(msg, state);
            BufferInstrument(child, state, entry.HolderNetId);
            if (!remote)
            {
                child.Pose.ApplyAt(child.Joint.transform, state.Tick);
                ApplyInstrumentFields(child, state, state, 0f);
                ResumeFishSimulation(child, state);
                child.Body.isKinematic = msg.Kinematic;
                if (!msg.Kinematic) child.Body.velocity = msg.Velocity;
            }
            // If the owner's stream has settled, no later pose will repair a dropped relay.
            SessionGateway.Send(state, state.Final || !SessionGateway.CanSendUnreliable()
                ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }
        private static void CopyInstrument(InstrumentBody source, InstrumentBody target)
        {
            target.InstanceId = source.InstanceId; target.PrefabIndex = source.PrefabIndex; target.RequestId = source.RequestId; target.Tick = source.Tick;
            target.Final = source.Final; target.Kinematic = source.Kinematic; target.Thrown = source.Thrown; target.Throwing = source.Throwing;
            target.RealPos = source.RealPos; target.Rot = source.Rot; target.Velocity = source.Velocity; target.Limit = source.Limit; target.TargetLength = source.TargetLength;
            target.Bend = source.Bend; target.ReelVolume = source.ReelVolume; target.RotatorPos = source.RotatorPos; target.RotatorRot = source.RotatorRot;
            target.FishPrefab = source.FishPrefab; target.FishDead = source.FishDead; target.Splash = source.Splash; target.TensionSound = source.TensionSound;
            target.FishTimer = source.FishTimer; target.FishPullForce = source.FishPullForce; target.FishSnapTimer = source.FishSnapTimer;
            target.FishEnergy = source.FishEnergy; target.FishTension = source.FishTension;
            target.BodyActive = source.BodyActive; target.StaticBobberActive = source.StaticBobberActive;
        }
        public void OnInstrumentState(InstrumentStateMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(peer) || _tombstones.Contains(msg.InstanceId)) return;
            if (!_byInstanceId.TryGetValue(msg.InstanceId, out var entry) || BindInstrument(entry) == null)
            { if (!_waitingInstruments.TryGetValue(msg.InstanceId, out var old) || unchecked((int)(msg.Revision - old.Revision)) > 0) _waitingInstruments[msg.InstanceId] = msg; return; }
            ReceiveInstrument(entry, BindInstrument(entry), msg);
        }
        private void ReceiveInstrument(ItemEntry entry, Instrument child, InstrumentStateMsg msg)
        {
            if (entry.PrefabIndex != msg.PrefabIndex || LocalHand(child.Item) || unchecked((int)(msg.ParentRevision - entry.Gate.Version)) < 0) return;
            if (!child.Gate.Receive(msg.Revision, msg.Tick, 0, 0, SessionGateway.LocalNetId(), out var semantic, out var pose)) return;
            SlaveInstrument(child);
            child.Pending.Enqueue(msg);
            ApplyPendingInstrumentSamples(entry, child);
        }

        private void ApplyPendingInstrumentSamples(ItemEntry entry, Instrument child)
        {
            if (entry.Gate.Pending || !entry.Gate.HasState) return;
            while (child.Pending.TryTake(entry.Gate.Version, out var msg))
                BufferInstrument(child, msg, entry.HolderNetId);
        }
        private static void ClearInstrumentSamples(Instrument child, bool preservePlayback = false)
        {
            child.Pose.Clear(); child.Rotator.Clear(); child.Visuals.Clear(); child.Latest = null;
            child.SettledAtTick = long.MinValue;
            child.HasLastTargetLength = false;
            child.Playback.Reset(preservePlayback);
        }

        private void BufferInstrument(Instrument child, InstrumentStateMsg msg, uint holder)
        {
            // A new source may have captured its first pose before the old source's last pose.
            // Ordinary item revisions keep the previous samples for interpolation.
            if (child.Latest != null && child.SampleHolder != holder && msg.Tick <= child.Latest.Tick)
                ClearInstrumentSamples(child, preservePlayback: true);
            child.SampleHolder = holder;
            child.Latest = msg;
            child.SettledAtTick = long.MinValue;
            double localNow = _net.Clock.LocalTimeMs;
            child.Playback.Observe(msg.Tick, localNow + _net.Clock.OffsetMs, localNow);
            child.Pose.Push(msg.Tick, msg.RealPos, msg.Rot, msg.Velocity);
            child.Rotator.Push(msg.Tick, msg.RotatorPos, msg.RotatorRot);
            child.Visuals.Push(msg);
        }

        private static void InvokeUpdateRope(Instrument child)
        {
            if (child.Rod != null)
            {
                if (CallRodUpdateRope != null) CallRodUpdateRope(child.Rod);
                else InvokeInstrument(child.Rod, "UpdateRope");
            }
            else if (child.Log != null)
            {
                if (CallLogUpdateRope != null) CallLogUpdateRope(child.Log);
                else InvokeInstrument(child.Log, "UpdateRope");
            }
        }

        private static void ApplyInstrumentFields(Instrument child, InstrumentBody msg, InstrumentBody next, float blend)
        {
            var limit = child.Joint.linearLimit; limit.limit = Mathf.Lerp(msg.Limit, next.Limit, blend); child.Joint.linearLimit = limit;
            if (child.Body.gameObject.activeSelf != msg.BodyActive) child.Body.gameObject.SetActive(msg.BodyActive);
            float reelVolume = Mathf.Lerp(msg.ReelVolume, next.ReelVolume, blend);
            float targetLength = Mathf.Lerp(msg.TargetLength, next.TargetLength, blend);
            if (child.Rod != null)
            {
                var rod = child.Rod;
                if (RefRodTargetLength != null) RefRodTargetLength(rod) = targetLength; else ItemComponents.Set(rod, "currentTargetLength", targetLength);
                if (!child.RodSpinnerResolved)
                {
                    child.RodSpinnerResolved = true;
                    child.RodSpinner = RefRodSpinner != null ? RefRodSpinner(rod) : ItemComponents.Read<Transform>(rod, "spinner");
                    child.RodSpinnerSpeed = RefRodSpinnerSpeed != null ? RefRodSpinnerSpeed(rod) : ItemComponents.Read<float>(rod, "spinnerSpeed");
                    child.RodScrollRollSpeed = RefRodScrollRollSpeed != null ? RefRodScrollRollSpeed(rod) : ItemComponents.Read<float>(rod, "scrollRollSpeed");
                }
                if (child.HasLastTargetLength)
                {
                    float deltaLen = targetLength - child.LastAppliedTargetLength;
                    if (Mathf.Abs(deltaLen) > 1e-5f && child.RodSpinner != null && Mathf.Abs(child.RodScrollRollSpeed) > 1e-5f)
                        child.RodSpinner.Rotate(Vector3.right, deltaLen * (child.RodSpinnerSpeed / child.RodScrollRollSpeed), Space.Self);
                }
                child.LastAppliedTargetLength = targetLength;
                child.HasLastTargetLength = true;
                if (RefRodReelVolume != null) RefRodReelVolume(rod) = reelVolume; else ItemComponents.Set(rod, "targetReelVolume", reelVolume);
                // Don't leave remote input/throw coroutines latched when simulation later returns to this machine.
                if (RefRodActivated != null) RefRodActivated(rod) = false; else ItemComponents.Set(rod, "activated", false);
                if (RefRodHolding != null) RefRodHolding(rod) = false; else ItemComponents.Set(rod, "holding", false);
                if (RefRodThrowing != null) RefRodThrowing(rod) = false; else ItemComponents.Set(rod, "throwing", false);
                if (child.ReelAudio == null && RefRodReelAudio != null) child.ReelAudio = RefRodReelAudio(rod);
                if (child.ReelAudio != null)
                {
                    child.ReelAudio.volume = reelVolume;
                    if (reelVolume > 0.001f && !child.ReelAudio.isPlaying && child.ReelAudio.isActiveAndEnabled)
                        child.ReelAudio.Play();
                }

                float bend = Mathf.Lerp(msg.Bend, next.Bend, blend);
                if (RefRodBend != null) RefRodBend(rod) = bend; else ItemComponents.Set(rod, "currentRodBend", bend);
                if (CallRodUpdateBend != null) CallRodUpdateBend(rod); else InvokeInstrument(rod, "UpdateBend");

                if (child.StaticBobber == null && RefRodStaticBobber != null) child.StaticBobber = RefRodStaticBobber(rod);
                if (child.StaticBobber != null && child.StaticBobber.activeSelf != msg.StaticBobberActive) child.StaticBobber.SetActive(msg.StaticBobberActive);

                var fish = ReadRodFish(rod);
                if (!ReferenceEquals(fish, child.FishComp)) CacheFishComponents(child, fish);
                if (fish != null)
                {
                    var prefabs = PrefabsDirectory.instance?.directory;
                    var prefab = prefabs != null && msg.FishPrefab > 0 && msg.FishPrefab < prefabs.Length ? prefabs[msg.FishPrefab] : null;
                    fish.currentFish = prefab; fish.fishDead = msg.FishDead;
                    if (RefFishEnergy != null) RefFishEnergy(fish) = msg.FishEnergy; else ItemComponents.Set(fish, "fishEnergy", msg.FishEnergy);
                    if (RefFishTension != null) RefFishTension(fish) = msg.FishTension; else ItemComponents.Set(fish, "currentTargetTension", msg.FishTension);
                    if (prefab != child.LastAppliedFishPrefab)
                    {
                        child.LastAppliedFishPrefab = prefab;
                        child.LastAppliedFishMesh = prefab != null ? prefab.GetComponent<MeshFilter>()?.sharedMesh : null;
                    }
                    if (child.FishMesh != null && child.FishMesh.sharedMesh != child.LastAppliedFishMesh) child.FishMesh.sharedMesh = child.LastAppliedFishMesh;
                    if (child.FishRenderer != null) child.FishRenderer.enabled = prefab != null;
                    if (child.FishParticles != null) { var emission = child.FishParticles.emission; emission.enabled = msg.Splash; }
                    if (child.FishTensionAudio != null) { if (msg.TensionSound && !child.FishTensionAudio.isPlaying) child.FishTensionAudio.Play(); else if (!msg.TensionSound && child.FishTensionAudio.isPlaying) child.FishTensionAudio.Stop(); }
                }
            }
            else if (child.Log != null)
            {
                var log = child.Log;
                if (RefLogTargetLength != null) RefLogTargetLength(log) = targetLength; else ItemComponents.Set(log, "currentTargetLength", targetLength);
                if (RefLogReelVolume != null) RefLogReelVolume(log) = reelVolume; else ItemComponents.Set(log, "targetReelVolume", reelVolume);
                if (RefLogActivated != null) RefLogActivated(log) = false; else ItemComponents.Set(log, "activated", false);
                if (RefLogHolding != null) RefLogHolding(log) = false; else ItemComponents.Set(log, "holding", false);
                if (RefLogThrowing != null) RefLogThrowing(log) = false; else ItemComponents.Set(log, "throwing", false);
                if (RefLogThrown != null) RefLogThrown(log) = msg.Thrown; else ItemComponents.Set(log, "thrown", msg.Thrown);
                if (child.ReelAudio == null && RefLogReelAudio != null) child.ReelAudio = RefLogReelAudio(log);
                if (child.ReelAudio != null)
                {
                    child.ReelAudio.volume = reelVolume;
                    if (reelVolume > 0.001f && !child.ReelAudio.isPlaying && child.ReelAudio.isActiveAndEnabled)
                        child.ReelAudio.Play();
                }
            }
            InvokeUpdateRope(child);
        }
        private static void InvokeInstrument(ShipItem item, string method)
        {
            var type = item.GetType();
            if (!InstrumentCalls.TryGetValue(type, out var byName)) InstrumentCalls[type] = byName = new Dictionary<string, MethodInfo>();
            if (!byName.TryGetValue(method, out var call))
                byName[method] = call = type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance);
            if (call == null) throw new MissingMethodException(type.Name, method); call.Invoke(item, null);
        }
        private static readonly Dictionary<Type, Dictionary<string, MethodInfo>> InstrumentCalls = new Dictionary<Type, Dictionary<string, MethodInfo>>();
        private void ClearInstruments()
        { foreach (var child in _instruments.Values) RestoreInstrument(child); _instruments.Clear(); _waitingInstruments.Clear(); _expiredInstruments.Clear(); _instrumentTimer = 0; }
    }
    internal static class InstrumentPosePatches
    {
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            foreach (var type in new[] { typeof(ShipItemFishingRod), typeof(ShipItemChipLog) })
            {
                foreach (string method in new[] { "Update", "ExtraLateUpdate" }) hooks.Install(type, method, Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreSimulation))));
                foreach (string method in new[] { "OnAltActivate", "OnScroll" })
                {
                    if (type == typeof(ShipItemChipLog) && method == "OnScroll") continue;
                    hooks.Install(type, method, method == "OnScroll" ? new[] { typeof(float) } : Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostInput))));
                }
            }
            // Run before third-party prefixes such as Better Fishing's FishingLineTension so remote
            // fishing rods never simulate local tension, forces or audio.
            foreach (string method in new[] { "Update", "FixedUpdate" })
                hooks.Install(typeof(FishingRodFish), method, Type.EmptyTypes,
                    m => harmony.Patch(m, prefix: Callback(nameof(PreFish), Priority.First)));
            hooks.Install(typeof(GoPointer), "DropItem", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreDrop)), postfix: Callback(nameof(PostDrop), Priority.Last)));
            PatchHealth.Report("Instrument poses", hooks);
        }
        private static HarmonyMethod Callback(string name, int priority = Priority.Normal) => new HarmonyMethod(typeof(InstrumentPosePatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)) { priority = priority };
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[InstrumentPosePatches] " + error); } catch { } }
        // Every frame per instrument and per fish: a plain try/catch, not PatchGuard (no closure per call).
        private static bool PreSimulation(ShipItem __instance)
        {
            var sync = ItemSync.Instance;
            if (sync == null || !sync.IsSessionActive) return true;
            try { return !sync.SuppressInstrumentSimulation(__instance); }
            catch (Exception e) { Report(e); return true; }
        }
        private static bool PreFish(FishingRodFish __instance)
        {
            var sync = ItemSync.Instance;
            if (sync == null || !sync.IsSessionActive) return true;
            try { return !sync.SuppressInstrumentSimulation(ItemSync.ReadFishRod(__instance)); }
            catch (Exception e) { Report(e); return true; }
        }
        private static void PostInput(ShipItem __instance) => PatchGuard.Run(() => { if (InteractionContext.HasInput && !InteractionContext.Suppressed) ItemSync.Instance?.InstrumentFinal(__instance); }, Report);
        private static void PreDrop(GoPointer __instance, out ShipItem __state)
        { ShipItem state = null; PatchGuard.Run(() => state = __instance.GetHeldItem() as ShipItem, Report); __state = state; }
        private static void PostDrop(ShipItem __state) => PatchGuard.Run(() => { if (__state != null && __state.held == null) ItemSync.Instance?.InstrumentDropped(__state); }, Report);
    }
}
