using System;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static class StatusSnapshotWriter
    {
        public static void WriteSafe(string statusFilePath, WorldServerHost host, string state, int boundPort, long uptimeSeconds, string serverModVersion)
        {
            if (string.IsNullOrWhiteSpace(statusFilePath) || host == null) return;
            string tmpPath = statusFilePath + "." + Environment.ProcessId + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(statusFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var payload = host.BuildPanelStatusObject(state, boundPort, uptimeSeconds, serverModVersion);
                string json = SimpleJson.SerializeObject(payload, pretty: true);
                File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmpPath, statusFilePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }
}
