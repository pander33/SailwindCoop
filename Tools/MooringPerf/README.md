# MooringPerf

Offline .NET 10 console benchmark for the fallback branch of client vessel
checkpoint capture. No Unity, server, network or game deployment required.

- dotnet build Tools/MooringPerf/MooringPerf.csproj -c Release
- dotnet Tools/MooringPerf/bin/Release/net10.0/MooringPerf.dll --baseline
- dotnet Tools/MooringPerf/bin/Release/net10.0/MooringPerf.dll

Both modes are in the same artifact. Baseline is the original fallback
algorithm: find all docks and scan for the first spring match for each fallback.
The candidate source-links DockSpringLookup from the client. A stub models the
allocation of the managed scene result array, not the native lookup or cost of
a frame. Fallbacks not needed (one of the direct lookups succeeded) do not call
this helper at all. The benchmark validates first-match semantics, missing
keys and fresh bindings on subsequent captures.

Each combination of dock count and fallback count warms up before nine runs
of 600 captures. Output reports time/allocation per capture and scene queries.
Use --quick for correctness/compile checks, not timing.
