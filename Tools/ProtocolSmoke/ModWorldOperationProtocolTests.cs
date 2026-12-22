using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static class ModWorldOperationProtocolTests
{
    internal static void Run(List<string> failures)
    {
        Guid id = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        var q = new Wire.Request { Id = id, BubbleEpoch = 5, ChargeRegion = 2, ChargeAmount = 500,
            Updated = new[]{new Wire.Item { Id = 91, Revision = 14, Amount = 0f, Health = 99f }},
            Created = new[]{ new Wire.Spawn{PrefabIndex = 42, BoatIndex = 0, Rot = Quaternion.identity, Amount = 1f} },
            States = new[]{new Wire.State {CreatedIndex = 0, Write = new ModStateWriteOp {
                Scope = ModStateScope.Item, WritePolicy = ModWritePolicy.ScopeAuthorityOnly, KeyId = 92, Value = new byte[]{5,6}
            }}}
        };
        byte[] image = Wire.Encode(q);
        if (!Wire.TryRead(image,out Wire.Request read) || read.Id != id || read.Attempt != q.Attempt || read.Created[0].BoatIndex != 0 ||
            read.Updated[0].Revision != 14 || read.States[0].CreatedIndex != 0 || !read.States[0].Write.Value.SequenceEqual(new byte[]{5,6}))
            failures.Add("Mod world operation changed item identity, data or placement in transit.");
        for (int i = 0; i < image.Length; ++i)
            if (Wire.TryRead(image.Take(i).ToArray(), out Wire.Request _)) { failures.Add("Truncated operation accepted."); break; }
        if (Wire.TryRead(image.Concat(new byte[]{0}).ToArray(), out Wire.Request _) ||
            Wire.TryRead(new byte[Wire.MaxBytes + 1], out Wire.Request _)) failures.Add("Oversized or padded operation accepted.");
        var query = new Wire.Request { Id = id, StatusOnly = true };
        if (!Wire.TryRead(Wire.Encode(query),out Wire.Request qr) || !qr.StatusOnly || qr.Id != id) failures.Add("Read-only status query lost its request.");
        byte[] excess = (byte[])image.Clone(); excess[43] = Wire.Limit + 1;
        if (Wire.TryRead(excess, out Wire.Request _)) failures.Add("More than 16 source items accepted.");
        var intent = Wire.IntentHash(q); q.Attempt = Guid.NewGuid();
        if (!intent.SequenceEqual(Wire.IntentHash(q)) || !Wire.TryRead(Wire.EncodeJournalRequest(q),out Wire.Request saved) || saved.Attempt != Guid.Empty)
            failures.Add("Transport attempts leaked into durable operation identity.");
        var answer = new Wire.Reply {Id = id, Attempt = q.Attempt, Status = OperationReceiptStatus.Applied, Durable = true, Intent = Wire.IntentHash(q), Created = new uint[]{5,8}};
        byte[] result = Wire.Encode(answer);
        if (!Wire.TryRead(result,out Wire.Reply rr) || rr.Attempt != q.Attempt || !rr.Durable || !rr.Intent.SequenceEqual(answer.Intent) || !rr.Created.SequenceEqual(answer.Created) ||
            Wire.TryRead(result.Take(result.Length-1).ToArray(),out Wire.Reply _) ||
            Wire.TryRead(result.Concat(new byte[]{0}).ToArray(),out Wire.Reply _)) failures.Add("World operation reply bounds or IDs changed.");
        answer.Durable = false; answer.Intent = Array.Empty<byte>();
        try {Wire.Encode(answer); failures.Add("Applied without durable evidence accepted.");} catch (InvalidDataException) {}
        answer.Status = OperationReceiptStatus.Pending; answer.Durable = true; answer.Intent = Wire.IntentHash(q); answer.Created = Array.Empty<uint>();
        try {Wire.Encode(answer); failures.Add("Pending with false durable evidence accepted.");} catch (InvalidDataException) {}
        q.Consumed = new[]{new Wire.Item {Id=91,Revision=3}};
        try {Wire.Encode(q); failures.Add("An item may not be removed and updated by the same transaction.");} catch (InvalidDataException) {}
        q.Consumed = Array.Empty<Wire.Item>();
        q.States = Enumerable.Range(0,3).Select(i=>new Wire.State {Write = new ModStateWriteOp {
            Scope = ModStateScope.Global, KeyId = (ushort)i, Value=new byte[8192]}}).ToArray();
        try {Wire.Encode(q); failures.Add("Aggregate mod state payload exceeded the reliable envelope.");} catch (InvalidDataException) {}
    }
}
