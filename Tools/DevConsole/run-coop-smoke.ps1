param(
    [int]$HostPort = 7778,
    [int]$ClientPort = 7779,
    [string]$SailwindDir = "D:\SteamLibrary\steamapps\common\Sailwind",
    [switch]$CheckClient,
    [switch]$ExercisePauseAndSit,
    [string]$PluginDllPath = "",
    [string]$DevConsoleDllPath = "",
    [switch]$CompileCheckOnly,
    [switch]$ExerciseBoats,
    [switch]$ExerciseItems,
    [switch]$ExercisePlayersAndAudio,
    [switch]$ExerciseEconomy,
    [switch]$ExerciseAll
)

$ErrorActionPreference = 'Stop'

if ($ExerciseAll) {
    $ExercisePauseAndSit = $true
    $ExerciseBoats = $true
    $ExerciseItems = $true
    $ExercisePlayersAndAudio = $true
    $ExerciseEconomy = $true
}

# Every probe reads the WorldServer session through these locals. "Host" and "Client" below mean
# the bubble leader and a follower: the first copy leads, the second one follows.
$SessionLocals = @'
var session = c.Dedicated;
bool live = (bool)Dev.Get(c, "IsDedicatedPlaying");
var authority = Dev.Get(c, "Authority");
bool leading = live && authority != null && (bool)Dev.Get(authority, "HasBubbleAssignment") && (bool)Dev.Get(authority, "IsBubbleLeader");
bool following = live && !leading;
uint myNetId = session != null ? session.AssignedNetId : 0u;
var online = session != null && session.LatestCrewRoster != null
    ? session.LatestCrewRoster.OnlinePlayers.Where(p => p.NetId != 0u).Select(p => p.NetId).OrderBy(id => id).ToList()
    : new List<uint>();
// A leader also keeps far hulls of other bubbles in its list; a follower tracks only this bubble.
Func<ushort, bool> inBubble = i => (bool)Dev.Call(Dev.Type("SessionGateway"), "IsDedicatedBubbleBoat", i);
Func<IEnumerable<ushort>, string> csv = ids => string.Join(",", ids.OrderBy(i => i).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray());
string bubbleBoats = csv(BoatLocator.FindBoats().Where(b => b != null).Select(b => BoatLocator.IndexOf(b)).Where(inBubble));
string trackedBoats = c.Boats == null ? "" : csv(((IDictionary)Dev.Get(c.Boats, following ? "_clientBoats" : "_hostBoats")).Keys.Cast<ushort>());
'@

