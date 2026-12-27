# Physical admin flight (LAB pilot)

This is the existing first-person player, not the spectator camera. In a disposable Dedicated LAB, use **Esc → Co-op → Admin tools → Fly body (LAB)**. Start standing still on solid shore, with empty hands and no current boat, interaction, recovery or relocation. A second eligible player must remain in the same active bubble. If you lead it, explicitly choose **Transfer leadership**, wait for the real handover, then preview and confirm **Fly with collisions**.

Controls: WASD, Space/Ctrl for altitude; 6 m/s normally, Shift 15, Shift+Alt 30. Home or Esc returns to the departure anchor. A grant lasts at most 60s and stays within 72m of its departure point (36m above). Moving decks/sea, VR, inter-bubble travel, Embedded and LIVE are not available. No invisible body, invulnerability, global physics overrides or in-air save. Noclip additionally needs its own operator permission at LAB launch and separate confirmation; it never comes with an ordinary flight.

The AWB1 presentation offer `body.presentation` is per joined connection, not a permission grant. Every bubble member must support it. Only a scoped pilot may send the tagged WORLD-only projection. Unleased and stale flight frames are never passed to the normal player reducer, and the receiving leader does not record a flight as boat activity. The saved support, simulation route, physics authority and grant are independent. If the role, join, scope, capability or grant is lost, the operator returns; if no safe landing is available, the private link cannot continue from airborne coordinates. Reconnect starts from the saved support.

Offline:
- `dotnet run --project Tools/WorldServerSmoke -c Release -- --only="Admin body flight"`
- Build Full and Thunderstore, then `dotnet run --project Tools/AdminBodyFlightSmoke -c Release -- "<Sailwind>/Sailwind_Data/Managed" bin/Full/SailwindCoop.dll bin/Thunderstore/SailwindCoop.dll`.

The Cecil checks inspect the installed game API and built DLLs; they are not a playtest. Before distributing, in two isolated Unity clients qualify body and avatar movement on a real pier, wall collision both modes, loss of a peer, movement while handing off leadership, return at a blocked point, disconnect/scene change and restored character after reconnect. Do not use the normal installation or a real Solo save for this acceptance.
