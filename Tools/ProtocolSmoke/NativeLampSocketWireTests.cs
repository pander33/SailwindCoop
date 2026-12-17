using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static class NativeLampSocketWireTests
{
    internal static void Run(List<string> failures)
    {
        void Check(bool value, string failure) { if (!value) failures.Add(failure); }
        var run = Guid.NewGuid();
        var key = new ScopedJoinKey(run, 11, 12, 73, 4, 90, 8);
        var wrong = new ScopedJoinKey(run, 12, 12, 73, 4, 90, 8);
        Guid vessel = Guid.NewGuid(), request = Guid.NewGuid();
        Check(!NativeLampSocketWire.MatchesCapability(HelloExtClientFeatures.ScopedAuthorityV1) &&
              !NativeLampSocketWire.MatchesCapability(HelloExtClientFeatures.NativeLampSocketsV1) &&
              NativeLampSocketWire.MatchesCapability(HelloExtClientFeatures.ScopedAuthorityV1 | HelloExtClientFeatures.NativeLampSocketsV1),
            "D5 must not admit a pre-D5 scoped participant or a peer without scoped authority");
        var mode = NativeLampSocketWire.Mode(key, confirmed: false);
        var confirmed = NativeLampSocketWire.Mode(key, confirmed: true);
        Check(NativeLampSocketWire.TryMode(mode, fromServer: true, out var seen) && seen.Equals(key) &&
              !NativeLampSocketWire.TryMode(mode, fromServer: false, out _) &&
              NativeLampSocketWire.TryMode(confirmed, fromServer: false, out seen) && seen.Equals(key) &&
              !NativeLampSocketWire.TryMode(confirmed, fromServer: true, out _) &&
              !ScopedAuthorityWire.IsScoped(NativeLampSocketWire.SubType),
            "D5 mode confirmation must have its own negotiated direction and exact scope");
        var lease = new ScopedLease(key, vessel, 33, 7, 9, 8, 41, 12);
        var action = new NativeLampSocketChange(NativeLampSocketAction.AttachFromHand, vessel, 7, 190, 110, 9, 5,
            191, NativeLampSocketCatalog.LampHook, 11, 6);
        var evidence = NativeLampSocketWire.Witness(lease, 81, request, action);
        Check(NativeLampSocketWire.TryWitness(evidence, out var stamp, out uint actor, out Guid nonce, out var witness) &&
              stamp.Equals(lease) && actor == 81 && nonce == request && witness.Encode().SequenceEqual(action.Encode()),
            "D5 witness must round-trip exact authenticated lease and both versioned endpoints");
        evidence.Payload = evidence.Payload.Concat(new byte[] { 0 }).ToArray();
        Check(!NativeLampSocketWire.TryWitness(evidence, out _, out _, out _, out _), "D5 witness rejects trailing fields");

        var attached = new NativeLampSocketBinding(NativeSocketDisposition.Attached, vessel, 33, 7, 190, 110, 191,
            NativeLampSocketCatalog.LampHook, 10, 6, 0);
        var frame = NativeLampSocketWire.Deliver(true, key, 9, 8, 90, 0, 1, new[] { attached });
        Check(NativeLampSocketWire.TryDelivery(frame, true, key, 9, 8, out ulong cut, out ushort part, out ushort parts, out var claims) &&
              cut == 90 && part == 0 && parts == 1 && claims.Length == 1 && claims[0].Equals(attached) &&
              !NativeLampSocketWire.TryDelivery(frame, true, wrong, 9, 8, out _, out _, out _, out _) &&
              !NativeLampSocketWire.TryDelivery(frame, true, key, 9, 7, out _, out _, out _, out _),
            "D5 delivery cannot project another recipient, a stale authority epoch, or an unaffiliated hull");
        frame.Payload[0]++;
        Check(!NativeLampSocketWire.TryDelivery(frame, true, key, 9, 8, out _, out _, out _, out _),
            "D5 delivery does not guess another format");
        try
        {
            NativeLampSocketWire.Deliver(true, key, 9, 8, 90, 0, 1, new[] { attached, attached });
            failures.Add("D5 batch builder accepted a second occupant for the same native socket");
        }
        catch (ArgumentException) { }
    }
}
