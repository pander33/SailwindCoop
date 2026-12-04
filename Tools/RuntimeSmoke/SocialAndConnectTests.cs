using System;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static class SocialAndConnectTests
{
    public static void Run(Action<string, Action> test, Action<bool, string> assert, string tempDir)
    {
        test("splash detector ignores walking and shallow wading, triggers on deck jump or fast fall with cooldown", () => {
            var sd = new SplashDetector();
            float intensity;
            assert(!sd.Advance(false, StepGround.Wood, 0f, 0.05f, out intensity), "initial sample triggered");
            assert(!sd.Advance(false, StepGround.Wood, 0f, 0.05f, out intensity), "wood walk triggered");
            assert(!sd.Advance(true, StepGround.Wood, 0f, 0.05f, out intensity), "shallow wade from grounded wood triggered");

            sd.Reset();
            assert(!sd.Advance(false, StepGround.None, -0.5f, 0.05f, out _), "initial airborne sample triggered");
            assert(!sd.Advance(false, StepGround.None, -3.5f, 0.16f, out _), "airborne before water triggered");
            assert(sd.Advance(true, StepGround.None, -4.5f, 0.02f, out intensity) && intensity >= 0.25f && intensity <= 1f,
                "airborne drop into water did not splash");
            assert(!sd.Advance(false, StepGround.None, 0f, 0.10f, out _), "exit triggered splash");
            assert(!sd.Advance(true, StepGround.None, -5.0f, 0.10f, out _), "cooldown did not suppress rapid splash");

            sd.Reset();
            sd.Advance(false, StepGround.Wood, 0f, 0.02f, out _);
            sd.Advance(false, StepGround.None, -2.5f, 0.05f, out _);
            assert(sd.Advance(true, StepGround.None, -2.5f, 0.02f, out intensity) && intensity > 0.25f,
                "high downward velocity drop did not splash");
        });

        test("host bookmarks save atomically, escape pipe names, pin first, and cap recent/pinned counts", () => {
            string bmPath = Path.Combine(tempDir, "hosts.txt");
            var bm = new HostBookmarks();
            for (int i = 1; i <= 7; i++)
            {
                var t = new JoinTarget(JoinTransport.Lan, "192.168.1." + i, 7777, "P");
                bm.RecordSuccess(t, "Host|Name\\" + i, 1000 + i, bmPath);
            }
            var snap = bm.Snapshot();
            assert(snap.Length == HostBookmarks.MaxRecent, "unpinned count exceeded cap: " + snap.Length);
            assert(snap[0].HostName == "Host|Name\\7", "newest host was not first: " + snap[0].HostName);

            assert(bm.TogglePin(JoinTransport.Lan, "192.168.1.3", 7777, bmPath), "failed to pin entry");
            bm.RecordSuccess(new JoinTarget(JoinTransport.Steam, "76561198000000001", 0, "P"), "Captain Steam", 2000, bmPath);

            var reloaded = new HostBookmarks();
            reloaded.Load(bmPath);
            var list = reloaded.Snapshot();
            assert(list.Length == 6, "expected 1 pinned + 5 recent, got " + list.Length);
            assert(list[0].Pinned && list[0].Address == "192.168.1.3", "pinned host was not sorted first");
            assert(list[1].Transport == JoinTransport.Steam && list[1].HostName == "Captain Steam", "steam recent lost");

            for (int i = 1; i <= 6; i++)
            {
                var st = new JoinTarget(JoinTransport.Steam, "7656119800000001" + i, 0, "P");
                reloaded.RecordSuccess(st, "S" + i, 3000 + i, bmPath);
                reloaded.TogglePin(JoinTransport.Steam, st.Address, 0, bmPath);
            }
            int pinnedCount = 0;
            bool oldStillPresent = false;
            foreach (var e in reloaded.Snapshot())
            {
                if (e.Pinned) pinnedCount++;
                if (e.Address == "192.168.1.3") oldStillPresent = true;
            }
            assert(pinnedCount == HostBookmarks.MaxPinned, "pinned cap failed: " + pinnedCount);
            assert(!oldStillPresent, "oldest evicted pin should drop behind newer recent entries");
            assert(reloaded.Remove(JoinTransport.Steam, "76561198000000016", 0, bmPath), "remove returned false");
            var afterRemove = new HostBookmarks();
            afterRemove.Load(bmPath);
            assert(!afterRemove.Remove(JoinTransport.Steam, "76561198000000016", 0), "removed entry returned after load");
        });

        test("auto-reconnect refuses kicks/rejects and schedules bounded timed retries on link drops", () => {
            assert(!AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "You were removed by the host", ""),
                "armed on host kick");
            assert(!AutoReconnectController.ShouldAutoReconnect(true, true, true, false, "", ""),
                "armed on user disconnect");
            assert(!AutoReconnectController.ShouldAutoReconnect(true, true, false, true, "", "Protocol mismatch"),
                "armed on reject");
            assert(!AutoReconnectController.ShouldAutoReconnect(true, false, false, false, "", "Timeout"),
                "armed when never in session");
            assert(AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "", "Timeout"),
                "did not arm on mid-session timeout");

            var ac = new AutoReconnectController();
            var target = new JoinTarget(JoinTransport.Lan, "192.168.0.5", 7777, "Crew");
            ac.Arm(target, 2, 5f, 10.0);
            assert(ac.Active && ac.SecondsRemaining(11.2) == 4, "countdown wrong");
            JoinTarget next;
            assert(!ac.Tick(14.9, out next), "fired early");
            assert(ac.Tick(15.0, out next) && next.SameHost(target) && ac.Attempt == 1 && ac.WaitingForResult, "first attempt failed");
            assert(ac.OnAttemptFailed(16.0) && !ac.WaitingForResult, "stopped after attempt 1");
            ac.TriggerNow(17.0);
            assert(ac.SecondsRemaining(17.0) == 0 && ac.Tick(17.0, out _) && ac.Attempt == 2, "TriggerNow did not run immediately");
            assert(!ac.OnAttemptFailed(18.0) && !ac.Active, "did not exhaust after MaxAttempts");

            ac.Arm(target, 3, 5f, 20.0);
            ac.Cancel();
            assert(!ac.Active, "cancel did not clear active state");
        });

        test("connection hints classify LAN, VPN, public IP, Steam, and skip protocol mismatches", () => {
            var lan = ConnectionHints.Explain(JoinTransport.Lan, "192.168.1.42", 7777, "Connection timed out", "", true);
            assert(lan.Text.IndexOf("Firewall", StringComparison.OrdinalIgnoreCase) >= 0 && lan.SuggestSteam, "LAN hint wrong");

            var vpn = ConnectionHints.Explain(JoinTransport.Lan, "172.18.0.1", 7777, "Connection failed", "", true);
            assert(vpn.Text.IndexOf("VPN", StringComparison.OrdinalIgnoreCase) >= 0 && vpn.SuggestSteam, "VPN hint wrong");

            var pub = ConnectionHints.Explain(JoinTransport.Lan, "93.184.216.34", 7777, "Connection timed out", "", true);
            assert(pub.Text.IndexOf("NAT", StringComparison.OrdinalIgnoreCase) >= 0 && pub.SuggestSteam, "public NAT hint wrong");

            var steamFriends = ConnectionHints.Explain(JoinTransport.Steam, "76561198000000001", 0, "Not a friend", "", true);
            assert(steamFriends.Text.IndexOf("Friends only", StringComparison.OrdinalIgnoreCase) >= 0, "Steam friends hint wrong");

            var mismatch = ConnectionHints.Explain(JoinTransport.Lan, "192.168.1.42", 7777, "Protocol mismatch", "", true);
            assert(string.IsNullOrEmpty(mismatch.Text) && !mismatch.SuggestSteam, "redundant hint shown for protocol mismatch");
        });

        test("update version check parses GitHub latest JSON and compares semver cleanly", () => {
            string json = "{\"tag_name\":\"v0.13.0\",\"html_url\":\"https://github.com/pander33/SailwindCoop/releases/tag/v0.13.0\"}";
            string ver, url;
            assert(UpdateVersionCheck.TryParseGitHubRelease(json, out ver, out url) && ver == "0.13.0" && url.EndsWith("v0.13.0"),
                "valid release JSON failed parse");
            assert(UpdateVersionCheck.IsNewer("0.12.2", "0.13.0"), "0.13.0 should be newer than 0.12.2");
            assert(!UpdateVersionCheck.IsNewer("0.12.2", "0.12.2"), "equal version treated as newer");
            assert(!UpdateVersionCheck.IsNewer("0.12.2", "0.12.1"), "older version treated as newer");

            string authorFirstJson = "{\"author\":{\"html_url\":\"https://github.com/pander33\"},\"tag_name\":\"v0.13.1\",\"html_url\":\"https://github.com/pander33/SailwindCoop/releases/tag/v0.13.1\"}";
            assert(UpdateVersionCheck.TryParseGitHubRelease(authorFirstJson, out ver, out url) &&
                   ver == "0.13.1" && url.EndsWith("/releases/tag/v0.13.1"),
                "author html_url shadowed release URL");

            string badUrl = "{\"tag_name\":\"v0.13.0\",\"html_url\":\"https://evil.example.com/release\"}";
            assert(!UpdateVersionCheck.TryParseGitHubRelease(badUrl, out _, out _), "non-github URL accepted");
        });

        test("sit geometry chooses bench vs deck facing, full seated eye height, and pelvis drop cleanly", () => {
            bool flip, ledge;

            SitGeometry.ChooseSeatFacing(false, false, false, false, out flip, out ledge);
            assert(!flip && !ledge, "open deck should keep forward and not mark ledge");

            SitGeometry.ChooseSeatFacing(false, false, true, false, out flip, out ledge);
            assert(flip && !ledge, "deck against wall should face away from wall");

            SitGeometry.ChooseSeatFacing(false, true, true, false, out flip, out ledge);
            assert(flip && ledge, "bench approached from deck should flip toward deck and mark ledge");

            SitGeometry.ChooseSeatFacing(true, false, false, false, out flip, out ledge);
            assert(!flip && ledge, "dock edge looking out should stay facing forward and mark ledge");

            SitGeometry.ChooseSeatFacing(true, true, false, false, out flip, out ledge);
            assert(!flip && ledge, "open thwart/gunwale should keep look facing and mark ledge");

            SitGeometry.ChooseSeatFacing(true, true, true, false, out flip, out ledge);
            assert(flip && ledge, "thwart with wall ahead should flip back and mark ledge");

            float standH = 0.85f;
            float deckH = SitGeometry.ComputeSeatedHeadHeight(standH, 0.60f, false);
            float ledgeH = SitGeometry.ComputeSeatedHeadHeight(standH, 0.60f, true);
            assert(deckH < standH - 0.60f && deckH > -0.2f && deckH < 0.25f, "deck eye height out of range: " + deckH);
            assert(ledgeH > deckH && ledgeH < standH - 0.60f, "ledge eye height wrong: " + ledgeH);
            assert(SitGeometry.ComputeSeatedHeadHeight(0.50f, 0.60f, false) <= 0.05f, "low standing clamp failed");

            assert(Math.Abs(SitGeometry.ComputeSitDrop(0.90f) - 0.79f) < 0.001f, "hip drop wrong");
            assert(Math.Abs(SitGeometry.ComputeSitDrop(0f) - 0.78f) < 0.001f, "zero hip fallback wrong");
            assert(Math.Abs(SitGeometry.ComputeSitDrop(float.NaN) - 0.78f) < 0.001f, "NaN hip fallback wrong");
        });

        test("wet exit tracker requires minimum submerge duration and decays to dry", () => {
            var wet = new WetExitTracker();
            wet.Advance(true, 0.20f);
            wet.Advance(false, 0.05f);
            assert(!wet.IsWet && wet.WetFactor == 0f, "brief dip left avatar wet");

            wet.Advance(true, 0.45f);
            assert(!wet.IsWet, "wet should stay 0 while still submerged");
            wet.Advance(false, 0.10f);
            assert(wet.IsWet && wet.WetFactor > 0.9f, "exiting after swim should set high wet factor");

            wet.Advance(false, 3.0f);
            assert(wet.IsWet && wet.WetFactor > 0.4f && wet.WetFactor < 0.6f, "midway dry factor mismatch");

            wet.Advance(false, 3.5f);
            assert(!wet.IsWet && wet.WetFactor == 0f, "wet factor should clear after DryDurationSec");

            wet.Advance(true, 0.50f);
            wet.Advance(false, 0.05f);
            wet.Reset();
            assert(!wet.IsWet && wet.WetFactor == 0f, "Reset failed to clear wet state");
        });

        test("sit geometry lean mode, lean eye height, and alcohol normalization", () => {
            bool flip;
            assert(SitGeometry.ChooseLeanMode(0.90f, 0f, true, false, out flip) == SitGeometry.LeanMode.Rail && !flip,
                "open rail should pick LeanMode.Rail facing outward");
            assert(SitGeometry.ChooseLeanMode(1.10f, 0f, false, false, out flip) == SitGeometry.LeanMode.Back && flip,
                "solid wall/mast should pick LeanMode.Back facing away");
            assert(SitGeometry.ChooseLeanMode(1.00f, 0f, true, true, out flip) == SitGeometry.LeanMode.Back && flip,
                "blocked upper rail should pick LeanMode.Back");
            assert(SitGeometry.ChooseLeanMode(0.25f, 0f, true, false, out flip) == SitGeometry.LeanMode.None,
                "too-low hit should return LeanMode.None");
            assert(SitGeometry.ChooseLeanMode(1.00f, 0.8f, true, false, out flip) == SitGeometry.LeanMode.None,
                "horizontal surface should return LeanMode.None");

            float standH = 0.85f;
            float backH = SitGeometry.ComputeLeanHeadHeight(standH, SitGeometry.LeanMode.Back);
            float railH = SitGeometry.ComputeLeanHeadHeight(standH, SitGeometry.LeanMode.Rail);
            assert(railH < backH && backH < standH, "lean head heights out of order");

            assert(SitGeometry.NormalizeDrunkFactor(0) == 0f && SitGeometry.NormalizeDrunkFactor(10) == 0f,
                "sober threshold failed");
            assert(Math.Abs(SitGeometry.NormalizeDrunkFactor(50) - 0.5f) < 0.001f, "mid alcohol normalization failed");
            assert(SitGeometry.NormalizeDrunkFactor(95) == 1f, "max alcohol clamp failed");
        });

        test("link health monitor applies hysteresis for ping, loss, silence, cooldown, and loading", () => {
            var mon = new LinkHealthMonitor();
            string toast;

            // Healthy link stays clear.
            mon.Advance(0.0, true, 60.0, 20f, 100, 0, false, "Host", 1);
            mon.Advance(4.2, true, 65.0, 30f, 120, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.None && !mon.TryTakeToast(out _), "healthy link raised issue");

            // Brief ping spike clears before 2.5s hold.
            mon.Advance(5.0, true, 320.0, 20f, 130, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.None, "single high-ping sample triggered too early");
            mon.Advance(7.0, true, 120.0, 20f, 140, 0, false, "Host", 1);
            mon.Advance(7.6, true, 310.0, 20f, 150, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.None, "ping hold timer did not reset on recovery");

            // Sustained ping >= 2.5s raises HighPing until < 220ms.
            mon.Advance(10.2, true, 310.0, 20f, 165, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.HighPing && mon.Metric == 310, "sustained high ping missed");
            assert(mon.TryTakeToast(out toast) && toast.Contains("310"), "high ping toast missing");
            mon.Advance(11.0, true, 240.0, 20f, 175, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.HighPing, "high ping cleared above hysteresis threshold");
            mon.Advance(11.5, true, 180.0, 20f, 185, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.None, "high ping did not clear below 220ms");

            // Toast cooldown suppresses rapid repeat for same issue within 25s.
            mon.Advance(12.0, true, 300.0, 20f, 195, 0, false, "Host", 1);
            mon.Advance(14.6, true, 300.0, 20f, 205, 0, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.HighPing && !mon.TryTakeToast(out _), "toast cooldown failed");

            // Severe packet loss triggers in one 4s window (>=18%, >=3 lost) and clears <3%.
            mon.Reset();
            mon.Advance(0.0, true, 50.0, 10f, 100, 0, false, "Host", 1);
            mon.Advance(4.1, true, 50.0, 10f, 112, 4, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.PacketLoss && mon.Metric == 33, "severe packet loss missed: " + mon.Metric);
            mon.Advance(8.2, true, 50.0, 10f, 160, 4, false, "Host", 1);
            assert(mon.Issue == LinkIssueKind.None, "packet loss did not clear after clean window");

            // Joining a second Ready peer changes peerSetKey and re-baselines cumulative stats without false PacketLoss.
            mon.Advance(12.5, true, 50.0, 10f, 180, 12, false, "Alice", 2);
            assert(mon.Issue == LinkIssueKind.None, "peerSetKey transition caused false packet loss");
            mon.Advance(16.7, true, 50.0, 10f, 195, 12, false, "Alice", 2);
            assert(mon.Issue == LinkIssueKind.None, "clean window after peerSetKey change failed");

            // Silence >= 3s takes priority and loading resets detectors.
            mon.Advance(17.5, true, 350.0, 3400f, 195, 12, false, "Alice", 2);
            assert(mon.Issue == LinkIssueKind.HostSilent && mon.FormatBadge("Alice").Contains("Alice"),
                "silence priority or label formatting failed");
            mon.Advance(18.0, true, 350.0, 200f, 195, 12, false, "Alice", 2);
            assert(mon.Issue == LinkIssueKind.None, "silence did not clear below 500ms");

            mon.Advance(18.5, true, 350.0, 3500f, 200, 12, false, "Alice", 2);
            assert(mon.Issue == LinkIssueKind.HostSilent, "expected HostSilent before loading pause");
            mon.Advance(18.6, true, 350.0, 3500f, 200, 12, true, "Alice", 2);
            assert(mon.Issue == LinkIssueKind.None, "loadingOrTransfer failed to suppress warning");
        });

        test("cold breath factor respects chill sources, stove suppression, and NaN", () =>
        {
            assert(SitGeometry.ComputeColdBreathFactor(0f, 0f, 34f, 0f, false) == 0f, "clear day should not emit breath");
            assert(SitGeometry.ComputeColdBreathFactor(1f, 0f, 20f, 0f, false) == 0f, "warm tropical dry night should not emit breath");
            assert(SitGeometry.ComputeColdBreathFactor(0f, 8.5f, 20f, 0f, false) >= 0.8f, "heavy storm should trigger cold breath");
            assert(SitGeometry.ComputeColdBreathFactor(1f, 0f, 36f, 0f, false) >= 0.9f, "northern night should trigger cold breath");
            assert(SitGeometry.ComputeColdBreathFactor(1f, 0f, 20f, 1f, false) >= 0.6f, "wet night swim should trigger cold breath");
            assert(SitGeometry.ComputeColdBreathFactor(1f, 8.5f, 36f, 1f, true) == 0f, "lit stove warmth must suppress cold breath");
            assert(SitGeometry.ComputeColdBreathFactor(float.NaN, float.PositiveInfinity, float.NaN, float.NaN, false) == 0f, "non-finite inputs must stay safe");
        });

        test("item catch geometry handles small and big thrown items, boomerang guard, aim ranking, and clamps", () =>
        {
            float score;
            // Resting item below minimum speed is ignored.
            assert(!ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.4f, 1.2f, 0f, 1.4f, 1.25f, 0f, 0f, 0.5f,
                false, false, 99f, out _), "slow resting item should not trigger mid-air catch");

            // Gentle lob in front within reach works for both small and big items.
            assert(ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.35f, 1.5f, 0f, 1.3f, 1.25f, 0f, -0.5f, -2.5f,
                false, false, 99f, out _), "gentle small throw in reach should catch");

            // Big item slightly further out (2.6m <= MaxEyeDistanceBig 2.85m, segment approaches reach <= 1.95m).
            assert(ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.4f, 2.75f, 0f, 1.35f, 2.55f, 0f, -1f, -9f,
                true, false, 99f, out _), "fast big throw entering reach should catch");

            // Behind player is rejected.
            assert(!ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.3f, -1.0f, 0f, 1.3f, -0.9f, 0f, 0f, 5f,
                false, false, 99f, out _), "item behind player should be rejected");

            // Far out of reach is rejected.
            assert(!ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.3f, 3.8f, 0f, 1.3f, 3.6f, 0f, 0f, -6f,
                true, false, 99f, out _), "far item beyond max eye distance should be rejected");

            // Receding item beyond close range is rejected.
            assert(!ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.3f, 1.9f, 0f, 1.3f, 2.1f, 0f, 0f, 8f,
                false, false, 99f, out _), "receding far item should be rejected");

            // Boomerang guard rejects immediate own throw, allows own high toss coming back after grace.
            assert(!ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.4f, 1.0f, 0f, 1.4f, 1.2f, 0f, 0f, 8f,
                false, true, 0.20f, out _), "recent own release inside grace must be rejected");
            assert(!ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.4f, 1.2f, 0f, 1.4f, 1.5f, 0f, 0f, 6f,
                false, true, 0.60f, out _), "own throw flying away must still be rejected");
            assert(ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 2.0f, 1.1f, 0f, 1.6f, 1.1f, 0f, -4f, -0.5f,
                false, true, 0.65f, out _), "own high toss falling back into hand should be catchable");

            // Aim ranking favors item centered on crosshair.
            assert(ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.5f, 1.6f, 0f, 1.5f, 1.4f, 0f, 0f, -5f,
                false, false, 99f, out float centerScore), "center candidate failed");
            assert(ItemCatchGeometry.EvaluateCandidate(
                0f, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0.7f, 1.5f, 1.6f, 0.7f, 1.5f, 1.4f, 0f, 0f, -5f,
                false, false, 99f, out float sideScore), "side candidate failed");
            assert(centerScore < sideScore, "center aim score should beat side candidate");

            // Approach telegraph & non-finite safety.
            assert(ItemCatchGeometry.IsApproachingReach(
                0f, 1.5f, 0f, 0f, 0f, 1f,
                0f, 1.4f, 3.2f, 0f, -0.5f, -7f, out float approachDist) && approachDist > 3.0f,
                "approaching item should trigger reach telegraph");
            assert(!ItemCatchGeometry.EvaluateCandidate(
                float.NaN, 1.5f, 0f, 0f, 0f, 1f, 0f, 1f, 0f,
                0f, 1.4f, 1.5f, 0f, 1.4f, 1.3f, 0f, 0f, -5f,
                false, false, 99f, out score), "NaN eye coordinate must return false");

            // Big item catch offset clamping.
            ItemCatchGeometry.ClampBigCatchLocalOffset(0.9f, -0.8f, 2.5f, 1.15f, out float cx, out float cy, out float cz);
            assert(Math.Abs(cx - 0.35f) < 0.001f && Math.Abs(cy - (-0.45f)) < 0.001f && Math.Abs(cz - 1.60f) < 0.001f,
                "big catch max clamp mismatch");
            ItemCatchGeometry.ClampBigCatchLocalOffset(-0.9f, 0.7f, 0.2f, 1.15f, out cx, out cy, out cz);
            assert(Math.Abs(cx - (-0.35f)) < 0.001f && Math.Abs(cy - 0.20f) < 0.001f && cz >= 0.95f,
                "big catch min clamp mismatch");
        });
    }
}
