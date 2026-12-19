using System;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Vanilla Steam build 27491577: level39, MonoBehaviour #9093.
    // The price/currency are serialized scene values, not the client's quote.
    internal static class NativeOnsen104
    {
        internal const byte Site = 1;
        internal const byte Currency = 1; // Emerald.
        internal const int Price = 260;
        internal const string SceneDigest = "b174a87bb6b638f794868a697933a50f7e977e8dfdb97fb912f1c7d948232dae";
        internal const string SceneNamesDigest = "57a656e1fc95b235e2058b74dd82a310cd408bd0b0dff8a7aa136beba22dca40";
        internal const string SitePath = "island 39 (onsen)/island 39 scenery/paid cols[281]/menu (1)[3]/buy button[0]/bg [0]";
        private static readonly Vector3 Centre = new Vector3(45239.5558f, 69.9114f, -42042.3596f);
        private const float ReachMeters = 12f;

        internal static bool Matches(string build, string assembly, string scene) =>
            string.Equals(build, "1.0.4", StringComparison.Ordinal) &&
            string.Equals(assembly, SailwindBuildProfile.Assembly104, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(scene, SceneDigest, StringComparison.OrdinalIgnoreCase);

        internal static bool MatchesSite(string path, int currency, int price) =>
            string.Equals(path, SitePath, StringComparison.Ordinal) && currency == Currency && price == Price;

        internal static bool InReach(Vector3 pos) => (pos - Centre).sqrMagnitude <= ReachMeters * ReachMeters;
    }

    internal enum OnsenBuyStatus : byte { Paid = 1, AlreadyOpen, Insufficient, Unavailable, StaleWorld, Uncertain, RecoveryPending }

    internal readonly struct OnsenBuyIntent
    {
        internal readonly Guid Id;
        internal readonly ulong Epoch;
        internal readonly byte Site;

        internal OnsenBuyIntent(Guid id, ulong epoch, byte site = NativeOnsen104.Site)
        { Id = id; Epoch = epoch; Site = site; }

        internal WorldAdminEnvelopeMsg Pack()
        {
            var w = new NetDataWriter();
            BubbleWire.PutGuid(w, Id);
            w.Put(Epoch);
            w.Put(Site);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.NativeOnsenPurchaseV1, Payload = w.CopyData() };
        }

        internal static bool TryRead(WorldAdminEnvelopeMsg envelope, out OnsenBuyIntent intent)
        {
            intent = default;
            if (envelope?.SubType != (ushort)WorldAdminSubType.NativeOnsenPurchaseV1 || envelope.Payload?.Length != 25)
                return false;
            var r = new NetDataReader(envelope.Payload);
            intent = new OnsenBuyIntent(BubbleWire.ReadGuid(r), r.GetULong(), r.GetByte());
            return intent.Id != Guid.Empty && intent.Epoch != 0 && intent.Site == NativeOnsen104.Site;
        }
    }

    internal readonly struct OnsenBuyReply
    {
        internal readonly OnsenBuyIntent Intent;
        internal readonly OnsenBuyStatus Status;
        internal readonly ulong Operation;
        internal readonly int Charged;
        internal readonly byte Currency;

        internal OnsenBuyReply(OnsenBuyIntent intent, OnsenBuyStatus status, ulong operation = 0, int charged = 0, byte currency = 0)
        { Intent = intent; Status = status; Operation = operation; Charged = charged; Currency = currency; }

        internal bool Matches(OnsenBuyIntent pending) =>
            pending.Id != Guid.Empty && pending.Id == Intent.Id && pending.Epoch == Intent.Epoch && pending.Site == Intent.Site;

        internal WorldAdminEnvelopeMsg Pack()
        {
            var w = new NetDataWriter();
            BubbleWire.PutGuid(w, Intent.Id);
            w.Put(Intent.Epoch);
            w.Put(Intent.Site);
            w.Put((byte)Status);
            w.Put(Operation);
            w.Put(Charged);
            w.Put(Currency);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1, Payload = w.CopyData() };
        }

        internal static bool TryRead(WorldAdminEnvelopeMsg envelope, out OnsenBuyReply reply)
        {
            reply = default;
            if (envelope?.SubType != (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1 || envelope.Payload?.Length != 39)
                return false;
            var r = new NetDataReader(envelope.Payload);
            var intent = new OnsenBuyIntent(BubbleWire.ReadGuid(r), r.GetULong(), r.GetByte());
            var status = (OnsenBuyStatus)r.GetByte();
            ulong op = r.GetULong();
            int charged = r.GetInt();
            byte currency = r.GetByte();
            if (intent.Id == Guid.Empty || intent.Epoch == 0 || intent.Site != NativeOnsen104.Site ||
                status < OnsenBuyStatus.Paid || status > OnsenBuyStatus.RecoveryPending)
                return false;
            if (status == OnsenBuyStatus.Paid
                ? op == 0 || charged != NativeOnsen104.Price || currency != NativeOnsen104.Currency
                : op != 0 || charged != 0 || currency != 0)
                return false;
            reply = new OnsenBuyReply(intent, status, op, charged, currency);
            return true;
        }
    }
}
