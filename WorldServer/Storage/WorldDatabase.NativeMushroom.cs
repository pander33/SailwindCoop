using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldDatabase
    {
        private const string NativeMushroomKey = "native-mushroom:1";
        internal readonly Dictionary<Guid, NativeMushroomDose> MushroomDoses = new Dictionary<Guid, NativeMushroomDose>();

        internal bool RequiresMushroomDelivery => (RequiredDurableFeatures & DurableWorldFeatures.StrangeMushroomDeliveryV1) != 0;
        internal NativeMushroomDose ReadMushroomDose(Guid player) => MushroomDoses.TryGetValue(player, out var dose) ? dose : default;
        internal NativeMushroomDose GetRecoverableMushroom(Guid player, long utcMs) =>
            RequiresMushroomDelivery ? ReadMushroomDose(player).RecoverAt(utcMs) : default;

        internal void SetMushroomDose(Guid player, NativeMushroomDose dose)
        {
            if (dose.IsActive) MushroomDoses[player] = dose;
            else MushroomDoses.Remove(player);
        }

        private bool RetainsMushroomRowForCheckpoint(Guid player) => Players.ContainsKey(player);

        private bool HasMushroomRowsForCheckpoint()
        {
            foreach (var player in MushroomDoses.Keys)
                if (RetainsMushroomRowForCheckpoint(player)) return true;
            return false;
        }

        private void SaveMushroomDoses()
        {
            if (MushroomDoses.Count == 0) { Sidecars.Remove(NativeMushroomKey); return; }
            if (!RequiresMushroomDelivery) throw new InvalidDataException("Mushroom queue requires the Dedicated layout.");
            var players = new List<Guid>(MushroomDoses.Keys);
            players.RemoveAll(id => !RetainsMushroomRowForCheckpoint(id));
            if (players.Count == 0) { Sidecars.Remove(NativeMushroomKey); return; }
            players.Sort();
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(players.Count);
                foreach (var player in players)
                {
                    WriteGuid(writer, player);
                    MushroomDoses[player].Write(writer);
                }
                Sidecars[NativeMushroomKey] = stream.ToArray();
            }
        }

        private void LoadMushroomDoses()
        {
            MushroomDoses.Clear();
            if (!Sidecars.TryGetValue(NativeMushroomKey, out byte[] payload)) return;
            if (!RequiresMushroomDelivery) throw new InvalidDataException("Unexpected mushroom queue layout.");
            using (var stream = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(stream))
            {
                const int row = 16 + sizeof(ulong) + sizeof(long) + sizeof(float);
                int count = ReadCheckedCount(reader, 100000, row);
                if (stream.Length - stream.Position != (long)count * row) throw new InvalidDataException("Invalid mushroom queue count.");
                for (int i = 0; i < count; i++)
                {
                    Guid player = ReadGuid(reader);
                    var dose = NativeMushroomDose.Read(reader);
                    if (player == Guid.Empty || MushroomDoses.ContainsKey(player) || dose.Operation > LastOperationId)
                        throw new InvalidDataException("Invalid or duplicate mushroom queue identity.");
                    MushroomDoses.Add(player, dose);
                }
            }
        }
    }
}
