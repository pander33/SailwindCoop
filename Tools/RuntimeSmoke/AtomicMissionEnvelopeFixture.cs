// The linked staged codec uses only the envelope's subtype and byte payload.
// Normal WorldAdminEnvelope serialization is exercised by ProtocolSmoke.
namespace SailwindCoop.Net
{
    internal sealed class WorldAdminEnvelopeMsg
    {
        public ushort SubType;
        public byte[] Payload;
    }
}
