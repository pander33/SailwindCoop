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
        private class CoopNet { public ClockSource Clock=new ClockSource(); }
        private readonly CoopNet _net=new CoopNet();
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
            var guest = new NetPeer();
            var anotherGuest = new NetPeer();
            int cursor=0,budget=2;
            DrainNpcBaseline(slots,slots.Length,ref cursor,ref budget,guest);
            if(cursor!=33 || budget!=0 || guest.Seen.Count!=2 || _dedicated.Seen.Count!=0 ||
               guest.Seen[0].Boats[0]!=1 || guest.Seen[1].Boats[15]!=32 || anotherGuest.Seen.Count!=0)
                throw new Exception("ready Classic peer did not receive bounded per-peer NPC baseline without reindexing its null slot");
            budget=1;
            DrainNpcBaseline(slots,slots.Length,ref cursor,ref budget,guest);
            if(cursor!=45 || guest.Seen[2].Boats[11]!=44 || guest.Seen[2].Tick!=123)
                throw new Exception("Classic tail of baseline lost entries or producer tick");
            cursor=0; budget=3;
            DrainNpcBaseline(slots,slots.Length,ref cursor,ref budget,null);
            if(_dedicated.Seen.Count!=3 || _dedicated.Seen[2].Boats[11]!=44)
                throw new Exception("Dedicated handoff did not send the full bounded authoritative snapshot");
        }
"@
Add-Type -TypeDefinition ($head + $source.Substring($from,$end-$from) + '}}')
[VanillaNpcBaselineProbe]::Run()
Write-Output 'PASS Classic per-peer and Dedicated handoff reliable NPC baseline drain without broadcast side effects'
