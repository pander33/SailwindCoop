# Offline bootstrap microbenchmark. Generates an isolated project from the dependency-free
# methods in 5a09a18 (0) + current checkout (1), without changing branches or building the game.
# Use: pwsh -NoProfile -File Tools/Measure-Bootstrap.ps1 [-SanityOnly]
# Requires Git history for 5a09a18, local LiteNetLib and the .NET 10 SDK/runtime or a compatible SDK.
# 5 ABBA cycles, 2 warm-ups per variant. Times exclude compression, fixture generation,
# network I/O, CRC, world deserialization and Unity; allocations are B/op on the caller thread.
[CmdletBinding()]
param([switch]$SanityOnly)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$temp = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path ([IO.Path]::GetTempPath())).Path)
$d = Join-Path $temp ('swbootstrap-' + [Guid]::NewGuid().ToString('N'))
function save([string]$name, [string]$s) {
    [IO.File]::WriteAllText((Join-Path $d $name), $s, [Text.UTF8Encoding]::new($false))
}
function src([string]$name, [string]$file) {
    if ($name -eq 'Before') {
        $out = git show ($baseline + ':' + $file)
        if ($LASTEXITCODE) { throw "Missing baseline file: $file" }
        return $out -join [Environment]::NewLine
    }
    return [IO.File]::ReadAllText((Resolve-Path $file).Path)
}
function span([string]$text, [string]$a, [string]$b) {
    $i = $text.IndexOf($a, [StringComparison]::Ordinal)
    if ($i -lt 0) { throw "Source start not found: $a" }
    $j = $text.IndexOf($b, $i, [StringComparison]::Ordinal)
    if ($j -lt $i) { throw "Source end not found: $b" }
    return $text.Substring($i,$j-$i)
}

