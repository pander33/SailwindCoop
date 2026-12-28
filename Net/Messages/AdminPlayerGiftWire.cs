using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    internal sealed class AdminPlayerWalletView
    {
        internal Guid PlayerId, CrewId;
        internal string CrewName="";
        internal int[] Balances;
        internal bool Shared, Online;
    }

    internal sealed class AdminPlayerGiftRow
    {
        internal string Key="", Label="", Category="", Provider="", Reason="";
        internal int NativeId, MaxCount;
        internal bool CanGive;
    }

    internal sealed class AdminPlayerGiftCatalogPage
    {
        internal Guid PlayerId;
        internal int Total;
        internal AdminPlayerGiftRow[] Rows;
    }

    // Recipient identity is a typed argument, never the authenticated operator.
    // The existing workbench envelope owns request/run/operation identities.
    internal static class AdminPlayerGiftWire
    {
        internal const string Wallet="players.wallet", WalletRead="players.wallet.read";
        internal const string Catalog="players.gift.catalog", Item="players.gift.item";
        internal const int PageSize=12;
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);

        private static byte[] Encode(Action<BinaryWriter> body)
        {
            using var stream=new MemoryStream();
            using(var writer=new BinaryWriter(stream,Utf8,true)){writer.Write((byte)1);body(writer);}
            if(stream.Length>AdminWorkbenchWire.MaxPayloadBytes)throw new InvalidDataException("Player gift payload too large.");
            return stream.ToArray();
        }
        private static bool Decode(byte[] payload,Func<BinaryReader,bool> body)
        {
            if(payload==null||payload.Length==0||payload.Length>AdminWorkbenchWire.MaxPayloadBytes)return false;
            try
            {
                using var reader=new BinaryReader(new MemoryStream(payload,false),Utf8);
                return reader.ReadByte()==1&&body(reader)&&reader.BaseStream.Position==payload.Length;
            }
            catch(Exception ex) when(ex is IOException||ex is InvalidDataException||ex is ArgumentException||ex is OverflowException){return false;}
        }
        private static void Id(BinaryWriter w,Guid id,bool required=true)
        {
            if(required&&id==Guid.Empty)throw new InvalidDataException("Select a player.");
            w.Write(id.ToByteArray());
        }
        private static Guid Id(BinaryReader r,bool required=true)
        {
            var bytes=r.ReadBytes(16);
            if(bytes.Length!=16)throw new EndOfStreamException();
            var id=new Guid(bytes);if(required&&id==Guid.Empty)throw new InvalidDataException("Missing player.");
            return id;
        }
        private static void Text(BinaryWriter w,string text,int max)
        {
            byte[] data=Utf8.GetBytes(text??"");
            if(data.Length>max)throw new InvalidDataException("Player gift text too long.");
            w.Write((ushort)data.Length);w.Write(data);
        }
        private static string Text(BinaryReader r,int max)
        {
            int n=r.ReadUInt16();if(n>max)throw new InvalidDataException("Player gift text too long.");
            var bytes=r.ReadBytes(n);if(bytes.Length!=n)throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }
        private static bool Bool(BinaryReader r)
        {
            byte value=r.ReadByte();if(value>1)throw new InvalidDataException("Invalid flag.");
            return value==1;
        }
        private static void Bool(BinaryWriter w,bool value)=>w.Write((byte)(value?1:0));

        internal static byte[] EncodeWalletRead(Guid player)=>Encode(w=>Id(w,player));
        internal static bool TryReadWalletRead(byte[] raw,out Guid player)
        {
            Guid id=default;bool ok=Decode(raw,r=>{id=Id(r);return true;});
            player=ok?id:Guid.Empty;return ok;
        }
        internal static byte[] EncodeWallet(Guid player,int currency,int delta)=>Encode(w=>
        {
            if(currency<0||currency>=4||delta==0)throw new InvalidDataException("Invalid money change.");
            Id(w,player);w.Write((byte)currency);w.Write(delta);
        });
        internal static bool TryReadWallet(byte[] raw,out Guid player,out int currency,out int delta)
        {
            Guid id=default;int c=0,d=0;
            bool ok=Decode(raw,r=>{id=Id(r);c=r.ReadByte();d=r.ReadInt32();return c<4&&d!=0;});
            player=ok?id:Guid.Empty;currency=c;delta=d;return ok;
        }
        internal static byte[] EncodeWalletReply(AdminPlayerWalletView value)=>Encode(w=>
        {
            if(value?.Balances==null||value.Balances.Length!=4||value.Shared!=(value.CrewId!=Guid.Empty))
                throw new InvalidDataException("Invalid wallet reply.");
            Id(w,value.PlayerId);Id(w,value.CrewId,false);Text(w,value.CrewName,256);
            Bool(w,value.Shared);Bool(w,value.Online);
            foreach(int n in value.Balances){if(n<0)throw new InvalidDataException("Invalid balance.");w.Write(n);}
        });
        internal static bool TryReadWalletReply(byte[] raw,out AdminPlayerWalletView value)
        {
            AdminPlayerWalletView result=null;
            bool ok=Decode(raw,r=>
            {
                result=new AdminPlayerWalletView{PlayerId=Id(r),CrewId=Id(r,false),CrewName=Text(r,256),Shared=Bool(r),Online=Bool(r),Balances=new int[4]};
                if(result.Shared!=(result.CrewId!=Guid.Empty))return false;
                for(int i=0;i<4;i++){result.Balances[i]=r.ReadInt32();if(result.Balances[i]<0)return false;}
                return true;
            });
            value=ok?result:null;return ok;
        }

        internal static byte[] EncodeCatalog(Guid player,string search,int page,bool onlyGiveable)=>Encode(w=>
        {
            if(page<0||page>65535)throw new InvalidDataException("Invalid catalog page.");
            Id(w,player);Text(w,search,120);w.Write(page);Bool(w,onlyGiveable);
        });
        internal static bool TryReadCatalog(byte[] raw,out Guid player,out string search,out int page,out bool onlyGiveable)
        {
            Guid id=default;string q="";int p=0;bool only=false;
            bool ok=Decode(raw,r=>{id=Id(r);q=Text(r,120);p=r.ReadInt32();only=Bool(r);return p>=0&&p<=65535;});
            player=ok?id:Guid.Empty;search=q;page=p;onlyGiveable=only;return ok;
        }
        internal static byte[] EncodeCatalogReply(AdminPlayerGiftCatalogPage value)=>Encode(w=>
        {
            if(value?.Rows==null||value.Rows.Length>PageSize||value.Total<value.Rows.Length)throw new InvalidDataException("Invalid catalog page.");
            Id(w,value.PlayerId);w.Write(value.Total);w.Write((byte)value.Rows.Length);
            foreach(var e in value.Rows)
            {
                if(e==null||string.IsNullOrEmpty(e.Key)||e.MaxCount<1||e.MaxCount>AdminSpawnWire.MaxBatch||e.NativeId<0)throw new InvalidDataException("Invalid catalog row.");
                Text(w,e.Key,160);Text(w,e.Label,220);Text(w,e.Category,120);Text(w,e.Provider,180);
                w.Write(e.NativeId);w.Write((byte)e.MaxCount);Bool(w,e.CanGive);Text(w,e.Reason,300);
            }
        });
        internal static bool TryReadCatalogReply(byte[] raw,out AdminPlayerGiftCatalogPage value)
        {
            AdminPlayerGiftCatalogPage result=null;
            bool ok=Decode(raw,r=>
            {
                Guid id=Id(r);int total=r.ReadInt32(),n=r.ReadByte();
                if(n>PageSize||total<n)return false;
                result=new AdminPlayerGiftCatalogPage{PlayerId=id,Total=total,Rows=new AdminPlayerGiftRow[n]};
                for(int i=0;i<n;i++)
                {
                    var e=new AdminPlayerGiftRow{Key=Text(r,160),Label=Text(r,220),Category=Text(r,120),Provider=Text(r,180),
                        NativeId=r.ReadInt32(),MaxCount=r.ReadByte(),CanGive=Bool(r),Reason=Text(r,300)};
                    if(e.Key.Length==0||e.NativeId<0||e.MaxCount<1||e.MaxCount>AdminSpawnWire.MaxBatch)return false;
                    result.Rows[i]=e;
                }
                return true;
            });
            value=ok?result:null;return ok;
        }

        internal static byte[] EncodeItem(Guid player,string key,int count,AdminSpawnOwner owner)=>Encode(w=>
        {
            if(string.IsNullOrEmpty(key)||count<1||count>AdminSpawnWire.MaxBatch||owner>AdminSpawnOwner.Public)throw new InvalidDataException("Invalid item gift.");
            Id(w,player);Text(w,key,160);w.Write((byte)count);w.Write((byte)owner);
        });
        internal static bool TryReadItem(byte[] raw,out Guid player,out string key,out int count,out AdminSpawnOwner owner)
        {
            Guid id=default;string k="";int n=0;AdminSpawnOwner mode=default;
            bool ok=Decode(raw,r=>{id=Id(r);k=Text(r,160);n=r.ReadByte();mode=(AdminSpawnOwner)r.ReadByte();
                return k.Length!=0&&n>=1&&n<=AdminSpawnWire.MaxBatch&&mode<=AdminSpawnOwner.Public;});
            player=ok?id:Guid.Empty;key=k;count=n;owner=mode;return ok;
        }
    }
}
