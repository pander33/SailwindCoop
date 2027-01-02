using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestPrefabInventory(List<string> failures)
        {
            var group = new ClientPrefabGroup { OwnerGuid = "radio.example", OwnerName = "Radio", SampleItemName = "Emerald Radio",
                CatalogDigest = ulong.MaxValue, PrefabIndices = new ushort[] { 43052, 43054 } };
            var hello = new HelloExtMsg { ProtocolVersion = 162, ClientPrefabGroups = new[] { group } };
            byte[] probe = Protocol.Write(hello).CopyData();
            hello.ProtocolVersion = 161;
            byte[] old = Protocol.Write(hello).CopyData();
            if (!probe.Skip(5).SequenceEqual(old.Skip(5))) failures.Add("Prefab inventory changed the Mode 0 probe.");
            hello.ProtocolVersion = 162;
            hello.RequestedMode = 1 | HelloExtMsg.ModeFlagModCheck;
            hello.Passcode = "check";
            byte[] frame = Protocol.Write(hello).CopyData();
            var round = Protocol.ReadBody(MsgType.HelloExt, new NetDataReader(frame, 1, frame.Length)) as HelloExtMsg;
            var row = round?.ClientPrefabGroups?.SingleOrDefault();
            if (row == null || row.OwnerGuid != group.OwnerGuid || row.OwnerName != group.OwnerName ||
                row.CatalogDigest != ulong.MaxValue || row.SampleItemName != group.SampleItemName ||
                !row.PrefabIndices.SequenceEqual(group.PrefabIndices) || round.Passcode != "check")
                failures.Add("Prefab inventory did not survive authenticated HelloExt.");
            void Invalid(params ClientPrefabGroup[] groups)
            {
                hello.ClientPrefabGroups = groups;
                try { Protocol.Write(hello); failures.Add("Accepted malformed outgoing prefab groups."); }
                catch (InvalidDataException) { }
            }
            Invalid(group, group);
            Invalid(Enumerable.Repeat(group, 129).ToArray());
            Invalid(new ClientPrefabGroup { PrefabIndices = new ushort[] { 2, 1 } });
            Invalid(new ClientPrefabGroup { PrefabIndices = new ushort[8193] });
            Invalid(new ClientPrefabGroup { SampleItemName = new string('x',65), PrefabIndices = new ushort[] { 1 } });
            var w = new NetDataWriter();
            PrefabInventoryWire.Write(w, new[] { group });
            byte[] data = w.CopyData();
            void InvalidRead(byte[] wire)
            {
                try { PrefabInventoryWire.Read(new NetDataReader(wire)); failures.Add("Accepted malformed incoming prefab groups."); }
                catch (InvalidDataException) { }
            }
            InvalidRead(data.Take(data.Length - 1).ToArray());
            InvalidRead(new byte[] { 129, 0 });
            data[data.Length - 1] = data[data.Length - 3];
            data[data.Length - 2] = data[data.Length - 4];
            InvalidRead(data);
        }
    }
}