$Snippets = [ordered]@{
    SessionProbe = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
if (!string.IsNullOrEmpty(PatchHealth.Blocker)) throw new Exception("PatchHealth blocker: " + PatchHealth.Blocker);
if (!string.IsNullOrEmpty(PatchHealth.FaultedSets)) throw new Exception("PatchHealth faulted sets: " + PatchHealth.FaultedSets);

var clock = (NetClock)Dev.Get(c, "SessionClock");
if (live)
{
    if (!clock.HasSample) throw new Exception("NetClock.HasSample is false in a live session");
    if (double.IsNaN(clock.OffsetMs) || double.IsInfinity(clock.OffsetMs))
        throw new Exception("Invalid NetClock.OffsetMs: " + clock.OffsetMs);

    if (NetTrafficStats.TotalSentPackets <= 0 || NetTrafficStats.TotalRecvPackets <= 0)
        throw new Exception("Expected non-zero NetTrafficStats in connected session (tx=" +
            NetTrafficStats.TotalSentPackets + ", rx=" + NetTrafficStats.TotalRecvPackets + ")");
}

int itemCount = -1;
if (c.Items != null)
{
    var col = Dev.Get(c.Items, "_items") as ICollection;
    if (col != null) itemCount = col.Count;
}
int boatCount = c.Boats != null ? c.Boats.BoatCount : -1;
int foundBoatCount = BoatLocator.FindBoats().Count;
bool worldPaused = (bool)Dev.Get(c, "WorldGameplayPaused");
bool anySuspended = (bool)Dev.Call(typeof(ShipyardSync), "AnySuspended");
bool clientIsSlaving = following && c.Boats != null && c.Boats.IsSlaving;

string rosterSig = string.Join(",", online.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray());
int otherPlayers = online.Count(id => id != myNetId);
string state = live ? "Connected" : session != null ? session.State.ToString() : "None";
string role = leading ? "Leader" : following ? "Follower" : "None";

Dev.Print("role=" + role + " state=" + state + " others=" + otherPlayers +
          " offsetMs=" + clock.OffsetMs.ToString("0.0", CultureInfo.InvariantCulture) +
          " playing=" + GameState.playing + " paused=" + worldPaused + " items=" + itemCount +
          " boats=" + boatCount + "/" + foundBoatCount +
          " txPkts=" + NetTrafficStats.TotalSentPackets + " rxPkts=" + NetTrafficStats.TotalRecvPackets);
Dev.Print("roster=" + (rosterSig.Length > 0 ? rosterSig : "<empty>") + " patchHealth=" + PatchHealth.Summary);
if (!string.IsNullOrEmpty(PatchHealth.ProblemDetails)) Dev.Print("patchProblems=" + PatchHealth.ProblemDetails);

return new Dictionary<string, object>
{
    { "state", state },
    { "role", role },
    { "peerCount", otherPlayers },
    { "itemCount", itemCount },
    { "boatCount", boatCount },
    { "foundBoatCount", foundBoatCount },
    { "bubbleBoats", bubbleBoats },
    { "trackedBoats", trackedBoats },
    { "worldPaused", worldPaused },
    { "anySuspended", anySuspended },
    { "clientIsSlaving", clientIsSlaving },
    { "playing", GameState.playing },
    { "rosterSig", rosterSig },
    { "patchSummary", PatchHealth.Summary },
    { "hasSample", clock.HasSample },
    { "offsetMs", clock.OffsetMs }
};
'@

    PauseAndSitExercise = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
bool canPause = (bool)Dev.Get(c, "CanUseWorldPause");
bool wasManual = (bool)Dev.Get(c.Pause, "Manual");
bool pauseChecked = false;
if (canPause && leading)
{
    try
    {
        Dev.Call(c.Pause, "SetManual", true);
        bool paused = (bool)Dev.Get(c, "WorldGameplayPaused");
        if (!paused) throw new Exception("WorldGameplayPaused did not become true after SetManual(true)");
        pauseChecked = true;
    }
    finally
    {
        Dev.Call(c.Pause, "SetManual", wasManual);
        bool restored = (bool)Dev.Get(c.Pause, "Manual");
        if (restored != wasManual) throw new Exception("Pause.Manual did not restore to " + wasManual);
    }
}
bool sitChecked = false;
bool handsBusy = false;
foreach (var gp in Dev.All<GoPointer>())
{
    if (gp == null) continue;
    if (gp.GetHeldItem() != null || Dev.Get(gp, "clickedButton") != null || Dev.Get(gp, "stickyClickedButton") != null)
    {
        handsBusy = true;
        break;
    }
}
bool wasSitting = c.Sit != null && c.Sit.Sitting;
var cam = c.Players != null ? Dev.Call(c.Players, "PickRenderCamera") as Camera : null;
bool emoteAllowed = (bool)Dev.Call(typeof(PlayerSit), "EmoteAllowed");
bool detachedCam = false;
try { detachedCam = BoatCamera.on || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen; }
catch { }
bool controlActive = Refs.ovrController != null && Refs.ovrController.enabled && Refs.charController != null && !detachedCam;
if (c.Sit != null && !wasSitting && !handsBusy && cam != null && emoteAllowed && controlActive && c.Sit.CanSitNow())
{
    Transform ctrl = Refs.charController.transform;
    Transform prevBoat = GameState.currentBoat;
    var emb = Dev.Call(c.Sit, "Embarker") as PlayerEmbarkerNew;
    var embark = emb != null ? Dev.Get(emb, "currentBoat") as EmbarkBoat : null;
    bool onBoatFrame = prevBoat != null && ctrl.parent != null &&
                       embark != null && embark.worldBoat == prevBoat && embark.walkCol == ctrl.parent &&
                       (emb == null || (Dev.Get<bool>(emb, "embarked") &&
                        (emb.playerObserver == null || emb.playerObserver.parent == prevBoat)));
    bool onWorldFrame = prevBoat == null && ctrl.parent != null &&
                        (emb == null || (!Dev.Get<bool>(emb, "embarked") &&
                         (emb.shiftingWorld == null || ctrl.parent == emb.shiftingWorld) &&
                         (emb.playerObserver == null || emb.playerObserver.parent == ctrl.parent)));
    bool frameConsistent = prevBoat != null ? onBoatFrame : onWorldFrame;
    if (frameConsistent)
    {
        Quaternion prevCamLocalRot = cam.transform.localRotation;
        try
        {
            Vector3 physicsUp = onBoatFrame ? embark.walkCol.up : Vector3.up;
            Vector3 renderUp = onBoatFrame ? prevBoat.up : Vector3.up;
            float feetOffset = (float)Dev.Call(typeof(PlayerSit), "MeasureFeetOffset", Refs.charController, ctrl);
            Vector3 feetPhysics = ctrl.position - physicsUp * feetOffset;
            Vector3 feetPos = onBoatFrame
                ? prevBoat.TransformPoint(embark.walkCol.InverseTransformPoint(feetPhysics))
                : feetPhysics;
            Vector3 toFeet = feetPos - cam.transform.position;
            Vector3 aimDir = toFeet.sqrMagnitude > 1e-4f ? toFeet.normalized : -renderUp;
            Vector3 aimUp = Mathf.Abs(Vector3.Dot(aimDir, cam.transform.forward)) > 0.98f ? cam.transform.up : cam.transform.forward;
            cam.transform.rotation = Quaternion.LookRotation(aimDir, aimUp);
            Transform curPhysFrame = onBoatFrame ? embark.walkCol : null;
            object[] gazeArgs = new object[] { ctrl, physicsUp, onBoatFrame, curPhysFrame, prevBoat, Vector3.zero };
            Ray renderRay = (Ray)Dev.Call(typeof(PlayerSit), "GetRenderGazeRay", gazeArgs);
            Vector3 fallbackFwdRender = (Vector3)gazeArgs[5];
            int frameCount = (int)Dev.Call(typeof(PlayerSit), "CollectCandidateFrames",
                emb, renderRay.origin, onBoatFrame, curPhysFrame, prevBoat);
            int chosen = -1;
            try
            {
                var candFrames = (Array)Dev.Get(typeof(PlayerSit), "CandidateFrames");
                bool[] hasSeat = new bool[frameCount];
                float[] lookDist = new float[frameCount];
                float[] blockerDist = new float[frameCount];
                for (int i = 0; i < frameCount; i++)
                {
                    object cf = candFrames.GetValue(i);
                    bool cfOnBoat = Dev.Get<bool>(cf, "OnBoat");
                    Transform cfPhys = Dev.Get(cf, "PhysicsFrame") as Transform;
                    Transform cfRender = Dev.Get(cf, "RenderFrame") as Transform;
                    object[] mapArgs = new object[]
                    {
                        renderRay, feetPos, fallbackFwdRender, cfOnBoat, cfPhys, cfRender,
                        default(Ray), Vector3.zero, Vector3.zero, Vector3.zero
                    };
                    Dev.Call(typeof(PlayerSit), "MapRayAndFeetToFrame", mapArgs);
                    object[] probeArgs = new object[]
                    {
                        (Ray)mapArgs[6], (Vector3)mapArgs[7], (Vector3)mapArgs[8],
                        Refs.charController, ctrl, cfOnBoat, cfPhys, cfRender,
                        Vector3.zero, null, 0f, 0f
                    };
                    hasSeat[i] = (bool)Dev.Call(typeof(PlayerSit), "ProbeGazeSeatInFrame", probeArgs);
                    lookDist[i] = (float)probeArgs[10];
                    blockerDist[i] = (float)probeArgs[11];
                }
                chosen = SitGeometry.ChooseBestCrossFrameCandidate(frameCount, hasSeat, lookDist, blockerDist);
            }
            finally
            {
                Dev.Call(typeof(PlayerSit), "ClearCandidateScratch", frameCount);
            }
            if (chosen <= 0)
                sitChecked = c.Sit.TrySit();
        }
        finally
        {
            cam.transform.localRotation = prevCamLocalRot;
            if (c.Sit.Sitting) c.Sit.StandUp();
            if (c.Sit.Sitting != wasSitting) throw new Exception("PlayerSit.Sitting did not restore after StandUp");
            if (GameState.currentBoat != prevBoat) throw new Exception("PlayerSit unexpectedly changed GameState.currentBoat");
        }
    }
}
Dev.Print("pauseChecked=" + pauseChecked + " sitChecked=" + sitChecked + " handsBusy=" + handsBusy +
          " sittingAfter=" + (c.Sit != null && c.Sit.Sitting));
return new Dictionary<string, object>
{
    { "pauseChecked", pauseChecked },
    { "sitChecked", sitChecked },
    { "handsBusy", handsBusy },
    { "sittingAfter", c.Sit != null && c.Sit.Sitting }
};
'@

    BoatsProbe = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
if (c.Boats == null) throw new Exception("BoatSync missing");

bool worldPaused = (bool)Dev.Get(c, "WorldGameplayPaused");
bool anySuspended = (bool)Dev.Call(typeof(ShipyardSync), "AnySuspended");

if (following)
{
    if (!worldPaused && !anySuspended && c.Boats.BoatCount > 0 && !c.Boats.IsSlaving)
        throw new Exception("Client has " + c.Boats.BoatCount + " boat(s) while live but BoatSync.IsSlaving is false");
    var clientBoats = Dev.Get<IDictionary>(c.Boats, "_clientBoats");
    foreach (DictionaryEntry de in clientBoats)
    {
        ushort boatIdx = (ushort)de.Key;
        if ((bool)Dev.Call(typeof(ShipyardSync), "Suspended", boatIdx)) continue;
        object cb = de.Value;
        bool engaged = Dev.Get<bool>(cb, "Engaged");
        if (!engaged) continue;
        bool ownsBody = Dev.Get<bool>(cb, "OwnsBody");
        var rb = Dev.Get(cb, "Rb") as Rigidbody;
        if (ownsBody && rb != null && !rb.isKinematic)
            throw new Exception("Client boat #" + boatIdx + " rigidbody is not kinematic while slaved");
        var switcher = Dev.Get(cb, "PhysSwitcher") as Component;
        if (ownsBody && switcher != null)
        {
            var beh = switcher as Behaviour;
            bool disabled = beh != null && !beh.enabled;
            object pausedObj;
            bool paused = Dev.TryGet(switcher, "paused", out pausedObj) && pausedObj is bool && (bool)pausedObj;
            if (!disabled && !paused)
                throw new Exception("Client boat #" + boatIdx + " BoatPhysicsSwitcher is neither disabled nor paused");
        }
    }
}

var owned = BoatLocator.FindBoats();
if (!worldPaused && !anySuspended && leading && c.Boats.BoatCount != owned.Count)
    throw new Exception("Host BoatSync.BoatCount (" + c.Boats.BoatCount + ") != BoatLocator.FindBoats().Count (" + owned.Count + ")");
if (c.Boats.BoatCount > owned.Count)
    throw new Exception("BoatSync.BoatCount (" + c.Boats.BoatCount + ") > BoatLocator.FindBoats().Count (" + owned.Count + ")");

var sorted = new List<KeyValuePair<ushort, Transform>>();
for (int i = 0; i < owned.Count; i++)
{
    var b = owned[i];
    if (b == null) continue;
    ushort boatIndex = BoatLocator.IndexOf(b);
    if (!inBubble(boatIndex)) continue; // nothing here drives it, so its state may differ
    sorted.Add(new KeyValuePair<ushort, Transform>(boatIndex, b));
}
sorted.Sort((a, b) => a.Key.CompareTo(b.Key));

var records = new List<string>(sorted.Count);
for (int i = 0; i < sorted.Count; i++)
{
    ushort idx = sorted[i].Key;
    Transform boat = sorted[i].Value;

    object ctrlFleet = c.Controls != null ? Dev.Get(c.Controls, "_fleet") : null;
    object ctrlCtx = ctrlFleet != null ? Dev.Call(ctrlFleet, "Get", idx) : c.Controls;
    var ropes = ctrlCtx != null ? Dev.Get<RopeController[]>(ctrlCtx, "_ropes") : null;
    var nodes = ctrlCtx != null ? Dev.Get(ctrlCtx, "_nodes") as Array : null;
    int nodeCount = nodes != null ? nodes.Length : 0;
    var wheels = ctrlCtx != null ? Dev.Get<GPButtonSteeringWheel[]>(ctrlCtx, "_wheels") : null;
    if (following && ctrlCtx != null)
    {
        var savedList = Dev.Get(ctrlCtx, "_kinematicSaved") as IList;
        if (savedList != null)
        {
            for (int k = 0; k < savedList.Count; k++)
            {
                var body = Dev.Get(savedList[k], "Body") as Rigidbody;
                if (body != null && !body.isKinematic)
                    throw new Exception("Client hinge rigidbody on boat #" + idx + " is not kinematic");
            }
        }
    }

    var ropeLens = new List<string>();
    if (ropes != null)
    {
        for (int r = 0; r < ropes.Length; r++)
            ropeLens.Add((ropes[r] != null ? ropes[r].currentLength : 0f).ToString("F4", CultureInfo.InvariantCulture));
    }
    var wheelInputs = new List<string>();
    var wheelLocks = new List<string>();
    if (wheels != null)
    {
        for (int w = 0; w < wheels.Length; w++)
        {
            var wheel = wheels[w];
            wheelInputs.Add((wheel != null ? wheel.currentInput : 0f).ToString("F4", CultureInfo.InvariantCulture));
            bool locked = wheel != null && (bool)Dev.Call(typeof(ControlsSync), "Locked", wheel);
            wheelLocks.Add(locked ? "1" : "0");
        }
    }

    object ancFleet = c.Anchor != null ? Dev.Get(c.Anchor, "_fleet") : null;
    object ancCtx = ancFleet != null ? Dev.Call(ancFleet, "Get", idx) : c.Anchor;
    var anc = ancCtx != null ? Dev.Get(ancCtx, "_anchor") as Anchor : null;
    bool hasAnchor = anc != null;
    bool anchorSet = hasAnchor && anc.IsSet();

    object moorFleet = c.Mooring != null ? Dev.Get(c.Mooring, "_fleet") : null;
    object moorCtx = moorFleet != null ? Dev.Call(moorFleet, "Get", idx) : c.Mooring;
    var bm = moorCtx != null ? Dev.Get(moorCtx, "_bm") as BoatMooringRopes : null;
    int moorTotal = bm != null && bm.ropes != null ? bm.ropes.Length : 0;
    int moorMoored = 0;
    if (bm != null && bm.ropes != null)
    {
        for (int m = 0; m < bm.ropes.Length; m++)
            if (bm.ropes[m] != null && bm.ropes[m].IsMoored()) moorMoored++;
    }

    object dmgFleet = c.Damage != null ? Dev.Get(c.Damage, "_fleet") : null;
    object dmgCtx = dmgFleet != null ? Dev.Call(dmgFleet, "Get", idx) : c.Damage;
    var dmg = dmgCtx != null ? Dev.Get(dmgCtx, "_damage") as BoatDamage : null;
    bool hasDmg = dmg != null;
    float water = hasDmg ? dmg.waterLevel : 0f;
    float hull = hasDmg ? dmg.hullDamage : 0f;
    float oakum = hasDmg ? dmg.oakum : 0f;
    if (float.IsNaN(water) || float.IsInfinity(water) ||
        float.IsNaN(hull) || float.IsInfinity(hull) ||
        float.IsNaN(oakum) || float.IsInfinity(oakum))
        throw new Exception("Non-finite BoatDamage values on boat #" + idx);

    bool boatSuspended = (bool)Dev.Call(typeof(ShipyardSync), "Suspended", idx);
    bool heldControl = ctrlCtx != null && Dev.Call(ctrlCtx, "HeldButton") != null;
    string cleanName = (boat.name ?? "").Replace("|", "_").Replace("\n", " ").Replace("\r", "");
    records.Add(
        idx + "|" +
        cleanName + "|" +
        nodeCount + "|" +
        string.Join(",", ropeLens.ToArray()) + "|" +
        string.Join(",", wheelInputs.ToArray()) + "|" +
        string.Join(",", wheelLocks.ToArray()) + "|" +
        (hasAnchor ? "1" : "0") + "|" +
        (anchorSet ? "1" : "0") + "|" +
        moorTotal + "|" +
        moorMoored + "|" +
        (hasDmg ? "1" : "0") + "|" +
        water.ToString("F4", CultureInfo.InvariantCulture) + "|" +
        hull.ToString("F4", CultureInfo.InvariantCulture) + "|" +
        oakum.ToString("F2", CultureInfo.InvariantCulture) + "|" +
        (boatSuspended ? "1" : "0") + "|" +
        (heldControl ? "1" : "0"));
}

Dev.Print("boatCount=" + c.Boats.BoatCount + " found=" + owned.Count + " isSlaving=" + c.Boats.IsSlaving +
          " paused=" + worldPaused + " anySuspended=" + anySuspended + " records=" + records.Count);
return new Dictionary<string, object>
{
    { "boatCount", c.Boats.BoatCount },
    { "foundBoatCount", owned.Count },
    { "bubbleBoats", bubbleBoats },
    { "trackedBoats", trackedBoats },
    { "isSlaving", c.Boats.IsSlaving },
    { "worldPaused", worldPaused },
    { "anySuspended", anySuspended },
    { "records", string.Join("\n", records.ToArray()) }
};
'@

    ItemsAndBeltsProbe = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
if (c.Items == null || c.Belts == null || c.Players == null)
    throw new Exception("Items, Belts, or Players sync missing");

var itemsList = Dev.Get<IList>(c.Items, "_items");
var byItem = Dev.Get<IDictionary>(c.Items, "_byItem");
var byId = Dev.Get<IDictionary>(c.Items, "_byInstanceId");
if (itemsList.Count != byItem.Count || itemsList.Count != byId.Count)
    throw new Exception("ItemSync map mismatch: _items=" + itemsList.Count + " _byItem=" + byItem.Count + " _byInstanceId=" + byId.Count);

var localClaimed = Dev.Get(c.Items, "_localClaimed") as HashSet<int>;
var hostIdsSet = Dev.Get(c.Items, "_hostIds") as HashSet<int>;
bool baselineReady = Dev.Get<bool>(c.Items, "_baselineReady");
var pendingBelt = Dev.Get(c.Items, "_pendingBeltWithdrawals") as HashSet<ShipItem>;
var pendingHeld = Dev.Get(c.Items, "_pendingHeldItem") as ShipItem;
var pendingStates = Dev.Get(c.Items, "_pendingStates") as IDictionary;
var pendingSpawns = Dev.Get(c.Items, "_pendingSpawns") as IDictionary;
var pendingClientItems = Dev.Get(c.Items, "_pendingClientItems");
var localHeld = Dev.Get(c.Items, "_localHeld") as IDictionary;
int pendingCount = pendingSpawns != null ? pendingSpawns.Count : 0;

var cachedSet = Dev.Call(typeof(ItemSync), "CachedLocalItemIds") as HashSet<int>;
var cachedIds = cachedSet != null ? new List<int>(cachedSet) : new List<int>();
cachedIds.Sort();

var sharedIds = new List<int>(byId.Count);
var beltIds = new List<int>(); // a player's own belt: others see it through PlayerBelt, never as a world item
var inFlightClientIds = new List<int>();
int puppetChecked = 0;
foreach (DictionaryEntry de in byId)
{
    int id = (int)de.Key;
    if (id == 0) throw new Exception("ItemSync._byInstanceId contains instanceId=0");
    object entry = de.Value;
    if (entry == null) throw new Exception("ItemSync._byInstanceId has null entry for id=" + id);
    var item = Dev.Get(entry, "Item") as ShipItem;
    if (item == null) throw new Exception("ItemSync._byInstanceId has destroyed/null ShipItem for id=" + id);
    int entryId = Dev.Get<int>(entry, "InstanceId");
    if (entryId != id) throw new Exception("ItemEntry.InstanceId mismatch: key=" + id + " entry=" + entryId);

    if (following)
    {
        bool isPuppet = (bool)Dev.Call(c.Items, "IsRemotePuppetItem", item);
        bool puppetApplied = Dev.Get<bool>(entry, "PuppetApplied");
        uint holder = Dev.Get<uint>(entry, "HolderNetId");
        int invSlot = Dev.Get<int>(entry, "InventorySlot");
        if (isPuppet && puppetApplied && item.gameObject.activeInHierarchy && holder == 0 && invSlot < 0)
        {
            var irb = item.GetItemRigidbody();
            if (irb != null && !irb.inStove && irb.GetCurrentBox() == null && irb.GetCurrentInventorySlot() == null)
            {
                var body = irb.GetBody();
                if (body != null)
                {
                    puppetChecked++;
                    if (!body.isKinematic)
                        throw new Exception("Client loose puppet id=" + id + " ('" + item.name + "') proxy is not kinematic");
                }
            }
        }
    }

    if (Dev.Get<int>(entry, "InventorySlot") >= 0) beltIds.Add(id);
    else if (localClaimed == null || !localClaimed.Contains(id))
    {
        sharedIds.Add(id);
        if (following && (hostIdsSet == null || !hostIdsSet.Contains(id)))
        {
            bool itemInFlight =
                (pendingSpawns != null && pendingSpawns.Contains(id)) ||
                (pendingStates != null && pendingStates.Contains(id)) ||
                (pendingBelt != null && pendingBelt.Contains(item)) ||
                (pendingClientItems != null && (bool)Dev.Call(pendingClientItems, "Contains", item)) ||
                (bool)Dev.Call(c.Items, "IsOperationCreated", item) ||
                item == pendingHeld ||
                item.held != null ||
                (localHeld != null && localHeld.Contains(item));
            if (itemInFlight) inFlightClientIds.Add(id);
        }
    }
}
sharedIds.Sort();
beltIds.Sort();
inFlightClientIds.Sort();

var views = Dev.Get<IDictionary>(c.Belts, "_views");
var rosterIds = new HashSet<uint>(online);
var readyPeers = online.Where(id => id != myNetId).ToList();

var viewIds = new List<uint>();
foreach (DictionaryEntry de in views)
{
    uint netId = (uint)de.Key;
    if (netId == 0 || netId == myNetId)
        throw new Exception("PlayerBelt._views contains invalid NetId=" + netId);
    if (rosterIds.Count > 0 && !rosterIds.Contains(netId))
        throw new Exception("PlayerBelt._views contains non-roster NetId=" + netId);

    var avatarGo = Dev.Call(c.Players, "RemoteAvatarObject", netId) as GameObject;
    var rootGo = Dev.Get(de.Value, "Root") as GameObject;
    if (avatarGo != null && rootGo != null && rootGo.transform.parent != avatarGo.transform)
        throw new Exception("PlayerBelt view Root parent mismatch for NetId=" + netId);

    viewIds.Add(netId);
}
viewIds.Sort();

var sentPrefabs = Dev.Get<int[]>(c.Belts, "_sentPrefabs");
bool hasLocalBeltItems = false;
if (sentPrefabs != null)
{
    for (int i = 0; i < sentPrefabs.Length; i++)
        if (sentPrefabs[i] > 0) { hasLocalBeltItems = true; break; }
}
bool sentOnce = Dev.Get<bool>(c.Belts, "_sentOnce");

Dev.Print("items=" + itemsList.Count + " shared=" + sharedIds.Count + " ownBelt=" + beltIds.Count + " cached=" + cachedIds.Count +
          " baselineReady=" + baselineReady + " inFlightClientIds=" + inFlightClientIds.Count +
          " puppetProxiesChecked=" + puppetChecked + " beltViews=" + viewIds.Count +
          " sentOnce=" + sentOnce + " localBeltItems=" + hasLocalBeltItems);

return new Dictionary<string, object>
{
    { "totalCount", itemsList.Count },
    { "sharedCount", sharedIds.Count },
    { "sharedIds", string.Join(",", sharedIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) },
    { "beltIds", string.Join(",", beltIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) },
    { "cachedIds", string.Join(",", cachedIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) },
    { "inFlightClientIds", string.Join(",", inFlightClientIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) },
    { "baselineReady", baselineReady },
    { "pendingSpawns", pendingCount },
    { "puppetChecked", puppetChecked },
    { "viewIds", string.Join(",", viewIds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) },
    { "readyPeers", string.Join(",", readyPeers.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) },
    { "hasLocalBeltItems", hasLocalBeltItems },
    { "sentOnce", sentOnce },
    { "myNetId", myNetId },
    { "timeScaleZero", Time.timeScale == 0f }
};
'@

    PlayersAudioVoiceProbe = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
if (c.Players == null) throw new Exception("PlayerSync missing");

// Players online elsewhere on the map have no avatar here, so this is only an upper limit.
int maxPossibleRemotes = online.Count(id => id != myNetId);
if (c.Players.RemoteCount > maxPossibleRemotes)
    throw new Exception("RemoteCount (" + c.Players.RemoteCount + ") exceeds remote roster members (" + maxPossibleRemotes + ")");
var npcRetry = Dev.Get(c.Players, "_npcRetryAt") as ICollection;
bool rebuildPending = npcRetry != null && npcRetry.Count > 0;

var cam = Dev.Call(c.Players, "PickRenderCamera") as Camera;
var remotes = Dev.Get<IDictionary>(c.Players, "_remotes");
int avatarsChecked = 0;
int occChecked = 0;
foreach (DictionaryEntry de in remotes)
{
    uint netId = (uint)de.Key;
    object av = de.Value;
    var go = Dev.Get(av, "Go") as GameObject;
    bool waiting = Dev.Get<bool>(av, "WaitingForFirstPose");
    if (go != null && !waiting)
    {
        avatarsChecked++;
        if (cam != null && (cam.cullingMask & (1 << go.layer)) == 0)
            throw new Exception("Remote avatar NetId=" + netId + " layer " + go.layer + " culled by camera");

        var renderers = go.GetComponentsInChildren<Renderer>(true);
        if (renderers == null || renderers.Length == 0)
            throw new Exception("Remote avatar NetId=" + netId + " has 0 renderers");
        int visible = 0;
        for (int i = 0; i < renderers.Length; i++)
        {
            var r = renderers[i];
            if (r != null && r.enabled && r.gameObject.activeInHierarchy)
            {
                visible++;
                if (cam != null && (cam.cullingMask & (1 << r.gameObject.layer)) == 0)
                    throw new Exception("Remote avatar NetId=" + netId + " renderer '" + r.name + "' on culled layer " + r.gameObject.layer);
            }
        }
        if (visible == 0)
            throw new Exception("Remote avatar NetId=" + netId + " has 0 active enabled renderers");
    }

    object tracker = Dev.Get(av, "AudioOcclusion");
    float occVal = Dev.Get<float>(tracker, "Value");
    float occGain = Dev.Get<float>(tracker, "Gain");
    if (float.IsNaN(occVal) || float.IsInfinity(occVal) || occVal < 0f || occVal > 1f)
        throw new Exception("Invalid WorldAudioOcclusion.Tracker.Value for NetId=" + netId + ": " + occVal);
    if (float.IsNaN(occGain) || float.IsInfinity(occGain) || occGain < 0f || occGain > 1f)
        throw new Exception("Invalid WorldAudioOcclusion.Tracker.Gain for NetId=" + netId + ": " + occGain);
    occChecked++;
}

var voiceState = (PatchHealthState)Dev.Call(typeof(PatchHealth), "StateOf", "VoiceChat");
if (voiceState == PatchHealthState.Failed)
    throw new Exception("PatchHealth VoiceChat state is Failed");

object voice = Dev.Get(c, "Voice");
if (voice == null) throw new Exception("CoopBehaviour.Voice is null");
bool codecReady = Dev.Get<bool>(voice, "CodecReady");
if (!codecReady) throw new Exception("VoiceSync.CodecReady is false: " + Dev.Get(voice, "StatusError"));
object worker = Dev.Get(voice, "_worker");
if (worker == null) throw new Exception("VoiceSync._worker is null");
string encErr = Dev.Get(worker, "EncoderError") as string;
if (!string.IsNullOrEmpty(encErr)) throw new Exception("VoiceWorker EncoderError: " + encErr);
object faultObj;
if (Dev.TryGet(worker, "Faulted", out faultObj) && faultObj is bool && (bool)faultObj)
    throw new Exception("VoiceWorker faulted");

Dev.Print("remotes=" + c.Players.RemoteCount + " avatarsChecked=" + avatarsChecked +
          " occChecked=" + occChecked + " voicePatch=" + voiceState + " codecReady=" + codecReady);

return new Dictionary<string, object>
{
    { "remoteCount", c.Players.RemoteCount },
    { "maxPossibleRemotes", maxPossibleRemotes },
    { "rebuildPending", rebuildPending },
    { "avatarsChecked", avatarsChecked },
    { "occChecked", occChecked },
    { "voicePatch", voiceState.ToString() },
    { "codecReady", codecReady }
};
'@

    EconomyProbe = @'
var c = CoopBehaviour.Instance;
if (c == null) throw new Exception("CoopBehaviour missing");
if (c.Missions == null || c.Wallet == null)
    throw new Exception("MissionSync or WalletSync missing");

bool postalSupported = c.Authority.IsBubbleLeader
    ? PostalExpansionCompat.SyncEnabled
    : Dev.Get<bool>(typeof(PostalExpansionCompat), "GuestBoard");

var missions = PlayerMissions.missions;
int activeMissions = 0;
int nonPostalMissions = 0;
var mParts = new List<string>();
var nonPostalParts = new List<string>();
if (missions != null)
{
    for (int i = 0; i < missions.Length && i < 5; i++)
    {
        var m = missions[i];
        if (m == null) continue;
        activeMissions++;
        var d = m.PrepareSaveData();
        string sigPart = i + ":" + d.missionIndex + ":" + d.originPort + ":" + d.destinationPort + ":" +
                         d.goodPrefabIndex + ":" + d.goodCount + ":" + d.deliveredGoods;
        mParts.Add(sigPart);
        bool isPostal = false;
        if (PostalExpansionCompat.SyncEnabled)
        {
            byte pKind;
            string pLetterId;
            PostalExpansionCompat.Describe(m, out pKind, out pLetterId);
            isPostal = pKind != PostalExpansionCompat.KindNone;
        }
        if (!isPostal)
        {
            nonPostalMissions++;
            nonPostalParts.Add(sigPart);
        }
    }
}
string missionSig = string.Join("|", mParts.ToArray());
string nonPostalSig = string.Join("|", nonPostalParts.ToArray());

bool shared = c.Wallet.Shared;
bool walletReady = WalletSync.Ready;
int currencyCount = WalletSync.CurrencyCount;
var pendingCol = Dev.Get(c.Wallet, "_dedicatedPending") as ICollection;
var cargoTrades = Dev.Get(typeof(CoopProfile), "CargoTrades");
var cargoPending = cargoTrades != null ? Dev.Get(cargoTrades, "Pending") as ICollection : null;
int pendingCount = (pendingCol != null ? pendingCol.Count : 0) + (cargoPending != null ? cargoPending.Count : 0);
var balParts = new List<string>(currencyCount);
for (int i = 0; i < currencyCount; i++)
    balParts.Add(WalletSync.Balance(i).ToString(CultureInfo.InvariantCulture));
string balances = string.Join(",", balParts.ToArray());

Dev.Print("activeMissions=" + activeMissions + " nonPostal=" + nonPostalMissions + " postalSupported=" + postalSupported +
          " walletShared=" + shared + " walletReady=" + walletReady + " pending=" + pendingCount + " balances=" + balances);

return new Dictionary<string, object>
{
    { "activeMissions", activeMissions },
    { "nonPostalMissions", nonPostalMissions },
    { "missionSig", missionSig },
    { "nonPostalSig", nonPostalSig },
    { "postalSupported", postalSupported },
    { "shared", shared },
    { "walletReady", walletReady },
    { "currencyCount", currencyCount },
    { "pendingCount", pendingCount },
    { "balances", balances }
};
'@
}
$missing = 'if (c == null) throw new Exception("CoopBehaviour missing");'
foreach ($name in @($Snippets.Keys)) { $Snippets[$name] = $Snippets[$name].Replace($missing, "$missing`n$SessionLocals") }

