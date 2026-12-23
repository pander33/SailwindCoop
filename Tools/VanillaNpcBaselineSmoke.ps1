# Run the production reliable baseline drain against in-memory NPC save slots.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Get-Content -Raw (Join-Path $root 'Sync/Boats/NpcBoatSync.cs')
$from = $source.IndexOf('private void DrainNpcBaseline(', [StringComparison]::Ordinal)
$end = $source.IndexOf('private void CollectActorPositions(', $from, [StringComparison]::Ordinal)
if ($from -lt 0 -or $end -lt 0) { throw 'Could not find the production baseline drain.' }
$head = @"
using System;
using System.Collections.Generic;
public enum DeliveryMethod { ReliableOrdered, Unreliable }
public class NPCBoatController { }
public class NetPeer {
    public readonly List<NpcBoatStateMsg> Seen = new List<NpcBoatStateMsg>();
    public void Send(NpcBoatStateMsg msg, DeliveryMethod method) {
        if (method != DeliveryMethod.ReliableOrdered) throw new Exception("NPC baseline lost reliable ordering");
        Seen.Add(msg);
    }
}
public class NpcBoatStateMsg {
    public const int MaxPerPacket=16;
    public long Tick;
    public int[] Boats;
}
public static class VanillaNpcBaselineProbe {
    public static void Run() => new Fixture().Run();
    public class Fixture {
        private class ClockSource { public long ServerTick=123; }
        private readonly ClockSource _clock=new ClockSource();
        private readonly List<int> _batch=new List<int>();
        private readonly NetPeer _dedicated=new NetPeer();
        private int Capture(int index,NPCBoatController obj,bool remember=true) {
            if (obj==null || remember) throw new Exception("baseline compaction or broadcast change epoch mutated");
            return index;
        }
        private void PublishNpcState(NpcBoatStateMsg msg,DeliveryMethod method) => _dedicated.Send(msg,method);
        public void Run() {
            var slots = new NPCBoatController[45];
            for(int i=1;i<slots.Length;i++) slots[i]=new NPCBoatController();
            int cursor=0,budget=2;
            DrainNpcBaseline(slots,slots.Length,ref cursor,ref budget);
            if(cursor!=33 || budget!=0 || _dedicated.Seen.Count!=2 ||
               _dedicated.Seen[0].Boats[0]!=1 || _dedicated.Seen[1].Boats[15]!=32)
                throw new Exception("the baseline is not bounded per tick or reindexed its null slot");
            budget=1;
            DrainNpcBaseline(slots,slots.Length,ref cursor,ref budget);
            if(cursor!=45 || _dedicated.Seen.Count!=3 || _dedicated.Seen[2].Boats[11]!=44 || _dedicated.Seen[2].Tick!=123)
                throw new Exception("the tail of the baseline lost entries or its producer tick");
        }
"@
Add-Type -TypeDefinition ($head + $source.Substring($from,$end-$from) + '}}')
[VanillaNpcBaselineProbe]::Run()
Write-Output 'PASS reliable NPC baseline drain in bounded batches without broadcast side effects'
