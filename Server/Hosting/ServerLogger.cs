using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace SailwindCoop.Server
{
    internal sealed class ServerLogger : IDisposable
    {
        private readonly object _gate = new object();
        private StreamWriter _writer;

        public string LogFilePath { get; }

        public ServerLogger(string logDirectory)
        {
            LogFilePath = Path.Combine(logDirectory, "server.log");
            FileStream fs = null;
            try
            {
                Directory.CreateDirectory(logDirectory);
                fs = new FileStream(LogFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                if (fs.Length > 0)
                {
                    string prevPath = Path.Combine(logDirectory, "server.prev.log");
                    try
                    {
                        using (var prevFs = new FileStream(prevPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                        {
                            fs.Position = 0;
                            fs.CopyTo(prevFs);
                        }
                    }
                    catch { }
                    fs.SetLength(0);
                    fs.Position = 0;
                }
                _writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: false)
                {
                    AutoFlush = true,
                };
                fs = null;
            }
            catch
            {
                try { fs?.Dispose(); } catch { }
                _writer = null;
            }
        }

        public void Info(string message) => Write("INFO", Console.Out, message);
        public void Warn(string message) => Write("WARN", Console.Error, message);
        public void Error(string message) => Write("ERROR", Console.Error, message);

        private void Write(string level, TextWriter console, string message)
        {
            DateTime now = DateTime.Now;
            string timeShort = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string timeFull = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            lock (_gate)
            {
                console.WriteLine("[" + timeShort + "] [" + level + "] " + message);
                if (_writer != null)
                {
                    try { _writer.WriteLine("[" + timeFull + "] [" + level + "] " + message); } catch { }
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_writer != null)
                {
                    try { _writer.Dispose(); } catch { }
                    _writer = null;
                }
            }
        }
    }
}
