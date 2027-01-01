using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal sealed class AdminRosterQuery
    {
        public int Offset, Limit;
        public string Query;
    }

    internal sealed class AdminRosterTarget
    {
        public Guid Id, CrewId, OwnerId;
        public uint Generation;
        public int Port;
        public string Reason;
        public bool ConfirmLast;
    }

    internal sealed class AdminRosterPage<T>
    {
        public int Total, Offset;
        public T[] Rows;
    }

    internal sealed class AdminPlayerCard
    {
        public Guid Id, CrewId, SupportVesselId;
        public string Name, CrewName, Stage;
        public bool Online, BubbleLeader, IsProtected, Banned, HasPose;
        public uint NetId, BubbleId, BubbleEpoch, PoseEpoch;
        public ushort AboardBoatIndex;
        public int LastPort, PingMs;
        public long LastSeenUtcMs;
        public Vector3 RealPos;
    }

    internal sealed class AdminVesselCard
    {
        public Guid Id, OwnerId, CrewId;
        public uint Generation, BubbleId, LeaderNetId;
        public ushort BoatIndex;
        public int PrefabIndex, Moorings, Aboard;
        public byte StorageKind;
        public string Label, Hull, CrewName, SimState;
        public bool HasPose, HasConditions, ActiveYardVisit;
        public Vector3 RealPos;
        public float HullDamage, WaterLevel;
    }

    internal sealed class AdminRosterPort
    {
        public int Id;
        public string Name;
        public bool Surveyed;
    }

    internal sealed class AdminRosterPreview
    {
        public string Impact = "", Confirmation = "";
        public string[] Blocked = Array.Empty<string>();
    }

    // Only bounded, typed data. No command text, object serialization or arbitrary JSON.
    internal static class AdminRosterWire
    {
        internal const string TeleportToVessel = "vessels.board";
        internal const int MaxRows = 10;
        private const int MaxPayload = 12288;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private static byte[] Write(Action<BinaryWriter> body)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Utf8))
            {
                writer.Write((byte)1);
                body(writer);
                if (stream.Length > MaxPayload) throw new InvalidDataException("Roster payload exceeds limit.");
                return stream.ToArray();
            }
        }

        private static T Read<T>(byte[] bytes, Func<BinaryReader, T> body)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxPayload) throw new InvalidDataException("Invalid roster payload length.");
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream, Utf8))
            {
                try
                {
                    if (reader.ReadByte() != 1) throw new InvalidDataException("Unsupported roster version.");
                    T result = body(reader);
                    if (stream.Position != stream.Length) throw new InvalidDataException("Trailing roster payload.");
                    return result;
                }
                catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated roster payload.", ex); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid roster text.", ex); }
            }
        }

        private static void PutText(BinaryWriter w, string value, int cap)
        {
            value = value ?? "";
            if (value.Length > cap) throw new InvalidDataException("Roster text exceeds limit.");
            byte[] data = Utf8.GetBytes(value);
            w.Write((ushort)data.Length);
            w.Write(data);
        }

        private static string GetText(BinaryReader r, int cap)
        {
            ushort length = r.ReadUInt16();
            if (length > cap * 4) throw new InvalidDataException("Roster text exceeds limit.");
            byte[] data = r.ReadBytes(length);
            if (data.Length != length) throw new EndOfStreamException();
            string value = Utf8.GetString(data);
            if (value.Length > cap) throw new InvalidDataException("Roster text exceeds limit.");
            return value;
        }

        private static void GuidValue(BinaryWriter w, Guid id) => w.Write(id.ToByteArray());
        private static Guid GuidValue(BinaryReader r)
        {
            byte[] value = r.ReadBytes(16);
            if (value.Length != 16) throw new EndOfStreamException();
            return new Guid(value);
        }
        private static bool Flag(BinaryReader r)
        {
            byte b = r.ReadByte();
            if (b > 1) throw new InvalidDataException("Invalid roster flag.");
            return b != 0;
        }
        private static void Vec(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        private static Vector3 Vec(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        private static void ValidatePage(int offset, int rows)
        {
            if (offset < 0 || rows < 1 || rows > MaxRows) throw new InvalidDataException("Invalid roster page.");
        }

        public static byte[] EncodeQuery(int offset = 0, int limit = MaxRows, string query = "") =>
            Write(w => { ValidatePage(offset, limit); w.Write(offset); w.Write(limit); PutText(w, query, 96); });
        public static AdminRosterQuery ReadQuery(byte[] b) => Read(b, r =>
        {
            var result = new AdminRosterQuery { Offset = r.ReadInt32(), Limit = r.ReadInt32(), Query = GetText(r, 96) };
            ValidatePage(result.Offset, result.Limit);
            return result;
        });

        public static byte[] EncodeTarget(Guid id, uint generation = 0, int port = -1,
            Guid crewId = default, Guid ownerId = default, string reason = "", bool confirmLast = false) => Write(w =>
        {
            GuidValue(w, id); w.Write(generation); w.Write(port);
            GuidValue(w, crewId); GuidValue(w, ownerId); PutText(w, reason, 160); w.Write(confirmLast);
        });

        public static AdminRosterTarget ReadTarget(byte[] b) => Read(b, r => new AdminRosterTarget
        {
            Id = GuidValue(r), Generation = r.ReadUInt32(), Port = r.ReadInt32(),
            CrewId = GuidValue(r), OwnerId = GuidValue(r), Reason = GetText(r, 160), ConfirmLast = Flag(r)
        });

        private static byte[] WritePage<T>(AdminRosterPage<T> page, Action<BinaryWriter, T> row) => Write(w =>
        {
            if (page.Rows.Length > MaxRows) throw new InvalidDataException("Too many roster entries.");
            w.Write(page.Total); w.Write(page.Offset); w.Write((byte)page.Rows.Length);
            foreach (T value in page.Rows) row(w, value);
        });

        private static AdminRosterPage<T> ReadPage<T>(byte[] b, Func<BinaryReader, T> row) => Read(b, r =>
        {
            int total = r.ReadInt32(), offset = r.ReadInt32(), count = r.ReadByte();
            if (total < 0 || offset < 0 || count > MaxRows || count > Math.Max(0, total - offset))
                throw new InvalidDataException("Invalid roster page.");
            var rows = new T[count];
            for (int i = 0; i < count; i++) rows[i] = row(r);
            return new AdminRosterPage<T> { Total = total, Offset = offset, Rows = rows };
        });

        public static byte[] WritePlayers(AdminRosterPage<AdminPlayerCard> page) => WritePage(page, (w, c) =>
        {
            GuidValue(w,c.Id); GuidValue(w,c.CrewId); GuidValue(w,c.SupportVesselId);
            PutText(w,c.Name,96); PutText(w,c.CrewName,96); PutText(w,c.Stage,32);
            w.Write(c.Online); w.Write(c.BubbleLeader); w.Write(c.IsProtected); w.Write(c.Banned); w.Write(c.HasPose);
            w.Write(c.NetId); w.Write(c.BubbleId); w.Write(c.BubbleEpoch); w.Write(c.PoseEpoch);
            w.Write(c.AboardBoatIndex); w.Write(c.LastPort); w.Write(c.PingMs); w.Write(c.LastSeenUtcMs); Vec(w,c.RealPos);
        });

        public static AdminRosterPage<AdminPlayerCard> ReadPlayers(byte[] b) => ReadPage(b, r => new AdminPlayerCard
        {
            Id=GuidValue(r), CrewId=GuidValue(r), SupportVesselId=GuidValue(r),
            Name=GetText(r,96), CrewName=GetText(r,96), Stage=GetText(r,32),
            Online=Flag(r), BubbleLeader=Flag(r), IsProtected=Flag(r), Banned=Flag(r), HasPose=Flag(r),
            NetId=r.ReadUInt32(), BubbleId=r.ReadUInt32(), BubbleEpoch=r.ReadUInt32(), PoseEpoch=r.ReadUInt32(),
            AboardBoatIndex=r.ReadUInt16(), LastPort=r.ReadInt32(), PingMs=r.ReadInt32(), LastSeenUtcMs=r.ReadInt64(), RealPos=Vec(r)
        });

        public static byte[] WriteVessels(AdminRosterPage<AdminVesselCard> page) => WritePage(page, (w,c) =>
        {
            GuidValue(w,c.Id); GuidValue(w,c.OwnerId); GuidValue(w,c.CrewId);
            w.Write(c.Generation); w.Write(c.BubbleId); w.Write(c.LeaderNetId); w.Write(c.BoatIndex);
            w.Write(c.PrefabIndex); w.Write(c.Moorings); w.Write(c.Aboard); w.Write(c.StorageKind);
            PutText(w,c.Label,96); PutText(w,c.Hull,96); PutText(w,c.CrewName,96); PutText(w,c.SimState,32);
            w.Write(c.HasPose); w.Write(c.HasConditions); w.Write(c.ActiveYardVisit);
            Vec(w,c.RealPos); w.Write(c.HullDamage); w.Write(c.WaterLevel);
        });

        public static AdminRosterPage<AdminVesselCard> ReadVessels(byte[] b) => ReadPage(b,r => new AdminVesselCard
        {
            Id=GuidValue(r), OwnerId=GuidValue(r), CrewId=GuidValue(r), Generation=r.ReadUInt32(),
            BubbleId=r.ReadUInt32(), LeaderNetId=r.ReadUInt32(), BoatIndex=r.ReadUInt16(),
            PrefabIndex=r.ReadInt32(), Moorings=r.ReadInt32(), Aboard=r.ReadInt32(), StorageKind=r.ReadByte(),
            Label=GetText(r,96), Hull=GetText(r,96), CrewName=GetText(r,96), SimState=GetText(r,32),
            HasPose=Flag(r), HasConditions=Flag(r), ActiveYardVisit=Flag(r), RealPos=Vec(r), HullDamage=r.ReadSingle(), WaterLevel=r.ReadSingle()
        });

        public static byte[] WritePorts(AdminRosterPage<AdminRosterPort> page) => WritePage(page,(w,c)=>
        { w.Write(c.Id); PutText(w,c.Name,96); w.Write(c.Surveyed); });
        public static AdminRosterPage<AdminRosterPort> ReadPorts(byte[] b) => ReadPage(b,r=>new AdminRosterPort
        { Id=r.ReadInt32(), Name=GetText(r,96), Surveyed=Flag(r) });

        public static byte[] WritePreview(AdminRosterPreview p) => Write(w =>
        {
            PutText(w,p.Impact,512); PutText(w,p.Confirmation,64);
            if (p.Blocked.Length > 32) throw new InvalidDataException("Too many roster blockers.");
            w.Write((byte)p.Blocked.Length);
            foreach (string blocker in p.Blocked) PutText(w,blocker,80);
        });

        public static AdminRosterPreview ReadPreview(byte[] b) => Read(b,r =>
        {
            var p = new AdminRosterPreview { Impact=GetText(r,512), Confirmation=GetText(r,64) };
            int n = r.ReadByte();
            if (n > 32) throw new InvalidDataException("Too many roster blockers.");
            p.Blocked = new string[n];
            for (int i=0;i<n;i++) p.Blocked[i]=GetText(r,80);
            return p;
        });
    }
}
