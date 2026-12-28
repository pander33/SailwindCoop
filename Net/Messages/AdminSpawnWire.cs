using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal enum AdminSpawnKind : byte { Item, Vessel, Unsupported }
    internal enum AdminSpawnOwner : byte { Personal, Crew, Public }

    // Descriptions are informational. Only the server's own qualified row
    // provides the prefab, default state and factory. No raw prefab/amount input.
    internal sealed class AdminSpawnCatalogEntry
    {
        internal string Key, Label, Category, Provider, Version, Proof, BlockedReason;
        internal int NativeId;
        internal AdminSpawnKind Kind;
        internal float Health, Amount;
        // Larger horizontal side in metres. Known to the server only, not sent.
        internal float Footprint = 0.5f;
        internal int MaxCount => Footprint <= 1f ? 10 : Footprint <= 2.5f ? 4 : 1;
        internal bool CanSpawn => string.IsNullOrEmpty(BlockedReason) && Kind != AdminSpawnKind.Unsupported;
    }

    internal sealed class AdminSpawnInput
    {
        internal string Key = "";
        internal byte Count = 1;
        internal AdminSpawnOwner Owner = AdminSpawnOwner.Personal;
    }

    internal sealed class AdminSpawnPreview
    {
        internal string Key;
        internal Guid VesselId;
        internal uint Generation;
        internal Vector3[] Positions;
        internal AdminSpawnOwner Owner;
    }

    // One submitted operation can be unresolved across menu closes and reconnects.
    // Unknown/timeout is not permission to allocate a fresh operation ID.
    internal sealed class AdminSpawnReceiptGuard
    {
        internal Guid Operation { get; private set; }
        internal Guid Run { get; private set; }
        internal bool Unresolved { get; private set; }

        internal bool Submit(Guid operation,Guid run)
        {
            if(Unresolved||operation==Guid.Empty||run==Guid.Empty)return false;
            Operation=operation;Run=run;Unresolved=true;return true;
        }

        internal void Observe(AdminWorkbenchPhase phase,AdminWorkbenchReply reply)
        {
            if(reply==null||reply.OperationId!=Operation||
                phase!=AdminWorkbenchPhase.Apply&&phase!=AdminWorkbenchPhase.Status||
                phase==AdminWorkbenchPhase.Apply&&reply.RunId!=Run)return;
            if(reply.Code==AdminWorkbenchCode.Applied&&AdminSpawnWire.TryReadIds(reply.Payload,out _))
                Unresolved=false;
            else if(phase==AdminWorkbenchPhase.Apply&&(reply.Code==AdminWorkbenchCode.Conflict||
                reply.Code==AdminWorkbenchCode.Invalid||reply.Code==AdminWorkbenchCode.Expired||reply.Code==AdminWorkbenchCode.Denied))
                Unresolved=false;
        }

        // Explicit acknowledgement after inspecting the world. The old ID is
        // still accessible, but the client may start a deliberate new operation.
        internal void DismissReviewed()=>Unresolved=false;
    }

    internal static class AdminSpawnWire
    {
        internal const string List = "catalog.list", Spawn = "catalog.spawn";
        internal const int PageSize = 12, MaxBatch = 10;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private static byte[] Encode(Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Utf8, true)) { w.Write((byte)1); write(w); }
            if (ms.Length > AdminWorkbenchWire.MaxPayloadBytes) throw new InvalidDataException("Spawn payload too large.");
            return ms.ToArray();
        }
        private static bool Decode(byte[] payload, Func<BinaryReader, bool> read)
        {
            if (payload == null || payload.Length == 0 || payload.Length > AdminWorkbenchWire.MaxPayloadBytes) return false;
            try
            {
                using var r = new BinaryReader(new MemoryStream(payload, false), Utf8);
                return r.ReadByte() == 1 && read(r) && r.BaseStream.Position == payload.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException || ex is OverflowException)
            { return false; }
        }
        private static void Text(BinaryWriter w, string text, int max)
        {
            byte[] data = Utf8.GetBytes(text ?? "");
            if (data.Length > max) throw new InvalidDataException("Spawn text too long.");
            w.Write((ushort)data.Length); w.Write(data);
        }
        private static string Text(BinaryReader r, int max)
        {
            int n = r.ReadUInt16();
            if (n > max) throw new InvalidDataException("Spawn text too long.");
            byte[] bytes = r.ReadBytes(n);
            if (bytes.Length != n) throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }
        internal static byte[] EncodeList(string search, int page, bool onlySpawnable)
            => Encode(w => { Text(w, search, 120); w.Write(page); w.Write((byte)(onlySpawnable ? 1 : 0)); });
        internal static bool TryReadList(byte[] raw, out string search, out int page, out bool onlySpawnable)
        {
            string s = null; int p = 0; byte only = 0;
            bool ok = Decode(raw, r => { s = Text(r, 120); p = r.ReadInt32(); only = r.ReadByte(); return p >= 0 && p <= 65535 && only <= 1; });
            search = ok ? s : ""; page = p; onlySpawnable = only == 1; return ok;
        }
        internal static byte[] EncodeListReply(int total, AdminSpawnCatalogEntry[] rows)
            => Encode(w =>
            {
                if (rows.Length > PageSize || total < rows.Length) throw new InvalidDataException("Invalid catalog page.");
                w.Write(total); w.Write((byte)rows.Length);
                foreach(var e in rows)
                {
                    Text(w,e.Key,160); Text(w,e.Label,220); Text(w,e.Category,120); Text(w,e.Provider,180);
                    Text(w,e.Version,100); Text(w,e.Proof,160); Text(w,e.BlockedReason,300);
                    w.Write(e.NativeId); w.Write((byte)e.Kind);
                }
            });
        internal static bool TryReadListReply(byte[] raw, out int total, out AdminSpawnCatalogEntry[] rows)
        {
            int t = 0; AdminSpawnCatalogEntry[] result = null;
            bool ok = Decode(raw,r => {
                t = r.ReadInt32(); int n = r.ReadByte();
                if (n > PageSize || t < n) return false;
                result = new AdminSpawnCatalogEntry[n];
                for(int i=0;i<n;i++)
                {
                    var e = new AdminSpawnCatalogEntry {
                        Key=Text(r,160), Label=Text(r,220), Category=Text(r,120), Provider=Text(r,180),
                        Version=Text(r,100), Proof=Text(r,160), BlockedReason=Text(r,300),
                        NativeId=r.ReadInt32(), Kind=(AdminSpawnKind)r.ReadByte()
                    };
                    if (e.Key.Length == 0 || e.Kind > AdminSpawnKind.Unsupported) return false;
                    result[i]=e;
                }
                return true;
            });
            total = ok ? t : 0; rows = ok ? result : null; return ok;
        }
        internal static byte[] EncodeSpawn(AdminSpawnInput input)
            => Encode(w => { Text(w,input.Key,160); w.Write(input.Count); w.Write((byte)input.Owner); });
        internal static bool TryReadSpawn(byte[] raw, out AdminSpawnInput input)
        {
            AdminSpawnInput value = null;
            bool ok = Decode(raw, r => {
                value = new AdminSpawnInput { Key = Text(r,160), Count = r.ReadByte(), Owner = (AdminSpawnOwner)r.ReadByte() };
                return value.Key.Length != 0 && value.Count > 0 && value.Count <= MaxBatch && value.Owner <= AdminSpawnOwner.Public;
            });
            input = ok ? value : null; return ok;
        }
        internal static byte[] EncodePreview(AdminSpawnPreview preview) => Encode(w => {
            Text(w,preview.Key,160); w.Write(preview.VesselId.ToByteArray()); w.Write(preview.Generation);
            w.Write((byte)preview.Owner); w.Write((byte)preview.Positions.Length);
            foreach(var pos in preview.Positions) { w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); }
        });
        internal static bool TryReadPreview(byte[] raw, out AdminSpawnPreview preview)
        {
            AdminSpawnPreview value = null;
            bool ok = Decode(raw,r=>{
                var v = new AdminSpawnPreview {Key=Text(r,160), VesselId=new Guid(r.ReadBytes(16)), Generation=r.ReadUInt32(), Owner=(AdminSpawnOwner)r.ReadByte()};
                int n = r.ReadByte();
                if (n < 1 || n > MaxBatch || v.Owner > AdminSpawnOwner.Public || (v.VesselId == Guid.Empty)!=(v.Generation==0)) return false;
                v.Positions=new Vector3[n];
                for(int i=0;i<n;i++) { var p = new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle()); if (!Finite(p.x)||!Finite(p.y)||!Finite(p.z)) return false; v.Positions[i]=p; }
                value=v; return true;
            });
            preview=ok?value:null; return ok;
        }
        internal static byte[] EncodeIds(uint[] ids) => Encode(w=> {
            w.Write((byte)ids.Length); foreach(uint id in ids) w.Write(id);
        });
        internal static bool TryReadIds(byte[] raw,out uint[] ids)
        {
            uint[] result=null;
            bool ok=Decode(raw,r=> {
                int n=r.ReadByte(); if(n<1||n>MaxBatch) return false;
                result=new uint[n]; for(int i=0;i<n;i++){result[i]=r.ReadUInt32(); if(result[i]==0||result[i]>int.MaxValue||(i>0&&result[i]<=result[i-1]))return false;}
                return true;
            });
            ids=ok?result:null;return ok;
        }
        private static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
    }
}
