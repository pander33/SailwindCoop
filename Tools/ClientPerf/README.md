# ClientPerf: registry and lamp diagnostics

Standalone .NET 10 console benchmark; it source-links NetRegistry, LightSync and
ShipItemRegistry. It neither needs Unity nor builds or deploys the game plugin.
Use Release, no debugger, and run variants sequentially on an idle machine:

    dotnet build Tools/ClientPerf/ClientPerf.csproj -c Release
    dotnet Tools/ClientPerf/bin/Release/net10.0/ClientPerf.dll

For the before run, use a separate temporary directory. Copy this same tool
folder into its Tools/ClientPerf subfolder and populate Net/NetRegistry.cs,
Sync/Items/LightSync.cs and Sync/Items/ShipItemRegistry.cs there from commit
5a09a18, preserving paths. Build the same project in that directory and append
--baseline to the invocation of its DLL. This flag changes the assertions, not
the workload. --quick is for correctness only, not for timing.

The project disables tiered compilation. For each size (100, 500, 1000), one
unmeasured batch warms up storage and code. Nine measured batches follow.
For registration, every batch covers one million fixed bindings; ns/unit and
B/unit are the per-batch averages per **complete pass over N bindings**, then
the median over the nine batches. The 10% variant alternates object references
for every tenth binding. Allocations are bytes on the calling thread; Gen 0
counts are process-wide per batch. These are not full registry reconciliation
or Unity frame timings.

The lamp workload simulates 3600 connected ticks at 60 Hz with active items
and no lamps. ns/unit is time per simulated tick. The benchmark counts reads
of the stub activeInHierarchy property to derive the number of real registry
scans. It also checks insertion, inactivation and reset. The stubs do not
measure Unity native calls or rendering. Verify gameplay separately with a lamp
spawn, a vessel refit, reconnect and a leader transfer before release.
