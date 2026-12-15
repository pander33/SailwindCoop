# Warm local template-cache comparison; no Unity, server, socket or remote actions.
# Prompts if your execution environment restricts temp writes. All output is built
# in a temporary directory, then removed. Pass -SanityOnly for a single small fixture.
[CmdletBinding()]
param([switch]$SanityOnly)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$temp = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path ([IO.Path]::GetTempPath())).Path)
$dir = Join-Path $temp ('swcache-' + [Guid]::NewGuid().ToString('N'))
function Write-Source([string]$name, [string]$content) {
    [IO.File]::WriteAllText((Join-Path $dir $name), $content, [Text.UTF8Encoding]::new($false))
}
function Get-SourcePart([string]$text, [string]$start, [string]$end) {
    $from = $text.IndexOf($start, [StringComparison]::Ordinal)
    if ($from -lt 0) { throw "Missing source start: $start" }
    $to = $text.IndexOf($end, $from, [StringComparison]::Ordinal)
    if ($to -lt $from) { throw "Missing source end: $end" }
    return $text.Substring($from, $to - $from)
}

Push-Location $root
try {
    if ((Resolve-Path -LiteralPath (git rev-parse --show-toplevel)).Path -ne $root) { throw 'Expected a SailwindCoop working copy.' }
    $baseline = git rev-parse --verify '5a09a18^{commit}'
    if ($LASTEXITCODE -ne 0) { throw 'Baseline 5a09a18 missing. A checkout with local history is required.' }
    $synth = 'Sync/Save/ClientBootstrapSynthesizer.cs'
    $before = git show ($baseline + ':' + $synth) | Out-String
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read baseline synthesizer.' }
    $after = Get-Content -Raw -LiteralPath $synth
    $baselineCheck = Get-SourcePart $before 'public bool HasCachedTemplate' 'public void OnHelloExtAck'
    $baselineCheck = $baselineCheck.Replace('public bool HasCachedTemplate(string sha256, out byte[] bytes)', 'public static bool HasCachedTemplate(string path, string sha256, out byte[] bytes)').Replace('string path = TemplatePathFor(sha256);', '')
    $candidateCheck = Get-SourcePart $after 'internal static bool TryReadCachedTemplate(' 'public void OnHelloExtAck'
    $sha = Get-SourcePart (Get-Content -Raw -LiteralPath 'WorldServer/Storage/CheckpointWriter.cs') 'public static string ComputeSha256Hex' 'private static string SanitizeFileName'
    $hex = Get-SourcePart (Get-Content -Raw -LiteralPath 'WorldServer/Auth/IdentityStore.cs') 'public static string ToHex' 'private static bool TryLiftX'
    $imports = 'using System; using System.IO; using System.Globalization; using System.Text; using System.Security.Cryptography;'
    Write-Output "baseline=$baseline current=$(git rev-parse HEAD)+working-tree"
    [void](New-Item $dir -ItemType Directory)
    try {
        Write-Source 'CacheBench.csproj' '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit><TieredCompilation>false</TieredCompilation></PropertyGroup></Project>'
        Write-Source 'NuGet.Config' '<configuration><packageSources><clear/></packageSources></configuration>'
        Write-Source 'Parts.cs' "$imports
internal static class CheckpointWriter { $sha }
internal static class IdentityCrypto { $hex }
internal static partial class Program {
const int MaxTemplateBytes = 128 * 1024 * 1024;
$baselineCheck
$candidateCheck
}"
        Write-Source 'Program.cs' @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

internal static partial class Program
{
    // Match old challenge + final ack vs new final ack without network/Unity.
    static byte[] Before(string path, string sha, int expected)
    {
        HasCachedTemplate(path, sha, out _);
        return HasCachedTemplate(path, sha, out var bytes) && bytes.Length == expected ? bytes : null;
    }
    static byte[] After(string path, string sha, int expected)
        => TryReadCachedTemplate(path, sha, expected, out var bytes) ? bytes : null;

    static void Check(bool ok)
    {
        if (!ok) throw new Exception("Cache decision or accepted bytes changed.");
    }

    static void Main(string[] args)
    {
        bool sanity = args.Length > 0;
        Console.WriteLine("runtime=" + Environment.Version);
        foreach (int length in sanity ? new [] { 262144 } : new [] { 1048576, 4194304 })
        {
            string path = Path.Combine(Environment.CurrentDirectory, "template.save");
            var bytes = new byte[length];
            new Random(139).NextBytes(bytes);
            string sha = CheckpointWriter.ComputeSha256Hex(bytes);
            Check(Before(path, sha, length) == null && After(path, sha, length) == null);
            File.WriteAllBytes(path, bytes);
            Check(Before(path, sha, length).SequenceEqual(bytes) && After(path, sha, length).SequenceEqual(bytes));
            Check(Before(path, sha, length + 1) == null && After(path, sha, length + 1) == null);
            bytes[0] ^= 128;
            File.WriteAllBytes(path, bytes);
            Check(Before(path, sha, length) == null && After(path, sha, length) == null);
            bytes[0] ^= 128;
            File.WriteAllBytes(path, bytes);
            Check(Before(path, sha, length).SequenceEqual(bytes) && After(path, sha, length).SequenceEqual(bytes));
            Action[] actions = { () => GC.KeepAlive(Before(path, sha, length)), () => GC.KeepAlive(After(path, sha, length)) };
            for (int i = 0; i < 2; i++) foreach (var action in actions) action();
            int repeats = sanity ? 1 : 8;
            var values = new List<(int variant, double ms, long allocated)>();
            for (int round = 0; round < (sanity ? 1 : 5); round++)
            {
                foreach (int variant in new[] { 0, 1, 1, 0 })
                {
                    Action action = actions[variant];
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    long started = Stopwatch.GetTimestamp();
                    for (int i = 0; i < repeats; i++) action();
                    double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds / repeats;
                    long b = (GC.GetAllocatedBytesForCurrentThread() - allocated) / repeats;
                    values.Add((variant, ms, b));
                }
            }
            foreach (int variant in new[] { 0, 1 })
            {
                var samples = values.Where(x => x.variant == variant).ToArray();
                double[] times = samples.Select(x => x.ms).OrderBy(x => x).ToArray();
                double p50 = (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2;
                long b = samples.Select(x => x.allocated).OrderBy(x => x).ElementAt(samples.Length / 2);
                Console.WriteLine(FormattableString.Invariant($"cache_bytes={length} variant={variant} reads={(variant == 0 ? 2 : 1)} batches={samples.Length} per_batch={repeats} p50_ms={p50:F4} min_ms={times[0]:F4} max_ms={times[^1]:F4} allocated_bytes={b} parity=pass"));
            }
            File.Delete(path);
        }
    }
}
'@

        Push-Location $dir
        try {
            dotnet build CacheBench.csproj -c Release --nologo -v:q --configfile NuGet.Config
            if ($LASTEXITCODE -ne 0) { throw 'Benchmark compilation failed.' }
            $bench = Join-Path $dir 'bin/Release/net10.0/CacheBench.dll'
            if ($SanityOnly) { dotnet $bench --dry } else { dotnet $bench }
            if ($LASTEXITCODE -ne 0) { throw 'Cache parity or benchmark execution failed.' }
        } finally { Pop-Location }
    } finally {
        $resolved = (Resolve-Path -LiteralPath $dir).Path
        if ((Split-Path -Parent $resolved) -ne $temp -or (Split-Path -Leaf $resolved) -notmatch '^swcache-[0-9a-f]{32}$' -or
            ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected temporary project path; no cleanup attempted.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
} finally { Pop-Location }

