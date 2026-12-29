using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    public sealed class WorldClockStateMsg : INetMessage
    {
        public const float SecondsPerGameHour = WorldClockRates.SecondsPerGameHour;

        public long ServerLogicClockMs;
        public int GameDay;
        public float GlobalTimeOfDay;
        public float TimeScale = 1f;
        public bool WarpActive;
        public byte SleepingCount;
        public byte EligibleCount;
        public byte AfkCount;
        public SleepWarpMode WarpMode;

        public MsgType Type => MsgType.WorldClockState;

        public void Serialize(NetDataWriter w)
        {
            if (ServerLogicClockMs < 0)
                throw new InvalidDataException("Negative WorldClockState ServerLogicClockMs");
            if (GameDay < 0)
                throw new InvalidDataException("Negative WorldClockState GameDay");
            if (!IsFinite(GlobalTimeOfDay) || GlobalTimeOfDay < 0f || GlobalTimeOfDay >= 24f)
                throw new InvalidDataException("Invalid WorldClockState GlobalTimeOfDay");
            if (!IsFinite(TimeScale) || TimeScale < 0f || TimeScale > 2048f)
                throw new InvalidDataException("Invalid WorldClockState TimeScale");
            if (WarpMode > SleepWarpMode.Timeskip)
                throw new InvalidDataException("Invalid WorldClockState WarpMode");
            if (WarpMode != SleepWarpMode.None && !WarpActive)
                throw new InvalidDataException("WorldClockState WarpMode requires WarpActive");

            w.Put(ServerLogicClockMs);
            w.Put(GameDay);
            w.Put(GlobalTimeOfDay);
            w.Put(TimeScale);
            w.Put(WarpActive);
            w.Put(SleepingCount);
            w.Put(EligibleCount);
            w.Put(AfkCount);
            if (WarpMode != SleepWarpMode.None)
                w.Put((byte)WarpMode);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 8 + 4 + 4 + 4 + 1 + 1 + 1 + 1)
                throw new InvalidDataException("Truncated WorldClockStateMsg");

            long clockMs = r.GetLong();
            int gameDay = r.GetInt();
            float tod = r.GetFloat();
            float scale = r.GetFloat();
            bool warpActive = r.GetBool();
            byte sleepingCount = r.GetByte();
            byte eligibleCount = r.GetByte();
            byte afkCount = r.GetByte();

            SleepWarpMode warpMode = SleepWarpMode.None;
            if (r.AvailableBytes == 1)
            {
                byte rawMode = r.GetByte();
                if (rawMode == 0 || rawMode > (byte)SleepWarpMode.Timeskip)
                    throw new InvalidDataException("Invalid WorldClockStateMsg WarpMode");
                warpMode = (SleepWarpMode)rawMode;
                if (!warpActive)
                    throw new InvalidDataException("Mismatched WorldClockStateMsg WarpActive and WarpMode");
            }
            else if (r.AvailableBytes != 0)
            {
                throw new InvalidDataException("Invalid WorldClockStateMsg trailing bytes");
            }

            if (clockMs < 0 || gameDay < 0 ||
                !IsFinite(tod) || tod < 0f || tod >= 24f ||
                !IsFinite(scale) || scale < 0f || scale > 2048f)
            {
                throw new InvalidDataException("Invalid WorldClockStateMsg values");
            }

            ServerLogicClockMs = clockMs;
            GameDay = gameDay;
            GlobalTimeOfDay = tod;
            TimeScale = scale;
            WarpActive = warpActive;
            SleepingCount = sleepingCount;
            EligibleCount = eligibleCount;
            AfkCount = afkCount;
            WarpMode = warpMode;
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    public sealed class PlayerCharacterStateMsg : INetMessage
    {
        public const int ReputationSlotCount = 8;
        internal const int WireBytes = 12 * sizeof(float) + sizeof(short) + ReputationSlotCount * sizeof(int);

        public float Food = 100f;
        public float FoodDebt = 100f;
        public float Water = 100f;
        public float Sleep = 100f;
        public float SleepDebt = 100f;
        public float Vitamins = 100f;
        public float Protein = 100f;
        public float Alcohol;
        public float TobaccoWhite;
        public float TobaccoGreen;
        public float TobaccoBlack;
        public float TobaccoBrown;
        public short LastVisitedPort = -1;
        public int[] Reputation = new int[ReputationSlotCount];
        public ulong ReputationGeneration;

        // Private provenance for the final disconnect payload and the direct Embedded
        // fallback. The ordinary PlayerCharacterState wire stays byte-for-byte unchanged.
        internal ulong RecoveryEpoch, RecoverySession, RecoveryOperation;
        internal uint RecoverySequence;
        internal ulong ConsumeEpoch, ConsumeSession, ConsumeOperation;
        internal uint ConsumeSequence;
        internal ulong MushroomOperation;
        internal float MushroomRemaining;

        public MsgType Type => MsgType.PlayerCharacterState;

        public void Serialize(NetDataWriter w)
        {
            SerializeCore(w);
            if (ReputationGeneration != 0) w.Put(ReputationGeneration);
        }

        internal void SerializeCore(NetDataWriter w)
        {
            WriteNeed(w, Food);
            WriteNeed(w, FoodDebt);
            WriteNeed(w, Water);
            WriteNeed(w, Sleep);
            WriteNeed(w, SleepDebt);
            WriteNeed(w, Vitamins);
            WriteNeed(w, Protein);
            WriteNeed(w, Alcohol);
            WriteNeed(w, TobaccoWhite);
            WriteNeed(w, TobaccoGreen);
            WriteNeed(w, TobaccoBlack);
            WriteNeed(w, TobaccoBrown);
            w.Put(LastVisitedPort);

            int[] rep = Reputation ?? Array.Empty<int>();
            for (int i = 0; i < ReputationSlotCount; i++)
                w.Put(i < rep.Length ? rep[i] : 0);
        }

        public void Deserialize(NetDataReader r)
        {
            RecoveryEpoch = RecoverySession = RecoveryOperation = 0;
            RecoverySequence = 0;
            ConsumeEpoch = ConsumeSession = ConsumeOperation = 0;
            ConsumeSequence = 0;
            MushroomOperation = 0;
            MushroomRemaining = 0;
            if (r.AvailableBytes < WireBytes)
                throw new InvalidDataException("Truncated PlayerCharacterStateMsg");

            Food = ReadNeed(r);
            FoodDebt = ReadNeed(r);
            Water = ReadNeed(r);
            Sleep = ReadNeed(r);
            SleepDebt = ReadNeed(r);
            Vitamins = ReadNeed(r);
            Protein = ReadNeed(r);
            Alcohol = ReadNeed(r);
            TobaccoWhite = ReadNeed(r);
            TobaccoGreen = ReadNeed(r);
            TobaccoBlack = ReadNeed(r);
            TobaccoBrown = ReadNeed(r);
            LastVisitedPort = r.GetShort();

            var rep = new int[ReputationSlotCount];
            for (int i = 0; i < ReputationSlotCount; i++)
                rep[i] = r.GetInt();
            Reputation = rep;
            ReputationGeneration = 0;
            if (r.AvailableBytes == 0) return;
            if (r.AvailableBytes != sizeof(ulong))
                throw new InvalidDataException("Invalid PlayerCharacterStateMsg reputation generation field.");
            ReputationGeneration = r.GetULong();
        }

        private static void WriteNeed(NetDataWriter w, float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v < -1000f || v > 10000f)
                throw new InvalidDataException("Invalid PlayerCharacterState float value");
            w.Put(v);
        }

        private static float ReadNeed(NetDataReader r)
        {
            float v = r.GetFloat();
            if (float.IsNaN(v) || float.IsInfinity(v) || v < -1000f || v > 10000f)
                throw new InvalidDataException("Invalid PlayerCharacterState float value");
            return v;
        }
    }

    public sealed class RecoverVesselRequestMsg : INetMessage
    {
        public const byte ModePlayerOnly = 0;
        public const byte ModePlayerAndVessel = 1;
        public const byte ModePlayerAndVesselAboard = 2;

        public byte Mode;
        public ushort BoatIndex;
        public ushort DestinationPortIndex;
        public uint ClientRequestId;

        public MsgType Type => MsgType.RecoverVesselRequest;

        public void Serialize(NetDataWriter w)
        {
            if (Mode > ModePlayerAndVesselAboard)
                throw new InvalidDataException("Invalid RecoverVesselRequest mode");
            w.Put(Mode);
            w.Put(BoatIndex);
            w.Put(DestinationPortIndex);
            w.Put(ClientRequestId);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + 2 + 2 + 4)
                throw new InvalidDataException("Truncated RecoverVesselRequestMsg");
            byte mode = r.GetByte();
            if (mode > ModePlayerAndVesselAboard)
                throw new InvalidDataException("Invalid RecoverVesselRequest mode");
            Mode = mode;
            BoatIndex = r.GetUShort();
            DestinationPortIndex = r.GetUShort();
            ClientRequestId = r.GetUInt();
        }
    }

    public sealed class VesselPurchaseOrHouseRequestMsg : INetMessage
    {
        // Region of a house. The server's catalogue does not list the houses of mods, so the buyer names them.
        public const byte HouseRegion = byte.MaxValue;

        public ushort SceneIndex;
        public byte Region;
        public int ExpectedPrice;
        public Vector3 SpawnPos;
        public Quaternion SpawnRot = Quaternion.identity;
        public uint ClientRequestId;

        public MsgType Type => MsgType.VesselPurchaseOrHouseRequest;

        public void Serialize(NetDataWriter w)
        {
            if (ExpectedPrice < 0 || !IsFinite(SpawnPos) || !IsFinite(SpawnRot))
                throw new InvalidDataException("Invalid VesselPurchaseOrHouseRequestMsg");
            w.Put(SceneIndex);
            w.Put(Region);
            w.Put(ExpectedPrice);
            w.PutVector3(SpawnPos);
            w.PutQuaternion(SpawnRot);
            w.Put(ClientRequestId);
        }

        public void Deserialize(NetDataReader r)
        {
            const int FixedBytes = sizeof(ushort) + sizeof(byte) + sizeof(int) + 3 * sizeof(float) + 4 * sizeof(float) + sizeof(uint);
            if (r.AvailableBytes < FixedBytes)
                throw new InvalidDataException("Truncated VesselPurchaseOrHouseRequestMsg");

            ushort sceneIndex = r.GetUShort();
            byte region = r.GetByte();
            int expectedPrice = r.GetInt();
            Vector3 spawnPos = r.GetVector3();
            Quaternion spawnRot = r.GetQuaternion();
            uint reqId = r.GetUInt();

            if (expectedPrice < 0 || !IsFinite(spawnPos) || !IsFinite(spawnRot))
                throw new InvalidDataException("Invalid VesselPurchaseOrHouseRequestMsg values");

            SceneIndex = sceneIndex;
            Region = region;
            ExpectedPrice = expectedPrice;
            SpawnPos = spawnPos;
            SpawnRot = spawnRot;
            ClientRequestId = reqId;
        }

        private static bool IsFinite(Vector3 v) =>
            !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
            !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
            !float.IsNaN(v.z) && !float.IsInfinity(v.z);

        private static bool IsFinite(Quaternion q) =>
            !float.IsNaN(q.x) && !float.IsInfinity(q.x) &&
            !float.IsNaN(q.y) && !float.IsInfinity(q.y) &&
            !float.IsNaN(q.z) && !float.IsInfinity(q.z) &&
            !float.IsNaN(q.w) && !float.IsInfinity(q.w);
    }

    public sealed class VesselLifecycleStateMsg : INetMessage
    {
        internal const string InitialStarterSpawn = "initial-starter";
        public const byte KindSpawnedPurchasedClone = 0;
        public const byte KindRemovedSoldVessel = 1;
        public const byte KindRecoveredVesselTeleport = 2;
        public const byte KindHouseOwnershipSync = 3;
        public const byte KindStarterSetGranted = 4;
        public const byte KindVesselJoinCancelled = 5;

        // Only set for the transitioning player, including partial recovery (boat left behind).
        public uint PoseEpoch;

        internal bool IsPanelLanding => Kind == KindRecoveredVesselTeleport && Succeeded &&
            BoatIndex == 0 && RequestId == 0 && PoseEpoch != 0 && DestinationPortIndex >= 0;

        internal bool AdvancesPose(uint current) => IsNewPoseEpoch(PoseEpoch, current);
        internal static bool IsNewPoseEpoch(uint incoming, uint current) => incoming != 0 &&
            (current == 0 || unchecked((int)(incoming - current)) > 0);

        public const byte RecoveryFlagNone = 0;
        public const byte RecoveryFlagStayAboard = 1 << 0;
        public const byte RecoveryFlagUsedPierBerth = 1 << 1;

        public byte RecoveryFlags;
        public short DestinationPortIndex = -1;
        public bool StayAboard => (RecoveryFlags & RecoveryFlagStayAboard) != 0;
        public bool UsedPierBerth => (RecoveryFlags & RecoveryFlagUsedPierBerth) != 0;

        // A scene has one owner. Zero is reserved and the count itself is a ushort.
        public const int MaxHouses = ushort.MaxValue;
        private const int HouseRowBytes = sizeof(ushort) + 16;
        internal const int MaxWireBytes = BubbleWire.MaxEnvelopeBytes + MaxHouses * HouseRowBytes;
        public const int MaxErrorChars = 128;

        public byte Kind;
        public uint RequestId;
        public bool Succeeded = true;
        public string ErrorReason = "";
        public ushort BoatIndex;
        public Guid VesselId;
        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public Guid OwnerCrewId;
        public byte StarterRegion;
        public ushort[] HouseSceneIndices = Array.Empty<ushort>();
        public Guid[] HouseOwnerCrewIds = Array.Empty<Guid>();
        public VesselManifestDto Manifest;

        public MsgType Type => MsgType.VesselLifecycleState;

        internal static void ValidateHouseOwners(ushort[] houses, Guid[] owners, bool legacyWithoutOwners = false)
        {
            if (houses.Length > MaxHouses || (owners.Length != houses.Length && !(legacyWithoutOwners && owners.Length == 0)))
                throw new InvalidDataException("Invalid house ownership array lengths.");
            if (houses.Length == 0) return;
            var seen = new HashSet<ushort>();
            for (int i = 0; i < houses.Length; i++)
                if (houses[i] == 0 || !seen.Add(houses[i]) || (owners.Length != 0 && owners[i] == Guid.Empty))
                    throw new InvalidDataException("Invalid house scene or owner.");
        }

        public void Serialize(NetDataWriter w)
        {
            if (Kind > KindVesselJoinCancelled)
                throw new InvalidDataException("Invalid VesselLifecycleState kind");

            ushort[] houses = HouseSceneIndices ?? Array.Empty<ushort>();
            Guid[] houseOwners = HouseOwnerCrewIds ?? Array.Empty<Guid>();
            ValidateHouseOwners(houses, houseOwners);

            if (!IsFinite(RealPos) || !IsFinite(Rot))
                throw new InvalidDataException("Invalid VesselLifecycleState pose");

            w.Put(Kind);
            w.Put(RequestId);
            if (Kind == KindRecoveredVesselTeleport || Kind == KindVesselJoinCancelled) w.Put(PoseEpoch);
            if (Kind == KindRecoveredVesselTeleport)
            {
                w.Put(RecoveryFlags);
                w.Put(DestinationPortIndex);
            }
            w.Put(Succeeded);
            BubbleWire.PutBoundedString(w, ErrorReason, MaxErrorChars);
            w.Put(BoatIndex);
            BubbleWire.PutGuid(w, VesselId);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);
            BubbleWire.PutGuid(w, OwnerCrewId);
            w.Put(StarterRegion);

            w.Put((ushort)houses.Length);
            for (int i = 0; i < houses.Length; i++)
            {
                w.Put(houses[i]);
                BubbleWire.PutGuid(w, houseOwners[i]);
            }

            bool hasManifest = Manifest != null;
            w.Put(hasManifest);
            if (hasManifest)
                Manifest.Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + 4 + 1 + 2)
                throw new InvalidDataException("Truncated VesselLifecycleStateMsg header");

            byte kind = r.GetByte();
            if (kind > KindVesselJoinCancelled)
                throw new InvalidDataException("Invalid VesselLifecycleState kind");

            uint reqId = r.GetUInt();
            uint poseEpoch = 0u;
            if (kind == KindRecoveredVesselTeleport || kind == KindVesselJoinCancelled)
            {
                if (r.AvailableBytes < 4 + 1 + 2)
                    throw new InvalidDataException("Truncated VesselLifecycleStateMsg pose epoch");
                poseEpoch = r.GetUInt();
            }
            byte recoveryFlags = 0;
            short destinationPortIndex = -1;
            if (kind == KindRecoveredVesselTeleport)
            {
                if (r.AvailableBytes < 1 + 2 + 1 + 2)
                    throw new InvalidDataException("Truncated VesselLifecycleStateMsg recovery metadata");
                recoveryFlags = r.GetByte();
                destinationPortIndex = r.GetShort();
            }
            bool succeeded = r.GetBool();
            string error = BubbleWire.ReadBoundedString(r, MaxErrorChars);

            if (r.AvailableBytes < 2 + 16 + 12 + 16 + 16 + 1 + 2 + 1)
                throw new InvalidDataException("Truncated VesselLifecycleStateMsg body");

            ushort boatIndex = r.GetUShort();
            Guid vesselId = BubbleWire.ReadGuid(r);
            Vector3 realPos = r.GetVector3();
            Quaternion rot = r.GetQuaternion();
            Guid ownerCrewId = BubbleWire.ReadGuid(r);
            byte starterRegion = r.GetByte();

            if (!IsFinite(realPos) || !IsFinite(rot))
                throw new InvalidDataException("Invalid VesselLifecycleState pose");

            int houseCount = BubbleWire.ReadCheckedCount(r, MaxHouses, HouseRowBytes);
            ushort[] houses = houseCount == 0 ? Array.Empty<ushort>() : new ushort[houseCount];
            Guid[] houseOwners = houseCount == 0 ? Array.Empty<Guid>() : new Guid[houseCount];
            for (int i = 0; i < houseCount; i++)
            {
                houses[i] = r.GetUShort();
                houseOwners[i] = BubbleWire.ReadGuid(r);
            }
            ValidateHouseOwners(houses, houseOwners);

            if (r.AvailableBytes < 1)
                throw new InvalidDataException("Truncated VesselLifecycleStateMsg manifest flag");
            bool hasManifest = r.GetBool();
            VesselManifestDto manifest = hasManifest ? VesselManifestDto.Read(r) : null;

            Kind = kind;
            RequestId = reqId;
            PoseEpoch = poseEpoch;
            RecoveryFlags = recoveryFlags;
            DestinationPortIndex = destinationPortIndex;
            Succeeded = succeeded;
            ErrorReason = error;
            BoatIndex = boatIndex;
            VesselId = vesselId;
            RealPos = realPos;
            Rot = rot;
            OwnerCrewId = ownerCrewId;
            StarterRegion = starterRegion;
            HouseSceneIndices = houses;
            HouseOwnerCrewIds = houseOwners;
            Manifest = manifest;
        }

        private static bool IsFinite(Vector3 v) =>
            !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
            !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
            !float.IsNaN(v.z) && !float.IsInfinity(v.z);

        private static bool IsFinite(Quaternion q) =>
            !float.IsNaN(q.x) && !float.IsInfinity(q.x) &&
            !float.IsNaN(q.y) && !float.IsInfinity(q.y) &&
            !float.IsNaN(q.z) && !float.IsInfinity(q.z) &&
            !float.IsNaN(q.w) && !float.IsInfinity(q.w);
    }
}
