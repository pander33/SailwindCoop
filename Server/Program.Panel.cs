using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static partial class Program
    {
        private sealed class PanelRequest
        {
            public string Path;
            public Dictionary<string, object> Body;
        }

        private static PanelRequest ReadPanelRequest(string config, string id)
        {
            if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException();
            string stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config)), "logs", "panel-rpc", id);
            var file = new FileInfo(stem + ".req.json");
            if (file.Length > 16384 || file.LastWriteTimeUtc < DateTime.UtcNow.AddSeconds(-30) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            var body = SimpleJson.ParseObject(File.ReadAllText(file.FullName, Encoding.UTF8));
            if (SimpleJson.GetInt(body, "version", 0) != 1) throw new InvalidDataException();
            return new PanelRequest { Path = stem, Body = body };
        }

        private static void PublishPanelResponse(PanelRequest request, Dictionary<string, object> response)
        {
            try
            {
                string tmp = request.Path + ".tmp";
                File.WriteAllText(tmp, SimpleJson.SerializeObject(response, false), new UTF8Encoding(false));
                File.Move(tmp, request.Path + ".res.json");
            }
            catch (Exception ex) { Console.Error.WriteLine("Panel response failed: " + ex.GetType().Name); }
        }

        private static int OfflineRpc(string config, string world, string id)
        {
            PanelRequest req = null;
            try
            {
                if (string.IsNullOrEmpty(world) || !ServerConfig.TryLoadReadOnlyFromFile(config, out var cfg, out _)) return 2;
                req = ReadPanelRequest(config, id);
                var result = WorldServerHost.OfflineVesselAdmin(world, cfg, req.Body);
                PublishPanelResponse(req, result);
                return SimpleJson.GetString(result, "error", "") == "locked" ? 3 : 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Offline panel request failed: " + ex.Message);
                if (req != null) PublishPanelResponse(req, WorldServerHost.AdminError("failed"));
                return 2;
            }
        }
    }
}
