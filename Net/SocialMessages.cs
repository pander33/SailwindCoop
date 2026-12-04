using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    /// <summary>Discrete or looped action sound originating from a player's avatar.</summary>
    public enum PlayerSoundKind : byte
    {
        None = 0,
        EatLoop = 1,
        Drink = 2,
        Elixir = 3,
        Pour = 4,
        PipeSpark = 5,
        PipeInhale = 6,
        PipeExhale = 7,
        CheersClink = 8,
        Clap = 9,
    }

    /// <summary>
    /// Broadcast / relayed player action sound (eating, drinking, pouring, pipe smoking, clinking mugs, clapping).
    /// Host always overwrites <see cref="ActorNetId"/> from the sender's peer before relaying (F3).
    /// </summary>
    public sealed class PlayerSoundMsg : INetMessage
    {
        public uint ActorNetId;
        public PlayerSoundKind Kind;
        public byte Flags;
        public byte Param;

        public MsgType Type => MsgType.PlayerSound;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ActorNetId);
            w.Put((byte)Kind);
            w.Put(Flags);
            w.Put(Param);
        }

        public void Deserialize(NetDataReader r)
        {
            ActorNetId = r.GetUInt();
            Kind = (PlayerSoundKind)r.GetByte();
            Flags = r.GetByte();
            Param = r.GetByte();
        }
    }
}
