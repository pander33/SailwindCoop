#if !THUNDERSTORE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Full-edition helper that packs live client diagnostics and log files into a bounded ZIP archive
    /// off the Unity main thread for player-submitted admin help tickets.
    /// </summary>
    internal static class SupportLogCollector
    {
        internal sealed class BundleResult
        {
            internal byte[] ZipBytes;
            internal byte[] Sha256;
            internal int FileCount;
            internal string Error = "";
        }

        private sealed class SourceSpec
        {
            internal string EntryName;
            internal string FullPath;
            internal int MaxBytes;
        }

        private sealed class IncludedInfo
        {
            internal string Name;
            internal long OriginalBytes;
            internal int IncludedBytes;
            internal bool Truncated;
        }

        internal static void CollectAsync(CoopBehaviour coop, Action<BundleResult> onCompleted)
        {
            // Capture Unity/game state and paths on the main thread before touching disk off-thread.
            string liveReport = "";
            try { liveReport = CoopReport.Build(coop); }
            catch (Exception ex) { liveReport = "CoopReport failed: " + ex.Message; }

            string bepInExRoot = "";
            try { bepInExRoot = BepInEx.Paths.BepInExRootPath ?? ""; } catch { }

            string persistentDir = "";
            try { persistentDir = Application.persistentDataPath ?? ""; } catch { }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                BundleResult result = BuildBundle(liveReport, bepInExRoot, persistentDir);
                try { onCompleted?.Invoke(result); } catch { }
            });
        }

        internal static BundleResult BuildBundle(string liveReport, string bepInExRoot, string persistentDir)
        {
            try
            {
                // Progressive tail caps so the final compressed archive always fits under MaxBundleBytes.
                var profiles = new[]
                {
                    new[] { 4 * 1024 * 1024, 1 * 1024 * 1024, 2 * 1024 * 1024, 1 * 1024 * 1024 },
                    new[] { 1536 * 1024, 384 * 1024, 768 * 1024, 256 * 1024 },
                    new[] { 512 * 1024, 0, 256 * 1024, 0 },
                    new[] { 192 * 1024, 0, 0, 0 },
                };

                byte[] bestZip = null;
                int bestCount = 0;

                for (int p = 0; p < profiles.Length; p++)
                {
                    int[] caps = profiles[p];
                    var sources = new List<SourceSpec>();
                    if (!string.IsNullOrEmpty(bepInExRoot))
                    {
                        if (caps[0] > 0)
                            sources.Add(new SourceSpec { EntryName = "BepInEx-LogOutput.log", FullPath = Path.Combine(bepInExRoot, "LogOutput.log"), MaxBytes = caps[0] });
                        if (caps[1] > 0)
                            sources.Add(new SourceSpec { EntryName = "BepInEx-LogOutput.log.1", FullPath = Path.Combine(bepInExRoot, "LogOutput.log.1"), MaxBytes = caps[1] });
                    }
                    if (!string.IsNullOrEmpty(persistentDir))
                    {
                        if (caps[2] > 0)
                            sources.Add(new SourceSpec { EntryName = "Unity-Player.log", FullPath = Path.Combine(persistentDir, "Player.log"), MaxBytes = caps[2] });
                        if (caps[3] > 0)
                            sources.Add(new SourceSpec { EntryName = "Unity-Player-prev.log", FullPath = Path.Combine(persistentDir, "Player-prev.log"), MaxBytes = caps[3] });
                    }

                    byte[] zip = PackArchive(liveReport ?? "", sources, out int fileCount);
                    if (zip != null && zip.Length > 0 && zip.Length <= SupportReportWire.MaxBundleBytes)
                    {
                        bestZip = zip;
                        bestCount = fileCount;
                        break;
                    }
                }

                if (bestZip == null)
                {
                    // Last-resort fallback: just coop-report.txt truncated if necessary.
                    string clipped = liveReport ?? "";
                    if (clipped.Length > 512 * 1024) clipped = clipped.Substring(clipped.Length - 512 * 1024);
                    bestZip = PackArchive(clipped, new List<SourceSpec>(), out bestCount);
                }

                if (bestZip == null || bestZip.Length == 0 || bestZip.Length > SupportReportWire.MaxBundleBytes)
                    return new BundleResult { Error = "Could not compress logs within size limit." };

                byte[] hash;
                using (var sha = SHA256.Create())
                    hash = sha.ComputeHash(bestZip);

                return new BundleResult
                {
                    ZipBytes = bestZip,
                    Sha256 = hash,
                    FileCount = bestCount,
                };
            }
            catch (Exception ex)
            {
                return new BundleResult { Error = ex.Message ?? "Log packing failed." };
            }
        }

        private static byte[] PackArchive(string liveReport, List<SourceSpec> sources, out int fileCount)
        {
            var included = new List<IncludedInfo>();
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    byte[] reportBytes = new UTF8Encoding(false).GetBytes(liveReport ?? "");
                    WriteEntry(zip, "coop-report.txt", reportBytes);
                    included.Add(new IncludedInfo
                    {
                        Name = "coop-report.txt",
                        OriginalBytes = reportBytes.Length,
                        IncludedBytes = reportBytes.Length,
                        Truncated = false,
                    });

                    for (int i = 0; i < sources.Count; i++)
                    {
                        SourceSpec spec = sources[i];
                        if (string.IsNullOrEmpty(spec.FullPath)) continue;
                        if (!TryReadTailBytes(spec.FullPath, spec.MaxBytes, out byte[] data, out long originalLen, out bool truncated))
                            continue;
                        WriteEntry(zip, spec.EntryName, data);
                        included.Add(new IncludedInfo
                        {
                            Name = spec.EntryName,
                            OriginalBytes = originalLen,
                            IncludedBytes = data.Length,
                            Truncated = truncated,
                        });
                    }

                    byte[] manifestBytes = new UTF8Encoding(false).GetBytes(BuildManifestJson(included));
                    WriteEntry(zip, "manifest.json", manifestBytes);
                }

                fileCount = included.Count;
                return ms.ToArray();
            }
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
            using (Stream s = entry.Open())
                s.Write(bytes, 0, bytes.Length);
        }

        private static bool TryReadTailBytes(string path, int maxBytes, out byte[] result, out long originalLength, out bool truncated)
        {
            result = null;
            originalLength = 0;
            truncated = false;
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return false;

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    originalLength = fs.Length;
                    if (originalLength <= 0) return false;

                    int toRead;
                    if (originalLength > maxBytes)
                    {
                        truncated = true;
                        fs.Seek(originalLength - maxBytes, SeekOrigin.Begin);
                        toRead = maxBytes;
                    }
                    else
                    {
                        toRead = (int)originalLength;
                    }

                    byte[] buf = new byte[toRead];
                    int offset = 0;
                    while (offset < toRead)
                    {
                        int n = fs.Read(buf, offset, toRead - offset);
                        if (n <= 0) break;
                        offset += n;
                    }
                    if (offset <= 0) return false;
                    if (offset != buf.Length) Array.Resize(ref buf, offset);

                    if (truncated)
                    {
                        // Align start to the next newline so the first line is not cut mid-UTF8 sequence.
                        int nl = Array.IndexOf(buf, (byte)'\n');
                        if (nl >= 0 && nl + 1 < buf.Length && nl < 4096)
                        {
                            byte[] aligned = new byte[buf.Length - (nl + 1)];
                            Buffer.BlockCopy(buf, nl + 1, aligned, 0, aligned.Length);
                            buf = aligned;
                        }
                        byte[] header = new UTF8Encoding(false).GetBytes(
                            "[truncated: showing last " + buf.Length + " of " + originalLength + " bytes]\n");
                        byte[] combined = new byte[header.Length + buf.Length];
                        Buffer.BlockCopy(header, 0, combined, 0, header.Length);
                        Buffer.BlockCopy(buf, 0, combined, header.Length, buf.Length);
                        buf = combined;
                    }

                    result = buf;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string BuildManifestJson(List<IncludedInfo> items)
        {
            var sb = new StringBuilder(512);
            sb.Append("{\"generatedUtc\":\"")
              .Append(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))
              .Append("\",\"modVersion\":\"")
              .Append(EscapeJson(Plugin.Version))
              .Append("\",\"edition\":\"")
              .Append(EscapeJson(Plugin.Edition))
              .Append("\",\"files\":[");
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                IncludedInfo f = items[i];
                sb.Append("{\"name\":\"").Append(EscapeJson(f.Name))
                  .Append("\",\"originalBytes\":").Append(f.OriginalBytes.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"includedBytes\":").Append(f.IncludedBytes.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"truncated\":").Append(f.Truncated ? "true" : "false")
                  .Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
#endif
