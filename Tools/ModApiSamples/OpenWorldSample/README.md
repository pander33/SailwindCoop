# Open World Sample

A BepInEx 5 client sample using only the source bridge. The elected client records the latest world day. `StartItemTimer(itemId, hours)` saves a timer on one network item; a reloaded observer computes its remaining duration from elapsed game hours. `VisitCurrentBoat()` records a visit on the boat the player stands on, only when that client simulates it. Call these public methods from an interaction or your development console; the sample does not change Sailwind's input bindings. `TryReadTimer` and `TryReadBoatVisits` expose the local projection. `ObservePlace` and `ClosePlace` show the lifetime of a place interest.

Build: `dotnet build OpenWorldSample.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"`. Copy only `OpenWorldSample.dll` to a test game's plugins. No installation happens on build. Use a Co-op runtime exposing `HasOpenWorldScopes`; on an older runtime or without Co-op the sample disables itself cleanly.

This stage exercises scoped state. It deliberately does not implement a local house purchase, virtual wallet or item exchange: those need the negotiated atomic world-operation endpoint. A source build is not live two-group acceptance.