$script:CachedCscPath = $null
$script:CachedCompilerRefs = $null
$script:CachedSnippetBytes = @{}
$script:SmokeRunId = [Guid]::NewGuid().ToString("N").Substring(0, 8)

function Get-CscPath {
    if ($script:CachedCscPath) { return $script:CachedCscPath }
    $sdkRoot = (& dotnet --list-sdks | Select-Object -Last 1) -replace '^([^ ]+) \[(.*)\]$', '$2\$1'
    $csc = Join-Path $sdkRoot "Roslyn\bincore\csc.dll"
    if (-not (Test-Path $csc)) { throw "csc.dll not found at $csc" }
    $script:CachedCscPath = $csc
    return $csc
}

function Resolve-ExistingPath([string]$Candidate, [string[]]$RelativeBases, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Candidate)) { return $null }
    if (Test-Path $Candidate) { return (Resolve-Path $Candidate).Path }
    if (-not [IO.Path]::IsPathRooted($Candidate)) {
        foreach ($base in $RelativeBases) {
            $joined = Join-Path $base $Candidate
            if (Test-Path $joined) { return (Resolve-Path $joined).Path }
        }
    }
    throw "$Label not found at '$Candidate'"
}

function Get-DevCompilerRefs {
    if ($script:CachedCompilerRefs) { return $script:CachedCompilerRefs }
    $refs = @()
    $managedDir = Join-Path $SailwindDir "Sailwind_Data\Managed"
    if (-not (Test-Path $managedDir)) { throw "Managed dir not found at $managedDir" }
    Get-ChildItem (Join-Path $managedDir "*.dll") | ForEach-Object { $refs += "-r:`"$($_.FullName)`"" }

    $bepInEx = Join-Path $SailwindDir "BepInEx\core\BepInEx.dll"
    if (-not (Test-Path $bepInEx)) { throw "BepInEx.dll not found at $bepInEx" }
    $refs += "-r:`"$bepInEx`""

    $repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $repoPluginCandidates = @(
        (Join-Path $repoRoot "bin\Full\SailwindCoop.dll"),
        (Join-Path $repoRoot "bin\Release\SailwindCoop.dll"),
        (Join-Path $repoRoot "bin\Thunderstore\SailwindCoop.dll")
    )
    $installedPlugin = Join-Path $SailwindDir "BepInEx\plugins\SailwindCoop\SailwindCoop.dll"
    $pluginCandidates = if ($CompileCheckOnly) { $repoPluginCandidates + @($installedPlugin) } else { @($installedPlugin) + $repoPluginCandidates }
    $resolvedPlugin = if (-not [string]::IsNullOrWhiteSpace($PluginDllPath)) {
        Resolve-ExistingPath $PluginDllPath @((Get-Location).Path, $repoRoot, $PSScriptRoot) "SailwindCoop.dll"
    } else {
        $pluginCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $resolvedPlugin -or -not (Test-Path $resolvedPlugin)) {
        throw "SailwindCoop.dll not found in SailwindDir or repo bin\Full|Release|Thunderstore"
    }
    $refs += "-r:`"$resolvedPlugin`""

    $pluginFolder = Split-Path $resolvedPlugin -Parent
    $liteNetCandidates = @(
        (Join-Path $pluginFolder "LiteNetLib.dll"),
        (Join-Path $SailwindDir "BepInEx\plugins\SailwindCoop\LiteNetLib.dll"),
        (Join-Path $repoRoot "libs\LiteNetLib.dll")
    )
    $resolvedLiteNet = $liteNetCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($resolvedLiteNet) { $refs += "-r:`"$resolvedLiteNet`"" }

    $repoDevConsoleCandidates = @(
        (Join-Path $repoRoot "bin\DevConsole\SailwindCoopDevConsole.dll"),
        (Join-Path $PSScriptRoot "bin\DevConsole\SailwindCoopDevConsole.dll"),
        (Join-Path $PSScriptRoot "bin\Release\SailwindCoopDevConsole.dll")
    )
    $installedDevConsole = Join-Path $SailwindDir "BepInEx\plugins\SailwindCoopDevConsole\SailwindCoopDevConsole.dll"
    $devConsoleCandidates = if ($CompileCheckOnly) { $repoDevConsoleCandidates + @($installedDevConsole) } else { @($installedDevConsole) + $repoDevConsoleCandidates }
    $resolvedDevConsole = if (-not [string]::IsNullOrWhiteSpace($DevConsoleDllPath)) {
        Resolve-ExistingPath $DevConsoleDllPath @((Get-Location).Path, $PSScriptRoot, $repoRoot) "SailwindCoopDevConsole.dll"
    } else {
        $devConsoleCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $resolvedDevConsole -or -not (Test-Path $resolvedDevConsole)) {
        throw "SailwindCoopDevConsole.dll not found in SailwindDir or repo bin\DevConsole|Tools\DevConsole\bin\Release"
    }
    $refs += "-r:`"$resolvedDevConsole`""

    $script:CachedCompilerRefs = $refs
    return $refs
}

function Compile-DevSnippet([string]$SnippetName, [string]$Code, [string]$CsPath, [string]$DllPath, [string]$CscPath, [string]$RspPath) {
    $trimmed = $Code.TrimEnd()
    $hasTopLevelReturn = $trimmed -match '(^|[;\}])\s*return\b[^;]*;\s*$'
    $body = if ($hasTopLevelReturn) { $trimmed } elseif ($trimmed.Contains(';')) { "$trimmed`r`nreturn null;" } else { "return (object)($trimmed);" }
    $src = @"
using System; using System.Collections; using System.Globalization; using System.Linq; using System.Collections.Generic; using UnityEngine;
using SailwindCoop; using SailwindCoop.Net; using SailwindCoop.Sync; using SailwindCoop.Runtime;
using SailwindCoop.DevConsole;
public static class Snippet { public static object Run() {
$body
} }
"@
    [IO.File]::WriteAllText($CsPath, $src, [Text.UTF8Encoding]::new($false))
    $compileOut = & dotnet $CscPath -nologo -noconfig -nostdlib+ -target:library -debug- -utf8output -preferreduilang:en-US -nowarn:CS0162,CS1701,CS1702 "-out:$DllPath" "@$RspPath" $CsPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Snippet '$SnippetName' compilation failed:`n" + ($compileOut -join "`n"))
    }
}

if ($CompileCheckOnly) {
    # Manual evidence fixture only: never query a game automatically as part of the smoke run.
    $Snippets['ReadEoRentalSign'] = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'acceptance/read-eo-rental-sign.cs.txt'))
    $csc = Get-CscPath
    $refs = Get-DevCompilerRefs
    $work = Join-Path ([IO.Path]::GetTempPath()) ("coop-smoke-compile-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $work | Out-Null
    try {
        $rspPath = Join-Path $work "refs.rsp"
        [IO.File]::WriteAllLines($rspPath, $refs, [Text.UTF8Encoding]::new($false))
        $passed = 0
        $failures = @()
        foreach ($entry in $Snippets.GetEnumerator()) {
            $csPath = Join-Path $work ($entry.Key + ".cs")
            $dllPath = Join-Path $work ($entry.Key + ".dll")
            try {
                Compile-DevSnippet -SnippetName $entry.Key -Code $entry.Value -CsPath $csPath -DllPath $dllPath -CscPath $csc -RspPath $rspPath
                $passed++
                Write-Host ("PASS compile " + $entry.Key)
            } catch {
                $failures += $_.Exception.Message
                Write-Host ("FAIL compile " + $entry.Key + ": " + $_.Exception.Message)
            }
        }
        if ($failures.Count -gt 0) {
            throw ("DevConsole snippet compile check FAILED (" + $failures.Count + " of " + $Snippets.Count + " failed)")
        }
        Write-Host ("DevConsole snippet compile check PASSED (" + $passed + "/" + $Snippets.Count + " snippets).")
    } finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
    exit 0
}

function Invoke-DevStatus([int]$Port) {
    try {
        return Invoke-RestMethod -Uri "http://127.0.0.1:$Port/status" -TimeoutSec 5
    } catch {
        throw "DevConsole is not reachable on http://127.0.0.1:$Port/status ($($_.Exception.Message))"
    }
}

function Invoke-DevSnippet([int]$Port, [string]$SnippetName, [string]$Code, [switch]$NoCache) {
    [byte[]]$bytes = $null
    if (-not $NoCache -and $script:CachedSnippetBytes.ContainsKey($SnippetName)) {
        $bytes = [byte[]]$script:CachedSnippetBytes[$SnippetName]
    } else {
        $csc = Get-CscPath
        $refs = Get-DevCompilerRefs
        $work = Join-Path ([IO.Path]::GetTempPath()) ("coop-smoke-" + [Guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $work | Out-Null
        try {
            $suffix = if ($NoCache) { [Guid]::NewGuid().ToString("N").Substring(0, 8) } else { $script:SmokeRunId }
            $asmStem = "smoke_" + $SnippetName + "_" + $suffix
            $csPath = Join-Path $work ($asmStem + ".cs")
            $dllPath = Join-Path $work ($asmStem + ".dll")
            $rspPath = Join-Path $work "refs.rsp"
            [IO.File]::WriteAllLines($rspPath, $refs, [Text.UTF8Encoding]::new($false))
            Compile-DevSnippet -SnippetName $SnippetName -Code $Code -CsPath $csPath -DllPath $dllPath -CscPath $csc -RspPath $rspPath
            [byte[]]$compiled = [IO.File]::ReadAllBytes($dllPath)
            if (-not $NoCache) {
                $script:CachedSnippetBytes[$SnippetName] = $compiled
            }
            $bytes = $compiled
        } finally {
            Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    $res = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/run" -Method Post `
        -Headers @{ "X-DevConsole" = "1" } -ContentType "application/octet-stream" -Body $bytes -TimeoutSec 30
    if (-not $res.ok) {
        throw "DevConsole snippet '$SnippetName' error on port ${Port}: $($res.error)"
    }
    return $res
}

function Write-SnippetOut($Result) {
    if ($Result.out) {
        foreach ($line in @($Result.out -split "`r?`n")) {
            if (-not [string]::IsNullOrEmpty($line)) { Write-Host ("  " + $line) }
        }
    }
}

# Both copies share one bubble: the same hulls belong to it, and each copy tracks every one of them.
function Assert-BubbleBoats([string]$Label, $HostProbe, $ClientProbe, [bool]$Settled) {
    $problems = @()
    if ($HostProbe.bubbleBoats -ne $ClientProbe.bubbleBoats) {
        $problems += "bubble boats differ (host=$($HostProbe.bubbleBoats), client=$($ClientProbe.bubbleBoats))"
    }
    foreach ($probe in @(@("host", $HostProbe), @("client", $ClientProbe))) {
        $tracked = @("$($probe[1].trackedBoats)" -split ",")
        $missing = @("$($probe[1].bubbleBoats)" -split "," | Where-Object { $_ -and $_ -notin $tracked })
        if ($missing.Count) { $problems += "$($probe[0]) does not track $($missing -join ",")" }
    }
    if (-not $problems.Count) { return }
    if ($Settled) { throw "${Label}: $($problems -join "; ")" }
    Write-Warning "${Label}, while paused/suspended/unslaved: $($problems -join "; ")."
}

function Compare-FloatArray([string]$Label, [string]$HostCsv, [string]$ClientCsv, [double]$Tolerance, [switch]$WarnOnly) {
    $hArr = @(if (-not [string]::IsNullOrEmpty($HostCsv)) { $HostCsv -split ',' })
    $cArr = @(if (-not [string]::IsNullOrEmpty($ClientCsv)) { $ClientCsv -split ',' })
    if ($hArr.Count -ne $cArr.Count) {
        throw "$Label count mismatch (host=$($hArr.Count), client=$($cArr.Count))"
    }
    for ($i = 0; $i -lt $hArr.Count; $i++) {
        $hv = [double]::Parse($hArr[$i], [Globalization.CultureInfo]::InvariantCulture)
        $cv = [double]::Parse($cArr[$i], [Globalization.CultureInfo]::InvariantCulture)
        if ([Math]::Abs($hv - $cv) -gt $Tolerance) {
            if ($WarnOnly) {
                Write-Warning "$Label[$i] shifted during active control input (host=$hv, client=$cv, tol=$Tolerance)"
            } else {
                throw "$Label[$i] mismatch (host=$hv, client=$cv, tol=$Tolerance)"
            }
        }
    }
}

function Parse-BoatRecord([string]$Line) {
    $p = @($Line -split '\|', 16)
    if ($p.Count -lt 16) {
        throw "Malformed boat record '$Line' (expected 16 fields, got $($p.Count))"
    }
    return @{
        Index = [int]$p[0]
        Name = $p[1]
        NodeCount = [int]$p[2]
        RopeLens = $p[3]
        WheelInputs = $p[4]
        WheelLocks = $p[5]
        HasAnchor = ($p[6] -eq '1')
        AnchorSet = ($p[7] -eq '1')
        MoorTotal = [int]$p[8]
        MoorMoored = [int]$p[9]
        HasDamage = ($p[10] -eq '1')
        WaterLevel = [double]::Parse($p[11], [Globalization.CultureInfo]::InvariantCulture)
        HullDamage = [double]::Parse($p[12], [Globalization.CultureInfo]::InvariantCulture)
        Oakum = [double]::Parse($p[13], [Globalization.CultureInfo]::InvariantCulture)
        Suspended = ($p[14] -eq '1')
        HeldControl = ($p[15] -eq '1')
    }
}

function Read-SharedText([string]$Path) {
    $fs = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        $sr = [IO.StreamReader]::new($fs, [Text.Encoding]::UTF8, $true)
        try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
    } finally {
        $fs.Dispose()
    }
}

