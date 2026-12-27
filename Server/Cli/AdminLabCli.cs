using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static class AdminLabCli
    {
        internal static int Run(string[] args, string version)
        {
            try
            {
                // Entire grammar owned by this explicit launch mode. No source,
                // import, replacement, external config or bind overrides.
                bool allowBodyNoclip=args.Length>6 && args[args.Length-1]=="--allow-body-noclip";
                int end=args.Length-(allowBodyNoclip?1:0);
                if (end < 6 || (end - 6) % 2 != 0 ||
                    args[2] != "--owner" || !Guid.TryParse(args[3], out Guid owner) || owner == Guid.Empty ||
                    args[4] != "--port" || !int.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out int port))
                    throw new ArgumentException("Usage: --admin-lab <existing private parent> --owner <UUID> --port <UDP port> [--guest <UUID>]... [--allow-body-noclip]");
                var guests = new List<Guid>();
                for (int i = 6; i < end; i += 2)
                {
                    if (args[i] != "--guest" || !Guid.TryParse(args[i + 1], out Guid guest)) throw new ArgumentException("Invalid LAB guest UUID.");
                    guests.Add(guest);
                }
                var proof = AdminLabProvision.CreateFresh(args[1], owner, port, guests, allowBodyNoclip);
                Console.WriteLine("[LAB] New disposable world: " + proof.Directory);
                Console.WriteLine("[LAB] Loopback only (127.0.0.1:" + port + "); no Solo slot or source world is imported. This run cannot be reopened as an ordinary server.");
                return DedicatedServerApp.Run(new ServerCliOptions
                {
                    BaseDir = ServerCliOptions.ResolveServerBaseDirectory(),
                    WorldArg = proof.Directory, NoPause = true, LabProvision = proof
                }, version);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[LAB] Launch refused: " + ex.Message);
                return 2;
            }
        }
    }
}
