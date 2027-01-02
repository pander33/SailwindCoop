using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    public enum CrewNoteKind : byte { Strike, Voice, Horn }

    public enum HookAttachmentKind : byte { Item, Anchor, ClearAll }

    public sealed class HookAttachmentMsg : INetMessage
    {
        public HookAttachmentKind Kind;
        public bool Attached;
        public ushort BoatIndex;
        public int HookId, HookPrefab, ItemId, ItemPrefab;
        public MsgType Type => MsgType.HookAttachment;

        // A tool has a global instance ID. BoatIndex identifies only anchors, not a tool's current deck.
        internal bool SameTarget(HookAttachmentMsg other) => Kind == other.Kind &&
            (Kind == HookAttachmentKind.Anchor ? BoatIndex == other.BoatIndex : ItemId == other.ItemId);

        internal bool SameBond(HookAttachmentMsg other) => HookId == other.HookId &&
            HookPrefab == other.HookPrefab && SameTarget(other) &&
            (Kind == HookAttachmentKind.Anchor || ItemPrefab == other.ItemPrefab);

        internal HookAttachmentMsg CopyBond(bool attached) => new HookAttachmentMsg
        {
            Kind = Kind, Attached = attached, BoatIndex = BoatIndex,
            HookId = HookId, HookPrefab = HookPrefab, ItemId = ItemId, ItemPrefab = ItemPrefab,
        };

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind); w.Put(Attached); w.Put(BoatIndex);
            w.Put(HookId); w.Put(HookPrefab); w.Put(ItemId); w.Put(ItemPrefab);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (HookAttachmentKind)r.GetByte(); Attached = r.GetBool(); BoatIndex = r.GetUShort();
            HookId = r.GetInt(); HookPrefab = r.GetInt(); ItemId = r.GetInt(); ItemPrefab = r.GetInt();
        }
    }

    public sealed class SailDamageMsg : INetMessage
    {
        public bool ReplaceAll;
        public bool RepairAck;
        public SailDamageEntry[] Entries = Array.Empty<SailDamageEntry>();
        public MsgType Type => MsgType.SailDamage;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ReplaceAll);
            w.Put(RepairAck);
            w.Put(checked((ushort)Entries.Length));
            foreach (var entry in Entries)
            {
                w.Put(entry.Key);
                w.Put(entry.Mend);
                for (int i = 0; i < SailDamageEntry.ValueCount; i++) w.Put(entry.Values[i]);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            ReplaceAll = r.GetBool();
            RepairAck = r.GetBool();
            int count = r.GetUShort();
            if (count * (sizeof(ushort) + sizeof(byte) + SailDamageEntry.ValueCount * sizeof(float)) > r.AvailableBytes)
                throw new InvalidDataException("Truncated sail damage entries");
            Entries = new SailDamageEntry[count];
            for (int i = 0; i < count; i++)
            {
                var entry = new SailDamageEntry { Key = r.GetString(512), Mend = r.GetBool() };
                for (int j = 0; j < SailDamageEntry.ValueCount; j++) entry.Values[j] = r.GetFloat();
                Entries[i] = entry;
            }
        }
    }

    public sealed class SailDamageEntry
    {
        public const int ValueCount = 6;
        public string Key = "";
        public bool Mend;
        public float[] Values = new float[ValueCount];
    }

    public abstract class PetMessage : INetMessage
    {
        public const int MaxBytes = ushort.MaxValue;
        public byte[] Data = Array.Empty<byte>();
        public abstract MsgType Type { get; }
        public void Serialize(NetDataWriter w) => w.PutBytesWithLength(Data);
        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated pet message length");
            int len = r.GetUShort();
            if (len > MaxBytes || len > r.AvailableBytes)
                throw new InvalidDataException("Truncated pet message");
            Data = len == 0 ? Array.Empty<byte>() : new byte[len];
            if (len > 0) r.GetBytes(Data, len);
        }
    }

    public sealed class PetStateMsg : PetMessage { public override MsgType Type => MsgType.PetState; }
    public sealed class PetRequestMsg : PetMessage { public override MsgType Type => MsgType.PetRequest; }

    public sealed class PostalBoardRequestMsg : INetMessage
    {
        public uint Request;
        public int Port, Page;
        public byte Tab;
        public MsgType Type => MsgType.PostalBoardRequest;
        public void Serialize(NetDataWriter w) { w.Put(Request); w.Put(Port); w.Put(Page); w.Put(Tab); }
        public void Deserialize(NetDataReader r) { Request = r.GetUInt(); Port = r.GetInt(); Page = r.GetInt(); Tab = r.GetByte(); }
    }

    public sealed class PostalBoardMsg : INetMessage
    {
        public PostalBoardRequestMsg Address = new PostalBoardRequestMsg();
        public MissionJournalMsg Offers = new MissionJournalMsg();
        public int Total;
        public MsgType Type => MsgType.PostalBoard;
        public void Serialize(NetDataWriter w) { Address.Serialize(w); w.Put(Total); Offers.Serialize(w); }
        public void Deserialize(NetDataReader r) { Address.Deserialize(r); Total = r.GetInt(); Offers.Deserialize(r); }
    }

    public sealed class CrewNoteMsg : INetMessage
    {
        public CrewNoteKind Kind;
        public int ItemInstanceId, PrefabIndex, Note;
        public bool Playing;
        public uint Actor;
        public MsgType Type => MsgType.CrewNote;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind); w.Put(ItemInstanceId); w.Put(PrefabIndex);
            w.Put(Note); w.Put(Playing); w.Put(Actor);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (CrewNoteKind)r.GetByte(); ItemInstanceId = r.GetInt(); PrefabIndex = r.GetInt();
            Note = r.GetInt(); Playing = r.GetBool(); Actor = r.GetUInt();
        }
    }

    // ModFeatures is declared in Net/ModManifest.cs so headless tools compile without UnityEngine.
    public enum ThrowingHookPullKind : byte { Update, Release }

    public sealed class ThrowingHookPullMsg : INetMessage
    {
        public ThrowingHookPullKind Kind;
        public int InstanceId, PrefabIndex;
        public Vector3 HandReal;
        public float RopeLength;
        public MsgType Type => MsgType.ThrowingHookPull;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            if (Kind == ThrowingHookPullKind.Update) { w.PutVector3(HandReal); w.Put(RopeLength); }
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (ThrowingHookPullKind)r.GetByte();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            if (Kind == ThrowingHookPullKind.Update)
            {
                HandReal = r.GetVector3();
                RopeLength = r.GetFloat();
                if (!IsFinite(HandReal) || !IsFinite(RopeLength) || RopeLength < 0f)
                    throw new InvalidDataException("Invalid throwing hook pull vector or length");
            }
            else if (Kind != ThrowingHookPullKind.Release)
                throw new InvalidDataException("Unknown throwing hook pull kind");
        }

        private static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);
        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    public struct ClimateCellState
    {
        public Vector2 Origin, Velocity;
        public float Radius, Intensity, MoistureDelta;
        public int SpawnDay, LifespanDays;
    }

    public sealed class ClimateStateMsg : INetMessage
    {
        public long Tick;
        public int Day;
        internal const ModFeatures LeaseFeature = ModFeatures.Climate | ModFeatures.ClimateWriterLease;
        // A pre-grant server forwards independent sender uptimes. Its authenticated pushes
        // must not be fenced by the previous writer's tick after an ordinary handover.
        internal bool CanReceiveAfter(long observed,bool negotiated,bool serverPush) =>
            Tick>observed || !negotiated && serverPush;

        internal bool AcceptWriterGrant(ref ulong lease,ref int leaseDay,ref ClimateStateMsg pending,ref long observedRevision)
        {
            if (LeaseOp!=1 || WriterLease==0 || Tick<0 || lease==WriterLease && leaseDay==Day) return false;
            // A reliably ordered calendar grant is an explicit day transition even when
            // both server clock packets arrive between successive Unity updates.
            // The grant's Tick is the accepted server-revision floor, NOT a producer uptime.
            // This also fences a pending day that was retired while the client was not the writer.
            if (pending!=null && (pending.Day!=Day || pending.Tick<Tick)) pending=null;
            // Accepted Climate fields and grants use independent ordered channels. Fence
            // an old-calendar field that arrives AFTER this grant, not only one already pending.
            // Tick is inclusive, so the first valid accepted field is still admitted.
            observedRevision=Math.Max(observedRevision,Tick-1);
            lease=WriterLease; leaseDay=Day; return true;
        }
        private const uint LeaseTag = 0x31574c43; // CLW1; sent only after bilateral bit-56 negotiation.
        internal byte LeaseOp; // 1=server grant, 2=client publication, 0=plain viewer/sidecar or legacy writer.
        internal ulong WriterLease;
        public ClimateCellState[] Cells = Array.Empty<ClimateCellState>();
        public Vector3[] PressureSystems = Array.Empty<Vector3>();
        public MsgType Type => MsgType.ClimateState;

        public void Serialize(NetDataWriter w)
        {
            if (Cells.Length > byte.MaxValue || PressureSystems.Length > byte.MaxValue)
                throw new System.IO.InvalidDataException("Too many Climate pressure systems");
            w.Put(Tick);
            w.Put(Day);
            w.Put((byte)Cells.Length);
            foreach (var cell in Cells)
            {
                w.Put(cell.Origin.x); w.Put(cell.Origin.y);
                w.Put(cell.Velocity.x); w.Put(cell.Velocity.y);
                w.Put(cell.Radius); w.Put(cell.Intensity); w.Put(cell.MoistureDelta);
                w.Put(cell.SpawnDay); w.Put(cell.LifespanDays);
            }
            w.Put((byte)PressureSystems.Length);
            foreach (var system in PressureSystems) w.PutVector3(system);
            if (LeaseOp != 0 || WriterLease != 0)
            {
                if (!ValidLease()) throw new System.IO.InvalidDataException("Invalid Climate writer fence");
                w.Put(LeaseTag); w.Put(LeaseOp); w.Put(WriterLease);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            Tick = r.GetLong();
            Day = r.GetInt();
            int cellCount = r.GetByte();
            if (cellCount * 36 + sizeof(byte) > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated Climate cells");
            Cells = new ClimateCellState[cellCount];
            for (int i = 0; i < cellCount; i++)
            {
                var cell = new ClimateCellState
                {
                    Origin = new Vector2(r.GetFloat(), r.GetFloat()),
                    Velocity = new Vector2(r.GetFloat(), r.GetFloat()),
                    Radius = r.GetFloat(), Intensity = r.GetFloat(), MoistureDelta = r.GetFloat(),
                    SpawnDay = r.GetInt(), LifespanDays = r.GetInt()
                };
                if (!IsFinite(cell.Origin.x) || !IsFinite(cell.Origin.y) ||
                    !IsFinite(cell.Velocity.x) || !IsFinite(cell.Velocity.y) ||
                    !IsFinite(cell.Radius) || !IsFinite(cell.Intensity) || !IsFinite(cell.MoistureDelta))
                    throw new System.IO.InvalidDataException("Invalid Climate cell value");
                Cells[i] = cell;
            }
            int systemCount = r.GetByte();
            if (systemCount * 12 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated Climate pressure systems");
            PressureSystems = new Vector3[systemCount];
            for (int i = 0; i < systemCount; i++)
            {
                var system = r.GetVector3();
                if (!IsFinite(system.x) || !IsFinite(system.y) || !IsFinite(system.z))
                    throw new System.IO.InvalidDataException("Invalid Climate pressure system value");
                PressureSystems[i] = system;
            }
            LeaseOp=0; WriterLease=0;
            if (!r.EndOfData)
            {
                if (r.AvailableBytes != 13 || r.GetUInt()!=LeaseTag) throw new System.IO.InvalidDataException("Unknown Climate writer fence");
                LeaseOp=r.GetByte(); WriterLease=r.GetULong();
                if (!ValidLease()) throw new System.IO.InvalidDataException("Invalid Climate writer fence");
            }
        }

        private bool ValidLease() => WriterLease!=0 && (LeaseOp==2 ||
            LeaseOp==1 && Tick>=0 && Day>=0 && Cells.Length==0 && PressureSystems.Length==0);

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    public enum AlarmClockAction : byte { Setting, Dismiss, Wake }

    public sealed class AlarmClockStateMsg : INetMessage
    {
        public AlarmClockAction Action;
        public int InstanceId, PrefabIndex;
        public int Minute;
        public bool Enabled;
        public double NextDue;
        public uint Cycle;
        public MsgType Type => MsgType.AlarmClockState;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Action);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            if (Action == AlarmClockAction.Setting)
            {
                w.Put(Minute);
                w.Put(Enabled);
                w.Put(NextDue);
            }
            else if (Action == AlarmClockAction.Wake) w.Put(Cycle);
        }

        public void Deserialize(NetDataReader r)
        {
            Action = (AlarmClockAction)r.GetByte();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            if (Action == AlarmClockAction.Setting)
            {
                Minute = r.GetInt();
                Enabled = r.GetBool();
                NextDue = r.GetDouble();
                if (Minute < 0 || Minute >= 1440 || double.IsNaN(NextDue) || double.IsInfinity(NextDue))
                    throw new System.IO.InvalidDataException("Invalid alarm clock setting");
            }
            else if (Action == AlarmClockAction.Wake) Cycle = r.GetUInt();
            else if (Action != AlarmClockAction.Dismiss)
                throw new System.IO.InvalidDataException("Unknown alarm clock action");
        }
    }

    public sealed class TradeSaleMsg : INetMessage
    {
        public Guid World, Sale, Author;
        public int Instance, Prefab;
        public bool WalletTrade;
        public MsgType Type => MsgType.TradeSale;

        public void Serialize(NetDataWriter w)
        {
            w.Put(World.ToByteArray()); w.Put(Sale.ToByteArray()); w.Put(Author.ToByteArray());
            w.Put(Instance); w.Put(Prefab); w.Put(WalletTrade);
        }

        public void Deserialize(NetDataReader r)
        {
            World = ReadId(r); Sale = ReadId(r); Author = ReadId(r);
            Instance = r.GetInt(); Prefab = r.GetInt(); WalletTrade = r.GetBool();
        }

        internal static Guid ReadId(NetDataReader r)
        {
            var bytes = new byte[16];
            r.GetBytes(bytes, bytes.Length);
            return new Guid(bytes);
        }
    }

    public enum CargoTradeReceipt : byte { Committed, AwaitingSave, Rejected }

    public sealed class TradeSaleReceiptMsg : INetMessage
    {
        public Guid World, Sale;
        public CargoTradeReceipt CargoStatus;
        public int[] RestoredCargo = Array.Empty<int>();
        public MsgType Type => MsgType.TradeSaleReceipt;
        public void Serialize(NetDataWriter w)
        {
            w.Put(World.ToByteArray()); w.Put(Sale.ToByteArray()); w.Put((byte)CargoStatus);
            if (RestoredCargo.Length > 512) throw new System.IO.InvalidDataException("too many restored cargo items");
            w.Put((ushort)RestoredCargo.Length);
            foreach (int id in RestoredCargo) w.Put(id);
        }
        public void Deserialize(NetDataReader r)
        {
            World = TradeSaleMsg.ReadId(r); Sale = TradeSaleMsg.ReadId(r);
            CargoStatus = (CargoTradeReceipt)r.GetByte();
            if ((byte)CargoStatus > (byte)CargoTradeReceipt.Rejected)
                throw new System.IO.InvalidDataException("unknown cargo receipt");
            int restored = r.GetUShort();
            if (restored > 512 || restored > r.AvailableBytes / sizeof(int) ||
                (restored != 0 && CargoStatus != CargoTradeReceipt.Rejected))
                throw new System.IO.InvalidDataException("invalid restored cargo");
            RestoredCargo = new int[restored];
            for (int i = 0; i < restored; i++) RestoredCargo[i] = r.GetInt();
        }
    }

    // Mod sharing. After HelloAck the host sends the list of its shared mods and
    // holds the world transfer until the client answers. A client that lacks some
    // of them may download the files (by manifest index, never by path), install
    // them and restart; nothing is installed without the player's consent.

    /// <summary>Host -> client: ordered pages of a single immutable offer. Only the last carries settings.</summary>
    public sealed class ModManifestMsg : INetMessage
    {
        /// <summary>The host lets clients download the listed files.</summary>
        public bool FilesOffered;
        public ModEntry[] Mods = new ModEntry[0];
        /// <summary>The host's values of settings that change the shared simulation (protocol 101).</summary>
        public ModSetting[] Settings = new ModSetting[0];
        public ModFeatures Features;
        public ModRegistrationRecord[] HostModApis = Array.Empty<ModRegistrationRecord>();

        public MsgType Type => MsgType.ModManifest;

        internal ushort First, Total;
        internal int ReceivedBytes;
        internal bool Last => Total == 0 || First + Mods.Length == Total;

        // Preserve the original single-page encoding. The high bit marks a page with
        // absolute catalog indices, which are also used by subsequent file requests.
        internal bool TryGetPages(out List<ModManifestMsg> pages)
        {
            pages = new List<ModManifestMsg>();
            if (Mods.Length > ModLimits.MaxMods) return false;
            int first = 0;
            do
            {
                int end = first, files = 0;
                while (end < Mods.Length && end - first < ModLimits.ModsPerPage)
                {
                    int count = Mods[end].Files.Length;
                    if (count > ModLimits.MaxFilesPerMod) return false;
                    if (files + count > ModLimits.MaxFilesPerMod) break;
                    files += count;
                    end++;
                }
                if (first == 0 && end == Mods.Length)
                {
                    pages.Add(this);
                    return true;
                }
                var page = new ModManifestMsg { FilesOffered = FilesOffered, First = (ushort)first,
                    Total = (ushort)Mods.Length, Mods = new ModEntry[end - first] };
                Array.Copy(Mods, first, page.Mods, 0, page.Mods.Length);
                if (page.Last)
                {
                    page.Settings = Settings;
                    page.Features = Features;
                    page.HostModApis = HostModApis;
                }
                pages.Add(page);
                first = end;
            } while (first < Mods.Length);

            // Refuse the whole offer before sending any prefix that the receiver cannot finish.
            var measure = new NetDataWriter();
            int remaining = ModLimits.MaxManifestBytes;
            foreach (var page in pages)
            {
                measure.Reset();
                page.Serialize(measure);
                remaining -= measure.Length;
                if (remaining < 0) return false;
            }
            return true;
        }

        public void Serialize(NetDataWriter w)
        {
            w.Put(FilesOffered);
            int mods = Mods.Length;
            if (mods > ModLimits.ModsPerPage) throw new InvalidDataException("Split the mod catalog into pages first.");
            w.Put((byte)(mods | (Total == 0 ? 0 : 128)));
            if (Total != 0) { w.Put(First); w.Put(Total); }
            for (int i = 0; i < mods; i++)
            {
                ModEntry mod = Mods[i];
                w.Put(mod.Folder ?? "");
                w.Put(mod.Complete);
                int plugins = Math.Min(mod.Plugins.Length, ModLimits.MaxPluginsPerMod);
                w.Put((byte)plugins);
                for (int p = 0; p < plugins; p++)
                {
                    w.Put(Clip(mod.Plugins[p].Guid));
                    w.Put(Clip(mod.Plugins[p].Name));
                    w.Put(Clip(mod.Plugins[p].Version));
                }
                int files = Math.Min(mod.Files.Length, ModLimits.MaxFilesPerMod);
                w.Put((ushort)files);
                for (int f = 0; f < files; f++)
                {
                    ModListFile file = mod.Files[f];
                    if (file.Hash == null || file.Hash.Length != ModLimits.HashBytes)
                        throw new InvalidDataException("mod list hash must be " + ModLimits.HashBytes + " bytes");
                    w.Put(file.Path ?? "");
                    w.Put(file.Size);
                    w.Put(file.Hash);
                }
            }
            int settings = Math.Min(Settings.Length, ModLimits.MaxSettings);
            w.Put((byte)settings);
            for (int s = 0; s < settings; s++)
            {
                ModSetting setting = Settings[s];
                w.Put(Clip(setting.Guid));
                w.Put(Clip(setting.Section));
                w.Put(Clip(setting.Key));
                w.Put(Clip(setting.Value));
            }
            w.Put((ulong)Features);
            ModRegistrationRecord[] modApis = HostModApis ?? Array.Empty<ModRegistrationRecord>();
            if (modApis.Length > HelloExtMsg.MaxClientModApis)
                throw new InvalidDataException("Host mod API count exceeds limit");
            w.Put((ushort)modApis.Length);
            for (int i = 0; i < modApis.Length; i++)
                (modApis[i] ?? new ModRegistrationRecord()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            int before = r.AvailableBytes;
            FilesOffered = r.GetBool();
            int header = r.GetByte(), mods = header & 127;
            First = Total = 0;
            if ((header & 128) != 0)
            {
                First = r.GetUShort();
                Total = r.GetUShort();
                if (mods == 0 || Total <= mods || First + mods > Total)
                    throw new InvalidDataException("Invalid mod page range.");
            }
            if (mods > ModLimits.ModsPerPage) throw new InvalidDataException("too many mods in page");
            Mods = new ModEntry[mods];
            int remainingFiles = ModLimits.MaxFilesPerMod;
            for (int i = 0; i < mods; i++)
            {
                var mod = new ModEntry { Folder = r.GetString(ModLimits.MaxPathChars), Complete = r.GetBool() };
                int plugins = r.GetByte();
                if (plugins > ModLimits.MaxPluginsPerMod) throw new InvalidDataException("too many plugins");
                mod.Plugins = new ModPlugin[plugins];
                for (int p = 0; p < plugins; p++)
                    mod.Plugins[p] = new ModPlugin
                    {
                        Guid = r.GetString(ModLimits.MaxTextChars),
                        Name = r.GetString(ModLimits.MaxTextChars),
                        Version = r.GetString(ModLimits.MaxTextChars),
                    };
                int files = r.GetUShort();
                // A file takes at least its hash on the wire: refuse a count the packet cannot hold
                // before sizing the array from it.
                if (files > remainingFiles || files * ModLimits.HashBytes > r.AvailableBytes)
                    throw new InvalidDataException("too many files in a listed mod");
                remainingFiles -= files;
                mod.Files = new ModListFile[files];
                for (int f = 0; f < files; f++)
                {
                    var file = new ModListFile { Path = r.GetString(ModLimits.MaxPathChars), Size = r.GetInt() };
                    if (r.AvailableBytes < ModLimits.HashBytes) throw new InvalidDataException("truncated mod list hash");
                    file.Hash = new byte[ModLimits.HashBytes];
                    r.GetBytes(file.Hash, ModLimits.HashBytes);
                    mod.Files[f] = file;
                }
                Mods[i] = mod;
            }
            int settings = r.GetByte();
            // Four strings of at least their length prefix each.
            if (settings > ModLimits.MaxSettings || settings * 4 * sizeof(ushort) > r.AvailableBytes)
                throw new InvalidDataException("too many mod settings");
            Settings = new ModSetting[settings];
            for (int s = 0; s < settings; s++)
                Settings[s] = new ModSetting
                {
                    Guid = r.GetString(ModLimits.MaxTextChars),
                    Section = r.GetString(ModLimits.MaxTextChars),
                    Key = r.GetString(ModLimits.MaxTextChars),
                    Value = r.GetString(ModLimits.MaxTextChars),
                };
            Features = (ModFeatures)r.GetULong();
            int modApiCount = BubbleWire.ReadCheckedCount(r, HelloExtMsg.MaxClientModApis, 25);
            HostModApis = modApiCount == 0 ? Array.Empty<ModRegistrationRecord>() : new ModRegistrationRecord[modApiCount];
            for (int i = 0; i < modApiCount; i++)
                HostModApis[i] = ModRegistrationRecord.Read(r);
            ReceivedBytes = before - r.AvailableBytes;
            if (!Last && (settings != 0 || Features != ModFeatures.None || modApiCount != 0))
                throw new InvalidDataException("Unexpected metadata before last mod page.");
            if (Total == 0) ModPlayableAssets.ApplyOwnerWitnesses(Mods, Settings);
        }

        private static string Clip(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= ModLimits.MaxTextChars ? text : text.Substring(0, ModLimits.MaxTextChars);
        }
    }

    internal sealed class ModManifestReceiver
    {
        private readonly List<ModEntry> _entries = new List<ModEntry>();
        private ushort _total;
        private bool _filesOffered;
        private int _bytes;

        // ReliableOrdered guarantees delivery order. Never compare a prefix or mix offers across joins.
        internal bool Accept(ModManifestMsg page, out ModManifestMsg complete)
        {
            complete = null;
            if (page.First != _entries.Count || page.ReceivedBytes > ModLimits.MaxManifestBytes - _bytes ||
                (_entries.Count != 0 && (page.Total != _total || page.FilesOffered != _filesOffered))) return false;
            if (page.Total == 0) { complete = page; return true; }
            _total = page.Total;
            _filesOffered = page.FilesOffered;
            _bytes += page.ReceivedBytes;
            _entries.AddRange(page.Mods);
            if (!page.Last) return true;
            complete = new ModManifestMsg { Mods = _entries.ToArray(), FilesOffered = page.FilesOffered,
                Settings = page.Settings, Features = page.Features, HostModApis = page.HostModApis };
            ModPlayableAssets.ApplyOwnerWitnesses(complete.Mods, complete.Settings);
            return true;
        }
    }

    public enum ModSyncDecision : byte
    {
        /// <summary>Go on with the join: send the world.</summary>
        Proceed = 0,
        /// <summary>The client is leaving (cancelled, or installed mods and must restart).</summary>
        Abort = 1,
    }

    /// <summary>Client -> host: the answer to <see cref="ModManifestMsg"/>. The counts are for the
    /// host's log and notice only; the host does not act on them.</summary>
    public sealed class ModSyncResultMsg : INetMessage
    {
        public ModSyncDecision Decision;
        public ushort Missing;
        public ushort Different;
        public ModFeatures Features;
        public ModRegistrationRecord[] ClientModApis = Array.Empty<ModRegistrationRecord>();

        // Ordinarily 108 repeats 105's API inventory for information. Only when 107 expressly asks
        // for v1 rule proofs, this array instead carries at most two reserved records. They are never
        // registrations or pins: the authenticated hello remains the sole source of real mod APIs.
        internal const string RuleProofPrefix = "com.sailwind.coop.ruleproof.v1.";
        internal static ModRegistrationRecord[] BuildRuleProof(ModSetting[] offer, Func<string, string> digest, out string problem)
        {
            problem = null;
            var result = new System.Collections.Generic.List<ModRegistrationRecord>(2);
            foreach (string guid in DedicatedManifestMeta.RuleProfileGuids)
            {
                var wanted = Array.Find(offer ?? Array.Empty<ModSetting>(), r => r != null &&
                    r.Guid == DedicatedManifestMeta.MetaGuid && r.Section == DedicatedManifestMeta.Section &&
                    r.Key == DedicatedManifestMeta.RuleProfileKey + guid);
                if (wanted == null) continue;
                string own = digest(guid);
                string name = guid == DedicatedManifestMeta.EncounterGuid ? "RandomEncounters" : "HooksHangMore";
                if (wanted.Value == DedicatedManifestMeta.InvalidRuleProfile)
                    problem = "The host could not read its complete " + name + " settings. Check the host config and restart.";
                else if (!DedicatedManifestMeta.IsRuleDigest(own))
                    problem = "Could not read all local " + name + " settings. Check the installed mod version and restart.";
                else if (wanted.Value != DedicatedManifestMeta.FirstRuleProfile && wanted.Value != own)
                    problem = name + " settings must match the server profile. Match the config and restart.";
                result.Add(new ModRegistrationRecord { ModGuid = RuleProofPrefix + guid, ModVersion = "1", DisplayName = own ?? "" });
            }
            return result.Count == 0 ? null : result.ToArray();
        }

        public MsgType Type => MsgType.ModSyncResult;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Decision);
            w.Put(Missing);
            w.Put(Different);
            w.Put((ulong)Features);
            ModRegistrationRecord[] modApis = ClientModApis ?? Array.Empty<ModRegistrationRecord>();
            if (modApis.Length > HelloExtMsg.MaxClientModApis)
                throw new InvalidDataException("Client mod API count exceeds limit");
            w.Put((ushort)modApis.Length);
            for (int i = 0; i < modApis.Length; i++)
                (modApis[i] ?? new ModRegistrationRecord()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            Decision = (ModSyncDecision)r.GetByte();
            Missing = r.GetUShort();
            Different = r.GetUShort();
            Features = (ModFeatures)r.GetULong();
            int modApiCount = BubbleWire.ReadCheckedCount(r, HelloExtMsg.MaxClientModApis, 25);
            ClientModApis = modApiCount == 0 ? Array.Empty<ModRegistrationRecord>() : new ModRegistrationRecord[modApiCount];
            for (int i = 0; i < modApiCount; i++)
                ClientModApis[i] = ModRegistrationRecord.Read(r);
        }
    }

#if !THUNDERSTORE
    /// <summary>Client -> host: send me file <see cref="File"/> of mod <see cref="Mod"/>, both
    /// indices into the manifest the host sent, tagged with <see cref="TransferId"/>.</summary>
    public sealed class ModFileRequestMsg : INetMessage
    {
        public ushort Mod;
        public ushort File;
        public ushort TransferId;

        public MsgType Type => MsgType.ModFileRequest;

        public void Serialize(NetDataWriter w) { w.Put(Mod); w.Put(File); w.Put(TransferId); }
        public void Deserialize(NetDataReader r) { Mod = r.GetUShort(); File = r.GetUShort(); TransferId = r.GetUShort(); }
    }

    /// <summary>Host -> client: one chunk of a requested mod file (may arrive out of order across lanes).</summary>
    public sealed class ModFileChunkMsg : INetMessage
    {
        public ushort Mod;
        public ushort File;
        public ushort TransferId;
        public ModFileEncoding Encoding;
        public int Index;
        public byte[] Data = Array.Empty<byte>();

        public MsgType Type => MsgType.ModFileChunk;

        public void Serialize(NetDataWriter w)
        {
            if (Data.Length > ModLimits.ChunkSize) throw new InvalidDataException("mod chunk too large");
            if (Index < 0 || Index >= ModLimits.MaxChunksPerFile) throw new InvalidDataException("mod chunk index out of range");
            if (Encoding > ModFileEncoding.FramedDeflate) throw new InvalidDataException("unknown mod file encoding");
            w.Put(Mod); w.Put(File); w.Put(TransferId); w.Put((byte)Encoding); w.Put(Index);
            w.Put((ushort)Data.Length); w.Put(Data);
        }

        public void Deserialize(NetDataReader r)
        {
            Mod = r.GetUShort(); File = r.GetUShort(); TransferId = r.GetUShort();
            byte enc = r.GetByte();
            if (enc > (byte)ModFileEncoding.FramedDeflate) throw new InvalidDataException("unknown mod file encoding");
            Encoding = (ModFileEncoding)enc;
            Index = r.GetInt();
            if (Index < 0 || Index >= ModLimits.MaxChunksPerFile) throw new InvalidDataException("mod chunk index out of range");
            int size = r.GetUShort();
            if (size > ModLimits.ChunkSize || size > r.AvailableBytes) throw new InvalidDataException("truncated mod chunk");
            Data = new byte[size]; r.GetBytes(Data, size);
        }
    }

    /// <summary>Host -> client: the requested file has finished streaming (<see cref="Ok"/>) with
    /// <see cref="TotalChunks"/> chunks and <see cref="Encoding"/>, or could not be sent.</summary>
    public sealed class ModFileEndMsg : INetMessage
    {
        public ushort Mod;
        public ushort File;
        public ushort TransferId;
        public bool Ok;
        public ModFileEncoding Encoding;
        public int TotalChunks;

        public MsgType Type => MsgType.ModFileEnd;

        public void Serialize(NetDataWriter w)
        {
            if (Encoding > ModFileEncoding.FramedDeflate) throw new InvalidDataException("unknown mod file encoding");
            if (TotalChunks < 0 || TotalChunks > ModLimits.MaxChunksPerFile) throw new InvalidDataException("mod chunk count out of range");
            if (!Ok && (Encoding != ModFileEncoding.Raw || TotalChunks != 0))
                throw new InvalidDataException("refused mod file end must carry zero chunks");
            w.Put(Mod); w.Put(File); w.Put(TransferId); w.Put(Ok); w.Put((byte)Encoding); w.Put(TotalChunks);
        }

        public void Deserialize(NetDataReader r)
        {
            Mod = r.GetUShort(); File = r.GetUShort(); TransferId = r.GetUShort(); Ok = r.GetBool();
            byte enc = r.GetByte();
            if (enc > (byte)ModFileEncoding.FramedDeflate) throw new InvalidDataException("unknown mod file encoding");
            Encoding = (ModFileEncoding)enc;
            TotalChunks = r.GetInt();
            if (TotalChunks < 0 || TotalChunks > ModLimits.MaxChunksPerFile) throw new InvalidDataException("mod chunk count out of range");
            if (!Ok && (Encoding != ModFileEncoding.Raw || TotalChunks != 0))
                throw new InvalidDataException("refused mod file end must carry zero chunks");
        }
    }
#endif

    /// <summary>BetterStoves SoupMug payload for a mug (<see cref="ShipItemBottle"/>, amount == 16).</summary>
    public sealed class BetterPortsDockMsg : INetMessage
    {
        public bool Closed;
        public MsgType Type => MsgType.BetterPortsDock;
        public void Serialize(NetDataWriter writer) => writer.Put(Closed);
        public void Deserialize(NetDataReader reader) => Closed = reader.GetBool();
    }

    internal sealed class OvenDoorRequestMsg : INetMessage
    {
        internal int Stove;
        internal bool Open;
        public MsgType Type => MsgType.OvenDoorRequest;
        public void Serialize(NetDataWriter writer) { writer.Put(Stove); writer.Put(Open); }
        public void Deserialize(NetDataReader reader) { Stove = reader.GetInt(); Open = reader.GetBool(); }
    }

    internal enum VittlesAction : byte
    {
        Soup, Bottle, Feed, Egg, Grind, Nail, Crate, Baked, Cut, Tip, EmptyCold, OpenJar, DiscardDough,
        TakeDryBall, TakeSoakedMeat, DiscardBrine
    }

    internal sealed class VittlesActionMsg : INetMessage
    {
        internal VittlesAction Action;
        internal uint Request;
        internal int Target, Ingredient;
        internal Vector3 Mill;
        public MsgType Type => MsgType.VittlesAction;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((byte)Action);
            writer.Put(Request);
            writer.Put(Target);
            writer.Put(Ingredient);
            if (Action == VittlesAction.Grind) writer.PutVector3(Mill);
        }

        public void Deserialize(NetDataReader reader)
        {
            Action = (VittlesAction)reader.GetByte();
            if (Action > VittlesAction.DiscardBrine) throw new InvalidDataException("Unknown Vittles action.");
            Request = reader.GetUInt();
            Target = reader.GetInt();
            Ingredient = reader.GetInt();
            if (Action == VittlesAction.Grind) Mill = reader.GetVector3();
        }
    }

    public sealed class VittlesPourRequestMsg : INetMessage
    {
        public uint RequestId;
        public int PotId, MugId;
        public bool Ladle;
        public MsgType Type => MsgType.VittlesPourRequest;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(RequestId);
            writer.Put(PotId);
            writer.Put(MugId);
            writer.Put(Ladle);
        }

        public void Deserialize(NetDataReader reader)
        {
            RequestId = reader.GetUInt();
            PotId = reader.GetInt();
            MugId = reader.GetInt();
            Ladle = reader.GetBool();
        }
    }

    public sealed class SoupMugStateMsg : INetMessage
    {
        public int InstanceId;
        public float FoodPerUnit;
        public float VitPerUnit;
        public float ProtPerUnit;
        public float Heat;
        public float Spoil;

        public MsgType Type => MsgType.SoupMugState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId);
            w.Put(FoodPerUnit);
            w.Put(VitPerUnit);
            w.Put(ProtPerUnit);
            w.Put(Heat);
            w.Put(Spoil);
        }

        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt();
            FoodPerUnit = r.GetFloat();
            VitPerUnit = r.GetFloat();
            ProtPerUnit = r.GetFloat();
            Heat = r.GetFloat();
            Spoil = r.GetFloat();
        }
    }

    /// <summary>BoatColors live hull/roof/trim color change.</summary>
    public sealed class BoatColorStateMsg : INetMessage
    {
        public string Key = "";
        public float R, G, B, A = 1f;

        public MsgType Type => MsgType.BoatColorState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Key ?? "");
            w.Put(R); w.Put(G); w.Put(B); w.Put(A);
        }

        public void Deserialize(NetDataReader r)
        {
            Key = r.GetString(128);
            R = r.GetFloat(); G = r.GetFloat(); B = r.GetFloat(); A = r.GetFloat();
        }
    }

    /// <summary>TentandPlank live tarp snapshot: tarp records only (no cargo/save stamp), encoded by TentandPlank's own StateCodec.</summary>
    public sealed class TarpStateMsg : INetMessage
    {
        /// <summary>UTF-8 byte cap; LiteNetLib strings must stay below 65535 bytes. Senders skip larger
        /// snapshots (a cut JSON document would be unreadable), and Serialize never truncates.</summary>
        public const int MaxPayloadBytes = 60000;
        public string Payload = "";

        public MsgType Type => MsgType.TarpState;

        public static bool Fits(string payload) =>
            payload == null || System.Text.Encoding.UTF8.GetByteCount(payload) <= MaxPayloadBytes;

        public void Serialize(NetDataWriter w)
        {
            string s = Payload ?? "";
            w.Put(Fits(s) ? s : "");
        }

        public void Deserialize(NetDataReader r)
        {
            Payload = r.GetString(MaxPayloadBytes);
        }
    }

    public enum KeepsakeKind : byte
    {
        RackAttach = 0,
        RackDetach = 1,
        IncenseToggle = 2,
        MjolnirStorm = 3,
        TreasureTaken = 4,
        FirefliesReleased = 5, // server-generated observer-only visual
    }

    /// <summary>Sailor's Keepsakes (AdornosMod) racks/stands, incense smoke toggle, and Mjolnir storm relay.</summary>
    // Fixed 23-byte KeepsakeState body; the observer-only wire kind was introduced with this format.
    // Its low 24 colour bits are independent of the two unsigned boat-index bytes. The world
    // sentinel keeps the jar id; an anchored event instead carries the full nonzero hull generation.
    internal static class KeepsakeFireflyVisualWire
    {
        internal const ushort World = ushort.MaxValue;
        internal const int ColourMask = 0x00ffffff;

        internal static KeepsakeStateMsg Create(int jarId, int packed, ushort boat, uint generation,
            float x, float y, float z)
        {
            if (boat == 0 || generation == 0) boat = World;
            return new KeepsakeStateMsg { Kind = KeepsakeKind.FirefliesReleased, Flag = true,
                HolderInstanceId = boat == World ? jarId : unchecked((int)generation),
                ItemInstanceId = (packed & ColourMask) | unchecked(((int)(boat & 0xff)) << 24),
                Slot = unchecked((sbyte)(boat >> 8)), X = x, Y = y, Z = z };
        }

        internal static bool TryRead(KeepsakeStateMsg msg, out int packed, out ushort boat, out uint generation)
        {
            packed = 0; boat = World; generation = 0;
            if (msg == null || msg.Kind != KeepsakeKind.FirefliesReleased || !msg.Flag) return false;
            packed = msg.ItemInstanceId & ColourMask;
            boat = (ushort)(((uint)(byte)msg.Slot << 8) | ((uint)msg.ItemInstanceId >> 24));
            if (boat == 0 || packed == 0) return false;
            if (boat == World) return msg.HolderInstanceId > 0;
            generation = unchecked((uint)msg.HolderInstanceId);
            return generation != 0;
        }
    }

    public sealed class KeepsakeStateMsg : INetMessage
    {
        public KeepsakeKind Kind;
        public int HolderInstanceId;
        public int ItemInstanceId;
        public sbyte Slot;
        public bool Flag;
        /// <summary>MjolnirStorm: the summoner's real-space camera position. TreasureTaken: the treasure's
        /// real-space position (ItemInstanceId carries its prefab index). FirefliesReleased: authenticated real-space origin; see KeepsakeFireflyVisualWire for the optional exact hull anchor.</summary>
        public float X, Y, Z;

        public MsgType Type => MsgType.KeepsakeState;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(HolderInstanceId);
            w.Put(ItemInstanceId);
            w.Put(Slot);
            w.Put(Flag);
            w.Put(X);
            w.Put(Y);
            w.Put(Z);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (KeepsakeKind)r.GetByte();
            HolderInstanceId = r.GetInt();
            ItemInstanceId = r.GetInt();
            Slot = r.GetSByte();
            Flag = r.GetBool();
            X = r.GetFloat();
            Y = r.GetFloat();
            Z = r.GetFloat();
        }
    }

    /// <summary>PlayerHome owned home/tavern ids (baseline or live claim delta).</summary>
    public sealed class PlayerHomeStateMsg : INetMessage
    {
        public const int MaxIds = 256;
        public bool ReplaceAll;
        public string[] OwnedIds = Array.Empty<string>();

        public MsgType Type => MsgType.PlayerHomeState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ReplaceAll);
            int count = OwnedIds != null ? Math.Min(OwnedIds.Length, MaxIds) : 0;
            w.Put((ushort)count);
            for (int i = 0; i < count; i++) w.Put(OwnedIds[i] ?? "");
        }

        public void Deserialize(NetDataReader r)
        {
            ReplaceAll = r.GetBool();
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated player home id count");
            int count = r.GetUShort();
            if (count > MaxIds || count * sizeof(ushort) > r.AvailableBytes)
                throw new InvalidDataException("Invalid player home id count");
            OwnedIds = count == 0 ? Array.Empty<string>() : new string[count];
            for (int i = 0; i < count; i++) OwnedIds[i] = r.GetString(128);
        }
    }

    public sealed class FishingBoatEntry
    {
        public ushort SceneIndex;
        public byte SlotIndex;
        public UnityEngine.Vector3 RealPos;
        public UnityEngine.Quaternion Rot = UnityEngine.Quaternion.identity;
        public UnityEngine.Vector3 RealVel;
        public byte Flags;
    }

    /// <summary>BetterNPCBoats host -> client batched fishing boat poses and visual state flags.</summary>
    public sealed class FishingBoatStateMsg : INetMessage
    {
        public const int MaxBoats = 64;
        private const int EntryBytes = sizeof(ushort) + sizeof(byte) + 10 * sizeof(float) + sizeof(byte);
        public long Tick;
        public FishingBoatEntry[] Boats = Array.Empty<FishingBoatEntry>();

        public MsgType Type => MsgType.FishingBoatState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Tick);
            int count = Boats != null ? Math.Min(Boats.Length, MaxBoats) : 0;
            w.Put((byte)count);
            for (int i = 0; i < count; i++)
            {
                var b = Boats[i] ?? new FishingBoatEntry();
                w.Put(b.SceneIndex);
                w.Put(b.SlotIndex);
                w.Put(b.RealPos.x); w.Put(b.RealPos.y); w.Put(b.RealPos.z);
                w.Put(b.Rot.x); w.Put(b.Rot.y); w.Put(b.Rot.z); w.Put(b.Rot.w);
                w.Put(b.RealVel.x); w.Put(b.RealVel.y); w.Put(b.RealVel.z);
                w.Put(b.Flags);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            Tick = r.GetLong();
            if (r.AvailableBytes < sizeof(byte))
                throw new InvalidDataException("Truncated fishing boat count");
            int count = r.GetByte();
            if (count > MaxBoats || count * EntryBytes > r.AvailableBytes)
                throw new InvalidDataException("Invalid fishing boat count");
            Boats = count == 0 ? Array.Empty<FishingBoatEntry>() : new FishingBoatEntry[count];
            for (int i = 0; i < count; i++)
            {
                Boats[i] = new FishingBoatEntry
                {
                    SceneIndex = r.GetUShort(),
                    SlotIndex = r.GetByte(),
                    RealPos = new UnityEngine.Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Rot = new UnityEngine.Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    RealVel = new UnityEngine.Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Flags = r.GetByte(),
                };
            }
        }
    }

    public enum EncounterSyncKind : byte
    {
        ClearAll = 0,
        DenseFog = 1,
        FishingBonanza = 2,
        IntenseStorm = 3,
        WreckageSpawn = 4,
        WhaleSpawn = 5,
        WhaleRetired = 6, // optional addressed retirement; older readers ignore this kind
    }

    /// <summary>RandomEncounters host -> client synchronized encounter effects, wreckage and whales.</summary>
    // Identical FIFO/identity for the server baseline and the producer's and follower's visuals.
    // These are transient non-saveable bundle meshes, never ShipItem/ItemSync cargo records.
    internal sealed class EncounterWreckageSet<T>
    {
        internal const int Limit = 32;
        private struct Entry { internal EncounterStateMsg Spawn; internal T Visual; }
        private readonly System.Collections.Generic.List<Entry> _entries = new System.Collections.Generic.List<Entry>();
        internal int Count => _entries.Count;
        internal EncounterStateMsg SpawnAt(int i) => _entries[i].Spawn;
        internal bool Contains(EncounterStateMsg spawn)
        {
            for (int i = 0; i < _entries.Count; ++i)
                if (_entries[i].Spawn.SameWreckage(spawn)) return true;
            return false;
        }
        internal bool Add(EncounterStateMsg spawn, T value, Action<T> retire)
        {
            if (Contains(spawn)) return false;
            if (_entries.Count >= Limit)
            {
                T oldest = _entries[0].Visual;
                _entries.RemoveAt(0);
                retire?.Invoke(oldest);
            }
            _entries.Add(new Entry { Spawn = spawn, Visual = value });
            return true;
        }
        internal void Clear(Action<T> retire)
        {
            if (retire != null)
                for (int i = 0; i < _entries.Count; ++i) retire(_entries[i].Visual);
            _entries.Clear();
        }
    }

    // While the vendor pool waits for scene/audio, keep the current state per slot. The
    // entrance sound is an edge (255), not state, and must never play after a delayed replay.
    internal sealed class EncounterWhaleInbox
    {
        private readonly System.Collections.Generic.Dictionary<byte, EncounterStateMsg> _slots =
            new System.Collections.Generic.Dictionary<byte, EncounterStateMsg>();
        private readonly System.Collections.Generic.List<byte> _applied = new System.Collections.Generic.List<byte>();

        internal void Receive(EncounterStateMsg message, Func<EncounterStateMsg, bool> apply)
        {
            if (message.Index == 255) { apply(message); return; }
            if (apply(message)) _slots.Remove(message.Index);
            else _slots[message.Index] = message;
        }

        internal void Retry(Func<EncounterStateMsg, bool> apply)
        {
            if (_slots.Count == 0) return;
            _applied.Clear();
            foreach (var pair in _slots)
                if (apply(pair.Value)) _applied.Add(pair.Key);
            foreach (byte slot in _applied) _slots.Remove(slot);
            _applied.Clear();
        }

        internal void Retire(byte slot) => _slots.Remove(slot);
        internal void Clear() { _slots.Clear(); _applied.Clear(); }
    }
    public sealed class EncounterStateMsg : INetMessage
    {
        public EncounterSyncKind Kind;
        public bool Flag;
        public bool Flag2;
        public byte Index;
        public int IntArg;
        public float FloatArg;
        public float X, Y, Z;
        public float Rx, Ry, Rz, Rw = 1f;

        public MsgType Type => MsgType.EncounterState;

        internal bool SameWreckage(EncounterStateMsg other) => Kind == EncounterSyncKind.WreckageSpawn &&
            other.Kind == Kind && Flag == other.Flag && X == other.X && Y == other.Y && Z == other.Z &&
            Rx == other.Rx && Ry == other.Ry && Rz == other.Rz && Rw == other.Rw;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(Flag);
            w.Put(Flag2);
            w.Put(Index);
            w.Put(IntArg);
            w.Put(FloatArg);
            w.Put(X); w.Put(Y); w.Put(Z);
            w.Put(Rx); w.Put(Ry); w.Put(Rz); w.Put(Rw);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (EncounterSyncKind)r.GetByte();
            Flag = r.GetBool();
            Flag2 = r.GetBool();
            Index = r.GetByte();
            IntArg = r.GetInt();
            FloatArg = r.GetFloat();
            X = r.GetFloat(); Y = r.GetFloat(); Z = r.GetFloat();
            Rx = r.GetFloat(); Ry = r.GetFloat(); Rz = r.GetFloat(); Rw = r.GetFloat();
        }
    }

    public enum LeopardEventKind : byte
    {
        Bell = 0,
        GunportToggle = 1,
        GunportState = 2,
        CarriageReq = 3,
        CarriageMove = 4,
        CannonFireReq = 5,
        CannonFireAllReq = 6,
        CannonFired = 7,
        CutterLaunchReq = 8,
        CutterHoistReq = 9,
        CutterState = 10,
        OarInput = 11,
        OarState = 12,
        Snapshot = 13,
    }

    /// <summary>HMS Leopard interactive controls, cutter launch/hoist/rowing, and late-join snapshot.</summary>
    public sealed class LeopardStateMsg : INetMessage
    {
        public LeopardEventKind Kind;
        public byte Index;
        public bool Flag;
        public byte Extra;
        // Snapshot: native ship readiness mask. CutterState: index 0 reliable phase tick (0 for
        // legacy clients), index 1 transient pose tick. Producer ticks are validated on ingress;
        // live server output carries its own per-vessel monotonic tick. Wire width is unchanged.
        public ulong ReadyMask;
        public float X, Y, Z;
        public float Rx, Ry, Rz, Rw = 1f;
        /// <summary>Target hull sceneIndex (0 or 207 = canonical HMS Leopard, >= 10000 = cloned copy).
        /// Optional trailing field: omitted for canonical #207 so protocol 156 wire format stays unchanged.</summary>
        public ushort BoatIndex;

        public MsgType Type => MsgType.LeopardState;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(Index);
            w.Put(Flag);
            w.Put(Extra);
            w.Put(ReadyMask);
            w.Put(X); w.Put(Y); w.Put(Z);
            w.Put(Rx); w.Put(Ry); w.Put(Rz); w.Put(Rw);
            if (BoatIndex != 0 && BoatIndex != 207) w.Put(BoatIndex);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (LeopardEventKind)r.GetByte();
            Index = r.GetByte();
            Flag = r.GetBool();
            Extra = r.GetByte();
            ReadyMask = r.GetULong();
            X = r.GetFloat(); Y = r.GetFloat(); Z = r.GetFloat();
            Rx = r.GetFloat(); Ry = r.GetFloat(); Rz = r.GetFloat(); Rw = r.GetFloat();
            BoatIndex = r.AvailableBytes >= 2 ? r.GetUShort() : (ushort)0;
        }
    }
}