Write-Host "Checking DevConsole on host port $HostPort..."
$status = Invoke-DevStatus $HostPort
Write-Host ("Host status: " + ($status | ConvertTo-Json -Compress))

$hostRes = Invoke-DevSnippet $HostPort "SessionProbe" $Snippets["SessionProbe"]
$hostSession = $hostRes.value
Write-Host ("Host SessionProbe OK: state=$($hostSession.state) role=$($hostSession.role) peers=$($hostSession.peerCount) boats=$($hostSession.boatCount) items=$($hostSession.itemCount)")
Write-SnippetOut $hostRes

$clientStatus = $null
$clientSession = $null
if ($CheckClient) {
    Write-Host "Checking DevConsole on client port $ClientPort..."
    $clientStatus = Invoke-DevStatus $ClientPort
    Write-Host ("Client status: " + ($clientStatus | ConvertTo-Json -Compress))
    $clientRes = Invoke-DevSnippet $ClientPort "SessionProbe" $Snippets["SessionProbe"]
    $clientSession = $clientRes.value
    Write-Host ("Client SessionProbe OK: state=$($clientSession.state) role=$($clientSession.role) peers=$($clientSession.peerCount) boats=$($clientSession.boatCount) items=$($clientSession.itemCount)")
    Write-SnippetOut $clientRes

    if ($hostSession.state -eq 'Connected' -and $clientSession.state -eq 'Connected') {
        if ([int]$hostSession.peerCount -lt 1) {
            throw "Connected host session reported < 1 peers (host=$($hostSession.peerCount))"
        }
        if ([int]$clientSession.peerCount -lt 1) {
            throw "Connected client session reported < 1 peers (client=$($clientSession.peerCount))"
        }
        if ($hostSession.rosterSig -ne $clientSession.rosterSig) {
            throw "Roster readiness mismatch (host='$($hostSession.rosterSig)', client='$($clientSession.rosterSig)')"
        }
        if ($hostSession.playing -and $clientSession.playing) {
            if ([int]$hostSession.foundBoatCount -ne [int]$clientSession.foundBoatCount) {
                throw "BoatLocator count mismatch in connected session (host=$($hostSession.foundBoatCount), client=$($clientSession.foundBoatCount))"
            }
            Assert-BubbleBoats "Connected session" $hostSession $clientSession `
                (-not $hostSession.worldPaused -and -not $hostSession.anySuspended -and $clientSession.clientIsSlaving)
            if ([int]$hostSession.itemCount -ne [int]$clientSession.itemCount) {
                Write-Warning "Item count differs between host ($($hostSession.itemCount)) and client ($($clientSession.itemCount)) — inspect guest-only or unspawned items if unexpected."
            }
        }
    }
}

$hostLive = ($hostSession.state -eq 'Connected' -and $hostSession.playing)
$bothLive = ($hostLive -and $CheckClient -and $clientSession -ne $null -and $clientSession.state -eq 'Connected' -and $clientSession.playing)

if ($ExerciseBoats) {
    if (-not $hostLive) {
        Write-Warning "Skipping BoatsProbe: host is not Connected and playing."
    } else {
        $hbRes = Invoke-DevSnippet $HostPort "BoatsProbe" $Snippets["BoatsProbe"]
        $hb = $hbRes.value
        Write-Host ("Host BoatsProbe OK: boats=$($hb.boatCount)/$($hb.foundBoatCount)")
        Write-SnippetOut $hbRes

        if ($bothLive) {
            $cbRes = Invoke-DevSnippet $ClientPort "BoatsProbe" $Snippets["BoatsProbe"]
            $cb = $cbRes.value
            Write-Host ("Client BoatsProbe OK: boats=$($cb.boatCount)/$($cb.foundBoatCount) isSlaving=$($cb.isSlaving)")
            Write-SnippetOut $cbRes

            if ([int]$hb.foundBoatCount -ne [int]$cb.foundBoatCount) {
                throw "BoatsProbe BoatLocator count mismatch (host=$($hb.foundBoatCount), client=$($cb.foundBoatCount))"
            }
            Assert-BubbleBoats "BoatsProbe" $hb $cb (-not $hb.worldPaused -and -not $hb.anySuspended -and $cb.isSlaving)
            $hRows = @(if (-not [string]::IsNullOrEmpty($hb.records)) { $hb.records -split "`n" })
            $cRows = @(if (-not [string]::IsNullOrEmpty($cb.records)) { $cb.records -split "`n" })
            if ($hRows.Count -ne $cRows.Count) {
                throw "Boat record count mismatch (host=$($hRows.Count), client=$($cRows.Count))"
            }
            for ($i = 0; $i -lt $hRows.Count; $i++) {
                $hRec = Parse-BoatRecord $hRows[$i]
                $cRec = Parse-BoatRecord $cRows[$i]
                if ($hRec.Index -ne $cRec.Index -or $hRec.Name -ne $cRec.Name) {
                    throw "Boat identity mismatch at slot $i (host=#$($hRec.Index) '$($hRec.Name)', client=#$($cRec.Index) '$($cRec.Name)')"
                }
                if ($hRec.NodeCount -ne $cRec.NodeCount) {
                    throw "Boat #$($hRec.Index) hinge node count mismatch (host=$($hRec.NodeCount), client=$($cRec.NodeCount))"
                }
                if (-not ($hRec.Suspended -or $cRec.Suspended)) {
                    $activeCtrl = ($hRec.HeldControl -or $cRec.HeldControl)
                    Compare-FloatArray "Boat #$($hRec.Index) rope lengths" $hRec.RopeLens $cRec.RopeLens 0.08 -WarnOnly:$activeCtrl
                    Compare-FloatArray "Boat #$($hRec.Index) wheel inputs" $hRec.WheelInputs $cRec.WheelInputs 0.15 -WarnOnly:$activeCtrl
                    if ($hRec.WheelLocks -ne $cRec.WheelLocks) {
                        throw "Boat #$($hRec.Index) wheel locks mismatch (host='$($hRec.WheelLocks)', client='$($cRec.WheelLocks)')"
                    }
                }
                if ($hRec.HasAnchor -ne $cRec.HasAnchor -or $hRec.AnchorSet -ne $cRec.AnchorSet) {
                    throw "Boat #$($hRec.Index) anchor state mismatch (host=$($hRec.HasAnchor)/$($hRec.AnchorSet), client=$($cRec.HasAnchor)/$($cRec.AnchorSet))"
                }
                if ($hRec.MoorTotal -ne $cRec.MoorTotal -or $hRec.MoorMoored -ne $cRec.MoorMoored) {
                    throw "Boat #$($hRec.Index) mooring mismatch (host=$($hRec.MoorMoored)/$($hRec.MoorTotal), client=$($cRec.MoorMoored)/$($cRec.MoorTotal))"
                }
                if ($hRec.HasDamage -ne $cRec.HasDamage) {
                    throw "Boat #$($hRec.Index) BoatDamage presence mismatch"
                }
                if ($hRec.HasDamage) {
                    if ([Math]::Abs($hRec.WaterLevel - $cRec.WaterLevel) -gt 0.05) {
                        throw "Boat #$($hRec.Index) waterLevel mismatch (host=$($hRec.WaterLevel), client=$($cRec.WaterLevel))"
                    }
                    if ([Math]::Abs($hRec.HullDamage - $cRec.HullDamage) -gt 0.05) {
                        throw "Boat #$($hRec.Index) hullDamage mismatch (host=$($hRec.HullDamage), client=$($cRec.HullDamage))"
                    }
                    if ([Math]::Abs($hRec.Oakum - $cRec.Oakum) -gt 1.0) {
                        throw "Boat #$($hRec.Index) oakum mismatch (host=$($hRec.Oakum), client=$($cRec.Oakum))"
                    }
                }
            }
            Write-Host "Boats/Controls/Hinges/Damage parity OK."
        }
    }
}

