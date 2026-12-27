using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    internal static class AdminSupportWire
    {
        internal const ushort Subtype = 0x6aa0;
        internal const string Peer = "support.peer";
        internal static readonly Guid Family = new Guid("4268c10b-9600-4b79-8399-2e5b7c116373");
        internal const int MaxText = 96;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal enum Kind : byte { Ready=1, Help, CancelHelp, HelpOpen, HelpClosed, Notice, Warning, Result, Invite, Accept, Decline }
        internal sealed class Frame { internal Kind Type; internal Guid Token; internal string Text; }

        internal static WorldAdminEnvelopeMsg Hello() => AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{
            Phase=AdminWorkbenchPhase.Query,RequestId=Guid.NewGuid(),RunId=Family,ActionId=Peer,Payload=Array.Empty<byte>()});

        // Strict UTF8, no markup or control characters in notifications.
        internal static bool ValidText(string text) {
            if(text==null||text.Length>MaxText||text.IndexOfAny(new[]{'<','>'})>=0||HasControl(text))return false;
            try { return Utf8.GetByteCount(text)<=MaxText*4; }catch(EncoderFallbackException){return false;}
        }
        private static bool HasControl(string s) { foreach(char c in s) if(char.IsControl(c)) return true; return false; }
        private static void PutText(BinaryWriter w,string text) {
            if(!ValidText(text)) throw new InvalidDataException("Invalid support notice.");
            byte[] b=Utf8.GetBytes(text); w.Write((ushort)b.Length); w.Write(b);
        }
        private static string GetText(BinaryReader r) {
            int n=r.ReadUInt16(); if(n>MaxText*4) throw new InvalidDataException();
            byte[] b=r.ReadBytes(n); if(b.Length!=n) throw new EndOfStreamException();
            string s=Utf8.GetString(b); if(!ValidText(s)) throw new InvalidDataException(); return s;
        }

        internal static WorldAdminEnvelopeMsg Pack(Kind kind,Guid token,string text) {
            using(var ms=new MemoryStream())using(var w=new BinaryWriter(ms)) {
                w.Write((byte)kind);w.Write(token.ToByteArray());PutText(w,text);
                return new WorldAdminEnvelopeMsg{SubType=Subtype,Payload=ms.ToArray()};
            }
        }
        internal static bool TryRead(WorldAdminEnvelopeMsg packet,out Frame frame) {
            frame=null;
            if(packet==null||packet.SubType!=Subtype||packet.Payload==null||packet.Payload.Length<19||packet.Payload.Length>19+MaxText*4)return false;
            try {
                using(var ms=new MemoryStream(packet.Payload,false))using(var r=new BinaryReader(ms)){
                    var kind=(Kind)r.ReadByte();var token=new Guid(r.ReadBytes(16));string text=GetText(r);
                    if(!Enum.IsDefined(typeof(Kind),kind)||ms.Position!=ms.Length)return false;
                    frame=new Frame{Type=kind,Token=token,Text=text};return true;
                }
            } catch(Exception e) when(e is InvalidDataException||e is IOException||e is ArgumentException){return false;}
        }

        internal static byte[] Notice(Guid id,string text,bool all,bool warning) {
            using(var ms=new MemoryStream())using(var w=new BinaryWriter(ms)){
                w.Write(id.ToByteArray()); w.Write((byte)(all?1:0)); w.Write((byte)(warning?1:0)); PutText(w,text); return ms.ToArray();
            }
        }
        internal static bool ReadNotice(byte[] payload,out Guid id,out string text,out bool all,out bool warning) {
            id=Guid.Empty;text="";all=warning=false;
            if(payload==null||payload.Length<20||payload.Length>20+MaxText*4)return false;
            try {
                using(var ms=new MemoryStream(payload,false))using(var r=new BinaryReader(ms)){
                    id=new Guid(r.ReadBytes(16));byte a=r.ReadByte(), b=r.ReadByte();text=GetText(r);
                    if(a>1||b>1||ms.Position!=ms.Length||string.IsNullOrWhiteSpace(text))return false;
                    all=a==1;warning=b==1;
                    return all?id==Guid.Empty&&!warning:id!=Guid.Empty;
                }
            } catch(Exception e)when(e is InvalidDataException||e is IOException||e is ArgumentException){return false;}
        }
    }
}

