using System;
using System.IO;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.Net
{
    // Private staged Market-channel wrappers. AOW1 and all domain bodies retain
    // their versioned representations; a binding/witness is never journaled.
    internal static class AtomicBoundMissionTransport
    {
        internal const ushort BindRequest = 0x6841, BindingReply = 0x6842, ReadyNotice = 0x6843,
            IntentRequest = 0x6844, IntentReply = 0x6845;
        private const byte Version = 1;

        internal readonly struct Binding
        {
            internal readonly Guid Nonce, Run, Route;
            internal readonly W.Scope Scope;

            internal Binding(Guid nonce, Guid run, Guid route, W.Scope scope)
            { Nonce = nonce; Run = run; Route = route; Scope = scope; }

            internal bool Valid => Nonce != Guid.Empty && Run != Guid.Empty && Route != Guid.Empty && Scope.Valid;
        }

        internal readonly struct Ready
        {
            internal readonly Guid Route, Witness, Freight;
            internal readonly uint Item;
            internal readonly int RemainingMs;

            internal Ready(Guid route, Guid witness, Guid freight, uint item, int remainingMs)
            { Route = route; Witness = witness; Freight = freight; Item = item; RemainingMs = remainingMs; }

            internal bool Valid => Route != Guid.Empty && Witness != Guid.Empty && Freight != Guid.Empty &&
                Item > 0 && Item <= int.MaxValue && RemainingMs > 0 && RemainingMs <= W.MaxLifetimeMs;
        }

        internal static bool IsOurSubtype(ushort subtype) => subtype >= BindRequest && subtype <= IntentReply;

        internal static WorldAdminEnvelopeMsg PackBind(Guid nonce)
        {
            Require(nonce != Guid.Empty);
            return Pack(BindRequest, w => w.Write(nonce.ToByteArray()));
        }

        internal static bool TryReadBind(WorldAdminEnvelopeMsg message, out Guid nonce) =>
            TryRead(message, BindRequest, 17, 17, W.ReadGuid, out nonce) && nonce != Guid.Empty;

        internal static WorldAdminEnvelopeMsg PackBinding(Binding b)
        {
            Require(b.Valid);
            return Pack(BindingReply, w =>
            {
                w.Write(b.Nonce.ToByteArray()); w.Write(b.Run.ToByteArray()); w.Write(b.Route.ToByteArray());
                w.Write(b.Scope.World.ToByteArray()); w.Write(b.Scope.Epoch);
                w.Write(b.Scope.Lineage.ToByteArray()); w.Write(b.Scope.Actor.ToByteArray());
            });
        }

        internal static bool TryReadBinding(WorldAdminEnvelopeMsg message, out Binding binding) =>
            TryRead(message, BindingReply, 105, 105,
                r => new Binding(W.ReadGuid(r), W.ReadGuid(r), W.ReadGuid(r),
                    new W.Scope(W.ReadGuid(r), r.ReadUInt64(), W.ReadGuid(r), W.ReadGuid(r))), out binding) && binding.Valid;

        internal static WorldAdminEnvelopeMsg PackReady(Ready ready)
        {
            Require(ready.Valid);
            return Pack(ReadyNotice, w =>
            {
                w.Write(ready.Route.ToByteArray()); w.Write(ready.Witness.ToByteArray()); w.Write(ready.Freight.ToByteArray());
                w.Write(ready.Item); w.Write(ready.RemainingMs);
            });
        }

        internal static bool TryReadReady(WorldAdminEnvelopeMsg message, out Ready ready) =>
            TryRead(message, ReadyNotice, 57, 57,
                r => new Ready(W.ReadGuid(r), W.ReadGuid(r), W.ReadGuid(r), r.ReadUInt32(), r.ReadInt32()), out ready) && ready.Valid;

        internal static WorldAdminEnvelopeMsg PackRequest(Guid route, Guid witness, W.Frame frame)
        {
            Require(route != Guid.Empty && frame != null && W.IsRequest(frame.Type) &&
                (witness != Guid.Empty) == (frame.Type == W.Tag.Prepare));
            return Pack(IntentRequest, w =>
            {
                w.Write(route.ToByteArray()); w.Write(witness.ToByteArray()); w.Write(W.Encode(frame));
            });
        }

        internal static WorldAdminEnvelopeMsg PackReply(Guid route, W.Frame frame)
        {
            Require(route != Guid.Empty && frame != null && !W.IsRequest(frame.Type));
            return Pack(IntentReply, w => { w.Write(route.ToByteArray()); w.Write(W.Encode(frame)); });
        }

        internal static bool TryReadRequest(WorldAdminEnvelopeMsg message, out Guid route, out Guid witness, out W.Frame frame) =>
            TryReadIntent(message, request: true, out route, out witness, out frame);

        internal static bool TryReadReply(WorldAdminEnvelopeMsg message, out Guid route, out W.Frame frame) =>
            TryReadIntent(message, request: false, out route, out _, out frame);

        private sealed class Intent
        {
            internal Guid Route, Witness;
            internal W.Frame Frame;
        }

        private static bool TryReadIntent(WorldAdminEnvelopeMsg message, bool request, out Guid route, out Guid witness, out W.Frame frame)
        {
            route = witness = Guid.Empty;
            frame = null;
            int prefix = request ? 33 : 17;
            if (!TryRead(message, request ? IntentRequest : IntentReply, prefix + 1, prefix + W.MaxFrame, r =>
            {
                var value = new Intent { Route = W.ReadGuid(r), Witness = request ? W.ReadGuid(r) : Guid.Empty };
                if (value.Route == Guid.Empty || !W.TryDecode(r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position)),
                    request, out value.Frame) || (value.Witness != Guid.Empty) != (value.Frame.Type == W.Tag.Prepare))
                    return null;
                return value;
            }, out Intent decoded) || decoded == null) return false;
            route = decoded.Route;
            witness = decoded.Witness;
            frame = decoded.Frame;
            return true;
        }

        private static bool TryRead<T>(WorldAdminEnvelopeMsg message, ushort subtype, int minimum, int maximum,
            Func<BinaryReader, T> decode, out T value)
        {
            value = default;
            if (message?.SubType != subtype || message.Payload == null ||
                message.Payload.Length < minimum || message.Payload.Length > maximum) return false;
            try
            {
                using var r = new BinaryReader(new MemoryStream(message.Payload, false));
                if (r.ReadByte() != Version) return false;
                value = decode(r);
                return r.BaseStream.Position == r.BaseStream.Length;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException) { return false; }
        }

        private static WorldAdminEnvelopeMsg Pack(ushort subtype, Action<BinaryWriter> payload)
        {
            using var s = new MemoryStream();
            using (var w = new BinaryWriter(s))
            {
                w.Write(Version);
                payload(w);
            }
            return new WorldAdminEnvelopeMsg { SubType = subtype, Payload = s.ToArray() };
        }

        private static void Require(bool expected)
        {
            if (!expected) throw new ArgumentException("Invalid staged atomic mission envelope.");
        }
    }
}