if ($ExerciseItems) {
    if (-not $hostLive) {
        Write-Warning "Skipping ItemsAndBeltsProbe: host is not Connected and playing."
    } else {
        $hiRes = Invoke-DevSnippet $HostPort "ItemsAndBeltsProbe" $Snippets["ItemsAndBeltsProbe"]
        $hi = $hiRes.value
        Write-Host ("Host ItemsAndBeltsProbe OK: total=$($hi.totalCount) shared=$($hi.sharedCount) beltViews=$($hi.viewIds)")
        Write-SnippetOut $hiRes

        $ci = $null
        if ($bothLive) {
            $ciRes = Invoke-DevSnippet $ClientPort "ItemsAndBeltsProbe" $Snippets["ItemsAndBeltsProbe"]
            $ci = $ciRes.value
            Write-Host ("Client ItemsAndBeltsProbe OK: total=$($ci.totalCount) shared=$($ci.sharedCount) puppets=$($ci.puppetChecked) beltViews=$($ci.viewIds)")
            Write-SnippetOut $ciRes
        }

        $hViews = @(if (-not [string]::IsNullOrEmpty($hi.viewIds)) { $hi.viewIds -split ',' })
        $hReadyPeers = @(if (-not [string]::IsNullOrEmpty($hi.readyPeers)) { $hi.readyPeers -split ',' })
        foreach ($rp in $hReadyPeers) {
            if ($hViews -notcontains $rp) {
                $isCheckedClient = ($bothLive -and [string]$rp -eq [string]$ci.myNetId)
                if ($isCheckedClient -and (-not $hostSession.worldPaused) -and (-not $hi.timeScaleZero) -and (-not $ci.timeScaleZero)) {
                    Start-Sleep -Milliseconds 650
                    $hiRes = Invoke-DevSnippet $HostPort "ItemsAndBeltsProbe" $Snippets["ItemsAndBeltsProbe"] -NoCache
                    $hi = $hiRes.value
                    $hViews = @(if (-not [string]::IsNullOrEmpty($hi.viewIds)) { $hi.viewIds -split ',' })
                }
                if ($hViews -notcontains $rp) {
                    if ($isCheckedClient -and (-not $hostSession.worldPaused) -and (-not $hi.timeScaleZero) -and (-not $ci.timeScaleZero) -and [bool]$ci.sentOnce) {
                        throw "Host PlayerBelt missing view for ready peer NetId=$rp"
                    }
                    Write-Warning "Host PlayerBelt has not yet received initial scan for ready peer NetId=$rp (another bubble is normal; worldPaused=$($hostSession.worldPaused), isCheckedClient=$isCheckedClient)."
                }
            }
        }

        if ($bothLive) {
            $hSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if (-not [string]::IsNullOrEmpty($hi.sharedIds)) {
                foreach ($id in @($hi.sharedIds -split ',')) { if ($id) { [void]$hSet.Add($id) } }
            }
            $cSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if (-not [string]::IsNullOrEmpty($ci.sharedIds)) {
                foreach ($id in @($ci.sharedIds -split ',')) { if ($id) { [void]$cSet.Add($id) } }
            }
            $hCachedSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if (-not [string]::IsNullOrEmpty($hi.cachedIds)) {
                foreach ($id in @($hi.cachedIds -split ',')) { if ($id) { [void]$hCachedSet.Add($id) } }
            }
            $cCachedSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if (-not [string]::IsNullOrEmpty($ci.cachedIds)) {
                foreach ($id in @($ci.cachedIds -split ',')) { if ($id) { [void]$cCachedSet.Add($id) } }
            }
            $cInFlightSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if (-not [string]::IsNullOrEmpty($ci.inFlightClientIds)) {
                foreach ($id in @($ci.inFlightClientIds -split ',')) { if ($id) { [void]$cInFlightSet.Add($id) } }
            }

            $hBelt = @("$($hi.beltIds)" -split "," | Where-Object { $_ })
            $cBelt = @("$($ci.beltIds)" -split "," | Where-Object { $_ })
            $leaked = @($hBelt | Where-Object { $cSet.Contains($_) -or $cBelt -contains $_ }) + @($cBelt | Where-Object { $hSet.Contains($_) })
            if ($leaked.Count -gt 0) { throw "A belt item of one player is also in the other game: [$($leaked -join ',')]" }

            if (-not ($hi.baselineReady -and $ci.baselineReady)) {
                Write-Warning "Skipping strict ItemSync ID parity during initial baseline settle window."
            } elseif ([int]$ci.pendingSpawns -eq 0) {
                $missingOnClient = @($hSet | Where-Object { -not $cSet.Contains($_) -and -not $cCachedSet.Contains($_) } | Select-Object -First 10)
                $extraOnClient = @($cSet | Where-Object { -not $hSet.Contains($_) -and -not $hCachedSet.Contains($_) -and -not $cInFlightSet.Contains($_) } | Select-Object -First 10)
                if ($missingOnClient.Count -gt 0 -or $extraOnClient.Count -gt 0) {
                    throw "Shared _byInstanceId key mismatch (missingOnClient=[$($missingOnClient -join ',')], extraOnClient=[$($extraOnClient -join ',')])"
                }
            }
            if ($hi.hasLocalBeltItems) {
                $leaderId = [string]$hi.myNetId
                $cViews = @(if (-not [string]::IsNullOrEmpty($ci.viewIds)) { $ci.viewIds -split ',' })
                if ($cViews -notcontains $leaderId) {
                    if ($hostSession.worldPaused -or $hi.timeScaleZero -or $ci.timeScaleZero) {
                        Write-Warning "Client PlayerBelt has not yet received host belt view while paused (worldPaused=$($hostSession.worldPaused))."
                    } else {
                        for ($attempt = 0; $attempt -lt 11 -and ($cViews -notcontains $leaderId); $attempt++) {
                            Start-Sleep -Milliseconds 500
                            $ciRes = Invoke-DevSnippet $ClientPort "ItemsAndBeltsProbe" $Snippets["ItemsAndBeltsProbe"] -NoCache
                            $ci = $ciRes.value
                            $cViews = @(if (-not [string]::IsNullOrEmpty($ci.viewIds)) { $ci.viewIds -split ',' })
                        }
                        if ($cViews -notcontains $leaderId) {
                            throw "Client PlayerBelt missing view for leader NetId=$leaderId while host has belt items"
                        }
                    }
                }
            }
            Write-Host "Items/Puppets/Belts parity OK."
        }
    }
}