function Invoke-BootstrapBenchmark {
$lib=[Security.SecurityElement]::Escape((Resolve-Path 'libs/LiteNetLib.dll').Path)
save 'Bench.csproj' ('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit><TieredCompilation>false</TieredCompilation></PropertyGroup><ItemGroup><Reference Include="LiteNetLib"><HintPath>'+$lib+'</HintPath></Reference></ItemGroup></Project>')
save 'NuGet.Config' '<configuration><packageSources><clear/></packageSources></configuration>'
foreach($variant in @('Before','After')){
 $buf=span (src $variant 'Sync/Save/ClientBootstrapSynthesizer.cs') 'internal sealed class JoinChunkBuffer' '// Match the P2P save ceiling'
 $wire=src $variant 'Net/Messages/BubbleMessages.cs'
 $messages=span $wire 'public sealed class JoinBootstrapChunkMsg' 'public sealed class JoinBootstrapEndMsg'
 $helper=span $wire 'internal static class BubbleWire' 'public sealed class ModCapabilityEntry'
 $compression=(src $variant 'Sync/Save/SaveCompression.cs').Replace('namespace SailwindCoop.Sync','namespace '+$variant)
 save ($variant+'Compression.cs') $compression
 $hostSrc=src $variant 'WorldServer/Auth/WorldServerHost.AuthAndJoin.cs'
 if($variant -eq 'Before'){
  $loop=span $hostSrc 'for (int c = 0; c < chunkCount; c++)' '_transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapEndMsg'
  $server='internal static void SendBootstrapChunks(IWorldServerTransport _transport, uint sessionId, byte[] packed, int chunkSize, int chunkCount) {'+$loop.Replace('session.SessionId','sessionId')+'}'
  $finish='if (!buffer.Finish(out var packed)) throw new Exception(); return packed.Length < rawLength ? SaveCompression.Unpack(packed, rawLength) : packed;'
 } else {
  $server=span $hostSrc 'internal static void SendBootstrapChunks' 'private void GateSpawnOrBeginBootstrap'
  $finish='if (!buffer.FinishPayload(rawLength,out var raw)) throw new Exception(); return raw;'
 }
 $code=@"
using System;
using System.IO;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
namespace $variant {
 $helper
 $messages
 internal static class Impl {
 const int MaxRawBytes=256*1024*1024;
 $buf
 $server
 internal static byte[] Receive(byte[][] chunks, int bytes,int rawLength) {
  var buffer=new JoinChunkBuffer();
  buffer.Begin(bytes,chunks.Length);
  for(int i=0;i<chunks.Length;i++) if(!buffer.Append(i,chunks[i])) throw new Exception();
  $finish
 }
 }
}
"@
 save ($variant+'.cs') $code
}

save 'Program.cs' @'
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
public enum MsgType: byte { JoinBootstrapChunk=206 }
public static class PeerExt { public const byte BulkStateChannel=2; }
public interface INetMessage { MsgType Type{get;} void Serialize(NetDataWriter w); }
interface IWorldServerTransport { void SendToPeer(uint id,byte channel,DeliveryMethod method,INetMessage msg); }
interface IWorldFrameTransport { void SendFrame(uint id,byte channel,DeliveryMethod method,MsgType type,NetDataWriter frame,bool firstRecipient); }
sealed class Sink: IWorldServerTransport,IWorldFrameTransport {
 public List<byte[]> Capture;
 public long Bytes;
 public void SendToPeer(uint id,byte channel,DeliveryMethod method,INetMessage msg) {
   var writer = new NetDataWriter();
   writer.Put((byte)msg.Type);
   msg.Serialize(writer);
   SendFrame(id,channel,method,msg.Type,writer,true);
 }
 public void SendFrame(uint id,byte channel,DeliveryMethod method,MsgType type,NetDataWriter frame,bool firstRecipient) {
   if(id!=37 || channel!=2 || method!=DeliveryMethod.ReliableOrdered || type!=MsgType.JoinBootstrapChunk)throw new Exception();
   Bytes+=frame.Length;
   if(Capture!=null)Capture.Add(frame.CopyData());
 }
}
class Program {
 const int C=32768;
 static void Run(string mode, Action a,Action b, int repeats, int rounds) {
  a(); b(); a(); b();
  var values = new List<(int v,double ms,long bytes)>();
  for(int j=0;j<rounds;j++) foreach(int v in new[]{0,1,1,0}) {
   var f=v==0?a:b;
   GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
   long then=GC.GetAllocatedBytesForCurrentThread();
   long start=Stopwatch.GetTimestamp();
   for(int i=0;i<repeats;i++) f();
   double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds/repeats;
   long bytes=(GC.GetAllocatedBytesForCurrentThread()-then)/repeats;
   values.Add((v,ms,bytes));
  }
  foreach(int v in new[]{0,1}) {
   var x=values.Where(k=>k.v==v).OrderBy(k=>k.ms).ToArray();
   double median=(x[(x.Length-1)/2].ms+x[x.Length/2].ms)/2;
   Console.WriteLine(FormattableString.Invariant($"{mode} {v} batches={x.Length} each={repeats} p50_ms={median:F4} min_ms={x[0].ms:F4} max_ms={x[^1].ms:F4} allocated_bytes={x.OrderBy(k=>k.bytes).ElementAt(x.Length/2).bytes}"));
  }
 }
 static void Main(string[] args) {
  bool dry=args.Length>0;
  Console.WriteLine($"runtime={Environment.Version} lite={typeof(NetDataWriter).Assembly.GetName().Version}");
  foreach(int n in dry?new[]{262144}:new[]{1024*1024,4*1024*1024}){
    var raw=new byte[n];
    new Random(139).NextBytes(raw);
    for(int i=0;i<raw.Length;i++) if(i%4!=0)raw[i]=0;
    var packed=After.SaveCompression.Pack(raw);
    var chunks=packed.Chunk(C).ToArray();
    Console.WriteLine($"raw={n} packed={packed.Length} count={chunks.Length} size={C}");
    var sink=new Sink{Capture=new()};
    void SendA()=>Before.Impl.SendBootstrapChunks(sink,37,packed,C,chunks.Length);
    void SendB()=>After.Impl.SendBootstrapChunks(sink,37,packed,C,chunks.Length);
    SendA();var orig=sink.Capture;sink.Capture=new();SendB();
    if(orig.Count!=chunks.Length || !orig.Zip(sink.Capture).All(p=>p.First.SequenceEqual(p.Second)) || orig.Count!=sink.Capture.Count) throw new Exception("frame bytes");
    sink.Capture=null;
    if(!Before.Impl.Receive(chunks,packed.Length,n).SequenceEqual(raw) || !After.Impl.Receive(chunks,packed.Length,n).SequenceEqual(raw)) throw new Exception("raw");
    Console.WriteLine($"wire={orig.Sum(p=>p.Length)} verified=true");
    Run("encode",SendA,SendB,dry?1:16,dry?1:5);
    Run("inflate",()=>GC.KeepAlive(Before.Impl.Receive(chunks,packed.Length,n)),()=>GC.KeepAlive(After.Impl.Receive(chunks,packed.Length,n)),1,dry?1:5);
  }
 }
}
'@

Push-Location $d
try {
 dotnet build Bench.csproj -c Release --nologo -v:q --configfile NuGet.Config
 if ($LASTEXITCODE -ne 0) { throw 'Benchmark compilation failed.' }
 $bench = Join-Path $d 'bin/Release/net10.0/Bench.dll'
 if ($SanityOnly) { dotnet $bench --dry } else { dotnet $bench }
 if ($LASTEXITCODE -ne 0) { throw 'Benchmark verification or execution failed.' }
} finally {Pop-Location}
}

Push-Location $root
try {
    if ((Resolve-Path -LiteralPath (git rev-parse --show-toplevel)).Path -ne $root) {
        throw 'Run this script from a complete SailwindCoop working copy.'
    }
    $baseline = git rev-parse --verify '5a09a18^{commit}'
    if ($LASTEXITCODE -ne 0) { throw 'Baseline 5a09a18 missing. A checkout with local history is required.' }
    Write-Output "baseline=$baseline current=$(git rev-parse HEAD)+working-tree"
    [void](New-Item $d -ItemType Directory)
    try {
        Invoke-BootstrapBenchmark
    } finally {
        $resolved = (Resolve-Path -LiteralPath $d).Path
        if ((Split-Path -Parent $resolved) -ne $temp -or (Split-Path -Leaf $resolved) -notmatch '^swbootstrap-[0-9a-f]{32}$' -or
            ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected temporary project path; no cleanup attempted.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
} finally { Pop-Location }
