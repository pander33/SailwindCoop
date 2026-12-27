using System;
using System.Globalization;

namespace SailwindCoop.Net
{
    internal enum AdminWorkbenchPhase : byte { Discover, Query, Prepare, Apply, Status }
    internal enum AdminWorkbenchCode : byte
    {
        Ok, Prepared, Applied, Pending, Denied, Unsupported, Conflict, Invalid, Expired, Unknown, Failed, Partial
    }
    internal enum AdminWorkbenchRole : byte { None, Observer, Tester, Operator, Owner }

    internal sealed class AdminWorkbenchRequest
    {
        public Guid RequestId, OperationId, RunId, PreviewId;
        public AdminWorkbenchPhase Phase;
        public string ActionId = "";
        public byte[] Payload = Array.Empty<byte>();
    }

    internal sealed class AdminWorkbenchReply
    {
        public Guid RequestId, OperationId, RunId, PreviewId;
        public string ActionId = "";
        public AdminWorkbenchCode Code;
        public string Message = "";
        public byte[] Payload = Array.Empty<byte>();
        public AdminWorkbenchRole Role;
        public bool IsLab;
        public string[] Actions = Array.Empty<string>();

        public AdminWorkbenchReply() { }
        public AdminWorkbenchReply(AdminWorkbenchCode code, string message = "", byte[] payload = null)
        {
            Code = code;
            Message = message ?? "";
            Payload = payload ?? Array.Empty<byte>();
        }
    }

    // Private client receipt-journal key. Different worlds, restores, players
    // and authenticated peers must never alias even when a display name agrees.
    internal static class AdminReceiptScope
    {
        internal static string Create(string worldId, ulong worldEpoch, Guid actor, byte[] serverPublicKey)
        {
            if (!Guid.TryParse(worldId, out Guid world) || world == Guid.Empty || worldEpoch == 0 ||
                actor == Guid.Empty || serverPublicKey?.Length != 32) return "";
            bool nonzero = false;
            foreach (byte value in serverPublicKey) nonzero |= value != 0;
            if (!nonzero) return "";
            return world.ToString("N") + "|" + worldEpoch.ToString(CultureInfo.InvariantCulture) + "|" +
                actor.ToString("N") + "|" + Convert.ToBase64String(serverPublicKey);
        }
    }

    internal static partial class AdminWorkbenchWire
    {
        internal const ushort RequestSubtype = 0x6a90, ReplySubtype = 0x6a91;
        internal const int MaxPayloadBytes = 16 * 1024, MaxActions = 128, MaxMessageBytes = 1024, MaxActionIdBytes = 64;
        // The first eight bytes are the server-issued workbench epoch namespace,
        // the other eight are a fresh client nonce. A captured operation cannot
        // be relabelled with another epoch to re-enter Prepare.
        internal static Guid NewOperationId(Guid run)
        {
            if (run == Guid.Empty) throw new ArgumentException("Operation requires a workbench grant.", nameof(run));
            byte[] id = Guid.NewGuid().ToByteArray();
            Array.Copy(run.ToByteArray(), id, 8);
            return new Guid(id);
        }

        internal static bool IsOperationForRun(Guid operation, Guid run)
        {
            if (operation == Guid.Empty || run == Guid.Empty) return false;
            byte[] op = operation.ToByteArray(), epoch = run.ToByteArray();
            for (int i = 0; i < 8; i++) if (op[i] != epoch[i]) return false;
            return true;
        }
    }
}