if ($ExercisePlayersAndAudio) {
    if (-not $hostLive) {
        Write-Warning "Skipping PlayersAudioVoiceProbe: host is not Connected and playing."
    } else {
        $hpRes = try {
            Invoke-DevSnippet $HostPort "PlayersAudioVoiceProbe" $Snippets["PlayersAudioVoiceProbe"]
        } catch {
            Start-Sleep -Milliseconds 200
            Invoke-DevSnippet $HostPort "PlayersAudioVoiceProbe" $Snippets["PlayersAudioVoiceProbe"] -NoCache
        }
        Write-Host ("Host PlayersAudioVoiceProbe OK: remotes=$($hpRes.value.remoteCount) avatars=$($hpRes.value.avatarsChecked) voice=$($hpRes.value.voicePatch)")
        Write-SnippetOut $hpRes

        if ($bothLive) {
            $cpRes = try {
                Invoke-DevSnippet $ClientPort "PlayersAudioVoiceProbe" $Snippets["PlayersAudioVoiceProbe"]
            } catch {
                Start-Sleep -Milliseconds 200
                Invoke-DevSnippet $ClientPort "PlayersAudioVoiceProbe" $Snippets["PlayersAudioVoiceProbe"] -NoCache
            }
            Write-Host ("Client PlayersAudioVoiceProbe OK: remotes=$($cpRes.value.remoteCount) avatars=$($cpRes.value.avatarsChecked) voice=$($cpRes.value.voicePatch)")
            Write-SnippetOut $cpRes
        }
    }
}

