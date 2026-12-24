using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// The public server addresses kept in <c>servers.txt</c> of the GitHub repository. Only addresses
    /// come from the file: whether a server is up, and what it runs, is asked from the server itself.
    /// </summary>
    internal static class PublicServerList
    {
        private const string ListUrl = "https://raw.githubusercontent.com/pander33/SailwindCoop/main/servers.txt";
        private const int RequestTimeoutMs = 5000;
        private const int MaxResponseChars = 16384;

        private static volatile bool _started;
        private static volatile JoinTarget[] _servers = new JoinTarget[0];

        public static JoinTarget[] Servers => _servers;

        /// <summary>Starts the single background download of the list; later calls do nothing.</summary>
        public static void StartIfEnabled(bool enabled, Action<string> log)
        {
            if (IsolatedUnityQa.FixtureBuild || !enabled || _started) return;
            _started = true;
            Task.Run(() => Load(log));
        }

        private static void Load(Action<string> log)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

                var req = (HttpWebRequest)WebRequest.Create(ListUrl);
                req.Timeout = RequestTimeoutMs;
                req.ReadWriteTimeout = RequestTimeoutMs;
                req.UserAgent = "SailwindCoop";

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var buffer = new char[MaxResponseChars];
                    int length = reader.ReadBlock(buffer, 0, buffer.Length);
                    _servers = PublicServerListFormat.Parse(new string(buffer, 0, length));
                }
            }
            catch (Exception e)
            {
                // Best effort: without the list the page shows what it found itself.
                log?.Invoke("[PublicServers] Could not load the list: " + e.Message);
            }
        }
    }
}
