using System;
using System.Collections.Generic;

namespace SailwindCoop.Net
{
    internal static partial class VirtualCrewPayrollWire
    {
        internal sealed class Image
        {
            internal List<KeyValuePair<string,string>> Members=new List<KeyValuePair<string,string>>();
            internal string Extra="{}";
        }

        // This is a roster contract, never a cargo-sale or wallet command. A peer cannot add
        // commercial claims after the postings: the bounded reader rejects all trailing bytes.
        internal static byte[] EncodeImage(Image image)
        {
            byte[] data=Write(w=>
            {
                if(image.Members.Count>4096||string.IsNullOrEmpty(image.Extra))throw Bad();
                var ids=new HashSet<string>(StringComparer.Ordinal);w.Write((ushort)image.Members.Count);
                foreach(var c in image.Members)
                {
                    if(string.IsNullOrEmpty(c.Key)||c.Key.Length>128||!ids.Add(c.Key)||string.IsNullOrEmpty(c.Value))throw Bad();
                    Text(w,c.Key);Text(w,c.Value);
                }
                Text(w,image.Extra);
            });
            if(data.Length>MaxBody-64)throw Bad();
            return data;
        }

        internal static Image DecodeImage(byte[] b)
        {
            return Read(b,r=>
            {
                var image=new Image();int n=r.ReadUInt16();if(n>4096)throw Bad();
                var ids=new HashSet<string>(StringComparer.Ordinal);
                for(int i=0;i<n;i++)
                {
                    string key=Text(r),value=Text(r);
                    if(key.Length==0||key.Length>128||!ids.Add(key)||value.Length==0)throw Bad();
                    image.Members.Add(new KeyValuePair<string,string>(key,value));
                }
                image.Extra=Text(r);if(image.Extra.Length==0)throw Bad();return image;
            });
        }
    }
}