if (($ExercisePauseAndSit -or $ExercisePlayersAndAudio) -and $hostLive) {
    $exRes = Invoke-DevSnippet $HostPort "PauseAndSitExercise" $Snippets["PauseAndSitExercise"]
    Write-Host ("Host PauseAndSitExercise OK: pauseChecked=$($exRes.value.pauseChecked) sitChecked=$($exRes.value.sitChecked) handsBusy=$($exRes.value.handsBusy)")
    Write-SnippetOut $exRes
}

if ($ExerciseEconomy) {
    if (-not $hostLive) {
        Write-Warning "Skipping EconomyProbe: host is not Connected and playing."
    } else {
        $heRes = Invoke-DevSnippet $HostPort "EconomyProbe" $Snippets["EconomyProbe"]
        $he = $heRes.value
        Write-Host ("Host EconomyProbe OK: missions=$($he.activeMissions) shared=$($he.shared) balances=$($he.balances)")
        Write-SnippetOut $heRes

        if ($bothLive) {
            $ceRes = Invoke-DevSnippet $ClientPort "EconomyProbe" $Snippets["EconomyProbe"]
            $ce = $ceRes.value
            Write-Host ("Client EconomyProbe OK: missions=$($ce.activeMissions) shared=$($ce.shared) balances=$($ce.balances)")
            Write-SnippetOut $ceRes

            if ([bool]$he.postalSupported -and [bool]$ce.postalSupported) {
                if ([int]$he.activeMissions -ne [int]$ce.activeMissions -or $he.missionSig -ne $ce.missionSig) {
                    throw "PlayerMissions mismatch (host='$($he.missionSig)', client='$($ce.missionSig)')"
                }
            } else {
                if ([int]$he.nonPostalMissions -ne [int]$ce.nonPostalMissions -or $he.nonPostalSig -ne $ce.nonPostalSig) {
                    throw "Non-postal PlayerMissions mismatch (host='$($he.nonPostalSig)', client='$($ce.nonPostalSig)')"
                }
                if ([int]$he.activeMissions -ne [int]$ce.activeMissions) {
                    Write-Warning "Postal missions excluded because PostalExpansion GuestBoard=$($ce.postalSupported) (host=$($he.activeMissions), client=$($ce.activeMissions))."
                }
            }
            if ([bool]$he.shared -ne [bool]$ce.shared) {
                throw "WalletSync.Shared mismatch (host=$($he.shared), client=$($ce.shared))"
            }
            if ($he.shared -and $he.walletReady -and $ce.walletReady -and [int]$he.pendingCount -eq 0 -and [int]$ce.pendingCount -eq 0 -and $he.balances -ne $ce.balances) {
                throw "Shared wallet balance mismatch (host=$($he.balances), client=$($ce.balances))"
            }
            Write-Host "Missions/Wallet parity OK."
        }
    }
}

$minLogTimeUtc = [DateTime]::MinValue
$activePids = @($status.pid) + @(if ($CheckClient -and $clientStatus -and $clientStatus.pid) { $clientStatus.pid })
$procStarts = @($activePids | Where-Object { $_ } | ForEach-Object {
    try { (Get-Process -Id ([int]$_) -ErrorAction Stop).StartTime.ToUniversalTime().AddSeconds(-5) } catch { }
})
if ($procStarts.Count -gt 0) {
    $minLogTimeUtc = ($procStarts | Measure-Object -Minimum).Minimum
}

$candidateLogs = @(Get-ChildItem -Path (Join-Path $SailwindDir "BepInEx") -Filter "LogOutput.log*" -File -ErrorAction SilentlyContinue |
    Where-Object { $_.LastWriteTimeUtc -ge $minLogTimeUtc })
$wantedBanners = @("http://127.0.0.1:$HostPort/run") + @(if ($CheckClient) { "http://127.0.0.1:$ClientPort/run" })
$matchedLogs = @()
foreach ($log in $candidateLogs) {
    $raw = Read-SharedText $log.FullName
    foreach ($banner in $wantedBanners) {
        if ($raw.IndexOf($banner, [StringComparison]::Ordinal) -ge 0) {
            $matchedLogs += [pscustomobject]@{ File = $log; Raw = $raw }
            break
        }
    }
}
if ($matchedLogs.Count -eq 0) {
    foreach ($log in ($candidateLogs | Where-Object { $CheckClient -or $_.Name -eq "LogOutput.log" })) {
        $matchedLogs += [pscustomobject]@{ File = $log; Raw = (Read-SharedText $log.FullName) }
    }
}

$logPattern = '(?m)(\[(Error|Fatal)\s*:\s*Sailwind (?:LAN|Open World &) Co-op\][^\r\n]*|(?:NullReferenceException|InvalidOperationException)[^\r\n]*\r?\n(?:\s+at [^\r\n]*\r?\n){0,8}\s+at SailwindCoop\.[^\r\n]*)'
foreach ($entry in $matchedLogs) {
    $m = [regex]::Matches($entry.Raw, $logPattern)
    if ($m.Count -gt 0) {
        $preview = ($m | Select-Object -First 5 | ForEach-Object { ($_.Value -replace '\r?\n\s+', ' | ') }) -join "`n"
        throw "SailwindCoop errors found in $($entry.File.Name):`n$preview"
    }
}

Write-Host "DevConsole coop smoke PASSED."
